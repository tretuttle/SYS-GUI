use std::path::{Path, PathBuf};
use std::ptr;

use windows_sys::Win32::Foundation::{ERROR_CANCELLED, GetLastError, HWND};
use windows_sys::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx, CoUninitialize};
use windows_sys::Win32::UI::Shell::{
    SEE_MASK_FLAG_NO_UI, SEE_MASK_NOASYNC, SHELLEXECUTEINFOW, ShellExecuteExW,
};
use windows_sys::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;

use crate::discovery::{
    DiscoverySnapshot, ToolInfo, allow_custom_tools_directory, find_appmodel_package_path,
    find_windowsapps_glob_packages,
};
use crate::settings::HubSettings;
use crate::trust::{TrustRule, WINDOWS_TERMINAL_FAMILIES, check_tool};
use crate::win32::{
    local_app_data_directory, program_files_directory, system_directory, to_wide,
    windows_directory,
};

/// How many UTF-16 units `cmd.exe` reads, its own quoted path included. It starts nothing from a
/// longer line.
const MAX_CMD_LINE: usize = 8191;

pub const MICROSOFT_STORE_URI: &str = "ms-windows-store://pdp/?productid=9P7KNL5RWT25";
pub const MICROSOFT_STORE_WEB_URL: &str = "https://apps.microsoft.com/detail/9P7KNL5RWT25";
pub const OFFICIAL_LICENSE_URL: &str = "https://learn.microsoft.com/en-us/sysinternals/license-terms";
pub const OFFICIAL_DOCS_URL: &str = "https://learn.microsoft.com/en-us/sysinternals/";
pub const GITHUB_REPO_URL: &str = "https://github.com/tretuttle/SYS-GUI";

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

/// Returns `None` when `is_elevated` is true, so that an elevated SysHub tells its pages that terminals
/// open in Command Prompt.
///
/// A terminal that runs as administrator gets none. Windows Terminal reads its settings from the
/// user's profile, also while it runs. Every program of the user can bind a key there to a command,
/// which would then run as administrator.
pub fn find_windows_terminal_exe(is_elevated: bool) -> Option<PathBuf> {
    let program_files = program_files_directory();
    let local = local_app_data_directory();
    find_windows_terminal_exe_in(is_elevated, program_files.as_deref(), local.as_deref(), true)
}

pub fn find_windows_terminal_exe_in(
    is_elevated: bool,
    program_files: Option<&Path>,
    local_app_data: Option<&Path>,
    probe_appmodel: bool,
) -> Option<PathBuf> {
    if is_elevated {
        return None;
    }
    if let Some(local) = local_app_data {
        let alias = local
            .join("Microsoft")
            .join("WindowsApps")
            .join("wt.exe");
        if alias.is_file() {
            return Some(alias);
        }
    }

    WINDOWS_TERMINAL_FAMILIES.into_iter().find_map(|family| {
        let from_appmodel = probe_appmodel
            .then(|| find_appmodel_package_path(family, program_files, false))
            .flatten();
        from_appmodel
            .into_iter()
            .chain(find_windowsapps_glob_packages(program_files, family))
            .map(|(_, package)| package.join("wt.exe"))
            .find(|wt| wt.is_file())
    })
}

