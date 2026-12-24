use std::collections::HashMap;
use std::ffi::c_void;
use std::path::Path;
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock, Weak, mpsc};
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{
    FALSE, GENERIC_READ, GetLastError, HANDLE, HANDLE_FLAG_INHERIT, SetHandleInformation, TRUE,
    WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Security::SECURITY_ATTRIBUTES;
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING, ReadFile,
};
use windows_sys::Win32::System::JobObjects::AssignProcessToJobObject;
use windows_sys::Win32::System::Pipes::CreatePipe;
use windows_sys::Win32::System::Threading::{
    CREATE_NO_WINDOW, CREATE_SUSPENDED, CreateEventW, CreateProcessW,
    DeleteProcThreadAttributeList, EXTENDED_STARTUPINFO_PRESENT, GetExitCodeProcess,
    InitializeProcThreadAttributeList, LPPROC_THREAD_ATTRIBUTE_LIST,
    PROC_THREAD_ATTRIBUTE_HANDLE_LIST, PROC_THREAD_ATTRIBUTE_JOB_LIST, PROCESS_INFORMATION,
    ResumeThread, STARTF_USESTDHANDLES, STARTUPINFOEXW, SetEvent, TerminateProcess,
    UpdateProcThreadAttribute, WaitForMultipleObjects, WaitForSingleObject,
};

use crate::decode::StreamDecoder;
use crate::win32::{OwnedHandle, create_kill_on_close_job, terminate_job, to_wide};

const POST_EXIT_DRAIN_TIMEOUT: Duration = Duration::from_secs(2);
const STREAM_BATCH_INTERVAL: Duration = Duration::from_millis(50);
const STREAM_BATCH_BYTES: usize = 16 * 1024;
const STREAM_CHANNEL_CAPACITY: usize = 256;
/// Windows Desktop AppX container Job Object conflict (`0xC0070005` / `3221684229`).
const ERROR_APPX_JOB_CONFLICT: u32 = 0xC007_0005;
const APPX_RETRY_DELAY_MS: u32 = 50;
const FALLBACK_SHUTDOWN_WAIT: Duration = Duration::from_secs(3);

#[derive(Clone)]
pub struct CancelSignal {
    cancelled: Arc<AtomicBool>,
    event: Arc<OwnedHandle>,
    active_jobs: Arc<Mutex<Vec<Arc<OwnedHandle>>>>,
}

impl CancelSignal {
    pub fn new() -> Result<Self, String> {
        let raw = unsafe { CreateEventW(ptr::null(), 1, 0, ptr::null()) };
        let event = OwnedHandle::new(raw).ok_or_else(|| {
            let err = unsafe { GetLastError() };
            format!("CreateEventW failed (err={err})")
        })?;
        Ok(Self {
            cancelled: Arc::new(AtomicBool::new(false)),
            event: Arc::new(event),
            active_jobs: Arc::new(Mutex::new(Vec::new())),
        })
    }

    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::SeqCst);
        unsafe {
            SetEvent(self.event.raw());
        }
        let jobs = match self.active_jobs.lock() {
            Ok(mut guard) => std::mem::take(&mut *guard),
            Err(poisoned) => std::mem::take(&mut *poisoned.into_inner()),
        };
        for job in jobs {
            terminate_job(&job, 1);
        }
    }

    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::SeqCst)
    }

    pub fn event_handle(&self) -> HANDLE {
        self.event.raw()
    }

    fn register_job(&self, job: &Arc<OwnedHandle>) -> bool {
        let mut guard = match self.active_jobs.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        if self.cancelled.load(Ordering::SeqCst) {
            return false;
        }
        guard.push(Arc::clone(job));
        true
    }

    fn unregister_job(&self, job: &Arc<OwnedHandle>) {
        let mut guard = match self.active_jobs.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        guard.retain(|existing| !Arc::ptr_eq(existing, job));
    }
}

#[derive(Default)]
struct FallbackRootState {
    shutting_down: bool,
    in_flight: usize,
    jobs: Vec<Weak<OwnedHandle>>,
}

struct FallbackRegistry {
    map: Mutex<HashMap<usize, FallbackRootState>>,
    cv: Condvar,
}

static FALLBACK_REGISTRY: OnceLock<FallbackRegistry> = OnceLock::new();

fn fallback_registry() -> &'static FallbackRegistry {
    FALLBACK_REGISTRY.get_or_init(|| FallbackRegistry {
        map: Mutex::new(HashMap::new()),
        cv: Condvar::new(),
    })
}

fn init_fallback_root(cli_root_key: usize) {
    let reg = fallback_registry();
    let mut guard = match reg.map.lock() {
        Ok(g) => g,
        Err(poisoned) => poisoned.into_inner(),
    };
    guard.insert(cli_root_key, FallbackRootState::default());
}

fn cleanup_fallback_root_if_idle(cli_root_key: usize) {
    let reg = fallback_registry();
    let mut guard = match reg.map.lock() {
        Ok(g) => g,
        Err(poisoned) => poisoned.into_inner(),
    };
    if guard
        .get(&cli_root_key)
        .is_some_and(|st| st.in_flight == 0 && st.jobs.iter().all(|w| w.strong_count() == 0))
    {
        guard.remove(&cli_root_key);
    }
}

