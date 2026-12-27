//! Stands in for the Sysinternals command line tools that report on the machine they run on.
//!
//! Capture-Demos.ps1 compiles this file once and copies the result over pslist, PsInfo, tcpvcon,
//! sigcheck, Listdlls, and handle in the scratch tool folder. Each copy answers for the tool it is
//! named after, in the format of the real tool, with the fictional machine under machine/.

use std::env;
use std::io::{self, Write};
use std::process::ExitCode;
use std::thread::sleep;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const PROCESSES: &str = include_str!("machine/processes.txt");
const CONNECTIONS: &str = include_str!("machine/connections.csv");
const PSINFO: &str = include_str!("machine/psinfo.txt");
const SIGNATURE: &str = include_str!("machine/signature.csv");
const DRIVERS: &str = include_str!("machine/drivers.csv");
const MODULES: &str = include_str!("machine/modules.txt");
const HANDLES: &str = include_str!("machine/handles.csv");

/// How long the stand-in takes to check one file in a folder scan.
const PER_FILE: Duration = Duration::from_millis(150);

const HOST: &str = "DEMO-PC";
const CORES: f64 = 8.0;
const UPTIME_AT_START: f64 = 22_360.0;

/// The recorder fills the charts with samples about half a second apart. The fictional machine runs
/// this much faster than the wall clock, so those samples still land on different parts of the curve.
const CLOCK_RATE: f64 = 4.0;

/// System CPU percent, one point every two seconds of the fictional clock, repeated.
const LOAD_CURVE: [f64; 30] = [
    12.0, 14.0, 13.0, 19.0, 31.0, 47.0, 58.0, 52.0, 40.0, 29.0, 22.0, 18.0, 16.0, 21.0, 34.0, 55.0,
    71.0, 63.0, 44.0, 30.0, 21.0, 17.0, 15.0, 18.0, 26.0, 37.0, 33.0, 24.0, 18.0, 14.0,
];
const LOAD_STEP: f64 = 2.0;

struct Process {
    depth: usize,
    name: &'static str,
    pid: u32,
    priority: u32,
    threads: u32,
    handles: u32,
    working_set_kb: f64,
    private_kb: f64,
    weight: f64,
}

/// The fictional clock in seconds since Capture-Demos.ps1 launched the shot, and the live process it started.
struct Run {
    clock: f64,
    inspect_pid: String,
    inspect_command: String,
}

impl Run {
    fn from_env() -> Result<Self, String> {
        let var = |name: &str| env::var(name).map_err(|_| format!("{name} is not set"));
        let started: f64 = var("SYSHUB_DEMO_STARTED")?
            .parse()
            .map_err(|_| "SYSHUB_DEMO_STARTED is not a number".to_string())?;
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_err(|e| e.to_string())?
            .as_secs_f64();
        Ok(Self {
            clock: (now - started).max(0.0) * CLOCK_RATE,
            inspect_pid: var("SYSHUB_DEMO_INSPECT_PID")?,
            inspect_command: var("SYSHUB_DEMO_INSPECT_COMMAND")?,
        })
    }

    fn fill(&self, text: &str) -> String {
        text.replace("{inspect}", &self.inspect_pid)
    }
}

fn processes(run: &Run) -> Vec<Process> {
    PROCESSES
        .lines()
        .filter(|line| !line.starts_with('#') && !line.trim().is_empty())
        .map(|line| {
            let indent = line.len() - line.trim_start().len();
            let columns: Vec<&'static str> = line.split_whitespace().collect();
            let (name, numbers) = columns.split_at(columns.len() - 7);
            let number = |i: usize| -> f64 {
                run.fill(numbers[i])
                    .parse()
                    .unwrap_or_else(|_| panic!("bad column {i} in processes.txt: {line}"))
            };
            Process {
                depth: indent / 2,
                name: name.join(" ").leak(),
                pid: number(0) as u32,
                priority: number(1) as u32,
                threads: number(2) as u32,
                handles: number(3) as u32,
                working_set_kb: number(4) * 1024.0,
                private_kb: number(5) * 1024.0,
                weight: number(6),
            }
        })
        .collect()
}

