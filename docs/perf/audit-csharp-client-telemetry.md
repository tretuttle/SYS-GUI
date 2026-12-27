# Live Monitor in C#: baseline and optimization hypotheses at 866dcbe

At 500 process rows, one Live Monitor tick costs the C# side 1.85 ms and 356 KB of garbage. Reading the line and its JSON takes 64% of the time and 98% of the bytes. `RunnerClient` copies each line byte by byte, decodes it to a UTF-16 string, and then parses it twice. A prototype that removes the string, the extra parse, and the byte-by-byte line copy cut the tick from 1,658 µs to 870 µs and from 355,656 to 121,328 bytes.

That is about 0.09% of one core at one tick per 2 seconds, so a user will not see the time. The garbage matters more. Each frame allocates its string on the large object heap, and every garbage collection in the 500-row `inbound.processes` runs was a full one.

> **Status on 25 December 2026.** This audit describes the code before the performance work. H1, H2, and H3 were implemented after it. H3 landed in a narrower form. Only a repeated "ok" status raises no event, because a sample follows it. Every other status still raises one. H4 was implemented and taken back, because it showed no gain on shallow process trees. H5 needs a sort check in the running app. H6 was not tried.

## Results after the performance work

Measured on 25 December 2026. The test project at commit `8c53278` (production code of 866dcbe) and the one at `065340a` ran in turn, five times each, in Release with 100 iterations per workload. The machine ran about 600 processes at about 35% load. All ten runs passed with no measurement errors. The head's benchmark has stricter checks, and the workloads and their names are the same.

```powershell
python docs\perf\results\866dcbe\summarize.py `
	docs\perf\results\065340a\csharp-ab\base docs\perf\results\065340a\csharp-ab\head