fn is_fallback_shutting_down(cli_root_key: usize) -> bool {
    let reg = fallback_registry();
    let guard = match reg.map.lock() {
        Ok(g) => g,
        Err(poisoned) => poisoned.into_inner(),
    };
    guard
        .get(&cli_root_key)
        .is_some_and(|st| st.shutting_down)
}

/// RAII gate covering the window between fallback `CreateProcessW(..., CREATE_SUSPENDED)` (which
/// omits `JOB_LIST`) and `AssignProcessToJobObject(run_job)` + registration. Synchronizes with
/// `Supervisor::terminate_all_cli()` so `ExitProcess(0)` cannot terminate a worker thread mid-spawn
/// and strand a permanently suspended orphan child.
struct FallbackSpawnGuard {
    cli_root_key: usize,
    active: bool,
}

impl FallbackSpawnGuard {
    fn try_enter(cli_root_key: usize) -> Option<Self> {
        let reg = fallback_registry();
        let mut guard = match reg.map.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        let state = guard.entry(cli_root_key).or_default();
        if state.shutting_down {
            return None;
        }
        state.in_flight += 1;
        Some(Self {
            cli_root_key,
            active: true,
        })
    }

    fn commit_job(mut self, job: &Arc<OwnedHandle>, cancel: &CancelSignal) -> bool {
        let reg = fallback_registry();
        let mut guard = match reg.map.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        let state = guard.entry(self.cli_root_key).or_default();
        let ok = if state.shutting_down || cancel.is_cancelled() {
            false
        } else {
            state.jobs.retain(|w| w.strong_count() > 0);
            state.jobs.push(Arc::downgrade(job));
            true
        };
        state.in_flight = state.in_flight.saturating_sub(1);
        self.active = false;
        reg.cv.notify_all();
        ok
    }
}

impl Drop for FallbackSpawnGuard {
    fn drop(&mut self) {
        if !self.active {
            return;
        }
        let reg = fallback_registry();
        let mut guard = match reg.map.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        if let Some(state) = guard.get_mut(&self.cli_root_key) {
            state.in_flight = state.in_flight.saturating_sub(1);
            reg.cv.notify_all();
        }
        self.active = false;
    }
}

fn unregister_fallback_cli_job(cli_root_key: usize, job: &Arc<OwnedHandle>) {
    let reg = fallback_registry();
    let mut guard = match reg.map.lock() {
        Ok(g) => g,
        Err(poisoned) => poisoned.into_inner(),
    };
    if let Some(state) = guard.get_mut(&cli_root_key) {
        state.jobs.retain(|w| {
            let Some(existing) = w.upgrade() else {
                return false;
            };
            !Arc::ptr_eq(&existing, job)
        });
    }
}

fn terminate_fallback_cli_jobs(cli_root_key: usize) {
    let reg = fallback_registry();
    let deadline = Instant::now() + FALLBACK_SHUTDOWN_WAIT;
    let to_terminate: Vec<Arc<OwnedHandle>> = {
        let mut guard = match reg.map.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        let state = guard.entry(cli_root_key).or_default();
        state.shutting_down = true;
        while guard
            .get(&cli_root_key)
            .is_some_and(|st| st.in_flight > 0)
        {
            let rem = deadline.saturating_duration_since(Instant::now());
            if rem.is_zero() {
                break;
            }
            guard = match reg.cv.wait_timeout(guard, rem) {
                Ok((g, _)) => g,
                Err(poisoned) => poisoned.into_inner().0,
            };
        }
        if let Some(state) = guard.get_mut(&cli_root_key) {
            state.jobs.drain(..).filter_map(|w| w.upgrade()).collect()
        } else {
            Vec::new()
        }
    };
    for job in to_terminate {
        terminate_job(&job, 1);
    }
}

struct AutoTerminatingRunJob {
    job: Arc<OwnedHandle>,
    cancel: CancelSignal,
    fallback_cli_root_key: Option<usize>,
}

impl AutoTerminatingRunJob {
    fn as_handle(&self) -> &OwnedHandle {
        &self.job
    }
}

impl Drop for AutoTerminatingRunJob {
    fn drop(&mut self) {
        terminate_job(&self.job, 1);
        self.cancel.unregister_job(&self.job);
        if let Some(key) = self.fallback_cli_root_key {
            unregister_fallback_cli_job(key, &self.job);
        }
    }
}

/// Runner itself NEVER joins any of its own jobs, so detached ShellExecuteExW GUI tools survive Runner exit.
pub struct Supervisor {
    cli_root: Arc<OwnedHandle>,
    ui_job: Arc<OwnedHandle>,
}

#[derive(Debug, Clone)]
pub struct CapturedOutput {
    pub exit_code: i32,
    pub stdout: Vec<u8>,
    pub stderr: Vec<u8>,
    pub timed_out: bool,
    pub cancelled: bool,
    pub duration_ms: u64,
}

#[derive(Debug, Clone)]
pub struct StreamedResult {
    pub exit_code: i32,
    pub timed_out: bool,
    pub cancelled: bool,
    pub duration_ms: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OutputStream {
    Stdout,
    Stderr,
}

impl OutputStream {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Stdout => "stdout",
            Self::Stderr => "stderr",
        }
    }
}

pub struct SpawnedUiProcess {
    pub pid: u32,
    pub process_handle: OwnedHandle,
}

