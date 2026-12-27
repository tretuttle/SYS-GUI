use std::collections::HashMap;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::{Duration, Instant};

use serde::Serialize;
use windows_sys::Win32::System::Threading::{GetCurrentProcessId, INFINITE, WaitForSingleObject};
use windows_sys::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;

use crate::acquire::{AcquireEdition, AcquireOptions, run_acquire};
use crate::discovery::{DiscoverySnapshot, allow_custom_tools_directory, discover};
use crate::inspect::{
    InspectTarget, InspectToolsConfig, KillTarget, MAX_HANDLE_ROWS, parse_inspect_facets,
    run_process_inspect, run_process_kill,
};
use crate::launch::{
    LaunchError, build_arguments, expand_env_vars, has_help_token, prepare_shell_open_named,
    prepare_tool_launch_with_retry, spawn_shell_execute_async,
};
pub use crate::launch::quote_windows_arg;
use crate::monitor::{
    MonitorEngine, MonitorEvent, MonitorToolConfig, config_from_tool_paths, is_tool_eula_accepted,
};
use crate::parse::HardwareInfo;
use crate::pipe::{PipeClientHandle, PipeServer, PipeServerEvent};
use crate::protocol::{
    AcquireExitEvent, AcquireOutputEvent, AcquireStartRequest, AppQuittingEvent, HelloReply,
    HelloRequest, InboundEnvelope, MAX_OUTBOUND_FRAME_BYTES, MonitorInspectCancelRequest,
    MonitorInspectReply, MonitorInspectRequest, MonitorKillReply, MonitorKillRequest,
    MonitorSetRequest, OutboundFrame, PROTOCOL_VERSION, PinSetRequest, ReplyEnvelope,
    RunCancelRequest, RunExitEvent, RunOutputEvent, RunStartRequest, SettingsPatchRequest,
    ShellOpenRequest, ToolLaunchFailedEvent, ToolLaunchRequest, ToolLaunchedEvent, UiActivateEvent,
    UiClosingRequest, UiOpenRequest, UiReadyRequest, encode_reply,
};
use crate::settings::{HubSettings, SettingsStore};

mod synced_settings {
    use super::{HubSettings, RunnerIdentity, SettingsStore};

    pub(super) struct SyncedSettings {
        store: SettingsStore,
    }

    impl SyncedSettings {
        pub(super) fn open(identity: &RunnerIdentity) -> Self {
            Self {
                store: SettingsStore::open(identity),
            }
        }

        pub(super) fn current(&self) -> &HubSettings {
            self.store.current()
        }

        pub(super) fn mutate(
            &mut self,
            op: impl FnOnce(&mut SettingsStore) -> Result<HubSettings, String>,
        ) -> Result<HubSettings, String> {
            op(&mut self.store)
        }
    }
}

use synced_settings::SyncedSettings;
use crate::supervise::{CancelSignal, Supervisor, run_streaming_with_root};
use crate::tray::{MAX_PINNED_TRAY_ITEMS, PinnedMenuItem, TrayEvent, TrayHost};
use crate::trust::{CatalogTool, Elevation, check_catalog, path_to_start};
use crate::win32::{
    OwnedHandle, RunnerIdentity, append_safe_log_line, is_self_or_ancestor_pid_of_any,
};

const QUIT_UI_GRACE_PERIOD: Duration = Duration::from_secs(3);
const UI_STARTING_TIMEOUT: Duration = Duration::from_secs(15);
const UI_RECONNECT_TIMEOUT: Duration = Duration::from_secs(5);
const UI_CLOSING_TIMEOUT: Duration = Duration::from_secs(5);
static RUN_SEQ: AtomicU64 = AtomicU64::new(1);
static INSPECT_JOB_SEQ: AtomicU64 = AtomicU64::new(1);

