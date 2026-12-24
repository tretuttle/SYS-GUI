use std::collections::{BTreeMap, HashMap};
use std::path::{Path, PathBuf};
use std::time::Duration;

use crate::decode::decode_bytes;
use crate::discovery::DiscoverySnapshot;
use crate::launch::quote_windows_arg;
use crate::monitor::is_tool_eula_accepted;
use crate::protocol::{
    InspectCliCommands, InspectDllsData, InspectHandlesData, InspectOverviewData,
    InspectSignatureData, MonitorInspectReply, MonitorKillReply, ProcessDllRow, ProcessHandleRow,
};
use crate::supervise::{CancelSignal, run_capture_with_root};
use crate::win32::{OwnedHandle, RawProcessProbe, is_self_or_ancestor_pid_of_any, probe_process};

pub const MAX_HANDLE_ROWS: usize = 4000;
pub const SIGCHECK_TIMEOUT: Duration = Duration::from_secs(15);
pub const LISTDLLS_TIMEOUT: Duration = Duration::from_secs(30);
pub const HANDLE_TIMEOUT: Duration = Duration::from_secs(60);
pub const PSKILL_TIMEOUT: Duration = Duration::from_secs(15);
const SYSTEM_IDLE_PID: u32 = 0;
const SYSTEM_PID: u32 = 4;

