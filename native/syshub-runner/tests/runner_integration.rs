use std::fs;
use std::path::PathBuf;
use std::process::Command;
use std::sync::atomic::Ordering;
use std::sync::{Arc, Mutex, mpsc};
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{CloseHandle, HWND, STILL_ACTIVE};
use windows_sys::Win32::System::Threading::{
    GetExitCodeProcess, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_TERMINATE,
    TerminateProcess,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    FindWindowExW, GetWindowThreadProcessId, PostMessageW, WM_CLOSE,
};

use syshub_runner::launch::{
    format_cmd_exe_invocation, format_wt_terminal_parameters, resolve_cmd_exe,
};
use syshub_runner::pipe::{PipeClientConnection, PipeServer, PipeServerEvent};
use syshub_runner::protocol::PROTOCOL_VERSION;
use syshub_runner::supervise::{CancelSignal, Supervisor};
use syshub_runner::tray::TrayHost;
use syshub_runner::win32::{RunnerIdentity, from_wide_ptr, to_wide};

struct ChildGuard(Option<std::process::Child>);

impl ChildGuard {
    fn new(child: std::process::Child) -> Self {
        Self(Some(child))
    }

    fn id(&self) -> u32 {
        self.0.as_ref().expect("child").id()
    }

    fn try_wait(&mut self) -> std::io::Result<Option<std::process::ExitStatus>> {
        self.0.as_mut().expect("child").try_wait()
    }

    fn wait(mut self) -> std::io::Result<std::process::ExitStatus> {
        self.0.take().expect("child").wait()
    }
}

impl Drop for ChildGuard {
    fn drop(&mut self) {
        if let Some(mut child) = self.0.take() {
            let _ = child.kill();
            let _ = child.wait();
        }
    }
}

struct TempPathGuard(PathBuf);

impl TempPathGuard {
    fn new(path: PathBuf) -> Self {
        Self(path)
    }

    fn path(&self) -> &PathBuf {
        &self.0
    }
}

impl Drop for TempPathGuard {
    fn drop(&mut self) {
        if !self.0.exists() {
            return;
        }
        let deadline = Instant::now() + Duration::from_secs(3);
        let last_err = loop {
            let res = if self.0.is_dir() {
                fs::remove_dir_all(&self.0)
            } else {
                fs::remove_file(&self.0)
            };
            match res {
                Ok(()) => return,
                Err(_e) if !self.0.exists() => return,
                Err(e) => {
                    if Instant::now() >= deadline {
                        break e;
                    }
                    std::thread::sleep(Duration::from_millis(50));
                }
            }
        };
        if !std::thread::panicking() {
            panic!(
                "TempPathGuard failed to clean up '{}' after 3s retries: {last_err}",
                self.0.display()
            );
        }
    }
}

fn runner_exe_path() -> PathBuf {
    PathBuf::from(env!("CARGO_BIN_EXE_SysHub"))
}

fn spawn_fake_tools_runner(inst: &str) -> ChildGuard {
    let mut cmd = Command::new(runner_exe_path());
    cmd.args(["--instance", inst, "--no-ui"]);
    #[cfg(feature = "test-elevated-custom-dir")]
    {
        cmd.env("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR", "1");
    }
    ChildGuard::new(cmd.spawn().expect("spawn runner"))
}

fn fake_tool_exe_path() -> PathBuf {
    let runner = runner_exe_path();
    let profile_dir = runner.parent().expect("target profile dir");
    let candidate = profile_dir.join("examples").join("fake_tool.exe");
    assert!(
        candidate.is_file(),
        "examples/fake_tool.exe not found at {}; build with `cargo build --example fake_tool`",
        candidate.display()
    );
    candidate
}

fn unique_instance(tag: &str) -> String {
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap()
        .subsec_nanos();
    format!("{tag}-{}-{nanos}", std::process::id())
}

fn is_pid_alive(pid: u32) -> bool {
    let h = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    if h.is_null() {
        return false;
    }
    let mut code: u32 = 0;
    let ok = unsafe { GetExitCodeProcess(h, &mut code) };
    unsafe {
        CloseHandle(h);
    }
    ok != 0 && code == STILL_ACTIVE as u32
}

fn force_kill_pid(pid: u32) {
    let h = unsafe { OpenProcess(PROCESS_TERMINATE, 0, pid) };
    if !h.is_null() {
        unsafe {
            TerminateProcess(h, 1);
            CloseHandle(h);
        }
    }
}

fn find_top_level_window_for_pid(class_name: &str, target_pid: u32) -> Option<HWND> {
    let class_w = to_wide(class_name);
    let mut hwnd: HWND = std::ptr::null_mut();
    loop {
        hwnd = unsafe { FindWindowExW(std::ptr::null_mut(), hwnd, class_w.as_ptr(), std::ptr::null()) };
        if hwnd.is_null() {
            return None;
        }
        let mut pid: u32 = 0;
        unsafe {
            GetWindowThreadProcessId(hwnd, &mut pid);
        }
        if pid == target_pid {
            return Some(hwnd);
        }
    }
}

fn wait_for_top_level_window_for_pid(
    class_name: &str,
    target_pid: u32,
    timeout: Duration,
) -> Option<HWND> {
    let deadline = Instant::now() + timeout;
    loop {
        if let Some(hwnd) = find_top_level_window_for_pid(class_name, target_pid) {
            return Some(hwnd);
        }
        if Instant::now() >= deadline {
            return None;
        }
        std::thread::sleep(Duration::from_millis(25));
    }
}

fn connect_with_retry(pipe_name: &str, timeout: Duration) -> PipeClientConnection {
    let deadline = Instant::now() + timeout;
    loop {
        if let Ok(conn) = PipeClientConnection::connect(pipe_name, 300) {
            return conn;
        }
        assert!(
            Instant::now() < deadline,
            "timed out connecting to pipe {pipe_name}"
        );
        std::thread::sleep(Duration::from_millis(40));
    }
}

fn send_req_wait_reply(
    conn: &mut PipeClientConnection,
    id: u64,
    msg_type: &str,
    data: serde_json::Value,
    collected_events: &mut Vec<serde_json::Value>,
) -> serde_json::Value {
    let req = serde_json::json!({
        "id": id,
        "type": msg_type,
        "data": data,
    });
    conn.send_json_line(&req, 5000)
        .expect("send request to pipe");
    let deadline = Instant::now() + Duration::from_secs(15);
    loop {
        let rem = deadline
            .saturating_duration_since(Instant::now())
            .as_millis() as u32;
        assert!(rem > 0, "timed out waiting for reply to {msg_type} (id={id})");
        let msg = conn.read_json_line(rem).expect("read pipe message");
        if msg.get("re").and_then(|v| v.as_u64()) == Some(id) {
            return msg;
        }
        collected_events.push(msg);
    }
}

fn wait_for_event(
    conn: &mut PipeClientConnection,
    collected_events: &mut Vec<serde_json::Value>,
    event_type: &str,
    timeout: Duration,
) -> serde_json::Value {
    if let Some(pos) = collected_events
        .iter()
        .position(|e| e.get("type").and_then(|v| v.as_str()) == Some(event_type))
    {
        return collected_events.remove(pos);
    }
    let deadline = Instant::now() + timeout;
    loop {
        let rem = deadline
            .saturating_duration_since(Instant::now())
            .as_millis() as u32;
        assert!(rem > 0, "timed out waiting for event '{event_type}'");
        let msg = conn.read_json_line(rem).unwrap_or_else(|e| {
            panic!("read pipe event '{event_type}' failed with {rem}ms remaining: {e}")
        });
        if msg.get("type").and_then(|v| v.as_str()) == Some(event_type) {
            return msg;
        }
        collected_events.push(msg);
    }
}

#[test]
fn supervise_fake_tool_utf16_flood_and_grandchild_pipe_drain() {
    let sup = Supervisor::new().expect("Supervisor::new");
    let fake = fake_tool_exe_path();
    let cancel = CancelSignal::new().unwrap();

    let collected = Arc::new(Mutex::new(String::new()));
    let c1 = Arc::clone(&collected);
    let res = sup
        .run_streaming(
            &fake,
            "--utf16-no-bom \"SysHub UTF-16LE OK\"",
            None,
            Some(Duration::from_secs(5)),
            &cancel,
            move |_stream, text| {
                c1.lock().unwrap().push_str(&text);
            },
        )
        .expect("run utf16");
    assert_eq!(res.exit_code, 0);
    assert!(collected.lock().unwrap().contains("SysHub UTF-16LE OK"));

    let flood_bytes = Arc::new(Mutex::new(0usize));
    let fb = Arc::clone(&flood_bytes);
    let res = sup
        .run_streaming(
            &fake,
            "--flood 262144",
            None,
            Some(Duration::from_secs(10)),
            &cancel,
            move |_stream, text| {
                *fb.lock().unwrap() += text.len();
            },
        )
        .expect("run flood");
    assert_eq!(res.exit_code, 0);
    assert_eq!(*flood_bytes.lock().unwrap(), 262144);

    let pid_file = TempPathGuard::new(
        std::env::temp_dir().join(format!("syshub-gc-drain-{}.pid", std::process::id())),
    );
    let _ = fs::remove_file(pid_file.path());
    let start = Instant::now();
    let cap = sup
        .run_capture(
            &fake,
            &format!(
                "--fork-grandchild-and-exit 30000 \"{}\"",
                pid_file.path().display()
            ),
            None,
            Some(Duration::from_secs(15)),
            &cancel,
        )
        .expect("run fork-grandchild-and-exit");
    let elapsed = start.elapsed();
    assert_eq!(cap.exit_code, 0);
    assert!(
        elapsed < Duration::from_secs(6),
        "grandchild holding pipe hung capture for {elapsed:?}"
    );
    let gc_pid: u32 = fs::read_to_string(pid_file.path())
        .expect("read grandchild pid")
        .trim()
        .parse()
        .expect("parse grandchild pid");
    std::thread::sleep(Duration::from_millis(200));
    assert!(
        !is_pid_alive(gc_pid),
        "grandchild PID {gc_pid} survived run_job close!"
    );
}

#[test]
fn pipe_survives_25_rapid_connect_drop_cycles_and_malformed_json() {
    let inst = unique_instance("drops");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .spawn()
            .expect("spawn runner"),
    );

    let first = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    drop(first);

    for _ in 0..25 {
        if let Ok(c) = PipeClientConnection::connect(&identity.pipe_name(), 500) {
            drop(c);
        }
    }

    let mut bad_conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
    bad_conn
        .write_all_timeout(b"{not valid json\n", 2000)
        .expect("send malformed json");
    let err_reply = bad_conn.read_json_line(3000).expect("read invalid_json reply");
    assert_eq!(err_reply["ok"], false);
    assert_eq!(err_reply["error"]["code"], "invalid_json");
    drop(bad_conn);

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
    let mut events = Vec::new();
    let hello = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(hello["ok"], true);
    assert_eq!(hello["data"]["protocolVersion"], PROTOCOL_VERSION);

    eprintln!("PIPE_RESILIENCE_PROOF: 25_connect_drops=ok malformed_json_flushed=ok healthy_hello=ok");

    let _ = send_req_wait_reply(&mut conn, 2, "app.quit", serde_json::json!({}), &mut events);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
}

#[test]
fn wm_close_terminates_runner_cleanly_within_2s() {
    let inst = unique_instance("wmclose");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let mut runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .spawn()
            .expect("spawn runner"),
    );
    let pid = runner.id();

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let hello = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(hello["ok"], true);
    drop(conn);

    let class_name = format!("SysHubTrayHostClass_{inst}");
    let hwnd = wait_for_top_level_window_for_pid(&class_name, pid, Duration::from_secs(3))
        .expect("could not find top-level tray window for Runner PID");

    let start = Instant::now();
    unsafe {
        PostMessageW(hwnd, WM_CLOSE, 0, 0);
    }

    let deadline = Instant::now() + Duration::from_secs(2);
    let mut exited = None;
    while Instant::now() < deadline {
        if let Some(st) = runner.try_wait().expect("try_wait") {
            exited = Some(st);
            break;
        }
        std::thread::sleep(Duration::from_millis(30));
    }

    let status = exited.expect("Runner did not exit within 2s after WM_CLOSE!");
    let ms = start.elapsed().as_millis();
    assert!(status.success(), "expected exit 0 after WM_CLOSE, got {status}");
    let _ = runner.wait();

    eprintln!("WM_CLOSE_PROOF: pid={pid} hwnd=0x{:x} exited_0_in_ms={ms}", hwnd as usize);
}

#[test]
fn stalled_client_flood_delivers_all_contiguous_seq_strictly_before_run_exit() {
    let inst = unique_instance("flood");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-flood-tools-{inst}")));
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_dir.path());
    fs::create_dir_all(fake_dir.path()).unwrap();
    fs::copy(fake_tool_exe_path(), fake_dir.path().join("clockres.exe")).unwrap();

    let runner = spawn_fake_tools_runner(&inst);

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let p = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_dir.path().to_string_lossy()
        }),
        &mut events,
    );
    assert_eq!(p["ok"], true);

    const FLOOD_BYTES: usize = 1_572_864;
    let r = send_req_wait_reply(
        &mut conn,
        3,
        "run.start",
        serde_json::json!({
            "runId": "flood-1",
            "toolId": "Clockres",
            "arguments": format!("--flood {FLOOD_BYTES}")
        }),
        &mut events,
    );
    assert_eq!(r["ok"], true);

    std::thread::sleep(Duration::from_millis(400));

    let mut total_bytes = 0usize;
    let mut expected_seq = 1u64;
    let mut frame_count = 0u64;
    let mut saw_exit = false;
    let mut output_after_exit = 0usize;

    let deadline = Instant::now() + Duration::from_secs(20);
    while Instant::now() < deadline {
        let ev = if !events.is_empty() {
            events.remove(0)
        } else {
            match conn.read_json_line(if saw_exit { 250 } else { 5000 }) {
                Ok(v) => v,
                Err(_) if saw_exit => break,
                Err(e) => panic!("error reading flood stream before exit: {e}"),
            }
        };

        if ev["type"] == "run.output" && ev["data"]["runId"] == "flood-1" {
            if saw_exit {
                output_after_exit += 1;
            }
            let seq = ev["data"]["seq"].as_u64().expect("run.output seq");
            assert_eq!(seq, expected_seq, "non-contiguous seq (dropped/reordered frame!)");
            expected_seq += 1;
            frame_count += 1;
            total_bytes += ev["data"]["text"].as_str().unwrap_or_default().len();
            if frame_count <= 4 {
                std::thread::sleep(Duration::from_millis(40));
            }
        } else if ev["type"] == "run.exit" && ev["data"]["runId"] == "flood-1" {
            assert!(!saw_exit, "duplicate run.exit received!");
            assert_eq!(ev["data"]["exitCode"], 0);
            saw_exit = true;
        }
    }

    assert!(saw_exit, "never received run.exit for flood-1");
    assert_eq!(output_after_exit, 0, "received run.output AFTER run.exit!");
    assert_eq!(
        total_bytes, FLOOD_BYTES,
        "dropped output bytes under backpressure: got {total_bytes} vs {FLOOD_BYTES}"
    );

    eprintln!(
        "BACKPRESSURE_FLOOD_PROOF: bytes={total_bytes}/{FLOOD_BYTES} frames={frame_count} contiguous_seq=1..={} output_after_exit=0",
        expected_seq - 1
    );

    let _ = send_req_wait_reply(&mut conn, 4, "app.quit", serde_json::json!({}), &mut events);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
}

