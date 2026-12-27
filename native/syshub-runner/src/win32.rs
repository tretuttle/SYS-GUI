use std::collections::{HashMap, HashSet};
use std::ffi::{OsStr, OsString, c_void};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::os::windows::ffi::{OsStrExt, OsStringExt};
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::{AsRawHandle, FromRawHandle};
use std::path::{Component, Path, PathBuf};
use std::ptr;

use windows_sys::core::GUID;
use windows_sys::Win32::Foundation::{
    CloseHandle, ERROR_ACCESS_DENIED, ERROR_INSUFFICIENT_BUFFER, ERROR_INVALID_PARAMETER,
    ERROR_SUCCESS, FILETIME, GetLastError, HANDLE, INVALID_HANDLE_VALUE, LocalFree, STILL_ACTIVE,
    WAIT_OBJECT_0, WAIT_TIMEOUT, WIN32_ERROR,
};
use windows_sys::Win32::Globalization::{GetOEMCP, IsDBCSLeadByteEx, MultiByteToWideChar};
use windows_sys::Win32::Security::Authorization::{
    ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW,
    SDDL_REVISION_1,
};
use windows_sys::Win32::Security::{
    GetTokenInformation, PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES, TOKEN_ELEVATION, TOKEN_QUERY,
    TOKEN_USER, TokenElevation, TokenUser,
};
use windows_sys::Win32::Storage::FileSystem::{
    BY_HANDLE_FILE_INFORMATION, CREATE_NEW, CreateFileW, FILE_ATTRIBUTE_NORMAL,
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_OPEN_REPARSE_POINT, FILE_NAME_NORMALIZED,
    GetFileAttributesW, GetFileInformationByHandle, GetFileVersionInfoSizeW, GetFileVersionInfoW,
    GetFinalPathNameByHandleW, INVALID_FILE_ATTRIBUTES, ReOpenFile, VOLUME_NAME_DOS,
    VS_FIXEDFILEINFO, VerQueryValueW,
};
use windows_sys::Win32::System::Com::CoTaskMemFree;
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::JobObjects::{
    CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
    JobObjectExtendedLimitInformation, SetInformationJobObject, TerminateJobObject,
};
use windows_sys::Win32::System::Registry::{
    HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, REG_DWORD, REG_EXPAND_SZ, REG_SZ,
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW,
};
use windows_sys::Win32::System::RemoteDesktop::ProcessIdToSessionId;
use windows_sys::Win32::System::SystemInformation::{
    GetLocalTime, GetSystemDirectoryW, GetWindowsDirectoryW,
};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, GetCurrentProcessId, GetExitCodeProcess, GetProcessTimes, OpenProcess,
    OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_SYNCHRONIZE, PROCESS_TERMINATE,
    QueryFullProcessImageNameW, TerminateProcess, WaitForSingleObject,
};
use windows_sys::Win32::UI::Shell::{
    FOLDERID_LocalAppData, FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86, SHGetKnownFolderPath,
};

pub fn to_wide<S: AsRef<OsStr>>(s: S) -> Vec<u16> {
    s.as_ref().encode_wide().chain(std::iter::once(0)).collect()
}

/// # Safety
/// `p` must either be null or point to a valid NUL-terminated UTF-16 string readable for its full length.
pub unsafe fn from_wide_ptr(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    unsafe {
        while *p.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(p, len);
        OsString::from_wide(slice).to_string_lossy().into_owned()
    }
}

#[derive(Debug)]
pub struct OwnedHandle(HANDLE);

// Win32 kernel handles (events, jobs, processes, pipes, mutexes) are process-wide and safe to transfer across threads.
unsafe impl Send for OwnedHandle {}
unsafe impl Sync for OwnedHandle {}

impl OwnedHandle {
    pub fn new(raw: HANDLE) -> Option<Self> {
        if raw.is_null() || raw == INVALID_HANDLE_VALUE {
            None
        } else {
            Some(Self(raw))
        }
    }

    pub fn raw(&self) -> HANDLE {
        self.0
    }
}

impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_null() && self.0 != INVALID_HANDLE_VALUE {
            unsafe {
                CloseHandle(self.0);
            }
        }
    }
}

/// RAII wrapper for a Win32 PSECURITY_DESCRIPTOR allocated via LocalAlloc (ConvertStringSecurityDescriptorToSecurityDescriptorW).
pub struct SecurityDescriptor {
    raw: PSECURITY_DESCRIPTOR,
}

unsafe impl Send for SecurityDescriptor {}
unsafe impl Sync for SecurityDescriptor {}

