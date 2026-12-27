use std::collections::VecDeque;
use std::os::windows::io::AsRawHandle;
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex, mpsc};
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{
    ERROR_BROKEN_PIPE, ERROR_IO_PENDING, ERROR_PIPE_BUSY, ERROR_PIPE_CONNECTED, GENERIC_READ,
    GENERIC_WRITE, GetLastError, HANDLE, WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, FILE_FLAG_FIRST_PIPE_INSTANCE, FILE_FLAG_OVERLAPPED, FlushFileBuffers,
    OPEN_EXISTING, PIPE_ACCESS_DUPLEX, ReadFile, SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT,
    WriteFile,
};
use windows_sys::Win32::System::IO::{
    CancelIoEx, CancelSynchronousIo, GetOverlappedResult, OVERLAPPED,
};
use windows_sys::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, GetNamedPipeClientProcessId,
    GetNamedPipeServerProcessId, PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE,
    PIPE_UNLIMITED_INSTANCES, PIPE_WAIT, WaitNamedPipeW,
};
use windows_sys::Win32::System::Threading::{
    CreateEventW, ResetEvent, SetEvent, WaitForMultipleObjects, WaitForSingleObject,
};

use crate::protocol::{
    InboundEnvelope, MAX_INBOUND_LINE_BYTES, OutboundFrame, ReplyEnvelope, encode_reply,
};
use crate::supervise::CancelSignal;
use crate::win32::{OwnedHandle, SecurityDescriptor, to_wide};

const MAX_STREAM_QUEUE_BYTES: usize = 1024 * 1024;
const STALLED_WRITE_TIMEOUT_MS: u32 = 10_000;
const FLUSH_BEFORE_DISCONNECT_TIMEOUT: Duration = Duration::from_millis(1500);
pub const HELLO_HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(5);
const PIPE_BUF_SIZE: u32 = 64 * 1024;

static NEXT_CLIENT_ID: AtomicU64 = AtomicU64::new(1);

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PipeAcceptState {
    Listening,
    HandingOff,
    Recovering,
    ShuttingDown,
}

#[derive(Debug)]
pub enum PipeServerEvent {
    Connected {
        client_id: u64,
        client_pid: u32,
        handle: PipeClientHandle,
    },
    Request {
        client_id: u64,
        envelope: InboundEnvelope,
    },
    Disconnected {
        client_id: u64,
    },
}

enum StreamQueueItem {
    Output { run_id: String, frame: String },
    Exit { run_id: String, frame: String },
}

impl StreamQueueItem {
    fn run_id(&self) -> &str {
        match self {
            Self::Output { run_id, .. } | Self::Exit { run_id, .. } => run_id,
        }
    }

    fn tracked_bytes(&self) -> usize {
        match self {
            Self::Output { frame, .. } => frame.len(),
            Self::Exit { .. } => 0,
        }
    }

    fn into_frame(self) -> String {
        match self {
            Self::Output { frame, .. } | Self::Exit { frame, .. } => frame,
        }
    }
}

struct OutboundQueueState {
    control: VecDeque<String>,
    latest_processes: Option<String>,
    latest_endpoints: Option<String>,
    stream: VecDeque<StreamQueueItem>,
    stream_bytes: usize,
    closing_after_flush: bool,
    closed: bool,
    writer_finished: bool,
}

#[derive(Clone)]
pub struct PipeClientHandle {
    client_id: u64,
    queue: Arc<(Mutex<OutboundQueueState>, Condvar)>,
    close_event: Arc<OwnedHandle>,
    authenticated: Arc<AtomicBool>,
}

impl std::fmt::Debug for PipeClientHandle {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("PipeClientHandle")
            .field("client_id", &self.client_id)
            .finish()
    }
}

impl PipeClientHandle {
    pub fn client_id(&self) -> u64 {
        self.client_id
    }

    pub fn mark_authenticated(&self) {
        self.authenticated.store(true, Ordering::Release);
    }

    pub fn send_control(&self, frame: String) -> bool {
        let (lock, cv) = &*self.queue;
        let Ok(mut st) = lock.lock() else {
            return false;
        };
        if st.closed || st.closing_after_flush {
            return false;
        }
        st.control.push_back(frame);
        cv.notify_all();
        true
    }

