//! The one rule for every program that SysHub starts with administrator rights: no file that a program
//! without those rights could have written may run.

use std::cell::RefCell;
use std::collections::HashMap;
use std::ffi::{OsStr, c_void};
use std::fs;
use std::io;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::OpenOptionsExt;
use std::os::windows::io::AsRawHandle;
use std::path::{Component, Path, PathBuf};
use std::ptr;
use std::sync::{Mutex, OnceLock, PoisonError};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use windows_sys::Win32::Foundation::{
    ERROR_NO_SUCH_LOGON_SESSION, GetLastError, HANDLE, NTSTATUS, RtlNtStatusToDosError,
    STATUS_ACCESS_DENIED, STATUS_SHARING_VIOLATION, UNICODE_STRING,
};
use windows_sys::Win32::Security::Cryptography::{
    CERT_CHAIN_CONTEXT, CERT_CHAIN_POLICY_MICROSOFT_ROOT, CERT_CHAIN_POLICY_PARA,
    CERT_CHAIN_POLICY_STATUS, CERT_CONTEXT, CERT_NAME_ATTR_TYPE, CertGetNameStringW,
    CertVerifyCertificateChainPolicy, MICROSOFT_ROOT_CERT_CHAIN_POLICY_CHECK_APPLICATION_ROOT_FLAG,
    szOID_ORGANIZATION_NAME,
};
use windows_sys::Win32::Security::WinTrust::{
    WINTRUST_ACTION_GENERIC_VERIFY_V2, WINTRUST_DATA, WINTRUST_FILE_INFO, WTD_CACHE_ONLY_URL_RETRIEVAL,
    WTD_CHOICE_FILE, WTD_REVOKE_NONE, WTD_STATEACTION_CLOSE, WTD_STATEACTION_VERIFY, WTD_UI_NONE,
    WTHelperGetProvSignerFromChain, WTHelperProvDataFromStateData, WinVerifyTrust,
};
use windows_sys::Win32::Security::{
    CreateRestrictedToken, DISABLE_MAX_PRIVILEGE, DuplicateTokenEx, GetTokenInformation,
    SID_AND_ATTRIBUTES, SecurityImpersonation, SetTokenInformation, TOKEN_ADJUST_DEFAULT,
    TOKEN_ASSIGN_PRIMARY, TOKEN_DUPLICATE, TOKEN_GROUPS, TOKEN_IMPERSONATE, TOKEN_INFORMATION_CLASS,
    TOKEN_QUERY, TokenGroups, TokenImpersonation, TokenIntegrityLevel, TokenLinkedToken,
};
use windows_sys::Win32::Storage::FileSystem::{
    BY_HANDLE_FILE_INFORMATION, DELETE, FILE_APPEND_DATA, FILE_DELETE_CHILD, FILE_SHARE_DELETE,
    FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_WRITE_ATTRIBUTES, FILE_WRITE_DATA,
    GetFileInformationByHandle, WRITE_DAC, WRITE_OWNER,
};
use windows_sys::Win32::System::IO::IO_STATUS_BLOCK;
use windows_sys::Win32::System::SystemServices::SE_GROUP_USE_FOR_DENY_ONLY;
use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken, SetThreadToken};

use crate::discovery::find_winget_portable_in_root;
use crate::win32::{
    OwnedHandle, is_current_process_elevated, is_path_inside_or_equal, is_path_strictly_inside,
    program_files_directory, program_files_x86_directory, to_wide,
};

pub const SUITE_FAMILY: &str = "Microsoft.SysinternalsSuite_8wekyb3d8bbwe";
pub const APP_INSTALLER_FAMILY: &str = "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe";
pub const WINDOWS_TERMINAL_FAMILIES: [&str; 2] = [
    "Microsoft.WindowsTerminal_8wekyb3d8bbwe",
    "Microsoft.WindowsTerminalPreview_8wekyb3d8bbwe",
];
/// The start of the folder that WinGet makes for the suite, which ends with the source.
pub const WINGET_SUITE_FOLDER: &str = "Microsoft.Sysinternals.Suite_";

/// A folder that a program may start as administrator from.
#[derive(Debug, Clone, Copy)]
pub enum Place {
    /// A package of this family in `Program Files\WindowsApps`. Windows protects these folders and
    /// checks the signature of the package when it installs it.
    Package(&'static str),
    /// A folder below Program Files, or below Program Files (x86) when `x86` is set. A part that ends
    /// with `_` matches every name that starts with it.
    Folder { x86: bool, below: &'static [&'static str], signed: bool },
}

const WINGET_SUITE: Place =
    Place::Folder { x86: false, below: &["WinGet", "Packages", WINGET_SUITE_FOLDER], signed: true };
const SYSINTERNALS: Place = Place::Folder { x86: false, below: &["Sysinternals"], signed: true };
const SYSINTERNALS_X86: Place = Place::Folder { x86: true, below: &["Sysinternals"], signed: true };

