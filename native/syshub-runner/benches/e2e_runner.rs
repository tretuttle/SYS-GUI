//! Drives real `SysHub.exe` processes over their named pipe. `docs/perf/BENCHMARKS.md` describes
//! every scenario.

use std::arch::x86_64::_rdtsc;
use std::collections::VecDeque;
use std::ffi::c_void;
use std::fs::{self, File, OpenOptions};
use std::io::{BufRead, BufReader, Read, Write};
use std::os::windows::io::AsRawHandle;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, ExitCode, Stdio};
use std::ptr;
use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex, OnceLock, mpsc};
use std::thread;
use std::time::{Duration, Instant};

use serde_json::{Value, json};
use windows_sys::Win32::Foundation::{FILETIME, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
use windows_sys::Win32::System::IO::{
    CreateIoCompletionPort, GetQueuedCompletionStatus, OVERLAPPED, PostQueuedCompletionStatus,
};
use windows_sys::Win32::System::JobObjects::{
    AssignProcessToJobObject, JOBOBJECT_ASSOCIATE_COMPLETION_PORT,
    JobObjectAssociateCompletionPortInformation, SetInformationJobObject,
};
use windows_sys::Win32::System::SystemInformation::GetSystemTimePreciseAsFileTime;
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetCurrentThread, GetProcessTimes, GetSystemTimes, HIGH_PRIORITY_CLASS,
    INFINITE, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SET_INFORMATION,
    PROCESS_SYNCHRONIZE, SetPriorityClass, WaitForSingleObject,
};

use syshub_runner::win32::{
    OwnedHandle, RawProcessProbe, RunnerIdentity, create_kill_on_close_job, probe_process,
    terminate_job,
};

const INSTANCE_PREFIX: &str = "perf-bench";
const SESSION_LIMIT: Duration = Duration::from_secs(120);
const QUIT_LIMIT_MS: u32 = 5_000;
const IDLE_SETTLE: Duration = Duration::from_millis(500);
const RESCANS_PER_ROUND: usize = 10;
const RPCS_PER_ROUND: usize = 500;
const MIB: f64 = 1024.0 * 1024.0;
const JOB_OBJECT_MSG_NEW_PROCESS: u32 = 6;
const TRACE_STOP: u32 = u32::MAX;
const EMIT_BLOCKS: &str = "--emit-blocks";

// windows-sys gates these behind features the runner does not enable. A dev-dependency that turned
// them on would also rebuild `SysHub.exe` whenever an example or test is built with it.
#[link(name = "kernel32")]
unsafe extern "system" {
    fn K32GetProcessMemoryInfo(process: HANDLE, counters: *mut MemoryCounters, size: u32) -> i32;
    fn QueryProcessCycleTime(process: HANDLE, cycles: *mut u64) -> i32;
    fn QueryThreadCycleTime(thread: HANDLE, cycles: *mut u64) -> i32;
}

#[repr(C)]
#[derive(Default)]
struct MemoryCounters {
    size: u32,
    page_faults: u32,
    peak_working_set: usize,
    working_set: usize,
    pool_quotas: [usize; 4],
    pagefile: usize,
    peak_pagefile: usize,
    private_bytes: usize,
}

enum Stop {
    Skip(String),
    Fail(String),
}

impl From<String> for Stop {
    fn from(message: String) -> Self {
        Self::Fail(message)
    }
}

impl From<std::io::Error> for Stop {
    fn from(error: std::io::Error) -> Self {
        Self::Fail(error.to_string())
    }
}

type Outcome<T = ()> = Result<T, Stop>;

static CLEANUP_FAILURES: Mutex<Vec<String>> = Mutex::new(Vec::new());

fn report_cleanup_failure(message: String) {
    if let Ok(mut failures) = CLEANUP_FAILURES.lock() {
        failures.push(message);
    }
}

/// Deleted on drop. Windows can hold the image of a tool that just exited, so the delete retries.
struct ScratchDir(PathBuf);

impl ScratchDir {
    fn create(path: PathBuf) -> Outcome<Self> {
        fs::create_dir_all(&path)?;
        Ok(Self(path))
    }
}

impl Drop for ScratchDir {
    fn drop(&mut self) {
        let deadline = Instant::now() + Duration::from_secs(5);
        while let Err(e) = fs::remove_dir_all(&self.0) {
            if !self.0.exists() {
                return;
            }
            if Instant::now() >= deadline {
                report_cleanup_failure(format!("delete {}: {e}", self.0.display()));
                return;
            }
            thread::sleep(Duration::from_millis(50));
        }
    }
}

fn ms(duration: Duration) -> f64 {
    duration.as_secs_f64() * 1e3
}

/// `QueryProcessCycleTime` counts time-stamp-counter cycles.
fn cycles_per_ms() -> f64 {
    static RATE: OnceLock<f64> = OnceLock::new();
    *RATE.get_or_init(|| {
        let (start, first) = (Instant::now(), unsafe { _rdtsc() });
        thread::sleep(Duration::from_millis(100));
        (unsafe { _rdtsc() } - first) as f64 / ms(start.elapsed())
    })
}

fn this_thread_cpu_ms() -> f64 {
    let mut cycles = 0u64;
    unsafe { QueryThreadCycleTime(GetCurrentThread(), &mut cycles) };
    cycles as f64 / cycles_per_ms()
}

/// 100 ns units, the clock that process creation and exit times use.
fn filetime_ticks(ft: FILETIME) -> u64 {
    (u64::from(ft.dwHighDateTime) << 32) | u64::from(ft.dwLowDateTime)
}

fn now_ticks() -> u64 {
    let mut ft = FILETIME::default();
    unsafe { GetSystemTimePreciseAsFileTime(&mut ft) };
    filetime_ticks(ft)
}

/// Idle and total processor time of the whole machine since boot. Kernel time includes idle time.
fn machine_times() -> (u64, u64) {
    let mut times = [FILETIME::default(); 3];
    let [idle, kernel, user] = &mut times;
    unsafe { GetSystemTimes(idle, kernel, user) };
    let [idle, kernel, user] = times.map(filetime_ticks);
    (idle, kernel + user)
}

