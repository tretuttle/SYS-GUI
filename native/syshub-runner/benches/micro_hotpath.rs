//! In-process cost of the Live Monitor data path. `docs/perf/BENCHMARKS.md` describes every case.

use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;
use std::collections::{HashMap, HashSet};
use std::fs;
use std::hint::black_box;
use std::io::{Error, ErrorKind};
use std::path::PathBuf;
use std::process::ExitCode;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::thread;
use std::time::{Duration, Instant};

use serde_json::{Value, json};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, HIGH_PRIORITY_CLASS, SetPriorityClass,
};

use syshub_runner::core::encode_event_frame;
use syshub_runner::decode::decode_bytes;
use syshub_runner::monitor::ProcessMetricsState;
use syshub_runner::parse::{
    EndpointRow, PsListStat, PsListTreeRow, parse_psinfo, parse_pslist_stats, parse_pslist_tree,
    parse_tcpvcon_csv,
};
use syshub_runner::protocol::{MonitorEndpointsEvent, MonitorProcessesEvent, ProcessMonitorRow};

const SAMPLES: usize = 30;
const MIN_SAMPLE: Duration = Duration::from_millis(20);
const FIXTURE_ROWS: usize = 407;
const SYNTHETIC_ROWS: [usize; 3] = [250, 500, 1000];

const LOGICAL_CORES: u32 = 16;
const TICK_MS: u64 = 2_000;
// 16 cores for 2 s is 32 s of core time. 28.8 s idle plus 10 rows at 0.32 s fills it exactly, so
// system CPU must read 10.0 % and each busy row 1.0 %.
const IDLE_CPU_MS: u64 = 28_800;
const BUSY_CPU_MS: u64 = 320;
const BUSY_ROWS: usize = 10;

struct CountingAllocator;

#[global_allocator]
static ALLOCATOR: CountingAllocator = CountingAllocator;

// The measuring thread counts in plain cells, because an atomic add per allocation would slow the
// timed loops. Every other thread adds to the atomics, and `Meter` reads the sum.
thread_local! {
    static IS_MEASURING: Cell<bool> = const { Cell::new(false) };
    static OWN_CALLS: Cell<u64> = const { Cell::new(0) };
    static OWN_BYTES: Cell<u64> = const { Cell::new(0) };
}
static OTHER_CALLS: AtomicU64 = AtomicU64::new(0);
static OTHER_BYTES: AtomicU64 = AtomicU64::new(0);

fn count_allocation(bytes: usize) {
    if IS_MEASURING.get() {
        OWN_CALLS.set(OWN_CALLS.get() + 1);
        OWN_BYTES.set(OWN_BYTES.get() + bytes as u64);
    } else {
        OTHER_CALLS.fetch_add(1, Relaxed);
        OTHER_BYTES.fetch_add(bytes as u64, Relaxed);
    }
}

fn allocated() -> (u64, u64) {
    (
        OWN_CALLS.get() + OTHER_CALLS.load(Relaxed),
        OWN_BYTES.get() + OTHER_BYTES.load(Relaxed),
    )
}

unsafe impl GlobalAlloc for CountingAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        count_allocation(layout.size());
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        unsafe { System.dealloc(ptr, layout) }
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        count_allocation(layout.size());
        unsafe { System.alloc_zeroed(layout) }
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        count_allocation(new_size);
        unsafe { System.realloc(ptr, layout, new_size) }
    }
}

#[derive(Default)]
struct Cost {
    elapsed: Duration,
    allocs: u64,
    alloc_bytes: u64,
}

struct Meter {
    allocs: u64,
    alloc_bytes: u64,
    start: Instant,
}

impl Meter {
    fn start() -> Self {
        IS_MEASURING.set(true);
        let (allocs, alloc_bytes) = allocated();
        Self {
            allocs,
            alloc_bytes,
            start: Instant::now(),
        }
    }

    fn stop(self) -> Cost {
        let elapsed = self.start.elapsed();
        let (allocs, alloc_bytes) = allocated();
        Cost {
            elapsed,
            allocs: allocs - self.allocs,
            alloc_bytes: alloc_bytes - self.alloc_bytes,
        }
    }
}

type Batch = Box<dyn FnMut(u64) -> Cost>;

