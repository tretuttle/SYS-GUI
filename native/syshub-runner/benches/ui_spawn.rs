//! Cold start of the runner: how long after its own process starts it has started `SysHub.UI.exe`,
//! and how long until that process has an answer to `hello`.
//!
//! A copy of the `fake_tool` example stands in for the UI, so no window opens. It says `hello` as
//! soon as it runs. The real UI boots for several hundred milliseconds first, so the time to `hello`
//! here shows when the runner is ready and not how long a user waits.

use std::fs;
use std::os::windows::io::AsRawHandle;
use std::path::PathBuf;
use std::process::{Child, Command, ExitCode};
use std::time::{Duration, Instant};

use serde_json::{Value, json};
use syshub_runner::pipe::PipeClientConnection;
use syshub_runner::protocol::PROTOCOL_VERSION;
use syshub_runner::win32::{OwnedHandle, RunnerIdentity, create_kill_on_close_job, from_wide_ptr};
use windows_sys::Win32::Foundation::{FILETIME, HANDLE};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::JobObjects::AssignProcessToJobObject;
use windows_sys::Win32::System::SystemInformation::GetSystemTimePreciseAsFileTime;
use windows_sys::Win32::System::Threading::{
    GetProcessTimes, OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION,
};

const STEP_TIMEOUT: Duration = Duration::from_secs(20);
const HEAD_RUNNER: &str = env!("CARGO_BIN_EXE_SysHub");

struct RemoveDir(PathBuf);

impl Drop for RemoveDir {
    fn drop(&mut self) {
        let removed = wait_for("removal", || {
            (!self.0.exists() || fs::remove_dir_all(&self.0).is_ok()).then_some(())
        });
        if removed.is_err() {
            eprintln!("ERROR could not remove {}", self.0.display());
        }
    }
}

struct KillOnDrop(Child);

impl Drop for KillOnDrop {
    fn drop(&mut self) {
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

fn wait_for<T>(what: &str, mut probe: impl FnMut() -> Option<T>) -> Result<T, String> {
    let deadline = Instant::now() + STEP_TIMEOUT;
    loop {
        if let Some(found) = probe() {
            return Ok(found);
        }
        if Instant::now() >= deadline {
            return Err(format!("timed out waiting for {what}"));
        }
        std::thread::sleep(Duration::from_millis(1));
    }
}

#[derive(Clone, Copy)]
struct Timestamp(u64);

impl Timestamp {
    fn now() -> Self {
        let mut time: FILETIME = unsafe { std::mem::zeroed() };
        unsafe { GetSystemTimePreciseAsFileTime(&mut time) };
        Self::from(time)
    }

    fn process_start(process: HANDLE) -> Result<Self, String> {
        let mut times: [FILETIME; 4] = unsafe { std::mem::zeroed() };
        let [created, exited, kernel, user] = &mut times;
        if unsafe { GetProcessTimes(process, created, exited, kernel, user) } == 0 {
            return Err(format!(
                "GetProcessTimes: {}",
                std::io::Error::last_os_error()
            ));
        }
        Ok(Self::from(times[0]))
    }

    fn ms_since(self, earlier: Self) -> f64 {
        (self.0 as f64 - earlier.0 as f64) / 1e4
    }
}

impl From<FILETIME> for Timestamp {
    fn from(time: FILETIME) -> Self {
        Self((u64::from(time.dwHighDateTime) << 32) | u64::from(time.dwLowDateTime))
    }
}

fn open_only_child(parent: u32) -> Result<OwnedHandle, String> {
    let snapshot = OwnedHandle::new(unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) })
        .ok_or("CreateToolhelp32Snapshot failed")?;
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;
    let mut more = unsafe { Process32FirstW(snapshot.raw(), &mut entry) };
    while more != 0 {
        let image = unsafe { from_wide_ptr(entry.szExeFile.as_ptr()) };
        if entry.th32ParentProcessID == parent && image.eq_ignore_ascii_case("SysHub.UI.exe") {
            let pid = entry.th32ProcessID;
            let process = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
            return OwnedHandle::new(process)
                .ok_or_else(|| format!("OpenProcess({pid}): {}", std::io::Error::last_os_error()));
        }
        more = unsafe { Process32NextW(snapshot.raw(), &mut entry) };
    }
    Err(format!("runner {parent} has no UI process"))
}

fn request(
    conn: &mut PipeClientConnection,
    id: u64,
    msg_type: &str,
    data: Value,
) -> Result<(), String> {
    conn.send_json_line(&json!({ "id": id, "type": msg_type, "data": data }), 5_000)?;
    let reply = conn.read_json_line(5_000)?;
    if reply["re"] == id && reply["ok"] == true {
        Ok(())
    } else {
        Err(format!("{msg_type} was answered with {reply}"))
    }
}

