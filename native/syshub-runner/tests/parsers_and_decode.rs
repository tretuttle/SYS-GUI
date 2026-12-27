use std::collections::HashMap;
use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::Ordering;
use std::sync::{Mutex, MutexGuard, mpsc};
use std::time::Duration;

use serde::Serialize;
use serde_json::{Value, json};
use windows_sys::Win32::Foundation::HWND;
use windows_sys::Win32::UI::WindowsAndMessaging::{IsWindow, SendMessageW, WM_CLOSE};

use syshub_runner::acquire::{
    AcquireCliAction, AcquireEdition, InstalledEdition, did_attempt_succeed, find_winget_exe_in,
    is_winget_already_up_to_date, parse_acquire_cli_args, plan_acquire_attempts,
};
use syshub_runner::catalog::{Catalog, CategoryMeta, CommandPreset};
use syshub_runner::core::{build_pinned_menu, encode_event_frame, encode_settings_changed};
use syshub_runner::decode::{
    StreamDecoder, decode_bytes, decode_bytes_with_oem_codepage, looks_like_utf16_le,
};
use syshub_runner::discovery::{
    DiscoveryEnvironment, DiscoverySnapshot, SuiteInstallInfo, ToolInfo, canonical_tool_id,
    compare_package_versions, discover, discover_in_env, is_strictly_inside_windowsapps,
};
use syshub_runner::inspect::{
    InspectFacet, InspectTarget, InspectToolsConfig, MAX_HANDLE_ROWS, ParsedDlls, ParsedHandles,
    ProcessClass, build_inspect_cli_commands, classify_process, parse_handle_csv,
    parse_inspect_facets, parse_listdlls_output, parse_sigcheck_csv, resolve_listdlls_no_match,
    run_process_inspect,
};
use syshub_runner::win32::{SnapshotProcess, select_tree_descendants};
use syshub_runner::launch::{
    LaunchError, build_arguments, escape_wt_semicolons, find_windows_terminal_exe_in,
    format_cmd_exe_invocation, format_wt_terminal_parameters, has_help_token,
    prepare_shell_open_named, prepare_tool_launch_by_rule, prepare_tool_launch_with_retry,
    resolve_cmd_exe, resolve_explorer_exe,
};
use syshub_runner::monitor::{ProcessMetricsState, eula_registry_aliases};
use syshub_runner::parse::{
    EndpointRow, HardwareInfo, PsListStat, PsListTreeRow, parse_psinfo, parse_pslist_stats,
    parse_pslist_tree, parse_sysinternals_duration_secs, parse_tcpvcon_csv,
};
use syshub_runner::protocol::{
    AcquireExitEvent, AcquireOutputEvent, AppQuittingEvent, EventEnvelope,
    MAX_OUTBOUND_FRAME_BYTES, MemoryBarEntry, MonitorEndpointsEvent, MonitorProcessesEvent,
    MonitorStatusEvent, MonitorStatusSection, MonitorStatusState, ProcessMonitorRow, RunExitEvent,
    RunOutputEvent, ToolLaunchedEvent, UiActivateEvent, encode_event,
};
use syshub_runner::settings::{HubSettings, SettingsPatch, SettingsStore};
use syshub_runner::supervise::{
    SystemEnvValues, elevated_environment_block_with_system, elevated_environment_pairs_with_system,
};
use syshub_runner::tray::{TrayEvent, TrayHost, build_info_notify_icon_data};
use syshub_runner::trust::{Elevation, TOOLS, TrustRule, resolve_links};
use syshub_runner::win32::{
    append_safe_log_line, is_self_or_ancestor_in_parent_map, is_self_or_ancestor_pid_of_any,
    local_app_data_directory, program_files_directory, program_files_x86_directory,
    system_directory, windows_directory,
};

static ENV_LOCK: Mutex<()> = Mutex::new(());

fn rule_with_roots(program_files: Option<&Path>, program_files_x86: Option<&Path>) -> TrustRule {
    let long = |path: &Path| resolve_links(path).expect("folder");
    TrustRule::new(
        program_files.map(long),
        program_files_x86.map(long),
        Box::new(|_| Ok(false)),
        Box::new(|_| Ok(true)),
    )
}

const ELEVATED_TEST_SWITCH: (&str, Option<&std::ffi::OsStr>) =
    ("SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR", None);