/// Where the Sysinternals tools may run as administrator from.
pub const TOOLS: &[Place] =
    &[Place::Package(SUITE_FAMILY), WINGET_SUITE, SYSINTERNALS, SYSINTERNALS_X86];
const STARTED_HIDDEN: &[Place] = &[
    Place::Package(SUITE_FAMILY),
    Place::Package(APP_INSTALLER_FAMILY),
    WINGET_SUITE,
    SYSINTERNALS,
    SYSINTERNALS_X86,
];
/// Where the installer puts SysHub. SysHub carries no signature, so only its folder protects it.
pub const SYSHUB: &[Place] = &[Place::Folder { x86: false, below: &["SysHub"], signed: false }];

#[derive(Debug, Clone, Copy, PartialEq)]
enum Neighbor {
    /// Windows maps it into a process when a program names it without a folder: `CreateProcess`
    /// and `cmd.exe` look in the current folder, and the loader looks for a DLL in the folder of the
    /// program first. So it must be as trustworthy as the program.
    Code,
    /// Makes a start run something that no signature covers. `cmd.exe` runs the scripts by name, as
    /// the default `PATHEXT` lists them, and the other two tell the loader to take DLLs from
    /// elsewhere.
    Refused,
}

const NEIGHBORS: [(&str, Neighbor); 20] = [
    ("exe", Neighbor::Code),
    ("dll", Neighbor::Code),
    ("com", Neighbor::Code),
    ("sys", Neighbor::Code),
    ("scr", Neighbor::Code),
    ("cpl", Neighbor::Code),
    ("ocx", Neighbor::Code),
    ("drv", Neighbor::Code),
    ("efi", Neighbor::Code),
    ("bat", Neighbor::Refused),
    ("cmd", Neighbor::Refused),
    ("vbs", Neighbor::Refused),
    ("vbe", Neighbor::Refused),
    ("js", Neighbor::Refused),
    ("jse", Neighbor::Refused),
    ("wsf", Neighbor::Refused),
    ("wsh", Neighbor::Refused),
    ("msc", Neighbor::Refused),
    ("local", Neighbor::Refused),
    ("manifest", Neighbor::Refused),
];

fn neighbor(name: &OsStr) -> Option<Neighbor> {
    let extension = Path::new(name).extension()?.to_str()?;
    NEIGHBORS.iter().find(|(known, _)| known.eq_ignore_ascii_case(extension)).map(|(_, kind)| *kind)
}

/// What the runner tells the window about a start as administrator.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "camelCase")]
pub enum Elevation {
    /// The check has not ended yet.
    #[default]
    Unchecked,
    /// `path` is the file to start, without links, where the window starts it itself.
    Allowed {
        #[serde(default, skip_serializing_if = "Option::is_none")]
        path: Option<String>,
    },
    Refused { reason: String },
}

/// Tells whether a program without administrator rights could change a file or folder, or put
/// another one in its place.
pub type UserCanChange = dyn Fn(&Path) -> io::Result<bool>;
/// Tells whether Microsoft signed a file.
pub type SignedByMicrosoft = dyn Fn(&Path) -> io::Result<bool>;

/// Why a program may not start as administrator.
#[derive(Debug, Clone)]
pub enum Refusal {
    /// Holds the file that the path of the program leads to.
    NotProtected(PathBuf),
    OtherPackage(PathBuf),
    Changeable(PathBuf),
    NotFromMicrosoft(PathBuf),
    /// Holds a file beside the program that could run, or change what runs, without a signature.
    Unexpected(PathBuf),
    NoAnswer(PathBuf, String),
}

struct Location<'a> {
    root: &'a Path,
    install: PathBuf,
    signed: bool,
    package: bool,
}

pub struct TrustRule {
    /// The rule takes these two folders as they are named and does not look where the names lead. A
    /// program can make `C:` lead to a folder of its own for all programs of its user, and put a
    /// Program Files in there.
    pub program_files: Option<PathBuf>,
    pub program_files_x86: Option<PathBuf>,
    pub user_can_change: Box<UserCanChange>,
    pub signed_by_microsoft: Box<SignedByMicrosoft>,
    folders: RefCell<HashMap<PathBuf, Result<(), Refusal>>>,
}

impl TrustRule {
    pub fn new(
        program_files: Option<PathBuf>,
        program_files_x86: Option<PathBuf>,
        user_can_change: Box<UserCanChange>,
        signed_by_microsoft: Box<SignedByMicrosoft>,
    ) -> Self {
        Self {
            program_files,
            program_files_x86,
            user_can_change,
            signed_by_microsoft,
            folders: RefCell::default(),
        }
    }

    pub fn of_this_pc() -> Self {
        Self::new(
            program_files_directory(),
            program_files_x86_directory(),
            Box::new(user_can_change),
            Box::new(is_signed_by_microsoft),
        )
    }