struct Case {
    name: String,
    rows: usize,
    bytes: usize,
    batch: Batch,
    per_sample: u64,
    iterations: u64,
    ns: Vec<f64>,
    allocs: Vec<f64>,
    alloc_bytes: Vec<f64>,
}

impl Case {
    fn new(name: String, rows: usize, bytes: usize, batch: Batch) -> Self {
        Self {
            name,
            rows,
            bytes,
            batch,
            per_sample: 1,
            iterations: 0,
            ns: Vec::with_capacity(SAMPLES),
            allocs: Vec::with_capacity(SAMPLES),
            alloc_bytes: Vec::with_capacity(SAMPLES),
        }
    }

    /// Runs one batch of at least `MIN_SAMPLE` and grows the batch size until it is long enough.
    fn run_batch(&mut self) -> Cost {
        loop {
            let cost = (self.batch)(self.per_sample);
            if cost.elapsed >= MIN_SAMPLE {
                return cost;
            }
            let growth = MIN_SAMPLE.as_secs_f64() / cost.elapsed.as_secs_f64().max(1e-7);
            self.per_sample =
                (self.per_sample as f64 * growth.clamp(1.1, 10.0) * 1.1).ceil() as u64;
        }
    }

    fn record_sample(&mut self) {
        let cost = self.run_batch();
        let n = self.per_sample as f64;
        self.iterations += self.per_sample;
        self.ns.push(cost.elapsed.as_secs_f64() * 1e9 / n);
        self.allocs.push(cost.allocs as f64 / n);
        self.alloc_bytes.push(cost.alloc_bytes as f64 / n);
    }

    fn sort_series(&mut self) {
        for series in [&mut self.ns, &mut self.allocs, &mut self.alloc_bytes] {
            series.sort_by(f64::total_cmp);
        }
    }
}

/// The clock covers the whole loop, including the drop of every output.
fn looped<O>(mut routine: impl FnMut() -> O + 'static) -> Batch {
    Box::new(move |iterations| {
        let meter = Meter::start();
        for _ in 0..iterations {
            black_box(routine());
        }
        meter.stop()
    })
}

/// `setup` and the drop of the output stay outside the clock and the allocation counters.
fn with_setup<I, O>(
    mut setup: impl FnMut() -> I + 'static,
    mut routine: impl FnMut(I) -> O + 'static,
) -> Batch {
    Box::new(move |iterations| {
        let mut total = Cost::default();
        for _ in 0..iterations {
            let input = black_box(setup());
            let meter = Meter::start();
            let output = black_box(routine(input));
            let cost = meter.stop();
            drop(output);
            total.elapsed += cost.elapsed;
            total.allocs += cost.allocs;
            total.alloc_bytes += cost.alloc_bytes;
        }
        total
    })
}

/// Nearest-rank percentile of an ascending series.
fn percentile(sorted: &[f64], p: f64) -> f64 {
    let rank = (p * sorted.len() as f64).ceil() as usize;
    sorted[rank.clamp(1, sorted.len()) - 1]
}

#[derive(Default)]
struct Checks {
    total: u32,
    /// Name of the failed check, then what it expected and got.
    failures: Vec<(String, String)>,
}

impl Checks {
    fn expect<T: PartialEq + std::fmt::Debug>(&mut self, what: &str, actual: T, expected: T) {
        self.total += 1;
        if actual != expected {
            self.failures.push((
                what.to_string(),
                format!("expected {expected:?}, got {actual:?}"),
            ));
        }
    }

    fn print_failures(&self) {
        for (name, detail) in &self.failures {
            eprintln!("ERROR {name}: {detail}");
        }
    }
}

fn check_allocation_counter(checks: &mut Checks) {
    let meter = Meter::start();
    let mut bytes = black_box(Vec::<u8>::with_capacity(1000));
    bytes.reserve_exact(2000);
    drop(black_box(bytes));
    let cost = meter.stop();
    checks.expect(
        "allocation counter: calls and bytes of a Vec that grows from 1000 to 2000 bytes",
        (cost.allocs, cost.alloc_bytes),
        (2, 3000),
    );

    // Starting a thread allocates too, but far less than 1 MB.
    let meter = Meter::start();
    let worker = thread::spawn(|| drop(black_box(Vec::<u8>::with_capacity(1_000_000))));
    worker.join().expect("allocating thread");
    let cost = meter.stop();
    checks.expect(
        "allocation counter: sees a 1 MB Vec on a second thread",
        cost.alloc_bytes >= 1_000_000,
        true,
    );
}