const HANDLE_CSV_COL_COUNT: usize = 8;
const HANDLE_CSV_HANDLE_COL: usize = 3;
const HANDLE_CSV_TYPE_COL: usize = 4;
const HANDLE_CSV_SHARE_COL: usize = 5;
const HANDLE_CSV_NAME_COL: usize = 6;
const HANDLE_CSV_ACCESS_COL: usize = 7;
const HANDLE_OFFSET_FROM_PID: usize = 2;
const TYPE_OFFSET_FROM_PID: usize = 3;
const SHARE_OFFSET_FROM_PID: usize = 4;
const NAME_OFFSET_FROM_PID: usize = 5;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct InspectTarget {
    pub pid: u32,
    pub generation: u32,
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
    match probe_process(pid) {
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
        kill_tree: format!("pskill.exe -t -nobanner{eula} {pid}"),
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

        return Some(InspectSignatureData {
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
        });
    }

    None
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ParsedDlls {
    Ready {
        command_line: Option<String>,
        rows: Vec<ProcessDllRow>,
    },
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
            return ParsedDlls::AccessDenied(
                "Access denied reading loaded modules. Run SysHub as Administrator.".to_string(),
            );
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
        .find_map(|(i, line)| line.strip_prefix("Command line:").map(|rest| (i, rest)))?;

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
    AccessDenied(String),
    ParseError(String),
}

/// Resilient to commas inside file/registry handle `Name` (or `Process` name) because `handle -v`
/// emits unquoted CSV lines.
pub fn parse_handle_csv(output: &str, max_rows: usize) -> ParsedHandles {
    let cap = max_rows.clamp(1, MAX_HANDLE_ROWS);
    let clean = output.strip_prefix('\u{FEFF}').unwrap_or(output);

    let mut header_seen = false;
    let mut rows: Vec<ProcessHandleRow> = Vec::new();
    let mut type_counts: BTreeMap<String, usize> = BTreeMap::new();
    let mut total_count: usize = 0;

    for raw_line in clean.lines() {
        let line = raw_line.trim_end_matches('\r').trim();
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

        if let Some(row) = parse_handle_csv_row(line) {
            total_count += 1;
            *type_counts.entry(row.handle_type.clone()).or_insert(0) += 1;
            if rows.len() < cap {
                rows.push(row);
            }
        }
    }

    if !header_seen {
        let lower = clean.to_ascii_lowercase();
        if lower.contains("access is denied") || lower.contains("error opening process") {
            return ParsedHandles::AccessDenied(
                "Access denied enumerating handles. Run SysHub as Administrator.".to_string(),
            );
        }
        if lower.contains("no matching handles found") {
            return ParsedHandles::NoMatchingHandles;
        }
        return ParsedHandles::ParseError("handle.exe returned unparseable output.".to_string());
    }

    let truncated = total_count > rows.len();
    ParsedHandles::Ready {
        rows,
        total_count,
        truncated,
        type_counts,
    }
}

fn parse_handle_csv_row(line: &str) -> Option<ProcessHandleRow> {
    let cols: Vec<&str> = line.split(',').collect();
    if cols.len() == HANDLE_CSV_COL_COUNT && is_hex_token(cols[HANDLE_CSV_HANDLE_COL].trim()) {
        return Some(ProcessHandleRow {
            handle: cols[HANDLE_CSV_HANDLE_COL].trim().to_string(),
            handle_type: cols[HANDLE_CSV_TYPE_COL].trim().to_string(),
            share_flags: cols[HANDLE_CSV_SHARE_COL].trim().to_string(),
            name: cols[HANDLE_CSV_NAME_COL].trim().to_string(),
            access: cols[HANDLE_CSV_ACCESS_COL].trim().to_string(),
        });
    }

    if cols.len() > HANDLE_CSV_COL_COUNT {
        let n = cols.len();
        for pid_idx in 1..(n.saturating_sub(NAME_OFFSET_FROM_PID)) {
            let pid_tok = cols[pid_idx].trim();
            if !pid_tok.is_empty()
                && pid_tok.bytes().all(|b| b.is_ascii_digit())
                && is_hex_token(cols[pid_idx + HANDLE_OFFSET_FROM_PID].trim())
            {
                let handle = cols[pid_idx + HANDLE_OFFSET_FROM_PID].trim().to_string();
                let handle_type = cols[pid_idx + TYPE_OFFSET_FROM_PID].trim().to_string();
                let share_flags = cols[pid_idx + SHARE_OFFSET_FROM_PID].trim().to_string();
                let name = cols[(pid_idx + NAME_OFFSET_FROM_PID)..(n - 1)]
                    .join(",")
                    .trim()
                    .to_string();
                let access = cols[n - 1].trim().to_string();
                return Some(ProcessHandleRow {
                    handle,
                    handle_type,
                    share_flags,
                    name,
                    access,
                });
            }
        }
    }

    None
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

    let class = classify_process(target.pid, target.runner_pid, target.ui_pid);
    if matches!(class, ProcessClass::Invalid) {
        return Err(("invalid_pid", "Cannot inspect Idle process (PID 0).".to_string()));
    }

    let is_protected = class.is_protected();
    let image_path = class.image_path().map(str::to_string);
    let mut process_state = class.wire_state().to_string();
    let cli_commands =
        build_inspect_cli_commands(target.pid, image_path.as_deref(), tools.auto_accept_eula);

    if matches!(
        class,
        ProcessClass::Exited | ProcessClass::AccessDenied | ProcessClass::Protected { image_path: None }
    ) {
        return Ok(MonitorInspectReply {
            session_id,
            pid: target.pid,
            generation: target.generation,
            process_state,
            is_protected,
            image_path,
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
    }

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
            image_path.as_deref(),
        )?);
    }

    if facets.contains(&InspectFacet::Dlls) {
        if cancel.is_cancelled() {
            return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
        }
        let d = run_dlls_facet(cli_root, cancel, tools, target)?;
        if d.status == "exited" {
            process_state = "exited".to_string();
        }
        dlls = Some(d);
    }

    if facets.contains(&InspectFacet::Handles) {
        if cancel.is_cancelled() {
            return Err(("session_cancelled", "Inspection session was cancelled.".to_string()));
        }
        let h = run_handles_facet(cli_root, cancel, tools, target, max_handle_rows)?;
        if h.status == "exited" {
            process_state = "exited".to_string();
        }
        handles = Some(h);
    }

    let overview = if facets.contains(&InspectFacet::Overview) {
        Some(InspectOverviewData {
            image_path: image_path.clone(),
            command_line: dlls.as_ref().and_then(|d| d.command_line.clone()),
            is_protected,
        })
    } else {
        None
    };

    Ok(MonitorInspectReply {
        session_id,
        pid: target.pid,
        generation: target.generation,
        process_state,
        is_protected,
        image_path,
        overview,
        signature,
        dlls,
        handles,
        cli_commands,
    })
}

