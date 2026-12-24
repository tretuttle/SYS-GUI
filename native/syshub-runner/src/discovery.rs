use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Component, Path, PathBuf};
use std::ptr;

use serde::{Deserialize, Serialize};
use windows_sys::Win32::Foundation::{ERROR_INSUFFICIENT_BUFFER, ERROR_SUCCESS};
use windows_sys::Win32::Storage::Packaging::Appx::{
    GetPackagePathByFullName, GetPackagesByPackageFamily,
};

use crate::catalog::{Catalog, CatalogEntry, CategoryMeta, CommandPreset};
use crate::launch::find_windows_terminal_exe;
use crate::settings::HubSettings;
use crate::win32::{
    from_wide_ptr, get_file_version_string, is_path_strictly_inside, local_app_data_directory,
    program_files_directory, program_files_x86_directory, to_wide,
};

const STORE_PACKAGE_FAMILY: &str = "Microsoft.SysinternalsSuite_8wekyb3d8bbwe";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SuiteInstallInfo {
    pub is_found: bool,
    pub is_store_package: bool,
    pub is_winget_portable: bool,
    pub package_family_name: String,
    pub package_full_name: String,
    pub version: String,
    pub install_location: String,
    pub tools_directory: String,
    pub resources_directory: String,
    pub signature_status: String,
    pub power_toys_installed: bool,
    pub windows_terminal_available: bool,
    pub is_running_elevated: bool,
    pub total_tools_count: usize,
    pub gui_tools_count: usize,
    pub cli_tools_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolInfo {
    pub id: String,
    pub display_name: String,
    pub executable_name: String,
    pub full_executable_path: String,
    pub alias_name: String,
    pub is_gui: bool,
    pub skip_eula: bool,
    pub uses_unpackaged_wrapper: bool,
    pub category: String,
    pub short_description: String,
    pub long_description: String,
    pub how_to_use: String,
    pub docs_url: String,
    pub requires_admin_recommended: bool,
    pub icon_path: Option<String>,
    pub fallback_glyph: String,
    pub presets: Vec<CommandPreset>,
    pub file_size_bytes: u64,
    pub file_version: String,
    pub is_installed: bool,
    pub is_pinned: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoverySnapshot {
    pub install_info: SuiteInstallInfo,
    pub categories: Vec<CategoryMeta>,
    pub tools: Vec<ToolInfo>,
}

impl DiscoverySnapshot {
    pub fn find_tool(&self, id: &str) -> Option<&ToolInfo> {
        self.tools.iter().find(|t| t.id.eq_ignore_ascii_case(id))
    }

    pub fn resolve_tool_exe(&self, id: &str) -> Option<PathBuf> {
        self.find_tool(id).and_then(|t| {
            if t.is_installed && !t.full_executable_path.is_empty() {
                let p = PathBuf::from(&t.full_executable_path);
                if p.exists() {
                    return Some(p);
                }
            }
            None
        })
    }
}

#[cfg(not(feature = "test-elevated-custom-dir"))]
fn allow_custom_tools_directory(is_elevated: bool) -> bool {
    !is_elevated
}

#[cfg(feature = "test-elevated-custom-dir")]
fn allow_custom_tools_directory(is_elevated: bool) -> bool {
    !is_elevated
        || std::env::var_os("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR").as_deref()
            == Some(std::ffi::OsStr::new("1"))
}

#[derive(Debug, Clone)]
pub struct DiscoveryEnvironment {
    pub program_files: Option<PathBuf>,
    pub program_files_x86: Option<PathBuf>,
    pub local_app_data: Option<PathBuf>,
    pub user_profile: Option<PathBuf>,
    pub path_var: Option<std::ffi::OsString>,
    pub fixed_root_dirs: Vec<PathBuf>,
    pub probe_appmodel_store: bool,
}

impl DiscoveryEnvironment {
    pub fn system() -> Self {
        Self {
            program_files: program_files_directory(),
            program_files_x86: program_files_x86_directory(),
            local_app_data: local_app_data_directory()
                .or_else(|| std::env::var_os("LOCALAPPDATA").map(PathBuf::from)),
            user_profile: std::env::var_os("USERPROFILE").map(PathBuf::from),
            path_var: std::env::var_os("PATH"),
            fixed_root_dirs: vec![
                PathBuf::from(r"C:\Sysinternals"),
                PathBuf::from(r"C:\SysinternalsSuite"),
                PathBuf::from(r"C:\Tools\Sysinternals"),
            ],
            probe_appmodel_store: true,
        }
    }
}

pub fn discover(settings: &HubSettings, is_elevated: bool) -> DiscoverySnapshot {
    discover_in_env(settings, is_elevated, &DiscoveryEnvironment::system())
}

pub fn discover_in_env(
    settings: &HubSettings,
    is_elevated: bool,
    env: &DiscoveryEnvironment,
) -> DiscoverySnapshot {
    let catalog = Catalog::global();
    let wt_available = is_windows_terminal_installed(is_elevated);
    let powertoys_installed = is_powertoys_installed();

    let mut install_location: Option<PathBuf> = None;
    let mut package_full_name = String::new();
    let mut package_family_name = String::new();
    let mut version = "Custom".to_string();
    let mut is_store = false;
    let mut is_winget_portable = false;
    let mut signature_status = "Unverified".to_string();
    let mut using_custom_dir = false;

    if allow_custom_tools_directory(is_elevated) {
        let custom = settings.custom_tools_directory.trim();
        if !custom.is_empty() {
            using_custom_dir = true;
            let p = PathBuf::from(custom);
            if !p.is_dir() {
                return DiscoverySnapshot {
                    install_info: SuiteInstallInfo {
                        is_found: false,
                        is_store_package: false,
                        is_winget_portable: false,
                        package_family_name: String::new(),
                        package_full_name: String::new(),
                        version: "Custom".to_string(),
                        install_location: custom.to_string(),
                        tools_directory: custom.to_string(),
                        resources_directory: String::new(),
                        signature_status: "Custom directory not found".to_string(),
                        power_toys_installed: powertoys_installed,
                        windows_terminal_available: wt_available,
                        is_running_elevated: is_elevated,
                        total_tools_count: 0,
                        gui_tools_count: 0,
                        cli_tools_count: 0,
                    },
                    categories: catalog.categories.clone(),
                    tools: Vec::new(),
                };
            }
            install_location = Some(p);
            signature_status = "Custom local folder".to_string();
        }
    }

    if install_location.is_none()
        && env.probe_appmodel_store
        && let Some((full_name, pkg_path)) = find_appmodel_package_paths(
            STORE_PACKAGE_FAMILY,
            env.program_files.as_deref(),
            is_elevated,
        )
        .into_iter()
        .find(|(_, path)| dir_has_catalog_tools(path))
    {
        version = extract_version_from_package_full_name(&full_name)
            .unwrap_or_else(|| "Store".to_string());
        is_store = true;
        package_family_name = STORE_PACKAGE_FAMILY.to_string();
        package_full_name = full_name;
        signature_status = if pkg_path.join("AppxSignature.p7x").exists() {
            "Microsoft Store Signed (AppxSignature.p7x)".to_string()
        } else {
            "Local MSIX Package".to_string()
        };
        install_location = Some(pkg_path);
    }

    if install_location.is_none()
        && let Some((full_name, pkg_path)) = find_store_package_via_windowsapps_glob(env)
    {
        version = extract_version_from_package_full_name(&full_name)
            .unwrap_or_else(|| "Store".to_string());
        is_store = true;
        package_family_name = STORE_PACKAGE_FAMILY.to_string();
        package_full_name = full_name;
        signature_status = "Microsoft Store Package".to_string();
        install_location = Some(pkg_path);
    }

    if install_location.is_none()
        && let Some((folder_name, pkg_path)) = find_machine_winget_portable_package(env)
    {
        is_winget_portable = true;
        package_full_name = folder_name;
        version = "WinGet Portable".to_string();
        signature_status = "Official WinGet Package (Microsoft.Sysinternals.Suite)".to_string();
        install_location = Some(pkg_path);
    }

    if !is_elevated
        && install_location.is_none()
        && let Some((folder_name, pkg_path)) = find_winget_portable_package(env)
    {
        is_winget_portable = true;
        package_full_name = folder_name;
        version = "WinGet Portable".to_string();
        signature_status = "Official WinGet Package (Microsoft.Sysinternals.Suite)".to_string();
        install_location = Some(pkg_path);
    }

    if install_location.is_none()
        && let Some(dir) = find_admin_fixed_dir(env)
    {
        version = "Local ZIP".to_string();
        signature_status = "Local Sysinternals Folder".to_string();
        install_location = Some(dir);
    }

    if !is_elevated
        && install_location.is_none()
        && let Some(dir) = find_fixed_local_dir(env)
    {
        version = "Local ZIP".to_string();
        signature_status = "Local Sysinternals Folder".to_string();
        install_location = Some(dir);
    }

    if !is_elevated
        && install_location.is_none()
        && let Some(dir) = find_in_path(env)
    {
        version = "PATH".to_string();
        signature_status = "Detected on PATH".to_string();
        install_location = Some(dir);
    }

    let Some(install_root) = install_location.filter(|p| p.is_dir()) else {
        return DiscoverySnapshot {
            install_info: SuiteInstallInfo {
                is_found: false,
                is_store_package: false,
                is_winget_portable: false,
                package_family_name: String::new(),
                package_full_name: String::new(),
                version: "Unknown".to_string(),
                install_location: String::new(),
                tools_directory: String::new(),
                resources_directory: String::new(),
                signature_status: "Not installed".to_string(),
                power_toys_installed: powertoys_installed,
                windows_terminal_available: wt_available,
                is_running_elevated: is_elevated,
                total_tools_count: 0,
                gui_tools_count: 0,
                cli_tools_count: 0,
            },
            categories: catalog.categories.clone(),
            tools: Vec::new(),
        };
    };

    let tools_dir = resolve_tools_dir(&install_root);
    let resources_dir = install_root.join("Resources");

    let mut discovered: Vec<ToolInfo> = Vec::new();
    let mut seen_canonical: HashSet<String> = HashSet::new();

    let manifest_path = install_root.join("AppxManifest.xml");
    if is_store && manifest_path.is_file() {
        parse_appx_manifest(
            &manifest_path,
            &install_root,
            &tools_dir,
            &resources_dir,
            settings,
            &mut discovered,
            &mut seen_canonical,
        );
    }

    scan_tools_directory(
        &tools_dir,
        &resources_dir,
        settings,
        &mut discovered,
        &mut seen_canonical,
    );

    discovered.sort_by(|a, b| {
        a.display_name
            .to_ascii_lowercase()
            .cmp(&b.display_name.to_ascii_lowercase())
    });

    let total = discovered.len();
    let installed_count = discovered.iter().filter(|t| t.is_installed).count();
    let gui_count = discovered.iter().filter(|t| t.is_gui).count();
    let cli_count = total.saturating_sub(gui_count);
    if using_custom_dir && installed_count == 0 {
        signature_status = "No Sysinternals tools found in custom directory".to_string();
    }

    DiscoverySnapshot {
        install_info: SuiteInstallInfo {
            is_found: installed_count > 0,
            is_store_package: is_store,
            is_winget_portable,
            package_family_name,
            package_full_name,
            version,
            install_location: install_root.to_string_lossy().into_owned(),
            tools_directory: tools_dir.to_string_lossy().into_owned(),
            resources_directory: resources_dir.to_string_lossy().into_owned(),
            signature_status,
            power_toys_installed: powertoys_installed,
            windows_terminal_available: wt_available,
            is_running_elevated: is_elevated,
            total_tools_count: total,
            gui_tools_count: gui_count,
            cli_tools_count: cli_count,
        },
        categories: catalog.categories.clone(),
        tools: discovered,
    }
}

pub fn is_strictly_inside_dir(candidate: &Path, base_dir: &Path) -> bool {
    let Ok(canon_candidate) = fs::canonicalize(candidate) else {
        return false;
    };
    let Ok(canon_base) = fs::canonicalize(base_dir) else {
        return false;
    };
    is_path_strictly_inside(&canon_candidate, &canon_base)
}

pub fn is_strictly_inside_windowsapps(candidate: &Path, program_files: &Path) -> bool {
    let Ok(canon_candidate) = fs::canonicalize(candidate) else {
        return false;
    };
    let win_apps = program_files.join("WindowsApps");
    let canon_win_apps = fs::canonicalize(&win_apps)
        .or_else(|_| fs::canonicalize(program_files).map(|pf| pf.join("WindowsApps")));
    let Ok(canon_win_apps) = canon_win_apps else {
        return false;
    };
    is_path_strictly_inside(&canon_candidate, &canon_win_apps)
}

pub fn is_path_in_admin_protected_root(
    candidate: &Path,
    program_files: Option<&Path>,
    program_files_x86: Option<&Path>,
) -> bool {
    if !candidate.is_file() {
        return false;
    }
    if let Some(pf) = program_files {
        if is_strictly_inside_windowsapps(candidate, pf) {
            return true;
        }
        if is_strictly_inside_dir(candidate, &pf.join("WinGet").join("Packages")) {
            return true;
        }
        if is_strictly_inside_dir(candidate, &pf.join("Sysinternals")) {
            return true;
        }
    }
    if let Some(pf86) = program_files_x86
        && is_strictly_inside_dir(candidate, &pf86.join("Sysinternals"))
    {
        return true;
    }
    false
}

pub fn find_appmodel_package_paths(
    package_family: &str,
    program_files: Option<&Path>,
    require_windowsapps: bool,
) -> Vec<(String, PathBuf)> {
    let family_w = to_wide(package_family);
    let mut count: u32 = 0;
    let mut buf_len: u32 = 0;

    let rc = unsafe {
        GetPackagesByPackageFamily(
            family_w.as_ptr(),
            &mut count,
            ptr::null_mut(),
            &mut buf_len,
            ptr::null_mut(),
        )
    };
    if (rc != ERROR_INSUFFICIENT_BUFFER && rc != ERROR_SUCCESS) || count == 0 || buf_len == 0 {
        return Vec::new();
    }

    let mut ptrs: Vec<*mut u16> = vec![ptr::null_mut(); count as usize];
    let mut buffer: Vec<u16> = vec![0u16; buf_len as usize];
    let rc = unsafe {
        GetPackagesByPackageFamily(
            family_w.as_ptr(),
            &mut count,
            ptrs.as_mut_ptr(),
            &mut buf_len,
            buffer.as_mut_ptr(),
        )
    };
    if rc != ERROR_SUCCESS || count == 0 {
        return Vec::new();
    }

    let mut full_names: Vec<String> = ptrs[..count as usize]
        .iter()
        .filter(|p| !p.is_null())
        .map(|&p| unsafe { from_wide_ptr(p) })
        .collect();
    full_names.sort_by(|a, b| compare_package_versions(b, a));

    let mut out = Vec::new();
    for full_name in full_names {
        if let Some(path) = query_package_path(&full_name)
            && path.is_dir()
        {
            if require_windowsapps {
                let Some(pf) = program_files else {
                    continue;
                };
                if !is_strictly_inside_windowsapps(&path, pf) {
                    continue;
                }
            }
            out.push((full_name, path));
        }
    }
    out
}

pub fn find_appmodel_package_path(
    package_family: &str,
    program_files: Option<&Path>,
    require_windowsapps: bool,
) -> Option<(String, PathBuf)> {
    find_appmodel_package_paths(package_family, program_files, require_windowsapps)
        .into_iter()
        .next()
}

fn query_package_path(full_name: &str) -> Option<PathBuf> {
    let full_w = to_wide(full_name);
    let mut path_len: u32 = 0;
    let rc = unsafe { GetPackagePathByFullName(full_w.as_ptr(), &mut path_len, ptr::null_mut()) };
    if (rc != ERROR_INSUFFICIENT_BUFFER && rc != ERROR_SUCCESS) || path_len == 0 {
        return None;
    }
    let mut buf = vec![0u16; path_len as usize];
    let rc = unsafe { GetPackagePathByFullName(full_w.as_ptr(), &mut path_len, buf.as_mut_ptr()) };
    if rc != ERROR_SUCCESS {
        return None;
    }
    let s = unsafe { from_wide_ptr(buf.as_ptr()) };
    if s.is_empty() {
        None
    } else {
        Some(PathBuf::from(s))
    }
}

pub fn find_windowsapps_glob_packages(
    program_files: Option<&Path>,
    prefix_lower: &str,
) -> Vec<(String, PathBuf)> {
    let Some(pf) = program_files else {
        return Vec::new();
    };
    let win_apps = pf.join("WindowsApps");
    let Ok(entries) = fs::read_dir(&win_apps) else {
        return Vec::new();
    };
    let mut matches: Vec<(String, PathBuf)> = Vec::new();
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        let path = entry.path();
        if name.to_ascii_lowercase().starts_with(prefix_lower)
            && path.is_dir()
            && is_strictly_inside_windowsapps(&path, pf)
        {
            matches.push((name, path));
        }
    }
    matches.sort_by(|a, b| compare_package_versions(&b.0, &a.0));
    matches
}

fn find_store_package_via_windowsapps_glob(env: &DiscoveryEnvironment) -> Option<(String, PathBuf)> {
    find_windowsapps_glob_packages(env.program_files.as_deref(), "microsoft.sysinternalssuite_")
        .into_iter()
        .find(|(_, path)| dir_has_catalog_tools(path))
}

fn find_winget_portable_in_root(packages_dir: &Path) -> Option<(String, PathBuf)> {
    let entries = fs::read_dir(packages_dir).ok()?;
    let mut candidates: Vec<(std::time::SystemTime, String, PathBuf)> = Vec::new();
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        let path = entry.path();
        if name
            .to_ascii_lowercase()
            .starts_with("microsoft.sysinternals.suite")
            && path.is_dir()
            && dir_has_catalog_tools(&path)
        {
            let mtime = entry
                .metadata()
                .and_then(|m| m.modified())
                .unwrap_or(std::time::UNIX_EPOCH);
            candidates.push((mtime, name, path));
        }
    }
    candidates.sort_by_key(|a| std::cmp::Reverse(a.0));
    candidates
        .into_iter()
        .next()
        .map(|(_, name, path)| (name, path))
}

