use std::path::{Path, PathBuf};
use std::ptr;

use windows_sys::Win32::Foundation::{ERROR_CANCELLED, GetLastError, HWND};
use windows_sys::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};
use windows_sys::Win32::UI::Shell::{
    SEE_MASK_FLAG_NO_UI, SEE_MASK_NOASYNC, SHELLEXECUTEINFOW, ShellExecuteExW,
};
use windows_sys::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;

use crate::discovery::{
    DiscoverySnapshot, ToolInfo, find_appmodel_package_path, find_windowsapps_glob_packages,
    is_path_in_admin_protected_root,
};
use crate::settings::HubSettings;
use crate::win32::{
    local_app_data_directory, program_files_directory, program_files_x86_directory,
    system_directory, to_wide, windows_directory,
};

const WT_PACKAGE_FAMILIES: [&str; 2] = [
    "Microsoft.WindowsTerminal_8wekyb3d8bbwe",
    "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe",
];

pub const MICROSOFT_STORE_URI: &str = "ms-windows-store://pdp/?productid=9P7KNL5RWT25";
pub const MICROSOFT_STORE_WEB_URL: &str = "https://apps.microsoft.com/detail/9P7KNL5RWT25";
pub const OFFICIAL_LICENSE_URL: &str = "https://learn.microsoft.com/en-us/sysinternals/license-terms";
pub const OFFICIAL_DOCS_URL: &str = "https://learn.microsoft.com/en-us/sysinternals/";
pub const GITHUB_REPO_URL: &str = "https://github.com/tretuttle/SysHub";

#[derive(Debug, Clone)]
pub enum LaunchError {
    UacCancelled,
    UntrustedElevationPath(String),
    Failed(String),
}

