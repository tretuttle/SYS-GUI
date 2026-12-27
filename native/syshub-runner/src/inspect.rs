use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::ffi::c_void;
use std::fs::{File, OpenOptions};
use std::hash::{BuildHasher, RandomState};
use std::io::{Read, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{
    ERROR_ACCESS_DENIED, GetLastError, HANDLE, NTSTATUS, STATUS_INFO_LENGTH_MISMATCH,
    STATUS_SUCCESS, STATUS_UNSUCCESSFUL, UNICODE_STRING, WIN32_ERROR,
};
use windows_sys::Win32::Storage::FileSystem::{
    BY_HANDLE_FILE_INFORMATION, FILE_EXECUTE, FILE_FLAG_BACKUP_SEMANTICS,
    FILE_FLAG_OPEN_REPARSE_POINT, FILE_GENERIC_READ, FILE_GENERIC_WRITE, FILE_READ_ATTRIBUTES,
    FILE_SHARE_READ, FILE_SHARE_WRITE, GetFileInformationByHandle,
};
use windows_sys::Win32::System::Threading::{
    OpenProcess, PROCESS_ACCESS_RIGHTS, PROCESS_QUERY_INFORMATION,
    PROCESS_QUERY_LIMITED_INFORMATION,
};

use crate::decode::decode_bytes;
use crate::discovery::DiscoverySnapshot;
use crate::launch::quote_windows_arg;
use crate::trust::any_program_can_change;
use crate::monitor::is_tool_eula_accepted;
use crate::protocol::{
    InspectCliCommands, InspectDllsData, InspectHandlesData, InspectOverviewData,
    InspectRestriction, InspectSignatureData, MonitorInspectReply, MonitorKillReply, ProcessDllRow,
    ProcessHandleRow,
};
use crate::supervise::{CancelSignal, run_capture_with_root};
use crate::win32::{
    OwnedHandle, RawProcessProbe, SnapshotProcess, create_new_file, ensure_safe_directory,
    final_path_of, is_current_process_elevated, is_process_handle_alive,
    is_self_or_ancestor_pid_of_any, local_app_data_directory, open_process_for_query,
    open_process_for_terminate, probe_process, probe_process_handle, process_creation_time,
    reopen_file, select_tree_descendants, snapshot_process_edges, terminate_process_handle,
    wait_process_exit,
};

pub const MAX_HANDLE_ROWS: usize = 4000;
pub const SIGCHECK_TIMEOUT: Duration = Duration::from_secs(15);
pub const LISTDLLS_TIMEOUT: Duration = Duration::from_secs(30);
pub const HANDLE_TIMEOUT: Duration = Duration::from_secs(60);
pub const PSKILL_TIMEOUT: Duration = Duration::from_secs(15);
const SYSTEM_IDLE_PID: u32 = 0;
const SYSTEM_PID: u32 = 4;

const LISTDLLS_COMMAND_LINE_LABEL: &str = "Command line:";

const ACCESS_DENIED: &str = "access_denied";
const PROCESS_IMAGE_FILE_NAME: i32 = 27;
const PROCESS_COMMAND_LINE_INFORMATION: i32 = 60;
const COMMAND_LINE_ATTEMPTS: usize = 3;
const PROCESS_PROTECTION_INFORMATION: i32 = 61;
/// The `Type` bits of `PS_PROTECTION.Level`. The other bits hold an audit flag and the signer.
const PROTECTION_TYPE_MASK: u8 = 0x07;
const PROCESS_IMAGE_FILE_MAPPING: i32 = 44;

// windows-sys only binds this behind `Wdk_System_Threading`, which Cargo.toml does not enable.
#[link(name = "ntdll", kind = "raw-dylib")]
unsafe extern "system" {
    fn NtQueryInformationProcess(
        process: HANDLE,
        information_class: i32,
        information: *mut c_void,
        information_len: u32,
        return_len: *mut u32,
    ) -> NTSTATUS;
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct InspectTarget {
    pub pid: u32,
    pub generation: u32,
    pub runner_pid: u32,
    pub ui_pid: Option<u32>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct KillTarget<'a> {
    pub pid: u32,
    pub creation_time: Option<&'a str>,
    pub tree: bool,
    pub runner_pid: u32,
    pub ui_pid: Option<u32>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ProcessClass {
    Alive { image_path: Option<String> },
    Exited,
    AccessDenied,
    Invalid,
    Protected { image_path: Option<String> },
}

impl ProcessClass {
    pub fn is_protected(&self) -> bool {
        matches!(self, Self::Protected { .. })
    }

    pub fn image_path(&self) -> Option<&str> {
        match self {
            Self::Alive { image_path } | Self::Protected { image_path } => image_path.as_deref(),
            _ => None,
        }
    }

    pub fn wire_state(&self) -> &'static str {
        match self {
            Self::Alive { .. } => "alive",
            Self::Protected { image_path: Some(_) } => "alive",
            Self::Protected { image_path: None } | Self::AccessDenied => "access_denied",
            Self::Exited | Self::Invalid => "exited",
        }
    }
}

pub fn classify_process(pid: u32, runner_pid: u32, ui_pid: Option<u32>) -> ProcessClass {
    if pid == SYSTEM_IDLE_PID {
        return ProcessClass::Invalid;
    }
    let is_protected = pid == SYSTEM_PID || pid == runner_pid || ui_pid == Some(pid);
    let mut probe = probe_process(pid);
    if probe == (RawProcessProbe::Alive { image_path: None }) {
        // The path is gone once a process has exited, which can happen right after the probe saw it
        // running.
        probe = probe_process(pid);
    }
    match probe {
        RawProcessProbe::Exited => ProcessClass::Exited,
        RawProcessProbe::AccessDenied => {
            if is_protected {
                ProcessClass::Protected { image_path: None }
            } else {
                ProcessClass::AccessDenied
            }
        }
        RawProcessProbe::Alive { image_path } => {
            if is_protected {
                ProcessClass::Protected { image_path }
            } else {
                ProcessClass::Alive { image_path }
            }
        }
    }
}

fn open_and_classify_process(
    pid: u32,
    runner_pid: u32,
    ui_pid: Option<u32>,
) -> (ProcessClass, Option<OwnedHandle>) {
    if pid == SYSTEM_IDLE_PID {
        return (ProcessClass::Invalid, None);
    }
    let is_protected = pid == SYSTEM_PID || pid == runner_pid || ui_pid == Some(pid);
    let handle = match open_process_for_query(pid) {
        Ok(h) => h,
        Err(ERROR_ACCESS_DENIED) => {
            let class = if is_protected {
                ProcessClass::Protected { image_path: None }
            } else {
                ProcessClass::AccessDenied
            };
            return (class, None);
        }
        Err(_) => return (ProcessClass::Exited, None),
    };

    let mut probe = probe_process_handle(&handle);
    if probe == (RawProcessProbe::Alive { image_path: None }) {
        // The path is gone once a process has exited, which can happen right after the probe saw it
        // running.
        probe = probe_process_handle(&handle);
    }
    match probe {
        RawProcessProbe::Exited => (ProcessClass::Exited, None),
        RawProcessProbe::AccessDenied => (
            if is_protected {
                ProcessClass::Protected { image_path: None }
            } else {
                ProcessClass::AccessDenied
            },
            None,
        ),
        RawProcessProbe::Alive { image_path } => (
            if is_protected {
                ProcessClass::Protected { image_path }
            } else {
                ProcessClass::Alive { image_path }
            },
            Some(handle),
        ),
    }
}

fn open_process(pid: u32, access: PROCESS_ACCESS_RIGHTS) -> Result<OwnedHandle, WIN32_ERROR> {
    let raw = unsafe { OpenProcess(access, 0, pid) };
    OwnedHandle::new(raw).ok_or_else(|| unsafe { GetLastError() })
}

/// `None` when Windows refuses the query, the target has exited, or it has no command line.
pub fn read_command_line(pid: u32) -> Option<String> {
    read_process_string(pid, PROCESS_COMMAND_LINE_INFORMATION)
}

/// The target's file name, if Windows knows it by only one. A running program can rename its own
/// file, and then nothing tells whether a tool prints the old name or the new one.
fn file_name_if_unrenamed(start_image_path: Option<&str>, image_path: Option<&str>) -> Option<String> {
    let (_, first_name) = start_image_path?.rsplit_once('\\')?;
    let (_, current_name) = image_path?.rsplit_once('\\')?;
    (first_name == current_name).then(|| current_name.to_string())
}

/// Asks Windows for a class of process information that is a `UNICODE_STRING`.
fn read_process_string(pid: u32, information_class: i32) -> Option<String> {
    let process = open_process(pid, PROCESS_QUERY_LIMITED_INFORMATION).ok()?;
    read_process_string_handle(process.raw(), information_class)
}

fn read_process_string_handle(process: HANDLE, information_class: i32) -> Option<String> {
    let mut buffer: Vec<u64> = Vec::new();
    // The first call only reports the length. A target can rewrite its own command line at any
    // time, so the length may grow again before the next call.
    for _ in 0..COMMAND_LINE_ATTEMPTS {
        let mut reported: u32 = 0;
        let status = unsafe {
            NtQueryInformationProcess(
                process,
                information_class,
                buffer.as_mut_ptr().cast(),
                size_of_val(buffer.as_slice()) as u32,
                &mut reported,
            )
        };
        match status {
            STATUS_SUCCESS => return decode_command_line(&buffer, reported as usize),
            STATUS_INFO_LENGTH_MISMATCH => {
                buffer.resize((reported as usize).div_ceil(size_of::<u64>()), 0);
            }
            _ => return None,
        }
    }
    None
}

/// Decodes the result of a query such as `ProcessCommandLineInformation`: a `UNICODE_STRING` followed
/// by the text it points at. Returns `None` unless that text lies entirely inside the `written` bytes.
pub fn decode_command_line(buffer: &[u64], written: usize) -> Option<String> {
    let header_len = size_of::<UNICODE_STRING>();
    let written = written.min(size_of_val(buffer));
    if written < header_len {
        return None;
    }
    let header = unsafe { buffer.as_ptr().cast::<UNICODE_STRING>().read() };
    let text_len = usize::from(header.Length);
    let text_start = (header.Buffer as usize).checked_sub(buffer.as_ptr() as usize)?;
    let text_end = text_start.checked_add(text_len)?;
    if text_len == 0 || text_start < header_len || text_end > written || text_start % 2 != 0 {
        return None;
    }
    let text = unsafe {
        std::slice::from_raw_parts(
            buffer.as_ptr().cast::<u16>().add(text_start / 2),
            text_len / 2,
        )
    };
    Some(String::from_utf16_lossy(text))
}

/// What Windows told the runner about its access to one target.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct InspectFacts {
    pub pid: u32,
    pub runner_elevated: bool,
    /// Windows refuses access to a process that is exiting, but nothing restricts it any more.
    pub exited: bool,
    /// Windows refused `PROCESS_QUERY_LIMITED_INFORMATION`.
    pub limited_open_denied: bool,
    /// Windows refused `PROCESS_QUERY_INFORMATION`, so Listdlls and handle will be refused too.
    pub query_open_denied: bool,
    /// `PS_PROTECTION.Level`, or `None` when Windows did not report one.
    pub protection_level: Option<u8>,
    /// Windows refused a `DeniedAction`.
    pub action_denied: bool,
}

impl InspectFacts {
    fn new(pid: u32, protection_level: Option<u8>) -> Self {
        Self {
            pid,
            runner_elevated: is_current_process_elevated(),
            protection_level,
            ..Default::default()
        }
    }
}

/// `None` when the target has exited, or when Windows refused nothing and no refusal can be
/// predicted.
pub fn classify_restriction(facts: &InspectFacts) -> Option<InspectRestriction> {
    if facts.exited {
        return None;
    }
    let refused = facts.limited_open_denied || facts.action_denied;
    let reason = denial_reason(facts);
    let applies = match reason {
        InspectRestriction::Kernel | InspectRestriction::ProtectedProcess => true,
        InspectRestriction::ElevationRequired => refused || facts.query_open_denied,
        // The tools enable privileges that an elevated runner does not hold, so only their real
        // result counts.
        InspectRestriction::AccessDenied => refused,
    };
    applies.then_some(reason)
}

fn denial_reason(facts: &InspectFacts) -> InspectRestriction {
    if facts.pid == SYSTEM_PID {
        InspectRestriction::Kernel
    } else if facts.protection_level.is_some_and(|level| level & PROTECTION_TYPE_MASK != 0) {
        InspectRestriction::ProtectedProcess
    } else if facts.runner_elevated {
        InspectRestriction::AccessDenied
    } else {
        InspectRestriction::ElevationRequired
    }
}

fn observe_target_handle(pid: u32, proc_h: HANDLE) -> InspectFacts {
    let mut facts = InspectFacts::new(pid, read_protection_level_handle(proc_h));
    // The tools also need to read memory and duplicate handles, but security software watches for
    // programs that ask for that. A target that withholds only those rights shows up when a tool is
    // refused. An elevated runner cannot use the answer.
    facts.query_open_denied = !facts.runner_elevated
        && open_process(pid, PROCESS_QUERY_INFORMATION)
            .is_err_and(|error| error == ERROR_ACCESS_DENIED);
    facts
}

/// `None` when Windows did not report a level.
fn read_protection_level(pid: u32) -> Option<u8> {
    let process = open_process(pid, PROCESS_QUERY_LIMITED_INFORMATION).ok()?;
    read_protection_level_handle(process.raw())
}

fn read_protection_level_handle(process: HANDLE) -> Option<u8> {
    // Windows writes one byte, but it refuses an unaligned buffer for other classes of this call.
    let mut level: u32 = 0;
    let status = unsafe {
        NtQueryInformationProcess(
            process,
            PROCESS_PROTECTION_INFORMATION,
            (&raw mut level).cast(),
            size_of::<u8>() as u32,
            std::ptr::null_mut(),
        )
    };
    (status == STATUS_SUCCESS).then_some(level as u8)
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DeniedAction {
    CheckSignature,
    ListModules,
    ListHandles,
    EndProcess { pid: u32 },
    EndTree,
}

/// Writes every message that tells the user Windows refused access, so that the advice always
/// matches the restriction.
pub fn denied_message(action: DeniedAction, facts: &InspectFacts) -> String {
    let refusal = match action {
        DeniedAction::CheckSignature => {
            "Windows did not provide this process's file path, so its signature cannot be checked."
                .to_string()
        }
        DeniedAction::ListModules => {
            "Windows denied access to this process's loaded modules.".to_string()
        }
        DeniedAction::ListHandles => {
            "Windows denied access to this process's open handles.".to_string()
        }
        DeniedAction::EndProcess { pid } => {
            format!("Windows denied the request to end process {pid}.")
        }
        DeniedAction::EndTree => {
            "Windows denied the request to end a process in this tree.".to_string()
        }
    };
    let advice = match classify_restriction(facts) {
        None => return refusal,
        Some(InspectRestriction::Kernel) => "The System process is part of the Windows kernel.",
        Some(InspectRestriction::ProtectedProcess) => {
            "Windows protects this process, even from administrators."
        }
        Some(InspectRestriction::ElevationRequired) if facts.protection_level.is_none() => {
            "Running SysHub as administrator may help, unless Windows protects this process."
        }
        Some(InspectRestriction::ElevationRequired) => "Running SysHub as administrator may help.",
        Some(InspectRestriction::AccessDenied) => {
            "SysHub already has administrator rights, so restarting it will not help."
        }
    };
    format!("{refusal} {advice}")
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InspectFacet {
    Overview,
    Signature,
    Dlls,
    Handles,
}

pub fn parse_inspect_facets(raw: Option<&[String]>) -> Result<Vec<InspectFacet>, String> {
    let Some(list) = raw.filter(|v| !v.is_empty()) else {
        return Ok(vec![InspectFacet::Overview, InspectFacet::Signature]);
    };
    let mut out = Vec::with_capacity(list.len());
    for item in list {
        if item.contains('\0') {
            return Err("Field 'facets' must not contain embedded NUL bytes.".to_string());
        }
        let facet = match item.trim().to_ascii_lowercase().as_str() {
            "overview" => InspectFacet::Overview,
            "signature" => InspectFacet::Signature,
            "dlls" => InspectFacet::Dlls,
            "handles" => InspectFacet::Handles,
            other => {
                return Err(format!(
                    "Unknown inspect facet '{other}' (expected overview, signature, dlls, or handles)."
                ));
            }
        };
        if !out.contains(&facet) {
            out.push(facet);
        }
    }
    Ok(out)
}

#[derive(Debug, Clone, Default)]
pub struct InspectToolsConfig {
    pub sigcheck_exe: Option<PathBuf>,
    pub listdlls_exe: Option<PathBuf>,
    pub handle_exe: Option<PathBuf>,
    pub pskill_exe: Option<PathBuf>,
    pub auto_accept_eula: bool,
}

impl InspectToolsConfig {
    pub fn from_discovery(snapshot: &DiscoverySnapshot, auto_accept_eula: bool) -> Self {
        Self {
            sigcheck_exe: snapshot.resolve_tool_exe("sigcheck"),
            listdlls_exe: snapshot.resolve_tool_exe("Listdlls"),
            handle_exe: snapshot.resolve_tool_exe("handle"),
            pskill_exe: snapshot.resolve_tool_exe("pskill"),
            auto_accept_eula,
        }
    }
}

pub fn build_inspect_cli_commands(
    pid: u32,
    image_path: Option<&str>,
    auto_accept_eula: bool,
) -> InspectCliCommands {
    let eula = if auto_accept_eula { " -accepteula" } else { "" };
    let signature = image_path.map(|p| {
        format!(
            "sigcheck.exe -nobanner{eula} -q -c -utf8 {}",
            quote_windows_arg(p)
        )
    });
    InspectCliCommands {
        signature,
        dlls: format!("Listdlls.exe {pid} -nobanner{eula}"),
        handles: format!("handle.exe -a -g -v -p {pid} -nobanner{eula}"),
        kill: format!("pskill.exe -nobanner{eula} {pid}"),
    }
}

pub fn parse_csv_fields(line: &str) -> Vec<String> {
    let mut fields = Vec::new();
    let mut cur = String::new();
    let mut in_quotes = false;
    let mut chars = line.trim_end_matches('\r').chars().peekable();

    while let Some(ch) = chars.next() {
        if in_quotes {
            if ch == '"' {
                if chars.peek() == Some(&'"') {
                    chars.next();
                    cur.push('"');
                } else {
                    in_quotes = false;
                }
            } else {
                cur.push(ch);
            }
        } else {
            match ch {
                '"' if cur.is_empty() => in_quotes = true,
                ',' => {
                    fields.push(std::mem::take(&mut cur));
                }
                _ => cur.push(ch),
            }
        }
    }
    fields.push(cur);
    fields
}

pub fn parse_sigcheck_csv(output: &str) -> Option<InspectSignatureData> {
    parse_sigcheck_row(output).map(|(_, signature)| signature)
}

/// Like `parse_sigcheck_csv`, but `None` when the row is about another file than `asked`. The tool
/// prints the path with its ASCII letters in lower case.
pub fn parse_sigcheck_csv_for(output: &str, asked: &str) -> Option<InspectSignatureData> {
    let (printed_path, signature) = parse_sigcheck_row(output)?;
    printed_path.eq_ignore_ascii_case(asked).then_some(signature)
}

/// Reads the first row and the path in it. Later lines can come from the program's version strings.
fn parse_sigcheck_row(output: &str) -> Option<(String, InspectSignatureData)> {
    let clean = output.strip_prefix('\u{FEFF}').unwrap_or(output);
    let mut header_map: Option<HashMap<String, usize>> = None;

    for raw_line in clean.lines() {
        let line = raw_line.trim_end_matches('\r').trim();
        if line.is_empty() {
            continue;
        }
        if header_map.is_none() {
            let cols = parse_csv_fields(line);
            let lower: Vec<String> = cols
                .iter()
                .map(|c| c.trim().to_ascii_lowercase())
                .collect();
            if lower.iter().any(|c| c == "path") && lower.iter().any(|c| c == "verified") {
                let mut map = HashMap::new();
                for (i, name) in lower.into_iter().enumerate() {
                    map.insert(name, i);
                }
                header_map = Some(map);
            }
            continue;
        }

        let map = header_map.as_ref()?;
        let cols = parse_csv_fields(line);
        if cols.len() < 2 {
            continue;
        }
        let get_col = |key: &str| -> Option<String> {
            let idx = *map.get(key)?;
            let val = cols.get(idx)?.trim();
            if val.is_empty() {
                None
            } else {
                Some(val.to_string())
            }
        };

        let verified = get_col("verified");
        let is_signed = verified
            .as_deref()
            .map(|v| v.eq_ignore_ascii_case("signed"))
            .unwrap_or(false);

        let signature = InspectSignatureData {
            status: "ready".to_string(),
            error_code: None,
            error_message: None,
            verified,
            is_signed,
            date: get_col("date"),
            publisher: get_col("publisher"),
            company: get_col("company"),
            description: get_col("description"),
            product: get_col("product"),
            product_version: get_col("product version"),
            file_version: get_col("file version"),
            machine_type: get_col("machine type"),
            running_file_not_confirmed: None,
        };
        return Some((get_col("path").unwrap_or_default(), signature));
    }

    None
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ParsedDlls {
    Ready {
        command_line: Option<String>,
        rows: Vec<ProcessDllRow>,
    },
    /// Holds what the tool printed. `denied_message` writes what the user reads.
    AccessDenied(String),
    Exited(String),
    ParseError(String),
}

/// Parse `Listdlls.exe <pid> -nobanner` output:
/// captures multi-line `Command line:` and `Base Size Path` module rows,
/// treating exit-0 `Access is denied` / `Error opening` as `AccessDenied` only when no
/// valid module table header was parsed (so command-line strings never cause false negatives).
pub fn parse_listdlls_output(output: &str) -> ParsedDlls {
    let clean = output.strip_prefix('\u{FEFF}').unwrap_or(output);
    let lines: Vec<&str> = clean.lines().map(|l| l.trim_end_matches('\r')).collect();

    let Some(header_idx) = lines
        .iter()
        .rposition(|line| is_listdlls_table_header(line.trim()))
    else {
        let lower = clean.to_ascii_lowercase();
        if lower.contains("access is denied")
            || lower.contains("unable to open process")
            || lower.contains("error opening")
        {
            return ParsedDlls::AccessDenied(clean.trim().to_string());
        }
        if lower.contains("no matching processes were found") {
            return ParsedDlls::Exited("Process is no longer running.".to_string());
        }
        return ParsedDlls::ParseError("ListDLLs returned unparseable output.".to_string());
    };

    let command_line = extract_listdlls_command_line(&lines[..header_idx]);
    let mut rows: Vec<ProcessDllRow> = Vec::new();
    for line in &lines[(header_idx + 1)..] {
        let trimmed = line.trim();
        if trimmed.is_empty() || trimmed.starts_with("---") {
            continue;
        }

        // Format: `0x00007ffbc7350000  0x26c000  C:\Windows\SYSTEM32\ntdll.dll`
        let Some((base_tok, rest1)) = split_first_ws_token(trimmed) else {
            continue;
        };
        let Some((size_tok, rest2)) = split_first_ws_token(rest1) else {
            continue;
        };
        if !is_hex_token(base_tok) || !is_hex_token(size_tok) {
            continue;
        }
        let Ok(size_bytes) = u64::from_str_radix(&size_tok[2..], 16) else {
            continue;
        };
        let path = rest2.trim();
        if path.is_empty() {
            continue;
        }
        rows.push(ProcessDllRow {
            base_address: base_tok.to_string(),
            size_bytes,
            size_hex: size_tok.to_string(),
            path: path.to_string(),
        });
    }

    ParsedDlls::Ready { command_line, rows }
}

/// Parses what `Listdlls.exe <pid>` printed for that process.
///
/// The tool prints `<file name> pid: <pid>`, then `Command line: <command line>`, then its table. Both
/// texts come from the process, and both can hold line breaks and a table. `command_line` is the one
/// Windows reports. The last heading is the tool's own unless the command line has it on that line.
/// Without `command_line` nothing tells the two apart, so no module is listed.
pub fn parse_target_dlls(output: &str, command_line: Option<&str>) -> ParsedDlls {
    // A file name can hold one colon, for an NTFS stream. So it can look like one of the first two
    // lines, but not like both.
    let from_command_line: Vec<&str> = output
        .lines()
        .skip_while(|line| !line.contains(" pid: "))
        .skip(1)
        .skip_while(|line| !line.starts_with(LISTDLLS_COMMAND_LINE_LABEL))
        .collect();
    let last_heading =
        from_command_line.iter().rposition(|line| is_listdlls_table_header(line.trim()));

    let parsed = parse_listdlls_output(output);
    let is_from_tool = match (&parsed, last_heading, command_line) {
        (ParsedDlls::Ready { .. }, Some(heading), Some(command_line)) => {
            let printed = from_command_line[heading].trim();
            let same_line = command_line.lines().nth(heading);
            !same_line.is_some_and(|line| may_print_as(line.trim(), printed))
        }
        (ParsedDlls::Ready { .. }, _, _) => false,
        // The tool prints a message in place of the command line, not after it.
        _ => from_command_line.is_empty(),
    };
    if is_from_tool {
        parsed
    } else {
        ParsedDlls::ParseError(
            "ListDLLs printed no module table that is sure to be its own.".to_string(),
        )
    }
}

/// Whether a tool can have printed `text` as `printed`. For a character that a code page lacks,
/// Windows can substitute an ASCII one that looks similar, such as `B` for `\u{FF22}`.
fn may_print_as(text: &str, printed: &str) -> bool {
    text.chars().count() == printed.chars().count()
        && text.chars().zip(printed.chars()).all(|(was, is)| was == is || !was.is_ascii())
}

fn is_listdlls_table_header(trimmed: &str) -> bool {
    let mut tokens = trimmed.split_whitespace();
    matches!(
        (tokens.next(), tokens.next(), tokens.next(), tokens.next()),
        (Some(a), Some(b), Some(c), None)
            if a.eq_ignore_ascii_case("Base")
                && b.eq_ignore_ascii_case("Size")
                && c.eq_ignore_ascii_case("Path")
    )
}

fn extract_listdlls_command_line(header_prefix: &[&str]) -> Option<String> {
    let (cmd_idx, first_rest) = header_prefix
        .iter()
        .enumerate()
        .find_map(|(i, line)| line.strip_prefix(LISTDLLS_COMMAND_LINE_LABEL).map(|rest| (i, rest)))?;

    let mut end = header_prefix.len();
    while end > cmd_idx + 1 && header_prefix[end - 1].trim().is_empty() {
        end -= 1;
    }

    let mut cmd = first_rest.trim().to_string();
    for cont in &header_prefix[(cmd_idx + 1)..end] {
        cmd.push('\n');
        cmd.push_str(cont);
    }
    let trimmed = cmd.trim().to_string();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed)
    }
}

fn split_first_ws_token(s: &str) -> Option<(&str, &str)> {
    let trimmed = s.trim_start();
    if trimmed.is_empty() {
        return None;
    }
    match trimmed.find(|c: char| c.is_whitespace()) {
        Some(idx) => Some((&trimmed[..idx], trimmed[idx..].trim_start())),
        None => Some((trimmed, "")),
    }
}

fn is_hex_token(s: &str) -> bool {
    let Some(hex) = s.strip_prefix("0x").or_else(|| s.strip_prefix("0X")) else {
        return false;
    };
    !hex.is_empty() && hex.bytes().all(|b| b.is_ascii_hexdigit())
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ParsedHandles {
    Ready {
        rows: Vec<ProcessHandleRow>,
        total_count: usize,
        truncated: bool,
        type_counts: BTreeMap<String, usize>,
    },
    NoMatchingHandles,
    /// Holds what the tool printed. `denied_message` writes what the user reads.
    AccessDenied(String),
    ParseError(String),
}

/// Resilient to commas inside file/registry handle `Name` (or `Process` name) because `handle -v`
/// emits unquoted CSV lines. Text in the `Process` name can still pass for the columns after it, which
/// `parse_target_handles` rules out.
pub fn parse_handle_csv(output: &str, max_rows: usize) -> ParsedHandles {
    parse_handle_rows(output, max_rows, |row| {
        row.match_indices(',').find_map(|(comma, _)| {
            let (pid, after_pid) = row[comma + 1..].split_once(',')?;
            let is_number = !pid.is_empty() && pid.bytes().all(|b| b.is_ascii_digit());
            if is_number { parse_handle_columns(after_pid) } else { None }
        })
    })
}

/// Parses the rows that `handle.exe -v -p <pid>` printed for that process.
///
/// A row starts with the file name and the PID, without quotes, and a file name can look like a whole
/// row. `file_name` is the one Windows reports, if it is certain. The tool can print another one, so a
/// row that does not start with it still counts if a single column holds the PID and an account
/// follows. An account has a backslash, which a file name cannot have.
pub fn parse_target_handles(
    output: &str,
    pid: u32,
    file_name: Option<&str>,
    max_rows: usize,
) -> ParsedHandles {
    let pid_column = format!(",{pid},");
    parse_handle_rows(output, max_rows, |row| {
        let after_file_name =
            file_name.and_then(|name| row.strip_prefix(name)?.strip_prefix(&pid_column));
        let after_pid = after_file_name.or_else(|| {
            let (_, after_pid) = row.split_once(&pid_column)?;
            let (account, _) = after_pid.split_once(',')?;
            let is_certain = account.contains('\\') && !after_pid.contains(&pid_column);
            is_certain.then_some(after_pid)
        })?;
        parse_handle_columns(after_pid)
    })
}

fn parse_handle_rows(
    output: &str,
    max_rows: usize,
    parse_row: impl Fn(&str) -> Option<ProcessHandleRow>,
) -> ParsedHandles {
    let cap = max_rows.clamp(1, MAX_HANDLE_ROWS);
    let clean = output.strip_prefix('\u{FEFF}').unwrap_or(output);

    let mut header_seen = false;
    let mut rows: Vec<ProcessHandleRow> = Vec::new();
    let mut type_counts: BTreeMap<String, usize> = BTreeMap::new();
    let mut total_count: usize = 0;
    let mut has_other_lines = false;

    for raw_line in clean.lines() {
        let line = raw_line.trim_end();
        if line.is_empty() {
            continue;
        }
        if !header_seen {
            let line_lower = line.to_ascii_lowercase();
            if line_lower.starts_with("process,pid,") && line_lower.contains(",handle,type,") {
                header_seen = true;
            }
            continue;
        }

        if let Some(row) = parse_row(line) {
            total_count += 1;
            *type_counts.entry(row.handle_type.clone()).or_insert(0) += 1;
            if rows.len() < cap {
                rows.push(row);
            }
        } else {
            has_other_lines = true;
        }
    }

    if !header_seen {
        let lower = clean.to_ascii_lowercase();
        if lower.contains("access is denied") || lower.contains("error opening process") {
            return ParsedHandles::AccessDenied(clean.trim().to_string());
        }
        if lower.contains("no matching handles found") {
            return ParsedHandles::NoMatchingHandles;
        }
        return ParsedHandles::ParseError("handle.exe returned unparseable output.".to_string());
    }
    if rows.is_empty() && has_other_lines {
        return ParsedHandles::ParseError(
            "handle.exe printed no row that is sure to be about this process.".to_string(),
        );
    }

    let truncated = total_count > rows.len();
    ParsedHandles::Ready {
        rows,
        total_count,
        truncated,
        type_counts,
    }
}

/// Reads the columns after the PID. Only the name can hold commas.
fn parse_handle_columns(after_pid: &str) -> Option<ProcessHandleRow> {
    let columns: Vec<&str> = after_pid.splitn(5, ',').map(str::trim).collect();
    let [_account, handle, handle_type, share_flags, name_and_access] = columns[..] else {
        return None;
    };
    let (name, access) = name_and_access.rsplit_once(',')?;
    is_hex_token(handle).then(|| ProcessHandleRow {
        handle: handle.to_string(),
        handle_type: handle_type.to_string(),
        share_flags: share_flags.to_string(),
        name: name.trim().to_string(),
        access: access.trim().to_string(),
    })
}

/// Execute `monitor.inspect` off the actor/monitor threads. Each CLI facet runs inside a fresh
/// per-run nested Job Object (under `cli_root` + any AppX container) registered in `cancel` so
/// `monitor.inspect.cancel` terminates the active child tree immediately while sequential Store
/// MSIX facets never collide across recycled Desktop AppX containers.
pub fn run_process_inspect(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    session_id: u64,
    target: InspectTarget,
    facets: &[InspectFacet],
    max_handle_rows: usize,
) -> Result<MonitorInspectReply, (&'static str, String)> {
    if cancel.is_cancelled() {
        return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
    }

    let (class, held_handle) = open_and_classify_process(target.pid, target.runner_pid, target.ui_pid);
    if matches!(class, ProcessClass::Invalid) {
        return Err(("invalid_pid", "Cannot inspect Idle process (PID 0).".to_string()));
    }

    let is_protected = class.is_protected();
    let image_path = class.image_path().map(str::to_string);
    let process_state = class.wire_state();
    let cli_commands =
        build_inspect_cli_commands(target.pid, image_path.as_deref(), tools.auto_accept_eula);

    let Some(held) = held_handle else {
        // Opening the target again would lose the reason if it has exited since.
        let facts = InspectFacts {
            exited: class == ProcessClass::Exited,
            limited_open_denied: class != ProcessClass::Exited,
            ..InspectFacts::new(target.pid, None)
        };
        return Ok(MonitorInspectReply {
            session_id,
            pid: target.pid,
            generation: target.generation,
            process_state: process_state.to_string(),
            is_protected,
            restriction: classify_restriction(&facts),
            image_path,
            start_image_path: None,
            creation_time: None,
            overview: if facets.contains(&InspectFacet::Overview) {
                Some(InspectOverviewData {
                    image_path: None,
                    command_line: None,
                    is_protected,
                })
            } else {
                None
            },
            signature: None,
            dlls: None,
            handles: None,
            cli_commands,
        });
    };

    // Hold `held` open across the entire request so Windows cannot reuse `target.pid` in between
    // reading process metadata and running the inspection tools.
    let initial_creation_time = process_creation_time(&held);
    let start_image_path = read_process_string_handle(held.raw(), PROCESS_IMAGE_FILE_NAME);
    let mut facts = observe_target_handle(target.pid, held.raw());
    let native_command_line = if facets.contains(&InspectFacet::Overview) {
        read_process_string_handle(held.raw(), PROCESS_COMMAND_LINE_INFORMATION)
    } else {
        None
    };

    let mut signature: Option<InspectSignatureData> = None;
    let mut dlls: Option<InspectDllsData> = None;
    let mut handles: Option<InspectHandlesData> = None;

    if facets.contains(&InspectFacet::Signature) {
        if cancel.is_cancelled() {
            return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
        }
        signature = Some(run_signature_facet(
            cli_root,
            cancel,
            tools,
            target.pid,
            image_path.as_deref(),
        )?);
    }

    if facets.contains(&InspectFacet::Dlls) {
        if cancel.is_cancelled() {
            return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
        }
        let d = run_dlls_facet(cli_root, cancel, tools, target, held.raw())?;
        facts.exited |= d.status == "exited";
        dlls = Some(d);
    }

    if facets.contains(&InspectFacet::Handles) {
        if cancel.is_cancelled() {
            return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
        }
        let file_name = file_name_if_unrenamed(start_image_path.as_deref(), image_path.as_deref());
        let h = run_handles_facet(
            cli_root,
            cancel,
            tools,
            target,
            file_name.as_deref(),
            max_handle_rows,
        )?;
        facts.exited |= h.status == "exited";
        handles = Some(h);
    }

    let mut denied: Vec<(&mut Option<String>, DeniedAction)> = Vec::new();
    if let Some(facet) = signature.as_mut().filter(|f| f.status == ACCESS_DENIED) {
        denied.push((&mut facet.error_message, DeniedAction::CheckSignature));
    }
    if let Some(facet) = dlls.as_mut().filter(|f| f.status == ACCESS_DENIED) {
        denied.push((&mut facet.error_message, DeniedAction::ListModules));
    }
    if let Some(facet) = handles.as_mut().filter(|f| f.status == ACCESS_DENIED) {
        denied.push((&mut facet.error_message, DeniedAction::ListHandles));
    }
    facts.action_denied = !denied.is_empty();

    let still_alive = is_process_handle_alive(&held);
    let same_creation_time = process_creation_time(&held) == initial_creation_time;
    if !same_creation_time
        || (!still_alive
            && (facts.action_denied
                || !facets.iter().any(|f| {
                    matches!(
                        f,
                        InspectFacet::Signature | InspectFacet::Dlls | InspectFacet::Handles
                    )
                })))
    {
        facts.exited = true;
    }

    for (message, action) in denied {
        *message = Some(denied_message(action, &facts));
    }

    let overview = if facets.contains(&InspectFacet::Overview) {
        Some(InspectOverviewData {
            image_path: image_path.clone(),
            command_line: native_command_line,
            is_protected,
        })
    } else {
        None
    };

    Ok(MonitorInspectReply {
        session_id,
        pid: target.pid,
        generation: target.generation,
        process_state: if facts.exited { "exited" } else { process_state }.to_string(),
        is_protected,
        restriction: classify_restriction(&facts),
        image_path,
        start_image_path,
        creation_time: if facts.exited {
            None
        } else {
            initial_creation_time.map(|t| t.to_string())
        },
        overview,
        signature,
        dlls,
        handles,
        cli_commands,
    })
}

/// Why a check of the file at a process's image path would not be about the file that it runs.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ImageFileProblem {
    /// The path holds U+FFFD, which stands for any text that is not valid Unicode.
    UnreadablePath,
    CannotOpen,
    /// Windows drops a trailing dot or space from the parts of a path, unless it starts with `\\?\`.
    PathNamesAnotherFile,
    /// Windows keeps reporting the old path after the program's folder was renamed.
    FileIsNotRunning,
    CannotCopy,
}

impl ImageFileProblem {
    fn message(self) -> &'static str {
        match self {
            Self::UnreadablePath => "This program's path has a character that SysHub cannot read.",
            Self::CannotOpen => {
                "SysHub cannot open this program's file so that no other program can change it while Sigcheck reads it."
            }
            Self::PathNamesAnotherFile => "Windows reads this program's path as a different file.",
            Self::FileIsNotRunning => "The file at this program's path is not the one that is running.",
            Self::CannotCopy => "SysHub could not make the copy of this program's file that Sigcheck reads.",
        }
    }
}

/// What Windows says about the file at a process's image path. That the process runs another file is
/// an `ImageFileProblem`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RunningFile {
    Confirmed,
    /// Windows refuses to say. It does so for every elevated process when SysHub is not elevated, for
    /// every protected process, and for nearly every Store app.
    NotConfirmed,
    Exited,
}