#[derive(Debug, Clone)]
pub struct RunnerConfig {
    pub identity: RunnerIdentity,
    pub no_ui: bool,
    pub no_tray: bool,
    pub initial_open_target: Option<String>,
    pub headless_demo_args: Option<Vec<String>>,
    pub ui_exe_override: Option<PathBuf>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ClientRole {
    Unauthenticated,
    Activator,
    NoUiClient,
    Ui,
}

struct ConnectedClient {
    pid: u32,
    role: ClientRole,
    handle: PipeClientHandle,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UiLifecycleState {
    Absent,
    Launching { pid: u32, since: Instant },
    AwaitingReady { pid: u32, client_id: u64, since: Instant },
    Connected { pid: u32, client_id: u64 },
    Reconnecting { pid: u32, since: Instant },
    Closing { pid: u32, reopen: bool, since: Instant },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RunnerShutdownState {
    Running,
    QuitAfterAcquire,
    Quitting { deadline: Instant },
}

#[derive(Clone, Copy)]
struct UiClosed {
    /// Whether a Runner that has a tray icon keeps running.
    stay_in_tray: bool,
    no_tray: bool,
    acquire_active: bool,
}

impl RunnerShutdownState {
    fn is_quitting(self) -> bool {
        matches!(self, Self::Quitting { .. })
    }

    fn on_ui_closed(
        &mut self,
        UiClosed {
            stay_in_tray,
            no_tray,
            acquire_active,
        }: UiClosed,
    ) -> Option<&'static str> {
        if self.is_quitting() || (stay_in_tray && !no_tray) {
            return None;
        }
        if acquire_active {
            *self = Self::QuitAfterAcquire;
            None
        } else {
            Some("ui_closed")
        }
    }

    fn on_ui_reopened(&mut self) {
        if *self == Self::QuitAfterAcquire {
            *self = Self::Running;
        }
    }

    fn on_acquire_finished(self) -> Option<&'static str> {
        if self == Self::QuitAfterAcquire {
            Some("acquire_completed")
        } else {
            None
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RunLifecycleState {
    Running,
    Cancelling,
    Completed,
}

struct ActiveRun {
    cancel: CancelSignal,
    state: RunLifecycleState,
}

struct ActiveInspectJob {
    job_id: u64,
    cancel: CancelSignal,
}

enum ActorMsg {
    Pipe(PipeServerEvent),
    Tray(TrayEvent),
    Monitor(MonitorEvent),
    UiProcessExited {
        pid: u32,
        /// Keeps Windows from giving `pid` to a new UI before the actor has handled this message.
        _process: OwnedHandle,
    },
    LaunchCompleted {
        reply_to: Option<(u64, u64)>,
        tool_id: String,
        display_name: String,
        success_message: String,
        result: Result<(), LaunchError>,
    },
    ShellOpenCompleted {
        reply_to: Option<(u64, u64)>,
        success_message: String,
        result: Result<(), LaunchError>,
    },
    RunFinished {
        run_id: String,
        exit_code: i32,
        timed_out: bool,
        cancelled: bool,
        duration_ms: u64,
    },
    AcquireFinished {
        exit_code: i32,
        timed_out: bool,
        cancelled: bool,
        installed: bool,
        message: String,
    },
    InspectCompleted {
        reply_to: (u64, u64),
        session_id: u64,
        job_id: u64,
        result: Result<Box<MonitorInspectReply>, (&'static str, String)>,
    },
    KillCompleted {
        reply_to: (u64, u64),
        result: Result<MonitorKillReply, (&'static str, String)>,
    },
    TrustChecked {
        generation: u64,
        tools: Vec<(String, Elevation)>,
        restart: Elevation,
    },
}

#[derive(Serialize)]
struct EventFrame<'a, T> {
    #[serde(rename = "type")]
    msg_type: &'a str,
    data: &'a T,
}

pub fn encode_event_frame<T: Serialize>(msg_type: &str, data: &T) -> Result<String, String> {
    let mut frame =
        serde_json::to_string(&EventFrame { msg_type, data }).map_err(|e| e.to_string())?;
    frame.push('\n');
    if frame.len() > MAX_OUTBOUND_FRAME_BYTES {
        return Err(format!(
            "Event '{msg_type}' exceeds max outbound frame cap ({} > {MAX_OUTBOUND_FRAME_BYTES})",
            frame.len()
        ));
    }
    Ok(frame)
}

/// The client ignores the case of property names and keeps the last match. The `Value` sorts the
/// keys, so a stray `THEME` in `extra` comes before `theme`, as it does in the `hello` reply.
pub fn encode_settings_changed(settings: &HubSettings) -> Result<String, String> {
    let sorted = serde_json::to_value(settings).map_err(|e| e.to_string())?;
    encode_event_frame("settings.changed", &sorted)
}

pub fn run_runner(config: RunnerConfig) -> Result<i32, String> {
    let (mut actor, mut pipe_server, rx) = start_runner_actor(config)?;
    run_actor_event_loop(&mut actor, &rx);
    shutdown_runner_actor(&mut actor, &mut pipe_server);
    Ok(0)
}

fn start_runner_actor(
    config: RunnerConfig,
) -> Result<(ActorState, PipeServer, mpsc::Receiver<ActorMsg>), String> {
    let (tx, rx) = mpsc::channel::<ActorMsg>();

    let supervisor = Supervisor::new()?;
    let settings = SyncedSettings::open(&config.identity);

    let launch_initial_ui = || {
        let target = config.initial_open_target.as_deref();
        ActorState::launch_ui(&supervisor, &config, &tx, target).unwrap_or_else(|err| {
            log_runner_diagnostic(
                &config.identity,
                &format!("Initial UI launch failed: {err}"),
            );
            UiLifecycleState::Absent
        })
    };
    // The UI boots for longer than the rest of this function runs, so it starts first.
    let mut ui_state = if config.no_ui {
        UiLifecycleState::Absent
    } else {
        launch_initial_ui()
    };
    // RunnerClient.cs reports a failed launch after about 21 s without an answer to `hello`. Startup
    // can take longer, for example when customToolsDirectory is on a server that does not answer, or
    // when a busy taskbar holds up the tray icon.
    let (snapshot, pipe_server, tray, monitor) = run_with_limit(
        UI_STARTING_TIMEOUT,
        || {
            supervisor.terminate_ui();
            log_runner_diagnostic(
                &config.identity,
                &format!(
                    "Startup still runs after {UI_STARTING_TIMEOUT:?}; ended any UI that waited for it."
                ),
            );
        },
        || start_services(&config, &supervisor, &settings, &tx),
    )??;
    if let UiLifecycleState::Launching { pid, since } = &mut ui_state {
        if since.elapsed() >= UI_STARTING_TIMEOUT {
            log_runner_diagnostic(
                &config.identity,
                &format!("Startup outlasted UI PID {pid}; terminating and respawning."),
            );
            supervisor.terminate_ui();
            ui_state = launch_initial_ui();
        } else {
            *since = Instant::now();
        }
    }

    let pending_open_target = config
        .initial_open_target
        .clone()
        .filter(|_| config.no_ui);
    let mut actor = ActorState {
        config,
        tx,
        supervisor,
        settings,
        snapshot,
        monitor,
        tray,
        clients: HashMap::new(),
        stream_clients: Arc::new(Mutex::new(HashMap::new())),
        ui_state,
        ui_hwnd: 0,
        pending_open_target,
        last_hardware: None,
        active_runs: HashMap::new(),
        active_inspect_sessions: HashMap::new(),
        active_acquire: None,
        shutdown_state: RunnerShutdownState::Running,
        trust_generation: 0,
    };
    actor.check_trust();
    if !actor.config.no_ui && !actor.has_live_ui_process() {
        actor.on_ui_gone(true);
    }

    Ok((actor, pipe_server, rx))
}

type Services = (DiscoverySnapshot, PipeServer, TrayHost, MonitorEngine);

fn start_services(
    config: &RunnerConfig,
    supervisor: &Supervisor,
    settings: &SyncedSettings,
    tx: &mpsc::Sender<ActorMsg>,
) -> Result<Services, String> {
    let snapshot = discover(settings.current(), config.identity.is_elevated);

    // Only the actor can answer `hello`, and a client has 5 s for it once it is connected, so the
    // pipe opens after discovery.
    let (pipe_tx, pipe_rx) = mpsc::channel::<PipeServerEvent>();
    let pipe_server = PipeServer::start(
        config.identity.pipe_name(),
        config.identity.pipe_sddl(),
        pipe_tx,
    )?;
    forward_channel(pipe_rx, tx.clone(), ActorMsg::Pipe, "syshub-fwd-pipe")?;

    let (tray_tx, tray_rx) = mpsc::channel::<TrayEvent>();
    let class_suffix = config
        .identity
        .instance_suffix
        .clone()
        .unwrap_or_else(|| {
            format!(
                "{}_{}",
                config.identity.session_id,
                config.identity.integrity_tag()
            )
        });
    let tray = TrayHost::start(
        &class_suffix,
        config.identity.is_elevated,
        !config.no_tray,
        build_pinned_menu(&snapshot, settings.current()),
        tray_tx,
    )?;
    forward_channel(tray_rx, tx.clone(), ActorMsg::Tray, "syshub-fwd-tray")?;

    let (mon_tx, mon_rx) = mpsc::channel::<MonitorEvent>();
    let initial_mon_cfg = build_monitor_config(&snapshot, settings.current().auto_accept_eula);
    let monitor = MonitorEngine::start(supervisor.cli_root(), initial_mon_cfg, mon_tx)?;
    forward_channel(mon_rx, tx.clone(), ActorMsg::Monitor, "syshub-fwd-mon")?;

    Ok((snapshot, pipe_server, tray, monitor))
}

fn run_with_limit<T>(
    limit: Duration,
    on_overrun: impl FnOnce() + Send,
    work: impl FnOnce() -> T,
) -> Result<T, String> {
    std::thread::scope(|scope| {
        let (_running, finished) = mpsc::channel::<()>();
        std::thread::Builder::new()
            .name("syshub-startup-limit".to_string())
            .spawn_scoped(scope, move || {
                if finished.recv_timeout(limit) == Err(mpsc::RecvTimeoutError::Timeout) {
                    on_overrun();
                }
            })
            .map_err(|e| format!("Failed to spawn startup limit thread: {e}"))?;
        Ok(work())
    })
}

fn run_actor_event_loop(actor: &mut ActorState, rx: &mpsc::Receiver<ActorMsg>) {
    loop {
        if let RunnerShutdownState::Quitting { deadline } = actor.shutdown_state {
            if !actor.has_live_ui_process() {
                break;
            }
            let rem = deadline.saturating_duration_since(Instant::now());
            if rem.is_zero() {
                break;
            }
            match rx.recv_timeout(rem) {
                Ok(msg) => actor.handle_msg(msg),
                Err(mpsc::RecvTimeoutError::Timeout) => break,
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
            }
        } else {
            match rx.recv() {
                Ok(msg) => actor.handle_msg(msg),
                Err(_) => break,
            }
        }
    }
}

fn shutdown_runner_actor(actor: &mut ActorState, pipe_server: &mut PipeServer) {
    actor.monitor.shutdown();
    actor.cancel_all_runs();
    actor.cancel_all_inspect_sessions();
    if let Some(acq) = actor.active_acquire.take() {
        acq.cancel();
    }

    actor.supervisor.terminate_ui();
    actor.supervisor.terminate_all_cli();

    if let Ok(mut sc) = actor.stream_clients.lock() {
        sc.clear();
    }
    let draining: Vec<PipeClientHandle> = actor.clients.drain().map(|(_, c)| c.handle).collect();
    for h in &draining {
        h.begin_close_after_flush();
    }
    let flush_deadline = Instant::now() + Duration::from_millis(1800);
    for h in &draining {
        if !h.wait_writer_finished(flush_deadline) {
            h.close();
        }
    }
    pipe_server.shutdown();
    actor.tray.shutdown();
}

fn log_runner_diagnostic(identity: &RunnerIdentity, msg: &str) {
    let _ = writeln!(std::io::stderr(), "SysHub Runner: {msg}");
    let dir = identity.app_data_dir();
    let trusted_root = identity.app_data_base_dir();
    if identity.is_elevated && trusted_root.is_none() {
        return;
    }
    let _ = append_safe_log_line(&dir, "runner-error.log", trusted_root.as_deref(), msg);
}

fn forward_channel<T, F>(
    rx: mpsc::Receiver<T>,
    tx: mpsc::Sender<ActorMsg>,
    wrap: F,
    name: &str,
) -> Result<(), String>
where
    T: Send + 'static,
    F: Fn(T) -> ActorMsg + Send + 'static,
{
    std::thread::Builder::new()
        .name(name.to_string())
        .spawn(move || {
            while let Ok(item) = rx.recv() {
                if tx.send(wrap(item)).is_err() {
                    break;
                }
            }
        })
        .map(|_| ())
        .map_err(|e| format!("Failed to spawn forwarder '{name}': {e}"))
}

struct ActorState {
    config: RunnerConfig,
    tx: mpsc::Sender<ActorMsg>,
    supervisor: Supervisor,
    settings: SyncedSettings,
    snapshot: DiscoverySnapshot,
    monitor: MonitorEngine,
    tray: TrayHost,
    clients: HashMap<u64, ConnectedClient>,
    stream_clients: Arc<Mutex<HashMap<u64, PipeClientHandle>>>,
    ui_state: UiLifecycleState,
    ui_hwnd: isize,
    pending_open_target: Option<String>,
    last_hardware: Option<HardwareInfo>,
    active_runs: HashMap<String, ActiveRun>,
    active_inspect_sessions: HashMap<u64, Vec<ActiveInspectJob>>,
    active_acquire: Option<CancelSignal>,
    shutdown_state: RunnerShutdownState,
    trust_generation: u64,
}

impl ActorState {
    fn is_quitting(&self) -> bool {
        matches!(self.shutdown_state, RunnerShutdownState::Quitting { .. })
    }

    fn has_live_ui_process(&self) -> bool {
        !matches!(self.ui_state, UiLifecycleState::Absent)
    }

    fn expected_ui_pid(&self) -> Option<u32> {
        match self.ui_state {
            UiLifecycleState::Launching { pid, .. }
            | UiLifecycleState::AwaitingReady { pid, .. }
            | UiLifecycleState::Connected { pid, .. }
            | UiLifecycleState::Reconnecting { pid, .. }
            | UiLifecycleState::Closing { pid, .. } => Some(pid),
            UiLifecycleState::Absent => None,
        }
    }

    fn send_reply_to(&self, client_id: u64, reply: ReplyEnvelope) {
        if let Some(client) = self.clients.get(&client_id) {
            match encode_reply(&reply) {
                Ok(frame) => {
                    client.handle.send_control(frame);
                }
                Err(err) => {
                    let fallback = ReplyEnvelope::err(reply.re, "frame_too_large", err);
                    if let Ok(err_frame) = encode_reply(&fallback) {
                        client.handle.send_control(err_frame);
                    }
                }
            }
        }
    }

    fn handle_msg(&mut self, msg: ActorMsg) {
        match msg {
            ActorMsg::Pipe(ev) => self.handle_pipe_event(ev),
            ActorMsg::Tray(ev) => self.handle_tray_event(ev),
            ActorMsg::Monitor(ev) => self.handle_monitor_event(ev),
            ActorMsg::UiProcessExited { pid, .. } => self.handle_ui_exited(pid),
            ActorMsg::LaunchCompleted {
                reply_to,
                tool_id,
                display_name,
                success_message,
                result,
            } => {
                match result {
                    Ok(()) => {
                        let _ = self.mutate_settings(|s| s.record_recent(&tool_id));
                        if let Ok(frame) = encode_event_frame(
                            "tool.launched",
                            &ToolLaunchedEvent {
                                tool_id: tool_id.clone(),
                                display_name,
                                message: success_message.clone(),
                            },
                        ) {
                            self.broadcast_control(frame);
                        }
                        if let Some((cid, req_id)) = reply_to {
                            self.send_reply_to(
                                cid,
                                ReplyEnvelope::ok(
                                    req_id,
                                    serde_json::json!({
                                        "toolId": tool_id,
                                        "message": success_message,
                                    }),
                                ),
                            );
                        }
                    }
                    Err(err) => {
                        if let Some((cid, req_id)) = reply_to {
                            self.send_reply_to(
                                cid,
                                ReplyEnvelope::err(req_id, err.code(), err.message()),
                            );
                        } else {
                            let msg = err.message();
                            log_runner_diagnostic(
                                &self.config.identity,
                                &format!("Tray launch of '{tool_id}' failed ({}): {msg}", err.code()),
                            );
                            self.notify_tray_failure(&tool_id, &display_name, err.code(), &msg);
                        }
                    }
                }
            }
            ActorMsg::ShellOpenCompleted {
                reply_to,
                success_message,
                result,
            } => {
                match result {
                    Ok(()) => {
                        if let Some((cid, req_id)) = reply_to {
                            self.send_reply_to(
                                cid,
                                ReplyEnvelope::ok(
                                    req_id,
                                    serde_json::json!({ "message": success_message }),
                                ),
                            );
                        }
                    }
                    Err(err) => {
                        if let Some((cid, req_id)) = reply_to {
                            let code = match err {
                                LaunchError::UacCancelled => "uac_cancelled",
                                LaunchError::UntrustedElevationPath(_) => {
                                    "untrusted_elevation_path"
                                }
                                LaunchError::Failed(_) => "shell_open_failed",
                            };
                            self.send_reply_to(
                                cid,
                                ReplyEnvelope::err(req_id, code, err.message()),
                            );
                        } else {
                            let msg = err.message();
                            log_runner_diagnostic(
                                &self.config.identity,
                                &format!("Tray shell open failed ({}): {msg}", err.code()),
                            );
                            self.notify_tray_failure(
                                "tools_folder",
                                "Tools Folder",
                                err.code(),
                                &msg,
                            );
                        }
                    }
                }
            }
            ActorMsg::RunFinished {
                run_id,
                exit_code,
                timed_out,
                cancelled,
                duration_ms,
            } => {
                let effective_cancelled = if let Some(active) = self.active_runs.get_mut(&run_id) {
                    let was_cancelling = active.state == RunLifecycleState::Cancelling;
                    active.state = RunLifecycleState::Completed;
                    cancelled || was_cancelling
                } else {
                    cancelled
                };
                if let Ok(frame) = encode_event_frame(
                    "run.exit",
                    &RunExitEvent {
                        run_id: run_id.clone(),
                        exit_code,
                        timed_out,
                        cancelled: effective_cancelled,
                        duration_ms,
                    },
                ) {
                    self.broadcast_frame(OutboundFrame::StreamExit {
                        run_id: run_id.clone(),
                        frame,
                    });
                }
                self.active_runs.remove(&run_id);
            }
            ActorMsg::AcquireFinished {
                exit_code,
                timed_out,
                cancelled,
                installed,
                message,
            } => {
                self.active_acquire = None;
                self.rescan_catalog();
                if let Ok(frame) = encode_event_frame(
                    "acquire.exit",
                    &AcquireExitEvent {
                        exit_code,
                        timed_out,
                        cancelled,
                        installed,
                        message,
                    },
                ) {
                    self.broadcast_frame(OutboundFrame::StreamExit {
                        run_id: "__acquire__".to_string(),
                        frame,
                    });
                }
                if let Some(reason) = self.shutdown_state.on_acquire_finished() {
                    self.begin_quit(reason);
                }
            }
            ActorMsg::InspectCompleted {
                reply_to: (cid, req_id),
                session_id,
                job_id,
                result,
            } => {
                if let Some(jobs) = self.active_inspect_sessions.get_mut(&session_id) {
                    jobs.retain(|j| j.job_id != job_id);
                    if jobs.is_empty() {
                        self.active_inspect_sessions.remove(&session_id);
                    }
                }
                match result {
                    Ok(reply) => self.send_reply_to(cid, ReplyEnvelope::ok(req_id, reply)),
                    Err((code, msg)) => {
                        self.send_reply_to(cid, ReplyEnvelope::err(req_id, code, msg))
                    }
                }
            }
            ActorMsg::KillCompleted {
                reply_to: (cid, req_id),
                result,
            } => match result {
                Ok(reply) => self.send_reply_to(cid, ReplyEnvelope::ok(req_id, reply)),
                Err((code, msg)) => self.send_reply_to(cid, ReplyEnvelope::err(req_id, code, msg)),
            },
            ActorMsg::TrustChecked { generation, tools, restart } => {
                if generation != self.trust_generation {
                    return;
                }
                for (id, verdict) in tools {
                    if let Some(tool) = self.snapshot.tools.iter_mut().find(|tool| tool.id == id) {
                        tool.elevation = verdict;
                    }
                }
                self.snapshot.restart_as_administrator = restart;
                self.broadcast_catalog();
            }
        }
    }

    fn check_trust(&mut self) {
        self.trust_generation += 1;
        let generation = self.trust_generation;
        let is_elevated = self.config.identity.is_elevated;
        let uses_custom_folder = allow_custom_tools_directory(is_elevated)
            && !self.settings.current().custom_tools_directory.trim().is_empty();
        let tools: Vec<CatalogTool> = self
            .snapshot
            .tools
            .iter()
            .filter(|tool| tool.is_installed)
            .map(|tool| CatalogTool {
                id: tool.id.clone(),
                display_name: tool.display_name.clone(),
                path: tool.full_executable_path.clone(),
            })
            .collect();
        let tx = self.tx.clone();
        let spawned = std::thread::Builder::new().name("syshub-trust".to_string()).spawn(move || {
            let (tools, restart) = check_catalog(&tools, uses_custom_folder, is_elevated);
            let _ = tx.send(ActorMsg::TrustChecked { generation, tools, restart });
        });
        if let Err(e) = spawned {
            log_runner_diagnostic(&self.config.identity, &format!("Trust check spawn failed: {e}"));
        }
    }

    fn handle_tray_event(&mut self, ev: TrayEvent) {
        match ev {
            TrayEvent::OpenUi => {
                if let Err(err) = self.ensure_ui_open(None) {
                    log_runner_diagnostic(&self.config.identity, &format!("Tray OpenUi failed: {err}"));
                }
            }
            TrayEvent::LaunchPinned(tool_id) => {
                self.launch_tool_async(None, &tool_id, None, "", false);
            }
            TrayEvent::OpenToolsFolder => {
                self.shell_open_async(None, "tools_folder", None);
            }
            TrayEvent::ExitRequested => {
                self.begin_quit("tray_exit");
            }
            TrayEvent::SystemShutdown => {
                self.begin_quit("system_shutdown");
            }
        }
    }

    fn handle_monitor_event(&mut self, ev: MonitorEvent) {
        match ev {
            MonitorEvent::Hardware(hw) => {
                self.last_hardware = Some(hw.clone());
                if let Ok(frame) = encode_event_frame("monitor.hardware", &hw) {
                    self.broadcast_control(frame);
                }
            }
            MonitorEvent::Processes(p) => {
                if let Ok(frame) = encode_event_frame("monitor.processes", &p) {
                    self.broadcast_frame(OutboundFrame::MonitorProcesses(frame));
                }
            }
            MonitorEvent::Endpoints(ep) => {
                if let Ok(frame) = encode_event_frame("monitor.endpoints", &ep) {
                    self.broadcast_frame(OutboundFrame::MonitorEndpoints(frame));
                }
            }
            MonitorEvent::Status(st) => {
                if let Ok(frame) = encode_event_frame("monitor.status", &st) {
                    self.broadcast_control(frame);
                }
            }
        }
    }

    fn handle_pipe_event(&mut self, ev: PipeServerEvent) {
        match ev {
            PipeServerEvent::Connected {
                client_id,
                client_pid,
                handle,
            } => {
                self.clients.insert(
                    client_id,
                    ConnectedClient {
                        pid: client_pid,
                        role: ClientRole::Unauthenticated,
                        handle,
                    },
                );
            }
            PipeServerEvent::Disconnected { client_id } => {
                if let Ok(mut sc) = self.stream_clients.lock() {
                    sc.remove(&client_id);
                }
                let removed = self.clients.remove(&client_id);
                if let Some(c) = removed {
                    let was_active_ui = match self.ui_state {
                        UiLifecycleState::Connected {
                            pid,
                            client_id: cid,
                        } if cid == client_id => {
                            self.ui_state = UiLifecycleState::Reconnecting {
                                pid,
                                since: Instant::now(),
                            };
                            self.ui_hwnd = 0;
                            true
                        }
                        UiLifecycleState::AwaitingReady {
                            pid,
                            client_id: cid,
                            since,
                        } if cid == client_id => {
                            self.ui_state = UiLifecycleState::Launching { pid, since };
                            self.ui_hwnd = 0;
                            true
                        }
                        _ => false,
                    };
                    let has_other_active_client = self.clients.values().any(|other| {
                        matches!(other.role, ClientRole::Ui | ClientRole::NoUiClient)
                    });
                    if was_active_ui
                        || (matches!(c.role, ClientRole::Ui | ClientRole::NoUiClient)
                            && !has_other_active_client)
                    {
                        self.monitor.stop();
                        self.cancel_all_runs();
                        self.cancel_all_inspect_sessions();
                    }
                }
            }
            PipeServerEvent::Request {
                client_id,
                envelope,
            } => {
                if let Some(reply) = self.dispatch_request(client_id, envelope) {
                    self.send_reply_to(client_id, reply);
                }
            }
        }
    }

    fn dispatch_request(&mut self, client_id: u64, env: InboundEnvelope) -> Option<ReplyEnvelope> {
        let id = env.id;

        if env.msg_type == "hello" {
            return Some(self.handle_hello(client_id, id, env.data));
        }

        let Some(role) = self.clients.get(&client_id).map(|c| c.role) else {
            return Some(ReplyEnvelope::err(
                id,
                "disconnected",
                "Client is not connected.",
            ));
        };

        if role == ClientRole::Unauthenticated {
            return Some(ReplyEnvelope::err(
                id,
                "unauthenticated",
                "Send hello before other requests.",
            ));
        }

        if self.is_quitting() && env.msg_type != "app.quit" {
            return Some(ReplyEnvelope::err(
                id,
                "quitting",
                "Runner is shutting down.",
            ));
        }

        let is_full_role = matches!(role, ClientRole::Ui | ClientRole::NoUiClient);
        match env.msg_type.as_str() {
            "ui.open" => {
                let req: UiOpenRequest = serde_json::from_value(env.data).unwrap_or_default();
                if let Some(err) = reject_opt_nul("target", req.target.as_deref()) {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                Some(match self.ensure_ui_open(req.target.as_deref()) {
                    Ok(()) => ReplyEnvelope::ok_empty(id),
                    Err(e) => ReplyEnvelope::err(id, "ui_open_failed", e),
                })
            }
            "app.quit" => {
                self.begin_quit("ipc_quit");
                Some(ReplyEnvelope::ok_empty(id))
            }
            _ if !is_full_role => Some(ReplyEnvelope::err(
                id,
                "forbidden",
                format!("Request '{}' requires ui role.", env.msg_type),
            )),
            "ui.ready" => {
                let req: UiReadyRequest = serde_json::from_value(env.data).unwrap_or_default();
                if let Some(h) = req.hwnd {
                    self.ui_hwnd = h as isize;
                }
                match self.ui_state {
                    UiLifecycleState::Launching { pid, .. }
                    | UiLifecycleState::AwaitingReady { pid, .. }
                    | UiLifecycleState::Reconnecting { pid, .. }
                    | UiLifecycleState::Connected { pid, .. } => {
                        self.ui_state = UiLifecycleState::Connected { pid, client_id };
                    }
                    _ => {}
                }
                if let Some(target) = self.pending_open_target.take() {
                    if let UiLifecycleState::Connected { pid, client_id: cid } = self.ui_state {
                        self.send_ui_activate(pid, cid, Some(target));
                    } else if let Some(client) = self.clients.get(&client_id)
                        && let Ok(frame) = encode_event_frame(
                            "ui.activate",
                            &UiActivateEvent {
                                target: Some(target),
                            },
                        )
                    {
                        client.handle.send_control(frame);
                    }
                }
                Some(ReplyEnvelope::ok_empty(id))
            }
            "ui.closing" => {
                let req: UiClosingRequest = serde_json::from_value(env.data).unwrap_or_default();
                if let Some(err) = reject_opt_nul("reason", req.reason.as_deref()) {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                if let UiLifecycleState::Connected { pid, .. }
                | UiLifecycleState::Launching { pid, .. }
                | UiLifecycleState::AwaitingReady { pid, .. }
                | UiLifecycleState::Reconnecting { pid, .. } = self.ui_state
                {
                    self.ui_state = UiLifecycleState::Closing {
                        pid,
                        reopen: false,
                        since: Instant::now(),
                    };
                }
                self.ui_hwnd = 0;
                self.monitor.stop();
                self.cancel_all_runs();
                self.cancel_all_inspect_sessions();
                Some(ReplyEnvelope::ok_empty(id))
            }
            "settings.patch" => {
                let patch: SettingsPatchRequest = match serde_json::from_value(env.data) {
                    Ok(p) => p,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid patch: {e}"),
                        ));
                    }
                };
                if let Err(err) = patch.validate() {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                Some(match self.mutate_settings(|s| s.patch(&patch)) {
                    Ok(updated) => ReplyEnvelope::ok(id, updated),
                    Err(e) => ReplyEnvelope::err(id, "settings_error", e),
                })
            }
            "pin.set" => {
                let req: PinSetRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid pin.set: {e}"),
                        ));
                    }
                };
                if let Some(err) = reject_nul("toolId", &req.tool_id) {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                if req.tool_id.trim().is_empty() {
                    return Some(ReplyEnvelope::err(
                        id,
                        "bad_request",
                        "Field 'toolId' must not be empty.",
                    ));
                }
                Some(
                    match self.mutate_settings(|s| s.set_pinned(&req.tool_id, req.pinned)) {
                        Ok(updated) => ReplyEnvelope::ok(id, updated),
                        Err(e) => ReplyEnvelope::err(id, "settings_error", e),
                    },
                )
            }
            "tools.rescan" => {
                self.rescan_catalog();
                Some(ReplyEnvelope::ok(id, self.snapshot.clone()))
            }
            "tool.launch" => {
                let req: ToolLaunchRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid tool.launch: {e}"),
                        ));
                    }
                };
                if let Some(err) = reject_nul("toolId", &req.tool_id)
                    .or_else(|| reject_nul("arguments", &req.arguments))
                {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                self.launch_tool_async(
                    Some((client_id, id)),
                    &req.tool_id,
                    req.elevated,
                    &req.arguments,
                    req.force_terminal,
                );
                None
            }
            "shell.open" => {
                let req: ShellOpenRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid shell.open: {e}"),
                        ));
                    }
                };
                if let Some(err) = reject_nul("target", &req.target)
                    .or_else(|| reject_opt_nul("toolId", req.tool_id.as_deref()))
                {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                self.shell_open_async(Some((client_id, id)), &req.target, req.tool_id.as_deref());
                None
            }
            "run.start" => {
                let req: RunStartRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid run.start: {e}"),
                        ));
                    }
                };
                if let Some(err) = reject_nul("toolId", &req.tool_id)
                    .or_else(|| reject_nul("arguments", &req.arguments))
                {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                Some(match self.start_inline_run(req) {
                    Ok(run_id) => ReplyEnvelope::ok(id, serde_json::json!({ "runId": run_id })),
                    Err((code, msg)) => ReplyEnvelope::err(id, code, msg),
                })
            }
            "run.cancel" => {
                let req: RunCancelRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid run.cancel: {e}"),
                        ));
                    }
                };
                if let Some(err) = reject_nul("runId", &req.run_id) {
                    return Some(ReplyEnvelope::err(id, "bad_request", err));
                }
                let found = self.cancel_run(&req.run_id);
                Some(ReplyEnvelope::ok(
                    id,
                    serde_json::json!({ "cancelled": found }),
                ))
            }
            "monitor.set" => {
                let req: MonitorSetRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid monitor.set: {e}"),
                        ));
                    }
                };
                self.reload_settings();
                self.monitor.set_mode(req.effective_mode(), req.paused);
                Some(ReplyEnvelope::ok_empty(id))
            }
            "monitor.refresh" => {
                self.monitor.refresh_now();
                Some(ReplyEnvelope::ok_empty(id))
            }
            "monitor.inspect" => {
                let req: MonitorInspectRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid monitor.inspect: {e}"),
                        ));
                    }
                };
                if let Err((code, msg)) = self.start_process_inspect((client_id, id), req) {
                    return Some(ReplyEnvelope::err(id, code, msg));
                }
                None
            }
            "monitor.inspect.cancel" => {
                let req: MonitorInspectCancelRequest = if env.data.is_null() {
                    MonitorInspectCancelRequest::default()
                } else {
                    match serde_json::from_value(env.data) {
                        Ok(r) => r,
                        Err(e) => {
                            return Some(ReplyEnvelope::err(
                                id,
                                "bad_request",
                                format!("Invalid monitor.inspect.cancel: {e}"),
                            ));
                        }
                    }
                };
                let cancelled = match req.session_id {
                    Some(sid) => self.cancel_inspect_session(sid),
                    None => self.cancel_all_inspect_sessions(),
                };
                Some(ReplyEnvelope::ok(
                    id,
                    serde_json::json!({ "cancelled": cancelled }),
                ))
            }
            "monitor.kill" => {
                let req: MonitorKillRequest = match serde_json::from_value(env.data) {
                    Ok(r) => r,
                    Err(e) => {
                        return Some(ReplyEnvelope::err(
                            id,
                            "bad_request",
                            format!("Invalid monitor.kill: {e}"),
                        ));
                    }
                };
                if let Err((code, msg)) = self.start_process_kill((client_id, id), req) {
                    return Some(ReplyEnvelope::err(id, code, msg));
                }
                None
            }
            "acquire.start" => {
                let req: AcquireStartRequest = if env.data.is_null() {
                    AcquireStartRequest::default()
                } else {
                    match serde_json::from_value(env.data) {
                        Ok(r) => r,
                        Err(e) => {
                            return Some(ReplyEnvelope::err(
                                id,
                                "bad_request",
                                format!("Invalid acquire.start: {e}"),
                            ));
                        }
                    }
                };
                Some(match self.start_acquire(req) {
                    Ok(()) => ReplyEnvelope::ok_empty(id),
                    Err((code, msg)) => ReplyEnvelope::err(id, code, msg),
                })
            }
            "acquire.cancel" => {
                let cancelled = if let Some(sig) = self.active_acquire.as_ref() {
                    sig.cancel();
                    true
                } else {
                    false
                };
                Some(ReplyEnvelope::ok(
                    id,
                    serde_json::json!({ "cancelled": cancelled }),
                ))
            }
            other => Some(ReplyEnvelope::err(
                id,
                "unknown_type",
                format!("Unknown request '{other}'."),
            )),
        }
    }

    fn handle_hello(
        &mut self,
        client_id: u64,
        req_id: u64,
        data: serde_json::Value,
    ) -> ReplyEnvelope {
        let req: HelloRequest = match serde_json::from_value(data) {
            Ok(r) => r,
            Err(e) => {
                return ReplyEnvelope::err(req_id, "bad_request", format!("Invalid hello: {e}"));
            }
        };
        if let Some(err) = reject_nul("role", &req.role) {
            return ReplyEnvelope::err(req_id, "bad_request", err);
        }
        if let Some(v) = req.protocol_version
            && v != PROTOCOL_VERSION
        {
            return ReplyEnvelope::err(
                req_id,
                "protocol_mismatch",
                format!("Unsupported protocol version {v}; expected {PROTOCOL_VERSION}."),
            );
        }

        let Some((client_pid, client_handle)) = self
            .clients
            .get(&client_id)
            .map(|c| (c.pid, c.handle.clone()))
        else {
            return ReplyEnvelope::err(req_id, "disconnected", "Client missing.");
        };

        let assigned_role = match req.role.as_str() {
            "ui" => {
                if self.expected_ui_pid() != Some(client_pid) {
                    return ReplyEnvelope::err(
                        req_id,
                        "unauthorized_role",
                        "Role 'ui' is restricted to the Runner-spawned SysHub.UI.exe process.",
                    );
                }
                match self.ui_state {
                    UiLifecycleState::Launching { pid, since }
                    | UiLifecycleState::AwaitingReady { pid, since, .. }
                        if pid == client_pid =>
                    {
                        self.ui_state = UiLifecycleState::AwaitingReady {
                            pid: client_pid,
                            client_id,
                            since,
                        };
                    }
                    UiLifecycleState::Connected { pid, .. }
                    | UiLifecycleState::Reconnecting { pid, .. }
                        if pid == client_pid =>
                    {
                        self.ui_state = UiLifecycleState::Connected {
                            pid: client_pid,
                            client_id,
                        };
                    }
                    _ => {}
                }
                ClientRole::Ui
            }
            "activator" => ClientRole::Activator,
            "client" if self.config.no_ui => ClientRole::NoUiClient,
            other => {
                return ReplyEnvelope::err(
                    req_id,
                    "unauthorized_role",
                    format!("Role '{other}' is not permitted."),
                );
            }
        };

        if let Some(c) = self.clients.get_mut(&client_id) {
            c.role = assigned_role;
        }
        client_handle.mark_authenticated();
        let include_state = matches!(assigned_role, ClientRole::Ui | ClientRole::NoUiClient);
        if include_state && let Ok(mut sc) = self.stream_clients.lock() {
            sc.insert(client_id, client_handle);
        }

        let reply_data = HelloReply {
            protocol_version: PROTOCOL_VERSION,
            runner_pid: unsafe { GetCurrentProcessId() },
            role: req.role,
            is_elevated: self.config.identity.is_elevated,
            settings: if include_state {
                Some(self.settings.current().clone())
            } else {
                None
            },
            catalog: if include_state {
                Some(self.snapshot.clone())
            } else {
                None
            },
            hardware: if include_state {
                self.last_hardware.clone()
            } else {
                None
            },
            acquire_active: if include_state {
                Some(self.active_acquire.is_some())
            } else {
                None
            },
        };
        ReplyEnvelope::ok(req_id, reply_data)
    }

    fn send_ui_activate(&self, ui_pid: u32, client_id: u64, target: Option<String>) {
        unsafe {
            AllowSetForegroundWindow(ui_pid);
        }
        if let Some(client) = self.clients.get(&client_id)
            && let Ok(frame) = encode_event_frame("ui.activate", &UiActivateEvent { target })
        {
            client.handle.send_control(frame);
        }
    }

    fn ensure_ui_open(&mut self, target: Option<&str>) -> Result<(), String> {
        if self.is_quitting() {
            return Err("Runner is quitting.".to_string());
        }
        self.shutdown_state.on_ui_reopened();

        match self.ui_state {
            UiLifecycleState::Connected { pid, client_id } => {
                self.send_ui_activate(pid, client_id, target.map(str::to_string));
                return Ok(());
            }
            UiLifecycleState::Launching { pid, since }
            | UiLifecycleState::AwaitingReady { pid, since, .. } => {
                if since.elapsed() < UI_STARTING_TIMEOUT {
                    if let Some(t) = target {
                        self.pending_open_target = Some(t.to_string());
                    }
                    return Ok(());
                }
                log_runner_diagnostic(
                    &self.config.identity,
                    &format!("UI PID {pid} timed out starting; terminating and respawning."),
                );
                self.supervisor.terminate_ui();
                self.ui_state = UiLifecycleState::Absent;
                self.ui_hwnd = 0;
            }
            UiLifecycleState::Reconnecting { pid, since } => {
                if since.elapsed() < UI_RECONNECT_TIMEOUT {
                    if let Some(t) = target {
                        self.pending_open_target = Some(t.to_string());
                    }
                    return Ok(());
                }
                log_runner_diagnostic(
                    &self.config.identity,
                    &format!("UI PID {pid} did not reconnect within timeout; respawning."),
                );
                self.supervisor.terminate_ui();
                self.ui_state = UiLifecycleState::Absent;
                self.ui_hwnd = 0;
            }
            UiLifecycleState::Closing { pid, since, .. } => {
                if since.elapsed() < UI_CLOSING_TIMEOUT {
                    if let Some(t) = target {
                        self.pending_open_target = Some(t.to_string());
                    }
                    self.ui_state = UiLifecycleState::Closing {
                        pid,
                        reopen: true,
                        since,
                    };
                    return Ok(());
                }
                log_runner_diagnostic(
                    &self.config.identity,
                    &format!("UI PID {pid} timed out closing; terminating and respawning."),
                );
                self.supervisor.terminate_ui();
                self.ui_state = UiLifecycleState::Absent;
                self.ui_hwnd = 0;
            }
            UiLifecycleState::Absent => {}
        }

        if self.config.no_ui {
            if let Ok(frame) = encode_event_frame(
                "ui.activate",
                &UiActivateEvent {
                    target: target.map(str::to_string),
                },
            ) {
                self.broadcast_control(frame);
            }
            return Ok(());
        }

        let effective_target = target
            .map(str::to_string)
            .or_else(|| self.pending_open_target.take());
        self.ui_state = Self::launch_ui(
            &self.supervisor,
            &self.config,
            &self.tx,
            effective_target.as_deref(),
        )
        .inspect_err(|_| self.on_ui_gone(true))?;
        Ok(())
    }

    fn launch_ui(
        supervisor: &Supervisor,
        config: &RunnerConfig,
        tx: &mpsc::Sender<ActorMsg>,
        target: Option<&str>,
    ) -> Result<UiLifecycleState, String> {
        let ui_exe = Self::resolve_ui_exe(config)?;
        let runner_pid = unsafe { GetCurrentProcessId() };
        let mut args = format!(
            "--pipe {} --runner-pid {runner_pid}",
            quote_windows_arg(&config.identity.pipe_name())
        );
        if let Some(t) = target
            && !t.is_empty()
        {
            args.push_str(" --open-target ");
            args.push_str(&quote_windows_arg(t));
        }
        if let Some(demo) = &config.headless_demo_args {
            for a in demo {
                args.push(' ');
                args.push_str(&quote_windows_arg(a));
            }
        }

        let spawned = supervisor.spawn_ui(&ui_exe, &args)?;
        let pid = spawned.pid;
        let since = Instant::now();

        let tx_exit = tx.clone();
        let proc_h = spawned.process_handle;
        let _ = std::thread::Builder::new()
            .name(format!("syshub-ui-wait-{pid}"))
            .spawn(move || {
                unsafe {
                    WaitForSingleObject(proc_h.raw(), INFINITE);
                }
                let _ = tx_exit.send(ActorMsg::UiProcessExited {
                    pid,
                    _process: proc_h,
                });
            });

        Ok(UiLifecycleState::Launching { pid, since })
    }

    fn resolve_ui_exe(config: &RunnerConfig) -> Result<PathBuf, String> {
        if let Some(ov) = &config.ui_exe_override {
            return Ok(ov.clone());
        }
        let exe = std::env::current_exe().map_err(|e| format!("current_exe: {e}"))?;
        let dir = exe
            .parent()
            .ok_or_else(|| "Runner exe has no parent directory".to_string())?;
        let candidate = dir.join("SysHub.UI.exe");
        if candidate.is_file() {
            Ok(candidate)
        } else {
            Err(format!("SysHub.UI.exe not found at {}", candidate.display()))
        }
    }

    fn handle_ui_exited(&mut self, pid: u32) {
        if self.expected_ui_pid() != Some(pid) {
            return;
        }

        let prev = self.ui_state;
        self.ui_state = UiLifecycleState::Absent;
        self.ui_hwnd = 0;
        self.monitor.stop();
        self.cancel_all_runs();
        self.cancel_all_inspect_sessions();

        if self.is_quitting() {
            return;
        }

        if self.config.headless_demo_args.is_some() {
            self.begin_quit("headless_demo_done");
            return;
        }

        match prev {
            UiLifecycleState::Closing { reopen: true, .. } => {
                let target = self.pending_open_target.take();
                if let Err(err) = self.ensure_ui_open(target.as_deref()) {
                    log_runner_diagnostic(&self.config.identity, &format!("UI reopen failed: {err}"));
                }
            }
            UiLifecycleState::Closing { reopen: false, .. } => {
                self.on_ui_gone(self.settings.current().minimize_to_tray);
            }
            UiLifecycleState::Launching { .. }
            | UiLifecycleState::AwaitingReady { .. }
            | UiLifecycleState::Connected { .. }
            | UiLifecycleState::Reconnecting { .. } => {
                self.pending_open_target = None;
                self.on_ui_gone(true);
            }
            UiLifecycleState::Absent => {}
        }
    }

    fn on_ui_gone(&mut self, stay_in_tray: bool) {
        if let Some(reason) = self.shutdown_state.on_ui_closed(UiClosed {
            stay_in_tray,
            no_tray: self.config.no_tray,
            acquire_active: self.active_acquire.is_some(),
        }) {
            self.begin_quit(reason);
        }
    }

    fn begin_quit(&mut self, reason: &str) {
        if self.is_quitting() {
            return;
        }
        self.shutdown_state = RunnerShutdownState::Quitting {
            deadline: Instant::now() + QUIT_UI_GRACE_PERIOD,
        };
        self.monitor.stop();
        self.cancel_all_runs();
        self.cancel_all_inspect_sessions();

        if let Ok(frame) = encode_event_frame(
            "app.quitting",
            &AppQuittingEvent {
                reason: reason.to_string(),
            },
        ) {
            self.broadcast_control(frame);
        }
    }

    fn launch_tool_async(
        &mut self,
        reply_to: Option<(u64, u64)>,
        tool_id: &str,
        elevated: Option<bool>,
        arguments: &str,
        force_terminal: bool,
    ) {
        self.reload_settings();
        let is_elev = self.config.identity.is_elevated;
        let settings_clone = self.settings.current().clone();
        let mut rescanned = false;

        let prepared = prepare_tool_launch_with_retry(
            tool_id,
            &mut self.snapshot,
            &settings_clone,
            is_elev,
            elevated,
            arguments,
            force_terminal,
            || {
                rescanned = true;
                discover(&settings_clone, is_elev)
            },
        );

        if rescanned {
            self.tray
                .update_pinned(build_pinned_menu(&self.snapshot, self.settings.current()));
            self.push_monitor_config();
            self.broadcast_catalog();
            self.check_trust();
        }

        match prepared {
            Ok(prep) => {
                let tx = self.tx.clone();
                let tid = prep.tool_id;
                let dname = prep.display_name;
                let msg = prep.success_message;
                let hwnd = self.ui_hwnd;
                if let Err(e) = spawn_shell_execute_async(
                    hwnd,
                    prep.file,
                    prep.parameters,
                    prep.working_dir,
                    prep.verb,
                    None,
                    move |result| {
                        let _ = tx.send(ActorMsg::LaunchCompleted {
                            reply_to,
                            tool_id: tid,
                            display_name: dname,
                            success_message: msg,
                            result,
                        });
                    },
                ) {
                    if let Some((cid, req_id)) = reply_to {
                        self.send_reply_to(cid, ReplyEnvelope::err(req_id, "launch_failed", e));
                    } else {
                        log_runner_diagnostic(
                            &self.config.identity,
                            &format!("Tray launch spawn for '{tool_id}' failed: {e}"),
                        );
                        let display_name = self
                            .snapshot
                            .find_tool(tool_id)
                            .map_or(tool_id, |t| t.display_name.as_str())
                            .to_string();
                        self.notify_tray_failure(tool_id, &display_name, "launch_failed", &e);
                    }
                }
            }
            Err(err) => {
                if let Some((cid, req_id)) = reply_to {
                    self.send_reply_to(cid, ReplyEnvelope::err(req_id, err.code(), err.message()));
                } else {
                    let msg = err.message();
                    log_runner_diagnostic(
                        &self.config.identity,
                        &format!(
                            "Tray launch prep for '{tool_id}' failed ({}): {msg}",
                            err.code()
                        ),
                    );
                    let display_name = self
                        .snapshot
                        .find_tool(tool_id)
                        .map_or(tool_id, |t| t.display_name.as_str())
                        .to_string();
                    self.notify_tray_failure(tool_id, &display_name, err.code(), &msg);
                }
            }
        }
    }

    fn shell_open_async(
        &mut self,
        reply_to: Option<(u64, u64)>,
        target: &str,
        tool_id: Option<&str>,
    ) {
        match prepare_shell_open_named(target, tool_id, &self.snapshot) {
            Ok(prep) => {
                let tx = self.tx.clone();
                let msg = prep.success_message;
                let hwnd = self.ui_hwnd;
                if let Err(e) = spawn_shell_execute_async(
                    hwnd,
                    prep.primary_file,
                    prep.primary_params,
                    prep.working_dir,
                    None,
                    prep.fallback_file,
                    move |result| {
                        let _ = tx.send(ActorMsg::ShellOpenCompleted {
                            reply_to,
                            success_message: msg,
                            result,
                        });
                    },
                ) {
                    if let Some((cid, req_id)) = reply_to {
                        self.send_reply_to(
                            cid,
                            ReplyEnvelope::err(req_id, "shell_open_failed", e),
                        );
                    } else {
                        log_runner_diagnostic(
                            &self.config.identity,
                            &format!("Tray shell.open '{target}' spawn failed: {e}"),
                        );
                        self.notify_tray_failure(
                            target,
                            "Tools Folder",
                            "shell_open_failed",
                            &e,
                        );
                    }
                }
            }
            Err(err) => {
                if let Some((cid, req_id)) = reply_to {
                    self.send_reply_to(cid, ReplyEnvelope::err(req_id, "shell_open_failed", err));
                } else {
                    log_runner_diagnostic(
                        &self.config.identity,
                        &format!("Tray shell.open '{target}' failed: {err}"),
                    );
                    self.notify_tray_failure(
                        target,
                        "Tools Folder",
                        "shell_open_failed",
                        &err,
                    );
                }
            }
        }
    }

    fn notify_tray_failure(
        &self,
        tool_id: &str,
        display_name: &str,
        error_code: &str,
        message: &str,
    ) {
        if self.config.no_tray {
            return;
        }
        let window_open = matches!(self.ui_state, UiLifecycleState::Connected { .. })
            || (self.config.no_ui
                && self
                    .clients
                    .values()
                    .any(|c| matches!(c.role, ClientRole::NoUiClient)));
        if window_open {
            if let Ok(frame) = encode_event_frame(
                "tool.launch_failed",
                &ToolLaunchFailedEvent {
                    tool_id: tool_id.to_string(),
                    display_name: display_name.to_string(),
                    error_code: error_code.to_string(),
                    message: message.to_string(),
                },
            ) {
                self.broadcast_control(frame);
            }
            return;
        }
        let title = if tool_id == "tools_folder" {
            "Could not open tools folder".to_string()
        } else {
            format!("Could not start {display_name}")
        };
        self.tray.notify_error(&title, message);
    }

    fn start_inline_run(&mut self, req: RunStartRequest) -> Result<String, (&'static str, String)> {
        let run_id = match req.run_id {
            None => format!("run-{}", RUN_SEQ.fetch_add(1, Ordering::Relaxed)),
            Some(ref s) if s.is_empty() => {
                format!("run-{}", RUN_SEQ.fetch_add(1, Ordering::Relaxed))
            }
            Some(s) => {
                if !is_valid_run_id(&s) {
                    return Err((
                        "bad_request",
                        "Invalid runId: must be 1..=64 ASCII letters, digits, '_' or '-'."
                            .to_string(),
                    ));
                }
                s
            }
        };

        if self.active_runs.contains_key(&run_id) {
            return Err((
                "busy",
                format!("Run '{run_id}' is already active; cancel or wait for exit first."),
            ));
        }

        self.reload_settings();

        let mut tool = self.snapshot.find_tool(&req.tool_id).cloned();
        if tool
            .as_ref()
            .map(|t| !t.is_installed || !Path::new(&t.full_executable_path).is_file())
            .unwrap_or(true)
        {
            self.rescan_catalog();
            tool = self.snapshot.find_tool(&req.tool_id).cloned();
        }

        let tool = tool.ok_or_else(|| ("run_failed", format!("Unknown tool '{}'.", req.tool_id)))?;
        if tool.is_gui {
            return Err((
                "bad_request",
                format!(
                    "{} is a GUI utility and cannot run inline; use Launch instead.",
                    tool.display_name
                ),
            ));
        }

        let exe_path = PathBuf::from(&tool.full_executable_path);
        if !exe_path.is_file() {
            return Err((
                "run_failed",
                format!("Executable not found: {}", exe_path.display()),
            ));
        }

        let expanded = expand_env_vars(&req.arguments);
        let auto_accept_eula = self.settings.current().auto_accept_eula;
        if !auto_accept_eula
            && !tool.skip_eula
            && !expanded.to_ascii_lowercase().contains("accepteula")
            && !is_tool_eula_accepted(&tool.id, &tool.display_name)
        {
            return Err((
                "eula_required",
                format!(
                    "Auto-accept EULA is turned off and {} has not been accepted yet. Accept its EULA first or enable Auto-Accept EULA in Settings.",
                    tool.display_name
                ),
            ));
        }

        let cancel = CancelSignal::new().map_err(|e| ("run_failed", e))?;
        self.active_runs.insert(
            run_id.clone(),
            ActiveRun {
                cancel: cancel.clone(),
                state: RunLifecycleState::Running,
            },
        );

        let effective_args = build_arguments(&expanded, auto_accept_eula, tool.skip_eula);

        let _ = self.mutate_settings(|s| s.record_recent(&tool.id));

        // RegJump spawns regedit.exe and immediately exits; running it inside `cli_root`
        // would kill Regedit 2 seconds later. Launch RegJump detached outside `cli_root`!
        if tool.id.eq_ignore_ascii_case("regjump") && !has_help_token(&expanded) {
            let tx = self.tx.clone();
            let stream_clients = Arc::clone(&self.stream_clients);
            let rid = run_id.clone();
            let hwnd = self.ui_hwnd;
            let exe_path = path_to_start(&exe_path).map_err(|e| {
                self.active_runs.remove(&run_id);
                ("run_failed", e)
            })?;
            let cwd = exe_path.parent().map(Path::to_path_buf);
            let start = Instant::now();
            let file_str = exe_path.to_string_lossy().into_owned();
            if let Err(e) = spawn_shell_execute_async(
                hwnd,
                file_str,
                effective_args,
                cwd,
                None,
                None,
                move |res| {
                    let (stream, text, exit_code, was_cancelled) = match res {
                        Ok(()) => (
                            "stdout",
                            "Launched RegJump detached (Registry Editor will remain open).\n"
                                .to_string(),
                            0,
                            false,
                        ),
                        Err(LaunchError::UacCancelled) => (
                            "stderr",
                            format!("{}\n", LaunchError::UacCancelled.message()),
                            -1,
                            true,
                        ),
                        Err(err) => ("stderr", format!("{}\n", err.message()), -1, false),
                    };
                    if let Ok(frame) = encode_event_frame(
                        "run.output",
                        &RunOutputEvent {
                            run_id: rid.clone(),
                            seq: 1,
                            stream: stream.to_string(),
                            text,
                        },
                    ) {
                        push_stream_to_all(&stream_clients, &rid, &frame, &cancel);
                    }
                    let _ = tx.send(ActorMsg::RunFinished {
                        run_id: rid,
                        exit_code,
                        timed_out: false,
                        cancelled: was_cancelled,
                        duration_ms: start.elapsed().as_millis() as u64,
                    });
                },
            ) {
                self.active_runs.remove(&run_id);
                return Err(("run_failed", e));
            }
            return Ok(run_id);
        }

        let cwd = std::env::var_os("USERPROFILE").map(PathBuf::from);
        let cli_root = self.supervisor.cli_root();
        let tx = self.tx.clone();
        let stream_clients = Arc::clone(&self.stream_clients);
        let rid = run_id.clone();

        std::thread::Builder::new()
            .name("syshub-inline-run".to_string())
            .spawn(move || {
                let seq = Arc::new(AtomicU64::new(0));
                let seq_cb = Arc::clone(&seq);
                let clients_cb = Arc::clone(&stream_clients);
                let cancel_cb = cancel.clone();
                let rid_cb = rid.clone();

                // Arbitrary inline runs have NO timeout (tools like procdump legitimately wait).
                let res = run_streaming_with_root(
                    &cli_root,
                    &exe_path,
                    &effective_args,
                    cwd.as_deref(),
                    None,
                    &cancel,
                    move |stream, text| {
                        let next_seq = seq_cb.fetch_add(1, Ordering::Relaxed) + 1;
                        if let Ok(frame) = encode_event_frame(
                            "run.output",
                            &RunOutputEvent {
                                run_id: rid_cb.clone(),
                                seq: next_seq,
                                stream: stream.as_str().to_string(),
                                text,
                            },
                        ) {
                            push_stream_to_all(&clients_cb, &rid_cb, &frame, &cancel_cb);
                        }
                    },
                );

                match res {
                    Ok(r) => {
                        let _ = tx.send(ActorMsg::RunFinished {
                            run_id: rid,
                            exit_code: r.exit_code,
                            timed_out: r.timed_out,
                            cancelled: r.cancelled,
                            duration_ms: r.duration_ms,
                        });
                    }
                    Err(err) => {
                        let next_seq = seq.fetch_add(1, Ordering::Relaxed) + 1;
                        if let Ok(frame) = encode_event_frame(
                            "run.output",
                            &RunOutputEvent {
                                run_id: rid.clone(),
                                seq: next_seq,
                                stream: "stderr".to_string(),
                                text: format!("Execution error: {err}\n"),
                            },
                        ) {
                            push_stream_to_all(&stream_clients, &rid, &frame, &cancel);
                        }
                        let _ = tx.send(ActorMsg::RunFinished {
                            run_id: rid,
                            exit_code: -1,
                            timed_out: false,
                            cancelled: false,
                            duration_ms: 0,
                        });
                    }
                }
            })
            .map_err(|e| {
                self.active_runs.remove(&run_id);
                ("run_failed", format!("Failed to spawn run thread: {e}"))
            })?;

        Ok(run_id)
    }

    fn cancel_run(&mut self, run_id: &str) -> bool {
        for client in self.clients.values() {
            client.handle.purge_stream_run(run_id);
        }
        if let Some(active) = self.active_runs.get_mut(run_id) {
            if active.state == RunLifecycleState::Running {
                active.state = RunLifecycleState::Cancelling;
                active.cancel.cancel();
            }
            true
        } else {
            false
        }
    }

    fn cancel_all_runs(&mut self) {
        let keys: Vec<String> = self.active_runs.keys().cloned().collect();
        for k in keys {
            self.cancel_run(&k);
        }
    }

    fn start_process_inspect(
        &mut self,
        reply_to: (u64, u64),
        req: MonitorInspectRequest,
    ) -> Result<(), (&'static str, String)> {
        if req.session_id == 0 {
            return Err((
                "bad_request",
                "Field 'sessionId' must be greater than 0.".to_string(),
            ));
        }
        if req.pid == 0 {
            return Err((
                "invalid_pid",
                "Cannot inspect Idle process (PID 0).".to_string(),
            ));
        }
        let facets = parse_inspect_facets(req.facets.as_deref()).map_err(|e| ("bad_request", e))?;
        let max_rows = req
            .max_handle_rows
            .unwrap_or(MAX_HANDLE_ROWS)
            .clamp(1, MAX_HANDLE_ROWS);

        let cancel = CancelSignal::new().map_err(|e| ("error", e))?;
        let job_id = INSPECT_JOB_SEQ.fetch_add(1, Ordering::Relaxed);

        self.active_inspect_sessions
            .entry(req.session_id)
            .or_default()
            .push(ActiveInspectJob {
                job_id,
                cancel: cancel.clone(),
            });

        self.reload_settings();
        let tools = InspectToolsConfig::from_discovery(
            &self.snapshot,
            self.settings.current().auto_accept_eula,
        );
        let cli_root = self.supervisor.cli_root();
        let runner_pid = unsafe { GetCurrentProcessId() };
        let ui_pid = self.expected_ui_pid();
        let tx = self.tx.clone();
        let session_id = req.session_id;
        let target = InspectTarget {
            pid: req.pid,
            generation: req.generation,
            runner_pid,
            ui_pid,
        };

        std::thread::Builder::new()
            .name(format!("syshub-inspect-{session_id}-{job_id}"))
            .spawn(move || {
                let result = run_process_inspect(
                    &cli_root,
                    &cancel,
                    &tools,
                    session_id,
                    target,
                    &facets,
                    max_rows,
                );
                let _ = tx.send(ActorMsg::InspectCompleted {
                    reply_to,
                    session_id,
                    job_id,
                    result: result.map(Box::new),
                });
            })
            .map_err(|e| {
                if let Some(jobs) = self.active_inspect_sessions.get_mut(&session_id) {
                    jobs.retain(|j| j.job_id != job_id);
                    if jobs.is_empty() {
                        self.active_inspect_sessions.remove(&session_id);
                    }
                }
                ("error", format!("Failed to spawn inspect thread: {e}"))
            })?;

        Ok(())
    }

    fn cancel_inspect_session(&mut self, session_id: u64) -> bool {
        if let Some(jobs) = self.active_inspect_sessions.remove(&session_id) {
            for j in jobs {
                j.cancel.cancel();
            }
            true
        } else {
            false
        }
    }

    fn cancel_all_inspect_sessions(&mut self) -> bool {
        if self.active_inspect_sessions.is_empty() {
            return false;
        }
        for (_, jobs) in self.active_inspect_sessions.drain() {
            for j in jobs {
                j.cancel.cancel();
            }
        }
        true
    }

    fn start_process_kill(
        &mut self,
        reply_to: (u64, u64),
        req: MonitorKillRequest,
    ) -> Result<(), (&'static str, String)> {
        if !req.confirmed {
            return Err((
                "bad_request",
                "Process termination requires confirmed=true.".to_string(),
            ));
        }
        if req.pid == 0 {
            return Err((
                "invalid_pid",
                "Cannot terminate Idle process (PID 0).".to_string(),
            ));
        }
        let runner_pid = unsafe { GetCurrentProcessId() };
        let ui_pid = self.expected_ui_pid();
        let mut protected_descendants = vec![runner_pid];
        if let Some(u) = ui_pid {
            protected_descendants.push(u);
        }
        if req.pid == 4
            || req.pid == runner_pid
            || ui_pid == Some(req.pid)
            || (req.tree && is_self_or_ancestor_pid_of_any(req.pid, &protected_descendants))
        {
            return Err((
                "protected_pid",
                format!(
                    "Refusing to terminate protected system or SysHub process (PID {}).",
                    req.pid
                ),
            ));
        }

        let cancel = CancelSignal::new().map_err(|e| ("kill_failed", e))?;
        self.reload_settings();
        let tools = InspectToolsConfig::from_discovery(
            &self.snapshot,
            self.settings.current().auto_accept_eula,
        );
        let cli_root = self.supervisor.cli_root();
        let tx = self.tx.clone();
        let pid = req.pid;
        let creation_time = req.creation_time;
        let tree = req.tree;

        std::thread::Builder::new()
            .name(format!("syshub-kill-{pid}"))
            .spawn(move || {
                let target = KillTarget {
                    pid,
                    creation_time: creation_time.as_deref(),
                    tree,
                    runner_pid,
                    ui_pid,
                };
                let result = run_process_kill(&cli_root, &cancel, &tools, target);
                let _ = tx.send(ActorMsg::KillCompleted { reply_to, result });
            })
            .map_err(|e| ("kill_failed", format!("Failed to spawn kill thread: {e}")))?;

        Ok(())
    }

    fn start_acquire(&mut self, req: AcquireStartRequest) -> Result<(), (&'static str, String)> {
        let Some(edition) = AcquireEdition::try_parse(&req.edition) else {
            return Err((
                "bad_request",
                format!(
                    "Invalid edition '{}' (expected auto, store, or portable).",
                    req.edition
                ),
            ));
        };
        if self.active_acquire.is_some() {
            return Err((
                "busy",
                "A Sysinternals installation or update is already in progress.".to_string(),
            ));
        }
        let cancel = CancelSignal::new().map_err(|e| ("acquire_failed", e))?;
        self.active_acquire = Some(cancel.clone());

        let opts = AcquireOptions {
            edition,
            upgrade: req.upgrade,
            interactive: false,
            is_elevated: self.config.identity.is_elevated,
        };
        let settings_clone = self.settings.current().clone();
        let cli_root = self.supervisor.cli_root();
        let tx = self.tx.clone();
        let stream_clients = Arc::clone(&self.stream_clients);

        std::thread::Builder::new()
            .name("syshub-acquire".to_string())
            .spawn(move || {
                let seq = Arc::new(AtomicU64::new(0));
                let seq_cb = Arc::clone(&seq);
                let clients_cb = Arc::clone(&stream_clients);
                let cancel_cb = cancel.clone();
                let outcome = run_acquire(
                    &cli_root,
                    &settings_clone,
                    &opts,
                    &cancel,
                    move |stream, text| {
                        let next_seq = seq_cb.fetch_add(1, Ordering::Relaxed) + 1;
                        if let Ok(frame) = encode_event_frame(
                            "acquire.output",
                            &AcquireOutputEvent {
                                seq: next_seq,
                                stream: stream.as_str().to_string(),
                                text,
                            },
                        ) {
                            push_stream_to_all(&clients_cb, "__acquire__", &frame, &cancel_cb);
                        }
                    },
                );
                let _ = tx.send(ActorMsg::AcquireFinished {
                    exit_code: outcome.exit_code,
                    timed_out: outcome.timed_out,
                    cancelled: outcome.cancelled,
                    installed: outcome.installed,
                    message: outcome.message,
                });
            })
            .map_err(|e| {
                self.active_acquire = None;
                ("acquire_failed", format!("Failed to spawn acquire thread: {e}"))
            })?;

        Ok(())
    }

    fn mutate_settings(
        &mut self,
        op: impl FnOnce(&mut SettingsStore) -> Result<HubSettings, String>,
    ) -> Result<HubSettings, String> {
        let prev = self.settings.current().clone();
        let updated = self.settings.mutate(op)?;
        self.publish_settings(&prev, &updated);
        Ok(updated)
    }

    fn reload_settings(&mut self) {
        let prev = self.settings.current().clone();
        if let Ok(updated) = self.settings.mutate(SettingsStore::reload)
            && updated != prev
        {
            self.publish_settings(&prev, &updated);
        }
    }

    fn publish_settings(&mut self, prev: &HubSettings, updated: &HubSettings) {
        if updated.custom_tools_directory != prev.custom_tools_directory {
            self.rescan_catalog();
        } else {
            if updated.auto_accept_eula != prev.auto_accept_eula {
                self.push_monitor_config();
            }
            if updated.pinned_tool_ids != prev.pinned_tool_ids {
                self.sync_pins_into_snapshot();
                self.tray
                    .update_pinned(build_pinned_menu(&self.snapshot, updated));
            }
        }
        self.broadcast_settings();
    }

    fn rescan_catalog(&mut self) {
        self.snapshot = discover(self.settings.current(), self.config.identity.is_elevated);
        self.last_hardware = None;
        self.tray
            .update_pinned(build_pinned_menu(&self.snapshot, self.settings.current()));
        self.push_monitor_config();
        self.broadcast_catalog();
        self.check_trust();
    }

    fn sync_pins_into_snapshot(&mut self) {
        let cur = self.settings.current();
        for tool in &mut self.snapshot.tools {
            tool.is_pinned = cur.is_pinned(&tool.id);
        }
    }

    fn push_monitor_config(&self) {
        let cfg = build_monitor_config(&self.snapshot, self.settings.current().auto_accept_eula);
        self.monitor.update_config(cfg);
    }

    fn broadcast_settings(&self) {
        if let Ok(frame) = encode_settings_changed(self.settings.current()) {
            self.broadcast_control(frame);
        }
    }

    fn broadcast_catalog(&self) {
        if let Ok(frame) = encode_event_frame("catalog.changed", &self.snapshot) {
            self.broadcast_control(frame);
        }
    }

    fn broadcast_control(&self, frame: String) {
        self.broadcast_frame(OutboundFrame::Control(frame));
    }

    fn broadcast_frame(&self, frame: OutboundFrame) {
        for client in self.clients.values() {
            if matches!(client.role, ClientRole::Ui | ClientRole::NoUiClient) {
                client.handle.send_frame(frame.clone());
            }
        }
    }
}