    /// Returns the file that `exe` leads to, with no link left in its path, if it lies in one of
    /// `places`, a program without administrator rights can neither change it nor put another file in
    /// its place, and, outside `WindowsApps`, every file beside it that Windows may run by name is
    /// the same. A start must use the returned path. The consent prompt can stay open for minutes,
    /// and in that time a user can point a junction in `exe` at another program.
    pub fn check(&self, exe: &Path, places: &[Place]) -> Result<PathBuf, Refusal> {
        let resolved = resolve_links(exe)
            .map_err(|error| Refusal::NoAnswer(exe.to_path_buf(), error.to_string()))?;
        let location = self.locate(&resolved, places)?;
        let up_to_root: Vec<&Path> = resolved
            .ancestors()
            .take_while(|path| is_path_inside_or_equal(path, location.root))
            .collect();
        for path in up_to_root {
            self.refuse_changeable(path)?;
        }
        if !location.package {
            let folder = resolved.parent().unwrap_or(&resolved).to_path_buf();
            let known = self.folders.borrow().get(&folder).cloned();
            let answer = known.unwrap_or_else(|| {
                let answer = self.check_folder(&folder, location.signed);
                self.folders.borrow_mut().insert(folder, answer.clone());
                answer
            });
            answer?;
        }
        Ok(resolved)
    }

    fn locate<'a>(&'a self, resolved: &Path, places: &[Place]) -> Result<Location<'a>, Refusal> {
        let mut other_package = None;
        for place in places {
            let (x86, signed) = match place {
                Place::Package(_) => (false, false),
                Place::Folder { x86, signed, .. } => (*x86, *signed),
            };
            let root = if x86 { &self.program_files_x86 } else { &self.program_files };
            let Some(root) = root.as_deref().filter(|root| is_path_strictly_inside(resolved, root))
            else {
                continue;
            };
            let below: Vec<&OsStr> = resolved
                .components()
                .skip(root.components().count())
                .filter_map(|part| match part {
                    Component::Normal(part) => Some(part),
                    _ => None,
                })
                .collect();
            match place {
                Place::Package(family) => {
                    let [apps, package, _, ..] = below[..] else { continue };
                    if !apps.eq_ignore_ascii_case("WindowsApps") {
                        continue;
                    }
                    let install = root.join(apps).join(package);
                    if !is_package_of(&install, &[family]) {
                        other_package = Some(install);
                        continue;
                    }
                    return Ok(Location { root, install, signed, package: true });
                }
                Place::Folder { below: expected, .. } => {
                    let matches = below.len() > expected.len()
                        && expected.iter().zip(&below).all(|(expected, part)| {
                            let part = part.to_string_lossy();
                            match expected.strip_suffix('_') {
                                Some(_) => part
                                    .get(..expected.len())
                                    .is_some_and(|start| start.eq_ignore_ascii_case(expected)),
                                None => part.eq_ignore_ascii_case(expected),
                            }
                        });
                    if matches {
                        let install = below[..expected.len()].iter().fold(root.to_path_buf(), |path, part| path.join(part));
                        return Ok(Location { root, install, signed, package: false });
                    }
                }
            }
        }
        Err(match other_package {
            Some(package) => Refusal::OtherPackage(package),
            None => Refusal::NotProtected(resolved.to_path_buf()),
        })
    }

    fn refuse_changeable(&self, path: &Path) -> Result<(), Refusal> {
        match (self.user_can_change)(path) {
            Ok(false) => Ok(()),
            Ok(true) => Err(Refusal::Changeable(path.to_path_buf())),
            Err(error) => Err(Refusal::NoAnswer(path.to_path_buf(), error.to_string())),
        }
    }

    fn check_folder(&self, folder: &Path, signed: bool) -> Result<(), Refusal> {
        let no_answer = |error: io::Error| Refusal::NoAnswer(folder.to_path_buf(), error.to_string());
        for entry in fs::read_dir(folder).map_err(no_answer)? {
            let entry = entry.map_err(no_answer)?;
            let path = entry.path();
            match neighbor(&entry.file_name()) {
                None => {}
                Some(Neighbor::Refused) => return Err(Refusal::Unexpected(path)),
                Some(Neighbor::Code) => {
                    // Anyone who may write to its target can change what a link runs.
                    if entry.file_type().map_err(no_answer)?.is_symlink() {
                        return Err(Refusal::Unexpected(path));
                    }
                    self.refuse_changeable(&path)?;
                    if !signed {
                        continue;
                    }
                    match (self.signed_by_microsoft)(&path) {
                        Ok(true) => {}
                        Ok(false) => return Err(Refusal::NotFromMicrosoft(path)),
                        Err(error) => return Err(Refusal::NoAnswer(path, error.to_string())),
                    }
                }
            }
        }
        Ok(())
    }

    /// Says why `named`, as the catalog names it, may not start as administrator, and what helps.
    pub fn explain_for_tool(&self, refusal: &Refusal, display_name: &str, named: &Path, uses_custom_folder: bool) -> String {
        let reason = self.reason(refusal, named, "the tool");
        let advice = if let Some(shared) = self.shared_folder(refusal, named) {
            format!(
                "Ask an administrator to restore the permissions of {}, then select Rescan in Settings.",
                shared.display()
            )
        } else if uses_custom_folder {
            "Clear the custom tools folder in Settings, because SysHub looks nowhere else while it is set, and install the Sysinternals Suite from the Microsoft Store.".to_string()
        } else {
            // Another program may have replaced the tools, so the advice must never be to keep them.
            let extract_into = match refusal {
                Refusal::NotProtected(resolved) if !leads_elsewhere(named, resolved) => {
                    r"Program Files\Sysinternals"
                }
                Refusal::NotProtected(_) => r"a Program Files\Sysinternals folder that isn't a link",
                _ => r"a new Program Files\Sysinternals folder",
            };
            let winget_is_found_first = self.program_files.as_ref().is_some_and(|program_files| {
                find_winget_portable_in_root(&program_files.join("WinGet").join("Packages")).is_some()
            });
            let or_extract = if winget_is_found_first {
                String::new()
            } else {
                format!(", or download it again and extract it into {extract_into}")
            };
            format!(
                "Install the Sysinternals Suite from the Microsoft Store{or_extract}, then select Rescan in Settings."
            )
        };
        format!("SysHub can't run {display_name} as administrator, because {reason}. {advice}")
    }

    pub fn explain_for_restart(&self, refusal: &Refusal, named: &Path) -> String {
        let reason = self.reason(refusal, named, "SysHub");
        format!(
            "SysHub can't restart itself as administrator, because {reason}. Install SysHub with its installer, or close SysHub and start it with Run as administrator."
        )
    }

    fn reason(&self, refusal: &Refusal, named: &Path, what: &str) -> String {
        match refusal {
            Refusal::NotProtected(resolved) => {
                let folder = resolved.parent().unwrap_or(resolved).display();
                if leads_elsewhere(named, resolved) {
                    format!("{} leads to {folder}, which isn't a protected folder", named.display())
                } else {
                    format!("{folder} isn't a protected folder")
                }
            }
            Refusal::OtherPackage(package) => {
                format!("{} isn't a package that SysHub trusts", package.display())
            }
            Refusal::Changeable(path) => format!(
                "programs without administrator rights can change {} and may have replaced {what}",
                path.display()
            ),
            Refusal::NotFromMicrosoft(file) => {
                format!("Microsoft didn't sign {}, which is in the same folder", file.display())
            }
            Refusal::Unexpected(file) => format!(
                "{} is in the same folder and could run other programs without a signature",
                file.display()
            ),
            Refusal::NoAnswer(path, error) => format!("SysHub couldn't check {} ({error})", path.display()),
        }
    }

    fn shared_folder<'a>(&self, refusal: &'a Refusal, named: &Path) -> Option<&'a Path> {
        let Refusal::Changeable(path) = refusal else { return None };
        let install = resolve_links(named)
            .ok()
            .and_then(|resolved| self.locate(&resolved, TOOLS).ok().map(|location| location.install))?;
        (!is_path_inside_or_equal(path, &install)).then_some(path.as_path())
    }
}