/// Area under the repeating load curve from zero to `t`, in percent-seconds.
fn load_integral(t: f64) -> f64 {
    let points = LOAD_CURVE.len();
    let loop_area: f64 = LOAD_CURVE.iter().sum::<f64>() * LOAD_STEP;
    let position = t / LOAD_STEP;
    let whole = position.floor() as usize;
    let mut area = (whole / points) as f64 * loop_area;
    for i in 0..whole % points {
        area += (LOAD_CURVE[i] + LOAD_CURVE[(i + 1) % points]) / 2.0 * LOAD_STEP;
    }
    let from = LOAD_CURVE[whole % points];
    let to = LOAD_CURVE[(whole + 1) % points];
    let part = position - position.floor();
    area + (from + (to - from) * part / 2.0) * part * LOAD_STEP
}

/// CPU seconds a process has used. Processes follow the curve a few seconds apart, so the rows in
/// the table do not all rise and fall together.
fn cpu_seconds(process: &Process, total_weight: f64, clock: f64) -> f64 {
    let share = process.weight / total_weight;
    let lag = f64::from(process.pid / 4 % 4) * 1.5;
    let recent = load_integral(clock + lag) - load_integral(lag);
    share * CORES * (UPTIME_AT_START * 0.11 + recent / 100.0)
}

fn private_kb(process: &Process, clock: f64) -> f64 {
    let phase = f64::from(process.pid % 17);
    process.private_kb * (1.0 + 0.035 * (clock / 11.0 + phase).sin())
}

fn duration(seconds: f64) -> String {
    let millis = (seconds * 1000.0).round() as u64;
    let (hours, minutes) = (millis / 3_600_000, millis / 60_000 % 60);
    format!("{hours}:{minutes:02}:{:02}.{:03}", millis / 1000 % 60, millis % 1000)
}

fn pslist_stats(run: &Run) -> String {
    let processes = processes(run);
    let total_weight: f64 = processes.iter().map(|p| p.weight).sum();
    let elapsed = UPTIME_AT_START + run.clock;
    let busy: f64 = processes.iter().map(|p| cpu_seconds(p, total_weight, run.clock)).sum();

    let mut out = format!(
        "Process information for {HOST}:\n\n\
         Name                Pid Pri Thd  Hnd   Priv        CPU Time    Elapsed Time\n"
    );
    for p in &processes {
        let cpu = if p.pid == 0 { elapsed * CORES - busy } else { cpu_seconds(p, total_weight, run.clock) };
        let started = (f64::from(p.pid) / 12_900.0).min(1.0) * UPTIME_AT_START * 0.6;
        let age = if p.pid <= 4 { elapsed } else { elapsed - started };
        out += &format!(
            "{:<18} {:>4} {:>3} {:>3} {:>4} {:>6.0} {:>15} {:>15}\n",
            p.name, p.pid, p.priority, p.threads, p.handles,
            private_kb(p, run.clock), duration(cpu), duration(age),
        );
    }
    out
}

fn pslist_tree(run: &Run) -> String {
    let mut out = format!(
        "Process information for {HOST}:\n\n\
         Name                             Pid Pri Thd  Hnd      VM      WS    Priv\n"
    );
    for p in processes(run) {
        let name = format!("{}{}", "  ".repeat(p.depth), p.name);
        let virtual_kb = if p.pid <= 4 { p.working_set_kb } else { 2_151_700_000.0 + p.working_set_kb * 6.0 };
        out += &format!(
            "{name:<31} {:>4} {:>3} {:>3} {:>4} {virtual_kb:>7.0} {:>7.0} {:>7.0}\n",
            p.pid, p.priority, p.threads, p.handles, p.working_set_kb, private_kb(&p, run.clock),
        );
    }
    out
}

fn tcpvcon_blocks(run: &Run) -> String {
    let mut out = String::new();
    for line in run.fill(CONNECTIONS).lines() {
        let f: Vec<&str> = line.split(',').collect();
        out += &format!(
            "[{}] {}\n\tPID:     {}\n\tState:   {}\n\tLocal:   {}\n\tRemote:  {}\n",
            f[0], f[1], f[2], f[3], f[4], f[5]
        );
    }
    out
}