fn push_stream_to_all(
    stream_clients: &Arc<Mutex<HashMap<u64, PipeClientHandle>>>,
    run_id: &str,
    frame: &str,
    cancel: &CancelSignal,
) {
    let handles: Vec<PipeClientHandle> = stream_clients
        .lock()
        .map(|m| m.values().cloned().collect())
        .unwrap_or_default();
    for h in handles {
        h.send_stream_blocking(run_id, frame.to_string(), cancel);
    }
}

fn build_monitor_config(snapshot: &DiscoverySnapshot, auto_accept_eula: bool) -> MonitorToolConfig {
    let pslist = snapshot.resolve_tool_exe("pslist");
    let tcpvcon = snapshot.resolve_tool_exe("tcpvcon");
    let psinfo = snapshot.resolve_tool_exe("PsInfo");
    config_from_tool_paths(
        pslist.as_deref(),
        tcpvcon.as_deref(),
        psinfo.as_deref(),
        auto_accept_eula,
    )
}

fn reject_nul(field: &str, value: &str) -> Option<String> {
    if value.contains('\0') {
        Some(format!("Field '{field}' must not contain embedded NUL bytes."))
    } else {
        None
    }
}

fn reject_opt_nul(field: &str, value: Option<&str>) -> Option<String> {
    value.and_then(|v| reject_nul(field, v))
}

