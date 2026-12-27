using System.Buffers;
using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using SysinternalsHub.Services;
using Xunit;
using Xunit.Abstractions;

namespace SysinternalsHub.Tests;

[CollectionDefinition(nameof(PerfBenchmarkTests), DisableParallelization = true)]
public sealed class PerfCollection;

/// <summary>
/// Benchmarks of the Live Monitor path: pipe line in, JSON parsed, store updated, change events raised.
/// <c>SYSHUB_PERF_ITERATIONS=300</c> turns on a measurement run and writes one JSON file per run to
/// <c>SYSHUB_PERF_RESULTS</c> (default: <c>perf-results</c> next to the test assembly).
/// Only event counts, work counts, errors, and allocation ceilings are asserted. Times are reported.
/// Two limits: the <c>typical</c> workload leaves out the working-set changes of every third tick and CPU values
/// that fall back to zero, and the timed store ticks run without UI subscribers.
/// </summary>
[Collection(nameof(PerfBenchmarkTests))]
[Trait("Category", "Perf")]
public sealed class PerfBenchmarkTests(PerfReport report, ITestOutputHelper output) : IClassFixture<PerfReport>
{
    private static readonly Feed<RunnerMonitorProcessesEvent> s_processes = new(
        "processes",
        RunnerFrames.Processes,
        nameof(RunnerClient.MonitorProcesses),
        (client, handler) => client.MonitorProcesses += handler,
        store => store.Processes,
        (store, ev) => Math.Abs(store.Processes.Count - ev.Rows.Count) + ev.Rows.Count(dto =>
            store.FindProcess(dto.Pid, dto.Gen) is not { } row
            || row.Name != dto.Name
            || row.ParentPid != dto.ParentPid
            || row.PrivateKb != dto.PrivateKb
            || row.CpuTime != dto.CpuTime
            || row.CpuText != dto.CpuPercent?.ToString("F1") + "%"),
        [
            nameof(LiveProcessRow.Name), nameof(LiveProcessRow.Pid), nameof(LiveProcessRow.CpuText),
            nameof(LiveProcessRow.PrivateText), nameof(LiveProcessRow.WorkingSetText),
            nameof(LiveProcessRow.Threads), nameof(LiveProcessRow.Handles), nameof(LiveProcessRow.CpuTime)
        ]);

    private static readonly Feed<RunnerMonitorEndpointsEvent> s_endpoints = new(
        "endpoints",
        RunnerFrames.Endpoints,
        nameof(RunnerClient.MonitorEndpoints),
        (client, handler) => client.MonitorEndpoints += handler,
        store => store.Connections,
        (store, ev) =>
        {
            var byKey = store.Connections.ToDictionary(row => row.Key);
            return Math.Abs(byKey.Count - ev.Rows.Count) + ev.Rows.Count(dto =>
                !byKey.TryGetValue(dto.Key, out var row) || row.Count != dto.Count || row.State != dto.State);
        },
        [
            nameof(LiveConnectionRow.ProcessName), nameof(LiveConnectionRow.Pid), nameof(LiveConnectionRow.Protocol),
            nameof(LiveConnectionRow.State), nameof(LiveConnectionRow.Count),
            nameof(LiveConnectionRow.LocalAddress), nameof(LiveConnectionRow.RemoteAddress)
        ]);

    // Every allocation ceiling in this file is a measured value plus 25%. The store is checked at its cheapest tick.
    // The client is checked at its median frame, because the cheapest one hides a cost on every second frame.
    // The store values are those of code that the JIT has finished with. They are the same in Debug and Release,
    // because the runtime library formats the row text. See MeasureSettled for the short runs.
    // FixedTickBytes covers the chart history, which does not grow with the row count.
    // The inbound values are those of a client that reads each frame once. At 866dcbe it read each frame twice,
    // which took 705 bytes per process row and 860 per endpoint row.
    private const double InboundBytesPerProcessRow = 1.25 * 239;
    private const double InboundBytesPerEndpointRow = 1.25 * 444;
    private const double FixedTickBytes = 1.25 * 800;

    [Fact]
    public void GeneratedFrames_MatchFramesFromTheRunnerEncoder() => report.Run(() =>
    {
        // Printed by encode_event_frame in native/syshub-runner/src/core.rs for the pslist and tcpvcon fixtures,
        // cut to one row. The full frames were 235.8 and 213.0 bytes per row.
        const string runnerProcesses = """{"type":"monitor.processes","data":{"timestamp":"12:00:02","systemCpuPercent":17.5,"totalPrivateGb":15.8,"privateMemoryPercent":49.8,"physicalMemoryGb":31.7,"sampleDurationMs":397,"intervalMs":2000,"treeRefreshed":false,"topPrivateConsumers":[{"label":"tailspin","valueMb":4754.0}],"rows":[{"pid":4,"gen":1,"parentPid":0,"depth":1,"name":"System","priority":8,"threads":316,"handles":6204,"privateKb":212,"workingSetKb":7148,"cpuPercent":1.3,"cpuSeconds":1934.585,"cpuTime":"0:32:14.585","elapsedSeconds":221263.35}]}}""";
        const string runnerEndpoints = """{"type":"monitor.endpoints","data":{"timestamp":"12:00:02","totalRawRows":249,"ipv4RawRows":201,"ipv6RawRows":48,"sampleDurationMs":397,"intervalMs":2000,"rows":[{"key":"TCP|svchost.exe|956|LISTENING|0.0.0.0|0.0.0.0","protocol":"TCP","processName":"svchost.exe","pid":956,"state":"LISTENING","localAddress":"0.0.0.0","remoteAddress":"0.0.0.0","count":1}]}}""";

        byte[] processes = RunnerFrames.Processes(500, 3, TickProfile.Steady);
        byte[] endpoints = RunnerFrames.Endpoints(200, 3, TickProfile.Steady);

        Assert.Equal(RunnerFrames.Shape(Encoding.UTF8.GetBytes(runnerProcesses)), RunnerFrames.Shape(processes));
        Assert.Equal(RunnerFrames.Shape(Encoding.UTF8.GetBytes(runnerEndpoints)), RunnerFrames.Shape(endpoints));
        Assert.InRange(processes.Length / 500.0, 235.8 * 0.95, 235.8 * 1.05);
        Assert.InRange(endpoints.Length / 200.0, 213.0 * 0.95, 213.0 * 1.05);
    });

    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    public Task Inbound_ProcessesLineToTypedEvent(int rows) => report.RunAsync(async () =>
    {
        var measured = await MeasureInboundAsync(s_processes, rows);
        AssertWithin(measured, "median bytes", measured.BytesPerOp, 1, rows * InboundBytesPerProcessRow);
    });