#[test]
fn interrupting_psinfo_recovers_hardware_and_hello_caches_it() {
    let inst = unique_instance("psinfo-rec");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-psinfo-tools-{inst}")));
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_dir.path());
    fs::create_dir_all(fake_dir.path()).unwrap();

    fs::copy(fake_tool_exe_path(), fake_dir.path().join("psinfo.exe")).unwrap();
    fs::copy(fake_tool_exe_path(), fake_dir.path().join("pslist.exe")).unwrap();
    fs::copy(fake_tool_exe_path(), fake_dir.path().join("tcpvcon.exe")).unwrap();
    fs::write(
        fake_dir.path().join("fake_config.txt"),
        "sleep_ms=0\npsinfo_first_sleep_ms=2500\n",
    )
    .unwrap();

    let runner = spawn_fake_tools_runner(&inst);

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);
    assert_eq!(h["data"]["acquireActive"], false);

    let p = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({ "customToolsDirectory": fake_dir.path().to_string_lossy() }),
        &mut events,
    );
    assert_eq!(p["ok"], true);

    let _ = send_req_wait_reply(
        &mut conn,
        3,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": false }),
        &mut events,
    );
    std::thread::sleep(Duration::from_millis(250));

    let _ = send_req_wait_reply(
        &mut conn,
        4,
        "monitor.set",
        serde_json::json!({ "section": "connections", "paused": false }),
        &mut events,
    );
    let _ep = wait_for_event(&mut conn, &mut events, "monitor.endpoints", Duration::from_secs(8));

    let _ = send_req_wait_reply(
        &mut conn,
        5,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": false }),
        &mut events,
    );
    let hw_ev = wait_for_event(&mut conn, &mut events, "monitor.hardware", Duration::from_secs(8));
    assert_eq!(hw_ev["data"]["physicalMemoryMb"], 32768);
    assert_eq!(hw_ev["data"]["logicalCores"], 8);

    let stop_null = send_req_wait_reply(
        &mut conn,
        6,
        "monitor.set",
        serde_json::json!({ "section": null, "paused": false }),
        &mut events,
    );
    assert_eq!(stop_null["ok"], true);

    let mut conn2 = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
    let mut events2 = Vec::new();
    let h2 = send_req_wait_reply(
        &mut conn2,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events2,
    );
    assert_eq!(h2["ok"], true);
    assert_eq!(h2["data"]["hardware"]["physicalMemoryMb"], 32768);
    assert_eq!(h2["data"]["hardware"]["logicalCores"], 8);
    assert_eq!(h2["data"]["acquireActive"], false);

    eprintln!("PSINFO_RECOVERY_AND_HELLO_CACHE_PROOF: recovered_mb=32768 cached_in_hello=true section_null_stop=ok");

    let _ = send_req_wait_reply(&mut conn2, 2, "app.quit", serde_json::json!({}), &mut events2);
    drop(conn2);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
}

#[test]
fn duplicate_run_id_rejected_busy_and_cancel_emits_single_exit() {
    let inst = unique_instance("runbusy");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-busy-tools-{inst}")));
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_dir.path());
    fs::create_dir_all(fake_dir.path()).unwrap();
    fs::copy(fake_tool_exe_path(), fake_dir.path().join("clockres.exe")).unwrap();

    let runner = spawn_fake_tools_runner(&inst);

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let _ = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_dir.path().to_string_lossy()
        }),
        &mut events,
    );

    let r1 = send_req_wait_reply(
        &mut conn,
        3,
        "run.start",
        serde_json::json!({ "runId": "dup-run", "toolId": "Clockres", "arguments": "--sleep 30000" }),
        &mut events,
    );
    assert_eq!(r1["ok"], true);

    let r2 = send_req_wait_reply(
        &mut conn,
        4,
        "run.start",
        serde_json::json!({ "runId": "dup-run", "toolId": "Clockres", "arguments": "--sleep 100" }),
        &mut events,
    );
    assert_eq!(r2["ok"], false);
    assert_eq!(r2["error"]["code"], "busy");

    let c1 = send_req_wait_reply(
        &mut conn,
        5,
        "run.cancel",
        serde_json::json!({ "runId": "dup-run" }),
        &mut events,
    );
    assert_eq!(c1["ok"], true);
    assert_eq!(c1["data"]["cancelled"], true);

    let exit_ev = wait_for_event(&mut conn, &mut events, "run.exit", Duration::from_secs(15));
    assert_eq!(exit_ev["data"]["runId"], "dup-run");
    assert_eq!(exit_ev["data"]["cancelled"], true);

    let extra = conn.read_json_line(300);
    assert!(
        extra.is_err() || extra.as_ref().unwrap()["type"] != "run.exit",
        "unexpected duplicate run.exit: {extra:?}"
    );

    let r3 = send_req_wait_reply(
        &mut conn,
        6,
        "run.start",
        serde_json::json!({ "runId": "dup-run", "toolId": "Clockres", "arguments": "--sleep 10" }),
        &mut events,
    );
    assert_eq!(r3["ok"], true);
    let exit_ev2 = wait_for_event(&mut conn, &mut events, "run.exit", Duration::from_secs(15));
    assert_eq!(exit_ev2["data"]["runId"], "dup-run");
    assert_eq!(exit_ev2["data"]["exitCode"], 0);

    eprintln!("RUN_BUSY_AND_CANCEL_PROOF: duplicate_code=busy single_cancel_exit=true reuse_after_exit=ok");

    let _ = send_req_wait_reply(&mut conn, 7, "app.quit", serde_json::json!({}), &mut events);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
}

#[test]
fn live_protocol_smoke_and_ui_role_pid_enforcement() {
    let inst = unique_instance("proto");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .spawn()
            .expect("spawn SysHub runner"),
    );

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();

    let bad_ui = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "ui", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(bad_ui["ok"], false);
    assert_eq!(bad_ui["error"]["code"], "unauthorized_role");

    let hello = send_req_wait_reply(
        &mut conn,
        2,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(hello["ok"], true);
    assert_eq!(hello["data"]["protocolVersion"], PROTOCOL_VERSION);
    let is_found = hello["data"]["catalog"]["installInfo"]["isFound"]
        .as_bool()
        .unwrap_or(false);
    if !is_found && std::env::var_os("SYSHUB_REQUIRE_LIVE_SUITE").is_none() {
        eprintln!("SKIPPED: Sysinternals Suite not installed on this host");
        let _ = send_req_wait_reply(&mut conn, 99, "app.quit", serde_json::json!({}), &mut events);
        drop(conn);
        let st = runner.wait().expect("wait runner");
        assert!(st.success(), "runner exit status: {st}");
        return;
    }

    let tools_count = hello["data"]["catalog"]["tools"]
        .as_array()
        .map(Vec::len)
        .unwrap_or(0);
    assert!(
        tools_count >= 70,
        "expected >=70 Sysinternals tools, got {tools_count}"
    );

    let r = send_req_wait_reply(
        &mut conn,
        3,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": false }),
        &mut events,
    );
    assert_eq!(r["ok"], true);

    let proc_ev = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.processes",
        Duration::from_secs(12),
    );
    let proc_rows = proc_ev["data"]["rows"].as_array().expect("process rows");
    assert!(proc_rows.len() >= 30);
    let d0 = proc_rows.iter().filter(|r| r["depth"] == 0).count();
    let d1 = proc_rows.iter().filter(|r| r["depth"] == 1).count();
    let d2 = proc_rows
        .iter()
        .filter(|r| r["depth"].as_u64().unwrap_or(0) >= 2)
        .count();
    let proc_ms = proc_ev["data"]["sampleDurationMs"].as_u64().unwrap_or(0);
    assert!(d0 > 0 && d1 > 0, "expected tree depth hierarchy");

    let r = send_req_wait_reply(
        &mut conn,
        4,
        "monitor.set",
        serde_json::json!({ "section": "connections", "paused": false }),
        &mut events,
    );
    assert_eq!(r["ok"], true);

    let ep_ev = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.endpoints",
        Duration::from_secs(12),
    );
    let total_raw = ep_ev["data"]["totalRawRows"].as_u64().unwrap_or(0) as usize;
    let ipv6_raw = ep_ev["data"]["ipv6RawRows"].as_u64().unwrap_or(0) as usize;
    let ep_rows = ep_ev["data"]["rows"].as_array().expect("endpoint rows");
    let sum_counts: usize = ep_rows
        .iter()
        .map(|r| r["count"].as_u64().unwrap_or(0) as usize)
        .sum();
    assert_eq!(sum_counts, total_raw);
    assert!(ipv6_raw > 0, "expected live IPv6 rows from tcpvcon");

    let _ = send_req_wait_reply(
        &mut conn,
        5,
        "monitor.set",
        serde_json::json!({ "section": "none", "paused": false }),
        &mut events,
    );

    let run_psinfo = send_req_wait_reply(
        &mut conn,
        6,
        "run.start",
        serde_json::json!({ "runId": "r-psinfo", "toolId": "PsInfo", "arguments": "-nobanner" }),
        &mut events,
    );
    assert_eq!(run_psinfo["ok"], true);
    let mut psinfo_out = String::new();
    let mut psinfo_seq = 1u64;
    let deadline = Instant::now() + Duration::from_secs(12);
    loop {
        assert!(Instant::now() < deadline, "timed out waiting for PsInfo exit");
        let ev = if !events.is_empty() {
            events.remove(0)
        } else {
            conn.read_json_line(3000).expect("read psinfo event")
        };
        if ev["type"] == "run.output" && ev["data"]["runId"] == "r-psinfo" {
            assert_eq!(ev["data"]["seq"], psinfo_seq);
            psinfo_seq += 1;
            psinfo_out.push_str(ev["data"]["text"].as_str().unwrap_or_default());
        } else if ev["type"] == "run.exit" && ev["data"]["runId"] == "r-psinfo" {
            assert_eq!(ev["data"]["exitCode"], 0);
            break;
        }
    }
    assert!(
        psinfo_out.contains("Physical memory"),
        "expected decoded UTF-16LE PsInfo output, got: {psinfo_out}"
    );

    let run_clockres = send_req_wait_reply(
        &mut conn,
        7,
        "run.start",
        serde_json::json!({ "runId": "r-clockres", "toolId": "Clockres", "arguments": "-nobanner" }),
        &mut events,
    );
    assert_eq!(run_clockres["ok"], true);
    let mut clock_out = String::new();
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        assert!(Instant::now() < deadline, "timed out waiting for Clockres exit");
        let ev = if !events.is_empty() {
            events.remove(0)
        } else {
            conn.read_json_line(3000).expect("read clockres event")
        };
        if ev["type"] == "run.output" && ev["data"]["runId"] == "r-clockres" {
            clock_out.push_str(ev["data"]["text"].as_str().unwrap_or_default());
        } else if ev["type"] == "run.exit" && ev["data"]["runId"] == "r-clockres" {
            assert_eq!(ev["data"]["exitCode"], 0);
            break;
        }
    }
    assert!(
        clock_out.to_ascii_lowercase().contains("timer interval"),
        "expected Clockres output, got: {clock_out}"
    );

    let pin_rep = send_req_wait_reply(
        &mut conn,
        8,
        "pin.set",
        serde_json::json!({ "toolId": "Clockres", "pinned": true }),
        &mut events,
    );
    assert_eq!(pin_rep["ok"], true);
    let rescan_rep =
        send_req_wait_reply(&mut conn, 9, "tools.rescan", serde_json::json!({}), &mut events);
    assert_eq!(rescan_rep["ok"], true);

    eprintln!(
        "LIVE_PROTOCOL_PROOF: tools={tools_count} procs={} (d0={d0},d1={d1},d2+={d2}) proc_ms={proc_ms} endpoints_raw={total_raw} ipv6_raw={ipv6_raw} endpoints_agg={}",
        proc_rows.len(),
        ep_rows.len()
    );

    let q = send_req_wait_reply(&mut conn, 10, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);

    let status = runner.wait().expect("wait runner exit");
    assert!(status.success(), "runner exit status: {status}");
}

#[test]
fn single_flight_proof_with_slow_3s_fake_sampler() {
    let inst = unique_instance("sf");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_tools_dir =
        TempPathGuard::new(std::env::temp_dir().join(format!("syshub-sf-tools-{inst}")));
    let lock_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-sf-locks-{inst}")));
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_tools_dir.path());
    let _ = fs::remove_dir_all(lock_dir.path());
    fs::create_dir_all(fake_tools_dir.path()).unwrap();
    fs::create_dir_all(lock_dir.path()).unwrap();

    fs::copy(fake_tool_exe_path(), fake_tools_dir.path().join("pslist.exe")).unwrap();
    fs::write(
        fake_tools_dir.path().join("fake_config.txt"),
        format!("sleep_ms=3000\nlock_dir={}\n", lock_dir.path().display()),
    )
    .unwrap();

    let runner = spawn_fake_tools_runner(&inst);

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let patch = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({ "customToolsDirectory": fake_tools_dir.path().to_string_lossy() }),
        &mut events,
    );
    assert_eq!(patch["ok"], true);

    let _ = send_req_wait_reply(
        &mut conn,
        3,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": false }),
        &mut events,
    );
    for seq in 4..9 {
        std::thread::sleep(Duration::from_millis(250));
        let _ =
            send_req_wait_reply(&mut conn, seq, "monitor.refresh", serde_json::json!({}), &mut events);
    }

    let ev = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.processes",
        Duration::from_secs(15),
    );
    let sample_ms = ev["data"]["sampleDurationMs"].as_u64().unwrap_or(0);
    let interval_ms = ev["data"]["intervalMs"].as_u64().unwrap_or(0);
    assert!(
        sample_ms >= 2800,
        "expected slow sample >=2800ms, got {sample_ms}"
    );
    assert_eq!(interval_ms, 5000, "slow sample (>1s) must auto-backoff to 5000ms");

    let peak: usize = fs::read_to_string(lock_dir.path().join("peak.txt"))
        .expect("peak.txt")
        .trim()
        .parse()
        .expect("parse peak");
    assert_eq!(peak, 1, "single-flight violated! peak concurrent samplers = {peak}");

    eprintln!(
        "SINGLE_FLIGHT_PROOF: peak_concurrent={peak} sample_ms={sample_ms} backoff_interval_ms={interval_ms}"
    );

    let _ = send_req_wait_reply(&mut conn, 20, "app.quit", serde_json::json!({}), &mut events);
    drop(conn);
    let _ = runner.wait();
}

