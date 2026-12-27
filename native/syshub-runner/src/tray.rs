use std::collections::VecDeque;
use std::ffi::c_void;
use std::ptr;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Arc, Mutex, mpsc};
use std::time::Duration;

use windows_sys::Win32::Foundation::{
    FreeLibrary, GetLastError, HINSTANCE, HWND, LPARAM, LRESULT, POINT, WPARAM,
};
use windows_sys::Win32::System::LibraryLoader::{
    GetModuleHandleW, GetProcAddress, LoadLibraryW,
};
use windows_sys::Win32::UI::Controls::LIM_SMALL;
use windows_sys::Win32::UI::Shell::{
    NIF_ICON, NIF_INFO, NIF_MESSAGE, NIF_SHOWTIP, NIF_TIP, NIIF_ERROR, NIIF_NOSOUND, NIM_ADD,
    NIM_DELETE, NIM_MODIFY, NIM_SETVERSION, NIN_SELECT, NINF_KEY, NOTIFYICON_VERSION_4,
    NOTIFYICONDATAW, Shell_NotifyIconW,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    AppendMenuW, ChangeWindowMessageFilterEx, CreatePopupMenu, CreateWindowExW, DefWindowProcW,
    DestroyIcon, DestroyMenu, DestroyWindow, DispatchMessageW, GWLP_USERDATA, GetCursorPos,
    GetMessageW, GetWindowLongPtrW, HICON, IDI_APPLICATION, IsWindow, LoadIconW, MF_SEPARATOR,
    MF_STRING, MSG, MSGFLT_ALLOW, PostMessageW, PostQuitMessage, RegisterClassExW,
    RegisterWindowMessageW, SetForegroundWindow, SetMenuDefaultItem, SetWindowLongPtrW,
    TPM_BOTTOMALIGN, TPM_LEFTALIGN, TPM_RIGHTBUTTON, TrackPopupMenuEx, TranslateMessage,
    UnregisterClassW, WM_APP, WM_CLOSE, WM_COMMAND, WM_CONTEXTMENU, WM_CREATE, WM_DESTROY,
    WM_ENDSESSION, WM_NULL, WM_QUERYENDSESSION, WNDCLASSEXW, WS_OVERLAPPEDWINDOW,
};

use crate::win32::to_wide;

const WM_TRAY_CALLBACK: u32 = WM_APP + 1;
const WM_TRAY_QUIT: u32 = WM_APP + 2;
const WM_TRAY_NOTIFY: u32 = WM_APP + 3;
const NIN_KEYSELECT: u32 = NIN_SELECT | NINF_KEY;
const TRAY_ICON_ID: u32 = 1;
const IDI_APP_ICON: usize = 1;
pub const MAX_PINNED_TRAY_ITEMS: usize = 10;

const CMD_OPEN_UI: u32 = 1001;
const CMD_OPEN_TOOLS_FOLDER: u32 = 1002;
const CMD_EXIT: u32 = 1003;
const CMD_PINNED_BASE: u32 = 2000;

#[derive(Debug, Clone)]
pub struct PinnedMenuItem {
    pub tool_id: String,
    pub display_name: String,
}

#[derive(Debug, Clone)]
pub enum TrayEvent {
    OpenUi,
    LaunchPinned(String),
    OpenToolsFolder,
    ExitRequested,
    SystemShutdown,
}

#[derive(Debug, Clone)]
pub struct TrayDiagnostics {
    pub hwnd_raw: isize,
    pub taskbar_created_msg: u32,
    pub add_count: Arc<AtomicU32>,
    pub last_add_ok: Arc<AtomicBool>,
    pub notify_count: Arc<AtomicU32>,
    pub last_notify_ok: Arc<AtomicBool>,
}

pub struct TrayHost {
    hwnd_raw: isize,
    show_icon: bool,
    pinned_items: Arc<Mutex<Vec<PinnedMenuItem>>>,
    pending_notifications: Arc<Mutex<VecDeque<(String, String)>>>,
    diagnostics: TrayDiagnostics,
    thread: Option<std::thread::JoinHandle<()>>,
}

