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
use syshub_runner::supervise::{CancelSignal, OutputStream, Supervisor, elevated_environment_pairs};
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
        sanitize_process_env_if_elevated(is_current_process_elevated());
        let sub_args: Vec<String> = args_os[1..]
            .iter()
            .map(|a| a.to_string_lossy().into_owned())
            .collect();
        return run_acquire_cli(&sub_args);
    }

    let runner_args = parse_runner_args(&args_os);

    let identity = match RunnerIdentity::current(runner_args.instance_name.clone()) {
        Ok(id) => id,
        Err(err) => {
            log_fatal(&err);
            return 1;
        }
    };
    if let Err(err) = validate_runner_args_for_elevation(
        &runner_args,
        identity.is_elevated,
        cfg!(feature = "test-elevated-custom-dir"),
    ) {
        log_fatal(&err);
        return 1;
    }
    sanitize_process_env_if_elevated(identity.is_elevated);

    let RunnerArgs {
        instance_name: _,
        no_ui,
        no_tray,
        open_target,
        headless_demo_args,
        ui_exe_override,
        ui_exe_requested: _,
        headless_demo_requested: _,
    } = runner_args;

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
        no_tray,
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

#[derive(Debug, PartialEq, Eq)]
struct RunnerArgs {
    instance_name: Option<String>,
    no_ui: bool,
    no_tray: bool,
    open_target: Option<String>,
    headless_demo_args: Option<Vec<String>>,
    ui_exe_override: Option<PathBuf>,
    ui_exe_requested: bool,
    headless_demo_requested: bool,
}

fn validate_runner_args_for_elevation(
    args: &RunnerArgs,
    is_elevated: bool,
    allow_test_elevated_ui_exe: bool,
) -> Result<(), String> {
    if is_elevated && !allow_test_elevated_ui_exe && args.ui_exe_requested {
        return Err(
            "Refusing --ui-exe when running elevated without the test-elevated-custom-dir feature."
                .to_string(),
        );
    }
    if is_elevated && args.headless_demo_requested {
        return Err("Refusing --headless-demo when running elevated.".to_string());
    }
    Ok(())
}

fn parse_runner_args(args_os: &[OsString]) -> RunnerArgs {
    let mut instance_name: Option<String> = None;
    let mut no_ui = false;
    let mut no_tray = false;
    let mut open_target: Option<String> = None;
    let mut headless_demo_args: Option<Vec<String>> = None;
    let mut ui_exe_override: Option<PathBuf> = None;
    let mut ui_exe_requested = false;
    let mut headless_demo_requested = false;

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
            Some("--no-tray") => {
                no_tray = true;
            }
            Some("--open-target") => {
                if i + 1 < args_os.len() {
                    open_target = Some(args_os[i + 1].to_string_lossy().into_owned());
                    i += 2;
                    continue;
                }
            }
            Some("--ui-exe") => {
                ui_exe_requested = true;
                if i + 1 < args_os.len() {
                    ui_exe_override = Some(PathBuf::from(&args_os[i + 1]));
                    i += 2;
                    continue;
                }
            }
            Some(s) if s.starts_with("--ui-exe=") => {
                ui_exe_requested = true;
            }
            Some("--headless-demo") => {
                headless_demo_requested = true;
                if i + 2 < args_os.len() {
                    let forwarded = vec![
                        "--headless-demo".to_string(),
                        args_os[i + 1].to_string_lossy().into_owned(),
                        args_os[i + 2].to_string_lossy().into_owned(),
                    ];
                    headless_demo_args = Some(forwarded);
                    i += 3;
                    continue;
                }
            }
            Some(s) if s.starts_with("--headless-demo=") => {
                headless_demo_requested = true;
            }
            _ => {}
        }
        i += 1;
    }

    RunnerArgs {
        instance_name,
        no_ui,
        no_tray,
        open_target,
        headless_demo_args,
        ui_exe_override,
        ui_exe_requested,
        headless_demo_requested,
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

fn sanitize_process_env_if_elevated(is_elevated: bool) {
    if !is_elevated {
        return;
    }
    #[cfg(feature = "test-elevated-custom-dir")]
    let test_allow_custom_dir = std::env::var_os("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR");

    let keep = elevated_environment_pairs(std::env::vars_os());
    let existing_keys: Vec<OsString> = std::env::vars_os().map(|(k, _)| k).collect();
    for key in existing_keys {
        if !key.to_string_lossy().starts_with('=') {
            unsafe {
                std::env::remove_var(&key);
            }
        }
    }
    for (key, val) in keep {
        unsafe {
            std::env::set_var(&key, &val);
        }
    }

    #[cfg(feature = "test-elevated-custom-dir")]
    if let Some(val) = test_allow_custom_dir {
        unsafe {
            std::env::set_var("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR", val);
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

#[cfg(test)]
mod tests {
    use super::*;

    fn parse(args: &[&str]) -> RunnerArgs {
        parse_runner_args(&args.iter().map(OsString::from).collect::<Vec<_>>())
    }

    #[test]
    fn no_tray_changes_nothing_else_in_any_position() {
        let without = parse(&["--instance", "a", "--no-ui"]);
        assert!(!without.no_tray);
        let with = RunnerArgs {
            no_tray: true,
            ..without
        };
        for args in [
            ["--no-tray", "--instance", "a", "--no-ui"],
            ["--instance", "a", "--no-tray", "--no-ui"],
            ["--instance", "a", "--no-ui", "--no-tray"],
        ] {
            assert_eq!(parse(&args), with, "{args:?}");
        }
    }

    #[test]
    fn unknown_arguments_are_ignored() {
        assert_eq!(parse(&["--future-flag", "--no-ui"]), parse(&["--no-ui"]));
    }

    #[test]
    fn elevated_runner_refuses_ui_exe_without_test_feature_and_refuses_headless_demo() {
        let ui_exe = parse(&["--ui-exe", r"C:\evil.exe", "--instance", "inst1"]);
        assert!(validate_runner_args_for_elevation(&ui_exe, false, false).is_ok());
        assert!(validate_runner_args_for_elevation(&ui_exe, true, false).is_err());
        assert!(validate_runner_args_for_elevation(&ui_exe, true, true).is_ok());

        for bare in [["--ui-exe"], ["--ui-exe=C:\\evil.exe"]] {
            let parsed = parse(&bare);
            assert!(validate_runner_args_for_elevation(&parsed, true, false).is_err());
            assert!(validate_runner_args_for_elevation(&parsed, false, false).is_ok());
        }

        let demo = parse(&["--headless-demo", "overview", r"C:\out"]);
        assert!(validate_runner_args_for_elevation(&demo, false, false).is_ok());
        assert!(validate_runner_args_for_elevation(&demo, true, false).is_err());
        assert!(validate_runner_args_for_elevation(&demo, true, true).is_err());

        let allowed = parse(&["--instance", "inst1", "--open-target", "monitor"]);
        assert!(validate_runner_args_for_elevation(&allowed, true, false).is_ok());
    }
}