impl SecurityDescriptor {
    pub fn from_sddl(sddl: &str) -> Result<Self, String> {
        let wide = to_wide(sddl);
        let mut raw: PSECURITY_DESCRIPTOR = ptr::null_mut();
        let ok = unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                wide.as_ptr(),
                SDDL_REVISION_1,
                &mut raw,
                ptr::null_mut(),
            )
        };
        if ok == 0 || raw.is_null() {
            let err = unsafe { GetLastError() };
            return Err(format!(
                "ConvertStringSecurityDescriptorToSecurityDescriptorW failed (err={err}) for SDDL '{sddl}'"
            ));
        }
        Ok(Self { raw })
    }

    pub fn as_security_attributes(&self, inherit: bool) -> SECURITY_ATTRIBUTES {
        SECURITY_ATTRIBUTES {
            nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: self.raw,
            bInheritHandle: i32::from(inherit),
        }
    }
}

impl Drop for SecurityDescriptor {
    fn drop(&mut self) {
        if !self.raw.is_null() {
            unsafe {
                LocalFree(self.raw);
            }
        }
    }
}

#[derive(Debug, Clone)]
pub struct RunnerIdentity {
    pub user_sid: String,
    pub session_id: u32,
    pub is_elevated: bool,
    pub instance_suffix: Option<String>,
}

impl RunnerIdentity {
    pub fn current(instance_suffix: Option<String>) -> Result<Self, String> {
        let sanitized = instance_suffix
            .map(|s| {
                s.chars()
                    .filter(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_')
                    .collect::<String>()
            })
            .filter(|s| !s.is_empty());

        let (user_sid, is_elevated) = query_current_token_info()?;
        let pid = unsafe { GetCurrentProcessId() };
        let mut session_id: u32 = 0;
        unsafe {
            ProcessIdToSessionId(pid, &mut session_id);
        }

        Ok(Self {
            user_sid,
            session_id,
            is_elevated,
            instance_suffix: sanitized,
        })
    }

    pub fn integrity_tag(&self) -> &'static str {
        if self.is_elevated { "high" } else { "medium" }
    }

    pub fn mutex_name(&self) -> String {
        match &self.instance_suffix {
            Some(inst) => format!(
                "Local\\SysHub.v1.{}.{}.{}",
                self.user_sid,
                self.integrity_tag(),
                inst
            ),
            None => format!("Local\\SysHub.v1.{}.{}", self.user_sid, self.integrity_tag()),
        }
    }

    pub fn pipe_name(&self) -> String {
        match &self.instance_suffix {
            Some(inst) => format!(
                "\\\\.\\pipe\\SysHub.v1.{}.s{}.{}.{}",
                self.user_sid,
                self.session_id,
                self.integrity_tag(),
                inst
            ),
            None => format!(
                "\\\\.\\pipe\\SysHub.v1.{}.s{}.{}",
                self.user_sid,
                self.session_id,
                self.integrity_tag()
            ),
        }
    }

    pub fn pipe_sddl(&self) -> String {
        if self.is_elevated {
            format!("D:P(A;;GA;;;{})S:(ML;;NWNR;;;HI)", self.user_sid)
        } else {
            format!("D:P(A;;GA;;;{})S:(ML;;NW;;;ME)", self.user_sid)
        }
    }

    pub fn app_data_base_dir(&self) -> Option<PathBuf> {
        if self.is_elevated {
            local_app_data_directory()
        } else {
            std::env::var_os("LOCALAPPDATA")
                .map(PathBuf::from)
                .or_else(local_app_data_directory)
        }
    }

    pub fn app_data_dir(&self) -> PathBuf {
        let base = self
            .app_data_base_dir()
            .unwrap_or_else(std::env::temp_dir);
        match &self.instance_suffix {
            Some(inst) => base.join(format!("SysHub-inst-{inst}")),
            None => base.join("SysHub"),
        }
    }

    pub fn legacy_app_data_dir(&self) -> Option<PathBuf> {
        if self.instance_suffix.is_some() {
            return None;
        }
        self.app_data_base_dir()
            .map(|p| p.join("SysinternalsSuiteHub"))
    }
}

fn query_token_user_sid(token: HANDLE) -> Result<String, String> {
    let mut needed: u32 = 0;
    unsafe {
        GetTokenInformation(token, TokenUser, ptr::null_mut(), 0, &mut needed);
    }
    if needed == 0 {
        return Err("GetTokenInformation(TokenUser) returned size 0".to_string());
    }
    let mut buf = vec![0u8; needed as usize];
    let ok = unsafe {
        GetTokenInformation(
            token,
            TokenUser,
            buf.as_mut_ptr().cast::<c_void>(),
            needed,
            &mut needed,
        )
    };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("GetTokenInformation(TokenUser) failed (err={err})"));
    }

    let token_user = unsafe { &*(buf.as_ptr().cast::<TOKEN_USER>()) };
    let mut sid_wstr: *mut u16 = ptr::null_mut();
    let ok = unsafe { ConvertSidToStringSidW(token_user.User.Sid, &mut sid_wstr) };
    if ok == 0 || sid_wstr.is_null() {
        let err = unsafe { GetLastError() };
        return Err(format!("ConvertSidToStringSidW failed (err={err})"));
    }
    let user_sid = unsafe { from_wide_ptr(sid_wstr) };
    unsafe {
        LocalFree(sid_wstr.cast::<c_void>());
    }
    Ok(user_sid)
}