impl LaunchError {
    pub fn code(&self) -> &'static str {
        match self {
            Self::UacCancelled => "uac_cancelled",
            Self::UntrustedElevationPath(_) => "untrusted_elevation_path",
            Self::Failed(_) => "launch_failed",
        }
    }

    pub fn message(&self) -> String {
        match self {
            Self::UacCancelled => "Elevation prompt (UAC) was cancelled.".to_string(),
            Self::UntrustedElevationPath(m) | Self::Failed(m) => m.clone(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct PreparedShellExec {
    pub tool_id: String,
    pub display_name: String,
    pub file: String,
    pub parameters: String,
    pub working_dir: Option<PathBuf>,
    pub verb: Option<String>,
    pub success_message: String,
}

#[derive(Debug, Clone)]
pub struct PreparedShellOpen {
    pub primary_file: String,
    pub primary_params: String,
    pub working_dir: Option<PathBuf>,
    pub fallback_file: Option<String>,
    pub success_message: String,
}

pub fn resolve_cmd_exe() -> PathBuf {
    system_directory().join("cmd.exe")
}

pub fn resolve_explorer_exe() -> PathBuf {
    windows_directory().join("explorer.exe")
}

/// Quote a single Windows command-line argument following exact MSVCRT / CommandLineToArgvW rules
/// so embedded quotes and trailing backslashes (e.g. `x\`) can never escape the closing quote.
pub fn quote_windows_arg(arg: &str) -> String {
    let mut out = String::with_capacity(arg.len() + 2);
    out.push('"');
    let mut backslashes = 0usize;
    for ch in arg.chars() {
        if ch == '\\' {
            backslashes += 1;
        } else if ch == '"' {
            for _ in 0..(backslashes * 2 + 1) {
                out.push('\\');
            }
            out.push('"');
            backslashes = 0;
        } else {
            for _ in 0..backslashes {
                out.push('\\');
            }
            backslashes = 0;
            out.push(ch);
        }
    }
    for _ in 0..(backslashes * 2) {
        out.push('\\');
    }
    out.push('"');
    out
}

pub fn find_windows_terminal_exe(is_elevated: bool) -> Option<PathBuf> {
    let pf = program_files_directory();
    let local = local_app_data_directory();
    find_windows_terminal_exe_in(is_elevated, pf.as_deref(), local.as_deref(), true)
}

pub fn find_windows_terminal_exe_in(
    is_elevated: bool,
    program_files: Option<&Path>,
    local_app_data: Option<&Path>,
    probe_appmodel: bool,
) -> Option<PathBuf> {
    if !is_elevated
        && let Some(local) = local_app_data
    {
        let alias = local
            .join("Microsoft")
            .join("WindowsApps")
            .join("wt.exe");
        if alias.is_file() {
            return Some(alias);
        }
    }

    if probe_appmodel {
        for family in WT_PACKAGE_FAMILIES {
            if let Some((_, pkg_dir)) =
                find_appmodel_package_path(family, program_files, is_elevated)
            {
                let wt = pkg_dir.join("wt.exe");
                if wt.is_file() {
                    return Some(wt);
                }
            }
        }
    }

    for (_, pkg_dir) in find_windowsapps_glob_packages(program_files, "microsoft.windowsterminal_")
    {
        let wt = pkg_dir.join("wt.exe");
        if wt.is_file() {
            return Some(wt);
        }
    }

    None
}

/// Escapes literal `%` characters in `exe_to_run` as `"^%"` so `cmd.exe` does not expand
/// `%VAR%` sequences inside the executable path (e.g. `C:\a%OS%b\tool.exe`).
pub fn format_cmd_exe_invocation(exe_to_run: &str, effective_args: &str) -> String {
    let escaped_exe = exe_to_run.replace('%', "\"^%\"");
    if effective_args.is_empty() {
        format!("\"{escaped_exe}\"")
    } else {
        format!("\"{escaped_exe}\" {effective_args}")
    }
}

/// Passes `/d` to disable `HKCU\Software\Microsoft\Command Processor\AutoRun` (critical on elevated launches).
/// Escapes semicolons (`\;`) and MSVCRT inner quotes/backslashes (`quote_windows_arg`) so `wt.exe`
/// hands the exact intact executable path and arguments to `cmd.exe /d /k`.
/// When `cmd_line` has no whitespace (so `wt.exe` will not add outer quotes) and contains cmd.exe
/// metacharacters or delimiters (`&`, `|`, `^`, `(`, `)`, `<`, `>`, `%`, `!`, `;`, `,`, `=`),
/// wraps an extra outer quote pair so `cmd.exe /d /k` strips only the outer pair and does not split
/// paths like `C:\a&b\tool.exe` or `C:\a;b\tool.exe`.
pub fn format_wt_terminal_parameters(
    display_name: &str,
    cmd_exe: &Path,
    cmd_line: &str,
) -> String {
    let title_arg = quote_windows_arg(&format!("Sysinternals: {display_name}"));
    let cmd_exe_arg = quote_windows_arg(&cmd_exe.to_string_lossy());
    let escaped_cmd = escape_wt_semicolons(cmd_line);
    let has_ws = escaped_cmd.contains([' ', '\t']);
    let has_cmd_meta =
        escaped_cmd.contains(['&', '|', '^', '(', ')', '<', '>', '%', '!', ';', ',', '=']);
    let final_cmd = if !has_ws && has_cmd_meta {
        if escaped_cmd.starts_with('"')
            && escaped_cmd.ends_with('"')
            && escaped_cmd.len() >= 2
        {
            format!("\"{escaped_cmd}\"")
        } else {
            format!("\"\"{escaped_cmd}\"\"")
        }
    } else {
        escaped_cmd
    };
    let quoted_cmd = quote_windows_arg(&final_cmd);
    format!("new-tab --title {title_arg} {cmd_exe_arg} /d /k {quoted_cmd}")
}

pub fn has_help_token(raw_args: &str) -> bool {
    raw_args
        .split_whitespace()
        .any(|tok| tok == "-?" || tok == "/?")
}

/// Always includes `-accepteula` when `include_accept_eula && !skip_eula` (including `-?`/`/?`
/// Help presets, because Sysinternals CLI tools check EULA acceptance before parsing `-?`).
pub fn build_arguments(raw_args: &str, include_accept_eula: bool, skip_eula: bool) -> String {
    let trimmed = raw_args.trim();
    if !include_accept_eula || skip_eula {
        return trimmed.to_string();
    }
    if trimmed.to_ascii_lowercase().contains("accepteula") {
        return trimmed.to_string();
    }
    if trimmed.is_empty() {
        "-accepteula".to_string()
    } else {
        format!("-accepteula {trimmed}")
    }
}

pub fn escape_wt_semicolons(cmd: &str) -> String {
    cmd.replace(';', r"\;")
}

pub fn expand_env_vars(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let chars: Vec<char> = input.chars().collect();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '%'
            && let Some(end_rel) = chars[i + 1..].iter().position(|&c| c == '%')
            && end_rel > 0
        {
            let var_name: String = chars[i + 1..i + 1 + end_rel].iter().collect();
            if let Ok(val) = std::env::var(&var_name) {
                out.push_str(&val);
                i += end_rel + 2;
                continue;
            }
        }
        out.push(chars[i]);
        i += 1;
    }
    out
}

#[allow(clippy::too_many_arguments)]
pub fn prepare_tool_launch_with_retry<F>(
    tool_id: &str,
    snapshot: &mut DiscoverySnapshot,
    settings: &HubSettings,
    runner_is_elevated: bool,
    elevated: Option<bool>,
    extra_args: &str,
    force_terminal: bool,
    rescan: F,
) -> Result<PreparedShellExec, LaunchError>
where
    F: FnMut() -> DiscoverySnapshot,
{
    let pf = program_files_directory();
    let pf86 = program_files_x86_directory();
    prepare_tool_launch_with_retry_in_roots(
        tool_id,
        snapshot,
        settings,
        runner_is_elevated,
        elevated,
        extra_args,
        force_terminal,
        pf.as_deref(),
        pf86.as_deref(),
        rescan,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn prepare_tool_launch_with_retry_in_roots<F>(
    tool_id: &str,
    snapshot: &mut DiscoverySnapshot,
    settings: &HubSettings,
    runner_is_elevated: bool,
    elevated: Option<bool>,
    extra_args: &str,
    force_terminal: bool,
    program_files: Option<&Path>,
    program_files_x86: Option<&Path>,
    mut rescan: F,
) -> Result<PreparedShellExec, LaunchError>
where
    F: FnMut() -> DiscoverySnapshot,
{
    let mut tool = snapshot.find_tool(tool_id).cloned();
    let stale = match &tool {
        Some(t) => !t.is_installed || !Path::new(&t.full_executable_path).is_file(),
        None => true,
    };

    if stale {
        *snapshot = rescan();
        tool = snapshot.find_tool(tool_id).cloned();
    }

    let Some(tool) = tool else {
        return Err(LaunchError::Failed(format!("Unknown tool '{tool_id}'.")));
    };

    if !tool.is_installed || !Path::new(&tool.full_executable_path).is_file() {
        return Err(LaunchError::Failed(format!(
            "Executable not found: {}",
            tool.full_executable_path
        )));
    }

    let run_elevated = elevated.unwrap_or(settings.default_run_elevated);
    if run_elevated
        && !runner_is_elevated
        && !is_path_in_admin_protected_root(
            Path::new(&tool.full_executable_path),
            program_files,
            program_files_x86,
        )
    {
        return Err(LaunchError::UntrustedElevationPath(format!(
            "Refusing to elevate '{}' because '{}' is outside admin-protected Program Files directories. Install Sysinternals Suite from Microsoft Store, machine-scope WinGet, or Program Files\\Sysinternals to run as Administrator.",
            tool.display_name, tool.full_executable_path
        )));
    }

    let expanded_args = expand_env_vars(extra_args);
    let is_detached_gui_launcher = tool.id.eq_ignore_ascii_case("regjump");

    if force_terminal || (!tool.is_gui && !is_detached_gui_launcher) {
        return Ok(prepare_terminal_launch(
            &tool,
            &expanded_args,
            runner_is_elevated,
            run_elevated,
            settings,
        ));
    }

    let args = build_arguments(&expanded_args, settings.auto_accept_eula, tool.skip_eula);
    let cwd = Path::new(&tool.full_executable_path)
        .parent()
        .map(Path::to_path_buf)
        .or_else(|| Some(system_directory()));
    let verb = if run_elevated {
        Some("runas".to_string())
    } else {
        None
    };

    Ok(PreparedShellExec {
        tool_id: tool.id,
        display_name: tool.display_name.clone(),
        file: tool.full_executable_path,
        parameters: args,
        working_dir: cwd,
        verb,
        success_message: if run_elevated {
            format!("Launched {} as Administrator.", tool.display_name)
        } else {
            format!("Launched {}.", tool.display_name)
        },
    })
}

fn prepare_terminal_launch(
    tool: &ToolInfo,
    arguments: &str,
    runner_is_elevated: bool,
    run_elevated: bool,
    settings: &HubSettings,
) -> PreparedShellExec {
    let effective_args = build_arguments(arguments, settings.auto_accept_eula, tool.skip_eula);
    let exe_to_run = &tool.full_executable_path;
    let cmd_line = format_cmd_exe_invocation(exe_to_run, &effective_args);

    let wt_path = if settings.prefer_windows_terminal {
        find_windows_terminal_exe(runner_is_elevated || run_elevated)
    } else {
        None
    };
    let use_wt = wt_path.is_some();
    let cmd_exe = resolve_cmd_exe();

    let verb = if run_elevated {
        Some("runas".to_string())
    } else {
        None
    };

    let (file, parameters) = if let Some(wt) = wt_path {
        (
            wt.to_string_lossy().into_owned(),
            format_wt_terminal_parameters(&tool.display_name, &cmd_exe, &cmd_line),
        )
    } else {
        (
            cmd_exe.to_string_lossy().into_owned(),
            format!("/d /k \"{cmd_line}\""),
        )
    };

    let working_dir = std::env::var_os("USERPROFILE")
        .map(PathBuf::from)
        .filter(|p| p.is_dir())
        .or_else(|| Some(system_directory()));

    PreparedShellExec {
        tool_id: tool.id.clone(),
        display_name: tool.display_name.clone(),
        file,
        parameters,
        working_dir,
        verb,
        success_message: format!(
            "Opened {} in {}.",
            tool.display_name,
            if use_wt {
                "Windows Terminal"
            } else {
                "Command Prompt"
            }
        ),
    }
}

pub fn prepare_shell_open_named(
    target: &str,
    tool_id: Option<&str>,
    snapshot: &DiscoverySnapshot,
) -> Result<PreparedShellOpen, String> {
    let explorer_exe = resolve_explorer_exe().to_string_lossy().into_owned();
    let win_dir = windows_directory();
    let sys_dir = system_directory();

    match target {
        "tools_folder" => {
            let dir = &snapshot.install_info.tools_directory;
            if dir.is_empty() || !Path::new(dir).is_dir() {
                return Err("Sysinternals Tools directory is not available.".to_string());
            }
            Ok(PreparedShellOpen {
                primary_file: explorer_exe,
                primary_params: format!("\"{dir}\""),
                working_dir: Some(win_dir),
                fallback_file: None,
                success_message: "Opened Sysinternals Tools directory.".to_string(),
            })
        }
        "tool_folder" => {
            let tid = tool_id.ok_or_else(|| "toolId required for tool_folder".to_string())?;
            let tool = snapshot
                .find_tool(tid)
                .ok_or_else(|| format!("Unknown tool '{tid}'."))?;
            let path = &tool.full_executable_path;
            let params = if Path::new(path).is_file() {
                format!("/select,\"{path}\"")
            } else if let Some(parent) = Path::new(path).parent().filter(|p| p.is_dir()) {
                format!("\"{}\"", parent.to_string_lossy())
            } else {
                return Err(format!("Path not found: {path}"));
            };
            Ok(PreparedShellOpen {
                primary_file: explorer_exe,
                primary_params: params,
                working_dir: Some(win_dir),
                fallback_file: None,
                success_message: format!("Revealed {} in File Explorer.", tool.display_name),
            })
        }
        "tool_docs" => {
            let tid = tool_id.ok_or_else(|| "toolId required for tool_docs".to_string())?;
            let tool = snapshot
                .find_tool(tid)
                .ok_or_else(|| format!("Unknown tool '{tid}'."))?;
            Ok(PreparedShellOpen {
                primary_file: tool.docs_url.clone(),
                primary_params: String::new(),
                working_dir: Some(sys_dir),
                fallback_file: None,
                success_message: format!("Opened documentation for {}.", tool.display_name),
            })
        }
        "sysinternals_license" => Ok(PreparedShellOpen {
            primary_file: OFFICIAL_LICENSE_URL.to_string(),
            primary_params: String::new(),
            working_dir: Some(sys_dir),
            fallback_file: None,
            success_message: "Opened Microsoft Sysinternals license terms.".to_string(),
        }),
        "sysinternals_docs" => Ok(PreparedShellOpen {
            primary_file: OFFICIAL_DOCS_URL.to_string(),
            primary_params: String::new(),
            working_dir: Some(sys_dir),
            fallback_file: None,
            success_message: "Opened Microsoft Sysinternals documentation.".to_string(),
        }),
        "microsoft_store" => Ok(PreparedShellOpen {
            primary_file: MICROSOFT_STORE_URI.to_string(),
            primary_params: String::new(),
            working_dir: Some(sys_dir),
            fallback_file: Some(MICROSOFT_STORE_WEB_URL.to_string()),
            success_message: "Opened Microsoft Store listing.".to_string(),
        }),
        "github_repo" => Ok(PreparedShellOpen {
            primary_file: GITHUB_REPO_URL.to_string(),
            primary_params: String::new(),
            working_dir: Some(sys_dir),
            fallback_file: None,
            success_message: "Opened GitHub repository.".to_string(),
        }),
        other => Err(format!("Unsupported shell.open target '{other}'.")),
    }
}

pub fn spawn_shell_execute_async<F>(
    hwnd_raw: isize,
    file: String,
    parameters: String,
    working_dir: Option<PathBuf>,
    verb: Option<String>,
    fallback_file: Option<String>,
    on_done: F,
) -> Result<(), String>
where
    F: FnOnce(Result<(), LaunchError>) + Send + 'static,
{
    std::thread::Builder::new()
        .name("syshub-shellexec".to_string())
        .spawn(move || {
            let mut res = run_shell_execute_on_current_sta(
                hwnd_raw,
                &file,
                &parameters,
                working_dir.as_deref(),
                verb.as_deref(),
            );
            if res.is_err()
                && !matches!(res, Err(LaunchError::UacCancelled))
                && let Some(fb) = fallback_file
            {
                let fb_cwd = working_dir.clone().unwrap_or_else(windows_directory);
                res = run_shell_execute_on_current_sta(hwnd_raw, &fb, "", Some(&fb_cwd), None);
            }
            on_done(res);
        })
        .map(|_| ())
        .map_err(|e| format!("Failed to spawn ShellExecuteExW thread: {e}"))
}

pub fn shell_execute_detached(
    file: &str,
    parameters: &str,
    working_dir: Option<&Path>,
    verb: Option<&str>,
) -> Result<(), LaunchError> {
    let file_s = file.to_string();
    let params_s = parameters.to_string();
    let cwd_s = working_dir.map(Path::to_path_buf);
    let verb_s = verb.map(str::to_string);

    let handle = std::thread::Builder::new()
        .name("syshub-shellexec-sync".to_string())
        .spawn(move || {
            run_shell_execute_on_current_sta(
                0,
                &file_s,
                &params_s,
                cwd_s.as_deref(),
                verb_s.as_deref(),
            )
        })
        .map_err(|e| LaunchError::Failed(format!("Failed to spawn ShellExecuteExW thread: {e}")))?;

    handle
        .join()
        .map_err(|_| LaunchError::Failed("ShellExecuteExW thread panicked.".to_string()))?
}

fn run_shell_execute_on_current_sta(
    hwnd_raw: isize,
    file: &str,
    parameters: &str,
    working_dir: Option<&Path>,
    verb: Option<&str>,
) -> Result<(), LaunchError> {
    let hr = unsafe { CoInitializeEx(ptr::null(), COINIT_APARTMENTTHREADED as u32) };
    let com_init = hr >= 0;

    let file_w = to_wide(file);
    let params_w = if parameters.is_empty() {
        None
    } else {
        Some(to_wide(parameters))
    };
    let cwd_w = working_dir.map(|p| to_wide(p.as_os_str()));
    let verb_w = verb.map(to_wide);

    let mut sei: SHELLEXECUTEINFOW = unsafe { std::mem::zeroed() };
    sei.cbSize = std::mem::size_of::<SHELLEXECUTEINFOW>() as u32;
    sei.fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
    sei.hwnd = hwnd_raw as HWND;
    sei.lpVerb = verb_w.as_ref().map_or(ptr::null(), |v| v.as_ptr());
    sei.lpFile = file_w.as_ptr();
    sei.lpParameters = params_w.as_ref().map_or(ptr::null(), |v| v.as_ptr());
    sei.lpDirectory = cwd_w.as_ref().map_or(ptr::null(), |v| v.as_ptr());
    sei.nShow = SW_SHOWNORMAL;

    let ok = unsafe { ShellExecuteExW(&mut sei) };
    let err = if ok == 0 {
        unsafe { GetLastError() }
    } else {
        0
    };

    if com_init {
        unsafe {
            CoUninitialize();
        }
    }

    if ok == 0 {
        if err == ERROR_CANCELLED {
            return Err(LaunchError::UacCancelled);
        }
        return Err(LaunchError::Failed(format!(
            "ShellExecuteExW failed for '{file}' (err={err})."
        )));
    }
    Ok(())
}
