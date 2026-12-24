use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Condvar, Mutex, mpsc};
use std::time::{Duration, Instant};

use crate::decode::decode_bytes;
use crate::parse::{
    HardwareInfo, PsListStat, PsListTreeRow, parse_psinfo, parse_pslist_stats, parse_pslist_tree,
    parse_tcpvcon_csv,
};
use crate::protocol::{
    MemoryBarEntry, MonitorEndpointsEvent, MonitorMode, MonitorProcessesEvent, MonitorStatusEvent,
    MonitorStatusSection, MonitorStatusState, ProcessMonitorRow,
};
use crate::supervise::{CancelSignal, run_capture_with_root};
use crate::win32::{OwnedHandle, local_timestamp_hms, read_hkcu_dword};

const NORMAL_INTERVAL: Duration = Duration::from_secs(2);
const BACKOFF_INTERVAL: Duration = Duration::from_secs(5);
const SLOW_SAMPLE_THRESHOLD_MS: u64 = 1000;
const QUICK_FOLLOWUP_DELAY: Duration = Duration::from_millis(400);
const PSLIST_TIMEOUT: Duration = Duration::from_secs(5);
const TCPVCON_TIMEOUT: Duration = Duration::from_secs(10);
const PSINFO_TIMEOUT: Duration = Duration::from_secs(10);
const SYSTEM_IDLE_PID: u32 = 0;
const SYSTEM_PID: u32 = 4;
const MIN_SAMPLE_DELTA_SECS: f64 = 0.15;
const MAX_SAMPLE_DELTA_SECS: f64 = 30.0;

#[derive(Debug, Clone, Default)]
pub struct MonitorToolConfig {
    pub pslist_exe: Option<PathBuf>,
    pub tcpvcon_exe: Option<PathBuf>,
    pub psinfo_exe: Option<PathBuf>,
    pub auto_accept_eula: bool,
}

#[derive(Debug, Clone)]
pub enum MonitorEvent {
    Hardware(HardwareInfo),
    Processes(MonitorProcessesEvent),
    Endpoints(MonitorEndpointsEvent),
    Status(MonitorStatusEvent),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MonitorPollState {
    Stopped,
    Active(MonitorMode),
    Paused(MonitorMode),
    PausedRefresh(MonitorMode),
    ShuttingDown,
}

impl MonitorPollState {
    pub fn mode(self) -> MonitorMode {
        match self {
            Self::Stopped | Self::ShuttingDown => MonitorMode::None,
            Self::Active(m) | Self::Paused(m) | Self::PausedRefresh(m) => m,
        }
    }
}

struct MonitorControl {
    config: MonitorToolConfig,
    config_version: u64,
    state: MonitorPollState,
    refresh_seq: u64,
    active_cancel: Option<CancelSignal>,
}

pub struct MonitorEngine {
    shared: Arc<(Mutex<MonitorControl>, Condvar)>,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl MonitorEngine {
    pub fn start(
        cli_root: Arc<OwnedHandle>,
        initial_config: MonitorToolConfig,
        events_tx: mpsc::Sender<MonitorEvent>,
    ) -> Result<Self, String> {
        let shared = Arc::new((
            Mutex::new(MonitorControl {
                config: initial_config,
                config_version: 1,
                state: MonitorPollState::Stopped,
                refresh_seq: 0,
                active_cancel: None,
            }),
            Condvar::new(),
        ));

        let shared_t = Arc::clone(&shared);
        let handle = std::thread::Builder::new()
            .name("syshub-monitor".to_string())
            .spawn(move || {
                monitor_thread_main(cli_root, shared_t, events_tx);
            })
            .map_err(|e| format!("Failed to spawn monitor thread: {e}"))?;

        Ok(Self {
            shared,
            thread: Some(handle),
        })
    }

    pub fn update_config(&self, config: MonitorToolConfig) {
        let (lock, cv) = &*self.shared;
        if let Ok(mut st) = lock.lock() {
            st.config = config;
            st.config_version = st.config_version.wrapping_add(1);
            cv.notify_all();
        }
    }

    pub fn set_mode(&self, mode: MonitorMode, paused: bool) {
        let (lock, cv) = &*self.shared;
        if let Ok(mut st) = lock.lock() {
            if st.state == MonitorPollState::ShuttingDown {
                return;
            }
            let next = match (mode, paused) {
                (MonitorMode::None, _) => MonitorPollState::Stopped,
                (m, false) => MonitorPollState::Active(m),
                (m, true) => MonitorPollState::Paused(m),
            };
            let stopping = next == MonitorPollState::Stopped
                || matches!(next, MonitorPollState::Paused(_))
                || st.state.mode() != mode;
            st.state = next;
            if stopping && let Some(cancel) = st.active_cancel.as_ref() {
                cancel.cancel();
            }
            cv.notify_all();
        }
    }

    pub fn refresh_now(&self) {
        let (lock, cv) = &*self.shared;
        if let Ok(mut st) = lock.lock() {
            if let MonitorPollState::Paused(m) = st.state {
                st.state = MonitorPollState::PausedRefresh(m);
            }
            st.refresh_seq = st.refresh_seq.wrapping_add(1);
            cv.notify_all();
        }
    }

    pub fn stop(&self) {
        self.set_mode(MonitorMode::None, false);
    }

    pub fn shutdown(&mut self) {
        {
            let (lock, cv) = &*self.shared;
            if let Ok(mut st) = lock.lock() {
                st.state = MonitorPollState::ShuttingDown;
                if let Some(cancel) = st.active_cancel.as_ref() {
                    cancel.cancel();
                }
                cv.notify_all();
            }
        }
        if let Some(h) = self.thread.take() {
            let _ = h.join();
        }
    }
}

impl Drop for MonitorEngine {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[derive(Debug, Clone)]
struct PidBaseline {
    generation: u32,
    name: String,
    cpu_seconds: f64,
    elapsed_seconds: f64,
}

#[derive(Debug, Clone, Copy)]
struct CachedTreeMeta {
    parent_pid: Option<u32>,
    depth: u32,
    working_set_kb: u64,
}

#[derive(Debug, Default)]
pub struct ProcessMetricsState {
    baselines: HashMap<u32, PidBaseline>,
    prev_pid4_elapsed: Option<f64>,
    cached_tree_order: Vec<(u32, u32)>,
    cached_tree_meta: HashMap<(u32, u32), CachedTreeMeta>,
    tick_counter: u64,
    pub logical_cores: u32,
    pub physical_memory_gb: Option<f64>,
}

impl ProcessMetricsState {
    pub fn new(logical_cores: u32) -> Self {
        Self {
            baselines: HashMap::with_capacity(384),
            prev_pid4_elapsed: None,
            cached_tree_order: Vec::new(),
            cached_tree_meta: HashMap::with_capacity(384),
            tick_counter: 0,
            logical_cores: logical_cores.max(1),
            physical_memory_gb: None,
        }
    }

