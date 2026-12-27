use std::collections::{HashMap, HashSet};
use std::ffi::{OsStr, OsString, c_void};
use std::os::windows::ffi::OsStringExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock, Weak, mpsc};
use std::time::{Duration, Instant};

use windows_sys::core::GUID;
use windows_sys::Win32::Foundation::{
    ERROR_SUCCESS, FALSE, GENERIC_READ, GetLastError, HANDLE, HANDLE_FLAG_INHERIT,
    SetHandleInformation, TRUE, WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows_sys::Win32::Security::SECURITY_ATTRIBUTES;
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_SHARE_READ, FILE_SHARE_WRITE, OPEN_EXISTING, ReadFile,
};
use windows_sys::Win32::System::Com::CoTaskMemFree;
use windows_sys::Win32::System::IO::CancelSynchronousIo;
use windows_sys::Win32::System::JobObjects::AssignProcessToJobObject;
use windows_sys::Win32::System::Pipes::CreatePipe;
use windows_sys::Win32::System::Registry::{
    HKEY, HKEY_LOCAL_MACHINE, KEY_READ, REG_EXPAND_SZ, REG_SZ, RegCloseKey, RegOpenKeyExW,
    RegQueryValueExW,
};
use windows_sys::Win32::System::Threading::{
    CREATE_NO_WINDOW, CREATE_SUSPENDED, CREATE_UNICODE_ENVIRONMENT, CreateEventW, CreateProcessW,
    DeleteProcThreadAttributeList, EXTENDED_STARTUPINFO_PRESENT, GetExitCodeProcess,
    InitializeProcThreadAttributeList, LPPROC_THREAD_ATTRIBUTE_LIST,
    PROC_THREAD_ATTRIBUTE_HANDLE_LIST, PROC_THREAD_ATTRIBUTE_JOB_LIST, PROCESS_INFORMATION,
    ResumeThread, STARTF_USESTDHANDLES, STARTUPINFOEXW, SetEvent, TerminateProcess,
    UpdateProcThreadAttribute, WaitForMultipleObjects, WaitForSingleObject,
};
use windows_sys::Win32::UI::Shell::{
    FOLDERID_ProgramData, FOLDERID_ProgramFilesCommon, FOLDERID_ProgramFilesCommonX64,
    FOLDERID_ProgramFilesCommonX86, FOLDERID_ProgramFilesX64, SHGetKnownFolderPath,
};

use crate::decode::StreamDecoder;
use crate::win32::{
    OwnedHandle, RunnerIdentity, create_kill_on_close_job, from_wide_ptr, local_app_data_directory,
    program_files_directory, program_files_x86_directory, system_directory, terminate_job, to_wide,
    windows_directory,
};