struct TrayWindowState {
    wm_taskbar_created: u32,
    hicon: HICON,
    owns_icon: bool,
    events_tx: mpsc::Sender<TrayEvent>,
    pinned_items: Arc<Mutex<Vec<PinnedMenuItem>>>,
    pending_notifications: Arc<Mutex<VecDeque<(String, String)>>>,
    active_menu_pinned_snapshot: Mutex<Vec<String>>,
    registration: IconRegistration,
}

struct IconRegistration {
    enabled: bool,
    add_count: Arc<AtomicU32>,
    last_add_ok: Arc<AtomicBool>,
    notify_count: Arc<AtomicU32>,
    last_notify_ok: Arc<AtomicBool>,
}

impl TrayHost {
    pub fn start(
        class_suffix: &str,
        is_elevated: bool,
        show_icon: bool,
        initial_pinned: Vec<PinnedMenuItem>,
        events_tx: mpsc::Sender<TrayEvent>,
    ) -> Result<Self, String> {
        let pinned_items = Arc::new(Mutex::new(initial_pinned));
        let pinned_clone = Arc::clone(&pinned_items);
        let pending_notifications = Arc::new(Mutex::new(VecDeque::new()));
        let pending_clone = Arc::clone(&pending_notifications);
        let add_count = Arc::new(AtomicU32::new(0));
        let last_add_ok = Arc::new(AtomicBool::new(false));
        let notify_count = Arc::new(AtomicU32::new(0));
        let last_notify_ok = Arc::new(AtomicBool::new(false));
        let registration = IconRegistration {
            enabled: show_icon,
            add_count: Arc::clone(&add_count),
            last_add_ok: Arc::clone(&last_add_ok),
            notify_count: Arc::clone(&notify_count),
            last_notify_ok: Arc::clone(&last_notify_ok),
        };
        let class_name = format!("SysHubTrayHostClass_{class_suffix}");

        let (ready_tx, ready_rx) = mpsc::sync_channel::<Result<(isize, u32), String>>(1);

        let handle = std::thread::Builder::new()
            .name("syshub-tray".to_string())
            .spawn(move || {
                run_tray_thread(
                    &class_name,
                    is_elevated,
                    events_tx,
                    pinned_clone,
                    pending_clone,
                    registration,
                    ready_tx,
                );
            })
            .map_err(|e| format!("Failed to spawn tray thread: {e}"))?;

        let (hwnd_raw, taskbar_msg) = ready_rx
            .recv()
            .map_err(|_| "Tray thread exited before initialization".to_string())??;

        Ok(Self {
            hwnd_raw,
            show_icon,
            pinned_items,
            pending_notifications,
            diagnostics: TrayDiagnostics {
                hwnd_raw,
                taskbar_created_msg: taskbar_msg,
                add_count,
                last_add_ok,
                notify_count,
                last_notify_ok,
            },
            thread: Some(handle),
        })
    }

    pub fn update_pinned(&self, items: Vec<PinnedMenuItem>) {
        if let Ok(mut guard) = self.pinned_items.lock() {
            *guard = items.into_iter().take(MAX_PINNED_TRAY_ITEMS).collect();
        }
    }

    pub fn notify_error(&self, title: &str, message: &str) {
        if !self.show_icon || self.hwnd_raw == 0 {
            return;
        }
        if let Ok(mut queue) = self.pending_notifications.lock() {
            queue.push_back((title.to_string(), message.to_string()));
        }
        let hwnd = self.hwnd_raw as HWND;
        unsafe {
            if IsWindow(hwnd) != 0 {
                PostMessageW(hwnd, WM_TRAY_NOTIFY, 0, 0);
            }
        }
    }

    pub fn diagnostics(&self) -> &TrayDiagnostics {
        &self.diagnostics
    }