#[test]
fn zero_orphan_hard_kill_proof_kills_cli_tree_preserves_detached_gui() {
    let inst = unique_instance("orphans");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_tools_dir =
        TempPathGuard::new(std::env::temp_dir().join(format!("syshub-orphan-tools-{inst}")));
    let pids_file =
        TempPathGuard::new(std::env::temp_dir().join(format!("syshub-orphan-pids-{inst}.txt")));
    let detached_pid_file = TempPathGuard::new(
        std::env::temp_dir().join(format!("syshub-detached-gui-{inst}.pid")),
    );
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_tools_dir.path());
    let _ = fs::remove_file(pids_file.path());
    let _ = fs::remove_file(detached_pid_file.path());
    fs::create_dir_all(fake_tools_dir.path()).unwrap();

    fs::copy(fake_tool_exe_path(), fake_tools_dir.path().join("clockres.exe")).unwrap();
    fs::copy(fake_tool_exe_path(), fake_tools_dir.path().join("procexp.exe")).unwrap();

    let runner = spawn_fake_tools_runner(&inst);
    let runner_pid = runner.id();

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let p = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_tools_dir.path().to_string_lossy()
        }),
        &mut events,
    );
    assert_eq!(p["ok"], true);

    let r_cli = send_req_wait_reply(
        &mut conn,
        3,
        "run.start",
        serde_json::json!({
            "runId": "orphan-cli",
            "toolId": "Clockres",
            "arguments": format!("--fork-grandchild-and-stay 60000 \"{}\"", pids_file.path().display())
        }),
        &mut events,
    );
    assert_eq!(r_cli["ok"], true);

    let r_gui = send_req_wait_reply(
        &mut conn,
        4,
        "tool.launch",
        serde_json::json!({
            "toolId": "procexp",
            "arguments": format!("--pid-file \"{}\" --sleep 60000", detached_pid_file.path().display())
        }),
        &mut events,
    );
    assert_eq!(r_gui["ok"], true);

    let deadline = Instant::now() + Duration::from_secs(8);
    while (!pids_file.path().is_file() || !detached_pid_file.path().is_file())
        && Instant::now() < deadline
    {
        std::thread::sleep(Duration::from_millis(50));
    }
    let cli_pids_text = fs::read_to_string(pids_file.path()).expect("cli pids file");
    let parts: Vec<u32> = cli_pids_text
        .trim()
        .split(',')
        .map(|s| s.parse::<u32>().unwrap())
        .collect();
    let (cli_pid, grandchild_pid) = (parts[0], parts[1]);
    let detached_gui_pid: u32 = fs::read_to_string(detached_pid_file.path())
        .expect("detached gui pid file")
        .trim()
        .parse()
        .unwrap();

    assert!(is_pid_alive(runner_pid), "runner must be alive");
    assert!(is_pid_alive(cli_pid), "hidden CLI must be alive");
    assert!(is_pid_alive(grandchild_pid), "grandchild must be alive");
    assert!(is_pid_alive(detached_gui_pid), "detached GUI must be alive");

    drop(conn);

    let tk = Command::new("taskkill")
        .args(["/F", "/PID", &runner_pid.to_string()])
        .output()
        .expect("run taskkill");
    assert!(tk.status.success(), "taskkill failed: {:?}", tk);
    let _ = runner.wait();

    let kill_deadline = Instant::now() + Duration::from_secs(2);
    while (is_pid_alive(cli_pid) || is_pid_alive(grandchild_pid)) && Instant::now() < kill_deadline
    {
        std::thread::sleep(Duration::from_millis(50));
    }
    assert!(!is_pid_alive(cli_pid), "hidden CLI PID {cli_pid} leaked as orphan!");
    assert!(
        !is_pid_alive(grandchild_pid),
        "grandchild PID {grandchild_pid} leaked as orphan!"
    );
    assert!(
        is_pid_alive(detached_gui_pid),
        "detached GUI PID {detached_gui_pid} was wrongly killed when Runner died!"
    );

    eprintln!(
        "ZERO_ORPHAN_PROOF: runner={runner_pid} killed -> cli={cli_pid} DEAD, grandchild={grandchild_pid} DEAD, detached_gui={detached_gui_pid} SURVIVED"
    );

    force_kill_pid(detached_gui_pid);
    let cleanup_deadline = Instant::now() + Duration::from_secs(2);
    while is_pid_alive(detached_gui_pid) && Instant::now() < cleanup_deadline {
        std::thread::sleep(Duration::from_millis(25));
    }
}

#[test]
fn single_instance_ten_simultaneous_launches_leaves_one_survivor() {
    let inst = unique_instance("si");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let exe = runner_exe_path();
    let mut children: Vec<std::process::Child> = (0..10)
        .map(|_| {
            Command::new(&exe)
                .args(["--instance", &inst, "--no-ui"])
                .spawn()
                .expect("spawn concurrent SysHub")
        })
        .collect();

    let deadline = Instant::now() + Duration::from_secs(8);
    let mut exited_ok = 0usize;
    let mut exited_bad = 0usize;

    loop {
        let mut alive = Vec::new();
        for mut ch in children {
            match ch.try_wait().expect("try_wait") {
                Some(st) => {
                    if st.success() {
                        exited_ok += 1;
                    } else {
                        exited_bad += 1;
                    }
                }
                None => alive.push(ch),
            }
        }
        children = alive;
        if children.len() == 1 && exited_ok == 9 {
            break;
        }
        if Instant::now() >= deadline {
            break;
        }
        std::thread::sleep(Duration::from_millis(60));
    }

    assert_eq!(exited_bad, 0, "no secondary instance should exit non-zero");
    assert_eq!(exited_ok, 9, "expected exactly 9 secondary instances to exit 0");
    assert_eq!(children.len(), 1, "expected exactly 1 primary survivor");

    let survivor_pid = children[0].id();
    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "activator", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);
    assert_eq!(h["data"]["runnerPid"], survivor_pid);

    let q = send_req_wait_reply(&mut conn, 2, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);

    let st = children[0].wait().expect("wait survivor");
    assert!(st.success(), "survivor exit status: {st}");

    eprintln!(
        "SINGLE_INSTANCE_PROOF: spawned=10 exited_0={exited_ok} survivor_pid={survivor_pid} clean_quit=true"
    );
}

#[test]
fn tray_taskbar_created_readds_icon_successfully() {
    let (tx, _rx) = mpsc::channel();
    let mut tray = TrayHost::start(&unique_instance("traytest"), false, Vec::new(), tx)
        .expect("TrayHost::start");

    let diag = tray.diagnostics().clone();
    assert_ne!(diag.hwnd_raw, 0);
    assert_ne!(diag.taskbar_created_msg, 0);
    assert_eq!(diag.add_count.load(Ordering::SeqCst), 1);
    assert!(
        diag.last_add_ok.load(Ordering::SeqCst),
        "initial NIM_ADD failed"
    );

    unsafe {
        PostMessageW(diag.hwnd_raw as HWND, diag.taskbar_created_msg, 0, 0);
    }

    let deadline = Instant::now() + Duration::from_secs(3);
    while diag.add_count.load(Ordering::SeqCst) < 2 && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(25));
    }

    let count = diag.add_count.load(Ordering::SeqCst);
    let ok = diag.last_add_ok.load(Ordering::SeqCst);
    assert!(
        count >= 2,
        "TaskbarCreated handler did not re-add tray icon (count={count})"
    );
    assert!(ok, "NIM_ADD returned FALSE on TaskbarCreated");

    eprintln!(
        "TRAY_TASKBAR_CREATED_PROOF: hwnd=0x{:x} msg=0x{:x} add_count={count} last_nim_add_ok={ok}",
        diag.hwnd_raw, diag.taskbar_created_msg
    );

    tray.shutdown();
}

#[test]
fn delayed_reader_300ms_receives_final_replies_on_malformed_oversize_and_quit() {
    let inst = unique_instance("delayflush");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .spawn()
            .expect("spawn SysHub runner"),
    );

    {
        let mut bad = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
        bad.write_all_timeout(b"{not valid json!\n", 2000)
            .expect("write malformed json");
        std::thread::sleep(Duration::from_millis(300));
        let line = bad
            .read_line_timeout(2000)
            .expect("delayed reader must receive invalid_json reply");
        let v: serde_json::Value = serde_json::from_str(&line).expect("parse error reply");
        assert_eq!(v["ok"], false);
        assert_eq!(v["error"]["code"], "invalid_json");
    }

    {
        let mut big = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
        let mut payload = vec![b'a'; 66 * 1024];
        payload.push(b'\n');
        let _ = big.write_all_timeout(&payload, 2000);
        std::thread::sleep(Duration::from_millis(300));
        let line = big
            .read_line_timeout(2000)
            .expect("delayed reader must receive frame_too_large reply");
        let v: serde_json::Value = serde_json::from_str(&line).expect("parse oversize reply");
        assert_eq!(v["ok"], false);
        assert_eq!(v["error"]["code"], "frame_too_large");
    }

    {
        let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
        let mut events = Vec::new();
        let h = send_req_wait_reply(
            &mut conn,
            1,
            "hello",
            serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
            &mut events,
        );
        assert_eq!(h["ok"], true);

        let quit_req = serde_json::json!({ "id": 2, "type": "app.quit", "data": {} }).to_string()
            + "\n";
        conn.write_all_timeout(quit_req.as_bytes(), 2000)
            .expect("write app.quit");
        std::thread::sleep(Duration::from_millis(300));

        let mut saw_quitting = false;
        let mut saw_quit_ok = false;
        for _ in 0..8 {
            match conn.read_line_timeout(2000) {
                Ok(line) => {
                    let v: serde_json::Value = serde_json::from_str(&line).expect("parse quit frame");
                    if v.get("type").and_then(|t| t.as_str()) == Some("app.quitting") {
                        saw_quitting = true;
                    }
                    if v.get("re").and_then(|r| r.as_u64()) == Some(2) && v["ok"] == true {
                        saw_quit_ok = true;
                    }
                    if saw_quitting && saw_quit_ok {
                        break;
                    }
                }
                Err(_) => break,
            }
        }
        assert!(
            saw_quitting && saw_quit_ok,
            "delayed reader missed app.quit drain (saw_quitting={saw_quitting}, saw_quit_ok={saw_quit_ok})"
        );
    }

    let st = runner.wait().expect("wait runner");
    assert!(st.success(), "runner exit status: {st}");

    eprintln!("DELAYED_FLUSH_300MS_PROOF: invalid_json=ok frame_too_large=ok app_quit=ok");
}

#[test]
fn cold_start_open_target_forwarded_to_ui_exe() {
    let inst = unique_instance("coldtarget");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let stub_dir = std::env::temp_dir().join(format!("syshub-fake-ui-{inst}"));
    let _stub_guard = TempPathGuard::new(stub_dir.clone());
    let _ = fs::remove_dir_all(&stub_dir);
    fs::create_dir_all(&stub_dir).unwrap();

    let fake_ui = stub_dir.join("SysHub.UI.exe");
    fs::copy(fake_tool_exe_path(), &fake_ui).unwrap();
    let captured_args_file = stub_dir.join("captured_args.txt");
    fs::write(
        stub_dir.join("fake_ui_record.txt"),
        captured_args_file.to_string_lossy().as_bytes(),
    )
    .unwrap();

    let runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args([
                "--instance",
                &inst,
                "--open-target",
                "monitor",
                "--ui-exe",
                &fake_ui.to_string_lossy(),
            ])
            .spawn()
            .expect("spawn cold-start SysHub runner"),
    );
    let runner_pid = runner.id();

    let deadline = Instant::now() + Duration::from_secs(5);
    while !captured_args_file.is_file() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(25));
    }
    assert!(
        captured_args_file.is_file(),
        "fake UI exe did not capture startup arguments"
    );

    let raw = fs::read_to_string(&captured_args_file).expect("read captured args");
    let captured: Vec<&str> = raw.lines().collect();
    assert!(
        captured.windows(2).any(|w| w == ["--pipe", identity.pipe_name().as_str()]),
        "missing --pipe in captured UI args: {captured:?}"
    );
    assert!(
        captured
            .windows(2)
            .any(|w| w == ["--runner-pid", &runner_pid.to_string()]),
        "missing --runner-pid in captured UI args: {captured:?}"
    );
    assert!(
        captured.windows(2).any(|w| w == ["--open-target", "monitor"]),
        "missing --open-target monitor in captured UI args: {captured:?}"
    );

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "activator", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);
    let q = send_req_wait_reply(&mut conn, 2, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);

    let st = runner.wait().expect("wait runner");
    assert!(st.success(), "runner exit status: {st}");

    eprintln!(
        "COLD_START_OPEN_TARGET_PROOF: runner_pid={runner_pid} ui_args={captured:?}"
    );
}

#[test]
fn ui_open_after_hello_before_ui_ready_flushes_on_ui_ready() {
    let inst = unique_instance("openbefore");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let stub_dir = std::env::temp_dir().join(format!("syshub-fake-ui-hs-{inst}"));
    let _stub_guard = TempPathGuard::new(stub_dir.clone());
    let _ = fs::remove_dir_all(&stub_dir);
    fs::create_dir_all(&stub_dir).unwrap();

    let fake_ui = stub_dir.join("SysHub.UI.exe");
    fs::copy(fake_tool_exe_path(), &fake_ui).unwrap();
    let ready_signal = stub_dir.join("send_ready.flag");
    let hello_done = stub_dir.join("hello_done.flag");
    let log_file = stub_dir.join("handshake.log");
    fs::write(
        stub_dir.join("fake_ui_handshake.txt"),
        format!(
            "{}\n{}\n{}\n",
            ready_signal.display(),
            hello_done.display(),
            log_file.display()
        ),
    )
    .unwrap();

    let runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args([
                "--instance",
                &inst,
                "--ui-exe",
                &fake_ui.to_string_lossy(),
            ])
            .spawn()
            .expect("spawn SysHub runner"),
    );

    let deadline = Instant::now() + Duration::from_secs(5);
    while !hello_done.is_file() && Instant::now() < deadline {
        std::thread::sleep(Duration::from_millis(20));
    }
    assert!(hello_done.is_file(), "fake UI did not finish hello handshake");

    let mut act = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
    let mut act_events = Vec::new();
    let h = send_req_wait_reply(
        &mut act,
        1,
        "hello",
        serde_json::json!({ "role": "activator", "protocolVersion": PROTOCOL_VERSION }),
        &mut act_events,
    );
    assert_eq!(h["ok"], true);
    let open_reply = send_req_wait_reply(
        &mut act,
        2,
        "ui.open",
        serde_json::json!({ "target": "settings" }),
        &mut act_events,
    );
    assert_eq!(open_reply["ok"], true);

    std::thread::sleep(Duration::from_millis(200));

    fs::write(&ready_signal, "go").unwrap();

    let log_deadline = Instant::now() + Duration::from_secs(5);
    while !log_file.is_file() && Instant::now() < log_deadline {
        std::thread::sleep(Duration::from_millis(25));
    }
    assert!(log_file.is_file(), "fake UI did not write handshake log");

    let log_text = fs::read_to_string(&log_file).unwrap();
    let before_activate = log_text
        .lines()
        .any(|l| l.starts_with("BEFORE_READY:") && l.contains("\"ui.activate\""));
    let after_activate = log_text.lines().any(|l| {
        l.starts_with("AFTER_READY:")
            && l.contains("\"ui.activate\"")
            && l.contains("\"settings\"")
    });
    assert!(
        !before_activate,
        "ui.activate was prematurely delivered before ui.ready!\n{log_text}"
    );
    assert!(
        after_activate,
        "queued ui.open target 'settings' was NOT flushed on ui.ready!\n{log_text}"
    );

    let q = send_req_wait_reply(&mut act, 3, "app.quit", serde_json::json!({}), &mut act_events);
    assert_eq!(q["ok"], true);
    drop(act);

    let st = runner.wait().expect("wait runner");
    assert!(st.success(), "runner exit status: {st}");

    eprintln!("UI_OPEN_BEFORE_READY_PROOF: before_ready_activate=false after_ready_target=settings");
}