    [Theory]
    [InlineData(200)]
    [InlineData(1000)]
    public Task Inbound_EndpointsLineToTypedEvent(int rows) => report.RunAsync(async () =>
    {
        var measured = await MeasureInboundAsync(s_endpoints, rows);
        AssertWithin(measured, "median bytes", measured.BytesPerOp, 1, rows * InboundBytesPerEndpointRow);
    });

    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    public void Store_ProcessesTick(int rows) => report.Run(() =>
    {
        MeasureStoreProfile(s_processes, rows, TickProfile.Unchanged, maxPropertyChanged: 0, maxRowsAddedOrRemoved: 0, maxBytesPerRow: 0);
        MeasureStoreProfile(s_processes, rows, TickProfile.Typical, maxPropertyChanged: rows * 12 / 14.0, maxRowsAddedOrRemoved: 0, maxBytesPerRow: 1.25 * 8);
        MeasureStoreProfile(s_processes, rows, TickProfile.Steady, maxPropertyChanged: rows * 12, maxRowsAddedOrRemoved: 0, maxBytesPerRow: 1.25 * 113);
        MeasureStoreProfile(s_processes, rows, TickProfile.Churn, maxPropertyChanged: rows * 9 / 10 * 12, maxRowsAddedOrRemoved: rows / 10 * 2, maxBytesPerRow: 1.25 * 144);
        MeasureFirstLoad(s_processes, rows, maxBytesPerRow: 1.25 * 625);
    });

    [Theory]
    [InlineData(200)]
    [InlineData(1000)]
    public void Store_EndpointsTick(int rows) => report.Run(() =>
    {
        MeasureStoreProfile(s_endpoints, rows, TickProfile.Unchanged, maxPropertyChanged: 0, maxRowsAddedOrRemoved: 0, maxBytesPerRow: 0);
        MeasureStoreProfile(s_endpoints, rows, TickProfile.Steady, maxPropertyChanged: rows, maxRowsAddedOrRemoved: 0, maxBytesPerRow: 0);
        MeasureStoreProfile(s_endpoints, rows, TickProfile.Churn, maxPropertyChanged: rows * 9 / 10, maxRowsAddedOrRemoved: rows / 10 * 2, maxBytesPerRow: 1.25 * 23);
        MeasureFirstLoad(s_endpoints, rows, maxBytesPerRow: 1.25 * 279);
    });

    [Theory]
    [InlineData(250)]
    [InlineData(500)]
    [InlineData(1000)]
    public Task EndToEnd_PipeWriteToStoreUpdated(int rows) => report.RunAsync(async () =>
    {
        await using var rig = await PipeRig.ConnectAsync();
        using var store = new SysinternalsMonitorStore(rig.Client, initialHardware: null);
        var probe = new CompletionProbe();

        byte[][] frames = Enumerable.Range(0, report.Warmup + report.Iterations)
            .Select(tick => s_processes.Encode(rows, tick, TickProfile.Typical))
            .ToArray();
        // Every changed row in this workload has a new PrivateKb.
        (int Pid, uint Gen, long PrivateKb)[][] expected = [.. frames.Select(frame =>
            RunnerFrames.Parse<RunnerMonitorProcessesEvent>(frame).Rows.Select(dto => (dto.Pid, dto.Gen, dto.PrivateKb)).ToArray())];
        int signals = 0, staleRows = 0;
        store.TelemetryUpdated += (_, _) =>
        {
            long finished = Stopwatch.GetTimestamp();
            foreach (var (pid, gen, privateKb) in expected[signals++ % expected.Length])
            {
                if (store.FindProcess(pid, gen)?.PrivateKb != privateKb) staleRows++;
            }
            probe.Complete(finished);
        };

        var measured = await MeasurePipeAsync("e2e.processes.typical", rows, rig, frames, probe);
        int mismatches = s_processes.CountMismatches(store, RunnerFrames.Parse<RunnerMonitorProcessesEvent>(frames[^1]));

        Record(measured with { Errors = measured.Errors + mismatches + staleRows });
    });

    [Fact]
    public void Stages_ProcessesLine() => report.Run(() =>
    {
        const int rows = 500;
        MeasureStages(s_processes, rows, PerfJsonContext.Default.RunnerFrameRunnerMonitorProcessesEvent);

        double[] cpu = Enumerable.Range(0, rows).Select(i => i % 50 / 10.0 + 0.1).ToArray();
        Record(MeasureOnThread("stage.format-row-text", rows, _ => () =>
        {
            foreach (double c in cpu)
            {
                GC.KeepAlive($"{c * 97:F1} MB");
                GC.KeepAlive($"{c * 101:F1} MB");
                GC.KeepAlive($"{c:F1}%");
            }
        }));
    });