fn query_token_elevation(token: HANDLE) -> Result<bool, String> {
    let mut elev = TOKEN_ELEVATION { TokenIsElevated: 0 };
    let mut elev_len: u32 = 0;
    let ok = unsafe {
        GetTokenInformation(
            token,
            TokenElevation,
            (&mut elev as *mut TOKEN_ELEVATION).cast::<c_void>(),
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut elev_len,
        )
    };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!(
            "GetTokenInformation(TokenElevation) failed (err={err})"
        ));
    }
    Ok(elev.TokenIsElevated != 0)
}

fn query_token_info(token: HANDLE) -> Result<(String, bool), String> {
    let user_sid = query_token_user_sid(token)?;
    let is_elevated = query_token_elevation(token)?;
    Ok((user_sid, is_elevated))
}

fn query_current_token_user_sid() -> Result<String, String> {
    let mut token_raw: HANDLE = ptr::null_mut();
    let ok = unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token_raw) };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("OpenProcessToken failed (err={err})"));
    }
    let token = OwnedHandle::new(token_raw).ok_or_else(|| "Invalid token handle".to_string())?;
    query_token_user_sid(token.raw())
}

fn query_current_token_info() -> Result<(String, bool), String> {
    let mut token_raw: HANDLE = ptr::null_mut();
    let ok = unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token_raw) };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("OpenProcessToken failed (err={err})"));
    }
    let token = OwnedHandle::new(token_raw).ok_or_else(|| "Invalid token handle".to_string())?;
    query_token_info(token.raw())
}

pub fn query_process_token_info(pid: u32) -> Result<(String, bool), String> {
    if pid == 0 {
        return Err("Invalid PID 0".to_string());
    }
    let proc_raw = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    let proc_h = OwnedHandle::new(proc_raw).ok_or_else(|| {
        let err = unsafe { GetLastError() };
        format!("OpenProcess(pid={pid}) failed (err={err})")
    })?;
    let mut token_raw: HANDLE = ptr::null_mut();
    let ok = unsafe { OpenProcessToken(proc_h.raw(), TOKEN_QUERY, &mut token_raw) };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("OpenProcessToken(pid={pid}) failed (err={err})"));
    }
    let token = OwnedHandle::new(token_raw).ok_or_else(|| "Invalid token handle".to_string())?;
    query_token_info(token.raw())
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RawProcessProbe {
    Alive { image_path: Option<String> },
    Exited,
    AccessDenied,
}

pub fn open_process_for_query(pid: u32) -> Result<OwnedHandle, WIN32_ERROR> {
    if pid == 0 {
        return Err(ERROR_INVALID_PARAMETER);
    }
    let raw = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE,
            0,
            pid,
        )
    };
    if let Some(h) = OwnedHandle::new(raw) {
        return Ok(h);
    }
    let err = unsafe { GetLastError() };
    if err != ERROR_ACCESS_DENIED {
        return Err(err);
    }
    let raw_limited = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
    OwnedHandle::new(raw_limited).ok_or_else(|| unsafe { GetLastError() })
}

pub fn open_process_for_terminate(pid: u32) -> Result<OwnedHandle, WIN32_ERROR> {
    if pid == 0 {
        return Err(ERROR_INVALID_PARAMETER);
    }
    let raw = unsafe {
        OpenProcess(
            PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE | PROCESS_SYNCHRONIZE,
            0,
            pid,
        )
    };
    OwnedHandle::new(raw).ok_or_else(|| unsafe { GetLastError() })
}

pub fn is_process_handle_alive(proc_h: &OwnedHandle) -> bool {
    let wait = unsafe { WaitForSingleObject(proc_h.raw(), 0) };
    if wait == WAIT_OBJECT_0 {
        return false;
    }
    if wait == WAIT_TIMEOUT {
        return true;
    }
    let mut exit_code: u32 = 0;
    let ok = unsafe { GetExitCodeProcess(proc_h.raw(), &mut exit_code) };
    ok == 0 || exit_code == STILL_ACTIVE as u32
}