fn catalog_tools(stand_in_log: &str) -> Result<usize, String> {
    let reply: Value = stand_in_log
        .lines()
        .find_map(|line| line.strip_prefix("HELLO_REPLY:"))
        .and_then(|line| serde_json::from_str(line).ok())
        .ok_or_else(|| format!("the stand-in UI got no hello reply: {stand_in_log}"))?;
    match reply["data"]["catalog"]["tools"].as_array() {
        Some(tools) if reply["ok"] == true && reply["data"]["role"] == "ui" => Ok(tools.len()),
        _ => Err(format!("hello was answered with {reply}")),
    }
}

struct Launch {
    ui_start_ms: f64,
    hello_ms: f64,
    tools: usize,
}

struct Runner {
    label: String,
    dir: PathBuf,
    instance: String,
    pipe_name: String,
    launches: Vec<Launch>,
    errors: Vec<String>,
}

impl Runner {
    fn launch(&self, name: &str, job: &OwnedHandle) -> Result<Launch, String> {
        let [ready, hello_done, log] =
            ["ready", "hello", "log"].map(|file| self.dir.join(format!("{name}.{file}")));
        let config = format!(
            "{}\n{}\n{}\n",
            ready.display(),
            hello_done.display(),
            log.display()
        );
        fs::write(self.dir.join("fake_ui_handshake.txt"), config).map_err(|e| e.to_string())?;

        let child = Command::new(self.dir.join("SysHub.exe"))
            .args(["--instance", &self.instance, "--no-tray"])
            .spawn()
            .map_err(|e| format!("start runner: {e}"))?;
        let mut runner = KillOnDrop(child);
        let process = runner.0.as_raw_handle() as HANDLE;
        if unsafe { AssignProcessToJobObject(job.raw(), process) } == 0 {
            return Err(format!(
                "AssignProcessToJobObject: {}",
                std::io::Error::last_os_error()
            ));
        }
        let started = Timestamp::process_start(process)?;

        wait_for("the stand-in UI's hello", || {
            hello_done.is_file().then_some(())
        })?;
        let hello = Timestamp::now();
        let ui_started = Timestamp::process_start(open_only_child(runner.0.id())?.raw())?;

        let mut activator = PipeClientConnection::connect(&self.pipe_name, 5_000)
            .map_err(|e| format!("connect as activator (err={e})"))?;
        let role = json!({ "role": "activator", "protocolVersion": PROTOCOL_VERSION });
        request(&mut activator, 1, "hello", role)?;
        request(&mut activator, 2, "ui.open", json!({ "target": "home" }))?;
        fs::write(&ready, "").map_err(|e| e.to_string())?;
        let log = wait_for("the stand-in UI's log", || {
            fs::read_to_string(&log)
                .ok()
                .filter(|text| text.ends_with('\n'))
        })?;
        let tools = catalog_tools(&log)?;

        drop(activator);
        let status = wait_for("the runner's exit", || runner.0.try_wait().ok().flatten())?;
        if !status.success() {
            return Err(format!("runner ended with {status}"));
        }
        Ok(Launch {
            ui_start_ms: ui_started.ms_since(started),
            hello_ms: hello.ms_since(started),
            tools,
        })
    }

    fn report(&self) -> Value {
        let tools: usize = self.launches.iter().map(|l| l.tools).sum();
        let mut line = json!({
            "bench": "ui_spawn",
            "runner": self.label,
            "n": self.launches.len(),
            "errors": self.errors.len(),
            "catalogTools": tools,
        });
        let ui_start: Vec<f64> = self.launches.iter().map(|l| l.ui_start_ms).collect();
        let hello: Vec<f64> = self.launches.iter().map(|l| l.hello_ms).collect();
        for (title, key, samples) in [
            ("UI process started", "uiStartMs", ui_start),
            ("UI hello answered", "helloMs", hello),
        ] {
            let mut sorted = samples.clone();
            sorted.sort_by(f64::total_cmp);
            let (Some(&min), Some(&max)) = (sorted.first(), sorted.last()) else {
                continue;
            };
            let (median, p95) = (percentile(&sorted, 0.5), percentile(&sorted, 0.95));
            println!(
                "{:<12} {title:<20} {:>3} {min:>9.1} {median:>9.1} {p95:>9.1} {max:>9.1} {:>9.1}",
                self.label,
                sorted.len(),
                max - min
            );
            line[key] = json!({
                "min": min,
                "median": median,
                "p95": p95,
                "max": max,
                "range": max - min,
                "samples": samples,
            });
        }
        line
    }
}