    pub fn send_frame(&self, frame: OutboundFrame) -> bool {
        match frame {
            OutboundFrame::Control(s) => self.send_control(s),
            OutboundFrame::MonitorProcesses(s) => {
                let (lock, cv) = &*self.queue;
                let Ok(mut st) = lock.lock() else {
                    return false;
                };
                if st.closed || st.closing_after_flush {
                    return false;
                }
                st.latest_processes = Some(s);
                cv.notify_all();
                true
            }
            OutboundFrame::MonitorEndpoints(s) => {
                let (lock, cv) = &*self.queue;
                let Ok(mut st) = lock.lock() else {
                    return false;
                };
                if st.closed || st.closing_after_flush {
                    return false;
                }
                st.latest_endpoints = Some(s);
                cv.notify_all();
                true
            }
            OutboundFrame::StreamExit { run_id, frame } => self.send_stream_exit(&run_id, frame),
        }
    }

    pub fn send_stream_blocking(
        &self,
        run_id: &str,
        frame: String,
        cancel: &CancelSignal,
    ) -> bool {
        let len = frame.len();
        let (lock, cv) = &*self.queue;
        let Ok(mut st) = lock.lock() else {
            return false;
        };

        while !st.closed
            && !st.closing_after_flush
            && !cancel.is_cancelled()
            && st.stream_bytes + len > MAX_STREAM_QUEUE_BYTES
            && st.stream_bytes > 0
        {
            let Ok((guard, _)) = cv.wait_timeout(st, Duration::from_millis(20)) else {
                return false;
            };
            st = guard;
        }

        if st.closed || st.closing_after_flush || cancel.is_cancelled() {
            return false;
        }
        st.stream_bytes += len;
        st.stream.push_back(StreamQueueItem::Output {
            run_id: run_id.to_string(),
            frame,
        });
        cv.notify_all();
        true
    }

    pub fn send_stream_exit(&self, run_id: &str, frame: String) -> bool {
        let (lock, cv) = &*self.queue;
        let Ok(mut st) = lock.lock() else {
            return false;
        };
        if st.closed || st.closing_after_flush {
            return false;
        }
        st.stream.push_back(StreamQueueItem::Exit {
            run_id: run_id.to_string(),
            frame,
        });
        cv.notify_all();
        true
    }

    pub fn purge_stream_run(&self, run_id: &str) {
        let (lock, cv) = &*self.queue;
        if let Ok(mut st) = lock.lock() {
            let mut kept = VecDeque::with_capacity(st.stream.len());
            let mut bytes = 0usize;
            for item in st.stream.drain(..) {
                if matches!(item, StreamQueueItem::Output { .. }) && item.run_id() == run_id {
                    continue;
                }
                bytes += item.tracked_bytes();
                kept.push_back(item);
            }
            st.stream = kept;
            st.stream_bytes = bytes;
            cv.notify_all();
        }
    }

    pub fn send_error_and_close(&self, error_frame: String) {
        let (lock, cv) = &*self.queue;
        if let Ok(mut st) = lock.lock() {
            if st.closed {
                return;
            }
            st.control.push_back(error_frame);
            st.closing_after_flush = true;
            cv.notify_all();
        }
    }

    pub fn begin_close_after_flush(&self) {
        let (lock, cv) = &*self.queue;
        if let Ok(mut st) = lock.lock() {
            if st.closed {
                return;
            }
            st.closing_after_flush = true;
            cv.notify_all();
        }
    }

    pub fn wait_writer_finished(&self, deadline: Instant) -> bool {
        let (lock, cv) = &*self.queue;
        let Ok(mut st) = lock.lock() else {
            return true;
        };
        while !st.writer_finished {
            let rem = deadline.saturating_duration_since(Instant::now());
            if rem.is_zero() {
                return false;
            }
            let Ok((guard, _)) = cv.wait_timeout(st, rem) else {
                return true;
            };
            st = guard;
        }
        true
    }

    pub fn close(&self) {
        let (lock, cv) = &*self.queue;
        if let Ok(mut st) = lock.lock() {
            st.closed = true;
            st.closing_after_flush = true;
            st.stream.clear();
            st.stream_bytes = 0;
            cv.notify_all();
        }
        unsafe {
            SetEvent(self.close_event.raw());
        }
    }
}

pub struct PipeServer {
    shutdown_flag: Arc<AtomicBool>,
    shutdown_event: Arc<OwnedHandle>,
    accept_thread: Option<std::thread::JoinHandle<()>>,
}

impl PipeServer {
    pub fn start(
        pipe_name: String,
        sddl: String,
        events_tx: mpsc::Sender<PipeServerEvent>,
    ) -> Result<Self, String> {
        Self::start_with_handshake_timeout(pipe_name, sddl, HELLO_HANDSHAKE_TIMEOUT, events_tx)
    }