pub fn process_creation_time(proc_h: &OwnedHandle) -> Option<u64> {
    let mut creation: FILETIME = unsafe { std::mem::zeroed() };
    let mut exit: FILETIME = unsafe { std::mem::zeroed() };
    let mut kernel: FILETIME = unsafe { std::mem::zeroed() };
    let mut user: FILETIME = unsafe { std::mem::zeroed() };
    let ok = unsafe {
        GetProcessTimes(
            proc_h.raw(),
            &mut creation,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    };
    (ok != 0)
        .then_some((u64::from(creation.dwHighDateTime) << 32) | u64::from(creation.dwLowDateTime))
}

pub fn terminate_process_handle(proc_h: &OwnedHandle, exit_code: u32) -> Result<(), WIN32_ERROR> {
    let ok = unsafe { TerminateProcess(proc_h.raw(), exit_code) };
    if ok != 0 {
        Ok(())
    } else {
        Err(unsafe { GetLastError() })
    }
}

pub fn wait_process_exit(proc_h: &OwnedHandle, timeout_ms: u32) {
    unsafe {
        WaitForSingleObject(proc_h.raw(), timeout_ms);
    }
}

pub fn probe_process_handle(proc_h: &OwnedHandle) -> RawProcessProbe {
    if !is_process_handle_alive(proc_h) {
        return RawProcessProbe::Exited;
    }
    let image_path = query_full_process_image_name(proc_h.raw());
    RawProcessProbe::Alive { image_path }
}

pub fn probe_process(pid: u32) -> RawProcessProbe {
    if pid == 0 {
        return RawProcessProbe::AccessDenied;
    }
    match open_process_for_query(pid) {
        Ok(proc_h) => probe_process_handle(&proc_h),
        Err(ERROR_ACCESS_DENIED) => RawProcessProbe::AccessDenied,
        Err(_) => RawProcessProbe::Exited,
    }
}

fn query_full_process_image_name(proc_h: HANDLE) -> Option<String> {
    for cap in [1024usize, 32768usize] {
        let mut buf = vec![0u16; cap];
        let mut len = buf.len() as u32;
        let ok = unsafe { QueryFullProcessImageNameW(proc_h, 0, buf.as_mut_ptr(), &mut len) };
        if ok != 0 && len > 0 {
            let s = OsString::from_wide(&buf[..len as usize])
                .to_string_lossy()
                .into_owned();
            if !s.is_empty() {
                return Some(s);
            }
            return None;
        }
        let err = unsafe { GetLastError() };
        if err != ERROR_INSUFFICIENT_BUFFER {
            return None;
        }
    }
    None
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SnapshotProcess {
    pub pid: u32,
    pub parent_pid: u32,
    pub creation_time: Option<u64>,
}

#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct TreeSelection {
    pub descendants: Vec<u32>,
    pub unverified: Vec<u32>,
}

/// Collects verified descendants of `(root_pid, root_creation_time)` from a snapshot.
/// A child only belongs to the tree when it was created strictly after its parent (`child > parent`).
pub fn select_tree_descendants(
    root_pid: u32,
    root_creation_time: u64,
    snapshot: &[SnapshotProcess],
) -> TreeSelection {
    const SYSTEM_PID: u32 = 4;
    let mut verified: HashMap<u32, u64> = HashMap::new();
    verified.insert(root_pid, root_creation_time);
    let mut descendants = Vec::new();
    let mut unverified = Vec::new();
    let mut unverified_seen: HashSet<u32> = HashSet::new();

    loop {
        let mut added = false;
        for proc in snapshot {
            if proc.pid == 0
                || proc.pid == SYSTEM_PID
                || verified.contains_key(&proc.pid)
                || unverified_seen.contains(&proc.pid)
            {
                continue;
            }
            let Some(&parent_ctime) = verified.get(&proc.parent_pid) else {
                continue;
            };
            match proc.creation_time {
                Some(child_ctime) if child_ctime > parent_ctime => {
                    verified.insert(proc.pid, child_ctime);
                    descendants.push(proc.pid);
                    added = true;
                }
                Some(_) => {}
                None => {
                    unverified_seen.insert(proc.pid);
                    unverified.push(proc.pid);
                }
            }
        }
        if !added {
            break;
        }
    }

    TreeSelection {
        descendants,
        unverified,
    }
}

pub fn snapshot_process_edges() -> Option<Vec<(u32, u32)>> {
    let snap_raw = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
    let snap = OwnedHandle::new(snap_raw)?;

    let mut edges = Vec::with_capacity(256);
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = std::mem::size_of::<PROCESSENTRY32W>() as u32;

    let mut ok = unsafe { Process32FirstW(snap.raw(), &mut entry) };
    while ok != 0 {
        edges.push((entry.th32ProcessID, entry.th32ParentProcessID));
        ok = unsafe { Process32NextW(snap.raw(), &mut entry) };
    }
    Some(edges)
}

pub fn is_self_or_ancestor_in_parent_map(
    candidate_pid: u32,
    descendants: &[u32],
    parent_map: &HashMap<u32, u32>,
) -> bool {
    if candidate_pid == 0 || descendants.is_empty() {
        return false;
    }
    if descendants.contains(&candidate_pid) {
        return true;
    }
    if parent_map.is_empty() {
        return true;
    }

    for &start_pid in descendants {
        let mut cur = start_pid;
        let mut visited = HashSet::new();
        loop {
            if !visited.insert(cur) {
                break;
            }
            let Some(&ppid) = parent_map.get(&cur) else {
                break;
            };
            if ppid == 0 || ppid == cur {
                break;
            }
            if ppid == candidate_pid {
                return true;
            }
            cur = ppid;
        }
    }

    false
}

pub fn is_self_or_ancestor_pid_of_any(candidate_pid: u32, descendants: &[u32]) -> bool {
    if candidate_pid == 0 || descendants.is_empty() {
        return false;
    }
    if descendants.contains(&candidate_pid) {
        return true;
    }

    let Some(edges) = snapshot_process_edges() else {
        return true;
    };
    let mut parent_map: HashMap<u32, u32> = HashMap::with_capacity(edges.len());
    for (pid, ppid) in edges {
        parent_map.insert(pid, ppid);
    }

    let read_ctime = |pid: u32| -> Option<u64> {
        let h = open_process_for_query(pid).ok()?;
        is_process_handle_alive(&h)
            .then(|| process_creation_time(&h))
            .flatten()
    };

    for &start_pid in descendants {
        let mut cur = start_pid;
        let mut cur_ctime = read_ctime(cur);
        let mut visited = HashSet::new();
        loop {
            if !visited.insert(cur) {
                break;
            }
            let Some(&ppid) = parent_map.get(&cur) else {
                break;
            };
            if ppid == 0 || ppid == cur {
                break;
            }
            let ppid_ctime = read_ctime(ppid);
            if let (Some(c), Some(p)) = (cur_ctime, ppid_ctime)
                && c <= p
            {
                break;
            }
            if ppid == candidate_pid {
                return true;
            }
            cur = ppid;
            cur_ctime = ppid_ctime;
        }
    }

    false
}

pub fn create_kill_on_close_job() -> Result<OwnedHandle, String> {
    let raw = unsafe { CreateJobObjectW(ptr::null(), ptr::null()) };
    let job = OwnedHandle::new(raw).ok_or_else(|| {
        let err = unsafe { GetLastError() };
        format!("CreateJobObjectW failed (err={err})")
    })?;

    let mut info: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

    let ok = unsafe {
        SetInformationJobObject(
            job.raw(),
            JobObjectExtendedLimitInformation,
            (&info as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast::<c_void>(),
            std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        )
    };
    if ok == 0 {
        let err = unsafe { GetLastError() };
        return Err(format!("SetInformationJobObject failed (err={err})"));
    }

    Ok(job)
}

pub fn terminate_job(job: &OwnedHandle, exit_code: u32) {
    unsafe {
        TerminateJobObject(job.raw(), exit_code);
    }
}

pub fn read_hkcu_dword(subkey: &str, value_name: &str) -> Option<u32> {
    let subkey_w = to_wide(subkey);
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = ptr::null_mut();
    let st = unsafe { RegOpenKeyExW(HKEY_CURRENT_USER, subkey_w.as_ptr(), 0, KEY_READ, &mut hkey) };
    if st != ERROR_SUCCESS || hkey.is_null() {
        return None;
    }

    let mut reg_type: u32 = 0;
    let mut data: u32 = 0;
    let mut data_len: u32 = std::mem::size_of::<u32>() as u32;
    let st = unsafe {
        RegQueryValueExW(
            hkey,
            val_w.as_ptr(),
            ptr::null_mut(),
            &mut reg_type,
            (&mut data as *mut u32).cast::<u8>(),
            &mut data_len,
        )
    };
    unsafe {
        RegCloseKey(hkey);
    }
    if st == ERROR_SUCCESS && reg_type == REG_DWORD {
        Some(data)
    } else {
        None
    }
}

fn read_hklm_string(subkey: &str, value_name: &str) -> Option<String> {
    let subkey_w = to_wide(subkey);
    let val_w = to_wide(value_name);
    let mut hkey: HKEY = ptr::null_mut();
    let st =
        unsafe { RegOpenKeyExW(HKEY_LOCAL_MACHINE, subkey_w.as_ptr(), 0, KEY_READ, &mut hkey) };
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

fn resolve_profile_image_path_from_hklm() -> Option<PathBuf> {
    let sid = query_current_token_user_sid().ok()?;
    let subkey = format!(
        "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\ProfileList\\{sid}"
    );
    let raw = read_hklm_string(&subkey, "ProfileImagePath")?;
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }

    const SYSTEM_DRIVE_TOKEN: &str = "%systemdrive%";
    let expanded = if trimmed.len() >= SYSTEM_DRIVE_TOKEN.len()
        && trimmed[..SYSTEM_DRIVE_TOKEN.len()].eq_ignore_ascii_case(SYSTEM_DRIVE_TOKEN)
    {
        let win_dir = windows_directory();
        let win_str = win_dir.to_string_lossy();
        let drive = win_str.get(..2).filter(|d| d.ends_with(':'))?;
        format!("{drive}{}", &trimmed[SYSTEM_DRIVE_TOKEN.len()..])
    } else {
        trimmed.to_string()
    };

    if expanded.contains('%') {
        return None;
    }
    Some(PathBuf::from(expanded))
}

pub fn get_file_version_string(path: &Path) -> String {
    let wide = to_wide(path.as_os_str());
    let mut dummy: u32 = 0;
    let size = unsafe { GetFileVersionInfoSizeW(wide.as_ptr(), &mut dummy) };
    if size == 0 {
        return String::new();
    }
    let mut buf = vec![0u8; size as usize];
    let ok = unsafe {
        GetFileVersionInfoW(
            wide.as_ptr(),
            0,
            size,
            buf.as_mut_ptr().cast::<c_void>(),
        )
    };
    if ok == 0 {
        return String::new();
    }
    let root = to_wide("\\");
    let mut val_ptr: *mut c_void = ptr::null_mut();
    let mut val_len: u32 = 0;
    let ok = unsafe { VerQueryValueW(buf.as_ptr().cast::<c_void>(), root.as_ptr(), &mut val_ptr, &mut val_len) };
    if ok == 0 || val_ptr.is_null() || (val_len as usize) < std::mem::size_of::<VS_FIXEDFILEINFO>() {
        return String::new();
    }
    let ffi = unsafe { &*(val_ptr.cast::<VS_FIXEDFILEINFO>()) };
    let major = (ffi.dwFileVersionMS >> 16) & 0xFFFF;
    let minor = ffi.dwFileVersionMS & 0xFFFF;
    let build = (ffi.dwFileVersionLS >> 16) & 0xFFFF;
    let rev = ffi.dwFileVersionLS & 0xFFFF;
    if build == 0 && rev == 0 {
        format!("{major}.{minor}")
    } else if rev == 0 {
        format!("{major}.{minor}.{build}")
    } else {
        format!("{major}.{minor}.{build}.{rev}")
    }
}

/// Says yes when Windows does not answer, because every check for an elevated process then still runs.
pub fn is_current_process_elevated() -> bool {
    query_current_token_info()
        .map(|(_, elev)| elev)
        .unwrap_or(true)
}

fn known_folder_path(folder_id: &GUID) -> Option<PathBuf> {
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

pub fn program_files_directory() -> Option<PathBuf> {
    known_folder_path(&FOLDERID_ProgramFiles)
}

pub fn program_files_x86_directory() -> Option<PathBuf> {
    known_folder_path(&FOLDERID_ProgramFilesX86)
}

pub fn local_app_data_directory() -> Option<PathBuf> {
    resolve_profile_image_path_from_hklm()
        .map(|profile| profile.join("AppData").join("Local"))
        .or_else(|| known_folder_path(&FOLDERID_LocalAppData))
}

pub fn is_reparse_point(path: &Path) -> bool {
    let wide = to_wide(path.as_os_str());
    let attrs = unsafe { GetFileAttributesW(wide.as_ptr()) };
    attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0
}

pub fn is_file_handle_reparse_point(file: &fs::File) -> bool {
    let mut info: BY_HANDLE_FILE_INFORMATION = unsafe { std::mem::zeroed() };
    let ok = unsafe { GetFileInformationByHandle(file.as_raw_handle() as HANDLE, &mut info) };
    ok == 0 || (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
}

fn normalized_path_components(path: &Path) -> Option<Vec<String>> {
    let s = path.to_string_lossy();
    let stripped = s.strip_prefix(r"\\?\").unwrap_or(&s);
    let mut out = Vec::new();
    for comp in Path::new(stripped).components() {
        match comp {
            Component::ParentDir => return None,
            Component::CurDir => {}
            Component::Prefix(pre) => {
                out.push(pre.as_os_str().to_string_lossy().to_ascii_lowercase());
            }
            Component::RootDir => {}
            Component::Normal(part) => {
                out.push(part.to_string_lossy().to_ascii_lowercase());
            }
        }
    }
    Some(out)
}

pub fn is_path_inside_or_equal(canon_candidate: &Path, canon_base: &Path) -> bool {
    let (Some(cand), Some(base)) = (
        normalized_path_components(canon_candidate),
        normalized_path_components(canon_base),
    ) else {
        return false;
    };
    !base.is_empty() && cand.len() >= base.len() && cand[..base.len()] == base[..]
}

pub fn is_path_strictly_inside(canon_candidate: &Path, canon_base: &Path) -> bool {
    let (Some(cand), Some(base)) = (
        normalized_path_components(canon_candidate),
        normalized_path_components(canon_base),
    ) else {
        return false;
    };
    !base.is_empty() && cand.len() > base.len() && cand[..base.len()] == base[..]
}

pub fn check_existing_path_no_reparse(
    path: &Path,
    trusted_root: Option<&Path>,
) -> Result<(), String> {
    if path.components().any(|c| matches!(c, Component::ParentDir)) {
        return Err(format!(
            "Refusing path containing parent traversal: '{}'",
            path.display()
        ));
    }

    let canon_root = if let Some(root) = trusted_root {
        if is_reparse_point(root) {
            return Err(format!(
                "Refusing access: trusted root '{}' is a reparse point.",
                root.display()
            ));
        }
        let canon = fs::canonicalize(root).map_err(|e| {
            format!(
                "Failed to canonicalize trusted root '{}': {e}",
                root.display()
            )
        })?;
        Some((root, canon))
    } else {
        None
    };

    let mut deepest_existing: Option<PathBuf> = None;
    let mut cur: Option<&Path> = Some(path);
    while let Some(p) = cur {
        if p.parent().is_none() {
            break;
        }
        let attrs = unsafe { GetFileAttributesW(to_wide(p.as_os_str()).as_ptr()) };
        if attrs != INVALID_FILE_ATTRIBUTES {
            if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
                return Err(format!(
                    "Refusing access through NTFS reparse point '{}'.",
                    p.display()
                ));
            }
            if deepest_existing.is_none() {
                deepest_existing = Some(p.to_path_buf());
            }
        }
        if let Some((root, _)) = &canon_root
            && p == *root
        {
            break;
        }
        cur = p.parent();
    }

    if let Some((_, ref canon_base)) = canon_root {
        let Some(existing) = deepest_existing else {
            return Err(format!(
                "Path '{}' has no existing ancestor under trusted root.",
                path.display()
            ));
        };
        let canon_existing = fs::canonicalize(&existing).map_err(|e| {
            format!(
                "Failed to canonicalize '{}': {e}",
                existing.display()
            )
        })?;
        if !is_path_inside_or_equal(&canon_existing, canon_base) {
            return Err(format!(
                "Refusing access: '{}' resolves outside trusted root '{}'.",
                path.display(),
                canon_base.display()
            ));
        }
    }

    Ok(())
}

pub fn ensure_safe_directory(dir: &Path, trusted_root: Option<&Path>) -> Result<(), String> {
    check_existing_path_no_reparse(dir, trusted_root)?;

    let mut missing: Vec<PathBuf> = Vec::new();
    let mut cur = dir.to_path_buf();
    while !cur.exists() {
        missing.push(cur.clone());
        let Some(parent) = cur.parent() else {
            break;
        };
        if parent == cur {
            break;
        }
        cur = parent.to_path_buf();
    }

    for sub in missing.into_iter().rev() {
        if let Err(e) = fs::create_dir(&sub)
            && e.kind() != std::io::ErrorKind::AlreadyExists
        {
            return Err(format!("Failed to create directory '{}': {e}", sub.display()));
        }
        if is_reparse_point(&sub) {
            return Err(format!(
                "Refusing newly encountered reparse point '{}'.",
                sub.display()
            ));
        }
    }

    if !dir.is_dir() {
        return Err(format!("Target '{}' is not a directory.", dir.display()));
    }
    check_existing_path_no_reparse(dir, trusted_root)?;
    Ok(())
}

pub fn append_safe_log_line(
    dir: &Path,
    filename: &str,
    trusted_root: Option<&Path>,
    msg: &str,
) -> Result<(), String> {
    ensure_safe_directory(dir, trusted_root)?;
    let log_path = dir.join(filename);
    check_existing_path_no_reparse(&log_path, trusted_root)?;

    let mut f = OpenOptions::new()
        .create(true)
        .append(true)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
        .open(&log_path)
        .map_err(|e| format!("open log '{}': {e}", log_path.display()))?;

    if is_file_handle_reparse_point(&f) {
        return Err(format!(
            "Refusing to append to reparse-point log '{}'.",
            log_path.display()
        ));
    }

    writeln!(f, "{msg}").map_err(|e| format!("write log '{}': {e}", log_path.display()))
}

pub fn system_directory() -> PathBuf {
    let mut buf = vec![0u16; 260];
    let len = unsafe { GetSystemDirectoryW(buf.as_mut_ptr(), buf.len() as u32) };
    if len == 0 {
        return PathBuf::from(r"C:\Windows\System32");
    }
    if (len as usize) >= buf.len() {
        buf.resize(len as usize + 1, 0);
        let len2 = unsafe { GetSystemDirectoryW(buf.as_mut_ptr(), buf.len() as u32) };
        if len2 == 0 || (len2 as usize) >= buf.len() {
            return PathBuf::from(r"C:\Windows\System32");
        }
        return PathBuf::from(OsString::from_wide(&buf[..len2 as usize]));
    }
    PathBuf::from(OsString::from_wide(&buf[..len as usize]))
}

pub fn windows_directory() -> PathBuf {
    let mut buf = vec![0u16; 260];
    let len = unsafe { GetWindowsDirectoryW(buf.as_mut_ptr(), buf.len() as u32) };
    if len == 0 {
        return PathBuf::from(r"C:\Windows");
    }
    if (len as usize) >= buf.len() {
        buf.resize(len as usize + 1, 0);
        let len2 = unsafe { GetWindowsDirectoryW(buf.as_mut_ptr(), buf.len() as u32) };
        if len2 == 0 || (len2 as usize) >= buf.len() {
            return PathBuf::from(r"C:\Windows");
        }
        return PathBuf::from(OsString::from_wide(&buf[..len2 as usize]));
    }
    PathBuf::from(OsString::from_wide(&buf[..len as usize]))
}

pub fn oem_codepage() -> u32 {
    unsafe { GetOEMCP() }
}

pub fn is_dbcs_lead_byte(cp: u32, byte: u8) -> bool {
    unsafe { IsDBCSLeadByteEx(cp, byte) != 0 }
}

pub fn decode_oem_bytes(bytes: &[u8]) -> String {
    let cp = oem_codepage();
    decode_bytes_with_codepage(bytes, cp)
}

pub fn decode_bytes_with_codepage(bytes: &[u8], cp: u32) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    let needed = unsafe {
        MultiByteToWideChar(
            cp,
            0,
            bytes.as_ptr(),
            bytes.len() as i32,
            ptr::null_mut(),
            0,
        )
    };
    if needed <= 0 {
        return String::from_utf8_lossy(bytes).into_owned();
    }
    let mut wide = vec![0u16; needed as usize];
    let written = unsafe {
        MultiByteToWideChar(
            cp,
            0,
            bytes.as_ptr(),
            bytes.len() as i32,
            wide.as_mut_ptr(),
            needed,
        )
    };
    if written <= 0 {
        return String::from_utf8_lossy(bytes).into_owned();
    }
    String::from_utf16_lossy(&wide[..written as usize])
}

pub fn local_timestamp_hms() -> String {
    let mut st = unsafe { std::mem::zeroed() };
    unsafe {
        GetLocalTime(&mut st);
    }
    format!("{:02}:{:02}:{:02}", st.wHour, st.wMinute, st.wSecond)
}

/// Creates `path`, which must not exist yet. Windows grants this handle the access that it asks for,
/// even when `sddl` grants nobody that access.
pub fn create_new_file(
    path: &Path,
    access: u32,
    share: u32,
    sddl: &str,
) -> std::io::Result<fs::File> {
    let descriptor = SecurityDescriptor::from_sddl(sddl).map_err(std::io::Error::other)?;
    let attributes = descriptor.as_security_attributes(false);
    let wide = to_wide(path.as_os_str());
    let handle = unsafe {
        CreateFileW(
            wide.as_ptr(),
            access,
            share,
            &attributes,
            CREATE_NEW,
            FILE_ATTRIBUTE_NORMAL,
            ptr::null_mut(),
        )
    };
    file_from_handle(handle)
}

/// Opens the file of `file` once more. No path is involved, so nothing can lead the open elsewhere.
pub fn reopen_file(file: &fs::File, access: u32, share: u32) -> std::io::Result<fs::File> {
    file_from_handle(unsafe { ReOpenFile(file.as_raw_handle(), access, share, 0) })
}

fn file_from_handle(handle: HANDLE) -> std::io::Result<fs::File> {
    if handle == INVALID_HANDLE_VALUE {
        return Err(std::io::Error::last_os_error());
    }
    Ok(unsafe { fs::File::from_raw_handle(handle) })
}

/// The path of the open file, with every link on the way resolved, in the form `\\?\C:\...`.
pub fn final_path_of(file: &fs::File) -> Option<String> {
    let mut buffer = vec![0u16; 1024];
    loop {
        let written = unsafe {
            GetFinalPathNameByHandleW(
                file.as_raw_handle(),
                buffer.as_mut_ptr(),
                buffer.len() as u32,
                FILE_NAME_NORMALIZED | VOLUME_NAME_DOS,
            )
        } as usize;
        if written == 0 {
            return None;
        }
        if written < buffer.len() {
            return String::from_utf16(&buffer[..written]).ok();
        }
        buffer.resize(written, 0);
    }
}