    pub fn shutdown(&mut self) {
        if self.hwnd_raw != 0 {
            let hwnd = self.hwnd_raw as HWND;
            unsafe {
                if IsWindow(hwnd) != 0 {
                    PostMessageW(hwnd, WM_TRAY_QUIT, 0, 0);
                }
            }
            self.hwnd_raw = 0;
        }
        if let Some(t) = self.thread.take() {
            let _ = t.join();
        }
    }
}

impl Drop for TrayHost {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn run_tray_thread(
    class_name: &str,
    is_elevated: bool,
    events_tx: mpsc::Sender<TrayEvent>,
    pinned_items: Arc<Mutex<Vec<PinnedMenuItem>>>,
    pending_notifications: Arc<Mutex<VecDeque<(String, String)>>>,
    registration: IconRegistration,
    ready_tx: mpsc::SyncSender<Result<(isize, u32), String>>,
) {
    let hinstance: HINSTANCE = unsafe { GetModuleHandleW(ptr::null()) };
    let class_w = to_wide(class_name);
    let title_w = to_wide("SysHub");
    let taskbar_msg_w = to_wide("TaskbarCreated");
    let wm_taskbar_created = unsafe { RegisterWindowMessageW(taskbar_msg_w.as_ptr()) };

    let wc = WNDCLASSEXW {
        cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
        style: 0,
        lpfnWndProc: Some(tray_wnd_proc),
        cbClsExtra: 0,
        cbWndExtra: 0,
        hInstance: hinstance,
        hIcon: ptr::null_mut(),
        hCursor: ptr::null_mut(),
        hbrBackground: ptr::null_mut(),
        lpszMenuName: ptr::null(),
        lpszClassName: class_w.as_ptr(),
        hIconSm: ptr::null_mut(),
    };

    let atom = unsafe { RegisterClassExW(&wc) };
    if atom == 0 {
        let err = unsafe { GetLastError() };
        let _ = ready_tx.send(Err(format!("RegisterClassExW failed (err={err})")));
        return;
    }

    let (hicon, owns_icon) = load_tray_icon(hinstance);
    let state = Box::new(TrayWindowState {
        wm_taskbar_created,
        hicon,
        owns_icon,
        events_tx,
        pinned_items,
        pending_notifications,
        active_menu_pinned_snapshot: Mutex::new(Vec::new()),
        registration,
    });
    let state_ptr = Box::into_raw(state);

    // Hidden TOP-LEVEL window (NOT HWND_MESSAGE, which misses Explorer's TaskbarCreated broadcast).
    let hwnd = unsafe {
        CreateWindowExW(
            0,
            class_w.as_ptr(),
            title_w.as_ptr(),
            WS_OVERLAPPEDWINDOW,
            0,
            0,
            0,
            0,
            ptr::null_mut(),
            ptr::null_mut(),
            hinstance,
            state_ptr.cast::<c_void>(),
        )
    };

    if hwnd.is_null() {
        let err = unsafe { GetLastError() };
        unsafe {
            let boxed = Box::from_raw(state_ptr);
            if boxed.owns_icon && !boxed.hicon.is_null() {
                DestroyIcon(boxed.hicon);
            }
            UnregisterClassW(class_w.as_ptr(), hinstance);
        }
        let _ = ready_tx.send(Err(format!("CreateWindowExW failed (err={err})")));
        return;
    }

    if is_elevated && wm_taskbar_created != 0 {
        unsafe {
            ChangeWindowMessageFilterEx(hwnd, wm_taskbar_created, MSGFLT_ALLOW, ptr::null_mut());
        }
    }

    unsafe {
        let st = &*state_ptr;
        add_tray_icon(hwnd, st);
    }

    let _ = ready_tx.send(Ok((hwnd as isize, wm_taskbar_created)));

    let mut msg: MSG = unsafe { std::mem::zeroed() };
    loop {
        let ret = unsafe { GetMessageW(&mut msg, ptr::null_mut(), 0, 0) };
        if ret <= 0 {
            break;
        }
        unsafe {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    unsafe {
        remove_tray_icon(hwnd, &*state_ptr);
        if IsWindow(hwnd) != 0 {
            DestroyWindow(hwnd);
        }
        let boxed = Box::from_raw(state_ptr);
        if boxed.owns_icon && !boxed.hicon.is_null() {
            DestroyIcon(boxed.hicon);
        }
        UnregisterClassW(class_w.as_ptr(), hinstance);
    }
}

fn load_tray_icon(hinstance: HINSTANCE) -> (HICON, bool) {
    // Dynamically resolve LoadIconMetric from comctl32.dll (v6 via syshub.manifest in SysHub.exe)
    // so test harnesses without a ComCtl32 v6 manifest never fail with STATUS_ENTRYPOINT_NOT_FOUND.
    type LoadIconMetricFn =
        unsafe extern "system" fn(HINSTANCE, *const u16, i32, *mut HICON) -> i32;

    let comctl_w = to_wide("comctl32.dll");
    let hmod = unsafe { LoadLibraryW(comctl_w.as_ptr()) };
    if !hmod.is_null() {
        let proc_ptr = unsafe { GetProcAddress(hmod, c"LoadIconMetric".as_ptr().cast::<u8>()) };
        let mut loaded: HICON = ptr::null_mut();
        if let Some(f) = proc_ptr {
            let load_fn: LoadIconMetricFn = unsafe { std::mem::transmute(f) };
            let hr = unsafe { load_fn(hinstance, IDI_APP_ICON as *const u16, LIM_SMALL, &mut loaded) };
            if hr >= 0 && !loaded.is_null() {
                unsafe {
                    FreeLibrary(hmod);
                }
                return (loaded, true);
            }
        }
        unsafe {
            FreeLibrary(hmod);
        }
    }

    let fallback = unsafe { LoadIconW(ptr::null_mut(), IDI_APPLICATION) };
    (fallback, false)
}

fn build_notify_icon_data(hwnd: HWND, hicon: HICON) -> NOTIFYICONDATAW {
    let mut nid: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
    nid.cbSize = std::mem::size_of::<NOTIFYICONDATAW>() as u32;
    nid.hWnd = hwnd;
    nid.uID = TRAY_ICON_ID;
    nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
    nid.uCallbackMessage = WM_TRAY_CALLBACK;
    nid.hIcon = hicon;
    let tip = to_wide("SysHub — Microsoft Sysinternals Suite");
    let copy_len = tip.len().min(nid.szTip.len());
    nid.szTip[..copy_len].copy_from_slice(&tip[..copy_len]);
    nid.Anonymous.uVersion = NOTIFYICON_VERSION_4;
    nid
}

fn copy_wide_truncated(buf: &mut [u16], text: &str) {
    buf.fill(0);
    let max_units = buf.len().saturating_sub(1);
    let mut written = 0usize;
    for ch in text.chars() {
        let len = ch.len_utf16();
        if written + len > max_units {
            break;
        }
        ch.encode_utf16(&mut buf[written..written + len]);
        written += len;
    }
}

pub fn build_info_notify_icon_data(hwnd: HWND, title: &str, message: &str) -> NOTIFYICONDATAW {
    let mut nid: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
    nid.cbSize = std::mem::size_of::<NOTIFYICONDATAW>() as u32;
    nid.hWnd = hwnd;
    nid.uID = TRAY_ICON_ID;
    nid.uFlags = NIF_INFO;
    nid.dwInfoFlags = NIIF_ERROR | NIIF_NOSOUND;
    copy_wide_truncated(&mut nid.szInfoTitle, title);
    copy_wide_truncated(&mut nid.szInfo, message);
    nid
}

fn show_tray_notification(hwnd: HWND, st: &TrayWindowState, title: &str, message: &str) -> bool {
    if !st.registration.enabled {
        return false;
    }
    let nid = build_info_notify_icon_data(hwnd, title, message);
    let ok = unsafe { Shell_NotifyIconW(NIM_MODIFY, &nid) } != 0;
    st.registration.notify_count.fetch_add(1, Ordering::SeqCst);
    st.registration.last_notify_ok.store(ok, Ordering::SeqCst);
    ok
}

fn add_tray_icon(hwnd: HWND, st: &TrayWindowState) -> bool {
    if !st.registration.enabled {
        return false;
    }
    let nid = build_notify_icon_data(hwnd, st.hicon);
    let mut ok = false;
    for attempt in 0..3 {
        if unsafe { Shell_NotifyIconW(NIM_ADD, &nid) } != 0 {
            ok = true;
            break;
        }
        if attempt < 2 {
            std::thread::sleep(Duration::from_millis(50 * (attempt + 1) as u64));
        }
    }
    if ok {
        unsafe {
            Shell_NotifyIconW(NIM_SETVERSION, &nid);
        }
    }
    st.registration.add_count.fetch_add(1, Ordering::SeqCst);
    st.registration.last_add_ok.store(ok, Ordering::SeqCst);
    ok
}

fn remove_tray_icon(hwnd: HWND, st: &TrayWindowState) {
    if !st.registration.enabled {
        return;
    }
    let mut nid: NOTIFYICONDATAW = unsafe { std::mem::zeroed() };
    nid.cbSize = std::mem::size_of::<NOTIFYICONDATAW>() as u32;
    nid.hWnd = hwnd;
    nid.uID = TRAY_ICON_ID;
    unsafe {
        Shell_NotifyIconW(NIM_DELETE, &nid);
    }
}

unsafe extern "system" fn tray_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    if msg == WM_CREATE {
        let cs = unsafe {
            &*(lparam as *const windows_sys::Win32::UI::WindowsAndMessaging::CREATESTRUCTW)
        };
        unsafe {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, cs.lpCreateParams as isize);
        }
        return 0;
    }

    let state_ptr = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut TrayWindowState };
    if state_ptr.is_null() {
        return unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) };
    }
    let st = unsafe { &*state_ptr };

    if st.wm_taskbar_created != 0 && msg == st.wm_taskbar_created {
        remove_tray_icon(hwnd, st);
        let ok = add_tray_icon(hwnd, st);
        return if ok { 1 } else { 0 };
    }

    match msg {
        WM_TRAY_CALLBACK => {
            // Under NOTIFYICON_VERSION_4, handle NIN_SELECT/NIN_KEYSELECT (left-click/keyboard)
            // and WM_CONTEXTMENU (right-click/keyboard) so clicks and context menus never fire twice.
            let event = (lparam & 0xFFFF) as u32;
            match event {
                NIN_SELECT | NIN_KEYSELECT => {
                    let _ = st.events_tx.send(TrayEvent::OpenUi);
                }
                WM_CONTEXTMENU => {
                    let mut cursor = POINT { x: 0, y: 0 };
                    let anchor = if unsafe { GetCursorPos(&mut cursor) } != 0 {
                        cursor
                    } else {
                        POINT {
                            x: (wparam & 0xFFFF) as u16 as i16 as i32,
                            y: ((wparam >> 16) & 0xFFFF) as u16 as i16 as i32,
                        }
                    };
                    show_context_menu(hwnd, st, anchor);
                }
                _ => {}
            }
            0
        }
        WM_COMMAND => {
            let cmd = (wparam & 0xFFFF) as u32;
            match cmd {
                CMD_OPEN_UI => {
                    let _ = st.events_tx.send(TrayEvent::OpenUi);
                }
                CMD_OPEN_TOOLS_FOLDER => {
                    let _ = st.events_tx.send(TrayEvent::OpenToolsFolder);
                }
                CMD_EXIT => {
                    let _ = st.events_tx.send(TrayEvent::ExitRequested);
                }
                c if c >= CMD_PINNED_BASE => {
                    let idx = (c - CMD_PINNED_BASE) as usize;
                    let snapped = st
                        .active_menu_pinned_snapshot
                        .lock()
                        .ok()
                        .and_then(|ids| ids.get(idx).cloned());
                    let fallback = if snapped.is_none() {
                        st.pinned_items
                            .lock()
                            .ok()
                            .and_then(|items| items.get(idx).map(|item| item.tool_id.clone()))
                    } else {
                        None
                    };
                    if let Some(tool_id) = snapped.or(fallback) {
                        let _ = st.events_tx.send(TrayEvent::LaunchPinned(tool_id));
                    }
                }
                _ => {}
            }
            0
        }
        WM_CLOSE => {
            // Non-forced taskkill sends WM_CLOSE to top-level windows: initiate clean exit!
            let _ = st.events_tx.send(TrayEvent::ExitRequested);
            remove_tray_icon(hwnd, st);
            unsafe {
                DestroyWindow(hwnd);
            }
            0
        }
        WM_QUERYENDSESSION => 1,
        WM_ENDSESSION => {
            if wparam != 0 {
                let _ = st.events_tx.send(TrayEvent::SystemShutdown);
            }
            0
        }
        WM_TRAY_NOTIFY => {
            let items: Vec<(String, String)> = st
                .pending_notifications
                .lock()
                .map(|mut q| q.drain(..).collect())
                .unwrap_or_default();
            for (title, message) in items {
                show_tray_notification(hwnd, st, &title, &message);
            }
            0
        }
        WM_TRAY_QUIT => {
            remove_tray_icon(hwnd, st);
            unsafe {
                DestroyWindow(hwnd);
            }
            0
        }
        WM_DESTROY => {
            remove_tray_icon(hwnd, st);
            unsafe {
                PostQuitMessage(0);
            }
            0
        }
        _ => unsafe { DefWindowProcW(hwnd, msg, wparam, lparam) },
    }
}

