use std::ffi::OsStr;
use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::discovery::{
    DiscoveryEnvironment, discover_in_env, find_appmodel_package_path,
    find_windowsapps_glob_packages, find_winget_portable_in_root,
};
use crate::launch::{MICROSOFT_STORE_URI, MICROSOFT_STORE_WEB_URL, shell_execute_detached};
use crate::settings::HubSettings;
use crate::supervise::{CancelSignal, OutputStream, run_streaming_with_root};
use crate::trust::APP_INSTALLER_FAMILY;
use crate::win32::{OwnedHandle, local_app_data_directory, program_files_directory, system_directory};

pub const STORE_PRODUCT_ID: &str = "9P7KNL5RWT25";
pub const WINGET_PACKAGE_ID: &str = "Microsoft.Sysinternals.Suite";
pub const WINGET_TIMEOUT: Duration = Duration::from_secs(15 * 60);
/// WinGet `APPINSTALLER_CLI_ERROR_UPDATE_NOT_APPLICABLE` (0x8A15002B) — already up to date.
pub const WINGET_UPDATE_NOT_APPLICABLE: i32 = -1978335189;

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

    pub fn is_met_by(self, installed: InstalledEdition) -> bool {
        match self {
            Self::Auto => !matches!(
                installed,
                InstalledEdition::None | InstalledEdition::UserPortable
            ),
            Self::Store => installed == InstalledEdition::Store,
            Self::Portable => matches!(
                installed,
                InstalledEdition::Portable | InstalledEdition::MachinePortable
            ),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstalledEdition {
    None,
    Store,
    /// The WinGet edition, in a copy that this runner uses and can update.
    Portable,
    Local,
    /// The WinGet edition in the user's own folder, as an elevated runner sees it. SysHub never uses
    /// that folder while it runs as administrator.
    UserPortable,
    /// The WinGet edition for all users, as an unelevated runner sees it. SysHub uses it ahead of the
    /// user's own copy, but only an administrator can update it.
    MachinePortable,
}

/// A WinGet package that contains the suite.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WingetPackage {
    Store,
    Portable,
}

impl WingetPackage {
    fn label(self) -> &'static str {
        match self {
            Self::Store => "Microsoft Store (WinGet)",
            Self::Portable => "WinGet Portable",
        }
    }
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

/// Finds the install that answers a request for `edition`. Discovery reports only the tier it would
/// use, so a custom directory hides an installed Store or WinGet edition, and the Store edition hides
/// the WinGet one. This looks past the winner whenever the winner does not answer the request.
pub fn detect_installed_edition(
    edition: AcquireEdition,
    settings: &HubSettings,
    is_elevated: bool,
    env: &DiscoveryEnvironment,
) -> InstalledEdition {
    let winner = discovered_edition(settings, is_elevated, env);
    if edition.is_met_by(winner) {
        return winner;
    }
    let without_custom_dir = HubSettings {
        custom_tools_directory: String::new(),
        ..settings.clone()
    };
    if edition != AcquireEdition::Portable
        && discovered_edition(&without_custom_dir, is_elevated, env) == InstalledEdition::Store
    {
        return InstalledEdition::Store;
    }
    if edition != AcquireEdition::Store {
        let portable = portable_edition(is_elevated, env);
        if portable != InstalledEdition::None {
            return portable;
        }
    }
    winner
}

fn discovered_edition(
    settings: &HubSettings,
    is_elevated: bool,
    env: &DiscoveryEnvironment,
) -> InstalledEdition {
    let info = discover_in_env(settings, is_elevated, env).install_info;
    if !info.is_found {
        InstalledEdition::None
    } else if info.is_store_package {
        InstalledEdition::Store
    } else if info.is_winget_portable {
        portable_edition(is_elevated, env)
    } else {
        InstalledEdition::Local
    }
}

/// Like discovery, this prefers the copy for all users, and never trusts the user's folder when
/// elevated.
fn portable_edition(is_elevated: bool, env: &DiscoveryEnvironment) -> InstalledEdition {
    let is_in = |base: &Option<PathBuf>, winget: &str| {
        base.as_ref().is_some_and(|base| {
            find_winget_portable_in_root(&base.join(winget).join("Packages")).is_some()
        })
    };
    let for_all_users = is_in(&env.program_files, "WinGet");
    let for_this_user = is_in(&env.local_app_data, r"Microsoft\WinGet");
    match (for_all_users, for_this_user, is_elevated) {
        (true, _, true) | (false, true, false) => InstalledEdition::Portable,
        (true, _, false) => InstalledEdition::MachinePortable,
        (false, true, true) => InstalledEdition::UserPortable,
        (false, false, _) => InstalledEdition::None,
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

    for (_, pkg_dir) in find_windowsapps_glob_packages(program_files, APP_INSTALLER_FAMILY) {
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
) -> Result<Vec<(WingetPackage, String)>, AcquireOutcome> {
    let is_installed = edition.is_met_by(installed);
    // `winget upgrade` fails when the edition is not installed yet.
    let verb = if upgrade && is_installed {
        "upgrade"
    } else {
        "install"
    };
    let store = (
        WingetPackage::Store,
        format!(
            "{verb} --id {STORE_PRODUCT_ID} --source msstore --accept-package-agreements --accept-source-agreements"
        ),
    );
    let portable = (
        WingetPackage::Portable,
        format!(
            "{verb} --id {WINGET_PACKAGE_ID} --source winget --accept-package-agreements --accept-source-agreements"
        ),
    );
    let run_nothing = |exit_code: i32, message: &str| {
        Err(AcquireOutcome {
            exit_code,
            timed_out: false,
            cancelled: false,
            installed: is_installed,
            message: message.to_string(),
        })
    };

    match (edition, upgrade, installed) {
        (
            AcquireEdition::Auto,
            false,
            InstalledEdition::Store
            | InstalledEdition::Portable
            | InstalledEdition::MachinePortable
            | InstalledEdition::Local,
        ) => run_nothing(0, "Microsoft Sysinternals Suite is already installed."),
        (AcquireEdition::Auto, true, InstalledEdition::Local) => run_nothing(
            2,
            "Sysinternals Suite is installed from a local folder; update it manually or specify --edition store|portable.",
        ),
        // WinGet 1.30 refuses to update the user's copy from an elevated process, and an upgrade must
        // not add a second copy instead.
        (AcquireEdition::Auto | AcquireEdition::Portable, true, InstalledEdition::UserPortable) => {
            run_nothing(
                2,
                "The WinGet portable edition on this PC is in your user profile, and SysHub does not use that folder while it runs as administrator. To update that copy, run this command without administrator rights. To install an edition that SysHub can use as administrator, leave out --upgrade.",
            )
        }
        // An unelevated WinGet cannot update this copy, and SysHub would not use a second one.
        (AcquireEdition::Portable, _, InstalledEdition::MachinePortable)
        | (AcquireEdition::Auto, true, InstalledEdition::MachinePortable) => run_nothing(
            if upgrade { 2 } else { 0 },
            "The WinGet portable edition is installed for all users. To update it, restart SysHub as administrator.",
        ),
        (AcquireEdition::Store, ..) | (AcquireEdition::Auto, true, InstalledEdition::Store) => {
            Ok(vec![store])
        }
        (AcquireEdition::Portable, ..)
        | (AcquireEdition::Auto, true, InstalledEdition::Portable) => Ok(vec![portable]),
        (AcquireEdition::Auto, _, InstalledEdition::None | InstalledEdition::UserPortable) => {
            Ok(vec![store, portable])
        }
    }
}

fn did_winget_succeed(exit_code: i32) -> bool {
    exit_code == 0 || is_winget_already_up_to_date(exit_code)
}

/// The requested edition must be present, and WinGet must either report success or have just added
/// it. WinGet can return an error after the packages are in place.
pub fn did_attempt_succeed(
    edition: AcquireEdition,
    _upgrade: bool,
    installed_before: InstalledEdition,
    installed_after: InstalledEdition,
    exit_code: i32,
) -> bool {
    edition.is_met_by(installed_after)
        && (did_winget_succeed(exit_code) || !edition.is_met_by(installed_before))
}

pub fn run_acquire<F>(
    cli_root: &OwnedHandle,
    settings: &HubSettings,
    opts: &AcquireOptions,
    cancel: &CancelSignal,
    on_output: F,
) -> AcquireOutcome
where
    F: FnMut(OutputStream, String) + Send + Clone + 'static,
{
    run_acquire_in_env(
        cli_root,
        settings,
        opts,
        cancel,
        &DiscoveryEnvironment::system(),
        find_winget_exe(opts.is_elevated),
        on_output,
    )
}

pub fn run_acquire_in_env<F>(
    cli_root: &OwnedHandle,
    settings: &HubSettings,
    opts: &AcquireOptions,
    cancel: &CancelSignal,
    env: &DiscoveryEnvironment,
    winget: Option<PathBuf>,
    mut on_output: F,
) -> AcquireOutcome
where
    F: FnMut(OutputStream, String) + Send + Clone + 'static,
{
    let detect = || detect_installed_edition(opts.edition, settings, opts.is_elevated, env);
    let is_installed = || opts.edition.is_met_by(detect());
    let installed_before = detect();
    let attempts = match plan_acquire_attempts(opts.edition, opts.upgrade, installed_before) {
        Ok(plan) => plan,
        Err(early_outcome) => return early_outcome,
    };

    let Some(winget) = winget else {
        if opts.is_elevated {
            return AcquireOutcome {
                exit_code: 2,
                timed_out: false,
                cancelled: false,
                installed: opts.edition.is_met_by(installed_before),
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
                installed: is_installed(),
                message,
            };
        }
        return AcquireOutcome {
            exit_code: 2,
            timed_out: false,
            cancelled: false,
            installed: opts.edition.is_met_by(installed_before),
            message: "winget.exe was not found on this PC.".to_string(),
        };
    };

    let sys_dir = system_directory();
    let mut last_code = 1;
    for (package, mut args) in attempts {
        let label = package.label();
        // WinGet puts the portable edition in the user's own folder unless it gets a scope. The Store
        // edition always goes to Program Files.
        if opts.is_elevated && package == WingetPackage::Portable {
            args.push_str(" --scope machine");
        }
        if cancel.is_cancelled() {
            return AcquireOutcome {
                exit_code: -1,
                timed_out: false,
                cancelled: true,
                installed: is_installed(),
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
                    installed: is_installed(),
                    message: "Installation cancelled.".to_string(),
                };
            }
            Ok(res) if res.timed_out => {
                return AcquireOutcome {
                    exit_code: -2,
                    timed_out: true,
                    cancelled: false,
                    installed: is_installed(),
                    message: format!("{label} timed out after 15 minutes."),
                };
            }
            Ok(res) => {
                last_code = res.exit_code;
                if did_attempt_succeed(
                    opts.edition,
                    opts.upgrade,
                    installed_before,
                    detect(),
                    res.exit_code,
                ) {
                    return AcquireOutcome {
                        exit_code: 0,
                        timed_out: false,
                        cancelled: false,
                        installed: true,
                        message: if is_winget_already_up_to_date(res.exit_code) {
                            "Already up to date.".to_string()
                        } else {
                            format!("Completed via {label}.")
                        },
                    };
                }
                if did_winget_succeed(res.exit_code) {
                    return AcquireOutcome {
                        exit_code: 1,
                        timed_out: false,
                        cancelled: false,
                        installed: false,
                        message: format!(
                            "WinGet finished without an error, but SysHub cannot find the {label} install on this PC."
                        ),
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
        exit_code: last_code,
        timed_out: false,
        cancelled: false,
        installed: is_installed(),
        message: format!("WinGet exited with code {last_code}."),
    }
}