#[derive(Clone, Copy)]
enum Table {
    /// `pslist`: Pri, Thd, Hnd, Priv, then CPU and elapsed time in milliseconds.
    Stats,
    /// `pslist -t`: Pri, Thd, Hnd, VM, WS, Priv.
    Tree,
}

#[derive(Clone)]
struct Row {
    label: String,
    pid: u32,
    columns: [u64; 6],
}

fn clock_to_ms(text: &str) -> u64 {
    let (clock, millis) = text.split_once('.').expect("fractional seconds");
    let seconds = clock.split(':').fold(0u64, |acc, part| {
        acc * 60 + part.parse::<u64>().expect("clock")
    });
    seconds * 1000 + millis.parse::<u64>().expect("milliseconds")
}

fn ms_to_clock(ms: u64) -> String {
    let s = ms / 1000;
    format!(
        "{}:{:02}:{:02}.{:03}",
        s / 3600,
        s / 60 % 60,
        s % 60,
        ms % 1000
    )
}

impl Table {
    fn read_rows(self, text: &str) -> Vec<Row> {
        text.lines()
            .skip(3)
            .filter(|line| !line.is_empty())
            .map(|line| {
                let mut cells: Vec<&str> = line.rsplitn(2, ' ').collect();
                let mut rest = cells.pop().expect("name").trim_end();
                for _ in 0..6 {
                    let (head, cell) = rest.rsplit_once(' ').expect("column");
                    cells.push(cell);
                    rest = head.trim_end();
                }
                let mut columns = [0u64; 6];
                for (slot, cell) in columns.iter_mut().zip(cells.iter().take(6).rev()) {
                    *slot = if cell.contains(':') {
                        clock_to_ms(cell)
                    } else {
                        cell.parse().expect("numeric column")
                    };
                }
                Row {
                    label: rest.to_string(),
                    pid: cells[6].parse().expect("pid"),
                    columns,
                }
            })
            .collect()
    }

    fn render(self, header: &str, rows: &[Row]) -> Vec<u8> {
        let mut text = header.to_string();
        for Row {
            label,
            pid,
            columns: c,
        } in rows
        {
            text.push_str(&match self {
                Self::Stats => format!(
                    "{label:<17} {pid:>5} {:>3} {:>3} {:>4} {:>6} {:>15} {:>15}\n",
                    c[0],
                    c[1],
                    c[2],
                    c[3],
                    ms_to_clock(c[4]),
                    ms_to_clock(c[5])
                ),
                Self::Tree => format!(
                    "{label:<30} {pid:>5} {:>3} {:>3} {:>4} {:>7} {:>7} {:>7}\n",
                    c[0], c[1], c[2], c[3], c[4], c[5]
                ),
            });
        }
        text.into_bytes()
    }
}

fn fixture(name: &str) -> &'static [u8] {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("tests/fixtures")
        .join(name);
    fs::read(&path)
        .unwrap_or_else(|e| panic!("read {}: {e}", path.display()))
        .leak()
}

fn header(text: &str) -> &str {
    let end = text
        .match_indices('\n')
        .nth(2)
        .expect("three header lines")
        .0;
    &text[..=end]
}

/// Raw tool output for two consecutive polls of one process list.
struct Polls {
    rows: usize,
    first_stats: &'static [u8],
    second_stats: &'static [u8],
    tree: &'static [u8],
}