impl Supervisor {
    pub fn new() -> Result<Self, String> {
        let cli_root = Arc::new(create_kill_on_close_job()?);
        init_fallback_root(cli_root.raw() as usize);
        let ui_job = Arc::new(create_kill_on_close_job()?);
        Ok(Self { cli_root, ui_job })
    }

    pub fn cli_root(&self) -> Arc<OwnedHandle> {
        Arc::clone(&self.cli_root)
    }

    pub fn terminate_ui(&self) {
        terminate_job(&self.ui_job, 0);
    }

    pub fn terminate_all_cli(&self) {
        terminate_fallback_cli_jobs(self.cli_root.raw() as usize);
        terminate_job(&self.cli_root, 1);
    }

    pub fn spawn_ui(&self, exe_path: &Path, args: &str) -> Result<SpawnedUiProcess, String> {
        let cmdline = build_command_line(exe_path, args);
        let mut cmd_w = to_wide(&cmdline);
        let cwd_w = exe_path.parent().map(|p| to_wide(p.as_os_str()));

        let mut attr_list = ProcThreadAttrList::new(1)?;
        let mut jobs = [self.ui_job.raw()];
        attr_list.set_job_list(&mut jobs)?;

        let mut si: STARTUPINFOEXW = unsafe { std::mem::zeroed() };
        si.StartupInfo.cb = std::mem::size_of::<STARTUPINFOEXW>() as u32;
        si.lpAttributeList = attr_list.as_raw();

        let mut pi: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
        let ok = unsafe {
            CreateProcessW(
                ptr::null(),
                cmd_w.as_mut_ptr(),
                ptr::null(),
                ptr::null(),
                FALSE,
                EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW,
                ptr::null(),
                cwd_w.as_ref().map_or(ptr::null(), |v| v.as_ptr()),
                &si.StartupInfo,
                &mut pi,
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "CreateProcessW failed for UI '{}' (err={err})",
                exe_path.display()
            ));
        }

        let _thread_h = OwnedHandle::new(pi.hThread);
        let process_handle = OwnedHandle::new(pi.hProcess)
            .ok_or_else(|| "CreateProcessW returned invalid process handle".to_string())?;

        Ok(SpawnedUiProcess {
            pid: pi.dwProcessId,
            process_handle,
        })
    }

    pub fn run_capture(
        &self,
        exe_path: &Path,
        args: &str,
        cwd: Option<&Path>,
        timeout: Option<Duration>,
        cancel: &CancelSignal,
    ) -> Result<CapturedOutput, String> {
        run_capture_with_root(&self.cli_root, exe_path, args, cwd, timeout, cancel)
    }

    pub fn run_streaming<F>(
        &self,
        exe_path: &Path,
        args: &str,
        cwd: Option<&Path>,
        timeout: Option<Duration>,
        cancel: &CancelSignal,
        on_batch: F,
    ) -> Result<StreamedResult, String>
    where
        F: FnMut(OutputStream, String) + Send + 'static,
    {
        run_streaming_with_root(&self.cli_root, exe_path, args, cwd, timeout, cancel, on_batch)
    }
}

impl Drop for Supervisor {
    fn drop(&mut self) {
        if Arc::strong_count(&self.cli_root) == 1 {
            cleanup_fallback_root_if_idle(self.cli_root.raw() as usize);
        }
    }
}

pub fn run_capture_with_root(
    cli_root: &OwnedHandle,
    exe_path: &Path,
    args: &str,
    cwd: Option<&Path>,
    timeout: Option<Duration>,
    cancel: &CancelSignal,
) -> Result<CapturedOutput, String> {
    run_capture_with_jobs(cli_root, None, exe_path, args, cwd, timeout, cancel)
}

pub fn run_capture_in_session_job(
    cli_root: &OwnedHandle,
    session_job: &OwnedHandle,
    exe_path: &Path,
    args: &str,
    cwd: Option<&Path>,
    timeout: Option<Duration>,
    cancel: &CancelSignal,
) -> Result<CapturedOutput, String> {
    run_capture_with_jobs(
        cli_root,
        Some(session_job),
        exe_path,
        args,
        cwd,
        timeout,
        cancel,
    )
}