    pub fn should_query_tree(&self) -> bool {
        self.tick_counter.is_multiple_of(3) || self.cached_tree_order.is_empty()
    }

    pub fn is_first_sample(&self) -> bool {
        self.tick_counter == 0
    }

    pub fn reset_baselines(&mut self) {
        self.baselines.clear();
        self.prev_pid4_elapsed = None;
        self.cached_tree_order.clear();
        self.cached_tree_meta.clear();
        self.tick_counter = 0;
    }

    pub fn ingest(
        &mut self,
        stats: &HashMap<u32, PsListStat>,
        fresh_tree: Option<Vec<PsListTreeRow>>,
        timestamp: String,
        sample_duration_ms: u64,
        interval_ms: u64,
    ) -> MonitorProcessesEvent {
        let tree_refreshed = fresh_tree.is_some();
        self.tick_counter = self.tick_counter.wrapping_add(1);

        let core_wall_s = self.compute_core_wall_delta(stats);
        let system_cpu_percent = self.compute_system_cpu_percent(core_wall_s, stats);
        let computed = self.compute_pid_generations_and_cpu(stats, core_wall_s);
        self.sync_cached_tree(fresh_tree, &computed);

        let (rows, total_priv_kb) = self.build_process_rows(stats, &computed);
        self.update_baselines(&rows);

        let total_private_gb = ((total_priv_kb as f64 / (1024.0 * 1024.0)) * 10.0).round() / 10.0;
        let private_memory_percent = self.physical_memory_gb.and_then(|phys| {
            if phys > 0.0 {
                let pct = ((total_private_gb / phys) * 100.0).clamp(0.0, 100.0);
                Some((pct * 10.0).round() / 10.0)
            } else {
                None
            }
        });
        let top_private_consumers = build_top_private_consumers(&rows);

        MonitorProcessesEvent {
            timestamp,
            system_cpu_percent,
            total_private_gb,
            private_memory_percent,
            physical_memory_gb: self.physical_memory_gb,
            sample_duration_ms,
            interval_ms,
            tree_refreshed,
            top_private_consumers,
            rows,
        }
    }

    fn compute_core_wall_delta(&mut self, stats: &HashMap<u32, PsListStat>) -> Option<f64> {
        let cur_system_elapsed = stats.get(&SYSTEM_PID).map(|s| s.elapsed_seconds);
        let delta_s = match (cur_system_elapsed, self.prev_pid4_elapsed) {
            (Some(cur), Some(prev)) => {
                let d = cur - prev;
                (MIN_SAMPLE_DELTA_SECS..=MAX_SAMPLE_DELTA_SECS)
                    .contains(&d)
                    .then_some(d)
            }
            _ => None,
        };
        if let Some(cur) = cur_system_elapsed {
            self.prev_pid4_elapsed = Some(cur);
        }
        delta_s.map(|d| d * (self.logical_cores.max(1) as f64))
    }

    fn compute_system_cpu_percent(
        &self,
        core_wall_s: Option<f64>,
        stats: &HashMap<u32, PsListStat>,
    ) -> Option<f64> {
        match (
            core_wall_s,
            stats.get(&SYSTEM_IDLE_PID),
            self.baselines.get(&SYSTEM_IDLE_PID),
        ) {
            (Some(cw), Some(idle_cur), Some(idle_prev))
                if cw > 0.0 && idle_cur.cpu_seconds >= idle_prev.cpu_seconds =>
            {
                let d_idle = idle_cur.cpu_seconds - idle_prev.cpu_seconds;
                let busy = (1.0 - (d_idle / cw)).clamp(0.0, 1.0);
                Some((busy * 1000.0).round() / 10.0)
            }
            _ => None,
        }
    }