struct ProcessTimes {
    created: u64,
    exited: u64,
    cpu: u64,
}

fn process_times(process: HANDLE) -> ProcessTimes {
    let mut times = [FILETIME::default(); 4];
    let [created, exited, kernel, user] = &mut times;
    unsafe { GetProcessTimes(process, created, exited, kernel, user) };
    let [created, exited, kernel, user] = times.map(filetime_ticks);
    ProcessTimes {
        created,
        exited,
        cpu: kernel + user,
    }
}

#[derive(Default)]
struct TraceLog {
    runner_pid: AtomicU32,
    lost: AtomicU32,
    runs: Mutex<Vec<OwnedHandle>>,
}

/// Records the processes the runner starts, from the completion port of the bench-owned job. The
/// kernel pushes each start, so tracing adds no polling load. Windows moves tools of the Microsoft
/// Store package into the package's own job, so those never show up here.
struct ToolTrace {
    port: Arc<OwnedHandle>,
    log: Arc<TraceLog>,
}

impl ToolTrace {
    fn attach(job: &OwnedHandle) -> Outcome<Self> {
        let raw = unsafe { CreateIoCompletionPort(INVALID_HANDLE_VALUE, ptr::null_mut(), 0, 1) };
        let port = Arc::new(OwnedHandle::new(raw).ok_or("create completion port".to_string())?);
        let association = JOBOBJECT_ASSOCIATE_COMPLETION_PORT {
            CompletionKey: ptr::null_mut(),
            CompletionPort: port.raw(),
        };
        let ok = unsafe {
            SetInformationJobObject(
                job.raw(),
                JobObjectAssociateCompletionPortInformation,
                (&raw const association).cast::<c_void>(),
                size_of_val(&association) as u32,
            )
        };
        if ok == 0 {
            return Err("associate completion port".to_string().into());
        }

        let log = Arc::new(TraceLog::default());
        let trace = Self {
            port: Arc::clone(&port),
            log: Arc::clone(&log),
        };
        thread::spawn(move || {
            loop {
                let (mut message, mut key) = (0u32, 0usize);
                let mut detail: *mut OVERLAPPED = ptr::null_mut();
                let ok = unsafe {
                    GetQueuedCompletionStatus(
                        port.raw(),
                        &mut message,
                        &mut key,
                        &mut detail,
                        INFINITE,
                    )
                };
                if ok == 0 || message == TRACE_STOP {
                    return;
                }
                if message == JOB_OBJECT_MSG_NEW_PROCESS {
                    log.record(detail as usize as u32);
                }
            }
        });
        Ok(trace)
    }

    /// Creation and exit time of every tool run so far.
    fn spans(&self) -> Vec<(u64, u64)> {
        let Ok(runs) = self.log.runs.lock() else {
            return Vec::new();
        };
        runs.iter()
            .map(|process| {
                let times = process_times(process.raw());
                let exited = unsafe { WaitForSingleObject(process.raw(), 0) } == WAIT_OBJECT_0;
                (
                    times.created,
                    if exited { times.exited } else { now_ticks() },
                )
            })
            .collect()
    }
}

impl Drop for ToolTrace {
    fn drop(&mut self) {
        unsafe { PostQueuedCompletionStatus(self.port.raw(), TRACE_STOP, 0, ptr::null()) };
    }
}

impl TraceLog {
    fn record(&self, pid: u32) {
        if pid == self.runner_pid.load(Ordering::Acquire) {
            return;
        }
        let access =
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_INFORMATION | PROCESS_SYNCHRONIZE;
        let raw = unsafe { OpenProcess(access, 0, pid) };
        let image = match probe_process(pid) {
            RawProcessProbe::Alive { image_path } => image_path,
            _ => None,
        };
        let (Some(process), Some(image)) = (OwnedHandle::new(raw), image) else {
            self.lost.fetch_add(1, Ordering::Relaxed);
            return;
        };
        // Windows starts one console host per console tool. It is not a tool run.
        if !image.to_ascii_lowercase().ends_with("\\conhost.exe")
            && let Ok(mut runs) = self.runs.lock()
        {
            // Windows gives children of a high-priority process normal priority.
            unsafe { SetPriorityClass(process.raw(), HIGH_PRIORITY_CLASS) };
            runs.push(process);
        }
    }
}

/// Milliseconds of `window` in which at least one tool process existed. Parallel tools count once.
fn covered_ms(spans: &[(u64, u64)], window: (u64, u64)) -> f64 {
    let mut clipped: Vec<(u64, u64)> = spans
        .iter()
        .map(|&(start, end)| (start.max(window.0), end.min(window.1)))
        .filter(|(start, end)| start < end)
        .collect();
    clipped.sort_unstable();
    let (mut covered, mut frontier) = (0u64, 0u64);
    for (start, end) in clipped {
        covered += end.saturating_sub(start.max(frontier));
        frontier = frontier.max(end);
    }
    covered as f64 / 1e4
}

struct RunnerSpec {
    label: String,
    exe: PathBuf,
    fake_sleep_ms: u32,
}

/// A program that prints `bytes` of 64-byte lines, stored under a catalog name the runner can start.
struct Flood {
    kind: &'static str,
    tool: &'static str,
    flag: &'static str,
    bytes: usize,
}

const FLOODS: [Flood; 2] = [
    // `fake_tool.exe` issues one write per line.
    Flood {
        kind: "lines",
        tool: "clockres",
        flag: "--flood",
        bytes: 8 * 1024 * 1024,
    },
    // A copy of this bench writes 4 KiB at a time, as C stdio does when stdout is a pipe.
    Flood {
        kind: "blocks",
        tool: "strings",
        flag: EMIT_BLOCKS,
        bytes: 64 * 1024 * 1024,
    },
];

fn emit_blocks(total: usize) -> std::io::Result<()> {
    let block = b"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde\n".repeat(64);
    let mut out = std::io::stdout().lock();
    for _ in 0..total / block.len() {
        out.write_all(&block)?;
    }
    Ok(())
}