/// The file at a process's image path. It stays open for reading, and only reading is shared. Until this
/// value is dropped, no program can change or rename the file, or rename a folder above it.
#[derive(Debug)]
pub struct CheckedFile {
    pub running: RunningFile,
    held: File,
}

/// Makes sure that the held file is the one that the process runs, as far as Windows says which one
/// that is.
pub fn check_image_file(pid: u32, image_path: &str) -> Result<CheckedFile, ImageFileProblem> {
    if image_path.contains(char::REPLACEMENT_CHARACTER) {
        return Err(ImageFileProblem::UnreadablePath);
    }
    let literal_path = match image_path.strip_prefix(r"\\") {
        Some(rest) if rest.starts_with(r"?\") => image_path.to_string(),
        Some(share) => format!(r"\\?\UNC\{share}"),
        None => format!(r"\\?\{image_path}"),
    };
    let hold = |access| {
        OpenOptions::new().access_mode(access).share_mode(FILE_SHARE_READ).open(&literal_path)
    };
    // Windows answers which file a process runs only through a handle that may execute the file.
    let (held, executable) = match hold(FILE_GENERIC_READ | FILE_EXECUTE) {
        Ok(held) => (held, true),
        Err(_) => (hold(FILE_GENERIC_READ).map_err(|_| ImageFileProblem::CannotOpen)?, false),
    };
    let identity = identity_of(&held, &literal_path).ok_or(ImageFileProblem::CannotOpen)?;
    if file_identity(image_path).as_ref() != Some(&identity) {
        return Err(ImageFileProblem::PathNamesAnotherFile);
    }
    let running = ask_for_running_file(pid, &held, executable, image_path)?;
    Ok(CheckedFile { running, held })
}

/// The volume serial number, the file index, and the stream, because all streams of a file have its
/// index.
type FileIdentity = (u32, u32, u32, String);

fn file_identity(path: &str) -> Option<FileIdentity> {
    let file = OpenOptions::new().access_mode(FILE_READ_ATTRIBUTES).open(path).ok()?;
    identity_of(&file, path)
}

/// Takes the stream from the path that opened the file. Only ASCII letters lose their case. Unicode
/// lower-cases the Kelvin sign to `k`, but NTFS keeps those two apart.
fn identity_of(file: &File, path: &str) -> Option<FileIdentity> {
    let (_, name) = path.rsplit_once('\\')?;
    let stream = name.split_once(':').map_or("", |(_, stream)| stream).to_ascii_lowercase();
    let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) };
    (ok != 0).then_some((
        info.dwVolumeSerialNumber,
        info.nFileIndexHigh,
        info.nFileIndexLow,
        stream,
    ))
}