fn show_context_menu(hwnd: HWND, st: &TrayWindowState, anchor: POINT) {
    let menu = unsafe { CreatePopupMenu() };
    if menu.is_null() {
        return;
    }

    let open_w = to_wide("Open SysHub");
    unsafe {
        AppendMenuW(menu, MF_STRING, CMD_OPEN_UI as usize, open_w.as_ptr());
        SetMenuDefaultItem(menu, CMD_OPEN_UI, 0);
    }

    let pinned_snapshot: Vec<PinnedMenuItem> = st
        .pinned_items
        .lock()
        .map(|v| v.iter().take(MAX_PINNED_TRAY_ITEMS).cloned().collect())
        .unwrap_or_default();

    if let Ok(mut snap_ids) = st.active_menu_pinned_snapshot.lock() {
        *snap_ids = pinned_snapshot
            .iter()
            .map(|item| item.tool_id.clone())
            .collect();
    }

    if !pinned_snapshot.is_empty() {
        unsafe {
            AppendMenuW(menu, MF_SEPARATOR, 0, ptr::null());
        }
        for (i, item) in pinned_snapshot.iter().enumerate() {
            let label_w = to_wide(&item.display_name);
            unsafe {
                AppendMenuW(
                    menu,
                    MF_STRING,
                    (CMD_PINNED_BASE as usize) + i,
                    label_w.as_ptr(),
                );
            }
        }
    }

    let folder_w = to_wide("Open Tools Folder");
    let exit_w = to_wide("Exit");
    unsafe {
        AppendMenuW(menu, MF_SEPARATOR, 0, ptr::null());
        AppendMenuW(
            menu,
            MF_STRING,
            CMD_OPEN_TOOLS_FOLDER as usize,
            folder_w.as_ptr(),
        );
        AppendMenuW(menu, MF_STRING, CMD_EXIT as usize, exit_w.as_ptr());
    }

    unsafe {
        SetForegroundWindow(hwnd);
        TrackPopupMenuEx(
            menu,
            TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_RIGHTBUTTON,
            anchor.x,
            anchor.y,
            hwnd,
            ptr::null(),
        );
        // Required per MSDN so the popup menu dismisses cleanly on outside click
        PostMessageW(hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu);
    }
}