/// Programs that stand in for Sysinternals tools, under the names the runner looks for.
struct FakeTools {
    dir: ScratchDir,
}

impl FakeTools {
    fn create(fake_tool: &Path) -> Outcome<Self> {
        if !fake_tool.is_file() {
            return Err(format!(
                "{} not found. Build it with `cargo build --release --locked --example fake_tool`.",
                fake_tool.display()
            )
            .into());
        }
        let name = format!("syshub-{INSTANCE_PREFIX}-{}-0", std::process::id());
        let tools = Self {
            dir: ScratchDir::create(std::env::temp_dir().join(name))?,
        };
        tools.configure(0)?;
        let bench = std::env::current_exe()?;
        let no_args: &[&str] = &[];
        for (tool, source, args) in [
            ("pslist", fake_tool, no_args),
            ("psinfo", fake_tool, no_args),
            ("tcpvcon", fake_tool, no_args),
            ("clockres", fake_tool, no_args),
            ("strings", bench.as_path(), &[EMIT_BLOCKS, "0"]),
        ] {
            let exe = tools.exe(tool);
            fs::copy(source, &exe)?;
            // The first start of a new file pays for the antivirus scan. Pay it before the clock runs.
            Command::new(exe)
                .args(args)
                .stdout(Stdio::null())
                .status()?;
        }
        Ok(tools)
    }

    fn exe(&self, tool: &str) -> PathBuf {
        self.dir.0.join(tool).with_extension("exe")
    }

    fn configure(&self, sleep_ms: u32) -> Outcome {
        // The fake `psinfo` sleeps only on the first call that this file has counted.
        let _ = fs::remove_file(self.dir.0.join("psinfo_calls.txt"));
        let config = format!("sleep_ms={sleep_ms}\npsinfo_first_sleep_ms={sleep_ms}\n");
        Ok(fs::write(self.dir.0.join("fake_config.txt"), config)?)
    }

    /// Throughput of the generator when nothing but a plain pipe reader sits behind it.
    fn generator_mib_s(&self, flood: &Flood) -> Outcome<f64> {
        let start = Instant::now();
        let mut child = Command::new(self.exe(flood.tool))
            .args([flood.flag, &flood.bytes.to_string()])
            .creation_flags(HIGH_PRIORITY_CLASS)
            .stdout(Stdio::piped())
            .spawn()?;
        let mut buffer = vec![0u8; 64 * 1024];
        let mut received = 0usize;
        if let Some(mut stdout) = child.stdout.take() {
            loop {
                match stdout.read(&mut buffer)? {
                    0 => break,
                    n => received += n,
                }
            }
        }
        let seconds = start.elapsed().as_secs_f64();
        child.wait()?;
        if received != flood.bytes {
            return Err(format!("generator wrote {received} of {} bytes", flood.bytes).into());
        }
        Ok(received as f64 / MIB / seconds)
    }
}

#[derive(Clone, Copy)]
enum Tools<'a> {
    Installed,
    Fake(&'a FakeTools),
}

struct RunnerProcess {
    child: Child,
    trace: ToolTrace,
    quit_requested: bool,
    _alive: mpsc::Sender<()>,
    _app_data: ScratchDir,
}

impl RunnerProcess {
    fn handle(&self) -> HANDLE {
        self.child.as_raw_handle()
    }

    fn cpu_ms(&self) -> f64 {
        let mut cycles = 0u64;
        unsafe { QueryProcessCycleTime(self.handle(), &mut cycles) };
        cycles as f64 / cycles_per_ms()
    }

    fn memory(&self) -> MemoryCounters {
        let size = size_of::<MemoryCounters>() as u32;
        let mut counters = MemoryCounters {
            size,
            ..Default::default()
        };
        unsafe { K32GetProcessMemoryInfo(self.handle(), &mut counters, size) };
        counters
    }
}

impl Drop for RunnerProcess {
    fn drop(&mut self) {
        let grace = if self.quit_requested {
            QUIT_LIMIT_MS
        } else {
            0
        };
        if unsafe { WaitForSingleObject(self.handle(), grace) } != WAIT_OBJECT_0 {
            if self.quit_requested {
                report_cleanup_failure(format!("runner PID {} ignored app.quit", self.child.id()));
            }
            let _ = self.child.kill();
            let _ = self.child.wait();
        }
    }
}

struct Frame {
    at: Instant,
    line: Vec<u8>,
}

impl Frame {
    fn is_reply(&self) -> bool {
        self.line.starts_with(b"{\"re\":")
    }

    fn is_event(&self, kind: &str) -> bool {
        self.line
            .strip_prefix(b"{\"type\":\"")
            .and_then(|rest| rest.strip_prefix(kind.as_bytes()))
            .is_some_and(|rest| rest.starts_with(b"\""))
    }

    fn body(&self) -> Outcome<Value> {
        serde_json::from_slice(&self.line).map_err(|e| Stop::Fail(format!("bad frame: {e}")))
    }
}

#[derive(Default)]
struct StartTimes {
    connect_ms: f64,
    hello_ms: f64,
    cpu_ms: f64,
    cpu_ticks_ms: f64,
}

struct Session {
    pipe: BufReader<File>,
    inbox: VecDeque<Frame>,
    next_id: u64,
    hello: Frame,
    start: StartTimes,
    /// When `monitor.hardware` arrived. The runner sends it as soon as `psinfo` is parsed.
    hardware_at: Option<Instant>,
    process: RunnerProcess,
}