fn ask_for_running_file(
    pid: u32,
    held: &File,
    executable: bool,
    image_path: &str,
) -> Result<RunningFile, ImageFileProblem> {
    // A program decides who may execute a file that it plants. A Store app lets nobody else execute
    // its files either, but no program can plant one there.
    if !executable && !matches!(any_program_can_change(Path::new(image_path)), Ok(false)) {
        return Err(ImageFileProblem::CannotOpen);
    }
    let process = open_process(pid, PROCESS_QUERY_INFORMATION).ok();
    let answer = process.filter(|_| executable).map(|process| {
        // This class reads the file handle to ask about from the buffer, and its status is the answer.
        let mut file_handle = held.as_raw_handle();
        unsafe {
            NtQueryInformationProcess(
                process.raw(),
                PROCESS_IMAGE_FILE_MAPPING,
                (&raw mut file_handle).cast(),
                size_of::<HANDLE>() as u32,
                std::ptr::null_mut(),
            )
        }
    });
    match answer {
        Some(STATUS_SUCCESS) => Ok(RunningFile::Confirmed),
        // Windows says about an exited process what it says about one that runs another file.
        _ if probe_process(pid) == RawProcessProbe::Exited => Ok(RunningFile::Exited),
        Some(STATUS_UNSUCCESSFUL) => Err(ImageFileProblem::FileIsNotRunning),
        _ => Ok(RunningFile::NotConfirmed),
    }
}