fn find_machine_winget_portable_package(env: &DiscoveryEnvironment) -> Option<(String, PathBuf)> {
    let pf = env.program_files.as_ref()?;
    find_winget_portable_in_root(&pf.join("WinGet").join("Packages"))
}

fn find_winget_portable_package(env: &DiscoveryEnvironment) -> Option<(String, PathBuf)> {
    let local = env.local_app_data.as_ref()?;
    find_winget_portable_in_root(&local.join("Microsoft").join("WinGet").join("Packages"))
}

fn dir_directly_has_catalog_tools(dir: &Path) -> bool {
    let Ok(read_dir) = fs::read_dir(dir) else {
        return false;
    };
    let catalog = Catalog::global();
    for entry in read_dir.flatten() {
        let path = entry.path();
        if !path.is_file() {
            continue;
        }
        let Some(fname) = path.file_name().and_then(|s| s.to_str()) else {
            continue;
        };
        let lower = fname.to_ascii_lowercase();
        if !lower.ends_with(".exe")
            || lower == "sysinternalssuite.exe"
            || lower == "rununpackaged.exe"
            || lower.ends_with("64a.exe")
        {
            continue;
        }
        if let Some(stem) = path.file_stem().and_then(|s| s.to_str())
            && catalog.get(canonical_tool_id(stem)).is_some()
        {
            return true;
        }
    }
    false
}