fn run_capture_with_jobs(
    cli_root: &OwnedHandle,
    session_job: Option<&OwnedHandle>,
    exe_path: &Path,
    args: &str,
    cwd: Option<&Path>,
    timeout: Option<Duration>,
    cancel: &CancelSignal,
) -> Result<CapturedOutput, String> {
    let start = Instant::now();
    let Some(child) = spawn_hidden_child(cli_root, session_job, exe_path, args, cwd, cancel)?
    else {
        return Ok(CapturedOutput {
            exit_code: -1,
            stdout: Vec::new(),
            stderr: Vec::new(),
            timed_out: false,
            cancelled: true,
            duration_ms: start.elapsed().as_millis() as u64,
        });
    };

    let (out_tx, out_rx) = mpsc::sync_channel::<Vec<u8>>(1);
    let (err_tx, err_rx) = mpsc::sync_channel::<Vec<u8>>(1);

    let out_read = child.stdout_read;
    let err_read = child.stderr_read;
    let out_thread = std::thread::Builder::new()
        .name("syshub-cap-out".to_string())
        .spawn(move || {
            let mut buf = Vec::with_capacity(16384);
            read_all_pipe(&out_read, &mut buf);
            let _ = out_tx.send(buf);
        })
        .map_err(|e| format!("spawn stdout reader: {e}"))?;

    let err_thread = std::thread::Builder::new()
        .name("syshub-cap-err".to_string())
        .spawn(move || {
            let mut buf = Vec::with_capacity(1024);
            read_all_pipe(&err_read, &mut buf);
            let _ = err_tx.send(buf);
        })
        .map_err(|e| format!("spawn stderr reader: {e}"))?;

    let (exit_code, timed_out, cancelled) =
        wait_for_child(&child.process, child.run_job.as_handle(), timeout, cancel);

    let drain_deadline = Instant::now() + POST_EXIT_DRAIN_TIMEOUT;
    let mut stdout = try_recv_until(&out_rx, drain_deadline);
    let mut stderr = try_recv_until(&err_rx, drain_deadline);

    drop(child.run_job);

    if stdout.is_none() {
        stdout = out_rx.recv_timeout(Duration::from_secs(2)).ok();
    }
    if stderr.is_none() {
        stderr = err_rx.recv_timeout(Duration::from_secs(2)).ok();
    }
    let _ = out_thread.join();
    let _ = err_thread.join();

    Ok(CapturedOutput {
        exit_code,
        stdout: stdout.unwrap_or_default(),
        stderr: stderr.unwrap_or_default(),
        timed_out,
        cancelled: cancelled || cancel.is_cancelled(),
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

pub fn run_streaming_with_root<F>(
    cli_root: &OwnedHandle,
    exe_path: &Path,
    args: &str,
    cwd: Option<&Path>,
    timeout: Option<Duration>,
    cancel: &CancelSignal,
    mut on_batch: F,
) -> Result<StreamedResult, String>
where
    F: FnMut(OutputStream, String) + Send + 'static,
{
    let start = Instant::now();
    let Some(child) = spawn_hidden_child(cli_root, None, exe_path, args, cwd, cancel)? else {
        return Ok(StreamedResult {
            exit_code: -1,
            timed_out: false,
            cancelled: true,
            duration_ms: start.elapsed().as_millis() as u64,
        });
    };

    enum ChunkMsg {
        Data(OutputStream, Vec<u8>),
        Eof(OutputStream),
    }

    let (tx, rx) = mpsc::sync_channel::<ChunkMsg>(STREAM_CHANNEL_CAPACITY);
    let tx_out = tx.clone();
    let tx_err = tx;

    let out_read = child.stdout_read;
    let err_read = child.stderr_read;
    let cancel_out = cancel.clone();
    let cancel_err = cancel.clone();

    let out_thread = std::thread::Builder::new()
        .name("syshub-str-out".to_string())
        .spawn(move || {
            let mut buf = [0u8; 8192];
            loop {
                let n = read_pipe_chunk(&out_read, &mut buf);
                if n == 0 {
                    break;
                }
                if cancel_out.is_cancelled() {
                    break;
                }
                if tx_out
                    .send(ChunkMsg::Data(OutputStream::Stdout, buf[..n].to_vec()))
                    .is_err()
                {
                    break;
                }
            }
            let _ = tx_out.send(ChunkMsg::Eof(OutputStream::Stdout));
        })
        .map_err(|e| format!("spawn stream stdout reader: {e}"))?;

    let err_thread = std::thread::Builder::new()
        .name("syshub-str-err".to_string())
        .spawn(move || {
            let mut buf = [0u8; 4096];
            loop {
                let n = read_pipe_chunk(&err_read, &mut buf);
                if n == 0 {
                    break;
                }
                if cancel_err.is_cancelled() {
                    break;
                }
                if tx_err
                    .send(ChunkMsg::Data(OutputStream::Stderr, buf[..n].to_vec()))
                    .is_err()
                {
                    break;
                }
            }
            let _ = tx_err.send(ChunkMsg::Eof(OutputStream::Stderr));
        })
        .map_err(|e| format!("spawn stream stderr reader: {e}"))?;

    let (batcher_done_tx, batcher_done_rx) = mpsc::sync_channel::<()>(1);
    let batcher_thread = std::thread::Builder::new()
        .name("syshub-str-batch".to_string())
        .spawn(move || {
            let mut dec_out = StreamDecoder::new();
            let mut dec_err = StreamDecoder::new();
            let mut buf_out = String::new();
            let mut buf_err = String::new();
            let mut eof_out = false;
            let mut eof_err = false;
            let mut last_flush = Instant::now();

            let flush_stream = |stream: OutputStream, buf: &mut String, cb: &mut F| {
                if !buf.is_empty() {
                    cb(stream, std::mem::take(buf));
                }
            };

            loop {
                if eof_out && eof_err {
                    break;
                }
                let wait = STREAM_BATCH_INTERVAL
                    .saturating_sub(last_flush.elapsed())
                    .max(Duration::from_millis(5));
                match rx.recv_timeout(wait) {
                    Ok(ChunkMsg::Data(OutputStream::Stdout, bytes)) => {
                        let s = dec_out.push(&bytes);
                        buf_out.push_str(&s);
                        if buf_out.len() >= STREAM_BATCH_BYTES {
                            flush_stream(OutputStream::Stdout, &mut buf_out, &mut on_batch);
                            last_flush = Instant::now();
                        }
                    }
                    Ok(ChunkMsg::Data(OutputStream::Stderr, bytes)) => {
                        let s = dec_err.push(&bytes);
                        buf_err.push_str(&s);
                        if buf_err.len() >= STREAM_BATCH_BYTES {
                            flush_stream(OutputStream::Stderr, &mut buf_err, &mut on_batch);
                            last_flush = Instant::now();
                        }
                    }
                    Ok(ChunkMsg::Eof(OutputStream::Stdout)) => {
                        buf_out.push_str(&dec_out.finish());
                        flush_stream(OutputStream::Stdout, &mut buf_out, &mut on_batch);
                        eof_out = true;
                    }
                    Ok(ChunkMsg::Eof(OutputStream::Stderr)) => {
                        buf_err.push_str(&dec_err.finish());
                        flush_stream(OutputStream::Stderr, &mut buf_err, &mut on_batch);
                        eof_err = true;
                    }
                    Err(mpsc::RecvTimeoutError::Timeout) => {
                        flush_stream(OutputStream::Stdout, &mut buf_out, &mut on_batch);
                        flush_stream(OutputStream::Stderr, &mut buf_err, &mut on_batch);
                        last_flush = Instant::now();
                    }
                    Err(mpsc::RecvTimeoutError::Disconnected) => break,
                }

                if last_flush.elapsed() >= STREAM_BATCH_INTERVAL {
                    flush_stream(OutputStream::Stdout, &mut buf_out, &mut on_batch);
                    flush_stream(OutputStream::Stderr, &mut buf_err, &mut on_batch);
                    last_flush = Instant::now();
                }
            }

            buf_out.push_str(&dec_out.finish());
            buf_err.push_str(&dec_err.finish());
            flush_stream(OutputStream::Stdout, &mut buf_out, &mut on_batch);
            flush_stream(OutputStream::Stderr, &mut buf_err, &mut on_batch);
            let _ = batcher_done_tx.send(());
        })
        .map_err(|e| format!("spawn batcher thread: {e}"))?;

    let (exit_code, timed_out, cancelled) =
        wait_for_child(&child.process, child.run_job.as_handle(), timeout, cancel);

    let _ = batcher_done_rx.recv_timeout(POST_EXIT_DRAIN_TIMEOUT);
    drop(child.run_job);

    let _ = out_thread.join();
    let _ = err_thread.join();
    let _ = batcher_thread.join();

    Ok(StreamedResult {
        exit_code,
        timed_out,
        cancelled: cancelled || cancel.is_cancelled(),
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

struct SpawnedHiddenChild {
    process: OwnedHandle,
    run_job: AutoTerminatingRunJob,
    stdout_read: OwnedHandle,
    stderr_read: OwnedHandle,
}

struct SuspendedChildSpawn {
    process: OwnedHandle,
    thread: OwnedHandle,
    fallback_guard: Option<FallbackSpawnGuard>,
}

enum PrimarySpawnOutcome {
    Spawned(PROCESS_INFORMATION),
    AppxJobConflict,
    Error(u32),
}

fn build_std_handles_startup_info(
    nul_stdin: HANDLE,
    stdout_write: HANDLE,
    stderr_write: HANDLE,
    attr_list: LPPROC_THREAD_ATTRIBUTE_LIST,
) -> STARTUPINFOEXW {
    let mut si: STARTUPINFOEXW = unsafe { std::mem::zeroed() };
    si.StartupInfo.cb = std::mem::size_of::<STARTUPINFOEXW>() as u32;
    si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    si.StartupInfo.hStdInput = nul_stdin;
    si.StartupInfo.hStdOutput = stdout_write;
    si.StartupInfo.hStdError = stderr_write;
    si.lpAttributeList = attr_list;
    si
}

fn create_suspended_primary_child(
    cli_root: &OwnedHandle,
    handle_list: &mut [HANDLE; 3],
    cmdline: &str,
    cwd_w: Option<&[u16]>,
) -> Result<PrimarySpawnOutcome, String> {
    // Pass ONLY the shared `cli_root` job in `PROC_THREAD_ATTRIBUTE_JOB_LIST` so Windows Desktop
    // AppX container activation (`FinishPackageActivation` for Microsoft Store Sysinternals Suite)
    // parents its shared container job under `cli_root` instead of a disjoint per-run job.
    // Per-session and per-run jobs are attached below via `AssignProcessToJobObject` before resume.
    //
    // If an external detached Store Sysinternals tool (e.g., Process Explorer, TCPView, ZoomIt, or
    // another SysHub instance) already owns the session's shared AppX container job outside
    // `cli_root`, `CreateProcessW` returns `ERROR_APPX_JOB_CONFLICT` (`0xC0070005`). In that case,
    // fall back to a 1-attribute `ProcThreadAttrList` (`HANDLE_LIST` only, no `JOB_LIST`) +
    // `CREATE_SUSPENDED`, then attach ONLY the fresh `KILL_ON_JOB_CLOSE` `run_job` (plus optional
    // `session_job`) via `AssignProcessToJobObject` and register `run_job` with both `CancelSignal`
    // and `Supervisor::terminate_all_cli()` so zero orphans leak while the external Store GUI tool
    // remains completely untouched.
    let mut job_list = [cli_root.raw()];
    let mut primary_attr_list = ProcThreadAttrList::new(2)?;
    primary_attr_list.set_handle_list(handle_list)?;
    primary_attr_list.set_job_list(&mut job_list)?;

    let si = build_std_handles_startup_info(
        handle_list[0],
        handle_list[1],
        handle_list[2],
        primary_attr_list.as_raw(),
    );
    let mut cmd_w = to_wide(cmdline);
    let mut pi: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe {
        CreateProcessW(
            ptr::null(),
            cmd_w.as_mut_ptr(),
            ptr::null(),
            ptr::null(),
            TRUE, // bInheritHandles = TRUE (strictly restricted by PROC_THREAD_ATTRIBUTE_HANDLE_LIST)
            CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED,
            ptr::null(),
            cwd_w.map_or(ptr::null(), <[u16]>::as_ptr),
            &si.StartupInfo,
            &mut pi,
        )
    };
    if ok != 0 {
        return Ok(PrimarySpawnOutcome::Spawned(pi));
    }
    let err = unsafe { GetLastError() };
    if err == ERROR_APPX_JOB_CONFLICT {
        Ok(PrimarySpawnOutcome::AppxJobConflict)
    } else {
        Ok(PrimarySpawnOutcome::Error(err))
    }
}

fn create_suspended_fallback_child(
    cli_root_key: usize,
    handle_list: &mut [HANDLE; 3],
    cmdline: &str,
    cwd_w: Option<&[u16]>,
    exe_path: &Path,
    cancel: &CancelSignal,
) -> Result<Option<(PROCESS_INFORMATION, FallbackSpawnGuard)>, String> {
    if cancel.is_cancelled() {
        return Ok(None);
    }
    let Some(guard) = FallbackSpawnGuard::try_enter(cli_root_key) else {
        return Ok(None);
    };

    // Fall back to HANDLE_LIST-only + CREATE_SUSPENDED while holding `guard`
    // (with 1x 50 ms cancel-aware retry for transient AppX container teardown races).
    let mut fallback_attr_list = ProcThreadAttrList::new(1)?;
    fallback_attr_list.set_handle_list(handle_list)?;
    let si = build_std_handles_startup_info(
        handle_list[0],
        handle_list[1],
        handle_list[2],
        fallback_attr_list.as_raw(),
    );

    let mut create_err: Option<u32> = None;
    let mut pi: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
    for attempt in 0..2 {
        if cancel.is_cancelled() || is_fallback_shutting_down(cli_root_key) {
            return Ok(None);
        }
        let mut fb_cmd_w = to_wide(cmdline);
        pi = unsafe { std::mem::zeroed() };
        let fb_ok = unsafe {
            CreateProcessW(
                ptr::null(),
                fb_cmd_w.as_mut_ptr(),
                ptr::null(),
                ptr::null(),
                TRUE, // bInheritHandles = TRUE (strictly restricted by HANDLE_LIST)
                CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT | CREATE_SUSPENDED,
                ptr::null(),
                cwd_w.map_or(ptr::null(), <[u16]>::as_ptr),
                &si.StartupInfo,
                &mut pi,
            )
        };
        if fb_ok != 0 {
            create_err = None;
            break;
        }
        let fb_err = unsafe { GetLastError() };
        create_err = Some(fb_err);
        if attempt == 0 && fb_err == ERROR_APPX_JOB_CONFLICT {
            let wait_res =
                unsafe { WaitForSingleObject(cancel.event_handle(), APPX_RETRY_DELAY_MS) };
            if wait_res == WAIT_OBJECT_0
                || cancel.is_cancelled()
                || is_fallback_shutting_down(cli_root_key)
            {
                return Ok(None);
            }
            continue;
        }
        break;
    }

    if let Some(err) = create_err {
        return Err(format!(
            "CreateProcessW failed for '{}' (err={err})",
            exe_path.display()
        ));
    }
    Ok(Some((pi, guard)))
}

fn wrap_suspended_handles(
    pi: PROCESS_INFORMATION,
    fallback_guard: Option<FallbackSpawnGuard>,
) -> Result<SuspendedChildSpawn, String> {
    let thread = OwnedHandle::new(pi.hThread);
    let process = OwnedHandle::new(pi.hProcess)
        .ok_or_else(|| "CreateProcessW returned invalid process handle".to_string())?;
    let Some(thread) = thread else {
        unsafe {
            TerminateProcess(process.raw(), 1);
        }
        return Err("CreateProcessW returned invalid thread handle".to_string());
    };
    Ok(SuspendedChildSpawn {
        process,
        thread,
        fallback_guard,
    })
}

fn attach_jobs_and_resume_child(
    spawned: SuspendedChildSpawn,
    cli_root_key: usize,
    session_job: Option<&OwnedHandle>,
    run_job: Arc<OwnedHandle>,
    exe_path: &Path,
    cancel: &CancelSignal,
) -> Result<Option<(OwnedHandle, AutoTerminatingRunJob)>, String> {
    let SuspendedChildSpawn {
        process,
        thread,
        fallback_guard,
    } = spawned;

    let aborted = || {
        cancel.is_cancelled()
            || (fallback_guard.is_some() && is_fallback_shutting_down(cli_root_key))
    };

    if aborted() {
        unsafe {
            TerminateProcess(process.raw(), 1);
        }
        return Ok(None);
    }

    if let Some(sjob) = session_job {
        let ok = unsafe { AssignProcessToJobObject(sjob.raw(), process.raw()) };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            unsafe {
                TerminateProcess(process.raw(), 1);
            }
            if aborted() {
                return Ok(None);
            }
            return Err(format!(
                "AssignProcessToJobObject(session_job) failed for '{}' (err={err})",
                exe_path.display()
            ));
        }
    }

    let ok_run = unsafe { AssignProcessToJobObject(run_job.raw(), process.raw()) };
    if ok_run == 0 {
        let err = unsafe { GetLastError() };
        unsafe {
            TerminateProcess(process.raw(), 1);
        }
        if aborted() {
            return Ok(None);
        }
        return Err(format!(
            "AssignProcessToJobObject(run_job) failed for '{}' (err={err})",
            exe_path.display()
        ));
    }

    if !cancel.register_job(&run_job) {
        unsafe {
            TerminateProcess(process.raw(), 1);
        }
        return Ok(None);
    }

    let fallback_cli_root_key = if let Some(guard) = fallback_guard {
        if !guard.commit_job(&run_job, cancel) {
            unsafe {
                TerminateProcess(process.raw(), 1);
            }
            cancel.unregister_job(&run_job);
            return Ok(None);
        }
        Some(cli_root_key)
    } else {
        None
    };

    let auto_run_job = AutoTerminatingRunJob {
        job: run_job,
        cancel: cancel.clone(),
        fallback_cli_root_key,
    };

    let prev_suspend = unsafe { ResumeThread(thread.raw()) };
    if prev_suspend == u32::MAX {
        let err = unsafe { GetLastError() };
        unsafe {
            TerminateProcess(process.raw(), 1);
        }
        drop(auto_run_job);
        return Err(format!(
            "ResumeThread failed for '{}' (err={err})",
            exe_path.display()
        ));
    }

    Ok(Some((process, auto_run_job)))
}

fn spawn_hidden_child(
    cli_root: &OwnedHandle,
    session_job: Option<&OwnedHandle>,
    exe_path: &Path,
    args: &str,
    cwd: Option<&Path>,
    cancel: &CancelSignal,
) -> Result<Option<SpawnedHiddenChild>, String> {
    if cancel.is_cancelled() {
        return Ok(None);
    }

    let run_job = Arc::new(create_kill_on_close_job()?);

    let (stdout_read, stdout_write) = create_pipe_pair()?;
    let (stderr_read, stderr_write) = create_pipe_pair()?;
    let nul_stdin = open_nul_stdin()?;

    for h in [nul_stdin.raw(), stdout_write.raw(), stderr_write.raw()] {
        let ok = unsafe { SetHandleInformation(h, HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT) };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!("SetHandleInformation(INHERIT) failed (err={err})"));
        }
    }

    let mut handle_list = [nul_stdin.raw(), stdout_write.raw(), stderr_write.raw()];
    let cmdline = build_command_line(exe_path, args);
    let cwd_w = cwd.map(|p| to_wide(p.as_os_str()));
    let cli_root_key = cli_root.raw() as usize;

    let (pi, fallback_guard) = match create_suspended_primary_child(
        cli_root,
        &mut handle_list,
        &cmdline,
        cwd_w.as_deref(),
    )? {
        PrimarySpawnOutcome::Spawned(pi) => (pi, None),
        PrimarySpawnOutcome::AppxJobConflict => {
            let Some((pi, guard)) = create_suspended_fallback_child(
                cli_root_key,
                &mut handle_list,
                &cmdline,
                cwd_w.as_deref(),
                exe_path,
                cancel,
            )?
            else {
                return Ok(None);
            };
            (pi, Some(guard))
        }
        PrimarySpawnOutcome::Error(err) => {
            return Err(format!(
                "CreateProcessW failed for '{}' (err={err})",
                exe_path.display()
            ));
        }
    };

    drop(nul_stdin);
    drop(stdout_write);
    drop(stderr_write);

    let suspended = wrap_suspended_handles(pi, fallback_guard)?;
    let Some((process, auto_run_job)) = attach_jobs_and_resume_child(
        suspended,
        cli_root_key,
        session_job,
        run_job,
        exe_path,
        cancel,
    )?
    else {
        return Ok(None);
    };

    Ok(Some(SpawnedHiddenChild {
        process,
        run_job: auto_run_job,
        stdout_read,
        stderr_read,
    }))
}

fn wait_for_child(
    process: &OwnedHandle,
    run_job: &OwnedHandle,
    timeout: Option<Duration>,
    cancel: &CancelSignal,
) -> (i32, bool, bool) {
    let handles = [process.raw(), cancel.event_handle()];
    let wait_ms: u32 = match timeout {
        Some(d) => d.as_millis().min(u32::MAX as u128 - 1) as u32,
        None => windows_sys::Win32::System::Threading::INFINITE,
    };

    let res = unsafe { WaitForMultipleObjects(2, handles.as_ptr(), 0, wait_ms) };
    // Check cancellation FIRST: `CancelSignal::cancel()` terminates `run_job`, which may signal
    // `handles[0]` (process) simultaneously with `handles[1]` (cancel event), and Win32
    // WaitForMultipleObjects returns the lowest signaled index.
    if res == WAIT_OBJECT_0 + 1 || cancel.is_cancelled() {
        terminate_job(run_job, 1);
        return (-1, false, true);
    }

    if res == WAIT_OBJECT_0 {
        let mut code: u32 = 0;
        unsafe {
            GetExitCodeProcess(process.raw(), &mut code);
        }
        return (code as i32, false, false);
    }

    if res == WAIT_TIMEOUT {
        terminate_job(run_job, 1);
        return (-2, true, false);
    }

    terminate_job(run_job, 1);
    (-1, false, false)
}

fn try_recv_until<T>(rx: &mpsc::Receiver<T>, deadline: Instant) -> Option<T> {
    let rem = deadline.saturating_duration_since(Instant::now());
    rx.recv_timeout(rem).ok()
}

fn create_pipe_pair() -> Result<(OwnedHandle, OwnedHandle), String> {
    let mut read_raw: HANDLE = ptr::null_mut();
    let mut write_raw: HANDLE = ptr::null_mut();
    let sa = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: ptr::null_mut(),
        bInheritHandle: 0,
    };
    let ok = unsafe { CreatePipe(&mut read_raw, &mut write_raw, &sa, 65536) };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("CreatePipe failed (err={err})"));
    }
    let r = OwnedHandle::new(read_raw).ok_or_else(|| "Invalid pipe read handle".to_string())?;
    let w = OwnedHandle::new(write_raw).ok_or_else(|| "Invalid pipe write handle".to_string())?;
    Ok((r, w))
}