/// Nobody may write the copy, its owner included, so nobody can add a name for it either.
const COPY_SDDL: &str = "D:P(A;;FR;;;OW)";

/// A copy of a checked file in a folder of the runner. Sigcheck reads the copy, because a program can
/// lead a path to another file while Sigcheck reads it. The copy stays open for reading, and only
/// reading is shared, so nobody can change, rename or delete it, or rename a folder above it. It is
/// deleted when this value is dropped.
#[derive(Debug)]
struct HeldCopy {
    path: String,
    held: Option<File>,
}

impl HeldCopy {
    /// Sigcheck cannot read a file while a handle that may write it is open. Only this one may.
    fn keep_only_reading(&mut self) -> std::io::Result<()> {
        let created = self.held.take().expect("held");
        let shared = reopen_file(&created, FILE_GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE)?;
        drop(created);
        self.held = Some(reopen_file(&shared, FILE_GENERIC_READ, FILE_SHARE_READ)?);
        Ok(())
    }
}

impl Drop for HeldCopy {
    fn drop(&mut self) {
        drop(self.held.take());
        let _ = std::fs::remove_file(&self.path);
    }
}

enum CopyStopped {
    Failed,
    Cancelled,
    TimedOut,
}

impl CheckedFile {
    fn into_copy(self, cancel: &CancelSignal, limit: Duration) -> Result<HeldCopy, CopyStopped> {
        let deadline = Instant::now() + limit;
        let failed = |_: std::io::Error| CopyStopped::Failed;
        let folder = copy_folder().ok_or(CopyStopped::Failed)?;
        remove_old_copies(&folder);
        let name = RandomState::new().hash_one(std::time::SystemTime::now());
        let created = create_new_file(
            &folder.join(format!("{name:016x}.exe")),
            FILE_GENERIC_READ | FILE_GENERIC_WRITE,
            FILE_SHARE_READ,
            COPY_SDDL,
        )
        .map_err(failed)?;
        let path = final_path_of(&created).ok_or(CopyStopped::Failed)?;
        let mut copy = HeldCopy { path, held: Some(created) };
        copy_bytes(&self.held, copy.held.as_ref().expect("held"), cancel, deadline)?;
        drop(self);
        copy.keep_only_reading().map_err(failed)?;
        if !leads_to_the_same_file_in_lower_case(&copy.path) {
            return Err(CopyStopped::Failed);
        }
        Ok(copy)
    }
}

