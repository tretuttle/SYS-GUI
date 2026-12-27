# Rust runner benchmarks

Three benches measure `SysHub.exe`. Use them to accept or reject a change to `native/syshub-runner`. The bench code was frozen with the baseline below. The micro bench changed three times after that, and [Results after the performance work](#results-after-the-performance-work) says what each change did to the numbers. If you change a bench again, record a new baseline.

The commit ids in this file come from the development history of the branch. A public history that was squashed does not contain them. The public base commit `a996221` holds the same runner and client code as `866dcbe`.

| Bench | What it answers | Run time |
| --- | --- | ---: |
| [`micro_hotpath`](../../native/syshub-runner/benches/micro_hotpath.rs) | How much time and how many heap allocations one Live Monitor tick costs inside the process | 1 min |
| [`e2e_runner`](../../native/syshub-runner/benches/e2e_runner.rs) | What a client on the named pipe sees from a real `SysHub.exe`: start, discovery, first frame, steady ticks, RPC latency, stream throughput | 2 min per runner without the `_real` scenarios |
| [`ui_spawn`](../../native/syshub-runner/benches/ui_spawn.rs) | How long after its own start the runner has started the window process, and when that process has an answer to `hello`. `fake_tool` stands in for the window. | under 1 min |

`e2e_runner` starts `SysHub.exe` 61 times per runner without the `_real` scenarios. It passes `--no-ui --no-tray`, so a runner built from this branch shows no window and no tray icon. A baseline exe built from 866dcbe does not know `--no-tray` and registers a tray icon on every start, before it answers `hello`. `cold_start` then credits a candidate with the time of that icon, which a user with a tray icon does not save. For `cold_start`, use a baseline that knows the option, such as commit `581cc00` or later. Run the bench only on a machine or virtual machine that nobody is using. `micro_hotpath` starts no other process.

## Run the regression gate

One script runs the checks that a change must keep green, and prints one table.

```powershell
pwsh docs\perf\Invoke-Gate.ps1
pwsh docs\perf\Invoke-Gate.ps1 -Level Full -RequireLiveSuite -Jobs 8
```

- Level `Unit` is the default. It runs both `clippy` checks, the unit, parser, trust, inspection, and allocation tests, the micro bench self-checks, the release build, and `dotnet test` in Debug and Release. It also builds the WinUI app in Release and in the headless capture configuration, because the tests compile only the service files that the test project links. It starts no `SysHub.exe`.
- Level `Full` adds the integration tests, `e2e_runner` with the fake tools, and the `ui_spawn` bench. These start live runners. Use this level only on a machine or virtual machine that nobody is using.
- `-RequireLiveSuite` makes the integration tests fail when the Sysinternals Suite is not installed. Without it they skip their live parts and still pass. It applies to level `Full` only.
- `-Jobs` sets the number of build jobs. The default is 2.

The script writes one log per step. A step fails when its command cannot start or exits with a code other than 0. The test, bench, and app build steps also fail when their log shows no work, such as a test count of 0, an empty log, or a skipped round of `e2e_runner`. The two `clippy` steps, the release build, and the `ui_spawn` bench are judged by their exit code only. The script exits with code 1 when a step fails, or when it leaves more runner processes alive than it found. `-SelfTest` checks five outcomes with stand-in steps. It uses its own patterns, so it cannot see a broken pattern of a real step.

The two app build steps are a compile check with `dotnet build`. The release build uses Visual Studio MSBuild through `Scripts/Build-Release.ps1`, which packaging needs, and the gate does not run it. A green gate does not prove the release build.

Level `Full` does not run the elevated tests. For those, start an elevated shell and build with `--features test-elevated-custom-dir`, as `docs/TESTING_AND_DEMOS.md` describes.

## Compare a candidate with the baseline

Run every command in this file from the repository root. Build the baseline exe once. `cargo` must run inside the crate folder, because `.cargo/config.toml` there sets `+crt-static` and Cargo reads it from the current directory.

```powershell
$base = Join-Path $env:TEMP 'syshub-866dcbe'
git archive --format=zip -o "$base.zip" 866dcbe native/syshub-runner Assets/AppIcon.ico
Expand-Archive "$base.zip" $base
Push-Location "$base\native\syshub-runner"
cargo build --release --locked --bin SysHub
Copy-Item target\release\SysHub.exe "$env:TEMP\SysHub-866dcbe.exe"
Pop-Location
Remove-Item "$base.zip", $base -Recurse
```

Build the candidate and the fake tools in your own checkout, then pass both exes to one bench process. The bench runs them in turn, round by round, so both sides see the same load.

```powershell
Push-Location native\syshub-runner
cargo build --release --locked --example fake_tool --bin SysHub
cargo bench --locked --bench e2e_runner -- `
	--runner "baseline=$env:TEMP\SysHub-866dcbe.exe" `
	--runner "candidate=$PWD\target\release\SysHub.exe" `
	--scenario cold_start --scenario discovery --scenario rpc_roundtrip `
	--scenario stream_throughput --scenario monitor_processes_fake `
	--scenario monitor_connections_fake --json-out "$env:TEMP\e2e.jsonl"
Pop-Location
```

Without `--runner`, the bench measures the `SysHub.exe` that Cargo builds for it. Without `--scenario`, it runs all eight.

The two `_real` scenarios start the installed Sysinternals tools. On a loaded machine they take more than 10 minutes and fail, so run them only when `pslist -nobanner` finishes in less than 0.5 s. See [Known gaps](#known-gaps).

| Flag | Meaning |
| --- | --- |
| `--runner <label>=<path>` | Adds a runner. The first one is the base of every comparison. |
| `--scenario <name>` | Limits the run to one scenario. Repeat the flag for more. |
| `--rounds <n>` | Rounds per scenario and runner. The default is 10. |
| `--fake-sleep-ms <n>` | How long each fake tool sleeps, for every `--runner` after the flag. The default is 100. |
| `--fake-tool <path>` | Path to `fake_tool.exe`. The default is the copy next to the built `SysHub.exe`. |
| `--json-out <file>` | Writes one JSON line per scenario and runner, with the median of every round. |

The micro bench compiles the library into itself, so each commit has its own bench exe:

```powershell
Push-Location native\syshub-runner
cargo bench --locked --bench micro_hotpath -- --label candidate --json-out "$env:TEMP\micro.jsonl"
Pop-Location
```

`allocs` and `alloc bytes` compare directly with the table below. Times do not. The same code ran 1.2 to 1.6 times slower one hour later, because other builds had loaded the machine. To compare times, build the bench exe of both commits and alternate them. Commit 866dcbe has no benches, so take the commit that added this file. Its production code is the same. In a history that was squashed, that commit is the squash itself and holds the candidate's code, so build the baseline from the public base commit with this bench copied in. Its fixtures are the older captured ones, which changes an allocation count by less than 1 %. Alternate at least five runs of each exe, because single runs on a shared machine differ by more than most changes.

```powershell
function Build-MicroBench($Crate) {
	Push-Location $Crate
	$lines = cargo bench --locked --bench micro_hotpath --no-run --message-format=json 2>$null
	Pop-Location
	($lines | ConvertFrom-Json | Where-Object { $_.executable -and $_.target.name -eq 'micro_hotpath' }).executable
}
$commit = git log --diff-filter=A --format=%h -1 -- docs/perf/BENCHMARKS.md
$base = Join-Path $env:TEMP 'syshub-micro-base'
git archive --format=zip -o "$base.zip" $commit native/syshub-runner Assets/AppIcon.ico
Expand-Archive "$base.zip" $base
$baseline = Build-MicroBench "$base\native\syshub-runner"
$candidate = Build-MicroBench 'native\syshub-runner'
1..5 | ForEach-Object {
	& $baseline --label baseline --json-out "$env:TEMP\micro-baseline-$_.jsonl"
	& $candidate --label candidate --json-out "$env:TEMP\micro-candidate-$_.jsonl"
}
Remove-Item "$base.zip", $base -Recurse
```

`--filter <text>` limits the micro bench to cases whose name contains the text.

Both benches exit with code 1 when an output check fails, and with code 2 on a bad flag. Reject every number from a run that reports errors.

Before it prints a number, the micro bench checks its own allocation counter against a `Vec` of known size, on its own thread and on a second one. Each line of its JSON output carries `errors` and `failedChecks`, the build `profile`, `highPriority` (whether the bench could raise its priority), and `benchSource`, a hash of the bench file. Two runs with different `benchSource` values come from different bench code. Their allocation counts still compare, unless [Results after the performance work](#results-after-the-performance-work) says otherwise. Compare their times only as a pair of alternated runs.

## Decide with the metric that noise cannot move

Wall time on a shared machine depends on what else runs. Decide in this order:

1. **Counts.** `allocs`, `alloc bytes`, `*_tool_runs`, and `*_serial_tool_runs` repeat exactly for the same input. Any difference is real. A difference of `-0.00` in `*_serial_tool_runs` is floating-point rounding.
2. **Runner CPU.** The `*_cpu_ms` metrics count processor cycles of the runner process, so waiting adds nothing to them.
3. **Wall time.** Read the `paired by round` table of one run. Never compare two separate runs, and never compare a run with the tables in this file.

For CPU and wall time, accept a difference only when both conditions hold:

- The paired median is larger than the paired median in the [noise floor](#noise-floor) table.
- At least 9 of 10 rounds have the same sign.

One condition alone is not enough. Two copies of the same exe differed in `idle_private_kib` in 9 of 10 rounds.

A change that overlaps two tool runs lowers `first_serial_tool_runs` and leaves CPU alone. A change that drops a tool run lowers `*_tool_runs`. A cheaper parser lowers `allocs`.

The bench, the runner, and the fake tools run at high priority. At normal priority the other builds on the machine decided when they got a processor, and a planted change of 400 ms disappeared in the noise. Tools of the Microsoft Store package keep normal priority.

## Micro bench cases

The number after `@` is the row count. `@407` uses the fixtures in `native/syshub-runner/tests/fixtures`. They are generated by `generate_fixtures.py` in that folder and contain no data from a real machine. `@250`, `@500`, and `@1000` use fixture rows with new PIDs.

| Case | Work inside the clock |
| --- | --- |
| `decode_bytes/*` | Raw tool output to `String`, including the free of that `String` |
| `parse_*` | Decoded text to rows, including the free of those rows |
| `ingest/fresh_tree` | `ProcessMetricsState::ingest` on a tick that ran `pslist -t` |
| `ingest/cached_tree` | The same on a tick that reused the last tree |
| `encode/*` | `encode_event_frame(type, &event)` on a borrowed event, as `core.rs` calls it. At the baseline it was `encode_event(&EventEnvelope::new(..))` on an owned event. |
| `full_tick/*` | Decode, parse, ingest, and encode in one call |

Every ingest case replays two polls that are 2 s apart. The bench primes the state with the first poll outside the clock and times only the second, so each timed tick computes real CPU percentages. Ten rows gain 0.32 s of CPU time and the idle process gains 28.8 s, which must give 1.0 % per row and 10.0 % for the system. The bench checks both values.

`bytes` is the tool output that a case consumes. For `encode/*`, `bytes` is the size of the JSON frame.

The micro bench ignores tool processes, threads, the pipe, and cold caches. Production runs one tick every 2 s, so its caches are cold and the same work costs more. The fixtures end lines with LF. Live tools print CRLF, which adds one byte per row.

A change to the signature of a public function breaks the build of this bench. Adapt the call and keep the case names. The `full_tick` cases go from raw bytes to the final frame, so they stay comparable when the types between the stages change.

## End-to-end scenarios

| Scenario | One round | Ignores |
| --- | --- | --- |
| `cold_start` | Starts the runner, connects, gets the `hello` reply, waits 500 ms, reads memory | `SysHub.UI.exe`, and the first start after a reboot. An unrecorded start warms the file cache. |
| `discovery` | 10 `tools.rescan` calls against the installed Suite | A cold file cache |
| `monitor_processes_fake` | `monitor.set`, first frame, then 3 ticks with fake tools that sleep 100 ms and print 3 rows | Payload size |
| `monitor_processes_real` (not measured) | The same with the installed `psinfo` and `pslist` | |
| `monitor_connections_fake` | `monitor.set`, first frame, then 2 ticks with a fake `tcpvcon` that prints 2 rows at once | Payload size |
| `monitor_connections_real` (not measured) | The same with the installed `tcpvcon` | |
| `rpc_roundtrip` | 500 `monitor.inspect.cancel` calls, one after another, with no inspect session open | Handler work and concurrent clients |
| `stream_throughput` | `run.start` on a tool that writes 8 MiB one 64-byte line at a time, then on one that writes 64 MiB in 4 KiB blocks | Slow clients, and UTF-16 or OEM decoding |

| Metric | Meaning |
| --- | --- |
| `connect_ms`, `hello_ms` | From just before the process start to the open pipe and to the complete `hello` reply. The client retries every 0.25 ms. |
| `first_frame_ms` | From sending `monitor.set` to the complete first `monitor.processes` or `monitor.endpoints` frame |
| `first_psinfo_ms` | From sending `monitor.set` to the `monitor.hardware` event, which the runner sends when `psinfo` is done |
| `*_sample_ms` | `sampleDurationMs`, as the runner reports it. It covers the `pslist` runs or the `tcpvcon` run, but not `psinfo`. |
| `first_rest_ms` | First frame minus `psinfo` minus sample. What remains is ingest, encode, and the pipe. |
| `stats_*`, `tree_*` | Ticks that ran `pslist` only, and ticks that also ran `pslist -t` |
| `followup_interval_ms`, `*_interval_ms` | Time between two frames. The follow-up is the early second sample, 400 ms after the first. |
| `*_tool_runs` | Tool processes that started since the previous frame |
| `*_serial_tool_runs` | How many of those tool runs ran one after another. Load stretches every tool alike, so the value moves only when the runner overlaps tools. |
| `*_tools_alive_ms` | Time during which at least one tool process existed |
| `*_cpu_ms` | Processor time of the runner process, from `QueryProcessCycleTime` |
| `cpu_getprocesstimes_ms` | The same from `GetProcessTimes`, which moves in steps of 15.625 ms and is too coarse for one tick |
| `lines_*`, `blocks_*` | The two stream generators. `*_generator_alone_mib_s` is the generator with a plain reader behind it, and `*_client_busy_percent` is the share of one core that the bench itself used. |
| `machine_busy_percent` | Processor load of the whole machine during the round |

`*_tool_runs`, `*_serial_tool_runs`, and `*_tools_alive_ms` come from a job object around the runner. Windows moves tools of the Microsoft Store package into the package's own job, so these metrics are missing in the `_real` scenarios on a Store install.

In the `_real` scenarios `missing tool` and `EULA required` count as skipped rounds. Any other error status of the monitor ends the round and counts as an error.

The bench starts every runner with `--instance perf-bench-<pid>-<n> --no-ui --no-tray`. It writes `autoAcceptEula: false` into the instance's `settings.json` before the start and stops if the `hello` reply disagrees, because a fresh instance defaults to `true` and real tools would then write their EULA key. At the end of a session it sends `app.quit`, kills the runner after 5 s if it is still there, and deletes the instance folder. A killed bench takes its runners with it, and the next bench deletes the folders it left.

## Baseline at 866dcbe

Measured on 24 December 2026 between 17:45 and 18:15 on an x64 desktop with 16 logical processors and Windows 11. Three other sets of builds and tests ran at the same time. The machine ran 1,200 to 1,600 processes at 80 to 100 % load.

The raw results are in [`results/866dcbe`](results/866dcbe):

- `micro.jsonl` holds the micro bench.
- `e2e-aa.jsonl` holds 10 rounds of every measured scenario with the 866dcbe exe under two labels.
- `planted-sleep.jsonl`, `planted-delay.jsonl`, and `planted-delay.patch` hold the [sensitivity](#sensitivity) runs.
- `real-tools-failed.jsonl` holds the failed runs of the two `_real` scenarios. It is not a baseline.

### Micro bench

30 samples per case, each at least 20 ms long. All 123 output checks passed. These rows were measured on the captured fixtures that the branch later replaced with generated ones.

| Case | Rows | Bytes | Min µs | Median µs | p95 µs | MB/s | Allocs | Alloc bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `decode_bytes/pslist@407` | 407 | 31,187 | 2.90 | 3.19 | 3.45 | 9,764 | 3 | 93,561 |
| `decode_bytes/pslist_tree@407` | 407 | 31,085 | 2.99 | 3.21 | 3.47 | 9,693 | 3 | 93,255 |
| `parse_pslist_stats@407` | 407 | 31,187 | 244.4 | 283.7 | 299.6 | 109.9 | 1,650 | 141,072 |
| `parse_pslist_tree@407` | 407 | 31,085 | 178.5 | 202.0 | 221.1 | 153.9 | 1,245 | 163,841 |
| `ingest/fresh_tree@407` | 407 | 62,272 | 219.3 | 234.1 | 243.8 | 266.1 | 1,781 | 160,194 |
| `encode/monitor.processes@407` | 407 | 94,862 | 1,016 | 1,075 | 1,196 | 88.2 | 7,779 | 1,141,817 |
| `full_tick/fresh_tree@407` | 407 | 62,272 | 1,714 | 1,848 | 2,020 | 33.7 | 12,461 | 1,793,740 |
| `ingest/cached_tree@407` | 407 | 31,187 | 200.5 | 214.5 | 223.1 | 145.4 | 1,781 | 160,194 |
| `full_tick/cached_tree@407` | 407 | 31,187 | 1,456 | 1,580 | 1,711 | 19.7 | 11,213 | 1,536,644 |
| `decode_bytes/tcpvcon` | 249 | 13,031 | 1.18 | 1.29 | 1.34 | 10,096 | 3 | 39,093 |
| `decode_bytes/psinfo_utf16` | 16 | 1,392 | 0.53 | 0.59 | 0.62 | 2,370 | 3 | 3,497 |
| `parse_tcpvcon_csv` | 249 | 13,031 | 224.1 | 241.5 | 260.3 | 54.0 | 2,614 | 95,386 |
| `parse_psinfo` | 16 | 696 | 1.36 | 1.46 | 1.54 | 478.1 | 3 | 46 |
| `encode/monitor.endpoints` | 138 | 28,879 | 216.7 | 228.2 | 243.7 | 126.6 | 2,090 | 179,431 |

Allocations and time grow in proportion to the row count:

| Case | Allocs at 250 | 407 | 500 | 1,000 rows | Min µs at 250 | 407 | 500 | 1,000 rows |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `parse_pslist_stats` | 1,021 | 1,650 | 2,025 | 4,057 | 152.6 | 244.4 | 322.0 | 648.5 |
| `parse_pslist_tree` | 772 | 1,245 | 1,520 | 3,046 | 111.4 | 178.5 | 219.8 | 441.5 |
| `ingest/fresh_tree` | 1,152 | 1,781 | 2,153 | 4,152 | 145.2 | 219.3 | 265.7 | 555.6 |
| `ingest/cached_tree` | 1,152 | 1,781 | 2,153 | 4,152 | 132.8 | 200.5 | 247.1 | 491.9 |
| `encode/monitor.processes` | 4,795 | 7,779 | 9,546 | 19,047 | 587.3 | 1,016 | 1,204 | 2,570 |
| `full_tick/fresh_tree` | 7,746 | 12,461 | 15,250 | 30,308 | 1,018 | 1,714 | 2,009 | 4,241 |
| `full_tick/cached_tree` | 6,971 | 11,213 | 13,727 | 27,259 | 872.9 | 1,456 | 1,811 | 3,972 |

### End-to-end

Values of the label `baseline`, 10 rounds per scenario. "Not measured" means that the baseline or the sensitivity check is incomplete. See [Known gaps](#known-gaps).

| Scenario | Metric | n | Min | Median | p95 | Max | Range |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `cold_start` | `hello_ms` | 10 | 110.6 | 119.7 | 167.2 | 167.2 | 56.5 |
| `cold_start` | `cpu_ms` | 10 | 99.9 | 107.0 | 112.7 | 112.7 | 12.7 |
| `cold_start` | `idle_private_kib` | 10 | 3,672 | 3,792 | 3,920 | 3,920 | 248.0 |
| `cold_start` | `idle_working_set_kib` | 10 | 16,156 | 16,176 | 16,232 | 16,232 | 76.0 |
| `discovery` | `rescan_ms` | 100 | 57.4 | 66.2 | 73.6 | 118.1 | 60.7 |
| `discovery` | `rescan_cpu_ms` | 100 | 56.6 | 64.7 | 69.2 | 71.7 | 15.1 |
| `monitor_processes_fake` | `first_frame_ms` | 10 | 410.9 | 425.1 | 972.1 | 972.1 | 561.2 |
| `monitor_processes_fake` | `first_cpu_ms` | 10 | 6.41 | 6.75 | 6.93 | 6.93 | 0.52 |
| `monitor_processes_fake` | `stats_sample_ms` | 20 | 129.0 | 135.0 | 166.0 | 186.0 | 57.0 |
| `monitor_processes_fake` | `stats_cpu_ms` | 20 | 2.03 | 2.26 | 2.47 | 2.47 | 0.44 |
| `monitor_processes_fake` | `stats_interval_ms` | 10 | 2,136 | 2,145 | 2,197 | 2,197 | 60.4 |
| `monitor_processes_fake` | `tree_sample_ms` | 10 | 265.0 | 269.0 | 341.0 | 341.0 | 76.0 |
| `monitor_processes_fake` | `tree_cpu_ms` | 10 | 3.94 | 4.29 | 4.49 | 4.49 | 0.54 |
| `monitor_processes_real` | not measured | | | | | | |
| `monitor_connections_fake` | `first_frame_ms` | 10 | 37.9 | 44.9 | 83.6 | 83.6 | 45.7 |
| `monitor_connections_fake` | `sample_ms` | 20 | 34.0 | 50.0 | 131.0 | 135.0 | 101.0 |
| `monitor_connections_fake` | `cpu_ms` | 20 | 2.05 | 2.31 | 2.51 | 2.86 | 0.81 |
| `monitor_connections_fake` | `interval_ms` | 20 | 2,040 | 2,055 | 2,148 | 2,149 | 109.5 |
| `monitor_connections_real` | not measured | | | | | | |
| `rpc_roundtrip` | `round_trip_us` | 5,000 | 20.2 | 27.3 | 41.9 | 281.6 | 261.4 |
| `rpc_roundtrip` | `runner_cpu_us_per_call` | 10 | 27.0 | 27.8 | 29.0 | 29.0 | 1.95 |
| `stream_throughput` | `lines_mib_s` | 10 | 41.1 | 42.5 | 43.9 | 43.9 | 2.79 |
| `stream_throughput` | `lines_generator_alone_mib_s` | 10 | 45.3 | 54.4 | 56.2 | 56.2 | 10.9 |
| `stream_throughput` | `lines_cpu_ms_per_mib` | 10 | 29.7 | 30.5 | 32.0 | 32.0 | 2.21 |
| `stream_throughput` | `blocks_mib_s` | 10 | 275.9 | 320.7 | 375.7 | 375.7 | 99.9 |
| `stream_throughput` | `blocks_generator_alone_mib_s` | 10 | 567.9 | 827.4 | 878.8 | 878.8 | 311.0 |
| `stream_throughput` | `blocks_client_busy_percent` | 10 | 24.2 | 27.9 | 32.3 | 32.3 | 8.11 |
| `stream_throughput` | `blocks_cpu_ms_per_mib` | 10 | 3.21 | 3.29 | 3.37 | 3.37 | 0.17 |

Work and errors of the same runs:

| Scenario | Frames | Rows | Bytes | Tool runs | Errors | Rounds with a result |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `cold_start` | 10 | 760 | 865,029 | 0 | 0 | 10/10 |
| `discovery` | 100 | 7,600 | 8,610,320 | 0 | 0 | 10/10 |
| `monitor_processes_fake` | 40 | 120 | 38,162 | 70 | 0 | 10/10 |
| `monitor_processes_real` | not measured | | | | | |
| `monitor_connections_fake` | 30 | 60 | 17,374 | 30 | 0 | 10/10 |
| `monitor_connections_real` | not measured | | | | | |
| `rpc_roundtrip` | 5,000 | 0 | 238,940 | 0 | 0 | 10/10 |
| `stream_throughput` | 46,002 | 0 | 770,751,128 | 0 | 0 | 10/10 |

## What limits each number

| Number | Limiter | Evidence |
| --- | --- | --- |
| Cold start, 120 ms | Runner CPU | `cpu_ms` is 107 ms, which is 89 % of `hello_ms`. One discovery costs 65 ms of that CPU. |
| Discovery, 66 ms | File-system calls on the main thread | CPU is 98 % of the wall time, and only the main thread uses any. An in-process profile of the whole call took 66.3 ms: 26.7 ms to read 76 version resources, 12.0 ms to canonicalize paths, and 3.6 ms for each pass that checks 76 files. Discovery makes several such passes. The manifest parse takes 0.6 ms. |
| RPC round trip, 27 µs | Four thread hand-offs | One call costs 27.8 µs of CPU, shared by the pipe writer (28 %), the main thread (27 %), the pipe reader (23 %), and the forwarder (22 %). |
| Stream of lines, 42 MiB/s | One write and one read system call per 64-byte line | The runner spends 1.9 µs of CPU per line. The generator alone reaches 54 MiB/s, so this number can rise by 28 % at most. |
| Stream of blocks, 321 MiB/s | Hand-offs between the stages, not one busy thread | The busiest thread is `syshub-str-batch` with 55 % of a core. The generator alone reaches 827 MiB/s and the client uses 28 % of a core, so neither is the limit. |
| First frame with fakes, 425 ms | Three tool runs, one after another | A tool process is alive for 415 of the 425 ms. `first_serial_tool_runs` is 3. |
| Runner CPU per fake tick, 2.3 ms | Starting one process and reading its pipes | It grows by 2.2 ms with every tool run (2.3, 4.3, and 6.7 ms for 1, 2, and 3 runs), and the payload is 3 rows. |
| Micro `full_tick` | `encode/monitor.processes` | It makes 62 % of the allocations of a tree tick and 69 % of the other ticks, and takes 59 % and 70 % of the minimum time. `EventEnvelope::new` builds a `serde_json::Value` tree and `encode_event` walks it again. |

The stages of the micro bench add up to the composite. Their allocations match `full_tick` exactly (12,461 and 11,213), and their minimum times match within 3 %.

## Results after the performance work

Measured on 25 December 2026 at commit `a5a5b14`. Only the micro bench ran for this table. [Overlapped samples and an earlier window](#overlapped-samples-and-an-earlier-window) has live numbers for two later changes.

The bench exe of the baseline (commit `a2aad20`, production code of 866dcbe) and the bench exe of the head ran in turn, five times each, at high priority. The load of the machine was not recorded during the run. Fifteen minutes later it was 35 % with about 600 processes. [`compare_micro.py`](compare_micro.py) pairs run n of one with run n of the other. The raw results are in [`results/a5a5b14/micro-ab`](results/a5a5b14/micro-ab).

```powershell
python docs\perf\compare_micro.py `
	--base (1..5 | ForEach-Object { "docs\perf\results\a5a5b14\micro-ab\base-$_.jsonl" }) `
	--cand (1..5 | ForEach-Object { "docs\perf\results\a5a5b14\micro-ab\cand-$_.jsonl" })
```

| Case | Allocs base | Allocs candidate | Change | Median µs base (range) | Median µs candidate (range) | Change | Candidate faster |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `decode_bytes/pslist@407` | 3 | 1 | -66.7 % | 2.2 (2.2 to 2.3) | 1.1 (1.0 to 1.1) | -53.2 % | 5/5 |
| `decode_bytes/pslist_tree@407` | 3 | 1 | -66.7 % | 2.3 (2.2 to 2.3) | 1.0 (1.0 to 1.0) | -54.3 % | 5/5 |
| `parse_pslist_stats@407` | 1,650 | 844 | -48.8 % | 157.7 (156.2 to 158.6) | 122.0 (120.3 to 124.6) | -22.7 % | 5/5 |
| `parse_pslist_tree@407` | 1,245 | 439 | -64.7 % | 115.4 (114.8 to 118.4) | 82.5 (81.4 to 84.1) | -28.5 % | 5/5 |
| `ingest/fresh_tree@407` | 1,781 | 1,326 | -25.5 % | 145.9 (144.5 to 149.1) | 91.5 (90.8 to 93.1) | -37.3 % | 5/5 |
| `encode/monitor.processes@407` | 7,779 | 11 | -99.9 % | 650.2 (633.6 to 661.6) | 185.3 (183.8 to 190.5) | -71.5 % | 5/5 |
| `full_tick/fresh_tree@407` | 12,461 | 2,622 | -79.0 % | 1,107.1 (1,084.4 to 1,110.7) | 484.6 (480.1 to 495.1) | -56.2 % | 5/5 |
| `ingest/cached_tree@407` | 1,781 | 1,326 | -25.5 % | 133.7 (132.8 to 141.4) | 86.4 (85.3 to 87.9) | -35.4 % | 5/5 |
| `full_tick/cached_tree@407` | 11,213 | 2,182 | -80.5 % | 964.2 (935.1 to 967.5) | 396.4 (392.4 to 403.7) | -58.9 % | 5/5 |
| `decode_bytes/tcpvcon` | 3 | 1 | -66.7 % | 0.8 (0.8 to 0.8) | 0.4 (0.4 to 0.4) | -51.7 % | 5/5 |
| `decode_bytes/psinfo_utf16` | 3 | 3 | +0.0 % | 0.4 (0.4 to 0.4) | 0.4 (0.4 to 0.4) | +3.0 % | 0/5 |
| `parse_tcpvcon_csv` | 2,614 | 1,029 | -60.6 % | 140.4 (139.8 to 141.2) | 83.3 (82.4 to 84.6) | -40.7 % | 5/5 |
| `parse_psinfo` | 3 | 3 | +0.0 % | 0.9 (0.9 to 1.0) | 0.9 (0.9 to 0.9) | -1.5 % | 4/5 |
| `encode/monitor.endpoints` | 2,090 | 9 | -99.6 % | 142.4 (139.4 to 143.3) | 51.3 (50.0 to 52.3) | -64.0 % | 5/5 |

- **A cached 407-row tick makes 2,182 allocations, down from 11,213, and takes 396 µs, down from 964 µs.** Of the 41 cases, 39 are faster in all five pairs with ranges that do not overlap. `parse_psinfo` did not change, and one case is slower.
- **The stages still add up to the composite.** Decode, parse, ingest, and encode make 1 + 844 + 1,326 + 11 = 2,182 allocations and take 1.1 + 122.0 + 86.4 + 185.3 = 394.8 µs.
- **What limits a tick now.** For time it is the encoder, with 47 % of a cached tick. It writes 96 KB of JSON for 407 rows without a value tree, so what remains is formatting numbers and escaping strings. For allocations it is `ingest` with 61 % and the `pslist` parser with 39 %.
- **`decode_bytes/psinfo_utf16` is 3 % slower in all five pairs.** That is 0.01 µs per call, and the runner makes the call once per `psinfo` run, at most every 30 s. The cause is probably the UTF-16 check that now runs before the UTF-8 fast path and again inside the decoder.
- **These times are lower than the baseline table above for the same code**, because the machine was quieter. That is why the comparison uses alternated runs.

`compare_micro.py` prints a note that the two sides ran all 41 cases on different input. That is the fixture swap in the first row below. The input sizes differ by -1.9 % to +7.7 %.

The two exes do not contain the same bench code. Three things changed, and only the first moves a count:

| Change after the baseline | Commit | Effect on the numbers |
| --- | --- | --- |
| Generated fixtures replace the captured ones | `a2e8f5a` | The same code makes 51 fewer allocations in a cached tick (10,412 to 10,361), so 51 of the 9,031 saved allocations come from the fixtures. `parse_tcpvcon_csv` makes 56 more, because the new file aggregates to 146 rows instead of 138. |
| The encode cases call `encode_event_frame` | `1f52f18` | None. All 41 cases kept their counts and bytes at that commit. |
| The bench counts allocations on every thread and checks its own counter | `b8d3bd7` | None on the counts of the 41 cases. |

### Overlapped samples and an earlier window

Measured on 26 December 2026 on Windows, on a private desktop, with about 361 processes and a machine that was 29 to 51 % busy. The base is commit `5764a46` in both tables. Each candidate is that commit with one series of changes. The two sides ran in turn, and the change is the median of the paired rounds. The code after both merges was not measured. The raw results are in [`results/5764a46`](results/5764a46).

The first series runs `psinfo` beside the first `pslist`, runs `pslist -t` beside `pslist` when a refresh needs both, and takes the next sample at once after a slow first one. The scenario is `monitor_processes_real`, with 12 rounds.

| Metric | Median ms base (range) | Median ms candidate (range) | Change | Candidate lower |
| --- | ---: | ---: | ---: | ---: |
| `first_frame_ms` | 1,436 (1,361 to 1,803) | 1,039 (971 to 1,179) | -413 ms | 12/12 |
| `tree_sample_ms` | 953 (912 to 1,109) | 532 (507 to 588) | -439 ms | 12/12 |
| `followup_interval_ms` | 872 (863 to 5,526) | 892 (856 to 958) | -16 ms | 9/12 |
| `stats_sample_ms` | 476 (449 to 570) | 476 (452 to 563) | -5 ms | 8/12 |
| `first_cpu_ms` | 93 (86 to 117) | 122 (119 to 135) | +28 ms | 0/12 |
| `tree_cpu_ms` | 56 (52 to 67) | 80 (75 to 90) | +24 ms | 0/12 |

- **The first process list appears about 0.4 s sooner, and a refresh of the process tree takes about half as long.** The ranges do not overlap.
- **It costs Runner CPU.** The first sample uses 28 ms more, and each refresh of the tree 24 ms more. A sample without the tree does not change.
- **`followup_interval_ms`** took about 5.5 s in some base rounds, after a slow first sample. In the candidate it stayed below 1 s in all 12.

The second series starts the window process before the Runner looks for tools. A helper outside the repository started the real window and read the times. The first round warmed the file cache, so it does not count, and 20 rounds are left.

| Time after the start of `SysHub.exe` | Median ms base (range) | Median ms candidate (range) | Change | Candidate lower |
| --- | ---: | ---: | ---: | ---: |
| The window process starts | 86 (82 to 99) | 32 (30 to 54) | -54 ms | 20/20 |
| The window is visible | 713 (665 to 779) | 650 (632 to 757) | -50 ms | 19/20 |
| The home page shows the tools | 912 (867 to 986) | 846 (827 to 974) | -52 ms | 19/20 |

## Noise floor

The same exe ran under two labels, A and B, for 10 rounds. `Paired median` is the median of B minus A within a round. `Largest single round` is the worst round.

| Scenario | Metric | Median A | Median B | Paired median | Largest single round | B lower |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| `cold_start` | `hello_ms` | 119.7 | 119.7 | -1.97 (-1.6 %) | ±47.5 | 6/10 |
| `cold_start` | `cpu_ms` | 107.0 | 107.0 | -0.58 (-0.5 %) | ±7.72 | 6/10 |
| `cold_start` | `idle_private_kib` | 3,792 | 3,884 | +112.00 (+3.0 %) | ±496.0 | 1/10 |
| `cold_start` | `idle_working_set_kib` | 16,176 | 16,184 | +4.00 (+0.0 %) | ±68.0 | 4/10 |
| `discovery` | `rescan_ms` | 66.2 | 66.5 | -0.43 (-0.7 %) | ±5.02 | 6/10 |
| `discovery` | `rescan_cpu_ms` | 64.7 | 64.0 | -0.82 (-1.3 %) | ±5.44 | 7/10 |
| `monitor_processes_fake` | `first_frame_ms` | 425.1 | 425.7 | -4.72 (-1.1 %) | ±546.4 | 8/10 |
| `monitor_processes_fake` | `first_cpu_ms` | 6.75 | 6.90 | +0.12 (+1.8 %) | ±0.65 | 3/10 |
| `monitor_processes_fake` | `stats_sample_ms` | 135.0 | 134.0 | -1.00 (-0.7 %) | ±30.0 | 7/10 |
| `monitor_processes_fake` | `stats_cpu_ms` | 2.26 | 2.30 | +0.02 (+0.8 %) | ±0.21 | 4/10 |
| `monitor_processes_fake` | `tree_sample_ms` | 269.0 | 275.0 | +2.00 (+0.7 %) | ±140.0 | 2/10 |
| `monitor_processes_fake` | `tree_cpu_ms` | 4.29 | 4.36 | +0.10 (+2.4 %) | ±0.32 | 2/10 |
| `monitor_connections_fake` | `first_frame_ms` | 44.9 | 41.3 | -2.94 (-6.5 %) | ±63.4 | 5/10 |
| `monitor_connections_fake` | `sample_ms` | 50.0 | 38.0 | -6.00 (-12.0 %) | ±51.0 | 6/10 |
| `monitor_connections_fake` | `cpu_ms` | 2.31 | 2.31 | +0.02 (+1.0 %) | ±0.34 | 3/10 |
| `rpc_roundtrip` | `round_trip_us` | 27.3 | 27.3 | +0.20 (+0.7 %) | ±3.90 | 4/10 |
| `rpc_roundtrip` | `runner_cpu_us_per_call` | 27.8 | 28.0 | -0.39 (-1.4 %) | ±1.37 | 6/10 |
| `stream_throughput` | `lines_mib_s` | 42.5 | 42.9 | +0.22 (+0.5 %) | ±6.88 | 4/10 |
| `stream_throughput` | `lines_cpu_ms_per_mib` | 30.5 | 30.3 | +0.05 (+0.2 %) | ±1.94 | 4/10 |
| `stream_throughput` | `blocks_mib_s` | 320.7 | 304.2 | -5.02 (-1.6 %) | ±136.7 | 7/10 |
| `stream_throughput` | `blocks_cpu_ms_per_mib` | 3.29 | 3.31 | +0.01 (+0.2 %) | ±0.11 | 4/10 |

- The paired medians stay within 3 %, except for the wall time of `monitor_connections_fake`. It moves by 7 % for the first frame and by 12 % for a sample, because one short process start is the whole number.
- One round can be off by 546 ms in `first_frame_ms`. Never decide from one round.
- The two `_real` scenarios are not measured.
- `QueryProcessCycleTime` agrees with the coarse clock. Over 20 starts it averaged 107.0 ms and `GetProcessTimes` averaged 103.1 ms.
- Absolute values drift, although the code is the same. The fake `tcpvcon` sample was 50 ms at 17:50 and 7 ms at 18:08. Idle private memory was 3,792 KiB at 17:46 and 2,664 KiB at 18:26.

## Sensitivity

When each fake tool sleeps 200 ms longer, a wall time must grow by 200 ms for every tool run that it contains. The monitor thread runs `psinfo`, `pslist`, and `pslist -t` in turn before the first frame, `pslist` alone on a normal tick, and `pslist` plus `pslist -t` on every third tick. The fakes slept 100 ms on one side and 300 ms on the other, for 5 rounds at 100 % machine load.

| Metric | Tool runs | Expected | Measured | Rounds higher |
| --- | ---: | ---: | ---: | ---: |
| `first_frame_ms` | 3 | +600 ms | +600.9 ms | 5/5 |
| `first_psinfo_ms` | 1 | +200 ms | +198.9 ms | 5/5 |
| `stats_sample_ms` | 1 | +200 ms | +201.0 ms | 5/5 |
| `tree_sample_ms` | 2 | +400 ms | +404.0 ms | 5/5 |
| `first_cpu_ms` | 3 | 0 | -0.05 ms | 2/5 |

The two `_real` scenarios are not measured. For the others, [`planted-delay.patch`](results/866dcbe/planted-delay.patch) adds busy loops of a known length to a scratch copy of the runner. Each row is the paired median of 5 rounds.

| Planted change | Metric | Expected | Measured | Rounds as expected |
| --- | --- | ---: | ---: | ---: |
| 20 ms per discovery | `cold_start` `hello_ms` | +20 ms | +19.1 ms | 5/5 |
| 20 ms per discovery | `cold_start` `cpu_ms` | +20 ms | +19.5 ms | 5/5 |
| 20 ms per discovery | `discovery` `rescan_ms` | +20 ms | +20.8 ms | 5/5 |
| 50 µs per request | `rpc_roundtrip` `round_trip_us` | +50 µs | +55.5 µs | 5/5 |
| 50 µs per request | `rpc_roundtrip` `runner_cpu_us_per_call` | +50 µs | +53.3 µs | 5/5 |
| 0.5 ms per 16 KiB frame | `stream_throughput` `blocks_cpu_ms_per_mib` | +32 ms | +32.8 ms | 5/5 |
| 5 ms per sample | `monitor_processes_fake` `stats_cpu_ms` | +5 ms | +5.05 ms | 5/5 |
| 5 ms per sample | `monitor_processes_fake` `first_frame_ms` | +5 ms | -4.4 ms | 2/5 |
| 5 ms per sample | `monitor_connections_fake` `cpu_ms` | +5 ms | +4.99 ms | 5/5 |
| 5 ms per sample | `monitor_connections_fake` `sample_ms` | +5 ms | +5.0 ms | 5/5 |

- `first_frame_ms` cannot show a change of 5 ms. Use `first_cpu_ms` for small changes and `first_frame_ms` for changes above 50 ms.
- `lines_cpu_ms_per_mib` rose by 9.1 ms, not 32 ms. A slower batch thread lets the pipe fill, so each read returns more lines and costs less per line. Judge that stream by `lines_mib_s`.

In the micro bench, twice the rows (500 to 1,000) give 1.93 to 2.00 times the allocations and 1.99 to 2.19 times the minimum time. Planted wrong inputs and a wrong expected row count raised 9 check errors and exit code 1.

## Known gaps

- **The head has few end-to-end numbers.** After the baseline, only the two series [above](#overlapped-samples-and-an-earlier-window) ran on Windows, each alone. Nobody has measured what the [checks before a start as administrator](../SECURITY.md#which-programs-syshub-starts-as-administrator) cost an unelevated Runner. Under Wine the benches can show that a scenario completes, but not how long it takes on Windows.
- **`monitor_processes_real` is not measured at the baseline.** 19 of 20 rounds ended with `pslist timed out after 5s.` or a failed `pslist`. `PSLIST_TIMEOUT` in `monitor.rs` was 5 s then, and is 15 s now. With 1,500 processes alive, one `pslist` run took 6.7 to 7.5 s, and 6.0 to 6.5 s of that was its own kernel CPU. With 439 processes it took 0.34 s.
- **`monitor_connections_real` is not measured.** 3 of 20 rounds ended with `tcpvcon timed out after 10s.`, the samples ranged from 2.6 to 10.1 s, and no planted change was tried. One `tcpvcon` run took 4.7 to 12.8 s and used 1.8 to 3.0 s of CPU, so it waited most of the time. What it waits for is not known.
- The failed runs give one lead, not a result. Starting a tool from the Store package seems to cost the runner about 26 ms of CPU per `pslist` run and 24 to 47 ms per `tcpvcon` run. A fake tool costs 2.3 ms, and the micro bench puts the whole data path of a `tcpvcon` tick at 0.5 ms.
- To measure both scenarios, wait until `pslist -nobanner` takes less than 0.5 s, so that both runs of a tick stay below 1,000 ms. Above that the runner polls every 5 s instead of every 2 s. Then run:

	```powershell
	Push-Location native\syshub-runner
	cargo build --release --locked --example fake_tool
	cargo bench --locked --bench e2e_runner -- --scenario monitor_processes_real --scenario monitor_connections_real
	Pop-Location
	```

- The fakes print 3 rows, so a faster parser or encoder does not move `*_cpu_ms` in the `_fake` scenarios. Use the micro bench for the data path. A fake that replays the fixtures would close this gap, but `examples/fake_tool.rs` cannot do that today.
- `fake_tool.exe` ignores `sleep_ms` when it acts as `tcpvcon`.
- The job object does not see tools of the Store package, so the `_real` scenarios report no `*_tool_runs`.
- In the `_real` run, one of 40 runners did not exit within 5 s of `app.quit`. The bench killed it and reported the cleanup error. The cause is not known.