    [Fact]
    public void Stages_EndpointsLine() => report.Run(
        () => MeasureStages(s_endpoints, 200, PerfJsonContext.Default.RunnerFrameRunnerMonitorEndpointsEvent));

    [Fact]
    public Task Sensitivity_SeparatesRowCountsAndDetectsAPlantedParse() => report.RunAsync(async () =>
    {
        var store250 = MeasureStoreTicks(s_processes, 250, TickProfile.Steady);
        var store1000 = MeasureStoreTicks(s_processes, 1000, TickProfile.Steady);
        Assert.Equal(4.0, store1000.Work["propertyChanged"] / store250.Work["propertyChanged"]);
        // The expected factor is 4. The bounds allow one side to run boxing, unoptimized code and the other not.
        Assert.InRange(store1000.MinBytesPerOp / store250.MinBytesPerOp, 2, 7);

        byte[][] frames = [RunnerFrames.Processes(500, 1, TickProfile.Steady)];
        var singleParse = MeasureOnThread("sensitivity.one-typed-parse", 500,
            _ => () => GC.KeepAlive(RunnerFrames.Parse<RunnerMonitorProcessesEvent>(frames[0])));
        var plain = await MeasureHandlerAsync("sensitivity.inbound", () => { });
        var planted = await MeasureHandlerAsync("sensitivity.inbound-planted-parse",
            () => GC.KeepAlive(RunnerFrames.Parse<RunnerMonitorProcessesEvent>(frames[0])));
        Record(singleParse);
        Record(plain);
        Record(planted);

        Assert.InRange((planted.MinBytesPerOp - plain.MinBytesPerOp) / singleParse.MinBytesPerOp, 0.8, 1.2);

        async Task<Measurement> MeasureHandlerAsync(string workload, Action extraWork)
        {
            await using var rig = await PipeRig.ConnectAsync();
            var probe = new CompletionProbe();
            rig.Client.MonitorProcesses += _ =>
            {
                extraWork();
                probe.Complete();
            };
            return await MeasurePipeAsync(workload, 500, rig, frames, probe);
        }
    });

    /// <summary>The other checks read their expected values with the client's types, so they miss a property that stops binding.</summary>
    [Fact]
    public Task Rows_HoldTheLiteralValuesOfAFrame() => report.RunAsync(async () =>
    {
        await using var rig = await PipeRig.ConnectAsync();
        using var store = new SysinternalsMonitorStore(rig.Client, initialHardware: null);
        var probe = new CompletionProbe();
        var countsAtEvent = new List<(int Processes, int CpuPoints, int Connections)>();
        store.TelemetryUpdated += (_, _) =>
        {
            countsAtEvent.Add((store.Processes.Count, store.CpuHistory.Count, store.Connections.Count));
            probe.Complete();
        };

        await rig.Connection.SendRawBytesAsync(RunnerFrames.Processes(250, 4, TickProfile.Steady));
        await probe.WaitAsync();
        await rig.Connection.SendRawBytesAsync(RunnerFrames.Endpoints(200, 4, TickProfile.Steady));
        await probe.WaitAsync();

        // The end-to-end check sees only existing process rows, not new ones, chart points, or connections.
        Assert.Equal([(250, 1, 0), (250, 1, 200)], countsAtEvent);
        Assert.Equal((12.9, 40.4), (store.LatestPrivateMemoryGb, store.LatestPrivateMemoryPercent));

        var process = Assert.Single(store.Processes, row => row.Pid == 172);
        Assert.Equal(("cli", 1u, 72, 4, 8, 10, 230), (process.Name, process.Generation, process.ParentPid, process.Depth, process.Priority, process.Threads, process.Handles));
        Assert.Equal((335158L, 256902L, 4.7, 63.064), (process.PrivateKb, process.WorkingSetKb, process.CpuPercent, process.CpuSeconds));
        Assert.Equal(("327.3 MB", "250.9 MB", "4.7%", "0:01:03.064"), (process.PrivateText, process.WorkingSetText, process.CpuText, process.CpuTime));

        var endpoint = Assert.Single(store.Connections, row => row.Pid == 176);
        Assert.Equal("TCPV6|spoolsv.exe|176|ESTABLISHED|[0:0:0:0:0:0:0:1]|203.0.43.43", endpoint.Key);
        Assert.Equal(
            ("TCPV6", "spoolsv.exe", "ESTABLISHED", "[0:0:0:0:0:0:0:1]", "203.0.43.43", 2),
            (endpoint.Protocol, endpoint.ProcessName, endpoint.State, endpoint.LocalAddress, endpoint.RemoteAddress, endpoint.Count));
    });