fn run_signature_facet(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    image_path: Option<&str>,
) -> Result<InspectSignatureData, (&'static str, String)> {
    let Some(img) = image_path.filter(|s| !s.is_empty() && !s.contains('\0')) else {
        return Ok(InspectSignatureData {
            status: "access_denied".to_string(),
            error_code: Some("access_denied".to_string()),
            error_message: Some(
                "Could not resolve executable path for signature verification.".to_string(),
            ),
            ..Default::default()
        });
    };
    if !Path::new(img).is_file() {
        return Ok(InspectSignatureData {
            status: "error".to_string(),
            error_code: Some("error".to_string()),
            error_message: Some(format!("Executable file not accessible on disk: {img}")),
            ..Default::default()
        });
    }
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

    let eula = if tools.auto_accept_eula {
        " -accepteula"
    } else {
        ""
    };
    let args = format!("-nobanner{eula} -q -c -utf8 {}", quote_windows_arg(img));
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
    if let Some(parsed) = parse_sigcheck_csv(&decoded) {
        return Ok(parsed);
    }

    if cap.exit_code != 0 {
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
        error_message: Some("sigcheck returned no parseable CSV row.".to_string()),
        ..Default::default()
    })
}

fn run_dlls_facet(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    target: InspectTarget,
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
    match parse_listdlls_output(&combined) {
        ParsedDlls::Ready { command_line, rows } => Ok(InspectDllsData {
            status: "ready".to_string(),
            error_code: None,
            error_message: None,
            command_line,
            total_count: rows.len(),
            rows,
        }),
        ParsedDlls::AccessDenied(msg) => Ok(InspectDllsData {
            status: "access_denied".to_string(),
            error_code: Some("access_denied".to_string()),
            error_message: Some(msg),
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
            status: "access_denied".to_string(),
            error_code: Some("access_denied".to_string()),
            error_message: Some(
                "Access denied reading loaded modules. Run SysHub as Administrator.".to_string(),
            ),
            ..Default::default()
        },
    }
}

fn run_handles_facet(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    target: InspectTarget,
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
    match parse_handle_csv(&combined, max_handle_rows) {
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
                        status: "access_denied".to_string(),
                        error_code: Some("access_denied".to_string()),
                        error_message: Some(
                            "Access denied enumerating handles. Run SysHub as Administrator."
                                .to_string(),
                        ),
                        ..Default::default()
                    })
                }
            }
        }
        ParsedHandles::AccessDenied(msg) => Ok(InspectHandlesData {
            status: "access_denied".to_string(),
            error_code: Some("access_denied".to_string()),
            error_message: Some(msg),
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

pub fn run_process_kill(
    cli_root: &OwnedHandle,
    cancel: &CancelSignal,
    tools: &InspectToolsConfig,
    pid: u32,
    tree: bool,
    runner_pid: u32,
    ui_pid: Option<u32>,
) -> Result<MonitorKillReply, (&'static str, String)> {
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

    match classify_process(pid, runner_pid, ui_pid) {
        ProcessClass::Invalid => {
            return Err(("invalid_pid", format!("Invalid PID {pid}.")));
        }
        ProcessClass::Protected { .. } => {
            return Err((
                "protected_pid",
                format!("Refusing to terminate protected process (PID {pid})."),
            ));
        }
        ProcessClass::Exited => {
            return Err((
                "process_exited",
                format!("Process {pid} has already exited."),
            ));
        }
        ProcessClass::AccessDenied => {
            return Err((
                "access_denied",
                format!(
                    "Access denied opening process {pid}. Run SysHub as Administrator to terminate it."
                ),
            ));
        }
        ProcessClass::Alive { .. } => {}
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
    let tree_flag = if tree { "-t " } else { "" };
    let args = format!("{tree_flag}-nobanner{eula} {pid}");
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
        let message = if tree {
            format!("Terminated process tree for PID {pid}.")
        } else {
            format!("Terminated process PID {pid}.")
        };
        return Ok(MonitorKillReply {
            pid,
            tree,
            exit_code: 0,
            cli_command,
            message,
        });
    }

    let combined = format!(
        "{}\n{}",
        decode_bytes(&cap.stdout),
        decode_bytes(&cap.stderr)
    );
    let lower = combined.to_ascii_lowercase();
    if lower.contains("access is denied") {
        return Err((
            "access_denied",
            format!("Access denied terminating PID {pid}. Run SysHub as Administrator."),
        ));
    }
    if lower.contains("does not exist")
        || lower.contains("not found")
        || matches!(classify_process(pid, runner_pid, ui_pid), ProcessClass::Exited)
    {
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
