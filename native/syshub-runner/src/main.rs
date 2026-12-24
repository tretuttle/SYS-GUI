#![windows_subsystem = "windows"]

use std::ffi::OsString;
use std::io::Write;
use std::path::PathBuf;

use windows_sys::Win32::Foundation::{ERROR_CANCELLED, ERROR_TIMEOUT, INVALID_HANDLE_VALUE};
use windows_sys::Win32::System::Console::{
    ATTACH_PARENT_PROCESS, AttachConsole, GetStdHandle, STD_OUTPUT_HANDLE,
};

use syshub_runner::acquire::{
    AcquireCliAction, acquire_usage_text, parse_acquire_cli_args, run_acquire,
};
use syshub_runner::core::{RunnerConfig, run_runner};
use syshub_runner::instance::{SingleInstanceOutcome, acquire_or_activate};
use syshub_runner::settings::SettingsStore;
use syshub_runner::supervise::{CancelSignal, OutputStream, Supervisor};
use syshub_runner::win32::{
    RunnerIdentity, append_safe_log_line, is_current_process_elevated, local_app_data_directory,
};

fn main() {
    let code = run_main();
    let _ = std::io::stdout().flush();
    let _ = std::io::stderr().flush();
    if code != 0 {
        std::process::exit(code);
    }
}

fn run_main() -> i32 {
    let args_os: Vec<OsString> = std::env::args_os().skip(1).collect();

    if args_os.first().and_then(|s| s.to_str()) == Some("acquire") {
        attach_console_if_unredirected();
        let sub_args: Vec<String> = args_os[1..]
            .iter()
            .map(|a| a.to_string_lossy().into_owned())
            .collect();
        return run_acquire_cli(&sub_args);
    }

    let mut instance_name: Option<String> = None;
    let mut no_ui = false;
    let mut open_target: Option<String> = None;
    let mut headless_demo_args: Option<Vec<String>> = None;
    let mut ui_exe_override: Option<PathBuf> = None;

    let mut i = 0;
    while i < args_os.len() {
        let arg_str = args_os[i].to_str();
        match arg_str {
            Some("--instance") => {
                if i + 1 < args_os.len() {
                    instance_name = Some(args_os[i + 1].to_string_lossy().into_owned());
                    i += 2;
                    continue;
                }
            }
            Some("--no-ui") => {
                no_ui = true;
            }
            Some("--open-target") => {
                if i + 1 < args_os.len() {
                    open_target = Some(args_os[i + 1].to_string_lossy().into_owned());
                    i += 2;
                    continue;
                }
            }
            Some("--ui-exe") => {
                if i + 1 < args_os.len() {
                    ui_exe_override = Some(PathBuf::from(&args_os[i + 1]));
                    i += 2;
                    continue;
                }
            }
            Some("--headless-demo") if i + 2 < args_os.len() => {
                let forwarded = vec![
                    "--headless-demo".to_string(),
                    args_os[i + 1].to_string_lossy().into_owned(),
                    args_os[i + 2].to_string_lossy().into_owned(),
                ];
                headless_demo_args = Some(forwarded);
                i += 3;
                continue;
            }
            _ => {}
        }
        i += 1;
    }

    let identity = match RunnerIdentity::current(instance_name) {
        Ok(id) => id,
        Err(err) => {
            log_fatal(&err);
            return 1;
        }
    };

    let _instance_guard = match acquire_or_activate(&identity, open_target.as_deref()) {
        Ok(SingleInstanceOutcome::Primary(guard)) => guard,
        Ok(SingleInstanceOutcome::ActivatedExisting) => return 0,
        Err(err) => {
            log_fatal(&err);
            return 1;
        }
    };

    let cfg = RunnerConfig {
        identity,
        no_ui,
        initial_open_target: open_target,
        headless_demo_args,
        ui_exe_override,
    };

    match run_runner(cfg) {
        Ok(code) => code,
        Err(err) => {
            log_fatal(&err);
            1
        }
    }
}

fn run_acquire_cli(args: &[String]) -> i32 {
    let is_elevated = is_current_process_elevated();
    let opts = match parse_acquire_cli_args(args, is_elevated) {
        AcquireCliAction::Help => {
            let _ = writeln!(std::io::stdout(), "{}", acquire_usage_text());
            return 0;
        }
        AcquireCliAction::Error(msg) => {
            let _ = writeln!(std::io::stderr(), "SysHub acquire error: {msg}");
            let _ = writeln!(std::io::stderr(), "{}", acquire_usage_text());
            return 2;
        }
        AcquireCliAction::Run(opts) => opts,
    };

    let supervisor = match Supervisor::new() {
        Ok(s) => s,
        Err(e) => {
            let _ = writeln!(std::io::stderr(), "SysHub acquire error: {e}");
            return 1;
        }
    };
    let cancel = match CancelSignal::new() {
        Ok(c) => c,
        Err(e) => {
            let _ = writeln!(std::io::stderr(), "SysHub acquire error: {e}");
            return 1;
        }
    };

    let settings = RunnerIdentity::current(None)
        .map(|id| SettingsStore::open(&id).current().clone())
        .unwrap_or_default();

    let outcome = run_acquire(
        &supervisor.cli_root(),
        &settings,
        &opts,
        &cancel,
        |stream, text| match stream {
            OutputStream::Stdout => {
                let _ = std::io::stdout().write_all(text.as_bytes());
                let _ = std::io::stdout().flush();
            }
            OutputStream::Stderr => {
                let _ = std::io::stderr().write_all(text.as_bytes());
                let _ = std::io::stderr().flush();
            }
        },
    );

    if !outcome.message.is_empty() {
        let _ = writeln!(std::io::stderr(), "{}", outcome.message);
    }

    if outcome.exit_code == 0 {
        0
    } else if outcome.cancelled {
        ERROR_CANCELLED as i32
    } else if outcome.timed_out {
        ERROR_TIMEOUT as i32
    } else {
        outcome.exit_code
    }
}

fn attach_console_if_unredirected() {
    let h = unsafe { GetStdHandle(STD_OUTPUT_HANDLE) };
    if h.is_null() || h == INVALID_HANDLE_VALUE {
        unsafe {
            AttachConsole(ATTACH_PARENT_PROCESS);
        }
    }
}

fn log_fatal(msg: &str) {
    let _ = writeln!(std::io::stderr(), "SysHub fatal: {msg}");
    let is_elev = is_current_process_elevated();
    let base = if is_elev {
        local_app_data_directory()
    } else {
        std::env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .or_else(local_app_data_directory)
    };
    if let Some(local) = base {
        let dir = local.join("SysHub");
        let _ = append_safe_log_line(&dir, "runner-error.log", Some(&local), msg);
    }
}
