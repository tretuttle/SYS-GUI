#![cfg_attr(windows, windows_subsystem = "windows")]

use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();

    if let Ok(exe) = std::env::current_exe()
        && let Some(dir) = exe.parent()
    {
        let reconnect_cfg = dir.join("fake_ui_reconnect.txt");
        if reconnect_cfg.is_file()
            && let Some(pipe_idx) = args.iter().position(|a| a == "--pipe")
            && let Some(pipe_name) = args.get(pipe_idx + 1)
        {
            run_fake_ui_reconnect(&reconnect_cfg, pipe_name);
            return;
        }

        let handshake_cfg = dir.join("fake_ui_handshake.txt");
        if handshake_cfg.is_file()
            && let Some(pipe_idx) = args.iter().position(|a| a == "--pipe")
            && let Some(pipe_name) = args.get(pipe_idx + 1)
        {
            run_fake_ui_handshake(&handshake_cfg, pipe_name);
            return;
        }

        let rec_cfg = dir.join("fake_ui_record.txt");
        if rec_cfg.is_file() && args.iter().any(|a| a == "--pipe") {
            if let Ok(out_path) = fs::read_to_string(&rec_cfg) {
                let target = PathBuf::from(out_path.trim());
                let _ = fs::write(&target, args.join("\n"));
            }
            return;
        }
    }

    if let Ok(exe) = std::env::current_exe()
        && let Some(dir) = exe.parent()
    {
        let cfg_path = dir.join("fake_config.txt");
        if cfg_path.is_file() && !args.iter().any(|a| a.starts_with("--")) {
            run_fake_sampler(&cfg_path, &args);
            return;
        }
    }

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--sleep" => {
                if let Some(ms) = args.get(i + 1).and_then(|s| s.parse::<u64>().ok()) {
                    thread::sleep(Duration::from_millis(ms));
                    i += 2;
                    continue;
                }
            }
            "--pid-file" => {
                if let Some(path) = args.get(i + 1) {
                    let _ = fs::write(path, std::process::id().to_string());
                    i += 2;
                    continue;
                }
            }
            "--flood" => {
                if let Some(total) = args.get(i + 1).and_then(|s| s.parse::<usize>().ok()) {
                    let line = b"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde\n";
                    let mut out = std::io::stdout().lock();
                    let mut written = 0usize;
                    while written < total {
                        let take = (total - written).min(line.len());
                        let _ = out.write_all(&line[..take]);
                        written += take;
                    }
                    let _ = out.flush();
                    i += 2;
                    continue;
                }
            }
            "--utf16-no-bom" => {
                let text = args.get(i + 1).map(String::as_str).unwrap_or("Hello UTF-16LE");
                let mut bytes = Vec::with_capacity(text.len() * 2 + 4);
                for u in text.encode_utf16() {
                    bytes.extend_from_slice(&u.to_le_bytes());
                }
                bytes.extend_from_slice(&[b'\r', 0, b'\n', 0]);
                let mut out = std::io::stdout().lock();
                let _ = out.write_all(&bytes);
                let _ = out.flush();
                i += 2;
                continue;
            }
            "--fork-grandchild-and-stay" => {
                let sleep_ms = args
                    .get(i + 1)
                    .and_then(|s| s.parse::<u64>().ok())
                    .unwrap_or(60_000);
                let pids_file = args.get(i + 2).cloned();
                let exe = std::env::current_exe().expect("current_exe");
                let mut child = Command::new(&exe)
                    .args(["--sleep", &sleep_ms.to_string()])
                    .stdin(Stdio::null())
                    .stdout(Stdio::inherit())
                    .stderr(Stdio::inherit())
                    .spawn()
                    .expect("spawn grandchild");
                let child_pid = child.id();
                if let Some(pf) = pids_file {
                    let _ = fs::write(pf, format!("{},{}\n", std::process::id(), child_pid));
                }
                println!("READY:{},{}", std::process::id(), child_pid);
                let _ = std::io::stdout().flush();
                let _ = child.wait();
                return;
            }
            "--fork-grandchild-and-exit" => {
                let sleep_ms = args
                    .get(i + 1)
                    .and_then(|s| s.parse::<u64>().ok())
                    .unwrap_or(30_000);
                let pid_file = args.get(i + 2).cloned();
                let exe = std::env::current_exe().expect("current_exe");
                #[allow(clippy::zombie_processes)]
                let child = Command::new(&exe)
                    .args(["--sleep", &sleep_ms.to_string()])
                    .stdin(Stdio::null())
                    .stdout(Stdio::inherit())
                    .stderr(Stdio::inherit())
                    .spawn()
                    .expect("spawn grandchild");
                let child_pid = child.id();
                if let Some(pf) = pid_file {
                    let _ = fs::write(pf, child_pid.to_string());
                }
                println!("PARENT_EXIT:{child_pid}");
                let _ = std::io::stdout().flush();
                return;
            }
            _ => {}
        }
        i += 1;
    }
}