#[test]
fn wave1_wt_quoting_live_marker_cmd_preserves_spaced_path_quoted_arg_and_semicolon() {
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::UI::Shell::CommandLineToArgvW;

    let spaced_dir = TempPathGuard::new(
        std::env::temp_dir().join(format!("syshub wt test dir {}", std::process::id())),
    );
    let _ = fs::remove_dir_all(spaced_dir.path());
    fs::create_dir_all(spaced_dir.path()).unwrap();

    let marker_cmd = spaced_dir.path().join("marker tool.cmd");
    let out_file = spaced_dir.path().join("captured out.txt");
    fs::write(
        &marker_cmd,
        "@echo off\r\n(\r\necho SELF=%~f0\r\necho A1=%~1\r\necho A2=%~2\r\n) > \"%~dp0captured out.txt\"\r\n",
    )
    .unwrap();

    let cmd_exe = resolve_cmd_exe();
    let raw_cmd_line = format!(
        "\"{}\" \"arg with space\" \"semi;colon\"",
        marker_cmd.display()
    );
    let wt_params = format_wt_terminal_parameters("Marker Tool", &cmd_exe, &raw_cmd_line);

    // Simulate wt.exe parsing: CommandLineToArgvW -> unescape \; -> _getNewTerminalArgs space quoting
    let full_wt_cmdline = format!("wt.exe {wt_params}");
    let wide = to_wide(&full_wt_cmdline);
    let mut argc: i32 = 0;
    let argv_ptr = unsafe { CommandLineToArgvW(wide.as_ptr(), &mut argc) };
    assert!(!argv_ptr.is_null() && argc >= 8, "CommandLineToArgvW failed (argc={argc})");
    let mut parsed_argv = Vec::with_capacity(argc as usize);
    for idx in 0..(argc as usize) {
        let s = unsafe { from_wide_ptr(*argv_ptr.add(idx)) };
        parsed_argv.push(s);
    }
    unsafe {
        LocalFree(argv_ptr.cast());
    }

    assert_eq!(parsed_argv[1], "new-tab");
    assert_eq!(parsed_argv[2], "--title");
    assert_eq!(parsed_argv[3], "Sysinternals: Marker Tool");
    assert_eq!(parsed_argv[4], cmd_exe.to_string_lossy());
    assert_eq!(parsed_argv[5], "/d");
    assert_eq!(parsed_argv[6], "/k");

    let raw_k_arg = &parsed_argv[7];
    assert!(raw_k_arg.contains(r"semi\;colon"));
    let wt_unescaped = raw_k_arg.replace(r"\;", ";");
    assert_eq!(wt_unescaped, raw_cmd_line);

    // Reproduce Windows Terminal's exact AppCommandlineArgs::_getNewTerminalArgs joining rule
    // (wrapping any token containing space in `"..."`) and run real cmd.exe /d /c headlessly!
    let reconstructed_cmd_arg = if wt_unescaped.contains(' ') {
        format!("/d /c \"{wt_unescaped}\"")
    } else {
        format!("/d /c {wt_unescaped}")
    };

    let sup = Supervisor::new().unwrap();
    let cancel = CancelSignal::new().unwrap();
    let cap = sup
        .run_capture(
            &cmd_exe,
            &reconstructed_cmd_arg,
            Some(spaced_dir.path()),
            Some(Duration::from_secs(10)),
            &cancel,
        )
        .expect("run real cmd.exe /c on marker tool.cmd");
    assert_eq!(
        cap.exit_code,
        0,
        "cmd.exe failed: stdout={} stderr={}",
        String::from_utf8_lossy(&cap.stdout),
        String::from_utf8_lossy(&cap.stderr)
    );

    let captured = fs::read_to_string(&out_file).expect("marker cmd output file");
    let lines: Vec<&str> = captured.lines().map(str::trim).collect();
    assert!(
        lines.iter().any(|l| l.eq_ignore_ascii_case(&format!("SELF={}", marker_cmd.display()))),
        "marker .cmd did not receive intact spaced path: {lines:?}"
    );
    assert!(
        lines.contains(&"A1=arg with space"),
        "quoted space arg corrupted: {lines:?}"
    );
    assert!(
        lines.contains(&"A2=semi;colon"),
        "semicolon arg corrupted: {lines:?}"
    );
    eprintln!("WT_QUOTING_LIVE_CMD_PROOF: lines={lines:?}");
}

#[test]
fn wave1_eula_required_nul_run_id_gui_reject_pin_no_catalog_and_paused_refresh() {
    let inst = unique_instance("wave1");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-wave1-tools-{inst}")));
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_dir.path());
    fs::create_dir_all(fake_dir.path()).unwrap();

    fs::copy(fake_tool_exe_path(), fake_dir.path().join("ru.exe")).unwrap();
    fs::copy(fake_tool_exe_path(), fake_dir.path().join("procexp.exe")).unwrap();
    fs::copy(fake_tool_exe_path(), fake_dir.path().join("pslist.exe")).unwrap();
    fs::write(fake_dir.path().join("fake_config.txt"), "sleep_ms=0\n").unwrap();

    let runner = spawn_fake_tools_runner(&inst);
    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();

    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let p = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_dir.path().to_string_lossy(),
            "autoAcceptEula": false
        }),
        &mut events,
    );
    assert_eq!(p["ok"], true);
    std::thread::sleep(Duration::from_millis(150));
    while conn.read_json_line(80).is_ok() {}
    events.clear();

    let nul_rep = send_req_wait_reply(
        &mut conn,
        3,
        "run.start",
        serde_json::json!({ "runId": "a\u{0000}b", "toolId": "ru", "arguments": "" }),
        &mut events,
    );
    assert_eq!(nul_rep["ok"], false);
    assert_eq!(nul_rep["error"]["code"], "bad_request");

    let gui_rep = send_req_wait_reply(
        &mut conn,
        4,
        "run.start",
        serde_json::json!({ "runId": "gui-run", "toolId": "procexp", "arguments": "" }),
        &mut events,
    );
    assert_eq!(gui_rep["ok"], false);
    assert_eq!(gui_rep["error"]["code"], "bad_request");

    let eula_rep = send_req_wait_reply(
        &mut conn,
        5,
        "run.start",
        serde_json::json!({ "runId": "eula-check", "toolId": "ru", "arguments": "-l 1 HKCU\\Software" }),
        &mut events,
    );
    assert_eq!(eula_rep["ok"], false);
    assert_eq!(eula_rep["error"]["code"], "eula_required");

    let bad_acq = send_req_wait_reply(
        &mut conn,
        6,
        "acquire.start",
        serde_json::json!({ "edition": "not-an-edition" }),
        &mut events,
    );
    assert_eq!(bad_acq["ok"], false);
    assert_eq!(bad_acq["error"]["code"], "bad_request");

    events.clear();
    let pin_rep = send_req_wait_reply(
        &mut conn,
        7,
        "pin.set",
        serde_json::json!({ "toolId": "ru", "pinned": true }),
        &mut events,
    );
    assert_eq!(pin_rep["ok"], true);
    let _settings_ev = wait_for_event(&mut conn, &mut events, "settings.changed", Duration::from_secs(3));
    let mut saw_catalog_changed = events.iter().any(|e| e["type"] == "catalog.changed");
    while let Ok(extra) = conn.read_json_line(200) {
        if extra["type"] == "catalog.changed" {
            saw_catalog_changed = true;
        }
    }
    assert!(
        !saw_catalog_changed,
        "pin.set must NOT broadcast catalog.changed!"
    );

    let _ = send_req_wait_reply(
        &mut conn,
        8,
        "settings.patch",
        serde_json::json!({ "autoAcceptEula": true }),
        &mut events,
    );
    let _ = send_req_wait_reply(
        &mut conn,
        9,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": true }),
        &mut events,
    );
    std::thread::sleep(Duration::from_millis(500));
    while let Ok(ev) = conn.read_json_line(80) {
        events.push(ev);
    }
    assert!(
        !events.iter().any(|e| e["type"] == "monitor.processes"),
        "paused monitor must not sample before monitor.refresh"
    );
    events.clear();

    let ref_rep = send_req_wait_reply(
        &mut conn,
        10,
        "monitor.refresh",
        serde_json::json!({}),
        &mut events,
    );
    assert_eq!(ref_rep["ok"], true);
    let proc_ev = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.processes",
        Duration::from_secs(8),
    );
    assert!(proc_ev["data"]["rows"].as_array().map(|a| !a.is_empty()).unwrap_or(false));

    let quiet_deadline = Instant::now() + Duration::from_millis(2400);
    let mut extra_proc_samples = 0usize;
    let mut saw_paused_again = events
        .iter()
        .any(|e| e["type"] == "monitor.status" && e["data"]["state"] == "paused");
    while Instant::now() < quiet_deadline {
        let rem = quiet_deadline
            .saturating_duration_since(Instant::now())
            .as_millis()
            .min(200) as u32;
        if rem == 0 {
            break;
        }
        if let Ok(ev) = conn.read_json_line(rem) {
            if ev["type"] == "monitor.processes" {
                extra_proc_samples += 1;
            }
            if ev["type"] == "monitor.status" && ev["data"]["state"] == "paused" {
                saw_paused_again = true;
            }
        }
    }
    assert!(
        saw_paused_again,
        "clean paused monitor.refresh must re-emit 'paused' status afterward instead of staying 'ok'"
    );
    assert_eq!(
        extra_proc_samples, 0,
        "paused monitor kept polling after single on-demand refresh!"
    );

    let q = send_req_wait_reply(&mut conn, 11, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
    eprintln!("WAVE1_INTEGRATION_PROOF: nul_run_id=bad_request gui_reject=bad_request eula=eula_required pin_catalog=false paused_refresh=1");
}

#[test]
fn wave1_acquire_cli_help_and_unknown_flag_do_not_launch_winget() {
    let help = Command::new(runner_exe_path())
        .args(["acquire", "--help"])
        .output()
        .expect("run SysHub acquire --help");
    assert!(
        help.status.success(),
        "acquire --help must exit 0, got {:?}",
        help.status
    );
    let stdout = String::from_utf8_lossy(&help.stdout);
    assert!(stdout.contains("Usage: SysHub.exe acquire"), "stdout={stdout}");

    let bad = Command::new(runner_exe_path())
        .args(["acquire", "--definitely-unknown-flag"])
        .output()
        .expect("run SysHub acquire --definitely-unknown-flag");
    assert_eq!(
        bad.status.code(),
        Some(2),
        "unknown acquire flag must exit 2, got {:?}",
        bad.status
    );
    let stderr = String::from_utf8_lossy(&bad.stderr);
    assert!(stderr.contains("Unknown acquire argument"), "stderr={stderr}");
}

#[test]
fn wave1_pipe_server_closes_idle_unauthenticated_client_after_hello_timeout() {
    let inst = unique_instance("helloto");
    let identity = RunnerIdentity::current(Some(inst)).unwrap();
    let (tx, rx) = mpsc::channel::<PipeServerEvent>();
    let mut server = PipeServer::start_with_handshake_timeout(
        identity.pipe_name(),
        identity.pipe_sddl(),
        Duration::from_millis(300),
        tx,
    )
    .expect("start PipeServer");

    let mut client = connect_with_retry(&identity.pipe_name(), Duration::from_secs(3));
    let reply = client
        .read_json_line(2000)
        .expect("idle unauthenticated client should receive hello_timeout reply");
    assert_eq!(reply["ok"], false);
    assert_eq!(reply["error"]["code"], "hello_timeout");

    let deadline = Instant::now() + Duration::from_secs(2);
    let mut saw_disconnected = false;
    while Instant::now() < deadline {
        if let Ok(PipeServerEvent::Disconnected { .. }) =
            rx.recv_timeout(Duration::from_millis(100))
        {
            saw_disconnected = true;
            break;
        }
    }
    assert!(saw_disconnected, "server did not disconnect idle client");
    drop(client);
    server.shutdown();
}