impl Session {
    fn start(spec: &RunnerSpec, tools: Tools) -> Outcome<Self> {
        static SEQUENCE: AtomicU32 = AtomicU32::new(0);
        let sequence = SEQUENCE.fetch_add(1, Ordering::Relaxed);
        let instance = format!("{INSTANCE_PREFIX}-{}-{sequence}", std::process::id());
        let identity = RunnerIdentity::current(Some(instance.clone()))?;
        let app_data = ScratchDir::create(identity.app_data_dir())?;
        // A fresh instance defaults to `autoAcceptEula: true`, which makes real tools write their
        // EULA key. The file must exist before the runner starts.
        let settings = match tools {
            Tools::Installed => json!({ "autoAcceptEula": false }),
            Tools::Fake(fakes) => {
                fakes.configure(spec.fake_sleep_ms)?;
                json!({ "autoAcceptEula": true, "customToolsDirectory": fakes.dir.0 })
            }
        };
        fs::write(app_data.0.join("settings.json"), settings.to_string())?;

        let job = Arc::new(create_kill_on_close_job()?);
        let trace = ToolTrace::attach(&job)?;
        let (alive, ended) = mpsc::channel::<()>();
        let pipe_name = identity.pipe_name();

        let spawned = Instant::now();
        let child = Command::new(&spec.exe)
            .args(["--instance", &instance, "--no-ui", "--no-tray"])
            .creation_flags(HIGH_PRIORITY_CLASS)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|e| format!("start {}: {e}", spec.exe.display()))?;
        let mut process = RunnerProcess {
            child,
            trace,
            quit_requested: false,
            _alive: alive,
            _app_data: app_data,
        };
        process
            .trace
            .log
            .runner_pid
            .store(process.child.id(), Ordering::Release);
        if unsafe { AssignProcessToJobObject(job.raw(), process.handle()) } == 0 {
            return Err("assign runner to job".to_string().into());
        }
        // Pipe reads block without a timeout. Killing the runner is what unblocks them.
        thread::spawn(move || {
            if ended.recv_timeout(SESSION_LIMIT) == Err(mpsc::RecvTimeoutError::Timeout) {
                terminate_job(&job, 1);
            }
        });

        let pipe = connect(&pipe_name, &mut process.child)?;
        let connect_ms = ms(spawned.elapsed());
        let mut session = Self {
            pipe: BufReader::with_capacity(256 * 1024, pipe),
            inbox: VecDeque::new(),
            next_id: 1,
            hello: Frame {
                at: spawned,
                line: Vec::new(),
            },
            start: StartTimes {
                connect_ms,
                ..Default::default()
            },
            hardware_at: None,
            process,
        };
        let (_, hello) =
            session.request("hello", json!({ "role": "client", "protocolVersion": 1 }))?;
        session.start.hello_ms = ms(hello.at - spawned);
        session.start.cpu_ms = session.process.cpu_ms();
        session.start.cpu_ticks_ms = process_times(session.process.handle()).cpu as f64 / 1e4;
        session.hello = hello;
        session.verify_tools(tools)?;
        Ok(session)
    }

    /// Stops before any tool can run if the runner did not take the seeded settings.
    fn verify_tools(&self, tools: Tools) -> Outcome {
        let state = self.hello.body()?;
        let accepts_eula = &state["data"]["settings"]["autoAcceptEula"];
        let directory = state["data"]["catalog"]["installInfo"]["toolsDirectory"]
            .as_str()
            .unwrap_or_default();
        let ok = match tools {
            Tools::Installed => accepts_eula == false,
            Tools::Fake(fakes) => Path::new(directory) == fakes.dir.0,
        };
        if ok {
            Ok(())
        } else {
            Err(format!(
                "runner ignored the seeded settings (autoAcceptEula={accepts_eula}, tools in '{directory}')"
            )
            .into())
        }
    }

    fn missing_tool(&self, tools: &[&str]) -> Outcome<Option<String>> {
        let state = self.hello.body()?;
        let catalog = state["data"]["catalog"]["tools"].as_array();
        let installed = |id: &str| {
            catalog.is_some_and(|all| {
                all.iter().any(|t| {
                    t["isInstalled"] == true
                        && t["id"].as_str().is_some_and(|x| x.eq_ignore_ascii_case(id))
                })
            })
        };
        Ok(tools
            .iter()
            .find(|id| !installed(id))
            .map(|id| id.to_string()))
    }

    fn read_frame(&mut self) -> Outcome<Frame> {
        let mut line = Vec::new();
        let n = self.pipe.read_until(b'\n', &mut line)?;
        let at = Instant::now();
        if n == 0 {
            return Err("runner closed the pipe".to_string().into());
        }
        Ok(Frame { at, line })
    }

    fn next_event(&mut self) -> Outcome<Frame> {
        match self.inbox.pop_front() {
            Some(frame) => Ok(frame),
            None => self.read_frame(),
        }
    }

    /// Returns the send time and the reply. Events that arrive first wait in the inbox.
    fn request(&mut self, kind: &str, data: Value) -> Outcome<(Instant, Frame)> {
        let id = self.next_id;
        self.next_id += 1;
        let line = format!("{}\n", json!({ "id": id, "type": kind, "data": data }));
        let sent = Instant::now();
        self.pipe.get_mut().write_all(line.as_bytes())?;
        loop {
            let frame = self.read_frame()?;
            if !frame.is_reply() {
                self.inbox.push_back(frame);
                continue;
            }
            let body = frame.body()?;
            if body["re"] != id || body["ok"] != true {
                return Err(format!("{kind} failed: {}", body["error"]).into());
            }
            return Ok((sent, frame));
        }
    }

    fn next_sample(&mut self, event: &str) -> Outcome<Frame> {
        loop {
            let frame = self.next_event()?;
            if frame.is_event(event) {
                return Ok(frame);
            }
            if frame.is_event("monitor.hardware") {
                self.hardware_at = Some(frame.at);
            } else if frame.is_event("monitor.status") {
                let status = &frame.body()?["data"];
                match status["state"].as_str() {
                    Some("ok") => {}
                    Some("missing_tool" | "eula_required") => {
                        return Err(Stop::Skip(status["message"].to_string()));
                    }
                    _ => return Err(format!("monitor reported {status}").into()),
                }
            }
        }
    }
}

impl Drop for Session {
    fn drop(&mut self) {
        let line = format!(
            "{}\n",
            json!({ "id": self.next_id, "type": "app.quit", "data": {} })
        );
        if self.pipe.get_mut().write_all(line.as_bytes()).is_ok() {
            self.process.quit_requested = true;
            while self.read_frame().is_ok() {}
        }
    }
}

