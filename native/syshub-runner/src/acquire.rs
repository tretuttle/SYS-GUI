use std::ffi::OsStr;
use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::discovery::{
    discover, find_appmodel_package_path, find_windowsapps_glob_packages,
};
use crate::launch::{MICROSOFT_STORE_URI, MICROSOFT_STORE_WEB_URL, shell_execute_detached};
use crate::settings::HubSettings;
use crate::supervise::{CancelSignal, OutputStream, run_streaming_with_root};
use crate::win32::{OwnedHandle, local_app_data_directory, program_files_directory, system_directory};

pub const STORE_PRODUCT_ID: &str = "9P7KNL5RWT25";
pub const WINGET_PACKAGE_ID: &str = "Microsoft.Sysinternals.Suite";
pub const WINGET_TIMEOUT: Duration = Duration::from_secs(15 * 60);
/// WinGet `APPINSTALLER_CLI_ERROR_UPDATE_NOT_APPLICABLE` (0x8A15002B) — already up to date.
pub const WINGET_UPDATE_NOT_APPLICABLE: i32 = -1978335189;
const APP_INSTALLER_FAMILY: &str = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AcquireEdition {
    Auto,
    Store,
    Portable,
}

impl AcquireEdition {
    pub fn try_parse(s: &str) -> Option<Self> {
        match s.trim().to_ascii_lowercase().as_str() {
            "" | "auto" => Some(Self::Auto),
            "store" | "msstore" => Some(Self::Store),
            "portable" | "winget" => Some(Self::Portable),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstalledEdition {
    None,
    Store,
    Portable,
    Local,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AcquireOptions {
    pub edition: AcquireEdition,
    pub upgrade: bool,
    pub interactive: bool,
    pub is_elevated: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AcquireCliAction {
    Run(AcquireOptions),
    Help,
    Error(String),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AcquireOutcome {
    pub exit_code: i32,
    pub timed_out: bool,
    pub cancelled: bool,
    pub installed: bool,
    pub message: String,
}

pub fn acquire_usage_text() -> &'static str {
    "Usage: SysHub.exe acquire [--edition auto|store|portable] [--upgrade] [--interactive] [--help]"
}

pub fn parse_acquire_cli_args(args: &[String], is_elevated: bool) -> AcquireCliAction {
    let mut edition = AcquireEdition::Auto;
    let mut upgrade = false;
    let mut interactive = false;

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--help" | "-h" | "/?" => return AcquireCliAction::Help,
            "--interactive" => interactive = true,
            "--upgrade" => upgrade = true,
            "--edition" => {
                let Some(val) = args.get(i + 1) else {
                    return AcquireCliAction::Error(
                        "Missing value for --edition (expected auto, store, or portable)."
                            .to_string(),
                    );
                };
                let Some(parsed) = AcquireEdition::try_parse(val) else {
                    return AcquireCliAction::Error(format!(
                        "Unknown --edition value '{val}' (expected auto, store, or portable)."
                    ));
                };
                edition = parsed;
                i += 2;
                continue;
            }
            other => {
                return AcquireCliAction::Error(format!("Unknown acquire argument '{other}'."));
            }
        }
        i += 1;
    }

    AcquireCliAction::Run(AcquireOptions {
        edition,
        upgrade,
        interactive,
        is_elevated,
    })
}

pub fn is_winget_already_up_to_date(exit_code: i32) -> bool {
    exit_code == WINGET_UPDATE_NOT_APPLICABLE
}

pub fn detect_installed_edition(settings: &HubSettings, is_elevated: bool) -> InstalledEdition {
    let snap = discover(settings, is_elevated);
    if !snap.install_info.is_found {
        return InstalledEdition::None;
    }
    if snap.install_info.is_store_package {
        InstalledEdition::Store
    } else if snap.install_info.is_winget_portable {
        InstalledEdition::Portable
    } else {
        InstalledEdition::Local
    }
}

pub fn find_winget_exe(is_elevated: bool) -> Option<PathBuf> {
    let pf = program_files_directory();
    let local = local_app_data_directory();
    let path_var = std::env::var_os("PATH");
    find_winget_exe_in(
        is_elevated,
        pf.as_deref(),
        local.as_deref(),
        path_var.as_deref(),
        true,
    )
}

pub fn find_winget_exe_in(
    is_elevated: bool,
    program_files: Option<&Path>,
    local_app_data: Option<&Path>,
    path_var: Option<&OsStr>,
    probe_appmodel: bool,
) -> Option<PathBuf> {
    if !is_elevated
        && let Some(local) = local_app_data
    {
        let p = local
            .join("Microsoft")
            .join("WindowsApps")
            .join("winget.exe");
        if p.is_file() {
            return Some(p);
        }
    }

    if probe_appmodel
        && let Some((_, pkg_dir)) =
            find_appmodel_package_path(APP_INSTALLER_FAMILY, program_files, is_elevated)
    {
        let p = pkg_dir.join("winget.exe");
        if p.is_file() {
            return Some(p);
        }
    }

    for (_, pkg_dir) in
        find_windowsapps_glob_packages(program_files, "microsoft.desktopappinstaller_")
    {
        let p = pkg_dir.join("winget.exe");
        if p.is_file() {
            return Some(p);
        }
    }

    if !is_elevated
        && let Some(pv) = path_var
    {
        for dir in std::env::split_paths(pv) {
            if !dir.is_absolute() {
                continue;
            }
            let candidate = dir.join("winget.exe");
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }

    None
}

pub fn plan_acquire_attempts(
    edition: AcquireEdition,
    upgrade: bool,
    installed: InstalledEdition,
) -> Result<Vec<(&'static str, String)>, AcquireOutcome> {
    if !upgrade && edition == AcquireEdition::Auto && installed != InstalledEdition::None {
        return Err(AcquireOutcome {
            exit_code: 0,
            timed_out: false,
            cancelled: false,
            installed: true,
            message: "Microsoft Sysinternals Suite is already installed.".to_string(),
        });
    }

    let verb = if upgrade { "upgrade" } else { "install" };
    let store_args = format!(
        "{verb} --id {STORE_PRODUCT_ID} --source msstore --accept-package-agreements --accept-source-agreements"
    );
    let portable_args = format!(
        "{verb} --id {WINGET_PACKAGE_ID} --source winget --accept-package-agreements --accept-source-agreements"
    );

    if upgrade && edition == AcquireEdition::Auto {
        return match installed {
            InstalledEdition::Store => Ok(vec![("Microsoft Store (WinGet)", store_args)]),
            InstalledEdition::Portable => Ok(vec![("WinGet Portable", portable_args)]),
            InstalledEdition::Local => Err(AcquireOutcome {
                exit_code: 0,
                timed_out: false,
                cancelled: false,
                installed: true,
                message: "Sysinternals Suite is installed from a local folder; update it manually or specify --edition store|portable.".to_string(),
            }),
            InstalledEdition::None => Ok(vec![
                ("Microsoft Store (WinGet)", store_args),
                ("WinGet Portable", portable_args),
            ]),
        };
    }

    match edition {
        AcquireEdition::Store => Ok(vec![("Microsoft Store (WinGet)", store_args)]),
        AcquireEdition::Portable => Ok(vec![("WinGet Portable", portable_args)]),
        AcquireEdition::Auto => Ok(vec![
            ("Microsoft Store (WinGet)", store_args),
            ("WinGet Portable", portable_args),
        ]),
    }
}

pub fn did_attempt_succeed(
    edition: AcquireEdition,
    upgrade: bool,
    installed_before: InstalledEdition,
    installed_after: InstalledEdition,
    exit_code: i32,
) -> bool {
    if exit_code == 0 || is_winget_already_up_to_date(exit_code) {
        return true;
    }
    if upgrade {
        return false;
    }
    match edition {
        AcquireEdition::Auto => {
            installed_before == InstalledEdition::None && installed_after != InstalledEdition::None
        }
        AcquireEdition::Store => {
            installed_before != InstalledEdition::Store
                && installed_after == InstalledEdition::Store
        }
        AcquireEdition::Portable => {
            installed_before != InstalledEdition::Portable
                && installed_after == InstalledEdition::Portable
        }
    }
}

pub fn run_acquire<F>(
    cli_root: &OwnedHandle,
    settings: &HubSettings,
    opts: &AcquireOptions,
    cancel: &CancelSignal,
    mut on_output: F,
) -> AcquireOutcome
where
    F: FnMut(OutputStream, String) + Send + Clone + 'static,
{
    let installed_before = detect_installed_edition(settings, opts.is_elevated);
    let attempts = match plan_acquire_attempts(opts.edition, opts.upgrade, installed_before) {
        Ok(plan) => plan,
        Err(early_outcome) => return early_outcome,
    };

    let Some(winget) = find_winget_exe(opts.is_elevated) else {
        if opts.is_elevated {
            return AcquireOutcome {
                exit_code: 2,
                timed_out: false,
                cancelled: false,
                installed: installed_before != InstalledEdition::None,
                message: "Refusing to execute user-writable winget.exe while running elevated, and Microsoft.DesktopAppInstaller was not found under Program Files\\WindowsApps.".to_string(),
            };
        }
        if opts.interactive {
            let sys_dir = system_directory();
            let opened = shell_execute_detached(MICROSOFT_STORE_URI, "", Some(&sys_dir), None)
                .or_else(|_| {
                    shell_execute_detached(MICROSOFT_STORE_WEB_URL, "", Some(&sys_dir), None)
                });
            let message = match opened {
                Ok(()) => "winget.exe was not found; opened Microsoft Store listing.".to_string(),
                Err(err) => format!(
                    "winget.exe was not found and failed to open Microsoft Store listing: {}",
                    err.message()
                ),
            };
            return AcquireOutcome {
                exit_code: 2,
                timed_out: false,
                cancelled: false,
                installed: detect_installed_edition(settings, opts.is_elevated)
                    != InstalledEdition::None,
                message,
            };
        }
        return AcquireOutcome {
            exit_code: 2,
            timed_out: false,
            cancelled: false,
            installed: installed_before != InstalledEdition::None,
            message: "winget.exe was not found on this PC.".to_string(),
        };
    };

    let sys_dir = system_directory();
    let mut last_code = 1;
    for (label, args) in attempts {
        if cancel.is_cancelled() {
            return AcquireOutcome {
                exit_code: -1,
                timed_out: false,
                cancelled: true,
                installed: detect_installed_edition(settings, opts.is_elevated)
                    != InstalledEdition::None,
                message: "Installation cancelled.".to_string(),
            };
        }

        on_output(OutputStream::Stdout, format!("> winget {args}\r\n"));
        let cb = on_output.clone();
        match run_streaming_with_root(
            cli_root,
            &winget,
            &args,
            Some(&sys_dir),
            Some(WINGET_TIMEOUT),
            cancel,
            cb,
        ) {
            Ok(res) if res.cancelled => {
                return AcquireOutcome {
                    exit_code: -1,
                    timed_out: false,
                    cancelled: true,
                    installed: detect_installed_edition(settings, opts.is_elevated)
                        != InstalledEdition::None,
                    message: "Installation cancelled.".to_string(),
                };
            }
            Ok(res) if res.timed_out => {
                return AcquireOutcome {
                    exit_code: -2,
                    timed_out: true,
                    cancelled: false,
                    installed: detect_installed_edition(settings, opts.is_elevated)
                        != InstalledEdition::None,
                    message: format!("{label} timed out after 15 minutes."),
                };
            }
            Ok(res) => {
                last_code = res.exit_code;
                if is_winget_already_up_to_date(res.exit_code) {
                    return AcquireOutcome {
                        exit_code: 0,
                        timed_out: false,
                        cancelled: false,
                        installed: true,
                        message: "Already up to date.".to_string(),
                    };
                }
                let installed_after = detect_installed_edition(settings, opts.is_elevated);
                if did_attempt_succeed(
                    opts.edition,
                    opts.upgrade,
                    installed_before,
                    installed_after,
                    res.exit_code,
                ) {
                    return AcquireOutcome {
                        exit_code: 0,
                        timed_out: false,
                        cancelled: false,
                        installed: installed_after != InstalledEdition::None,
                        message: format!("Completed via {label}."),
                    };
                }
            }
            Err(err) => {
                on_output(
                    OutputStream::Stderr,
                    format!("Failed to start winget ({label}): {err}\r\n"),
                );
                last_code = 1;
            }
        }
    }

    if opts.interactive && !opts.is_elevated {
        let _ = shell_execute_detached(MICROSOFT_STORE_URI, "", Some(&sys_dir), None)
            .or_else(|_| shell_execute_detached(MICROSOFT_STORE_WEB_URL, "", Some(&sys_dir), None));
    }

    AcquireOutcome {
        exit_code: if last_code == 0 { 1 } else { last_code },
        timed_out: false,
        cancelled: false,
        installed: detect_installed_edition(settings, opts.is_elevated) != InstalledEdition::None,
        message: format!("WinGet exited with code {last_code}."),
    }
}