fn resolve_tools_dir(install_root: &Path) -> PathBuf {
    let sub = install_root.join("Tools");
    if sub.is_dir() && dir_directly_has_catalog_tools(&sub) {
        sub
    } else {
        install_root.to_path_buf()
    }
}

pub fn dir_has_catalog_tools(install_root: &Path) -> bool {
    if !install_root.is_dir() {
        return false;
    }
    let sub = install_root.join("Tools");
    (sub.is_dir() && dir_directly_has_catalog_tools(&sub))
        || dir_directly_has_catalog_tools(install_root)
}

fn find_admin_fixed_dir(env: &DiscoveryEnvironment) -> Option<PathBuf> {
    let mut dirs = Vec::new();
    if let Some(pf) = env.program_files.as_ref() {
        dirs.push(pf.join("Sysinternals"));
    }
    if let Some(pf86) = env.program_files_x86.as_ref() {
        dirs.push(pf86.join("Sysinternals"));
    }
    dirs.into_iter().find(|d| dir_has_catalog_tools(d))
}

fn find_fixed_local_dir(env: &DiscoveryEnvironment) -> Option<PathBuf> {
    let mut dirs = env.fixed_root_dirs.clone();
    if let Some(profile) = env.user_profile.as_ref() {
        dirs.push(profile.join("Sysinternals"));
    }
    dirs.into_iter().find(|d| dir_has_catalog_tools(d))
}