fn connect(pipe_name: &str, child: &mut Child) -> Outcome<File> {
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        match OpenOptions::new().read(true).write(true).open(pipe_name) {
            Ok(pipe) => return Ok(pipe),
            Err(e) if Instant::now() >= deadline => return Err(format!("connect: {e}").into()),
            Err(_) => {
                if let Some(status) = child.try_wait()? {
                    return Err(format!("runner exited before it served the pipe: {status}").into());
                }
                thread::sleep(Duration::from_micros(250));
            }
        }
    }
}

struct Metric {
    name: String,
    samples: Vec<(u32, f64)>,
}

impl Metric {
    fn sorted(&self) -> Vec<f64> {
        let mut values: Vec<f64> = self.samples.iter().map(|&(_, v)| v).collect();
        values.sort_by(f64::total_cmp);
        values
    }

    /// One value per round, because calls inside a round share that round's noise.
    fn round_medians(&self) -> Vec<(u32, f64)> {
        self.samples
            .chunk_by(|a, b| a.0 == b.0)
            .map(|round| {
                let mut values: Vec<f64> = round.iter().map(|&(_, v)| v).collect();
                values.sort_by(f64::total_cmp);
                (round[0].0, percentile(&values, 0.5))
            })
            .collect()
    }
}

/// Nearest-rank percentile of an ascending series.
fn percentile(sorted: &[f64], p: f64) -> f64 {
    let rank = (p * sorted.len() as f64).ceil() as usize;
    sorted[rank.clamp(1, sorted.len()) - 1]
}

#[derive(Default)]
struct Recorder {
    round: u32,
    metrics: Vec<Metric>,
    frames: u64,
    rows: u64,
    bytes: u64,
    tool_runs: u64,
    errors: Vec<String>,
    skips: Vec<String>,
}

impl Recorder {
    fn add(&mut self, name: &str, value: f64) {
        let sample = (self.round, value);
        match self.metrics.iter_mut().find(|m| m.name == name) {
            Some(metric) => metric.samples.push(sample),
            None => self.metrics.push(Metric {
                name: name.to_string(),
                samples: vec![sample],
            }),
        }
    }

    fn count(&mut self, frame: &Frame, rows: usize) {
        self.frames += 1;
        self.rows += rows as u64;
        self.bytes += frame.line.len() as u64;
    }

    fn check(&mut self, ok: bool, message: impl FnOnce() -> String) {
        if !ok {
            self.errors
                .push(format!("round {}: {}", self.round, message()));
        }
    }
}

struct Bench {
    fakes: FakeTools,
}

fn cold_start(_: &Bench, spec: &RunnerSpec, out: &mut Recorder) -> Outcome {
    let session = Session::start(spec, Tools::Installed)?;
    out.add("connect_ms", session.start.connect_ms);
    out.add("hello_ms", session.start.hello_ms);
    out.add("cpu_ms", session.start.cpu_ms);
    out.add("cpu_getprocesstimes_ms", session.start.cpu_ticks_ms);
    let hello = session.hello.body()?;
    let tools = hello["data"]["catalog"]["tools"]
        .as_array()
        .map_or(0, Vec::len);
    out.check(tools > 0, || "hello listed no tools".to_string());
    out.count(&session.hello, tools);
    thread::sleep(IDLE_SETTLE);
    let memory = session.process.memory();
    out.add("idle_private_kib", memory.private_bytes as f64 / 1024.0);
    out.add("idle_working_set_kib", memory.working_set as f64 / 1024.0);
    Ok(())
}

fn discovery(_: &Bench, spec: &RunnerSpec, out: &mut Recorder) -> Outcome {
    let mut session = Session::start(spec, Tools::Installed)?;
    if session.hello.body()?["data"]["catalog"]["installInfo"]["isFound"] != true {
        return Err(Stop::Skip(
            "Sysinternals Suite is not installed".to_string(),
        ));
    }
    let expected = session.hello.body()?["data"]["catalog"]["tools"].clone();
    for _ in 0..RESCANS_PER_ROUND {
        let cpu = session.process.cpu_ms();
        let (sent, reply) = session.request("tools.rescan", json!({}))?;
        out.add("rescan_ms", ms(reply.at - sent));
        out.add("rescan_cpu_ms", session.process.cpu_ms() - cpu);
        let tools = reply.body()?["data"]["tools"].clone();
        out.check(tools == expected, || {
            "rescan changed the catalog".to_string()
        });
        out.count(&reply, tools.as_array().map_or(0, Vec::len));
        session.inbox.clear();
    }
    Ok(())
}

struct Section {
    name: &'static str,
    event: &'static str,
    tools: &'static [&'static str],
    fake_rows: usize,
    steady_ticks: usize,
}

const PROCESSES: Section = Section {
    name: "processes",
    event: "monitor.processes",
    tools: &["pslist", "PsInfo"],
    fake_rows: 3,
    // Ticks 1 and 2 reuse the cached tree and tick 3 refreshes it.
    steady_ticks: 3,
};

const CONNECTIONS: Section = Section {
    name: "connections",
    event: "monitor.endpoints",
    tools: &["tcpvcon"],
    fake_rows: 2,
    steady_ticks: 2,
};