/// Takes `count` fixture rows. Real PIDs are multiples of four, so each repeat of the fixture adds
/// one to every PID and stays unique.
fn build_polls(count: usize, checks: &mut Checks) -> Polls {
    let stats_text = std::str::from_utf8(fixture("pslist.bin")).expect("ascii fixture");
    let tree_text = std::str::from_utf8(fixture("pslist_tree.bin")).expect("ascii fixture");
    let stats = Table::Stats.read_rows(stats_text);
    let tree = Table::Tree.read_rows(tree_text);
    checks.expect(
        "generator reproduces pslist.bin",
        Table::Stats.render(header(stats_text), &stats) == stats_text.as_bytes(),
        true,
    );
    checks.expect(
        "generator reproduces pslist_tree.bin",
        Table::Tree.render(header(tree_text), &tree) == tree_text.as_bytes(),
        true,
    );

    let shift = |row: &Row, repeat: usize| Row {
        pid: row.pid + repeat as u32,
        ..row.clone()
    };
    let first: Vec<Row> = (0..count)
        .map(|i| shift(&stats[i % stats.len()], i / stats.len()))
        .collect();
    let live: HashSet<u32> = first.iter().map(|r| r.pid).collect();
    checks.expect("unique synthetic PIDs", live.len(), count);
    let tree_rows: Vec<Row> = (0..count.div_ceil(stats.len()))
        .flat_map(|repeat| tree.iter().map(move |row| shift(row, repeat)))
        .filter(|row| count == stats.len() || live.contains(&row.pid))
        .collect();

    let mut second = first.clone();
    for (i, row) in second.iter_mut().enumerate() {
        row.columns[5] += TICK_MS;
        row.columns[4] += match i {
            0 => IDLE_CPU_MS,
            1..=BUSY_ROWS => BUSY_CPU_MS,
            _ => 0,
        };
    }

    Polls {
        rows: count,
        first_stats: Table::Stats.render(header(stats_text), &first).leak(),
        second_stats: Table::Stats.render(header(stats_text), &second).leak(),
        tree: Table::Tree.render(header(tree_text), &tree_rows).leak(),
    }
}

/// Everything the runner holds when the second poll arrives.
struct Primed {
    first: HashMap<u32, PsListStat>,
    second: HashMap<u32, PsListStat>,
    tree: Vec<PsListTreeRow>,
}

impl Primed {
    fn new(polls: &Polls) -> Self {
        Self {
            first: parse_pslist_stats(&decode_bytes(polls.first_stats)),
            second: parse_pslist_stats(&decode_bytes(polls.second_stats)),
            tree: parse_pslist_tree(&decode_bytes(polls.tree)),
        }
    }

    fn state(&self) -> ProcessMetricsState {
        let mut state = ProcessMetricsState::new(LOGICAL_CORES);
        state.physical_memory_gb = Some(31.7);
        ingest(&mut state, &self.first, Some(self.tree.clone()));
        state
    }
}

fn ingest(
    state: &mut ProcessMetricsState,
    stats: &HashMap<u32, PsListStat>,
    tree: Option<Vec<PsListTreeRow>>,
) -> MonitorProcessesEvent {
    state.ingest(stats, tree, "12:00:00".to_string(), 350, 2000)
}

fn encode_processes(event: MonitorProcessesEvent) -> String {
    encode_event_frame("monitor.processes", &event).expect("encode processes")
}

fn full_tick(state: &mut ProcessMetricsState, stats: &[u8], tree: Option<&[u8]>) -> String {
    let stats_text = decode_bytes(stats);
    let stats = parse_pslist_stats(&stats_text);
    let tree = tree.map(|raw| parse_pslist_tree(&decode_bytes(raw)));
    encode_processes(ingest(state, &stats, tree))
}

fn endpoints_event(raw: &[u8]) -> MonitorEndpointsEvent {
    let parsed = parse_tcpvcon_csv(&decode_bytes(raw));
    MonitorEndpointsEvent {
        timestamp: "12:00:00".to_string(),
        total_raw_rows: parsed.total_raw_rows,
        ipv4_raw_rows: parsed.ipv4_raw_rows,
        ipv6_raw_rows: parsed.ipv6_raw_rows,
        sample_duration_ms: 700,
        interval_ms: 2000,
        rows: parsed.rows,
    }
}

fn encode_endpoints(event: MonitorEndpointsEvent) -> String {
    encode_event_frame("monitor.endpoints", &event).expect("encode endpoints")
}

/// Newline, type, row count, and one whole row as a client reads it. Only the length of a frame shows
/// a fault in its other rows.
fn read_frame(frame: &str, row: usize) -> (bool, String, usize, Value) {
    let body: Value = serde_json::from_str(frame).unwrap_or(Value::Null);
    (
        frame.ends_with('\n'),
        body["type"].as_str().unwrap_or_default().to_string(),
        body["data"]["rows"].as_array().map_or(0, Vec::len),
        body["data"]["rows"][row].clone(),
    )
}