fn find_in_path(env: &DiscoveryEnvironment) -> Option<PathBuf> {
    let path_var = env.path_var.as_ref()?;
    std::env::split_paths(path_var).find(|dir| {
        dir.is_dir()
            && (dir.join("procexp64.exe").is_file()
                || dir.join("procexp.exe").is_file()
                || dir.join("pslist64.exe").is_file()
                || dir.join("pslist.exe").is_file()
                || dir.join("procmon64.exe").is_file()
                || dir.join("procmon.exe").is_file())
    })
}

pub fn extract_version_from_package_full_name(full_name: &str) -> Option<String> {
    // Format: Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe
    let mut parts = full_name.split('_');
    let _name = parts.next()?;
    let ver = parts.next()?;
    if parse_numeric_version(ver).is_some() {
        Some(ver.to_string())
    } else {
        None
    }
}

pub fn parse_numeric_version(ver: &str) -> Option<(u32, u32, u32, u32)> {
    let mut nums = [0u32; 4];
    let mut count = 0usize;
    for part in ver.split('.') {
        if count >= 4 {
            return None;
        }
        nums[count] = part.parse::<u32>().ok()?;
        count += 1;
    }
    if count == 0 {
        None
    } else {
        Some((nums[0], nums[1], nums[2], nums[3]))
    }
}