    fn compute_pid_generations_and_cpu(
        &self,
        stats: &HashMap<u32, PsListStat>,
        core_wall_s: Option<f64>,
    ) -> HashMap<u32, (u32, Option<f64>)> {
        let mut computed = HashMap::with_capacity(stats.len());
        for (&pid, stat) in stats {
            let (generation, cpu_pct) = match self.baselines.get(&pid) {
                Some(prev) => {
                    let reused = !prev.name.eq_ignore_ascii_case(&stat.name)
                        || stat.elapsed_seconds + 0.5 < prev.elapsed_seconds
                        || stat.cpu_seconds + 0.01 < prev.cpu_seconds;
                    if reused {
                        (prev.generation.wrapping_add(1), None)
                    } else {
                        let pct = match core_wall_s {
                            Some(cw) if cw > 0.0 && pid != SYSTEM_IDLE_PID => {
                                let d_cpu = (stat.cpu_seconds - prev.cpu_seconds).max(0.0);
                                let rounded =
                                    (((d_cpu / cw) * 100.0).clamp(0.0, 100.0) * 10.0).round()
                                        / 10.0;
                                Some(rounded)
                            }
                            _ => None,
                        };
                        (prev.generation, pct)
                    }
                }
                None => (1, None),
            };
            computed.insert(pid, (generation, cpu_pct));
        }
        computed
    }

    fn sync_cached_tree(
        &mut self,
        fresh_tree: Option<Vec<PsListTreeRow>>,
        computed: &HashMap<u32, (u32, Option<f64>)>,
    ) {
        if let Some(tree) = fresh_tree {
            self.cached_tree_order.clear();
            self.cached_tree_meta.clear();
            for tr in tree {
                if let Some(&(generation, _)) = computed.get(&tr.pid) {
                    let key = (tr.pid, generation);
                    if !self.cached_tree_meta.contains_key(&key) {
                        self.cached_tree_order.push(key);
                        self.cached_tree_meta.insert(
                            key,
                            CachedTreeMeta {
                                parent_pid: tr.parent_pid,
                                depth: tr.depth,
                                working_set_kb: tr.working_set_kb,
                            },
                        );
                    }
                }
            }
        } else {
            self.cached_tree_order.retain(|&(pid, generation)| {
                computed
                    .get(&pid)
                    .is_some_and(|&(cur_gen, _)| cur_gen == generation)
            });
            self.cached_tree_meta.retain(|&(pid, generation), _| {
                computed
                    .get(&pid)
                    .is_some_and(|&(cur_gen, _)| cur_gen == generation)
            });
        }
    }

    fn build_process_rows(
        &self,
        stats: &HashMap<u32, PsListStat>,
        computed: &HashMap<u32, (u32, Option<f64>)>,
    ) -> (Vec<ProcessMonitorRow>, u64) {
        let live_pids: HashSet<u32> = stats.keys().copied().collect();
        let mut emitted: HashSet<u32> = HashSet::with_capacity(live_pids.len());
        let mut rows: Vec<ProcessMonitorRow> = Vec::with_capacity(live_pids.len());
        let mut total_priv_kb: u64 = 0;

        let mut push_row = |pid: u32,
                            generation: u32,
                            cpu_percent: Option<f64>,
                            meta: Option<CachedTreeMeta>,
                            stat: &PsListStat| {
            let (parent_pid, depth, working_set_kb) = match meta {
                Some(m) => (
                    m.parent_pid
                        .filter(|&pp| pp != pid && live_pids.contains(&pp)),
                    m.depth,
                    Some(m.working_set_kb),
                ),
                None => (None, 0, None),
            };

            if pid != SYSTEM_IDLE_PID {
                total_priv_kb = total_priv_kb.saturating_add(stat.private_kb);
            }

            rows.push(ProcessMonitorRow {
                pid,
                generation,
                parent_pid,
                depth,
                name: stat.name.clone(),
                priority: stat.priority,
                threads: stat.threads,
                handles: stat.handles,
                private_kb: stat.private_kb,
                working_set_kb,
                cpu_percent,
                cpu_seconds: stat.cpu_seconds,
                cpu_time: stat.cpu_time.clone(),
                elapsed_seconds: stat.elapsed_seconds,
            });
        };

        for &(pid, generation) in &self.cached_tree_order {
            if let (Some(stat), Some(&(cur_gen, cpu_pct))) = (stats.get(&pid), computed.get(&pid))
                && cur_gen == generation
                && emitted.insert(pid)
            {
                let meta = self.cached_tree_meta.get(&(pid, generation)).copied();
                push_row(pid, generation, cpu_pct, meta, stat);
            }
        }

        let mut extras: Vec<u32> = live_pids
            .iter()
            .copied()
            .filter(|pid| !emitted.contains(pid))
            .collect();
        extras.sort_unstable();
        for pid in extras {
            if let (Some(stat), Some(&(generation, cpu_pct))) =
                (stats.get(&pid), computed.get(&pid))
            {
                emitted.insert(pid);
                push_row(pid, generation, cpu_pct, None, stat);
            }
        }

        (rows, total_priv_kb)
    }