#[test]
fn wave1_swarm_wt_ampersand_live_cmd_and_paused_refresh_error_persistence() {
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::UI::Shell::CommandLineToArgvW;

    let cmd_exe = resolve_cmd_exe();
    let sup = Supervisor::new().unwrap();
    let cancel = CancelSignal::new().unwrap();

    let cases: [(&str, &str, &str); 6] = [
        ("amp", "syshub-a&b", ""),
        ("semi", "syshub-a;b", ""),
        ("comma", "syshub-a,b", ""),
        ("eq", "syshub-a=b", ""),
        ("pct", "syshub-a%OS%b", ""),
        ("pct_space", "syshub-a %OS% b", "-accepteula"),
    ];
    for (tag, folder_prefix, extra_args) in cases {
        let dir = TempPathGuard::new(
            std::env::temp_dir().join(format!("{folder_prefix}-{}", std::process::id())),
        );
        let _ = fs::remove_dir_all(dir.path());
        fs::create_dir_all(dir.path()).unwrap();

        let marker_cmd = dir.path().join("marker.cmd");
        let out_file = dir.path().join("ok.txt");
        fs::write(&marker_cmd, "@echo off\r\necho QUOTING_OK>\"%~dp0ok.txt\"\r\n").unwrap();

        let raw_cmd_line =
            format_cmd_exe_invocation(&marker_cmd.to_string_lossy(), extra_args);

        let wt_params = format_wt_terminal_parameters("Meta Tool", &cmd_exe, &raw_cmd_line);
        let full_wt_cmdline = format!("wt.exe {wt_params}");
        let wide = to_wide(&full_wt_cmdline);
        let mut argc: i32 = 0;
        let argv_ptr = unsafe { CommandLineToArgvW(wide.as_ptr(), &mut argc) };
        assert!(!argv_ptr.is_null() && argc >= 8, "wt argv failed for {tag}");
        let d_flag = unsafe { from_wide_ptr(*argv_ptr.add(5)) };
        let k_flag = unsafe { from_wide_ptr(*argv_ptr.add(6)) };
        let k_arg = unsafe { from_wide_ptr(*argv_ptr.add(7)) };
        unsafe {
            LocalFree(argv_ptr.cast());
        }
        assert_eq!(d_flag, "/d");
        assert_eq!(k_flag, "/k");
        let wt_unescaped = k_arg.replace(r"\;", ";");
        let reconstructed_wt_cmd = if wt_unescaped.contains(' ') {
            format!("/d /c \"{wt_unescaped}\"")
        } else {
            format!("/d /c {wt_unescaped}")
        };
        let cap_wt = sup
            .run_capture(
                &cmd_exe,
                &reconstructed_wt_cmd,
                Some(dir.path()),
                Some(Duration::from_secs(10)),
                &cancel,
            )
            .unwrap_or_else(|e| panic!("wt cmd /c failed for {tag}: {e}"));
        assert_eq!(
            cap_wt.exit_code,
            0,
            "wt cmd /c split/failed on {tag} ({reconstructed_wt_cmd}): stderr={}",
            String::from_utf8_lossy(&cap_wt.stderr)
        );
        assert_eq!(fs::read_to_string(&out_file).unwrap().trim(), "QUOTING_OK");

        let _ = fs::remove_file(&out_file);
        let fallback_cmd = format!("/d /c \"{raw_cmd_line}\"");
        let cap_fb = sup
            .run_capture(
                &cmd_exe,
                &fallback_cmd,
                Some(dir.path()),
                Some(Duration::from_secs(10)),
                &cancel,
            )
            .unwrap_or_else(|e| panic!("fallback cmd /c failed for {tag}: {e}"));
        assert_eq!(
            cap_fb.exit_code,
            0,
            "fallback cmd /c failed on {tag} ({fallback_cmd}): stderr={}",
            String::from_utf8_lossy(&cap_fb.stderr)
        );
        assert_eq!(fs::read_to_string(&out_file).unwrap().trim(), "QUOTING_OK");
    }

    let inst = unique_instance("pauseerr");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-pauseerr-{inst}")));
    let lock_dir = fake_dir.path().join("locks");
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_dir.path());
    fs::create_dir_all(&lock_dir).unwrap();

    fs::copy(fake_tool_exe_path(), fake_dir.path().join("pslist.exe")).unwrap();
    fs::write(
        fake_dir.path().join("fake_config.txt"),
        format!(
            "sleep_ms=0\nlock_dir={}\nstdout=unparseable garbage header\n",
            lock_dir.display()
        ),
    )
    .unwrap();

    let runner = spawn_fake_tools_runner(&inst);
    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();

    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let p = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_dir.path().to_string_lossy(),
            "autoAcceptEula": true
        }),
        &mut events,
    );
    assert_eq!(p["ok"], true);
    std::thread::sleep(Duration::from_millis(150));
    while conn.read_json_line(80).is_ok() {}
    events.clear();

    let m_proc = send_req_wait_reply(
        &mut conn,
        3,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": true }),
        &mut events,
    );
    assert_eq!(m_proc["ok"], true);
    let paused_ev1 = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.status",
        Duration::from_secs(3),
    );
    assert_eq!(paused_ev1["data"]["state"], "paused");
    events.clear();

    let r_proc = send_req_wait_reply(
        &mut conn,
        4,
        "monitor.refresh",
        serde_json::json!({}),
        &mut events,
    );
    assert_eq!(r_proc["ok"], true);
    let err_proc = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.status",
        Duration::from_secs(3),
    );
    assert_eq!(err_proc["data"]["state"], "error");
    assert_eq!(err_proc["data"]["tool"], "pslist");

    let mut trailing_proc: Vec<String> = Vec::new();
    let watch1 = Instant::now() + Duration::from_millis(600);
    while Instant::now() < watch1 {
        if let Ok(ev) = conn.read_json_line(100)
            && ev["type"] == "monitor.status"
            && let Some(st) = ev["data"]["state"].as_str()
        {
            trailing_proc.push(st.to_string());
        }
    }
    assert!(
        !trailing_proc.iter().any(|s| s == "paused"),
        "0-row pslist paused refresh error was overwritten by 'paused': {trailing_proc:?}"
    );
    let runs_log = fs::read_to_string(lock_dir.join("runs.log")).expect("pslist runs.log");
    let run_lines: Vec<&str> = runs_log.lines().collect();
    assert_eq!(
        run_lines.len(),
        1,
        "0-row pslist must return early without spawning pslist -t: {run_lines:?}"
    );
    assert!(
        !runs_log.contains("\"-t\""),
        "pslist -t must not be spawned on 0-row parse: {runs_log}"
    );

    events.clear();
    let m = send_req_wait_reply(
        &mut conn,
        5,
        "monitor.set",
        serde_json::json!({ "section": "connections", "paused": true }),
        &mut events,
    );
    assert_eq!(m["ok"], true);
    let paused_ev = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.status",
        Duration::from_secs(3),
    );
    assert_eq!(paused_ev["data"]["state"], "paused");
    events.clear();

    let r = send_req_wait_reply(
        &mut conn,
        6,
        "monitor.refresh",
        serde_json::json!({}),
        &mut events,
    );
    assert_eq!(r["ok"], true);
    let err_ev = wait_for_event(
        &mut conn,
        &mut events,
        "monitor.status",
        Duration::from_secs(3),
    );
    assert_eq!(err_ev["data"]["state"], "missing_tool");

    let mut trailing_statuses: Vec<String> = events
        .iter()
        .filter(|e| e["type"] == "monitor.status")
        .filter_map(|e| e["data"]["state"].as_str().map(str::to_string))
        .collect();
    let watch_until = Instant::now() + Duration::from_millis(600);
    while Instant::now() < watch_until {
        if let Ok(ev) = conn.read_json_line(100)
            && ev["type"] == "monitor.status"
            && let Some(st) = ev["data"]["state"].as_str()
        {
            trailing_statuses.push(st.to_string());
        }
    }
    assert!(
        !trailing_statuses.iter().any(|s| s == "paused"),
        "failing paused monitor.refresh had its error overwritten by 'paused': {trailing_statuses:?}"
    );

    let q = send_req_wait_reply(&mut conn, 7, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
    eprintln!("WAVE1_SWARM_LIVE_PROOF: wt_all_6_meta=QUOTING_OK pslist_0row_no_tree=true paused_refresh_error_kept=true");
}

#[test]
fn wave4_pipe_churn_concurrent_connect_drop_has_zero_errors() {
    let inst = unique_instance("churn");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let runner = ChildGuard::new(
        Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .spawn()
            .expect("spawn runner"),
    );

    let mut init = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut init,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);
    drop(init);

    let pipe_name = identity.pipe_name();
    for cycle in 0..80 {
        let c = PipeClientConnection::connect(&pipe_name, 1500)
            .unwrap_or_else(|e| panic!("sequential churn cycle {cycle} failed with err={e}"));
        drop(c);
    }

    let barrier = Arc::new(std::sync::Barrier::new(4));
    let mut handles = Vec::new();
    for tid in 0..4 {
        let pn = pipe_name.clone();
        let b = Arc::clone(&barrier);
        handles.push(std::thread::spawn(move || {
            b.wait();
            for i in 0..30 {
                let c = PipeClientConnection::connect(&pn, 1500).unwrap_or_else(|e| {
                    panic!("concurrent churn thread={tid} iter={i} failed with err={e}")
                });
                drop(c);
            }
        }));
    }
    for handle in handles {
        handle.join().expect("churn worker panicked");
    }

    let mut conn = PipeClientConnection::connect(&pipe_name, 1500).expect("post-churn connect");
    events.clear();
    let h2 = send_req_wait_reply(
        &mut conn,
        2,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h2["ok"], true);
    let q = send_req_wait_reply(&mut conn, 3, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
    eprintln!("WAVE4_CHURN_PROOF: seq=80/80 conc=120/120 errors=0");
}

#[test]
fn wave4_ipc_nul_validation_untrusted_runas_and_programfiles_spoof_resistance() {
    let inst = unique_instance("secipc");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_root = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-secipc-{inst}")));
    let fake_pf = fake_root.path().join("FakePF");
    let fake_tools = fake_root.path().join("FakeTools");
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_root.path());
    fs::create_dir_all(fake_pf.join("PowerToys")).unwrap();
    fs::write(fake_pf.join("PowerToys").join("PowerToys.exe"), b"MZ").unwrap();
    fs::create_dir_all(
        fake_pf
            .join("WindowsApps")
            .join("Microsoft.SysinternalsSuite_9999.0.0.0_x64__8wekyb3d8bbwe")
            .join("Tools"),
    )
    .unwrap();
    fs::write(
        fake_pf
            .join("WindowsApps")
            .join("Microsoft.SysinternalsSuite_9999.0.0.0_x64__8wekyb3d8bbwe")
            .join("Tools")
            .join("pslist.exe"),
        b"MZ",
    )
    .unwrap();
    fs::create_dir_all(&fake_tools).unwrap();
    fs::copy(fake_tool_exe_path(), fake_tools.join("clockres.exe")).unwrap();

    let mut cmd = Command::new(runner_exe_path());
    cmd.args(["--instance", &inst, "--no-ui"])
        .env("ProgramFiles", &fake_pf)
        .env("ProgramW6432", &fake_pf)
        .env("ProgramFiles(x86)", &fake_pf);
    #[cfg(feature = "test-elevated-custom-dir")]
    {
        cmd.env("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR", "1");
    }
    let runner = ChildGuard::new(cmd.spawn().expect("spawn runner"));

    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();
    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);
    let discovered_loc = h["data"]["catalog"]["installInfo"]["installLocation"]
        .as_str()
        .unwrap_or_default()
        .to_ascii_lowercase();
    assert!(
        !discovered_loc.contains("fakepf"),
        "Runner trusted spoofed ProgramFiles env var: {discovered_loc}"
    );

    for (req_id, payload) in [
        (2, serde_json::json!({ "theme": "Dark\0Inject" })),
        (3, serde_json::json!({ "theme": "NeonPurple" })),
        (4, serde_json::json!({ "backdrop": "Glass\0Bad" })),
        (5, serde_json::json!({ "backdrop": "InvalidBackdrop" })),
        (6, serde_json::json!({ "customToolsDirectory": "C:\\Windows\0\\evil" })),
        (7, serde_json::json!({ "pinnedToolIds": ["evil\0pin"] })),
    ] {
        let r = send_req_wait_reply(&mut conn, req_id, "settings.patch", payload, &mut events);
        assert_eq!(r["ok"], false, "settings.patch id={req_id} must fail");
        assert_eq!(r["error"]["code"], "bad_request");
    }

    let r_pin = send_req_wait_reply(
        &mut conn,
        8,
        "pin.set",
        serde_json::json!({ "toolId": "evil\0pin", "pinned": true }),
        &mut events,
    );
    assert_eq!(r_pin["error"]["code"], "bad_request");

    let r_shell = send_req_wait_reply(
        &mut conn,
        9,
        "shell.open",
        serde_json::json!({ "target": "tools_folder\0evil" }),
        &mut events,
    );
    assert_eq!(r_shell["error"]["code"], "bad_request");

    let r_cfg = send_req_wait_reply(
        &mut conn,
        10,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_tools.to_string_lossy(),
            "autoAcceptEula": false
        }),
        &mut events,
    );
    assert_eq!(r_cfg["ok"], true);

    let r_run_nul = send_req_wait_reply(
        &mut conn,
        11,
        "run.start",
        serde_json::json!({ "toolId": "clockres", "arguments": "\0accepteula" }),
        &mut events,
    );
    assert_eq!(r_run_nul["ok"], false);
    assert_eq!(r_run_nul["error"]["code"], "bad_request");

    let r_launch_nul = send_req_wait_reply(
        &mut conn,
        12,
        "tool.launch",
        serde_json::json!({ "toolId": "clockres", "arguments": "\0accepteula" }),
        &mut events,
    );
    assert_eq!(r_launch_nul["ok"], false);
    assert_eq!(r_launch_nul["error"]["code"], "bad_request");

    if !identity.is_elevated {
        let r_elev = send_req_wait_reply(
            &mut conn,
            13,
            "tool.launch",
            serde_json::json!({ "toolId": "clockres", "elevated": true }),
            &mut events,
        );
        assert_eq!(r_elev["ok"], false);
        assert_eq!(r_elev["error"]["code"], "untrusted_elevation_path");
    }

    let q = send_req_wait_reply(&mut conn, 14, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);
    let st = runner.wait().expect("wait runner");
    assert!(st.success());
    eprintln!("WAVE4_SEC_IPC_PROOF: spoof_pf_blocked=true nul_and_enum_rejected=true untrusted_runas_blocked=true");
}

#[test]
fn wave4_single_instance_rejects_forged_runner_pid_squatter() {
    use windows_sys::Win32::System::Threading::CreateMutexW;

    let inst = unique_instance("squat");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let _ = fs::remove_dir_all(identity.app_data_dir());

    let mutex_w = to_wide(identity.mutex_name());
    let raw_mutex = unsafe { CreateMutexW(std::ptr::null(), 1, mutex_w.as_ptr()) };
    let mutex_guard = syshub_runner::win32::OwnedHandle::new(raw_mutex).expect("create squat mutex");

    let (tx, rx) = mpsc::channel::<PipeServerEvent>();
    let mut fake_server =
        PipeServer::start(identity.pipe_name(), identity.pipe_sddl(), tx).expect("start squat pipe");

    let responder = std::thread::spawn(move || {
        let mut client_handle = None;
        let deadline = Instant::now() + Duration::from_secs(5);
        while Instant::now() < deadline {
            match rx.recv_timeout(Duration::from_millis(100)) {
                Ok(PipeServerEvent::Connected { handle, .. }) => {
                    client_handle = Some(handle);
                }
                Ok(PipeServerEvent::Request { envelope, .. }) if envelope.msg_type == "hello" => {
                    if let Some(h) = client_handle.as_ref() {
                        let forged = serde_json::json!({
                            "re": envelope.id,
                            "ok": true,
                            "data": { "protocolVersion": PROTOCOL_VERSION, "runnerPid": 999999u32 }
                        });
                        h.send_control(format!("{forged}\n"));
                    }
                    break;
                }
                _ => {}
            }
        }
    });

    let st = Command::new(runner_exe_path())
        .args(["--instance", &inst, "--no-ui"])
        .status()
        .expect("spawn secondary runner");
    assert!(
        !st.success(),
        "secondary Runner must fail closed when pipe server claims forged runnerPid, got {st}"
    );

    let _ = responder.join();
    fake_server.shutdown();
    drop(mutex_guard);
    eprintln!("WAVE4_SQUAT_PROOF: forged_runner_pid_rejected=true exit={st}");
}