    pub fn start_with_handshake_timeout(
        pipe_name: String,
        sddl: String,
        handshake_timeout: Duration,
        events_tx: mpsc::Sender<PipeServerEvent>,
    ) -> Result<Self, String> {
        let sd = Arc::new(SecurityDescriptor::from_sddl(&sddl)?);
        let first_pipe = create_pipe_instance(&pipe_name, &sd, true)?;

        let shutdown_raw = unsafe { CreateEventW(ptr::null(), 1, 0, ptr::null()) };
        let shutdown_event = Arc::new(OwnedHandle::new(shutdown_raw).ok_or_else(|| {
            let err = unsafe { GetLastError() };
            format!("CreateEventW(pipe shutdown) failed (err={err})")
        })?);
        let shutdown_flag = Arc::new(AtomicBool::new(false));

        let flag_t = Arc::clone(&shutdown_flag);
        let event_t = Arc::clone(&shutdown_event);
        let handle = std::thread::Builder::new()
            .name("syshub-pipe-accept".to_string())
            .spawn(move || {
                accept_loop(
                    pipe_name,
                    sd,
                    first_pipe,
                    handshake_timeout,
                    flag_t,
                    event_t,
                    events_tx,
                );
            })
            .map_err(|e| format!("Failed to spawn pipe accept thread: {e}"))?;

        Ok(Self {
            shutdown_flag,
            shutdown_event,
            accept_thread: Some(handle),
        })
    }

    pub fn shutdown(&mut self) {
        self.shutdown_flag.store(true, Ordering::SeqCst);
        unsafe {
            SetEvent(self.shutdown_event.raw());
        }
        if let Some(h) = self.accept_thread.take() {
            let _ = h.join();
        }
    }
}