/// Rewrites a tool's arguments so that `cmd.exe` hands them over as typed and runs nothing else.
///
/// Arguments without `&`, `|`, `<`, `>`, `^`, or `%` stay as they are. In all others, a caret goes
/// before each of those characters, before each double quote, and before the character after each
/// `%`. Escaped quotes never start quoted text, in which a caret would be an ordinary character.
/// The caret after a `%` makes `cmd.exe` look up a name that starts with a caret, which only a variable
/// made on purpose has. For an elevated terminal, see `find_variable`. A caret before the `%` is not
/// enough, because `%OS:Windows_NT=&calc&%` is replaced before any caret is read.
/// Parentheses need no caret, because they only group commands where a command can start. For `!`,
/// see `cmd_switches`.
///
/// A line break has no escape. `cmd.exe` ignores the text after a line feed, and it deletes carriage
/// returns. It hands over the other control characters, but nobody can see that they are there.
fn escape_cmd_arguments(args: &str) -> Result<String, LaunchError> {
    const SPECIAL: [char; 6] = ['&', '|', '<', '>', '^', '%'];

    if let Some(ch) = args.chars().find(|&ch| ch.is_control() && ch != '\t') {
        return Err(LaunchError::Failed(match ch {
            '\r' | '\n' => "SysHub couldn't open the terminal because the arguments contain a line break. Put them on one line and try again.".to_string(),
            _ => format!(
                "SysHub couldn't open the terminal because the arguments contain an invisible control character (U+{:04X}). Type them again instead of pasting them.",
                u32::from(ch)
            ),
        }));
    }
    if !args.contains(SPECIAL) {
        return Ok(args.to_string());
    }
    let mut escaped = String::with_capacity(args.len() * 2);
    let mut after_percent = false;
    for ch in args.chars() {
        if after_percent || ch == '"' || SPECIAL.contains(&ch) {
            escaped.push('^');
        }
        escaped.push(ch);
        after_percent = ch == '%';
    }
    Ok(escaped)
}

/// Returns the first text between two percent signs, which `cmd.exe` replaces if it names a variable.
///
/// No escape stops that. A program without administrator rights can create a variable with any name in
/// the user's environment, with carets as well, and the value can hold a command. An elevated terminal
/// would run it as administrator.
fn find_variable(command: &str) -> Option<&str> {
    let start = command.find('%')?;
    let end = start + 1 + command[start + 1..].find('%')?;
    Some(&command[start..=end])
}

/// `/d` skips the command in `HKCU\Software\Microsoft\Command Processor\AutoRun`, which an elevated
/// `cmd.exe` would run as administrator.
///
/// A user can turn on delayed expansion for every `cmd.exe`. It replaces `!NAME!` after the carets
/// are gone, so only a switch can stop it.
fn cmd_switches(cmd_line: &str) -> &'static str {
    if cmd_line.contains('!') {
        "/d /v:off /k"
    } else {
        "/d /k"
    }
}

/// Escapes literal `%` characters in `exe_to_run` as `"^%"` so `cmd.exe` does not expand
/// `%VAR%` sequences inside the executable path (e.g. `C:\a%OS%b\tool.exe`).
pub fn format_cmd_exe_invocation(exe_to_run: &str, escaped_args: &str) -> String {
    let escaped_exe = exe_to_run.replace('%', "\"^%\"");
    if escaped_args.is_empty() {
        format!("\"{escaped_exe}\"")
    } else {
        format!("\"{escaped_exe}\" {escaped_args}")
    }
}

/// Escapes semicolons (`\;`) and MSVCRT inner quotes/backslashes (`quote_windows_arg`) so `wt.exe`
/// hands the exact intact executable path and arguments to `cmd.exe /d /k`. The title needs the same,
/// because a package manifest can put any text in a tool's name.
/// When `cmd_line` has no whitespace (so `wt.exe` will not add outer quotes) and contains cmd.exe
/// metacharacters or delimiters (`&`, `|`, `^`, `(`, `)`, `<`, `>`, `%`, `!`, `;`, `,`, `=`),
/// wraps an extra outer quote pair so `cmd.exe /d /k` strips only the outer pair and does not split
/// paths like `C:\a&b\tool.exe` or `C:\a;b\tool.exe`.
pub fn format_wt_terminal_parameters(
    display_name: &str,
    cmd_exe: &Path,
    cmd_line: &str,
) -> String {
    let title = format!("Sysinternals: {display_name}");
    let title_arg = quote_windows_arg(&escape_wt_semicolons(&title));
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
    let switches = cmd_switches(cmd_line);
    format!("new-tab --title {title_arg} {cmd_exe_arg} {switches} {quoted_cmd}")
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
    prepare_tool_launch_by_rule(
        tool_id,
        snapshot,
        settings,
        runner_is_elevated,
        elevated,
        extra_args,
        force_terminal,
        &TrustRule::of_this_pc(),
        rescan,
    )
}