fn open_nul_stdin() -> Result<OwnedHandle, String> {
    let nul_w = to_wide("NUL");
    let sa = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: ptr::null_mut(),
        bInheritHandle: 1,
    };
    let raw = unsafe {
        CreateFileW(
            nul_w.as_ptr(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            &sa,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            ptr::null_mut(),
        )
    };
    OwnedHandle::new(raw).ok_or_else(|| {
        let err = unsafe { GetLastError() };
        format!("CreateFileW(NUL) failed (err={err})")
    })
}

fn read_pipe_chunk(handle: &OwnedHandle, buf: &mut [u8]) -> usize {
    let mut read: u32 = 0;
    let ok = unsafe {
        ReadFile(
            handle.raw(),
            buf.as_mut_ptr(),
            buf.len() as u32,
            &mut read,
            ptr::null_mut(),
        )
    };
    if ok == 0 || read == 0 {
        0
    } else {
        read as usize
    }
}

fn read_all_pipe(handle: &OwnedHandle, out: &mut Vec<u8>) {
    let mut buf = [0u8; 8192];
    loop {
        let n = read_pipe_chunk(handle, &mut buf);
        if n == 0 {
            break;
        }
        out.extend_from_slice(&buf[..n]);
    }
}

fn build_command_line(exe_path: &Path, args: &str) -> String {
    let exe_str = exe_path.to_string_lossy();
    let trimmed = args.trim();
    if trimmed.is_empty() {
        format!("\"{exe_str}\"")
    } else {
        format!("\"{exe_str}\" {trimmed}")
    }
}