/// `smss` follows `Idle` and `System` in every tree. It is one of the `BUSY_ROWS`.
const SMSS_ROW: usize = 2;

fn expected_process_frame(rows: usize) -> (bool, String, usize, Value) {
    let smss = json!({
        "pid": 148,
        "gen": 1,
        "parentPid": 4,
        "depth": 2,
        "name": "smss",
        "priority": 11,
        "threads": 2,
        "handles": 61,
        "privateKb": 1208,
        "workingSetKb": 3811,
        "cpuPercent": 1.0,
        "cpuSeconds": 0.46,
        "cpuTime": "0:00:00.460",
        "elapsedSeconds": 221_263.341,
    });
    (true, "monitor.processes".to_string(), rows, smss)
}

fn check_process_event(checks: &mut Checks, rows: usize, fresh: bool, ev: &MonitorProcessesEvent) {
    let at = |field: &str| format!("ingest@{rows} fresh_tree={fresh} {field}");
    checks.expect(&at("rows"), ev.rows.len(), rows);
    checks.expect(&at("treeRefreshed"), ev.tree_refreshed, fresh);
    checks.expect(&at("systemCpuPercent"), ev.system_cpu_percent, Some(10.0));
    let system = ev.rows.iter().find(|r| r.pid == 4);
    checks.expect(
        &at("System cpu"),
        system.and_then(|r| r.cpu_percent),
        Some(1.0),
    );
    checks.expect(
        &at("System working set"),
        system.and_then(|r| r.working_set_kb),
        Some(7_148),
    );
    // The row type has no `PartialEq`, but its `Debug` output holds every field.
    checks.expect(
        &at("whole row of PID 956"),
        format!("{:?}", ev.rows.iter().find(|r| r.pid == 956)),
        format!(
            "{:?}",
            Some(ProcessMonitorRow {
                pid: 956,
                generation: 1,
                parent_pid: Some(496),
                depth: 2,
                name: "svchost".to_string(),
                priority: 8,
                threads: 7,
                handles: 137,
                private_kb: 6579,
                working_set_kb: Some(12_113),
                cpu_percent: Some(0.0),
                cpu_seconds: 7.77,
                cpu_time: "0:00:07.770".to_string(),
                elapsed_seconds: 221_254.904,
            })
        ),
    );
}

