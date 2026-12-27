use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::discovery::DiscoverySnapshot;
use crate::parse::{EndpointRow, HardwareInfo};
use crate::settings::{HubSettings, SettingsPatch};

pub const PROTOCOL_VERSION: u32 = 1;
pub const MAX_INBOUND_LINE_BYTES: usize = 64 * 1024;
pub const MAX_OUTBOUND_FRAME_BYTES: usize = 4 * 1024 * 1024;

#[derive(Debug, Clone, Deserialize)]
pub struct InboundEnvelope {
    pub id: u64,
    #[serde(rename = "type")]
    pub msg_type: String,
    #[serde(default)]
    pub data: Value,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ErrorPayload {
    pub code: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct ReplyEnvelope {
    pub re: u64,
    pub ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<ErrorPayload>,
}

impl ReplyEnvelope {
    pub fn ok<T: Serialize>(re: u64, data: T) -> Self {
        Self {
            re,
            ok: true,
            data: Some(serde_json::to_value(data).unwrap_or(Value::Null)),
            error: None,
        }
    }

    pub fn ok_empty(re: u64) -> Self {
        Self {
            re,
            ok: true,
            data: Some(serde_json::json!({})),
            error: None,
        }
    }

    pub fn err(re: u64, code: impl Into<String>, message: impl Into<String>) -> Self {
        Self {
            re,
            ok: false,
            data: None,
            error: Some(ErrorPayload {
                code: code.into(),
                message: message.into(),
            }),
        }
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct EventEnvelope {
    #[serde(rename = "type")]
    pub msg_type: String,
    pub data: Value,
}

impl EventEnvelope {
    pub fn new<T: Serialize>(msg_type: &str, data: T) -> Self {
        Self {
            msg_type: msg_type.to_string(),
            data: serde_json::to_value(data).unwrap_or(Value::Null),
        }
    }
}

#[derive(Debug, Clone)]
pub enum OutboundFrame {
    Control(String),
    MonitorProcesses(String),
    MonitorEndpoints(String),
    StreamExit { run_id: String, frame: String },
}

pub fn encode_reply(reply: &ReplyEnvelope) -> Result<String, String> {
    let mut s = serde_json::to_string(reply).map_err(|e| e.to_string())?;
    s.push('\n');
    if s.len() > MAX_OUTBOUND_FRAME_BYTES {
        return Err(format!(
            "Reply exceeds max outbound frame cap ({} > {})",
            s.len(),
            MAX_OUTBOUND_FRAME_BYTES
        ));
    }
    Ok(s)
}

pub fn encode_event(event: &EventEnvelope) -> Result<String, String> {
    let mut s = serde_json::to_string(event).map_err(|e| e.to_string())?;
    s.push('\n');
    if s.len() > MAX_OUTBOUND_FRAME_BYTES {
        return Err(format!(
            "Event '{}' exceeds max outbound frame cap ({} > {})",
            event.msg_type,
            s.len(),
            MAX_OUTBOUND_FRAME_BYTES
        ));
    }
    Ok(s)
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HelloRequest {
    #[serde(default = "default_role")]
    pub role: String,
    #[serde(default)]
    pub protocol_version: Option<u32>,
}

fn default_role() -> String {
    "activator".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HelloReply {
    pub protocol_version: u32,
    pub runner_pid: u32,
    pub role: String,
    pub is_elevated: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub settings: Option<HubSettings>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub catalog: Option<DiscoverySnapshot>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub hardware: Option<HardwareInfo>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub acquire_active: Option<bool>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UiOpenRequest {
    #[serde(default)]
    pub target: Option<String>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UiReadyRequest {
    #[serde(default)]
    pub hwnd: Option<i64>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UiClosingRequest {
    #[serde(default)]
    pub reason: Option<String>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PinSetRequest {
    pub tool_id: String,
    pub pinned: bool,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolLaunchRequest {
    pub tool_id: String,
    #[serde(default)]
    pub elevated: Option<bool>,
    #[serde(default)]
    pub arguments: String,
    #[serde(default)]
    pub force_terminal: bool,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ShellOpenRequest {
    pub target: String,
    #[serde(default)]
    pub tool_id: Option<String>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RunStartRequest {
    #[serde(default)]
    pub run_id: Option<String>,
    pub tool_id: String,
    #[serde(default)]
    pub arguments: String,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RunCancelRequest {
    pub run_id: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum MonitorMode {
    None,
    Processes,
    Connections,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorSetRequest {
    #[serde(default)]
    pub section: Option<MonitorMode>,
    #[serde(default)]
    pub paused: bool,
}

impl MonitorSetRequest {
    pub fn effective_mode(&self) -> MonitorMode {
        self.section.unwrap_or(MonitorMode::None)
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorInspectRequest {
    pub session_id: u64,
    pub pid: u32,
    #[serde(default, rename = "gen")]
    pub generation: u32,
    #[serde(default)]
    pub facets: Option<Vec<String>>,
    #[serde(default)]
    pub max_handle_rows: Option<usize>,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorInspectCancelRequest {
    #[serde(default)]
    pub session_id: Option<u64>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorKillRequest {
    pub pid: u32,
    #[serde(default)]
    pub creation_time: Option<String>,
    #[serde(default)]
    pub tree: bool,
    #[serde(default)]
    pub confirmed: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InspectOverviewData {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub image_path: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub command_line: Option<String>,
    pub is_protected: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InspectSignatureData {
    pub status: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_message: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub verified: Option<String>,
    pub is_signed: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub date: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub publisher: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub company: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub product: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub product_version: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file_version: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub machine_type: Option<String>,
    /// `true` when Windows did not confirm that the process runs the file that this is about.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub running_file_not_confirmed: Option<bool>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessDllRow {
    pub base_address: String,
    pub size_bytes: u64,
    pub size_hex: String,
    pub path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InspectDllsData {
    pub status: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_message: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub command_line: Option<String>,
    pub total_count: usize,
    pub rows: Vec<ProcessDllRow>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessHandleRow {
    pub handle: String,
    #[serde(rename = "type")]
    pub handle_type: String,
    pub share_flags: String,
    pub access: String,
    pub name: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InspectHandlesData {
    pub status: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_code: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_message: Option<String>,
    pub total_count: usize,
    pub returned_count: usize,
    pub truncated: bool,
    pub type_counts: std::collections::BTreeMap<String, usize>,
    pub rows: Vec<ProcessHandleRow>,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InspectCliCommands {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub signature: Option<String>,
    pub dlls: String,
    pub handles: String,
    pub kill: String,
}

/// Why Windows refuses to let SysHub inspect a process.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum InspectRestriction {
    /// PID 4, the System process. It has no user-mode image, modules, or command line.
    Kernel,
    /// Windows blocks module and handle inspection, even for administrators.
    ProtectedProcess,
    /// The runner is not elevated, so running SysHub as administrator may help. It will not if
    /// Windows protects the target, and Windows does not always tell an unelevated runner that.
    ElevationRequired,
    /// The runner is already elevated, and Windows does not report the target as protected.
    AccessDenied,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorInspectReply {
    pub session_id: u64,
    pub pid: u32,
    #[serde(rename = "gen")]
    pub generation: u32,
    pub process_state: String,
    pub is_protected: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub restriction: Option<InspectRestriction>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub image_path: Option<String>,
    /// The path that the program's file had when the process started, such as
    /// `\Device\HarddiskVolume3\Tools\demo.exe`. `image_path` follows a rename, and this does not.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub start_image_path: Option<String>,
    /// Process creation time from `GetProcessTimes` in 100-ns units, serialized as a decimal string.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub creation_time: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub overview: Option<InspectOverviewData>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub signature: Option<InspectSignatureData>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub dlls: Option<InspectDllsData>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub handles: Option<InspectHandlesData>,
    pub cli_commands: InspectCliCommands,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorKillReply {
    pub pid: u32,
    pub tree: bool,
    pub exit_code: i32,
    pub cli_command: String,
    pub message: String,
}

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AcquireStartRequest {
    #[serde(default = "default_edition")]
    pub edition: String,
    #[serde(default)]
    pub upgrade: bool,
}

fn default_edition() -> String {
    "auto".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolLaunchedEvent {
    pub tool_id: String,
    pub display_name: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolLaunchFailedEvent {
    pub tool_id: String,
    pub display_name: String,
    pub error_code: String,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RunOutputEvent {
    pub run_id: String,
    pub seq: u64,
    pub stream: String,
    pub text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RunExitEvent {
    pub run_id: String,
    pub exit_code: i32,
    pub timed_out: bool,
    pub cancelled: bool,
    pub duration_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AcquireOutputEvent {
    pub seq: u64,
    pub stream: String,
    pub text: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AcquireExitEvent {
    pub exit_code: i32,
    pub timed_out: bool,
    pub cancelled: bool,
    pub installed: bool,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcessMonitorRow {
    pub pid: u32,
    #[serde(rename = "gen")]
    pub generation: u32,
    pub parent_pid: Option<u32>,
    pub depth: u32,
    pub name: String,
    pub priority: i32,
    pub threads: u32,
    pub handles: u32,
    pub private_kb: u64,
    pub working_set_kb: Option<u64>,
    pub cpu_percent: Option<f64>,
    pub cpu_seconds: f64,
    pub cpu_time: String,
    pub elapsed_seconds: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MemoryBarEntry {
    pub label: String,
    pub value_mb: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorProcessesEvent {
    pub timestamp: String,
    pub system_cpu_percent: Option<f64>,
    pub total_private_gb: f64,
    pub private_memory_percent: Option<f64>,
    pub physical_memory_gb: Option<f64>,
    pub sample_duration_ms: u64,
    pub interval_ms: u64,
    pub tree_refreshed: bool,
    pub top_private_consumers: Vec<MemoryBarEntry>,
    pub rows: Vec<ProcessMonitorRow>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorEndpointsEvent {
    pub timestamp: String,
    pub total_raw_rows: usize,
    pub ipv4_raw_rows: usize,
    pub ipv6_raw_rows: usize,
    pub sample_duration_ms: u64,
    pub interval_ms: u64,
    pub rows: Vec<EndpointRow>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum MonitorStatusState {
    Ok,
    Paused,
    MissingTool,
    EulaRequired,
    Error,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum MonitorStatusSection {
    Processes,
    Connections,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorStatusEvent {
    pub state: MonitorStatusState,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub section: Option<MonitorStatusSection>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub tool: Option<String>,
    pub message: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UiActivateEvent {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub target: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppQuittingEvent {
    pub reason: String,
}

pub type SettingsPatchRequest = SettingsPatch;