/// A program of the user can set the user's TEMP and put links where the user may write. That matters
/// only to an elevated runner, which also deletes old copies there.
fn copy_folder() -> Option<PathBuf> {
    if is_current_process_elevated() {
        let base = local_app_data_directory()?;
        let folder = base.join(r"Temp\syshub-sigcheck");
        ensure_safe_directory(&folder, Some(&base)).ok()?;
        Some(folder)
    } else {
        let folder = std::env::temp_dir().join("syshub-sigcheck");
        std::fs::create_dir_all(&folder).ok()?;
        Some(folder)
    }
}

fn remove_old_copies(folder: &Path) {
    let Ok(entries) = std::fs::read_dir(folder) else {
        return;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let is_copy = name.to_str().and_then(|name| name.strip_suffix(".exe")).is_some_and(|stem| {
            stem.len() == 16 && stem.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
        });
        if is_copy && entry.file_type().is_ok_and(|kind| kind.is_file()) {
            let _ = std::fs::remove_file(entry.path());
        }
    }
}

fn copy_bytes(
    mut from: &File,
    mut to: &File,
    cancel: &CancelSignal,
    deadline: Instant,
) -> Result<(), CopyStopped> {
    let mut buffer = vec![0u8; 1 << 20];
    loop {
        if cancel.is_cancelled() {
            return Err(CopyStopped::Cancelled);
        }
        if Instant::now() >= deadline {
            return Err(CopyStopped::TimedOut);
        }
        let read = from.read(&mut buffer).map_err(|_| CopyStopped::Failed)?;
        if read == 0 {
            return Ok(());
        }
        to.write_all(&buffer[..read]).map_err(|_| CopyStopped::Failed)?;
    }
}