fn process_cases(polls: Polls, cases: &mut Vec<Case>, checks: &mut Checks) {
    let Polls {
        rows,
        first_stats,
        second_stats,
        tree,
    } = polls;
    let primed: &'static Primed = Box::leak(Box::new(Primed::new(&polls)));
    let stats_text: &'static str = decode_bytes(first_stats).leak();
    let tree_text: &'static str = decode_bytes(tree).leak();
    let tree_rows = primed.tree.len();

    checks.expect(
        &format!("parse_pslist_stats@{rows} rows"),
        primed.first.len(),
        rows,
    );
    if rows == FIXTURE_ROWS {
        checks.expect("parse_pslist_tree@407 rows", tree_rows, FIXTURE_ROWS);
    }
    checks.expect(
        &format!("parse_pslist_stats@{rows} whole row of PID 796"),
        primed.first.get(&796),
        Some(&PsListStat {
            pid: 796,
            name: "dwm".to_string(),
            priority: 13,
            threads: 21,
            handles: 1655,
            private_kb: 214_908,
            cpu_seconds: 2_804.671,
            cpu_time: "0:46:44.671".to_string(),
            elapsed_seconds: 221_255.24,
        }),
    );
    checks.expect(
        &format!("parse_pslist_tree@{rows} whole row of PID 22440"),
        primed.tree.iter().find(|r| r.pid == 22_440),
        Some(&PsListTreeRow {
            pid: 22_440,
            parent_pid: Some(956),
            depth: 3,
            name: "ShellExperienceHost".to_string(),
            priority: 8,
            threads: 11,
            handles: 640,
            virtual_kb: 2_147_588_695,
            working_set_kb: 62_469,
            private_kb: 28_772,
        }),
    );

    let mut push = |name: &str, rows: usize, bytes: usize, batch: Batch| {
        cases.push(Case::new(
            format!("{name}@{}", polls.rows),
            rows,
            bytes,
            batch,
        ));
    };

    push(
        "decode_bytes/pslist",
        rows,
        first_stats.len(),
        looped(move || decode_bytes(first_stats)),
    );
    push(
        "decode_bytes/pslist_tree",
        tree_rows,
        tree.len(),
        looped(move || decode_bytes(tree)),
    );
    push(
        "parse_pslist_stats",
        rows,
        first_stats.len(),
        looped(move || parse_pslist_stats(stats_text)),
    );
    push(
        "parse_pslist_tree",
        tree_rows,
        tree.len(),
        looped(move || parse_pslist_tree(tree_text)),
    );

    for fresh in [true, false] {
        let tag = if fresh { "fresh_tree" } else { "cached_tree" };
        let input_bytes = second_stats.len() + if fresh { tree.len() } else { 0 };

        let event = ingest(
            &mut primed.state(),
            &primed.second,
            fresh.then(|| primed.tree.clone()),
        );
        check_process_event(checks, rows, fresh, &event);
        push(
            &format!("ingest/{tag}"),
            rows,
            input_bytes,
            with_setup(
                move || (primed.state(), fresh.then(|| primed.tree.clone())),
                move |(mut state, tree)| (ingest(&mut state, &primed.second, tree), state),
            ),
        );

        if fresh {
            let frame = encode_processes(event.clone());
            checks.expect(
                &format!("monitor.processes@{rows} frame"),
                read_frame(&frame, SMSS_ROW),
                expected_process_frame(rows),
            );
            if rows == FIXTURE_ROWS {
                checks.expect("monitor.processes@407 frame length", frame.len(), 95_948);
            }
            push(
                "encode/monitor.processes",
                rows,
                frame.len(),
                with_setup(move || event.clone(), encode_processes),
            );
        }

        let tree_input = fresh.then_some(tree);
        checks.expect(
            &format!("full_tick/{tag}@{rows} frame"),
            read_frame(
                &full_tick(&mut primed.state(), second_stats, tree_input),
                SMSS_ROW,
            ),
            expected_process_frame(rows),
        );
        push(
            &format!("full_tick/{tag}"),
            rows,
            input_bytes,
            with_setup(
                move || primed.state(),
                move |mut state| (full_tick(&mut state, second_stats, tree_input), state),
            ),
        );
    }
}