fn monitor(spec: &RunnerSpec, out: &mut Recorder, section: &Section, tools: Tools) -> Outcome {
    let mut session = Session::start(spec, tools)?;
    if let Some(tool) = session.missing_tool(section.tools)? {
        return Err(Stop::Skip(format!("{tool} is not installed")));
    }

    let mut cpu = session.process.cpu_ms();
    let mut window_start = now_ticks();
    let (mut previous, _) = session.request(
        "monitor.set",
        json!({ "section": section.name, "paused": false }),
    )?;
    for tick in 0..=section.steady_ticks {
        let frame = session.next_sample(section.event)?;
        let window = (window_start, now_ticks());
        let cpu_now = session.process.cpu_ms();
        let spans = session.process.trace.spans();
        let elapsed_ms = ms(frame.at - previous);
        let data = frame.body()?["data"].take();
        let sample_ms = data["sampleDurationMs"].as_f64().unwrap_or(f64::NAN);

        let kind = match (tick, data["treeRefreshed"].as_bool()) {
            (0, _) => "first_",
            (_, Some(true)) => "tree_",
            (_, Some(false)) => "stats_",
            (_, None) => "",
        };
        if tick == 0 {
            let psinfo_ms = session.hardware_at.map(|at| ms(at - previous));
            out.add("first_frame_ms", elapsed_ms);
            if let Some(psinfo_ms) = psinfo_ms {
                out.add("first_psinfo_ms", psinfo_ms);
            }
            out.add(
                "first_rest_ms",
                elapsed_ms - sample_ms - psinfo_ms.unwrap_or(0.0),
            );
        } else {
            let follows_up = tick == 1 && section.name == PROCESSES.name;
            let interval = if follows_up { "followup_" } else { kind };
            out.add(&format!("{interval}interval_ms"), elapsed_ms);
        }
        out.add(&format!("{kind}sample_ms"), sample_ms);
        out.add(&format!("{kind}cpu_ms"), cpu_now - cpu);
        if !spans.is_empty() {
            let runs: Vec<(u64, u64)> = spans
                .iter()
                .copied()
                .filter(|&(start, _)| (window.0..window.1).contains(&start))
                .collect();
            let alive_ms = covered_ms(&runs, window);
            let total_ms: f64 = runs.iter().map(|&run| covered_ms(&[run], window)).sum();
            out.add(&format!("{kind}tool_runs"), runs.len() as f64);
            // Load stretches every tool alike, so this ratio moves only when the runner overlaps them.
            let serial_runs = runs.len() as f64 * alive_ms / total_ms.max(f64::MIN_POSITIVE);
            out.add(&format!("{kind}serial_tool_runs"), serial_runs);
            out.add(&format!("{kind}tools_alive_ms"), alive_ms);
        }

        let rows = data["rows"].as_array().map_or(0, Vec::len);
        let rows_ok = match tools {
            Tools::Fake(_) => rows == section.fake_rows,
            Tools::Installed => rows >= 20,
        };
        out.check(rows_ok, || format!("tick {tick} has {rows} rows"));
        if section.name == PROCESSES.name && matches!(tools, Tools::Installed) {
            out.add("rows", rows as f64);
            let has_cpu = data["systemCpuPercent"].is_number();
            out.check(has_cpu == (tick > 0), || {
                format!(
                    "tick {tick} systemCpuPercent is {}",
                    data["systemCpuPercent"]
                )
            });
        }
        out.count(&frame, rows);
        (previous, window_start, cpu) = (frame.at, window.1, cpu_now);
    }

    session.request("monitor.set", json!({ "section": "none" }))?;
    out.tool_runs += session.process.trace.spans().len() as u64;
    let lost = session.process.trace.log.lost.load(Ordering::Relaxed);
    out.check(lost == 0, || format!("tool trace lost {lost} processes"));
    Ok(())
}

fn rpc_roundtrip(_: &Bench, spec: &RunnerSpec, out: &mut Recorder) -> Outcome {
    let mut session = Session::start(spec, Tools::Installed)?;
    let cpu = session.process.cpu_ms();
    for _ in 0..RPCS_PER_ROUND {
        // With no session open this only looks up an empty map, so the pipe and the actor dominate.
        let (sent, reply) = session.request("monitor.inspect.cancel", json!({}))?;
        out.add("round_trip_us", ms(reply.at - sent) * 1e3);
        out.count(&reply, 0);
        out.check(reply.body()?["data"]["cancelled"] == false, || {
            "monitor.inspect.cancel found a session".to_string()
        });
    }
    let per_call = (session.process.cpu_ms() - cpu) * 1e3 / RPCS_PER_ROUND as f64;
    out.add("runner_cpu_us_per_call", per_call);
    Ok(())
}

fn stream_throughput(bench: &Bench, spec: &RunnerSpec, out: &mut Recorder) -> Outcome {
    let mut session = Session::start(spec, Tools::Fake(&bench.fakes))?;
    for flood in &FLOODS {
        let alone = bench.fakes.generator_mib_s(flood)?;
        let cpu = session.process.cpu_ms();
        let (sent, _) = session.request(
            "run.start",
            json!({
                "runId": flood.kind,
                "toolId": flood.tool,
                "arguments": format!("{} {}", flood.flag, flood.bytes),
            }),
        )?;
        // Frames stay unparsed until the run ends, so JSON parsing here cannot slow the stream.
        let mut frames = Vec::new();
        let client_cpu = this_thread_cpu_ms();
        let exit = loop {
            let frame = session.next_event()?;
            if frame.is_event("run.exit") {
                break frame;
            }
            if frame.is_event("run.output") {
                frames.push(frame);
            }
        };
        let client_cpu = this_thread_cpu_ms() - client_cpu;
        let seconds = (exit.at - sent).as_secs_f64();
        let mib = flood.bytes as f64 / MIB;
        let kind = flood.kind;
        out.add(&format!("{kind}_mib_s"), mib / seconds);
        out.add(
            &format!("{kind}_client_busy_percent"),
            client_cpu / (seconds * 10.0),
        );
        out.add(&format!("{kind}_generator_alone_mib_s"), alone);
        out.add(
            &format!("{kind}_cpu_ms_per_mib"),
            (session.process.cpu_ms() - cpu) / mib,
        );

        let mut received = 0usize;
        for (i, frame) in frames.iter().enumerate() {
            let data = &frame.body()?["data"];
            received += data["text"].as_str().map_or(0, str::len);
            out.check(data["seq"] == i as u64 + 1, || {
                format!("{kind} frame {} carries seq {}", i + 1, data["seq"])
            });
            out.count(frame, 0);
        }
        out.check(received == flood.bytes, || {
            format!("{kind} delivered {received} of {} bytes", flood.bytes)
        });
        out.check(exit.body()?["data"]["exitCode"] == 0, || {
            format!("{kind} generator failed")
        });
    }
    Ok(())
}

struct Scenario {
    name: &'static str,
    run: fn(&Bench, &RunnerSpec, &mut Recorder) -> Outcome,
}