struct ProcThreadAttrList {
    storage: Vec<u8>,
}

impl ProcThreadAttrList {
    fn new(attr_count: u32) -> Result<Self, String> {
        let mut size: usize = 0;
        unsafe {
            InitializeProcThreadAttributeList(ptr::null_mut(), attr_count, 0, &mut size);
        }
        if size == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "InitializeProcThreadAttributeList(size) failed (err={err})"
            ));
        }
        let mut storage = vec![0u8; size];
        let ok = unsafe {
            InitializeProcThreadAttributeList(
                storage.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST,
                attr_count,
                0,
                &mut size,
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "InitializeProcThreadAttributeList failed (err={err})"
            ));
        }
        Ok(Self { storage })
    }

    fn as_raw(&mut self) -> LPPROC_THREAD_ATTRIBUTE_LIST {
        self.storage.as_mut_ptr() as LPPROC_THREAD_ATTRIBUTE_LIST
    }

    fn set_handle_list(&mut self, handles: &mut [HANDLE]) -> Result<(), String> {
        let ok = unsafe {
            UpdateProcThreadAttribute(
                self.as_raw(),
                0,
                PROC_THREAD_ATTRIBUTE_HANDLE_LIST as usize,
                handles.as_mut_ptr().cast::<c_void>(),
                std::mem::size_of_val(handles),
                ptr::null_mut(),
                ptr::null_mut(),
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "UpdateProcThreadAttribute(HANDLE_LIST) failed (err={err})"
            ));
        }
        Ok(())
    }

    fn set_job_list(&mut self, jobs: &mut [HANDLE]) -> Result<(), String> {
        let ok = unsafe {
            UpdateProcThreadAttribute(
                self.as_raw(),
                0,
                PROC_THREAD_ATTRIBUTE_JOB_LIST as usize,
                jobs.as_mut_ptr().cast::<c_void>(),
                std::mem::size_of_val(jobs),
                ptr::null_mut(),
                ptr::null_mut(),
            )
        };
        if ok == 0 {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "UpdateProcThreadAttribute(JOB_LIST) failed (err={err})"
            ));
        }
        Ok(())
    }
}

impl Drop for ProcThreadAttrList {
    fn drop(&mut self) {
        unsafe {
            DeleteProcThreadAttributeList(self.as_raw());
        }
    }
}