fn leads_elsewhere(named: &Path, resolved: &Path) -> bool {
    !named.parent().is_some_and(|parent| is_path_strictly_inside(resolved, parent))
}

/// Tells whether a folder in `WindowsApps` holds a package of one of these families. Windows names it
/// `Name_Version_Architecture_ResourceId_PublisherId`, and a family is `Name_PublisherId`. Anyone can
/// choose the name of a package. The ID comes from the publisher whose certificate signed it.
pub fn is_package_of(package_folder: &Path, families: &[&str]) -> bool {
    let full_name = package_folder.file_name().unwrap_or_default().to_string_lossy();
    let parts: Vec<&str> = full_name.split('_').collect();
    let [name, _version, _architecture, "", publisher] = parts[..] else {
        return false;
    };
    families.iter().any(|family| family.eq_ignore_ascii_case(&format!("{name}_{publisher}")))
}

/// Returns `path` with every link in it resolved, by the name of the real drive, and without the
/// `\\?\` that Windows puts in front.
pub fn resolve_links(path: &Path) -> io::Result<PathBuf> {
    let resolved = fs::canonicalize(path)?;
    let text = resolved.to_str().ok_or(io::ErrorKind::InvalidData)?;
    Ok(match text.strip_prefix(r"\\?\UNC\") {
        Some(share) => PathBuf::from(format!(r"\\{share}")),
        None => PathBuf::from(text.strip_prefix(r"\\?\").unwrap_or(text)),
    })
}

#[cfg(not(feature = "test-elevated-custom-dir"))]
fn trusts_every_program() -> bool {
    false
}

#[cfg(feature = "test-elevated-custom-dir")]
fn trusts_every_program() -> bool {
    std::env::var_os("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR").as_deref() == Some(OsStr::new("1"))
}

/// Returns the file to start for `exe`. An elevated runner starts every program with its own rights,
/// so it applies the rule to each one, right before the start.
pub fn path_to_start(exe: &Path) -> Result<PathBuf, String> {
    if !is_current_process_elevated() || trusts_every_program() {
        return Ok(exe.to_path_buf());
    }
    static ALLOWED: Mutex<Option<AllowedStarts>> = Mutex::new(None);
    let mut allowed = ALLOWED.lock().unwrap_or_else(PoisonError::into_inner);
    allowed.get_or_insert_default().path_to_start(exe, Instant::now(), || {
        let rule = TrustRule::of_this_pc();
        let name = exe.file_name().unwrap_or(exe.as_os_str()).to_string_lossy();
        rule.check(exe, STARTED_HIDDEN)
            .map_err(|refusal| rule.explain_for_tool(&refusal, &name, exe, false))
    })
}

const ALLOWED_START_LASTS: Duration = Duration::from_secs(10);

/// The programs that the rule allowed a moment ago. To check a folder with the whole suite takes about
/// 60 ms, and Live Monitor starts programs from it every 2 seconds. Only an administrator can make a
/// folder that passed the rule changeable, so an answer may be a few seconds old. A refusal is never
/// kept, because the user may just have repaired the folder.
#[derive(Default)]
pub struct AllowedStarts(HashMap<PathBuf, (PathBuf, Instant)>);

impl AllowedStarts {
    pub fn path_to_start(
        &mut self,
        exe: &Path,
        now: Instant,
        check: impl FnOnce() -> Result<PathBuf, String>,
    ) -> Result<PathBuf, String> {
        if let Some((resolved, checked)) = self.0.get(exe)
            && now.duration_since(*checked) < ALLOWED_START_LASTS
        {
            return Ok(resolved.clone());
        }
        self.0.remove(exe);
        let resolved = check()?;
        self.0.insert(exe.to_path_buf(), (resolved.clone(), now));
        Ok(resolved)
    }
}

/// Applies the rule for tools to a start as administrator.
pub fn check_tool(rule: &TrustRule, exe: &Path, runner_is_elevated: bool) -> Result<PathBuf, Refusal> {
    if runner_is_elevated && trusts_every_program() {
        return Ok(exe.to_path_buf());
    }
    rule.check(exe, TOOLS)
}

/// Whoever has one of these rights can change a file or folder, or put another one in its place. On a
/// folder, the first two add a file and a folder. A read-only file refuses them to a user who may
/// write to it, until that user clears the attribute, which takes the third.
const RIGHTS_TO_CHANGE: [u32; 7] = [
    FILE_WRITE_DATA,
    FILE_APPEND_DATA,
    FILE_WRITE_ATTRIBUTES,
    FILE_DELETE_CHILD,
    DELETE,
    WRITE_DAC,
    WRITE_OWNER,
];

/// The rights that the user's programs have when they run without administrator rights.
pub enum UserRights {
    /// Those of the runner, which runs without administrator rights itself.
    Runner,
    /// A token with those rights, to ask Windows with.
    Token(OwnedHandle),
    /// Windows started the user's programs with administrator rights, because UAC is off or the user
    /// is the built-in Administrator. Every program of the user is an administrator already, so there
    /// is nothing left to protect from them.
    Administrator,
}

impl UserRights {
    fn of_this_user() -> io::Result<&'static Self> {
        static RIGHTS: OnceLock<Result<UserRights, i32>> = OnceLock::new();
        RIGHTS
            .get_or_init(|| Self::find().map_err(|error| error.raw_os_error().unwrap_or(0)))
            .as_ref()
            .map_err(|code| io::Error::from_raw_os_error(*code))
    }

    fn find() -> io::Result<Self> {
        if !is_current_process_elevated() {
            return Ok(Self::Runner);
        }
        let access = TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT;
        let mut own = ptr::null_mut();
        if unsafe { OpenProcessToken(GetCurrentProcess(), access, &mut own) } == 0 {
            return Err(io::Error::last_os_error());
        }
        let own = OwnedHandle::new(own).ok_or(io::ErrorKind::InvalidData)?;
        let mut linked: HANDLE = ptr::null_mut();
        let mut size = 0;
        let found = unsafe {
            GetTokenInformation(
                own.raw(),
                TokenLinkedToken,
                (&raw mut linked).cast(),
                size_of::<HANDLE>() as u32,
                &mut size,
            )
        };
        if found == 0 {
            return match unsafe { GetLastError() } {
                ERROR_NO_SUCH_LOGON_SESSION => Ok(Self::Administrator),
                error => Err(io::Error::from_raw_os_error(error as i32)),
            };
        }
        let linked = OwnedHandle::new(linked).ok_or(io::ErrorKind::InvalidData)?;
        Self::like_linked(&own, &linked)
    }

    /// Windows gives an elevated program the linked token of its user only for identification, which
    /// opens no file. This makes a token from the program's own that has the same groups, integrity,
    /// and no privileges, and so the same access to files.
    pub fn like_linked(own: &OwnedHandle, linked: &OwnedHandle) -> io::Result<Self> {
        let groups = token_information(linked, TokenGroups)?;
        let groups = unsafe { &*groups.as_ptr().cast::<TOKEN_GROUPS>() };
        let groups = unsafe {
            std::slice::from_raw_parts(groups.Groups.as_ptr(), groups.GroupCount as usize)
        };
        let denied: Vec<SID_AND_ATTRIBUTES> = groups
            .iter()
            .filter(|group| group.Attributes & SE_GROUP_USE_FOR_DENY_ONLY as u32 != 0)
            .map(|group| SID_AND_ATTRIBUTES { Sid: group.Sid, Attributes: 0 })
            .collect();
        let mut restricted = ptr::null_mut();
        let made = unsafe {
            CreateRestrictedToken(
                own.raw(),
                DISABLE_MAX_PRIVILEGE,
                denied.len() as u32,
                denied.as_ptr(),
                0,
                ptr::null(),
                0,
                ptr::null(),
                &mut restricted,
            )
        };
        if made == 0 {
            return Err(io::Error::last_os_error());
        }
        let restricted = OwnedHandle::new(restricted).ok_or(io::ErrorKind::InvalidData)?;
        let label = token_information(linked, TokenIntegrityLevel)?;
        let set = unsafe {
            SetTokenInformation(
                restricted.raw(),
                TokenIntegrityLevel,
                label.as_ptr().cast(),
                (label.len() * size_of::<u64>()) as u32,
            )
        };
        if set == 0 {
            return Err(io::Error::last_os_error());
        }
        let mut token = ptr::null_mut();
        let duplicated = unsafe {
            DuplicateTokenEx(
                restricted.raw(),
                TOKEN_IMPERSONATE | TOKEN_QUERY,
                ptr::null(),
                SecurityImpersonation,
                TokenImpersonation,
                &mut token,
            )
        };
        if duplicated == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(Self::Token(OwnedHandle::new(token).ok_or(io::ErrorKind::InvalidData)?))
    }

    /// Asks Windows whether these rights can change the file or folder at `path`, or put another one
    /// in its place. `path` must be absolute. When its last part is a link, the answer is about the
    /// link itself.
    pub fn can_change(&self, path: &Path) -> io::Result<bool> {
        let _as_user = match self {
            Self::Administrator => return Ok(false),
            Self::Runner => None,
            Self::Token(token) => Some(Impersonation::start(token)?),
        };
        for right in RIGHTS_TO_CHANGE {
            if has_right(path, right)? {
                return Ok(true);
            }
        }
        Ok(false)
    }
}

/// Reads a token's information into memory that is aligned for the structures that Windows puts there.
fn token_information(token: &OwnedHandle, class: TOKEN_INFORMATION_CLASS) -> io::Result<Vec<u64>> {
    let mut size = 0;
    unsafe { GetTokenInformation(token.raw(), class, ptr::null_mut(), 0, &mut size) };
    let mut buffer = vec![0u64; (size as usize).div_ceil(size_of::<u64>())];
    let read = unsafe {
        GetTokenInformation(token.raw(), class, buffer.as_mut_ptr().cast(), size, &mut size)
    };
    if read == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(buffer)
}

struct Impersonation;

impl Impersonation {
    fn start(token: &OwnedHandle) -> io::Result<Self> {
        if unsafe { SetThreadToken(ptr::null(), token.raw()) } == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(Self)
    }
}

impl Drop for Impersonation {
    fn drop(&mut self) {
        unsafe { SetThreadToken(ptr::null(), ptr::null_mut()) };
    }
}

/// Tells whether a program of the user that runs without administrator rights can change the file or
/// folder at `path`, or put another one in its place.
pub fn user_can_change(path: &Path) -> io::Result<bool> {
    UserRights::of_this_user()?.can_change(path)
}

/// Tells whether any program of the user can change the file or folder at `path`, or put another one
/// in its place. Where every program of the user is an administrator, `user_can_change` says no to
/// everything, because a start as administrator gives such a program nothing new. This asks what an
/// administrator can change there.
pub fn any_program_can_change(path: &Path) -> io::Result<bool> {
    match UserRights::of_this_user()? {
        UserRights::Administrator => UserRights::Runner.can_change(path),
        rights => rights.can_change(path),
    }
}

// windows-sys only binds these behind `Wdk_Foundation` and `Wdk_Storage_FileSystem`, which Cargo.toml
// does not enable.
#[repr(C)]
struct ObjectAttributes {
    length: u32,
    root_directory: HANDLE,
    object_name: *const UNICODE_STRING,
    attributes: u32,
    security_descriptor: *const c_void,
    security_quality_of_service: *const c_void,
}
const OBJ_CASE_INSENSITIVE: u32 = 0x40;
const FILE_OPEN_REPARSE_POINT: u32 = 0x0020_0000;

#[link(name = "ntdll", kind = "raw-dylib")]
unsafe extern "system" {
    fn NtOpenFile(
        file: *mut HANDLE,
        access: u32,
        object: *const ObjectAttributes,
        io_status: *mut IO_STATUS_BLOCK,
        share: u32,
        options: u32,
    ) -> NTSTATUS;
}

/// Asks for one right, because Windows refuses a request for several when one of them is missing.
/// `CreateFileW` adds two more to every request, so a user who gave those up would seem harmless.
/// Reading the permissions does not work either, because a standard user may not read those of
/// `WindowsApps`.
fn has_right(path: &Path, right: u32) -> io::Result<bool> {
    // A program can make a drive letter lead elsewhere for its user, but not the letter's global name.
    let mut name: Vec<u16> =
        OsStr::new(r"\GLOBAL??\").encode_wide().chain(path.as_os_str().encode_wide()).collect();
    let bytes = u16::try_from(size_of_val(&name[..])).map_err(|_| io::ErrorKind::InvalidInput)?;
    let name = UNICODE_STRING { Length: bytes, MaximumLength: bytes, Buffer: name.as_mut_ptr() };
    let object = ObjectAttributes {
        length: size_of::<ObjectAttributes>() as u32,
        root_directory: ptr::null_mut(),
        object_name: &name,
        attributes: OBJ_CASE_INSENSITIVE,
        security_descriptor: ptr::null(),
        security_quality_of_service: ptr::null(),
    };
    let mut file = ptr::null_mut();
    let mut io_status = IO_STATUS_BLOCK::default();
    let share = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    let status = unsafe {
        NtOpenFile(&mut file, right, &object, &mut io_status, share, FILE_OPEN_REPARSE_POINT)
    };
    drop(OwnedHandle::new(file));
    match status {
        0.. => Ok(true),
        // The right is there, but the file is in use, for example because it is a program that runs.
        // Windows checks the right first.
        STATUS_SHARING_VIOLATION => Ok(true),
        STATUS_ACCESS_DENIED => Ok(false),
        _ => Err(io::Error::from_raw_os_error(unsafe { RtlNtStatusToDosError(status) } as i32)),
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
struct FileVersion {
    volume: u32,
    index: u64,
    size: u64,
    written: u64,
}

/// Tells whether a valid Authenticode signature of Microsoft covers the file. Remembers the answer for
/// each version of a file, because the check reads the whole file.
pub fn is_signed_by_microsoft(path: &Path) -> io::Result<bool> {
    static ANSWERS: OnceLock<Mutex<HashMap<FileVersion, bool>>> = OnceLock::new();
    let file = fs::File::options().read(true).share_mode(FILE_SHARE_READ).open(path)?;
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0 {
        return Err(io::Error::last_os_error());
    }
    let join = |high: u32, low: u32| (u64::from(high) << 32) | u64::from(low);
    let version = FileVersion {
        volume: info.dwVolumeSerialNumber,
        index: join(info.nFileIndexHigh, info.nFileIndexLow),
        size: join(info.nFileSizeHigh, info.nFileSizeLow),
        written: join(info.ftLastWriteTime.dwHighDateTime, info.ftLastWriteTime.dwLowDateTime),
    };
    let answers = ANSWERS.get_or_init(Mutex::default);
    if let Some(answer) = answers.lock().ok().and_then(|answers| answers.get(&version).copied()) {
        return Ok(answer);
    }
    let answer = verify_signature(&file, path);
    if let Ok(mut answers) = answers.lock() {
        answers.insert(version, answer);
    }
    Ok(answer)
}

/// Checks the signature without a window and without the network, so a revoked certificate counts
/// only once Windows has heard of it.
fn verify_signature(file: &fs::File, path: &Path) -> bool {
    let path = to_wide(path);
    let mut file_info = WINTRUST_FILE_INFO {
        cbStruct: size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: path.as_ptr(),
        hFile: file.as_raw_handle(),
        pgKnownSubject: ptr::null_mut(),
    };
    let mut data = WINTRUST_DATA {
        cbStruct: size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        fdwRevocationChecks: WTD_REVOKE_NONE,
        dwUnionChoice: WTD_CHOICE_FILE,
        dwStateAction: WTD_STATEACTION_VERIFY,
        dwProvFlags: WTD_CACHE_ONLY_URL_RETRIEVAL,
        ..Default::default()
    };
    data.Anonymous.pFile = &mut file_info;
    let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    let valid = unsafe { WinVerifyTrust(ptr::null_mut(), &mut action, (&raw mut data).cast()) } == 0;
    let from_microsoft = valid && unsafe { is_microsoft_signer(data.hWVTStateData) };
    data.dwStateAction = WTD_STATEACTION_CLOSE;
    unsafe { WinVerifyTrust(ptr::null_mut(), &mut action, (&raw mut data).cast()) };
    from_microsoft
}

/// # Safety
/// `state` must come from a verification that succeeded and has not been closed.
unsafe fn is_microsoft_signer(state: HANDLE) -> bool {
    let provider = unsafe { WTHelperProvDataFromStateData(state) };
    if provider.is_null() {
        return false;
    }
    let signer = unsafe { WTHelperGetProvSignerFromChain(provider, 0, 0, 0) };
    if signer.is_null() {
        return false;
    }
    let signer = unsafe { &*signer };
    if signer.csCertChain == 0 || signer.pasCertChain.is_null() {
        return false;
    }
    let certificate = unsafe { (*signer.pasCertChain).pCert };
    // The common name differs: `Sysmon.exe` comes from "Microsoft Windows Publisher".
    unsafe { organization(certificate) }.as_deref() == Some("Microsoft Corporation")
        && unsafe { has_microsoft_root(signer.pChainContext) }
}

/// The organization (O) in the subject of a certificate.
///
/// # Safety
/// `certificate` must be null or a valid certificate.
pub unsafe fn organization(certificate: *const CERT_CONTEXT) -> Option<String> {
    if certificate.is_null() {
        return None;
    }
    let mut name = [0u16; 256];
    let length = unsafe {
        CertGetNameStringW(
            certificate,
            CERT_NAME_ATTR_TYPE,
            0,
            szOID_ORGANIZATION_NAME.cast(),
            name.as_mut_ptr(),
            name.len() as u32,
        )
    };
    let length = (length as usize).saturating_sub(1).min(name.len());
    (length > 0).then(|| String::from_utf16_lossy(&name[..length]))
}

/// Tells whether a chain ends at a root of Microsoft. Windows knows their keys, so a root that
/// somebody added to a store with the same name does not count. Microsoft signs its programs below
/// the product roots and below the application root of 2011, which each need a flag of their own.
///
/// # Safety
/// `chain` must be null or a valid chain.
pub unsafe fn has_microsoft_root(chain: *const CERT_CHAIN_CONTEXT) -> bool {
    if chain.is_null() {
        return false;
    }
    [0, MICROSOFT_ROOT_CERT_CHAIN_POLICY_CHECK_APPLICATION_ROOT_FLAG].into_iter().any(|flags| {
        let para = CERT_CHAIN_POLICY_PARA {
            cbSize: size_of::<CERT_CHAIN_POLICY_PARA>() as u32,
            dwFlags: flags,
            pvExtraPolicyPara: ptr::null_mut(),
        };
        let mut status = CERT_CHAIN_POLICY_STATUS {
            cbSize: size_of::<CERT_CHAIN_POLICY_STATUS>() as u32,
            ..Default::default()
        };
        let checked = unsafe {
            CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_MICROSOFT_ROOT, chain, &para, &mut status)
        };
        checked != 0 && status.dwError == 0
    })
}

/// A tool in the catalog, as the rule needs it.
pub struct CatalogTool {
    pub id: String,
    pub display_name: String,
    pub path: String,
}

/// What a start as administrator would get, for each tool and for SysHub itself. Reads every file that
/// Windows could load beside a tool, which can take seconds the first time.
pub fn check_catalog(
    tools: &[CatalogTool],
    uses_custom_folder: bool,
    runner_is_elevated: bool,
) -> (Vec<(String, Elevation)>, Elevation) {
    let rule = TrustRule::of_this_pc();
    let verdicts = tools
        .iter()
        .map(|tool| {
            let named = Path::new(&tool.path);
            let verdict = match check_tool(&rule, named, runner_is_elevated) {
                Ok(_) => Elevation::Allowed { path: None },
                Err(refusal) => Elevation::Refused {
                    reason: rule.explain_for_tool(&refusal, &tool.display_name, named, uses_custom_folder),
                },
            };
            (tool.id.clone(), verdict)
        })
        .collect();
    let restart = match std::env::current_exe() {
        Ok(runner) => match rule.check(&runner, SYSHUB) {
            Ok(resolved) => Elevation::Allowed { path: Some(resolved.to_string_lossy().into_owned()) },
            Err(refusal) => Elevation::Refused { reason: rule.explain_for_restart(&refusal, &runner) },
        },
        Err(error) => Elevation::Refused {
            reason: format!("SysHub can't restart itself as administrator, because Windows didn't say where it runs from ({error})."),
        },
    };
    (verdicts, restart)
}