```

| Workload | Rows | Median µs | Run medians µs, base | Run medians µs, changed | Bytes per op |
| --- | ---: | --- | --- | --- | --- |
| candidate.typed-one-pass.processes | 500 | 296.3 to 297.6 | 288.9 to 542.0 | 285.0 to 307.6 | 114,792 to 114,792 |
| e2e.processes.typical | 250 | 483.0 to 221.8 | 459.9 to 517.2 | 208.6 to 233.5 | 179,256 to 62,040 |
| e2e.processes.typical | 500 | 1071.7 to 424.1 | 956.0 to 1340.9 | 399.9 to 434.2 | 355,656 to 121,120 |
| e2e.processes.typical | 1000 | 1931.5 to 819.8 | 1830.2 to 2016.4 | 794.9 to 1036.5 | 709,048 to 239,024 |
| inbound.endpoints | 200 | 256.7 to 115.5 | 243.6 to 276.1 | 106.2 to 156.1 | 171,512 to 88,592 |
| inbound.endpoints | 1000 | 1257.9 to 502.8 | 1194.7 to 1368.3 | 478.4 to 639.8 | 851,064 to 434,440 |
| inbound.processes | 250 | 444.2 to 199.3 | 424.9 to 653.9 | 181.2 to 324.4 | 176,664 to 59,496 |
| inbound.processes | 500 | 893.5 to 381.6 | 859.4 to 1199.4 | 361.0 to 473.1 | 351,064 to 116,560 |
| inbound.processes | 1000 | 1791.0 to 714.5 | 1678.8 to 2104.6 | 691.0 to 1166.4 | 700,416 to 230,544 |
| store.processes.first-load | 250 | 93.2 to 91.2 | 82.3 to 102.7 | 90.0 to 94.0 | 91,552 to 91,592 |
| store.processes.first-load | 500 | 206.8 to 201.8 | 192.4 to 253.7 | 194.1 to 314.2 | 248,120 to 266,592 |
| store.processes.first-load | 1000 | 427.0 to 425.0 | 415.6 to 597.9 | 411.3 to 433.1 | 567,744 to 624,888 |
| store.processes.steady | 250 | 84.6 to 86.5 | 80.2 to 132.6 | 80.9 to 132.1 | 29,352 to 29,352 |
| store.processes.steady | 500 | 173.8 to 172.6 | 165.7 to 262.4 | 166.1 to 336.3 | 57,352 to 57,352 |
| store.processes.steady | 1000 | 348.8 to 338.6 | 339.7 to 438.3 | 332.1 to 354.6 | 113,352 to 113,352 |
| store.processes.typical | 250 | 23.5 to 20.4 | 21.2 to 35.6 | 19.7 to 39.9 | 2,544 to 2,544 |
| store.processes.typical | 500 | 79.3 to 54.7 | 50.7 to 88.8 | 44.1 to 75.0 | 4,560 to 4,560 |
| store.processes.typical | 1000 | 123.7 to 98.8 | 107.2 to 155.2 | 93.2 to 125.2 | 8,480 to 8,480 |

- **A 500-row frame from the pipe to the updated store takes 424 µs, down from 1,072 µs, and allocates 121,120 bytes, down from 355,656.** The ranges of the run medians do not overlap for any `e2e` or `inbound` row count.
- **One typed parse of the frame limits it now.** `candidate.typed-one-pass.processes` takes 298 µs and 114,792 bytes for the same 500 rows, and the client's whole inbound path takes 382 µs and 116,560 bytes. Source-generated JSON does not change that. A smaller frame would, and that needs a protocol change.
- **The store's own time did not change measurably.** Its ranges overlap at every row count. Its exact counter did change. A clean tick raises `TelemetryUpdated` once, not twice.
- **The first load of more than 384 rows allocated more in these runs**, 18 KB at 500 rows and 57 KB at 1,000. That came from H4, whose lookup table grew once. H4 was reverted after these runs (`0bec47a`), so the `first-load` rows of the head should match the base again. That was not measured again.

## How to rerun the measurements

```powershell
$env:SYSHUB_PERF_ITERATIONS = 100
$env:SYSHUB_PERF_RESULTS = "$PWD\docs\perf\results\<commit>"
dotnet test tests\SysinternalsHub.Tests\SysinternalsHub.Tests.csproj -c Release --filter Category=Perf
python docs\perf\results\866dcbe\summarize.py docs\perf\results\<commit>
```

Each run writes one JSON file. `summarize.py BASE CHANGED` prints two result directories side by side. Without `SYSHUB_PERF_ITERATIONS`, each measurement takes 5 samples and writes no file.

## What the benchmark measures

- `inbound.*` is the time from the pipe write to the typed event, for one frame in flight. `inbound.*.ignored-type` sends the same bytes under an event type that the client does not know.
- `store.*` is one event applied to `SysinternalsMonitorStore` on the calling thread, with no row subscribers. Event counts come from a separate, untimed pass that does subscribe.
- `e2e.*` is the time from the pipe write to `TelemetryUpdated`.
- `stage.*` and `candidate.*` time one step alone, on the same bytes.

The store workloads are:

| Workload | What changes on each tick |
| --- | --- |
| `unchanged` | Nothing |
| `typical` | 1 row in 14 changes all its values |
| `steady` | Every row changes all its values. This is an upper bound. |
| `churn` | As `steady`, and 10% of the PIDs are replaced |
| `first-load` | An empty store receives its first frame |

The `typical` rate comes from this machine. Of about 1,020 live processes, 59 to 80 changed a value that `pslist` reports in each of five 2-second intervals.

**Frame shape.** A scratch Rust program ran the repository's `pslist` and `tcpvcon` fixtures through `ProcessMetricsState::ingest`, `parse_tcpvcon_csv`, and `encode_event`. Real frames have 234.8 bytes per process row and 209.3 per connection row, with keys in alphabetical order. `GeneratedFrames_MatchFramesFromTheRunnerEncoder` holds the generated frames to the same keys, order, and value types, and to within 5% of those sizes.

**Limits of the method.**

- Three other sets of builds and tests ran during the runs. Compare medians only when the ranges of the run medians do not overlap. Event counts were identical in the five runs, and median bytes agreed to within 0.02%.
- The mock pipe has no buffer, and the Runner's pipe has 64 KB (`native/syshub-runner/src/pipe.rs:39`). Pipe transfer time in the app can differ.
- No test here has a UI thread. The cost of a `PropertyChanged` or `CollectionChanged` event inside `TableView` is not measured.
- The store is driven through the backing fields of the client's public events, because `RunnerClient` has no other way to raise them without a pipe.

## Baseline

These are five Release runs of 100 samples each on .NET 10.0.16, an 8-core, 16-thread desktop CPU, and Windows 11. The p95 is over all 500 samples. The gen0, gen1, and gen2 values are collections per 100 frames, and a full collection counts in all three.

### Pipe line to typed event

| Workload | Rows | n | Min µs | Median µs | p95 µs | Range of run medians µs | Bytes per op | Work per op | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | --- | ---: |
| inbound.endpoints | 200 | 5x100 | 332.3 | 426.9 | 2519.0 | 394.7 to 476.2 | 171,512 | framesPerSecond 1235, parsePasses 2, frameBytes 4.138e+04 | 0 |
| inbound.endpoints | 1000 | 5x100 | 1720.1 | 2796.3 | 27631.8 | 2441.8 to 4369.6 | 851,064 | framesPerSecond 161.1, gen0 7.6, gen1 6.6, gen2 6.6, parsePasses 2, frameBytes 2.082e+05 | 0 |
| inbound.endpoints.ignored-type | 200 | 5x100 | 223.5 | 285.1 | 2208.5 | 236.3 to 290.5 | 84,816 | framesPerSecond 1675 | 0 |
| inbound.endpoints.ignored-type | 1000 | 5x100 | 1066.9 | 1931.8 | 14021.5 | 1687.3 to 3203.6 | 419,640 | framesPerSecond 217.9, gen0 5.2, gen1 5.2, gen2 5.2 | 0 |
| inbound.processes | 250 | 5x100 | 650.7 | 838.2 | 6168.8 | 789.6 to 955.5 | 176,664 | framesPerSecond 638.3, gen0 0.6, gen1 0.6, gen2 0.6, parsePasses 2, frameBytes 5.799e+04 | 0 |
| inbound.processes | 500 | 5x100 | 1254.1 | 2173.6 | 10842.5 | 1738.1 to 2816.5 | 351,040 | framesPerSecond 303.1, gen0 3.6, gen1 3.6, gen2 3.6, parsePasses 2, frameBytes 1.161e+05 | 0 |
| inbound.processes | 1000 | 5x100 | 2406.8 | 3949.1 | 17159.4 | 2929.4 to 4217.9 | 700,392 | framesPerSecond 179.2, gen0 3.2, gen1 3.2, gen2 3.2, parsePasses 2, frameBytes 2.328e+05 | 0 |
| inbound.processes.ignored-type | 250 | 5x100 | 385.9 | 502.5 | 2831.1 | 476.2 to 605.2 | 118,160 | framesPerSecond 1200, gen0 0.8, gen1 0.8, gen2 0.8 | 0 |
| inbound.processes.ignored-type | 500 | 5x100 | 633.6 | 1072.5 | 4295.2 | 1008.6 to 1482.1 | 234,904 | framesPerSecond 579.1, gen0 3.2, gen1 3.2, gen2 3.2 | 0 |
| inbound.processes.ignored-type | 1000 | 5x100 | 1439.4 | 2356.6 | 10586.6 | 2347.9 to 4856.9 | 469,008 | framesPerSecond 259.7, gen0 2.8, gen1 2.8, gen2 2.8 | 0 |

### Store update

| Workload | Rows | n | Min µs | Median µs | p95 µs | Range of run medians µs | Bytes per op | Work per op | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | --- | ---: |
| store.endpoints.churn | 200 | 5x100 | 54.9 | 68.0 | 156.6 | 66.5 to 69.1 | 4,480 | propertyChanged 180, displayedPropertyChanged 180, rowsAddedOrRemoved 40, telemetryUpdated 2 | 0 |
| store.endpoints.churn | 1000 | 5x100 | 643.8 | 761.8 | 7733.3 | 740.2 to 4137.4 | 22,400 | propertyChanged 900, displayedPropertyChanged 900, rowsAddedOrRemoved 200, telemetryUpdated 2 | 0 |
| store.endpoints.first-load | 200 | 5x100 | 54.2 | 74.7 | 120.6 | 70.9 to 75.8 | 38,288 |  | 0 |
| store.endpoints.first-load | 1000 | 5x100 | 388.9 | 487.9 | 1694.4 | 484.4 to 496.2 | 278,752 |  | 0 |
| store.endpoints.steady | 200 | 5x100 | 25.4 | 38.3 | 71.3 | 38.2 to 39.5 | 0 | propertyChanged 200, displayedPropertyChanged 200, telemetryUpdated 2 | 0 |
| store.endpoints.steady | 1000 | 5x100 | 174.9 | 203.0 | 826.7 | 200.6 to 463.4 | 0 | propertyChanged 1000, displayedPropertyChanged 1000, telemetryUpdated 2 | 0 |
| store.endpoints.unchanged | 200 | 5x100 | 29.7 | 37.8 | 50.2 | 33.2 to 38.9 | 0 | telemetryUpdated 2 | 0 |
| store.endpoints.unchanged | 1000 | 5x100 | 255.9 | 355.1 | 1156.6 | 272.6 to 527.1 | 0 | telemetryUpdated 2 | 0 |
| store.processes.churn | 250 | 5x100 | 120.8 | 163.6 | 689.7 | 160.5 to 177.8 | 36,552 | propertyChanged 2700, displayedPropertyChanged 1350, rowsAddedOrRemoved 50, telemetryUpdated 2 | 0 |
| store.processes.churn | 500 | 5x100 | 297.2 | 351.1 | 1210.3 | 348.8 to 388.4 | 71,752 | propertyChanged 5400, displayedPropertyChanged 2700, rowsAddedOrRemoved 100, telemetryUpdated 2 | 0 |
| store.processes.churn | 1000 | 5x100 | 513.4 | 884.5 | 9028.9 | 806.9 to 1128.2 | 142,152 | propertyChanged 1.08e+04, displayedPropertyChanged 5400, rowsAddedOrRemoved 200, telemetryUpdated 2 | 0 |
| store.processes.first-load | 250 | 5x100 | 126.4 | 153.9 | 211.2 | 151.3 to 157.2 | 91,552 |  | 0 |
| store.processes.first-load | 500 | 5x100 | 252.4 | 323.5 | 1253.0 | 318.5 to 327.8 | 248,120 |  | 0 |
| store.processes.first-load | 1000 | 5x100 | 558.6 | 681.0 | 2479.3 | 672.8 to 737.2 | 567,744 |  | 0 |
| store.processes.steady | 250 | 5x100 | 113.5 | 138.2 | 235.2 | 136.8 to 144.1 | 29,352 | propertyChanged 3000, displayedPropertyChanged 1500, telemetryUpdated 2 | 0 |
| store.processes.steady | 500 | 5x100 | 233.0 | 282.1 | 1002.6 | 277.1 to 304.3 | 57,352 | propertyChanged 6000, displayedPropertyChanged 3000, telemetryUpdated 2 | 0 |
| store.processes.steady | 1000 | 5x100 | 484.1 | 604.4 | 7991.6 | 572.5 to 761.4 | 113,352 | propertyChanged 1.2e+04, displayedPropertyChanged 6000, telemetryUpdated 2 | 0 |
| store.processes.typical | 250 | 5x100 | 34.1 | 45.2 | 81.1 | 44.3 to 47.0 | 2,544 | propertyChanged 214.3, displayedPropertyChanged 107.1, telemetryUpdated 2 | 0 |
| store.processes.typical | 500 | 5x100 | 73.3 | 89.8 | 157.9 | 88.9 to 95.4 | 4,560 | propertyChanged 428.6, displayedPropertyChanged 214.3, telemetryUpdated 2 | 0 |
| store.processes.typical | 1000 | 5x100 | 156.2 | 241.4 | 894.7 | 188.2 to 310.4 | 8,480 | propertyChanged 857.1, displayedPropertyChanged 428.6, telemetryUpdated 2 | 0 |
| store.processes.unchanged | 250 | 5x100 | 19.5 | 31.8 | 54.2 | 30.9 to 33.9 | 528 | telemetryUpdated 2 | 0 |
| store.processes.unchanged | 500 | 5x100 | 52.4 | 65.5 | 129.4 | 63.3 to 95.7 | 528 | telemetryUpdated 2 | 0 |
| store.processes.unchanged | 1000 | 5x100 | 108.7 | 157.2 | 800.9 | 135.8 to 227.8 | 528 | telemetryUpdated 2 | 0 |

### Pipe write to store updated

| Workload | Rows | n | Min µs | Median µs | p95 µs | Range of run medians µs | Bytes per op | Work per op | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | --- | ---: |
| e2e.processes.typical | 250 | 5x100 | 697.3 | 859.5 | 9332.6 | 844.0 to 3354.4 | 179,248 | framesPerSecond 457.5, gen0 2, gen1 2, gen2 2 | 0 |
| e2e.processes.typical | 500 | 5x100 | 1282.2 | 1848.6 | 9794.3 | 1587.0 to 2252.2 | 355,656 | framesPerSecond 305.2, gen0 0.8, gen1 0.8, gen2 0.8 | 0 |
| e2e.processes.typical | 1000 | 5x100 | 2486.1 | 4593.9 | 18720.5 | 3640.4 to 5121.5 | 709,048 | framesPerSecond 144.2, gen0 1.8, gen1 1, gen2 0.8 | 0 |

### Single steps

| Workload | Rows | n | Min µs | Median µs | p95 µs | Range of run medians µs | Bytes per op | Work per op | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | --- | ---: |
| candidate.generated-one-pass.endpoints | 200 | 5x100 | 103.7 | 129.3 | 233.4 | 126.6 to 134.1 | 87,336 |  | 0 |
| candidate.generated-one-pass.processes | 500 | 5x100 | 405.8 | 545.6 | 2558.9 | 541.0 to 581.8 | 114,744 |  | 0 |
| candidate.typed-one-pass.endpoints | 200 | 5x100 | 89.4 | 129.3 | 250.6 | 126.5 to 131.0 | 87,384 |  | 0 |
| candidate.typed-one-pass.processes | 500 | 5x100 | 459.5 | 555.2 | 1041.2 | 548.8 to 565.5 | 114,792 |  | 0 |
| stage.assemble-by-byte.endpoints | 200 | 5x100 | 68.5 | 97.9 | 160.4 | 88.9 to 112.2 | 0 |  | 0 |
| stage.assemble-by-byte.processes | 500 | 5x100 | 196.1 | 269.6 | 810.0 | 254.3 to 311.8 | 0 |  | 0 |
| stage.assemble-by-span.endpoints | 200 | 5x100 | 1.1 | 1.3 | 1.4 | 1.2 to 1.3 | 0 |  | 0 |
| stage.assemble-by-span.processes | 500 | 5x100 | 2.8 | 3.3 | 8.2 | 2.9 to 3.7 | 0 |  | 0 |
| stage.document-parse.endpoints | 200 | 5x100 | 59.7 | 73.5 | 132.6 | 70.5 to 75.5 | 72 |  | 0 |
| stage.document-parse.processes | 500 | 5x100 | 272.1 | 345.9 | 1090.0 | 331.8 to 376.6 | 72 |  | 0 |
| stage.format-row-text | 500 | 5x100 | 133.5 | 160.2 | 264.4 | 159.1 to 167.2 | 56,000 |  | 0 |
| stage.typed-from-element.endpoints | 200 | 5x100 | 108.5 | 161.6 | 358.3 | 151.3 to 167.7 | 87,192 |  | 0 |
| stage.typed-from-element.processes | 500 | 5x100 | 423.2 | 547.3 | 1169.3 | 528.0 to 557.8 | 114,600 |  | 0 |
| stage.utf8-to-string.endpoints | 200 | 5x100 | 3.3 | 4.4 | 32.7 | 4.2 to 4.5 | 82,776 |  | 0 |
| stage.utf8-to-string.processes | 500 | 5x100 | 9.5 | 14.9 | 76.5 | 12.4 to 47.6 | 234,328 |  | 0 |

### What limits a tick

This is the `e2e.processes.typical` tick at 500 rows, with a median of 1,849 µs and 355,656 bytes.

| Step | Source | Median µs | Share of tick | Bytes |
| --- | --- | ---: | ---: | ---: |
| Copy the line one byte at a time | `Services/RunnerClient.cs:938-981` | 270 | 15% | 0 |
| Decode UTF-8 to a string | `Services/RunnerClient.cs:953` | 15 | 1% | 234,328 |
| Parse the string to a `JsonDocument` | `Services/RunnerClient.cs:1263` | 346 | 19% | 72 |
| Read the same bytes again into the typed event | `Services/RunnerClient.cs:1394` | 547 | 30% | 114,600 |
| Update the store | `Services/SystemTelemetryService.cs:775-911` | 90 | 5% | 4,560 |
| Pipe reads, thread hops, and contention | by subtraction | 581 | 31% | about 2,100 |

**Parse count.** Each frame is parsed twice. The benchmark checks this from outside. It sends a line with a type error in the first row and a syntax error at the end. The client reports the syntax error, so it read the whole document before it built the typed event. The one-pass prototype reports the type error instead.

**Garbage collection.** A string above 85,000 bytes goes to the large object heap, and that is every process frame from 250 rows up. The gen0, gen1, and gen2 counts are equal at 500 rows, so every collection was a full one. The rate was 3.6 per 100 frames for `inbound` and 0.8 for `e2e`. At one frame per 2 seconds, that is one full collection every 1 to 4 minutes. The app has a different heap, so its rate can differ. The 200-row connection frame has an 82,776-byte string, just under the limit, and caused none.

**Threads and locks.** The read loop takes no lock for an event frame. It parses on a thread pool thread and makes one dispatcher hop per event. Only the store update and the change events run on the UI thread.

## Sensitivity

- **Row count.** From 250 to 1,000 rows, `store.processes.steady` goes from 3,000 to 12,000 property events (4.0 times, asserted), from 29,352 to 113,352 bytes (3.9 times), and from 138 to 604 µs (4.4 times). `inbound.processes` goes from 838 to 3,949 µs (4.7 times).
- **Planted parse.** One extra typed parse in the subscriber adds exactly 114,792 bytes per frame, which is what one parse allocates alone. The minimum time rises from 1,200 to 1,790 µs, and one parse alone takes at least 448 µs. The test asserts the bytes.
- **Planted faults.** Six faults were each put into a scratch copy of the production code: a stale `CpuTime`, exited rows kept, events raised for unchanged values, an extra string per frame, a dropped connection count, and a third notification per tick. Each one failed the suite, and the unchanged copy passed.

## Ranked hypotheses

Shares are of the 1,849 µs and 355,656 bytes above. H1 to H4 were prototyped in scratch copies. All 108 tests passed for each variant. The prototype patches and their raw results are not in the history. Treat the numbers from them as evidence. They are not finished changes.

- `block-copy` is H2 alone.
- `block-copy-one-pass` is H1 and H2. H1 alone was not run.
- `all-four` is H1 to H4.

The prototype runs alternated between the variants for three rounds of 100 samples. These are the medians for `e2e.processes.typical`, with the range of the run medians:

| Rows | Base µs | H2 µs | H1 and H2 µs | H1 to H4 µs | Bytes, base to H1 and H2 |
| ---: | --- | --- | --- | --- | --- |
| 250 | 847 (823 to 1,651) | 685 (612 to 718) | 444 (380 to 453) | 382 (380 to 449) | 179,248 to 62,248 |
| 500 | 1,658 (1,597 to 1,995) | 1,512 (1,090 to 1,521) | 870 (824 to 891) | 760 (750 to 882) | 355,656 to 121,328 |
| 1,000 | 4,082 (3,958 to 4,683) | 2,593 (2,472 to 3,592) | 1,812 (1,436 to 1,872) | 1,642 (1,473 to 1,824) | 709,056 to 239,232 |

At every row count, the ranges for the base and for H1 and H2 do not overlap. H3 and H4 add no gain that clears the noise here. The gain from H1 and H2 at 500 rows is larger than the 620 µs that the single steps predict. The likely reason is less cache and collector pressure, which was not measured.

`inbound.processes` at 500 rows was too noisy to separate the variants (base 2,101 to 3,365 µs, H1 and H2 1,517 to 2,871 µs). Its bytes fell from 351,040 to 116,768, and its full collections from 3.3 per 100 frames to none.

### H1. Read monitor frames once, straight from UTF-8

- **Mechanism.** Check the leading `type` with `Utf8JsonReader`, then deserialize `monitor.processes` and `monitor.endpoints` lines directly from the line buffer. All other frames keep the `JsonDocument` path.
- **Where.** `Services/RunnerClient.cs:953`, `:1263`, `:1394`, and `:1400`.
- **Cost it attacks.** 908 µs (49%) and 349,000 bytes (98%).
- **Expected gain.** The three steps take 15 + 346 + 547 = 908 µs, and one typed pass takes 555 µs. That saves 353 µs, or 19% of the tick. The string's 234,328 bytes go away, which is 66%.
- **Risks.** The line buffer is reused, so nothing may hold it after the call returns. Four cases need a decision or a test: a line with both `re` and `type` (a reply today), a line with no `data` (malformed today, and the prototype accepts it), `type` not in first place (use the old path), and invalid UTF-8 (replaced today, malformed after). The Runner sends none of these. The FIFO order in TLA+ Model 5 holds, because the read loop still finishes one line before it starts the next.
- **Tests that cover it.** `MalformedFrames_ResetOnValidFrame_ThenAbortAtCap5AndDrainPendingTcs`, `Model5_WireOrderedHelloAndImmediateEvents_NeverOverwriteNewerSettingsOrAcquireState`, and `FirstConnect_SingleFlushHelloAndImmediateEvents_PreservesWireOrderAcross20Trials`.
- **Size.** About 40 lines, all in the client and store files.

### H2. Copy the line in blocks

- **Mechanism.** Find the newline with a vectorized search and copy each block with one `Write`, instead of one `WriteByte` call per byte.
- **Where.** `Services/RunnerClient.cs:938-981`.
- **Cost it attacks.** 270 µs (15%) and no bytes.
- **Expected gain.** 270 µs becomes 3 µs, which saves 14% of the tick.
- **Risks.** The 4 MiB limit must still accept a frame of exactly the limit and reject one byte more. The abort after five malformed frames must still leave the loop.
- **Tests that cover it.** `InboundFrameOver4MiB_AbortsCleanlyAndFailsPendingTcs` and the malformed-frame test above. No test sends a frame of exactly 4 MiB.
- **Size.** About 20 lines, in the client and store files.

### H3. Do not notify when the status did not change

- **Mechanism.** The Runner sends an `ok` status before every clean sample (`native/syshub-runner/src/monitor.rs:1178`), and the store raises `TelemetryUpdated` for it. The page therefore renders twice per tick.
- **Where.** `Services/SystemTelemetryService.cs:708-725`.
- **Cost it attacks.** One of the two `TelemetryUpdated` events per tick. From the source, each render rebuilds up to 92 chart points (`Views/LiveMonitorPage.xaml.cs:512-660`). The time on the UI thread is not measured.
- **Expected gain.** Two renders per tick become one. The prototype measured 2 events before and 1 after.
- **Risks.** The event must still fire when the state, the message, or the pending refresh changes. TLA+ Model 2 covers the subscription, not this event.
- **Tests that cover it.** `PartialErrorStatus_PreservedAcrossProcessFramesAndClearedOnlyByExplicitOk`, `PausedRefresh_KeepsValidProcessFrameOnPartialError_ClearsOnFatalPslistError`, and `ConnectionsStoreAndPerSectionStatus_MutateInPlaceAndIsolateErrors`.
- **Size.** About 6 lines, in the client and store files.

### H4. Resolve each parent chain once per tick

- **Mechanism.** `ResolveAcyclicParent` walks from every row to its root on every tick. Remembering the depth of ancestors that are already resolved makes each row one lookup.
- **Where.** `Services/SystemTelemetryService.cs:832` and `:971-1002`.
- **Cost it attacks.** Part of the 65 µs that an unchanged tick costs, which is 3.5% of the tick. The bytes do not change.
- **Expected gain.** `store.processes.typical` at 500 rows went from 92 µs (91 to 93) to 73 µs (70 to 74), about 1% of the tick. This work runs on the UI thread.
- **Risks.** Cycles must still give a null parent, and so must a chain of 64 or more ancestors.
- **Tests that cover it.** `ResolveAcyclicParent_Breaks2CycleSelfLoopStemIntoCycleDepth64AndKeepsValidTree`.
- **Size.** About 20 lines, in the client and store files. The gain is small, so take it only if the store is open for another reason.

### H5. Stop raising events for values that no column shows

- **Mechanism.** A changed row raises 12 events, and table columns bind to 6 of those properties. The other 6 are `PrivateKb`, `WorkingSetKb`, `WorkingSetSortValue`, `CpuPercent`, `CpuSortValue`, and `CpuSeconds`.
- **Where.** `Services/SystemTelemetryService.cs:104-165`.
- **Cost it attacks.** 214 of 429 property events per typical tick, and 3,000 of 6,000 per steady tick. The time in `TableView` is not measured.
- **Expected gain.** Half of the property events. Measure the time in the running app before anyone takes this.
- **Risks.** Four of the six are sort paths in `Views/LiveMonitorPage.xaml`. Live Monitor leaves `AllowLiveShaping` of the table off, so the table should read them only when it sorts, but that needs a check in the running app.
- **Tests that cover it.** `CachedPropertyChangedEventArgs_ReusedAcrossRepeatedUpdatesOnProcessAndConnectionRows` requires all 16 process events today, so it must change too.
- **Size.** About 10 lines and one test, in the client and store files. The check in the app needs whoever owns the views.

### H6. Compare connection keys by exact case

- **Mechanism.** The store hashes each 53-character key three times per tick, ignoring case. The Runner already groups rows by exact key and lowercases the process name inside it.
- **Where.** `Services/SystemTelemetryService.cs:327` and `:339`.
- **Cost it attacks.** Part of the 38 µs that an unchanged tick costs at 200 connections, against 427 µs for that frame's inbound path.
- **Expected gain.** Not measured. It cannot exceed 38 µs.
- **Risks.** Two keys that differ only in case would become two rows.
- **Tests that cover it.** `ConnectionsDefaultOrderAndIncrementalInsert_NeverEmitsResetOrMove`.
- **Size.** 2 lines, in the client and store files.

## Checked and not worth doing now

- **Source-generated JSON.** One typed pass took 546 µs generated and 555 µs with reflection, inside the run-to-run range. It may shorten the first parse after launch, which was not measured.
- **Faster row text.** Formatting three strings per row costs 160 µs for 500 rows, but a typical tick formats about 36 rows, or 11 µs. Unchanged values already skip it.
- **Binary search for inserts.** Rows change in place without a re-sort, so the list is not sorted and a binary search would put rows in different places. Fifty exits and inserts add 69 µs at 500 rows (`churn` against `steady`).
- **Fewer strings per row.** Process names and CPU times are about 44 KB of the 114,600 bytes per typed event, by object-size arithmetic. Reusing them needs a custom converter and saves only short-lived garbage.

## Work outside the client and store files

- **Protocol.** No C# code reads `elapsedSeconds`, and it takes about 27 of 232 bytes per row. Dropping it would shrink each frame by about 12%. It changes `RunnerProtocol.cs`, `protocol.rs`, and `docs/IPC_PROTOCOL.md`.
- **Rust side.** The `pslist` fixture lists `pslist` itself and its `conhost`. Both are new processes in every sample, so they probably cause two removes and two inserts in the table on every tick. This is inferred from the fixture, not measured in the app. Hiding them changes what the user sees, so it needs a product decision.

H1 to H4 need only the client and store files.
