# Audit of the Runner's own work per Live Monitor tick

A 407-row process tick takes the Runner about 1.85 ms of in-process work on a busy machine, and 1.03 ms on a quieter one. The prototypes cut the busy figure to 0.71 ms and cut allocations from 11,212 to 1,703. The time saved is 0.06% of the 2 s tick period, and about 0.38% of a 300 ms `pslist` run. No user will see it. Accept these changes because most of them delete code, not because Live Monitor feels faster.

The largest absolute saving is at startup. `discover` runs before the pipe server and the UI start, and takes 76 ms on the busy machine. Removing repeated file system calls brings it to 55 ms with one more line of code.

Production code is `main` at `866dcbe`. All `file:line` references are to that commit.

> **Status on 25 December 2026.** This audit describes the code before the performance work. Hypotheses 1, 3, 4, 5, and 6 were implemented after it, and a cached 407-row tick now makes 2,182 allocations. Hypothesis 2 was not built. Hypothesis 7 was dropped, because its prototype showed no measurable gain. Hypothesis 8 needs a change to `protocol.rs` and was not built. The fixtures that this audit calls `*_real.bin` were replaced by generated files (`pslist.bin`, `pslist_tree.bin`, `tcpvcon.bin`, and `psinfo_utf16.bin`), and the fixture tests lost `_real` from their names. The `proto:` commits it mentions were prototypes and are not in the history.

## How the numbers were taken

- The probe is `native/syshub-runner/tests/perf_regressions.rs`, on the `proto:` commits of this branch. It counts calls to `alloc`, `alloc_zeroed`, and `realloc` on the calling thread. "Bytes" is the sum of the requested sizes, with a `realloc` counted by its growth.
- Allocation counts are deterministic. Every run of a build made the same number of allocation calls in every stage.
- Wall time comes from the shipped release profile (`opt-level = "s"`, LTO, one codegen unit). Each run takes 40 samples per stage, and each sample is the mean of 10 calls. Stages slower than 3 ms use one call per sample.
- Builds ran alternately (baseline, prototype, baseline, and so on). The tables give the median of the per-run medians, the range of those medians, and the median p95. `n` is runs times samples.
- Three other sets of builds were running on the same machine, so wall times are inflated and noisy. CPU load read 100% after the last round. The first baseline run took 1.03 ms for the same full tick and 46 ms for `discover`. Trust the allocation counts and the ratios more than the absolute times.
- The 300 ms figure for `pslist` comes from the task brief. One `pslist -nobanner` run at the end of this audit took 10.6 s at 100% CPU load.
- `proc-407` and `conn-249` have the row counts of the captured fixtures. The probe re-renders the fixture rows with advancing clocks so that the CPU percentage path runs. The 250, 500, and 1000 row sets repeat fixture rows with new PIDs.
- A tight loop keeps caches and the heap warm, so both builds look faster than they are in production. With 50 ms of idle before each tick, the full tick takes 2.01 ms before and 0.78 ms after.

## Baseline for one tick

The share column divides by the full tick without the tree, except for the two tree rows. A process tick runs `pslist -t` on every third tick, so the average tick includes one third of the tree rows.

| Stage | Allocations | Bytes | Median µs (range of run medians) | p95 µs | n | Share of tick |
|---|---:|---:|---:|---:|---:|---:|
| **Processes, 407 rows** | | | | | | |
| decode stats | 3 | 94,299 | 38.2 (3.2 to 40.3) | 53.7 | 5x40 | 2% |
| parse stats | 1,650 | 112,336 | 281.1 (273.4 to 327.1) | 523.5 | 5x40 | 15% |
| ingest | 1,780 | 156,130 | 294.7 (288.4 to 335.2) | 574.1 | 10x40 | 16% |
| encode | 7,779 | 1,010,873 | 1,321.5 (1,185.3 to 1,418.9) | 1,876.2 | 5x40 | 72% |
| full tick | 11,212 | 1,373,638 | 1,846.6 (1,709.3 to 2,163.6) | 3,102.8 | 5x40 | 100% |
| decode tree | 3 | 94,083 | 32.8 (2.8 to 37.0) | 59.5 | 5x40 | 1% |
| parse tree | 1,245 | 109,505 | 215.9 (210.0 to 254.7) | 341.5 | 5x40 | 9% |
| full tick+tree | 12,460 | 1,577,226 | 2,403.7 (1,973.5 to 2,755.2) | 4,910.1 | 5x40 | 100% |
| **Connections, 249 raw rows, 138 endpoints** | | | | | | |
| decode tcpvcon | 3 | 39,093 | 1.5 (0.9 to 1.6) | 2.1 | 5x40 | 0% |
| parse tcpvcon | 2,614 | 79,341 | 260.2 (140.5 to 316.3) | 464.7 | 5x40 | 36% |
| encode | 2,090 | 146,791 | 274.0 (199.0 to 300.6) | 464.4 | 5x40 | 38% |
| full tick | 4,708 | 265,233 | 714.3 (362.5 to 961.6) | 1,905.9 | 5x40 | 100% |