#[test]
fn wave4_opus_cross_model_monitor_partial_error_stale_ui_reconnect_and_failed_activation() {
    use windows_sys::Win32::System::Threading::CreateMutexW;

    {
        let inst = unique_instance("partialerr");
        let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
        let _app_guard = TempPathGuard::new(identity.app_data_dir());
        let fake_dir =
            TempPathGuard::new(std::env::temp_dir().join(format!("syshub-partialerr-{inst}")));
        let _ = fs::remove_dir_all(identity.app_data_dir());
        let _ = fs::remove_dir_all(fake_dir.path());
        fs::create_dir_all(fake_dir.path()).unwrap();
        fs::copy(fake_tool_exe_path(), fake_dir.path().join("pslist.exe")).unwrap();
        fs::write(
            fake_dir.path().join("fake_config.txt"),
            "sleep_ms=0\ntree_exit_code=1\n",
        )
        .unwrap();

        let runner = spawn_fake_tools_runner(&inst);
        let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
        let mut events = Vec::new();
        let h = send_req_wait_reply(
            &mut conn,
            1,
            "hello",
            serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
            &mut events,
        );
        assert_eq!(h["ok"], true);
        let p = send_req_wait_reply(
            &mut conn,
            2,
            "settings.patch",
            serde_json::json!({
                "customToolsDirectory": fake_dir.path().to_string_lossy(),
                "autoAcceptEula": true
            }),
            &mut events,
        );
        assert_eq!(p["ok"], true);
        std::thread::sleep(Duration::from_millis(120));
        while conn.read_json_line(80).is_ok() {}
        events.clear();

        let _ = send_req_wait_reply(
            &mut conn,
            3,
            "monitor.set",
            serde_json::json!({ "section": "processes", "paused": true }),
            &mut events,
        );
        let paused_ev = wait_for_event(
            &mut conn,
            &mut events,
            "monitor.status",
            Duration::from_secs(3),
        );
        assert_eq!(paused_ev["data"]["state"], "paused");
        events.clear();

        let _ = send_req_wait_reply(
            &mut conn,
            4,
            "monitor.refresh",
            serde_json::json!({}),
            &mut events,
        );
        let _proc = wait_for_event(
            &mut conn,
            &mut events,
            "monitor.processes",
            Duration::from_secs(6),
        );
        let watch = Instant::now() + Duration::from_millis(500);
        while Instant::now() < watch {
            if let Ok(ev) = conn.read_json_line(80) {
                events.push(ev);
            }
        }
        let err_status_ev = events
            .iter()
            .find(|e| e["type"] == "monitor.status" && e["data"]["state"] == "error")
            .unwrap_or_else(|| panic!("pslist -t exit 1 must emit error status: {events:?}"));
        assert_eq!(
            err_status_ev["data"]["tool"], "pslist -t",
            "pslist -t partial failure must report tool='pslist -t' structurally"
        );
        let statuses: Vec<String> = events
            .iter()
            .filter(|e| e["type"] == "monitor.status")
            .filter_map(|e| e["data"]["state"].as_str().map(str::to_string))
            .collect();
        assert!(
            !statuses.iter().any(|s| s == "ok"),
            "partial-error tick must NOT mask error with 'ok': {statuses:?}"
        );
        assert!(
            !statuses.iter().any(|s| s == "paused"),
            "partial-error paused refresh must NOT overwrite error with 'paused': {statuses:?}"
        );

        let _ = send_req_wait_reply(&mut conn, 5, "app.quit", serde_json::json!({}), &mut events);
        drop(conn);
        assert!(runner.wait().unwrap().success());
    }

    {
        let inst = unique_instance("uireconn");
        let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
        let _app_guard = TempPathGuard::new(identity.app_data_dir());
        let dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-uireconn-{inst}")));
        let fake_tools = dir.path().join("tools");
        let _ = fs::remove_dir_all(identity.app_data_dir());
        let _ = fs::remove_dir_all(dir.path());
        fs::create_dir_all(&fake_tools).unwrap();

        let fake_ui = dir.path().join("SysHub.UI.exe");
        fs::copy(fake_tool_exe_path(), &fake_ui).unwrap();
        fs::copy(fake_tool_exe_path(), fake_tools.join("clockres.exe")).unwrap();

        let reconnected_signal = dir.path().join("reconnected.sig");
        let log_file = dir.path().join("reconnect.log");
        let quit_signal = dir.path().join("quit.sig");
        fs::write(
            dir.path().join("fake_ui_reconnect.txt"),
            format!(
                "{}\n{}\n{}\n{}\n",
                fake_tools.display(),
                reconnected_signal.display(),
                log_file.display(),
                quit_signal.display()
            ),
        )
        .unwrap();

        let mut cmd = Command::new(runner_exe_path());
        cmd.args([
            "--instance",
            &inst,
            "--ui-exe",
            &fake_ui.to_string_lossy(),
        ]);
        #[cfg(feature = "test-elevated-custom-dir")]
        {
            cmd.env("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR", "1");
        }
        let runner = ChildGuard::new(cmd.spawn().expect("spawn runner with fake reconnect UI"));

        let wait_deadline = Instant::now() + Duration::from_secs(12);
        while !reconnected_signal.is_file() && Instant::now() < wait_deadline {
            std::thread::sleep(Duration::from_millis(50));
        }
        assert!(
            reconnected_signal.is_file(),
            "fake UI did not reach reconnected state in time"
        );

        std::thread::sleep(Duration::from_millis(5300));
        let mut act = connect_with_retry(&identity.pipe_name(), Duration::from_secs(5));
        let mut events = Vec::new();
        let h = send_req_wait_reply(
            &mut act,
            1,
            "hello",
            serde_json::json!({ "role": "activator", "protocolVersion": PROTOCOL_VERSION }),
            &mut events,
        );
        assert_eq!(h["ok"], true);
        let open = send_req_wait_reply(
            &mut act,
            2,
            "ui.open",
            serde_json::json!({ "target": "reconn-target" }),
            &mut events,
        );
        assert_eq!(open["ok"], true);

        let log_deadline = Instant::now() + Duration::from_secs(4);
        while !log_file.is_file() && Instant::now() < log_deadline {
            std::thread::sleep(Duration::from_millis(50));
        }
        let _ = fs::write(&quit_signal, "done");
        let q = send_req_wait_reply(&mut act, 3, "app.quit", serde_json::json!({}), &mut events);
        assert_eq!(q["ok"], true);
        drop(act);
        assert!(runner.wait().unwrap().success());

        let log_text = fs::read_to_string(&log_file).expect("read reconnect.log");
        assert!(
            log_text.contains("RUN_STARTED:true"),
            "conn2 run failed to start: {log_text}"
        );
        assert!(
            log_text.contains("RUN_CANCELLED:Some(false)"),
            "stale conn1 disconnect cancelled conn2's live run: {log_text}"
        );
        assert!(
            log_text.contains("CONN3_HELLO:true"),
            "conn3 hello failed: {log_text}"
        );
        assert!(
            log_text.contains("GOT_ACTIVATE:true"),
            "reconnected UI did not receive ui.activate after >5s (likely killed!): {log_text}"
        );
    }

    {
        let inst = unique_instance("nopipe");
        let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
        let _app_guard = TempPathGuard::new(identity.app_data_dir());
        let _ = fs::remove_dir_all(identity.app_data_dir());

        let mutex_w = to_wide(identity.mutex_name());
        let raw_mutex = unsafe { CreateMutexW(std::ptr::null(), 1, mutex_w.as_ptr()) };
        let _mutex_guard =
            syshub_runner::win32::OwnedHandle::new(raw_mutex).expect("create dangling mutex");

        let st = Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .status()
            .expect("spawn secondary runner");
        assert!(
            !st.success(),
            "secondary Runner must exit non-zero when mutex is held with no listening pipe, got {st}"
        );
    }

    eprintln!("WAVE4_OPUS_PROOF: partial_error_unmasked=true stale_ui_safe=true reconnect_preserved=true failed_activation_nonzero=true");
}

#[test]
fn wave4_pipe_reader_timeout_boundary_never_drops_arrived_frame() {
    let inst = unique_instance("readrace");
    let identity = RunnerIdentity::current(Some(inst)).unwrap();
    let (tx, rx) = mpsc::channel::<PipeServerEvent>();
    let mut server = PipeServer::start_with_handshake_timeout(
        identity.pipe_name(),
        identity.pipe_sddl(),
        Duration::from_millis(4),
        tx,
    )
    .expect("start tight-timeout pipe server");

    let mut received_requests = 0usize;
    let mut clean_timeouts = 0usize;

    for i in 0..40u64 {
        let mut client =
            PipeClientConnection::connect(&identity.pipe_name(), 1500).expect("connect client");
        if i % 4 != 0 {
            std::thread::sleep(Duration::from_millis(i % 4));
        }
        let hello = serde_json::json!({
            "id": i + 1,
            "type": "hello",
            "data": { "role": "activator", "protocolVersion": PROTOCOL_VERSION }
        });
        let _ = client.send_json_line(&hello, 500);

        let deadline = Instant::now() + Duration::from_millis(300);
        let mut saw_request = false;
        let mut saw_disconnect = false;
        while Instant::now() < deadline && !saw_request && !saw_disconnect {
            match rx.recv_timeout(Duration::from_millis(20)) {
                Ok(PipeServerEvent::Request { envelope, .. }) if envelope.msg_type == "hello" => {
                    saw_request = true;
                }
                Ok(PipeServerEvent::Disconnected { .. }) => {
                    saw_disconnect = true;
                }
                _ => {}
            }
        }

        if saw_request {
            received_requests += 1;
        } else {
            let err_reply = client
                .read_json_line(1500)
                .expect("client must receive hello_timeout reply when request did not arrive");
            assert_eq!(err_reply["error"]["code"], "hello_timeout");
            clean_timeouts += 1;
        }
        drop(client);
        while rx.recv_timeout(Duration::from_millis(10)).is_ok() {}
    }

    assert_eq!(received_requests + clean_timeouts, 40);
    assert!(
        received_requests > 0,
        "expected at least some requests to arrive before 4ms handshake deadline"
    );
    server.shutdown();
    eprintln!("WAVE4_PIPE_READ_RACE_PROOF: received={received_requests} clean_timeouts={clean_timeouts} dropped=0");
}

#[test]
fn wave5_monitor_status_section_and_feature2_inspect_cancel_kill() {
    let inst = unique_instance("inspect");
    let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
    let _app_guard = TempPathGuard::new(identity.app_data_dir());
    let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-inspect-{inst}")));
    let lock_dir = fake_dir.path().join("locks");
    let _ = fs::remove_dir_all(identity.app_data_dir());
    let _ = fs::remove_dir_all(fake_dir.path());
    fs::create_dir_all(&lock_dir).unwrap();

    for exe_name in ["pslist.exe", "sigcheck.exe", "Listdlls.exe", "handle.exe", "pskill.exe"] {
        fs::copy(fake_tool_exe_path(), fake_dir.path().join(exe_name)).unwrap();
    }
    let cfg_path = fake_dir.path().join("fake_config.txt");
    fs::write(
        &cfg_path,
        format!("sleep_ms=0\nlock_dir={}\nhandle_count=5\n", lock_dir.display()),
    )
    .unwrap();

    let runner = spawn_fake_tools_runner(&inst);
    let runner_pid = runner.id();
    let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
    let mut events = Vec::new();

    let h = send_req_wait_reply(
        &mut conn,
        1,
        "hello",
        serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
        &mut events,
    );
    assert_eq!(h["ok"], true);

    let p = send_req_wait_reply(
        &mut conn,
        2,
        "settings.patch",
        serde_json::json!({
            "customToolsDirectory": fake_dir.path().to_string_lossy(),
            "autoAcceptEula": true
        }),
        &mut events,
    );
    assert_eq!(p["ok"], true);
    std::thread::sleep(Duration::from_millis(120));
    while conn.read_json_line(60).is_ok() {}
    events.clear();

    let _ = send_req_wait_reply(
        &mut conn,
        3,
        "monitor.set",
        serde_json::json!({ "section": "processes", "paused": true }),
        &mut events,
    );
    let st_proc = wait_for_event(&mut conn, &mut events, "monitor.status", Duration::from_secs(3));
    assert_eq!(st_proc["data"]["state"], "paused");
    assert_eq!(st_proc["data"]["section"], "processes");

    events.clear();
    let _ = send_req_wait_reply(
        &mut conn,
        4,
        "monitor.set",
        serde_json::json!({ "section": "connections", "paused": true }),
        &mut events,
    );
    let st_conn = wait_for_event(&mut conn, &mut events, "monitor.status", Duration::from_secs(3));
    assert_eq!(st_conn["data"]["state"], "paused");
    assert_eq!(st_conn["data"]["section"], "connections");
    let _ = send_req_wait_reply(
        &mut conn,
        5,
        "monitor.set",
        serde_json::json!({ "section": "none", "paused": false }),
        &mut events,
    );

    let _target = ChildGuard::new(
        Command::new(fake_tool_exe_path())
            .args(["--sleep", "30000"])
            .spawn()
            .expect("spawn disposable target"),
    );
    let target_pid = _target.id();
    let mut short = Command::new(fake_tool_exe_path())
        .args(["--sleep", "1"])
        .spawn()
        .expect("spawn short target");
    let dead_pid = short.id();
    let _ = short.wait();

    let bad_sess = send_req_wait_reply(
        &mut conn,
        6,
        "monitor.inspect",
        serde_json::json!({ "sessionId": 0, "pid": target_pid }),
        &mut events,
    );
    assert_eq!(bad_sess["error"]["code"], "bad_request");

    let bad_pid = send_req_wait_reply(
        &mut conn,
        7,
        "monitor.inspect",
        serde_json::json!({ "sessionId": 1, "pid": 0 }),
        &mut events,
    );
    assert_eq!(bad_pid["error"]["code"], "invalid_pid");

    let bad_facet = send_req_wait_reply(
        &mut conn,
        8,
        "monitor.inspect",
        serde_json::json!({ "sessionId": 1, "pid": target_pid, "facets": ["bogus"] }),
        &mut events,
    );
    assert_eq!(bad_facet["error"]["code"], "bad_request");

    let dead_rep = send_req_wait_reply(
        &mut conn,
        9,
        "monitor.inspect",
        serde_json::json!({ "sessionId": 2, "pid": dead_pid, "gen": 3, "facets": ["overview", "handles"] }),
        &mut events,
    );
    assert_eq!(dead_rep["ok"], true);
    assert_eq!(dead_rep["data"]["sessionId"], 2);
    assert_eq!(dead_rep["data"]["pid"], dead_pid);
    assert_eq!(dead_rep["data"]["gen"], 3);
    assert_eq!(dead_rep["data"]["processState"], "exited");
    assert!(dead_rep["data"]["handles"].is_null());

    let full_rep = send_req_wait_reply(
        &mut conn,
        10,
        "monitor.inspect",
        serde_json::json!({
            "sessionId": 3,
            "pid": target_pid,
            "gen": 7,
            "facets": ["overview", "signature", "dlls", "handles"],
            "maxHandleRows": 3
        }),
        &mut events,
    );
    assert_eq!(full_rep["ok"], true);
    let d = &full_rep["data"];
    assert_eq!(d["sessionId"], 3);
    assert_eq!(d["pid"], target_pid);
    assert_eq!(d["gen"], 7);
    assert_eq!(d["processState"], "alive");
    assert_eq!(d["isProtected"], false);
    assert!(
        d["imagePath"]
            .as_str()
            .unwrap_or_default()
            .to_ascii_lowercase()
            .ends_with("fake_tool.exe")
    );
    assert_eq!(d["signature"]["status"], "ready");
    assert_eq!(d["signature"]["isSigned"], true);
    assert_eq!(d["dlls"]["status"], "ready");
    assert_eq!(d["dlls"]["totalCount"], 2);
    assert!(d["overview"]["commandLine"].as_str().unwrap_or_default().contains("fake_tool.exe"));
    assert_eq!(d["handles"]["status"], "truncated_ready");
    assert_eq!(d["handles"]["totalCount"], 5);
    assert_eq!(d["handles"]["returnedCount"], 3);
    assert_eq!(d["handles"]["truncated"], true);
    assert_eq!(
        d["handles"]["rows"][0]["name"],
        r"C:\Temp\folder, with comma\sample.txt"
    );

    fs::write(
        &cfg_path,
        format!(
            "sleep_ms=0\nlock_dir={}\nlistdlls_denied=1\nhandle_empty=1\n",
            lock_dir.display()
        ),
    )
    .unwrap();
    let edge_rep = send_req_wait_reply(
        &mut conn,
        11,
        "monitor.inspect",
        serde_json::json!({
            "sessionId": 4,
            "pid": target_pid,
            "gen": 7,
            "facets": ["dlls", "handles"]
        }),
        &mut events,
    );
    assert_eq!(edge_rep["ok"], true);
    assert_eq!(edge_rep["data"]["dlls"]["status"], "access_denied");
    assert_eq!(edge_rep["data"]["dlls"]["errorCode"], "access_denied");
    assert_eq!(edge_rep["data"]["handles"]["status"], "ready");
    assert_eq!(edge_rep["data"]["handles"]["totalCount"], 0);

    fs::write(
        &cfg_path,
        format!("sleep_ms=0\nlock_dir={}\nhandle_sleep_ms=15000\n", lock_dir.display()),
    )
    .unwrap();
    let slow_req = serde_json::json!({
        "id": 12,
        "type": "monitor.inspect",
        "data": { "sessionId": 5, "pid": target_pid, "gen": 7, "facets": ["handles"] }
    });
    conn.send_json_line(&slow_req, 3000).expect("send slow inspect");
    std::thread::sleep(Duration::from_millis(200));
    let cancel_start = Instant::now();
    let cancel_req = serde_json::json!({
        "id": 13,
        "type": "monitor.inspect.cancel",
        "data": { "sessionId": 5 }
    });
    conn.send_json_line(&cancel_req, 3000).expect("send cancel");

    let mut rep12 = None;
    let mut rep13 = None;
    let deadline = Instant::now() + Duration::from_secs(4);
    while (rep12.is_none() || rep13.is_none()) && Instant::now() < deadline {
        if let Ok(msg) = conn.read_json_line(500) {
            match msg.get("re").and_then(|v| v.as_u64()) {
                Some(12) => rep12 = Some(msg),
                Some(13) => rep13 = Some(msg),
                _ => {}
            }
        }
    }
    let cancel_ms = cancel_start.elapsed().as_millis();
    assert!(cancel_ms < 2500, "inspect cancel took too long: {cancel_ms}ms");
    assert_eq!(rep13.expect("cancel reply")["data"]["cancelled"], true);
    assert_eq!(rep12.expect("cancelled inspect reply")["error"]["code"], "session_cancelled");

    let k_unconf = send_req_wait_reply(
        &mut conn,
        14,
        "monitor.kill",
        serde_json::json!({ "pid": target_pid, "tree": false, "confirmed": false }),
        &mut events,
    );
    assert_eq!(k_unconf["error"]["code"], "bad_request");

    let k_pid0 = send_req_wait_reply(
        &mut conn,
        15,
        "monitor.kill",
        serde_json::json!({ "pid": 0, "tree": false, "confirmed": true }),
        &mut events,
    );
    assert_eq!(k_pid0["error"]["code"], "invalid_pid");

    let k_pid4 = send_req_wait_reply(
        &mut conn,
        16,
        "monitor.kill",
        serde_json::json!({ "pid": 4, "tree": false, "confirmed": true }),
        &mut events,
    );
    assert_eq!(k_pid4["error"]["code"], "protected_pid");

    let k_self = send_req_wait_reply(
        &mut conn,
        17,
        "monitor.kill",
        serde_json::json!({ "pid": runner_pid, "tree": false, "confirmed": true }),
        &mut events,
    );
    assert_eq!(k_self["error"]["code"], "protected_pid");

    let k_dead = send_req_wait_reply(
        &mut conn,
        18,
        "monitor.kill",
        serde_json::json!({ "pid": dead_pid, "tree": false, "confirmed": true }),
        &mut events,
    );
    assert_eq!(k_dead["error"]["code"], "process_exited");

    let k_ok = send_req_wait_reply(
        &mut conn,
        19,
        "monitor.kill",
        serde_json::json!({ "pid": target_pid, "tree": true, "confirmed": true }),
        &mut events,
    );
    assert_eq!(k_ok["ok"], true);
    assert_eq!(k_ok["data"]["exitCode"], 0);
    assert_eq!(k_ok["data"]["tree"], true);
    let pskill_args = fs::read_to_string(lock_dir.join("pskill.log")).expect("pskill.log");
    assert_eq!(pskill_args.trim(), format!("-t -nobanner -accepteula {target_pid}"));

    let q = send_req_wait_reply(&mut conn, 20, "app.quit", serde_json::json!({}), &mut events);
    assert_eq!(q["ok"], true);
    drop(conn);
    assert!(runner.wait().unwrap().success());
    eprintln!("WAVE5_FEATURE2_PROOF: m5_section=true inspect_all_facets=true cancel_ms={cancel_ms} kill_guards=true");
}