fn is_valid_run_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 64
        && id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
}

pub fn build_pinned_menu(
    snapshot: &DiscoverySnapshot,
    settings: &HubSettings,
) -> Vec<PinnedMenuItem> {
    let mut items = Vec::new();
    for pinned_id in &settings.pinned_tool_ids {
        if let Some(t) = snapshot.find_tool(pinned_id)
            && t.is_installed
            && !items
                .iter()
                .any(|x: &PinnedMenuItem| x.tool_id.eq_ignore_ascii_case(&t.id))
        {
            items.push(PinnedMenuItem {
                tool_id: t.id.clone(),
                display_name: t.display_name.clone(),
            });
            if items.len() >= MAX_PINNED_TRAY_ITEMS {
                break;
            }
        }
    }
    items
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::settings::SettingsPatch;
    use windows_sys::Win32::System::Threading::{OpenProcess, PROCESS_QUERY_LIMITED_INFORMATION};

    fn open_process(pid: u32) -> Option<OwnedHandle> {
        OwnedHandle::new(unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) })
    }

    #[test]
    fn ui_close_with_active_acquire_defers_quit_until_acquire_finishes_or_ui_reopens() {
        let idle = UiClosed {
            stay_in_tray: false,
            no_tray: false,
            acquire_active: false,
        };
        let installing = UiClosed {
            acquire_active: true,
            ..idle
        };

        let mut state = RunnerShutdownState::Running;
        assert_eq!(state.on_ui_closed(installing), None);
        assert_eq!(state, RunnerShutdownState::QuitAfterAcquire);
        assert_eq!(state.on_acquire_finished(), Some("acquire_completed"));

        state.on_ui_reopened();
        assert_eq!(state, RunnerShutdownState::Running);
        assert_eq!(state.on_acquire_finished(), None);

        let mut immediate = RunnerShutdownState::Running;
        assert_eq!(immediate.on_ui_closed(idle), Some("ui_closed"));

        let mut tray = RunnerShutdownState::Running;
        for closed in [installing, idle] {
            let closed = UiClosed {
                stay_in_tray: true,
                ..closed
            };
            assert_eq!(tray.on_ui_closed(closed), None);
            assert_eq!(tray, RunnerShutdownState::Running);
        }

        let mut quitting = RunnerShutdownState::Quitting {
            deadline: Instant::now() + QUIT_UI_GRACE_PERIOD,
        };
        assert_eq!(quitting.on_ui_closed(installing), None);
        assert!(quitting.is_quitting());
    }

    #[test]
    fn ui_close_with_no_tray_quits_even_when_minimize_to_tray_is_on() {
        let closed = UiClosed {
            stay_in_tray: true,
            no_tray: true,
            acquire_active: false,
        };
        let mut idle = RunnerShutdownState::Running;
        assert_eq!(idle.on_ui_closed(closed), Some("ui_closed"));

        let mut installing = RunnerShutdownState::Running;
        let closed = UiClosed {
            acquire_active: true,
            ..closed
        };
        assert_eq!(installing.on_ui_closed(closed), None);
        assert_eq!(installing, RunnerShutdownState::QuitAfterAcquire);
    }

    #[test]
    fn losing_the_ui_quits_only_a_runner_without_a_tray_icon() {
        let identity =
            RunnerIdentity::current(Some(format!("ui-gone-{}", std::process::id()))).unwrap();
        let data_dir = identity.app_data_dir();
        let (mut actor, mut pipe_server, _rx) = start_runner_actor(RunnerConfig {
            identity,
            no_ui: false,
            no_tray: true,
            initial_open_target: None,
            headless_demo_args: None,
            ui_exe_override: Some(data_dir.join("missing.exe")),
        })
        .unwrap();
        let quits_at_start = actor.is_quitting();

        let (pid, client_id, since) = (1, 1, Instant::now());
        let closed = UiLifecycleState::Closing {
            pid,
            reopen: false,
            since,
        };
        let lost = [
            UiLifecycleState::Launching { pid, since },
            UiLifecycleState::AwaitingReady {
                pid,
                client_id,
                since,
            },
            UiLifecycleState::Connected { pid, client_id },
            UiLifecycleState::Reconnecting { pid, since },
            // The reopen fails, because the exe is missing.
            UiLifecycleState::Closing {
                pid,
                reopen: true,
                since,
            },
        ];
        let mut wrong = Vec::new();
        // The icon was left out at the start, so clearing `no_tray` here shows none.
        for (minimize_to_tray, no_tray, quits_when_closed, quits_when_lost) in [
            (false, false, true, false),
            (true, false, false, false),
            (false, true, true, true),
            (true, true, true, true),
        ] {
            actor.config.no_tray = no_tray;
            let patch = SettingsPatch {
                minimize_to_tray: Some(minimize_to_tray),
                ..Default::default()
            };
            actor.mutate_settings(|s| s.patch(&patch)).unwrap();

            let exits = lost.map(|state| (state, quits_when_lost));
            for (ui_state, quits) in [(closed, quits_when_closed)].into_iter().chain(exits) {
                for installing in [false, true] {
                    actor.shutdown_state = RunnerShutdownState::Running;
                    actor.active_acquire = installing.then(|| CancelSignal::new().unwrap());
                    actor.ui_state = ui_state;
                    actor.handle_msg(ActorMsg::UiProcessExited {
                        pid,
                        _process: open_process(std::process::id()).unwrap(),
                    });

                    let waits = actor.shutdown_state == RunnerShutdownState::QuitAfterAcquire;
                    if (actor.is_quitting(), waits) != (quits && !installing, quits && installing) {
                        wrong.push((ui_state, minimize_to_tray, no_tray, installing));
                    }
                }
            }
        }

        shutdown_runner_actor(&mut actor, &mut pipe_server);
        let _ = std::fs::remove_dir_all(data_dir);
        assert!(quits_at_start, "the first launch of a missing UI");
        assert!(
            wrong.is_empty(),
            "(ui_state, minimize_to_tray, no_tray, installing) with a wrong end: {wrong:#?}"
        );
    }

    #[test]
    fn failed_tray_launch_notifies_open_window_and_skips_when_no_tray() {
        let identity =
            RunnerIdentity::current(Some(format!("tray-fail-{}", std::process::id()))).unwrap();
        let data_dir = identity.app_data_dir();
        let pipe_name = identity.pipe_name();
        let (mut actor, mut pipe_server, rx) = start_runner_actor(RunnerConfig {
            identity,
            no_ui: true,
            no_tray: true,
            initial_open_target: None,
            headless_demo_args: None,
            ui_exe_override: None,
        })
        .unwrap();

        let mut client = crate::pipe::PipeClientConnection::connect(&pipe_name, 2000).unwrap();
        let hello = serde_json::json!({
            "id": 1,
            "type": "hello",
            "data": { "role": "client", "protocolVersion": PROTOCOL_VERSION }
        });
        client.send_json_line(&hello, 1500).unwrap();

        let deadline = Instant::now() + Duration::from_secs(3);
        while Instant::now() < deadline {
            while let Ok(msg) = rx.try_recv() {
                actor.handle_msg(msg);
            }
            if actor
                .clients
                .values()
                .any(|c| matches!(c.role, ClientRole::NoUiClient))
            {
                break;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        let reply = client.read_json_line(1500).unwrap();
        assert_eq!(reply["ok"], true);

        actor.handle_msg(ActorMsg::Tray(TrayEvent::LaunchPinned(
            "nonexistent-tool".to_string(),
        )));
        let mut saw_failure_event = false;
        while let Ok(frame) = client.read_json_line(150) {
            if frame.get("type").and_then(|v| v.as_str()) == Some("tool.launch_failed") {
                saw_failure_event = true;
            }
        }
        assert!(
            !saw_failure_event,
            "must not emit tool.launch_failed when no_tray is true"
        );
        assert_eq!(
            actor.tray.diagnostics().notify_count.load(Ordering::SeqCst),
            0
        );

        actor.config.no_tray = false;
        actor.handle_msg(ActorMsg::Tray(TrayEvent::LaunchPinned(
            "nonexistent-tool".to_string(),
        )));
        let deadline = Instant::now() + Duration::from_secs(2);
        let ev = loop {
            if let Ok(frame) = client.read_json_line(150)
                && frame.get("type").and_then(|v| v.as_str()) == Some("tool.launch_failed")
            {
                break frame;
            }
            assert!(
                Instant::now() < deadline,
                "timed out waiting for tool.launch_failed"
            );
        };
        assert_eq!(ev["type"], "tool.launch_failed");
        assert_eq!(ev["data"]["toolId"], "nonexistent-tool");
        assert_eq!(ev["data"]["errorCode"], "launch_failed");
        assert_eq!(
            actor.tray.diagnostics().notify_count.load(Ordering::SeqCst),
            0
        );

        drop(client);
        shutdown_runner_actor(&mut actor, &mut pipe_server);
        let _ = std::fs::remove_dir_all(data_dir);
    }

    #[test]
    fn overrun_fires_while_slow_work_still_runs_and_never_for_fast_work() {
        let (overran, wait_for_overrun) = mpsc::channel();
        let released_by_overrun = run_with_limit(
            Duration::from_millis(10),
            move || overran.send(()).unwrap(),
            || wait_for_overrun.recv_timeout(Duration::from_secs(10)).is_ok(),
        );
        assert_eq!(released_by_overrun, Ok(true));

        let limit = Duration::from_secs(10);
        let start = Instant::now();
        assert_eq!(
            run_with_limit(limit, || panic!("work was fast"), || 7),
            Ok(7)
        );
        assert!(start.elapsed() < limit, "fast work waited for the limit");
    }

    #[test]
    fn dead_ui_keeps_its_process_id_until_its_exit_is_handled() {
        let config = RunnerConfig {
            identity: RunnerIdentity::current(Some("ui-pid-test".into())).unwrap(),
            no_ui: false,
            no_tray: true,
            initial_open_target: None,
            headless_demo_args: None,
            ui_exe_override: Some(crate::launch::resolve_cmd_exe()),
        };
        let supervisor = Supervisor::new().unwrap();
        let (tx, rx) = mpsc::channel();
        let Ok(UiLifecycleState::Launching { pid, .. }) =
            ActorState::launch_ui(&supervisor, &config, &tx, None)
        else {
            panic!("no UI process");
        };

        supervisor.terminate_ui();
        let _exit = rx.recv_timeout(Duration::from_secs(10)).unwrap();
        std::thread::sleep(Duration::from_millis(500));

        assert!(open_process(pid).is_some(), "the ID of the dead UI is free");
    }
}
