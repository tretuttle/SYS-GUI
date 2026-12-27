mod common;

use std::fs;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::ptr;
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::{Duration, Instant};

use common::rights_of_the_users_other_programs;
use serde_json::{Value, json};
use windows_sys::Win32::Foundation::{ERROR_ACCESS_DENIED, GetLastError, LocalFree};
use windows_sys::Win32::Security::{
    AdjustTokenPrivileges, LUID_AND_ATTRIBUTES, LookupPrivilegeValueW, SE_BACKUP_NAME, SE_DEBUG_NAME,
    SE_RESTORE_NAME, SE_TAKE_OWNERSHIP_NAME, TOKEN_ADJUST_PRIVILEGES, TOKEN_QUERY,
};
use windows_sys::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
};
use windows_sys::Win32::System::Threading::{
    CREATE_NO_WINDOW, CreateProcessW, GetCurrentProcess, GetProcessInformation, OpenProcess,
    OpenProcessToken, PROCESS_INFORMATION, PROCESS_PROTECTION_LEVEL_INFORMATION,
    PROCESS_QUERY_INFORMATION, PROCESS_QUERY_LIMITED_INFORMATION, PROCESS_TERMINATE,
    PROTECTION_LEVEL_NONE, ProcessProtectionLevelInfo, STARTUPINFOW, TerminateProcess,
    WaitForSingleObject,
};
use windows_sys::Win32::UI::Shell::CommandLineToArgvW;

use syshub_runner::acquire::{
    AcquireEdition, AcquireOptions, AcquireOutcome, InstalledEdition, WINGET_UPDATE_NOT_APPLICABLE,
    did_attempt_succeed, plan_acquire_attempts, run_acquire_in_env,
};
use syshub_runner::discovery::{
    DiscoveryEnvironment, DiscoverySnapshot, discover_in_env,
};
use syshub_runner::inspect::{
    DeniedAction, InspectFacet, InspectFacts, InspectTarget, InspectToolsConfig, KillTarget,
    MAX_HANDLE_ROWS, ParsedDlls, ParsedHandles, ProcessClass, classify_process,
    classify_restriction, decode_command_line, denied_message, parse_target_dlls,
    parse_target_handles, read_command_line, run_process_inspect, run_process_kill,
};
use syshub_runner::launch::{
    LaunchError, PreparedShellExec, find_windows_terminal_exe_in, format_wt_terminal_parameters,
    prepare_tool_launch_by_rule, resolve_cmd_exe,
};
use syshub_runner::pipe::PipeClientConnection;
use syshub_runner::protocol::{
    InspectRestriction, MonitorInspectReply, PROTOCOL_VERSION, ProcessDllRow, ProcessHandleRow,
};
use syshub_runner::settings::HubSettings;
use syshub_runner::supervise::{CancelSignal, Supervisor};
use syshub_runner::trust::{TrustRule, UserRights};
use syshub_runner::win32::{
    OwnedHandle, RawProcessProbe, RunnerIdentity, SecurityDescriptor, from_wide_ptr,
    is_current_process_elevated, is_path_strictly_inside, is_process_handle_alive,
    open_process_for_query, probe_process_handle, process_creation_time, snapshot_process_edges,
    system_directory, to_wide, windows_directory,
};

const SYSTEM_PID: u32 = 4;
/// Windows does not say which file this process runs, so only the path decides.
const IDLE_PID: u32 = 0;

/// Security descriptors for a test's own child. They decide what Windows lets the runner open.
const GRANT_EVERYTHING: &str = "D:(A;;GA;;;WD)";
const GRANT_ONLY_QUERY: &str = "D:(A;;0x1400;;;WD)";
const GRANT_ONLY_LIMITED_QUERY: &str = "D:(A;;0x1000;;;WD)";
const GRANT_ONLY_SYNCHRONIZE: &str = "D:(A;;0x100000;;;WD)";

/// Turns off the privileges that override the permissions of files and processes, until it is dropped. Windows
/// gives them to an elevated program turned off, but a shell can hand them down turned on: PowerShell does
/// that with the one for debugging, and SSH with all of them.
struct PermissionsCount {
    token: OwnedHandle,
    turned_off: Privileges,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct Privileges {
    count: u32,
    each: [LUID_AND_ATTRIBUTES; 4],
}

impl PermissionsCount {
    fn from_now_on() -> Self {
        let mut token = ptr::null_mut();
        let access = TOKEN_QUERY | TOKEN_ADJUST_PRIVILEGES;
        assert_ne!(unsafe { OpenProcessToken(GetCurrentProcess(), access, &mut token) }, 0);
        let mut overriding = Privileges { count: 4, ..Default::default() };
        let names = [SE_BACKUP_NAME, SE_DEBUG_NAME, SE_RESTORE_NAME, SE_TAKE_OWNERSHIP_NAME];
        for (name, privilege) in names.into_iter().zip(&mut overriding.each) {
            assert_ne!(unsafe { LookupPrivilegeValueW(ptr::null(), name, &mut privilege.Luid) }, 0);
        }
        let mut this = Self {
            token: OwnedHandle::new(token).expect("token"),
            turned_off: Privileges::default(),
        };
        let mut size = 0;
        let done = unsafe {
            AdjustTokenPrivileges(
                this.token.raw(),
                0,
                (&raw const overriding).cast(),
                size_of::<Privileges>() as u32,
                (&raw mut this.turned_off).cast(),
                &mut size,
            )
        };
        assert_ne!(done, 0, "{}", std::io::Error::last_os_error());
        this
    }
}

impl Drop for PermissionsCount {
    fn drop(&mut self) {
        let before = (&raw const self.turned_off).cast();
        unsafe {
            AdjustTokenPrivileges(self.token.raw(), 0, before, 0, ptr::null_mut(), ptr::null_mut())
        };
    }
}

/// Takes away the switch that lets CI start unsigned stand-in tools as administrator, until it is dropped.
struct TestSwitchOff(Option<std::ffi::OsString>);

impl TestSwitchOff {
    const NAME: &str = "SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR";

    fn from_now_on() -> Self {
        let before = std::env::var_os(Self::NAME);
        unsafe { std::env::remove_var(Self::NAME) };
        Self(before)
    }
}

impl Drop for TestSwitchOff {
    fn drop(&mut self) {
        if let Some(before) = &self.0 {
            unsafe { std::env::set_var(Self::NAME, before) };
        }
    }
}

fn runner_exe_path() -> PathBuf {
    PathBuf::from(env!("CARGO_BIN_EXE_SysHub"))
}

fn fake_tool_exe_path() -> PathBuf {
    let path = runner_exe_path().with_file_name("examples").join("fake_tool.exe");
    assert!(
        path.is_file(),
        "{} is missing; run `cargo build --example fake_tool` first",
        path.display()
    );
    path
}

fn unique_name(tag: &str) -> String {
    static NEXT: AtomicU32 = AtomicU32::new(0);
    let next = NEXT.fetch_add(1, Ordering::Relaxed);
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .expect("clock")
        .as_nanos();
    format!("ux-1a-{tag}-{}-{nanos}-{next}", std::process::id())
}

/// Deletes the folder when the test ends.
struct ScratchDir(PathBuf);

impl ScratchDir {
    fn new(tag: &str) -> Self {
        let dir = std::env::temp_dir().join(unique_name(tag));
        fs::create_dir_all(&dir).expect("scratch dir");
        Self(dir)
    }

    fn script(&self, name: &str, body: &str) -> PathBuf {
        let path = self.0.join(name);
        fs::write(&path, format!("@echo off\r\n{body}\r\n")).expect("write script");
        path
    }

    /// Creates a placeholder tool, along with the folders above it.
    fn tool(&self, relative: &str) -> PathBuf {
        let path = self.0.join(relative);
        fs::create_dir_all(path.parent().expect("parent")).expect("tool folder");
        fs::write(&path, "MZ").expect("write tool");
        path
    }

    /// Starts a program with this file name. It sleeps until the test ends it.
    fn start(&self, file_name: &str, extra_args: &str) -> OwnedProcess {
        let program = self.0.join(file_name);
        fs::copy(fake_tool_exe_path(), &program).expect("copy the program");
        let command_line = format!("\"{}\" --sleep 30000 {extra_args}", program.display());
        OwnedProcess::spawn(&command_line, GRANT_EVERYTHING)
    }
}

impl Drop for ScratchDir {
    fn drop(&mut self) {
        let deadline = Instant::now() + Duration::from_secs(3);
        while self.0.exists() && fs::remove_dir_all(&self.0).is_err() && Instant::now() < deadline {
            std::thread::sleep(Duration::from_millis(50));
        }
        assert!(std::thread::panicking() || !self.0.exists(), "left {} behind", self.0.display());
    }
}

/// A process this test owns. Its handle stays open until drop, so Windows cannot reuse the PID.
struct OwnedProcess {
    pid: u32,
    process: OwnedHandle,
}

impl OwnedProcess {
    /// Hands `command_line` to Windows verbatim, which makes it the ground truth.
    fn spawn(command_line: &str, sddl: &str) -> Self {
        Self::create(None, command_line, sddl)
    }

    /// Runs the file `exe` itself. Windows drops a trailing dot from a name in a command line.
    fn run(exe: &str, sddl: &str) -> Self {
        Self::create(Some(exe), &format!("\"{exe}\" --sleep 30000"), sddl)
    }

    fn create(exe: Option<&str>, command_line: &str, sddl: &str) -> Self {
        let exe_w = exe.map(to_wide);
        let descriptor = SecurityDescriptor::from_sddl(sddl).expect("security descriptor");
        let attributes = descriptor.as_security_attributes(false);
        let mut command_line_w = to_wide(command_line);
        let mut startup: STARTUPINFOW = unsafe { std::mem::zeroed() };
        startup.cb = size_of::<STARTUPINFOW>() as u32;
        let mut info: PROCESS_INFORMATION = unsafe { std::mem::zeroed() };
        let ok = unsafe {
            CreateProcessW(
                exe_w.as_ref().map_or(ptr::null(), |exe| exe.as_ptr()),
                command_line_w.as_mut_ptr(),
                &attributes,
                ptr::null(),
                0,
                CREATE_NO_WINDOW,
                ptr::null(),
                ptr::null(),
                &startup,
                &mut info,
            )
        };
        assert_ne!(ok, 0, "CreateProcessW: {}", std::io::Error::last_os_error());
        drop(OwnedHandle::new(info.hThread));
        Self {
            pid: info.dwProcessId,
            process: OwnedHandle::new(info.hProcess).expect("process handle"),
        }
    }