struct EnvGuard {
    _lock: MutexGuard<'static, ()>,
    saved: Vec<(&'static str, Option<OsString>)>,
}

impl EnvGuard {
    fn set(pairs: &[(&'static str, Option<&std::ffi::OsStr>)]) -> Self {
        let lock = ENV_LOCK.lock().unwrap_or_else(|p| p.into_inner());
        let mut saved = Vec::with_capacity(pairs.len());
        for &(key, val) in pairs {
            saved.push((key, std::env::var_os(key)));
            unsafe {
                match val {
                    Some(v) => std::env::set_var(key, v),
                    None => std::env::remove_var(key),
                }
            }
        }
        Self { _lock: lock, saved }
    }
}

impl Drop for EnvGuard {
    fn drop(&mut self) {
        for (key, prev) in self.saved.drain(..).rev() {
            unsafe {
                match prev {
                    Some(v) => std::env::set_var(key, v),
                    None => std::env::remove_var(key),
                }
            }
        }
    }
}

fn fixture_bytes(name: &str) -> Vec<u8> {
    let path = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
        .join("tests")
        .join("fixtures")
        .join(name);
    fs::read(&path).unwrap_or_else(|e| panic!("failed to read fixture {}: {e}", path.display()))
}

#[test]
fn embedded_catalog_has_all_entries_and_no_hardcoded_store_path() {
    let cat = Catalog::global();
    assert_eq!(cat.entries.len(), 78, "expected 78 catalog entries");
    let gui_count = cat.entries.iter().filter(|e| e.is_gui).count();
    assert_eq!(gui_count, 26, "expected 26 GUI entries");
    assert_eq!(cat.categories.len(), 6);

    let rdcman = cat.get("RDCMan").expect("RDCMan entry missing");
    assert!(rdcman.skip_eula, "RDCMan must set skipEula=true");
    let procmonc = cat.get("procmonc").expect("procmonc entry missing");
    assert!(procmonc.skip_eula, "procmonc takes --accept-eula, not -accepteula");

    let strings = cat.get("strings").expect("strings entry missing");
    assert!(
        strings
            .presets
            .iter()
            .any(|p| p.arguments.contains("%SystemRoot%\\System32\\notepad.exe")),
        "strings preset must reference %SystemRoot%\\System32\\notepad.exe"
    );
    for entry in &cat.entries {
        for p in &entry.presets {
            assert!(
                !p.arguments.contains("2026.12.0.0"),
                "hardcoded Store version path leaked in {}",
                entry.id
            );
        }
    }

    let ru = cat.get("ru").expect("ru missing");
    assert_eq!(ru.presets[0].arguments, r"-l 1 HKCU\Software");
    assert!(
        !ru.presets[0].arguments.contains("-q"),
        "ru preset must not pass invalid -q flag"
    );

    let psservice = cat.get("PsService").expect("PsService missing");
    assert_eq!(psservice.presets[0].arguments, "query -s active");
    assert_eq!(psservice.presets[1].arguments, "query -s all");

    let contig = cat.get("Contig").expect("Contig missing");
    assert!(
        contig.requires_admin_recommended,
        "Contig must set requiresAdminRecommended=true"
    );

    let du = cat.get("du").expect("du missing");
    assert!(
        du.presets
            .iter()
            .filter(|p| p.arguments.contains("%USERPROFILE%") || p.arguments.contains("%TEMP%"))
            .all(|p| p.label.to_ascii_lowercase().contains("(slow)")),
        "du user/temp presets must note (slow) in label"
    );

    let livekd = cat.get("livekd").expect("livekd missing");
    assert!(livekd.requires_admin_recommended);
    assert!(
        livekd.presets[0].label.contains("Admin")
            || livekd.presets[0].description.contains("Administrator"),
        "livekd -? preset must note admin requirement"
    );

    let procdump = cat.get("procdump").expect("procdump missing");
    assert_eq!(procdump.presets[1].label, "Command Examples (-? -e)");
    assert_eq!(
        procdump.presets[1].description,
        "Display example ProcDump command lines"
    );
    let accesschk = cat.get("accesschk").expect("accesschk missing");
    assert_eq!(accesschk.presets[0].arguments, "-nobanner -c wuauserv");
    assert_eq!(
        accesschk.presets[1].arguments,
        "-nobanner -d \"%USERPROFILE%\""
    );
    let pipelist = cat.get("pipelist").expect("pipelist missing");
    assert_eq!(pipelist.presets[0].arguments, "");
}

#[test]
fn fixture_pslist_parses_exact_count_and_fields() {
    let raw = fixture_bytes("pslist.bin");
    let text = decode_bytes(&raw);
    assert!(text.contains("Process information for CONTOSO-LAB:"));

    let stats = parse_pslist_stats(&text);
    assert_eq!(stats.len(), 407, "expected exact 407 rows in pslist.bin");

    let idle = stats.get(&0).expect("Idle PID 0 missing");
    assert_eq!(idle.name, "Idle");
    assert!(idle.cpu_seconds > 1_000_000.0);

    let sys = stats.get(&4).expect("System PID 4 missing");
    assert_eq!(sys.name, "System");
    assert!(sys.elapsed_seconds > 3600.0);

    assert!(
        stats.values().any(|s| s.name == "Memory Compression"),
        "expected Memory Compression"
    );
    assert!(
        stats.values().any(|s| s.name == "Fabrikam Editor (Preview)"),
        "expected Fabrikam Editor (Preview)"
    );

    let wide_handles = &stats[&3052];
    assert_eq!(wide_handles.name, "litware-indexer");
    assert_eq!(wide_handles.handles, 12_480);
    assert_eq!(wide_handles.private_kb, 188_324);
    let wide_private = &stats[&2756];
    assert_eq!(wide_private.name, "northwind-db");
    assert_eq!(wide_private.private_kb, 2_406_112);
    assert_eq!(wide_private.cpu_time, "1:05:04.110");
    let wide_name = &stats[&14292];
    assert_eq!(wide_name.name, "graphic-design-inst.preview-x64");
    assert_eq!((wide_name.priority, wide_name.threads), (8, 15));
}

#[test]
fn fixture_pslist_tree_preserves_exact_count_and_depths() {
    let raw = fixture_bytes("pslist_tree.bin");
    let text = decode_bytes(&raw);
    assert!(text.contains("Process information for CONTOSO-LAB:"));

    let rows = parse_pslist_tree(&text);
    assert_eq!(
        rows.len(),
        407,
        "expected exact 407 rows in pslist_tree.bin"
    );

    let depth0 = rows.iter().filter(|r| r.depth == 0).count();
    let depth1 = rows.iter().filter(|r| r.depth == 1).count();
    let depth2_plus = rows.iter().filter(|r| r.depth >= 2).count();
    assert!(depth0 >= 5, "expected multiple root processes");
    assert!(depth1 >= 5, "expected depth-1 children");
    assert!(depth2_plus >= 20, "expected depth>=2 descendants");

    let sys = rows.iter().find(|r| r.pid == 4).expect("System PID 4 missing");
    assert_eq!(sys.parent_pid, Some(0));
    assert_eq!(sys.depth, 1);

    let services = rows
        .iter()
        .find(|r| r.name.eq_ignore_ascii_case("services"))
        .expect("services missing");
    let wininit = rows
        .iter()
        .find(|r| r.name.eq_ignore_ascii_case("wininit"))
        .expect("wininit missing");
    assert_eq!(services.parent_pid, Some(wininit.pid));
    assert_eq!(services.depth, wininit.depth + 1);

    let database = rows.iter().find(|r| r.pid == 2756).expect("PID 2756 missing");
    assert_eq!(database.name, "northwind-db");
    assert_eq!(database.parent_pid, Some(services.pid));
    assert_eq!(database.virtual_kb, 2_149_917_903);
    assert_eq!(database.working_set_kb, 4_838_333);
    assert_eq!(rows.iter().map(|r| r.depth).max(), Some(9));
}

#[test]
fn pslist_parsers_preserve_consecutive_spaces_in_process_names() {
    let stats_text = concat!(
        "Name                Pid Pri Thd  Hnd   Priv        CPU Time    Elapsed Time\n",
        "My  App             100   8   4  120   2048     0:00:01.500     1:00:00.000\n",
        "Three   Spaces  B   200   8   2   50   1024     0:00:00.250     0:05:00.000\n",
    );
    let stats = parse_pslist_stats(stats_text);
    assert_eq!(stats[&100].name, "My  App");
    assert_eq!(stats[&200].name, "Three   Spaces  B");

    let tree_text = concat!(
        "Name                             Pid Pri Thd  Hnd      VM      WS    Priv\n",
        "System                             4   8 100 1000   15328   10664      88\n",
        "  My  App                        100   8   4  120   32000    8192    2048\n",
        "    Three   Spaces  B            200   8   2   50   16000    4096    1024\n",
    );
    let tree = parse_pslist_tree(tree_text);
    assert_eq!(tree[1].name, "My  App");
    assert_eq!(tree[1].depth, 1);
    assert_eq!(tree[1].parent_pid, Some(4));
    assert_eq!(tree[2].name, "Three   Spaces  B");
    assert_eq!(tree[2].depth, 2);
    assert_eq!(tree[2].parent_pid, Some(100));
}

#[test]
fn fixture_tcpvcon_includes_ipv6_and_aggregates_exact_counts() {
    let raw = fixture_bytes("tcpvcon.bin");
    let text = decode_bytes(&raw);

    let parsed = parse_tcpvcon_csv(&text);
    assert_eq!(parsed.total_raw_rows, 249);
    assert_eq!(parsed.ipv4_raw_rows, 201);
    assert_eq!(parsed.ipv6_raw_rows, 48);
    assert_eq!(
        parsed.rows.len(),
        146,
        "expected exact 146 aggregated endpoint rows"
    );

    let sum_counts: usize = parsed.rows.iter().map(|r| r.count as usize).sum();
    assert_eq!(
        sum_counts, 249,
        "sum of aggregated counts must equal 249 raw rows"
    );
    assert!(parsed.rows.iter().any(|r| r.protocol == "TCPV6"));
    assert!(parsed.rows.iter().any(|r| r.protocol == "UDPV6"));
    assert!(parsed.rows.iter().any(|r| r.count > 1));
}

#[test]
fn fixture_psinfo_utf16_no_bom_parses_memory_and_cores() {
    let raw = fixture_bytes("psinfo_utf16.bin");
    assert_eq!(&raw[..4], &[b'S', 0, b'y', 0]);
    assert!(looks_like_utf16_le(&raw));

    let text = decode_bytes(&raw);
    assert!(text.contains("System information for \\\\CONTOSO-LAB:"));
    assert!(text.contains("Registered owner:          Contoso User"));

    let hw = parse_psinfo(&text);
    assert_eq!(hw.physical_memory_mb, Some(32468));
    assert_eq!(hw.physical_memory_gb, Some(31.7));
    assert_eq!(hw.logical_cores, Some(12));
    assert_eq!(hw.processor_model, "Contoso C9 1200X 12-Core Processor");
}

#[test]
fn non_ascii_exe_name_and_catalog_filter_do_not_panic() {
    assert_eq!(canonical_tool_id("ツール"), "ツール");
    assert_eq!(canonical_tool_id("ツール64"), "ツール");
    assert_eq!(canonical_tool_id("64"), "64");
    assert_eq!(canonical_tool_id("procexp64"), "procexp");

    let dir = std::env::temp_dir().join(format!("syshub-nonascii-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();

    fs::write(dir.join("ツール.exe"), b"MZ").unwrap();
    fs::write(dir.join("random_unrelated.exe"), b"MZ").unwrap();
    fs::write(dir.join("pslist64.exe"), b"MZ").unwrap();

    let settings = HubSettings {
        custom_tools_directory: dir.to_string_lossy().into_owned(),
        ..Default::default()
    };

    let snap = discover(&settings, false);
    assert_eq!(snap.tools.len(), 1, "only known catalog tool pslist should be imported");
    assert_eq!(snap.tools[0].id, "pslist");
    assert_eq!(snap.tools[0].executable_name, "pslist64.exe");

    let cleared = EnvGuard::set(&[ELEVATED_TEST_SWITCH]);
    let elev_snap = discover(&settings, true);
    drop(cleared);
    assert_ne!(
        elev_snap.install_info.tools_directory,
        dir.to_string_lossy(),
        "elevated Runner must ignore customToolsDirectory"
    );

    let lock_patch_path = dir.join("lock_patch.json");
    fs::write(&lock_patch_path, r#"{"theme":"Dark"}"#).unwrap();
    let mut lock_patch_store = SettingsStore::open_at(lock_patch_path.clone(), None);
    {
        use std::os::windows::fs::OpenOptionsExt;
        let _exclusive = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&lock_patch_path)
            .unwrap();
        let locked_err = lock_patch_store.patch(&SettingsPatch {
            theme: Some("Light".to_string()),
            ..Default::default()
        });
        assert!(
            locked_err.is_err(),
            "patch() on a locked settings.json must fail instead of overwriting with stale state"
        );
    }
    assert_eq!(lock_patch_store.current().theme, "Dark");

    let ext_corrupt_path = dir.join("ext_corrupt.json");
    fs::write(&ext_corrupt_path, r#"{"theme":"Dark"}"#).unwrap();
    let mut ext_corrupt_store = SettingsStore::open_at(ext_corrupt_path.clone(), None);
    fs::write(&ext_corrupt_path, "{ externally corrupted !!!").unwrap();
    let recovered_patch = ext_corrupt_store
        .patch(&SettingsPatch {
            theme: Some("Light".to_string()),
            ..Default::default()
        })
        .expect("patch after external corruption should quarantine and save");
    assert_eq!(recovered_patch.theme, "Light");
    assert!(
        ext_corrupt_path.with_extension("json.bad").is_file(),
        "externally corrupted settings.json must be quarantined to .json.bad before patch overwrites it"
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn elevated_discovery_rejects_all_user_writable_locations_and_allows_admin_fixed_dir() {
    struct TempDirGuard(PathBuf);
    impl Drop for TempDirGuard {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    let cleared = EnvGuard::set(&[ELEVATED_TEST_SWITCH]);
    let root = std::env::temp_dir().join(format!("syshub-elev-disc-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    fs::create_dir_all(&root).unwrap();
    let _guard = TempDirGuard(root.clone());

    let custom_dir = root.join("custom");
    let local_app_data = root.join("localappdata");
    let winget_pkg = local_app_data
        .join("Microsoft")
        .join("WinGet")
        .join("Packages")
        .join("Microsoft.Sysinternals.Suite_test");
    let user_profile = root.join("profile");
    let user_sysinternals = user_profile.join("Sysinternals");
    let fixed_root = root.join("c_sysinternals");
    let path_dir = root.join("user_path");
    let program_files = root.join("program_files");
    let program_files_x86 = root.join("program_files_x86");

    for dir in [
        &custom_dir,
        &winget_pkg,
        &user_sysinternals,
        &fixed_root,
        &path_dir,
    ] {
        fs::create_dir_all(dir).unwrap();
        fs::write(dir.join("procexp64.exe"), b"MZ").unwrap();
    }
    fs::create_dir_all(&program_files).unwrap();
    fs::create_dir_all(&program_files_x86).unwrap();

    let empty_env = DiscoveryEnvironment {
        program_files: Some(program_files.clone()),
        program_files_x86: Some(program_files_x86.clone()),
        local_app_data: None,
        user_profile: None,
        path_var: None,
        fixed_root_dirs: Vec::new(),
        probe_appmodel_store: false,
    };

    let custom_settings = HubSettings {
        custom_tools_directory: custom_dir.to_string_lossy().into_owned(),
        ..Default::default()
    };
    let unelev_custom = discover_in_env(&custom_settings, false, &empty_env);
    assert!(unelev_custom.install_info.is_found);
    assert_eq!(
        unelev_custom.install_info.tools_directory,
        custom_dir.to_string_lossy()
    );

    let winget_env = DiscoveryEnvironment {
        local_app_data: Some(local_app_data.clone()),
        ..empty_env.clone()
    };
    let unelev_winget = discover_in_env(&HubSettings::default(), false, &winget_env);
    assert!(unelev_winget.install_info.is_found);
    assert!(unelev_winget.install_info.is_winget_portable);

    let profile_env = DiscoveryEnvironment {
        user_profile: Some(user_profile.clone()),
        ..empty_env.clone()
    };
    let unelev_profile = discover_in_env(&HubSettings::default(), false, &profile_env);
    assert!(unelev_profile.install_info.is_found);
    assert_eq!(
        unelev_profile.install_info.tools_directory,
        user_sysinternals.to_string_lossy()
    );

    let path_env = DiscoveryEnvironment {
        path_var: Some(path_dir.as_os_str().to_os_string()),
        ..empty_env.clone()
    };
    let unelev_path = discover_in_env(&HubSettings::default(), false, &path_env);
    assert!(unelev_path.install_info.is_found);
    assert_eq!(
        unelev_path.install_info.tools_directory,
        path_dir.to_string_lossy()
    );

    let all_user_writable_env = DiscoveryEnvironment {
        program_files: Some(program_files.clone()),
        program_files_x86: Some(program_files_x86.clone()),
        local_app_data: Some(local_app_data),
        user_profile: Some(user_profile),
        path_var: Some(path_dir.as_os_str().to_os_string()),
        fixed_root_dirs: vec![fixed_root],
        probe_appmodel_store: false,
    };
    let elev_rejected = discover_in_env(&custom_settings, true, &all_user_writable_env);
    assert!(
        !elev_rejected.install_info.is_found,
        "elevated discovery must reject customToolsDirectory, WinGet portable, USERPROFILE, fixed local roots, and PATH"
    );
    assert!(elev_rejected.tools.is_empty());

    let admin_dir = program_files.join("Sysinternals");
    fs::create_dir_all(&admin_dir).unwrap();
    fs::write(admin_dir.join("procexp64.exe"), b"MZ").unwrap();

    let elev_admin = discover_in_env(&custom_settings, true, &all_user_writable_env);
    assert!(elev_admin.install_info.is_found);
    assert_eq!(
        elev_admin.install_info.tools_directory,
        admin_dir.to_string_lossy()
    );
    assert_eq!(elev_admin.tools.len(), 1);
    assert_eq!(elev_admin.tools[0].id, "procexp");

    drop(cleared);
    #[cfg(feature = "test-elevated-custom-dir")]
    {
        let _env_guard = EnvGuard::set(&[(
            "SYSHUB_TEST_ALLOW_ELEVATED_CUSTOM_DIR",
            Some(std::ffi::OsStr::new("1")),
        )]);
        let opt_in = discover_in_env(&custom_settings, true, &all_user_writable_env);
        assert!(opt_in.install_info.is_found);
        assert_eq!(
            opt_in.install_info.tools_directory,
            custom_dir.to_string_lossy()
        );
    }
}

#[test]
fn parser_edge_cases_commas_spaces_parens_and_truncated_lines() {
    let tricky_csv = "\
TCP,Acme, Corp (x64).exe,4242,ESTABLISHED,192.0.2.10,203.0.113.5\r\n\
TCP,Acme, Corp (x64).exe,4242,ESTABLISHED,192.0.2.10,203.0.113.5\r\n\
TCPV6,\"Quoted, App (Beta).exe\",9001,LISTENING,[::],[::]\r\n\
UDPV6,svchost.exe,100,*,[fe80::1],*\r\n\
TCP,truncated_row,123\r\n\
GARBAGE,foo,1,2,3,4\r\n\
TCP,badpid.exe,notapid,LISTENING,0.0.0.0,0.0.0.0\r\n";

    let parsed = parse_tcpvcon_csv(tricky_csv);
    assert_eq!(parsed.total_raw_rows, 4);
    assert_eq!(parsed.ipv4_raw_rows, 2);
    assert_eq!(parsed.ipv6_raw_rows, 2);
    assert_eq!(parsed.rows.len(), 3);

    let acme = &parsed.rows[0];
    assert_eq!(acme.process_name, "Acme, Corp (x64).exe");
    assert_eq!(acme.pid, 4242);
    assert_eq!(acme.count, 2);

    let quoted = &parsed.rows[1];
    assert_eq!(quoted.protocol, "TCPV6");
    assert_eq!(quoted.process_name, "Quoted, App (Beta).exe");
    assert_eq!(quoted.pid, 9001);

    let udp6 = &parsed.rows[2];
    assert_eq!(udp6.protocol, "UDPV6");
    assert_eq!(udp6.state, "UDP");

    let bad_pslist = "\
Name                Pid Pri Thd  Hnd   Priv        CPU Time    Elapsed Time\r\n\
BadTruncated       1234   8\r\n\
LocaleComma        1235   8   1    1    100   1,000:00:00.000     0:01:00.000\r\n\
My App (v2, x64)   5555   8  12  100   4096     0:00:12.500     0:05:00.000\r\n";
    let stats = parse_pslist_stats(bad_pslist);
    assert_eq!(stats.len(), 1);
    let app = stats.get(&5555).expect("My App parsed");
    assert_eq!(app.name, "My App (v2, x64)");
    assert!((app.cpu_seconds - 12.5).abs() < 1e-6);

    assert!(parse_sysinternals_duration_secs("1,234:00:00.000").is_none());
    assert!(parse_sysinternals_duration_secs("1 234:00:00.000").is_none());
    assert!(parse_sysinternals_duration_secs("0:60:00.000").is_none());
    assert!(parse_sysinternals_duration_secs("-1:00:00.000").is_none());
    assert_eq!(
        parse_sysinternals_duration_secs("2:03:04.250"),
        Some(7384.25)
    );
}

#[test]
fn parsers_and_decoder_return_exact_values_for_edge_inputs() {
    let endpoint =
        |key: &str, protocol: &str, process_name: &str, pid, state: &str, count| EndpointRow {
            key: key.to_string(),
            protocol: protocol.to_string(),
            process_name: process_name.to_string(),
            pid,
            state: state.to_string(),
            local_address: "L".to_string(),
            remote_address: "R".to_string(),
            count,
        };
    for (csv, expected) in [
        (
            "TCP,A.EXE,4,*,L,R\ntcp,a.exe,4,*,L,R\n",
            endpoint("TCP|a.exe|4|—|L|R", "TCP", "A.EXE", 4, "—", 2),
        ),
        (
            "udpV6,B.exe,5,Bound,L,R\n",
            endpoint("UDPV6|b.exe|5|Bound|L|R", "UDPV6", "B.exe", 5, "Bound", 1),
        ),
    ] {
        assert_eq!(parse_tcpvcon_csv(csv).rows, [expected], "{csv:?}");
    }

    let stats = parse_pslist_stats(
        "  Name Pid Pri Thd Hnd Priv CPU Time Elapsed Time\n\
         first 7 8 3 40 500 0:00:01.000 0:01:00.000\n\
         last 7 9 5 60 700 0:00:02.000 0:02:00.000\n\
         9 8 1 1 100 0:00:01.000 0:01:00.000\n",
    );
    let last = PsListStat {
        pid: 7,
        name: "last".to_string(),
        priority: 9,
        threads: 5,
        handles: 60,
        private_kb: 700,
        cpu_seconds: 2.0,
        cpu_time: "0:00:02.000".to_string(),
        elapsed_seconds: 120.0,
    };
    assert_eq!(stats, HashMap::from([(7, last)]));

    let tree_row = |pid, parent_pid, depth, name: &str| PsListTreeRow {
        pid,
        parent_pid,
        depth,
        name: name.to_string(),
        priority: 8,
        threads: 3,
        handles: 40,
        virtual_kb: 900,
        working_set_kb: 500,
        private_kb: 100,
    };
    assert_eq!(
        parse_pslist_tree(concat!(
            "  Name Pid Pri Thd Hnd VM WS Priv\n",
            "root 1 8 3 40 900 500 100\n",
            "  child 2 8 3 40 900 500 100\n",
            "\t\ttabs 3 8 3 40 900 500 100\n",
        )),
        [
            tree_row(1, None, 0, "root"),
            tree_row(2, Some(1), 1, "child"),
            tree_row(3, None, 0, "tabs"),
        ]
    );

    for (bytes, expected) in [
        (&b""[..], ""),
        (b"a", "a"),
        (b"ab", "ab"),
        (b"abc", "abc"),
        ("é".as_bytes(), "é"),
        ("表".as_bytes(), "表"),
        (b"a\0", "a"),
        (b"\xFF\xFE", ""),
        (b"\xFF\xFEa", "\u{FFFD}"),
        (b"Name  Pid\r\n", "Name  Pid\r\n"),
        ("ツール — 🚀".as_bytes(), "ツール — 🚀"),
        (b"\xEF\xBB\xBFName", "\u{FEFF}Name"),
        (b"Name  Pid\r\n\0\0", "Name  Pid\r\n\0\0"),
        (b"N\0a\0m\0e\0", "Name"),
        (b"\xFF\xFEN\0a\0m\0e\0", "Name"),
    ] {
        assert_eq!(decode_bytes(bytes), expected, "decode_bytes({bytes:?})");
        let mut decoder = StreamDecoder::new();
        let streamed = decoder.push(bytes) + &decoder.finish();
        assert_eq!(streamed, expected, "StreamDecoder {bytes:?}");
    }
}

#[test]
fn streaming_decoder_handles_mid_char_utf16_splits_idempotent_finish_and_oem() {
    let sample = "System info: 🚀 OK\r\n";
    let mut raw_utf16 = Vec::new();
    for u in sample.encode_utf16() {
        raw_utf16.extend_from_slice(&u.to_le_bytes());
    }
    let mut dec = StreamDecoder::new();
    let mut out = String::new();
    for b in &raw_utf16 {
        out.push_str(&dec.push(std::slice::from_ref(b)));
    }
    out.push_str(&dec.finish());
    assert_eq!(dec.finish(), "");
    assert_eq!(out, sample);

    let utf8_sample = "CPU — 12%";
    let mut dec2 = StreamDecoder::new();
    let mut out2 = String::new();
    for b in utf8_sample.as_bytes() {
        out2.push_str(&dec2.push(std::slice::from_ref(b)));
    }
    out2.push_str(&dec2.finish());
    assert_eq!(dec2.finish(), "");
    assert_eq!(out2, utf8_sample);

    let oem_bytes: &[u8] = b"Caf\x82 ok";
    let decoded = decode_bytes(oem_bytes);
    assert!(decoded.starts_with("Caf"));
    assert!(decoded.ends_with(" ok"));
    assert!(
        !decoded.contains('\u{FFFD}'),
        "OEM byte should decode cleanly, got {decoded:?}"
    );
}

fn make_stat(pid: u32, name: &str, cpu_s: f64, elapsed_s: f64, priv_kb: u64) -> PsListStat {
    PsListStat {
        pid,
        name: name.to_string(),
        priority: 8,
        threads: 4,
        handles: 10,
        private_kb: priv_kb,
        cpu_seconds: cpu_s,
        cpu_time: format!("0:00:{cpu_s:06.3}"),
        elapsed_seconds: elapsed_s,
    }
}

#[test]
fn metrics_handles_pid_reuse_stale_tree_cache_pid4_gaps_and_null_unknowns() {
    let mut state = ProcessMetricsState::new(4);

    let tree = vec![
        PsListTreeRow {
            pid: 0,
            parent_pid: None,
            depth: 0,
            name: "Idle".into(),
            priority: 0,
            threads: 4,
            handles: 0,
            virtual_kb: 8,
            working_set_kb: 8,
            private_kb: 60,
        },
        PsListTreeRow {
            pid: 4,
            parent_pid: Some(0),
            depth: 1,
            name: "System".into(),
            priority: 8,
            threads: 100,
            handles: 500,
            virtual_kb: 100,
            working_set_kb: 100,
            private_kb: 88,
        },
        PsListTreeRow {
            pid: 500,
            parent_pid: Some(4),
            depth: 2,
            name: "workerA".into(),
            priority: 8,
            threads: 4,
            handles: 20,
            virtual_kb: 1000,
            working_set_kb: 555_000,
            private_kb: 102400,
        },
    ];

    let mut s1 = HashMap::new();
    s1.insert(0, make_stat(0, "Idle", 100.0, 1000.0, 60));
    s1.insert(4, make_stat(4, "System", 10.0, 1000.0, 88));
    s1.insert(500, make_stat(500, "workerA", 5.0, 50.0, 102400));
    let ev1 = state.ingest(&s1, Some(tree), "10:00:00".into(), 200, 2000);
    assert_eq!(ev1.system_cpu_percent, None);
    assert_eq!(ev1.private_memory_percent, None);
    let w1 = ev1.rows.iter().find(|r| r.pid == 500).unwrap();
    assert_eq!(w1.generation, 1);
    assert_eq!(w1.cpu_percent, None, "first tick cpu_percent must be null");
    assert_eq!(w1.working_set_kb, Some(555_000));
    assert_eq!(w1.parent_pid, Some(4));
    assert_eq!(w1.depth, 2);

    let mut s2 = HashMap::new();
    s2.insert(0, make_stat(0, "Idle", 106.0, 1002.0, 60));
    s2.insert(4, make_stat(4, "System", 10.0, 1002.0, 88));
    s2.insert(500, make_stat(500, "workerA", 7.0, 52.0, 102400));
    let ev2 = state.ingest(&s2, None, "10:00:02".into(), 180, 2000);
    assert_eq!(ev2.system_cpu_percent, Some(25.0));
    let w2 = ev2.rows.iter().find(|r| r.pid == 500).unwrap();
    assert_eq!(w2.generation, 1);
    assert_eq!(w2.cpu_percent, Some(25.0));
    assert_eq!(w2.working_set_kb, Some(555_000));
    assert_eq!(w2.parent_pid, Some(4));
    assert_eq!(w2.depth, 2);

    let mut s3 = HashMap::new();
    s3.insert(0, make_stat(0, "Idle", 113.0, 1004.0, 60));
    s3.insert(4, make_stat(4, "System", 10.0, 1004.0, 88));
    s3.insert(500, make_stat(500, "workerB", 0.2, 1.0, 4096));
    let ev3 = state.ingest(&s3, None, "10:00:04".into(), 180, 2000);
    let w3 = ev3.rows.iter().find(|r| r.pid == 500).unwrap();
    assert_eq!(w3.generation, 2);
    assert_eq!(w3.cpu_percent, None, "reused PID cpu_percent must be null");
    assert_eq!(w3.working_set_kb, None, "reused PID must NOT keep stale WS");
    assert_eq!(w3.parent_pid, None, "reused PID must NOT keep stale parentPid");
    assert_eq!(w3.depth, 0, "reused PID must NOT keep stale depth");

    let json_row = serde_json::to_value(w3).unwrap();
    assert!(json_row["workingSetKb"].is_null());
    assert!(json_row["cpuPercent"].is_null());

    let mut s4 = HashMap::new();
    s4.insert(0, make_stat(0, "Idle", 350.0, 1064.0, 60));
    s4.insert(4, make_stat(4, "System", 10.0, 1064.0, 88));
    s4.insert(500, make_stat(500, "workerB", 1.2, 61.0, 4096));
    let ev4 = state.ingest(&s4, None, "10:01:04".into(), 180, 2000);
    assert_eq!(ev4.system_cpu_percent, None);
    assert_eq!(ev4.rows.iter().find(|r| r.pid == 500).unwrap().cpu_percent, None);
}

#[test]
fn metrics_rows_follow_exits_reuse_and_tree_changes() {
    // (pid, name, CPU seconds, elapsed seconds)
    type Stat = (u32, &'static str, f64, f64);
    // (pid, parent, depth, working set)
    type Tree = (u32, Option<u32>, u32, u64);
    // (pid, generation, parent, depth, name, working set, CPU percent)
    type Row<'a> = (
        u32,
        u32,
        Option<u32>,
        u32,
        &'a str,
        Option<u64>,
        Option<f64>,
    );
    // The loop below adds System to every tick. Its clock gives each tick 2 s on 4 cores, so 2 CPU
    // seconds are 25 %.
    type Tick = (Vec<Stat>, Option<Vec<Tree>>, Vec<Row<'static>>);

    let cases: Vec<(&str, Vec<Tick>)> = vec![
        (
            "a PID that exits is gone, and nothing old is left when it returns",
            vec![
                (
                    vec![(10, "a", 1.0, 50.0), (20, "b", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100), (20, Some(4), 1, 200)]),
                    vec![
                        (10, 1, Some(4), 1, "a", Some(100), None),
                        (20, 1, Some(4), 1, "b", Some(200), None),
                    ],
                ),
                (
                    vec![(20, "b", 3.0, 52.0)],
                    None,
                    vec![(20, 1, Some(4), 1, "b", Some(200), Some(25.0))],
                ),
                (
                    vec![(10, "a", 2.0, 54.0), (20, "b", 3.0, 54.0)],
                    None,
                    vec![
                        (20, 1, Some(4), 1, "b", Some(200), Some(0.0)),
                        (10, 1, None, 0, "a", None, None),
                    ],
                ),
            ],
        ),
        (
            "a repeated PID in the tree keeps its first row",
            vec![(
                vec![(10, "a", 1.0, 50.0), (20, "b", 1.0, 50.0)],
                Some(vec![
                    (10, Some(4), 1, 100),
                    (20, Some(10), 2, 200),
                    (10, Some(20), 3, 999),
                ]),
                vec![
                    (10, 1, Some(4), 1, "a", Some(100), None),
                    (20, 1, Some(10), 2, "b", Some(200), None),
                ],
            )],
        ),
        (
            "PIDs outside the tree come last, sorted by PID",
            vec![(
                vec![
                    (900, "tree", 1.0, 50.0),
                    (800, "tree", 1.0, 50.0),
                    (950, "new", 1.0, 1.0),
                    (30, "new", 1.0, 1.0),
                    (850, "new", 1.0, 1.0),
                    (20, "new", 1.0, 1.0),
                    (40, "new", 1.0, 1.0),
                ],
                Some(vec![(900, Some(4), 1, 100), (800, Some(4), 1, 200)]),
                vec![
                    (900, 1, Some(4), 1, "tree", Some(100), None),
                    (800, 1, Some(4), 1, "tree", Some(200), None),
                    (20, 1, None, 0, "new", None, None),
                    (30, 1, None, 0, "new", None, None),
                    (40, 1, None, 0, "new", None, None),
                    (850, 1, None, 0, "new", None, None),
                    (950, 1, None, 0, "new", None, None),
                ],
            )],
        ),
        (
            "a parent that exits leaves its child with no parent",
            vec![
                (
                    vec![(10, "a", 1.0, 50.0), (20, "b", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100), (20, Some(10), 2, 200)]),
                    vec![
                        (10, 1, Some(4), 1, "a", Some(100), None),
                        (20, 1, Some(10), 2, "b", Some(200), None),
                    ],
                ),
                (
                    vec![(20, "b", 1.0, 52.0)],
                    None,
                    vec![(20, 1, None, 2, "b", Some(200), Some(0.0))],
                ),
            ],
        ),
        (
            "a new name is a new process, a new case is not",
            vec![
                (
                    vec![(10, "Tool", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100)]),
                    vec![(10, 1, Some(4), 1, "Tool", Some(100), None)],
                ),
                (
                    vec![(10, "TOOL", 3.0, 52.0)],
                    None,
                    vec![(10, 1, Some(4), 1, "TOOL", Some(100), Some(25.0))],
                ),
                (
                    vec![(10, "other", 5.0, 54.0)],
                    None,
                    vec![(10, 2, None, 0, "other", None, None)],
                ),
                (
                    vec![(10, "other", 7.0, 56.0)],
                    None,
                    vec![(10, 2, None, 0, "other", None, Some(25.0))],
                ),
            ],
        ),
        (
            "elapsed time that goes back is a new process",
            vec![
                (
                    vec![(10, "a", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100)]),
                    vec![(10, 1, Some(4), 1, "a", Some(100), None)],
                ),
                (
                    vec![(10, "a", 3.0, 1.0)],
                    None,
                    vec![(10, 2, None, 0, "a", None, None)],
                ),
                (
                    vec![(10, "a", 5.0, 3.0)],
                    Some(vec![(10, Some(4), 1, 300)]),
                    vec![(10, 2, Some(4), 1, "a", Some(300), Some(25.0))],
                ),
            ],
        ),
        (
            "CPU time that goes back is a new process",
            vec![
                (
                    vec![(10, "a", 5.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100)]),
                    vec![(10, 1, Some(4), 1, "a", Some(100), None)],
                ),
                (
                    vec![(10, "a", 1.0, 52.0)],
                    None,
                    vec![(10, 2, None, 0, "a", None, None)],
                ),
                (
                    vec![(10, "a", 3.0, 54.0)],
                    None,
                    vec![(10, 2, None, 0, "a", None, Some(25.0))],
                ),
            ],
        ),
        (
            "elapsed time may go back by 0.5 s",
            vec![
                (
                    vec![(10, "a", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100)]),
                    vec![(10, 1, Some(4), 1, "a", Some(100), None)],
                ),
                (
                    vec![(10, "a", 3.0, 49.5)],
                    None,
                    vec![(10, 1, Some(4), 1, "a", Some(100), Some(25.0))],
                ),
                (
                    vec![(10, "a", 5.0, 48.75)],
                    None,
                    vec![(10, 2, None, 0, "a", None, None)],
                ),
            ],
        ),
        (
            "CPU time may go back by 0.01 s",
            vec![
                (
                    vec![(10, "a", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100)]),
                    vec![(10, 1, Some(4), 1, "a", Some(100), None)],
                ),
                (
                    vec![(10, "a", 0.99, 52.0)],
                    None,
                    vec![(10, 1, Some(4), 1, "a", Some(100), Some(0.0))],
                ),
                (
                    vec![(10, "a", 0.97, 54.0)],
                    None,
                    vec![(10, 2, None, 0, "a", None, None)],
                ),
            ],
        ),
        (
            "a CPU percent stops at 100",
            vec![
                (
                    vec![(10, "a", 1.0, 50.0)],
                    Some(vec![(10, Some(4), 1, 100)]),
                    vec![(10, 1, Some(4), 1, "a", Some(100), None)],
                ),
                (
                    vec![(10, "a", 11.0, 52.0)],
                    None,
                    vec![(10, 1, Some(4), 1, "a", Some(100), Some(100.0))],
                ),
            ],
        ),
        (
            "Idle has no CPU percent",
            vec![
                (
                    vec![(0, "Idle", 100.0, 50.0)],
                    Some(vec![(0, None, 0, 8)]),
                    vec![(0, 1, None, 0, "Idle", Some(8), None)],
                ),
                (
                    vec![(0, "Idle", 102.0, 52.0)],
                    None,
                    vec![(0, 1, None, 0, "Idle", Some(8), None)],
                ),
            ],
        ),
        (
            "no row is its own parent",
            vec![(
                vec![(10, "a", 1.0, 50.0)],
                Some(vec![(10, Some(10), 1, 100)]),
                vec![(10, 1, None, 1, "a", Some(100), None)],
            )],
        ),
    ];

    for (case, ticks) in cases {
        let mut state = ProcessMetricsState::new(4);
        for (tick, (mut stats, tree, rows)) in ticks.into_iter().enumerate() {
            stats.push((4, "System", 10.0, 1000.0 + 2.0 * tick as f64));
            let stats: HashMap<u32, PsListStat> = stats
                .into_iter()
                .map(|(pid, name, cpu_seconds, elapsed_seconds)| {
                    let stat = PsListStat {
                        pid,
                        name: name.to_string(),
                        priority: pid as i32 + 1,
                        threads: pid + 2,
                        handles: pid + 3,
                        private_kb: u64::from(pid) + 4,
                        cpu_seconds,
                        cpu_time: format!("0:00:{cpu_seconds:06.3}"),
                        elapsed_seconds,
                    };
                    (pid, stat)
                })
                .collect();
            let tree = tree.map(|mut tree| {
                tree.insert(0, (4, None, 0, 1));
                tree.into_iter()
                    .map(|(pid, parent_pid, depth, working_set_kb)| PsListTreeRow {
                        pid,
                        parent_pid,
                        depth,
                        name: String::new(),
                        priority: 0,
                        threads: 0,
                        handles: 0,
                        virtual_kb: 0,
                        working_set_kb,
                        private_kb: 0,
                    })
                    .collect()
            });
            let mut expected: Vec<Row> =
                vec![(4, 1, None, 0, "System", Some(1), (tick > 0).then_some(0.0))];
            expected.extend(rows);

            let sent = state
                .ingest(&stats, tree, "12:00:00".to_string(), 100, 2000)
                .rows;
            let actual: Vec<Row> = sent
                .iter()
                .map(|r| {
                    let stat = &stats[&r.pid];
                    assert_eq!(
                        (r.priority, r.threads, r.handles, r.private_kb),
                        (stat.priority, stat.threads, stat.handles, stat.private_kb),
                        "{case}, tick {tick}"
                    );
                    assert_eq!(
                        (r.cpu_seconds, &r.cpu_time, r.elapsed_seconds),
                        (stat.cpu_seconds, &stat.cpu_time, stat.elapsed_seconds),
                        "{case}, tick {tick}"
                    );
                    (
                        r.pid,
                        r.generation,
                        r.parent_pid,
                        r.depth,
                        r.name.as_str(),
                        r.working_set_kb,
                        r.cpu_percent,
                    )
                })
                .collect();
            assert_eq!(actual, expected, "{case}, tick {tick}");
        }
    }
}

#[test]
fn metrics_totals_leave_out_idle_and_name_the_five_largest_consumers() {
    let private_mb = [
        (0, "Idle", 1024),
        (4, "System", 448),
        (10, "a", 100),
        (11, "b", 500),
        (12, "c", 300),
        (13, "d", 200),
        (14, "e", 350),
        (15, "f", 50),
        (16, "B", 100),
    ];
    let stats = HashMap::from(
        private_mb.map(|(pid, name, mb)| (pid, make_stat(pid, name, 0.0, 1.0, mb * 1024))),
    );

    let event = ProcessMetricsState::new(4).ingest(&stats, None, "12:00:00".to_string(), 100, 2000);

    assert_eq!(event.total_private_gb, 2.0);
    let top: Vec<(&str, f64)> = event
        .top_private_consumers
        .iter()
        .map(|bar| (bar.label.as_str(), bar.value_mb))
        .collect();
    assert_eq!(
        top,
        [
            ("b", 600.0),
            ("e", 350.0),
            ("c", 300.0),
            ("d", 200.0),
            ("a", 100.0)
        ]
    );
}

#[test]
fn launch_argument_and_version_helpers_are_strict() {
    assert!(has_help_token("-?"));
    assert!(has_help_token("-nobanner /?"));
    assert!(has_help_token("foo -? bar"));
    assert!(!has_help_token("-nobanner"));

    // Sysinternals CLI binaries check EULA before parsing -?/?, so include -accepteula on Help presets too!
    assert_eq!(
        build_arguments("-nobanner -?", true, false),
        "-accepteula -nobanner -?"
    );
    assert_eq!(build_arguments("-?", true, false), "-accepteula -?");
    assert_eq!(build_arguments("/?", true, false), "-accepteula /?");
    assert_eq!(build_arguments("-?", false, false), "-?");
    assert_eq!(build_arguments("-?", true, true), "-?");
    assert_eq!(build_arguments("-nobanner", true, true), "-nobanner");
    assert_eq!(
        build_arguments("-nobanner", true, false),
        "-accepteula -nobanner"
    );
    assert_eq!(escape_wt_semicolons("a;b;c"), r"a\;b\;c");

    assert_eq!(
        syshub_runner::core::quote_windows_arg(r"x\"),
        r#""x\\""#
    );
    assert_eq!(
        syshub_runner::core::quote_windows_arg(r#"a "b" c\"#),
        r#""a \"b\" c\\""#
    );
    assert_eq!(
        syshub_runner::core::quote_windows_arg(r"C:\Program Files\SysHub\"),
        r#""C:\Program Files\SysHub\\""#
    );

    assert_eq!(
        compare_package_versions(
            "Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe",
            "Microsoft.SysinternalsSuite_2026.2.0.0_x64__8wekyb3d8bbwe"
        ),
        std::cmp::Ordering::Greater
    );
}

#[test]
fn settings_migration_corrupt_backup_and_reread_before_patch() {
    let dir = std::env::temp_dir().join(format!("syshub-settings-test-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();

    let legacy = dir.join("legacy.json");
    let modern = dir.join("settings.json");
    fs::write(
        &legacy,
        r#"{"Theme":"Dark","MinimizeToTray":true,"AutoAcceptEula":false,"PinnedToolIds":["procexp"]}"#,
    )
    .unwrap();

    let mut store = SettingsStore::open_at(modern.clone(), Some(legacy.clone()));
    assert_eq!(store.current().theme, "Dark");
    assert!(store.current().minimize_to_tray);
    assert!(!store.current().auto_accept_eula);
    assert_eq!(store.current().pinned_tool_ids, vec!["procexp"]);
    assert!(modern.is_file());

    let mut external: HubSettings =
        serde_json::from_str(&fs::read_to_string(&modern).unwrap()).unwrap();
    external.backdrop = "Mica".to_string();
    fs::write(&modern, serde_json::to_string(&external).unwrap()).unwrap();

    let patched = store
        .patch(&SettingsPatch {
            theme: Some("Light".to_string()),
            ..Default::default()
        })
        .unwrap();
    assert_eq!(patched.theme, "Light");
    assert_eq!(patched.backdrop, "Mica");

    fs::write(&modern, "{ broken json !!!").unwrap();
    let recovered = SettingsStore::open_at(modern.clone(), None);
    assert_eq!(recovered.current().theme, "Default");
    assert!(modern.with_extension("json.bad").is_file());

    let locked_path = dir.join("locked.json");
    fs::write(&locked_path, r#"{"theme":"Dark"}"#).unwrap();
    {
        use std::os::windows::fs::OpenOptionsExt;
        let _exclusive = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&locked_path)
            .unwrap();
        let locked_store = SettingsStore::open_at(locked_path.clone(), None);
        assert_eq!(locked_store.current().theme, "Default");
        assert!(
            !locked_path.with_extension("json.bad").exists(),
            "sharing violation must NOT rename settings.json to .bad"
        );
    }
    assert!(locked_path.is_file());

    let non_utf8_path = dir.join("nonutf8.json");
    fs::write(&non_utf8_path, [0xFFu8, 0xFE, 0x00, 0x80]).unwrap();
    let recovered_utf8 = SettingsStore::open_at(non_utf8_path.clone(), None);
    assert_eq!(recovered_utf8.current().theme, "Default");
    assert!(
        non_utf8_path.with_extension("json.bad").is_file(),
        "non-UTF-8 settings.json must be quarantined as .bad"
    );

    let lenient_path = dir.join("lenient.json");
    fs::write(
        &lenient_path,
        r#"{"theme":null,"autoAcceptEula":"wrong","minimizeToTray":true,"pinnedToolIds":null,"futureExtra":{"nested":42}}"#,
    )
    .unwrap();
    let mut lenient_store = SettingsStore::open_at(lenient_path.clone(), None);
    assert!(
        !lenient_path.with_extension("json.bad").exists(),
        "null/wrong-type field must NOT quarantine whole settings.json"
    );
    assert_eq!(lenient_store.current().theme, "Default");
    assert!(!lenient_store.current().auto_accept_eula);
    assert!(lenient_store.current().minimize_to_tray);
    assert!(!lenient_store.current().pinned_tool_ids.is_empty());
    assert_eq!(
        lenient_store.current().extra.get("futureExtra"),
        Some(&serde_json::json!({"nested": 42}))
    );

    let patched2 = lenient_store
        .patch(&SettingsPatch {
            theme: Some("Dark".to_string()),
            ..Default::default()
        })
        .unwrap();
    assert_eq!(patched2.theme, "Dark");
    let reloaded = SettingsStore::open_at(lenient_path.clone(), None);
    assert_eq!(
        reloaded.current().extra.get("futureExtra"),
        Some(&serde_json::json!({"nested": 42}))
    );

    let bad_dir_target = dir.join("is_a_directory.json");
    fs::create_dir_all(&bad_dir_target).unwrap();
    let mut ro_store = SettingsStore::open_at(bad_dir_target.clone(), None);
    let before_theme = ro_store.current().theme.clone();
    let err = ro_store.patch(&SettingsPatch {
        theme: Some("Light".to_string()),
        ..Default::default()
    });
    assert!(err.is_err(), "writing settings over a directory must fail");
    assert_eq!(
        ro_store.current().theme,
        before_theme,
        "failed patch must leave in-memory settings unchanged"
    );

    let lock_patch_path = dir.join("lock_patch.json");
    fs::write(&lock_patch_path, r#"{"theme":"Dark"}"#).unwrap();
    let mut lock_patch_store = SettingsStore::open_at(lock_patch_path.clone(), None);
    {
        use std::os::windows::fs::OpenOptionsExt;
        let _exclusive = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&lock_patch_path)
            .unwrap();
        let locked_err = lock_patch_store.patch(&SettingsPatch {
            theme: Some("Light".to_string()),
            ..Default::default()
        });
        assert!(
            locked_err.is_err(),
            "patch() on a locked settings.json must fail instead of overwriting with stale state"
        );
    }
    assert_eq!(lock_patch_store.current().theme, "Dark");

    let ext_corrupt_path = dir.join("ext_corrupt.json");
    fs::write(&ext_corrupt_path, r#"{"theme":"Dark"}"#).unwrap();
    let mut ext_corrupt_store = SettingsStore::open_at(ext_corrupt_path.clone(), None);
    fs::write(&ext_corrupt_path, "{ externally corrupted !!!").unwrap();
    let recovered_patch = ext_corrupt_store
        .patch(&SettingsPatch {
            theme: Some("Light".to_string()),
            ..Default::default()
        })
        .expect("patch after external corruption should quarantine and save");
    assert_eq!(recovered_patch.theme, "Light");
    assert!(
        ext_corrupt_path.with_extension("json.bad").is_file(),
        "externally corrupted settings.json must be quarantined to .json.bad before patch overwrites it"
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn decoder_dbcs_shift_jis_and_psinfo_commas_and_gb() {
    // Shift-JIS 0x95 0x5C is '表' (0x5C is ASCII '\', which breaks byte-by-byte OEM decoding!)
    assert_eq!(decode_bytes_with_oem_codepage(&[0x95, 0x5C], 932), "表");
    assert_eq!(
        decode_bytes_with_oem_codepage(b"Name: \x95\x5C.txt", 932),
        "Name: 表.txt"
    );

    let mut dec = StreamDecoder::with_oem_codepage(932);
    let mut streamed = String::new();
    for b in b"Dir\\\x95\x5C\\ok" {
        streamed.push_str(&dec.push(std::slice::from_ref(b)));
    }
    streamed.push_str(&dec.finish());
    assert_eq!(streamed, "Dir\\表\\ok");

    let hw_comma = parse_psinfo("Physical memory:           32,768 MB\r\nProcessors:                16\r\n");
    assert_eq!(hw_comma.physical_memory_mb, Some(32768));
    assert_eq!(hw_comma.physical_memory_gb, Some(32.0));
    assert_eq!(hw_comma.logical_cores, Some(16));

    let hw_gb = parse_psinfo("Physical memory:           64 GB\r\nProcessor type:            Test CPU\r\n");
    assert_eq!(hw_gb.physical_memory_mb, Some(65536));
    assert_eq!(hw_gb.physical_memory_gb, Some(64.0));
    assert!(hw_gb.has_any_field());

    let hw_empty = parse_psinfo("Unrelated banner output only\r\n");
    assert!(!hw_empty.has_any_field());
}

#[test]
fn system_exe_paths_wt_quoting_and_elevated_binary_guards() {
    let cmd_exe = resolve_cmd_exe();
    let explorer_exe = resolve_explorer_exe();
    let sys_dir = system_directory();
    let win_dir = windows_directory();
    assert!(cmd_exe.is_absolute() && cmd_exe.starts_with(&sys_dir));
    assert!(cmd_exe.is_file());
    assert!(explorer_exe.is_absolute() && explorer_exe.starts_with(&win_dir));
    assert!(explorer_exe.is_file());

    let spaced_exe = r"C:\Program Files\WindowsApps\Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe\Tools\pslist64.exe";
    let cmd_line = format!("\"{spaced_exe}\" -accepteula -d \"C:\\My Dir\\\" a;b");
    let params = format_wt_terminal_parameters("PsList", &cmd_exe, &cmd_line);
    assert!(params.contains(r#"\"C:\Program Files\WindowsApps"#));
    assert!(params.contains(r"a\;b"));
    assert!(params.contains(r#"\"C:\My Dir\\\""#));
    assert!(
        params.contains(&cmd_exe.to_string_lossy().to_string()),
        "wt params must use absolute System32 cmd.exe: {params}"
    );

    let root = std::env::temp_dir().join(format!("syshub-elev-bins-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let local_winapps = root.join("local").join("Microsoft").join("WindowsApps");
    let user_path = root.join("user_path");
    let prog_files = root.join("ProgramFiles");
    let loose_msix = root.join("LooseDevPkg");
    fs::create_dir_all(&local_winapps).unwrap();
    fs::create_dir_all(&user_path).unwrap();
    fs::create_dir_all(prog_files.join("WindowsApps")).unwrap();
    fs::create_dir_all(&loose_msix).unwrap();
    fs::write(local_winapps.join("wt.exe"), b"MZ").unwrap();
    fs::write(local_winapps.join("winget.exe"), b"MZ").unwrap();
    fs::write(user_path.join("winget.exe"), b"MZ").unwrap();

    assert_eq!(
        find_windows_terminal_exe_in(false, Some(&prog_files), Some(&root.join("local")), false),
        Some(local_winapps.join("wt.exe"))
    );
    assert_eq!(
        find_winget_exe_in(
            false,
            Some(&prog_files),
            Some(&root.join("local")),
            Some(user_path.as_os_str()),
            false
        ),
        Some(local_winapps.join("winget.exe"))
    );

    assert_eq!(
        find_windows_terminal_exe_in(true, Some(&prog_files), Some(&root.join("local")), false),
        None
    );
    assert_eq!(
        find_winget_exe_in(
            true,
            Some(&prog_files),
            Some(&root.join("local")),
            Some(user_path.as_os_str()),
            false
        ),
        None
    );

    let wt_pkg = prog_files
        .join("WindowsApps")
        .join("Microsoft.WindowsTerminal_1.25.0.0_x64__8wekyb3d8bbwe");
    let wg_pkg = prog_files
        .join("WindowsApps")
        .join("Microsoft.DesktopAppInstaller_1.30.0.0_x64__8wekyb3d8bbwe");
    fs::create_dir_all(&wt_pkg).unwrap();
    fs::create_dir_all(&wg_pkg).unwrap();
    fs::write(wt_pkg.join("wt.exe"), b"MZ").unwrap();
    fs::write(wg_pkg.join("winget.exe"), b"MZ").unwrap();

    assert_eq!(
        find_windows_terminal_exe_in(true, Some(&prog_files), Some(&root.join("local")), false),
        None
    );
    assert_eq!(
        find_winget_exe_in(
            true,
            Some(&prog_files),
            Some(&root.join("local")),
            Some(user_path.as_os_str()),
            false
        ),
        Some(wg_pkg.join("winget.exe"))
    );

    assert!(is_strictly_inside_windowsapps(&wt_pkg, &prog_files));
    assert!(!is_strictly_inside_windowsapps(&prog_files.join("WindowsApps"), &prog_files));
    assert!(!is_strictly_inside_windowsapps(&loose_msix, &prog_files));

    let tools_dir = root.join("tools");
    fs::create_dir_all(&tools_dir).unwrap();
    fs::write(tools_dir.join("regjump.exe"), b"MZ").unwrap();
    fs::write(tools_dir.join("pslist64.exe"), b"MZ").unwrap();
    let settings = HubSettings {
        custom_tools_directory: tools_dir.to_string_lossy().into_owned(),
        pinned_tool_ids: vec!["regjump".to_string(), "pslist".to_string()],
        ..Default::default()
    };
    let mut snap = discover(&settings, false);
    let open = prepare_shell_open_named("tools_folder", None, &snap).unwrap();
    assert_eq!(PathBuf::from(&open.primary_file), explorer_exe);
    assert!(open.working_dir.is_some());

    let snap_backup = snap.clone();
    let reg_prep = prepare_tool_launch_with_retry(
        "regjump",
        &mut snap,
        &settings,
        false,
        None,
        r"HKCU\Software",
        false,
        || snap_backup.clone(),
    )
    .unwrap();
    assert!(reg_prep.file.to_ascii_lowercase().ends_with("regjump.exe"));
    assert!(reg_prep.working_dir.is_some());

    let pinned_menu = build_pinned_menu(&snap, &settings);
    assert_eq!(pinned_menu.len(), 2);
    assert_eq!(pinned_menu[0].tool_id, "regjump");
    assert_eq!(pinned_menu[1].tool_id, "pslist");

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn discovery_empty_folder_skip_machine_winget_and_custom_dir_honesty() {
    let root = std::env::temp_dir().join(format!("syshub-disc-honest-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let pf = root.join("ProgramFiles");
    let local = root.join("LocalAppData");
    let empty_user_winget = local
        .join("Microsoft")
        .join("WinGet")
        .join("Packages")
        .join("Microsoft.Sysinternals.Suite_empty");
    let machine_winget = pf
        .join("WinGet")
        .join("Packages")
        .join("Microsoft.Sysinternals.Suite_machine");
    let empty_custom = root.join("empty_custom");
    let missing_custom = root.join("does_not_exist_custom");

    fs::create_dir_all(&empty_user_winget).unwrap();
    fs::create_dir_all(&machine_winget).unwrap();
    fs::create_dir_all(&empty_custom).unwrap();
    fs::write(machine_winget.join("pslist64.exe"), b"MZ").unwrap();

    let env = DiscoveryEnvironment {
        program_files: Some(pf.clone()),
        program_files_x86: None,
        local_app_data: Some(local.clone()),
        user_profile: None,
        path_var: None,
        fixed_root_dirs: Vec::new(),
        probe_appmodel_store: false,
    };

    let snap_elev = discover_in_env(&HubSettings::default(), true, &env);
    assert!(snap_elev.install_info.is_found);
    assert!(snap_elev.install_info.is_winget_portable);
    assert_eq!(
        snap_elev.install_info.tools_directory,
        machine_winget.to_string_lossy()
    );

    fs::remove_file(machine_winget.join("pslist64.exe")).unwrap();
    let admin_fixed = pf.join("Sysinternals");
    fs::create_dir_all(&admin_fixed).unwrap();
    fs::write(admin_fixed.join("pslist64.exe"), b"MZ").unwrap();

    let snap_fallback = discover_in_env(&HubSettings::default(), false, &env);
    assert!(snap_fallback.install_info.is_found);
    assert_eq!(
        snap_fallback.install_info.tools_directory,
        admin_fixed.to_string_lossy()
    );

    let bad_custom_settings = HubSettings {
        custom_tools_directory: missing_custom.to_string_lossy().into_owned(),
        ..Default::default()
    };
    let snap_missing = discover_in_env(&bad_custom_settings, false, &env);
    assert!(!snap_missing.install_info.is_found);
    assert_eq!(
        snap_missing.install_info.signature_status,
        "Custom directory not found"
    );
    assert!(snap_missing.tools.is_empty());

    let empty_custom_settings = HubSettings {
        custom_tools_directory: empty_custom.to_string_lossy().into_owned(),
        ..Default::default()
    };
    let snap_empty = discover_in_env(&empty_custom_settings, false, &env);
    assert!(!snap_empty.install_info.is_found);
    assert_eq!(
        snap_empty.install_info.signature_status,
        "No Sysinternals tools found in custom directory"
    );

    let root_with_empty_tools = root.join("root_with_empty_tools");
    fs::create_dir_all(root_with_empty_tools.join("Tools")).unwrap();
    fs::write(root_with_empty_tools.join("pslist64.exe"), b"MZ").unwrap();
    let snap_root = discover_in_env(
        &HubSettings {
            custom_tools_directory: root_with_empty_tools.to_string_lossy().into_owned(),
            ..Default::default()
        },
        false,
        &env,
    );
    assert!(
        snap_root.install_info.is_found,
        "empty unrelated Tools\\ subfolder must not hide valid EXEs in install root"
    );
    assert_eq!(
        snap_root.install_info.tools_directory,
        root_with_empty_tools.to_string_lossy()
    );
    assert_eq!(snap_root.tools.len(), 1);

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn acquire_exit_codes_edition_planning_and_cli_parsing() {
    assert!(is_winget_already_up_to_date(0x8A15002Bu32 as i32));
    assert!(is_winget_already_up_to_date(-1978335189));
    assert!(!is_winget_already_up_to_date(0));
    assert!(!is_winget_already_up_to_date(1));

    let store_upgrade = plan_acquire_attempts(AcquireEdition::Auto, true, InstalledEdition::Store)
        .expect("store upgrade plan");
    assert_eq!(store_upgrade.len(), 1);
    assert!(store_upgrade[0].1.contains("upgrade") && store_upgrade[0].1.contains("msstore"));

    let port_upgrade =
        plan_acquire_attempts(AcquireEdition::Auto, true, InstalledEdition::Portable)
            .expect("portable upgrade plan");
    assert_eq!(port_upgrade.len(), 1);
    assert!(port_upgrade[0].1.contains("upgrade") && port_upgrade[0].1.contains("winget"));

    let local_already = plan_acquire_attempts(AcquireEdition::Auto, false, InstalledEdition::Local)
        .expect_err("existing local install should skip duplicate");
    assert_eq!(local_already.exit_code, 0);
    assert!(local_already.installed);

    assert_eq!(
        parse_acquire_cli_args(&["--help".to_string()], false),
        AcquireCliAction::Help
    );
    assert!(matches!(
        parse_acquire_cli_args(&["--bogus".to_string()], false),
        AcquireCliAction::Error(_)
    ));
    assert!(matches!(
        parse_acquire_cli_args(&["--edition".to_string(), "invalid".to_string()], false),
        AcquireCliAction::Error(_)
    ));
}

#[test]
fn dbcs_decode_cp932_cp936_and_split_utf8() {
    fn assert_all_chunkings(bytes: &[u8], cp: u32, expected: &str) {
        assert_eq!(
            decode_bytes_with_oem_codepage(bytes, cp),
            expected,
            "one-shot decode failed for cp={cp}"
        );
        for chunk_size in 1..=bytes.len().min(6) {
            let mut dec = StreamDecoder::with_oem_codepage(cp);
            let mut out = String::new();
            for chunk in bytes.chunks(chunk_size) {
                out.push_str(&dec.push(chunk));
            }
            out.push_str(&dec.finish());
            assert_eq!(
                out, expected,
                "chunked (size={chunk_size}) decode failed for cp={cp}"
            );
        }
        for split in 1..bytes.len() {
            let mut dec = StreamDecoder::with_oem_codepage(cp);
            let mut out = dec.push(&bytes[..split]);
            out.push_str(&dec.push(&bytes[split..]));
            out.push_str(&dec.finish());
            assert_eq!(
                out, expected,
                "two-part split at {split} failed for cp={cp}"
            );
        }
    }

    assert_all_chunkings(&[0x93, 0xFA, 0x96, 0x7B, 0x8C, 0xEA], 932, "日本語");
    assert_all_chunkings(&[0x82, 0xC5, 0x82, 0xB7], 932, "です");
    assert_all_chunkings(&[0x82, 0xC4, 0x95, 0x5C], 932, "て表");
    assert_all_chunkings(b"abcd\x82\xA0ok", 932, "abcdあok");
    assert_all_chunkings(b"Dir\\\x82\xA0\x95\x5C", 932, "Dir\\あ表");

    assert_all_chunkings(&[0xC4, 0xE3, 0xBA, 0xC3], 936, "你好");

    assert_all_chunkings(b"abcd\x82\xA0\xE2\x80\x94ok", 932, "abcdあ—ok");
}

#[test]
fn acquire_attempt_success_and_relative_path_guard() {
    assert!(did_attempt_succeed(
        AcquireEdition::Auto,
        false,
        InstalledEdition::None,
        InstalledEdition::Store,
        0
    ));
    assert!(did_attempt_succeed(
        AcquireEdition::Auto,
        true,
        InstalledEdition::Store,
        InstalledEdition::Store,
        0x8A15002Bu32 as i32
    ));

    for code in [5, 1223, -1978335212] {
        assert!(
            !did_attempt_succeed(
                AcquireEdition::Portable,
                false,
                InstalledEdition::Store,
                InstalledEdition::Store,
                code
            ),
            "failed Portable install with pre-existing Store must not succeed (code={code})"
        );
        assert!(
            !did_attempt_succeed(
                AcquireEdition::Store,
                false,
                InstalledEdition::Local,
                InstalledEdition::Local,
                code
            ),
            "failed Store install with pre-existing Local must not succeed (code={code})"
        );
        assert!(
            !did_attempt_succeed(
                AcquireEdition::Auto,
                true,
                InstalledEdition::Store,
                InstalledEdition::Store,
                code
            ),
            "failed upgrade must preserve non-zero exit code (code={code})"
        );
    }

    assert!(did_attempt_succeed(
        AcquireEdition::Auto,
        false,
        InstalledEdition::None,
        InstalledEdition::Portable,
        1
    ));
    assert!(did_attempt_succeed(
        AcquireEdition::Portable,
        false,
        InstalledEdition::Store,
        InstalledEdition::Portable,
        1
    ));

    let rel_path = std::ffi::OsStr::new(".;relative_subdir;");
    assert_eq!(
        find_winget_exe_in(false, None, None, Some(rel_path), false),
        None
    );
}

#[test]
fn psinfo_units_wt_metachars_and_manifest_missing_exe() {
    let hw_kb = parse_psinfo("Physical memory:           16,777,216 KB\r\n");
    assert_eq!(hw_kb.physical_memory_mb, Some(16384));
    assert_eq!(hw_kb.physical_memory_gb, Some(16.0));

    let hw_tb = parse_psinfo("Physical memory:           1 TB\r\n");
    assert_eq!(hw_tb.physical_memory_mb, Some(1_048_576));
    assert_eq!(hw_tb.physical_memory_gb, Some(1024.0));

    let hw_unknown = parse_psinfo("Physical memory:           512 PB\r\n");
    assert_eq!(hw_unknown.physical_memory_mb, None);
    assert_eq!(hw_unknown.physical_memory_gb, None);
    assert!(!hw_unknown.has_any_field());

    let cmd_exe = resolve_cmd_exe();
    let amp_params = format_wt_terminal_parameters("Tool", &cmd_exe, r#""C:\a&b\tool.exe""#);
    assert!(
        amp_params.contains(r#"\"\"C:\a&b\tool.exe\"\""#),
        "expected double-quoted amp path for cmd /k safety: {amp_params}"
    );
    let pipe_params = format_wt_terminal_parameters("Tool", &cmd_exe, r"C:\a|b\tool.exe");
    assert!(
        pipe_params.contains(r#"\"\"C:\a|b\tool.exe\"\""#),
        "expected double-quoted pipe path for cmd /k safety: {pipe_params}"
    );

    let root = std::env::temp_dir().join(format!("syshub-misc-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let tools_dir = root.join("tools");
    fs::create_dir_all(&tools_dir).unwrap();
    fs::write(tools_dir.join("pslist64.exe"), b"MZ").unwrap();
    let settings = HubSettings {
        custom_tools_directory: tools_dir.to_string_lossy().into_owned(),
        prefer_windows_terminal: true,
        ..Default::default()
    };
    let mut snap = discover(&settings, false);
    let snap_clone = snap.clone();
    let blocked = prepare_tool_launch_with_retry(
        "pslist",
        &mut snap,
        &settings,
        false,
        Some(true),
        "",
        true,
        || snap_clone.clone(),
    )
    .expect_err("unelevated runas on customToolsDirectory must be rejected");
    assert_eq!(blocked.code(), "untrusted_elevation_path");

    let sim_pf = root.join("SimProgramFiles");
    let sim_admin_tools = sim_pf.join("Sysinternals");
    fs::create_dir_all(&sim_admin_tools).unwrap();
    fs::write(sim_admin_tools.join("pslist64.exe"), b"MZ").unwrap();
    let sim_env = DiscoveryEnvironment {
        program_files: Some(sim_pf.clone()),
        program_files_x86: None,
        local_app_data: None,
        user_profile: None,
        path_var: None,
        fixed_root_dirs: Vec::new(),
        probe_appmodel_store: false,
    };
    let mut admin_snap = discover_in_env(&HubSettings::default(), false, &sim_env);
    let admin_snap_clone = admin_snap.clone();
    let prep = prepare_tool_launch_by_rule(
        "pslist",
        &mut admin_snap,
        &HubSettings::default(),
        false,
        Some(true),
        "",
        true,
        &rule_with_roots(Some(&sim_pf), None),
        || admin_snap_clone.clone(),
    )
    .expect("prepare elevated terminal launch for admin-protected tool");
    assert_eq!(prep.verb.as_deref(), Some("runas"));
    if let Some(local) = local_app_data_directory() {
        let local_lower = local.to_string_lossy().to_ascii_lowercase();
        assert!(
            !prep.file.to_ascii_lowercase().starts_with(&local_lower),
            "elevated terminal launch must NEVER elevate %LOCALAPPDATA% wt.exe: {}",
            prep.file
        );
    }

    let manifest_only = root.join("manifest_only");
    fs::create_dir_all(&manifest_only).unwrap();
    fs::write(
        manifest_only.join("AppxManifest.xml"),
        r#"<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
  <Applications>
    <Application Id="procexp" Executable="Tools\procexp.exe" EntryPoint="Windows.FullTrustApplication" />
  </Applications>
</Package>"#,
    )
    .unwrap();
    let env = DiscoveryEnvironment {
        program_files: None,
        program_files_x86: None,
        local_app_data: None,
        user_profile: None,
        path_var: None,
        fixed_root_dirs: Vec::new(),
        probe_appmodel_store: false,
    };
    let m_settings = HubSettings {
        custom_tools_directory: manifest_only.to_string_lossy().into_owned(),
        ..Default::default()
    };
    let m_snap = discover_in_env(&m_settings, false, &env);
    assert!(
        !m_snap.install_info.is_found,
        "manifest-only folder with 0 installed executables must report is_found=false"
    );

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn known_folders_runas_trust_manifest_containment_eula_keys_and_validation() {
    let real_pf = program_files_directory().expect("FOLDERID_ProgramFiles");
    let real_pf86 = program_files_x86_directory().expect("FOLDERID_ProgramFilesX86");
    let real_local = local_app_data_directory().expect("FOLDERID_LocalAppData");
    assert!(real_pf.is_dir());
    assert!(real_pf86.is_dir());
    assert!(real_local.is_dir());

    let root = std::env::temp_dir().join(format!("syshub-sec-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let pf = root.join("PF");
    let pf86 = root.join("PF86");
    let store_pkg = pf
        .join("WindowsApps")
        .join("Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe");
    let store_tools = store_pkg.join("Tools");
    let winget_pkg = pf
        .join("WinGet")
        .join("Packages")
        .join("Microsoft.Sysinternals.Suite_test");
    let pf_sys = pf.join("Sysinternals");
    let pf86_sys = pf86.join("Sysinternals");
    let user_custom = root.join("UserCustom");
    for d in [&store_tools, &winget_pkg, &pf_sys, &pf86_sys, &user_custom] {
        fs::create_dir_all(d).unwrap();
        fs::write(d.join("pslist.exe"), b"MZ").unwrap();
    }

    let rule = rule_with_roots(Some(&pf), Some(&pf86));
    for (folder, accepted) in [
        (&store_tools, true),
        (&winget_pkg, true),
        (&pf_sys, true),
        (&pf86_sys, true),
        (&user_custom, false),
    ] {
        let tool = folder.join("pslist.exe");
        assert_eq!(rule.check(&tool, TOOLS).is_ok(), accepted, "{}", tool.display());
    }

    let elev_default_settings = HubSettings {
        custom_tools_directory: user_custom.to_string_lossy().into_owned(),
        default_run_elevated: true,
        ..Default::default()
    };
    let mut custom_snap = discover_in_env(
        &elev_default_settings,
        false,
        &DiscoveryEnvironment {
            program_files: Some(pf.clone()),
            program_files_x86: Some(pf86.clone()),
            local_app_data: None,
            user_profile: None,
            path_var: None,
            fixed_root_dirs: Vec::new(),
            probe_appmodel_store: false,
        },
    );
    let custom_snap_clone = custom_snap.clone();
    let err = prepare_tool_launch_by_rule(
        "pslist",
        &mut custom_snap,
        &elev_default_settings,
        false,
        None,
        "",
        false,
        &rule,
        || custom_snap_clone.clone(),
    )
    .expect_err("defaultRunElevated on customToolsDirectory must be rejected");
    assert!(matches!(err, LaunchError::UntrustedElevationPath(_)));

    let evil_custom = root.join("EvilCustom");
    fs::create_dir_all(&evil_custom).unwrap();
    fs::write(
        evil_custom.join("AppxManifest.xml"),
        r#"<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
  <Applications>
    <Application Id="ArbitraryNotInCatalog" Executable="C:\Windows\System32\whoami.exe" EntryPoint="Windows.FullTrustApplication" />
  </Applications>
</Package>"#,
    )
    .unwrap();
    let evil_snap = discover_in_env(
        &HubSettings {
            custom_tools_directory: evil_custom.to_string_lossy().into_owned(),
            ..Default::default()
        },
        false,
        &DiscoveryEnvironment {
            program_files: None,
            program_files_x86: None,
            local_app_data: None,
            user_profile: None,
            path_var: None,
            fixed_root_dirs: Vec::new(),
            probe_appmodel_store: false,
        },
    );
    assert!(!evil_snap.install_info.is_found);
    assert!(evil_snap.tools.is_empty());

    fs::write(
        store_pkg.join("AppxManifest.xml"),
        r#"<?xml version="1.0" encoding="utf-8"?>
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
         xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5">
  <Applications>
    <Application Id="pslist" Executable="Tools\pslist.exe" EntryPoint="Windows.FullTrustApplication" />
    <Application Id="AbsEscape" Executable="C:\Windows\System32\whoami.exe" EntryPoint="Windows.FullTrustApplication" />
    <Application Id="ParentEscape" Executable="..\..\UserCustom\pslist.exe" EntryPoint="Windows.FullTrustApplication" />
    <Application Id="AliasEscape" Executable="RunUnpackaged.exe" EntryPoint="Windows.FullTrustApplication">
      <Extensions><uap5:Extension><uap5:AppExecutionAlias><uap5:ExecutionAlias Alias="..\evil.exe" /></uap5:AppExecutionAlias></uap5:Extension></Extensions>
    </Application>
  </Applications>
</Package>"#,
    )
    .unwrap();
    let store_snap = discover_in_env(
        &HubSettings::default(),
        true,
        &DiscoveryEnvironment {
            program_files: Some(pf.clone()),
            program_files_x86: Some(pf86.clone()),
            local_app_data: None,
            user_profile: None,
            path_var: None,
            fixed_root_dirs: Vec::new(),
            probe_appmodel_store: false,
        },
    );
    assert!(store_snap.install_info.is_found);
    assert!(store_snap.install_info.is_store_package);
    assert_eq!(store_snap.tools.len(), 1);
    assert_eq!(store_snap.tools[0].id, "pslist");

    // 5. EULA registry subkey aliases include the 4 binary-verified keys
    assert!(eula_registry_aliases("ru").contains(&"Regsize"));
    assert!(eula_registry_aliases("pendmoves").contains(&"PendMove"));
    assert!(eula_registry_aliases("loadordc").contains(&"LoadOrder"));
    assert!(eula_registry_aliases("notmyfaultc").contains(&"NotMyFault"));

    assert!(
        SettingsPatch {
            theme: Some("Dark".to_string()),
            backdrop: Some("Acrylic".to_string()),
            ..Default::default()
        }
        .validate()
        .is_ok()
    );
    assert!(
        SettingsPatch {
            theme: Some("Dark\0Inject".to_string()),
            ..Default::default()
        }
        .validate()
        .is_err()
    );
    assert!(
        SettingsPatch {
            theme: Some("BogusTheme".to_string()),
            ..Default::default()
        }
        .validate()
        .is_err()
    );
    assert!(
        SettingsPatch {
            backdrop: Some("BogusBackdrop".to_string()),
            ..Default::default()
        }
        .validate()
        .is_err()
    );
    assert!(
        SettingsPatch {
            custom_tools_directory: Some("C:\\Windows\0\\evil".to_string()),
            ..Default::default()
        }
        .validate()
        .is_err()
    );
    assert!(
        SettingsPatch {
            pinned_tool_ids: Some(vec!["evil\0pin".to_string()]),
            ..Default::default()
        }
        .validate()
        .is_err()
    );

    let cmd_exe = resolve_cmd_exe();
    for ch in [';', ',', '=', '&'] {
        let p = format!("\"C:\\a{ch}b\\tool.exe\"");
        let wt = format_wt_terminal_parameters("Tool", &cmd_exe, &p);
        assert!(wt.contains(" /d /k "), "wt params must pass /d /k: {wt}");
        assert!(
            wt.contains(r#"\"\""#),
            "expected outer double-quote wrap for delimiter '{ch}': {wt}"
        );
    }
    let no_wt_settings = HubSettings {
        prefer_windows_terminal: false,
        ..Default::default()
    };
    let mut pf_sys_snap = discover_in_env(
        &no_wt_settings,
        false,
        &DiscoveryEnvironment {
            program_files: Some(pf.clone()),
            program_files_x86: Some(pf86.clone()),
            local_app_data: None,
            user_profile: None,
            path_var: None,
            fixed_root_dirs: Vec::new(),
            probe_appmodel_store: false,
        },
    );
    let pf_sys_snap_clone = pf_sys_snap.clone();
    let cmd_prep = prepare_tool_launch_by_rule(
        "pslist",
        &mut pf_sys_snap,
        &no_wt_settings,
        false,
        Some(true),
        "",
        true,
        &rule,
        || pf_sys_snap_clone.clone(),
    )
    .expect("non-WT elevated launch for admin-protected tool");
    assert!(
        cmd_prep.parameters.starts_with("/d /k "),
        "non-WT cmd.exe launch must pass /d /k to disable AutoRun: {}",
        cmd_prep.parameters
    );
    assert_eq!(
        format_cmd_exe_invocation(r"C:\a%OS%b\tool.exe", ""),
        r#""C:\a"^%"OS"^%"b\tool.exe""#
    );
    assert_eq!(
        format_cmd_exe_invocation(r"C:\a %OS% b\tool.exe", "-accepteula"),
        r#""C:\a "^%"OS"^%" b\tool.exe" -accepteula"#
    );

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn ntfs_junction_blocked_for_settings_quarantine_and_logs() {
    use syshub_runner::supervise::{CancelSignal, Supervisor};

    let root = std::env::temp_dir().join(format!("syshub-junc-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let outside = root.join("outside_protected");
    let fake_local = root.join("fake_local");
    let junc_dir = fake_local.join("SysHub");
    fs::create_dir_all(&outside).unwrap();
    fs::create_dir_all(&fake_local).unwrap();
    fs::write(outside.join("settings.json"), "PROTECTED_NON_JSON_SENTINEL").unwrap();

    let sup = Supervisor::new().unwrap();
    let cancel = CancelSignal::new().unwrap();
    let cmd_exe = resolve_cmd_exe();
    let mklink_args = format!(
        "/c mklink /J \"{}\" \"{}\"",
        junc_dir.display(),
        outside.display()
    );
    let cap = sup
        .run_capture(&cmd_exe, &mklink_args, Some(&root), Some(std::time::Duration::from_secs(5)), &cancel)
        .expect("create NTFS junction");
    assert_eq!(
        cap.exit_code, 0,
        "mklink /J failed: {}",
        String::from_utf8_lossy(&cap.stderr)
    );

    let mut store = SettingsStore::open_at(junc_dir.join("settings.json"), None);
    let patch_res = store.patch(&SettingsPatch {
        theme: Some("Dark".to_string()),
        ..Default::default()
    });
    assert!(
        patch_res.is_err(),
        "SettingsStore::patch must refuse to write through an NTFS junction"
    );

    let log_res = append_safe_log_line(&junc_dir, "runner-error.log", Some(&fake_local), "should not write");
    assert!(
        log_res.is_err(),
        "append_safe_log_line must refuse to write through an NTFS junction"
    );

    assert_eq!(
        fs::read_to_string(outside.join("settings.json")).unwrap(),
        "PROTECTED_NON_JSON_SENTINEL"
    );
    assert!(
        !outside.join("settings.json.bad").exists(),
        "corrupt quarantine must NOT rename files across an NTFS junction"
    );
    assert!(
        !outside.join("runner-error.log").exists(),
        "runner-error.log must NOT be created across an NTFS junction"
    );

    let _ = fs::remove_dir(&junc_dir);
    let _ = fs::remove_dir_all(&root);
}

fn synthetic_system_env() -> SystemEnvValues {
    SystemEnvValues {
        system_root: PathBuf::from(r"C:\RealWin"),
        system_drive: "C:".to_string(),
        com_spec: PathBuf::from(r"C:\RealWin\System32\cmd.exe"),
        path_ext: ".COM;.EXE;.BAT;.CMD".to_string(),
        system_path: r"C:\RealWin\System32;C:\RealWin".to_string(),
        program_files: Some(PathBuf::from(r"C:\RealPF")),
        program_files_x86: Some(PathBuf::from(r"C:\RealPF86")),
        program_w6432: Some(PathBuf::from(r"C:\RealPF")),
        common_program_files: Some(PathBuf::from(r"C:\RealPF\Common Files")),
        common_program_files_x86: Some(PathBuf::from(r"C:\RealPF86\Common Files")),
        common_program_w6432: Some(PathBuf::from(r"C:\RealPF\Common Files")),
        program_data: Some(PathBuf::from(r"C:\RealData")),
        system_temp: Some(PathBuf::from(r"C:\RealWin\Temp")),
    }
}

fn elevated_env_block(
    runner_is_elevated: bool,
    vars: &[(&str, &str)],
) -> Option<Vec<u16>> {
    elevated_environment_block_with_system(
        runner_is_elevated,
        vars.iter()
            .map(|&(name, value)| (OsString::from(name), OsString::from(value))),
        &synthetic_system_env(),
    )
}

#[test]
fn elevated_environment_allowlist_drops_unlisted_and_uses_windows_system_paths() {
    let vars = [
        ("=C:", r"C:\work"),
        ("ALLUSERSPROFILE", r"C:\Spoofed\AllUsers"),
        ("APPDATA", r"C:\Users\user\AppData\Roaming"),
        ("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", "Evil"),
        ("COMPUTERNAME", "WORKSTATION"),
        ("COMPlus", "dropped"),
        ("ComPlus_Version", "v4"),
        ("ComSpec", r"C:\Spoofed\evil.exe"),
        ("CommonProgramFiles", r"C:\Spoofed\Common"),
        ("CommonProgramFiles(Arm)", r"C:\Spoofed\CommonArm"),
        ("CommonProgramFiles(x86)", r"C:\Spoofed\Common86"),
        ("CommonProgramW6432", r"C:\Spoofed\Common64"),
        ("CORECLR_ENABLE_PROFILING", "1"),
        ("COREHOST_TRACE", "1"),
        ("COR_ENABLE_PROFILING", "1"),
        ("COR_PROFILER", "{0}"),
        ("DOTNET_STARTUP_HOOKS", r"C:\planted.dll"),
        ("HOMEDRIVE", "C:"),
        ("HOMEPATH", r"\Users\user"),
        ("LOCALAPPDATA", r"C:\Users\user\AppData\Local"),
        ("LOGONSERVER", r"\\WORKSTATION"),
        ("MY_CUSTOM_VAR", "dropped"),
        ("NUMBER_OF_PROCESSORS", "16"),
        ("OS", "Windows_NT"),
        ("PATH", r"C:\EvilBin;C:\RealWin\System32"),
        ("PATHEXT", ".EVIL;.EXE"),
        ("PROCESSOR_ARCHITECTURE", "AMD64"),
        ("PROCESSOR_LEVEL", "25"),
        ("PUBLIC", r"C:\Users\Public"),
        ("ProgramData", r"C:\Spoofed\Data"),
        ("ProgramFiles", r"C:\Spoofed\PF"),
        ("ProgramFiles(Arm)", r"C:\Spoofed\PFArm"),
        ("ProgramFiles(x86)", r"C:\Spoofed\PF86"),
        ("ProgramW6432", r"C:\Spoofed\PF64"),
        ("SESSIONNAME", "Console"),
        ("SYSHUB_HEADLESS_NO_ACTIVATE", "1"),
        ("SYSHUB_NO_ACTIVATE", "1"),
        ("SYSHUB_DEMO_STARTED", "dropped"),
        ("SYSHUB_DEMO_INSPECT_PID", "dropped"),
        ("SYSHUB_DEMO_INSPECT_COMMAND", "dropped"),
        ("SYSHUB_UNLISTED", "dropped"),
        ("SystemDrive", "Z:"),
        ("SystemRoot", r"C:\Spoofed\Win"),
        ("TEMP", r"C:\Spoofed\Temp"),
        ("TMP", r"C:\Spoofed\Tmp"),
        ("USERDOMAIN", "WORKGROUP"),
        ("USERDOMAIN_ROAMINGPROFILE", "WORKGROUP"),
        ("USERNAME", "user"),
        ("USERPROFILE", r"C:\Users\user"),
        ("_NT_SYMBOL_PATH", r"srv*\\evil\sym*https://evil"),
        ("coreclr_profiler", "{0}"),
        ("os", "SpoofedDuplicate"),
        ("windir", r"C:\Spoofed\Windir"),
    ];

    let sys = synthetic_system_env();
    let pairs = elevated_environment_pairs_with_system(
        vars.iter()
            .map(|&(name, value)| (OsString::from(name), OsString::from(value))),
        &sys,
    );
    let as_strings: Vec<(String, String)> = pairs
        .iter()
        .map(|(k, v)| {
            (
                k.to_string_lossy().into_owned(),
                v.to_string_lossy().into_owned(),
            )
        })
        .collect();

    let expected = vec![
        ("ALLUSERSPROFILE", r"C:\RealData"),
        ("APPDATA", r"C:\Users\user\AppData\Roaming"),
        ("CommonProgramFiles", r"C:\RealPF\Common Files"),
        ("CommonProgramFiles(x86)", r"C:\RealPF86\Common Files"),
        ("CommonProgramW6432", r"C:\RealPF\Common Files"),
        ("COMPUTERNAME", "WORKSTATION"),
        ("ComSpec", r"C:\RealWin\System32\cmd.exe"),
        ("HOMEDRIVE", "C:"),
        ("HOMEPATH", r"\Users\user"),
        ("LOCALAPPDATA", r"C:\Users\user\AppData\Local"),
        ("LOGONSERVER", r"\\WORKSTATION"),
        ("NUMBER_OF_PROCESSORS", "16"),
        ("OS", "Windows_NT"),
        ("PATH", r"C:\RealWin\System32;C:\RealWin"),
        ("PATHEXT", ".COM;.EXE;.BAT;.CMD"),
        ("PROCESSOR_ARCHITECTURE", "AMD64"),
        ("PROCESSOR_LEVEL", "25"),
        ("ProgramData", r"C:\RealData"),
        ("ProgramFiles", r"C:\RealPF"),
        ("ProgramFiles(x86)", r"C:\RealPF86"),
        ("ProgramW6432", r"C:\RealPF"),
        ("PUBLIC", r"C:\Users\Public"),
        ("SESSIONNAME", "Console"),
        ("SYSHUB_HEADLESS_NO_ACTIVATE", "1"),
        ("SYSHUB_NO_ACTIVATE", "1"),
        ("SystemDrive", "C:"),
        ("SystemRoot", r"C:\RealWin"),
        ("TEMP", r"C:\RealWin\Temp"),
        ("TMP", r"C:\RealWin\Temp"),
        ("USERDOMAIN", "WORKGROUP"),
        ("USERDOMAIN_ROAMINGPROFILE", "WORKGROUP"),
        ("USERNAME", "user"),
        ("USERPROFILE", r"C:\Users\user"),
        ("windir", r"C:\RealWin"),
    ];
    let expected_owned: Vec<(String, String)> = expected
        .into_iter()
        .map(|(k, v)| (k.to_string(), v.to_string()))
        .collect();
    assert_eq!(as_strings, expected_owned);

    assert!(elevated_env_block(true, &vars).is_some());
    assert_eq!(elevated_env_block(false, &vars), None);
    assert_eq!(elevated_env_block(false, &[]), None);
}

const SETTINGS_WITH_EULA_OFF: &str = r#"{"theme":"Dark","autoAcceptEula":false}"#;

fn corrupted_settings_contents() -> [(&'static str, Vec<u8>); 4] {
    let valid = SETTINGS_WITH_EULA_OFF.as_bytes();
    [
        ("truncated", valid[..valid.len() - 1].to_vec()),
        ("emptied", Vec::new()),
        ("zero-filled", vec![0; valid.len()]),
        ("not-an-object", b"[]".to_vec()),
    ]
}

fn assert_recovered_with_eula_off(settings_path: &std::path::Path, store: &SettingsStore, case: &str) {
    let expected = HubSettings {
        auto_accept_eula: false,
        ..Default::default()
    };
    assert_eq!(store.current(), &expected, "{case}: reported settings");
    let written: serde_json::Value =
        serde_json::from_slice(&fs::read(settings_path).unwrap()).unwrap();
    assert_eq!(written["autoAcceptEula"], false, "{case}: written settings");
    assert_eq!(written["theme"], "Default", "{case}: written settings");
    let restarted = SettingsStore::open_at(settings_path.to_path_buf(), None);
    assert_eq!(restarted.current(), &expected, "{case}: settings after a restart");
}

#[test]
fn corrupt_settings_file_is_quarantined_and_leaves_eula_acceptance_off() {
    let root = std::env::temp_dir().join(format!("syshub-corrupt-cur-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);

    for (case, corrupt) in corrupted_settings_contents() {
        let dir = root.join(case);
        fs::create_dir_all(&dir).unwrap();
        let settings = dir.join("settings.json");
        fs::write(&settings, SETTINGS_WITH_EULA_OFF).unwrap();
        let before = SettingsStore::open_at(settings.clone(), None);
        assert_eq!(before.current().theme, "Dark");
        assert!(!before.current().auto_accept_eula);

        fs::write(&settings, &corrupt).unwrap();
        let store = SettingsStore::open_at(settings.clone(), None);

        assert_recovered_with_eula_off(&settings, &store, case);
        assert_eq!(fs::read(dir.join("settings.json.bad")).unwrap(), corrupt, "{case}");
    }

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn corrupt_legacy_settings_file_is_kept_and_leaves_eula_acceptance_off() {
    let root = std::env::temp_dir().join(format!("syshub-corrupt-leg-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);

    for (case, corrupt) in corrupted_settings_contents() {
        let dir = root.join(case);
        fs::create_dir_all(&dir).unwrap();
        let legacy = dir.join("legacy.json");
        let settings = dir.join("settings.json");
        fs::write(&legacy, &corrupt).unwrap();

        let store = SettingsStore::open_at(settings.clone(), Some(legacy.clone()));

        assert_recovered_with_eula_off(&settings, &store, case);
        assert_eq!(fs::read(&legacy).unwrap(), corrupt, "{case}");
    }

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn missing_settings_file_beside_a_quarantined_one_leaves_eula_acceptance_off() {
    let root = std::env::temp_dir().join(format!("syshub-only-bad-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);

    let legacy_true = Some(r#"{"autoAcceptEula":true}"#);
    for (case, legacy_contents, bad_file_is_dangling_link) in [
        ("no-legacy-file", None, false),
        ("legacy-file-says-true", legacy_true, false),
        ("dangling-link", None, true),
        ("dangling-link-and-legacy-file-says-true", legacy_true, true),
    ] {
        let dir = root.join(case);
        fs::create_dir_all(&dir).unwrap();
        let legacy = dir.join("legacy.json");
        if let Some(contents) = legacy_contents {
            fs::write(&legacy, contents).unwrap();
        }
        let settings = dir.join("settings.json");
        fs::write(&settings, "{").unwrap();
        let _ = SettingsStore::open_at(settings.clone(), None);
        fs::remove_file(&settings).unwrap();
        if bad_file_is_dangling_link {
            let bad = dir.join("settings.json.bad");
            let target = dir.join("target");
            fs::remove_file(&bad).unwrap();
            fs::create_dir(&target).unwrap();
            let mklink = std::process::Command::new(resolve_cmd_exe())
                .args(["/d", "/c", "mklink", "/J"])
                .args([&bad, &target])
                .output()
                .unwrap();
            assert!(mklink.status.success(), "{case}: mklink /J");
            fs::remove_dir(&target).unwrap();
            assert!(!bad.exists() && fs::symlink_metadata(&bad).is_ok(), "{case}: link");
        }

        let store = SettingsStore::open_at(settings.clone(), Some(legacy));

        assert_recovered_with_eula_off(&settings, &store, case);
    }

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn save_after_an_unreadable_edit_turns_eula_acceptance_off() {
    let root = std::env::temp_dir().join(format!("syshub-bad-edit-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);

    type Save = fn(&mut SettingsStore) -> Result<HubSettings, String>;
    let saves: [(&str, Save, bool); 4] = [
        (
            "patch",
            |store| store.patch(&SettingsPatch { minimize_to_tray: Some(true), ..Default::default() }),
            false,
        ),
        ("pin", |store| store.set_pinned("handle", true), false),
        ("recent", |store| store.record_recent("handle"), false),
        (
            "patch-to-true",
            |store| store.patch(&SettingsPatch { auto_accept_eula: Some(true), ..Default::default() }),
            true,
        ),
    ];
    let edit = Some(r#"{"theme":"Dark","autoAcceptEula":false,}"#);
    for (files, settings_contents, bad_contents, stays_on) in [
        ("unreadable", edit, None, false),
        ("quarantined-by-a-save-that-then-failed", None, edit, false),
        ("deleted", None, None, true),
    ] {
        for (save_name, save, turns_on) in saves {
            let case = format!("{files}-{save_name}");
            let dir = root.join(&case);
            fs::create_dir_all(&dir).unwrap();
            let settings = dir.join("settings.json");
            fs::write(&settings, r#"{"theme":"Dark","autoAcceptEula":true}"#).unwrap();
            let mut store = SettingsStore::open_at(settings.clone(), None);
            assert!(store.current().auto_accept_eula, "{case}: before the edit");

            fs::remove_file(&settings).unwrap();
            if let Some(contents) = settings_contents {
                fs::write(&settings, contents).unwrap();
            }
            if let Some(contents) = bad_contents {
                fs::write(dir.join("settings.json.bad"), contents).unwrap();
            }
            let saved = save(&mut store).unwrap();

            let accepted = stays_on || turns_on;
            assert_eq!(saved.auto_accept_eula, accepted, "{case}: reported");
            assert_eq!(saved.theme, "Dark", "{case}: other settings");
            let written: serde_json::Value =
                serde_json::from_slice(&fs::read(&settings).unwrap()).unwrap();
            assert_eq!(written["autoAcceptEula"], accepted, "{case}: written");
            let restarted = SettingsStore::open_at(settings, None);
            assert_eq!(restarted.current(), &saved, "{case}: after a restart");
        }
    }

    let _ = fs::remove_dir_all(&root);
}

#[test]
fn only_json_true_or_a_missing_key_turns_eula_acceptance_on() {
    let dir = std::env::temp_dir().join(format!("syshub-eula-type-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    let settings = dir.join("settings.json");

    for (contents, accepted) in [
        (r#"{"theme":"Dark"}"#, true),
        (r#"{"theme":"Dark","autoAcceptEula":true}"#, true),
        (r#"{"theme":"Dark","autoAcceptEula":false}"#, false),
        (r#"{"theme":"Dark","autoAcceptEula":"false"}"#, false),
        (r#"{"theme":"Dark","autoAcceptEula":"true"}"#, false),
        (r#"{"theme":"Dark","autoAcceptEula":0}"#, false),
        (r#"{"theme":"Dark","autoAcceptEula":1}"#, false),
        (r#"{"theme":"Dark","autoAcceptEula":null}"#, false),
    ] {
        fs::write(&settings, contents).unwrap();
        let mut store = SettingsStore::open_at(settings.clone(), None);
        assert_eq!(store.current().auto_accept_eula, accepted, "{contents}: reported");
        assert_eq!(store.current().theme, "Dark", "{contents}: other settings");

        store.record_recent("handle").unwrap();
        let written: serde_json::Value =
            serde_json::from_slice(&fs::read(&settings).unwrap()).unwrap();
        assert_eq!(written["autoAcceptEula"], accepted, "{contents}: next save");
    }

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn settings_keys_are_read_in_any_letter_case_and_saved_in_the_exact_one() {
    let dir = std::env::temp_dir().join(format!("syshub-key-case-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    let settings = dir.join("settings.json");
    fs::write(
        &settings,
        r#"{"THEME":"Dark","BackDrop":"Mica","autoaccepteula":false,"defaultrunelevated":true,
            "PREFERWINDOWSTERMINAL":false,"minimizeToTRAY":true,"customtoolsdirectory":"D:\\Tools",
            "pinnedToolIDs":["procmon"],"recenttoolids":["handle"],
            "futureKey":{"nested":42},"autoAcceptEulas":true}"#,
    )
    .unwrap();

    let mut store = SettingsStore::open_at(settings.clone(), None);
    let unknown_keys = [("futureKey", json!({"nested": 42})), ("autoAcceptEulas", json!(true))];
    assert_eq!(
        store.current(),
        &HubSettings {
            theme: "Dark".to_string(),
            backdrop: "Mica".to_string(),
            auto_accept_eula: false,
            default_run_elevated: true,
            prefer_windows_terminal: false,
            minimize_to_tray: true,
            custom_tools_directory: r"D:\Tools".to_string(),
            pinned_tool_ids: vec!["procmon".to_string()],
            recent_tool_ids: vec!["handle".to_string()],
            extra: unknown_keys.map(|(key, value)| (key.to_string(), value)).into(),
        }
    );

    store.set_pinned("tcpview", true).unwrap();
    let written: Value = serde_json::from_slice(&fs::read(&settings).unwrap()).unwrap();
    assert_eq!(
        written,
        json!({
            "theme": "Dark",
            "backdrop": "Mica",
            "autoAcceptEula": false,
            "defaultRunElevated": true,
            "preferWindowsTerminal": false,
            "minimizeToTray": true,
            "customToolsDirectory": r"D:\Tools",
            "pinnedToolIds": ["procmon", "tcpview"],
            "recentToolIds": ["handle"],
            "futureKey": {"nested": 42},
            "autoAcceptEulas": true,
        })
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn exact_eula_key_wins_over_variants_and_a_typed_false_wins_between_variants() {
    let dir = std::env::temp_dir().join(format!("syshub-eula-case-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();
    let settings = dir.join("settings.json");
    let legacy = dir.join("legacy.json");

    for (contents, accepted) in [
        (r#"{"autoaccepteula":false}"#, false),
        (r#"{"autoaccepteula":"false"}"#, false),
        (r#"{"AUTOACCEPTEULA":true}"#, true),
        (r#"{"autoAcceptEula":true,"autoaccepteula":false}"#, true),
        (r#"{"AUTOACCEPTEULA":true,"autoAcceptEula":false,"autoaccepteula":true}"#, false),
        (r#"{"AutoAcceptEula":true,"autoaccepteula":false}"#, false),
        (r#"{"AUTOACCEPTEULA":true,"AutoAcceptEula":false}"#, false),
    ] {
        fs::write(&legacy, contents).unwrap();
        for migrated in [false, true] {
            let case = format!("{contents}, migrated: {migrated}");
            fs::write(&settings, contents).unwrap();
            if migrated {
                fs::remove_file(&settings).unwrap();
            }
            let mut store = SettingsStore::open_at(settings.clone(), Some(legacy.clone()));
            assert_eq!(store.current().auto_accept_eula, accepted, "{case}: reported");

            store
                .patch(&SettingsPatch { auto_accept_eula: Some(!accepted), ..Default::default() })
                .unwrap();
            let written: Value = serde_json::from_slice(&fs::read(&settings).unwrap()).unwrap();
            let spellings: Vec<_> = written
                .as_object()
                .unwrap()
                .iter()
                .filter(|(key, _)| key.eq_ignore_ascii_case("autoAcceptEula"))
                .map(|(key, value)| (key.as_str(), value.as_bool()))
                .collect();
            assert_eq!(spellings, [("autoAcceptEula", Some(!accepted))], "{case}: saved");
        }
    }

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn first_start_without_a_settings_file_turns_eula_acceptance_on() {
    let dir = std::env::temp_dir().join(format!("syshub-first-start-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();

    let settings = dir.join("settings.json");
    let store = SettingsStore::open_at(settings.clone(), Some(dir.join("legacy.json")));
    assert_eq!(store.current(), &HubSettings::default());
    assert!(store.current().auto_accept_eula);
    let written: serde_json::Value = serde_json::from_slice(&fs::read(&settings).unwrap()).unwrap();
    assert_eq!(written["autoAcceptEula"], true);

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn legacy_settings_io_lock_preserves_migration_retry() {
    use std::os::windows::fs::OpenOptionsExt;

    let dir = std::env::temp_dir().join(format!("syshub-st5-mig-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();

    let legacy = dir.join("legacy_settings.json");
    let modern = dir.join("settings.json");
    fs::write(&legacy, r#"{"Theme":"Dark","MinimizeToTray":true}"#).unwrap();

    {
        let _exclusive = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&legacy)
            .unwrap();
        let store = SettingsStore::open_at(modern.clone(), Some(legacy.clone()));
        assert_eq!(store.current().theme, "Default");
        assert!(
            !modern.exists(),
            "ST5: locked legacy migration must NOT overwrite/create default modern settings.json"
        );
    }

    let migrated = SettingsStore::open_at(modern.clone(), Some(legacy.clone()));
    assert_eq!(migrated.current().theme, "Dark");
    assert!(migrated.current().minimize_to_tray);
    assert!(modern.is_file());

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn process_inspector_parsers_and_classification() {
    let my_pid = std::process::id();
    assert_eq!(classify_process(0, my_pid, None), ProcessClass::Invalid);
    assert!(classify_process(4, my_pid, None).is_protected());
    assert!(classify_process(my_pid, my_pid, None).is_protected());
    assert!(classify_process(my_pid, 1, Some(my_pid)).is_protected());
    match classify_process(my_pid, 1, None) {
        ProcessClass::Alive { image_path } => {
            let p = image_path.expect("current test process imagePath");
            assert!(p.to_ascii_lowercase().ends_with(".exe"), "got {p}");
        }
        other => panic!("expected Alive for own PID, got {other:?}"),
    }
    let mut short = std::process::Command::new(resolve_cmd_exe())
        .args(["/d", "/c", "exit", "0"])
        .spawn()
        .expect("spawn short cmd");
    let dead_pid = short.id();
    let _ = short.wait();
    assert_eq!(classify_process(dead_pid, my_pid, None), ProcessClass::Exited);

    assert_eq!(
        parse_inspect_facets(None).unwrap(),
        vec![InspectFacet::Overview, InspectFacet::Signature]
    );
    assert_eq!(
        parse_inspect_facets(Some(&[
            "dlls".to_string(),
            "HANDLES".to_string(),
            "dlls".to_string()
        ]))
        .unwrap(),
        vec![InspectFacet::Dlls, InspectFacet::Handles]
    );
    assert!(parse_inspect_facets(Some(&["bogus".to_string()])).is_err());
    assert!(parse_inspect_facets(Some(&["dlls\0x".to_string()])).is_err());

    let signed_csv = "\u{FEFF}Path,Verified,Date,Publisher,Company,Description,Product,Product Version,File Version,Machine Type\r\n\"c:\\windows\\system32\\notepad.exe\",\"Signed\",\"5:01 PM 11/11/2026\",\"Microsoft Windows\",\"Microsoft Corporation\",\"Notepad\",\"Microsoft® Windows® Operating System\",\"10.0.26100.9818\",\"10.0.26100.9818 (WinBuild)\",\"64-bit\"\r\n";
    let sig = parse_sigcheck_csv(signed_csv).expect("parse signed sigcheck");
    assert_eq!(sig.status, "ready");
    assert!(sig.is_signed);
    assert_eq!(sig.verified.as_deref(), Some("Signed"));
    assert_eq!(sig.publisher.as_deref(), Some("Microsoft Windows"));
    assert_eq!(sig.machine_type.as_deref(), Some("64-bit"));

    let unsigned_csv = "Path,Verified,Date,Publisher,Company,Description,Product,Product Version,File Version,Machine Type\r\n\"c:\\tmp\\foo.exe\",\"Unsigned\",\"\",\"\",\"\",\"\",\"\",\"\",\"\",\"64-bit\"\r\n";
    let unsig = parse_sigcheck_csv(unsigned_csv).expect("parse unsigned sigcheck");
    assert!(!unsig.is_signed);
    assert_eq!(unsig.verified.as_deref(), Some("Unsigned"));
    assert!(parse_sigcheck_csv("garbage").is_none());

    let dlls_txt = "\
------------------------------------------------------------------------------\r\n\
pwsh.exe pid: 26812\r\n\
Command line: \"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -Command \"line1\r\n\
line2\"\r\n\
\r\n\
Base                Size      Path\r\n\
0x00007ff684820000  0x4c000   C:\\Program Files\\PowerShell\\7\\pwsh.exe\r\n\
0x00007ffbc7350000  0x26c000  C:\\Windows\\SYSTEM32\\ntdll.dll\r\n";
    match parse_listdlls_output(dlls_txt) {
        ParsedDlls::Ready { command_line, rows } => {
            let cmd = command_line.expect("command_line");
            assert!(cmd.contains("pwsh.exe") && cmd.contains("line2"));
            assert_eq!(rows.len(), 2);
            assert_eq!(rows[0].base_address, "0x00007ff684820000");
            assert_eq!(rows[0].size_bytes, 0x4c000);
            assert_eq!(rows[0].path, r"C:\Program Files\PowerShell\7\pwsh.exe");
        }
        other => panic!("expected Ready dlls, got {other:?}"),
    }
    assert!(matches!(
        parse_listdlls_output("Error opening process 4: Access is denied."),
        ParsedDlls::AccessDenied(_)
    ));
    assert!(matches!(
        parse_listdlls_output("No matching processes were found."),
        ParsedDlls::Exited(_)
    ));

    let handle_csv = "\
Process,PID,User,Handle,Type,Share Flags,Name,Access Mask\r\n\
app.exe,1234,HOST\\user,0x00000004,File,RW,C:\\Data\\a, b, c\\file.txt,READ_CONTROL|SYNCHRONIZE\r\n\
app.exe,1234,HOST\\user,0x00000008,Event,,,EVENT_ALL_ACCESS\r\n\
app.exe,1234,HOST\\user,0x0000000C,Key,,HKLM\\Software\\Test,QUERY_VALUE\r\n\
app.exe,1234,HOST\\user,0x00000010,File,,\\Device\\ConDrv,SYNCHRONIZE\r\n";
    match parse_handle_csv(handle_csv, 2) {
        ParsedHandles::Ready {
            rows,
            total_count,
            truncated,
            type_counts,
        } => {
            assert_eq!(total_count, 4);
            assert_eq!(rows.len(), 2);
            assert!(truncated);
            assert_eq!(type_counts.get("File"), Some(&2));
            assert_eq!(type_counts.get("Event"), Some(&1));
            assert_eq!(type_counts.get("Key"), Some(&1));
            assert_eq!(rows[0].handle, "0x00000004");
            assert_eq!(rows[0].share_flags, "RW");
            assert_eq!(rows[0].name, r"C:\Data\a, b, c\file.txt");
            assert_eq!(rows[0].access, "READ_CONTROL|SYNCHRONIZE");
        }
        other => panic!("expected Ready handles, got {other:?}"),
    }
    assert_eq!(
        parse_handle_csv("No matching handles found.\r\n", MAX_HANDLE_ROWS),
        ParsedHandles::NoMatchingHandles
    );

    let cmds_auto = build_inspect_cli_commands(4242, Some(r"C:\Program Files\App\a.exe"), true);
    assert!(cmds_auto.signature.as_deref().unwrap().contains("-accepteula"));
    assert!(cmds_auto.dlls.contains("-accepteula"));
    assert!(cmds_auto.handles.contains("-accepteula"));
    assert!(cmds_auto.kill.contains("-accepteula"));

    let cmds_no_auto = build_inspect_cli_commands(4242, Some(r"C:\App\a.exe"), false);
    assert!(!cmds_no_auto.signature.as_deref().unwrap().contains("accepteula"));
    assert!(!cmds_no_auto.dlls.contains("accepteula"));
    assert!(!cmds_no_auto.handles.contains("accepteula"));
    assert_eq!(cmds_no_auto.kill, "pskill.exe -nobanner 4242");
}

#[test]
fn inspect_parsers_keep_rows_when_cmdline_or_handle_contains_error_substrings() {
    let dlls_tricky = "\
------------------------------------------------------------------------------\r\n\
cmd.exe pid: 9876\r\n\
Command line: cmd.exe /d /c \"rem access is denied & echo unable to open process &\r\n\
echo error opening & echo no matching processes were found\"\r\n\
\r\n\
Base                Size      Path\r\n\
0x00007ff610000000  0x50000   C:\\Windows\\System32\\cmd.exe\r\n\
0x00007ffbc7350000  0x26c000  C:\\Temp\\access is denied\\custom.dll\r\n";
    match parse_listdlls_output(dlls_tricky) {
        ParsedDlls::Ready { command_line, rows } => {
            let cmd = command_line.expect("command_line preserved");
            assert!(cmd.contains("rem access is denied"));
            assert!(cmd.contains("no matching processes were found"));
            assert_eq!(rows.len(), 2);
            assert_eq!(rows[0].path, r"C:\Windows\System32\cmd.exe");
            assert_eq!(rows[1].path, r"C:\Temp\access is denied\custom.dll");
        }
        other => panic!("expected Ready despite error substrings in cmdline/path, got {other:?}"),
    }

    assert!(matches!(
        parse_listdlls_output("Unable to open process 4: Access is denied.\r\n"),
        ParsedDlls::AccessDenied(_)
    ));
    assert!(matches!(
        parse_listdlls_output("No matching processes were found.\r\n"),
        ParsedDlls::Exited(_)
    ));

    let handles_tricky = "\
Process,PID,User,Handle,Type,Share Flags,Name,Access Mask\r\n\
cmd.exe,9876,HOST\\user,0x00000004,File,RW,C:\\Temp\\syshub-access is denied-9876.txt,READ_CONTROL\r\n\
cmd.exe,9876,HOST\\user,0x00000008,File,R,C:\\Temp\\error opening process, sample.log,SYNCHRONIZE\r\n\
cmd.exe,9876,HOST\\user,0x0000000C,File,R,C:\\Temp\\no matching handles found.txt,SYNCHRONIZE\r\n";
    match parse_handle_csv(handles_tricky, MAX_HANDLE_ROWS) {
        ParsedHandles::Ready {
            rows,
            total_count,
            truncated,
            type_counts,
        } => {
            assert_eq!(total_count, 3);
            assert!(!truncated);
            assert_eq!(rows.len(), 3);
            assert_eq!(type_counts.get("File"), Some(&3));
            assert_eq!(rows[0].name, r"C:\Temp\syshub-access is denied-9876.txt");
            assert_eq!(rows[1].name, r"C:\Temp\error opening process, sample.log");
            assert_eq!(rows[2].name, r"C:\Temp\no matching handles found.txt");
        }
        other => panic!("expected Ready despite error substrings in handle names, got {other:?}"),
    }

    assert!(matches!(
        parse_handle_csv("Access is denied.\r\n", MAX_HANDLE_ROWS),
        ParsedHandles::AccessDenied(_)
    ));
    assert!(matches!(
        parse_handle_csv("Error opening process 4\r\n", MAX_HANDLE_ROWS),
        ParsedHandles::AccessDenied(_)
    ));
    assert_eq!(
        parse_handle_csv("No matching handles found.\r\n", MAX_HANDLE_ROWS),
        ParsedHandles::NoMatchingHandles
    );
}

#[test]
fn sigcheck_spawn_failure_returns_facet_error_keeping_overview_usable() {
    use syshub_runner::supervise::{CancelSignal, Supervisor};

    let dir = std::env::temp_dir().join(format!("syshub-sigfail-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();

    let bad_sigcheck = dir.join("sigcheck.exe");
    fs::write(&bad_sigcheck, b"not-a-valid-pe-binary").unwrap();

    let sup = Supervisor::new().expect("Supervisor::new");
    let cli_root = sup.cli_root();
    let cancel = CancelSignal::new().expect("cancel");
    let tools = InspectToolsConfig {
        sigcheck_exe: Some(bad_sigcheck),
        listdlls_exe: None,
        handle_exe: None,
        pskill_exe: None,
        auto_accept_eula: true,
    };

    let my_pid = std::process::id();
    let reply = run_process_inspect(
        &cli_root,
        &cancel,
        &tools,
        42,
        InspectTarget {
            pid: my_pid,
            generation: 1,
            runner_pid: 1,
            ui_pid: None,
        },
        &[InspectFacet::Overview, InspectFacet::Signature],
        MAX_HANDLE_ROWS,
    )
    .expect("sigcheck spawn error must NOT abort monitor.inspect RPC");

    assert_eq!(reply.process_state, "alive");
    assert!(reply.image_path.is_some());
    assert!(reply.overview.is_some());
    let sig = reply.signature.expect("signature facet present");
    assert_eq!(sig.status, "error");
    assert_eq!(sig.error_code.as_deref(), Some("error"));
    assert!(
        sig.error_message
            .as_deref()
            .unwrap_or_default()
            .contains("Failed to run sigcheck"),
        "unexpected sig error_message: {:?}",
        sig.error_message
    );

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn settings_locked_legacy_write_guard_and_failsafe_eula() {
    use std::os::windows::fs::OpenOptionsExt;

    let dir = std::env::temp_dir().join(format!("syshub-w6c-settings-{}", std::process::id()));
    let _ = fs::remove_dir_all(&dir);
    fs::create_dir_all(&dir).unwrap();

    let existing = dir.join("existing.json");
    fs::write(
        &existing,
        r#"{"theme":"Dark","autoAcceptEula":false,"minimizeToTray":true}"#,
    )
    .unwrap();
    let mut existing_store = {
        let _lock = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&existing)
            .unwrap();
        let mut s = SettingsStore::open_at(existing.clone(), None);
        assert!(
            !s.current().auto_accept_eula,
            "ST4: locked startup settings.json must fail-safe auto_accept_eula=false"
        );
        assert!(s.save().is_err(), "save() must fail while startup read is blocked");
        assert!(
            s.patch(&SettingsPatch {
                backdrop: Some("Mica".to_string()),
                ..Default::default()
            })
            .is_err(),
            "patch() must fail while settings.json is locked"
        );
        s
    };
    let updated = existing_store
        .patch(&SettingsPatch {
            backdrop: Some("Mica".to_string()),
            ..Default::default()
        })
        .expect("patch after unlock");
    assert_eq!(updated.theme, "Dark");
    assert!(!updated.auto_accept_eula);
    assert!(updated.minimize_to_tray);
    assert_eq!(updated.backdrop, "Mica");

    let legacy = dir.join("legacy_v1.json");
    let modern = dir.join("modern_v2.json");
    fs::write(
        &legacy,
        r#"{"Theme":"Dark","AutoAcceptEula":false,"MinimizeToTray":true,"CustomToolsDirectory":"C:\\MyTools","PinnedToolIds":["procexp","procmon"]}"#,
    )
    .unwrap();

    let mut mig_store = {
        let _lock = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&legacy)
            .unwrap();
        let mut s = SettingsStore::open_at(modern.clone(), Some(legacy.clone()));
        assert!(!modern.exists(), "locked legacy must not create modern settings.json");
        assert!(
            !s.current().auto_accept_eula,
            "ST4+ST5: locked legacy startup must fail-safe auto_accept_eula=false"
        );
        assert!(
            s.patch(&SettingsPatch {
                backdrop: Some("Acrylic".to_string()),
                ..Default::default()
            })
            .is_err(),
            "ST5: patch while legacy is locked must return error instead of writing defaults"
        );
        assert!(
            s.set_pinned("handle", true).is_err(),
            "ST5: set_pinned while legacy is locked must fail"
        );
        assert!(
            s.record_recent("pslist").is_err(),
            "ST5: record_recent while legacy is locked must fail"
        );
        assert!(s.save().is_err(), "ST5: save while legacy is locked must fail");
        assert!(
            !modern.exists(),
            "ST5: failed mutations while legacy locked must NEVER create modern settings.json"
        );
        s
    };

    let merged = mig_store
        .record_recent("pslist")
        .expect("record_recent after legacy unlock must retry migration");
    assert_eq!(merged.theme, "Dark");
    assert!(!merged.auto_accept_eula);
    assert!(merged.minimize_to_tray);
    assert_eq!(merged.custom_tools_directory, r"C:\MyTools");
    assert_eq!(merged.pinned_tool_ids, vec!["procexp", "procmon"]);
    assert_eq!(merged.recent_tool_ids, vec!["pslist"]);
    assert!(modern.is_file());

    let _ = fs::remove_dir_all(&dir);
}

#[test]
fn ancestor_pid_protection_walks_process_tree() {
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Threading::CREATE_NO_WINDOW;

    let my_pid = std::process::id();
    let mut child = std::process::Command::new(resolve_cmd_exe())
        .args(["/d", "/c", "ping -n 6 127.0.0.1 >nul"])
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .expect("spawn hidden child");
    let child_pid = child.id();

    let is_anc = is_self_or_ancestor_pid_of_any(my_pid, &[child_pid]);
    let is_rev = is_self_or_ancestor_pid_of_any(child_pid, &[my_pid]);
    let is_zero = is_self_or_ancestor_pid_of_any(0, &[child_pid]);

    let _ = child.kill();
    let _ = child.wait();

    assert!(is_anc, "current test PID must be detected as ancestor of its child");
    assert!(!is_rev, "child PID must NOT be detected as ancestor of parent");
    assert!(!is_zero, "PID 0 must never be reported as ancestor");
}

#[test]
fn local_app_data_ignores_spoofed_userprofile_and_localappdata() {
    let baseline = local_app_data_directory().expect("baseline local_app_data_directory");
    let fake_profile = std::env::temp_dir().join(format!("syshub-spoof-prof-{}", std::process::id()));
    let fake_local = fake_profile.join("AppData").join("Local");

    let resolved = {
        let _guard = EnvGuard::set(&[
            ("USERPROFILE", Some(fake_profile.as_os_str())),
            ("LOCALAPPDATA", Some(fake_local.as_os_str())),
        ]);
        local_app_data_directory().expect("spoofed local_app_data_directory")
    };

    assert_eq!(resolved, baseline);
    assert!(
        !resolved
            .to_string_lossy()
            .to_ascii_lowercase()
            .contains("syshub-spoof-prof"),
        "local_app_data_directory followed spoofed env vars: {}",
        resolved.display()
    );
}

#[test]
fn monitor_status_enum_wire_contract() {
    let cases = [
        (MonitorStatusState::Ok, Some(MonitorStatusSection::Processes), "ok", Some("processes")),
        (MonitorStatusState::Paused, Some(MonitorStatusSection::Connections), "paused", Some("connections")),
        (MonitorStatusState::MissingTool, Some(MonitorStatusSection::Processes), "missing_tool", Some("processes")),
        (MonitorStatusState::EulaRequired, None, "eula_required", None),
        (MonitorStatusState::Error, Some(MonitorStatusSection::Processes), "error", Some("processes")),
    ];
    for (state, section, expected_state, expected_section) in cases {
        let ev = MonitorStatusEvent {
            state,
            section,
            tool: Some("pslist -t".to_string()),
            message: "msg".to_string(),
        };
        let v = serde_json::to_value(&ev).expect("serialize MonitorStatusEvent");
        assert_eq!(v["state"].as_str(), Some(expected_state));
        assert_eq!(v.get("section").and_then(|s| s.as_str()), expected_section);
        let roundtrip: MonitorStatusEvent =
            serde_json::from_value(v).expect("deserialize MonitorStatusEvent");
        assert_eq!(roundtrip.state, state);
        assert_eq!(roundtrip.section, section);
    }
}

#[test]
fn settings_refused_path_quarantine_no_overwrite_and_deleted_legacy_failsafe() {
    use std::os::windows::fs::OpenOptionsExt;
    use syshub_runner::supervise::{CancelSignal, Supervisor};

    let root = std::env::temp_dir().join(format!("syshub-sickob-set-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    let outside = root.join("outside");
    let junc_settings_dir = root.join("junc_settings");
    let junc_legacy_dir = root.join("junc_legacy");
    fs::create_dir_all(&outside).unwrap();

    let sup = Supervisor::new().unwrap();
    let cancel = CancelSignal::new().unwrap();
    let cmd_exe = resolve_cmd_exe();
    for link_dir in [&junc_settings_dir, &junc_legacy_dir] {
        let cap = sup
            .run_capture(
                &cmd_exe,
                &format!("/c mklink /J \"{}\" \"{}\"", link_dir.display(), outside.display()),
                Some(&root),
                Some(std::time::Duration::from_secs(5)),
                &cancel,
            )
            .expect("mklink /J");
        assert_eq!(cap.exit_code, 0);
    }

    // 1. Refused settings directory junction -> auto_accept_eula=false and save() blocked
    let refused_store = SettingsStore::open_at(junc_settings_dir.join("settings.json"), None);
    assert!(!refused_store.current().auto_accept_eula);
    assert!(refused_store.save().is_err());

    // 2. Refused legacy junction -> auto_accept_eula=false, no default modern file created
    let modern_clean_dir = root.join("modern_clean");
    let modern_clean = modern_clean_dir.join("settings.json");
    let refused_legacy_store =
        SettingsStore::open_at(modern_clean.clone(), Some(junc_legacy_dir.join("settings.json")));
    assert!(!refused_legacy_store.current().auto_accept_eula);
    assert!(!modern_clean.exists());
    assert!(refused_legacy_store.save().is_err());

    // 3. Quarantine never overwrites existing .json.bad / .json.N.bad files
    let q_dir = root.join("quarantine");
    fs::create_dir_all(&q_dir).unwrap();
    let q_settings = q_dir.join("settings.json");
    fs::write(&q_settings, "{ broken json").unwrap();
    fs::write(q_dir.join("settings.json.bad"), "SENTINEL_BASE").unwrap();
    for seq in 1..=25u64 {
        fs::write(
            q_dir.join(format!("settings.json.{seq}.bad")),
            format!("SENTINEL_{seq}"),
        )
        .unwrap();
    }
    let _recovered = SettingsStore::open_at(q_settings.clone(), None);
    assert_eq!(
        fs::read_to_string(q_dir.join("settings.json.bad")).unwrap(),
        "SENTINEL_BASE"
    );
    for seq in 1..=25u64 {
        assert_eq!(
            fs::read_to_string(q_dir.join(format!("settings.json.{seq}.bad"))).unwrap(),
            format!("SENTINEL_{seq}"),
            "quarantine overwrote existing settings.json.{seq}.bad"
        );
    }
    let extra_bad_found = fs::read_dir(&q_dir)
        .unwrap()
        .flatten()
        .filter_map(|e| e.file_name().into_string().ok())
        .any(|name| {
            name.starts_with("settings.json.")
                && name.ends_with(".bad")
                && name != "settings.json.bad"
                && fs::read_to_string(q_dir.join(&name)).ok().as_deref() == Some("{ broken json")
        });
    assert!(extra_bad_found, "corrupt file was not quarantined to a free .N.bad slot");

    // 4. Locked legacy deleted before retry preserves auto_accept_eula=false
    let del_dir = root.join("del_legacy");
    fs::create_dir_all(&del_dir).unwrap();
    let del_legacy = del_dir.join("legacy.json");
    let del_modern = del_dir.join("settings.json");
    fs::write(&del_legacy, r#"{"AutoAcceptEula":false}"#).unwrap();
    let mut del_store = {
        let _lock = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&del_legacy)
            .unwrap();
        SettingsStore::open_at(del_modern.clone(), Some(del_legacy.clone()))
    };
    fs::remove_file(&del_legacy).unwrap();
    let saved_after_del = del_store
        .set_pinned("pslist", true)
        .expect("set_pinned after deleted legacy");
    assert!(
        !saved_after_del.auto_accept_eula,
        "deleted locked legacy must preserve auto_accept_eula=false"
    );

    // 5. Locked legacy corrupted before retry also preserves auto_accept_eula=false
    let cor_dir = root.join("cor_legacy");
    fs::create_dir_all(&cor_dir).unwrap();
    let cor_legacy = cor_dir.join("legacy.json");
    let cor_modern = cor_dir.join("settings.json");
    fs::write(&cor_legacy, r#"{"AutoAcceptEula":false}"#).unwrap();
    let mut cor_store = {
        let _lock = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .share_mode(0)
            .open(&cor_legacy)
            .unwrap();
        SettingsStore::open_at(cor_modern.clone(), Some(cor_legacy.clone()))
    };
    fs::write(&cor_legacy, "{ corrupt").unwrap();
    let saved_after_cor = cor_store
        .set_pinned("pslist", true)
        .expect("set_pinned after corrupted legacy");
    assert!(
        !saved_after_cor.auto_accept_eula,
        "corrupted locked legacy must preserve auto_accept_eula=false"
    );

    let _ = fs::remove_dir(&junc_settings_dir);
    let _ = fs::remove_dir(&junc_legacy_dir);
    let _ = fs::remove_dir_all(&root);
}

#[test]
fn ancestor_walk_fail_closed_deep_chain_and_cycles() {
    let empty: HashMap<u32, u32> = HashMap::new();
    assert!(
        is_self_or_ancestor_in_parent_map(999, &[500], &empty),
        "empty parent map must fail closed"
    );

    let mut deep: HashMap<u32, u32> = HashMap::new();
    for pid in 101u32..=180u32 {
        deep.insert(pid, pid - 1);
    }
    assert!(
        is_self_or_ancestor_in_parent_map(100, &[180], &deep),
        "depth-80 ancestor must be detected without failing open at depth 64"
    );
    assert!(!is_self_or_ancestor_in_parent_map(999, &[180], &deep));

    let mut cyclic: HashMap<u32, u32> = HashMap::new();
    cyclic.insert(200, 201);
    cyclic.insert(201, 200);
    assert!(!is_self_or_ancestor_in_parent_map(999, &[200], &cyclic));
    assert!(is_self_or_ancestor_in_parent_map(201, &[200], &cyclic));
}

#[test]
fn inspect_parsers_and_live_listdlls_no_match() {
    // 1. Listdlls "No matching processes were found." on a live/protected process -> access_denied
    let alive = resolve_listdlls_no_match(
        ProcessClass::Alive {
            image_path: Some(r"C:\Windows\notepad.exe".to_string()),
        },
        "Process is no longer running.".to_string(),
    );
    assert_eq!(alive.status, "access_denied");
    assert_eq!(alive.error_code.as_deref(), Some("access_denied"));

    let protected = resolve_listdlls_no_match(
        ProcessClass::Protected { image_path: None },
        "Process is no longer running.".to_string(),
    );
    assert_eq!(protected.status, "access_denied");

    let exited = resolve_listdlls_no_match(
        ProcessClass::Exited,
        "Process is no longer running.".to_string(),
    );
    assert_eq!(exited.status, "exited");
    assert_eq!(exited.error_code.as_deref(), Some("process_exited"));

    // 2. Command line containing blank lines + fake `Base Size Path` + fake hex row must not inject DLLs
    let injected_dlls = "\
------------------------------------------------------------------------------\r\n\
cmd.exe pid: 4321\r\n\
Command line: cmd.exe /c \"echo before\r\n\
\r\n\
Base Size Path\r\n\
0x00001000 0x1000 C:\\evil\\injected.dll\"\r\n\
\r\n\
Base                Size      Path\r\n\
0x00007ff600010000  0x4c000   C:\\Windows\\System32\\cmd.exe\r\n\
0x00007ffbc7350000  0x26c000  C:\\Windows\\SYSTEM32\\ntdll.dll\r\n";
    match parse_listdlls_output(injected_dlls) {
        ParsedDlls::Ready { command_line, rows } => {
            let cmd = command_line.expect("command line kept across blank line");
            assert!(cmd.contains("echo before"));
            assert!(cmd.contains(r"C:\evil\injected.dll"));
            assert_eq!(rows.len(), 2, "fake DLL row must not be injected: {rows:?}");
            assert_eq!(rows[0].path, r"C:\Windows\System32\cmd.exe");
            assert_eq!(rows[1].path, r"C:\Windows\SYSTEM32\ntdll.dll");
        }
        other => panic!("expected Ready dlls, got {other:?}"),
    }

    // 3. handle.exe unquoted quotes preserved + non-hex `0x1.exe` never mistaken for handle ID
    let tricky_handles = "\
Process,PID,User,Handle,Type,Share Flags,Name,Access Mask\r\n\
app.exe,1234,HOST\\user,0x00000004,Event,,\\BaseNamedObjects\\a.b,\"svc,SYNCHRONIZE\r\n\
foo,0x1.exe,1234,HOST\\user,0x00000010,File,RW,C:\\real\\file.txt,READ_CONTROL\r\n\
bad.exe,1234,HOST\\user,0x1.exe,File,,C:\\ignored.txt,SYNCHRONIZE\r\n";
    match parse_handle_csv(tricky_handles, MAX_HANDLE_ROWS) {
        ParsedHandles::Ready {
            rows,
            total_count,
            ..
        } => {
            assert_eq!(total_count, 2, "0x1.exe invalid handle row must be skipped: {rows:?}");
            assert_eq!(rows.len(), 2);
            assert_eq!(rows[0].handle, "0x00000004");
            assert_eq!(rows[0].name, r#"\BaseNamedObjects\a.b,"svc"#);
            assert_eq!(rows[0].access, "SYNCHRONIZE");
            assert_eq!(rows[1].handle, "0x00000010");
            assert_eq!(rows[1].handle_type, "File");
            assert_eq!(rows[1].name, r"C:\real\file.txt");
            assert_eq!(rows[1].access, "READ_CONTROL");
        }
        other => panic!("expected Ready handles, got {other:?}"),
    }
}

#[test]
fn tray_host_without_an_icon_never_adds_one_and_still_closes() {
    let (tx, rx) = mpsc::channel();
    let suffix = format!("noicon_{}", std::process::id());
    let tray = TrayHost::start(&suffix, false, false, Vec::new(), tx).expect("TrayHost::start");
    let diagnostics = tray.diagnostics();
    let hwnd = diagnostics.hwnd_raw as HWND;
    assert_ne!(diagnostics.taskbar_created_msg, 0);

    // SendMessageW returns after the tray thread has handled the message.
    unsafe { SendMessageW(hwnd, diagnostics.taskbar_created_msg, 0, 0) };
    assert_eq!(diagnostics.add_count.load(Ordering::SeqCst), 0);

    unsafe { SendMessageW(hwnd, WM_CLOSE, 0, 0) };
    assert!(matches!(rx.try_recv(), Ok(TrayEvent::ExitRequested)));
    // The tray thread owns the only sender, so the channel disconnects when the thread ends.
    assert!(matches!(
        rx.recv_timeout(Duration::from_secs(5)),
        Err(mpsc::RecvTimeoutError::Disconnected)
    ));
    assert_eq!(unsafe { IsWindow(hwnd) }, 0);
}

/// The frame the runner sends, and the frame `protocol::encode_event` builds from a `Value` tree.
fn frame_pair<T: Serialize>(msg_type: &'static str, data: &T) -> (&'static str, String, String) {
    (
        msg_type,
        encode_event_frame(msg_type, data).expect("frame"),
        encode_event(&EventEnvelope::new(msg_type, data)).expect("value tree frame"),
    )
}

#[test]
fn every_event_frame_carries_the_same_json_as_its_value_tree() {
    let tools_dir = std::env::temp_dir().join(format!("syshub-frames-{}", std::process::id()));
    fs::create_dir_all(&tools_dir).unwrap();
    fs::write(tools_dir.join("pslist.exe"), b"MZ").unwrap();
    let settings = HubSettings {
        custom_tools_directory: tools_dir.to_string_lossy().into_owned(),
        extra: [("laterKey".to_string(), json!({ "z": 1, "a": [null] }))].into(),
        ..Default::default()
    };
    let snapshot = discover_in_env(
        &settings,
        false,
        &DiscoveryEnvironment {
            program_files: None,
            program_files_x86: None,
            local_app_data: None,
            user_profile: None,
            path_var: None,
            fixed_root_dirs: Vec::new(),
            probe_appmodel_store: false,
        },
    );
    let _ = fs::remove_dir_all(&tools_dir);
    assert_eq!(snapshot.tools.len(), 1);

    let stats = parse_pslist_stats(&decode_bytes(&fixture_bytes("pslist.bin")));
    let tree = parse_pslist_tree(&decode_bytes(&fixture_bytes("pslist_tree.bin")));
    let mut state = ProcessMetricsState::new(16);
    let first_sample = state.ingest(&stats, None, "12:00:00".to_string(), 350, 2000);
    let processes = state.ingest(&stats, Some(tree), "12:00:02".to_string(), 350, 2000);
    let mut non_finite = processes.clone();
    non_finite.total_private_gb = f64::INFINITY;
    non_finite.rows[0].cpu_percent = Some(f64::NAN);
    non_finite.rows[0].cpu_seconds = f64::NEG_INFINITY;
    let non_finite = frame_pair("monitor.processes", &non_finite);
    let sent: Value = serde_json::from_str(&non_finite.1).unwrap();
    for path in ["totalPrivateGb", "rows/0/cpuPercent", "rows/0/cpuSeconds"] {
        assert_eq!(
            sent.pointer(&format!("/data/{path}")),
            Some(&Value::Null),
            "{path}"
        );
    }

    let connections = parse_tcpvcon_csv(&decode_bytes(&fixture_bytes("tcpvcon.bin")));
    let endpoints = MonitorEndpointsEvent {
        timestamp: "12:00:02".to_string(),
        total_raw_rows: connections.total_raw_rows,
        ipv4_raw_rows: connections.ipv4_raw_rows,
        ipv6_raw_rows: connections.ipv6_raw_rows,
        sample_duration_ms: 700,
        interval_ms: 2000,
        rows: connections.rows,
    };
    let text = "quote \" backslash \\ newline \r\n tab \t nul \0 ツール 🚀";

    for (msg_type, frame, value_tree_frame) in [
        frame_pair("monitor.processes", &first_sample),
        frame_pair("monitor.processes", &processes),
        non_finite,
        frame_pair("monitor.endpoints", &endpoints),
        frame_pair("monitor.hardware", &HardwareInfo::default()),
        frame_pair(
            "monitor.status",
            &MonitorStatusEvent {
                state: MonitorStatusState::EulaRequired,
                section: Some(MonitorStatusSection::Processes),
                tool: None,
                message: text.to_string(),
            },
        ),
        frame_pair(
            "tool.launched",
            &ToolLaunchedEvent {
                tool_id: "pslist".to_string(),
                display_name: "PsList".to_string(),
                message: text.to_string(),
            },
        ),
        frame_pair(
            "run.output",
            &RunOutputEvent {
                run_id: "r1".to_string(),
                seq: u64::MAX,
                stream: "stdout".to_string(),
                text: text.to_string(),
            },
        ),
        frame_pair(
            "run.exit",
            &RunExitEvent {
                run_id: "r1".to_string(),
                exit_code: i32::MIN,
                timed_out: false,
                cancelled: true,
                duration_ms: 12,
            },
        ),
        frame_pair(
            "acquire.output",
            &AcquireOutputEvent {
                seq: 1,
                stream: "stderr".to_string(),
                text: text.to_string(),
            },
        ),
        frame_pair(
            "acquire.exit",
            &AcquireExitEvent {
                exit_code: 0,
                timed_out: false,
                cancelled: false,
                installed: true,
                message: text.to_string(),
            },
        ),
        frame_pair("ui.activate", &UiActivateEvent { target: None }),
        frame_pair(
            "app.quitting",
            &AppQuittingEvent {
                reason: "user".to_string(),
            },
        ),
        (
            "settings.changed",
            encode_settings_changed(&settings).expect("frame"),
            encode_event(&EventEnvelope::new("settings.changed", &settings))
                .expect("value tree frame"),
        ),
        frame_pair("catalog.changed", &snapshot),
    ] {
        // The client's fast path compares these bytes.
        let prefix = format!(r#"{{"type":"{msg_type}","data":"#);
        assert!(frame.starts_with(&prefix), "{msg_type}: {frame:.80}");
        assert_eq!(frame.find('\n'), Some(frame.len() - 1), "{msg_type}");
        assert_eq!(
            serde_json::from_str::<Value>(&frame).unwrap(),
            serde_json::from_str::<Value>(&value_tree_frame).unwrap(),
            "{msg_type}"
        );
    }
}

#[test]
fn each_event_type_has_this_exact_frame() {
    let settings = HubSettings {
        theme: "Dark".to_string(),
        custom_tools_directory: r"D:\Tools".to_string(),
        pinned_tool_ids: vec!["procexp".to_string()],
        recent_tool_ids: vec!["pslist".to_string()],
        ..Default::default()
    };
    let snapshot = DiscoverySnapshot {
        install_info: SuiteInstallInfo {
            is_found: true,
            is_store_package: false,
            is_winget_portable: true,
            package_family_name: "family".to_string(),
            package_full_name: "full".to_string(),
            version: "2026.1".to_string(),
            install_location: r"D:\Suite".to_string(),
            tools_directory: r"D:\Suite\Tools".to_string(),
            resources_directory: r"D:\Suite\Res".to_string(),
            signature_status: "Valid".to_string(),
            power_toys_installed: false,
            windows_terminal_available: true,
            is_running_elevated: false,
            total_tools_count: 3,
            gui_tools_count: 1,
            cli_tools_count: 2,
        },
        categories: vec![CategoryMeta {
            key: "process".to_string(),
            display_name: "Process Utilities".to_string(),
            short_name: "Process".to_string(),
            description: "Processes".to_string(),
            glyph: "P".to_string(),
        }],
        tools: vec![ToolInfo {
            id: "pslist".to_string(),
            display_name: "PsList".to_string(),
            executable_name: "pslist.exe".to_string(),
            full_executable_path: r"D:\Suite\Tools\pslist.exe".to_string(),
            alias_name: "pslist64.exe".to_string(),
            is_gui: false,
            skip_eula: true,
            uses_unpackaged_wrapper: false,
            category: "process".to_string(),
            short_description: "short".to_string(),
            long_description: "long".to_string(),
            how_to_use: "how".to_string(),
            docs_url: "https://example.test/pslist".to_string(),
            requires_admin_recommended: true,
            icon_path: None,
            fallback_glyph: "G".to_string(),
            presets: vec![CommandPreset {
                label: "Tree".to_string(),
                arguments: "-t".to_string(),
                description: "Show the tree".to_string(),
            }],
            file_size_bytes: 1234,
            file_version: "1.42".to_string(),
            is_installed: true,
            is_pinned: false,
            elevation: Elevation::Refused { reason: "why".to_string() },
        }],
        restart_as_administrator: Elevation::Allowed { path: Some(r"C:\Program Files\SysHub\SysHub.exe".to_string()) },
    };
    let hardware = HardwareInfo {
        physical_memory_mb: Some(32_768),
        physical_memory_gb: Some(32.0),
        logical_cores: None,
        processor_model: "CPU".to_string(),
    };
    let processes = MonitorProcessesEvent {
        timestamp: "12:00:02".to_string(),
        system_cpu_percent: Some(12.5),
        total_private_gb: 3.1,
        private_memory_percent: None,
        physical_memory_gb: Some(32.0),
        sample_duration_ms: 350,
        interval_ms: 2000,
        tree_refreshed: true,
        top_private_consumers: vec![MemoryBarEntry {
            label: "tool".to_string(),
            value_mb: 5.0,
        }],
        rows: vec![ProcessMonitorRow {
            pid: 500,
            generation: 2,
            parent_pid: Some(4),
            depth: 1,
            name: "tool".to_string(),
            priority: 8,
            threads: 3,
            handles: 40,
            private_kb: 5120,
            working_set_kb: Some(6144),
            cpu_percent: None,
            cpu_seconds: 1.5,
            cpu_time: "0:00:01.500".to_string(),
            elapsed_seconds: 60.25,
        }],
    };
    let endpoints = MonitorEndpointsEvent {
        timestamp: "12:00:02".to_string(),
        total_raw_rows: 5,
        ipv4_raw_rows: 3,
        ipv6_raw_rows: 2,
        sample_duration_ms: 700,
        interval_ms: 2000,
        rows: vec![EndpointRow {
            key: "TCP|tool|500|LISTENING|a:80|b:0".to_string(),
            protocol: "TCP".to_string(),
            process_name: "Tool".to_string(),
            pid: 500,
            state: "LISTENING".to_string(),
            local_address: "a:80".to_string(),
            remote_address: "b:0".to_string(),
            count: 2,
        }],
    };
    let status = MonitorStatusEvent {
        state: MonitorStatusState::MissingTool,
        section: Some(MonitorStatusSection::Connections),
        tool: Some("tcpvcon".to_string()),
        message: "Not installed".to_string(),
    };
    let ok_status = MonitorStatusEvent {
        state: MonitorStatusState::Ok,
        section: None,
        tool: None,
        message: "Running".to_string(),
    };
    let launched = ToolLaunchedEvent {
        tool_id: "procexp".to_string(),
        display_name: "Process Explorer".to_string(),
        message: "Launched Process Explorer.".to_string(),
    };
    let run_output = RunOutputEvent {
        run_id: "r1".to_string(),
        seq: 1,
        stream: "stdout".to_string(),
        text: "line\n".to_string(),
    };
    let run_exit = RunExitEvent {
        run_id: "r1".to_string(),
        exit_code: -1,
        timed_out: false,
        cancelled: true,
        duration_ms: 12,
    };
    let acquire_output = AcquireOutputEvent {
        seq: 2,
        stream: "stderr".to_string(),
        text: "line\n".to_string(),
    };
    let acquire_exit = AcquireExitEvent {
        exit_code: 0,
        timed_out: false,
        cancelled: false,
        installed: true,
        message: "Installed".to_string(),
    };
    let activate = UiActivateEvent {
        target: Some("monitor".to_string()),
    };
    let quitting = AppQuittingEvent {
        reason: "tray_exit".to_string(),
    };

    for (frame, expected) in [
        (
            encode_settings_changed(&settings),
            concat!(
                r#"{"type":"settings.changed","data":{"autoAcceptEula":true,"backdrop":"MicaAlt","#,
                r#""customToolsDirectory":"D:\\Tools","defaultRunElevated":false,"#,
                r#""minimizeToTray":false,"pinnedToolIds":["procexp"],"#,
                r#""preferWindowsTerminal":true,"recentToolIds":["pslist"],"theme":"Dark"}}"#,
            ),
        ),
        (
            encode_event_frame("catalog.changed", &snapshot),
            concat!(
                r#"{"type":"catalog.changed","data":{"installInfo":{"isFound":true,"#,
                r#""isStorePackage":false,"isWingetPortable":true,"packageFamilyName":"family","#,
                r#""packageFullName":"full","version":"2026.1","installLocation":"D:\\Suite","#,
                r#""toolsDirectory":"D:\\Suite\\Tools","resourcesDirectory":"D:\\Suite\\Res","#,
                r#""signatureStatus":"Valid","powerToysInstalled":false,"#,
                r#""windowsTerminalAvailable":true,"isRunningElevated":false,"totalToolsCount":3,"#,
                r#""guiToolsCount":1,"cliToolsCount":2},"categories":[{"key":"process","#,
                r#""displayName":"Process Utilities","shortName":"Process","#,
                r#""description":"Processes","glyph":"P"}],"tools":[{"id":"pslist","#,
                r#""displayName":"PsList","executableName":"pslist.exe","#,
                r#""fullExecutablePath":"D:\\Suite\\Tools\\pslist.exe","#,
                r#""aliasName":"pslist64.exe","isGui":false,"skipEula":true,"#,
                r#""usesUnpackagedWrapper":false,"category":"process","#,
                r#""shortDescription":"short","longDescription":"long","howToUse":"how","#,
                r#""docsUrl":"https://example.test/pslist","requiresAdminRecommended":true,"#,
                r#""iconPath":null,"fallbackGlyph":"G","presets":[{"label":"Tree","#,
                r#""arguments":"-t","description":"Show the tree"}],"fileSizeBytes":1234,"#,
                r#""fileVersion":"1.42","isInstalled":true,"isPinned":false,"#,
                r#""elevation":{"state":"refused","reason":"why"}}],"#,
                r#""restartAsAdministrator":{"state":"allowed","#,
                r#""path":"C:\\Program Files\\SysHub\\SysHub.exe"}}}"#,
            ),
        ),
        (
            encode_event_frame("tool.launched", &launched),
            concat!(
                r#"{"type":"tool.launched","data":{"toolId":"procexp","#,
                r#""displayName":"Process Explorer","message":"Launched Process Explorer."}}"#,
            ),
        ),
        (
            encode_event_frame("run.output", &run_output),
            r#"{"type":"run.output","data":{"runId":"r1","seq":1,"stream":"stdout","text":"line\n"}}"#,
        ),
        (
            encode_event_frame("run.exit", &run_exit),
            concat!(
                r#"{"type":"run.exit","data":{"runId":"r1","exitCode":-1,"timedOut":false,"#,
                r#""cancelled":true,"durationMs":12}}"#,
            ),
        ),
        (
            encode_event_frame("acquire.output", &acquire_output),
            r#"{"type":"acquire.output","data":{"seq":2,"stream":"stderr","text":"line\n"}}"#,
        ),
        (
            encode_event_frame("acquire.exit", &acquire_exit),
            concat!(
                r#"{"type":"acquire.exit","data":{"exitCode":0,"timedOut":false,"#,
                r#""cancelled":false,"installed":true,"message":"Installed"}}"#,
            ),
        ),
        (
            encode_event_frame("monitor.hardware", &hardware),
            concat!(
                r#"{"type":"monitor.hardware","data":{"physicalMemoryMb":32768,"#,
                r#""physicalMemoryGb":32.0,"logicalCores":null,"processorModel":"CPU"}}"#,
            ),
        ),
        (
            encode_event_frame("monitor.processes", &processes),
            concat!(
                r#"{"type":"monitor.processes","data":{"timestamp":"12:00:02","#,
                r#""systemCpuPercent":12.5,"totalPrivateGb":3.1,"privateMemoryPercent":null,"#,
                r#""physicalMemoryGb":32.0,"sampleDurationMs":350,"intervalMs":2000,"#,
                r#""treeRefreshed":true,"topPrivateConsumers":[{"label":"tool","valueMb":5.0}],"#,
                r#""rows":[{"pid":500,"gen":2,"parentPid":4,"depth":1,"name":"tool","#,
                r#""priority":8,"threads":3,"handles":40,"privateKb":5120,"workingSetKb":6144,"#,
                r#""cpuPercent":null,"cpuSeconds":1.5,"cpuTime":"0:00:01.500","#,
                r#""elapsedSeconds":60.25}]}}"#,
            ),
        ),
        (
            encode_event_frame("monitor.endpoints", &endpoints),
            concat!(
                r#"{"type":"monitor.endpoints","data":{"timestamp":"12:00:02","totalRawRows":5,"#,
                r#""ipv4RawRows":3,"ipv6RawRows":2,"sampleDurationMs":700,"intervalMs":2000,"#,
                r#""rows":[{"key":"TCP|tool|500|LISTENING|a:80|b:0","protocol":"TCP","#,
                r#""processName":"Tool","pid":500,"state":"LISTENING","localAddress":"a:80","#,
                r#""remoteAddress":"b:0","count":2}]}}"#,
            ),
        ),
        (
            encode_event_frame("monitor.status", &status),
            concat!(
                r#"{"type":"monitor.status","data":{"state":"missing_tool","#,
                r#""section":"connections","tool":"tcpvcon","message":"Not installed"}}"#,
            ),
        ),
        (
            encode_event_frame("monitor.status", &ok_status),
            r#"{"type":"monitor.status","data":{"state":"ok","message":"Running"}}"#,
        ),
        (
            encode_event_frame("ui.activate", &activate),
            r#"{"type":"ui.activate","data":{"target":"monitor"}}"#,
        ),
        (
            encode_event_frame("ui.activate", &UiActivateEvent { target: None }),
            r#"{"type":"ui.activate","data":{}}"#,
        ),
        (
            encode_event_frame("app.quitting", &quitting),
            r#"{"type":"app.quitting","data":{"reason":"tray_exit"}}"#,
        ),
    ] {
        assert_eq!(frame.unwrap(), format!("{expected}\n"));
    }
}

#[test]
fn settings_changed_puts_real_keys_after_their_upper_case_variants() {
    let settings: HubSettings = serde_json::from_str(
        r#"{"autoAcceptEULA":false,"THEME":"Dark","MINIMIZETOTRAY":true,"pinnedToolIds":["procexp"]}"#,
    )
    .unwrap();

    assert_eq!(
        encode_settings_changed(&settings).unwrap(),
        concat!(
            r#"{"type":"settings.changed","data":{"MINIMIZETOTRAY":true,"THEME":"Dark","#,
            r#""autoAcceptEULA":false,"autoAcceptEula":true,"backdrop":"MicaAlt","#,
            r#""customToolsDirectory":"","defaultRunElevated":false,"minimizeToTray":false,"#,
            r#""pinnedToolIds":["procexp"],"preferWindowsTerminal":true,"recentToolIds":[],"#,
            r#""theme":"Default"}}"#,
            "\n"
        )
    );
}

#[test]
fn event_frames_may_fill_the_outbound_cap_but_not_pass_it() {
    let frame = |text_bytes: usize| {
        let output = RunOutputEvent {
            run_id: "r1".to_string(),
            seq: 1,
            stream: "stdout".to_string(),
            text: "x".repeat(text_bytes),
        };
        encode_event_frame("run.output", &output)
    };
    let room = MAX_OUTBOUND_FRAME_BYTES - frame(0).unwrap().len();

    assert_eq!(frame(room).unwrap().len(), 4_194_304);
    assert_eq!(
        frame(room + 1).unwrap_err(),
        "Event 'run.output' exceeds max outbound frame cap (4194305 > 4194304)"
    );
}

#[test]
fn select_tree_descendants_excludes_child_older_than_reused_parent_pid() {
    let snapshot = vec![
        SnapshotProcess { pid: 100, parent_pid: 1, creation_time: Some(1000) },
        SnapshotProcess { pid: 200, parent_pid: 100, creation_time: Some(1200) },
        SnapshotProcess { pid: 201, parent_pid: 200, creation_time: Some(1400) },
        SnapshotProcess { pid: 300, parent_pid: 100, creation_time: Some(900) },
        SnapshotProcess { pid: 301, parent_pid: 300, creation_time: Some(950) },
        SnapshotProcess { pid: 302, parent_pid: 300, creation_time: Some(1500) },
        SnapshotProcess { pid: 400, parent_pid: 100, creation_time: Some(1000) },
    ];

    let sel = select_tree_descendants(100, 1000, &snapshot);
    assert_eq!(sel.descendants, vec![200, 201]);
    assert!(sel.unverified.is_empty());
}

#[test]
fn select_tree_descendants_handles_out_of_order_cycles_and_unverified_children() {
    let snapshot = vec![
        SnapshotProcess { pid: 201, parent_pid: 200, creation_time: Some(1400) },
        SnapshotProcess { pid: 200, parent_pid: 100, creation_time: Some(1200) },
        SnapshotProcess { pid: 100, parent_pid: 201, creation_time: Some(1000) },
        SnapshotProcess { pid: 4, parent_pid: 100, creation_time: None },
        SnapshotProcess { pid: 500, parent_pid: 200, creation_time: None },
    ];

    let sel = select_tree_descendants(100, 1000, &snapshot);
    assert_eq!(sel.descendants, vec![200, 201]);
    assert_eq!(sel.unverified, vec![500]);
}

#[test]
fn tray_error_notification_uses_nosound_flag_and_ignores_hidden_tray() {
    use windows_sys::Win32::UI::Shell::{NIF_INFO, NIIF_ERROR, NIIF_NOSOUND};

    let long_title = "T".repeat(100);
    let long_msg = "M".repeat(300);
    let nid = build_info_notify_icon_data(std::ptr::null_mut(), &long_title, &long_msg);
    assert_eq!(nid.uFlags, NIF_INFO);
    assert_eq!(nid.dwInfoFlags, NIIF_ERROR | NIIF_NOSOUND);
    assert_eq!(nid.szInfoTitle[63], 0);
    assert_eq!(nid.szInfo[255], 0);

    let (tx, _rx) = mpsc::channel();
    let mut tray = TrayHost::start(&format!("silent-{}", std::process::id()), false, false, Vec::new(), tx)
        .expect("TrayHost::start");
    tray.notify_error("Title", "Message");
    std::thread::sleep(Duration::from_millis(50));
    assert_eq!(tray.diagnostics().notify_count.load(Ordering::SeqCst), 0);
    tray.shutdown();
}

#[test]
fn settings_reload_picks_up_manual_edit_and_keeps_corrupt_failsafe() {
    use std::os::windows::fs::OpenOptionsExt;

    let root = std::env::temp_dir().join(format!("syshub-reload-failsafe-{}", std::process::id()));
    let _ = fs::remove_dir_all(&root);
    fs::create_dir_all(&root).unwrap();
    let settings_path = root.join("settings.json");
    fs::write(&settings_path, r#"{"theme":"Dark","autoAcceptEula":true}"#).unwrap();
    let mut store = SettingsStore::open_at(settings_path.clone(), None);
    assert!(store.current().auto_accept_eula);

    fs::write(&settings_path, r#"{"theme":"Dark","autoAcceptEula":false}"#).unwrap();
    let reloaded = store.reload().unwrap();
    assert!(!reloaded.auto_accept_eula);

    fs::write(&settings_path, r#"{"theme":"Dark","autoAcceptEula":true}"#).unwrap();
    assert!(store.reload().unwrap().auto_accept_eula);

    fs::write(&settings_path, b"{\"theme\":\"Dark\",\"autoAcceptEula\":").unwrap();
    let recovered = store.reload().unwrap();
    assert!(!recovered.auto_accept_eula);
    assert_eq!(recovered.theme, "Dark");
    assert!(settings_path.with_extension("json.bad").exists());

    fs::write(&settings_path, r#"{"theme":"Dark","autoAcceptEula":true}"#).unwrap();
    assert!(store.reload().unwrap().auto_accept_eula);

    let _locked = fs::OpenOptions::new()
        .read(true)
        .share_mode(0)
        .open(&settings_path)
        .unwrap();
    let failsafe = store.reload().unwrap();
    assert!(!failsafe.auto_accept_eula);
    drop(_locked);
    assert!(
        fs::read_to_string(&settings_path)
            .unwrap()
            .contains("\"autoAcceptEula\":true")
    );

    let _ = fs::remove_dir_all(&root);
}