JSON encoding is the limiter. It makes 7,779 of the 11,212 allocations.

### Growth with row count

These counts are exact. The times are one run of 40 samples on the quieter machine.

| Rows | Full tick allocations | Full tick bytes | Median µs | Encode share |
|---:|---:|---:|---:|---:|
| 250 processes | 6,942 | 868,411 | 589.9 | 67% |
| 407 processes | 11,212 | 1,373,638 | 1,034.4 | 67% |
| 500 processes | 13,728 | 1,776,917 | 1,188.0 | 66% |
| 1,000 processes | 27,260 | 3,566,758 | 2,449.2 | 64% |
| 250 raw endpoints | 4,734 | 266,325 | 279.2 | 51% |
| 500 raw endpoints | 9,461 | 543,345 | 565.2 | 49% |
| 1,000 raw endpoints | 18,912 | 1,097,352 | 1,186.1 | 48% |

Every stage is linear in the row count. Nothing here becomes a problem at 1000 processes.

### Where the allocations come from

The per-site counts come from reading the code, and each group adds up to the measured total for 407 process rows or 249 endpoint lines.

| Stage | Site | Allocations |
|---|---|---:|
| parse stats (1,650) | token `Vec<&str>`, which grows once or twice for each row (`parse.rs:165`) | 835 |
| | `join(" ")` for the name (`parse.rs:193`) | 407 |
| | `cpu_time.to_string()` (`parse.rs:208`) | 407 |
| | row map | 1 |
| parse tree (1,245) | token `Vec<&str>` (`parse.rs:239`) | 835 |
| | `join(" ")` for the name (`parse.rs:267`) | 407 |
| | row vector and parent stack | 3 |
| ingest (1,780) | `name` and `cpu_time` clones into rows (`monitor.rs:421` and `429`) | 814 |
| | `name` clone into the next baseline (`monitor.rs:469`) | 407 |
| | lower-case key for each row in the top-consumer map (`monitor.rs:485`) | 405 |
| | first spelling of each distinct name (`monitor.rs:488`) | 121 |
| | maps, sets, row vector, and labels | 33 |
| encode (7,779) | 14 field-name strings for each row (`protocol.rs:81`) | 5,698 |
| | three tree nodes for each row | 1,221 |
| | `name` and `cpuTime` copies | 814 |
| | envelope and output buffer growth | 46 |
| parse tcpvcon (2,614) | five fields and a lower-case name for each raw line (`parse.rs:321` to `387`) | 1,494 |
| | `format!` key and its growth (`parse.rs:383`) | 980 |
| | `key.clone()` for each distinct endpoint (`parse.rs:397`) | 138 |
| | row vector and index map | 2 |
| encode endpoints (2,090) | 8 field names, 6 values, and one tree node for each row | 2,070 |
| | envelope and output buffer growth | 20 |

### Repeated scans

- **Decode.** `decode_bytes` copies the whole buffer three times: into `probe_buf` (`decode.rs:62`), into `utf8_pending` (`decode.rs:129`), and into the output (`decode.rs:142`). It validates UTF-8 once.
- **Parse.** Each `pslist` line is scanned for the newline, trimmed twice, split into tokens, and joined again for the name. Each numeric token is scanned twice, once by the digit check and once by `parse`.
- **Encode.** `serde_json::to_value` copies every string and every field name into a tree. `to_string` then walks the tree, scans each string for escapes, and copies it again.

## Ranked hypotheses