    private async Task<Measurement> MeasureInboundAsync<TEvent>(Feed<TEvent> feed, int rows)
        where TEvent : class
    {
        await using var rig = await PipeRig.ConnectAsync();
        var probe = new CompletionProbe();
        TEvent? last = null;
        feed.Subscribe(rig.Client, ev =>
        {
            last = ev;
            probe.Complete();
        });
        byte[][] frames = Enumerable.Range(0, 8).Select(tick => feed.Encode(rows, tick, TickProfile.Steady)).ToArray();

        var measured = await MeasurePipeAsync($"inbound.{feed.Name}", rows, rig, frames, probe);
        var onePass = MeasureOnThread("candidate.typed-one-pass", rows, _ => () => GC.KeepAlive(RunnerFrames.Parse<TEvent>(frames[0])));
        // A UTF-16 copy of the frame takes two bytes for each byte of it. A second read without such a copy
        // allocates almost nothing, so only the time ratio shows it.
        int utf16Copies = (int)Math.Round((measured.MinBytesPerOp - onePass.MinBytesPerOp) / (2.0 * frames[0].Length));
        measured.Work["utf16Copies"] = utf16Copies;
        measured.Work["minTimeVsOnePass"] = measured.MinUs / onePass.MinUs;
        measured.Work["frameBytes"] = frames[0].Length;
        Record(measured);

        int lastFrame = (report.Warmup + report.Iterations - 1) % frames.Length;
        Assert.Equal(
            JsonSerializer.Serialize(RunnerFrames.Parse<TEvent>(frames[lastFrame])),
            JsonSerializer.Serialize(last));
        AssertWithin(measured, "utf16Copies", utf16Copies, 0, 0);

        // The client raises nothing for an unknown event type, so a small status frame marks its completion.
        await using var controlRig = await PipeRig.ConnectAsync();
        var controlProbe = new CompletionProbe();
        controlRig.Client.MonitorStatus += _ => controlProbe.Complete();
        byte[] ignored = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(frames[0]).Replace($"monitor.{feed.Name}", $"ignored.{feed.Name}"));
        byte[] marker = """{"type":"monitor.status","data":{"message":"","section":"processes","state":"ok","tool":null}}"""u8.ToArray();
        Record(await MeasurePipeAsync(
            $"inbound.{feed.Name}.ignored-type", rows, controlRig, [[.. ignored, .. marker, (byte)'\n']], controlProbe));
        return measured;
    }

    private void MeasureStages<TEvent>(
        Feed<TEvent> feed,
        int rows,
        JsonTypeInfo<RunnerFrame<TEvent>> generated)
    {
        output.WriteLine(PerfReport.StageNote);
        byte[] line = feed.Encode(rows, 1, TickProfile.Steady);
        byte[] body = line[..^1];
        string text = Encoding.UTF8.GetString(body);
        using var document = JsonDocument.Parse(text);
        JsonElement data = document.RootElement.GetProperty("data");
        var stream = new MemoryStream(4096);

        (string Name, Action Run)[] stages =
        [
            ("stage.assemble-by-byte", () =>
            {
                stream.SetLength(0);
                foreach (byte b in line)
                {
                    if (b != (byte)'\n') stream.WriteByte(b);
                }
            }),
            ("stage.assemble-by-span", () =>
            {
                stream.SetLength(0);
                for (int offset = 0; offset < line.Length; offset += 16384)
                {
                    var chunk = line.AsSpan(offset, Math.Min(16384, line.Length - offset));
                    int newline = chunk.IndexOf((byte)'\n');
                    stream.Write(newline < 0 ? chunk : chunk[..newline]);
                }
            }),
            ("stage.utf8-to-string", () => GC.KeepAlive(Encoding.UTF8.GetString(body))),
            ("stage.document-parse", () => JsonDocument.Parse(text).Dispose()),
            ("stage.typed-from-element", () => GC.KeepAlive(data.Deserialize<TEvent>(RunnerProtocol.JsonOptions))),
            ("candidate.typed-one-pass", () => GC.KeepAlive(RunnerFrames.Parse<TEvent>(body))),
            ("candidate.generated-one-pass", () => GC.KeepAlive(JsonSerializer.Deserialize(body, generated)))
        ];
        foreach (var (name, run) in stages)
        {
            Record(MeasureOnThread($"{name}.{feed.Name}", rows, _ => run));
        }
    }

    private void MeasureStoreProfile<TEvent>(
        Feed<TEvent> feed,
        int rows,
        TickProfile profile,
        double maxPropertyChanged,
        int maxRowsAddedOrRemoved,
        double maxBytesPerRow)
    {
        double maxBytes = rows * maxBytesPerRow + FixedTickBytes;
        var measured = Record(MeasureSettled(maxBytes, () => MeasureStoreTicks(feed, rows, profile)));
        AssertWithin(measured, "propertyChanged", measured.Work["propertyChanged"], 0, maxPropertyChanged);
        AssertWithin(measured, "rowsAddedOrRemoved", measured.Work["rowsAddedOrRemoved"], 0, maxRowsAddedOrRemoved);
        AssertWithin(measured, "rowsResetMovedOrReplaced", measured.Work["rowsResetMovedOrReplaced"], 0, 0);
        AssertWithin(measured, "telemetryUpdated", measured.Work["telemetryUpdated"], 1, 1);
        AssertWithin(measured, "bytes", measured.MinBytesPerOp, 0, maxBytes);
    }

    /// <summary>
    /// Between its first and its final code the JIT runs a profiling version that boxes each formatted double, which
    /// takes a steady row from 113 to 185 bytes. A short run can see only that version, for over 10 s when other work
    /// shares its only core, so it pauses and measures again. Code that really allocates more stays over the limit.
    /// </summary>
    private static Measurement MeasureSettled(double maxBytes, Func<Measurement> measure)
    {
        var measured = measure();
        var waited = Stopwatch.StartNew();
        while (measured.MinBytesPerOp > maxBytes && waited.Elapsed < TimeSpan.FromSeconds(60))
        {
            Thread.Sleep(150);
            measured = measure();
        }
        return measured;
    }

    private static void AssertWithin(Measurement measured, string name, double actual, double min, double max)
        => Assert.True(actual >= min && actual <= max, string.Create(
            CultureInfo.InvariantCulture, $"{measured.Workload} rows={measured.Rows}: {name} is {actual}, allowed {min} to {max}."));

    private Measurement MeasureStoreTicks<TEvent>(Feed<TEvent> feed, int rows, TickProfile profile)
    {
        using var rig = new StoreRig<TEvent>(feed);
        rig.Raise(feed.EventAt(rows, 0, profile));
        TEvent last = default!;
        var measured = MeasureOnThread($"store.{feed.Name}.{profile.Name}", rows, tick =>
        {
            TEvent ev = last = feed.EventAt(rows, tick + 1, profile);
            return () => rig.Raise(ev);
        });
        return measured with
        {
            Work = CountEvents(feed, rows, profile),
            Errors = feed.CountMismatches(rig.Store, last)
        };
    }

    private void MeasureFirstLoad<TEvent>(Feed<TEvent> feed, int rows, double maxBytesPerRow)
    {
        StoreRig<TEvent>? rig = null;
        TEvent last = default!;
        var measured = MeasureSettled(rows * maxBytesPerRow, () => MeasureOnThread($"store.{feed.Name}.first-load", rows, _ =>
        {
            rig?.Dispose();
            var fresh = rig = new StoreRig<TEvent>(feed);
            TEvent ev = last = feed.EventAt(rows, 0, TickProfile.Steady);
            return () => fresh.Raise(ev);
        }));
        using (rig)
        {
            Record(measured with { Errors = feed.CountMismatches(rig!.Store, last) });
            Assert.Equal(rows, feed.Rows(rig.Store).Count);
            AssertWithin(measured, "bytes", measured.MinBytesPerOp, 1, rows * maxBytesPerRow);
        }
    }

    /// <summary>Counts events in a separate pass, so that the counting handlers do not slow the timed ticks.</summary>
    private static Dictionary<string, double> CountEvents<TEvent>(Feed<TEvent> feed, int rows, TickProfile profile)
    {
        // Fourteen ticks is one full cycle of TickProfile.Typical.
        const int ticks = 14;
        using var rig = new StoreRig<TEvent>(feed);
        rig.Raise(feed.EventAt(rows, 0, profile));

        int all = 0, displayed = 0, addedOrRemoved = 0, otherRowChanges = 0, telemetry = 0;
        PropertyChangedEventHandler onRow = (_, e) =>
        {
            all++;
            if (feed.DisplayedProperties.Contains(e.PropertyName!)) displayed++;
        };
        var collection = feed.Rows(rig.Store);
        foreach (INotifyPropertyChanged row in collection) row.PropertyChanged += onRow;
        ((INotifyCollectionChanged)collection).CollectionChanged += (_, e) =>
        {
            if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove) addedOrRemoved++;
            else otherRowChanges++;
            foreach (INotifyPropertyChanged row in e.NewItems ?? Array.Empty<object>()) row.PropertyChanged += onRow;
            foreach (INotifyPropertyChanged row in e.OldItems ?? Array.Empty<object>()) row.PropertyChanged -= onRow;
        };
        rig.Store.TelemetryUpdated += (_, _) => telemetry++;

        for (int tick = 1; tick <= ticks; tick++)
        {
            // The Runner sends an "ok" status frame before each clean sample.
            rig.RaiseStatus(new RunnerMonitorStatusEvent { State = "ok", Section = feed.Name == "processes" ? "processes" : "connections" });
            rig.Raise(feed.EventAt(rows, tick, profile));
        }

        return new Dictionary<string, double>
        {
            ["propertyChanged"] = (double)all / ticks,
            ["displayedPropertyChanged"] = (double)displayed / ticks,
            ["rowsAddedOrRemoved"] = (double)addedOrRemoved / ticks,
            ["rowsResetMovedOrReplaced"] = otherRowChanges,
            ["telemetryUpdated"] = (double)telemetry / ticks
        };
    }

    private Measurement MeasureOnThread(string workload, int rows, Func<int, Action> prepare)
    {
        var samples = new double[report.Iterations];
        double first = 0;
        var bytes = new long[report.Iterations];
        for (int i = 0; i < report.Warmup + report.Iterations; i++)
        {
            report.LetJitSettle(i);
            Action run = prepare(i);
            long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            run();
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;

            if (i == 0) first = elapsed;
            if (i < report.Warmup) continue;
            samples[i - report.Warmup] = elapsed;
            bytes[i - report.Warmup] = allocated;
        }
        return Measurement.From(workload, rows, samples, first, bytes, [], errors: 0);
    }

    /// <summary>One frame in flight at a time. Bytes cover the whole process, including the small server-side write.</summary>
    private async Task<Measurement> MeasurePipeAsync(
        string workload,
        int rows,
        PipeRig rig,
        byte[][] frames,
        CompletionProbe probe)
    {
        var samples = new double[report.Iterations];
        var bytes = new long[report.Iterations];
        double first = 0;
        int[] collectionsBefore = [];
        int errorsBefore = App.RecordedUiErrors.Count;

        for (int i = 0; i < report.Warmup + report.Iterations; i++)
        {
            report.LetJitSettle(i);
            if (i == report.Warmup)
            {
                collectionsBefore = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
            }
            if (probe.Pending != 0) Assert.Fail($"{workload} rows={rows}: one frame raised more than one signal.");
            long bytesBefore = GC.GetTotalAllocatedBytes(precise: true);
            long started = Stopwatch.GetTimestamp();
            Task write = rig.Connection.SendRawBytesAsync(frames[i % frames.Length]);
            long completed = await probe.WaitAsync();
            await write;
            if (completed <= started) Assert.Fail($"{workload} rows={rows}: the signal is older than the frame.");

            double elapsed = Stopwatch.GetElapsedTime(started, completed).TotalMicroseconds;
            if (i == 0) first = elapsed;
            if (i < report.Warmup) continue;
            samples[i - report.Warmup] = elapsed;
            bytes[i - report.Warmup] = GC.GetTotalAllocatedBytes(precise: true) - bytesBefore;
        }

        var work = new Dictionary<string, double>
        {
            ["framesPerSecond"] = 1e6 / samples.Average(),
            ["gen0"] = GC.CollectionCount(0) - collectionsBefore[0],
            ["gen1"] = GC.CollectionCount(1) - collectionsBefore[1],
            ["gen2"] = GC.CollectionCount(2) - collectionsBefore[2]
        };
        int errors = App.RecordedUiErrors.Skip(errorsBefore).Count(IsFrameError);
        return Measurement.From(workload, rows, samples, first, bytes, work, errors);
    }

    private Measurement Record(Measurement measurement)
    {
        report.Add(measurement);
        output.WriteLine(measurement.ToString());
        AssertWithin(measurement, "errors", measurement.Errors, 0, 0);
        return measurement;
    }

    private static bool IsFrameError(string message)
        => message.StartsWith("Malformed Runner", StringComparison.Ordinal)
        || message.StartsWith("Inbound", StringComparison.Ordinal);

    /// <summary>One Live Monitor table: its wire frames, its client event, and its rows in the store.</summary>
    private sealed record Feed<TEvent>(
        string Name,
        Func<int, int, TickProfile, byte[]> Encode,
        string ClientEvent,
        Action<RunnerClient, Action<TEvent>> Subscribe,
        Func<SysinternalsMonitorStore, IList> Rows,
        Func<SysinternalsMonitorStore, TEvent, int> CountMismatches,
        HashSet<string> DisplayedProperties)
    {
        // Parsing gives each tick its own string instances, as in the app.
        public TEvent EventAt(int rows, int tick, TickProfile profile)
            => RunnerFrames.Parse<TEvent>(Encode(rows, tick, profile));
    }

    /// <summary>A store on an unconnected client, so a tick runs on the calling thread without a pipe.</summary>
    private sealed class StoreRig<TEvent> : IDisposable
    {
        private readonly RunnerClient _client = new("syshub-perf-unconnected", (uint)Environment.ProcessId);

        public SysinternalsMonitorStore Store { get; }
        public Action<TEvent> Raise { get; }
        public Action<RunnerMonitorStatusEvent> RaiseStatus { get; }

        public StoreRig(Feed<TEvent> feed)
        {
            Store = new SysinternalsMonitorStore(_client, initialHardware: null);
            Raise = Subscribers<TEvent>(feed.ClientEvent);
            RaiseStatus = Subscribers<RunnerMonitorStatusEvent>(nameof(RunnerClient.MonitorStatus));
        }

        private Action<T> Subscribers<T>(string clientEvent)
            => (Action<T>)typeof(RunnerClient)
                .GetField(clientEvent, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(_client)!;

        public void Dispose()
        {
            Store.Dispose();
            _client.Dispose();
        }
    }

    private sealed class CompletionProbe
    {
        private readonly SemaphoreSlim _completed = new(0);
        private long _timestamp;

        public int Pending => _completed.CurrentCount;

        public void Complete() => Complete(Stopwatch.GetTimestamp());

        public void Complete(long timestamp)
        {
            Volatile.Write(ref _timestamp, timestamp);
            _completed.Release();
        }

        public async Task<long> WaitAsync()
        {
            Assert.True(await _completed.WaitAsync(TimeSpan.FromSeconds(30)), "The client did not handle a frame within 30 s.");
            return Volatile.Read(ref _timestamp);
        }
    }

    private sealed class PipeRig : IAsyncDisposable
    {
        private readonly MockRunnerPipeServer _server;

        public RunnerClient Client { get; }
        public MockPipeConnection Connection { get; }

        private PipeRig(MockRunnerPipeServer server, RunnerClient client, MockPipeConnection connection)
            => (_server, Client, Connection) = (server, client, connection);

        public static async Task<PipeRig> ConnectAsync()
        {
            var connected = new TaskCompletionSource<MockPipeConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
            var server = new MockRunnerPipeServer(async (conn, ct) =>
            {
                if (await conn.ReadRequestAsync(ct) is not { } hello) return;
                await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
                connected.TrySetResult(conn);
                while (await conn.ReadRequestAsync(ct) is { } request)
                {
                    await conn.SendOkAsync(request.Id, new { }, ct);
                }
            });
            var client = new RunnerClient(server.PipeName, server.ServerPid);
            await client.ConnectAndHelloAsync();
            return new PipeRig(server, client, await connected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _server.DisposeAsync();
        }
    }
}

/// <summary>How one tick differs from the tick before it.</summary>
/// <param name="Name">Workload name in the report.</param>
/// <param name="ChangePeriod">Each row changes every value once per this many ticks. 0 means never.</param>
/// <param name="ReplacesTenth">A tenth of the rows exit and are replaced by new PIDs on every tick.</param>
internal sealed record TickProfile(string Name, int ChangePeriod, bool ReplacesTenth)
{
    public static readonly TickProfile Unchanged = new("unchanged", 0, false);

    // 59 to 80 of about 1020 live processes changed a pslist value per 2 s tick on the baseline machine.
    public static readonly TickProfile Typical = new("typical", 14, false);
    public static readonly TickProfile Steady = new("steady", 1, false);
    public static readonly TickProfile Churn = new("churn", 1, true);

    public int Version(int slot, int tick)
        => ChangePeriod == 0 ? 0 : (tick + slot % ChangePeriod) / ChangePeriod;

    // The first tenth of the slots are the parents of all other rows and never exit.
    public int Incarnation(int slot, int rows, int tick)
        => !ReplacesTenth || slot < rows / 10 ? 0 : (tick + (slot - rows / 10) % 9) / 9;
}

internal sealed record RunnerFrame<TEvent>(string Type, TEvent Data);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(RunnerFrame<RunnerMonitorProcessesEvent>))]
[JsonSerializable(typeof(RunnerFrame<RunnerMonitorEndpointsEvent>))]
internal sealed partial class PerfJsonContext : JsonSerializerContext;