fn single_fixture_cases(cases: &mut Vec<Case>, checks: &mut Checks) {
    let tcpvcon = fixture("tcpvcon.bin");
    let tcpvcon_text: &'static str = decode_bytes(tcpvcon).leak();
    let endpoints = endpoints_event(tcpvcon);
    checks.expect(
        "tcpvcon raw, v4, v6, aggregated rows",
        (
            endpoints.total_raw_rows,
            endpoints.ipv4_raw_rows,
            endpoints.ipv6_raw_rows,
            endpoints.rows.len(),
        ),
        (249, 201, 48, 146),
    );
    checks.expect(
        "tcpvcon first PID and state, sum of counts",
        (
            endpoints.rows[0].pid,
            endpoints.rows[0].state.as_str(),
            endpoints.rows.iter().map(|r| r.count).sum::<u32>(),
        ),
        (956, "LISTENING", 249),
    );
    checks.expect(
        "parse_tcpvcon_csv whole row of PID 36404",
        endpoints.rows.iter().find(|r| r.pid == 36_404),
        Some(&EndpointRow {
            key: "TCP|fabrikam editor (preview).exe|36404|LISTENING|127.0.0.1|0.0.0.0".to_string(),
            protocol: "TCP".to_string(),
            process_name: "Fabrikam Editor (Preview).exe".to_string(),
            pid: 36_404,
            state: "LISTENING".to_string(),
            local_address: "127.0.0.1".to_string(),
            remote_address: "0.0.0.0".to_string(),
            count: 4,
        }),
    );
    let frame = encode_endpoints(endpoints.clone());
    checks.expect(
        "monitor.endpoints frame",
        read_frame(&frame, 142),
        (
            true,
            "monitor.endpoints".to_string(),
            146,
            json!({
                "key": "UDPV6|svchost.exe|956|UDP|[2001:db8:0:0:0:0:0:24]|*",
                "protocol": "UDPV6",
                "processName": "svchost.exe",
                "pid": 956,
                "state": "UDP",
                "localAddress": "[2001:db8:0:0:0:0:0:24]",
                "remoteAddress": "*",
                "count": 3,
            }),
        ),
    );
    checks.expect("monitor.endpoints frame length", frame.len(), 31_092);

    let psinfo = fixture("psinfo_utf16.bin");
    let psinfo_text: &'static str = decode_bytes(psinfo).leak();
    let hardware = parse_psinfo(psinfo_text);
    checks.expect("psinfo decoded length", psinfo_text.len(), psinfo.len() / 2);
    checks.expect(
        "psinfo memory, cores, length of the trimmed model",
        (
            hardware.physical_memory_mb,
            hardware.logical_cores,
            hardware.processor_model.len(),
        ),
        (Some(32_468), Some(12), 34),
    );

    let psinfo_lines = psinfo_text.lines().count();
    for (name, rows, bytes, batch) in [
        (
            "decode_bytes/tcpvcon",
            249,
            tcpvcon.len(),
            looped(move || decode_bytes(tcpvcon)),
        ),
        (
            "decode_bytes/psinfo_utf16",
            psinfo_lines,
            psinfo.len(),
            looped(move || decode_bytes(psinfo)),
        ),
        (
            "parse_tcpvcon_csv",
            249,
            tcpvcon.len(),
            looped(move || parse_tcpvcon_csv(tcpvcon_text)),
        ),
        (
            "parse_psinfo",
            psinfo_lines,
            psinfo_text.len(),
            looped(move || parse_psinfo(psinfo_text)),
        ),
        (
            "encode/monitor.endpoints",
            146,
            frame.len(),
            with_setup(move || endpoints.clone(), encode_endpoints),
        ),
    ] {
        cases.push(Case::new(name.to_string(), rows, bytes, batch));
    }
}

/// FNV-1a of this file. Skipping carriage returns gives a CRLF checkout the same hash.
fn bench_source_hash() -> String {
    let hash = include_bytes!("micro_hotpath.rs")
        .iter()
        .filter(|&&byte| byte != b'\r')
        .fold(0xcbf2_9ce4_8422_2325_u64, |hash, &byte| {
            (hash ^ u64::from(byte)).wrapping_mul(0x100_0000_01b3)
        });
    format!("{hash:016x}")
}

struct Options {
    filter: String,
    label: String,
    json_out: Option<PathBuf>,
}

fn parse_options() -> Result<Options, String> {
    let mut options = Options {
        filter: String::new(),
        label: "head".to_string(),
        json_out: None,
    };
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        let mut value = || args.next().ok_or_else(|| format!("{arg} needs a value"));
        match arg.as_str() {
            // `cargo bench` always appends this flag.
            "--bench" => {}
            "--filter" => options.filter = value()?,
            "--label" => options.label = value()?,
            "--json-out" => options.json_out = Some(PathBuf::from(value()?)),
            other => return Err(format!("unknown argument '{other}'")),
        }
    }
    Ok(options)
}