fn run_fake_sampler(cfg_path: &Path, args: &[String]) {
    let content = fs::read_to_string(cfg_path).unwrap_or_default();
    let mut sleep_ms: u64 = 0;
    let mut psinfo_first_sleep_ms: Option<u64> = None;
    let mut lock_dir: Option<PathBuf> = None;
    let mut stdout_override: Option<String> = None;
    let mut tree_exit_code: Option<i32> = None;
    let mut listdlls_denied = false;
    let mut handle_empty = false;
    let mut handle_sleep_ms: u64 = 0;
    let mut handle_count: usize = 5;

    for line in content.lines() {
        if let Some((k, v)) = line.split_once('=') {
            match k.trim() {
                "sleep_ms" => sleep_ms = v.trim().parse().unwrap_or(0),
                "psinfo_first_sleep_ms" => psinfo_first_sleep_ms = v.trim().parse().ok(),
                "lock_dir" => lock_dir = Some(PathBuf::from(v.trim())),
                "stdout" => stdout_override = Some(v.to_string()),
                "tree_exit_code" => tree_exit_code = v.trim().parse().ok(),
                "listdlls_denied" => listdlls_denied = v.trim() == "1",
                "handle_empty" => handle_empty = v.trim() == "1",
                "handle_sleep_ms" => handle_sleep_ms = v.trim().parse().unwrap_or(0),
                "handle_count" => handle_count = v.trim().parse().unwrap_or(5),
                _ => {}
            }
        }
    }

    let exe_stem = std::env::current_exe()
        .ok()
        .and_then(|p| p.file_stem().map(|s| s.to_string_lossy().to_ascii_lowercase()))
        .unwrap_or_default();

    if exe_stem.starts_with("sigcheck") {
        if sleep_ms > 0 {
            thread::sleep(Duration::from_millis(sleep_ms));
        }
        println!(
            "Path,Verified,Date,Publisher,Company,Description,Product,Product Version,File Version,Machine Type"
        );
        // The real tool prints the path it was asked about, and the runner takes a verdict only for that file.
        let path = args.last().map_or(r"c:\fake\tool.exe", String::as_str);
        println!(
            "\"{path}\",\"Signed\",\"5:01 PM 11/11/2026\",\"Fake Publisher\",\"Fake Corp\",\"Fake Tool\",\"Fake Suite\",\"1.0.0.0\",\"1.0.0.0\",\"64-bit\""
        );
        return;
    }

    if exe_stem.starts_with("listdlls") {
        if sleep_ms > 0 {
            thread::sleep(Duration::from_millis(sleep_ms));
        }
        if listdlls_denied {
            println!("Error opening process: Access is denied.");
            return;
        }
        println!("------------------------------------------------------------------------------");
        println!("fake_tool.exe pid: 1234");
        println!("Command line: \"C:\\Program Files\\Fake\\fake_tool.exe\" --sleep 30000");
        println!();
        println!("Base                Size      Path");
        println!("0x00007ff600010000  0x4c000   C:\\Program Files\\Fake\\fake_tool.exe");
        println!("0x00007ffbc7350000  0x26c000  C:\\Windows\\SYSTEM32\\ntdll.dll");
        return;
    }

    if exe_stem.starts_with("handle") {
        if handle_sleep_ms > 0 {
            thread::sleep(Duration::from_millis(handle_sleep_ms));
        }
        if handle_empty {
            println!("No matching handles found.");
            std::process::exit(1);
        }
        // The real tool prints the PID it was asked about, and the runner lists only rows about that PID.
        let pid = args.iter().skip_while(|arg| *arg != "-p").nth(1).map_or("1234", String::as_str);
        println!("Process,PID,User,Handle,Type,Share Flags,Name,Access Mask");
        for idx in 0..handle_count {
            let hval = (idx + 1) * 4;
            let htype = if idx % 2 == 0 { "File" } else { "Event" };
            let name = if idx == 0 {
                r"C:\Temp\folder, with comma\sample.txt"
            } else {
                r"\Device\ConDrv"
            };
            println!(
                "fake_tool.exe,{pid},TEST\\user,0x{hval:08X},{htype},,{name},READ_CONTROL|SYNCHRONIZE"
            );
        }
        return;
    }

    if exe_stem.starts_with("pskill") {
        if let Some(dir) = lock_dir.as_ref() {
            let _ = fs::create_dir_all(dir);
            let _ = fs::write(dir.join("pskill.log"), args.join(" "));
        }
        println!("Process terminated.");
        return;
    }

    if exe_stem.starts_with("psinfo") {
        let dir = cfg_path.parent().unwrap_or_else(|| Path::new("."));
        let count_path = dir.join("psinfo_calls.txt");
        let calls: u32 = fs::read_to_string(&count_path)
            .ok()
            .and_then(|s| s.trim().parse().ok())
            .unwrap_or(0)
            + 1;
        let _ = fs::write(&count_path, calls.to_string());
        if calls == 1
            && let Some(first_ms) = psinfo_first_sleep_ms
        {
            thread::sleep(Duration::from_millis(first_ms));
        }
        let text = concat!(
            "System information for \\\\FAKE-HOST:\r\n",
            "Processors:                8\r\n",
            "Processor type:            Fake Test CPU 8-Core\r\n",
            "Physical memory:           32768 MB\r\n"
        );
        let mut bytes = Vec::with_capacity(text.len() * 2);
        for u in text.encode_utf16() {
            bytes.extend_from_slice(&u.to_le_bytes());
        }
        let mut out = std::io::stdout().lock();
        let _ = out.write_all(&bytes);
        let _ = out.flush();
        return;
    }

    if exe_stem.starts_with("tcpvcon") {
        println!("TCP,fake.exe,4242,LISTENING,0.0.0.0,0.0.0.0");
        println!("TCPV6,fake.exe,4242,LISTENING,[0:0:0:0:0:0:0:0],[0:0:0:0:0:0:0:0]");
        return;
    }

    let pid = std::process::id();
    let lock_file = lock_dir.as_ref().map(|dir| {
        let _ = fs::create_dir_all(dir);
        let lf = dir.join(format!("active_{pid}.lock"));
        let _ = fs::write(&lf, "1");
        let active_count = fs::read_dir(dir)
            .map(|rd| {
                rd.flatten()
                    .filter(|e| {
                        e.file_name()
                            .to_string_lossy()
                            .starts_with("active_")
                    })
                    .count()
            })
            .unwrap_or(1);

        let peak_path = dir.join("peak.txt");
        let prev_peak: usize = fs::read_to_string(&peak_path)
            .ok()
            .and_then(|s| s.trim().parse().ok())
            .unwrap_or(0);
        if active_count > prev_peak {
            let _ = fs::write(&peak_path, active_count.to_string());
        }
        if let Ok(mut log) = OpenOptions::new()
            .create(true)
            .append(true)
            .open(dir.join("runs.log"))
        {
            let _ = writeln!(log, "pid={pid} active={active_count} args={args:?}");
        }
        lf
    });

    if sleep_ms > 0 {
        thread::sleep(Duration::from_millis(sleep_ms));
    }

    if let Some(lf) = lock_file {
        let _ = fs::remove_file(lf);
    }

    if let Some(custom_out) = stdout_override {
        println!("{custom_out}");
        return;
    }

    let is_tree = args.iter().any(|a| a.eq_ignore_ascii_case("-t"));
    if is_tree
        && let Some(code) = tree_exit_code
        && code != 0
    {
        std::process::exit(code);
    }
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() % 3600)
        .unwrap_or(10);
    let m = secs / 60;
    let s = secs % 60;

    if is_tree {
        println!("Process information for FAKE-HOST:\n");
        println!("Name                             Pid Pri Thd  Hnd      VM      WS    Priv");
        println!("Idle                               0   0  16    0       8       8      60");
        println!("  System                           4   8 100 1000   15328   10664      88");
        println!("    fake_worker                 4242   8   4   50  123456   32768   16384");
    } else {
        println!("Process information for FAKE-HOST:\n");
        println!("Name                Pid Pri Thd  Hnd   Priv        CPU Time    Elapsed Time");
        println!("Idle                  0   0  16    0     60    10:{m:02}:{s:02}.000     1:{m:02}:{s:02}.000");
        println!("System                4   8 100 1000     88     0:01:00.000     1:{m:02}:{s:02}.000");
        println!("fake_worker        4242   8   4   50  16384     0:00:10.500     0:10:00.000");
    }
}