const SCENARIOS: [Scenario; 8] = [
    Scenario {
        name: "cold_start",
        run: cold_start,
    },
    Scenario {
        name: "discovery",
        run: discovery,
    },
    Scenario {
        name: "monitor_processes_fake",
        run: |bench, spec, out| monitor(spec, out, &PROCESSES, Tools::Fake(&bench.fakes)),
    },
    Scenario {
        name: "monitor_processes_real",
        run: |_, spec, out| monitor(spec, out, &PROCESSES, Tools::Installed),
    },
    Scenario {
        name: "monitor_connections_fake",
        run: |bench, spec, out| monitor(spec, out, &CONNECTIONS, Tools::Fake(&bench.fakes)),
    },
    Scenario {
        name: "monitor_connections_real",
        run: |_, spec, out| monitor(spec, out, &CONNECTIONS, Tools::Installed),
    },
    Scenario {
        name: "rpc_roundtrip",
        run: rpc_roundtrip,
    },
    Scenario {
        name: "stream_throughput",
        run: stream_throughput,
    },
];

fn print_series(label: &str, recorder: &Recorder) {
    for metric in &recorder.metrics {
        let v = metric.sorted();
        let (min, max) = (v[0], v[v.len() - 1]);
        println!(
            "{label:<12} {:<30} {:>5} {min:>10.2} {:>10.2} {:>10.2} {max:>10.2} {:>10.2}",
            metric.name,
            v.len(),
            percentile(&v, 0.5),
            percentile(&v, 0.95),
            max - min
        );
    }
    println!(
        "{label:<12} work: frames={} rows={} bytes={} tool_runs={} errors={} skipped={}",
        recorder.frames,
        recorder.rows,
        recorder.bytes,
        recorder.tool_runs,
        recorder.errors.len(),
        recorder.skips.len()
    );
    if let Some(skip) = recorder.skips.first() {
        println!("{label:<12} SKIPPED {skip}");
    }
    for error in &recorder.errors {
        eprintln!("{label:<12} ERROR {error}");
    }
}

/// Differences between runs of the same round, so noise that lasts longer than a round cancels.
fn print_paired(base: (&str, &Recorder), other: (&str, &Recorder)) {
    println!(
        "{:<43} {:>10} {:>8} {:>10} {:>10} {:>12}",
        format!("{} minus {}, paired by round", other.0, base.0),
        "median",
        "%",
        "min",
        "max",
        "rounds lower"
    );
    for metric in &base.1.metrics {
        let Some(twin) = other.1.metrics.iter().find(|m| m.name == metric.name) else {
            continue;
        };
        let twin_rounds = twin.round_medians();
        let mut deltas: Vec<f64> = metric
            .round_medians()
            .iter()
            .filter_map(|&(round, a)| {
                let (_, b) = twin_rounds.iter().find(|(r, _)| *r == round)?;
                Some(b - a)
            })
            .collect();
        if deltas.is_empty() {
            continue;
        }
        deltas.sort_by(f64::total_cmp);
        let median = percentile(&deltas, 0.5);
        println!(
            "{:<43} {median:>10.2} {:>8.1} {:>10.2} {:>10.2} {:>12}",
            metric.name,
            median * 100.0 / percentile(&metric.sorted(), 0.5),
            deltas[0],
            deltas[deltas.len() - 1],
            format!(
                "{}/{}",
                deltas.iter().filter(|d| **d < 0.0).count(),
                deltas.len()
            )
        );
    }
}

fn rounded(value: f64) -> f64 {
    (value * 1e3).round() / 1e3
}

fn json_line(scenario: &str, spec: &RunnerSpec, rounds: u32, recorder: &Recorder) -> Value {
    let metrics: serde_json::Map<String, Value> = recorder
        .metrics
        .iter()
        .map(|metric| {
            let v = metric.sorted();
            let (min, max) = (v[0], v[v.len() - 1]);
            let round_medians = metric.round_medians();
            let round_medians: Vec<f64> = round_medians.iter().map(|&(_, m)| rounded(m)).collect();
            let summary = json!({
                "n": v.len(),
                "min": rounded(min),
                "median": rounded(percentile(&v, 0.5)),
                "p95": rounded(percentile(&v, 0.95)),
                "max": rounded(max),
                "range": rounded(max - min),
                "roundMedians": round_medians,
            });
            (metric.name.clone(), summary)
        })
        .collect();
    json!({
        "bench": "e2e_runner",
        "scenario": scenario,
        "runner": spec.label,
        "exeBytes": fs::metadata(&spec.exe).map(|m| m.len()).unwrap_or(0),
        "rounds": rounds,
        "errors": recorder.errors,
        "skipped": recorder.skips.len(),
        "work": {
            "frames": recorder.frames,
            "rows": recorder.rows,
            "bytes": recorder.bytes,
            "toolRuns": recorder.tool_runs,
        },
        "metrics": metrics,
    })
}

struct Options {
    runners: Vec<RunnerSpec>,
    scenarios: Vec<&'static Scenario>,
    rounds: u32,
    fake_tool: PathBuf,
    json_out: Option<PathBuf>,
}

const USAGE: &str = "usage: e2e_runner [[--fake-sleep-ms <n>] --runner <label>=<path>]... \
[--scenario <name>]... [--rounds <n>] [--fake-tool <path>] [--json-out <file>]
--fake-sleep-ms applies to every --runner after it";