fn psinfo(run: &Run) -> String {
    let minutes = ((UPTIME_AT_START + run.clock) / 60.0) as u64;
    let uptime = format!(
        "{} days {} hours {} minutes {} seconds",
        minutes / 1440, minutes / 60 % 24, minutes % 60, (UPTIME_AT_START + run.clock) as u64 % 60
    );
    PSINFO.replace("{uptime}", &uptime)
}

fn listdlls(run: &Run) -> String {
    format!(
        "------------------------------------------------------------------------------\n\
         powershell.exe pid: {}\nCommand line: {}\n\n\
         Base                Size      Path\n{MODULES}",
        run.inspect_pid, run.inspect_command
    )
}

fn handle_table(run: &Run) -> String {
    let mut out = String::from("Process,PID,User,Handle,Type,Share Flags,Name,Access Mask\n");
    for (i, line) in HANDLES.lines().enumerate() {
        let f: Vec<&str> = line.split(',').collect();
        out += &run.fill(&format!(
            "powershell.exe,{{inspect}},{HOST}\\demo,0x{:08X},{},{},{},{}\n",
            (i + 1) * 4 + i / 5 * 8, f[0], f[1], f[2], f[3]
        ));
    }
    out
}

/// The real sigcheck prints a folder one file at a time, as it finishes each signature.
fn sigcheck_folder(folder: &str) -> io::Result<()> {
    let started = Instant::now();
    let mut out = io::stdout().lock();
    for (due, line) in (1..).map(|n| n * PER_FILE).zip(DRIVERS.lines()) {
        let (file, description) = line.split_once(',').unwrap_or((line, ""));
        sleep(due.saturating_sub(started.elapsed()));
        write!(
            out,
            "{}\\{file}:\n\tVerified:\tSigned\n\tSigning date:\t3:12 AM 9/9/2026\n\
             \tPublisher:\tMicrosoft Windows\n\tCompany:\tMicrosoft Corporation\n\
             \tDescription:\t{description}\n\tProduct:\tMicrosoft Windows Operating System\n\
             \tProd version:\t10.0.26100.1\n\tFile version:\t10.0.26100.1 (WinBuild.160101.0800)\n\
             \tMachineType:\t64-bit\n",
            folder.to_lowercase()
        )?;
        out.flush()?;
    }
    Ok(())
}

fn print(text: &str) -> io::Result<()> {
    io::stdout().write_all(text.replace('\n', "\r\n").as_bytes())
}

/// PsInfo writes UTF-16 when its output is redirected.
fn print_utf16(text: &str) -> io::Result<()> {
    let bytes: Vec<u8> =
        text.replace('\n', "\r\n").encode_utf16().flat_map(u16::to_le_bytes).collect();
    io::stdout().write_all(&bytes)
}

fn main() -> ExitCode {
    let tool = env::current_exe()
        .ok()
        .and_then(|path| Some(path.file_stem()?.to_str()?.to_lowercase()))
        .unwrap_or_default();
    let args: Vec<String> = env::args().skip(1).collect();
    let has = |flag: &str| args.iter().any(|a| a.eq_ignore_ascii_case(flag));
    let last = args.last().map_or("", String::as_str);

    let run = match Run::from_env() {
        Ok(run) => run,
        Err(problem) => {
            eprintln!("{tool} is a SysHub demo stand-in: {problem}");
            return ExitCode::from(2);
        }
    };

    let written = match tool.as_str() {
        "pslist" if has("-t") => print(&pslist_tree(&run)),
        "pslist" => print(&pslist_stats(&run)),
        "psinfo" => print_utf16(&psinfo(&run)),
        "tcpvcon" if has("-c") => print(&run.fill(CONNECTIONS)),
        "tcpvcon" => print(&tcpvcon_blocks(&run)),
        // SysHub drops an answer about another file than the one that it asked about.
        "sigcheck" if has("-c") => print(&SIGNATURE.replace("{path}", &last.to_ascii_lowercase())),
        "sigcheck" => sigcheck_folder(last),
        "listdlls" => print(&listdlls(&run)),
        "handle" => print(&handle_table(&run)),
        _ => {
            eprintln!("The demo stand-in has no output for {tool}");
            return ExitCode::from(2);
        }
    };
    match written {
        Ok(()) => ExitCode::SUCCESS,
        Err(_) => ExitCode::FAILURE,
    }
}
