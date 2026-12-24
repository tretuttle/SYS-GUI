use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{ERROR_ALREADY_EXISTS, GetLastError, WAIT_ABANDONED, WAIT_OBJECT_0};
use windows_sys::Win32::System::Threading::{CreateMutexW, ReleaseMutex, WaitForSingleObject};
use windows_sys::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;

use crate::pipe::PipeClientConnection;
use crate::protocol::PROTOCOL_VERSION;
use crate::win32::{
    OwnedHandle, RunnerIdentity, SecurityDescriptor, query_process_token_info, to_wide,
};

const ACTIVATOR_RETRY_BUDGET: Duration = Duration::from_secs(5);

pub struct InstanceGuard {
    mutex: OwnedHandle,
}

impl Drop for InstanceGuard {
    fn drop(&mut self) {
        unsafe {
            ReleaseMutex(self.mutex.raw());
        }
    }
}

pub enum SingleInstanceOutcome {
    Primary(InstanceGuard),
    ActivatedExisting,
}

enum IdentityCheckError {
    QueryFailed(String),
    Untrusted(String),
}

fn check_pipe_server_identity(
    server_pid: u32,
    identity: &RunnerIdentity,
) -> Result<(), IdentityCheckError> {
    let (server_sid, server_elevated) =
        query_process_token_info(server_pid).map_err(IdentityCheckError::QueryFailed)?;
    if !server_sid.eq_ignore_ascii_case(&identity.user_sid) {
        return Err(IdentityCheckError::Untrusted(format!(
            "Refusing to activate pipe server PID {server_pid}: user SID mismatch."
        )));
    }
    if server_elevated != identity.is_elevated {
        return Err(IdentityCheckError::Untrusted(format!(
            "Refusing to activate pipe server PID {server_pid}: elevation mismatch (expected {}, got {}).",
            identity.is_elevated, server_elevated
        )));
    }
    Ok(())
}

pub fn verify_pipe_server_identity(
    server_pid: u32,
    identity: &RunnerIdentity,
) -> Result<(), String> {
    check_pipe_server_identity(server_pid, identity).map_err(|err| match err {
        IdentityCheckError::QueryFailed(msg) | IdentityCheckError::Untrusted(msg) => msg,
    })
}

pub fn acquire_or_activate(
    identity: &RunnerIdentity,
    open_target: Option<&str>,
) -> Result<SingleInstanceOutcome, String> {
    let mutex_name = identity.mutex_name();
    let mutex_w = to_wide(&mutex_name);
    let sd = SecurityDescriptor::from_sddl(&identity.pipe_sddl())?;
    let sa = sd.as_security_attributes(false);
    let raw = unsafe { CreateMutexW(&sa, 1, mutex_w.as_ptr()) };
    let mutex = OwnedHandle::new(raw).ok_or_else(|| {
        let err = unsafe { GetLastError() };
        format!("CreateMutexW('{mutex_name}') failed (err={err})")
    })?;

    let err = unsafe { GetLastError() };
    if err != ERROR_ALREADY_EXISTS {
        return Ok(SingleInstanceOutcome::Primary(InstanceGuard { mutex }));
    }

    let pipe_name = identity.pipe_name();
    let deadline = Instant::now() + ACTIVATOR_RETRY_BUDGET;

    while Instant::now() < deadline {
        let wait = unsafe { WaitForSingleObject(mutex.raw(), 0) };
        if wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED {
            return Ok(SingleInstanceOutcome::Primary(InstanceGuard { mutex }));
        }

        let rem_ms = deadline
            .saturating_duration_since(Instant::now())
            .as_millis()
            .min(500) as u32;
        if rem_ms == 0 {
            break;
        }

        if let Ok(mut conn) = PipeClientConnection::connect(&pipe_name, rem_ms) {
            let Ok(server_pid) = conn.server_process_id() else {
                std::thread::sleep(Duration::from_millis(80));
                continue;
            };

            match check_pipe_server_identity(server_pid, identity) {
                Ok(()) => {}
                Err(IdentityCheckError::Untrusted(msg)) => return Err(msg),
                Err(IdentityCheckError::QueryFailed(_)) => {
                    std::thread::sleep(Duration::from_millis(80));
                    continue;
                }
            }

            let hello = serde_json::json!({
                "id": 1,
                "type": "hello",
                "data": { "role": "activator", "protocolVersion": PROTOCOL_VERSION }
            });
            if conn.send_json_line(&hello, 1500).is_ok()
                && let Ok(hello_reply) = conn.read_json_line(1500)
                && hello_reply.get("ok").and_then(|v| v.as_bool()) == Some(true)
            {
                let claimed_pid = hello_reply
                    .get("data")
                    .and_then(|d| d.get("runnerPid"))
                    .and_then(|v| v.as_u64());
                if claimed_pid != Some(server_pid as u64) {
                    return Err(format!(
                        "Refusing to activate pipe server PID {server_pid}: forged runnerPid {claimed_pid:?}."
                    ));
                }

                unsafe {
                    AllowSetForegroundWindow(server_pid);
                }

                let open_req = serde_json::json!({
                    "id": 2,
                    "type": "ui.open",
                    "data": { "target": open_target }
                });
                if conn.send_json_line(&open_req, 1500).is_ok()
                    && let Ok(open_reply) = conn.read_json_line(1500)
                {
                    if open_reply.get("ok").and_then(|v| v.as_bool()) == Some(true) {
                        return Ok(SingleInstanceOutcome::ActivatedExisting);
                    }
                    let code = open_reply
                        .get("error")
                        .and_then(|e| e.get("code"))
                        .and_then(|c| c.as_str())
                        .unwrap_or("ui_open_failed");
                    if code == "quitting" {
                        std::thread::sleep(Duration::from_millis(120));
                        continue;
                    }
                    let msg = open_reply
                        .get("error")
                        .and_then(|e| e.get("message"))
                        .and_then(|m| m.as_str())
                        .unwrap_or("Primary instance rejected activation.");
                    return Err(format!(
                        "Primary SysHub instance failed to activate ({code}): {msg}"
                    ));
                }
            }
        }

        std::thread::sleep(Duration::from_millis(80));
    }

    let wait = unsafe { WaitForSingleObject(mutex.raw(), 0) };
    if wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED {
        return Ok(SingleInstanceOutcome::Primary(InstanceGuard { mutex }));
    }

    Err(format!(
        "Timed out waiting to activate verified SysHub instance for mutex '{mutex_name}'."
    ))
}