    fn update_baselines(&mut self, rows: &[ProcessMonitorRow]) {
        let mut next_baselines: HashMap<u32, PidBaseline> = HashMap::with_capacity(rows.len());
        for row in rows {
            next_baselines.insert(
                row.pid,
                PidBaseline {
                    generation: row.generation,
                    name: row.name.clone(),
                    cpu_seconds: row.cpu_seconds,
                    elapsed_seconds: row.elapsed_seconds,
                },
            );
        }
        self.baselines = next_baselines;
    }
}

fn build_top_private_consumers(rows: &[ProcessMonitorRow]) -> Vec<MemoryBarEntry> {
    let mut by_name: HashMap<String, (String, u64)> = HashMap::new();
    for row in rows {
        if row.pid <= SYSTEM_PID {
            continue;
        }
        let key = row.name.to_ascii_lowercase();
        let entry = by_name
            .entry(key)
            .or_insert_with(|| (row.name.clone(), 0u64));
        entry.1 = entry.1.saturating_add(row.private_kb);
    }
    let mut top_vec: Vec<(String, f64)> = by_name
        .into_values()
        .map(|(name, kb)| (name, (kb as f64 / 1024.0).round()))
        .filter(|(_, mb)| *mb > 0.0)
        .collect();
    top_vec.sort_by(|a, b| b.1.total_cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
    top_vec.truncate(5);
    top_vec
        .into_iter()
        .map(|(name, value_mb)| MemoryBarEntry {
            label: shorten_process_label(&name),
            value_mb,
        })
        .collect()
}

fn shorten_process_label(name: &str) -> String {
    let clean = match name.find(" (") {
        Some(idx) if idx > 2 => &name[..idx],
        _ => name,
    };
    let chars: Vec<char> = clean.chars().collect();
    if chars.len() > 10 {
        let prefix: String = chars[..9].iter().collect();
        format!("{}…", prefix.trim_end())
    } else {
        clean.to_string()
    }
}

pub fn check_eula_accepted(reg_tool_name: &str, auto_accept_eula: bool) -> bool {
    if auto_accept_eula {
        return true;
    }
    let subkey = format!("Software\\Sysinternals\\{reg_tool_name}");
    read_hkcu_dword(&subkey, "EulaAccepted") == Some(1)
}

pub fn eula_registry_aliases(tool_id: &str) -> &'static [&'static str] {
    match tool_id.to_ascii_lowercase().as_str() {
        "tcpvcon" => &["TCPView", "Tcpvcon"],
        "autorunsc" => &["Autoruns", "Autorunsc"],
        "sysmon" => &["System Monitor", "Sysmon"],
        "procexp" => &["Process Explorer", "procexp"],
        "procmon" => &["Process Monitor", "Procmon"],
        "dbgview" => &["DbgView", "DebugView"],
        "ru" => &["Regsize", "RU", "RegUsage", "Registry Usage"],
        "du" => &["DU", "Disk Usage"],
        "pendmoves" => &["PendMove", "PendMoves", "MoveFile"],
        "movefile" => &["MoveFile", "PendMove", "PendMoves"],
        "loadordc" => &["LoadOrder", "LoadOrdC"],
        "loadord" => &["LoadOrder", "LoadOrd"],
        "notmyfaultc" => &["NotMyFault", "NotMyFaultc"],
        "clockres" => &["ClockRes"],
        "handle" => &["Handle"],
        "listdlls" => &["ListDLLs", "Listdlls"],
        "sigcheck" => &["sigcheck", "Sigcheck"],
        "pskill" => &["PsKill", "pskill"],
        _ => &[],
    }
}

pub fn is_tool_eula_accepted(tool_id: &str, display_name: &str) -> bool {
    let aliases = eula_registry_aliases(tool_id);

    for key in aliases
        .iter()
        .copied()
        .chain([tool_id, display_name])
    {
        if !key.is_empty() && check_eula_accepted(key, false) {
            return true;
        }
    }
    false
}

fn mode_to_status_section(mode: MonitorMode) -> Option<MonitorStatusSection> {
    match mode {
        MonitorMode::Processes => Some(MonitorStatusSection::Processes),
        MonitorMode::Connections => Some(MonitorStatusSection::Connections),
        MonitorMode::None => None,
    }
}

fn emit_status(
    events_tx: &mpsc::Sender<MonitorEvent>,
    section: Option<MonitorMode>,
    state: MonitorStatusState,
    tool: Option<&str>,
    message: impl Into<String>,
) {
    let _ = events_tx.send(MonitorEvent::Status(MonitorStatusEvent {
        state,
        section: section.and_then(mode_to_status_section),
        tool: tool.map(str::to_string),
        message: message.into(),
    }));
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct SampleOutcome {
    duration_ms: u64,
    succeeded: bool,
    tick_clean: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PausedBannerState {
    NotEmitted,
    Emitted(MonitorMode),
    PreservingError(MonitorMode),
}

impl PausedBannerState {
    fn suppresses_paused_emit_for(self, mode: MonitorMode) -> bool {
        matches!(self, Self::Emitted(m) | Self::PreservingError(m) if m == mode)
    }
}

struct PollWork {
    config: MonitorToolConfig,
    config_version: u64,
    mode: MonitorMode,
    cancel: CancelSignal,
    was_paused_refresh: bool,
}

struct PsInfoRetryState {
    loaded_for_config: Option<u64>,
    fail_count: u32,
    next_retry: Option<Instant>,
    last_seen_config_ver: u64,
}

impl PsInfoRetryState {
    fn new() -> Self {
        Self {
            loaded_for_config: None,
            fail_count: 0,
            next_retry: None,
            last_seen_config_ver: 0,
        }
    }

    fn reset_if_config_changed(&mut self, cfg_ver: u64, metrics: &mut ProcessMetricsState) {
        if self.last_seen_config_ver != cfg_ver {
            self.last_seen_config_ver = cfg_ver;
            self.loaded_for_config = None;
            self.fail_count = 0;
            self.next_retry = None;
            metrics.physical_memory_gb = None;
        }
    }

    fn maybe_refresh(
        &mut self,
        cli_root: &OwnedHandle,
        cfg: &MonitorToolConfig,
        cfg_ver: u64,
        cancel: &CancelSignal,
        metrics: &mut ProcessMetricsState,
        events_tx: &mpsc::Sender<MonitorEvent>,
    ) -> Result<bool, ()> {
        let due = self.next_retry.is_none_or(|due| Instant::now() >= due);
        if self.loaded_for_config == Some(cfg_ver) || !due {
            return Ok(false);
        }

        let outcome = load_psinfo_hardware(cli_root, cfg, cancel, metrics, events_tx);
        if cancel.is_cancelled() {
            return Err(());
        }
        match outcome {
            PsInfoOutcome::Loaded => {
                self.loaded_for_config = Some(cfg_ver);
                self.fail_count = 0;
                self.next_retry = None;
                Ok(false)
            }
            PsInfoOutcome::Failed => {
                self.schedule_backoff();
                Ok(true)
            }
            PsInfoOutcome::MissingOrCancelled => {
                self.schedule_backoff();
                Ok(false)
            }
        }
    }

    fn schedule_backoff(&mut self) {
        self.fail_count = self.fail_count.saturating_add(1);
        let backoff_secs = (30u64 << self.fail_count.saturating_sub(1).min(4)).min(300);
        self.next_retry = Some(Instant::now() + Duration::from_secs(backoff_secs));
    }
}

fn wait_for_next_poll_work(
    shared: &(Mutex<MonitorControl>, Condvar),
    events_tx: &mpsc::Sender<MonitorEvent>,
    handled_refresh_seq: &mut u64,
    paused_banner: &mut PausedBannerState,
) -> Option<PollWork> {
    let (lock, cv) = shared;
    let mut st = lock.lock().ok()?;
    st.active_cancel = None;

    let (active_mode, was_paused_refresh) = loop {
        match st.state {
            MonitorPollState::ShuttingDown => return None,
            MonitorPollState::Stopped => {
                *handled_refresh_seq = st.refresh_seq;
                *paused_banner = PausedBannerState::NotEmitted;
            }
            MonitorPollState::Active(m) => {
                *paused_banner = PausedBannerState::NotEmitted;
                break (m, false);
            }
            MonitorPollState::PausedRefresh(m) => {
                st.state = MonitorPollState::Paused(m);
                break (m, true);
            }
            MonitorPollState::Paused(m) => {
                if st.refresh_seq != *handled_refresh_seq {
                    break (m, true);
                }
                if !paused_banner.suppresses_paused_emit_for(m) {
                    emit_status(
                        events_tx,
                        Some(m),
                        MonitorStatusState::Paused,
                        None,
                        "Live Monitor paused.",
                    );
                    *paused_banner = PausedBannerState::Emitted(m);
                }
            }
        }
        st = cv.wait(st).ok()?;
    };

    let cancel = CancelSignal::new().ok()?;
    st.active_cancel = Some(cancel.clone());
    *handled_refresh_seq = st.refresh_seq;
    Some(PollWork {
        config: st.config.clone(),
        config_version: st.config_version,
        mode: active_mode,
        cancel,
        was_paused_refresh,
    })
}

fn wait_between_samples(
    shared: &(Mutex<MonitorControl>, Condvar),
    mode: MonitorMode,
    handled_refresh_seq: u64,
    cfg_ver: u64,
    wait_duration: Duration,
) -> bool {
    let deadline = Instant::now() + wait_duration;
    let (lock, cv) = shared;
    let Ok(mut st) = lock.lock() else {
        return false;
    };
    st.active_cancel = None;

    while st.state == MonitorPollState::Active(mode)
        && st.refresh_seq == handled_refresh_seq
        && st.config_version == cfg_ver
    {
        let rem = deadline.saturating_duration_since(Instant::now());
        if rem.is_zero() {
            break;
        }
        let Ok((guard, timeout_res)) = cv.wait_timeout(st, rem) else {
            return false;
        };
        st = guard;
        if timeout_res.timed_out() {
            break;
        }
    }
    true
}

fn monitor_thread_main(
    cli_root: Arc<OwnedHandle>,
    shared: Arc<(Mutex<MonitorControl>, Condvar)>,
    events_tx: mpsc::Sender<MonitorEvent>,
) {
    let default_cores = std::thread::available_parallelism()
        .map(|n| n.get() as u32)
        .unwrap_or(1);
    let mut metrics = ProcessMetricsState::new(default_cores);
    let mut psinfo_state = PsInfoRetryState::new();
    let mut current_interval = NORMAL_INTERVAL;
    let mut prev_mode = MonitorMode::None;
    let mut handled_refresh_seq: u64 = 0;
    let mut paused_banner = PausedBannerState::NotEmitted;

    while let Some(work) = wait_for_next_poll_work(
        &shared,
        &events_tx,
        &mut handled_refresh_seq,
        &mut paused_banner,
    ) {
        psinfo_state.reset_if_config_changed(work.config_version, &mut metrics);

        let psinfo_had_error = if work.mode == MonitorMode::Processes {
            match psinfo_state.maybe_refresh(
                &cli_root,
                &work.config,
                work.config_version,
                &work.cancel,
                &mut metrics,
                &events_tx,
            ) {
                Ok(had_err) => had_err,
                Err(()) => continue,
            }
        } else {
            false
        };

        if prev_mode != work.mode {
            prev_mode = work.mode;
            current_interval = NORMAL_INTERVAL;
        }

        let was_first = work.mode == MonitorMode::Processes && metrics.is_first_sample();
        let sample = match work.mode {
            MonitorMode::Processes => run_processes_sample(
                &cli_root,
                &work.config,
                &work.cancel,
                &mut metrics,
                current_interval,
                psinfo_had_error,
                &events_tx,
            ),
            MonitorMode::Connections => run_connections_sample(
                &cli_root,
                &work.config,
                &work.cancel,
                current_interval,
                &events_tx,
            ),
            MonitorMode::None => SampleOutcome {
                duration_ms: 0,
                succeeded: false,
                tick_clean: false,
            },
        };

        current_interval = if sample.duration_ms > SLOW_SAMPLE_THRESHOLD_MS {
            BACKOFF_INTERVAL
        } else {
            NORMAL_INTERVAL
        };

        if work.was_paused_refresh {
            paused_banner = if sample.tick_clean {
                PausedBannerState::NotEmitted
            } else {
                PausedBannerState::PreservingError(work.mode)
            };
            continue;
        }

        let wait_duration = if was_first
            && sample.succeeded
            && !work.cancel.is_cancelled()
            && sample.duration_ms <= SLOW_SAMPLE_THRESHOLD_MS
        {
            QUICK_FOLLOWUP_DELAY
        } else {
            current_interval
        };

        if !wait_between_samples(
            &shared,
            work.mode,
            handled_refresh_seq,
            work.config_version,
            wait_duration,
        ) {
            return;
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PsInfoOutcome {
    Loaded,
    Failed,
    MissingOrCancelled,
}

fn load_psinfo_hardware(
    cli_root: &OwnedHandle,
    cfg: &MonitorToolConfig,
    cancel: &CancelSignal,
    metrics: &mut ProcessMetricsState,
    events_tx: &mpsc::Sender<MonitorEvent>,
) -> PsInfoOutcome {
    let Some(psinfo_exe) = cfg.psinfo_exe.as_deref().filter(|p| p.is_file()) else {
        return PsInfoOutcome::MissingOrCancelled;
    };

    if !check_eula_accepted("PsInfo", cfg.auto_accept_eula) {
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::EulaRequired,
            Some("PsInfo"),
            "PsInfo EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once.",
        );
        return PsInfoOutcome::Failed;
    }

    let args = if cfg.auto_accept_eula {
        "-nobanner -accepteula"
    } else {
        "-nobanner"
    };

    match run_capture_with_root(cli_root, psinfo_exe, args, None, Some(PSINFO_TIMEOUT), cancel) {
        Ok(cap) if cap.cancelled => PsInfoOutcome::MissingOrCancelled,
        Ok(cap) if cap.timed_out => {
            emit_status(
                events_tx,
                Some(MonitorMode::Processes),
                MonitorStatusState::Error,
                Some("PsInfo"),
                "psinfo timed out after 10s.",
            );
            PsInfoOutcome::Failed
        }
        Ok(cap) if cap.exit_code != 0 => {
            // Note: psinfo writes progress to stderr with exit code 0; only non-zero exit is failure
            emit_status(
                events_tx,
                Some(MonitorMode::Processes),
                MonitorStatusState::Error,
                Some("PsInfo"),
                format!("psinfo exited with code {}.", cap.exit_code),
            );
            PsInfoOutcome::Failed
        }
        Ok(cap) => {
            let decoded = decode_bytes(&cap.stdout);
            let hw = parse_psinfo(&decoded);
            if !hw.has_any_field() {
                emit_status(
                    events_tx,
                    Some(MonitorMode::Processes),
                    MonitorStatusState::Error,
                    Some("PsInfo"),
                    "psinfo returned no parseable hardware fields.",
                );
                return PsInfoOutcome::Failed;
            }
            if let Some(cores) = hw.logical_cores {
                metrics.logical_cores = cores.max(1);
            }
            metrics.physical_memory_gb = hw.physical_memory_gb;
            let _ = events_tx.send(MonitorEvent::Hardware(hw));
            PsInfoOutcome::Loaded
        }
        Err(err) => {
            emit_status(
                events_tx,
                Some(MonitorMode::Processes),
                MonitorStatusState::Error,
                Some("PsInfo"),
                format!("Failed to run psinfo: {err}"),
            );
            PsInfoOutcome::Failed
        }
    }
}

fn run_processes_sample(
    cli_root: &OwnedHandle,
    cfg: &MonitorToolConfig,
    cancel: &CancelSignal,
    metrics: &mut ProcessMetricsState,
    current_interval: Duration,
    psinfo_had_error: bool,
    events_tx: &mpsc::Sender<MonitorEvent>,
) -> SampleOutcome {
    let Some(pslist_exe) = cfg.pslist_exe.as_deref().filter(|p| p.is_file()) else {
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::MissingTool,
            Some("pslist"),
            "pslist.exe not found. Install Microsoft Sysinternals Suite in Settings.",
        );
        return SampleOutcome {
            duration_ms: 0,
            succeeded: false,
            tick_clean: false,
        };
    };

    if !check_eula_accepted("PsList", cfg.auto_accept_eula) {
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::EulaRequired,
            Some("PsList"),
            "PsList EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once.",
        );
        return SampleOutcome {
            duration_ms: 0,
            succeeded: false,
            tick_clean: false,
        };
    }

    let start = Instant::now();
    let stats_args = if cfg.auto_accept_eula {
        "-nobanner -accepteula"
    } else {
        "-nobanner"
    };

    let stats_cap = match run_capture_with_root(
        cli_root,
        pslist_exe,
        stats_args,
        None,
        Some(PSLIST_TIMEOUT),
        cancel,
    ) {
        Ok(c) => c,
        Err(err) => {
            emit_status(
                events_tx,
                Some(MonitorMode::Processes),
                MonitorStatusState::Error,
                Some("pslist"),
                format!("Failed to run pslist: {err}"),
            );
            return SampleOutcome {
                duration_ms: start.elapsed().as_millis() as u64,
                succeeded: false,
                tick_clean: false,
            };
        }
    };

    if stats_cap.cancelled {
        return SampleOutcome {
            duration_ms: start.elapsed().as_millis() as u64,
            succeeded: false,
            tick_clean: false,
        };
    }
    if stats_cap.timed_out {
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::Error,
            Some("pslist"),
            "pslist timed out after 5s.",
        );
        return SampleOutcome {
            duration_ms: start.elapsed().as_millis() as u64,
            succeeded: false,
            tick_clean: false,
        };
    }
    if stats_cap.exit_code != 0 {
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::Error,
            Some("pslist"),
            format!("pslist exited with code {}.", stats_cap.exit_code),
        );
        return SampleOutcome {
            duration_ms: start.elapsed().as_millis() as u64,
            succeeded: false,
            tick_clean: false,
        };
    }

    let stats_text = decode_bytes(&stats_cap.stdout);
    let stats = parse_pslist_stats(&stats_text);
    if stats.is_empty() {
        let elapsed_ms = start.elapsed().as_millis() as u64;
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::Error,
            Some("pslist"),
            "pslist returned no parseable process rows.",
        );
        return SampleOutcome {
            duration_ms: elapsed_ms,
            succeeded: false,
            tick_clean: false,
        };
    }