#[allow(clippy::too_many_arguments)]
pub fn prepare_tool_launch_by_rule<F>(
    tool_id: &str,
    snapshot: &mut DiscoverySnapshot,
    settings: &HubSettings,
    runner_is_elevated: bool,
    elevated: Option<bool>,
    extra_args: &str,
    force_terminal: bool,
    rule: &TrustRule,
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

    let Some(mut tool) = tool else {
        return Err(LaunchError::Failed(format!("Unknown tool '{tool_id}'.")));
    };

    if !tool.is_installed || !Path::new(&tool.full_executable_path).is_file() {
        return Err(LaunchError::Failed(format!(
            "Executable not found: {}",
            tool.full_executable_path
        )));
    }

    let run_elevated = elevated.unwrap_or(settings.default_run_elevated);
    // An elevated runner gives every program it starts its own rights.
    if run_elevated || runner_is_elevated {
        let named = PathBuf::from(&tool.full_executable_path);
        let resolved = check_tool(rule, &named, runner_is_elevated).map_err(|refusal| {
            let uses_custom_folder = allow_custom_tools_directory(runner_is_elevated)
                && !settings.custom_tools_directory.trim().is_empty();
            LaunchError::UntrustedElevationPath(rule.explain_for_tool(
                &refusal,
                &tool.display_name,
                &named,
                uses_custom_folder,
            ))
        })?;
        tool.full_executable_path = resolved.to_string_lossy().into_owned();
    }

    let expanded_args = expand_env_vars(extra_args);
    let is_detached_gui_launcher = tool.id.eq_ignore_ascii_case("regjump");

    if force_terminal || (!tool.is_gui && !is_detached_gui_launcher) {
        return prepare_terminal_launch(
            &tool,
            &expanded_args,
            runner_is_elevated,
            run_elevated,
            settings,
            rule,
        );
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
    rule: &TrustRule,
) -> Result<PreparedShellExec, LaunchError> {
    let terminal_is_elevated = runner_is_elevated || run_elevated;
    let effective_args = build_arguments(arguments, settings.auto_accept_eula, tool.skip_eula);
    let exe_to_run = &tool.full_executable_path;
    let mut cmd_line =
        format_cmd_exe_invocation(exe_to_run, &escape_cmd_arguments(&effective_args)?);
    let tool_folder = Path::new(exe_to_run).parent().filter(|_| terminal_is_elevated);
    // `cmd.exe` looks for a program in the current folder first, and every program of the user can put
    // one in the profile folder. Windows starts an elevated program in the system folder, whatever
    // folder it was asked for.
    if let Some(folder) = tool_folder {
        let folder = folder.display();
        // The line names the folder twice, so one percent sign in its path is enough for a variable.
        if let Some(variable) = find_variable(&format!("{folder} {exe_to_run} {effective_args}")) {
            return Err(LaunchError::Failed(format!(
                "SysHub couldn't open the terminal as administrator because it doesn't know the variable \"{variable}\". Another program could define it and run a command as administrator. Type the value itself, or remove a percent sign."
            )));
        }
        cmd_line = format!("cd /d \"{folder}\" && {cmd_line}");
    }
    let cmd_exe = resolve_cmd_exe();
    let cmd_parameters = format!("{} \"{cmd_line}\"", cmd_switches(&cmd_line));

    // Windows Terminal starts the same line, without the quotes around the path of `cmd.exe`.
    let whole_line = format!("\"{}\" {cmd_parameters}", cmd_exe.display());
    let length = whole_line.encode_utf16().count();
    if length > MAX_CMD_LINE {
        return Err(LaunchError::Failed(format!(
            "SysHub couldn't open the terminal because the command is too long. It has {length} characters, and Command Prompt reads at most {MAX_CMD_LINE}. Shorten the arguments and try again."
        )));
    }

    let wt_path = if settings.prefer_windows_terminal {
        let local = local_app_data_directory();
        let program_files = rule.program_files.as_deref();
        find_windows_terminal_exe_in(terminal_is_elevated, program_files, local.as_deref(), true)
    } else {
        None
    };
    let use_wt = wt_path.is_some();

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
            cmd_parameters,
        )
    };

    let working_dir = tool_folder
        .map(Path::to_path_buf)
        .or_else(|| std::env::var_os("USERPROFILE").map(PathBuf::from).filter(|p| p.is_dir()))
        .or_else(|| Some(system_directory()));

    Ok(PreparedShellExec {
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
    })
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
