use std::collections::HashMap;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::{Duration, Instant};

use windows_sys::Win32::System::Threading::{GetCurrentProcessId, INFINITE, WaitForSingleObject};
use windows_sys::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;

use crate::acquire::{AcquireEdition, AcquireOptions, run_acquire};
use crate::discovery::{DiscoverySnapshot, discover};
use crate::inspect::{
    InspectTarget, InspectToolsConfig, MAX_HANDLE_ROWS, parse_inspect_facets, run_process_inspect,
    run_process_kill,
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
    AcquireExitEvent, AcquireOutputEvent, AcquireStartRequest, AppQuittingEvent, EventEnvelope,
    HelloReply, HelloRequest, InboundEnvelope, MonitorInspectCancelRequest, MonitorInspectReply,
    MonitorInspectRequest, MonitorKillReply, MonitorKillRequest, MonitorSetRequest, OutboundFrame,
    PROTOCOL_VERSION, PinSetRequest, ReplyEnvelope, RunCancelRequest, RunExitEvent, RunOutputEvent,
    RunStartRequest, SettingsPatchRequest, ShellOpenRequest, ToolLaunchRequest, ToolLaunchedEvent,
    UiActivateEvent, UiClosingRequest, UiOpenRequest, UiReadyRequest, encode_event, encode_reply,
};
use crate::settings::{HubSettings, SettingsStore};
use crate::supervise::{CancelSignal, Supervisor, run_streaming_with_root};
use crate::tray::{MAX_PINNED_TRAY_ITEMS, PinnedMenuItem, TrayEvent, TrayHost};
use crate::win32::{RunnerIdentity, append_safe_log_line, is_self_or_ancestor_pid_of_any};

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

impl RunnerShutdownState {
    fn is_quitting(self) -> bool {
        matches!(self, Self::Quitting { .. })
    }

    fn on_ui_closed(
        &mut self,
        minimize_to_tray: bool,
        acquire_active: bool,
    ) -> Option<&'static str> {
        if self.is_quitting() || minimize_to_tray {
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
    let settings_store = SettingsStore::open(&config.identity);
    let snapshot = discover(settings_store.current(), config.identity.is_elevated);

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
        build_pinned_menu(&snapshot, settings_store.current()),
        tray_tx,
    )?;
    forward_channel(tray_rx, tx.clone(), ActorMsg::Tray, "syshub-fwd-tray")?;

    let (mon_tx, mon_rx) = mpsc::channel::<MonitorEvent>();
    let initial_mon_cfg =
        build_monitor_config(&snapshot, settings_store.current().auto_accept_eula);
    let monitor = MonitorEngine::start(supervisor.cli_root(), initial_mon_cfg, mon_tx)?;
    forward_channel(mon_rx, tx.clone(), ActorMsg::Monitor, "syshub-fwd-mon")?;

    let initial_open_target = config.initial_open_target.clone();
    let mut actor = ActorState {
        config,
        tx,
        supervisor,
        settings_store,
        snapshot,
        monitor,
        tray,
        clients: HashMap::new(),
        stream_clients: Arc::new(Mutex::new(HashMap::new())),
        ui_state: UiLifecycleState::Absent,
        ui_hwnd: 0,
        pending_open_target: initial_open_target.clone(),
        last_hardware: None,
        active_runs: HashMap::new(),
        active_inspect_sessions: HashMap::new(),
        active_acquire: None,
        shutdown_state: RunnerShutdownState::Running,
    };

    if !actor.config.no_ui {
        actor.pending_open_target = None;
        if let Err(err) = actor.ensure_ui_open(initial_open_target.as_deref()) {
            log_runner_diagnostic(
                &actor.config.identity,
                &format!("Initial UI launch failed: {err}"),
            );
        }
    }