fn percentile(sorted: &[f64], p: f64) -> f64 {
    let rank = (p * sorted.len() as f64).ceil() as usize;
    sorted[rank.clamp(1, sorted.len()) - 1]
}

struct Options {
    runners: Vec<(String, PathBuf)>,
    rounds: usize,
}

fn parse_options() -> Result<Options, String> {
    let mut options = Options {
        runners: Vec::new(),
        rounds: 10,
    };
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        let mut value = || args.next().ok_or_else(|| format!("{arg} needs a value"));
        match arg.as_str() {
            // `cargo bench` always appends this flag.
            "--bench" => {}
            "--rounds" => {
                options.rounds = value()?.parse().map_err(|e| format!("--rounds: {e}"))?;
            }
            "--runner" => {
                let runner = value()?;
                let (label, path) = runner
                    .split_once('=')
                    .ok_or_else(|| format!("--runner {runner}: expected <label>=<path>"))?;
                options
                    .runners
                    .push((label.to_string(), PathBuf::from(path)));
            }
            other => return Err(format!("unknown argument '{other}'")),
        }
    }
    if options.runners.is_empty() {
        options
            .runners
            .push(("head".to_string(), PathBuf::from(HEAD_RUNNER)));
    }
    Ok(options)
}

fn run(options: &Options) -> Result<usize, String> {
    let stand_in = PathBuf::from(HEAD_RUNNER)
        .with_file_name("examples")
        .join("fake_tool.exe");
    if !stand_in.is_file() {
        return Err("run `cargo build --release --example fake_tool` first".to_string());
    }
    let root = std::env::temp_dir().join(format!("syshub-ui-spawn-{}", std::process::id()));
    let _root_guard = RemoveDir(root.clone());
    let mut settings_guards = Vec::new();
    let mut runners = Vec::new();
    for (index, (label, exe)) in options.runners.iter().enumerate() {
        let dir = root.join(index.to_string());
        fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
        for (from, to) in [(exe, "SysHub.exe"), (&stand_in, "SysHub.UI.exe")] {
            fs::copy(from, dir.join(to)).map_err(|e| format!("copy {}: {e}", from.display()))?;
        }
        let instance = format!("perf-w2b-{}-{index}", std::process::id());
        let identity = RunnerIdentity::current(Some(instance.clone()))?;
        settings_guards.push(RemoveDir(identity.app_data_dir()));
        runners.push(Runner {
            label: label.clone(),
            dir,
            instance,
            pipe_name: identity.pipe_name(),
            launches: Vec::new(),
            errors: Vec::new(),
        });
    }

    let job = create_kill_on_close_job()?;
    for runner in &runners {
        runner
            .launch("warmup", &job)
            .map_err(|e| format!("{}: warm-up: {e}", runner.label))?;
    }
    let count = runners.len();
    for round in 0..options.rounds {
        for turn in 0..count {
            let runner = &mut runners[(round + turn) % count];
            match runner.launch(&round.to_string(), &job) {
                Ok(launch) => runner.launches.push(launch),
                Err(e) => runner
                    .errors
                    .push(format!("{} round {round}: {e}", runner.label)),
            }
        }
    }

    println!(
        "{:<12} {:<20} {:>3} {:>9} {:>9} {:>9} {:>9} {:>9}",
        "runner", "ms after its start", "n", "min", "median", "p95", "max", "range"
    );
    let lines: Vec<Value> = runners.iter().map(Runner::report).collect();
    let launches: Vec<&Launch> = runners.iter().flat_map(|r| &r.launches).collect();
    let mut errors: Vec<String> = runners.iter().flat_map(|r| r.errors.clone()).collect();
    if launches.iter().any(|l| l.tools != launches[0].tools) {
        errors.push("the launches did not all deliver the same number of tools".to_string());
    }
    println!(
        "work: hellos={} catalog_tools={}  errors={}",
        launches.len(),
        launches.iter().map(|l| l.tools).sum::<usize>(),
        errors.len()
    );
    for line in lines {
        println!("{line}");
    }
    for error in &errors {
        eprintln!("ERROR {error}");
    }
    Ok(errors.len())
}

fn main() -> ExitCode {
    let options = match parse_options() {
        Ok(options) => options,
        Err(e) => {
            eprintln!("{e}\nusage: ui_spawn [--runner <label>=<SysHub.exe>]... [--rounds <n>]");
            return ExitCode::from(2);
        }
    };
    match run(&options) {
        Ok(0) => ExitCode::SUCCESS,
        Ok(_) => ExitCode::FAILURE,
        Err(e) => {
            eprintln!("ERROR {e}");
            ExitCode::FAILURE
        }
    }
}