fn main() -> ExitCode {
    let options = match parse_options() {
        Ok(o) => o,
        Err(e) => {
            eprintln!(
                "{e}\nusage: micro_hotpath [--filter <text>] [--label <name>] [--json-out <file>]"
            );
            return ExitCode::from(2);
        }
    };

    // A run that stops early must not leave an older result under this name.
    if let Some(path) = &options.json_out
        && let Err(e) = fs::remove_file(path)
        && e.kind() != ErrorKind::NotFound
    {
        eprintln!("ERROR remove the old {}: {e}", path.display());
        return ExitCode::FAILURE;
    }

    let mut checks = Checks::default();
    check_allocation_counter(&mut checks);
    if !checks.failures.is_empty() {
        checks.print_failures();
        return ExitCode::FAILURE;
    }

    // Other builds on the machine would otherwise preempt the timed loops.
    let high_priority = unsafe { SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS) } != 0;
    if high_priority {
        println!("priority: high, so these times are not comparable with a run at normal priority");
    } else {
        println!(
            "priority: NOT raised ({}), so these times are not comparable with a run at high priority",
            Error::last_os_error()
        );
    }
    let profile = if cfg!(debug_assertions) {
        "debug"
    } else {
        "release"
    };
    let bench_source = bench_source_hash();
    println!("build: profile={profile} bench_source={bench_source}");

    let mut cases = Vec::new();
    process_cases(
        build_polls(FIXTURE_ROWS, &mut checks),
        &mut cases,
        &mut checks,
    );
    single_fixture_cases(&mut cases, &mut checks);
    for rows in SYNTHETIC_ROWS {
        process_cases(build_polls(rows, &mut checks), &mut cases, &mut checks);
    }
    cases.retain(|c| c.name.contains(&options.filter));

    for case in &mut cases {
        case.run_batch();
    }
    // One sample of every case per round, so a busy minute on the machine slows all cases alike.
    for _ in 0..SAMPLES {
        for case in &mut cases {
            case.record_sample();
        }
    }

    for case in &mut cases {
        case.sort_series();
        checks.expect(
            &format!("{} allocates the same in every sample", case.name),
            (case.allocs[SAMPLES - 1], case.alloc_bytes[SAMPLES - 1]),
            (case.allocs[0], case.alloc_bytes[0]),
        );
    }
    let failed_checks: Vec<&str> = checks.failures.iter().map(|(name, _)| &**name).collect();

    println!(
        "times: each of the {SAMPLES} samples is the average of one batch of at least {} ms, so p95 is \
         the 95th percentile of batch averages, not of single iterations",
        MIN_SAMPLE.as_millis()
    );
    println!(
        "full_tick/* leaves out the per-client frame copy, the status frame, thread hand-offs and \
         the capture buffer"
    );
    println!(
        "{:<32} {:>5} {:>7} {:>11} {:>11} {:>11} {:>8} {:>9} {:>11}",
        "case", "rows", "bytes", "min ns", "median ns", "p95 ns", "MB/s", "allocs", "alloc bytes"
    );
    let mut json_lines = String::new();
    let (mut iterations, mut rows, mut bytes) = (0u64, 0u64, 0u64);
    for case in &cases {
        let (min, max) = (case.ns[0], case.ns[SAMPLES - 1]);
        let (median, p95) = (percentile(&case.ns, 0.5), percentile(&case.ns, 0.95));
        let mb_per_s = case.bytes as f64 * 1e3 / median;
        let (allocs, alloc_bytes) = (case.allocs[0], case.alloc_bytes[0]);
        println!(
            "{:<32} {:>5} {:>7} {min:>11.0} {median:>11.0} {p95:>11.0} {mb_per_s:>8.1} {allocs:>9} {alloc_bytes:>11}",
            case.name, case.rows, case.bytes
        );
        let line = json!({
            "bench": "micro_hotpath",
            "label": options.label,
            "case": case.name,
            "rows": case.rows,
            "bytes": case.bytes,
            "samples": SAMPLES,
            "iterations": case.iterations,
            "nsPerIter": { "min": min, "median": median, "p95": p95, "max": max },
            "mbPerS": mb_per_s,
            "allocsPerIter": allocs,
            "allocBytesPerIter": alloc_bytes,
            "profile": profile,
            "highPriority": high_priority,
            "benchSource": bench_source,
            "errors": failed_checks.len(),
            "failedChecks": failed_checks,
        });
        json_lines.push_str(&format!("{line}\n"));
        iterations += case.iterations;
        rows += case.iterations * case.rows as u64;
        bytes += case.iterations * case.bytes as u64;
    }

    println!(
        "work: cases={} iterations={iterations} rows={rows} bytes={bytes} \
         (rows and bytes are iterations times each case's constants, not counted in the loop)",
        cases.len()
    );
    println!("checks={} errors={}", checks.total, checks.failures.len());
    checks.print_failures();
    if let Some(path) = &options.json_out
        && let Err(e) = fs::write(path, json_lines)
    {
        eprintln!("ERROR write {}: {e}", path.display());
        return ExitCode::FAILURE;
    }
    if checks.failures.is_empty() && !cases.is_empty() {
        ExitCode::SUCCESS
    } else {
        ExitCode::FAILURE
    }
}