    Ok((actor, pipe_server, rx))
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
    settings_store: SettingsStore,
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
            ActorMsg::UiProcessExited { pid } => self.handle_ui_exited(pid),
            ActorMsg::LaunchCompleted {
                reply_to,
                tool_id,
                display_name,
                success_message,
                result,
            } => {
                match result {
                    Ok(()) => {
                        let _ = self.settings_store.record_recent(&tool_id);
                        self.broadcast_settings();
                        if let Ok(frame) = encode_event(&EventEnvelope::new(
                            "tool.launched",
                            ToolLaunchedEvent {
                                tool_id: tool_id.clone(),
                                display_name,
                                message: success_message.clone(),
                            },
                        )) {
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
                            log_runner_diagnostic(
                                &self.config.identity,
                                &format!(
                                    "Tray launch of '{tool_id}' failed ({}): {}",
                                    err.code(),
                                    err.message()
                                ),
                            );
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
                            log_runner_diagnostic(
                                &self.config.identity,
                                &format!(
                                    "Tray shell open failed ({}): {}",
                                    err.code(),
                                    err.message()
                                ),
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
                if let Ok(frame) = encode_event(&EventEnvelope::new(
                    "run.exit",
                    RunExitEvent {
                        run_id: run_id.clone(),
                        exit_code,
                        timed_out,
                        cancelled: effective_cancelled,
                        duration_ms,
                    },
                )) {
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
                if let Ok(frame) = encode_event(&EventEnvelope::new(
                    "acquire.exit",
                    AcquireExitEvent {
                        exit_code,
                        timed_out,
                        cancelled,
                        installed,
                        message,
                    },
                )) {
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
                if let Ok(frame) = encode_event(&EventEnvelope::new("monitor.hardware", hw)) {
                    self.broadcast_control(frame);
                }
            }
            MonitorEvent::Processes(p) => {
                if let Ok(frame) = encode_event(&EventEnvelope::new("monitor.processes", p)) {
                    self.broadcast_frame(OutboundFrame::MonitorProcesses(frame));
                }
            }
            MonitorEvent::Endpoints(ep) => {
                if let Ok(frame) = encode_event(&EventEnvelope::new("monitor.endpoints", ep)) {
                    self.broadcast_frame(OutboundFrame::MonitorEndpoints(frame));
                }
            }
            MonitorEvent::Status(st) => {
                if let Ok(frame) = encode_event(&EventEnvelope::new("monitor.status", st)) {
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
                        && let Ok(frame) = encode_event(&EventEnvelope::new(
                            "ui.activate",
                            UiActivateEvent {
                                target: Some(target),
                            },
                        ))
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
                let prev_custom_dir = self.settings_store.current().custom_tools_directory.clone();
                let prev_eula = self.settings_store.current().auto_accept_eula;
                Some(match self.settings_store.patch(&patch) {
                    Ok(updated) => {
                        let custom_changed = updated.custom_tools_directory != prev_custom_dir;
                        let eula_changed = updated.auto_accept_eula != prev_eula;
                        if custom_changed {
                            self.rescan_catalog();
                        } else if eula_changed {
                            self.push_monitor_config();
                        }
                        if patch.pinned_tool_ids.is_some() {
                            self.sync_pins_into_snapshot();
                            self.tray.update_pinned(build_pinned_menu(
                                &self.snapshot,
                                self.settings_store.current(),
                            ));
                        }
                        self.broadcast_settings();
                        ReplyEnvelope::ok(id, updated)
                    }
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
                Some(match self.settings_store.set_pinned(&req.tool_id, req.pinned) {
                    Ok(updated) => {
                        self.sync_pins_into_snapshot();
                        self.tray.update_pinned(build_pinned_menu(
                            &self.snapshot,
                            self.settings_store.current(),
                        ));
                        self.broadcast_settings();
                        ReplyEnvelope::ok(id, updated)
                    }
                    Err(e) => ReplyEnvelope::err(id, "settings_error", e),
                })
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
                Some(self.settings_store.current().clone())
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
            && let Ok(frame) = encode_event(&EventEnvelope::new(
                "ui.activate",
                UiActivateEvent { target },
            ))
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
            if let Ok(frame) = encode_event(&EventEnvelope::new(
                "ui.activate",
                UiActivateEvent {
                    target: target.map(str::to_string),
                },
            )) {
                self.broadcast_control(frame);
            }
            return Ok(());
        }

        let effective_target = target
            .map(str::to_string)
            .or_else(|| self.pending_open_target.take());

        let ui_exe = self.resolve_ui_exe()?;
        let runner_pid = unsafe { GetCurrentProcessId() };
        let mut args = format!(
            "--pipe {} --runner-pid {runner_pid}",
            quote_windows_arg(&self.config.identity.pipe_name())
        );
        if let Some(t) = effective_target.as_deref()
            && !t.is_empty()
        {
            args.push_str(" --open-target ");
            args.push_str(&quote_windows_arg(t));
        }
        if let Some(demo) = &self.config.headless_demo_args {
            for a in demo {
                args.push(' ');
                args.push_str(&quote_windows_arg(a));
            }
        }

        let spawned = self.supervisor.spawn_ui(&ui_exe, &args)?;
        let pid = spawned.pid;
        self.ui_state = UiLifecycleState::Launching {
            pid,
            since: Instant::now(),
        };

        let tx_exit = self.tx.clone();
        let proc_h = spawned.process_handle;
        let _ = std::thread::Builder::new()
            .name(format!("syshub-ui-wait-{pid}"))
            .spawn(move || {
                unsafe {
                    WaitForSingleObject(proc_h.raw(), INFINITE);
                }
                let _ = tx_exit.send(ActorMsg::UiProcessExited { pid });
            });

        Ok(())
    }

    fn resolve_ui_exe(&self) -> Result<PathBuf, String> {
        if let Some(ov) = &self.config.ui_exe_override {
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
                if let Some(reason) = self.shutdown_state.on_ui_closed(
                    self.settings_store.current().minimize_to_tray,
                    self.active_acquire.is_some(),
                ) {
                    self.begin_quit(reason);
                }
            }
            UiLifecycleState::Launching { .. }
            | UiLifecycleState::AwaitingReady { .. }
            | UiLifecycleState::Connected { .. }
            | UiLifecycleState::Reconnecting { .. } => {
                self.pending_open_target = None;
            }
            UiLifecycleState::Absent => {}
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

        if let Ok(frame) = encode_event(&EventEnvelope::new(
            "app.quitting",
            AppQuittingEvent {
                reason: reason.to_string(),
            },
        )) {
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
        let is_elev = self.config.identity.is_elevated;
        let settings_clone = self.settings_store.current().clone();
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
            self.tray.update_pinned(build_pinned_menu(
                &self.snapshot,
                self.settings_store.current(),
            ));
            self.push_monitor_config();
            self.broadcast_catalog();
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
                    }
                }
            }
            Err(err) => {
                if let Some((cid, req_id)) = reply_to {
                    self.send_reply_to(cid, ReplyEnvelope::err(req_id, err.code(), err.message()));
                } else {
                    log_runner_diagnostic(
                        &self.config.identity,
                        &format!(
                            "Tray launch prep for '{tool_id}' failed ({}): {}",
                            err.code(),
                            err.message()
                        ),
                    );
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
                }
            }
        }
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
        let auto_accept_eula = self.settings_store.current().auto_accept_eula;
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

        let _ = self.settings_store.record_recent(&tool.id);
        self.broadcast_settings();

        // RegJump spawns regedit.exe and immediately exits; running it inside `cli_root`
        // would kill Regedit 2 seconds later. Launch RegJump detached outside `cli_root`!
        if tool.id.eq_ignore_ascii_case("regjump") && !has_help_token(&expanded) {
            let tx = self.tx.clone();
            let stream_clients = Arc::clone(&self.stream_clients);
            let rid = run_id.clone();
            let hwnd = self.ui_hwnd;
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
                    if let Ok(frame) = encode_event(&EventEnvelope::new(
                        "run.output",
                        RunOutputEvent {
                            run_id: rid.clone(),
                            seq: 1,
                            stream: stream.to_string(),
                            text,
                        },
                    )) {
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
                        if let Ok(frame) = encode_event(&EventEnvelope::new(
                            "run.output",
                            RunOutputEvent {
                                run_id: rid_cb.clone(),
                                seq: next_seq,
                                stream: stream.as_str().to_string(),
                                text,
                            },
                        )) {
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
                        if let Ok(frame) = encode_event(&EventEnvelope::new(
                            "run.output",
                            RunOutputEvent {
                                run_id: rid.clone(),
                                seq: next_seq,
                                stream: "stderr".to_string(),
                                text: format!("Execution error: {err}\n"),
                            },
                        )) {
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

        let tools = InspectToolsConfig::from_discovery(
            &self.snapshot,
            self.settings_store.current().auto_accept_eula,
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
        let tools = InspectToolsConfig::from_discovery(
            &self.snapshot,
            self.settings_store.current().auto_accept_eula,
        );
        let cli_root = self.supervisor.cli_root();
        let tx = self.tx.clone();
        let pid = req.pid;
        let tree = req.tree;

        std::thread::Builder::new()
            .name(format!("syshub-kill-{pid}"))
            .spawn(move || {
                let result =
                    run_process_kill(&cli_root, &cancel, &tools, pid, tree, runner_pid, ui_pid);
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
        let settings_clone = self.settings_store.current().clone();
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
                        if let Ok(frame) = encode_event(&EventEnvelope::new(
                            "acquire.output",
                            AcquireOutputEvent {
                                seq: next_seq,
                                stream: stream.as_str().to_string(),
                                text,
                            },
                        )) {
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

    fn rescan_catalog(&mut self) {
        self.snapshot = discover(
            self.settings_store.current(),
            self.config.identity.is_elevated,
        );
        self.last_hardware = None;
        self.tray.update_pinned(build_pinned_menu(
            &self.snapshot,
            self.settings_store.current(),
        ));
        self.push_monitor_config();
        self.broadcast_catalog();
    }

    fn sync_pins_into_snapshot(&mut self) {
        let cur = self.settings_store.current();
        for tool in &mut self.snapshot.tools {
            tool.is_pinned = cur.is_pinned(&tool.id);
        }
    }

    fn push_monitor_config(&self) {
        let cfg = build_monitor_config(
            &self.snapshot,
            self.settings_store.current().auto_accept_eula,
        );
        self.monitor.update_config(cfg);
    }

    fn broadcast_settings(&self) {
        if let Ok(frame) = encode_event(&EventEnvelope::new(
            "settings.changed",
            self.settings_store.current(),
        )) {
            self.broadcast_control(frame);
        }
    }

    fn broadcast_catalog(&self) {
        if let Ok(frame) = encode_event(&EventEnvelope::new("catalog.changed", &self.snapshot)) {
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

    #[test]
    fn ui_close_with_active_acquire_defers_quit_until_acquire_finishes_or_ui_reopens() {
        let mut state = RunnerShutdownState::Running;
        assert_eq!(state.on_ui_closed(false, true), None);
        assert_eq!(state, RunnerShutdownState::QuitAfterAcquire);
        assert_eq!(state.on_acquire_finished(), Some("acquire_completed"));

        state.on_ui_reopened();
        assert_eq!(state, RunnerShutdownState::Running);
        assert_eq!(state.on_acquire_finished(), None);

        let mut immediate = RunnerShutdownState::Running;
        assert_eq!(immediate.on_ui_closed(false, false), Some("ui_closed"));

        let mut tray = RunnerShutdownState::Running;
        assert_eq!(tray.on_ui_closed(true, true), None);
        assert_eq!(tray, RunnerShutdownState::Running);
        assert_eq!(tray.on_ui_closed(true, false), None);
        assert_eq!(tray, RunnerShutdownState::Running);

        let mut quitting = RunnerShutdownState::Quitting {
            deadline: Instant::now() + QUIT_UI_GRACE_PERIOD,
        };
        assert_eq!(quitting.on_ui_closed(false, true), None);
        assert!(quitting.is_quitting());
    }
}
