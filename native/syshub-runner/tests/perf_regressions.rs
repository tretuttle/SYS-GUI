use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;

use syshub_runner::core::encode_event_frame;
use syshub_runner::decode::decode_bytes;
use syshub_runner::monitor::ProcessMetricsState;
use syshub_runner::parse::{parse_pslist_stats, parse_pslist_tree, parse_tcpvcon_csv};

struct CountingAllocator;

#[global_allocator]
static ALLOCATOR: CountingAllocator = CountingAllocator;

thread_local! {
    static ALLOCATIONS: Cell<usize> = const { Cell::new(0) };
}

unsafe impl GlobalAlloc for CountingAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        ALLOCATIONS.set(ALLOCATIONS.get() + 1);
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        unsafe { System.dealloc(ptr, layout) }
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        ALLOCATIONS.set(ALLOCATIONS.get() + 1);
        unsafe { System.realloc(ptr, layout, new_size) }
    }
}

/// Heap allocations and reallocations that `run` makes on this thread.
fn allocations<T>(run: impl FnOnce() -> T) -> (T, usize) {
    let before = ALLOCATIONS.get();
    let output = run();
    (output, ALLOCATIONS.get() - before)
}

#[test]
fn decoding_complete_utf8_output_allocates_only_the_returned_string() {
    let text = "Name  Pid\nツール 4\n".repeat(1000);

    let (decoded, allocations) = allocations(|| decode_bytes(text.as_bytes()));

    assert_eq!(decoded, text);
    assert_eq!(allocations, 1);
}

const ROWS: usize = 407;
/// A parser fills at most two containers. Each is created once and may grow once.
const CONTAINER_ALLOCATIONS: usize = 4;

fn pslist_output(header: &str, last_columns: &str) -> String {
    let rows = (1..=ROWS).map(|pid| format!("worker{pid}  {pid}  8  4  120  {last_columns}\n"));
    format!("{header}\n{}", rows.collect::<String>())
}

fn pslist_stats_output() -> String {
    pslist_output(
        "Name Pid Pri Thd Hnd Priv CPU Time Elapsed Time",
        "2048  0:00:01.500  1:00:00.000",
    )
}

#[test]
fn pslist_stats_allocate_two_strings_per_row() {
    let output = pslist_stats_output();

    let (stats, allocations) = allocations(|| parse_pslist_stats(&output));

    assert_eq!(stats.len(), ROWS);
    // `name` and `cpu_time` are the only owned fields of a row.
    assert!(
        allocations <= 2 * ROWS + CONTAINER_ALLOCATIONS,
        "{allocations}"
    );
}

fn pslist_tree_output() -> String {
    pslist_output("Name Pid Pri Thd Hnd VM WS Priv", "9000  4096  2048")
}

#[test]
fn pslist_tree_allocates_one_string_per_row() {
    let output = pslist_tree_output();

    let (tree, allocations) = allocations(|| parse_pslist_tree(&output));

    assert_eq!(tree.len(), ROWS);
    // `name` is the only owned field of a row.
    assert!(allocations <= ROWS + CONTAINER_ALLOCATIONS, "{allocations}");
}

#[test]
fn repeated_tcpvcon_endpoint_lines_allocate_nothing() {
    let line = "TCP,worker,8,ESTABLISHED,192.0.2.1,198.51.100.1\n";
    let repeated = line.repeat(ROWS);

    let (_, once) = allocations(|| parse_tcpvcon_csv(line));
    let (endpoints, allocations) = allocations(|| parse_tcpvcon_csv(&repeated));

    assert_eq!(endpoints.rows.len(), 1);
    assert_eq!(endpoints.rows[0].count as usize, ROWS);
    assert_eq!(allocations, once);
}

#[test]
fn a_process_frame_allocates_only_its_output_buffer() {
    let stats = parse_pslist_stats(&pslist_stats_output());
    let event = ProcessMetricsState::new(16).ingest(&stats, None, String::new(), 0, 0);

    let (frame, allocations) = allocations(|| encode_event_frame("monitor.processes", &event));

    assert_eq!(frame.unwrap().matches("\"pid\":").count(), ROWS);
    // The buffer starts at 128 bytes. 15 doublings reach the 4 MiB frame cap.
    assert!(allocations <= 16, "{allocations}");
}

#[test]
fn a_process_tick_allocates_six_strings_per_row() {
    let output = pslist_stats_output();
    let tree = parse_pslist_tree(&pslist_tree_output());
    let mut state = ProcessMetricsState::new(16);
    let mut tick = |tree| {
        let stats = parse_pslist_stats(&decode_bytes(output.as_bytes()));
        let event = state.ingest(&stats, tree, String::new(), 0, 0);
        encode_event_frame("monitor.processes", &event).unwrap()
    };
    tick(Some(tree));

    let (frame, allocations) = allocations(|| tick(None));

    assert_eq!(frame.matches("\"workingSetKb\":4096").count(), ROWS);
    // The parser and the sent row each own `name` and `cpu_time`. The memory totals own a lower-case key
    // for each row and a label for each distinct name, and every name here is distinct.
    // 64 covers the text, the containers, and the output buffer.
    assert!(allocations <= 6 * ROWS + 64, "{allocations}");
}