/// <summary>
/// Writes frames as the Runner does: keys are in the order of the fields in <c>protocol.rs</c> and
/// <c>parse.rs</c>, nulls are present, and whole floats keep their ".0".
/// </summary>
internal static class RunnerFrames
{
    private static readonly string[] s_processNames =
    [
        "svchost", "RuntimeBroker", "app", "conhost", "cmd", "tool", "msedgewebview2", "run",
        "MpDefenderCoreService", "svchost", "cli", "spoolsv", "svchost", "Sample App (Beta)", "svchost", "sync_helper"
    ];

    private static readonly (string Protocol, string State, string Local)[] s_endpointKinds =
    [
        ("TCP", "LISTENING", "0.0.0.0"),
        ("TCP", "ESTABLISHED", "198.51.100.12"),
        ("UDP", "UDP", "0.0.0.0"),
        ("TCPV6", "ESTABLISHED", "[0:0:0:0:0:0:0:1]"),
        ("TCP", "TIME_WAIT", "198.51.100.12")
    ];

    public static byte[] Processes(int rows, int tick, TickProfile profile) => Write("monitor.processes", json =>
    {
        int parents = rows / 10;
        json.WriteString("timestamp", TimeSpan.FromSeconds(43200 + tick * 2).ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture));
        WriteFloat(json, "systemCpuPercent", 10 + tick % 40);
        WriteFloat(json, "totalPrivateGb", 12.9);
        WriteFloat(json, "privateMemoryPercent", 40.4);
        WriteFloat(json, "physicalMemoryGb", 31.9);
        json.WriteNumber("sampleDurationMs", 397);
        json.WriteNumber("intervalMs", 2000);
        json.WriteBoolean("treeRefreshed", false);
        json.WriteStartArray("topPrivateConsumers");
        for (int i = 0; i < 5; i++)
        {
            json.WriteStartObject();
            json.WriteString("label", s_processNames[i]);
            WriteFloat(json, "valueMb", 3500 - i * 400 + profile.Version(i, tick) % 50);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteStartArray("rows");
        for (int slot = 0; slot < rows; slot++)
        {
            int version = profile.Version(slot, tick);
            int incarnation = profile.Incarnation(slot, rows, tick);
            int? parent = slot == 0 ? null : slot < parents ? (slot - 1) / 3 : slot % parents;
            double cpuSeconds = Math.Round(slot * 1.5 + incarnation + version * 0.016, 3);

            json.WriteStartObject();
            json.WriteNumber("pid", Pid(slot, incarnation, rows));
            json.WriteNumber("gen", 1);
            if (parent is int p) json.WriteNumber("parentPid", Pid(p, 0, rows));
            else json.WriteNull("parentPid");
            json.WriteNumber("depth", Depth(slot, parents));
            json.WriteString("name", s_processNames[slot % s_processNames.Length]);
            json.WriteNumber("priority", 8);
            json.WriteNumber("threads", 4 + slot % 40 + version % 7);
            json.WriteNumber("handles", 100 + slot * 3 % 900 + version % 11);
            // 128 KB is more than the 0.1 MB display step, so every change also changes the formatted text.
            json.WriteNumber("privateKb", 2048 + slot * 7919 % 400_000 + version * 128);
            json.WriteNumber("workingSetKb", 4096 + slot * 6007 % 400_000 + version * 128);
            WriteFloat(json, "cpuPercent", Math.Round(0.1 + (slot + version) % 50 / 10.0, 1));
            WriteFloat(json, "cpuSeconds", cpuSeconds);
            json.WriteString("cpuTime", TimeSpan.FromSeconds(cpuSeconds).ToString(@"h\:mm\:ss\.fff", CultureInfo.InvariantCulture));
            WriteFloat(json, "elapsedSeconds", 72000.262 + tick * 2);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    });

    public static byte[] Endpoints(int rows, int tick, TickProfile profile) => Write("monitor.endpoints", json =>
    {
        json.WriteString("timestamp", "12:00:02");
        json.WriteNumber("totalRawRows", rows * 11 / 6);
        json.WriteNumber("ipv4RawRows", rows * 3 / 2);
        json.WriteNumber("ipv6RawRows", rows / 3);
        json.WriteNumber("sampleDurationMs", 397);
        json.WriteNumber("intervalMs", 2000);
        json.WriteStartArray("rows");
        for (int slot = 0; slot < rows; slot++)
        {
            var (protocol, state, local) = s_endpointKinds[slot % s_endpointKinds.Length];
            int pid = Pid(slot, profile.Incarnation(slot, rows, tick), rows);
            string process = s_processNames[slot % s_processNames.Length] + ".exe";
            string remote = state switch
            {
                "LISTENING" => "0.0.0.0",
                "UDP" => "*",
                _ => $"203.0.{slot % 113}.{slot % 250}"
            };

            json.WriteStartObject();
            json.WriteString("key", $"{protocol}|{process.ToLowerInvariant()}|{pid}|{state}|{local}|{remote}");
            json.WriteString("protocol", protocol);
            json.WriteString("processName", process);
            json.WriteNumber("pid", pid);
            json.WriteString("state", state);
            json.WriteString("localAddress", local);
            json.WriteString("remoteAddress", remote);
            json.WriteNumber("count", 1 + profile.Version(slot, tick) % 3);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    });

    public static TEvent Parse<TEvent>(ReadOnlySpan<byte> line)
        => JsonSerializer.Deserialize<RunnerFrame<TEvent>>(line, RunnerProtocol.JsonOptions)!.Data;

    /// <summary>Property names in order with their JSON types. An array is described by its last element.</summary>
    public static string Shape(byte[] line)
    {
        using var document = JsonDocument.Parse(line);
        return Describe(document.RootElement);

        static string Describe(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject().Select(p => p.Name + ":" + Describe(p.Value))) + "}",
            JsonValueKind.Array => "[" + Describe(element.EnumerateArray().Last()) + "]",
            JsonValueKind.Number => element.GetRawText().Contains('.') ? "float" : "int",
            JsonValueKind.True or JsonValueKind.False => "bool",
            var kind => kind.ToString()
        };
    }

    private static int Pid(int slot, int incarnation, int rows) => 4 * (1 + slot + rows * incarnation);

    private static int Depth(int slot, int parents)
    {
        int depth = 0;
        for (; slot > 0; slot = slot < parents ? (slot - 1) / 3 : slot % parents) depth++;
        return depth;
    }

    private static void WriteFloat(Utf8JsonWriter json, string name, double value)
    {
        json.WritePropertyName(name);
        json.WriteRawValue(value.ToString("0.0##", CultureInfo.InvariantCulture));
    }

    private static byte[] Write(string type, Action<Utf8JsonWriter> writeData)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", type);
            json.WriteStartObject("data");
            writeData(json);
            json.WriteEndObject();
            json.WriteEndObject();
        }
        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }
}