pub fn compare_package_versions(a: &str, b: &str) -> std::cmp::Ordering {
    let va = extract_version_from_package_full_name(a).and_then(|v| parse_numeric_version(&v));
    let vb = extract_version_from_package_full_name(b).and_then(|v| parse_numeric_version(&v));
    va.cmp(&vb).then_with(|| a.cmp(b))
}

fn is_safe_relative_subpath(raw: &str) -> bool {
    if raw.is_empty() || raw.contains('\0') {
        return false;
    }
    let mut count = 0usize;
    for comp in Path::new(raw).components() {
        match comp {
            Component::Normal(_) => count += 1,
            _ => return false,
        }
    }
    count > 0
}

fn is_safe_single_filename(raw: &str) -> bool {
    if raw.is_empty() || raw.contains('\0') || raw.contains(['\\', '/', ':']) {
        return false;
    }
    let mut comps = Path::new(raw).components();
    matches!(comps.next(), Some(Component::Normal(_))) && comps.next().is_none()
}

fn parse_appx_manifest(
    manifest_path: &Path,
    install_root: &Path,
    tools_dir: &Path,
    resources_dir: &Path,
    settings: &HubSettings,
    discovered: &mut Vec<ToolInfo>,
    seen_canonical: &mut HashSet<String>,
) {
    let Ok(xml_text) = fs::read_to_string(manifest_path) else {
        return;
    };
    let xml_clean = xml_text.strip_prefix('\u{FEFF}').unwrap_or(&xml_text);
    let Ok(doc) = roxmltree::Document::parse(xml_clean) else {
        return;
    };

    let catalog = Catalog::global();

    for app in doc
        .descendants()
        .filter(|n| n.is_element() && n.tag_name().name() == "Application")
    {
        let id = app.attribute("Id").unwrap_or_default();
        let rel_exe = app.attribute("Executable").unwrap_or_default();
        if id.is_empty()
            || id.contains('\0')
            || id.eq_ignore_ascii_case("SysinternalsSuite")
            || rel_exe.eq_ignore_ascii_case("SysinternalsSuite.exe")
            || !is_safe_relative_subpath(rel_exe)
        {
            continue;
        }

        let visual = app
            .children()
            .find(|n| n.is_element() && n.tag_name().name() == "VisualElements");
        let manifest_display = visual
            .and_then(|v| v.attribute("DisplayName"))
            .unwrap_or(id);
        let app_list_entry = visual.and_then(|v| v.attribute("AppListEntry"));
        let icon_rel = visual.and_then(|v| v.attribute("Square44x44Logo"));

        let alias_name = app
            .descendants()
            .find(|n| n.is_element() && n.tag_name().name() == "ExecutionAlias")
            .and_then(|n| n.attribute("Alias"))
            .unwrap_or_default();
        if !alias_name.is_empty() && !is_safe_single_filename(alias_name) {
            continue;
        }

        let uses_wrapper = rel_exe.eq_ignore_ascii_case("RunUnpackaged.exe");
        let (resolved_path, exe_name) = if uses_wrapper && !alias_name.is_empty() {
            let direct = tools_dir.join(alias_name);
            let preferred = prefer_64bit_sibling(&direct);
            if preferred.is_file() {
                let name = preferred
                    .file_name()
                    .and_then(|n| n.to_str())
                    .unwrap_or(alias_name)
                    .to_string();
                (preferred, name)
            } else {
                (install_root.join(rel_exe), alias_name.to_string())
            }
        } else {
            let p = install_root.join(rel_exe);
            let name = p
                .file_name()
                .and_then(|n| n.to_str())
                .unwrap_or(rel_exe)
                .to_string();
            (p, name)
        };

        if resolved_path.exists() && !is_strictly_inside_dir(&resolved_path, install_root) {
            continue;
        }

        seen_canonical.insert(id.to_ascii_lowercase());
        if let Some(stem) = Path::new(&exe_name).file_stem().and_then(|s| s.to_str()) {
            seen_canonical.insert(canonical_tool_id(stem).to_ascii_lowercase());
        }

        let is_gui = !app_list_entry
            .map(|v| v.eq_ignore_ascii_case("none"))
            .unwrap_or(false);
        let entry = catalog.get_or_fallback(id, manifest_display, is_gui);

        let display_name = if !manifest_display.is_empty() {
            manifest_display.to_string()
        } else {
            entry.display_name.clone()
        };
        let icon_path = resolve_icon_path(resources_dir, id, icon_rel);

        discovered.push(build_tool_info(
            id.to_string(),
            display_name,
            exe_name,
            &resolved_path,
            alias_name.to_string(),
            is_gui,
            uses_wrapper,
            entry,
            icon_path,
            settings,
        ));
    }
}