/// Sigcheck lower-cases the ASCII letters of a path before it opens it. Each folder on the way must
/// then still be the same folder, and not a link. A folder that holds the copy can be neither renamed
/// nor made case-sensitive, so this stays true while the copy is held.
pub fn leads_to_the_same_file_in_lower_case(path: &str) -> bool {
    let lower = path.to_ascii_lowercase();
    let Some(root) = path.strip_prefix(r"\\?\").and_then(|rest| rest.get(..3)) else {
        return false;
    };
    if !root.ends_with(r":\") {
        return false;
    }
    let ends = path.match_indices('\\').map(|(at, _)| at).filter(|&at| at > 6);
    ends.chain([path.len()]).all(|end| {
        let (real, lowered) = (&path[..end], &lower[..end]);
        real[5..] == lowered[5..] || {
            let real = entry_identity(real);
            real.is_some() && real == entry_identity(lowered)
        }
    })
}

fn entry_identity(path: &str) -> Option<FileIdentity> {
    let entry = OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .ok()?;
    identity_of(&entry, path)
}

fn run_signature_facet(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    pid: u32,
    image_path: Option<&str>,
) -> Result<InspectSignatureData, (&'static str, String)> {
    let Some(img) = image_path.filter(|s| !s.is_empty() && !s.contains('\0')) else {
        return Ok(InspectSignatureData {
            status: ACCESS_DENIED.to_string(),
            error_code: Some(ACCESS_DENIED.to_string()),
            ..Default::default()
        });
    };
    let refused = |problem: ImageFileProblem| InspectSignatureData {
        status: "error".to_string(),
        error_code: Some("error".to_string()),
        error_message: Some(problem.message().to_string()),
        ..Default::default()
    };
    let checked = match check_image_file(pid, img) {
        Ok(checked) => checked,
        Err(problem) => return Ok(refused(problem)),
    };
    let Some(sigcheck_exe) = tools.sigcheck_exe.as_deref().filter(|p| p.is_file()) else {
        return Ok(InspectSignatureData {
            status: "missing_tool".to_string(),
            error_code: Some("missing_tool".to_string()),
            error_message: Some(
                "sigcheck.exe not found. Install Microsoft Sysinternals Suite in Settings."
                    .to_string(),
            ),
            ..Default::default()
        });
    };
    if !tools.auto_accept_eula && !is_tool_eula_accepted("sigcheck", "Sigcheck") {
        return Ok(InspectSignatureData {
            status: "eula_required".to_string(),
            error_code: Some("eula_required".to_string()),
            error_message: Some(
                "Sigcheck EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once."
                    .to_string(),
            ),
            ..Default::default()
        });
    }

    let running = checked.running;
    let copy = match checked.into_copy(cancel, SIGCHECK_TIMEOUT) {
        Ok(copy) => copy,
        Err(CopyStopped::Failed) => return Ok(refused(ImageFileProblem::CannotCopy)),
        Err(CopyStopped::Cancelled) => {
            return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
        }
        Err(CopyStopped::TimedOut) => {
            return Ok(InspectSignatureData {
                status: "timeout".to_string(),
                error_code: Some("timeout".to_string()),
                error_message: Some(
                    "Copying this program's file for sigcheck took longer than 15s.".to_string(),
                ),
                ..Default::default()
            });
        }
    };
    let eula = if tools.auto_accept_eula {
        " -accepteula"
    } else {
        ""
    };
    let args = format!("-nobanner{eula} -q -c -utf8 {}", quote_windows_arg(&copy.path));
    let cap = match run_capture_with_root(
        cli_root,
        sigcheck_exe,
        &args,
        None,
        Some(SIGCHECK_TIMEOUT),
        cancel,
    ) {
        Ok(c) => c,
        Err(e) => {
            if cancel.is_cancelled() {
                return Err((
                    "session_cancelled",
                    "Inspection session was cancelled.".to_string(),
                ));
            }
            return Ok(InspectSignatureData {
                status: "error".to_string(),
                error_code: Some("error".to_string()),
                error_message: Some(format!("Failed to run sigcheck: {e}")),
                ..Default::default()
            });
        }
    };

    if cap.cancelled || cancel.is_cancelled() {
        return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
    }
    if cap.timed_out {
        return Ok(InspectSignatureData {
            status: "timeout".to_string(),
            error_code: Some("timeout".to_string()),
            error_message: Some("sigcheck timed out after 15s.".to_string()),
            ..Default::default()
        });
    }

    // Note: sigcheck may return exit code 1 for unsigned binaries while still emitting valid CSV.
    let decoded = decode_bytes(&cap.stdout);
    if let Some(parsed) = parse_sigcheck_csv_for(&decoded, &copy.path) {
        let not_confirmed = running != RunningFile::Confirmed;
        return Ok(InspectSignatureData {
            running_file_not_confirmed: not_confirmed.then_some(true),
            ..parsed
        });
    }

    if cap.exit_code != 0 && parse_sigcheck_csv(&decoded).is_none() {
        return Ok(InspectSignatureData {
            status: "error".to_string(),
            error_code: Some("error".to_string()),
            error_message: Some(format!("sigcheck exited with code {}.", cap.exit_code)),
            ..Default::default()
        });
    }

    Ok(InspectSignatureData {
        status: "parse_error".to_string(),
        error_code: Some("parse_error".to_string()),
        error_message: Some("sigcheck returned no result for this program's file.".to_string()),
        ..Default::default()
    })
}

fn run_dlls_facet(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    target: InspectTarget,
    held_handle: HANDLE,
) -> Result<InspectDllsData, (&'static str, String)> {
    let Some(listdlls_exe) = tools.listdlls_exe.as_deref().filter(|p| p.is_file()) else {
        return Ok(InspectDllsData {
            status: "missing_tool".to_string(),
            error_code: Some("missing_tool".to_string()),
            error_message: Some(
                "Listdlls.exe not found. Install Microsoft Sysinternals Suite in Settings."
                    .to_string(),
            ),
            ..Default::default()
        });
    };
    if !tools.auto_accept_eula && !is_tool_eula_accepted("Listdlls", "ListDLLs") {
        return Ok(InspectDllsData {
            status: "eula_required".to_string(),
            error_code: Some("eula_required".to_string()),
            error_message: Some(
                "ListDLLs EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once."
                    .to_string(),
            ),
            ..Default::default()
        });
    }

    let eula = if tools.auto_accept_eula {
        " -accepteula"
    } else {
        ""
    };
    let args = format!("{} -nobanner{eula}", target.pid);
    // A program can rewrite its own command line, so this read comes right before the tool's.
    let command_line = read_process_string_handle(held_handle, PROCESS_COMMAND_LINE_INFORMATION);
    let cap = match run_capture_with_root(
        cli_root,
        listdlls_exe,
        &args,
        None,
        Some(LISTDLLS_TIMEOUT),
        cancel,
    ) {
        Ok(c) => c,
        Err(e) => {
            if cancel.is_cancelled() {
                return Err((
                    "session_cancelled",
                    "Inspection session was cancelled.".to_string(),
                ));
            }
            return Ok(InspectDllsData {
                status: "error".to_string(),
                error_code: Some("error".to_string()),
                error_message: Some(format!("Failed to run Listdlls: {e}")),
                ..Default::default()
            });
        }
    };

    if cap.cancelled || cancel.is_cancelled() {
        return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
    }
    if cap.timed_out {
        return Ok(InspectDllsData {
            status: "timeout".to_string(),
            error_code: Some("timeout".to_string()),
            error_message: Some("Listdlls timed out after 30s.".to_string()),
            ..Default::default()
        });
    }

    let combined = format!(
        "{}\n{}",
        decode_bytes(&cap.stdout),
        decode_bytes(&cap.stderr)
    );
    match parse_target_dlls(&combined, command_line.as_deref()) {
        ParsedDlls::Ready { rows, .. } => Ok(InspectDllsData {
            status: "ready".to_string(),
            total_count: rows.len(),
            rows,
            ..Default::default()
        }),
        ParsedDlls::AccessDenied(_) => Ok(InspectDllsData {
            status: ACCESS_DENIED.to_string(),
            error_code: Some(ACCESS_DENIED.to_string()),
            ..Default::default()
        }),
        ParsedDlls::Exited(msg) => Ok(resolve_listdlls_no_match(
            classify_process(target.pid, target.runner_pid, target.ui_pid),
            msg,
        )),
        ParsedDlls::ParseError(msg) => {
            if matches!(
                classify_process(target.pid, target.runner_pid, target.ui_pid),
                ProcessClass::Exited
            ) {
                return Ok(InspectDllsData {
                    status: "exited".to_string(),
                    error_code: Some("process_exited".to_string()),
                    error_message: Some("Process exited during DLL inspection.".to_string()),
                    ..Default::default()
                });
            }
            let status = if cap.exit_code != 0 { "error" } else { "parse_error" };
            Ok(InspectDllsData {
                status: status.to_string(),
                error_code: Some(status.to_string()),
                error_message: Some(if cap.exit_code != 0 {
                    format!("Listdlls exited with code {}.", cap.exit_code)
                } else {
                    msg
                }),
                ..Default::default()
            })
        }
    }
}

