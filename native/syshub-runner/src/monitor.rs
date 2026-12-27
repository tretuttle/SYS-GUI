use std::collections::HashMap;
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
const PSLIST_TIMEOUT: Duration = Duration::from_secs(15);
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

#[derive(Debug, Clone, Copy)]
struct TreeMeta {
    parent_pid: Option<u32>,
    depth: u32,
    working_set_kb: u64,
}

#[derive(Debug)]
struct TrackedPid {
    generation: u32,
    name: String,
    cpu_seconds: f64,
    elapsed_seconds: f64,
    cpu_percent: Option<f64>,
    tree: Option<TreeMeta>,
}

#[derive(Debug, Default)]
pub struct ProcessMetricsState {
    tracked: HashMap<u32, TrackedPid>,
    prev_pid4_elapsed: Option<f64>,
    tree_order: Vec<u32>,
    tick_counter: u64,
    tree_overlap: TreeOverlap,
    pub logical_cores: u32,
    pub physical_memory_gb: Option<f64>,
}

impl ProcessMetricsState {
    pub fn new(logical_cores: u32) -> Self {
        Self {
            tracked: HashMap::with_capacity(384),
            prev_pid4_elapsed: None,
            tree_order: Vec::new(),
            tick_counter: 0,
            tree_overlap: TreeOverlap::default(),
            logical_cores: logical_cores.max(1),
            physical_memory_gb: None,
        }
    }

    pub fn should_query_tree(&self) -> bool {
        self.tick_counter.is_multiple_of(3) || self.tree_order.is_empty()
    }

    pub fn is_first_sample(&self) -> bool {
        self.tick_counter == 0
    }

    pub fn reset_baselines(&mut self) {
        self.tracked.clear();
        self.prev_pid4_elapsed = None;
        self.tree_order.clear();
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
        self.track_pids(stats, core_wall_s);
        self.sync_tree(fresh_tree);

        let (rows, total_priv_kb) = self.build_process_rows(stats);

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
            self.tracked.get(&SYSTEM_IDLE_PID),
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

    fn track_pids(&mut self, stats: &HashMap<u32, PsListStat>, core_wall_s: Option<f64>) {
        self.tracked.retain(|pid, _| stats.contains_key(pid));
        for (&pid, stat) in stats {
            let Some(prev) = self.tracked.get_mut(&pid) else {
                self.tracked.insert(
                    pid,
                    TrackedPid {
                        generation: 1,
                        name: stat.name.clone(),
                        cpu_seconds: stat.cpu_seconds,
                        elapsed_seconds: stat.elapsed_seconds,
                        cpu_percent: None,
                        tree: None,
                    },
                );
                continue;
            };
            let reused = !prev.name.eq_ignore_ascii_case(&stat.name)
                || stat.elapsed_seconds + 0.5 < prev.elapsed_seconds
                || stat.cpu_seconds + 0.01 < prev.cpu_seconds;
            if reused {
                prev.generation = prev.generation.wrapping_add(1);
                prev.name.clone_from(&stat.name);
                prev.cpu_percent = None;
                prev.tree = None;
            } else {
                prev.cpu_percent = match core_wall_s {
                    Some(cw) if cw > 0.0 && pid != SYSTEM_IDLE_PID => {
                        let d_cpu = (stat.cpu_seconds - prev.cpu_seconds).max(0.0);
                        Some((((d_cpu / cw) * 100.0).clamp(0.0, 100.0) * 10.0).round() / 10.0)
                    }
                    _ => None,
                };
            }
            prev.cpu_seconds = stat.cpu_seconds;
            prev.elapsed_seconds = stat.elapsed_seconds;
        }
    }

    fn sync_tree(&mut self, fresh_tree: Option<Vec<PsListTreeRow>>) {
        let Some(tree) = fresh_tree else {
            self.tree_order
                .retain(|pid| self.tracked.get(pid).is_some_and(|t| t.tree.is_some()));
            return;
        };
        self.tree_order.clear();
        for tracked in self.tracked.values_mut() {
            tracked.tree = None;
        }
        for row in tree {
            if let Some(tracked) = self.tracked.get_mut(&row.pid)
                && tracked.tree.is_none()
            {
                tracked.tree = Some(TreeMeta {
                    parent_pid: row.parent_pid,
                    depth: row.depth,
                    working_set_kb: row.working_set_kb,
                });
                self.tree_order.push(row.pid);
            }
        }
    }

    fn build_process_rows(
        &self,
        stats: &HashMap<u32, PsListStat>,
    ) -> (Vec<ProcessMonitorRow>, u64) {
        let mut rows: Vec<ProcessMonitorRow> = Vec::with_capacity(stats.len());
        let mut total_priv_kb: u64 = 0;

        let mut outside_tree: Vec<u32> = self
            .tracked
            .iter()
            .filter(|(_, t)| t.tree.is_none())
            .map(|(&pid, _)| pid)
            .collect();
        outside_tree.sort_unstable();

        for &pid in self.tree_order.iter().chain(&outside_tree) {
            let (Some(stat), Some(tracked)) = (stats.get(&pid), self.tracked.get(&pid)) else {
                continue;
            };
            if pid != SYSTEM_IDLE_PID {
                total_priv_kb = total_priv_kb.saturating_add(stat.private_kb);
            }
            rows.push(ProcessMonitorRow {
                pid,
                generation: tracked.generation,
                parent_pid: tracked
                    .tree
                    .and_then(|t| t.parent_pid)
                    .filter(|&parent| parent != pid && stats.contains_key(&parent)),
                depth: tracked.tree.map_or(0, |t| t.depth),
                name: stat.name.clone(),
                priority: stat.priority,
                threads: stat.threads,
                handles: stat.handles,
                private_kb: stat.private_kb,
                working_set_kb: tracked.tree.map(|t| t.working_set_kb),
                cpu_percent: tracked.cpu_percent,
                cpu_seconds: stat.cpu_seconds,
                cpu_time: stat.cpu_time.clone(),
                elapsed_seconds: stat.elapsed_seconds,
            });
        }

        (rows, total_priv_kb)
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
            metrics.tree_overlap = TreeOverlap::default();
        }
    }

