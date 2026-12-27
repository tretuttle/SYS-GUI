mod common;

use std::cell::RefCell;
use std::hash::{BuildHasher, Hasher};
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::ptr;
use std::rc::Rc;
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::{Duration, Instant};

use windows_sys::Win32::Security::Cryptography::{
    BCRYPT_RSA_ALGORITHM, CERT_CHAIN_CONTEXT, CERT_CHAIN_ENGINE_CONFIG, CERT_CHAIN_PARA,
    CERT_CONTEXT, CERT_CREATE_SELFSIGN_NO_KEY_INFO, CERT_STORE_ADD_ALWAYS, CERT_STORE_PROV_MEMORY, CERT_TRUST_IS_UNTRUSTED_ROOT,
    CERT_X500_NAME_STR, CRYPT_INTEGER_BLOB, CertAddCertificateContextToStore, CertCloseStore,
    CertCreateCertificateChainEngine, CertCreateSelfSignCertificate, CertFreeCertificateChain,
    CertFreeCertificateChainEngine, CertFreeCertificateContext, CertGetCertificateChain,
    CertOpenStore, CertStrToNameW, MS_KEY_STORAGE_PROVIDER, NCryptCreatePersistedKey,
    NCryptFinalizeKey, NCryptFreeObject, NCryptOpenStorageProvider, X509_ASN_ENCODING,
};

use common::rights_of_the_users_other_programs;
use syshub_runner::discovery::find_appmodel_package_path;
use syshub_runner::trust::{
    AllowedStarts, Refusal, SUITE_FAMILY, SYSHUB, TOOLS, TrustRule, UserRights, has_microsoft_root,
    is_signed_by_microsoft, organization, resolve_links,
};
use syshub_runner::supervise::{CancelSignal, Supervisor, run_capture_with_root};
use syshub_runner::win32::{is_current_process_elevated, program_files_directory, to_wide};

const STORE_PACKAGE: &str =
    r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe";

fn unique_name(tag: &str) -> String {
    static NEXT: AtomicU32 = AtomicU32::new(0);
    let next = NEXT.fetch_add(1, Ordering::Relaxed);
    format!("syshub-trust-{tag}-{}-{next}", std::process::id())
}

struct Pc(PathBuf);

impl Pc {
    fn new(tag: &str) -> Self {
        let folder = std::env::temp_dir().join(unique_name(tag));
        fs::create_dir_all(&folder).expect("scratch folder");
        Self(resolve_links(&folder).expect("scratch folder"))
    }

    fn file(&self, relative: &str) -> PathBuf {
        let path = self.0.join(relative);
        fs::create_dir_all(path.parent().expect("folder")).expect("folder");
        fs::write(&path, b"MZ").expect("file");
        path
    }

    fn folder(&self, relative: &str) -> PathBuf {
        let path = self.0.join(relative);
        fs::create_dir_all(&path).expect("folder");
        path
    }

    fn rule(
        &self,
        user_can_change: impl Fn(&Path) -> io::Result<bool> + 'static,
        signed_by_microsoft: impl Fn(&Path) -> io::Result<bool> + 'static,
    ) -> TrustRule {
        TrustRule::new(
            Some(self.0.join("Program Files")),
            Some(self.0.join("Program Files (x86)")),
            Box::new(user_can_change),
            Box::new(signed_by_microsoft),
        )
    }

    fn sound_rule(&self) -> TrustRule {
        self.rule(|_| Ok(false), |_| Ok(true))
    }
}