    fn terminate(&self) {
        unsafe {
            TerminateProcess(self.process.raw(), 0);
            WaitForSingleObject(self.process.raw(), 5000);
        }
    }
}

impl Drop for OwnedProcess {
    fn drop(&mut self) {
        self.terminate();
    }
}

fn sleeping_command_line(extra_args: &str) -> String {
    format!("\"{}\" --sleep 30000 {extra_args}", fake_tool_exe_path().display())
}

fn inspect(pid: u32, facets: &[InspectFacet], tools: &InspectToolsConfig) -> MonitorInspectReply {
    use std::sync::LazyLock;

    static SUPERVISOR: LazyLock<Supervisor> =
        LazyLock::new(|| Supervisor::new().expect("supervisor"));
    run_process_inspect(
        &SUPERVISOR.cli_root(),
        &CancelSignal::new().expect("cancel signal"),
        tools,
        1,
        InspectTarget { pid, generation: 1, runner_pid: std::process::id(), ui_pid: None },
        facets,
        MAX_HANDLE_ROWS,
    )
    .expect("inspect reply")
}

fn overview_command_line(pid: u32) -> Option<String> {
    inspect(pid, &[InspectFacet::Overview], &InspectToolsConfig::default())
        .overview
        .expect("overview facet")
        .command_line
}

#[test]
fn a_signature_verdict_is_only_about_the_file_that_the_process_runs() {
    let dir = ScratchDir::new("signature");
    let folder = |name: &str| {
        let folder = format!(r"\\?\{}\{name}", dir.0.display());
        fs::create_dir_all(&folder).expect("folder");
        folder
    };
    let start = |exe: &str, sddl: &str| {
        fs::copy(fake_tool_exe_path(), exe).expect("copy the program");
        OwnedProcess::run(exe, sddl)
    };
    // The tool receives `-nobanner -accepteula -q -c -utf8 <path>`. It exits with 1 when the file is
    // unsigned.
    let prints = |script: &str, row: &str, exit_code: i32| InspectToolsConfig {
        sigcheck_exe: Some(dir.script(
            script,
            &format!("echo Path,Verified,Date,Publisher\r\necho {row}\r\nexit {exit_code}"),
        )),
        auto_accept_eula: true,
        ..Default::default()
    };
    let by_microsoft = r#""Signed","1:00 AM 1/1/2026","Microsoft Windows""#;
    let signs_every_file = prints("every.cmd", &format!("%6,{by_microsoft}"), 0);
    let another_file = resolve_cmd_exe().display().to_string();
    let signs_another_file = prints("another.cmd", &format!("{another_file},{by_microsoft}"), 0);
    let another_unsigned = prints("unsigned.cmd", &format!("{another_file},Unsigned,,"), 1);
    let reply = |program: &OwnedProcess, tools: &InspectToolsConfig| {
        let reply = inspect(program.pid, &[InspectFacet::Signature], tools);
        serde_json::to_value(reply.signature.expect("signature facet")).expect("serialize")
    };

    let plain = start(&format!(r"{}\app.exe", folder("plain")), GRANT_EVERYTHING);
    let secretive = start(&format!(r"{}\app.exe", folder("secretive")), GRANT_ONLY_LIMITED_QUERY);
    let signed = json!({
        "status": "ready",
        "verified": "Signed",
        "isSigned": true,
        "date": "1:00 AM 1/1/2026",
        "publisher": "Microsoft Windows",
    });
    let mut not_confirmed = signed.clone();
    not_confirmed["runningFileNotConfirmed"] = json!(true);
    assert_eq!(reply(&plain, &signs_every_file), signed);

    let dotted_folder = folder("dotted");
    fs::write(format!(r"{dotted_folder}\app.exe"), "decoy").expect("decoy");
    let dotted = start(&format!(r"{dotted_folder}\app.exe."), GRANT_EVERYTHING);

    // Both streams have the file index of their file.
    let streams = format!(r"{}\app.exe", folder("streams"));
    fs::write(format!("{streams}:hidden"), "decoy").expect("decoy");
    let stream = start(&format!("{streams}:hidden."), GRANT_EVERYTHING);

    let moved = start(&format!(r"{}\app.exe", folder("before")), GRANT_EVERYTHING);
    // A virus scanner that still reads the new file blocks the rename.
    let deadline = Instant::now() + Duration::from_secs(10);
    while let Err(error) = fs::rename(dir.0.join("before"), dir.0.join("after")) {
        assert!(Instant::now() < deadline, "rename the program's folder: {error}");
        std::thread::sleep(Duration::from_millis(50));
    }
    let missing = reply(&moved, &signs_every_file);
    let decoy = format!(r"{}\app.exe", folder("before"));
    fs::write(&decoy, "decoy").expect("decoy");
    let replaced = reply(&moved, &signs_every_file);
    // An elevated shell may hold debug privilege, and then no process refuses it anything.
    if !is_current_process_elevated() {
        use syshub_runner::inspect::{RunningFile, check_image_file};
        assert_eq!(reply(&secretive, &signs_every_file), not_confirmed);
        let more_trusted = from_low_integrity(|| check_image_file(moved.pid, &decoy).map(|it| it.running));
        assert_eq!(more_trusted, Ok(RunningFile::NotConfirmed));
    }
    assert!(set_permissions(Path::new(&decoy), "D:P(A;;FR;;;WD)"));
    let unanswered = reply(&moved, &signs_every_file);

    let reads_the_program = InspectToolsConfig {
        sigcheck_exe: Some(dir.script(
            "program.cmd",
            &format!(
                "set \"p=%~6\"\r\nset \"p=%p:\\\\?\\=%\"\r\necho Path,Verified,Date,Publisher\r\n\
                 fc /b \"%p%\" \"{}\" >nul && (echo %6,{by_microsoft}) || (echo %6,Unsigned,,)",
                fake_tool_exe_path().display()
            ),
        )),
        auto_accept_eula: true,
        ..Default::default()
    };
    assert_eq!(reply(&stream, &reads_the_program), signed, "stream ends in a dot");
    assert_eq!(reply(&plain, &reads_the_program), signed, "the stand-in compares the bytes");

    for (case, reply, status, why) in [
        ("name ends in a dot", reply(&dotted, &signs_every_file), "error", "as a different file"),
        ("folder renamed", missing, "error", "cannot open"),
        ("folder replaced", replaced, "error", "not the one that is"),
        ("folder replaced, file refuses execute", unanswered, "error", "cannot open"),
        ("tool read a signed file", reply(&plain, &signs_another_file), "parse_error", "no result"),
        ("tool read an unsigned one", reply(&plain, &another_unsigned), "parse_error", "no result"),
    ] {
        let message = reply["errorMessage"].as_str().unwrap_or_default().to_string();
        assert!(message.contains(why), "{case}: {reply}");
        // Nothing here can pass for a verdict, a publisher, or a date.
        let failed = json!({
            "status": status,
            "errorCode": status,
            "errorMessage": message,
            "isSigned": false,
        });
        assert_eq!(reply, failed, "{case}");
    }
}

#[test]
fn an_image_path_must_open_the_same_file_in_both_of_its_forms() {
    use syshub_runner::inspect::{ImageFileProblem::*, RunningFile::NotConfirmed, check_image_file};

    let check = |path: &str| check_image_file(IDLE_PID, path).map(|checked| checked.running);
    let dir = ScratchDir::new("forms");
    let root = dir.0.display().to_string();
    for name in [
        "t\\app.exe",
        "t\\app.exe.",
        "t\\app.exe ",
        "t.\\app.exe",
        "t\\only.exe.",
        "t\\a\u{FFFD}.exe",
    ] {
        let file = PathBuf::from(format!(r"\\?\{root}\{name}"));
        fs::create_dir_all(file.parent().expect("parent")).expect("folder");
        fs::write(&file, name).expect("file");
    }
    // The administrative share serves the same folder as a network path, on a PC that has it.
    let share = format!(r"\\localhost\{}", root.replacen(':', "$", 1));
    let roots = [Some(root), Path::new(&share).is_dir().then_some(share)];

    for root in roots.iter().flatten() {
        for (name, expected) in [
            ("t\\app.exe", Ok(NotConfirmed)),
            ("T\\APP.EXE", Ok(NotConfirmed)),
            ("t\\app.exe.", Err(PathNamesAnotherFile)),
            ("t\\app.exe ", Err(PathNamesAnotherFile)),
            ("t.\\app.exe", Err(PathNamesAnotherFile)),
            ("t\\only.exe.", Err(PathNamesAnotherFile)),
            ("t\\a\u{FFFD}.exe", Err(UnreadablePath)),
            ("t\\missing.exe", Err(CannotOpen)),
        ] {
            let path = format!(r"{root}\{name}");
            assert_eq!(check(&path), expected, "{path:?}");
        }
    }
    let literal = format!(r"\\?\{}\t\app.exe.", dir.0.display());
    assert_eq!(check(&literal), Ok(NotConfirmed), "a path that is literal");
}

#[test]
fn an_exited_process_is_not_said_to_run_another_file() {
    use syshub_runner::inspect::{ImageFileProblem, RunningFile, check_image_file};

    let own_file = fake_tool_exe_path().display().to_string();
    let another_file = resolve_cmd_exe().display().to_string();
    let child = OwnedProcess::run(&own_file, GRANT_EVERYTHING);
    let check = |path: &str| check_image_file(child.pid, path).map(|checked| checked.running);
    assert_eq!(check(&own_file), Ok(RunningFile::Confirmed));
    assert_eq!(check(&another_file), Err(ImageFileProblem::FileIsNotRunning));
    child.terminate();
    assert_eq!(check(&own_file), Ok(RunningFile::Exited));
}

#[test]
fn a_signature_row_counts_only_for_the_copy_that_sigcheck_read() {
    use syshub_runner::inspect::parse_sigcheck_csv_for;

    let asked = r"\\?\C:\Users\Émile\AppData\Local\Temp\syshub-sigcheck\0123456789abcdef.exe";
    let row =
        |path: &str, publisher: &str| format!("\"{path}\",\"Signed\",\"\",\"{publisher}\"\r\n");
    let publisher = |rows: &str| {
        let output = format!("\u{FEFF}Path,Verified,Date,Publisher\r\n{rows}");
        parse_sigcheck_csv_for(&output, asked).and_then(|signature| signature.publisher)
    };
    // Sigcheck lower-cases only the ASCII letters of the path.
    let printed = asked.to_ascii_lowercase();
    assert_eq!(publisher(&row(&printed, "First")).as_deref(), Some("First"));
    let another = printed.replace("0123", "0124");
    for path in [&another, &asked.to_lowercase(), &printed.replace(r"\\?\", ""), ""] {
        assert_eq!(publisher(&row(path, "Microsoft Windows")), None, "printed {path}");
    }
    let own_row_second = row(&another, "First") + &row(&printed, "Second");
    assert_eq!(publisher(&own_row_second), None, "a later row can be planted");
    let own_row_first = row(&printed, "First") + &row(&printed, "Second");
    assert_eq!(publisher(&own_row_first).as_deref(), Some("First"));
}

fn real_sigcheck() -> Option<PathBuf> {
    if std::env::var_os("SYSHUB_TEST_STAND_IN_SIGCHECK").is_some() {
        return None;
    }
    syshub_runner::discovery::discover(&HubSettings::default(), false).resolve_tool_exe("sigcheck")
}

fn reads_like_sigcheck(dir: &ScratchDir, before: &str, after: &str) -> PathBuf {
    let read = match real_sigcheck() {
        Some(real) => format!("\"{}\" %*", real.display()),
        None => "set \"p=%~6\"\r\n\
                 for %%c in (a b c d e f g h i j k l m n o p q r s t u v w x y z) do call set \"p=%%p:%%c=%%c%%\"\r\n\
                 echo Path,Verified\r\n\
                 fc /b \"%p%\" \"%ComSpec%\" >nul && (echo \"%p%\",Signed) || (echo \"%p%\",Unsigned)"
            .to_string(),
    };
    let step = |step: &str| if step.is_empty() { String::new() } else { format!("({step}) >nul 2>nul") };
    let (before, after) = (step(before), step(after));
    let script =
        format!("cd /d \"%~dp0\"\r\n{before}\r\n{read}\r\nset rc=%errorlevel%\r\n{after}\r\nexit /b %rc%");
    dir.script("sigcheck.cmd", &script)
}

/// A virus scanner that still reads a new file blocks the rename for a moment.
fn rename_while_running(from: &Path, to: &Path) {
    let deadline = Instant::now() + Duration::from_secs(10);
    while let Err(error) = fs::rename(from, to) {
        assert!(Instant::now() < deadline, "rename {}: {error}", from.display());
        std::thread::sleep(Duration::from_millis(50));
    }
}

#[test]
fn a_folder_link_cannot_show_sigcheck_a_signed_file_in_place_of_the_program() {
    let dir = ScratchDir::new("link");
    for folder in ["app", "decoy"] {
        fs::create_dir(dir.0.join(folder)).expect("folder");
    }
    fs::copy(resolve_cmd_exe(), dir.0.join(r"decoy\app.exe")).expect("decoy");
    let child = dir.start(r"app\app.exe", "");
    rename_while_running(&dir.0.join("app"), &dir.0.join("moved"));
    link_folder(&dir.0.join("app"), &dir.0.join("moved"));
    let sigcheck = reads_like_sigcheck(
        &dir,
        r"rd app && mklink /j app decoy",
        r"rd app && mklink /j app moved",
    );
    let reply = signature_from(&sigcheck, &child);
    assert_eq!(reply.verified.as_deref(), Some("Unsigned"), "{reply:?}");
}

#[test]
fn a_file_whose_name_differs_only_in_case_cannot_pass_for_the_program() {
    let dir = ScratchDir::new("case");
    let folder = dir.0.join("cs");
    fs::create_dir(&folder).expect("folder");
    let fsutil = Command::new("fsutil.exe")
        .args(["file", "setCaseSensitiveInfo"])
        .arg(&folder)
        .arg("enable")
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .expect("run fsutil");
    if !fsutil.status.success() {
        eprintln!(
            "SKIPPED: Windows refuses a case-sensitive folder here: {}",
            String::from_utf8_lossy(&fsutil.stdout)
        );
        return;
    }
    fs::copy(resolve_cmd_exe(), folder.join("app.exe")).expect("decoy");
    let child = dir.start(r"cs\App.exe", "");
    let swap = r"del cs\app.exe && mklink /h cs\app.exe cs\App.exe";
    let sigcheck = reads_like_sigcheck(&dir, "", swap);
    let reply = signature_from(&sigcheck, &child);
    assert_eq!(reply.verified.as_deref(), Some("Unsigned"), "{reply:?}");
}

#[test]
fn a_path_in_lower_case_must_lead_through_the_same_folders() {
    use syshub_runner::inspect::leads_to_the_same_file_in_lower_case as leads_there;

    let dir = ScratchDir::new("lower");
    let root = format!(r"\\?\{}", dir.0.display());
    let folder = dir.0.join("cs");
    fs::create_dir(&folder).expect("folder");
    let fsutil = Command::new("fsutil.exe")
        .args(["file", "setCaseSensitiveInfo"])
        .arg(&folder)
        .arg("enable")
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .expect("run fsutil");
    for name in [r"Plain\F.exe", r"cs\Sub\f.exe", r"cs\sub\f.exe", r"cs\Only\f.exe", r"cs\low\f.exe"] {
        let file = dir.0.join(name);
        fs::create_dir_all(file.parent().expect("parent")).expect("folders");
        fs::write(&file, name).expect("file");
    }
    assert!(leads_there(&format!(r"{root}\Plain\F.exe")));
    assert!(leads_there(&format!(r"{root}\cs\low\f.exe")));
    assert!(!leads_there(&format!(r"{root}\Plain\missing.exe")));
    assert!(!leads_there(&dir.0.join(r"Plain\F.exe").display().to_string()), "a path that is not literal");
    if !fsutil.status.success() {
        eprintln!(
            "SKIPPED: Windows refuses a case-sensitive folder here: {}",
            String::from_utf8_lossy(&fsutil.stdout)
        );
        return;
    }
    assert!(!leads_there(&format!(r"{root}\cs\Sub\f.exe")), "another folder in lower case");
    assert!(!leads_there(&format!(r"{root}\cs\Only\f.exe")), "no folder in lower case");
}

#[test]
fn a_program_whose_path_has_letters_beyond_ascii_gets_a_verdict() {
    let dir = ScratchDir::new("letters");
    let folder = "\u{c4}rger \u{212a} \u{1F600}";
    fs::create_dir(dir.0.join(folder)).expect("folder");
    let child = dir.start(&format!(r"{folder}\App.exe"), "");
    let reply = signature_from(&reads_like_sigcheck(&dir, "", ""), &child);
    let verdict = (&*reply.status, reply.verified.as_deref());
    assert_eq!(verdict, ("ready", Some("Unsigned")), "{reply:?}");
}

#[test]
fn while_sigcheck_reads_the_copy_nobody_can_change_it_and_the_program_file_is_free() {
    let _permissions_count = PermissionsCount::from_now_on();
    let dir = ScratchDir::new("hold");
    let child = dir.start("app.exe", "");
    let sigcheck = dir.script(
        "sigcheck.cmd",
        "cd /d \"%~dp0\"\r\n\
         set \"p=%~6\"\r\n\
         set \"p=%p:\\\\?\\=%\"\r\n\
         (echo changed>>\"%p%\") 2>nul && exit /b 3\r\n\
         ren \"%p%\" renamed.exe 2>nul && exit /b 4\r\n\
         mklink /h second.exe \"%p%\" >nul 2>nul && exit /b 5\r\n\
         icacls \"%p%\" /grant *S-1-1-0:F >nul 2>nul && exit /b 6\r\n\
         ren app.exe moved.exe || exit /b 7\r\n\
         ren moved.exe app.exe\r\n\
         echo Path,Verified\r\n\
         echo %6,Signed",
    );
    let reply = signature_from(&sigcheck, &child);
    assert_eq!(reply.verified.as_deref(), Some("Signed"), "{reply:?}");
}

#[test]
fn the_copy_is_deleted_after_the_check_and_one_left_behind_at_the_next_check() {
    let dir = ScratchDir::new("cleanup");
    let child = dir.start("app.exe", "");
    let folder = std::env::temp_dir().join("syshub-sigcheck");
    fs::create_dir_all(&folder).expect("folder");
    let [left_behind, not_a_copy] =
        ["00000000c0ffee00.exe", "00000000c0ffee00.txt"].map(|name| folder.join(name));
    for path in [&left_behind, &not_a_copy] {
        fs::write(path, "left").expect("plant");
    }
    let sigcheck = dir.script(
        "sigcheck.cmd",
        "echo %6>\"%~dp0given.txt\"\r\necho Path,Verified\r\necho %6,Signed",
    );
    let reply = signature_from(&sigcheck, &child);
    let kept = not_a_copy.exists();
    let _ = fs::remove_file(&not_a_copy);
    assert_eq!(reply.verified.as_deref(), Some("Signed"), "{reply:?}");
    let given = fs::read_to_string(dir.0.join("given.txt")).expect("the path sigcheck got");
    let given = given.trim().trim_matches('"');
    assert!(given.starts_with(r"\\?\") && given.ends_with(".exe"), "{given}");
    let given = PathBuf::from(given);
    assert!(!given.exists(), "left the copy behind: {}", given.display());
    assert!(!left_behind.exists(), "kept a copy that a check left behind");
    assert!(kept, "deleted a file that is no copy");
}

#[test]
fn a_cancelled_inspection_stops_copying_the_program_file() {
    use std::io::Write;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::System::IO::DeviceIoControl;
    const FSCTL_SET_SPARSE: u32 = 0x900c4;

    let dir = ScratchDir::new("cancel");
    let program = dir.0.join("big.exe");
    let file = fs::File::create(&program).expect("create");
    let sparse = unsafe {
        DeviceIoControl(
            file.as_raw_handle(),
            FSCTL_SET_SPARSE,
            ptr::null(),
            0,
            ptr::null_mut(),
            0,
            &mut 0,
            ptr::null_mut(),
        )
    };
    assert_ne!(sparse, 0, "no sparse file, so the test would fill the disk");
    (&file).write_all(&fs::read(fake_tool_exe_path()).expect("read")).expect("write");
    file.set_len(1 << 30).expect("grow");
    drop(file);
    let child = OwnedProcess::run(&program.display().to_string(), GRANT_EVERYTHING);
    let ran = dir.0.join("ran.txt");
    let tools = InspectToolsConfig {
        sigcheck_exe: Some(dir.script("sigcheck.cmd", "echo ran>\"%~dp0ran.txt\"")),
        auto_accept_eula: true,
        ..Default::default()
    };
    let supervisor = Supervisor::new().expect("supervisor");
    let cancel = CancelSignal::new().expect("cancel signal");
    let folder = std::env::temp_dir().join("syshub-sigcheck");
    let target = InspectTarget {
        pid: child.pid,
        generation: 1,
        runner_pid: std::process::id(),
        ui_pid: None,
    };
    let facets = [InspectFacet::Signature];
    let root = supervisor.cli_root();
    let (reply, copy) = std::thread::scope(|scope| {
        let reply = scope.spawn(|| {
            run_process_inspect(&root, &cancel, &tools, 1, target, &facets, MAX_HANDLE_ROWS)
        });
        let is_growing = |path: &PathBuf| fs::metadata(path).is_ok_and(|it| it.len() > 64 << 20);
        let copy = loop {
            let entries = fs::read_dir(&folder).into_iter().flatten().flatten();
            if let Some(copy) = entries.map(|entry| entry.path()).find(is_growing) {
                break copy;
            }
            assert!(!reply.is_finished(), "the check ended before the copy grew");
            std::thread::sleep(Duration::from_millis(5));
        };
        cancel.cancel();
        let mut largest = 0;
        while !reply.is_finished() {
            largest = largest.max(fs::metadata(&copy).map_or(0, |it| it.len()));
            std::thread::sleep(Duration::from_millis(5));
        }
        (reply.join().expect("inspect"), (copy, largest))
    });
    let (copy, largest) = copy;
    assert_eq!(reply.err().map(|(code, _)| code), Some("session_cancelled"));
    assert!(largest < 512 << 20, "copied {largest} bytes after the cancel");
    assert!(!copy.exists(), "left the copy behind: {}", copy.display());
    assert!(!ran.exists(), "sigcheck ran");
}

#[test]
fn sigcheck_says_about_the_copy_what_it_says_about_the_program_file() {
    use syshub_runner::inspect::parse_sigcheck_csv;

    let Some(sigcheck) = real_sigcheck() else {
        eprintln!("SKIPPED: no Sysinternals Suite is installed, so there is no real Sigcheck");
        return;
    };
    let dir = ScratchDir::new("fields");
    let folder = dir.0.join("Pr\u{fc}fung \u{1F600}");
    fs::create_dir(&folder).expect("folder");
    let ping = system_directory().join("PING.EXE");
    let mut changed = fs::read(&ping).expect("read ping");
    changed[0x60] ^= 1;
    let programs: [(&str, Vec<u8>, &str); 4] = [
        (
            "embedded",
            fs::read(&sigcheck).expect("read sigcheck"),
            r"-accepteula -nobanner -q -s -e C:\Windows\WinSxS",
        ),
        ("catalog", fs::read(&ping).expect("read ping"), "-n 30 127.0.0.1"),
        ("changed", changed, "-n 30 127.0.0.1"),
        ("unsigned", fs::read(fake_tool_exe_path()).expect("read fake tool"), "--sleep 30000"),
    ];
    for (name, bytes, args) in programs {
        let program = folder.join(format!("{name}.exe"));
        fs::write(&program, bytes).expect("write program");
        let command_line = format!("\"{}\" {args}", program.display());
        let child = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
        let checked = signature_from(&sigcheck, &child);
        let direct = Command::new(&sigcheck)
            .args(["-nobanner", "-accepteula", "-q", "-c", "-utf8"])
            .arg(&program)
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .expect("run sigcheck");
        let direct = parse_sigcheck_csv(&String::from_utf8_lossy(&direct.stdout)).expect("a row");
        let [checked_json, direct_json] =
            [&checked, &direct].map(|it| serde_json::to_value(it).expect("serialize"));
        assert_eq!(checked_json, direct_json, "{name}");
        let signed = name == "embedded" || name == "catalog";
        assert_eq!(checked.verified.as_deref() == Some("Signed"), signed, "{name}: {checked:?}");
    }
}

#[test]
fn a_file_that_refuses_the_question_counts_only_when_no_program_can_plant_it() {
    use syshub_runner::inspect::{ImageFileProblem, RunningFile, check_image_file};
    const READ: u32 = 0x120089;
    const READ_AND_EXECUTE: u32 = 0x1200a9;
    const WRITE_DAC: u32 = 0x40000;

    let _permissions_count = PermissionsCount::from_now_on();
    let dir = ScratchDir::new("refuses-execute");
    let child = dir.start("app.exe", "");
    let program = dir.0.join("app.exe");
    let check = || {
        check_image_file(child.pid, &program.display().to_string()).map(|checked| checked.running)
    };
    assert_eq!(check(), Ok(RunningFile::Confirmed));

    assert!(set_permissions(&program, "D:P(A;;FR;;;WD)"));
    assert_eq!(check(), Err(ImageFileProblem::CannotOpen), "its owner can change it");

    // This is what a user may do with the files of nearly every Store app.
    grant_user(&program, READ);
    grant_user(&dir.0, READ_AND_EXECUTE | WRITE_DAC);
    let _unlocked = Unlocked(vec![dir.0.clone()]);
    assert_eq!(check(), Ok(RunningFile::NotConfirmed), "nobody can change it");
    child.terminate();
    assert_eq!(check(), Ok(RunningFile::Exited));
}

fn signature_from(
    sigcheck: &Path,
    program: &OwnedProcess,
) -> syshub_runner::protocol::InspectSignatureData {
    let tools = InspectToolsConfig {
        sigcheck_exe: Some(sigcheck.to_path_buf()),
        auto_accept_eula: true,
        ..Default::default()
    };
    inspect(program.pid, &[InspectFacet::Signature], &tools).signature.expect("signature facet")
}

#[test]
fn a_program_cannot_put_a_signed_file_in_its_place_while_the_tool_runs() {
    for (renamed, swap) in [
        ("folder", r"ren app moved && md app && copy decoy app\app.exe"),
        ("file", r"ren app\app.exe moved.exe && copy decoy app\app.exe"),
    ] {
        let dir = ScratchDir::new("swap");
        fs::create_dir(dir.0.join("app")).expect("folder");
        fs::write(dir.0.join("decoy"), "decoy\r\n").expect("decoy");
        // Like the real tool, this one opens the path that it is given. Only the decoy is signed.
        let sigcheck = dir.script(
            "sigcheck.cmd",
            &format!(
                "cd /d \"%~dp0\"\r\n\
                 ({swap}) >nul 2>nul\r\n\
                 echo Path,Verified\r\n\
                 findstr /x decoy %6 >nul && (echo %6,Signed) || (echo %6,Unsigned)"
            ),
        );
        let child = dir.start(r"app\app.exe", "");
        let reply = signature_from(&sigcheck, &child);
        assert_eq!(reply.verified.as_deref(), Some("Unsigned"), "{renamed}: {reply:?}");
        assert_eq!(reply.running_file_not_confirmed, None, "{renamed}");

        // Nothing holds the file now, except perhaps a virus scanner for a moment.
        let deadline = Instant::now() + Duration::from_secs(10);
        loop {
            let output = Command::new(&sigcheck)
                .args(["-nobanner", "-accepteula", "-q", "-c", "-utf8"])
                .arg(dir.0.join(r"app\app.exe"))
                .creation_flags(CREATE_NO_WINDOW)
                .output()
                .expect("run the script");
            if String::from_utf8_lossy(&output.stdout).contains(",Signed") {
                break;
            }
            assert!(Instant::now() < deadline, "{renamed}: the runner still holds the file");
            std::thread::sleep(Duration::from_millis(50));
        }
    }
}

#[test]
fn a_file_that_another_handle_can_change_gets_no_verdict() {
    use windows_sys::Win32::Storage::FileSystem::{DELETE, FILE_APPEND_DATA};

    let dir = ScratchDir::new("changeable");
    let child = dir.start("app.exe", "");
    let sigcheck = dir.script("sigcheck.cmd", "echo Path,Verified\r\necho %6,Signed");
    // Windows lets a program append to its own file while it runs. The right to delete a file is also
    // the right to rename it.
    for right in [FILE_APPEND_DATA, DELETE] {
        let program = dir.0.join("app.exe");
        let _other = fs::OpenOptions::new().access_mode(right).open(program).expect("open");
        let reply = signature_from(&sigcheck, &child);
        assert_eq!((&*reply.status, reply.verified), ("error", None), "right {right:#x}");
        let message = reply.error_message.unwrap_or_default();
        assert!(message.contains("cannot open"), "right {right:#x}: {message}");
    }
    assert_eq!(signature_from(&sigcheck, &child).verified.as_deref(), Some("Signed"));
}

#[test]
fn a_process_that_ends_during_the_check_is_not_confirmed() {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::ERROR_IO_PENDING;
    use windows_sys::Win32::Storage::FileSystem::{FILE_FLAG_OVERLAPPED, FILE_READ_ATTRIBUTES};
    use windows_sys::Win32::System::IO::{DeviceIoControl, GetOverlappedResultEx, OVERLAPPED};
    const FSCTL_REQUEST_BATCH_OPLOCK: u32 = 0x90008;

    let dir = ScratchDir::new("ends");
    let child = dir.start("app.exe", "");
    let sigcheck = dir.script("sigcheck.cmd", "echo Path,Verified\r\necho %6,Signed");
    assert_eq!(signature_from(&sigcheck, &child).running_file_not_confirmed, None);

    // Windows holds the runner back when it opens this file, until the test closes its own handle.
    let gate = fs::OpenOptions::new()
        .access_mode(FILE_READ_ATTRIBUTES)
        .custom_flags(FILE_FLAG_OVERLAPPED)
        .open(dir.0.join("app.exe"))
        .expect("open");
    let mut opened: OVERLAPPED = unsafe { std::mem::zeroed() };
    unsafe {
        DeviceIoControl(
            gate.as_raw_handle(),
            FSCTL_REQUEST_BATCH_OPLOCK,
            ptr::null(),
            0,
            ptr::null_mut(),
            0,
            ptr::null_mut(),
            &mut opened,
        );
        assert_eq!(GetLastError(), ERROR_IO_PENDING, "no oplock, so this proves nothing");
    }
    let reply = std::thread::scope(|scope| {
        let reply = scope.spawn(|| signature_from(&sigcheck, &child));
        unsafe { GetOverlappedResultEx(gate.as_raw_handle(), &opened, &mut 0, 10_000, 0) };
        child.terminate();
        drop(gate);
        reply.join().expect("signature")
    });
    assert_eq!(reply.verified.as_deref(), Some("Signed"));
    assert_eq!(reply.running_file_not_confirmed, Some(true));
}

#[test]
fn an_unelevated_update_of_the_copy_for_everyone_says_what_to_do() {
    let pc = ScratchDir::new("copy-for-everyone");
    pc.tool(MACHINE_PORTABLE_TOOL);
    let env = DiscoveryEnvironment { program_files: Some(pc.0.join("PF")), ..empty_pc() };
    for edition in [AcquireEdition::Auto, AcquireEdition::Portable] {
        let options =
            AcquireOptions { edition, upgrade: true, interactive: false, is_elevated: false };
        let outcome = acquire_with(&HubSettings::default(), &options, &env, None);
        for part in ["installed for all users", "restart SysHub as administrator"] {
            assert!(outcome.message.contains(part), "{edition:?}: {}", outcome.message);
        }
    }
}

#[test]
fn overview_returns_the_exact_command_line_without_any_sysinternals_tool() {
    for extra_args in [
        "",
        r#""two words" "ends with a backslash\\" \"quoted\"  double  spaces "#,
        "naïve 日本語 🦀",
        &"x".repeat(32_000),
    ] {
        let command_line = sleeping_command_line(extra_args);
        let child = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
        assert_eq!(overview_command_line(child.pid), Some(command_line));
    }
}

#[test]
fn exited_process_has_no_command_line() {
    let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
    assert!(overview_command_line(child.pid).is_some());
    child.terminate();

    let reply = inspect(child.pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
    assert_eq!(reply.process_state, "exited");
    assert_eq!(reply.restriction, None);
    assert_eq!(reply.overview.expect("overview facet").command_line, None);
    assert_eq!(read_command_line(child.pid), None);
}

#[test]
fn a_reply_keeps_the_path_that_a_renamed_program_was_started_from() {
    fn file_name(path: &Value) -> Option<&str> {
        path.as_str()?.rsplit('\\').next()
    }

    let dir = ScratchDir::new("start-path");
    let child = dir.start("demo.exe", "");
    let wire = || {
        let reply = inspect(child.pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
        serde_json::to_value(reply).expect("serialize")
    };

    let started = wire();
    assert_eq!(file_name(&started["startImagePath"]), Some("demo.exe"));
    assert_eq!(file_name(&started["imagePath"]), Some("demo.exe"));

    fs::rename(dir.0.join("demo.exe"), dir.0.join("demo.exe.old")).expect("rename the program");
    let renamed = wire();
    assert_eq!(renamed["startImagePath"], started["startImagePath"]);
    assert_eq!(file_name(&renamed["imagePath"]), Some("demo.exe.old"));

    child.terminate();
    assert_eq!(wire().get("startImagePath"), None);
}

#[test]
fn command_line_text_must_lie_inside_the_bytes_windows_wrote() {
    const HEADER_BYTES: usize = 16;
    let text: Vec<u16> = "tool.exe".encode_utf16().collect();
    let text_bytes = size_of_val(text.as_slice());
    let written = HEADER_BYTES + text_bytes;

    let result = |len_bytes: usize, text_offset: isize| {
        let mut buffer = vec![0u64; 8];
        for (i, units) in text.chunks(4).enumerate() {
            buffer[2 + i] = units.iter().rev().fold(0, |word, &unit| word << 16 | u64::from(unit));
        }
        buffer[0] = (len_bytes as u64) << 16 | len_bytes as u64;
        buffer[1] = (buffer.as_ptr() as u64).wrapping_add_signed(text_offset as i64);
        buffer
    };
    let decode = |len_bytes, text_offset, written| {
        decode_command_line(&result(len_bytes, text_offset), written)
    };

    let start = HEADER_BYTES as isize;
    assert_eq!(decode(text_bytes, start, written), Some("tool.exe".to_string()));
    for (case, len_bytes, text_offset, written) in [
        ("text runs past the written bytes", text_bytes + 2, start, written),
        ("text starts past the written bytes", text_bytes, written as isize, written),
        ("text starts before the buffer", text_bytes, -8, written),
        ("text overlaps the header", text_bytes, 8, written),
        ("text starts between two UTF-16 units", text_bytes - 2, start + 1, written),
        ("header was only partly written", text_bytes, start, HEADER_BYTES - 1),
        ("header alone, text not written", text_bytes, start, HEADER_BYTES),
        ("empty text", 0, start, written),
    ] {
        assert_eq!(decode(len_bytes, text_offset, written), None, "{case}");
    }

    let half_a_unit_short = decode(text_bytes - 1, start, written);
    assert_eq!(half_a_unit_short, Some("tool.ex".to_string()), "only the cut unit is lost");

    let whole = result(text_bytes, start);
    let room = &whole[..written / 8 - 1];
    assert_eq!(decode_command_line(room, written), None, "Windows claims more than there is room for");
}

/// A program can rewrite its own command line at any time. This one switches its own between a short
/// and a long text while it reads it.
#[test]
fn a_command_line_that_grows_during_the_read_is_still_returned() {
    use std::ffi::c_void;
    use std::sync::atomic::AtomicBool;
    use windows_sys::Win32::System::Threading::RTL_USER_PROCESS_PARAMETERS;

    /// The start of the documented `PEB`, which windows-sys hides behind a feature.
    #[repr(C)]
    struct PebStart {
        reserved: [*const c_void; 4],
        parameters: *mut RTL_USER_PROCESS_PARAMETERS,
    }
    #[link(name = "ntdll", kind = "raw-dylib")]
    unsafe extern "system" {
        fn RtlGetCurrentPeb() -> *const PebStart;
    }

    let own_pid = std::process::id();
    let long = read_command_line(own_pid);
    let short: Option<String> = long.as_ref().map(|text| text.chars().take(4).collect());
    // `Length` and `MaximumLength` change together. Windows reports a size that follows the maximum.
    let lengths = unsafe {
        let parameters = (*RtlGetCurrentPeb()).parameters;
        AtomicU32::from_ptr((&raw mut (*parameters).CommandLine).cast())
    };
    let long_lengths = lengths.load(Ordering::Relaxed);
    let short_lengths = 10 << 16 | 8;
    let is_done = AtomicBool::new(false);

    let texts: Vec<_> = std::thread::scope(|scope| {
        scope.spawn(|| {
            while !is_done.load(Ordering::Relaxed) {
                for next in [short_lengths, long_lengths] {
                    lengths.store(next, Ordering::Relaxed);
                    (0..200).for_each(|_| std::hint::spin_loop());
                }
            }
        });
        let texts = (0..2_000).map(|_| read_command_line(own_pid)).collect();
        is_done.store(true, Ordering::Relaxed);
        texts
    });
    let count = |wanted: &Option<String>| texts.iter().filter(|text| *text == wanted).count();
    let (short_count, long_count) = (count(&short), count(&long));
    assert_eq!(short_count + long_count, texts.len(), "{} reads failed", count(&None));
    assert!(short_count > 0 && long_count > 0, "the length never changed");
}

#[test]
fn restriction_decision_table() {
    use InspectRestriction::*;

    let user = InspectFacts { pid: 4242, ..Default::default() };
    let admin = InspectFacts { runner_elevated: true, ..user };
    let limited_refused = |f| InspectFacts { limited_open_denied: true, ..f };
    let query_refused = |f| InspectFacts { query_open_denied: true, ..f };
    let action_refused = |f| InspectFacts { action_denied: true, ..f };
    let exited = |f| InspectFacts { exited: true, ..f };
    let system = |f| InspectFacts { pid: SYSTEM_PID, ..f };
    let level = |level, f| InspectFacts { protection_level: Some(level), ..f };

    for (case, facts, expected) in [
        ("nothing refused", user, None),
        ("limited open refused", limited_refused(user), Some(ElevationRequired)),
        ("query right refused", query_refused(user), Some(ElevationRequired)),
        ("action refused", action_refused(user), Some(ElevationRequired)),
        ("admin, nothing refused", admin, None),
        ("admin, limited open refused", limited_refused(admin), Some(AccessDenied)),
        ("admin, query right refused predicts nothing", query_refused(admin), None),
        ("admin, action refused", action_refused(admin), Some(AccessDenied)),
        ("nothing refused, not protected", level(0, user), None),
        ("action refused, not protected", level(0, action_refused(user)), Some(ElevationRequired)),
        (
            "admin, action refused, not protected",
            level(0, action_refused(admin)),
            Some(AccessDenied),
        ),
        ("System", system(limited_refused(user)), Some(Kernel)),
        ("System, nothing refused", system(user), Some(Kernel)),
        ("System, admin", system(admin), Some(Kernel)),
        ("System, admin, reported as protected", system(level(0x72, admin)), Some(Kernel)),
        ("protected light, antimalware", level(0x31, user), Some(ProtectedProcess)),
        ("protected light, LSA", level(0x41, query_refused(user)), Some(ProtectedProcess)),
        ("admin, protected light, WinTcb", level(0x61, admin), Some(ProtectedProcess)),
        ("admin, protected, WinTcb", level(0x62, action_refused(admin)), Some(ProtectedProcess)),
        ("signer without a protection type", level(0x30, user), None),
        ("audit flag without a protection type", level(0x08, admin), None),
        ("exited, limited open refused", exited(limited_refused(user)), None),
        ("exited, action refused", exited(action_refused(admin)), None),
        ("exited, protected light, antimalware", exited(level(0x31, user)), None),
    ] {
        assert_eq!(classify_restriction(&facts), expected, "{case}");
    }
}

#[test]
fn restriction_uses_the_agreed_wire_names() {
    for (restriction, wire) in [
        (InspectRestriction::Kernel, "kernel"),
        (InspectRestriction::ProtectedProcess, "protected_process"),
        (InspectRestriction::ElevationRequired, "elevation_required"),
        (InspectRestriction::AccessDenied, "access_denied"),
    ] {
        assert_eq!(serde_json::to_value(restriction).expect("serialize"), wire);
    }
}

#[test]
fn denied_message_wording_table() {
    let user = InspectFacts { pid: 4242, action_denied: true, ..Default::default() };
    let admin = InspectFacts { runner_elevated: true, ..user };
    let level = |level, f| InspectFacts { protection_level: Some(level), ..f };

    for (action, refusal) in [
        (
            DeniedAction::CheckSignature,
            "Windows did not provide this process's file path, so its signature cannot be checked.",
        ),
        (DeniedAction::ListModules, "Windows denied access to this process's loaded modules."),
        (DeniedAction::ListHandles, "Windows denied access to this process's open handles."),
        (
            DeniedAction::EndProcess { pid: 4242 },
            "Windows denied the request to end process 4242.",
        ),
        (DeniedAction::EndTree, "Windows denied the request to end a process in this tree."),
    ] {
        for (facts, advice) in [
            (
                InspectFacts { pid: SYSTEM_PID, ..user },
                "The System process is part of the Windows kernel.",
            ),
            (level(0x31, user), "Windows protects this process, even from administrators."),
            (level(0x31, admin), "Windows protects this process, even from administrators."),
            (level(0, user), "Running SysHub as administrator may help."),
            (
                user,
                "Running SysHub as administrator may help, unless Windows protects this process.",
            ),
            (
                level(0, admin),
                "SysHub already has administrator rights, so restarting it will not help.",
            ),
            (admin, "SysHub already has administrator rights, so restarting it will not help."),
            (InspectFacts { exited: true, ..user }, ""),
        ] {
            let expected = format!("{refusal} {advice}");
            assert_eq!(denied_message(action, &facts), expected.trim_end(), "{facts:?}");
        }
    }
}

/// What a refusal means for an unprotected process, given how this test process is running.
fn expected_refusal() -> InspectRestriction {
    if is_current_process_elevated() {
        InspectRestriction::AccessDenied
    } else {
        InspectRestriction::ElevationRequired
    }
}

/// What the runner knows about a process after Windows refused an action on it.
fn facts_after_refusal(pid: u32, protection_level: Option<u8>) -> InspectFacts {
    let runner_elevated = is_current_process_elevated();
    InspectFacts { pid, runner_elevated, protection_level, action_denied: true, ..Default::default() }
}

/// Runs `look` on a thread with low integrity. To that thread, a child of this test is what an
/// elevated program is to an unelevated SysHub.
fn from_low_integrity<T: Send>(look: impl FnOnce() -> T + Send) -> T {
    use windows_sys::Win32::Security::{
        CreateWellKnownSid, ImpersonateSelf, SID_AND_ATTRIBUTES, SecurityImpersonation,
        SetTokenInformation, TOKEN_ADJUST_DEFAULT, TOKEN_MANDATORY_LABEL, TokenIntegrityLevel,
        WinLowLabelSid,
    };
    use windows_sys::Win32::System::Threading::{GetCurrentThread, OpenThreadToken};

    let lower_this_thread = || unsafe {
        assert_ne!(ImpersonateSelf(SecurityImpersonation), 0);
        let mut token = ptr::null_mut();
        assert_ne!(OpenThreadToken(GetCurrentThread(), TOKEN_ADJUST_DEFAULT, 1, &mut token), 0);
        let token = OwnedHandle::new(token).expect("thread token");
        let mut sid = [0u32; 17];
        let mut sid_len = size_of_val(&sid) as u32;
        let sid = sid.as_mut_ptr().cast();
        assert_ne!(CreateWellKnownSid(WinLowLabelSid, ptr::null_mut(), sid, &mut sid_len), 0);
        let label = TOKEN_MANDATORY_LABEL { Label: SID_AND_ATTRIBUTES { Sid: sid, Attributes: 0 } };
        let label_len = size_of_val(&label) as u32;
        let label = (&raw const label).cast();
        assert_ne!(SetTokenInformation(token.raw(), TokenIntegrityLevel, label, label_len), 0);
    };
    std::thread::scope(|scope| {
        let thread = scope.spawn(|| {
            lower_this_thread();
            look()
        });
        thread.join().expect("low integrity thread")
    })
}

#[test]
fn restriction_follows_the_access_windows_really_grants() {
    let command_line = sleeping_command_line("");
    let overview = |pid| {
        let reply = inspect(pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
        let shown = reply.overview.expect("overview facet").command_line;
        (reply.process_state, reply.restriction, shown.as_ref() == Some(&command_line))
    };
    let child = |sddl| OwnedProcess::spawn(&command_line, sddl);

    let everything = child(GRANT_EVERYTHING);
    let open = overview(everything.pid);
    let query = overview(child(GRANT_ONLY_QUERY).pid);
    let limited = overview(child(GRANT_ONLY_LIMITED_QUERY).pid);
    let closed = overview(child(GRANT_ONLY_SYNCHRONIZE).pid);

    assert_eq!(open, ("alive".to_string(), None, true));
    // The runner must not ask for the right to read memory or to take handles.
    assert_eq!(query, ("alive".to_string(), None, true));
    let refused = Some(InspectRestriction::ElevationRequired);
    if is_current_process_elevated() {
        // An elevated shell may hold debug privilege, which skips both access checks.
        assert_eq!(limited.1, None);
        assert_ne!(closed.1, refused);
    } else {
        let more_trusted = from_low_integrity(|| overview(everything.pid));
        assert_eq!(more_trusted, ("alive".to_string(), refused, true));
        assert_eq!(limited, ("alive".to_string(), refused, true));
        assert_eq!(closed, ("access_denied".to_string(), refused, false));
    }
}

/// Listdlls and handle need all three rights. The runner asks for the query right only, because that
/// one gives the same answer for a process of another user or of higher integrity.
#[test]
fn the_query_right_tells_whether_windows_refuses_the_tools() {
    use windows_sys::Win32::System::Threading::{PROCESS_DUP_HANDLE, PROCESS_VM_READ};

    let grants = |pid| {
        [
            PROCESS_QUERY_LIMITED_INFORMATION,
            PROCESS_QUERY_INFORMATION,
            PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | PROCESS_DUP_HANDLE,
        ]
        .map(|access| OwnedHandle::new(unsafe { OpenProcess(access, 0, pid) }).is_some())
    };
    let child = |sddl| OwnedProcess::spawn(&sleeping_command_line(""), sddl);

    let everything = child(GRANT_EVERYTHING);
    let answers = [
        grants(everything.pid),
        from_low_integrity(|| grants(everything.pid)),
        grants(child(GRANT_ONLY_LIMITED_QUERY).pid),
        grants(child(GRANT_ONLY_SYNCHRONIZE).pid),
    ];
    for [_, query, tools] in answers {
        assert_eq!(query, tools, "{answers:?}");
    }
    if !is_current_process_elevated() {
        // The limited right is too little to tell, because Windows grants it to nearly everyone.
        let [full, limited, none] = [[true; 3], [true, false, false], [false; 3]];
        assert_eq!(answers, [full, limited, limited, none]);
        // The exception withholds only the other two. There the refused tool sets the restriction.
        assert_eq!(grants(child(GRANT_ONLY_QUERY).pid), [true, true, false]);
    }
}

/// Asks the documented Win32 API instead of the native query that the runner uses.
fn is_protected_per_win32(process: &OwnedHandle) -> bool {
    let mut info = PROCESS_PROTECTION_LEVEL_INFORMATION { ProtectionLevel: PROTECTION_LEVEL_NONE };
    let ok = unsafe {
        GetProcessInformation(
            process.raw(),
            ProcessProtectionLevelInfo,
            (&raw mut info).cast(),
            size_of_val(&info) as u32,
        )
    };
    ok != 0 && info.ProtectionLevel != PROTECTION_LEVEL_NONE
}

/// Windows can report a protection level that it does not enforce: `lsass.exe` has one while LSA protection only audits.
/// It never grants this right on a process that it does protect, not even to an administrator with SeDebugPrivilege.
fn windows_refuses_to_open(pid: u32) -> bool {
    let raw = unsafe { OpenProcess(PROCESS_QUERY_INFORMATION, 0, pid) };
    let error = unsafe { GetLastError() };
    OwnedHandle::new(raw).is_none() && error == ERROR_ACCESS_DENIED
}

fn running_pids() -> Vec<u32> {
    let snapshot = OwnedHandle::new(unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) })
        .expect("process snapshot");
    let mut entry: PROCESSENTRY32W = unsafe { std::mem::zeroed() };
    entry.dwSize = size_of::<PROCESSENTRY32W>() as u32;
    let mut pids = Vec::new();
    let mut more = unsafe { Process32FirstW(snapshot.raw(), &mut entry) };
    while more != 0 {
        pids.push(entry.th32ProcessID);
        more = unsafe { Process32NextW(snapshot.raw(), &mut entry) };
    }
    pids
}

/// Needs a protected process that this user may query. Windows lets an unelevated user query few.
#[test]
fn protected_processes_that_this_user_may_query_are_reported_as_protected() {
    let mut checked = 0;
    for pid in running_pids().into_iter().filter(|&pid| pid != SYSTEM_PID) {
        let raw = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid) };
        // The handle stays open until the next turn, so the PID cannot change owner meanwhile.
        let Some(_process) = OwnedHandle::new(raw).filter(is_protected_per_win32) else {
            continue;
        };
        let reply = inspect(pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
        if reply.process_state != "exited" {
            let enforced = windows_refuses_to_open(pid);
            let reported = reply.restriction == Some(InspectRestriction::ProtectedProcess);
            assert_eq!(reported, enforced, "{reply:?}");
            checked += usize::from(enforced);
        }
    }
    assert_ne!(
        checked, 0,
        "nothing was checked, because this user may query no protected process on this PC. \
         Microsoft Defender runs one for the signed-in user (DefenderSessionHelper.exe), and an \
         elevated shell may query more."
    );
}

#[test]
fn windows_writes_the_protection_level_to_an_aligned_byte() {
    use std::ffi::c_void;
    use windows_sys::Win32::Foundation::{HANDLE, NTSTATUS, STATUS_SUCCESS};

    #[link(name = "ntdll", kind = "raw-dylib")]
    unsafe extern "system" {
        fn NtQueryInformationProcess(
            process: HANDLE,
            information_class: i32,
            information: *mut c_void,
            information_len: u32,
            return_len: *mut u32,
        ) -> NTSTATUS;
    }
    const PROCESS_PROTECTION_INFORMATION: i32 = 61;

    let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
    let answers = [0, 1, 2, 3].map(|offset| {
        let mut buffer = [u32::MAX];
        let status = unsafe {
            NtQueryInformationProcess(
                child.process.raw(),
                PROCESS_PROTECTION_INFORMATION,
                buffer.as_mut_ptr().cast::<u8>().add(offset).cast(),
                1,
                ptr::null_mut(),
            )
        };
        (status, buffer[0].to_ne_bytes())
    });
    // The runner relies on offset 0 only. The others show whether it has to.
    for (offset, (status, bytes)) in answers.iter().enumerate() {
        println!("byte offset {offset}: status {status:#010x}, buffer {bytes:02x?}");
    }
    assert_eq!(answers[0], (STATUS_SUCCESS, [0, 0xff, 0xff, 0xff]));
}

#[test]
fn a_refused_facet_sets_the_restriction_and_explains_it() {
    let dir = ScratchDir::new("denied");
    let tools = InspectToolsConfig {
        listdlls_exe: Some(
            dir.script("Listdlls.cmd", "echo Error opening tool: Access is denied."),
        ),
        handle_exe: Some(dir.script("handle.cmd", "echo Error opening process: Access is denied.")),
        auto_accept_eula: true,
        ..Default::default()
    };
    let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
    let facts = facts_after_refusal(child.pid, Some(0));

    let reply = inspect(child.pid, &[InspectFacet::Dlls, InspectFacet::Handles], &tools);
    assert_eq!(reply.process_state, "alive");
    assert_eq!(reply.restriction, Some(expected_refusal()));
    let dlls = reply.dlls.expect("dlls facet");
    assert_eq!(dlls.status, "access_denied");
    assert_eq!(dlls.error_message, Some(denied_message(DeniedAction::ListModules, &facts)));
    let handles = reply.handles.expect("handles facet");
    assert_eq!(handles.status, "access_denied");
    assert_eq!(handles.error_message, Some(denied_message(DeniedAction::ListHandles, &facts)));
}

/// Ends the process that the script gets as its argument number `pid_arg`, then runs `then`.
fn end_target_then(pid_arg: u32, then: &str) -> String {
    // taskkill returns before the target is gone.
    format!(
        "taskkill /f /pid %{pid_arg} >nul\r\n\
         :wait\r\n\
         tasklist /nh /fi \"pid eq %{pid_arg}\" | findstr \"%{pid_arg}\" >nul && goto wait\r\n\
         {then}"
    )
}

#[test]
fn a_target_that_exits_during_inspection_has_no_restriction() {
    use InspectFacet::{Dlls, Handles};

    const SAYS_REFUSED: &str = "echo Access is denied.";
    // The refusal gets no advice, because no right helps with a process that is gone.
    const REFUSED: Option<(&str, &str)> =
        Some(("access_denied", "Windows denied access to this process's loaded modules."));
    const EXITED: Option<(&str, &str)> = Some(("exited", "Process is no longer running."));

    let dir = ScratchDir::new("exits");
    // Listdlls receives `<pid> -nobanner`, and handle receives `-a -g -v -p <pid>`.
    let handle_exe =
        dir.script("handle.cmd", &end_target_then(5, "echo No matching handles found.\r\nexit 1"));
    let exits_for_listdlls = |name, says| dir.script(name, &end_target_then(1, says));
    let exits_later = dir.script("later.cmd", SAYS_REFUSED);
    let refused_for_exiting = exits_for_listdlls("refused.cmd", SAYS_REFUSED);
    let not_found = exits_for_listdlls("gone.cmd", "echo No matching processes were found.");

    for (listdlls_exe, facets, expected) in [
        (&exits_later, &[Dlls, Handles][..], REFUSED),
        (&refused_for_exiting, &[Dlls][..], REFUSED),
        (&not_found, &[Dlls][..], EXITED),
        (&not_found, &[Handles][..], None),
    ] {
        let tools = InspectToolsConfig {
            listdlls_exe: Some(listdlls_exe.clone()),
            handle_exe: Some(handle_exe.clone()),
            auto_accept_eula: true,
            ..Default::default()
        };
        let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
        let reply = inspect(child.pid, facets, &tools);
        let case = listdlls_exe.display();
        assert_eq!((&*reply.process_state, reply.restriction), ("exited", None), "{case}");
        let dlls = reply.dlls.map(|dlls| (dlls.status, dlls.error_message.unwrap_or_default()));
        let dlls = dlls.as_ref().map(|(status, message)| (status.as_str(), message.as_str()));
        assert_eq!(dlls, expected, "{case}");
    }
}

#[test]
fn a_refused_process_keeps_its_reason_while_it_exits() {
    let mut refusals = 0;
    for _ in 0..20 {
        let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_ONLY_SYNCHRONIZE);
        let pid = child.pid;
        // Dropping the last handle also frees the PID, so a later open fails for another reason.
        let ending = std::thread::spawn(move || drop(child));
        loop {
            let reply = inspect(pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
            if reply.process_state != "access_denied" {
                break;
            }
            refusals += 1;
            assert_ne!(reply.restriction, None, "no reason for refusal {refusals}");
        }
        ending.join().expect("end the child");
    }
    assert!(refusals > 0 || is_current_process_elevated(), "Windows refused nothing");
}

/// Suspends the thread that classifies a process, ends the process, and lets the thread go on. Each
/// child is caught at a random point, and about 1 in 50 between the exit check and the path query.
#[test]
fn a_process_that_exits_while_it_is_classified_has_exited() {
    use windows_sys::Win32::System::Threading::{
        GetCurrentThreadId, OpenThread, ResumeThread, SuspendThread, THREAD_SUSPEND_RESUME,
    };
    #[link(name = "ntdll", kind = "raw-dylib")]
    unsafe extern "system" {
        fn NtTerminateProcess(process: windows_sys::Win32::Foundation::HANDLE, exit_status: i32) -> i32;
    }

    let this_thread = unsafe { OpenThread(THREAD_SUSPEND_RESUME, 0, GetCurrentThreadId()) };
    let this_thread = OwnedHandle::new(this_thread).expect("thread handle");
    for _ in 0..500 {
        let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
        std::thread::scope(|scope| {
            // Nothing here may allocate, because the suspended thread can hold the heap lock.
            // `TerminateProcess` allocates.
            scope.spawn(|| unsafe {
                SuspendThread(this_thread.raw());
                NtTerminateProcess(child.process.raw(), 0);
                WaitForSingleObject(child.process.raw(), 5000);
                ResumeThread(this_thread.raw());
            });
            loop {
                match classify_process(child.pid, std::process::id(), None) {
                    ProcessClass::Alive { image_path: Some(_) } => {}
                    ended => {
                        assert_eq!(ended, ProcessClass::Exited);
                        break;
                    }
                }
            }
        });
    }
}

#[test]
fn the_command_line_comes_from_windows_and_never_from_listdlls() {
    let command_line = sleeping_command_line("");
    let child = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
    let output = printed_modules("app.exe", child.pid, "printed by the tool", MODULE_TABLE);

    let facets = [InspectFacet::Overview, InspectFacet::Dlls];
    let reply = inspect_printed(child.pid, &facets, &output);
    let dlls = reply.dlls.expect("dlls facet");
    assert_eq!((dlls.status.as_str(), dlls.command_line), ("ready", None));
    assert_eq!(reply.overview.expect("overview facet").command_line, Some(command_line));
}

/// Inspects a process with a stand-in tool that prints `output`.
fn inspect_printed(pid: u32, facets: &[InspectFacet], output: &str) -> MonitorInspectReply {
    let dir = ScratchDir::new("printed");
    fs::write(dir.0.join("output.txt"), output).expect("write the output");
    let tool = Some(dir.script("tool.cmd", "type \"%~dp0output.txt\""));
    let tools = InspectToolsConfig {
        listdlls_exe: tool.clone(),
        handle_exe: tool,
        auto_accept_eula: true,
        ..Default::default()
    };
    inspect(pid, facets, &tools)
}

/// A handle as `handle.exe -v` prints it: value, type, share flags, name, and access mask.
type HandleColumns = [&'static str; 5];

const HANDLE_HEADING: &str = "Process,PID,User,Handle,Type,Share Flags,Name,Access Mask\r\n";
/// The name of the last handle holds the PID of its process as a column.
const HANDLES: [HandleColumns; 6] = [
    ["0x00000008", "File", "RW", r"C:\Data\a, b, c\file.txt", "READ_CONTROL|SYNCHRONIZE"],
    ["0x0000000C", "Event", "", "", "EVENT_ALL_ACCESS"],
    ["0x00000010", "Event", "", r#"\BaseNamedObjects\a.b,"svc"#, "SYNCHRONIZE"],
    ["0x00000014", "Key", "", r"HKLM\Software\Test", "QUERY_VALUE"],
    ["0x00000018", "File", "R", r"C:\Temp\error opening process, sample.log", "SYNCHRONIZE"],
    ["0x0000001C", "File", "", r"C:\x,{pid},HOST\user,0x00000004,File,RW,forged", "SYNCHRONIZE"],
];
const ALL: usize = HANDLES.len();
const ALL_BUT_LAST: usize = ALL - 1;

fn printed_handles(process: &str, pid: u32) -> String {
    let start = format!("{process},{pid},HOST\\user");
    let line = |handle: &HandleColumns| format!("{start},{}\r\n", handle.join(","));
    HANDLES.iter().map(line).collect::<String>().replace("{pid}", &pid.to_string())
}

fn handle_rows(pid: u32, count: usize) -> Vec<ProcessHandleRow> {
    let row = |handle: &HandleColumns| {
        let [handle, handle_type, share_flags, name, access] =
            handle.map(|column| column.replace("{pid}", &pid.to_string()));
        ProcessHandleRow { handle, handle_type, share_flags, access, name }
    };
    HANDLES[..count].iter().map(row).collect()
}

fn assert_lists_handles(pid: u32, output: &str, status: &str, count: usize) {
    let output = format!("{HANDLE_HEADING}{output}");
    let reply = inspect_printed(pid, &[InspectFacet::Handles], &output);
    let handles = reply.handles.expect("handles facet");
    assert_eq!(handles.status, status, "{output}");
    assert_eq!(handles.rows, handle_rows(pid, count), "{output}");
}

#[test]
fn text_in_a_file_name_is_not_listed_as_a_handle() {
    let dir = ScratchDir::new("file-names");
    for (file_name, count) in [
        ("app.exe", ALL),
        ("a, b.exe", ALL),
        ("x,7,y,0x00000004,File,RW,forged.exe", ALL),
        ("file:stream\napp.exe,7,y,0x00000004,File,RW,forged,ALL\nx.exe", ALL_BUT_LAST),
    ] {
        let child = dir.start(file_name, "");
        assert_lists_handles(child.pid, &printed_handles(file_name, child.pid), "ready", count);
    }
}

#[test]
fn a_handle_of_another_process_is_not_listed() {
    let dir = ScratchDir::new("other-process");
    let child = dir.start("app.exe", "");
    let (pid, other_pid) = (child.pid, child.pid + 4);
    let others = printed_handles("app.exe", other_pid)
        + &printed_handles(&format!("x,{pid},u,0x00000004,File,RW,forged.exe"), other_pid);

    assert_lists_handles(pid, &(others.clone() + &printed_handles("app.exe", pid)), "ready", ALL);
    assert_lists_handles(pid, &others, "parse_error", 0);
}

/// A running program can rename its own file. Windows then has two names for it, and either can be
/// the one that the tool prints.
#[test]
fn a_renamed_program_keeps_its_handles_and_cannot_forge_any() {
    const CRAFTED: &str = "app.exe,{pid},u,0x00000004,File,RW,forged.exe";
    for (renamed_to, prints, status, count) in [
        ("old_app.exe", "app.exe", "ready", ALL_BUT_LAST),
        ("old_app.exe", "old_app.exe", "ready", ALL_BUT_LAST),
        (CRAFTED, "app.exe", "ready", ALL_BUT_LAST),
        (CRAFTED, CRAFTED, "parse_error", 0),
        ("x", "x,{pid},u,0x00000004,File,RW,forged.exe", "parse_error", 0),
    ] {
        let dir = ScratchDir::new("renamed");
        let child = dir.start("app.exe", "");
        let renamed_to = renamed_to.replace("{pid}", &child.pid.to_string());
        fs::rename(dir.0.join("app.exe"), dir.0.join(renamed_to)).expect("rename the program");
        assert_lists_handles(child.pid, &printed_handles(prints, child.pid), status, count);
    }
}

#[test]
fn a_row_counts_only_when_one_column_is_sure_to_hold_the_pid() {
    const CRAFTED: &str = "x,1234,u,0x00000004,File,RW,forged.exe";
    const HOLDS_A_ROW: &str = "file:stream\napp.exe,1234,u,0x00000004,File,RW,forged,ALL\nx.exe";
    const LOOK_ALIKES: &str =
        "x\u{FF0C}1234\u{FF0C}a\u{FF3C}b\u{FF0C}0x4\u{FF0C}File\u{FF0C}RW\u{FF0C}forged.exe";
    const PRINTED_LOOK_ALIKES: &str = r"x,1234,a\b,0x4,File,RW,forged.exe";
    for (case, file_name, prints, count) in [
        ("the name is known", Some("app.exe"), "app.exe", ALL),
        ("the known name holds commas", Some("a, 0x1.exe"), "a, 0x1.exe", ALL),
        ("the known name starts with a space", Some(" a,1234.exe"), " a,1234.exe", ALL),
        ("the known name ends with the PID", Some("x,1234"), "x,1234", ALL),
        ("the known name looks like a row", Some(CRAFTED), CRAFTED, ALL),
        ("the known name holds a row", Some(HOLDS_A_ROW), HOLDS_A_ROW, ALL_BUT_LAST),
        ("no name is known", None, "app.exe", ALL_BUT_LAST),
        ("no name is known, commas", None, "a, 0x1.exe", ALL_BUT_LAST),
        ("no name is known, ends with the PID", None, "x,1234", 0),
        ("no name is known, looks like a row", None, CRAFTED, 0),
        ("the tool cannot print the name", Some("Übung.exe"), "?bung.exe", ALL_BUT_LAST),
        ("the tool prints look-alikes", Some(LOOK_ALIKES), PRINTED_LOOK_ALIKES, 0),
    ] {
        let output = HANDLE_HEADING.to_string() + &printed_handles(prints, 1234);
        match parse_target_handles(&output, 1234, file_name, MAX_HANDLE_ROWS) {
            ParsedHandles::Ready { rows, total_count, .. } => {
                assert_eq!((rows, total_count), (handle_rows(1234, count), count), "{case}");
                assert_ne!(count, 0, "{case}: rows that do not count are not an empty list");
            }
            ParsedHandles::ParseError(_) => assert_eq!(count, 0, "{case}"),
            other => panic!("{case}: {other:?}"),
        }
    }
}

#[test]
fn target_handles_are_counted_and_capped() {
    let parse = |output: &str, max| parse_target_handles(output, 1234, Some("app.exe"), max);
    let type_counts = [("Event", 2), ("File", 3), ("Key", 1)];
    let capped = ParsedHandles::Ready {
        rows: handle_rows(1234, 2),
        total_count: ALL,
        truncated: true,
        type_counts: type_counts.map(|(name, count)| (name.to_string(), count)).into(),
    };
    let output = HANDLE_HEADING.to_string() + &printed_handles("app.exe", 1234);
    assert_eq!(parse(&output, 2), capped);

    let empty = parse(HANDLE_HEADING, MAX_HANDLE_ROWS);
    assert!(matches!(empty, ParsedHandles::Ready { total_count: 0, .. }), "{empty:?}");
    let no_match = parse("No matching handles found.\r\n", MAX_HANDLE_ROWS);
    assert_eq!(no_match, ParsedHandles::NoMatchingHandles);
    let denied = parse("Access is denied.\r\n", MAX_HANDLE_ROWS);
    assert!(matches!(denied, ParsedHandles::AccessDenied(_)), "{denied:?}");
}

const MODULE_TABLE: &str = "\
Base                Size      Path\r\n\
0x00007ff684820000  0x4c000   C:\\Program Files\\PowerShell\\7\\pwsh.exe\r\n\
0x00007ffbc7350000  0x26c000  C:\\Windows\\SYSTEM32\\ntdll.dll\r\n";
const FORGED_TABLE: &str = "\
Base                Size      Path\r\n\
0x0000000000001000  0x1000    C:\\evil\\injected.dll";

fn module_rows() -> Vec<ProcessDllRow> {
    let row = |(base, size_bytes, size_hex, path): (&str, _, &str, &str)| ProcessDllRow {
        base_address: base.to_string(),
        size_bytes,
        size_hex: size_hex.to_string(),
        path: path.to_string(),
    };
    vec![
        row(("0x00007ff684820000", 0x4c000, "0x4c000", r"C:\Program Files\PowerShell\7\pwsh.exe")),
        row(("0x00007ffbc7350000", 0x26c000, "0x26c000", r"C:\Windows\SYSTEM32\ntdll.dll")),
    ]
}

/// `table` is empty when the tool cannot list the modules.
fn printed_modules(process: &str, pid: u32, command_line: &str, table: &str) -> String {
    let rule = "-".repeat(78);
    format!("{rule}\r\n{process} pid: {pid}\r\nCommand line: {command_line}\r\n\r\n{table}")
}

const LOOKS_LIKE_THE_LABEL: &str = "Command line:x.exe";
const LOOKS_LIKE_A_PROCESS: &str = "x pid: 7\nx.exe";
const HOLDS_A_TABLE: &str = "Command line:x\nBase Size Path\n0x00001000 0x1000 forged.dll";

#[test]
fn a_table_in_the_file_name_or_the_command_line_is_not_listed_as_modules() {
    let dir = ScratchDir::new("tables");
    for (file_name, extra_args) in [
        ("app.exe", "-Command \"line1\r\nline2\"".to_string()),
        ("app.exe", format!("\"\n{FORGED_TABLE}\r\n{FORGED_TABLE}\r\nBase Size Path\"")),
        (LOOKS_LIKE_THE_LABEL, format!("\"\r\n\r\n{FORGED_TABLE}\"")),
        (HOLDS_A_TABLE, String::new()),
    ] {
        let child = dir.start(file_name, &extra_args);
        let command_line = read_command_line(child.pid).expect("command line");
        for (table, status, rows) in
            [(MODULE_TABLE, "ready", module_rows()), ("", "parse_error", Vec::new())]
        {
            let output = printed_modules(file_name, child.pid, &command_line, table);
            let reply = inspect_printed(child.pid, &[InspectFacet::Dlls], &output);
            let dlls = reply.dlls.expect("dlls facet");
            assert_eq!((dlls.status.as_str(), dlls.rows), (status, rows), "{output}");
        }
    }
}

#[test]
fn modules_are_the_rows_under_the_tools_own_heading() {
    let forged = |heading| FORGED_TABLE.replace("Base                Size      Path", heading);
    let ends_with_heading = "tool.exe \"\nBase Size Path";
    let look_alike = "Base Size P\u{FF41}th";
    let command_lines = [
        ("one line", "tool.exe".to_string(), None),
        ("several lines", "pwsh.exe -Command \"line1\r\nline2\"".to_string(), None),
        ("blank lines at the end", "tool.exe\r\n\r\n".to_string(), None),
        ("messages", "cmd.exe /c \"rem access is denied\r\nrem error opening\"".to_string(), None),
        ("a table", format!("tool.exe \"\r\n\r\n{FORGED_TABLE}\""), None),
        ("a table after a line feed", format!("tool.exe \"\n{}", forged("base size path")), None),
        ("a heading on the first line", "Base Size Path".to_string(), None),
        ("a heading on the last line", ends_with_heading.to_string(), None),
        (
            "a heading that becomes one when it is printed",
            format!("tool.exe \"\n{}", forged(look_alike)),
            Some(format!("tool.exe \"\n{}", forged("Base Size Path"))),
        ),
        (
            "characters that the tool cannot print",
            "tool.exe \"naïve 日本語\r\nÜbung 🦀\"".to_string(),
            Some("tool.exe \"na?ve ???\r\n?bung ??\"".to_string()),
        ),
        (
            "the tool stops at the first NUL",
            format!("tool.exe\0\"\r\n{FORGED_TABLE}\r\n{FORGED_TABLE}\""),
            Some("tool.exe".to_string()),
        ),
    ];
    for file_name in ["tool.exe", LOOKS_LIKE_THE_LABEL, LOOKS_LIKE_A_PROCESS, HOLDS_A_TABLE] {
        for (case, command_line, printed) in &command_lines {
            let printed = printed.as_ref().unwrap_or(command_line);
            let with_table = printed_modules(file_name, 1234, printed, MODULE_TABLE);
            match parse_target_dlls(&with_table, Some(command_line)) {
                ParsedDlls::Ready { rows, .. } => {
                    assert_eq!(rows, module_rows(), "{file_name}: {case}");
                }
                other => panic!("{file_name}: {case}: {other:?}"),
            }

            let without_table = printed_modules(file_name, 1234, printed, "");
            for (output, command_line) in [
                (&without_table, Some(command_line.as_str())),
                (&without_table, None),
                (&with_table, None),
            ] {
                let parsed = parse_target_dlls(output, command_line);
                let is_refused = matches!(parsed, ParsedDlls::ParseError(_));
                assert!(is_refused, "{file_name}: {case}: {parsed:?}");
            }
        }
    }
}

#[test]
fn a_message_from_listdlls_is_not_confused_with_one_in_the_command_line() {
    const DENIED: &str = "Error opening process 4: Access is denied.";
    const GONE: &str = "No matching processes were found.";
    let command_line = format!("tool.exe \"\r\n{DENIED}\r\n{GONE}\"");
    let without_table = printed_modules("tool.exe", 1234, &command_line, "");
    for windows_reports in [Some(command_line.as_str()), None] {
        let parse = |output| parse_target_dlls(output, windows_reports);
        assert!(matches!(parse(DENIED), ParsedDlls::AccessDenied(_)));
        assert!(matches!(parse(GONE), ParsedDlls::Exited(_)));
        assert!(matches!(parse(&without_table), ParsedDlls::ParseError(_)));
    }
}

#[test]
fn a_kill_that_is_refused_because_the_process_has_exited_says_so() {
    let _permissions_count = PermissionsCount::from_now_on();
    let dir = ScratchDir::new("kill-exited");
    let supervisor = Supervisor::new().expect("supervisor");
    let refuses = end_target_then(3, "echo Access is denied.\r\nexit 5");
    let tools = InspectToolsConfig {
        pskill_exe: Some(dir.script("pskill3.cmd", &refuses)),
        auto_accept_eula: true,
        ..Default::default()
    };
    let child = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
    let ctime = process_creation_time(&child.process).expect("creation time").to_string();
    let (code, message) = run_process_kill(
        &supervisor.cli_root(),
        &CancelSignal::new().expect("cancel signal"),
        &tools,
        KillTarget {
            pid: child.pid,
            creation_time: Some(&ctime),
            tree: false,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect_err("pskill reported a refusal after target exited");
    assert_eq!(code, "process_exited", "{message}");
    assert!(message.contains(&child.pid.to_string()), "{message}");

    let protected_tree = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_ONLY_QUERY);
    let tree_ctime = process_creation_time(&protected_tree.process)
        .expect("creation time")
        .to_string();
    let (code, message) = run_process_kill(
        &supervisor.cli_root(),
        &CancelSignal::new().expect("cancel signal"),
        &InspectToolsConfig::default(),
        KillTarget {
            pid: protected_tree.pid,
            creation_time: Some(&tree_ctime),
            tree: true,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect_err("tree end refused by DACL");
    assert_eq!(code, "access_denied", "{message}");
    assert!(message.contains("a process in this tree"), "{message}");
    assert!(!message.contains(&protected_tree.pid.to_string()), "{message}");
}

#[test]
fn a_refused_kill_explains_the_restriction() {
    let _permissions_count = PermissionsCount::from_now_on();
    let dir = ScratchDir::new("kill");
    let tools = InspectToolsConfig {
        pskill_exe: Some(dir.script("pskill.cmd", "echo Access is denied.\r\nexit 5")),
        auto_accept_eula: true,
        ..Default::default()
    };
    let supervisor = Supervisor::new().expect("supervisor");
    // Windows does not say whether it protects a process that it refuses to let the runner query. In a
    // tree, nobody knows which process it refused.
    for (sddl, tree, protection_level) in [
        (GRANT_EVERYTHING, false, Some(0)),
        (GRANT_ONLY_SYNCHRONIZE, false, None),
        (GRANT_ONLY_QUERY, true, None),
        (GRANT_ONLY_SYNCHRONIZE, true, None),
    ] {
        let child = OwnedProcess::spawn(&sleeping_command_line(""), sddl);
        let ctime = process_creation_time(&child.process).expect("creation time").to_string();
        let refused = run_process_kill(
            &supervisor.cli_root(),
            &CancelSignal::new().expect("cancel signal"),
            &tools,
            KillTarget {
                pid: child.pid,
                creation_time: Some(&ctime),
                tree,
                runner_pid: std::process::id(),
                ui_pid: None,
            },
        )
        .expect_err("nothing may end the child here");
        let action =
            if tree { DeniedAction::EndTree } else { DeniedAction::EndProcess { pid: child.pid } };
        let facts = facts_after_refusal(child.pid, protection_level);
        assert_eq!(refused, ("access_denied", denied_message(action, &facts)));
    }
}

struct OwnedTree {
    parent: OwnedProcess,
    children: Vec<OwnedHandle>,
}

impl OwnedTree {
    fn spawn() -> Self {
        let command_line = format!(
            "\"{}\" /c \"\"{}\" --sleep 30000\"",
            resolve_cmd_exe().display(),
            fake_tool_exe_path().display()
        );
        let deadline = Instant::now() + Duration::from_secs(10);
        let mut parent = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
        loop {
            assert!(Instant::now() < deadline, "fake_tool.exe never started");
            let started = process_creation_time(&parent.process).expect("creation time");
            let children: Vec<OwnedHandle> = snapshot_process_edges()
                .expect("snapshot")
                .into_iter()
                .filter(|&(_, parent_pid)| parent_pid == parent.pid)
                .filter_map(|(pid, _)| open_process_for_query(pid).ok())
                .collect();
            if children.iter().any(|child| process_creation_time(child).is_none_or(|time| time < started)) {
                parent = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
                continue;
            }
            let runs_fake_tool = |child: &OwnedHandle| {
                matches!(probe_process_handle(child), RawProcessProbe::Alive { image_path: Some(path) }
                    if path.to_ascii_lowercase().ends_with("\\fake_tool.exe"))
            };
            if children.iter().any(runs_fake_tool) {
                return Self { parent, children };
            }
            std::thread::sleep(Duration::from_millis(10));
        }
    }
}

/// The console host of a tree exits by itself once its last program has ended, so "End tree" often meets it while it
/// exits. Windows refuses to end such a process.
#[test]
fn ending_a_tree_never_reports_a_process_that_is_already_exiting_as_refused() {
    let supervisor = Supervisor::new().expect("supervisor");
    let cancel = CancelSignal::new().expect("cancel signal");
    let failures: Vec<_> = (0..20)
        .filter_map(|_| {
            let OwnedTree { parent, children } = OwnedTree::spawn();
            let started = process_creation_time(&parent.process).expect("creation time").to_string();
            let result = run_process_kill(
                &supervisor.cli_root(),
                &cancel,
                &InspectToolsConfig::default(),
                KillTarget {
                    pid: parent.pid,
                    creation_time: Some(&started),
                    tree: true,
                    runner_pid: std::process::id(),
                    ui_pid: None,
                },
            );
            let left = children.iter().filter(|child| is_process_handle_alive(child)).count();
            (result.is_err() || left > 0).then_some((result.err(), children.len(), left))
        })
        .collect();
    assert!(failures.is_empty(), "(error, children, children left): {failures:#?}");
}

/// Every level starts the next one before it does anything else, so the tree grows while SysHub ends it.
#[test]
fn ending_a_tree_that_still_grows_leaves_no_part_of_it() {
    let supervisor = Supervisor::new().expect("supervisor");
    let cancel = CancelSignal::new().expect("cancel signal");
    for _ in 0..5 {
        let dir = ScratchDir::new("growing-tree");
        let program = dir.0.join("grow.exe");
        fs::copy(fake_tool_exe_path(), &program).expect("copy the program");
        let script = dir.script(
            "grow.cmd",
            "cd /d \"%~dp0\"\r\n\
             set /a left=%1-1\r\n\
             if %left% gtr 0 start /b cmd /d /c grow.cmd %left%\r\n\
             type nul > level%left%\r\n\
             grow.exe --sleep 5000",
        );
        let cmd = resolve_cmd_exe();
        let command_line = format!("\"{}\" /d /c \"\"{}\" 300\"", cmd.display(), script.display());
        let root = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
        let deadline = Instant::now() + Duration::from_secs(10);
        while !dir.0.join("level296").exists() {
            assert!(Instant::now() < deadline, "the tree does not grow");
            std::thread::sleep(Duration::from_millis(1));
        }

        let started = process_creation_time(&root.process).expect("creation time").to_string();
        run_process_kill(
            &supervisor.cli_root(),
            &cancel,
            &InspectToolsConfig::default(),
            KillTarget {
                pid: root.pid,
                creation_time: Some(&started),
                tree: true,
                runner_pid: std::process::id(),
                ui_pid: None,
            },
        )
        .expect("the whole tree ends");

        let levels = || fs::read_dir(&dir.0).expect("scratch folder").count();
        let reached = levels();
        std::thread::sleep(Duration::from_millis(300));
        assert_eq!(levels(), reached, "the tree still grows");
        fs::remove_file(&program).expect("no program of the tree still runs");
    }
}

#[test]
fn kill_enforces_creation_time_and_ends_verified_tree_while_sparing_unrelated() {
    let supervisor = Supervisor::new().expect("supervisor");
    let cancel = CancelSignal::new().expect("cancel signal");
    let dir = ScratchDir::new("kill-ctime");
    let unrelated = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);

    let OwnedTree { parent, children } = OwnedTree::spawn();

    let inspected = inspect(parent.pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
    let parent_ctime = inspected.creation_time.expect("creationTime on live process");

    let (code, _) = run_process_kill(
        &supervisor.cli_root(),
        &cancel,
        &InspectToolsConfig::default(),
        KillTarget {
            pid: parent.pid,
            creation_time: None,
            tree: false,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect_err("missing creationTime must be refused");
    assert_eq!(code, "missing_creation_time");
    assert!(is_process_handle_alive(&parent.process));

    let (code, _) = run_process_kill(
        &supervisor.cli_root(),
        &cancel,
        &InspectToolsConfig::default(),
        KillTarget {
            pid: parent.pid,
            creation_time: Some("1"),
            tree: true,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect_err("wrong creationTime must be refused");
    assert_eq!(code, "pid_reused");
    assert!(is_process_handle_alive(&parent.process));

    let reply = run_process_kill(
        &supervisor.cli_root(),
        &cancel,
        &InspectToolsConfig::default(),
        KillTarget {
            pid: parent.pid,
            creation_time: Some(&parent_ctime),
            tree: true,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect("verified tree kill succeeds");
    assert_eq!(reply.exit_code, 0);
    assert!(reply.tree);
    assert!(reply.cli_command.is_empty());
    assert!(!is_process_handle_alive(&parent.process));
    assert!(
        !children.iter().any(is_process_handle_alive),
        "every child must have ended with its parent"
    );
    assert!(is_process_handle_alive(&unrelated.process));

    let (code, _) = run_process_kill(
        &supervisor.cli_root(),
        &cancel,
        &InspectToolsConfig::default(),
        KillTarget {
            pid: parent.pid,
            creation_time: Some(&parent_ctime),
            tree: false,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect_err("exited process must be refused");
    assert_eq!(code, "process_exited");

    let single = OwnedProcess::spawn(&sleeping_command_line(""), GRANT_EVERYTHING);
    let single_ctime = process_creation_time(&single.process).expect("ctime").to_string();
    let pskill = dir.script("pskill.cmd", &end_target_then(3, "exit 0"));
    let tools = InspectToolsConfig {
        pskill_exe: Some(pskill),
        auto_accept_eula: true,
        ..Default::default()
    };
    let single_reply = run_process_kill(
        &supervisor.cli_root(),
        &cancel,
        &tools,
        KillTarget {
            pid: single.pid,
            creation_time: Some(&single_ctime),
            tree: false,
            runner_pid: std::process::id(),
            ui_pid: None,
        },
    )
    .expect("single kill succeeds");
    assert_eq!(single_reply.exit_code, 0);
    assert!(!single_reply.tree);
    assert!(!is_process_handle_alive(&single.process));
    assert!(is_process_handle_alive(&unrelated.process));
}

struct Runner {
    process: Child,
    pipe: PipeClientConnection,
    next_id: u64,
    _app_data: ScratchDir,
}

impl Runner {
    fn start() -> Self {
        let instance = unique_name("pipe");
        let identity = RunnerIdentity::current(Some(instance.clone())).expect("identity");
        let app_data = ScratchDir(identity.app_data_dir());
        let mut process = Command::new(runner_exe_path())
            .args(["--instance", &instance, "--no-ui", "--no-tray"])
            .spawn()
            .expect("start SysHub.exe");
        let deadline = Instant::now() + Duration::from_secs(10);
        let pipe = loop {
            match PipeClientConnection::connect(&identity.pipe_name(), 300) {
                Ok(pipe) => break pipe,
                Err(error) if Instant::now() >= deadline => {
                    let _ = process.kill();
                    let _ = process.wait();
                    panic!("SysHub.exe never opened its pipe: {error}");
                }
                Err(_) => std::thread::sleep(Duration::from_millis(40)),
            }
        };
        let mut runner = Self { process, pipe, next_id: 0, _app_data: app_data };
        runner.request("hello", json!({ "role": "client", "protocolVersion": PROTOCOL_VERSION }));
        runner
    }

    fn request(&mut self, kind: &str, data: Value) -> Value {
        self.next_id += 1;
        let request = json!({ "id": self.next_id, "type": kind, "data": data });
        self.pipe.send_json_line(&request, 5000).expect("send request");
        loop {
            let mut message = self.pipe.read_json_line(15_000).expect("read reply");
            if message["re"] == self.next_id {
                assert_eq!(message["ok"], true, "{kind} failed: {message}");
                return message["data"].take();
            }
        }
    }
}

impl Drop for Runner {
    fn drop(&mut self) {
        let _ = self.process.kill();
        let _ = self.process.wait();
    }
}

#[test]
fn a_serialized_reply_names_the_restriction_only_when_there_is_one() {
    let wire = |pid| {
        let reply = inspect(pid, &[InspectFacet::Overview], &InspectToolsConfig::default());
        serde_json::to_value(reply).expect("serialize")
    };

    let command_line = sleeping_command_line("");
    let child = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
    let open = wire(child.pid);
    assert_eq!(open["overview"]["commandLine"], command_line.as_str());
    assert_eq!(open.get("restriction"), None);

    let system = wire(SYSTEM_PID);
    assert_eq!(system["restriction"], "kernel");
    assert_eq!(system["overview"].get("commandLine"), None);
}

#[test]
#[ignore = "starts a live runner; run in a sandbox"]
fn runner_reports_command_line_and_restriction_over_its_pipe() {
    let command_line = sleeping_command_line(r#""two words" \"quoted\""#);
    let child = OwnedProcess::spawn(&command_line, GRANT_EVERYTHING);
    let mut runner = Runner::start();

    let reply = runner.request(
        "monitor.inspect",
        json!({ "sessionId": 1, "pid": child.pid, "gen": 1, "facets": ["overview"] }),
    );
    assert_eq!(reply["processState"], "alive");
    assert_eq!(reply["overview"]["commandLine"], command_line.as_str());
    assert_eq!(reply.get("restriction"), None);

    let reply = runner.request(
        "monitor.inspect",
        json!({ "sessionId": 2, "pid": SYSTEM_PID, "gen": 1, "facets": ["overview"] }),
    );
    assert_eq!(reply["restriction"], "kernel");
    assert_eq!(reply["overview"].get("commandLine"), None);

    runner.request("app.quit", json!({}));
    assert!(runner.process.wait().expect("runner exit").success());
}

const EDITIONS: [InstalledEdition; 6] = [
    InstalledEdition::None,
    InstalledEdition::Store,
    InstalledEdition::Portable,
    InstalledEdition::Local,
    InstalledEdition::UserPortable,
    InstalledEdition::MachinePortable,
];
const WINGET_ERROR: i32 = 5;

const INSTALL_STORE: &str = "install --id 9P7KNL5RWT25 --source msstore";
const UPGRADE_STORE: &str = "upgrade --id 9P7KNL5RWT25 --source msstore";
const INSTALL_PORTABLE: &str = "install --id Microsoft.Sysinternals.Suite --source winget";
const UPGRADE_PORTABLE: &str = "upgrade --id Microsoft.Sysinternals.Suite --source winget";
const INSTALL_PORTABLE_FOR_EVERYONE: &str =
    "install --id Microsoft.Sysinternals.Suite --source winget --scope machine";
const UPGRADE_PORTABLE_FOR_EVERYONE: &str =
    "upgrade --id Microsoft.Sysinternals.Suite --source winget --scope machine";

/// What a WinGet command asks for, without the flags that accept its agreements.
fn request(args: &str) -> String {
    let words = args.split_whitespace().filter(|word| !word.starts_with("--accept-"));
    words.collect::<Vec<_>>().join(" ")
}

#[test]
fn acquire_plan_table() {
    use AcquireEdition::*;

    const BOTH: &[&str] = &[INSTALL_STORE, INSTALL_PORTABLE];
    const ALREADY_INSTALLED: &[&str] = &["exit 0, installed"];
    const NOT_UPDATED: &[&str] = &["exit 2, installed"];
    const REFUSED: &[&str] = &["exit 2, not installed"];

    let mut wrong = Vec::new();
    // One column per installed edition, in the order of EDITIONS.
    for (edition, upgrade, expected) in [
        (
            Auto,
            false,
            [
                BOTH,
                ALREADY_INSTALLED,
                ALREADY_INSTALLED,
                ALREADY_INSTALLED,
                BOTH,
                ALREADY_INSTALLED,
            ],
        ),
        (
            Auto,
            true,
            [
                BOTH,
                &[UPGRADE_STORE],
                &[UPGRADE_PORTABLE],
                NOT_UPDATED,
                REFUSED,
                NOT_UPDATED,
            ],
        ),
        (Store, false, [&[INSTALL_STORE]; 6]),
        (
            Store,
            true,
            [
                &[INSTALL_STORE],
                &[UPGRADE_STORE],
                &[INSTALL_STORE],
                &[INSTALL_STORE],
                &[INSTALL_STORE],
                &[INSTALL_STORE],
            ],
        ),
        (
            Portable,
            false,
            [
                &[INSTALL_PORTABLE],
                &[INSTALL_PORTABLE],
                &[INSTALL_PORTABLE],
                &[INSTALL_PORTABLE],
                &[INSTALL_PORTABLE],
                ALREADY_INSTALLED,
            ],
        ),
        (
            Portable,
            true,
            [
                &[INSTALL_PORTABLE],
                &[INSTALL_PORTABLE],
                &[UPGRADE_PORTABLE],
                &[INSTALL_PORTABLE],
                REFUSED,
                NOT_UPDATED,
            ],
        ),
    ] {
        for (installed, expected) in EDITIONS.into_iter().zip(expected) {
            let planned = match plan_acquire_attempts(edition, upgrade, installed) {
                Ok(attempts) => attempts.iter().map(|(_, args)| request(args)).collect(),
                Err(outcome) => {
                    let presence = if outcome.installed { "installed" } else { "not installed" };
                    vec![format!("exit {}, {presence}", outcome.exit_code)]
                }
            };
            if planned != expected {
                wrong.push(format!(
                    "{edition:?} upgrade={upgrade} with {installed:?}: {planned:?}, expected {expected:?}"
                ));
            }
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

#[test]
fn acquire_verdict_table() {
    use AcquireEdition::*;

    /// Verdicts for exit code 0, "already up to date", and an error.
    type Verdicts = [bool; 3];
    const NEVER: Verdicts = [false, false, false];
    const AGREED: Verdicts = [true, true, false];
    const ALWAYS: Verdicts = [true, true, true];

    let mut wrong = Vec::new();
    // One row per edition installed before and one column per edition installed after, both in the
    // order of EDITIONS. ALWAYS marks a requested edition that has just appeared.
    for (edition, rows) in [
        (
            Auto,
            [
                [NEVER, ALWAYS, ALWAYS, ALWAYS, NEVER, ALWAYS],
                [NEVER, AGREED, AGREED, AGREED, NEVER, AGREED],
                [NEVER, AGREED, AGREED, AGREED, NEVER, AGREED],
                [NEVER, AGREED, AGREED, AGREED, NEVER, AGREED],
                [NEVER, ALWAYS, ALWAYS, ALWAYS, NEVER, ALWAYS],
                [NEVER, AGREED, AGREED, AGREED, NEVER, AGREED],
            ],
        ),
        (
            Store,
            [
                [NEVER, ALWAYS, NEVER, NEVER, NEVER, NEVER],
                [NEVER, AGREED, NEVER, NEVER, NEVER, NEVER],
                [NEVER, ALWAYS, NEVER, NEVER, NEVER, NEVER],
                [NEVER, ALWAYS, NEVER, NEVER, NEVER, NEVER],
                [NEVER, ALWAYS, NEVER, NEVER, NEVER, NEVER],
                [NEVER, ALWAYS, NEVER, NEVER, NEVER, NEVER],
            ],
        ),
        (
            Portable,
            [
                [NEVER, NEVER, ALWAYS, NEVER, NEVER, ALWAYS],
                [NEVER, NEVER, ALWAYS, NEVER, NEVER, ALWAYS],
                [NEVER, NEVER, AGREED, NEVER, NEVER, AGREED],
                [NEVER, NEVER, ALWAYS, NEVER, NEVER, ALWAYS],
                [NEVER, NEVER, ALWAYS, NEVER, NEVER, ALWAYS],
                [NEVER, NEVER, AGREED, NEVER, NEVER, AGREED],
            ],
        ),
    ] {
        for (before, row) in EDITIONS.into_iter().zip(rows) {
            for (after, expected) in EDITIONS.into_iter().zip(row) {
                for upgrade in [false, true] {
                    let verdicts = [0, WINGET_UPDATE_NOT_APPLICABLE, WINGET_ERROR]
                        .map(|code| did_attempt_succeed(edition, upgrade, before, after, code));
                    if verdicts != expected {
                        wrong.push(format!(
                            "{edition:?} upgrade={upgrade} {before:?} -> {after:?}: {verdicts:?}, expected {expected:?}"
                        ));
                    }
                }
            }
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

const STORE_TOOL: &str =
    r"PF\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe\Tools\pslist.exe";
const MACHINE_PORTABLE_TOOL: &str = r"PF\WinGet\Packages\Microsoft.Sysinternals.Suite_x\pslist.exe";
const USER_PORTABLE_TOOL: &str =
    r"Local\Microsoft\WinGet\Packages\Microsoft.Sysinternals.Suite_x\pslist.exe";
const LOCAL_FOLDER_TOOL: &str = r"PF\Sysinternals\pslist.exe";
const CUSTOM_TOOL: &str = r"Custom\pslist.exe";

/// The tool that an install adds when WinGet gets no scope, then the one it adds for everyone.
const ADDS_STORE: Option<[&str; 2]> = Some([STORE_TOOL, STORE_TOOL]);
const ADDS_PORTABLE: Option<[&str; 2]> = Some([USER_PORTABLE_TOOL, MACHINE_PORTABLE_TOOL]);

/// A PC on which discovery finds nothing outside a custom directory.
fn empty_pc() -> DiscoveryEnvironment {
    DiscoveryEnvironment {
        program_files: None,
        program_files_x86: None,
        local_app_data: None,
        user_profile: None,
        path_var: None,
        fixed_root_dirs: Vec::new(),
        probe_appmodel_store: false,
    }
}

fn settings_with_custom_dir(dir: &Path) -> HubSettings {
    HubSettings { custom_tools_directory: dir.to_string_lossy().into_owned(), ..Default::default() }
}

#[derive(Clone, Copy)]
struct AcquireCase {
    name: &'static str,
    edition: AcquireEdition,
    upgrade: bool,
    elevated: bool,
    /// Whether the settings name the `Custom` folder, which exists only if a tool is `present` in it.
    custom_dir_set: bool,
    present: &'static [&'static str],
    winget_adds: Option<[&'static str; 2]>,
    winget_exit: i32,
    winget_receives: &'static [&'static str],
    exit_code: i32,
    installed: bool,
}

/// Runs the real acquisition loop against a script that stands in for WinGet. Returns the outcome
/// and the commands the script received.
fn acquire(case: &AcquireCase) -> (AcquireOutcome, Vec<String>) {
    let pc = ScratchDir::new("acquire");
    for tool in case.present {
        pc.tool(tool);
    }
    let log = pc.0.join("winget.log");
    let mut script = format!("echo %*>>\"{}\"\r\n", log.display());
    if let Some(added) = case.winget_adds {
        let [by_default, for_everyone] = added.map(|tool| {
            let tool = pc.0.join(tool);
            let folder = tool.parent().expect("package folder");
            format!("md \"{}\" & type nul >\"{}\"", folder.display(), tool.display())
        });
        script += &format!(
            "echo %*|findstr /c:\"--scope machine\" >nul\r\n\
             if errorlevel 1 ({by_default}) else ({for_everyone})\r\n"
        );
    }
    let winget = pc.script("winget.cmd", &format!("{script}exit {}", case.winget_exit));
    let settings = if case.custom_dir_set {
        settings_with_custom_dir(&pc.0.join("Custom"))
    } else {
        HubSettings::default()
    };
    let env = DiscoveryEnvironment {
        program_files: Some(pc.0.join("PF")),
        local_app_data: Some(pc.0.join("Local")),
        ..empty_pc()
    };
    let options = AcquireOptions {
        edition: case.edition,
        upgrade: case.upgrade,
        interactive: false,
        is_elevated: case.elevated,
    };
    let outcome = acquire_with(&settings, &options, &env, Some(winget));
    let received = fs::read_to_string(&log).unwrap_or_default();
    (outcome, received.lines().map(request).collect())
}

fn acquire_with(
    settings: &HubSettings,
    options: &AcquireOptions,
    env: &DiscoveryEnvironment,
    winget: Option<PathBuf>,
) -> AcquireOutcome {
    run_acquire_in_env(
        &Supervisor::new().expect("supervisor").cli_root(),
        settings,
        options,
        &CancelSignal::new().expect("cancel signal"),
        env,
        winget,
        |_, _| {},
    )
}

#[test]
fn acquire_outcome_tells_whether_the_requested_edition_is_present() {
    use AcquireEdition::*;

    let store_next_to_custom_dir = AcquireCase {
        name: "Store edition next to a custom directory",
        edition: Store,
        upgrade: false,
        elevated: false,
        custom_dir_set: true,
        present: &[CUSTOM_TOOL],
        winget_adds: ADDS_STORE,
        winget_exit: 0,
        winget_receives: &[INSTALL_STORE],
        exit_code: 0,
        installed: true,
    };
    let elevated_portable = AcquireCase {
        name: "elevated runner installs the WinGet edition for everyone",
        edition: Portable,
        elevated: true,
        custom_dir_set: false,
        present: &[],
        winget_adds: ADDS_PORTABLE,
        winget_receives: &[INSTALL_PORTABLE_FOR_EVERYONE],
        ..store_next_to_custom_dir
    };
    let elevated_upgrade_of_the_users_copy = AcquireCase {
        name: "elevated upgrade adds no second copy of the WinGet edition",
        upgrade: true,
        present: &[USER_PORTABLE_TOOL],
        winget_receives: &[],
        exit_code: 2,
        installed: false,
        ..elevated_portable
    };
    let unelevated_upgrade_of_the_copy_for_everyone = AcquireCase {
        name: "unelevated upgrade does not try to update the copy for everyone",
        upgrade: true,
        elevated: false,
        present: &[MACHINE_PORTABLE_TOOL],
        winget_receives: &[],
        exit_code: 2,
        ..elevated_portable
    };
    let cases = [
        store_next_to_custom_dir,
        AcquireCase {
            name: "WinGet edition next to a local folder",
            edition: Portable,
            custom_dir_set: false,
            present: &[LOCAL_FOLDER_TOOL],
            winget_adds: ADDS_PORTABLE,
            winget_receives: &[INSTALL_PORTABLE],
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "WinGet edition next to a custom directory and the Store edition",
            edition: Portable,
            present: &[CUSTOM_TOOL, STORE_TOOL],
            winget_adds: ADDS_PORTABLE,
            winget_receives: &[INSTALL_PORTABLE],
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "Store edition lands although WinGet reports an error",
            winget_exit: WINGET_ERROR,
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "WinGet fails and only the custom directory is there",
            winget_adds: None,
            winget_exit: WINGET_ERROR,
            exit_code: WINGET_ERROR,
            installed: false,
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "WinGet claims success but the edition never appears",
            winget_adds: None,
            exit_code: 1,
            installed: false,
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "hidden Store edition is already up to date",
            upgrade: true,
            present: &[CUSTOM_TOOL, STORE_TOOL],
            winget_adds: None,
            winget_exit: WINGET_UPDATE_NOT_APPLICABLE,
            winget_receives: &[UPGRADE_STORE],
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "failed upgrade keeps the hidden Store edition",
            upgrade: true,
            present: &[CUSTOM_TOOL, STORE_TOOL],
            winget_adds: None,
            winget_exit: WINGET_ERROR,
            winget_receives: &[UPGRADE_STORE],
            exit_code: WINGET_ERROR,
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "upgrade installs an edition that is not there yet",
            upgrade: true,
            ..store_next_to_custom_dir
        },
        elevated_portable,
        AcquireCase {
            name: "elevated runner finds the machine-wide package behind the Store edition",
            present: &[STORE_TOOL],
            ..elevated_portable
        },
        AcquireCase {
            name: "elevated runner adds a package for everyone next to the user's own",
            present: &[USER_PORTABLE_TOOL],
            ..elevated_portable
        },
        AcquireCase {
            name: "elevated runner upgrades the package for everyone, not the user's own",
            edition: Auto,
            upgrade: true,
            present: &[MACHINE_PORTABLE_TOOL, USER_PORTABLE_TOOL],
            winget_receives: &[UPGRADE_PORTABLE_FOR_EVERYONE],
            ..elevated_portable
        },
        AcquireCase {
            name: "elevated upgrade adds no second edition next to the user's own",
            edition: Auto,
            winget_adds: ADDS_STORE,
            ..elevated_upgrade_of_the_users_copy
        },
        elevated_upgrade_of_the_users_copy,
        AcquireCase {
            name: "elevated upgrade installs the Store edition when it is asked for by name",
            edition: Store,
            winget_adds: ADDS_STORE,
            winget_receives: &[INSTALL_STORE],
            exit_code: 0,
            installed: true,
            ..elevated_upgrade_of_the_users_copy
        },
        AcquireCase {
            name: "elevated upgrade installs the suite on a PC without it",
            edition: Auto,
            upgrade: true,
            winget_adds: ADDS_STORE,
            winget_receives: &[INSTALL_STORE],
            ..elevated_portable
        },
        AcquireCase {
            name: "unelevated upgrade updates the user's own copy",
            edition: Auto,
            upgrade: true,
            elevated: false,
            present: &[USER_PORTABLE_TOOL],
            winget_receives: &[UPGRADE_PORTABLE],
            ..elevated_portable
        },
        unelevated_upgrade_of_the_copy_for_everyone,
        AcquireCase {
            name: "unelevated auto upgrade does not try to update the copy for everyone",
            edition: Auto,
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "unelevated upgrade leaves the user's own copy alone while SysHub uses the other",
            present: &[MACHINE_PORTABLE_TOOL, USER_PORTABLE_TOOL],
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "unelevated upgrade finds the copy for everyone behind the Store edition",
            present: &[STORE_TOOL, MACHINE_PORTABLE_TOOL],
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "unelevated install adds no second copy next to the one for everyone",
            upgrade: false,
            exit_code: 0,
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "unelevated upgrade updates the user's own WinGet edition by name",
            present: &[USER_PORTABLE_TOOL],
            winget_receives: &[UPGRADE_PORTABLE],
            exit_code: 0,
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "unelevated upgrade adds the Store edition next to the copy for everyone",
            edition: Store,
            winget_adds: ADDS_STORE,
            winget_receives: &[INSTALL_STORE],
            exit_code: 0,
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "elevated upgrade updates the copy for everyone",
            elevated: true,
            winget_receives: &[UPGRADE_PORTABLE_FOR_EVERYONE],
            exit_code: 0,
            ..unelevated_upgrade_of_the_copy_for_everyone
        },
        AcquireCase {
            name: "elevated auto passes the scope only to the WinGet edition",
            edition: Auto,
            winget_adds: None,
            winget_exit: WINGET_ERROR,
            winget_receives: &[INSTALL_STORE, INSTALL_PORTABLE_FOR_EVERYONE],
            exit_code: WINGET_ERROR,
            installed: false,
            ..elevated_portable
        },
        AcquireCase {
            name: "auto stops at the custom directory",
            edition: Auto,
            winget_receives: &[],
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "auto upgrade leaves a local folder alone and reports that nothing was updated",
            edition: Auto,
            upgrade: true,
            custom_dir_set: false,
            present: &[LOCAL_FOLDER_TOOL],
            winget_receives: &[],
            exit_code: 2,
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "auto installs the Store edition while the custom directory is missing",
            edition: Auto,
            present: &[],
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "auto tries the WinGet edition after the Store one fails",
            edition: Auto,
            present: &[],
            winget_adds: None,
            winget_exit: WINGET_ERROR,
            winget_receives: &[INSTALL_STORE, INSTALL_PORTABLE],
            exit_code: WINGET_ERROR,
            installed: false,
            ..store_next_to_custom_dir
        },
        AcquireCase {
            name: "auto adds no second edition after WinGet reports success",
            edition: Auto,
            present: &[],
            winget_adds: None,
            exit_code: 1,
            installed: false,
            ..store_next_to_custom_dir
        },
    ];

    let results: Vec<_> = std::thread::scope(|scope| {
        let runs: Vec<_> = cases.iter().map(|case| scope.spawn(|| acquire(case))).collect();
        runs.into_iter().map(|run| run.join().expect("acquire")).collect()
    });
    let mut wrong = Vec::new();
    for (case, (outcome, received)) in cases.iter().zip(results) {
        if received != case.winget_receives
            || (outcome.exit_code, outcome.installed) != (case.exit_code, case.installed)
        {
            wrong.push(format!("{}: WinGet received {received:?}, {outcome:?}", case.name));
        }
    }
    assert!(wrong.is_empty(), "{wrong:#?}");
}

#[test]
fn an_elevated_upgrade_that_adds_nothing_says_how_to_update_or_install() {
    let pc = ScratchDir::new("user-copy");
    pc.tool(USER_PORTABLE_TOOL);
    let env = DiscoveryEnvironment { local_app_data: Some(pc.0.join("Local")), ..empty_pc() };
    for edition in [AcquireEdition::Auto, AcquireEdition::Portable] {
        let options =
            AcquireOptions { edition, upgrade: true, interactive: false, is_elevated: true };
        let outcome = acquire_with(&HubSettings::default(), &options, &env, None);
        for remedy in ["run this command without administrator rights", "leave out --upgrade"] {
            assert!(outcome.message.contains(remedy), "{edition:?}: {}", outcome.message);
        }
    }
}

#[test]
fn a_missing_winget_does_not_pass_a_custom_directory_off_as_the_requested_edition() {
    let pc = ScratchDir::new("no-winget");
    pc.tool(CUSTOM_TOOL);
    let settings = settings_with_custom_dir(&pc.0.join("Custom"));
    let options = AcquireOptions {
        edition: AcquireEdition::Store,
        upgrade: false,
        interactive: false,
        is_elevated: false,
    };
    let outcome = acquire_with(&settings, &options, &empty_pc(), None);
    assert_eq!((outcome.exit_code, outcome.installed), (2, false), "{outcome:?}");
}

#[test]
fn the_name_of_a_tool_cannot_start_a_second_program_in_windows_terminal() {
    let open = |name: &str| {
        let line = r#""C:\Program Files\Sysinternals\pslist.exe" -x a;b"#;
        opened_by_windows_terminal(&format_wt_terminal_parameters(name, &resolve_cmd_exe(), line))
    };
    let usual = open("PsList");
    assert_eq!(usual.title, "Sysinternals: PsList");

    for name in [
        r"x;C:\evil.exe",
        ";",
        ";;",
        "a;",
        r"a\;b",
        r"a\\;b",
        r"a\",
        r#"a";"b"#,
        r#"a\";C:\evil.exe "#,
    ] {
        let tab = open(name);
        assert_eq!(tab.title, format!("Sysinternals: {name}"));
        assert_eq!(tab.command_line, usual.command_line, "{name}");
    }
}

#[test]
fn a_terminal_refuses_every_control_character_but_a_tab() {
    let tool = TerminalTool::new();
    for code in (0x00..=0x1f).chain(0x7f..=0x9f).filter(|&code| code != 0x09) {
        let ch = char::from_u32(code).expect("character");
        for arguments in [format!("a{ch}b"), format!("\"a{ch}b\" & c")] {
            let refusal = tool.launch(&arguments, false, false).expect_err(&arguments);
            assert_eq!(refusal.code(), "launch_failed");
            let named = match ch {
                '\r' | '\n' => "line break".to_string(),
                _ => format!("U+{code:04X}"),
            };
            assert!(refusal.message().contains(&named), "{named}: {}", refusal.message());
        }
    }

    let typed = format!("{RECORD_AND_WAIT} a\tb \"c\td\" & e");
    assert_eq!(tool.terminal_faults(&typed, &typed, 0), Vec::<String>::new());
}

#[test]
fn a_terminal_refuses_the_first_line_that_is_too_long_for_cmd() {
    let tool = TerminalTool::new();
    // `cmd.exe` counts what it gets: a caret for each `&`, and two units for the crab.
    for (filler, on_the_line) in [("x", "x"), ("&", "^&"), ("🦀", "🦀")] {
        let typed = |count| format!("{RECORD_AND_WAIT} {}", filler.repeat(count));
        let counts: Vec<usize> = (1..9000).collect();
        // With administrator rights the line starts with a change to the folder of the tool.
        for elevated in [false, true] {
            let run_in_cmd = |parameters: &str| match elevated {
                false => tool.run_in_cmd(parameters, 0),
                true => tool.run_in_cmd_at(parameters, 0, &tool.pc.0, tool.exe.parent().expect("tool folder")),
            };
            let accepted =
                counts.partition_point(|&count| tool.launch(&typed(count), elevated, false).is_ok());

            let longest = tool.launch(&typed(accepted), elevated, false).expect("launch");
            let run = run_in_cmd(&longest.parameters);
            assert!(run == TerminalRun::only_the_tool(&typed(accepted)), "{accepted} of {filler}, {elevated}");

            let line = longest.parameters.strip_suffix('"').expect("closing quote");
            let run = run_in_cmd(&format!("{line}{on_the_line}\""));
            assert!(run.tool_received.is_none(), "{} of {filler} fit, {elevated}", accepted + 1);

            assert!(tool.launch(&typed(accepted), elevated, true).is_ok());
            for prefer_windows_terminal in [false, true] {
                let refusal = tool
                    .launch(&typed(accepted + 1), elevated, prefer_windows_terminal)
                    .expect_err("too long");
                assert_eq!(refusal.code(), "launch_failed");
                assert!(refusal.message().contains("too long"), "{}", refusal.message());
            }
        }
    }
}

#[test]
fn an_elevated_terminal_refuses_a_variable_that_another_program_could_define() {
    let tool = TerminalTool::new();
    // `cmd.exe` replaces variables before it reads carets, so here it looks up `^PLANTED^`.
    let launch = tool.launch(&format!("{RECORD_AND_WAIT} %PLANTED%"), false, false).expect("launch");
    let run = tool.run_in_cmd(&launch.parameters, 0);
    assert_eq!(run.files_left_behind, ["marker"], "there is nothing to refuse");

    let in_odd_folder = TerminalTool::in_folder(r"Sysinternals\50% off");
    let holds_a_variable = [
        (&tool, "%PLANTED%", "%PLANTED%"),
        (&tool, "-l 1 -q \"%PLANTED%\"", "%PLANTED%"),
        (&tool, "50% of 100%", "% of 100%"),
        (&tool, "%%", "%%"),
        (&in_odd_folder, "", "% off "),
    ];
    let holds_none = [
        (&tool, "50%"),
        (&tool, "%"),
        (&tool, "%PLANTED"),
        (&tool, "-l 1 \"100% & more\""),
    ];
    for prefer_windows_terminal in [false, true] {
        for (runner_is_elevated, elevated) in [(false, true), (true, false), (true, true)] {
            let launch = |tool: &TerminalTool, arguments| {
                tool.launch_from(runner_is_elevated, arguments, elevated, prefer_windows_terminal)
            };
            for (tool, arguments, variable) in holds_a_variable {
                let refusal = launch(tool, arguments).expect_err(arguments);
                assert_eq!(refusal.code(), "launch_failed");
                assert!(refusal.message().contains(variable), "{}", refusal.message());
            }
            for (tool, arguments) in holds_none {
                launch(tool, arguments).expect(arguments);
            }
        }
        for (tool, arguments, _) in holds_a_variable {
            tool.launch(arguments, false, prefer_windows_terminal).expect(arguments);
        }
    }
}

/// Windows Terminal runs what its settings say, and every program of the user can change them.
#[test]
fn a_terminal_with_administrator_rights_is_always_command_prompt() {
    let tool = TerminalTool::new();
    let command = tool.in_its_folder(&format!("/d /k \"\"{}\"\"", tool.exe.display()));
    for (runner_is_elevated, elevated, verb) in
        [(false, true, Some("runas")), (true, false, None), (true, true, Some("runas"))]
    {
        for prefer_windows_terminal in [false, true] {
            let launch = tool
                .launch_from(runner_is_elevated, "", elevated, prefer_windows_terminal)
                .expect("launch");
            assert_eq!(PathBuf::from(launch.file), resolve_cmd_exe());
            assert_eq!(launch.parameters, command);
            assert_eq!(launch.verb.as_deref(), verb);
            assert_eq!(launch.success_message, "Opened PsList in Command Prompt.");
        }
    }

    let without_rights = tool.launch("", false, true).expect("launch");
    assert!(without_rights.file.ends_with("wt.exe"), "{}", without_rights.file);
    assert_eq!(without_rights.verb, None);
    assert_eq!(without_rights.success_message, "Opened PsList in Windows Terminal.");
}

/// The pages name the terminal that a tool opens in by this report.
#[test]
fn an_elevated_runner_reports_no_windows_terminal() {
    let report = discover_in_env(&HubSettings::default(), true, &empty_pc());
    assert!(!report.install_info.windows_terminal_available);
}

#[test]
fn only_a_windows_terminal_that_microsoft_published_is_found() {
    let pc = ScratchDir::new("windows-terminal");
    let program_files = pc.0.join("Program Files");
    let found = || find_windows_terminal_exe_in(false, Some(&program_files), None, false);

    let from_microsoft = pc.tool(WINDOWS_TERMINAL);
    assert_eq!(found().as_ref(), Some(&from_microsoft));

    // Each of these would win, because it has the highest version.
    for package in [
        "Microsoft.WindowsTerminal_9999.0.0.0_x64__abcdefghjkmnp",
        "Microsoft.WindowsTerminal_9999.0.0.0_x64_8wekyb3d8bbwe_abcdefghjkmnp",
        "Microsoft.WindowsTerminal_9999.0.0.0_x64_en_8wekyb3d8bbwe",
        "Microsoft.WindowsTerminal_9999",
    ] {
        pc.tool(&format!(r"Program Files\WindowsApps\{package}\wt.exe"));
        assert_eq!(found().as_ref(), Some(&from_microsoft), "{package}");
    }

    fs::remove_file(&from_microsoft).expect("remove the genuine wt.exe");
    assert_eq!(found(), None);
}

fn rule_for(
    pc: &ScratchDir,
    user_can_change: impl Fn(&Path) -> std::io::Result<bool> + 'static,
) -> TrustRule {
    let pc = without_links(&pc.0);
    TrustRule::new(
        Some(pc.join("Program Files")),
        Some(pc.join("Program Files (x86)")),
        Box::new(user_can_change),
        Box::new(|_| Ok(true)),
    )
}

/// What the runner knows on a PC that has only Process Explorer.
fn process_explorer(pc: &ScratchDir) -> DiscoverySnapshot {
    let tool = pc.tool(r"Custom\procexp64.exe");
    let folder = tool.parent().expect("folder");
    discover_in_env(&settings_with_custom_dir(folder), false, &empty_pc())
}

/// Asks for a start as administrator, as if Process Explorer were `tool`. Nothing is started.
fn elevate(
    snapshot: &DiscoverySnapshot,
    tool: &Path,
    rule: &TrustRule,
) -> Result<PreparedShellExec, LaunchError> {
    let mut snapshot = snapshot.clone();
    let entry = snapshot.tools.iter_mut().find(|t| t.id == "procexp").expect("procexp");
    entry.full_executable_path = tool.to_string_lossy().into_owned();
    let settings = HubSettings::default();
    let rescan = snapshot.clone();
    prepare_tool_launch_by_rule(
        "procexp",
        &mut snapshot,
        &settings,
        false,
        Some(true),
        "",
        false,
        rule,
        || rescan.clone(),
    )
}

/// Returns the verb that Windows would receive, or the code of the refusal.
fn verdict(launch: Result<PreparedShellExec, LaunchError>) -> String {
    match launch {
        Ok(prepared) => prepared.verb.unwrap_or_default(),
        Err(refusal) => refusal.code().to_string(),
    }
}

#[test]
fn a_tool_is_elevated_only_if_the_user_can_replace_nothing_up_to_program_files() {
    let pc = ScratchDir::new("replaceable");
    let snapshot = process_explorer(&pc);
    let drive = without_links(&pc.0);
    for tool in [
        r"Program Files\WinGet\Packages\Microsoft.Sysinternals.Suite_x\procexp64.exe",
        r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe\Tools\procexp64.exe",
        r"Program Files (x86)\Sysinternals\procexp64.exe",
    ] {
        let tool = without_links(&pc.tool(tool));
        // A standard user may add folders to the drive itself.
        for elsewhere in [drive.clone(), tool.with_file_name("pslist.exe")] {
            let rule = rule_for(&pc, move |path| Ok(path == elsewhere));
            assert_eq!(verdict(elevate(&snapshot, &tool, &rule)), "runas");
        }

        let install = install_folder(&tool);
        for part in tool.ancestors().take_while(|part| *part != drive) {
            let (changeable, unknown) = (part.to_path_buf(), part.to_path_buf());
            let advice = if part.starts_with(&install) {
                "and may have replaced the tool. Install the Sysinternals Suite from the Microsoft Store, then select Rescan in Settings.".to_string()
            } else {
                format!("Ask an administrator to restore the permissions of {}, then select Rescan in Settings.", part.display())
            };
            let rules = [
                (rule_for(&pc, move |path| Ok(path == changeable)), advice),
                (
                    rule_for(&pc, move |path| {
                        if path == unknown { Err(std::io::Error::other("no idea")) } else { Ok(false) }
                    }),
                    "no idea".to_string(),
                ),
            ];
            for (rule, reason) in rules {
                let refusal = elevate(&snapshot, &tool, &rule).expect_err(&reason);
                assert_eq!(refusal.code(), "untrusted_elevation_path");
                let (message, part) = (refusal.message(), part.display().to_string());
                let names_the_part = message.contains(&part) && !message.contains(&format!(r"{part}\"));
                assert!(names_the_part && message.contains(&reason), "{message}");
            }
        }
    }
}

#[test]
fn an_elevated_runner_checks_every_start_and_a_normal_runner_only_the_elevated_ones() {
    let pc = ScratchDir::new("every-start");
    let mut snapshot = process_explorer(&pc);
    let tool = without_links(&pc.tool(r"Program Files\Sysinternals\procexp64.exe"));
    let entry = snapshot.tools.iter_mut().find(|t| t.id == "procexp").expect("procexp");
    entry.full_executable_path = tool.to_string_lossy().into_owned();
    let changeable = tool.clone();
    let rule = rule_for(&pc, move |path| Ok(path == changeable));
    let _rule_applies = TestSwitchOff::from_now_on();
    for (runner_is_elevated, elevated, checked) in
        [(false, false, false), (false, true, true), (true, false, true), (true, true, true)]
    {
        let rescan = snapshot.clone();
        let launch = prepare_tool_launch_by_rule(
            "procexp",
            &mut snapshot.clone(),
            &HubSettings::default(),
            runner_is_elevated,
            Some(elevated),
            "",
            false,
            &rule,
            || rescan.clone(),
        );
        let refused = matches!(&launch, Err(refusal) if refusal.code() == "untrusted_elevation_path");
        assert_eq!(refused, checked, "{runner_is_elevated} {elevated}: {:?}", launch.map(|l| l.file));
    }
}

/// `cmd.exe` looks for a program in the current folder first, so in the profile folder it would find one
/// that another program put there.
#[test]
fn a_terminal_with_administrator_rights_opens_in_the_folder_of_the_tool() {
    let profile = PathBuf::from(std::env::var_os("USERPROFILE").expect("profile folder"));
    let tool = TerminalTool::new();
    let tools = tool.exe.parent().expect("tool folder");
    for (runner_is_elevated, elevated, folder) in [
        (false, false, profile.as_path()),
        (false, true, tools),
        (true, false, tools),
        (true, true, tools),
    ] {
        let launch = tool.launch_from(runner_is_elevated, "", elevated, false).expect("launch");
        assert_eq!(launch.working_dir.as_deref(), Some(folder));
    }
}

/// Windows starts a program with administrator rights in the system folder, whatever folder it was
/// asked for, so the terminal changes to the folder of the tool itself.
#[test]
fn a_terminal_with_administrator_rights_runs_the_tool_in_its_folder() {
    let tool = TerminalTool::in_folder(r"Sysinternals\a & b !x (y) ^z");
    let folder = tool.exe.parent().expect("tool folder");
    let start_in = tool.pc.0.join("System32");
    fs::create_dir(&start_in).expect("start folder");
    for arguments in ["a", "a&echo planted>marker", r#""C:\a & b" 100% !OS! ^&"#] {
        let typed = format!("{RECORD_AND_WAIT} {arguments}");
        let launch = tool.launch(&typed, true, false).expect("launch");
        assert_eq!(launch.verb.as_deref(), Some("runas"));
        let run = tool.run_in_cmd_at(&launch.parameters, 0, &start_in, folder);
        assert_eq!(run, TerminalRun::only_the_tool(&typed), "{}", launch.parameters);
        assert!(fs::read_dir(&start_in).expect("start folder").next().is_none(), "{arguments}");
    }
}

/// A program can make `C:` lead to a folder of its own for every program of its user. A junction does
/// the same to Program Files here.
#[test]
fn a_program_files_folder_that_leads_elsewhere_protects_nothing() {
    let pc = ScratchDir::new("redirected");
    let snapshot = process_explorer(&pc);
    let planted = pc.tool(r"Planted\Sysinternals\procexp64.exe");
    let program_files = pc.0.join("Program Files");
    link_folder(&program_files, &pc.0.join("Planted"));
    for tool in [planted, program_files.join(r"Sysinternals\procexp64.exe")] {
        let refused = verdict(elevate(&snapshot, &tool, &rule_for(&pc, |_| Ok(false))));
        assert_eq!(refused, "untrusted_elevation_path", "{}", tool.display());
    }
}

#[test]
fn a_refusal_names_the_folder_that_a_link_leads_to() {
    let pc = ScratchDir::new("elsewhere");
    let snapshot = process_explorer(&pc);
    let tool = without_links(&pc.tool(r"Tools\procexp64.exe"));
    let tools = tool.parent().expect("tool folder");
    let linked = pc.0.join(r"Program Files\Sysinternals");
    fs::create_dir(pc.0.join("Program Files")).expect("Program Files");
    link_folder(&linked, tools);

    let refusal = |tool: &Path| {
        let rule = rule_for(&pc, |_| Ok(false));
        let refusal = elevate(&snapshot, tool, &rule).expect_err("refusal");
        assert_eq!(refusal.code(), "untrusted_elevation_path");
        refusal.message()
    };
    let through_the_link = refusal(&linked.join("procexp64.exe"));
    let direct = refusal(&tool);

    let names = |message: &str, folder: &Path| message.contains(folder.to_str().expect("folder"));
    assert!(names(&through_the_link, &linked), "{through_the_link}");
    for message in [&through_the_link, &direct] {
        assert!(names(message, tools), "{message}");
    }
    let extract_into = |message: &str, folder: &str| {
        let advice = format!(", or download it again and extract it into {folder}, then select Rescan in Settings.");
        message.ends_with(&advice)
    };
    assert!(extract_into(&direct, r"Program Files\Sysinternals"), "{direct}");
    // The tools are already in Program Files\Sysinternals, as far as the user can see.
    let not_a_link = r"a Program Files\Sysinternals folder that isn't a link";
    assert!(extract_into(&through_the_link, not_a_link), "{through_the_link}");
}

/// Asks the rule that SysHub uses, on real files.
#[test]
fn windows_decides_what_the_user_can_change() {
    let pc = ScratchDir::new("real-rule");
    let snapshot = process_explorer(&pc);
    let tool = pc.tool(r"Program Files\Sysinternals\procexp64.exe");
    let program_files = without_links(&pc.0).join("Program Files");
    let ask = || {
        let program_files = Some(program_files.clone());
        let can_change = |path: &Path| UserRights::Runner.can_change(path);
        let rule = TrustRule::new(program_files, None, Box::new(can_change), Box::new(|_| Ok(true)));
        verdict(elevate(&snapshot, &tool, &rule))
    };
    if !is_current_process_elevated() {
        assert_eq!(ask(), "untrusted_elevation_path");
    }
    // To a thread with low integrity, the files of this test are what Program Files is to a user.
    assert_eq!(from_low_integrity(ask), "runas");
}

/// Undoes `grant_user`, so that the scratch folder can be deleted.
struct Unlocked(Vec<PathBuf>);

impl Drop for Unlocked {
    fn drop(&mut self) {
        for path in &self.0 {
            set_permissions(path, "D:(A;OICI;FA;;;OW)");
        }
    }
}

fn set_permissions(path: &Path, sddl: &str) -> bool {
    use windows_sys::Win32::Security::{DACL_SECURITY_INFORMATION, SetFileSecurityW};

    let descriptor = SecurityDescriptor::from_sddl(sddl).expect("security descriptor");
    let descriptor = descriptor.as_security_attributes(false).lpSecurityDescriptor;
    unsafe { SetFileSecurityW(to_wide(path).as_ptr(), DACL_SECURITY_INFORMATION, descriptor) != 0 }
}

/// Leaves this user these rights and nobody any other. Without an entry for the owner, Windows lets the
/// owner change the permissions in any case. What an elevated test makes belongs to Administrators.
fn grant_user(path: &Path, rights: u32) {
    let user = RunnerIdentity::current(None).expect("identity").user_sid;
    let sddl = format!("D:P(A;;{rights:#x};;;OW)(A;;{rights:#x};;;{user})");
    assert!(set_permissions(path, &sddl), "{}", path.display());
}

#[test]
fn every_right_to_change_or_replace_counts_also_while_the_program_runs() {
    use windows_sys::Win32::Storage::FileSystem::{
        DELETE, FILE_ADD_FILE, FILE_ADD_SUBDIRECTORY, FILE_APPEND_DATA, FILE_DELETE_CHILD,
        FILE_WRITE_ATTRIBUTES, FILE_WRITE_DATA, WRITE_DAC, WRITE_OWNER,
    };
    const READ_AND_EXECUTE: u32 = 0x1200a9;
    const WRITE: u32 = FILE_WRITE_DATA | FILE_APPEND_DATA | FILE_WRITE_ATTRIBUTES;

    let pc = ScratchDir::new("rights");
    let parent = pc.0.join("parent");
    fs::create_dir(&parent).expect("parent");

    // The last column tells whether the user can change the file, or put another one in its place.
    let files = [
        ("nothing", 0, false),
        ("write", FILE_WRITE_DATA, true),
        ("append", FILE_APPEND_DATA, true),
        ("delete", DELETE, true),
        ("permissions", WRITE_DAC, true),
        ("owner", WRITE_OWNER, true),
        ("read-only", WRITE, true),
    ]
    .map(|(name, extra, changeable)| {
        let file = parent.join(format!("{name}.exe"));
        fs::copy(fake_tool_exe_path(), &file).expect("copy");
        let mut attributes = fs::metadata(&file).expect("attributes").permissions();
        attributes.set_readonly(name == "read-only");
        fs::set_permissions(&file, attributes).expect("attributes");
        grant_user(&file, READ_AND_EXECUTE | extra);
        (file, changeable)
    });
    let folders = [
        ("nothing", 0, false),
        ("add a file", FILE_ADD_FILE, true),
        ("add a folder", FILE_ADD_SUBDIRECTORY, true),
        ("delete a child", FILE_DELETE_CHILD, true),
        ("delete", DELETE, true),
        ("permissions", WRITE_DAC, true),
        ("owner", WRITE_OWNER, true),
    ]
    .map(|(name, extra, changeable)| {
        let folder = parent.join(name);
        fs::create_dir(&folder).expect("folder");
        grant_user(&folder, READ_AND_EXECUTE | extra);
        (folder, changeable)
    });
    // Somebody who hides a right by giving up all others, also the one to look at the file.
    let sly = parent.join("only permissions.exe");
    fs::write(&sly, "MZ").expect("file");
    grant_user(&sly, WRITE_DAC);

    // Who may delete a child of this folder may delete each of the files.
    grant_user(&parent, READ_AND_EXECUTE | WRITE_DAC);
    let _unlocked = Unlocked(vec![parent, sly.clone()]);

    let user = rights_of_the_users_other_programs();
    let answer = |path: &Path| user.can_change(path).expect("answer");
    for (path, changeable) in files.iter().chain(&folders) {
        assert_eq!(answer(path), *changeable, "{}", path.display());
    }
    for (file, changeable) in &files {
        let running = format!("\"{}\" --sleep 30000", file.display());
        let _running = OwnedProcess::spawn(&running, GRANT_EVERYTHING);
        assert_eq!(answer(file), *changeable, "{} runs", file.display());
    }
    assert!(answer(&sly));
}

#[test]
fn a_file_of_the_user_is_changeable_and_one_of_windows_is_not() {
    let pc = ScratchDir::new("in-use");
    let mine = pc.0.join("mine.exe");
    fs::copy(fake_tool_exe_path(), &mine).expect("copy");
    let user = rights_of_the_users_other_programs();
    let answer = |path: &Path| user.can_change(path).expect("answer");
    let expect_changeable = |state: &str| {
        assert!(answer(&mine), "{state}");
        let with_low_integrity = from_low_integrity(|| UserRights::Runner.can_change(&mine));
        assert!(!with_low_integrity.expect("answer"), "{state}");
    };

    expect_changeable("idle");
    let running = format!("\"{}\" --sleep 30000", mine.display());
    let running = OwnedProcess::spawn(&running, GRANT_EVERYTHING);
    expect_changeable("running");
    drop(running);
    let _open = fs::File::options().read(true).share_mode(0).open(&mine).expect("open");
    expect_changeable("open in another program");

    for of_windows in [resolve_cmd_exe(), system_directory(), windows_directory()] {
        assert!(!answer(&of_windows), "{}", of_windows.display());
    }

    for unknown in [pc.0.join("missing.exe"), PathBuf::from("Cargo.toml")] {
        assert!(user.can_change(&unknown).is_err(), "{}", unknown.display());
    }
}

#[test]
fn only_files_inside_the_admin_protected_folders_may_be_elevated() {
    let pc = ScratchDir::new("roots");
    let program_files = pc.0.join("Program Files");

    let mut rows = Vec::from(
        [
            (r"Program Files\Sysinternals\procexp64.exe", true),
            (r"Program Files (x86)\Sysinternals\procexp64.exe", true),
            (
                r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe\Tools\procexp64.exe",
                true,
            ),
            (r"Program Files\WinGet\Packages\Microsoft.Sysinternals.Suite_x\procexp64.exe", true),
            (r"Program Files\procexp64.exe", false),
            (r"Program Files\Contoso\procexp64.exe", false),
            (r"Program Files\Sysinternals Evil\procexp64.exe", false),
            (r"Program Files Evil\procexp64.exe", false),
            (r"Program Files Evil\Sysinternals\procexp64.exe", false),
            (r"Program Files (x86)\WindowsApps\x\procexp64.exe", false),
            (
                r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__abcdefghjkmnp\Tools\procexp64.exe",
                false,
            ),
            (r"Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abcdefghjkmnp\procexp64.exe", false),
            (r"Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe\procexp64.exe", false),
            (r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_x\Tools\procexp64.exe", false),
            (r"Program Files\WindowsApps\procexp64.exe", false),
            (r"Users\me\Sysinternals\procexp64.exe", false),
            (r"Users\me\AppData\Local\Microsoft\WinGet\Packages\x\procexp64.exe", false),
            (r"Custom\procexp64.exe", false),
        ]
        .map(|(relative, allowed)| (pc.tool(relative), allowed)),
    );
    rows.extend([
        (program_files.join(r"Sysinternals\..\..\Custom\procexp64.exe"), false),
        // A real file, relative to the folder that cargo runs tests in.
        (PathBuf::from("Cargo.toml"), false),
    ]);
    // An accepted file by its network name. Only a PC that shares its drives has one, so on the others
    // the comparison that the rule makes has to do.
    let accepted = without_links(&program_files).join(r"Sysinternals\procexp64.exe");
    let accepted = accepted.to_string_lossy();
    let over_the_network = PathBuf::from(format!(r"\\localhost\{}", accepted.replacen(':', "$", 1)));
    assert!(!is_path_strictly_inside(&over_the_network, &without_links(&program_files)));
    if over_the_network.is_file() {
        rows.push((over_the_network, false));
    }

    let snapshot = process_explorer(&pc);
    let rule = rule_for(&pc, |_| Ok(false));
    for (path, allowed) in rows {
        let expected = if allowed { "runas" } else { "untrusted_elevation_path" };
        assert_eq!(verdict(elevate(&snapshot, &path, &rule)), expected, "{}", path.display());
    }

    // The disk decides in which case the name of the folder is written.
    let other_pc = ScratchDir::new("lower-case");
    let foreign = other_pc
        .tool(r"Program Files\windowsapps\Contoso.App_1.0.0.0_x64__abcdefghjkmnp\procexp64.exe");
    let rule = rule_for(&other_pc, |_| Ok(false));
    assert_eq!(verdict(elevate(&snapshot, &foreign, &rule)), "untrusted_elevation_path");
}

fn install_folder(tool: &Path) -> PathBuf {
    let in_package = tool.ancestors().find(|folder| {
        folder.parent().and_then(Path::file_name).is_some_and(|name| name == "WindowsApps")
    });
    in_package.or(tool.parent()).expect("install folder").to_path_buf()
}

/// Returns where `path` leads, without the `\\?\` that Windows puts in front.
fn without_links(path: &Path) -> PathBuf {
    let resolved = fs::canonicalize(path).expect("resolve");
    let plain = resolved.to_str().and_then(|path| path.strip_prefix(r"\\?\"));
    PathBuf::from(plain.expect("local path"))
}

/// Makes a junction, which needs no administrator rights.
fn link_folder(junction: &Path, target: &Path) {
    let mklink = format!("mklink /J \"{}\" \"{}\"", junction.display(), target.display());
    let made = Command::new(resolve_cmd_exe())
        .raw_arg(format!("/d /c {mklink}"))
        .stdout(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW)
        .status()
        .expect("start cmd.exe");
    assert!(made.success(), "{mklink}: {made}");
}

#[test]
fn an_elevated_launch_starts_the_checked_file_and_not_the_junction_that_led_to_it() {
    let pc = ScratchDir::new("junction");
    pc.tool(r"Program Files\Sysinternals\procexp.exe");
    pc.tool(r"Program Files\Sysinternals\pslist.exe");
    pc.tool(WINDOWS_TERMINAL);
    let program_files = pc.0.join("Program Files");
    let checked = without_links(&program_files.join("Sysinternals"));
    let junction = pc.0.join("Junction");
    link_folder(&junction, &checked);

    let snapshot = discover_in_env(&settings_with_custom_dir(&junction), false, &empty_pc());
    let launch = |tool, elevated, in_terminal, prefer_windows_terminal| {
        prepare_tool_launch_by_rule(
            tool,
            &mut snapshot.clone(),
            &HubSettings { prefer_windows_terminal, ..Default::default() },
            false,
            Some(elevated),
            "",
            in_terminal,
            &rule_for(&pc, |_| Ok(false)),
            || unreachable!("the tool is installed"),
        )
        .expect("launch")
    };

    for (elevated, folder, other_folder) in
        [(true, &checked, &junction), (false, &junction, &checked)]
    {
        let direct = launch("procexp", elevated, false, false);
        assert_eq!(direct.verb.is_some(), elevated);
        assert_eq!(PathBuf::from(direct.file), folder.join("procexp.exe"));
        assert_eq!(direct.working_dir.as_ref(), Some(folder));

        for prefer_windows_terminal in [false, true] {
            let terminal = launch("pslist", elevated, true, prefer_windows_terminal);
            assert_eq!(terminal.verb.is_some(), elevated);
            let in_windows_terminal = prefer_windows_terminal && !elevated;
            assert_eq!(terminal.file.ends_with("wt.exe"), in_windows_terminal, "{}", terminal.file);
            let names = |path: &Path| terminal.parameters.contains(path.to_str().expect("path"));
            assert!(names(&folder.join("pslist.exe")), "{}", terminal.parameters);
            assert!(!names(other_folder), "{}", terminal.parameters);
        }
    }
}

/// A variable that is set for the terminal and not for the runner, which therefore leaves its name in
/// the arguments. An elevated terminal can have such variables.
const ONLY_IN_TERMINAL: (&str, &str) = ("ONLY_IN_TERMINAL", "&echo planted>marker");

/// A variable that another program of the user created. Windows allows carets in its name.
const WITH_CARETS_IN_ITS_NAME: (&str, &str) = ("^PLANTED^", "&echo planted>marker");

/// Arguments that make the stand-in tool write down its PID and then wait.
const RECORD_AND_WAIT: &str = "--pid-file pid --sleep 30000";

/// Stands in for a user who turned on delayed expansion for every `cmd.exe`.
const DELAYED_EXPANSION_ON: &str = "/v:on ";

/// What one run of `cmd.exe` did.
#[derive(Debug, PartialEq)]
struct TerminalRun {
    tool_received: Option<String>,
    files_left_behind: Vec<String>,
}

impl TerminalRun {
    fn only_the_tool(arguments: &str) -> Self {
        Self { tool_received: Some(arguments.to_string()), files_left_behind: Vec::new() }
    }
}

/// Where Windows installs Windows Terminal, below a folder that stands in for the system drive.
const WINDOWS_TERMINAL: &str =
    r"Program Files\WindowsApps\Microsoft.WindowsTerminal_1.25.3551.0_x64__8wekyb3d8bbwe\wt.exe";

/// A stand-in `pslist.exe` in a folder that the runner may elevate from, on a PC with Windows Terminal.
struct TerminalTool {
    pc: ScratchDir,
    exe: PathBuf,
    snapshot: DiscoverySnapshot,
}

impl TerminalTool {
    fn new() -> Self {
        Self::in_folder("Sysinternals")
    }

    fn in_folder(below_program_files: &str) -> Self {
        let pc = ScratchDir::new("terminal");
        let relative = format!(r"Program Files\{below_program_files}\pslist.exe");
        let exe = without_links(&pc.tool(&relative));
        fs::copy(fake_tool_exe_path(), &exe).expect("copy the stand-in tool");
        let folder = exe.parent().expect("tool folder");
        let snapshot = discover_in_env(&settings_with_custom_dir(folder), false, &empty_pc());
        pc.tool(WINDOWS_TERMINAL);
        Self { pc, exe, snapshot }
    }

    fn launch(
        &self,
        arguments: &str,
        elevated: bool,
        prefer_windows_terminal: bool,
    ) -> Result<PreparedShellExec, LaunchError> {
        self.launch_from(false, arguments, elevated, prefer_windows_terminal)
    }

    fn launch_from(
        &self,
        runner_is_elevated: bool,
        arguments: &str,
        elevated: bool,
        prefer_windows_terminal: bool,
    ) -> Result<PreparedShellExec, LaunchError> {
        let settings =
            HubSettings { auto_accept_eula: false, prefer_windows_terminal, ..Default::default() };
        prepare_tool_launch_by_rule(
            "pslist",
            &mut self.snapshot.clone(),
            &settings,
            runner_is_elevated,
            Some(elevated),
            arguments,
            true,
            &rule_for(&self.pc, |_| Ok(false)),
            || unreachable!("the tool is installed"),
        )
    }

    fn in_its_folder(&self, parameters: &str) -> String {
        let folder = self.exe.parent().expect("tool folder").display().to_string();
        parameters.replacen("/k \"", &format!("/k \"cd /d \"{folder}\" && "), 1)
    }

    /// The parameters `wt.exe` gets.
    fn windows_terminal_parameters(&self, arguments: &str) -> String {
        let launch = self.launch(arguments, false, true).expect("launch");
        assert!(launch.file.ends_with("wt.exe"), "{}", launch.file);
        launch.parameters
    }

    /// Runs `parameters` in a hidden `cmd.exe` that closes afterwards. Ends the tool with `tool_exit`
    /// once Windows has reported what the tool received.
    fn run_in_cmd(&self, parameters: &str, tool_exit: u32) -> TerminalRun {
        let folder = self.pc.0.join(unique_name("run"));
        fs::create_dir(&folder).expect("working folder");
        self.run_in_cmd_at(parameters, tool_exit, &folder, &folder)
    }

    fn run_in_cmd_at(
        &self,
        parameters: &str,
        tool_exit: u32,
        start_in: &Path,
        lands_in: &Path,
    ) -> TerminalRun {
        let folder = lands_in;
        let _ = fs::remove_file(folder.join("pid"));
        let mut cmd = Command::new(resolve_cmd_exe())
            .raw_arg(parameters.replacen(" /k ", " /c ", 1))
            .env(ONLY_IN_TERMINAL.0, ONLY_IN_TERMINAL.1)
            .env(WITH_CARETS_IN_ITS_NAME.0, WITH_CARETS_IN_ITS_NAME.1)
            .current_dir(start_in)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW)
            .spawn()
            .expect("start cmd.exe");

        let tool_pid = loop {
            let pid = fs::read_to_string(folder.join("pid")).ok().and_then(|pid| pid.parse().ok());
            if pid.is_some() || cmd.try_wait().expect("cmd.exe status").is_some() {
                break pid;
            }
            std::thread::sleep(Duration::from_millis(5));
        };
        let command_line = tool_pid.and_then(|pid| {
            let command_line = read_command_line(pid);
            let tool = OwnedHandle::new(unsafe { OpenProcess(PROCESS_TERMINATE, 0, pid) });
            unsafe { TerminateProcess(tool.expect("tool handle").raw(), tool_exit) };
            command_line
        });
        cmd.wait().expect("cmd.exe exit");

        // `cmd.exe` hands on the quotes that keep it from reading a percent sign.
        let program = format!("\"{}\"", self.exe.display().to_string().replace('%', "\"%\""));
        let tool_name = self.exe.file_name().expect("tool name").to_string_lossy().into_owned();
        TerminalRun {
            tool_received: command_line
                .map(|line| line.strip_prefix(&program).expect("program").trim_start().to_string()),
            files_left_behind: fs::read_dir(folder)
                .expect("working folder")
                .map(|file| file.expect("file").file_name().to_string_lossy().into_owned())
                .filter(|name| name != "pid" && *name != tool_name)
                .collect(),
        }
    }

    /// Runs the tool with arguments that nothing has looked at first.
    fn run_unescaped(&self, arguments: &str, tool_exit: u32) -> TerminalRun {
        let line = format!("\"{}\" {arguments}", self.exe.display());
        self.run_in_cmd(&format!("{DELAYED_EXPANSION_ON}/d /k \"{line}\""), tool_exit)
    }

    /// Opens the tool with `typed` in every kind of terminal. Returns a line for each one that runs
    /// anything else, or that hands the tool something other than `received`.
    fn terminal_faults(&self, typed: &str, received: &str, tool_exit: u32) -> Vec<String> {
        let mut faults = Vec::new();
        let launch = self.launch(typed, false, false).expect("launch");
        for user_setting in ["", DELAYED_EXPANSION_ON] {
            let parameters = format!("{user_setting}{}", launch.parameters);
            let run = self.run_in_cmd(&parameters, tool_exit);
            if run != TerminalRun::only_the_tool(received) {
                faults.push(format!("{typed} -> {run:?}"));
            }
        }

        let holds_a_variable = received.matches('%').count() > 1;
        match self.launch(typed, true, false) {
            Err(_) if holds_a_variable => {}
            Ok(as_admin)
                if !holds_a_variable
                    && as_admin.verb.as_deref() == Some("runas")
                    && as_admin.parameters == self.in_its_folder(&launch.parameters) => {}
            as_admin => faults.push(format!("{typed} -> as administrator {as_admin:?}")),
        }

        let tab = opened_by_windows_terminal(&self.windows_terminal_parameters(typed));
        if tab.command_line != format!("{} {}", resolve_cmd_exe().display(), launch.parameters) {
            faults.push(format!("{typed} -> Windows Terminal starts {}", tab.command_line));
        }
        faults
    }
}

/// The tab that Windows Terminal opens.
struct TerminalTab {
    title: String,
    command_line: String,
}

/// Returns the one tab that Windows Terminal opens, by the rules in the `Commandline.cpp`,
/// `AppCommandlineArgs.cpp`, and `ConptyConnection.cpp` of its 1.25 release.
fn opened_by_windows_terminal(parameters: &str) -> TerminalTab {
    let line = to_wide(format!("wt.exe {parameters}"));
    let argv: Vec<String> = unsafe {
        let mut argc = 0;
        let argv = CommandLineToArgvW(line.as_ptr(), &mut argc);
        assert!(!argv.is_null(), "CommandLineToArgvW");
        let copied = (0..argc as usize).map(|i| from_wide_ptr(*argv.add(i))).collect();
        LocalFree(argv.cast());
        copied
    };
    let argv: Vec<String> = argv
        .iter()
        .map(|arg| {
            assert!(!arg.replace(r"\;", "").contains(';'), "{arg} starts a second tab");
            arg.replace(r"\;", ";")
        })
        .collect();
    let [_, new_tab, title_option, title, command @ ..] = argv.as_slice() else {
        panic!("{argv:?}")
    };
    assert_eq!((new_tab.as_str(), title_option.as_str()), ("new-tab", "--title"));

    let command: Vec<String> = command
        .iter()
        .map(|arg| if arg.contains(' ') { format!("\"{arg}\"") } else { arg.clone() })
        .collect();
    let command_line =
        command.join(" ").replace(&format!("%{}%", ONLY_IN_TERMINAL.0), ONLY_IN_TERMINAL.1);
    TerminalTab { title: title.clone(), command_line }
}

/// Collects what `check` returns for every row, four rows at a time.
fn check_rows<T: Sync>(rows: &[T], check: impl Fn(&T) -> Vec<String> + Sync) -> Vec<String> {
    std::thread::scope(|scope| {
        let workers: Vec<_> = rows
            .chunks(rows.len().div_ceil(4))
            .map(|rows| scope.spawn(|| rows.iter().flat_map(&check).collect::<Vec<_>>()))
            .collect();
        workers.into_iter().flat_map(|worker| worker.join().expect("rows")).collect()
    })
}

#[test]
fn a_terminal_hands_every_argument_to_the_tool_and_runs_nothing_else() {
    let tool = TerminalTool::new();
    // The number is the exit code of the tool, which `&&` and `||` look at.
    let rows = [
        ("a&echo planted>marker", 0),
        ("a&&echo planted>marker", 0),
        ("a|echo planted>marker", 0),
        ("a||echo planted>marker", 1),
        ("a&(echo planted>marker)", 0),
        ("a>marker", 0),
        ("a>>marker", 0),
        ("a 2>marker", 0),
        ("a<missing", 0),
        ("a^b ^^ ^", 0),
        ("^&echo planted>marker", 0),
        ("%CD% 100%", 0),
        ("%ONLY_IN_TERMINAL%", 0),
        ("%OS:Windows_NT=&echo planted>marker&%", 0),
        ("!OS!", 0),
        ("a^b!c", 0),
        (r#""a\"&echo planted>marker"#, 0),
        (r#"a&echo planted>marker ""#, 0),
        (r#""C:\a & b" "c|d" "100%" & "e^f\\""#, 0),
        (r"a;b&echo planted>marker\;c;", 0),
        ("naïve 日本語 🦀&echo planted>marker", 0),
        (r##"~}|{`_^]\[@?>=<;:/.-,+*)('&%$#"!"##, 0),
    ];
    let faults = check_rows(&rows, |&(arguments, tool_exit)| {
        let typed = format!("{RECORD_AND_WAIT} {arguments}");
        let unescaped = tool.run_unescaped(&typed, tool_exit);
        assert_ne!(unescaped, TerminalRun::only_the_tool(&typed), "{arguments} is harmless");
        tool.terminal_faults(&typed, &typed, tool_exit)
    });
    assert!(faults.is_empty(), "{faults:#?}");
}

#[test]
fn the_value_of_a_variable_cannot_leave_its_argument_in_a_terminal() {
    const THIS_TEST: &str = "the_value_of_a_variable_cannot_leave_its_argument_in_a_terminal";
    const LINE_BREAK: (&str, &str) = ("WITH_LINE_BREAK", "a\r\nb");
    // The last column tells whether the value does no harm as it is, outside quotes and inside them.
    const VALUES: [(&str, &str, [bool; 2]); 5] = [
        ("WITH_AMPERSAND", "a&echo planted>marker", [false, true]),
        ("WITH_PIPE", "a|echo planted>marker", [false, true]),
        ("WITH_CARET", "a^b", [false, true]),
        ("WITH_QUOTES", r#"C:\x" & echo planted>marker & ""#, [true, false]),
        ("WITH_VARIABLE", "%ONLY_IN_TERMINAL%", [false, false]),
    ];
    if std::env::var_os(LINE_BREAK.0).is_none() {
        // The runner reads the environment of its own process, so only a new process gets these.
        let again = Command::new(std::env::current_exe().expect("test program"))
            .args([THIS_TEST, "--exact"])
            .envs(VALUES.map(|(name, value, _)| (name, value)))
            .env(LINE_BREAK.0, LINE_BREAK.1)
            .creation_flags(CREATE_NO_WINDOW)
            .output()
            .expect("start this test again");
        let report = String::from_utf8_lossy(&again.stdout);
        assert!(again.status.success() && report.contains("1 passed"), "{report}");
        return;
    }

    let tool = TerminalTool::new();
    let faults = check_rows(&VALUES, |&(name, value, harmless)| {
        let variable = format!("%{name}%");
        let arguments = [variable.clone(), format!("-l 1 -q \"{variable}\"")];
        let check = |(arguments, harmless): (String, bool)| {
            let typed = format!("{RECORD_AND_WAIT} {arguments}");
            let received = typed.replace(&variable, value);
            let unescaped = tool.run_unescaped(&received, 0);
            assert_eq!(unescaped == TerminalRun::only_the_tool(&received), harmless, "{arguments}");
            tool.terminal_faults(&typed, &received, 0)
        };
        arguments.into_iter().zip(harmless).flat_map(check).collect()
    });
    assert!(faults.is_empty(), "{faults:#?}");

    for arguments in ["%WITH_LINE_BREAK%", "-l 1 -q \"%WITH_LINE_BREAK%\""] {
        let refusal = tool.launch(arguments, false, false).expect_err(arguments);
        assert_eq!(refusal.code(), "launch_failed");
    }
}

#[test]
fn ordinary_arguments_leave_the_terminal_command_line_as_it_was() {
    let tool = TerminalTool::new();
    let exe = tool.exe.display();
    let cmd_exe = resolve_cmd_exe();
    let launch = tool.launch("", false, false).expect("launch");
    assert_eq!(launch.parameters, format!("/d /k \"\"{exe}\"\""));

    // The second column is the first one inside the quoted argument that `wt.exe` gets.
    for (arguments, inside_wt_argument) in [
        (r#""C:\Program Files\x" -o "a b""#, r#"\"C:\Program Files\x\" -o \"a b\""#),
        (r#"-d "C:\My Dir\\" a;b"#, r#"-d \"C:\My Dir\\\\\" a\;b"#),
        (r#""C:\Program Files (x86)\x" @a,b=c"#, r#"\"C:\Program Files (x86)\x\" @a,b=c"#),
        (r#"an "unbalanced quote"#, r#"an \"unbalanced quote"#),
    ] {
        let typed = format!("{RECORD_AND_WAIT} {arguments}");
        let launch = tool.launch(&typed, false, false).expect("launch");
        assert_eq!(launch.parameters, format!("/d /k \"\"{exe}\" {typed}\""));
        assert_eq!(
            tool.windows_terminal_parameters(&typed),
            format!(
                r#"new-tab --title "Sysinternals: PsList" "{}" /d /k "\"{exe}\" {RECORD_AND_WAIT} {inside_wt_argument}""#,
                cmd_exe.display()
            )
        );
        let run = tool.run_in_cmd(&launch.parameters, 0);
        assert_eq!(run, TerminalRun::only_the_tool(&typed));
    }
}

#[test]
fn a_terminal_refuses_arguments_with_a_line_break() {
    let tool = TerminalTool::new();
    for arguments in ["a\nb", "a\rb", "a\r\nb", "\"a\r\nb\"", "a^\n\nb&c"] {
        let typed = format!("{RECORD_AND_WAIT} {arguments}");
        let run = tool.run_unescaped(&typed, 0);
        assert_ne!(run, TerminalRun::only_the_tool(&typed), "{arguments:?} gets through");

        for prefer_windows_terminal in [false, true] {
            let refusal =
                tool.launch(arguments, false, prefer_windows_terminal).expect_err(arguments);
            assert_eq!(refusal.code(), "launch_failed");
            assert!(refusal.message().contains("line break"), "{}", refusal.message());
        }
    }

    let launch = |arguments| tool.launch(arguments, false, false).expect("launch").parameters;
    assert_eq!(launch("a\r\n"), launch("a"), "a line break at the end is cut off, not refused");
}