fn parse_options() -> Result<Options, String> {
    let built = PathBuf::from(env!("CARGO_BIN_EXE_SysHub"));
    let mut options = Options {
        runners: Vec::new(),
        scenarios: Vec::new(),
        rounds: 10,
        fake_tool: built.with_file_name("examples").join("fake_tool.exe"),
        json_out: None,
    };
    let mut fake_sleep_ms = 100;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        let mut value = || args.next().ok_or_else(|| format!("{arg} needs a value"));
        let number = |text: String| text.parse::<u32>().map_err(|e| format!("'{text}': {e}"));
        match arg.as_str() {
            // `cargo bench` always appends this flag.
            "--bench" => {}
            "--runner" => {
                let text = value()?;
                let (label, path) = text
                    .split_once('=')
                    .ok_or_else(|| format!("--runner '{text}' is not <label>=<path>"))?;
                options.runners.push(RunnerSpec {
                    label: label.to_string(),
                    exe: fs::canonicalize(path).map_err(|e| format!("{path}: {e}"))?,
                    fake_sleep_ms,
                });
            }
            "--scenario" => {
                let name = value()?;
                let scenario = SCENARIOS.iter().find(|s| s.name == name).ok_or_else(|| {
                    let known: Vec<&str> = SCENARIOS.iter().map(|s| s.name).collect();
                    format!("unknown scenario '{name}', expected one of {known:?}")
                })?;
                options.scenarios.push(scenario);
            }
            "--rounds" => options.rounds = number(value()?)?.max(1),
            "--fake-sleep-ms" => fake_sleep_ms = number(value()?)?,
            "--fake-tool" => options.fake_tool = PathBuf::from(value()?),
            "--json-out" => options.json_out = Some(PathBuf::from(value()?)),
            other => return Err(format!("unknown argument '{other}'")),
        }
    }
    if options.runners.is_empty() {
        options.runners.push(RunnerSpec {
            label: "head".to_string(),
            exe: built,
            fake_sleep_ms,
        });
    }
    if options.scenarios.is_empty() {
        options.scenarios = SCENARIOS.iter().collect();
    }
    Ok(options)
}

/// Deletes directories of benches that were killed. The owner's PID is part of each name.
fn sweep_leftovers() {
    let local = std::env::var_os("LOCALAPPDATA").map(PathBuf::from);
    let roots = [
        (local, format!("SysHub-inst-{INSTANCE_PREFIX}-")),
        (
            Some(std::env::temp_dir()),
            format!("syshub-{INSTANCE_PREFIX}-"),
        ),
    ];
    for (root, prefix) in roots {
        let entries = root
            .and_then(|r| fs::read_dir(r).ok())
            .into_iter()
            .flatten();
        for entry in entries.flatten() {
            let name = entry.file_name().to_string_lossy().into_owned();
            let owner = name
                .strip_prefix(&prefix)
                .and_then(|rest| rest.split_once('-'))
                .and_then(|(pid, _)| pid.parse::<u32>().ok());
            if owner.is_some_and(|pid| probe_process(pid) == RawProcessProbe::Exited) {
                let _ = fs::remove_dir_all(entry.path());
            }
        }
    }
}

fn run(options: &Options) -> Outcome<(usize, String)> {
    let bench = Bench {
        fakes: FakeTools::create(&options.fake_tool)?,
    };
    // Unrecorded, so that no runner pays for the first antivirus scan of its exe in round 0.
    for spec in &options.runners {
        Session::start(spec, Tools::Installed)?;
    }

    let mut errors = 0;
    let mut json_lines = String::new();
    for scenario in &options.scenarios {
        let mut recorders: Vec<Recorder> = Vec::new();
        recorders.resize_with(options.runners.len(), Recorder::default);
        for round in 0..options.rounds {
            for (spec, recorder) in options.runners.iter().zip(&mut recorders) {
                recorder.round = round;
                let (idle, total) = machine_times();
                match (scenario.run)(&bench, spec, recorder) {
                    Ok(()) => {}
                    Err(Stop::Skip(reason)) => recorder.skips.push(reason),
                    Err(Stop::Fail(e)) => recorder.errors.push(format!("round {round}: {e}")),
                }
                let (idle_after, total_after) = machine_times();
                let idle_share = (idle_after - idle) as f64 / (total_after - total) as f64;
                recorder.add("machine_busy_percent", (1.0 - idle_share) * 100.0);
            }
        }

        println!(
            "\n== {}\n{:<12} {:<30} {:>5} {:>10} {:>10} {:>10} {:>10} {:>10}",
            scenario.name, "runner", "metric", "n", "min", "median", "p95", "max", "range"
        );
        for (spec, recorder) in options.runners.iter().zip(&recorders) {
            print_series(&spec.label, recorder);
            errors += recorder.errors.len();
            let line = json_line(scenario.name, spec, options.rounds, recorder);
            json_lines.push_str(&format!("{line}\n"));
        }
        for (spec, recorder) in options.runners.iter().zip(&recorders).skip(1) {
            let base = (options.runners[0].label.as_str(), &recorders[0]);
            print_paired(base, (&spec.label, recorder));
        }
    }
    Ok((errors, json_lines))
}

fn main() -> ExitCode {
    if let Some(total) = std::env::args().skip_while(|a| a != EMIT_BLOCKS).nth(1) {
        let done = total.parse().is_ok_and(|total| emit_blocks(total).is_ok());
        return if done {
            ExitCode::SUCCESS
        } else {
            ExitCode::FAILURE
        };
    }
    let options = match parse_options() {
        Ok(o) => o,
        Err(e) => {
            eprintln!("{e}\n{USAGE}");
            return ExitCode::from(2);
        }
    };
    sweep_leftovers();
    // Other builds on the machine would otherwise decide when the client, the runner, and the fake
    // tools get a processor. Installed tools of the Store package keep normal priority.
    unsafe { SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS) };
    let (mut errors, json_lines) = match run(&options) {
        Ok(done) => done,
        Err(Stop::Skip(e) | Stop::Fail(e)) => {
            eprintln!("ERROR {e}");
            (1, String::new())
        }
    };
    if let Some(path) = &options.json_out
        && let Err(e) = fs::write(path, &json_lines)
    {
        eprintln!("ERROR write {}: {e}", path.display());
        errors += 1;
    }
    println!("\n{json_lines}");
    if let Ok(failures) = CLEANUP_FAILURES.lock() {
        for failure in failures.iter() {
            eprintln!("ERROR cleanup: {failure}");
        }
        errors += failures.len();
    }
    println!("errors={errors}");
    if errors == 0 {
        ExitCode::SUCCESS
    } else {
        ExitCode::FAILURE
    }
}