impl Drop for Pc {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn outcome(answer: Result<PathBuf, Refusal>) -> (&'static str, PathBuf) {
    match answer {
        Ok(path) => ("allowed", path),
        Err(Refusal::NotProtected(path)) => ("not protected", path),
        Err(Refusal::OtherPackage(path)) => ("other package", path),
        Err(Refusal::Changeable(path)) => ("changeable", path),
        Err(Refusal::NotFromMicrosoft(path)) => ("not from Microsoft", path),
        Err(Refusal::Unexpected(path)) => ("unexpected", path),
        Err(Refusal::NoAnswer(path, _)) => ("no answer", path),
    }
}

fn never_asked(path: &Path) -> io::Result<bool> {
    panic!("the rule asked about the signature of {}", path.display())
}

#[test]
fn a_tool_counts_only_in_a_package_of_the_exact_family_or_in_an_accepted_folder() {
    let pc = Pc::new("places");
    let rows = [
        (format!(r"{STORE_PACKAGE}\Tools\pslist.exe"), "allowed"),
        (r"Program Files\WinGet\Packages\Microsoft.Sysinternals.Suite_Microsoft.Winget.Source_8wekyb3d8bbwe\pslist.exe".into(), "allowed"),
        (r"Program Files\WinGet\Packages\microsoft.sysinternals.suite_x\deeper\pslist.exe".into(), "allowed"),
        (r"Program Files\Sysinternals\pslist.exe".into(), "allowed"),
        (r"Program Files (x86)\Sysinternals\pslist.exe".into(), "allowed"),
        (r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__abcdefghjkmnp\Tools\pslist.exe".into(), "other package"),
        (r"Program Files\WindowsApps\Microsoft.SysinternalsSuiteX_2026.12.0.0_x64__8wekyb3d8bbwe\Tools\pslist.exe".into(), "other package"),
        (r"Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe\pslist.exe".into(), "other package"),
        (r"Program Files\WindowsApps\Microsoft.SysinternalsSuite_8wekyb3d8bbwe\pslist.exe".into(), "other package"),
        (r"Program Files\WinGet\Packages\Microsoft.Sysinternals.SuiteX\pslist.exe".into(), "not protected"),
        (r"Program Files\WinGet\Packages\pslist.exe".into(), "not protected"),
        (r"Program Files (x86)\WinGet\Packages\Microsoft.Sysinternals.Suite_x\pslist.exe".into(), "not protected"),
        (r"Program Files (x86)\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe\pslist.exe".into(), "not protected"),
        (r"Program Files\Sysinternals Evil\pslist.exe".into(), "not protected"),
        (r"Program Files\SysHub\pslist.exe".into(), "not protected"),
        (r"Program Files\pslist.exe".into(), "not protected"),
        (r"Program Files Evil\Sysinternals\pslist.exe".into(), "not protected"),
        (r"Sysinternals\pslist.exe".into(), "not protected"),
    ];
    for (relative, expected) in rows {
        let tool = pc.file(&relative);
        let (answer, _) = outcome(pc.sound_rule().check(&tool, TOOLS));
        assert_eq!(answer, expected, "{relative}");
    }
}

#[test]
fn a_package_needs_no_signature_and_its_other_files_do_not_matter() {
    let pc = Pc::new("package");
    let tool = pc.file(&format!(r"{STORE_PACKAGE}\Tools\pslist.exe"));
    pc.file(&format!(r"{STORE_PACKAGE}\Tools\version.dll"));
    pc.file(&format!(r"{STORE_PACKAGE}\Tools\run.cmd"));
    let rule = pc.rule(|_| Ok(false), never_asked);
    assert_eq!(outcome(rule.check(&tool, TOOLS)), ("allowed", tool));
}

#[test]
fn a_tool_is_refused_when_the_user_can_change_it_or_any_folder_up_to_program_files() {
    let pc = Pc::new("chain");
    let tool = pc.file(r"Program Files\WinGet\Packages\Microsoft.Sysinternals.Suite_x\pslist.exe");
    let program_files = pc.0.join("Program Files");
    for part in tool.ancestors().take_while(|part| part.starts_with(&program_files)) {
        let changeable = part.to_path_buf();
        let rule = pc.rule(move |path| Ok(path == changeable), |_| Ok(true));
        assert_eq!(outcome(rule.check(&tool, TOOLS)), ("changeable", part.to_path_buf()));
    }
    let drive = pc.0.clone();
    let rule = pc.rule(move |path| Ok(path == drive), |_| Ok(true));
    assert_eq!(outcome(rule.check(&tool, TOOLS)).0, "allowed");
}

/// Windows loads a DLL from the folder of the program first, and `cmd.exe` runs a program from the current
/// folder first, so a planted file beside the tool runs with its rights.
#[test]
fn every_program_file_beside_the_tool_must_be_as_sound_as_the_tool() {
    let pc = Pc::new("beside");
    let tool = pc.file(r"Program Files\Sysinternals\pslist.exe");
    for name in ["version.dll", "PsExec.EXE", "x.com", "x.sys", "x.scr", "x.cpl", "x.ocx", "x.drv", "x.efi"] {
        let planted = pc.file(&format!(r"Program Files\Sysinternals\{name}"));
        let changeable = planted.clone();
        let rule = pc.rule(move |path| Ok(path == changeable), |_| Ok(true));
        assert_eq!(outcome(rule.check(&tool, TOOLS)), ("changeable", planted.clone()), "{name}");

        let unsigned = planted.clone();
        let rule = pc.rule(|_| Ok(false), move |path| Ok(path != unsigned));
        assert_eq!(outcome(rule.check(&tool, TOOLS)), ("not from Microsoft", planted.clone()), "{name}");
        fs::remove_file(&planted).expect("remove");
    }

    let rule = pc.rule(|_| Ok(false), |_| Ok(false));
    assert_eq!(outcome(rule.check(&tool, TOOLS)), ("not from Microsoft", tool.clone()));

    for name in ["pslist.chm", "Eula.txt", "readme", "x.dll.bak"] {
        pc.file(&format!(r"Program Files\Sysinternals\{name}"));
    }
    let only_the_tool = tool.clone();
    let rule = pc.rule(|_| Ok(false), move |path| Ok(path == only_the_tool));
    assert_eq!(outcome(rule.check(&tool, TOOLS)), ("allowed", tool));
}

#[test]
fn a_folder_with_a_script_or_a_redirection_of_dlls_is_refused() {
    let pc = Pc::new("scripts");
    let tool = pc.file(r"Program Files\Sysinternals\pslist.exe");
    for name in ["x.bat", "X.CMD", "x.vbs", "x.vbe", "x.js", "x.jse", "x.wsf", "x.wsh", "x.msc", "pslist.exe.manifest", "pslist.exe.local"] {
        let planted = pc.file(&format!(r"Program Files\Sysinternals\{name}"));
        assert_eq!(outcome(pc.sound_rule().check(&tool, TOOLS)), ("unexpected", planted.clone()), "{name}");
        fs::remove_file(&planted).expect("remove");
    }
    // The loader also takes DLLs from a folder with that name.
    let redirection = pc.folder(r"Program Files\Sysinternals\pslist.exe.local");
    assert_eq!(outcome(pc.sound_rule().check(&tool, TOOLS)), ("unexpected", redirection));
}

#[test]
fn a_link_beside_the_tool_is_refused() {
    let pc = Pc::new("link");
    let tool = pc.file(r"Program Files\Sysinternals\pslist.exe");
    let target = pc.file(r"Elsewhere\version.dll");
    let link = pc.0.join(r"Program Files\Sysinternals\version.dll");
    match std::os::windows::fs::symlink_file(&target, &link) {
        Ok(()) => assert_eq!(outcome(pc.sound_rule().check(&tool, TOOLS)), ("unexpected", link)),
        // Only administrators and the developer mode of Windows may make links. The elevated run covers it.
        Err(error) if error.raw_os_error() == Some(1314) => eprintln!("not run: {error}"),
        Err(error) => panic!("{error}"),
    }
}

#[test]
fn a_question_that_windows_does_not_answer_refuses_the_start() {
    let pc = Pc::new("unknown");
    let tool = pc.file(r"Program Files\Sysinternals\pslist.exe");
    let helper = pc.file(r"Program Files\Sysinternals\helper.dll");
    let folder = tool.parent().expect("folder").to_path_buf();
    let rule = pc.rule(move |path| if path == folder { Err(io::Error::other("no idea")) } else { Ok(false) }, |_| Ok(true));
    assert_eq!(outcome(rule.check(&tool, TOOLS)), ("no answer", tool.parent().expect("folder").to_path_buf()));

    let unknown = helper.clone();
    let rule = pc.rule(|_| Ok(false), move |path| if path == unknown { Err(io::Error::other("no idea")) } else { Ok(true) });
    assert_eq!(outcome(rule.check(&tool, TOOLS)), ("no answer", helper));

    let missing = pc.0.join(r"Program Files\Sysinternals\missing.exe");
    assert_eq!(outcome(pc.sound_rule().check(&missing, TOOLS)), ("no answer", missing));
}

#[test]
fn a_rule_reads_each_folder_once() {
    let pc = Pc::new("once");
    let tools = ["pslist.exe", "du.exe", "handle.exe"].map(|name| pc.file(&format!(r"Program Files\Sysinternals\{name}")));
    let asked = Rc::new(RefCell::new(Vec::new()));
    let log = Rc::clone(&asked);
    let rule = pc.rule(|_| Ok(false), move |path| {
        log.borrow_mut().push(path.to_path_buf());
        Ok(true)
    });
    for tool in &tools {
        assert_eq!(outcome(rule.check(tool, TOOLS)).0, "allowed");
    }
    let mut asked = asked.borrow().clone();
    asked.sort();
    let mut expected = tools.to_vec();
    expected.sort();
    assert_eq!(asked, expected);
}

#[test]
fn an_allowed_hidden_start_is_checked_again_after_ten_seconds_and_a_refused_one_every_time() {
    let tool = Path::new(r"C:\link\pslist.exe");
    let checked = PathBuf::from(r"C:\Program Files\Sysinternals\pslist.exe");
    let first = Instant::now();
    let mut starts = AllowedStarts::default();
    let mut ask = |after: u64, exe: &Path, answer: Result<&Path, &str>| {
        let mut asked = false;
        let path = starts.path_to_start(exe, first + Duration::from_millis(after), || {
            asked = true;
            answer.map(Path::to_path_buf).map_err(str::to_string)
        });
        (path, asked)
    };
    let refused = || Err("refused".to_string());

    assert_eq!(ask(0, tool, Err("refused")), (refused(), true));
    assert_eq!(ask(0, tool, Ok(&checked)), (Ok(checked.clone()), true));
    assert_eq!(ask(9_999, tool, Err("refused")), (Ok(checked.clone()), false));
    assert_eq!(ask(9_999, Path::new(r"C:\link\handle.exe"), Err("refused")), (refused(), true));
    assert_eq!(ask(10_000, tool, Err("refused")), (refused(), true));
    assert_eq!(ask(10_000, tool, Err("refused")), (refused(), true));
}

#[test]
fn syshub_restarts_as_administrator_only_from_its_install_folder_without_a_signature() {
    let pc = Pc::new("syshub");
    let runner = pc.file(r"Program Files\SysHub\SysHub.exe");
    let window = pc.file(r"Program Files\SysHub\SysHub.UI.exe");
    pc.file(r"Program Files\SysHub\Microsoft.WindowsAppRuntime.Bootstrap.dll");
    pc.file(r"Program Files\SysHub\SysHub.UI.pri");
    assert_eq!(outcome(pc.rule(|_| Ok(false), never_asked).check(&runner, SYSHUB)), ("allowed", runner.clone()));

    let changeable = window.clone();
    let rule = pc.rule(move |path| Ok(path == changeable), never_asked);
    assert_eq!(outcome(rule.check(&runner, SYSHUB)), ("changeable", window));

    let manifest = pc.file(r"Program Files\SysHub\SysHub.exe.manifest");
    assert_eq!(outcome(pc.rule(|_| Ok(false), never_asked).check(&runner, SYSHUB)), ("unexpected", manifest));

    for relative in [r"Program Files\SysHub Evil\SysHub.exe", r"Program Files (x86)\SysHub\SysHub.exe", r"Program Files\Sysinternals\SysHub.exe", r"Users\me\SysHub\SysHub.exe"] {
        let elsewhere = pc.file(relative);
        assert_eq!(outcome(pc.sound_rule().check(&elsewhere, SYSHUB)).0, "not protected", "{relative}");
    }
}

fn refusal_text(rule: &TrustRule, tool: &Path, uses_custom_folder: bool) -> String {
    let refusal = rule.check(tool, TOOLS).expect_err("refusal");
    rule.explain_for_tool(&refusal, "PsList", tool, uses_custom_folder)
}

#[test]
fn a_refusal_says_why_and_what_helps() {
    let pc = Pc::new("advice");
    let custom = pc.file(r"Tools\pslist.exe");
    let folder = custom.parent().expect("folder").display().to_string();
    let rule = pc.sound_rule();

    assert_eq!(
        refusal_text(&rule, &custom, false),
        format!(r"SysHub can't run PsList as administrator, because {folder} isn't a protected folder. Install the Sysinternals Suite from the Microsoft Store, or download it again and extract it into Program Files\Sysinternals, then select Rescan in Settings.")
    );
    assert_eq!(
        refusal_text(&rule, &custom, true),
        format!("SysHub can't run PsList as administrator, because {folder} isn't a protected folder. Clear the custom tools folder in Settings, because SysHub looks nowhere else while it is set, and install the Sysinternals Suite from the Microsoft Store.")
    );

    let tool = pc.file(r"Program Files\Sysinternals\pslist.exe");
    let planted = pc.file(r"Program Files\Sysinternals\version.dll");
    let unsigned = planted.clone();
    let rule = pc.rule(|_| Ok(false), move |path| Ok(path != unsigned));
    assert_eq!(
        refusal_text(&rule, &tool, false),
        format!(r"SysHub can't run PsList as administrator, because Microsoft didn't sign {}, which is in the same folder. Install the Sysinternals Suite from the Microsoft Store, or download it again and extract it into a new Program Files\Sysinternals folder, then select Rescan in Settings.", planted.display())
    );
    fs::remove_file(&planted).expect("remove");

    let script = pc.file(r"Program Files\Sysinternals\setup.cmd");
    assert!(refusal_text(&pc.sound_rule(), &tool, false).contains(&format!("because {} is in the same folder and could run other programs without a signature. ", script.display())));
    fs::remove_file(&script).expect("remove");

    let program_files = pc.0.join("Program Files");
    let shared = program_files.clone();
    let rule = pc.rule(move |path| Ok(path == shared), |_| Ok(true));
    assert_eq!(
        refusal_text(&rule, &tool, false),
        format!("SysHub can't run PsList as administrator, because programs without administrator rights can change {} and may have replaced the tool. Ask an administrator to restore the permissions of {}, then select Rescan in Settings.", program_files.display(), program_files.display())
    );
}

#[test]
fn a_refusal_does_not_suggest_a_folder_that_a_winget_install_hides() {
    let pc = Pc::new("winget-first");
    let tool = pc.file(r"Program Files\Sysinternals\pslist.exe");
    let folder = tool.parent().expect("folder").to_path_buf();
    let rule = pc.rule(move |path| Ok(path == folder), |_| Ok(true));
    assert!(refusal_text(&rule, &tool, false).contains(", or download it again and extract it into"));

    pc.file(r"Program Files\WinGet\Packages\Microsoft.Sysinternals.Suite_x\pslist.exe");
    let text = refusal_text(&rule, &tool, false);
    assert!(text.ends_with("Install the Sysinternals Suite from the Microsoft Store, then select Rescan in Settings."), "{text}");
}

#[test]
fn a_restart_refusal_says_how_to_start_syshub_as_administrator() {
    let pc = Pc::new("restart-text");
    let runner = pc.file(r"Users\me\SysHub\SysHub.exe");
    let rule = pc.sound_rule();
    let refusal = rule.check(&runner, SYSHUB).expect_err("refusal");
    assert_eq!(
        rule.explain_for_restart(&refusal, &runner),
        format!("SysHub can't restart itself as administrator, because {} isn't a protected folder. Install SysHub with its installer, or close SysHub and start it with Run as administrator.", runner.parent().expect("folder").display())
    );
}

fn fake_tool_exe_path() -> PathBuf {
    let runner = PathBuf::from(env!("CARGO_BIN_EXE_SysHub"));
    let path = runner.with_file_name("examples").join("fake_tool.exe");
    assert!(path.is_file(), "{} is missing; run `cargo build --example fake_tool` first", path.display());
    path
}

fn file_signed_by_microsoft() -> PathBuf {
    let candidates = [
        program_files_directory().map(|folder| folder.join(r"PowerShell\7\pwsh.exe")),
        std::env::var_os("ProgramFiles(x86)").map(|folder| PathBuf::from(folder).join(r"Microsoft\Edge\Application\msedge.exe")),
        find_appmodel_package_path(SUITE_FAMILY, program_files_directory().as_deref(), false)
            .map(|(_, package)| package.join(r"Tools\pslist.exe")),
    ];
    candidates.into_iter().flatten().find(|path| path.is_file()).expect("a program that Microsoft signed")
}

#[test]
fn a_signature_of_microsoft_counts_and_any_change_to_the_file_ends_it() {
    let pc = Pc::new("signature");
    let genuine = pc.0.join("genuine.exe");
    fs::copy(file_signed_by_microsoft(), &genuine).expect("copy");
    assert!(is_signed_by_microsoft(&genuine).expect("answer"), "{}", file_signed_by_microsoft().display());

    let mut bytes = fs::read(&genuine).expect("read");
    let middle = bytes.len() / 2;
    bytes[middle] ^= 1;
    fs::write(&genuine, &bytes).expect("write");
    assert!(!is_signed_by_microsoft(&genuine).expect("answer"));

    let changed = pc.0.join("changed.exe");
    fs::write(&changed, &bytes).expect("write");
    assert!(!is_signed_by_microsoft(&changed).expect("answer"));

    let unsigned = pc.0.join("unsigned.exe");
    fs::copy(fake_tool_exe_path(), &unsigned).expect("copy");
    assert!(!is_signed_by_microsoft(&unsigned).expect("answer"));
    assert!(is_signed_by_microsoft(&pc.0.join("missing.exe")).is_err());
}

fn self_made_microsoft_root() -> *const CERT_CONTEXT {
    unsafe {
        let mut provider = 0;
        assert_eq!(NCryptOpenStorageProvider(&mut provider, MS_KEY_STORAGE_PROVIDER, 0), 0);
        let mut key = 0;
        // Without a name the key is not stored.
        assert_eq!(NCryptCreatePersistedKey(provider, &mut key, BCRYPT_RSA_ALGORITHM, ptr::null(), 0, 0), 0);
        assert_eq!(NCryptFinalizeKey(key, 0), 0);
        let subject = to_wide("CN=Microsoft Root Certificate Authority 2011, O=Microsoft Corporation, L=Redmond, S=Washington, C=US");
        let mut size = 0;
        assert_ne!(CertStrToNameW(X509_ASN_ENCODING, subject.as_ptr(), CERT_X500_NAME_STR, ptr::null(), ptr::null_mut(), &mut size, ptr::null_mut()), 0);
        let mut name = vec![0u8; size as usize];
        assert_ne!(CertStrToNameW(X509_ASN_ENCODING, subject.as_ptr(), CERT_X500_NAME_STR, ptr::null(), name.as_mut_ptr(), &mut size, ptr::null_mut()), 0);
        let blob = CRYPT_INTEGER_BLOB { cbData: size, pbData: name.as_mut_ptr() };
        // Without this flag, Windows looks for the key in every key store, and asks the user for a smart card.
        let flags = CERT_CREATE_SELFSIGN_NO_KEY_INFO;
        let certificate = CertCreateSelfSignCertificate(key, &blob, flags, ptr::null(), ptr::null(), ptr::null(), ptr::null(), ptr::null());
        assert!(!certificate.is_null(), "{}", io::Error::last_os_error());
        NCryptFreeObject(key);
        NCryptFreeObject(provider);
        certificate
    }
}

/// Somebody may get Windows to trust a root that claims to be Microsoft's, here in a chain engine of this test
/// alone. The rule still asks whether the key is one of Microsoft's.
#[test]
fn a_root_that_only_names_microsoft_does_not_count() {
    unsafe {
        let certificate = self_made_microsoft_root();
        assert_eq!(organization(certificate).as_deref(), Some("Microsoft Corporation"));

        let store = CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, ptr::null());
        assert!(!store.is_null());
        assert_ne!(CertAddCertificateContextToStore(store, certificate, CERT_STORE_ADD_ALWAYS, ptr::null_mut()), 0);
        let config = CERT_CHAIN_ENGINE_CONFIG {
            cbSize: size_of::<CERT_CHAIN_ENGINE_CONFIG>() as u32,
            hExclusiveRoot: store,
            ..Default::default()
        };
        let mut engine = ptr::null_mut();
        assert_ne!(CertCreateCertificateChainEngine(&config, &mut engine), 0, "{}", io::Error::last_os_error());
        let para = CERT_CHAIN_PARA { cbSize: size_of::<CERT_CHAIN_PARA>() as u32, ..Default::default() };
        let mut chain: *mut CERT_CHAIN_CONTEXT = ptr::null_mut();
        assert_ne!(CertGetCertificateChain(engine, certificate, ptr::null(), store, &para, 0, ptr::null(), &mut chain), 0);

        let trusted = (*chain).TrustStatus.dwErrorStatus & CERT_TRUST_IS_UNTRUSTED_ROOT == 0;
        assert!(trusted, "the engine of this test trusts the root: {:#x}", (*chain).TrustStatus.dwErrorStatus);
        assert!(!has_microsoft_root(chain));

        CertFreeCertificateChain(chain);
        CertFreeCertificateChainEngine(engine);
        CertFreeCertificateContext(certificate);
        CertCloseStore(store, 0);
    }
}

#[test]
#[ignore = "needs files that Scripts outside the repository prepare"]
fn prepared_files_get_the_expected_answer() {
    let list = std::env::var("SYSHUB_TRUST_PROOF_FILES").expect("SYSHUB_TRUST_PROOF_FILES");
    for line in list.split(';').filter(|line| !line.is_empty()) {
        let (expected, path) = line.split_once(':').expect("expected:path");
        let answer = is_signed_by_microsoft(Path::new(path)).expect("answer");
        assert_eq!(answer.to_string(), expected, "{path}");
        println!("{expected} {path}");
    }
}

#[test]
#[ignore = "needs the Sysinternals Suite from the Microsoft Store"]
fn the_store_suite_passes_and_its_tools_carry_microsoft_signatures() {
    let (_, package) = find_appmodel_package_path(SUITE_FAMILY, program_files_directory().as_deref(), false)
        .expect("the Store edition");
    let tools = package.join("Tools");
    let programs: Vec<PathBuf> = fs::read_dir(&tools)
        .expect("Tools")
        .map(|entry| entry.expect("entry").path())
        .filter(|path| path.extension().is_some_and(|extension| extension.eq_ignore_ascii_case("exe")))
        .collect();

    let started = Instant::now();
    let rule = TrustRule::of_this_pc();
    for program in &programs {
        assert_eq!(outcome(rule.check(program, TOOLS)).0, "allowed", "{}", program.display());
    }
    println!("rule for {} tools in the Store edition: {:?}", programs.len(), started.elapsed());

    let pc = Pc::new("store-copy");
    let copy = pc.folder(r"Program Files\Sysinternals");
    for program in &programs {
        fs::copy(program, copy.join(program.file_name().expect("name"))).expect("copy");
    }
    let copied: Vec<PathBuf> = programs.iter().map(|program| copy.join(program.file_name().expect("name"))).collect();
    let rule = || pc.rule(|_| Ok(false), is_signed_by_microsoft);
    for (round, name) in [(0, "cold"), (1, "warm")] {
        let started = Instant::now();
        let rule = rule();
        for program in &copied {
            assert_eq!(outcome(rule.check(program, TOOLS)).0, "allowed", "round {round}: {}", program.display());
        }
        println!("rule with signatures for {} tools, {name}: {:?}", copied.len(), started.elapsed());
    }
    let unsigned: Vec<&PathBuf> = copied.iter().filter(|program| !is_signed_by_microsoft(program).expect("answer")).collect();
    assert!(unsigned.is_empty(), "{unsigned:?}");
}

#[test]
#[ignore = "needs SysHub installed with its installer"]
fn the_installed_syshub_may_restart_as_administrator() {
    let program_files = program_files_directory().expect("Program Files");
    let folder = program_files.join("SysHub");
    if !folder.is_dir() {
        println!("not run: SysHub is not installed in {}", folder.display());
        return;
    }
    for program in ["SysHub.exe", "SysHub.UI.exe"] {
        let started = Instant::now();
        let outcome = TrustRule::of_this_pc().check(&folder.join(program), SYSHUB);
        println!("{program}: {outcome:?} in {} ms", started.elapsed().as_millis());
        assert!(outcome.is_ok(), "{program}: {outcome:?}");
    }
}

#[test]
#[ignore = "needs administrator rights"]
fn an_elevated_runner_starts_no_hidden_program_from_outside_the_tools_folders() {
    assert!(is_current_process_elevated(), "run this test as administrator");
    assert!(std::env::var_os("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR").is_none(), "the switch turns the check off");
    let pc = Pc::new("hidden");
    let tool = pc.0.join("pslist.exe");
    fs::copy(fake_tool_exe_path(), &tool).expect("copy");
    let supervisor = Supervisor::new().expect("supervisor");
    let cancel = CancelSignal::new().expect("cancel");
    let started = run_capture_with_root(&supervisor.cli_root(), &tool, "", None, Some(Duration::from_secs(10)), &cancel);
    let refusal = started.expect_err("a program outside the tools folders");
    assert!(refusal.starts_with("SysHub can't run pslist.exe as administrator"), "{refusal}");
}

struct TestFolder(PathBuf);

impl TestFolder {
    fn in_program_files() -> Self {
        assert!(is_current_process_elevated(), "run this test as administrator");
        let program_files = program_files_directory().expect("Program Files");
        let random = std::collections::hash_map::RandomState::new().build_hasher().finish();
        Self(program_files.join(format!("SysHubTrustTest-{random:016x}")))
    }
}

impl Drop for TestFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

#[test]
#[ignore = "needs administrator rights, and makes and deletes a folder in Program Files"]
fn a_hidden_start_from_a_full_tools_folder_costs_little() {
    let root = TestFolder::in_program_files();
    let tools = root.0.join("Sysinternals");
    fs::create_dir_all(&tools).expect("folder below Program Files");
    let signed = file_signed_by_microsoft();
    for n in 0..160 {
        fs::copy(&signed, tools.join(format!("tool{n}.exe"))).expect("copy");
    }
    let tool = tools.join("tool0.exe");
    let rights = Rc::new(rights_of_the_users_other_programs());
    let check = || {
        let user = Rc::clone(&rights);
        let rule = TrustRule::new(Some(root.0.clone()), None, Box::new(move |path| user.can_change(path)), Box::new(is_signed_by_microsoft));
        let started = Instant::now();
        let answer = rule.check(&tool, TOOLS);
        (answer, started.elapsed())
    };
    let (answer, cold) = check();
    assert_eq!(outcome(answer).0, "allowed");
    let mut warm: Vec<_> = (0..20).map(|_| check().1).collect();
    warm.sort();
    println!("a start from 160 program files: cold {cold:?}, warm median {:?}, warm slowest {:?}", warm[10], warm[19]);
}

#[test]
#[ignore = "needs administrator rights, and makes and deletes a folder in Program Files"]
fn an_elevated_runner_asks_with_the_rights_of_the_users_other_programs() {
    let folder = TestFolder::in_program_files();
    let root = folder.0.clone();
    let tools = root.join("Sysinternals");
    fs::create_dir_all(&tools).expect("folder below Program Files");
    let tool = tools.join("pslist.exe");
    fs::copy(file_signed_by_microsoft(), &tool).expect("copy");

    let rights = Rc::new(rights_of_the_users_other_programs());
    let rule = || {
        let user = Rc::clone(&rights);
        TrustRule::new(Some(root.clone()), None, Box::new(move |path| user.can_change(path)), Box::new(is_signed_by_microsoft))
    };
    assert_eq!(outcome(rule().check(&tool, TOOLS)).0, "allowed");
    assert!(UserRights::Runner.can_change(&tool).expect("answer"));

    let planted = tools.join("version.dll");
    fs::copy(fake_tool_exe_path(), &planted).expect("copy");
    assert_eq!(outcome(rule().check(&tool, TOOLS)), ("not from Microsoft", resolve_links(&planted).expect("path")));
    fs::remove_file(&planted).expect("remove");

    let link = tools.join("helper.dll");
    std::os::windows::fs::symlink_file(&tool, &link).expect("an administrator may make links");
    assert_eq!(outcome(rule().check(&tool, TOOLS)), ("unexpected", resolve_links(&tools).expect("path").join("helper.dll")));
    fs::remove_file(&link).expect("remove");

    let granted = std::process::Command::new("icacls").arg(&tools).args(["/grant", "*S-1-5-32-545:(OI)(CI)M", "/Q"]).status().expect("icacls");
    assert!(granted.success());
    let (answer, path) = outcome(rule().check(&tool, TOOLS));
    assert_eq!(answer, "changeable");
    assert!(path.starts_with(resolve_links(&tools).expect("path")), "{}", path.display());
}
