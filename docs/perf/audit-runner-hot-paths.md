# Where the Rust runner spends its time

This audit measures the runner (`native/syshub-runner`) at commit `866dcbe` with the real Sysinternals Suite. It ranks changes that later workers can make one at a time. No production code changed.

Nearly all the time goes to the Sysinternals tools themselves. The runner's own work is about 2 ms per tick. The useful changes therefore alter when the runner starts a tool, how long it waits, and what it sends first.

> **Status on 25 December 2026.** This audit describes the code before the performance work. None of its ranked changes is in the code yet. Ranks 1, 3, 4, and 7 were built and reviewed, together with a change that runs `psinfo` beside the first process sample. They wait for a run on real Windows before they land. Rank 2 was not built, because that work gets the first rows out sooner by overlapping `psinfo`. Ranks 5 and 6 were not tried.

## Ranked changes

"Here" means this machine during the audit, with 1,339 to 1,503 processes. "At 439" is derived from medians that were measured earlier with 439 processes, not in this audit.

| Rank | Change | Measured today | Expected gain | Risk | Size |
| ---: | --- | --- | --- | --- | --- |
| 1 | [Raise the `pslist` timeout](#1-raise-the-pslist-timeout) | 52 of 70 captures passed 5 s | Live Monitor works here. No change at 439 | Very low | XS |
| 2 | [Send rows before the tree and hardware](#2-send-rows-before-the-tree-and-hardware) | First rows at 12,959 ms | 5,765 ms here, 976 to 337 ms at 439 | Low to medium | S |
| 3 | [Follow up at once after a slow first sample](#3-follow-up-at-once-after-a-slow-first-sample) | First CPU % at 19,334 ms | 4,600 ms sooner here. No change at 439 | Very low | XS |
| 4 | [Start the UI before discovery](#4-start-the-ui-before-discovery) | UI spawn waits 203 ms | About 200 ms per cold start here, 97 ms at best | Medium | S |
| 5 | [Remember an AppX container conflict](#5-remember-an-appx-container-conflict) | 232 ms lost per tool start | 232 ms per start here, 69 ms at best, only during a conflict | Medium | S |
| 6 | [Stop sampling while the window is minimized](#6-stop-sampling-while-the-window-is-minimized) | 47% of one core while minimized | All of it, only while minimized | Medium, needs a product decision | S |
| 7 | [Run `pslist` and `pslist -t` together](#7-run-pslist-and-pslist--t-together) | Tree tick takes 12,173 ms | 5,653 ms here, about 350 ms at 439 | High, breaks two tested guarantees | M |

Do rank 1 first. Ranks 2 and 7 both address the slow first sample, and rank 2 gets the first rows out just as fast without breaking a guarantee.

## Conditions and method

- **Machine.** An 8-core, 16-thread desktop CPU with 64 GB RAM, Windows 11, not elevated, 24 December 2026.
- **Load.** Three other sets of builds and tests were running. Total CPU ranged from 6% to 100%. There were about 850 to 1,500 processes, mostly shells and Node processes started by coding agents.
- **Comparisons.** Each comparison alternated its sides and rotated their order every round. Warm-up rounds are excluded. P-values are two-sided Mann-Whitney U tests.
- **Code path.** Timings come from the unmodified library or the unmodified release `SysHub.exe`, unless a section says "instrumented". The instrumented build adds timers and has a 25 s `pslist` timeout so that samples can finish.
- **Correct output.** Every run was checked for its exit code and its output. The 44 sampling runs, 248 process-start runs, and 78 overlap rounds had no failures.
- **Safety.** Every real-tool run had `autoAcceptEula` off.

## What limits a sample

`pslist` is bound by kernel CPU on one core. User plus kernel time was 94% of its wall time at the median (n = 15).

Its cost grows much faster than the number of processes. It took 337 ms at 439 processes and 5,765 ms at about 1,390, which is 17 times longer for 3.2 times as many.

`pslist` reads the `Process` object from `HKEY_PERFORMANCE_DATA`. A caller that does not know the data size has to retry with a larger buffer, and each retry collects everything again. A probe that made the same query shows the effect:

| Buffer | Passes | n | Min | Median | P95 | Max |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 16 MB from the start | 1 | 9 | 19 ms | 60 ms | 405 ms | 530 ms |
| Grows by 64 KB | 25 to 28 | 8 | 333 ms | 531 ms | 1,736 ms | 1,918 ms |
| Grows by 16 KB | 99 to 112 | 8 | 1,196 ms | 2,194 ms | 6,116 ms | 6,642 ms |
| Grows by 4 KB | 395 to 442 | 5 | 2,794 ms | 7,894 ms | 10,283 ms | 10,361 ms |

The 4 KB row covers the range that `pslist` takes. That is consistent with `pslist` growing its buffer in small steps, but this audit did not look inside the tool.

The runner cannot change this cost. It can only run `pslist` less often, overlap runs, or stop making the user wait for them.

## 1. Raise the `pslist` timeout

**Mechanism.** A fixed 5 s timeout kills `pslist` after it has used about 5 s of CPU, so the tick produces no rows.

**Evidence.** `native/syshub-runner/src/monitor.rs:22`, `:1026`, `:1053-1066`, `:1113`, and `:1123-1132`. `psinfo` and `tcpvcon` already get 10 s (`:23-24`).

**Measurement.** 52 of 70 `pslist` captures took longer than 5,000 ms (n = 70, min 3,092, median 5,768, p95 7,210, max 8,540). In a 45 s run, the unmodified runner sent no process rows and reported `pslist timed out after 5s.` four times. In an earlier 22 s run it sent two samples, and `pslist -t` timed out once.

**Expected gain.** At a 15 s limit, all 70 captures would have finished, against 18 of 70 today. Machines where `pslist` takes less than 5 s see no change.

**Invariants.** Cancellation stays immediate, because `wait_for_child` also waits on the cancel event (`supervise.rs:1102-1115`). A `pslist` that really hangs would hold the monitor thread for 15 s instead of 5 s. The status messages at `:1059` and `:1130` contain the number.

**Files.** `monitor.rs`. **Other files:** `docs/ARCHITECTURE.md:118-119` states the 5 s value.

**Tests.** `single_flight_proof_with_slow_3s_fake_sampler` covers a slow tool. Add a test in which a fake `pslist` sleeps for 6 s and still produces `monitor.processes`.

**Size.** About 4 lines and one test.

## 2. Send rows before the tree and hardware

**Mechanism.** The first `monitor.processes` event waits for `psinfo`, `pslist`, and `pslist -t` in turn, although the rows need only `pslist`.

**Evidence.** `psinfo` runs first (`monitor.rs:801-815`). `pslist` and `pslist -t` follow (`:1021-1161`), and the event goes out last (`:1170-1187`).

**Measurement.** Ten interleaved rounds with the real tools:

| Sequence | n | Min | Median | P95 | Max |
| --- | ---: | ---: | ---: | ---: | ---: |
| `psinfo`, `pslist`, `pslist -t` in turn (today) | 10 | 6,995 ms | 12,959 ms | 15,284 ms | 15,827 ms |
| All three at once | 10 | 3,424 ms | 6,183 ms | 7,920 ms | 8,540 ms |
| `pslist` alone | 10 | 3,411 ms | 5,765 ms | 6,663 ms | 6,741 ms |

`pslist` alone took 0.46 of the time of today's sequence in the median round (range 0.32 to 0.57, p = 0.0002). It did not differ measurably from running all three at once (p = 0.50).

End to end, the instrumented runner sent its first event after 16,106 ms (n = 6, range 12,109 to 17,526). With all three tools at once it took 6,369 ms (n = 6, range 5,477 to 8,012).

**Expected gain.** First rows arrive in 5,765 ms instead of 12,959 ms here, which is 56% sooner. At 439 processes the sum is 305 + 337 + 334 = 976 ms today and 337 ms after, which is 65% sooner. Rows on every tree tick also stop waiting for `pslist -t`.

**Invariants.** Whoever makes the change has to handle these points:

- `ingest` advances the CPU baseline and the tick counter. Merge the tree through a separate method, and do not call `ingest` twice for one tick.
- The client adds a chart point for every event that has `systemCpuPercent` (`Services/SystemTelemetryService.cs:895-907`). The second event of a tick must send it as `null`.
- While paused, the client accepts one event per refresh (`:781-789`). Keep today's order for a paused refresh.
- Send the `ok` status only after the tree and `psinfo` finish, so that it does not hide a partial error.
- `physicalMemoryGb` is `null` in the first event, which the client already handles. The core count starts from `available_parallelism` (`monitor.rs:783-786`), and CPU % needs a second sample anyway.
- The change keeps one tool at a time and still skips `pslist -t` when `pslist` returns no rows.

**Files.** `monitor.rs`.

**Tests.** These cover the area: `interrupting_psinfo_recovers_hardware_and_hello_caches_it`, `monitor_partial_error_stale_ui_reconnect_and_failed_activation`, `wt_ampersand_live_cmd_and_paused_refresh_error_persistence`, `metrics_handles_pid_reuse_stale_tree_cache_pid4_gaps_and_null_unknowns`, and the C# test `NullRamLateArrival_ProducesZeroFabricatedHistoryPoints`. Add a test in which `psinfo` sleeps for 2.5 s and the first rows still arrive at once. Add a unit test that a tree merge leaves CPU values unchanged.

**Size.** 60 to 90 lines.

## 3. Follow up at once after a slow first sample

**Mechanism.** CPU % needs two samples, and a first sample slower than 1,000 ms waits the full 5 s backoff instead of the 400 ms follow-up.

**Evidence.** `monitor.rs:862-870`. The condition at `:865` turns the follow-up off.

**Measurement.** In one run of the unmodified runner at 1,438 rows, the first event came at 9,598 ms and the first CPU % at 19,334 ms (n = 1). The gap is the 5,000 ms wait plus a 4,730 ms sample. The wait is a constant, so one run is enough to show it.

**Expected gain.** 5,000 - 400 = 4,600 ms, or 24% of the time to the first CPU %. At 439 processes the first sample takes 671 ms without `psinfo`, so the follow-up already applies.

**Invariants.** The sample gap stays inside the 0.15 s to 30 s window that `compute_core_wall_delta` accepts. The backoff still applies from the second sample on.

**Files.** `monitor.rs`.

**Tests.** No test covers the second event after a slow first sample. Add one with a fake `pslist` that sleeps for 1,500 ms.

**Size.** One condition and one test.

## 4. Start the UI before discovery

**Mechanism.** The runner starts `SysHub.UI.exe` only after discovery, the tray icon, and the monitor thread are ready, although the UI needs longer than that to say `hello`.

**Evidence.** Discovery is at `core.rs:199`, the pipe server at `:202-206`, the tray at `:221-226`, and the UI start last at `:256-264`. The UI creates its window only after `hello` succeeds (`App.xaml.cs:60-71`).

**Measurement.** Instrumented runner with the published UI, eight interleaved cold starts per side:

| Interval | Order | n | Min | Median | P95 | Max |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| Settings loaded to UI process started | Today | 8 | 97 ms | 203 ms | 569 ms | 655 ms |
| Settings loaded to UI process started | UI first | 8 | 5 ms | 6 ms | 12 ms | 15 ms |
| Runner start to `hello` | Today | 8 | 780 ms | 1,481 ms | 2,006 ms | 2,181 ms |
| Runner start to `hello` | UI first | 8 | 561 ms | 917 ms | 1,162 ms | 1,219 ms |

**Expected gain.** About 200 ms, which is the block that moves (203 - 6 ms). That is 13% of the 1,481 ms to `hello`. The table shows a larger difference, but a change cannot save more than the block it moves, so the rest is noise. In the "UI first" runs the runner was ready at least 378 ms before the UI said `hello`.

**Invariants.**

- The pipe reader closes a client that is not authenticated within 5 s (`pipe.rs:38`), and only `handle_hello` on the actor authenticates it (`core.rs:1176`). Discovery must finish within that time. It took at most 311 ms in these runs, but a rescan under load took 679 ms.
- Set `UiLifecycleState::Launching` before the actor handles `hello`, or the runner rejects the UI with `unauthorized_role`.
- Keep the UI in `ui_job`, and keep `pending_open_target` and the "Initial UI launch failed" log.
- The client sees the same messages in the same order, so TLA+ models 1 and 5 still apply.

**Files.** `core.rs`.

**Tests.** `cold_start_open_target_forwarded_to_ui_exe`, `ui_open_after_hello_before_ui_ready_flushes_on_ui_ready`, and `live_protocol_smoke_and_ui_role_pid_enforcement` cover the area. Add a test in which a fake UI sends `hello` immediately and still receives the full catalog.

**Size.** 30 to 50 lines.

## 5. Remember an AppX container conflict

**Mechanism.** When another process owns the Store package's AppX container, every tool start first makes a `CreateProcessW` call that fails with `0xC0070005`, and then repeats it without the job list.

**Evidence.** `supervise.rs:789-811` makes the first call, `:1042-1062` chooses the fallback, and `:840-880` makes the second call.

**Measurement.** Instrumented build, `pslist -?` (which prints help and collects nothing), 50 starts. 48 of them conflicted, because other test runs on the machine were using Store tools.

| Step | n | Min | Median | P95 | Max |
| --- | ---: | ---: | ---: | ---: | ---: |
| First call, which fails | 48 | 69 ms | 232 ms | 843 ms | 2,359 ms |
| Second call, which succeeds | 48 | 61 ms | 238 ms | 647 ms | 808 ms |

**Expected gain.** 232 ms per tool start here, and 69 ms at the fastest. At 439 processes, 69 ms would be 20% of a 337 ms tick. It applies only to the Store edition while another Store Sysinternals process runs outside the runner, such as Process Explorer. In every other case the gain is zero.

**Invariants.** A fallback child is not in `cli_root`. Its `run_job` and the `FallbackRegistry` contain it instead, and both must stay. The memory has to expire, for example after 30 s, so that starts return to `cli_root` when the other process exits.

**Files.** `supervise.rs`.

**Tests.** `external_detached_store_msix_fallback_zero_orphans_and_preserves_external`, `fallback_app_quit_mid_inspect_leaves_zero_suspended_orphans`, and `supervisor_concurrent_session_job_isolation_and_store_msix_overlap` cover the fallback. Add a test that a second start during a conflict makes one call, and that starts return to `cli_root` after the memory expires.

**Size.** 30 to 40 lines.

## 6. Stop sampling while the window is minimized

**Mechanism.** The UI unsubscribes only when the user leaves the Live Monitor page, so a minimized window keeps the samplers running.

**Evidence.** `Views/LiveMonitorPage.xaml.cs:239` and `:250` are the only attach and detach calls. `wait_between_samples` (`monitor.rs:745-776`) looks at time and state, not at the window.

**Measurement.** In one instrumented run, five captures started after the window was minimized. They used 26.0 s of CPU in 55.3 s, which is 47% of one core.

**Expected gain.** All of that CPU while the window is minimized. At 439 processes, three ticks run `pslist` four times: 4 x 337 ms of CPU in 7,345 ms, or 18% of one core.

**Invariants.** Keep the poll state `Active` and only lengthen the wait. Model 2 then still holds, because the runner and the UI agree on the state. Sample again within one interval of a restore. The charts will have a gap for the minimized time, so the operator should confirm that this is acceptable.

**Files.** `monitor.rs`, `core.rs` (which already has `ui_hwnd`), and `win32.rs` for `IsIconic`.

**Tests.** None cover this. Add one with a test window that is minimized and then restored.

**Size.** 40 to 60 lines.

## 7. Run `pslist` and `pslist -t` together

**Mechanism.** On every third tick the two runs happen one after the other, although neither uses the other's output.

**Evidence.** `monitor.rs:1021-1028` and `:1102-1115`.

**Measurement.** Ten interleaved rounds:

| Tree tick | n | Min | Median | P95 | Max |
| --- | ---: | ---: | ---: | ---: | ---: |
| In turn (today) | 10 | 6,604 ms | 12,173 ms | 13,799 ms | 14,343 ms |
| Together | 10 | 3,115 ms | 5,653 ms | 7,080 ms | 7,225 ms |

The median round took half as long (ratio 0.50, range 0.36 to 0.72, p = 0.0004). Running together took no longer than `pslist` alone (p = 0.71).

**Expected gain.** After rank 2, the rows do not arrive any sooner. The tree tick itself gets shorter: 12,173 to 5,653 ms here, and 671 to about 350 ms at 439 processes. CPU use stays the same.

**Invariants.** This breaks two guarantees that tests assert:

- `single_flight_proof_with_slow_3s_fake_sampler` requires a peak of one running sampler (`runner_integration.rs:1022`). `docs/STATE_MACHINES.md` row R7 says the same.
- `wt_ampersand_live_cmd_and_paused_refresh_error_persistence` requires that `pslist -t` never starts when `pslist` returns no rows (`:2081-2090`).

Cancellation and the AppX fallback do hold. One `CancelSignal` already tracks several jobs (`supervise.rs:83-93`). In 52 rounds that started three Store tools at the same moment, all 156 starts succeeded. Half of those rounds split the tools across two job roots, which forces the fallback.

**Files.** `monitor.rs` and `tests/runner_integration.rs`. **Other files:** `docs/STATE_MACHINES.md` and `docs/ARCHITECTURE.md`.

**Tests.** Both tests above would have to change on purpose, to "one sample in flight". Add a test that cancels both children at once.

**Size.** 80 to 120 lines. Do it only if tree ticks are still too slow after rank 2.

## Measured and not worth doing

| Idea | Number | Verdict |
| --- | --- | --- |
| Keep one `pslist -s` process alive | Each refresh costs 4,859 to 5,719 ms of CPU, the same as a new run (4,984 and 5,797 ms) | No gain. `-s` also refuses redirected output |
| Start tools with `DETACHED_PROCESS` to avoid `conhost.exe` | 51.2 to 38.6 ms per start (n = 30, p < 0.001) | Saves 4% of a 337 ms tick. One of 8 detached `pslist` runs exited 0 with no output, against 0 of 8 today |
| Make `run_capture_with_jobs` cheaper | 57.0 ms supervised, 51.2 ms plain start with pipes (n = 30, p = 0.26). Job, pipes, `NUL`, and attach take 0.08 ms | Inside the noise |
| Run a copy of the tools outside `WindowsApps` | 129.6 ms from the Store package, 54.5 ms from a copy (n = 30, p < 0.001) | Saves 75 ms per start, but the copies sit in a user-writable folder, which an elevated runner must refuse (`docs/SECURITY.md:64`) |
| `opt-level` 2 or 3 | Parse to encoded frame: 1.87, 1.51, and 1.61 ms per tick for `s`, 2, and 3 (n = 358). Start to `hello`: 171, 174, and 173 ms (n = 15, p > 0.7) | At most 0.4 ms of a 337 ms tick. The binary grows from 1,287,680 bytes to 1,541,120 or 1,670,656 |
| Encode events without a `serde_json::Value` step | 1.06 ms per tick at 407 rows for both steps | 0.3% of a tick. Needs `protocol.rs` |
| Faster pipe reads and writes | One `WriteFile` per frame, at most 2.0 ms for 333 KB. A request with no work takes 0.1 ms round trip | No visible cost |
| Cache discovery | 50.6 ms (n = 20, range 45.7 to 84.4), of which file versions take 21.0 ms | Rank 4 hides it at startup. Otherwise it runs only on a user's rescan |
| Move `tools.rescan` off the actor | 111 ms on the actor (n = 20, range 72 to 679) | Only on a user's click |
| Reduce idle wake-ups | 0 ms of CPU in 62 s | Nothing to remove |

## Answers to the audit questions

1. **First sample.** 12,959 ms in turn, 6,183 ms together, 5,765 ms for `pslist` alone. See rank 2.
2. **Tree ticks.** 12,173 ms in turn, 5,653 ms together. At 439 processes a tree tick takes 671 ms, which is 67% of the 1,000 ms threshold, and about 350 ms together. A power law through the two measured points puts today's crossing at roughly 520 processes and the combined one at roughly 670. Here, every tick crosses it.
3. **Spawn overhead.** About 6 ms, inside the noise. A Store tool costs 75 ms more to start than a plain copy of the same file.
4. **Pipe path.** `hello` is 86.5 KB. `monitor.processes` is 95 KB at 407 rows and 326 KB at about 1,420. The runner writes each frame with one call. The C# client reads 16 KB at a time, so a 326 KB frame takes about 20 reads. The actor copies each frame once per client and spends about 5 ms per event at 1,420 rows.
5. **Actor and discovery.** Actor time per request at the median (n = 20 or more): `hello` 1.1 ms, `settings.patch` 8.5 ms, `pin.set` 10.0 ms, `tools.rescan` 111 ms. Every rescan repeats the full discovery and clears the hardware data, so `psinfo` runs again. The pipe accepts clients 153 ms after process start and `hello` completes at 171 ms (n = 15, medians). Before that, one step dominates the time that the runner controls. The instrumented cold starts (n = 8, busy machine) split as follows:

   | Step | Min | Median | Max |
   | --- | ---: | ---: | ---: |
   | Process start to `main` | 51 ms | 169 ms | 525 ms |
   | Single-instance check | 0.6 ms | 1.8 ms | 55 ms |
   | Settings | 1.4 ms | 1.9 ms | 47 ms |
   | Discovery | 73 ms | 138 ms | 311 ms |
   | Pipe server | 0.1 ms | 0.1 ms | 0.4 ms |
   | Tray icon (after the pipe opens) | 18 ms | 24 ms | 336 ms |

   Reading the manifest and the version of each tool takes 113 ms of the 138 ms. The catalog is parsed once per process, in 0.2 ms.

6. **Idle cost.** No timer runs while the runner is idle. The actor, the forwarders, the monitor, the tray, and the pipe threads all block without a timeout. Over 62 s, five idle runners used 0 ms of CPU, 1.1 to 3.0 million cycles, and 2 to 38 context switches each.
7. **Release profile.** The difference does not matter end to end. See the table above.

## Memory and handles after use

Repeated tool starts do not leak. Handles rose from 156 to 230 after the first captures and to 299 after the first Store starts. They then stayed between 297 and 299 through 60 Store starts, and private memory settled at 8.1 MB in the probe.

A runner that had sampled twice held 6.0 MB of private memory and 311 handles, against 3.4 to 3.9 MB and 234 to 240 handles before. It used 0 ms of CPU over the next 30 s.

## Limits of this audit

- The machine never had fewer than about 850 processes. Figures for 439 processes are arithmetic on those earlier medians. Measure ranks 1 to 3 again on a typical machine.
- Ranks 3 and 6 each rest on one run.
- `tcpvcon` was measured only four times: 3,394 to 8,716 ms, with 93% of that as CPU at the median. Its limit is 10 s, so the Connections tab may fail next as the process count grows.
- The audit did not cover the C# client, Process Inspector, or `acquire`.