    fn is_untried(&self) -> bool {
        self.loaded_for_config.is_none() && self.fail_count == 0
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

        if prev_mode != work.mode {
            prev_mode = work.mode;
            current_interval = NORMAL_INTERVAL;
        }

        let was_first = work.mode == MonitorMode::Processes
            && (metrics.is_first_sample() || psinfo_state.is_untried());
        let sample = match work.mode {
            MonitorMode::Processes => match run_processes_sample(
                &cli_root,
                &shared,
                &work,
                &mut psinfo_state,
                &mut metrics,
                current_interval,
                &events_tx,
            ) {
                Some(sample) => sample,
                None => continue,
            },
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

        let wait_duration = if was_first && sample.succeeded && !work.cancel.is_cancelled() {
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

enum CaptureFailure {
    Cancelled,
    Status(MonitorStatusState, &'static str, String),
}

impl CaptureFailure {
    fn not_run(tool: &'static str, err: String) -> Self {
        Self::Status(
            MonitorStatusState::Error,
            tool,
            format!("Failed to run {tool}: {err}"),
        )
    }

    fn emit(self, events_tx: &mpsc::Sender<MonitorEvent>) {
        if let Self::Status(state, tool, message) = self {
            emit_status(
                events_tx,
                Some(MonitorMode::Processes),
                state,
                Some(tool),
                message,
            );
        }
    }
}

struct ProcessesCapture {
    timestamp: String,
    stats: HashMap<u32, PsListStat>,
    tree: Option<Result<Vec<PsListTreeRow>, CaptureFailure>>,
}

/// Whether `pslist -t` may run beside pslist. Every configuration starts as `Unproven`.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
enum TreeOverlap {
    #[default]
    Unproven,
    Allowed,
    Banned,
}

impl TreeOverlap {
    fn after(
        self,
        capture: &Result<ProcessesCapture, CaptureFailure>,
        overlapped: bool,
        elapsed: Duration,
    ) -> Self {
        match capture {
            _ if self == Self::Banned => self,
            Err(CaptureFailure::Cancelled)
            | Ok(ProcessesCapture {
                tree: None | Some(Err(CaptureFailure::Cancelled)),
                ..
            }) => self,
            // Overlap may have caused the failure, and would then cause it again every time.
            Err(_) | Ok(ProcessesCapture { tree: Some(Err(_)), .. }) if overlapped => Self::Banned,
            Ok(ProcessesCapture { tree: Some(Ok(_)), .. }) if elapsed <= PSLIST_TIMEOUT => {
                Self::Allowed
            }
            _ => Self::Unproven,
        }
    }
}

fn capture_pslist(
    cli_root: &OwnedHandle,
    pslist_exe: &Path,
    tool: &'static str,
    args: &str,
    cancel: &CancelSignal,
) -> Result<String, CaptureFailure> {
    let error = |message| CaptureFailure::Status(MonitorStatusState::Error, tool, message);
    match run_capture_with_root(cli_root, pslist_exe, args, None, Some(PSLIST_TIMEOUT), cancel) {
        Ok(cap) if cap.cancelled => Err(CaptureFailure::Cancelled),
        Ok(cap) if cap.timed_out => Err(error(format!(
            "{tool} timed out after {}s.",
            PSLIST_TIMEOUT.as_secs()
        ))),
        Ok(cap) if cap.exit_code != 0 => {
            Err(error(format!("{tool} exited with code {}.", cap.exit_code)))
        }
        Ok(cap) => Ok(decode_bytes(&cap.stdout)),
        Err(err) => Err(CaptureFailure::not_run(tool, err)),
    }
}

fn capture_processes(
    cli_root: &OwnedHandle,
    cfg: &MonitorToolConfig,
    cancel: &CancelSignal,
    tree_due: bool,
    overlap_tree: bool,
) -> Result<ProcessesCapture, CaptureFailure> {
    let Some(pslist_exe) = cfg.pslist_exe.as_deref().filter(|p| p.is_file()) else {
        return Err(CaptureFailure::Status(
            MonitorStatusState::MissingTool,
            "pslist",
            "pslist.exe not found. Install Microsoft Sysinternals Suite in Settings.".to_string(),
        ));
    };

    if !check_eula_accepted("PsList", cfg.auto_accept_eula) {
        return Err(CaptureFailure::Status(
            MonitorStatusState::EulaRequired,
            "PsList",
            "PsList EULA not yet accepted. Enable Auto-Accept EULA in Settings or accept once."
                .to_string(),
        ));
    }

    let (stats_args, tree_args) = if cfg.auto_accept_eula {
        ("-nobanner -accepteula", "-t -nobanner -accepteula")
    } else {
        ("-nobanner", "-t -nobanner")
    };

    let capture_stats = || {
        let text = capture_pslist(cli_root, pslist_exe, "pslist", stats_args, cancel)?;
        let timestamp = local_timestamp_hms();
        let stats = parse_pslist_stats(&text);
        if stats.is_empty() {
            return Err(CaptureFailure::Status(
                MonitorStatusState::Error,
                "pslist",
                "pslist returned no parseable process rows.".to_string(),
            ));
        }
        Ok((timestamp, stats))
    };
    let capture_tree = || {
        capture_pslist(cli_root, pslist_exe, "pslist -t", tree_args, cancel)
            .map(|text| parse_pslist_tree(&text))
    };

    let ((timestamp, stats), tree) = if overlap_tree {
        let (stats, tree) = std::thread::scope(|scope| {
            let tree = std::thread::Builder::new()
                .name("syshub-mon-tree".to_string())
                .spawn_scoped(scope, capture_tree);
            let stats = capture_stats();
            if stats.is_err() {
                cancel.cancel();
            }
            (stats, join_helper(tree))
        });
        let tree = tree.unwrap_or_else(|err| Err(CaptureFailure::not_run("pslist -t", err)));
        (stats?, Some(tree))
    } else {
        let stats = capture_stats()?;
        let tree = (tree_due && !cancel.is_cancelled()).then(capture_tree);
        (stats, tree)
    };
    Ok(ProcessesCapture {
        timestamp,
        stats,
        tree,
    })
}

fn run_processes_sample(
    cli_root: &OwnedHandle,
    shared: &(Mutex<MonitorControl>, Condvar),
    work: &PollWork,
    psinfo_state: &mut PsInfoRetryState,
    metrics: &mut ProcessMetricsState,
    current_interval: Duration,
    events_tx: &mpsc::Sender<MonitorEvent>,
) -> Option<SampleOutcome> {
    let tree_due = metrics.should_query_tree();
    // If the tools got slower since, overlap can push pslist past its limit. An active page tries
    // again, a paused refresh does not.
    let overlap_tree =
        tree_due && !work.was_paused_refresh && metrics.tree_overlap == TreeOverlap::Allowed;
    let capture = || {
        let start = Instant::now();
        let capture =
            capture_processes(cli_root, &work.config, &work.cancel, tree_due, overlap_tree);
        (capture, start.elapsed())
    };
    let overlap_psinfo = psinfo_state.is_untried();
    let mut refresh_psinfo = || {
        psinfo_state.maybe_refresh(
            cli_root,
            &work.config,
            work.config_version,
            &work.cancel,
            metrics,
            events_tx,
        )
    };
    let (psinfo_had_error, (capture, elapsed)) = if overlap_psinfo {
        let (psinfo, capture) = std::thread::scope(|scope| {
            let capture = std::thread::Builder::new()
                .name("syshub-mon-pslist".to_string())
                .spawn_scoped(scope, capture);
            (refresh_psinfo(), join_helper(capture))
        });
        let capture = capture.unwrap_or_else(|err| {
            (Err(CaptureFailure::not_run("pslist", err)), Duration::ZERO)
        });
        (psinfo.ok()?, capture)
    } else {
        (refresh_psinfo().ok()?, capture())
    };
    metrics.tree_overlap = metrics.tree_overlap.after(&capture, overlap_tree, elapsed);
    let elapsed_ms = elapsed.as_millis() as u64;

    let failed = SampleOutcome {
        duration_ms: elapsed_ms,
        succeeded: false,
        tick_clean: false,
    };
    let ProcessesCapture {
        timestamp,
        stats,
        tree,
    } = match capture {
        Ok(capture) => capture,
        Err(failure) => {
            // The client takes a pslist error as the answer to every refresh so far, and would drop
            // the frame of one still queued.
            let refresh_queued = shared
                .0
                .lock()
                .is_ok_and(|st| st.state == MonitorPollState::PausedRefresh(work.mode));
            if !refresh_queued {
                failure.emit(events_tx);
            }
            return Some(failed);
        }
    };

    let (fresh_tree, tree_had_error) = match tree {
        None => (None, false),
        Some(Ok(rows)) => (Some(rows).filter(|rows| !rows.is_empty()), false),
        Some(Err(CaptureFailure::Cancelled)) => return Some(failed),
        Some(Err(failure)) => {
            failure.emit(events_tx);
            (None, true)
        }
    };

    let next_interval_ms = if elapsed_ms > SLOW_SAMPLE_THRESHOLD_MS {
        BACKOFF_INTERVAL.as_millis() as u64
    } else {
        current_interval.as_millis() as u64
    };

    let event = metrics.ingest(&stats, fresh_tree, timestamp, elapsed_ms, next_interval_ms);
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

    Some(SampleOutcome {
        duration_ms: elapsed_ms,
        succeeded: true,
        tick_clean,
    })
}

fn join_helper<T>(
    helper: std::io::Result<std::thread::ScopedJoinHandle<'_, T>>,
) -> Result<T, String> {
    helper
        .map_err(|e| format!("spawn helper thread: {e}"))?
        .join()
        .map_err(|_| "helper thread panicked".to_string())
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::supervise::Supervisor;
    use std::fs;

    #[test]
    fn psinfo_overlaps_pslist_at_first_but_retries_alone() {
        let dir = std::env::temp_dir().join(format!("syshub-psinforetry-{}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        let ended = dir.join("ended.txt");
        let tool = |name: &str, command: &str| {
            let path = dir.join(name).with_extension("cmd");
            let script = format!("@{command}\r\n@>>\"%~dp0ended.txt\" echo {name}\r\n");
            fs::write(&path, script).unwrap();
            path
        };
        let wait_3_s = "ping -n 4 127.0.0.1 >nul";
        let psinfo = tool("psinfo", wait_3_s);
        let pslist = tool("pslist", "rem");
        let config = config_from_tool_paths(Some(&pslist), None, Some(&psinfo), true);
        let work = PollWork {
            config: config.clone(),
            config_version: 1,
            mode: MonitorMode::Processes,
            cancel: CancelSignal::new().unwrap(),
            was_paused_refresh: false,
        };
        let control = MonitorControl {
            config,
            config_version: 1,
            state: MonitorPollState::Active(MonitorMode::Processes),
            refresh_seq: 0,
            active_cancel: None,
        };
        let shared = (Mutex::new(control), Condvar::new());
        let supervisor = Supervisor::new().unwrap();
        let mut psinfo_state = PsInfoRetryState::new();
        let mut metrics = ProcessMetricsState::new(8);
        let (events_tx, _events) = mpsc::channel();

        let mut order_of_next_sample = || {
            psinfo_state.next_retry = None;
            run_processes_sample(
                &supervisor.cli_root(),
                &shared,
                &work,
                &mut psinfo_state,
                &mut metrics,
                NORMAL_INTERVAL,
                &events_tx,
            );
            let order = fs::read_to_string(&ended).unwrap();
            fs::remove_file(&ended).unwrap();
            order
        };
        assert_eq!(order_of_next_sample(), "pslist\r\npsinfo\r\n", "the first runs overlap");
        assert_eq!(order_of_next_sample(), "psinfo\r\npslist\r\n", "the retry runs alone");
        let _ = fs::remove_dir_all(&dir);
    }
}