    let mut fresh_tree: Option<Vec<PsListTreeRow>> = None;
    let mut tree_had_error = false;
    if metrics.should_query_tree() && !cancel.is_cancelled() {
        let tree_args = if cfg.auto_accept_eula {
            "-t -nobanner -accepteula"
        } else {
            "-t -nobanner"
        };
        match run_capture_with_root(
            cli_root,
            pslist_exe,
            tree_args,
            None,
            Some(PSLIST_TIMEOUT),
            cancel,
        ) {
            Ok(tree_cap) if tree_cap.cancelled => {
                return SampleOutcome {
                    duration_ms: start.elapsed().as_millis() as u64,
                    succeeded: false,
                    tick_clean: false,
                };
            }
            Ok(tree_cap) if tree_cap.timed_out => {
                tree_had_error = true;
                emit_status(
                    events_tx,
                    Some(MonitorMode::Processes),
                    MonitorStatusState::Error,
                    Some("pslist -t"),
                    "pslist -t timed out after 5s.",
                );
            }
            Ok(tree_cap) if tree_cap.exit_code != 0 => {
                tree_had_error = true;
                emit_status(
                    events_tx,
                    Some(MonitorMode::Processes),
                    MonitorStatusState::Error,
                    Some("pslist -t"),
                    format!("pslist -t exited with code {}.", tree_cap.exit_code),
                );
            }
            Ok(tree_cap) => {
                let tree_text = decode_bytes(&tree_cap.stdout);
                let parsed = parse_pslist_tree(&tree_text);
                if !parsed.is_empty() {
                    fresh_tree = Some(parsed);
                }
            }
            Err(err) => {
                tree_had_error = true;
                emit_status(
                    events_tx,
                    Some(MonitorMode::Processes),
                    MonitorStatusState::Error,
                    Some("pslist -t"),
                    format!("Failed to run pslist -t: {err}"),
                );
            }
        }
    }