pub fn resolve_listdlls_no_match(class: ProcessClass, msg: String) -> InspectDllsData {
    match class {
        ProcessClass::Exited | ProcessClass::Invalid => InspectDllsData {
            status: "exited".to_string(),
            error_code: Some("process_exited".to_string()),
            error_message: Some(msg),
            ..Default::default()
        },
        ProcessClass::Alive { .. }
        | ProcessClass::AccessDenied
        | ProcessClass::Protected { .. } => InspectDllsData {
            status: ACCESS_DENIED.to_string(),
            error_code: Some(ACCESS_DENIED.to_string()),
            ..Default::default()
        },
    }
}

fn run_handles_facet(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    target: InspectTarget,
    file_name: Option<&str>,
    max_handle_rows: usize,
) -> Result<InspectHandlesData, (&'static str, String)> {
    let Some(handle_exe) = tools.handle_exe.as_deref().filter(|p| p.is_file()) else {
        return Ok(InspectHandlesData {
            status: "missing_tool".to_string(),
            error_code: Some("missing_tool".to_string()),
            error_message: Some(
                "handle.exe not found. Install Microsoft Sysinternals Suite in Settings."
                    .to_string(),
            ),
            ..Default::default()
        });
    };
    if !tools.auto_accept_eula && !is_tool_eula_accepted("handle", "Handle") {
        return Ok(InspectHandlesData {
            status: "eula_required".to_string(),
            error_code: Some("eula_required".to_string()),
            error_message: Some(
                "Handle EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once."
                    .to_string(),
            ),
            ..Default::default()
        });
    }

    let eula = if tools.auto_accept_eula {
        " -accepteula"
    } else {
        ""
    };
    let args = format!("-a -g -v -p {} -nobanner{eula}", target.pid);
    let cap = match run_capture_with_root(
        cli_root,
        handle_exe,
        &args,
        None,
        Some(HANDLE_TIMEOUT),
        cancel,
    ) {
        Ok(c) => c,
        Err(e) => {
            if cancel.is_cancelled() {
                return Err((
                    "session_cancelled",
                    "Inspection session was cancelled.".to_string(),
                ));
            }
            return Ok(InspectHandlesData {
                status: "error".to_string(),
                error_code: Some("error".to_string()),
                error_message: Some(format!("Failed to run handle.exe: {e}")),
                ..Default::default()
            });
        }
    };

    if cap.cancelled || cancel.is_cancelled() {
        return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
    }
    if cap.timed_out {
        return Ok(InspectHandlesData {
            status: "timeout".to_string(),
            error_code: Some("timeout".to_string()),
            error_message: Some("handle.exe timed out after 60s.".to_string()),
            ..Default::default()
        });
    }

    let combined = format!(
        "{}\n{}",
        decode_bytes(&cap.stdout),
        decode_bytes(&cap.stderr)
    );
    match parse_target_handles(&combined, target.pid, file_name, max_handle_rows) {
        ParsedHandles::Ready {
            rows,
            total_count,
            truncated,
            type_counts,
        } => {
            let returned_count = rows.len();
            Ok(InspectHandlesData {
                status: if truncated {
                    "truncated_ready".to_string()
                } else {
                    "ready".to_string()
                },
                error_code: None,
                error_message: None,
                total_count,
                returned_count,
                truncated,
                type_counts,
                rows,
            })
        }
        ParsedHandles::NoMatchingHandles => {
            match classify_process(target.pid, target.runner_pid, target.ui_pid) {
                ProcessClass::Alive { .. } | ProcessClass::Protected { image_path: Some(_) } => {
                    Ok(InspectHandlesData {
                        status: "ready".to_string(),
                        error_code: None,
                        error_message: None,
                        total_count: 0,
                        returned_count: 0,
                        truncated: false,
                        type_counts: BTreeMap::new(),
                        rows: Vec::new(),
                    })
                }
                ProcessClass::Exited | ProcessClass::Invalid => Ok(InspectHandlesData {
                    status: "exited".to_string(),
                    error_code: Some("process_exited".to_string()),
                    error_message: Some("Process is no longer running.".to_string()),
                    ..Default::default()
                }),
                ProcessClass::AccessDenied | ProcessClass::Protected { image_path: None } => {
                    Ok(InspectHandlesData {
                        status: ACCESS_DENIED.to_string(),
                        error_code: Some(ACCESS_DENIED.to_string()),
                        ..Default::default()
                    })
                }
            }
        }
        ParsedHandles::AccessDenied(_) => Ok(InspectHandlesData {
            status: ACCESS_DENIED.to_string(),
            error_code: Some(ACCESS_DENIED.to_string()),
            ..Default::default()
        }),
        ParsedHandles::ParseError(msg) => {
            if matches!(
                classify_process(target.pid, target.runner_pid, target.ui_pid),
                ProcessClass::Exited
            ) {
                return Ok(InspectHandlesData {
                    status: "exited".to_string(),
                    error_code: Some("process_exited".to_string()),
                    error_message: Some("Process exited during handle enumeration.".to_string()),
                    ..Default::default()
                });
            }
            let status = if cap.exit_code != 0 { "error" } else { "parse_error" };
            Ok(InspectHandlesData {
                status: status.to_string(),
                error_code: Some(status.to_string()),
                error_message: Some(if cap.exit_code != 0 {
                    format!("handle.exe exited with code {}.", cap.exit_code)
                } else {
                    msg
                }),
                ..Default::default()
            })
        }
    }
}

fn kill_denied(pid: u32, tree: bool) -> (&'static str, String) {
    // In a tree, Windows can refuse a child, and then the root's protection level says nothing.
    let (action, protection_level) = if tree {
        (DeniedAction::EndTree, None)
    } else {
        (DeniedAction::EndProcess { pid }, read_protection_level(pid))
    };
    let facts = InspectFacts {
        action_denied: true,
        ..InspectFacts::new(pid, protection_level)
    };
    (ACCESS_DENIED, denied_message(action, &facts))
}

pub fn run_process_kill(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    target: KillTarget<'_>,
) -> Result<MonitorKillReply, (&'static str, String)> {
    let KillTarget {
        pid,
        creation_time,
        tree,
        runner_pid,
        ui_pid,
    } = target;
    if pid == SYSTEM_IDLE_PID {
        return Err(("invalid_pid", "Cannot terminate Idle process (PID 0).".to_string()));
    }
    let mut protected_descendants = vec![runner_pid];
    if let Some(u) = ui_pid {
        protected_descendants.push(u);
    }
    if pid == SYSTEM_PID
        || pid == runner_pid
        || ui_pid == Some(pid)
        || (tree && is_self_or_ancestor_pid_of_any(pid, &protected_descendants))
    {
        return Err((
            "protected_pid",
            format!("Refusing to terminate protected system or SysHub process (PID {pid})."),
        ));
    }

    let Some(expected_creation_time) = creation_time
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .and_then(|s| s.parse::<u64>().ok())
    else {
        return Err((
            "missing_creation_time",
            "Process creation time is required to end a process safely.".to_string(),
        ));
    };

    // Keep the process handle open across verification and termination so Windows cannot reuse
    // `pid` while the runner acts.
    let root_query = match open_process_for_query(pid) {
        Ok(h) => h,
        Err(ERROR_ACCESS_DENIED) => return Err(kill_denied(pid, tree)),
        Err(_) => {
            return Err((
                "process_exited",
                format!("Process {pid} has already exited."),
            ));
        }
    };
    if !is_process_handle_alive(&root_query) {
        return Err((
            "process_exited",
            format!("Process {pid} has already exited."),
        ));
    }
    let Some(actual_creation_time) = process_creation_time(&root_query) else {
        return Err((
            "not_confirmed",
            format!("Could not confirm creation time for PID {pid}."),
        ));
    };
    if actual_creation_time != expected_creation_time {
        return Err((
            "pid_reused",
            format!("Process {pid} has already exited and its PID now belongs to a newer process."),
        ));
    }

    if tree {
        return kill_process_tree_by_handles(
            pid,
            expected_creation_time,
            &root_query,
            runner_pid,
            ui_pid,
        );
    }

    let Some(pskill_exe) = tools.pskill_exe.as_deref().filter(|p| p.is_file()) else {
        return Err((
            "missing_tool",
            "pskill.exe not found. Install Microsoft Sysinternals Suite in Settings.".to_string(),
        ));
    };

    if !tools.auto_accept_eula && !is_tool_eula_accepted("pskill", "PsKill") {
        return Err((
            "eula_required",
            "PsKill EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once."
                .to_string(),
        ));
    }

    let eula = if tools.auto_accept_eula {
        " -accepteula"
    } else {
        ""
    };
    let args = format!("-nobanner{eula} {pid}");
    let cli_command = format!("pskill.exe {args}");

    let cap = run_capture_with_root(
        cli_root,
        pskill_exe,
        &args,
        None,
        Some(PSKILL_TIMEOUT),
        cancel,
    )
    .map_err(|e| ("kill_failed", format!("Failed to run pskill: {e}")))?;

    if cap.cancelled || cancel.is_cancelled() {
        return Err(("session_cancelled", "Termination request cancelled.".to_string()));
    }
    if cap.timed_out {
        return Err(("timeout", "pskill timed out after 15s.".to_string()));
    }

    if cap.exit_code == 0 {
        return Ok(MonitorKillReply {
            pid,
            tree: false,
            exit_code: 0,
            cli_command,
            message: format!("Terminated process PID {pid}."),
        });
    }

    let combined = format!(
        "{}\n{}",
        decode_bytes(&cap.stdout),
        decode_bytes(&cap.stderr)
    );
    let lower = combined.to_ascii_lowercase();
    let is_denied = lower.contains("access is denied");
    // Windows also denies access to a process that is already exiting.
    if is_denied {
        wait_process_exit(&root_query, 500);
    }
    let has_exited = !is_process_handle_alive(&root_query);
    if is_denied && !has_exited {
        return Err(kill_denied(pid, false));
    }
    if has_exited || lower.contains("does not exist") || lower.contains("not found") {
        return Err((
            "process_exited",
            format!("Process {pid} has already exited."),
        ));
    }

    Err((
        "kill_failed",
        format!("pskill exited with code {} for PID {pid}.", cap.exit_code),
    ))
}