#[allow(clippy::too_many_arguments)]
fn build_tool_info(
    id: String,
    display_name: String,
    executable_name: String,
    resolved_path: &Path,
    alias_name: String,
    is_gui: bool,
    uses_unpackaged_wrapper: bool,
    entry: CatalogEntry,
    icon_path: Option<String>,
    settings: &HubSettings,
) -> ToolInfo {
    let exists = resolved_path.is_file();
    let file_size_bytes = if exists {
        fs::metadata(resolved_path).map(|m| m.len()).unwrap_or(0)
    } else {
        0
    };
    let file_version = if exists {
        get_file_version_string(resolved_path)
    } else {
        String::new()
    };
    let is_pinned = settings.is_pinned(&id);

    ToolInfo {
        id,
        display_name,
        executable_name,
        full_executable_path: resolved_path.to_string_lossy().into_owned(),
        alias_name,
        is_gui,
        skip_eula: entry.skip_eula,
        uses_unpackaged_wrapper,
        category: entry.category,
        short_description: entry.short_description,
        long_description: entry.long_description,
        how_to_use: entry.how_to_use,
        docs_url: format!(
            "https://learn.microsoft.com/en-us/sysinternals/downloads/{}",
            entry.docs_slug
        ),
        requires_admin_recommended: entry.requires_admin_recommended,
        icon_path,
        fallback_glyph: entry.fallback_glyph,
        presets: entry.presets,
        file_size_bytes,
        file_version,
        is_installed: exists,
        is_pinned,
    }
}