    let elapsed_ms = start.elapsed().as_millis() as u64;
    let next_interval_ms = if elapsed_ms > SLOW_SAMPLE_THRESHOLD_MS {
        BACKOFF_INTERVAL.as_millis() as u64
    } else {
        current_interval.as_millis() as u64
    };

    let event = metrics.ingest(
        &stats,
        fresh_tree,
        local_timestamp_hms(),
        elapsed_ms,
        next_interval_ms,
    );
    let tick_clean = !psinfo_had_error && !tree_had_error;
    if tick_clean {
        emit_status(
            events_tx,
            Some(MonitorMode::Processes),
            MonitorStatusState::Ok,
            None,
            "",
        );
    }
    let _ = events_tx.send(MonitorEvent::Processes(event));

    SampleOutcome {
        duration_ms: elapsed_ms,
        succeeded: true,
        tick_clean,
    }
}

fn run_connections_sample(
    cli_root: &OwnedHandle,
    cfg: &MonitorToolConfig,
    cancel: &CancelSignal,
    current_interval: Duration,
    events_tx: &mpsc::Sender<MonitorEvent>,
) -> SampleOutcome {
    let Some(tcpvcon_exe) = cfg.tcpvcon_exe.as_deref().filter(|p| p.is_file()) else {
        emit_status(
            events_tx,
            Some(MonitorMode::Connections),
            MonitorStatusState::MissingTool,
            Some("tcpvcon"),
            "tcpvcon.exe not found. Install Microsoft Sysinternals Suite in Settings.",
        );
        return SampleOutcome {
            duration_ms: 0,
            succeeded: false,
            tick_clean: false,
        };
    };

    if !check_eula_accepted("TCPView", cfg.auto_accept_eula) {
        emit_status(
            events_tx,
            Some(MonitorMode::Connections),
            MonitorStatusState::EulaRequired,
            Some("TCPView"),
            "TCPView/tcpvcon EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once.",
        );
        return SampleOutcome {
            duration_ms: 0,
            succeeded: false,
            tick_clean: false,
        };
    }

    let start = Instant::now();
    let args = if cfg.auto_accept_eula {
        "-a -n -c -nobanner -accepteula"
    } else {
        "-a -n -c -nobanner"
    };

    let cap = match run_capture_with_root(
        cli_root,
        tcpvcon_exe,
        args,
        None,
        Some(TCPVCON_TIMEOUT),
        cancel,
    ) {
        Ok(c) => c,
        Err(err) => {
            emit_status(
                events_tx,
                Some(MonitorMode::Connections),
                MonitorStatusState::Error,
                Some("tcpvcon"),
                format!("Failed to run tcpvcon: {err}"),
            );
            return SampleOutcome {
                duration_ms: start.elapsed().as_millis() as u64,
                succeeded: false,
                tick_clean: false,
            };
        }
    };

    if cap.cancelled {
        return SampleOutcome {
            duration_ms: start.elapsed().as_millis() as u64,
            succeeded: false,
            tick_clean: false,
        };
    }
    if cap.timed_out {
        emit_status(
            events_tx,
            Some(MonitorMode::Connections),
            MonitorStatusState::Error,
            Some("tcpvcon"),
            "tcpvcon timed out after 10s.",
        );
        return SampleOutcome {
            duration_ms: start.elapsed().as_millis() as u64,
            succeeded: false,
            tick_clean: false,
        };
    }
    if cap.exit_code != 0 {
        emit_status(
            events_tx,
            Some(MonitorMode::Connections),
            MonitorStatusState::Error,
            Some("tcpvcon"),
            format!("tcpvcon exited with code {}.", cap.exit_code),
        );
        return SampleOutcome {
            duration_ms: start.elapsed().as_millis() as u64,
            succeeded: false,
            tick_clean: false,
        };
    }

    let text = decode_bytes(&cap.stdout);
    let parsed = parse_tcpvcon_csv(&text);
    let elapsed_ms = start.elapsed().as_millis() as u64;
    let next_interval_ms = if elapsed_ms > SLOW_SAMPLE_THRESHOLD_MS {
        BACKOFF_INTERVAL.as_millis() as u64
    } else {
        current_interval.as_millis() as u64
    };

    emit_status(
        events_tx,
        Some(MonitorMode::Connections),
        MonitorStatusState::Ok,
        None,
        "",
    );
    let _ = events_tx.send(MonitorEvent::Endpoints(MonitorEndpointsEvent {
        timestamp: local_timestamp_hms(),
        total_raw_rows: parsed.total_raw_rows,
        ipv4_raw_rows: parsed.ipv4_raw_rows,
        ipv6_raw_rows: parsed.ipv6_raw_rows,
        sample_duration_ms: elapsed_ms,
        interval_ms: next_interval_ms,
        rows: parsed.rows,
    }));

    SampleOutcome {
        duration_ms: elapsed_ms,
        succeeded: true,
        tick_clean: true,
    }
}

pub fn config_from_tool_paths(
    pslist_exe: Option<&Path>,
    tcpvcon_exe: Option<&Path>,
    psinfo_exe: Option<&Path>,
    auto_accept_eula: bool,
) -> MonitorToolConfig {
    MonitorToolConfig {
        pslist_exe: pslist_exe.map(Path::to_path_buf),
        tcpvcon_exe: tcpvcon_exe.map(Path::to_path_buf),
        psinfo_exe: psinfo_exe.map(Path::to_path_buf),
        auto_accept_eula,
    }
}