fn run_fake_ui_handshake(cfg_path: &Path, pipe_name: &str) {
    let Ok(cfg_text) = fs::read_to_string(cfg_path) else {
        return;
    };
    let lines: Vec<&str> = cfg_text.lines().map(str::trim).collect();
    if lines.len() < 3 {
        return;
    }
    let ready_signal = PathBuf::from(lines[0]);
    let hello_done = PathBuf::from(lines[1]);
    let log_file = PathBuf::from(lines[2]);

    let mut conn = {
        let deadline = std::time::Instant::now() + Duration::from_secs(5);
        loop {
            match syshub_runner::pipe::PipeClientConnection::connect(pipe_name, 500) {
                Ok(c) => break c,
                Err(_) if std::time::Instant::now() < deadline => {
                    thread::sleep(Duration::from_millis(25));
                }
                Err(e) => {
                    let _ = fs::write(&log_file, format!("CONNECT_ERR:{e}\n"));
                    return;
                }
            }
        }
    };

    let mut log_lines: Vec<String> = Vec::new();
    let hello = serde_json::json!({
        "id": 1,
        "type": "hello",
        "data": { "role": "ui", "protocolVersion": syshub_runner::protocol::PROTOCOL_VERSION }
    })
    .to_string()
        + "\n";
    let _ = conn.write_all_timeout(hello.as_bytes(), 2000);
    if let Ok(line) = conn.read_line_timeout(2000) {
        log_lines.push(format!("HELLO_REPLY:{line}"));
    }

    let _ = fs::write(&hello_done, "ok");

    let wait_deadline = std::time::Instant::now() + Duration::from_secs(5);
    while !ready_signal.is_file() && std::time::Instant::now() < wait_deadline {
        if let Ok(line) = conn.read_line_timeout(60) {
            log_lines.push(format!("BEFORE_READY:{line}"));
        }
    }

    if let Ok(line) = conn.read_line_timeout(50) {
        log_lines.push(format!("BEFORE_READY:{line}"));
    }

    let ready = serde_json::json!({
        "id": 2,
        "type": "ui.ready",
        "data": { "hwnd": 0 }
    })
    .to_string()
        + "\n";
    let _ = conn.write_all_timeout(ready.as_bytes(), 2000);

    let after_deadline = std::time::Instant::now() + Duration::from_secs(3);
    let mut saw_activate = false;
    while !saw_activate && std::time::Instant::now() < after_deadline {
        if let Ok(line) = conn.read_line_timeout(150) {
            if line.contains("\"ui.activate\"") {
                saw_activate = true;
            }
            log_lines.push(format!("AFTER_READY:{line}"));
        }
    }

    let _ = fs::write(&log_file, log_lines.join("\n") + "\n");
}