const POST_EXIT_DRAIN_TIMEOUT: Duration = Duration::from_secs(2);
const CANCEL_IO_GRACE: Duration = Duration::from_millis(250);
const STREAM_BATCH_INTERVAL: Duration = Duration::from_millis(50);
const STREAM_BATCH_BYTES: usize = 16 * 1024;
const STREAM_CHANNEL_CAPACITY: usize = 256;
/// Windows Desktop AppX container Job Object conflict (`0xC0070005` / `3221684229`).
const ERROR_APPX_JOB_CONFLICT: u32 = 0xC007_0005;
const APPX_RETRY_DELAY_MS: u32 = 50;
const FALLBACK_SHUTDOWN_WAIT: Duration = Duration::from_secs(3);
const DEFAULT_PATHEXT: &str = ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC";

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

    /// Queries the elevation itself. A caller that passed a wrong one could give an elevated UI the
    /// variables that `elevated_environment_block` drops or replaces.
    pub fn spawn_ui(&self, exe_path: &Path, args: &str) -> Result<SpawnedUiProcess, String> {
        let runner_is_elevated = RunnerIdentity::current(None).map(|id| id.is_elevated);
        self.spawn_ui_with_elevation(exe_path, args, runner_is_elevated)
    }

    fn spawn_ui_with_elevation(
        &self,
        exe_path: &Path,
        args: &str,
        runner_is_elevated: Result<bool, String>,
    ) -> Result<SpawnedUiProcess, String> {
        let cmdline = build_command_line(exe_path, args);
        let mut cmd_w = to_wide(&cmdline);
        let cwd_w = exe_path.parent().map(|p| to_wide(p.as_os_str()));
        // Dropping/replacing untrusted variables is the safe side when the query failed.
        let runner_is_elevated = runner_is_elevated.unwrap_or(true);
        let env_block = elevated_environment_block(runner_is_elevated, std::env::vars_os());

        let mut attr_list = ProcThreadAttrList::new(1)?;
        let mut jobs = [self.ui_job.raw()];
        attr_list.set_job_list(&mut jobs)?;

        let mut si: STARTUPINFOEXW = unsafe { std::mem::zeroed() };
        si.StartupInfo.cb = std::mem::size_of::<STARTUPINFOEXW>() as u32;
        si.lpAttributeList = attr_list.as_raw();

        let flags = EXTENDED_STARTUPINFO_PRESENT
            | CREATE_NO_WINDOW
            | if env_block.is_some() {
                CREATE_UNICODE_ENVIRONMENT
            } else {
                0
            };

        let mut pi: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
        let ok = unsafe {
            CreateProcessW(
                ptr::null(),
                cmd_w.as_mut_ptr(),
                ptr::null(),
                ptr::null(),
                FALSE,
                flags,
                env_block.as_ref().map_or(ptr::null(), |b| b.as_ptr().cast::<c_void>()),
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

    let (stdout, stderr) = drain_capture_readers(
        child.run_job,
        out_rx,
        err_rx,
        out_thread,
        err_thread,
        POST_EXIT_DRAIN_TIMEOUT,
    );

    Ok(CapturedOutput {
        exit_code,
        stdout,
        stderr,
        timed_out,
        cancelled: cancelled || cancel.is_cancelled(),
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

fn drain_capture_readers<J>(
    run_job: J,
    out_rx: mpsc::Receiver<Vec<u8>>,
    err_rx: mpsc::Receiver<Vec<u8>>,
    out_thread: std::thread::JoinHandle<()>,
    err_thread: std::thread::JoinHandle<()>,
    drain_timeout: Duration,
) -> (Vec<u8>, Vec<u8>) {
    let drain_deadline = Instant::now() + drain_timeout;
    let mut stdout = try_recv_until(&out_rx, drain_deadline);
    let mut stderr = try_recv_until(&err_rx, drain_deadline);

    drop(run_job);

    if stdout.is_none() || stderr.is_none() {
        let post_terminate_deadline = Instant::now() + drain_timeout;
        if stdout.is_none() {
            stdout = try_recv_until(&out_rx, post_terminate_deadline);
        }
        if stderr.is_none() {
            stderr = try_recv_until(&err_rx, post_terminate_deadline);
        }
    }

    // If Windows could not end a hung child (which still holds the pipe write end open),
    // cancel the reader threads' blocking ReadFile instead of waiting forever in join().
    if stdout.is_none() {
        unsafe {
            CancelSynchronousIo(out_thread.as_raw_handle() as HANDLE);
        }
    }
    if stderr.is_none() {
        unsafe {
            CancelSynchronousIo(err_thread.as_raw_handle() as HANDLE);
        }
    }
    if stdout.is_none() || stderr.is_none() {
        let cancel_deadline = Instant::now() + CANCEL_IO_GRACE;
        if stdout.is_none() {
            stdout = try_recv_until(&out_rx, cancel_deadline);
        }
        if stderr.is_none() {
            stderr = try_recv_until(&err_rx, cancel_deadline);
        }
    }

    if stdout.is_some() {
        let _ = out_thread.join();
    }
    if stderr.is_some() {
        let _ = err_thread.join();
    }

    (stdout.unwrap_or_default(), stderr.unwrap_or_default())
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

    drain_streaming_readers(
        child.run_job,
        &batcher_done_rx,
        out_thread,
        err_thread,
        batcher_thread,
        POST_EXIT_DRAIN_TIMEOUT,
    );

    Ok(StreamedResult {
        exit_code,
        timed_out,
        cancelled: cancelled || cancel.is_cancelled(),
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

fn drain_streaming_readers<J>(
    run_job: J,
    batcher_done_rx: &mpsc::Receiver<()>,
    out_thread: std::thread::JoinHandle<()>,
    err_thread: std::thread::JoinHandle<()>,
    batcher_thread: std::thread::JoinHandle<()>,
    drain_timeout: Duration,
) -> bool {
    let mut done = batcher_done_rx.recv_timeout(drain_timeout).is_ok();
    drop(run_job);

    if !done {
        done = batcher_done_rx.recv_timeout(drain_timeout).is_ok();
    }
    if !done {
        unsafe {
            CancelSynchronousIo(out_thread.as_raw_handle() as HANDLE);
            CancelSynchronousIo(err_thread.as_raw_handle() as HANDLE);
        }
        done = batcher_done_rx.recv_timeout(CANCEL_IO_GRACE).is_ok();
    }
    if done {
        let _ = out_thread.join();
        let _ = err_thread.join();
        let _ = batcher_thread.join();
    }
    done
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
    env_block: Option<&[u16]>,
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
    let flags = CREATE_NO_WINDOW
        | EXTENDED_STARTUPINFO_PRESENT
        | CREATE_SUSPENDED
        | if env_block.is_some() {
            CREATE_UNICODE_ENVIRONMENT
        } else {
            0
        };
    let mut cmd_w = to_wide(cmdline);
    let mut pi: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe {
        CreateProcessW(
            ptr::null(),
            cmd_w.as_mut_ptr(),
            ptr::null(),
            ptr::null(),
            TRUE, // bInheritHandles = TRUE (strictly restricted by PROC_THREAD_ATTRIBUTE_HANDLE_LIST)
            flags,
            env_block.map_or(ptr::null(), |b| b.as_ptr().cast::<c_void>()),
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
    env_block: Option<&[u16]>,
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
    let flags = CREATE_NO_WINDOW
        | EXTENDED_STARTUPINFO_PRESENT
        | CREATE_SUSPENDED
        | if env_block.is_some() {
            CREATE_UNICODE_ENVIRONMENT
        } else {
            0
        };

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
                flags,
                env_block.map_or(ptr::null(), |b| b.as_ptr().cast::<c_void>()),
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
    let runner_is_elevated = RunnerIdentity::current(None).map(|id| id.is_elevated);
    spawn_hidden_child_with_elevation(
        cli_root,
        session_job,
        exe_path,
        args,
        cwd,
        cancel,
        runner_is_elevated,
    )
}

fn spawn_hidden_child_with_elevation(
    cli_root: &OwnedHandle,
    session_job: Option<&OwnedHandle>,
    exe_path: &Path,
    args: &str,
    cwd: Option<&Path>,
    cancel: &CancelSignal,
    runner_is_elevated: Result<bool, String>,
) -> Result<Option<SpawnedHiddenChild>, String> {
    if cancel.is_cancelled() {
        return Ok(None);
    }
    let exe_path = &crate::trust::path_to_start(exe_path)?;

    let runner_is_elevated = runner_is_elevated.unwrap_or(true);
    let env_block = elevated_environment_block(runner_is_elevated, std::env::vars_os());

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
        env_block.as_deref(),
    )? {
        PrimarySpawnOutcome::Spawned(pi) => (pi, None),
        PrimarySpawnOutcome::AppxJobConflict => {
            let Some((pi, guard)) = create_suspended_fallback_child(
                cli_root_key,
                &mut handle_list,
                &cmdline,
                cwd_w.as_deref(),
                env_block.as_deref(),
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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum EnvPattern {
    Exact(&'static str),
    Prefix(&'static str),
}

impl EnvPattern {
    fn matches(self, name: &str) -> bool {
        match self {
            Self::Exact(exact) => name.eq_ignore_ascii_case(exact),
            Self::Prefix(prefix) => name
                .get(..prefix.len())
                .is_some_and(|head| head.eq_ignore_ascii_case(prefix)),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum EnvSource {
    Inherited,
    System,
}

struct AllowedEnvEntry {
    pattern: EnvPattern,
    source: EnvSource,
}

/// Single allowlist for every process an elevated Runner starts (UI, WinGet, and CLI tools).
/// Any variable outside this table (including .NET/CLR runtime knobs and `_NT_SYMBOL_PATH`) is
/// dropped; system-place variables are populated directly from Windows so `HKCU\Environment`
/// cannot redirect them.
const ELEVATED_ENV_ALLOWLIST: &[AllowedEnvEntry] = &[
    AllowedEnvEntry { pattern: EnvPattern::Exact("SystemRoot"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("windir"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("SystemDrive"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("ComSpec"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("PATHEXT"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("PATH"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("OS"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("NUMBER_OF_PROCESSORS"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Prefix("PROCESSOR_"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Prefix("ProgramFiles"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("ProgramW6432"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Prefix("CommonProgramFiles"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("CommonProgramW6432"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("ProgramData"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("ALLUSERSPROFILE"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("PUBLIC"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("USERNAME"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("USERPROFILE"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Prefix("USERDOMAIN"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("HOMEDRIVE"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("HOMEPATH"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("LOCALAPPDATA"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("APPDATA"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("TEMP"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("TMP"), source: EnvSource::System },
    AllowedEnvEntry { pattern: EnvPattern::Exact("COMPUTERNAME"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("LOGONSERVER"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("SESSIONNAME"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("SYSHUB_NO_ACTIVATE"), source: EnvSource::Inherited },
    AllowedEnvEntry { pattern: EnvPattern::Exact("SYSHUB_HEADLESS_NO_ACTIVATE"), source: EnvSource::Inherited },
];

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SystemEnvValues {
    pub system_root: PathBuf,
    pub system_drive: String,
    pub com_spec: PathBuf,
    pub path_ext: String,
    pub system_path: String,
    pub program_files: Option<PathBuf>,
    pub program_files_x86: Option<PathBuf>,
    pub program_w6432: Option<PathBuf>,
    pub common_program_files: Option<PathBuf>,
    pub common_program_files_x86: Option<PathBuf>,
    pub common_program_w6432: Option<PathBuf>,
    pub program_data: Option<PathBuf>,
    pub system_temp: Option<PathBuf>,
}

impl SystemEnvValues {
    pub fn from_windows() -> Self {
        let win_dir = windows_directory();
        let sys_dir = system_directory();
        let win_str = win_dir.to_string_lossy();
        let system_drive = win_str
            .get(..2)
            .filter(|s| s.as_bytes().get(1) == Some(&b':'))
            .unwrap_or("C:")
            .to_string();

        let mut path_parts = vec![
            sys_dir.as_os_str().to_os_string(),
            win_dir.as_os_str().to_os_string(),
        ];
        for extra in [sys_dir.join("Wbem"), sys_dir.join(r"WindowsPowerShell\v1.0")] {
            if extra.is_dir() {
                path_parts.push(extra.into_os_string());
            }
        }
        let mut system_path = String::new();
        for (i, part) in path_parts.into_iter().enumerate() {
            if i > 0 {
                system_path.push(';');
            }
            system_path.push_str(&part.to_string_lossy());
        }

        let path_ext = read_hklm_env_string("PATHEXT")
            .filter(|v| !v.contains('%'))
            .unwrap_or_else(|| DEFAULT_PATHEXT.to_string());

        let program_files = program_files_directory();
        let program_files_x86 = program_files_x86_directory();
        let program_w6432 = known_folder_dir(&FOLDERID_ProgramFilesX64).or_else(|| program_files.clone());
        let common_program_files = known_folder_dir(&FOLDERID_ProgramFilesCommon);
        let common_program_files_x86 = known_folder_dir(&FOLDERID_ProgramFilesCommonX86);
        let common_program_w6432 =
            known_folder_dir(&FOLDERID_ProgramFilesCommonX64).or_else(|| common_program_files.clone());
        let program_data = known_folder_dir(&FOLDERID_ProgramData);

        let windows_system_temp = win_dir.join("SystemTemp");
        let windows_temp = win_dir.join("Temp");
        let system_temp = if windows_system_temp.is_dir() {
            Some(windows_system_temp)
        } else if windows_temp.is_dir() {
            Some(windows_temp)
        } else {
            local_app_data_directory().map(|p| p.join("Temp"))
        };

        Self {
            system_root: win_dir,
            system_drive,
            com_spec: sys_dir.join("cmd.exe"),
            path_ext,
            system_path,
            program_files,
            program_files_x86,
            program_w6432,
            common_program_files,
            common_program_files_x86,
            common_program_w6432,
            program_data,
            system_temp,
        }
    }

    fn entries(&self) -> Vec<(OsString, OsString)> {
        let mut out = Vec::with_capacity(16);
        let push_path = |out: &mut Vec<(OsString, OsString)>, key: &str, val: Option<&Path>| {
            if let Some(p) = val {
                out.push((OsString::from(key), p.as_os_str().to_os_string()));
            }
        };
        let push_str = |out: &mut Vec<(OsString, OsString)>, key: &str, val: &str| {
            out.push((OsString::from(key), OsString::from(val)));
        };

        push_path(&mut out, "SystemRoot", Some(&self.system_root));
        push_path(&mut out, "windir", Some(&self.system_root));
        push_str(&mut out, "SystemDrive", &self.system_drive);
        push_path(&mut out, "ComSpec", Some(&self.com_spec));
        push_str(&mut out, "PATHEXT", &self.path_ext);
        push_str(&mut out, "PATH", &self.system_path);
        push_path(&mut out, "ProgramFiles", self.program_files.as_deref());
        push_path(&mut out, "ProgramFiles(x86)", self.program_files_x86.as_deref());
        push_path(&mut out, "ProgramW6432", self.program_w6432.as_deref());
        push_path(&mut out, "CommonProgramFiles", self.common_program_files.as_deref());
        push_path(
            &mut out,
            "CommonProgramFiles(x86)",
            self.common_program_files_x86.as_deref(),
        );
        push_path(
            &mut out,
            "CommonProgramW6432",
            self.common_program_w6432.as_deref(),
        );
        push_path(&mut out, "ProgramData", self.program_data.as_deref());
        push_path(&mut out, "ALLUSERSPROFILE", self.program_data.as_deref());
        push_path(&mut out, "TEMP", self.system_temp.as_deref());
        push_path(&mut out, "TMP", self.system_temp.as_deref());
        out
    }
}

fn known_folder_dir(folder_id: &GUID) -> Option<PathBuf> {
    let mut raw_ptr: *mut u16 = ptr::null_mut();
    let hr = unsafe { SHGetKnownFolderPath(folder_id, 0, ptr::null_mut(), &mut raw_ptr) };
    if hr < 0 || raw_ptr.is_null() {
        if !raw_ptr.is_null() {
            unsafe {
                CoTaskMemFree(raw_ptr.cast::<c_void>());
            }
        }
        return None;
    }
    let path = unsafe { from_wide_ptr(raw_ptr) };
    unsafe {
        CoTaskMemFree(raw_ptr.cast::<c_void>());
    }
    if path.is_empty() {
        None
    } else {
        Some(PathBuf::from(path))
    }
}

fn read_hklm_env_string(value_name: &str) -> Option<String> {
    let subkey_w = to_wide(r"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = ptr::null_mut();
    let st = unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, subkey_w.as_ptr(), 0, KEY_READ, &mut hkey) };
    if st != ERROR_SUCCESS || hkey.is_null() {
        return None;
    }

    let mut reg_type: u32 = 0;
    let mut byte_len: u32 = 0;
    let st = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            ptr::null_mut(),
            &mut reg_type,
            ptr::null_mut(),
            &mut byte_len,
        )
    };
    if st != ERROR_SUCCESS || byte_len == 0 || (reg_type != REG_SZ && reg_type != REG_EXPAND_SZ) {
        unsafe {
            RegCloseKey(hkey);
        }
        return None;
    }

    let mut buf = vec![0u16; (byte_len as usize).div_ceil(2)];
    let mut actual_bytes = (buf.len() * 2) as u32;
    let st = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            ptr::null_mut(),
            &mut reg_type,
            buf.as_mut_ptr().cast::<u8>(),
            &mut actual_bytes,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st != ERROR_SUCCESS {
        return None;
    }

    let u16_len = (actual_bytes as usize) / 2;
    let slice = &buf[..u16_len.min(buf.len())];
    let trimmed_len = slice.iter().position(|&c| c == 0).unwrap_or(slice.len());
    let s = OsString::from_wide(&slice[..trimmed_len])
        .to_string_lossy()
        .into_owned();
    if s.is_empty() { None } else { Some(s) }
}

/// Returns the allowlisted `(name, value)` pairs for an elevated Runner or child process.
pub fn elevated_environment_pairs(
    vars: impl IntoIterator<Item = (OsString, OsString)>,
) -> Vec<(OsString, OsString)> {
    let sys = SystemEnvValues::from_windows();
    elevated_environment_pairs_with_system(vars, &sys)
}

pub fn elevated_environment_pairs_with_system(
    vars: impl IntoIterator<Item = (OsString, OsString)>,
    sys: &SystemEnvValues,
) -> Vec<(OsString, OsString)> {
    let mut entries: Vec<(OsString, OsString)> = Vec::new();
    let mut seen_upper: HashSet<String> = HashSet::new();

    for (name, value) in sys.entries() {
        let key = name.to_string_lossy().to_ascii_uppercase();
        if seen_upper.insert(key) {
            entries.push((name, value));
        }
    }

    for (name, value) in vars {
        let Some(name_str) = name.to_str() else {
            continue;
        };
        if name_str.is_empty() || name_str.contains('=') || name_str.contains('\0') {
            continue;
        }
        let policy = ELEVATED_ENV_ALLOWLIST
            .iter()
            .find(|entry| entry.pattern.matches(name_str))
            .map(|entry| entry.source);
        if policy != Some(EnvSource::Inherited) {
            continue;
        }
        let key = name_str.to_ascii_uppercase();
        if seen_upper.insert(key) {
            entries.push((name, value));
        }
    }

    entries.sort_by(|(a, _), (b, _)| {
        a.to_string_lossy()
            .to_ascii_uppercase()
            .cmp(&b.to_string_lossy().to_ascii_uppercase())
    });
    entries
}

/// Returns the `CreateProcessW` environment block for an elevated child, or `None` to inherit the
/// Runner's when unelevated.
pub fn elevated_environment_block(
    runner_is_elevated: bool,
    vars: impl IntoIterator<Item = (OsString, OsString)>,
) -> Option<Vec<u16>> {
    if !runner_is_elevated {
        return None;
    }
    let sys = SystemEnvValues::from_windows();
    elevated_environment_block_with_system(true, vars, &sys)
}

pub fn elevated_environment_block_with_system(
    runner_is_elevated: bool,
    vars: impl IntoIterator<Item = (OsString, OsString)>,
    sys: &SystemEnvValues,
) -> Option<Vec<u16>> {
    if !runner_is_elevated {
        return None;
    }
    let pairs = elevated_environment_pairs_with_system(vars, sys);
    let mut block = Vec::new();
    for (name, value) in pairs {
        let mut entry = name;
        entry.push("=");
        entry.push(value);
        block.extend(to_wide(&entry));
    }
    if block.is_empty() {
        block.push(0);
    }
    block.push(0);
    Some(block)
}

pub fn is_elevated_env_var_allowed(name: &OsStr) -> bool {
    let Some(name_str) = name.to_str() else {
        return false;
    };
    ELEVATED_ENV_ALLOWLIST
        .iter()
        .any(|entry| entry.pattern.matches(name_str))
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

#[cfg(test)]
mod tests {
    use super::*;
    use crate::launch::resolve_cmd_exe;
    use crate::win32::is_current_process_elevated;

    #[test]
    fn spawned_ui_and_hidden_child_filter_environment_only_when_elevated() {
        let vars = [
            ("DOTNET_STARTUP_HOOKS", "planted-hook"),
            ("CORECLR_PROFILER", "planted-profiler"),
            ("COMPlus_Planted", "planted-knob"),
            ("COR_ENABLE_PROFILING", "1"),
            ("COR_PROFILER", "{planted}"),
            ("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", "planted"),
            ("_NT_SYMBOL_PATH", r"srv*C:\planted*https://evil.invalid"),
            ("SYSHUB_UI_ENV_KEPT", "planted-unknown"),
            ("SYSHUB_NO_ACTIVATE", "1"),
        ];
        for (name, value) in vars {
            unsafe { std::env::set_var(name, value) };
        }
        let out = std::env::temp_dir().join(format!("syshub-ui-env-{}.txt", std::process::id()));
        let cmd = resolve_cmd_exe();
        let args = format!("/d /c set > \"{}\"", out.display());
        let sup = Supervisor::new().unwrap();

        let own_elevated = is_current_process_elevated();
        let unelevated_count = vars.len() - 1;
        for (case, elevation, expected_unallowed_count) in [
            ("elevated", Some(Ok(true)), 0),
            ("unelevated", Some(Ok(false)), unelevated_count),
            ("failed query", Some(Err(String::new())), 0),
            (
                "own elevation",
                None,
                if own_elevated { 0 } else { unelevated_count },
            ),
        ] {
            let ui = match elevation {
                Some(elevation) => sup.spawn_ui_with_elevation(&cmd, &args, elevation),
                None => sup.spawn_ui(&cmd, &args),
            }
            .unwrap();
            let wait = unsafe { WaitForSingleObject(ui.process_handle.raw(), 10_000) };
            assert_eq!(wait, WAIT_OBJECT_0);

            let raw = std::fs::read(&out).unwrap();
            std::fs::remove_file(&out).unwrap();
            let env = String::from_utf8_lossy(&raw);
            let planted: Vec<&str> = env
                .lines()
                .filter(|line| {
                    let key = line.split('=').next().unwrap_or("");
                    [
                        "DOTNET_STARTUP_HOOKS",
                        "CORECLR_PROFILER",
                        "COMPlus_Planted",
                        "COR_ENABLE_PROFILING",
                        "COR_PROFILER",
                        "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES",
                        "_NT_SYMBOL_PATH",
                        "SYSHUB_UI_ENV_KEPT",
                    ]
                    .iter()
                    .any(|k| k.eq_ignore_ascii_case(key))
                })
                .collect();
            assert_eq!(planted.len(), expected_unallowed_count, "{case}: {planted:?}");
            assert!(
                env.lines().any(|line| line == "SYSHUB_NO_ACTIVATE=1"),
                "{case}: allowlisted SYSHUB_NO_ACTIVATE did not reach the UI"
            );
            if matches!(case, "elevated" | "failed query") {
                let expected_temp = if windows_directory().join("SystemTemp").is_dir() {
                    windows_directory().join("SystemTemp")
                } else {
                    windows_directory().join("Temp")
                };
                let expected_temp_str = expected_temp.to_string_lossy();
                assert!(
                    env.lines()
                        .any(|line| line.eq_ignore_ascii_case(&format!("TEMP={expected_temp_str}"))),
                    "{case}: expected TEMP={expected_temp_str} in child env"
                );
                assert!(
                    env.lines()
                        .any(|line| line.eq_ignore_ascii_case(&format!("TMP={expected_temp_str}"))),
                    "{case}: expected TMP={expected_temp_str} in child env"
                );
            }
        }

        let cancel = CancelSignal::new().unwrap();
        for (case, elevation, expected_unallowed_count) in [
            ("child elevated", Ok(true), 0),
            ("child unelevated", Ok(false), unelevated_count),
            ("child failed query", Err(String::new()), 0),
        ] {
            let child = spawn_hidden_child_with_elevation(
                &sup.cli_root(),
                None,
                &cmd,
                "/d /c set",
                None,
                &cancel,
                elevation,
            )
            .unwrap()
            .unwrap();
            let mut buf = Vec::new();
            read_all_pipe(&child.stdout_read, &mut buf);
            let _ = wait_for_child(&child.process, child.run_job.as_handle(), None, &cancel);
            let env = String::from_utf8_lossy(&buf);
            let planted: Vec<&str> = env
                .lines()
                .filter(|line| {
                    let key = line.split('=').next().unwrap_or("");
                    [
                        "DOTNET_STARTUP_HOOKS",
                        "CORECLR_PROFILER",
                        "COMPlus_Planted",
                        "COR_ENABLE_PROFILING",
                        "COR_PROFILER",
                        "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES",
                        "_NT_SYMBOL_PATH",
                        "SYSHUB_UI_ENV_KEPT",
                    ]
                    .iter()
                    .any(|k| k.eq_ignore_ascii_case(key))
                })
                .collect();
            assert_eq!(planted.len(), expected_unallowed_count, "{case}: {planted:?}");
            assert!(
                env.lines().any(|line| line == "SYSHUB_NO_ACTIVATE=1"),
                "{case}: allowlisted SYSHUB_NO_ACTIVATE did not reach hidden child"
            );
        }

        for (name, _) in vars {
            unsafe { std::env::remove_var(name) };
        }
    }

    #[test]
    fn hung_child_pipes_are_cancelled_within_bounded_wait() {
        use windows_sys::Win32::Storage::FileSystem::WriteFile;

        let (out_read, out_write) = create_pipe_pair().unwrap();
        let (err_read, err_write) = create_pipe_pair().unwrap();

        let partial = b"partial stdout before hang\n";
        let mut written: u32 = 0;
        let ok = unsafe {
            WriteFile(
                out_write.raw(),
                partial.as_ptr(),
                partial.len() as u32,
                &mut written,
                ptr::null_mut(),
            )
        };
        assert_ne!(ok, 0);

        let (out_tx, out_rx) = mpsc::sync_channel::<Vec<u8>>(1);
        let (err_tx, err_rx) = mpsc::sync_channel::<Vec<u8>>(1);
        let out_thread = std::thread::spawn(move || {
            let mut buf = Vec::new();
            read_all_pipe(&out_read, &mut buf);
            let _ = out_tx.send(buf);
        });
        let err_thread = std::thread::spawn(move || {
            let mut buf = Vec::new();
            read_all_pipe(&err_read, &mut buf);
            let _ = err_tx.send(buf);
        });

        let started = Instant::now();
        let (stdout, stderr) = drain_capture_readers(
            (),
            out_rx,
            err_rx,
            out_thread,
            err_thread,
            Duration::from_millis(60),
        );
        assert!(
            started.elapsed() < Duration::from_secs(2),
            "drain_capture_readers blocked too long: {:?}",
            started.elapsed()
        );
        assert_eq!(stdout, partial);
        assert!(stderr.is_empty());
        drop(out_write);
        drop(err_write);

        let (s_out_read, s_out_write) = create_pipe_pair().unwrap();
        let (s_err_read, s_err_write) = create_pipe_pair().unwrap();
        let ok = unsafe {
            WriteFile(
                s_out_write.raw(),
                partial.as_ptr(),
                partial.len() as u32,
                &mut written,
                ptr::null_mut(),
            )
        };
        assert_ne!(ok, 0);

        let (done_tx, done_rx) = mpsc::sync_channel::<()>(1);
        let (msg_tx, msg_rx) = mpsc::sync_channel::<(OutputStream, Vec<u8>)>(8);
        let msg_tx_out = msg_tx.clone();
        let msg_tx_err = msg_tx;
        let s_out_thread = std::thread::spawn(move || {
            let mut buf = [0u8; 256];
            loop {
                let n = read_pipe_chunk(&s_out_read, &mut buf);
                if n == 0 {
                    break;
                }
                let _ = msg_tx_out.send((OutputStream::Stdout, buf[..n].to_vec()));
            }
        });
        let s_err_thread = std::thread::spawn(move || {
            let mut buf = [0u8; 256];
            loop {
                let n = read_pipe_chunk(&s_err_read, &mut buf);
                if n == 0 {
                    break;
                }
                let _ = msg_tx_err.send((OutputStream::Stderr, buf[..n].to_vec()));
            }
        });
        let collected = Arc::new(Mutex::new(Vec::new()));
        let collected_c = Arc::clone(&collected);
        let batcher_thread = std::thread::spawn(move || {
            while let Ok((_, chunk)) = msg_rx.recv() {
                collected_c.lock().unwrap().extend_from_slice(&chunk);
            }
            let _ = done_tx.send(());
        });

        let started_stream = Instant::now();
        let finished = drain_streaming_readers(
            (),
            &done_rx,
            s_out_thread,
            s_err_thread,
            batcher_thread,
            Duration::from_millis(60),
        );
        assert!(finished);
        assert!(started_stream.elapsed() < Duration::from_secs(2));
        assert_eq!(&*collected.lock().unwrap(), partial);
        drop(s_out_write);
        drop(s_err_write);
    }
}