impl Drop for PipeServer {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn create_pipe_instance(
    pipe_name: &str,
    sd: &SecurityDescriptor,
    first_instance: bool,
) -> Result<OwnedHandle, String> {
    let name_w = to_wide(pipe_name);
    let mut open_mode = PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED;
    if first_instance {
        open_mode |= FILE_FLAG_FIRST_PIPE_INSTANCE;
    }
    let pipe_mode = PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS;
    let sa = sd.as_security_attributes(false);

    let raw = unsafe {
        CreateNamedPipeW(
            name_w.as_ptr(),
            open_mode,
            pipe_mode,
            PIPE_UNLIMITED_INSTANCES,
            PIPE_BUF_SIZE,
            PIPE_BUF_SIZE,
            0,
            &sa,
        )
    };
    OwnedHandle::new(raw).ok_or_else(|| {
        let err = unsafe { GetLastError() };
        format!("CreateNamedPipeW('{pipe_name}', first={first_instance}) failed (err={err})")
    })
}

/// Cancel an in-flight overlapped operation AND block until the kernel completes cancellation
/// so stack `OVERLAPPED` structs and caller buffers are NEVER dropped while I/O is still active.
/// Returns `(completed_ok, bytes_transferred)` so callers do not drop bytes that raced completion
/// right before `CancelIoEx`.
unsafe fn cancel_and_drain_overlapped(handle: HANDLE, ov: &mut OVERLAPPED) -> (bool, u32) {
    unsafe {
        CancelIoEx(handle, ov);
        let mut transferred: u32 = 0;
        let ok = GetOverlappedResult(handle, ov, &mut transferred, 1);
        (ok != 0, transferred)
    }
}

fn accept_loop(
    pipe_name: String,
    sd: Arc<SecurityDescriptor>,
    first_pipe: OwnedHandle,
    handshake_timeout: Duration,
    shutdown_flag: Arc<AtomicBool>,
    shutdown_event: Arc<OwnedHandle>,
    events_tx: mpsc::Sender<PipeServerEvent>,
) {
    let Ok(conn_event) = create_manual_event() else {
        return;
    };
    let mut pending_pipe = Some(first_pipe);
    let mut active_pipe: Option<OwnedHandle> = None;
    let mut state = PipeAcceptState::Listening;

    loop {
        match state {
            PipeAcceptState::Listening => {
                if shutdown_flag.load(Ordering::SeqCst) {
                    state = PipeAcceptState::ShuttingDown;
                    continue;
                }

                let pipe = match pending_pipe.take() {
                    Some(p) => p,
                    None => match create_pipe_instance(&pipe_name, &sd, false) {
                        Ok(p) => p,
                        Err(_) => {
                            std::thread::sleep(Duration::from_millis(50));
                            continue;
                        }
                    },
                };

                unsafe {
                    ResetEvent(conn_event.raw());
                }
                let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
                ov.hEvent = conn_event.raw();

                let ok = unsafe { ConnectNamedPipe(pipe.raw(), &mut ov) };
                let next_state = if ok != 0 {
                    PipeAcceptState::HandingOff
                } else {
                    let err = unsafe { GetLastError() };
                    if err == ERROR_PIPE_CONNECTED {
                        PipeAcceptState::HandingOff
                    } else if err == ERROR_IO_PENDING {
                        let handles = [conn_event.raw(), shutdown_event.raw()];
                        let wait = unsafe {
                            WaitForMultipleObjects(
                                2,
                                handles.as_ptr(),
                                0,
                                windows_sys::Win32::System::Threading::INFINITE,
                            )
                        };
                        if wait == WAIT_OBJECT_0 {
                            let mut dummy: u32 = 0;
                            if unsafe { GetOverlappedResult(pipe.raw(), &ov, &mut dummy, 0) != 0 } {
                                PipeAcceptState::HandingOff
                            } else {
                                PipeAcceptState::Recovering
                            }
                        } else {
                            let _ = unsafe { cancel_and_drain_overlapped(pipe.raw(), &mut ov) };
                            PipeAcceptState::ShuttingDown
                        }
                    } else {
                        // Transient client drop (e.g., ERROR_NO_DATA when client connects & closes before accept finishes):
                        // transition to Recovering to create replacement BEFORE dropping failed handle!
                        PipeAcceptState::Recovering
                    }
                };

                active_pipe = Some(pipe);
                state = if shutdown_flag.load(Ordering::SeqCst) {
                    PipeAcceptState::ShuttingDown
                } else {
                    next_state
                };
            }
            PipeAcceptState::Recovering => {
                // CRITICAL: Create the replacement pipe instance BEFORE dropping the failed handle
                // so open server handles never drop to 0 while Runner is alive (preventing npfs.sys
                // from tearing down the named pipe object and returning ERROR_FILE_NOT_FOUND).
                if let Some(pipe) = active_pipe.take() {
                    if let Ok(next_p) = create_pipe_instance(&pipe_name, &sd, false) {
                        pending_pipe = Some(next_p);
                        drop(pipe);
                    } else {
                        unsafe {
                            DisconnectNamedPipe(pipe.raw());
                        }
                        pending_pipe = Some(pipe);
                    }
                }
                state = PipeAcceptState::Listening;
            }
            PipeAcceptState::HandingOff => {
                if let Some(pipe) = active_pipe.take() {
                    if let Ok(next_p) = create_pipe_instance(&pipe_name, &sd, false) {
                        pending_pipe = Some(next_p);
                    }

                    let mut client_pid: u32 = 0;
                    let pid_ok =
                        unsafe { GetNamedPipeClientProcessId(pipe.raw(), &mut client_pid) } != 0;
                    if pid_ok && client_pid != 0 {
                        let client_id = NEXT_CLIENT_ID.fetch_add(1, Ordering::Relaxed);
                        spawn_client_io(
                            client_id,
                            client_pid,
                            pipe,
                            handshake_timeout,
                            events_tx.clone(),
                        );
                    } else {
                        unsafe {
                            DisconnectNamedPipe(pipe.raw());
                        }
                    }
                }
                state = PipeAcceptState::Listening;
            }
            PipeAcceptState::ShuttingDown => {
                drop(active_pipe.take());
                drop(pending_pipe.take());
                break;
            }
        }
    }
}

fn spawn_client_io(
    client_id: u64,
    client_pid: u32,
    pipe: OwnedHandle,
    handshake_timeout: Duration,
    events_tx: mpsc::Sender<PipeServerEvent>,
) {
    let Ok(close_event) = create_manual_event() else {
        return;
    };
    let close_event = Arc::new(close_event);
    let authenticated = Arc::new(AtomicBool::new(false));
    let queue = Arc::new((
        Mutex::new(OutboundQueueState {
            control: VecDeque::new(),
            latest_processes: None,
            latest_endpoints: None,
            stream: VecDeque::new(),
            stream_bytes: 0,
            closing_after_flush: false,
            closed: false,
            writer_finished: false,
        }),
        Condvar::new(),
    ));

    let client_handle = PipeClientHandle {
        client_id,
        queue: Arc::clone(&queue),
        close_event: Arc::clone(&close_event),
        authenticated: Arc::clone(&authenticated),
    };

    if events_tx
        .send(PipeServerEvent::Connected {
            client_id,
            client_pid,
            handle: client_handle.clone(),
        })
        .is_err()
    {
        return;
    }

    let pipe_arc = Arc::new(pipe);

    let pipe_w = Arc::clone(&pipe_arc);
    let queue_w = Arc::clone(&queue);
    let close_w = Arc::clone(&close_event);
    let handle_w = client_handle.clone();
    let _ = std::thread::Builder::new()
        .name(format!("syshub-pipe-w-{client_id}"))
        .spawn(move || run_client_writer(pipe_w, queue_w, close_w, handle_w));

    let pipe_r = pipe_arc;
    let close_r = close_event;
    let handle_r = client_handle;
    let _ = std::thread::Builder::new()
        .name(format!("syshub-pipe-r-{client_id}"))
        .spawn(move || {
            run_client_reader(
                client_id,
                pipe_r,
                close_r,
                authenticated,
                handle_r,
                handshake_timeout,
                events_tx,
            )
        });
}

fn run_client_writer(
    pipe_w: Arc<OwnedHandle>,
    queue_w: Arc<(Mutex<OutboundQueueState>, Condvar)>,
    close_w: Arc<OwnedHandle>,
    handle_w: PipeClientHandle,
) {
    struct WriterDoneGuard(Arc<(Mutex<OutboundQueueState>, Condvar)>);
    impl Drop for WriterDoneGuard {
        fn drop(&mut self) {
            let (lock, cv) = &*self.0;
            if let Ok(mut st) = lock.lock() {
                st.writer_finished = true;
                cv.notify_all();
            }
        }
    }
    let _done_guard = WriterDoneGuard(Arc::clone(&queue_w));

    let Ok(write_ev) = create_manual_event() else {
        handle_w.close();
        return;
    };
    let mut wrote_any = false;
    loop {
        let (next_msg, should_flush) = {
            let (lock, cv) = &*queue_w;
            let Ok(mut st) = lock.lock() else {
                break;
            };
            loop {
                if let Some(m) = st.control.pop_front() {
                    break (Some(m), false);
                }
                if let Some(item) = st.stream.pop_front() {
                    let bytes = item.tracked_bytes();
                    st.stream_bytes = st.stream_bytes.saturating_sub(bytes);
                    cv.notify_all();
                    break (Some(item.into_frame()), false);
                }
                if st.closing_after_flush || st.closed {
                    let flush = wrote_any && st.closing_after_flush && !st.closed;
                    break (None, flush);
                }
                if let Some(m) = st.latest_processes.take() {
                    break (Some(m), false);
                }
                if let Some(m) = st.latest_endpoints.take() {
                    break (Some(m), false);
                }
                let Ok(g) = cv.wait(st) else {
                    break (None, false);
                };
                st = g;
            }
        };

        let Some(payload) = next_msg else {
            if should_flush {
                bounded_flush_pipe(&pipe_w, FLUSH_BEFORE_DISCONNECT_TIMEOUT);
            }
            handle_w.close();
            unsafe {
                DisconnectNamedPipe(pipe_w.raw());
            }
            break;
        };

        if !overlapped_write_all(
            &pipe_w,
            payload.as_bytes(),
            &write_ev,
            &close_w,
            STALLED_WRITE_TIMEOUT_MS,
        ) {
            handle_w.close();
            unsafe {
                DisconnectNamedPipe(pipe_w.raw());
            }
            break;
        }
        wrote_any = true;
    }
}

fn run_client_reader(
    client_id: u64,
    pipe_r: Arc<OwnedHandle>,
    close_r: Arc<OwnedHandle>,
    authenticated: Arc<AtomicBool>,
    handle_r: PipeClientHandle,
    handshake_timeout: Duration,
    events_tx: mpsc::Sender<PipeServerEvent>,
) {
    let Ok(read_ev) = create_manual_event() else {
        handle_r.close();
        let _ = events_tx.send(PipeServerEvent::Disconnected { client_id });
        return;
    };

    let mut chunk = [0u8; 8192];
    let mut line_buf: Vec<u8> = Vec::with_capacity(4096);
    let mut flush_then_close = false;
    let handshake_deadline = Instant::now() + handshake_timeout;

    loop {
        let timeout_ms = if authenticated.load(Ordering::Acquire) {
            None
        } else {
            let rem = handshake_deadline.saturating_duration_since(Instant::now());
            if rem.is_zero() {
                let reply = ReplyEnvelope::err(
                    0,
                    "hello_timeout",
                    "Timed out waiting for hello handshake.",
                );
                if let Ok(s) = encode_reply(&reply) {
                    handle_r.send_error_and_close(s);
                    flush_then_close = true;
                }
                break;
            }
            Some(rem.as_millis().clamp(1, u32::MAX as u128 - 1) as u32)
        };

        let n = match overlapped_read(&pipe_r, &mut chunk, &read_ev, &close_r, timeout_ms) {
            ReadOutcome::Bytes(n) => n,
            ReadOutcome::Timeout => {
                if authenticated.load(Ordering::Acquire) {
                    continue;
                }
                let reply = ReplyEnvelope::err(
                    0,
                    "hello_timeout",
                    "Timed out waiting for hello handshake.",
                );
                if let Ok(s) = encode_reply(&reply) {
                    handle_r.send_error_and_close(s);
                    flush_then_close = true;
                }
                break;
            }
            ReadOutcome::Closed => break,
        };

        let mut fatal_protocol_error = false;
        for &b in &chunk[..n] {
            if b == b'\n' {
                if let Some(&b'\r') = line_buf.last() {
                    line_buf.pop();
                }
                if !line_buf.is_empty() {
                    match serde_json::from_slice::<InboundEnvelope>(&line_buf) {
                        Ok(env) => {
                            if events_tx
                                .send(PipeServerEvent::Request {
                                    client_id,
                                    envelope: env,
                                })
                                .is_err()
                            {
                                fatal_protocol_error = true;
                                break;
                            }
                        }
                        Err(e) => {
                            let reply = ReplyEnvelope::err(
                                0,
                                "invalid_json",
                                format!("Malformed request JSON: {e}"),
                            );
                            if let Ok(s) = encode_reply(&reply) {
                                handle_r.send_error_and_close(s);
                                flush_then_close = true;
                            }
                            fatal_protocol_error = true;
                            break;
                        }
                    }
                    line_buf.clear();
                }
            } else {
                if line_buf.len() >= MAX_INBOUND_LINE_BYTES {
                    let reply = ReplyEnvelope::err(
                        0,
                        "frame_too_large",
                        format!("Inbound line exceeded {MAX_INBOUND_LINE_BYTES} byte limit"),
                    );
                    if let Ok(s) = encode_reply(&reply) {
                        handle_r.send_error_and_close(s);
                        flush_then_close = true;
                    }
                    fatal_protocol_error = true;
                    break;
                }
                line_buf.push(b);
            }
        }

        if fatal_protocol_error {
            break;
        }
    }

    if !flush_then_close {
        handle_r.close();
        unsafe {
            DisconnectNamedPipe(pipe_r.raw());
        }
    }
    let _ = events_tx.send(PipeServerEvent::Disconnected { client_id });
}

fn bounded_flush_pipe(pipe: &Arc<OwnedHandle>, timeout: Duration) {
    let (done_tx, done_rx) = mpsc::channel::<()>();
    let pipe_flush = Arc::clone(pipe);
    let Ok(handle) = std::thread::Builder::new()
        .name("syshub-pipe-flush".to_string())
        .spawn(move || {
            unsafe {
                FlushFileBuffers(pipe_flush.raw());
            }
            let _ = done_tx.send(());
        })
    else {
        return;
    };

    if done_rx.recv_timeout(timeout).is_err() {
        // Cancel ONLY the synchronous FlushFileBuffers call on the flush helper thread so a stalled
        // reader never blocks server shutdown or disconnect indefinitely.
        let thread_h = handle.as_raw_handle() as HANDLE;
        unsafe {
            CancelSynchronousIo(thread_h);
        }
        if done_rx.recv_timeout(Duration::from_millis(250)).is_err() {
            unsafe {
                DisconnectNamedPipe(pipe.raw());
            }
        }
    }
    let _ = handle.join();
}

fn create_manual_event() -> Result<OwnedHandle, String> {
    let raw = unsafe { CreateEventW(ptr::null(), 1, 0, ptr::null()) };
    OwnedHandle::new(raw).ok_or_else(|| {
        let err = unsafe { GetLastError() };
        format!("CreateEventW failed (err={err})")
    })
}

enum ReadOutcome {
    Bytes(usize),
    Timeout,
    Closed,
}

fn overlapped_read(
    pipe: &OwnedHandle,
    buf: &mut [u8],
    read_ev: &OwnedHandle,
    close_ev: &OwnedHandle,
    timeout_ms: Option<u32>,
) -> ReadOutcome {
    unsafe {
        ResetEvent(read_ev.raw());
    }
    let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
    ov.hEvent = read_ev.raw();
    let mut bytes_read: u32 = 0;

    let ok = unsafe {
        ReadFile(
            pipe.raw(),
            buf.as_mut_ptr(),
            buf.len() as u32,
            &mut bytes_read,
            &mut ov,
        )
    };
    if ok != 0 {
        return if bytes_read == 0 {
            ReadOutcome::Closed
        } else {
            ReadOutcome::Bytes(bytes_read as usize)
        };
    }

    let err = unsafe { GetLastError() };
    if err == ERROR_IO_PENDING {
        let handles = [read_ev.raw(), close_ev.raw()];
        let wait_limit = timeout_ms.unwrap_or(windows_sys::Win32::System::Threading::INFINITE);
        let wait = unsafe { WaitForMultipleObjects(2, handles.as_ptr(), 0, wait_limit) };
        if wait == WAIT_OBJECT_0 {
            let mut transferred: u32 = 0;
            let got = unsafe { GetOverlappedResult(pipe.raw(), &ov, &mut transferred, 0) };
            if got != 0 && transferred > 0 {
                return ReadOutcome::Bytes(transferred as usize);
            }
            return ReadOutcome::Closed;
        }
        let (completed, transferred) =
            unsafe { cancel_and_drain_overlapped(pipe.raw(), &mut ov) };
        if wait == WAIT_TIMEOUT {
            if completed && transferred > 0 {
                return ReadOutcome::Bytes(transferred as usize);
            }
            return ReadOutcome::Timeout;
        }
        return ReadOutcome::Closed;
    }

    if err == ERROR_BROKEN_PIPE {
        return ReadOutcome::Closed;
    }
    ReadOutcome::Closed
}

fn overlapped_write_all(
    pipe: &OwnedHandle,
    mut data: &[u8],
    write_ev: &OwnedHandle,
    close_ev: &OwnedHandle,
    timeout_ms: u32,
) -> bool {
    while !data.is_empty() {
        unsafe {
            ResetEvent(write_ev.raw());
        }
        let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
        ov.hEvent = write_ev.raw();
        let mut written: u32 = 0;

        let ok = unsafe {
            WriteFile(
                pipe.raw(),
                data.as_ptr(),
                data.len().min(u32::MAX as usize) as u32,
                &mut written,
                &mut ov,
            )
        };

        let n = if ok != 0 {
            written as usize
        } else {
            let err = unsafe { GetLastError() };
            if err != ERROR_IO_PENDING {
                return false;
            }
            let handles = [write_ev.raw(), close_ev.raw()];
            let wait = unsafe { WaitForMultipleObjects(2, handles.as_ptr(), 0, timeout_ms) };
            if wait == WAIT_OBJECT_0 {
                let mut transferred: u32 = 0;
                let got = unsafe { GetOverlappedResult(pipe.raw(), &ov, &mut transferred, 0) };
                if got == 0 || transferred == 0 {
                    return false;
                }
                transferred as usize
            } else {
                let _ = unsafe { cancel_and_drain_overlapped(pipe.raw(), &mut ov) };
                return false;
            }
        };

        if n == 0 {
            return false;
        }
        data = &data[n..];
    }
    true
}

pub struct PipeClientConnection {
    handle: OwnedHandle,
    read_ev: OwnedHandle,
    write_ev: OwnedHandle,
    read_buf: Vec<u8>,
}

impl PipeClientConnection {
    pub fn connect(pipe_name: &str, wait_timeout_ms: u32) -> Result<Self, u32> {
        let wide = to_wide(pipe_name);
        let deadline = Instant::now() + Duration::from_millis(wait_timeout_ms as u64);
        loop {
            let raw = unsafe {
                CreateFileW(
                    wide.as_ptr(),
                    GENERIC_READ | GENERIC_WRITE,
                    0,
                    ptr::null(),
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                    ptr::null_mut(),
                )
            };
            if let Some(handle) = OwnedHandle::new(raw) {
                let read_ev = create_manual_event().map_err(|_| 1u32)?;
                let write_ev = create_manual_event().map_err(|_| 1u32)?;
                return Ok(Self {
                    handle,
                    read_ev,
                    write_ev,
                    read_buf: Vec::with_capacity(4096),
                });
            }
            let err = unsafe { GetLastError() };
            if err == ERROR_PIPE_BUSY {
                let rem = deadline.saturating_duration_since(Instant::now());
                if wait_timeout_ms == 0 || rem.is_zero() {
                    return Err(ERROR_PIPE_BUSY);
                }
                let rem_ms = rem.as_millis().clamp(1, u32::MAX as u128 - 1) as u32;
                let ok = unsafe { WaitNamedPipeW(wide.as_ptr(), rem_ms) };
                if ok != 0 {
                    continue;
                }
                return Err(unsafe { GetLastError() });
            }
            return Err(err);
        }
    }