/// <summary>
/// <c>BytesPerOp</c> is the median. The mean is higher on the pipe path, because a pooled JSON buffer is
/// allocated again when the read loop resumes on a thread that does not hold one.
/// <c>FirstUs</c> is a cold start only for the first case in the process. Later cases reuse compiled code.
/// </summary>
public sealed record Measurement(
    string Workload,
    int Rows,
    int N,
    double FirstUs,
    double MinUs,
    double MedianUs,
    double P95Us,
    double MaxUs,
    double MinBytesPerOp,
    double BytesPerOp,
    double MeanBytesPerOp,
    Dictionary<string, double> Work,
    int Errors,
    double[] SamplesUs)
{
    public static Measurement From(
        string workload,
        int rows,
        double[] samples,
        double first,
        long[] bytes,
        Dictionary<string, double> work,
        int errors)
    {
        double[] sorted = [.. samples.Order()];
        long[] sortedBytes = [.. bytes.Order()];
        int n = sorted.Length;
        double median = (sorted[(n - 1) / 2] + sorted[n / 2]) / 2;
        double p95 = sorted[(int)Math.Ceiling(n * 0.95) - 1];
        return new Measurement(
            workload, rows, n, first, sorted[0], median, p95, sorted[^1], sortedBytes[0], sortedBytes[n / 2], bytes.Average(), work, errors,
            [.. samples.Select(us => Math.Round(us, 1))]);
    }

    public override string ToString()
    {
        string work = string.Join(" ", Work.Select(w => string.Create(CultureInfo.InvariantCulture, $"{w.Key}={w.Value:0.##}")));
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Workload,-40} rows={Rows,-5} n={N,-4} min={MinUs:F1} median={MedianUs:F1} p95={P95Us:F1} range={MinUs:F1}..{MaxUs:F1} us  bytes/op={BytesPerOp:F0} (mean {MeanBytesPerOp:F0})  {work}  errors={Errors}");
    }
}

