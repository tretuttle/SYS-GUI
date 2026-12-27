use std::collections::HashMap;
use std::fmt::Write;

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, PartialEq)]
pub struct PsListStat {
    pub pid: u32,
    pub name: String,
    pub priority: i32,
    pub threads: u32,
    pub handles: u32,
    pub private_kb: u64,
    pub cpu_seconds: f64,
    pub cpu_time: String,
    pub elapsed_seconds: f64,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PsListTreeRow {
    pub pid: u32,
    pub parent_pid: Option<u32>,
    pub depth: u32,
    pub name: String,
    pub priority: i32,
    pub threads: u32,
    pub handles: u32,
    pub virtual_kb: u64,
    pub working_set_kb: u64,
    pub private_kb: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EndpointRow {
    pub key: String,
    pub protocol: String,
    pub process_name: String,
    pub pid: u32,
    pub state: String,
    pub local_address: String,
    pub remote_address: String,
    pub count: u32,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ParsedEndpoints {
    pub total_raw_rows: usize,
    pub ipv4_raw_rows: usize,
    pub ipv6_raw_rows: usize,
    pub rows: Vec<EndpointRow>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HardwareInfo {
    pub physical_memory_mb: Option<u64>,
    pub physical_memory_gb: Option<f64>,
    pub logical_cores: Option<u32>,
    pub processor_model: String,
}

impl HardwareInfo {
    pub fn has_any_field(&self) -> bool {
        self.physical_memory_mb.is_some()
            || self.logical_cores.is_some()
            || !self.processor_model.is_empty()
    }
}

/// Strictly parse Sysinternals `HHH:MM:SS.fff` or `H:MM:SS` duration without accepting
/// locale thousands separators, commas, spaces, or sign prefixes.
pub fn parse_sysinternals_duration_secs(text: &str) -> Option<f64> {
    let mut parts = text.split(':');
    let h_str = parts.next()?;
    let m_str = parts.next()?;
    let s_part = parts.next()?;
    if parts.next().is_some() {
        return None;
    }

    if h_str.is_empty() || m_str.is_empty() || s_part.is_empty() {
        return None;
    }
    if !h_str.bytes().all(|b| b.is_ascii_digit()) || !m_str.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }

    let hours: u64 = h_str.parse().ok()?;
    let minutes: u64 = m_str.parse().ok()?;
    if minutes >= 60 {
        return None;
    }

    let (sec_str, frac_secs) = match s_part.split_once('.') {
        Some((sec, frac)) => {
            if sec.is_empty()
                || frac.is_empty()
                || frac.len() > 9
                || !sec.bytes().all(|b| b.is_ascii_digit())
                || !frac.bytes().all(|b| b.is_ascii_digit())
            {
                return None;
            }
            let frac_val: u64 = frac.parse().ok()?;
            let scale = 10f64.powi(frac.len() as i32);
            (sec, frac_val as f64 / scale)
        }
        None => {
            if !s_part.bytes().all(|b| b.is_ascii_digit()) {
                return None;
            }
            (s_part, 0.0)
        }
    };

    let seconds: u64 = sec_str.parse().ok()?;
    if seconds >= 60 {
        return None;
    }

    Some((hours as f64) * 3600.0 + (minutes as f64) * 60.0 + (seconds as f64) + frac_secs)
}

fn parse_strict_u64(tok: &str) -> Option<u64> {
    if tok.is_empty() || !tok.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    tok.parse::<u64>().ok()
}

fn parse_strict_u32(tok: &str) -> Option<u32> {
    if tok.is_empty() || !tok.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    tok.parse::<u32>().ok()
}

fn parse_strict_i32(tok: &str) -> Option<i32> {
    let digits = tok.strip_prefix('-').unwrap_or(tok);
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    tok.parse::<i32>().ok()
}

fn rows_after_header<'a>(output: &'a str, column: &str) -> impl Iterator<Item = &'a str> {
    output
        .lines()
        .skip_while(move |line| {
            let header = line.trim_start();
            !(header.starts_with("Name") && header.contains(column))
        })
        .skip(1)
}

fn split_last_token(s: &str) -> Option<(&str, &str)> {
    let trimmed = s.trim_end();
    if trimmed.is_empty() {
        return None;
    }
    let start = trimmed
        .char_indices()
        .rev()
        .find(|(_, ch)| ch.is_whitespace())
        .map_or(0, |(idx, ch)| idx + ch.len_utf8());
    Some((&trimmed[..start], &trimmed[start..]))
}

/// Parse `pslist -nobanner`:
/// `[Name...] [Pid] [Pri] [Thd] [Hnd] [Priv] [CPU Time] [Elapsed Time]`
pub fn parse_pslist_stats(output: &str) -> HashMap<u32, PsListStat> {
    let mut map = HashMap::with_capacity(320);
    for stat in rows_after_header(output, "CPU Time").filter_map(parse_stat_row) {
        map.insert(stat.pid, stat);
    }
    map
}

fn parse_stat_row(line: &str) -> Option<PsListStat> {
    let (rest, elapsed_tok) = split_last_token(line)?;
    let elapsed_seconds = parse_sysinternals_duration_secs(elapsed_tok)?;
    let (rest, cpu_time) = split_last_token(rest)?;
    let cpu_seconds = parse_sysinternals_duration_secs(cpu_time)?;
    let (rest, priv_tok) = split_last_token(rest)?;
    let private_kb = parse_strict_u64(priv_tok)?;
    let (rest, hnd_tok) = split_last_token(rest)?;
    let handles = parse_strict_u32(hnd_tok)?;
    let (rest, thd_tok) = split_last_token(rest)?;
    let threads = parse_strict_u32(thd_tok)?;
    let (rest, pri_tok) = split_last_token(rest)?;
    let priority = parse_strict_i32(pri_tok)?;
    let (rest, pid_tok) = split_last_token(rest)?;
    let pid = parse_strict_u32(pid_tok)?;
    let name = rest.trim();
    if name.is_empty() {
        return None;
    }
    Some(PsListStat {
        pid,
        name: name.to_owned(),
        priority,
        threads,
        handles,
        private_kb,
        cpu_seconds,
        cpu_time: cpu_time.to_string(),
        elapsed_seconds,
    })
}

/// Parse `pslist -t -nobanner` preserving exact tree traversal order, integer depth, and parent PIDs:
/// `[indent][Name...] [Pid] [Pri] [Thd] [Hnd] [VM] [WS] [Priv]`
pub fn parse_pslist_tree(output: &str) -> Vec<PsListTreeRow> {
    let mut rows = Vec::with_capacity(320);
    let mut parent_stack: Vec<(u32, u32)> = Vec::with_capacity(16);

    for mut row in rows_after_header(output, "Priv").filter_map(parse_tree_row) {
        while parent_stack
            .last()
            .is_some_and(|&(depth, _)| depth >= row.depth)
        {
            parent_stack.pop();
        }
        row.parent_pid = parent_stack.last().map(|&(_, pid)| pid);
        parent_stack.push((row.depth, row.pid));
        rows.push(row);
    }

    rows
}

fn parse_tree_row(line: &str) -> Option<PsListTreeRow> {
    let indent = line.bytes().take_while(|&b| b == b' ').count();
    let (rest, priv_tok) = split_last_token(line)?;
    let private_kb = parse_strict_u64(priv_tok)?;
    let (rest, ws_tok) = split_last_token(rest)?;
    let working_set_kb = parse_strict_u64(ws_tok)?;
    let (rest, vm_tok) = split_last_token(rest)?;
    let virtual_kb = parse_strict_u64(vm_tok)?;
    let (rest, hnd_tok) = split_last_token(rest)?;
    let handles = parse_strict_u32(hnd_tok)?;
    let (rest, thd_tok) = split_last_token(rest)?;
    let threads = parse_strict_u32(thd_tok)?;
    let (rest, pri_tok) = split_last_token(rest)?;
    let priority = parse_strict_i32(pri_tok)?;
    let (rest, pid_tok) = split_last_token(rest)?;
    let pid = parse_strict_u32(pid_tok)?;
    let name = rest.trim();
    if name.is_empty() {
        return None;
    }
    Some(PsListTreeRow {
        pid,
        parent_pid: None,
        depth: (indent / 2) as u32,
        name: name.to_owned(),
        priority,
        threads,
        handles,
        virtual_kb,
        working_set_kb,
        private_kb,
    })
}

/// Parse `tcpvcon -a -n -c -nobanner` CSV rows:
/// `Protocol,ProcessName,PID,State,LocalAddress,RemoteAddress`
///
/// - Parses the first column (`Protocol`) from the left and the LAST FOUR columns
///   (`PID, State, LocalAddress, RemoteAddress`) from the right so commas inside process
///   names never shift columns.
pub fn parse_tcpvcon_csv(output: &str) -> ParsedEndpoints {
    let mut rows: Vec<EndpointRow> = Vec::with_capacity(200);
    let mut index_by_key: HashMap<String, usize> = HashMap::with_capacity(200);
    let mut key = String::new();
    let mut total_raw_rows = 0usize;
    let mut ipv4_raw_rows = 0usize;
    let mut ipv6_raw_rows = 0usize;

    for raw_line in output.lines() {
        let line = raw_line.trim();
        if line.is_empty() {
            continue;
        }

        let Some((proto_raw, after_proto)) = line.split_once(',') else {
            continue;
        };
        let Some(protocol) = ["TCP", "UDP", "TCPV6", "UDPV6"]
            .into_iter()
            .find(|name| name.eq_ignore_ascii_case(proto_raw.trim()))
        else {
            continue;
        };

        let mut rparts = after_proto.rsplitn(5, ',');
        let Some(remote_raw) = rparts.next() else {
            continue;
        };
        let Some(local_raw) = rparts.next() else {
            continue;
        };
        let Some(state_raw) = rparts.next() else {
            continue;
        };
        let Some(pid_raw) = rparts.next() else {
            continue;
        };
        let Some(proc_raw) = rparts.next() else {
            continue;
        };

        let Some(pid) = parse_strict_u32(pid_raw.trim()) else {
            continue;
        };

        let proc_trimmed = proc_raw.trim();
        let process_name = proc_trimmed
            .strip_prefix('"')
            .and_then(|s| s.strip_suffix('"'))
            .unwrap_or(proc_trimmed);
        if process_name.is_empty() {
            continue;
        }

        let state_trimmed = state_raw.trim();
        let state = if state_trimmed == "*" || state_trimmed.is_empty() {
            if protocol.starts_with("UDP") {
                "UDP"
            } else {
                "—"
            }
        } else {
            state_trimmed
        };

        let local_address = local_raw.trim();
        let remote_address = remote_raw.trim();
        if local_address.is_empty() || remote_address.is_empty() {
            continue;
        }

        total_raw_rows += 1;
        if protocol.ends_with("V6") {
            ipv6_raw_rows += 1;
        } else {
            ipv4_raw_rows += 1;
        }

        key.clear();
        let _ = write!(
            key,
            "{protocol}|{process_name}|{pid}|{state}|{local_address}|{remote_address}"
        );
        let name_start = protocol.len() + 1;
        key[name_start..name_start + process_name.len()].make_ascii_lowercase();

        if let Some(&idx) = index_by_key.get(&key) {
            rows[idx].count = rows[idx].count.saturating_add(1);
        } else {
            let idx = rows.len();
            index_by_key.insert(key.clone(), idx);
            rows.push(EndpointRow {
                key: key.clone(),
                protocol: protocol.to_string(),
                process_name: process_name.to_string(),
                pid,
                state: state.to_string(),
                local_address: local_address.to_string(),
                remote_address: remote_address.to_string(),
                count: 1,
            });
        }
    }

    ParsedEndpoints {
        total_raw_rows,
        ipv4_raw_rows,
        ipv6_raw_rows,
        rows,
    }
}

pub fn parse_psinfo(output: &str) -> HardwareInfo {
    let mut info = HardwareInfo::default();
    for raw_line in output.lines() {
        let line = raw_line.trim();
        if let Some(rest) = strip_prefix_ignore_ascii_case(line, "Physical memory:") {
            let mut parts = rest.split_whitespace();
            if let Some(num_tok) = parts.next() {
                let cleaned = num_tok.replace(',', "");
                let unit = parts.next().unwrap_or("MB").to_ascii_uppercase();
                let mb_opt: Option<u64> = match unit.as_str() {
                    "MB" => parse_strict_u64(&cleaned).filter(|&v| v > 0),
                    "KB" => parse_strict_u64(&cleaned)
                        .filter(|&v| v > 0)
                        .map(|kb| (kb as f64 / 1024.0).round() as u64)
                        .filter(|&v| v > 0),
                    "GB" => cleaned
                        .parse::<f64>()
                        .ok()
                        .filter(|v| v.is_finite() && *v > 0.0)
                        .map(|gb| (gb * 1024.0).round() as u64)
                        .filter(|&v| v > 0),
                    "TB" => cleaned
                        .parse::<f64>()
                        .ok()
                        .filter(|v| v.is_finite() && *v > 0.0)
                        .map(|tb| (tb * 1024.0 * 1024.0).round() as u64)
                        .filter(|&v| v > 0),
                    _ => None,
                };
                if let Some(mb) = mb_opt {
                    info.physical_memory_mb = Some(mb);
                    info.physical_memory_gb = Some((mb as f64 / 1024.0 * 10.0).round() / 10.0);
                }
            }
        } else if let Some(rest) = strip_prefix_ignore_ascii_case(line, "Processors:") {
            if let Some(num_tok) = rest.split_whitespace().next()
                && let Some(cores) = parse_strict_u32(num_tok)
                && cores > 0
            {
                info.logical_cores = Some(cores);
            }
        } else if let Some(rest) = strip_prefix_ignore_ascii_case(line, "Processor type:") {
            let model = rest.trim();
            if !model.is_empty() {
                info.processor_model = model.to_string();
            }
        }
    }
    info
}

fn strip_prefix_ignore_ascii_case<'a>(s: &'a str, prefix: &str) -> Option<&'a str> {
    if s.len() < prefix.len() {
        return None;
    }
    let head = s.get(..prefix.len())?;
    if head.eq_ignore_ascii_case(prefix) {
        Some(&s[prefix.len()..])
    } else {
        None
    }
}