/// A tree that still grows after this many looks starts processes faster than they can be ended.
const MAX_TREE_SWEEPS: usize = 50;

fn kill_process_tree_by_handles(
    root_pid: u32,
    root_creation_time: u64,
    root_query: &OwnedHandle,
    runner_pid: u32,
    ui_pid: Option<u32>,
) -> Result<MonitorKillReply, (&'static str, String)> {
    let root_term = match open_process_for_terminate(root_pid) {
        Ok(h) => Some(h),
        Err(ERROR_ACCESS_DENIED) => None,
        Err(_) => {
            if !is_process_handle_alive(root_query) {
                return Err((
                    "process_exited",
                    format!("Process {root_pid} has already exited."),
                ));
            }
            None
        }
    };
    if !is_process_handle_alive(root_query) {
        return Err((
            "process_exited",
            format!("Process {root_pid} has already exited."),
        ));
    }

    let Some(edges) = snapshot_process_edges() else {
        return Err((
            "kill_failed",
            format!("Failed to snapshot processes for tree PID {root_pid}."),
        ));
    };

    let mut children_by_parent: HashMap<u32, Vec<u32>> = HashMap::new();
    for (p, pp) in edges {
        children_by_parent.entry(pp).or_default().push(p);
    }

    // Only inspect candidates reachable from `root_pid` by parent PID, holding their handles
    // so neither PIDs nor creation times can shift under us before termination.
    let mut bfs = VecDeque::new();
    let mut visited: HashSet<u32> = HashSet::new();
    bfs.push_back(root_pid);
    visited.insert(root_pid);

    let mut reachable_snapshot: Vec<SnapshotProcess> = Vec::new();
    let mut term_handles: HashMap<u32, OwnedHandle> = HashMap::new();
    let mut query_handles: HashMap<u32, OwnedHandle> = HashMap::new();

    while let Some(parent_pid) = bfs.pop_front() {
        let Some(children) = children_by_parent.get(&parent_pid) else {
            continue;
        };
        for &cand_pid in children {
            if cand_pid == 0 || cand_pid == SYSTEM_PID || !visited.insert(cand_pid) {
                continue;
            }
            let is_protected_cand = cand_pid == runner_pid || ui_pid == Some(cand_pid);
            enum CandHandle {
                Terminate(OwnedHandle),
                QueryOnly(OwnedHandle),
            }
            let handle_res = if is_protected_cand {
                open_process_for_query(cand_pid).map(CandHandle::QueryOnly)
            } else {
                match open_process_for_terminate(cand_pid) {
                    Ok(th) => Ok(CandHandle::Terminate(th)),
                    Err(ERROR_ACCESS_DENIED) => {
                        open_process_for_query(cand_pid).map(CandHandle::QueryOnly)
                    }
                    Err(e) => Err(e),
                }
            };
            match handle_res {
                Ok(cand_h) => {
                    let h_ref = match &cand_h {
                        CandHandle::Terminate(h) | CandHandle::QueryOnly(h) => h,
                    };
                    if !is_process_handle_alive(h_ref) {
                        continue;
                    }
                    let ctime = process_creation_time(h_ref);
                    reachable_snapshot.push(SnapshotProcess {
                        pid: cand_pid,
                        parent_pid,
                        creation_time: ctime,
                    });
                    match cand_h {
                        CandHandle::Terminate(th) => {
                            term_handles.insert(cand_pid, th);
                        }
                        CandHandle::QueryOnly(qh) => {
                            query_handles.insert(cand_pid, qh);
                        }
                    }
                    bfs.push_back(cand_pid);
                }
                Err(ERROR_ACCESS_DENIED) => {
                    reachable_snapshot.push(SnapshotProcess {
                        pid: cand_pid,
                        parent_pid,
                        creation_time: None,
                    });
                    bfs.push_back(cand_pid);
                }
                Err(_) => {}
            }
        }
    }

    let selection = select_tree_descendants(root_pid, root_creation_time, &reachable_snapshot);
    let selected_set: HashSet<u32> = selection.descendants.iter().copied().collect();
    term_handles.retain(|pid, _| selected_set.contains(pid));
    query_handles.retain(|pid, _| selected_set.contains(pid));

    if selection
        .descendants
        .iter()
        .chain(&selection.unverified)
        .any(|&p| p == runner_pid || ui_pid == Some(p))
    {
        return Err((
            "protected_pid",
            format!("Refusing to terminate protected system or SysHub process (PID {root_pid})."),
        ));
    }

    if root_term.is_none() && selection.descendants.is_empty() {
        return Err(kill_denied(root_pid, true));
    }

    let mut verified_ctimes: HashMap<u32, u64> = HashMap::new();
    verified_ctimes.insert(root_pid, root_creation_time);
    for &desc_pid in &selection.descendants {
        if let Some(h_ref) = term_handles
            .get(&desc_pid)
            .or_else(|| query_handles.get(&desc_pid))
            && let Some(ctime) = process_creation_time(h_ref)
        {
            verified_ctimes.insert(desc_pid, ctime);
        }
    }

    let mut any_access_denied = !selection.unverified.is_empty();
    let mut any_other_err: Option<WIN32_ERROR> = None;

    // Terminate the root first so it cannot keep spawning children while descendants are ended.
    terminate_tree_handle(root_term.as_ref(), &mut any_access_denied, &mut any_other_err);
    for &desc_pid in &selection.descendants {
        terminate_tree_handle(
            term_handles.get(&desc_pid),
            &mut any_access_denied,
            &mut any_other_err,
        );
    }

    // A process can start another one until it has ended itself, so look again until nothing new turns up. Every handle
    // stays open, so Windows cannot give a parent's PID to a stranger.
    let mut sweep_handles: Vec<OwnedHandle> = Vec::new();
    let mut has_settled = false;
    for _ in 0..MAX_TREE_SWEEPS {
        let Some(edges) = snapshot_process_edges() else {
            break;
        };
        let known = verified_ctimes.len();
        for (cand_pid, cand_ppid) in edges {
            if cand_pid == 0
                || cand_pid == SYSTEM_PID
                || cand_pid == runner_pid
                || ui_pid == Some(cand_pid)
                || verified_ctimes.contains_key(&cand_pid)
            {
                continue;
            }
            let Some(&parent_ctime) = verified_ctimes.get(&cand_ppid) else {
                continue;
            };
            match open_process_for_terminate(cand_pid) {
                Ok(th) => {
                    if let Some(ctime) = process_creation_time(&th)
                        && ctime > parent_ctime
                    {
                        terminate_tree_handle(
                            Some(&th),
                            &mut any_access_denied,
                            &mut any_other_err,
                        );
                        verified_ctimes.insert(cand_pid, ctime);
                        sweep_handles.push(th);
                    }
                }
                Err(ERROR_ACCESS_DENIED) => {
                    if let Ok(qh) = open_process_for_query(cand_pid)
                        && is_process_handle_alive(&qh)
                        && let Some(ctime) = process_creation_time(&qh)
                        && ctime > parent_ctime
                    {
                        any_access_denied = true;
                        verified_ctimes.insert(cand_pid, ctime);
                        sweep_handles.push(qh);
                    }
                }
                Err(_) => {}
            }
        }
        if verified_ctimes.len() == known {
            has_settled = true;
            break;
        }
    }

    if any_access_denied {
        return Err(kill_denied(root_pid, true));
    }
    if let Some(err) = any_other_err {
        return Err((
            "kill_failed",
            format!("Failed to terminate process tree for PID {root_pid} (err={err})."),
        ));
    }
    if !has_settled {
        return Err((
            "kill_failed",
            format!("The process tree for PID {root_pid} may still start processes."),
        ));
    }

    Ok(MonitorKillReply {
        pid: root_pid,
        tree: true,
        exit_code: 0,
        cli_command: String::new(),
        message: format!("Terminated process tree for PID {root_pid}."),
    })
}

fn terminate_tree_handle(
    handle: Option<&OwnedHandle>,
    any_access_denied: &mut bool,
    any_other_err: &mut Option<WIN32_ERROR>,
) {
    let Some(h) = handle else {
        *any_access_denied = true;
        return;
    };
    if !is_process_handle_alive(h) {
        return;
    }
    let ended = terminate_process_handle(h, 1);
    // Windows also refuses this for a process that is already exiting, such as the console host of a program that has
    // just ended. So only a process that is still there after the wait counts as refused.
    wait_process_exit(h, 500);
    if let Err(err) = ended
        && is_process_handle_alive(h)
    {
        if err == ERROR_ACCESS_DENIED {
            *any_access_denied = true;
        } else {
            any_other_err.get_or_insert(err);
        }
    }
}