fn run_fake_ui_reconnect(cfg_path: &Path, pipe_name: &str) {
    let Ok(cfg_text) = fs::read_to_string(cfg_path) else {
        return;
    };
    let lines: Vec<&str> = cfg_text.lines().map(str::trim).collect();
    if lines.len() < 4 {
        return;
    }
    let fake_tools_dir = PathBuf::from(lines[0]);
    let reconnected_signal = PathBuf::from(lines[1]);
    let log_file = PathBuf::from(lines[2]);
    let quit_signal = PathBuf::from(lines[3]);

    let connect_ui = || {
        let deadline = std::time::Instant::now() + Duration::from_secs(5);
        loop {
            match syshub_runner::pipe::PipeClientConnection::connect(pipe_name, 500) {
                Ok(c) => return Some(c),
                Err(_) if std::time::Instant::now() < deadline => {
                    thread::sleep(Duration::from_millis(25));
                }
                Err(_) => return None,
            }
        }
    };

    let mut log_lines: Vec<String> = Vec::new();
    let Some(mut conn1) = connect_ui() else {
        let _ = fs::write(&log_file, "CONN1_ERR\n");
        return;
    };
    let hello = serde_json::json!({
        "id": 1,
        "type": "hello",
        "data": { "role": "ui", "protocolVersion": syshub_runner::protocol::PROTOCOL_VERSION }
    });
    let _ = conn1.send_json_line(&hello, 2000);
    let _ = conn1.read_json_line(2000);
    let ready = serde_json::json!({ "id": 2, "type": "ui.ready", "data": { "hwnd": 111 } });
    let _ = conn1.send_json_line(&ready, 2000);
    let _ = conn1.read_json_line(2000);

    let patch = serde_json::json!({
        "id": 3,
        "type": "settings.patch",
        "data": {
            "customToolsDirectory": fake_tools_dir.to_string_lossy(),
            "autoAcceptEula": true
        }
    });
    let _ = conn1.send_json_line(&patch, 2000);
    let deadline = std::time::Instant::now() + Duration::from_secs(3);
    while std::time::Instant::now() < deadline {
        if let Ok(msg) = conn1.read_json_line(300)
            && msg.get("re").and_then(|v| v.as_u64()) == Some(3)
        {
            break;
        }
    }

    let Some(mut conn2) = connect_ui() else {
        let _ = fs::write(&log_file, "CONN2_ERR\n");
        return;
    };
    let _ = conn2.send_json_line(&hello, 2000);
    let _ = conn2.read_json_line(2000);
    let _ = conn2.send_json_line(&ready, 2000);
    let _ = conn2.read_json_line(2000);

    let run_req = serde_json::json!({
        "id": 4,
        "type": "run.start",
        "data": { "runId": "stale-disconnect-check", "toolId": "clockres", "arguments": "--sleep 600" }
    });
    let _ = conn2.send_json_line(&run_req, 2000);
    let mut run_started = false;
    let d_start = std::time::Instant::now() + Duration::from_secs(3);
    while std::time::Instant::now() < d_start {
        if let Ok(msg) = conn2.read_json_line(300)
            && msg.get("re").and_then(|v| v.as_u64()) == Some(4)
        {
            run_started = msg.get("ok").and_then(|v| v.as_bool()) == Some(true);
            break;
        }
    }
    log_lines.push(format!("RUN_STARTED:{run_started}"));

    drop(conn1);

    let mut run_exit_cancelled: Option<bool> = None;
    let d_exit = std::time::Instant::now() + Duration::from_secs(5);
    while std::time::Instant::now() < d_exit {
        if let Ok(msg) = conn2.read_json_line(300)
            && msg.get("type").and_then(|v| v.as_str()) == Some("run.exit")
            && msg["data"]["runId"].as_str() == Some("stale-disconnect-check")
        {
            run_exit_cancelled = msg["data"]["cancelled"].as_bool();
            break;
        }
    }
    log_lines.push(format!("RUN_CANCELLED:{run_exit_cancelled:?}"));

    drop(conn2);
    thread::sleep(Duration::from_millis(120));
    let Some(mut conn3) = connect_ui() else {
        log_lines.push("CONN3_ERR".to_string());
        let _ = fs::write(&log_file, log_lines.join("\n") + "\n");
        return;
    };
    let _ = conn3.send_json_line(&hello, 2000);
    let h3_ok = conn3
        .read_json_line(2000)
        .ok()
        .and_then(|v| v.get("ok").and_then(|b| b.as_bool()))
        == Some(true);
    log_lines.push(format!("CONN3_HELLO:{h3_ok}"));
    let _ = fs::write(&reconnected_signal, "ok");

    let mut got_activate = false;
    let act_deadline = std::time::Instant::now() + Duration::from_secs(9);
    while std::time::Instant::now() < act_deadline {
        if let Ok(msg) = conn3.read_json_line(200)
            && msg.get("type").and_then(|v| v.as_str()) == Some("ui.activate")
        {
            got_activate = true;
            log_lines.push(format!("ACTIVATED:{}", msg["data"]["target"]));
            break;
        }
        if quit_signal.is_file() {
            break;
        }
    }
    log_lines.push(format!("GOT_ACTIVATE:{got_activate}"));
    let _ = fs::write(&log_file, log_lines.join("\n") + "\n");
}