The rank is measured saving per unit of added complexity. "Lines" is the production diff. "Saves" is the difference of the medians, and its share of the matching baseline total. All prototypes pass `parsers_and_decode` (32 of 32) with that file unchanged. All parser, metrics, and frame results match the baseline byte for byte on the corpus described under [Equivalence evidence](#equivalence-evidence).

| # | Change | Allocations | Bytes | Median µs (range), n | Saves | Lines |
|---:|---|---:|---:|---:|---:|---:|
| 1 | Serialize events without a value tree (processes) | 7,779 to 11 | 1,010,873 to 131,072 | 1,321.5 (1,185.3 to 1,418.9) to 283.1 (256.3 to 346.4), 5x40 and 5x40 | 1,038.4 µs, 56% of a process tick | +9 -12 in `protocol.rs` |
|  | the same, connections | 2,090 to 9 | 146,791 to 32,768 | 274.0 (199.0 to 300.6) to 84.6 (79.0 to 85.4), 5x40 and 5x40 | 189.4 µs, 27% of a connections tick |  |
| 2 | Stop repeated file system queries in `discover` | 7,590 to 7,207 | 914,442 to 845,939 | 76,078.8 (70,038.2 to 126,558.9) to 54,593.5 (51,524.7 to 57,357.4), 5x40 and 5x40 | 21,485.3 µs, 28% of `discover`, once per scan | +27 -26 |
| 3 | One table for each PID | 1,780 to 1,369 | 156,130 to 101,473 | 294.7 (288.4 to 335.2) to 188.3 (185.8 to 191.3), 10x40 and 5x40 | 106.4 µs, 6% of a process tick | +97 -154 |
| 4 | Back-to-front `pslist` rows (stats) | 1,650 to 851 | 112,336 to 57,574 | 281.1 (273.4 to 327.1) to 226.8 (194.8 to 264.2), 5x40 and 5x40 | 54.3 µs, 3% of a process tick | +80 -151 |
|  | the same, tree, every third tick | 1,245 to 446 | 109,505 to 54,743 | 215.9 (210.0 to 254.7) to 146.1 (125.6 to 157.9), 5x40 and 5x40 | 69.7 µs, 3% of a tree tick |  |
| 5 | Borrowed `tcpvcon` fields | 2,614 to 973 | 79,341 to 59,691 | 260.2 (140.5 to 316.3) to 142.5 (126.1 to 177.7), 5x40 and 5x40 | 117.7 µs, 16% of a connections tick | +26 -30 |
| 6 | Direct UTF-8 decode | 3 to 1 | 94,299 to 31,433 | 38.2 (3.2 to 40.3) to 1.7 (1.1 to 1.7), 5x40 and 5x40 | 36.6 µs, 2% of a process tick | +5 -0 |
| 7 | Top consumers without a map, after 3 | 1,369 to 840 | 101,473 to 85,591 | 188.3 (185.8 to 191.3) to 179.7 (170.8 to 193.8), 5x40 and 10x40 | 8.6 µs, 0% of a process tick | +18 -13 |
| 8 | `hello` without clone or tree (floor) | 5,034 to 11 | 521,374 to 131,072 | 742.1 (734.1 to 970.1) to 150.2 (141.6 to 155.1), 5x40 and 5x40 | 591.9 µs, 80% of one `hello` | not built |

### 1. Serialize event frames without a JSON value tree

**Mechanism.** `EventEnvelope::new` calls `serde_json::to_value` (`protocol.rs:81`), and `encode_event` then serializes that tree (`protocol.rs:107`). The tree allocates a `String` for each of the 14 field names on every row. Make the envelope generic over the payload and serialize the payload once. The callers at `core.rs:626`, `631`, `636`, and `641` do not change.

**Where it belongs.** The fix belongs in `protocol.rs`, which this work did not change. The prototype puts the same two items in `core.rs` because `protocol.rs` was read-only for this task. A scratch build of the `protocol.rs` version changes +9 -12 lines, needs no change in `core.rs`, and also matches the baseline output.

**Behavior risk.** Fields inside `data` arrive in struct order instead of alphabetical order. The C# client reads fields by name (`RunnerClient.cs:1263` to `1404`), so order does not matter to it. Non-finite numbers still become `null`.

**Tests.** `golden_dump` compares the decoded frames. Three integration tests read `monitor.processes` over a real pipe with a fake `pslist`, and all three pass on the prototype: `single_flight_proof_with_slow_3s_fake_sampler`, `eula_required_nul_run_id_gui_reject_pin_no_catalog_and_paused_refresh`, and `monitor_partial_error_stale_ui_reconnect_and_failed_activation`.

### 2. Stop repeating file system queries in `discover`

**Mechanism.** For each of 76 tools, `discover` canonicalizes the install root again (`discovery.rs:789`), opens the executable twice for `is_file` and `metadata` (`discovery.rs:838` and `840`), and asks whether the resources directory exists (`discovery.rs:1002`). `scan_tools_directory` opens every directory entry to ask whether it is a file (`discovery.rs:893`), although the directory listing already says so. The prototype asks each question once.

**Limit check.** Timed alone, the removed calls cost about 17 ms on the busy machine. Expect that saving, not the full 76 ms to 55 ms gap.

**Relevance.** `discover` runs on the main thread before the pipe server starts (`core.rs:199`). `rescan_catalog` also runs it on the actor thread (`core.rs:2050`), where it blocks every other message.

**Behavior risk.** The install root is resolved once for each scan instead of once for each tool. A root that changes in the middle of a scan would be judged by its first location. A symlinked executable still gets the full `is_file` check. The tool order and every field stay the same. The snapshots for Store, elevated, and custom-directory discovery are byte-identical on this machine.

**Tests.** `elevated_discovery_rejects_all_user_writable_locations_and_allows_admin_fixed_dir`, `discovery_empty_folder_skip_machine_winget_and_custom_dir_honesty`, and `psinfo_units_wt_metachars_and_manifest_missing_exe`.

### 3. Keep monitor state for each PID in one table

**Mechanism.** Each tick rebuilds `computed` (`monitor.rs:319`), `live_pids` and `emitted` (`monitor.rs:392` and `393`), and `next_baselines` with a clone of every process name (`monitor.rs:463` to `469`). `cached_tree_meta` holds the same keys as `cached_tree_order`. One `HashMap<u32, TrackedPid>` updated in place replaces all five. It clones a name only when a PID is new or reused.

**Behavior risk.** This is the largest rewrite. The invariants are PID reuse, the stale tree cache, the first row winning when a PID repeats in the tree, and PIDs outside the tree sorted last. The equivalence corpus covers all four.

**Tests.** `metrics_handles_pid_reuse_stale_tree_cache_pid4_gaps_and_null_unknowns`.

### 4. Parse `pslist` rows from the back of the token iterator

**Mechanism.** Each line collects a `Vec<&str>` (`parse.rs:165` and `239`) and then indexes it from the end. `SplitWhitespace` can already be read from the back. Two row functions that return `Option` replace 14 `let ... else { continue }` blocks, and one generic `parse_strict` replaces three copies (`parse.rs:124` to `138`).

**Behavior risk.** None found. Unicode whitespace, CRLF, repeated spaces in names, and duplicate PIDs (last row wins) behave as before.

**Tests.** `fixture_pslist_real_parses_exact_count_and_fields`, `fixture_pslist_tree_real_preserves_exact_count_and_depths`, and `parser_edge_cases_commas_spaces_parens_and_truncated_lines`.

### 5. Allocate `tcpvcon` fields once for each distinct endpoint

**Mechanism.** The parser allocates six strings and a formatted key for every raw line (`parse.rs:321` to `383`), then discards them when the line repeats a known endpoint. 111 of the 249 fixture lines repeat. The prototype borrows the fields, builds the key in one reused buffer, and allocates only for a new row.

**Behavior risk.** None found.

**Tests.** `fixture_tcpvcon_real_includes_ipv6_and_aggregates_exact_counts` and `parser_edge_cases_commas_spaces_parens_and_truncated_lines`.

### 6. Decode complete UTF-8 buffers directly

**Mechanism.** The monitor always holds the complete output, so `decode_bytes` (`decode.rs:249`) can validate and copy once. Anything that is UTF-16 or not valid UTF-8 still goes through `StreamDecoder`.

**Limiter.** The time is page faults, not copying. Each call allocates and frees about 94 KB, and the fault count fits a heap that releases those pages between calls. On a fresh heap the baseline takes 22.2 page faults and 52.4 µs for each call. With 1 MB of free heap it takes 5.6 faults and 16.8 µs. That is about 2 µs for each fault (one run of 2,000 calls each).

**Behavior risk.** None found, including CP932 and CP437 input.

**Tests.** `streaming_decoder_handles_mid_char_utf16_splits_idempotent_finish_and_oem`, `decoder_dbcs_shift_jis_and_psinfo_commas_and_gb`, and `dbcs_decode_cp932_cp936_and_split_utf8`.

### 7. Group the top memory consumers without a map

**Mechanism.** `build_top_private_consumers` allocates a lower-case key for every row (`monitor.rs:485`). The prototype sorts borrowed names and merges neighbors.

**Limit.** It saves 529 allocations for each tick, but the time ranges overlap, so there is no measurable speedup. It also adds five lines. Take it only if hypothesis 3 is already being written.

**Behavior risk.** The stable sort keeps the first spelling of a name, as today.

**Tests.** `metrics_handles_pid_reuse_stale_tree_cache_pid4_gaps_and_null_unknowns` covers the totals. No test covers names that differ only in case.

### 8. Serialize the `hello` reply without a clone and a value tree

**Mechanism.** `handle_hello` clones the whole snapshot (`core.rs:1193`), and `ReplyEnvelope::ok` builds a value tree (`protocol.rs:43`). The reply is 86,494 bytes. The "after" numbers come from a borrowed struct in the probe, so they are a floor, not a prototype of the change.

**Relevance.** It runs once per UI connection and saves less than 1 ms. It needs a change to `protocol.rs` for `ReplyEnvelope` and the `raw_value` feature of `serde_json` in `Cargo.toml`. Do not schedule it on its own.

## Measured and rejected

- **Read tool file versions on four threads** (`d8e61ba`, +18 -6 lines). `get_file_version_string` is the largest part of `discover` that remains after hypothesis 2. The threaded build had a slower median in all five rounds (86.52 to 116.66 ms against 51.52 to 57.36 ms), although its best sample was faster (32.5 ms against 43.5 ms). The likely cause is that four threads wait longer for a core when the machine is full, which is inferred. Startup after sign-in is also a busy moment. Do not add it without a measurement on an idle machine. Hypothesis A under [Not measured](#not-measured) could hide all of `discover` instead.
- **Move process strings into the rows instead of cloning them.** Passing the parsed map to `ingest` by value removes 814 more allocations per tick (1,703 to 889). The full tick took 0.73 ms against 0.71 ms, and the ranges overlap (0.60 to 0.74 ms against 0.53 to 0.78 ms). It also changes four `ingest` calls in `parsers_and_decode.rs`.
- **Compile with `opt-level = 3`.** The unchanged baseline tick drops from 1.85 ms to 1.44 ms, and `SysHub.exe` grows from 1,287,680 to 1,670,656 bytes. The source changes save more and do not grow the binary. `Cargo.toml` belongs to L4-W1A.
- **Parse the embedded catalog faster.** `Catalog::global()` costs 0.16 ms once per process. Leave it.
- **Load settings faster.** `SettingsStore::open_at` on an existing file costs 1.34 ms once per process, and most of its code is reparse-point checks on the path (inferred, not profiled). Leave it.

## Startup costs

| Step | Allocations | Bytes | Baseline ms (range of run medians) | After hypothesis 2 |
|---|---:|---:|---:|---:|
| `discover`, 76 tools, Store package | 7,590 | 914,442 | 76.08 (70.04 to 126.56) | 54.59 |
| &nbsp;&nbsp;`get_file_version_string` for each tool | 456 | 145,088 | 29.83 (28.36 to 33.47) |  |
| &nbsp;&nbsp;`is_strictly_inside_dir` for each tool | 1,292 | 80,744 | 12.41 (11.78 to 19.86) |  |
| &nbsp;&nbsp;of which: canonicalizing the root again | 152 | 20,292 | 5.51 (5.01 to 8.48) |  |
| &nbsp;&nbsp;`is_file` and `metadata` for each tool | 152 | 32,408 | 7.39 (6.71 to 9.27) |  |
| `SettingsStore::open_at`, existing file | 123 | 4,708 | 1.34 (1.20 to 2.63) |  |
| `hello` reply, clone and encode | 5,034 | 521,374 | 0.83 (0.68 to 1.16) |  |
| `Catalog::global()` | 1,013 | 78,104 | 0.16 (0.15 to 0.18) |  |

The indented rows time one call for each installed tool. They overlap `discover` and do not add up to it.

## Changes that need `protocol.rs`

- `protocol.rs:81` and `107` for hypothesis 1. This is the most valuable per-tick change.
- `protocol.rs:474`. Nothing in the client reads `elapsedSeconds` on a process row (`RunnerProtocol.cs:241` declares it and no code uses it). Dropping it makes a process frame 11.2% smaller, measured on a 452-row frame of 105,953 bytes.
- `EndpointRow.key` repeats the other six fields and is 29.6% of a connections frame (28,878 bytes for 138 rows). The client uses it as a dictionary key (`SystemTelemetryService.cs:1028` to `1067`), so the client would have to build it.

## Not measured

- **A. Start the UI process before `discover`.** The Runner launches the UI (`core.rs:258`) only after discovery, the pipe server, the tray, and the monitor are ready. The UI could start while `discover` runs. The ceiling is the full `discover` time. The Runner must still hold `hello` until the snapshot exists.
- **B. Send `monitor.status` only when the state changes.** The Runner sends an `ok` status frame on every successful tick (`monitor.rs:1182` and `1313`). Building it costs 8 allocations, 804 bytes, and 0.4 µs. The unmeasured part is the second pipe write and the second client dispatch on each tick. `ApplyStatusEvent` clears error banners on `ok`, so the first `ok` after an error must still be sent, and so must the first one after a client connects.
- **C. Skip the per-tick `is_file` check** on the tool path (`monitor.rs:984`). One call costs 51.1 µs. Starting the process would report a missing file anyway, but the UI depends on the separate `missing_tool` state.
- **D. Save settings off the actor thread.** Every pin, setting, and tool launch runs `sync_all` (`settings.rs:616`) on the actor thread.
- **E. Reserve the frame buffer.** After hypothesis 1, the encoder makes 11 allocation calls, nearly all of them buffer growth. A size hint would remove them. The gain is at most those calls.

## Equivalence evidence

`runner_integration` passes 28 of 29 tests on the prototype. `live_protocol_smoke_and_ui_role_pid_enforcement` times out while it waits for the first `monitor.processes` frame from the real `pslist`. It fails the same way on the baseline. The likely cause is CPU load, because `pslist` alone took 10.6 s and its timeout is 5 s. Run that test again on a quiet machine before you accept hypothesis 1.

`golden_dump` writes every parser, metrics, and frame result for a fixed corpus to one file. The corpus has 400 mutated copies of each fixture (CRLF, tabs, ideographic spaces, broken DBCS bytes, repeated and re-cased lines, truncated fields) and 12 runs of 40 ticks (process exits, PID reuse, duplicate tree rows, missing PID 4, baseline resets). The baseline and the prototype files are identical after JSON keys are sorted. A build with four planted faults differed in all four result types, so the comparison can fail.

`discover_dump` does the same for three real discovery snapshots.

## Reproduce

Run these commands from `native/syshub-runner` at the last `proto:` commit. For the baseline, use the `src` of `866dcbe` with the same `tests/perf_regressions.rs`, and import `EventEnvelope` and `encode_event` from `syshub_runner::protocol` instead of `syshub_runner::core`. Alternate the two builds for wall time.

```powershell
$env:CARGO_TARGET_DIR = "$env:TEMP\syshub-perf"
$env:PERF_SET = "proc-407,conn-249,cold-407,startup"
cargo test --release --locked --test perf_regressions -- --ignored --exact stage_table --nocapture --test-threads=1
$env:PERF_GOLDEN_OUT = "$env:TEMP\golden.txt"
cargo test --release --locked --test perf_regressions -- --ignored --exact golden_dump
```

`steady_processes_tick_allocates_at_most_five_times_per_row` is a plain test in the same file. It fails on the baseline, which makes 27 allocations per row, and passes on the prototype, which makes 4. It is worth keeping when hypotheses 1, 3, and 4 land. The rest of the probe can go once L4-W1A's benchmark covers these stages.