#[test]
fn wave5_supervisor_concurrent_session_job_isolation_and_store_msix_overlap() {
    use syshub_runner::decode::decode_bytes;
    use syshub_runner::discovery::discover;
    use syshub_runner::inspect::{
        InspectFacet, InspectTarget, InspectToolsConfig, MAX_HANDLE_ROWS, ParsedDlls,
        parse_listdlls_output, run_process_inspect,
    };
    use syshub_runner::monitor::is_tool_eula_accepted;
    use syshub_runner::settings::HubSettings;
    use syshub_runner::supervise::{run_capture_in_session_job, run_capture_with_root};
    use syshub_runner::win32::{create_kill_on_close_job, terminate_job};

    let sup = Supervisor::new().expect("Supervisor::new");
    let cli_root = sup.cli_root();

    {
        let pre_cancel = CancelSignal::new().expect("cancel");
        pre_cancel.cancel();
        let cap = run_capture_with_root(
            &cli_root,
            &fake_tool_exe_path(),
            "--sleep 15000",
            None,
            Some(Duration::from_secs(10)),
            &pre_cancel,
        )
        .expect("pre-cancelled run_capture_with_root");
        assert!(cap.cancelled);
        assert!(cap.duration_ms < 500);
    }

    {
        let session_job = Arc::new(create_kill_on_close_job().expect("session_job"));
        let cancel_sess = CancelSignal::new().expect("cancel_sess");
        let cancel_sib = CancelSignal::new().expect("cancel_sib");
        let barrier = Arc::new(std::sync::Barrier::new(2));
        let fake_exe = fake_tool_exe_path();

        let root_a = Arc::clone(&cli_root);
        let sjob_a = Arc::clone(&session_job);
        let cs_a = cancel_sess.clone();
        let b_a = Arc::clone(&barrier);
        let exe_a = fake_exe.clone();
        let t_sess = std::thread::spawn(move || {
            b_a.wait();
            run_capture_in_session_job(
                &root_a,
                &sjob_a,
                &exe_a,
                "--sleep 15000",
                None,
                Some(Duration::from_secs(20)),
                &cs_a,
            )
        });

        let root_b = Arc::clone(&cli_root);
        let cs_b = cancel_sib.clone();
        let b_b = Arc::clone(&barrier);
        let exe_b = fake_exe;
        let t_sib = std::thread::spawn(move || {
            b_b.wait();
            run_capture_with_root(
                &root_b,
                &exe_b,
                "--sleep 600",
                None,
                Some(Duration::from_secs(10)),
                &cs_b,
            )
        });

        std::thread::sleep(Duration::from_millis(200));
        let cancel_start = Instant::now();
        cancel_sess.cancel();
        terminate_job(&session_job, 1);

        let res_sess = t_sess
            .join()
            .expect("session thread panicked")
            .expect("session capture");
        let cancel_elapsed_ms = cancel_start.elapsed().as_millis();
        assert!(
            cancel_elapsed_ms < 2500,
            "session_job cancel took too long: {cancel_elapsed_ms}ms"
        );
        assert!(
            res_sess.cancelled || res_sess.exit_code != 0,
            "session child must be terminated/cancelled: {res_sess:?}"
        );

        let res_sib = t_sib
            .join()
            .expect("sibling thread panicked")
            .expect("sibling capture");
        assert_eq!(
            res_sib.exit_code, 0,
            "sibling run_job must survive TerminateJobObject(session_job): {res_sib:?}"
        );
        assert!(!res_sib.cancelled);
        assert!(!res_sib.timed_out);
    }

    {
        let cancel_target = CancelSignal::new().expect("cancel_target");
        let cancel_sib = CancelSignal::new().expect("cancel_sib");
        let barrier = Arc::new(std::sync::Barrier::new(2));
        let fake_exe = fake_tool_exe_path();

        let root_a = Arc::clone(&cli_root);
        let ct_a = cancel_target.clone();
        let b_a = Arc::clone(&barrier);
        let exe_a = fake_exe.clone();
        let t_target = std::thread::spawn(move || {
            b_a.wait();
            run_capture_with_root(
                &root_a,
                &exe_a,
                "--sleep 15000",
                None,
                Some(Duration::from_secs(20)),
                &ct_a,
            )
        });

        let root_b = Arc::clone(&cli_root);
        let cs_b = cancel_sib.clone();
        let b_b = Arc::clone(&barrier);
        let exe_b = fake_exe;
        let t_sib = std::thread::spawn(move || {
            b_b.wait();
            run_capture_with_root(
                &root_b,
                &exe_b,
                "--sleep 600",
                None,
                Some(Duration::from_secs(10)),
                &cs_b,
            )
        });

        std::thread::sleep(Duration::from_millis(200));
        let cancel_start = Instant::now();
        cancel_target.cancel();

        let res_target = t_target
            .join()
            .expect("target thread panicked")
            .expect("target capture");
        assert!(
            cancel_start.elapsed().as_millis() < 2500,
            "CancelSignal::cancel() took too long"
        );
        assert!(
            res_target.cancelled,
            "CancelSignal::cancel() must report cancelled=true deterministically: {res_target:?}"
        );

        let res_sib = t_sib
            .join()
            .expect("sibling thread panicked")
            .expect("sibling capture");
        assert_eq!(res_sib.exit_code, 0);
        assert!(!res_sib.cancelled);
    }

    let snap = discover(&HubSettings::default(), false);
    let mut store_overlap_rounds = 0usize;
    let mut store_multifacet_ok = false;
    if snap.install_info.is_store_package {
        let find_exe = |id: &str| {
            snap.tools
                .iter()
                .find(|t| t.id.eq_ignore_ascii_case(id))
                .map(|t| PathBuf::from(&t.full_executable_path))
                .filter(|p| p.is_file())
        };
        if let (Some(pslist_exe), Some(listdlls_exe)) = (find_exe("pslist"), find_exe("listdlls"))
            && is_tool_eula_accepted("pslist", "PsList")
            && is_tool_eula_accepted("Listdlls", "ListDLLs")
        {
            let self_pid = std::process::id();
            for round in 0..10 {
                let sjob = Arc::new(create_kill_on_close_job().expect("store session_job"));
                let barrier = Arc::new(std::sync::Barrier::new(2));

                let r1 = Arc::clone(&cli_root);
                let b1 = Arc::clone(&barrier);
                let p_exe = pslist_exe.clone();
                let t1 = std::thread::spawn(move || {
                    let c = CancelSignal::new().expect("c1");
                    b1.wait();
                    run_capture_with_root(
                        &r1,
                        &p_exe,
                        "-nobanner",
                        None,
                        Some(Duration::from_secs(15)),
                        &c,
                    )
                });

                let r2 = Arc::clone(&cli_root);
                let sj2 = Arc::clone(&sjob);
                let b2 = Arc::clone(&barrier);
                let l_exe = listdlls_exe.clone();
                let t2 = std::thread::spawn(move || {
                    let c = CancelSignal::new().expect("c2");
                    b2.wait();
                    run_capture_in_session_job(
                        &r2,
                        &sj2,
                        &l_exe,
                        &format!("{self_pid} -nobanner"),
                        None,
                        Some(Duration::from_secs(15)),
                        &c,
                    )
                });

                let cap_p = t1
                    .join()
                    .expect("pslist thread")
                    .unwrap_or_else(|e| panic!("Store MSIX pslist failed on round {round}: {e}"));
                let cap_l = t2
                    .join()
                    .expect("listdlls thread")
                    .unwrap_or_else(|e| panic!("Store MSIX Listdlls failed on round {round}: {e}"));

                assert_eq!(cap_p.exit_code, 0, "pslist exit on round {round}");
                let combined_l = format!(
                    "{}\n{}",
                    decode_bytes(&cap_l.stdout),
                    decode_bytes(&cap_l.stderr)
                );
                match parse_listdlls_output(&combined_l) {
                    ParsedDlls::Ready { rows, .. } => {
                        assert!(!rows.is_empty(), "Listdlls rows empty on round {round}");
                    }
                    other => panic!("Listdlls parse failed on round {round}: {other:?}"),
                }
                store_overlap_rounds += 1;
            }

            if let (Some(sigcheck_exe), Some(handle_exe)) =
                (find_exe("sigcheck"), find_exe("handle"))
                && is_tool_eula_accepted("sigcheck", "Sigcheck")
                && is_tool_eula_accepted("handle", "Handle")
            {
                let cancel = CancelSignal::new().expect("cancel");
                let tools = InspectToolsConfig {
                    sigcheck_exe: Some(sigcheck_exe),
                    listdlls_exe: Some(listdlls_exe),
                    handle_exe: Some(handle_exe),
                    pskill_exe: None,
                    auto_accept_eula: false,
                };
                let reply = run_process_inspect(
                    &cli_root,
                    &cancel,
                    &tools,
                    99,
                    InspectTarget {
                        pid: self_pid,
                        generation: 1,
                        runner_pid: 1,
                        ui_pid: None,
                    },
                    &[
                        InspectFacet::Overview,
                        InspectFacet::Signature,
                        InspectFacet::Dlls,
                        InspectFacet::Handles,
                    ],
                    MAX_HANDLE_ROWS,
                )
                .expect("multi-facet real Store MSIX run_process_inspect");
                assert_eq!(reply.process_state, "alive");
                let sig = reply.signature.expect("sig facet");
                assert_eq!(sig.status, "ready", "Store sigcheck facet: {sig:?}");
                let dlls = reply.dlls.expect("dlls facet");
                assert_eq!(dlls.status, "ready", "Store Listdlls facet: {dlls:?}");
                assert!(!dlls.rows.is_empty());
                let handles = reply.handles.expect("handles facet");
                assert!(
                    handles.status == "ready" || handles.status == "truncated_ready",
                    "Store handle facet: {handles:?}"
                );
                store_multifacet_ok = true;
            }
        }
    }

    eprintln!(
        "WAVE5_APPX_JOB_PROOF: session_job_isolated=true cancel_signal_isolated=true store_overlap_rounds={store_overlap_rounds}/10 store_multifacet_ok={store_multifacet_ok}"
    );
}