fn scan_tools_directory(
    tools_dir: &Path,
    resources_dir: &Path,
    settings: &HubSettings,
    discovered: &mut Vec<ToolInfo>,
    seen_canonical: &mut HashSet<String>,
) {
    let Ok(read_dir) = fs::read_dir(tools_dir) else {
        return;
    };

    let mut groups: HashMap<String, Vec<PathBuf>> = HashMap::new();
    for entry in read_dir.flatten() {
        let path = entry.path();
        if !path.is_file() {
            continue;
        }
        let Some(fname) = path.file_name().and_then(|s| s.to_str()) else {
            continue;
        };
        let lower = fname.to_ascii_lowercase();
        if !lower.ends_with(".exe")
            || lower == "sysinternalssuite.exe"
            || lower == "rununpackaged.exe"
            || lower.ends_with("64a.exe")
        {
            continue;
        }
        let Some(stem) = path.file_stem().and_then(|s| s.to_str()) else {
            continue;
        };
        let canonical = canonical_tool_id(stem);
        groups
            .entry(canonical.to_ascii_lowercase())
            .or_default()
            .push(path);
    }

    let catalog = Catalog::global();

    for (lower_key, mut paths) in groups {
        if seen_canonical.contains(&lower_key) {
            continue;
        }
        paths.sort();

        let preferred = if cfg!(target_arch = "x86_64") {
            paths
                .iter()
                .find(|p| {
                    p.file_stem()
                        .and_then(|s| s.to_str())
                        .map(|s| s.ends_with("64"))
                        .unwrap_or(false)
                })
                .cloned()
                .unwrap_or_else(|| paths[0].clone())
        } else {
            paths[0].clone()
        };

        let stem = preferred
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or_default();
        let canonical_raw = canonical_tool_id(stem);

        let Some(catalog_hit) = catalog.get(canonical_raw) else {
            continue;
        };

        let canonical_id = catalog_hit.id.clone();
        let entry = catalog_hit.clone();
        let display_name = entry.display_name.clone();
        let is_gui = entry.is_gui;

        let exe_name = preferred
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or_default()
            .to_string();
        let icon_path = resolve_icon_path(resources_dir, &canonical_id, None);

        discovered.push(build_tool_info(
            canonical_id,
            display_name,
            exe_name.clone(),
            &preferred,
            exe_name,
            is_gui,
            false,
            entry,
            icon_path,
            settings,
        ));
        seen_canonical.insert(lower_key);
    }
}