    pub fn server_process_id(&self) -> Result<u32, u32> {
        let mut pid: u32 = 0;
        let ok = unsafe { GetNamedPipeServerProcessId(self.handle.raw(), &mut pid) };
        if ok != 0 && pid != 0 {
            Ok(pid)
        } else {
            Err(unsafe { GetLastError() })
        }
    }

    pub fn send_json_line(&self, json: &serde_json::Value, timeout_ms: u32) -> Result<(), String> {
        let mut s = serde_json::to_string(json).map_err(|e| e.to_string())?;
        s.push('\n');
        self.write_all_timeout(s.as_bytes(), timeout_ms)
    }

    pub fn write_all_timeout(&self, mut data: &[u8], timeout_ms: u32) -> Result<(), String> {
        while !data.is_empty() {
            unsafe {
                ResetEvent(self.write_ev.raw());
            }
            let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
            ov.hEvent = self.write_ev.raw();
            let mut written: u32 = 0;
            let ok = unsafe {
                WriteFile(
                    self.handle.raw(),
                    data.as_ptr(),
                    data.len() as u32,
                    &mut written,
                    &mut ov,
                )
            };
            let n = if ok != 0 {
                written as usize
            } else {
                let err = unsafe { GetLastError() };
                if err != ERROR_IO_PENDING {
                    return Err(format!("Client WriteFile failed (err={err})"));
                }
                let wait = unsafe { WaitForSingleObject(self.write_ev.raw(), timeout_ms) };
                if wait == WAIT_OBJECT_0 {
                    let mut transferred: u32 = 0;
                    let got =
                        unsafe { GetOverlappedResult(self.handle.raw(), &ov, &mut transferred, 0) };
                    if got == 0 {
                        let e = unsafe { GetLastError() };
                        return Err(format!("Client GetOverlappedResult(write) failed (err={e})"));
                    }
                    transferred as usize
                } else {
                    let _ = unsafe { cancel_and_drain_overlapped(self.handle.raw(), &mut ov) };
                    return Err("Client write timed out".to_string());
                }
            };
            data = &data[n..];
        }
        Ok(())
    }