#[test]
fn wave6c_external_detached_store_msix_fallback_zero_orphans_and_preserves_external() {
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Threading::CREATE_NO_WINDOW;

    use syshub_runner::discovery::discover;
    use syshub_runner::inspect::{
        InspectFacet, InspectTarget, InspectToolsConfig, MAX_HANDLE_ROWS, run_process_inspect,
    };
    use syshub_runner::monitor::is_tool_eula_accepted;
    use syshub_runner::settings::HubSettings;
    use syshub_runner::supervise::run_capture_with_root;

    let snap = discover(&HubSettings::default(), false);
    if !snap.install_info.is_store_package {
        eprintln!("WAVE6C_EXT_STORE_PROOF: skipped (no Store Sysinternals package installed)");
        return;
    }

    let find_exe = |id: &str| {
        snap.tools
            .iter()
            .find(|t| t.id.eq_ignore_ascii_case(id))
            .map(|t| PathBuf::from(&t.full_executable_path))
            .filter(|p| p.is_file())
    };
    let (Some(pslist_exe), Some(sigcheck_exe), Some(listdlls_exe), Some(handle_exe)) = (
        find_exe("pslist"),
        find_exe("sigcheck"),
        find_exe("listdlls"),
        find_exe("handle"),
    ) else {
        eprintln!("WAVE6C_EXT_STORE_PROOF: skipped (missing Store tools)");
        return;
    };
    if !(is_tool_eula_accepted("pslist", "PsList")
        && is_tool_eula_accepted("sigcheck", "Sigcheck")
        && is_tool_eula_accepted("Listdlls", "ListDLLs")
        && is_tool_eula_accepted("handle", "Handle"))
    {
        eprintln!("WAVE6C_EXT_STORE_PROOF: skipped (EULAs not pre-accepted)");
        return;
    }

    // 1. Spawn an external detached Store `pslist.exe -nobanner -s 10` OUTSIDE `cli_root`,
    //    activating the shared per-session Microsoft.SysinternalsSuite AppX container outside
    //    `cli_root` (exactly as happens when the user opens detached Process Explorer / ZoomIt).
    let mut ext_store = ChildGuard::new(
        Command::new(&pslist_exe)
            .args(["-nobanner", "-s", "10"])
            .creation_flags(CREATE_NO_WINDOW)
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .expect("spawn external detached Store pslist.exe"),
    );
    std::thread::sleep(Duration::from_millis(350));
    assert!(
        ext_store.try_wait().expect("check ext_store").is_none(),
        "external detached Store pslist must still be alive before testing fallback"
    );

    let sup = Supervisor::new().expect("Supervisor::new");
    let cli_root = sup.cli_root();

    for round in 0..3 {
        let cancel = CancelSignal::new().expect("cancel");
        let cap = run_capture_with_root(
            &cli_root,
            &pslist_exe,
            "-nobanner",
            None,
            Some(Duration::from_secs(15)),
            &cancel,
        )
        .unwrap_or_else(|e| {
            panic!("fallback Store pslist failed on round {round} with external Store active: {e}")
        });
        assert_eq!(cap.exit_code, 0, "round {round} pslist exit_code");
    }

    let self_pid = std::process::id();
    let inspect_cancel = CancelSignal::new().expect("inspect_cancel");
    let tools = InspectToolsConfig {
        sigcheck_exe: Some(sigcheck_exe),
        listdlls_exe: Some(listdlls_exe),
        handle_exe: Some(handle_exe),
        pskill_exe: None,
        auto_accept_eula: false,
    };
    let reply = run_process_inspect(
        &cli_root,
        &inspect_cancel,
        &tools,
        777,
        InspectTarget {
            pid: self_pid,
            generation: 1,
            runner_pid: 1,
            ui_pid: None,
        },
        &[
            InspectFacet::Overview,
            InspectFacet::Signature,
            InspectFacet::Dlls,
            InspectFacet::Handles,
        ],
        MAX_HANDLE_ROWS,
    )
    .expect("run_process_inspect with external Store process active");
    assert_eq!(reply.process_state, "alive");
    assert_eq!(reply.signature.as_ref().map(|s| s.status.as_str()), Some("ready"));
    assert_eq!(reply.dlls.as_ref().map(|d| d.status.as_str()), Some("ready"));
    let h_status = reply.handles.as_ref().map(|h| h.status.as_str()).unwrap_or_default();
    assert!(
        h_status == "ready" || h_status == "truncated_ready",
        "unexpected handles status: {h_status}"
    );

    let long_cancel = CancelSignal::new().expect("long_cancel");
    let long_root = Arc::clone(&cli_root);
    let long_exe = pslist_exe.clone();
    let long_thread = std::thread::spawn(move || {
        run_capture_with_root(
            &long_root,
            &long_exe,
            "-nobanner -s 15",
            None,
            Some(Duration::from_secs(20)),
            &long_cancel,
        )
    });
    std::thread::sleep(Duration::from_millis(450));
    let kill_start = Instant::now();
    sup.terminate_all_cli();
    let long_res = long_thread
        .join()
        .expect("long_thread panicked")
        .expect("fallback long capture");
    let kill_ms = kill_start.elapsed().as_millis();
    assert!(
        kill_ms < 3000,
        "Supervisor::terminate_all_cli() did not kill fallback Store child promptly ({kill_ms}ms)"
    );
    assert_ne!(
        long_res.exit_code, 0,
        "fallback Store child should have been terminated by terminate_all_cli(): {long_res:?}"
    );

    let after_ext_store_alive = ext_store.try_wait().expect("ext_store after").is_none();
    assert!(
        after_ext_store_alive,
        "external detached Store process MUST remain alive after terminate_all_cli()!"
    );

    drop(ext_store);
    eprintln!(
        "WAVE6C_EXT_STORE_PROOF: pslist_rounds=3/3 inspect_all_facets=ok terminate_all_cli_ms={kill_ms} AFTER_EXT_STORE_ALIVE={after_ext_store_alive}"
    );
}

#[test]
fn wave6c_end_tree_rejects_runner_ancestor_pid_and_ui_open_error_exits_nonzero() {
    use windows_sys::Win32::System::Threading::CreateMutexW;

    {
        let inst = unique_instance("anc");
        let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
        let _app_guard = TempPathGuard::new(identity.app_data_dir());
        let fake_dir = TempPathGuard::new(std::env::temp_dir().join(format!("syshub-anc-{inst}")));
        let lock_dir = fake_dir.path().join("locks");
        let _ = fs::remove_dir_all(identity.app_data_dir());
        let _ = fs::remove_dir_all(fake_dir.path());
        fs::create_dir_all(&lock_dir).unwrap();
        fs::copy(fake_tool_exe_path(), fake_dir.path().join("pskill.exe")).unwrap();
        fs::write(
            fake_dir.path().join("fake_config.txt"),
            format!("sleep_ms=0\nlock_dir={}\n", lock_dir.display()),
        )
        .unwrap();

        let runner = spawn_fake_tools_runner(&inst);
        let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
        let mut events = Vec::new();
        let h = send_req_wait_reply(
            &mut conn,
            1,
            "hello",
            serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
            &mut events,
        );
        assert_eq!(h["ok"], true);
        let p = send_req_wait_reply(
            &mut conn,
            2,
            "settings.patch",
            serde_json::json!({
                "customToolsDirectory": fake_dir.path().to_string_lossy(),
                "autoAcceptEula": true
            }),
            &mut events,
        );
        assert_eq!(p["ok"], true);

        let ancestor_pid = std::process::id();
        let k_anc = send_req_wait_reply(
            &mut conn,
            3,
            "monitor.kill",
            serde_json::json!({ "pid": ancestor_pid, "tree": true, "confirmed": true }),
            &mut events,
        );
        assert_eq!(k_anc["ok"], false, "tree kill on Runner ancestor must fail");
        assert_eq!(k_anc["error"]["code"], "protected_pid");
        assert!(
            !lock_dir.join("pskill.log").exists(),
            "pskill.exe must NEVER be spawned for an ancestor PID!"
        );

        let q = send_req_wait_reply(&mut conn, 4, "app.quit", serde_json::json!({}), &mut events);
        assert_eq!(q["ok"], true);
        drop(conn);
        assert!(runner.wait().unwrap().success());
    }

    {
        let inst = unique_instance("uiopenfail");
        let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
        let _app_guard = TempPathGuard::new(identity.app_data_dir());
        let _ = fs::remove_dir_all(identity.app_data_dir());

        let mutex_w = to_wide(identity.mutex_name());
        let raw_mutex = unsafe { CreateMutexW(std::ptr::null(), 1, mutex_w.as_ptr()) };
        let mutex_guard =
            syshub_runner::win32::OwnedHandle::new(raw_mutex).expect("create uiopenfail mutex");

        let (tx, rx) = mpsc::channel::<PipeServerEvent>();
        let mut mock_primary = PipeServer::start(identity.pipe_name(), identity.pipe_sddl(), tx)
            .expect("start mock primary pipe");

        let my_pid = std::process::id();
        let responder = std::thread::spawn(move || {
            let mut client_handle = None;
            let deadline = Instant::now() + Duration::from_secs(5);
            while Instant::now() < deadline {
                match rx.recv_timeout(Duration::from_millis(100)) {
                    Ok(PipeServerEvent::Connected { handle, .. }) => {
                        client_handle = Some(handle);
                    }
                    Ok(PipeServerEvent::Request { envelope, .. }) => {
                        if let Some(h) = client_handle.as_ref() {
                            if envelope.msg_type == "hello" {
                                let ok_hello = serde_json::json!({
                                    "re": envelope.id,
                                    "ok": true,
                                    "data": { "protocolVersion": PROTOCOL_VERSION, "runnerPid": my_pid }
                                });
                                h.send_control(format!("{ok_hello}\n"));
                            } else if envelope.msg_type == "ui.open" {
                                let fail_open = serde_json::json!({
                                    "re": envelope.id,
                                    "ok": false,
                                    "error": { "code": "ui_open_failed", "message": "SysHub.UI.exe missing" }
                                });
                                h.send_control(format!("{fail_open}\n"));
                                break;
                            }
                        }
                    }
                    _ => {}
                }
            }
        });

        let st = Command::new(runner_exe_path())
            .args(["--instance", &inst, "--no-ui"])
            .status()
            .expect("spawn secondary runner");
        assert!(
            !st.success(),
            "secondary Runner must exit non-zero when primary rejects ui.open with ok=false, got {st}"
        );

        let _ = responder.join();
        mock_primary.shutdown();
        drop(mutex_guard);
    }

    eprintln!("WAVE6C_GUARD_PROOF: ancestor_tree_kill_blocked=true ui_open_error_exits_nonzero=true");
}

#[test]
fn wave6c_fallback_app_quit_mid_inspect_leaves_zero_suspended_orphans() {
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::Threading::CREATE_NO_WINDOW;

    use syshub_runner::discovery::discover;
    use syshub_runner::monitor::is_tool_eula_accepted;
    use syshub_runner::settings::HubSettings;
    use syshub_runner::win32::OwnedHandle;

    let snap = discover(&HubSettings::default(), false);
    if !snap.install_info.is_store_package {
        eprintln!("WAVE6C_QUIT_ORPHAN_PROOF: skipped (no Store Sysinternals package installed)");
        return;
    }
    let find_exe = |id: &str| {
        snap.tools
            .iter()
            .find(|t| t.id.eq_ignore_ascii_case(id))
            .map(|t| PathBuf::from(&t.full_executable_path))
            .filter(|p| p.is_file())
    };
    let Some(pslist_exe) = find_exe("pslist") else {
        return;
    };
    if !(is_tool_eula_accepted("pslist", "PsList")
        && is_tool_eula_accepted("sigcheck", "Sigcheck")
        && is_tool_eula_accepted("Listdlls", "ListDLLs")
        && is_tool_eula_accepted("handle", "Handle"))
    {
        return;
    }

    let list_children_of = |parent_pid: u32| -> Vec<(u32, String)> {
        let mut found = Vec::new();
        let raw = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        let Some(h) = OwnedHandle::new(raw) else {
            return found;
        };
        let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
        entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;
        let mut ok = unsafe { Process32FirstW(h.raw(), &mut entry) };
        while ok != 0 {
            if entry.th32ParentProcessID == parent_pid {
                let name = unsafe { from_wide_ptr(entry.szExeFile.as_ptr()) };
                found.push((entry.th32ProcessID, name));
            }
            ok = unsafe { Process32NextW(h.raw(), &mut entry) };
        }
        found
    };

    let mut ext_store = ChildGuard::new(
        Command::new(&pslist_exe)
            .args(["-nobanner", "-s", "20"])
            .creation_flags(CREATE_NO_WINDOW)
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .expect("spawn external detached Store pslist"),
    );
    std::thread::sleep(Duration::from_millis(300));
    assert!(ext_store.try_wait().unwrap().is_none());

    let self_pid = std::process::id();
    for (idx, delay_ms) in [15u64, 30, 45, 75, 120].into_iter().enumerate() {
        let inst = unique_instance(&format!("qrace{idx}"));
        let identity = RunnerIdentity::current(Some(inst.clone())).unwrap();
        let _app_guard = TempPathGuard::new(identity.app_data_dir());
        let _ = fs::remove_dir_all(identity.app_data_dir());

        let runner = ChildGuard::new(
            Command::new(runner_exe_path())
                .args(["--instance", &inst, "--no-ui"])
                .spawn()
                .expect("spawn runner"),
        );
        let runner_pid = runner.id();

        let mut conn = connect_with_retry(&identity.pipe_name(), Duration::from_secs(8));
        let mut events = Vec::new();
        let h = send_req_wait_reply(
            &mut conn,
            1,
            "hello",
            serde_json::json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }),
            &mut events,
        );
        assert_eq!(h["ok"], true);
        let p = send_req_wait_reply(
            &mut conn,
            2,
            "settings.patch",
            serde_json::json!({ "autoAcceptEula": false }),
            &mut events,
        );
        assert_eq!(p["ok"], true);

        for req_id in [3u64, 4u64] {
            let inspect_req = serde_json::json!({
                "id": req_id,
                "type": "monitor.inspect",
                "data": {
                    "sessionId": req_id,
                    "pid": self_pid,
                    "gen": 1,
                    "facets": ["overview", "signature", "dlls", "handles"]
                }
            });
            conn.send_json_line(&inspect_req, 1500)
                .expect("send mid-quit inspect");
        }

        std::thread::sleep(Duration::from_millis(delay_ms));
        let quit_req = serde_json::json!({ "id": 5, "type": "app.quit", "data": {} });
        let _ = conn.send_json_line(&quit_req, 1500);
        drop(conn);

        let st = runner.wait().expect("wait runner exit");
        assert!(st.success(), "runner exit failed on trial {idx}: {st}");

        std::thread::sleep(Duration::from_millis(120));
        let orphans = list_children_of(runner_pid);
        assert!(
            orphans.is_empty(),
            "trial {idx} (delay={delay_ms}ms) leaked suspended/running orphans for runner_pid={runner_pid}: {orphans:?}"
        );
        assert!(
            ext_store.try_wait().unwrap().is_none(),
            "external detached Store process died on trial {idx}!"
        );
    }

    drop(ext_store);
    eprintln!("WAVE6C_QUIT_ORPHAN_PROOF: trials=5/5 orphans=0 external_store_survived=true");
}