fn prefer_64bit_sibling(path: &Path) -> PathBuf {
    if cfg!(target_arch = "x86_64")
        && let (Some(parent), Some(stem)) =
            (path.parent(), path.file_stem().and_then(|s| s.to_str()))
        && !stem.to_ascii_lowercase().ends_with("64")
    {
        let candidate64 = parent.join(format!("{stem}64.exe"));
        if candidate64.is_file() {
            return candidate64;
        }
    }
    path.to_path_buf()
}

pub fn canonical_tool_id(stem: &str) -> &str {
    if let Some(prefix) = stem.strip_suffix("64")
        && !prefix.is_empty()
    {
        return prefix;
    }
    stem
}

fn resolve_icon_path(resources_dir: &Path, tool_id: &str, manifest_icon_rel: Option<&str>) -> Option<String> {
    if resources_dir.is_dir() {
        if let Some(rel) = manifest_icon_rel
            && let Some(fname) = Path::new(rel).file_name().and_then(|s| s.to_str())
            && !fname.eq_ignore_ascii_case("AppIcon.png")
        {
            if let Some(stem) = Path::new(fname).file_stem().and_then(|s| s.to_str()) {
                let unplated = resources_dir.join(format!("{stem}.altform-unplated.png"));
                if unplated.is_file() {
                    return Some(unplated.to_string_lossy().into_owned());
                }
            }
            let direct = resources_dir.join(fname);
            if direct.is_file() {
                return Some(direct.to_string_lossy().into_owned());
            }
        }

        let by_id = resources_dir.join(format!("{tool_id}-AppIcon.altform-unplated.png"));
        if by_id.is_file() {
            return Some(by_id.to_string_lossy().into_owned());
        }
    }

    if let Ok(exe) = std::env::current_exe()
        && let Some(exe_dir) = exe.parent()
    {
        let cli_icon = exe_dir
            .join("Assets")
            .join("CliIcons")
            .join(format!("{}.png", tool_id.to_ascii_lowercase()));
        if cli_icon.is_file() {
            return Some(cli_icon.to_string_lossy().into_owned());
        }
    }

    None
}

pub fn is_windows_terminal_installed(is_elevated: bool) -> bool {
    find_windows_terminal_exe(is_elevated).is_some()
}

pub fn is_powertoys_installed() -> bool {
    let local = local_app_data_directory().map(|d| {
        d.join("PowerToys").join("PowerToys.exe").is_file()
    });
    let prog = program_files_directory().map(|d| {
        d.join("PowerToys").join("PowerToys.exe").is_file()
    });
    local.unwrap_or(false) || prog.unwrap_or(false)
}