public sealed class PerfReport : IDisposable
{
    public const string StageNote =
        "stage.* cases time the steps of the old client, which read each frame twice, one by one. They do not follow later client changes.";

    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly List<Measurement> _measurements = [];
    private readonly List<string> _failures = [];
    private readonly bool _isMeasurementRun;

    // Pipe cases count the bytes of the whole process. A thread that is not the client's sometimes allocates during
    // the first frames, and five frames did not always include one without those bytes.
    public int Iterations { get; } = 40;
    public int Warmup { get; } = 2;

    public PerfReport()
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("SYSHUB_PERF_ITERATIONS"), out int iterations) && iterations > 0)
        {
            _isMeasurementRun = true;
            Iterations = iterations;
            Warmup = 150;
        }
    }

    /// <summary>
    /// The JIT recompiles hot methods only after 100 ms without new ones. The app has that pause between ticks,
    /// but a tight loop does not, and without it 1000 churning connections measured 3.5 ms instead of 0.7 ms.
    /// </summary>
    public void LetJitSettle(int iteration)
    {
        if (_isMeasurementRun && iteration <= Warmup && iteration % 25 == 0) Thread.Sleep(150);
    }

    public void Add(Measurement measurement) => _measurements.Add(measurement);

    /// <summary>Runs the body of a test and keeps its failure for the results file.</summary>
    public void Run(Action test, [CallerMemberName] string name = "")
    {
        try
        {
            test();
        }
        catch (Exception ex)
        {
            _failures.Add($"{name}: {ex.Message}");
            throw;
        }
    }

    /// <inheritdoc cref="Run"/>
    public async Task RunAsync(Func<Task> test, [CallerMemberName] string name = "")
    {
        try
        {
            await test();
        }
        catch (Exception ex)
        {
            _failures.Add($"{name}: {ex.Message}");
            throw;
        }
    }

    public void Dispose()
    {
        if (!_isMeasurementRun) return;

        string directory = Environment.GetEnvironmentVariable("SYSHUB_PERF_RESULTS") is { Length: > 0 } configured
            ? configured
            : Path.Combine(AppContext.BaseDirectory, "perf-results");
        Directory.CreateDirectory(directory);
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var run = new
        {
            startedUtc = _startedUtc,
            configuration,
            runtime = RuntimeInformation.FrameworkDescription,
            logicalCores = Environment.ProcessorCount,
            iterations = Iterations,
            warmup = Warmup,
            failures = _failures,
            stageNote = StageNote,
            measurements = _measurements
        };
        string status = _failures.Count == 0 ? "" : "FAILED-";
        string file = Path.Combine(directory, $"{status}csharp-{configuration}-{_startedUtc:yyyyMMdd'T'HHmmss}.json");
        File.WriteAllText(file, JsonSerializer.Serialize(run, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }
}