    pub fn read_json_line(&mut self, timeout_ms: u32) -> Result<serde_json::Value, String> {
        let line = self.read_line_timeout(timeout_ms)?;
        serde_json::from_str(&line).map_err(|e| format!("Invalid JSON from server: {e} ({line})"))
    }

    pub fn read_line_timeout(&mut self, timeout_ms: u32) -> Result<String, String> {
        let deadline = std::time::Instant::now() + Duration::from_millis(timeout_ms as u64);
        loop {
            if let Some(pos) = self.read_buf.iter().position(|&b| b == b'\n') {
                let mut line_bytes: Vec<u8> = self.read_buf.drain(..=pos).collect();
                line_bytes.pop();
                if line_bytes.last() == Some(&b'\r') {
                    line_bytes.pop();
                }
                return String::from_utf8(line_bytes)
                    .map_err(|e| format!("Non-UTF8 server line: {e}"));
            }

            let rem = deadline.saturating_duration_since(std::time::Instant::now());
            if rem.is_zero() {
                return Err("Timed out reading NDJSON line from pipe".to_string());
            }
            let rem_ms = rem.as_millis().clamp(1, u32::MAX as u128 - 1) as u32;

            unsafe {
                ResetEvent(self.read_ev.raw());
            }
            let mut ov: OVERLAPPED = unsafe { std::mem::zeroed() };
            ov.hEvent = self.read_ev.raw();
            let mut buf = [0u8; 8192];
            let mut read_n: u32 = 0;
            let ok = unsafe {
                ReadFile(
                    self.handle.raw(),
                    buf.as_mut_ptr(),
                    buf.len() as u32,
                    &mut read_n,
                    &mut ov,
                )
            };
            let n = if ok != 0 {
                read_n as usize
            } else {
                let err = unsafe { GetLastError() };
                if err != ERROR_IO_PENDING {
                    return Err(format!("Client ReadFile failed (err={err})"));
                }
                let wait = unsafe { WaitForSingleObject(self.read_ev.raw(), rem_ms) };
                if wait == WAIT_OBJECT_0 {
                    let mut transferred: u32 = 0;
                    let got =
                        unsafe { GetOverlappedResult(self.handle.raw(), &ov, &mut transferred, 0) };
                    if got == 0 || transferred == 0 {
                        return Err("Pipe closed while reading".to_string());
                    }
                    transferred as usize
                } else {
                    let (completed, transferred) =
                        unsafe { cancel_and_drain_overlapped(self.handle.raw(), &mut ov) };
                    if wait == WAIT_TIMEOUT {
                        if completed && transferred > 0 {
                            transferred as usize
                        } else {
                            return Err("Timed out reading NDJSON line from pipe".to_string());
                        }
                    } else {
                        return Err("Wait failed while reading pipe".to_string());
                    }
                }
            };
            if n == 0 {
                return Err("Pipe EOF".to_string());
            }
            self.read_buf.extend_from_slice(&buf[..n]);
        }
    }
}
