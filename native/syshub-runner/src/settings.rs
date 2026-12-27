use std::collections::BTreeMap;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use windows_sys::Win32::Storage::FileSystem::{
    FILE_FLAG_OPEN_REPARSE_POINT, MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH, MoveFileExW,
};

use crate::win32::{
    RunnerIdentity, check_existing_path_no_reparse, ensure_safe_directory,
    is_file_handle_reparse_point, is_reparse_point, to_wide,
};

static TEMP_SEQ: AtomicU64 = AtomicU64::new(1);

pub const VALID_THEMES: [&str; 3] = ["Default", "Dark", "Light"];
pub const VALID_BACKDROPS: [&str; 3] = ["MicaAlt", "Mica", "Acrylic"];

pub fn is_valid_theme(value: &str) -> bool {
    VALID_THEMES.contains(&value)
}

pub fn is_valid_backdrop(value: &str) -> bool {
    VALID_BACKDROPS.contains(&value)
}

fn default_theme() -> String {
    "Default".to_string()
}
fn default_backdrop() -> String {
    "MicaAlt".to_string()
}
fn default_true() -> bool {
    true
}
fn default_pinned() -> Vec<String> {
    vec![
        "procexp".to_string(),
        "Procmon".to_string(),
        "Autoruns".to_string(),
        "tcpview".to_string(),
        "RAMMap".to_string(),
        "ZoomIt".to_string(),
        "vmmap".to_string(),
        "Winobj".to_string(),
    ]
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HubSettings {
    #[serde(default = "default_theme", alias = "Theme")]
    pub theme: String,
    #[serde(default = "default_backdrop", alias = "Backdrop")]
    pub backdrop: String,
    #[serde(default = "default_true", alias = "AutoAcceptEula")]
    pub auto_accept_eula: bool,
    #[serde(default, alias = "DefaultRunElevated")]
    pub default_run_elevated: bool,
    #[serde(default = "default_true", alias = "PreferWindowsTerminal")]
    pub prefer_windows_terminal: bool,
    #[serde(default, alias = "MinimizeToTray")]
    pub minimize_to_tray: bool,
    #[serde(default, alias = "CustomToolsDirectory")]
    pub custom_tools_directory: String,
    #[serde(default = "default_pinned", alias = "PinnedToolIds")]
    pub pinned_tool_ids: Vec<String>,
    #[serde(default, alias = "RecentToolIds")]
    pub recent_tool_ids: Vec<String>,
    #[serde(flatten)]
    pub extra: BTreeMap<String, Value>,
}

impl Default for HubSettings {
    fn default() -> Self {
        Self {
            theme: default_theme(),
            backdrop: default_backdrop(),
            auto_accept_eula: true,
            default_run_elevated: false,
            prefer_windows_terminal: true,
            minimize_to_tray: false,
            custom_tools_directory: String::new(),
            pinned_tool_ids: default_pinned(),
            recent_tool_ids: Vec::new(),
            extra: BTreeMap::new(),
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SettingsPatch {
    #[serde(default, alias = "Theme")]
    pub theme: Option<String>,
    #[serde(default, alias = "Backdrop")]
    pub backdrop: Option<String>,
    #[serde(default, alias = "AutoAcceptEula")]
    pub auto_accept_eula: Option<bool>,
    #[serde(default, alias = "DefaultRunElevated")]
    pub default_run_elevated: Option<bool>,
    #[serde(default, alias = "PreferWindowsTerminal")]
    pub prefer_windows_terminal: Option<bool>,
    #[serde(default, alias = "MinimizeToTray")]
    pub minimize_to_tray: Option<bool>,
    #[serde(default, alias = "CustomToolsDirectory")]
    pub custom_tools_directory: Option<String>,
    #[serde(default, alias = "PinnedToolIds")]
    pub pinned_tool_ids: Option<Vec<String>>,
    #[serde(default, alias = "RecentToolIds")]
    pub recent_tool_ids: Option<Vec<String>>,
}

impl SettingsPatch {
    pub fn validate(&self) -> Result<(), String> {
        if let Some(theme) = &self.theme {
            if theme.contains('\0') {
                return Err("Field 'theme' must not contain embedded NUL bytes.".to_string());
            }
            if !is_valid_theme(theme) {
                return Err(format!(
                    "Invalid theme '{theme}' (expected Default, Dark, or Light)."
                ));
            }
        }
        if let Some(backdrop) = &self.backdrop {
            if backdrop.contains('\0') {
                return Err("Field 'backdrop' must not contain embedded NUL bytes.".to_string());
            }
            if !is_valid_backdrop(backdrop) {
                return Err(format!(
                    "Invalid backdrop '{backdrop}' (expected MicaAlt, Mica, or Acrylic)."
                ));
            }
        }
        if let Some(dir) = &self.custom_tools_directory
            && dir.contains('\0')
        {
            return Err(
                "Field 'customToolsDirectory' must not contain embedded NUL bytes.".to_string(),
            );
        }
        if let Some(pins) = &self.pinned_tool_ids
            && pins.iter().any(|s| s.contains('\0'))
        {
            return Err("Field 'pinnedToolIds' must not contain embedded NUL bytes.".to_string());
        }
        if let Some(recents) = &self.recent_tool_ids
            && recents.iter().any(|s| s.contains('\0'))
        {
            return Err("Field 'recentToolIds' must not contain embedded NUL bytes.".to_string());
        }
        Ok(())
    }
}

impl HubSettings {
    /// Defaults for a settings file that exists but cannot be used. The user may have turned
    /// automatic EULA acceptance off in it.
    fn failsafe_defaults() -> Self {
        Self {
            auto_accept_eula: false,
            ..Self::default()
        }
    }

    pub fn apply_patch(&mut self, patch: &SettingsPatch) {
        if let Some(v) = &patch.theme {
            self.theme = v.clone();
        }
        if let Some(v) = &patch.backdrop {
            self.backdrop = v.clone();
        }
        if let Some(v) = patch.auto_accept_eula {
            self.auto_accept_eula = v;
        }
        if let Some(v) = patch.default_run_elevated {
            self.default_run_elevated = v;
        }
        if let Some(v) = patch.prefer_windows_terminal {
            self.prefer_windows_terminal = v;
        }
        if let Some(v) = patch.minimize_to_tray {
            self.minimize_to_tray = v;
        }
        if let Some(v) = &patch.custom_tools_directory {
            self.custom_tools_directory = v.trim().to_string();
        }
        if let Some(v) = &patch.pinned_tool_ids {
            self.pinned_tool_ids = v.clone();
        }
        if let Some(v) = &patch.recent_tool_ids {
            self.recent_tool_ids = v.clone();
        }
    }

    pub fn is_pinned(&self, tool_id: &str) -> bool {
        self.pinned_tool_ids
            .iter()
            .any(|id| id.eq_ignore_ascii_case(tool_id))
    }

    pub fn set_pinned(&mut self, tool_id: &str, pinned: bool) {
        self.pinned_tool_ids
            .retain(|id| !id.eq_ignore_ascii_case(tool_id));
        if pinned {
            self.pinned_tool_ids.push(tool_id.to_string());
        }
    }

    pub fn record_recent(&mut self, tool_id: &str) {
        self.recent_tool_ids
            .retain(|id| !id.eq_ignore_ascii_case(tool_id));
        self.recent_tool_ids.insert(0, tool_id.to_string());
        self.recent_tool_ids.truncate(12);
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SettingsLoadState {
    Clean,
    StartupReadBlocked,
    LegacyMigrationBlocked,
}

pub struct SettingsStore {
    settings_path: PathBuf,
    legacy_path: Option<PathBuf>,
    trusted_root: Option<PathBuf>,
    require_trusted_root: bool,
    load_state: SettingsLoadState,
    current: HubSettings,
}

enum ReadSettingsError {
    Io,
    Parse,
}

impl SettingsStore {
    pub fn open(identity: &RunnerIdentity) -> Self {
        let dir = identity.app_data_dir();
        let legacy = identity
            .legacy_app_data_dir()
            .map(|d| d.join("settings.json"));
        let trusted_root = identity.app_data_base_dir();
        let mut store = Self {
            settings_path: dir.join("settings.json"),
            legacy_path: legacy,
            trusted_root,
            require_trusted_root: identity.is_elevated,
            load_state: SettingsLoadState::Clean,
            current: HubSettings::default(),
        };
        store.load_or_migrate();
        store
    }

    pub fn open_at(settings_path: PathBuf, legacy_path: Option<PathBuf>) -> Self {
        let mut store = Self {
            settings_path,
            legacy_path,
            trusted_root: None,
            require_trusted_root: false,
            load_state: SettingsLoadState::Clean,
            current: HubSettings::default(),
        };
        store.load_or_migrate();
        store
    }

    pub fn current(&self) -> &HubSettings {
        &self.current
    }

    pub fn path(&self) -> &Path {
        &self.settings_path
    }

    pub fn reload(&mut self) -> Result<HubSettings, String> {
        let Ok(trusted_root) = self.effective_trusted_root().map(|p| p.map(Path::to_path_buf))
        else {
            self.set_blocked_failsafe(SettingsLoadState::StartupReadBlocked);
            return Ok(self.current.clone());
        };
        let trusted_ref = trusted_root.as_deref();
        if check_existing_path_no_reparse(&self.settings_path, trusted_ref).is_err() {
            self.set_blocked_failsafe(SettingsLoadState::StartupReadBlocked);
            return Ok(self.current.clone());
        }
        if self.settings_path.exists() {
            match self.read_file(&self.settings_path) {
                Ok(fresh) => {
                    self.current = fresh;
                    self.load_state = SettingsLoadState::Clean;
                }
                Err(ReadSettingsError::Parse) => {
                    quarantine_corrupt(&self.settings_path, trusted_ref);
                    self.current = self.current_with_eula_off();
                    let _ = save_settings_to(&self.settings_path, trusted_ref, &self.current);
                }
                Err(ReadSettingsError::Io) => {
                    self.current = self.current_with_eula_off();
                }
            }
            return Ok(self.current.clone());
        }
        if has_quarantined_file(&self.settings_path) {
            self.current = self.current_with_eula_off();
        }
        Ok(self.current.clone())
    }

    fn effective_trusted_root(&self) -> Result<Option<&Path>, String> {
        if self.require_trusted_root && self.trusted_root.is_none() {
            return Err(
                "Refusing elevated settings access: trusted LocalAppData root could not be resolved."
                    .to_string(),
            );
        }
        Ok(self.trusted_root.as_deref())
    }

    fn set_blocked_failsafe(&mut self, state: SettingsLoadState) {
        self.current = HubSettings::failsafe_defaults();
        self.load_state = state;
    }

    fn load_or_migrate(&mut self) {
        let Ok(trusted_root) = self.effective_trusted_root() else {
            self.set_blocked_failsafe(SettingsLoadState::StartupReadBlocked);
            return;
        };

        if check_existing_path_no_reparse(&self.settings_path, trusted_root).is_err() {
            self.set_blocked_failsafe(SettingsLoadState::StartupReadBlocked);
            return;
        }
        if let Some(parent) = self.settings_path.parent()
            && ensure_safe_directory(parent, trusted_root).is_err()
        {
            self.set_blocked_failsafe(SettingsLoadState::StartupReadBlocked);
            return;
        }

        if self.settings_path.exists() {
            match self.read_file(&self.settings_path) {
                Ok(s) => {
                    self.current = s;
                    return;
                }
                Err(ReadSettingsError::Parse) => {
                    quarantine_corrupt(&self.settings_path, trusted_root);
                    self.current = HubSettings::failsafe_defaults();
                    let _ = self.save();
                    return;
                }
                Err(ReadSettingsError::Io) => {
                    self.set_blocked_failsafe(SettingsLoadState::StartupReadBlocked);
                    return;
                }
            }
        }

        // The quarantined file may have said `false`, so this is not a first start.
        if has_quarantined_file(&self.settings_path) {
            self.current = HubSettings::failsafe_defaults();
            let _ = self.save();
            return;
        }

        if let Some(legacy) = &self.legacy_path {
            if check_existing_path_no_reparse(legacy, trusted_root).is_err() {
                self.set_blocked_failsafe(SettingsLoadState::LegacyMigrationBlocked);
                return;
            }
            if legacy.exists() {
                match self.read_file(legacy) {
                    Ok(migrated) => {
                        self.current = migrated;
                        let _ = self.save();
                        return;
                    }
                    Err(ReadSettingsError::Io) => {
                        self.set_blocked_failsafe(SettingsLoadState::LegacyMigrationBlocked);
                        return;
                    }
                    Err(ReadSettingsError::Parse) => {
                        self.current = HubSettings::failsafe_defaults();
                        let _ = self.save();
                        return;
                    }
                }
            }
        }

        self.current = HubSettings::default();
        let _ = self.save();
    }

    fn read_file(&self, path: &Path) -> Result<HubSettings, ReadSettingsError> {
        let trusted_root = self
            .effective_trusted_root()
            .map_err(|_| ReadSettingsError::Io)?;
        check_existing_path_no_reparse(path, trusted_root).map_err(|_| ReadSettingsError::Io)?;
        let bytes = fs::read(path).map_err(|_| ReadSettingsError::Io)?;
        let raw = String::from_utf8(bytes).map_err(|_| ReadSettingsError::Parse)?;
        let trimmed = raw.strip_prefix('\u{FEFF}').unwrap_or(&raw);
        parse_settings_lenient(trimmed).map_err(|_| ReadSettingsError::Parse)
    }

    pub fn patch(&mut self, patch: &SettingsPatch) -> Result<HubSettings, String> {
        patch.validate()?;
        let trusted_root = self.effective_trusted_root()?;
        let mut candidate = self.load_fresh_or_current(trusted_root)?;
        candidate.apply_patch(patch);
        save_settings_to(&self.settings_path, trusted_root, &candidate)?;
        self.current = candidate;
        self.load_state = SettingsLoadState::Clean;
        Ok(self.current.clone())
    }

    pub fn set_pinned(&mut self, tool_id: &str, pinned: bool) -> Result<HubSettings, String> {
        if tool_id.contains('\0') {
            return Err("Field 'toolId' must not contain embedded NUL bytes.".to_string());
        }
        let trusted_root = self.effective_trusted_root()?;
        let mut candidate = self.load_fresh_or_current(trusted_root)?;
        candidate.set_pinned(tool_id, pinned);
        save_settings_to(&self.settings_path, trusted_root, &candidate)?;
        self.current = candidate;
        self.load_state = SettingsLoadState::Clean;
        Ok(self.current.clone())
    }

    pub fn record_recent(&mut self, tool_id: &str) -> Result<HubSettings, String> {
        if tool_id.contains('\0') {
            return Err("Field 'toolId' must not contain embedded NUL bytes.".to_string());
        }
        let trusted_root = self.effective_trusted_root()?;
        let mut candidate = self.load_fresh_or_current(trusted_root)?;
        candidate.record_recent(tool_id);
        save_settings_to(&self.settings_path, trusted_root, &candidate)?;
        self.current = candidate;
        self.load_state = SettingsLoadState::Clean;
        Ok(self.current.clone())
    }

    fn load_fresh_or_current(&self, trusted_root: Option<&Path>) -> Result<HubSettings, String> {
        if self.settings_path.exists() {
            return match self.read_file(&self.settings_path) {
                Ok(fresh) => Ok(fresh),
                Err(ReadSettingsError::Parse) => {
                    quarantine_corrupt(&self.settings_path, trusted_root);
                    Ok(self.current_with_eula_off())
                }
                Err(ReadSettingsError::Io) => Err(
                    "Cannot read settings.json (file is locked or inaccessible); refusing to overwrite."
                        .to_string(),
                ),
            };
        }

        if has_quarantined_file(&self.settings_path) {
            return Ok(self.current_with_eula_off());
        }

        if self.load_state == SettingsLoadState::LegacyMigrationBlocked {
            if let Some(legacy) = self.legacy_path.as_deref()
                && legacy.exists()
            {
                return match self.read_file(legacy) {
                    Ok(migrated) => Ok(migrated),
                    Err(ReadSettingsError::Io) => Err(
                        "Cannot migrate legacy settings.json (file is locked or inaccessible); refusing to overwrite with defaults."
                            .to_string(),
                    ),
                    Err(ReadSettingsError::Parse) => Ok(HubSettings::failsafe_defaults()),
                };
            }
            return Ok(HubSettings::failsafe_defaults());
        }

        Ok(self.current.clone())
    }

    fn current_with_eula_off(&self) -> HubSettings {
        HubSettings {
            auto_accept_eula: false,
            ..self.current.clone()
        }
    }

    pub fn save(&self) -> Result<(), String> {
        if self.load_state != SettingsLoadState::Clean {
            return Err(
                "Refusing to overwrite settings.json while initial settings read or legacy migration is blocked."
                    .to_string(),
            );
        }
        let trusted_root = self.effective_trusted_root()?;
        save_settings_to(&self.settings_path, trusted_root, &self.current)
    }
}

fn save_settings_to(
    path: &Path,
    trusted_root: Option<&Path>,
    settings: &HubSettings,
) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        ensure_safe_directory(parent, trusted_root)?;
    }
    check_existing_path_no_reparse(path, trusted_root)?;
    let json = serde_json::to_string_pretty(settings).map_err(|e| e.to_string())?;
    atomic_write(path, trusted_root, json.as_bytes())
}

fn parse_settings_lenient(raw: &str) -> Result<HubSettings, ()> {
    let val: Value = serde_json::from_str(raw).map_err(|_| ())?;
    let Value::Object(mut map) = val else {
        return Err(());
    };

    let take_string = |v: Option<Value>, fallback: fn() -> String| match v {
        Some(Value::String(s)) => s,
        _ => fallback(),
    };

    let take_bool = |v: Option<Value>, fallback: bool| match v {
        Some(Value::Bool(b)) => b,
        _ => fallback,
    };

    let take_string_vec = |v: Option<Value>, fallback: fn() -> Vec<String>| match v {
        Some(Value::Array(items)) => items
            .into_iter()
            .filter_map(|item| match item {
                Value::String(s) if !s.contains('\0') => Some(s),
                _ => None,
            })
            .collect(),
        _ => fallback(),
    };

    let raw_theme = take_string(take_field(&mut map, "theme"), default_theme);
    let theme = if is_valid_theme(&raw_theme) {
        raw_theme
    } else {
        default_theme()
    };
    let raw_backdrop = take_string(take_field(&mut map, "backdrop"), default_backdrop);
    let backdrop = if is_valid_backdrop(&raw_backdrop) {
        raw_backdrop
    } else {
        default_backdrop()
    };
    // Any other value may be a hand edit that meant `false`, such as `"false"` or `0`.
    let auto_accept_eula =
        take_field(&mut map, "autoAcceptEula").is_none_or(|v| v == Value::Bool(true));
    let default_run_elevated = take_bool(take_field(&mut map, "defaultRunElevated"), false);
    let prefer_windows_terminal = take_bool(take_field(&mut map, "preferWindowsTerminal"), true);
    let minimize_to_tray = take_bool(take_field(&mut map, "minimizeToTray"), false);
    let raw_custom_dir = take_string(take_field(&mut map, "customToolsDirectory"), String::new);
    let custom_tools_directory = if raw_custom_dir.contains('\0') {
        String::new()
    } else {
        raw_custom_dir
    };
    let pinned_tool_ids = take_string_vec(take_field(&mut map, "pinnedToolIds"), default_pinned);
    let recent_tool_ids = take_string_vec(take_field(&mut map, "recentToolIds"), Vec::new);

    let extra: BTreeMap<String, Value> = map.into_iter().collect();

    Ok(HubSettings {
        theme,
        backdrop,
        auto_accept_eula,
        default_run_elevated,
        prefer_windows_terminal,
        minimize_to_tray,
        custom_tools_directory,
        pinned_tool_ids,
        recent_tool_ids,
        extra,
    })
}

/// The exact key wins. Between other spellings, a value that is not `true` wins, so that a typed
/// `false` counts. All of them leave `map`, because the UI ignores letter case and could show the
/// value of a spelling that stayed in `extra` instead of the one in use.
fn take_field(map: &mut serde_json::Map<String, Value>, key: &str) -> Option<Value> {
    let exact = map.remove(key);
    let mut variant = None;
    map.retain(|name, value| {
        let is_variant = name.eq_ignore_ascii_case(key);
        if is_variant && variant.as_ref().is_none_or(|v| *v == Value::Bool(true)) {
            variant = Some(value.take());
        }
        !is_variant
    });
    exact.or(variant)
}

fn quarantine_path(settings_path: &Path) -> PathBuf {
    settings_path.with_extension("json.bad")
}

/// `exists` alone misses a link whose target is gone.
fn has_quarantined_file(settings_path: &Path) -> bool {
    let bad_path = quarantine_path(settings_path);
    bad_path.exists() || is_reparse_point(&bad_path)
}

fn quarantine_corrupt(path: &Path, trusted_root: Option<&Path>) {
    if check_existing_path_no_reparse(path, trusted_root).is_err() {
        return;
    }
    let bad_path = quarantine_path(path);
    let target = if !bad_path.exists() && !is_reparse_point(&bad_path) {
        bad_path
    } else {
        loop {
            let seq = TEMP_SEQ.fetch_add(1, Ordering::Relaxed);
            let candidate = path.with_extension(format!("json.{seq}.bad"));
            if !candidate.exists() && !is_reparse_point(&candidate) {
                break candidate;
            }
        }
    };
    if check_existing_path_no_reparse(&target, trusted_root).is_err() {
        return;
    }
    let _ = fs::rename(path, target);
}

fn atomic_write(dest: &Path, trusted_root: Option<&Path>, bytes: &[u8]) -> Result<(), String> {
    let parent = dest.parent().ok_or_else(|| "Missing parent dir".to_string())?;
    ensure_safe_directory(parent, trusted_root)?;
    check_existing_path_no_reparse(dest, trusted_root)?;

    let seq = TEMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let tmp = parent.join(format!(
        ".{}.tmp.{pid}.{seq}",
        dest.file_name().and_then(|n| n.to_str()).unwrap_or("file")
    ));
    if is_reparse_point(&tmp) {
        return Err(format!(
            "Refusing to write temp file through reparse point '{}'.",
            tmp.display()
        ));
    }

    let write_res = (|| -> Result<(), String> {
        let mut f = OpenOptions::new()
            .write(true)
            .create_new(true)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
            .open(&tmp)
            .map_err(|e| format!("create temp file: {e}"))?;
        if is_file_handle_reparse_point(&f) {
            return Err("Temp file handle unexpectedly resolved to a reparse point.".to_string());
        }
        f.write_all(bytes)
            .map_err(|e| format!("write temp file: {e}"))?;
        f.sync_all().map_err(|e| format!("sync temp file: {e}"))?;
        Ok(())
    })();
    if let Err(err) = write_res {
        let _ = fs::remove_file(&tmp);
        return Err(err);
    }

    if let Err(err) = check_existing_path_no_reparse(dest, trusted_root) {
        let _ = fs::remove_file(&tmp);
        return Err(err);
    }

    let src_w = to_wide(tmp.as_os_str());
    let dst_w = to_wide(dest.as_os_str());
    let ok = unsafe {
        MoveFileExW(
            src_w.as_ptr(),
            dst_w.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    };
    if ok == 0 {
        let err = unsafe { windows_sys::Win32::Foundation::GetLastError() };
        let _ = fs::remove_file(&tmp);
        return Err(format!("MoveFileExW failed (err={err})"));
    }
    Ok(())
}
