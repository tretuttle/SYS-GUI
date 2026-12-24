using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class LauncherAndSettingsTests
{
    private static ToolInfo MakeCliTool(string id = "pslist") => new()
    {
        Id = id,
        DisplayName = "PsList",
        ExecutableName = $"{id}.exe",
        FullExecutablePath = $@"C:\Tools\{id}.exe",
        IsGui = false,
        Category = SysinternalsCategory.Process,
        IsInstalled = true
    };

    [Fact]
    public async Task RunCliInlineAsync_ReordersOutOfOrderSeqAndIgnoresZeroOrDuplicateSeq()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            var start = await conn.ReadRequestAsync(ct);
            if (start is null) return;
            Assert.Equal("run.start", start.Type);
            string runId = start.Data.GetProperty("runId").GetString()!;
            await conn.SendOkAsync(start.Id, new { runId }, ct);

            await conn.SendEventAsync("run.output", new RunnerRunOutputEvent { RunId = runId, Seq = 0, Stream = "stdout", Text = "IGNORED_ZERO" }, ct);
            await conn.SendEventAsync("run.output", new RunnerRunOutputEvent { RunId = runId, Seq = 3, Stream = "stdout", Text = "three" }, ct);
            await conn.SendEventAsync("run.output", new RunnerRunOutputEvent { RunId = runId, Seq = 1, Stream = "stdout", Text = "one" }, ct);
            await conn.SendEventAsync("run.output", new RunnerRunOutputEvent { RunId = runId, Seq = 4, Stream = "stderr", Text = "four" }, ct);
            await conn.SendEventAsync("run.output", new RunnerRunOutputEvent { RunId = runId, Seq = 2, Stream = "stdout", Text = "two" }, ct);
            await conn.SendEventAsync("run.output", new RunnerRunOutputEvent { RunId = runId, Seq = 2, Stream = "stdout", Text = "DUP_TWO" }, ct);
            await conn.SendEventAsync("run.exit", new RunnerRunExitEvent { RunId = runId, ExitCode = 0, TimedOut = false, Cancelled = false, DurationMs = 37 }, ct);
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);

        var chunks = new List<(string Stream, string Text)>();
        var transitions = new List<InlineRunState>();
        launcher.InlineRunStateChanged += (_, st) => transitions.Add(st);

        var result = await launcher.RunCliInlineAsync(
            "run-reorder-1",
            MakeCliTool(),
            "-t",
            (stream, text) => chunks.Add((stream, text)),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.False(result.Cancelled);
        Assert.Equal(37UL, result.DurationMs);
        Assert.Equal(InlineRunState.Completed, result.FinalState);
        Assert.Equal(
            new[] { ("stdout", "one"), ("stdout", "two"), ("stdout", "three"), ("stderr", "four") },
            chunks);
        Assert.Equal(new[] { InlineRunState.Running, InlineRunState.Completed }, transitions);
        Assert.Null(launcher.GetRunState("run-reorder-1"));
    }

    [Fact]
    public async Task RunCliInlineAsync_SerializesCancelAfterRunStart_AndSettlesEvenWithoutRunExit()
    {
        var observedOrder = new ConcurrentQueue<string>();
        var startReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "run.start")
                {
                    observedOrder.Enqueue(req.Type);
                    startReceived.TrySetResult(true);
                    string runId = req.Data.GetProperty("runId").GetString()!;
                    long startReqId = req.Id;
                    _ = Task.Run(async () =>
                    {
                        await releaseStartReply.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        await conn.SendOkAsync(startReqId, new { runId }, ct);
                    }, ct);
                }
                else if (req.Type == "run.cancel")
                {
                    observedOrder.Enqueue(req.Type);
                    await conn.SendOkAsync(req.Id, new { cancelled = true }, ct);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);
        var cancellingEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.InlineRunStateChanged += (id, st) =>
        {
            if (id == "run-cancel-1" && st == InlineRunState.Cancelling)
            {
                cancellingEntered.TrySetResult(true);
            }
        };

        using var runCts = new CancellationTokenSource();
        var runTask = launcher.RunCliInlineAsync(
            "run-cancel-1",
            MakeCliTool(),
            "-x",
            (_, _) => { },
            runCts.Token);

        await startReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        runCts.Cancel();
        await cancellingEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(InlineRunState.Cancelling, launcher.GetRunState("run-cancel-1"));
        Assert.Equal(new[] { "run.start" }, observedOrder.ToArray());

        releaseStartReply.TrySetResult(true);
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new[] { "run.start", "run.cancel" }, observedOrder.ToArray());
        Assert.False(result.Cancelled);
        Assert.Equal("cancel_unconfirmed", result.ErrorCode);
        Assert.Equal(InlineRunState.CancelUnconfirmed, result.FinalState);
        Assert.Null(launcher.GetRunState("run-cancel-1"));
    }

    [Fact]
    public async Task RunCliInlineAsync_PreCancelledToken_NeverSendsRunStart_AndConfirmedCancelSetsCancelled()
    {
        int runStartCount = 0;
        var runningTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "run.start")
                {
                    Interlocked.Increment(ref runStartCount);
                    string runId = req.Data.GetProperty("runId").GetString()!;
                    await conn.SendOkAsync(req.Id, new { runId }, ct);
                }
                else if (req.Type == "run.cancel")
                {
                    string runId = req.Data.GetProperty("runId").GetString()!;
                    await conn.SendOkAsync(req.Id, new { cancelled = true }, ct);
                    await conn.SendEventAsync("run.exit", new RunnerRunExitEvent
                    {
                        RunId = runId,
                        ExitCode = -1,
                        TimedOut = false,
                        Cancelled = true,
                        DurationMs = 55
                    }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var preResult = await launcher.RunCliInlineAsync("pre-cancel-1", MakeCliTool(), "", (_, _) => { }, preCancelled.Token);
        Assert.True(preResult.Cancelled);
        Assert.Null(preResult.ErrorCode);
        Assert.Equal(InlineRunState.Cancelled, preResult.FinalState);
        Assert.Equal(0, Volatile.Read(ref runStartCount));

        launcher.InlineRunStateChanged += (id, st) =>
        {
            if (id == "confirmed-cancel-1" && st == InlineRunState.Running)
            {
                runningTcs.TrySetResult(true);
            }
        };

        using var liveCts = new CancellationTokenSource();
        var liveTask = launcher.RunCliInlineAsync("confirmed-cancel-1", MakeCliTool(), "", (_, _) => { }, liveCts.Token);
        await runningTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        liveCts.Cancel();

        var liveResult = await liveTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(liveResult.Cancelled);
        Assert.Null(liveResult.ErrorCode);
        Assert.Equal(InlineRunState.Cancelled, liveResult.FinalState);
        Assert.Equal(1, Volatile.Read(ref runStartCount));
    }

    [Fact]
    public async Task RunCliInlineAsync_FailsActiveRunImmediatelyOnDisconnect()
    {
        var dropPipe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            if (conn.ConnectionIndex > 1)
            {
                await Task.Delay(500, ct);
                return;
            }

            var start = await conn.ReadRequestAsync(ct);
            if (start is null) return;
            string runId = start.Data.GetProperty("runId").GetString()!;
            await conn.SendOkAsync(start.Id, new { runId }, ct);

            await dropPipe.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            conn.Disconnect();
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);

        var runningTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.InlineRunStateChanged += (id, st) =>
        {
            if (id == "run-drop-1" && st == InlineRunState.Running)
            {
                runningTcs.TrySetResult(true);
            }
        };

        var runTask = launcher.RunCliInlineAsync("run-drop-1", MakeCliTool(), "", (_, _) => { }, CancellationToken.None);
        await runningTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var dupResult = await launcher.RunCliInlineAsync("run-drop-1", MakeCliTool(), "", (_, _) => { }, CancellationToken.None);
        Assert.Equal("busy", dupResult.ErrorCode);
        Assert.Equal(InlineRunState.Failed, dupResult.FinalState);

        dropPipe.TrySetResult(true);
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("disconnected", result.ErrorCode);
        Assert.False(result.Cancelled);
        Assert.Equal(InlineRunState.OutcomeUnknown, result.FinalState);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AcquireLog_TrimsFrom64KiBTo48KiB_WithoutSplittingUtf16SurrogatePairs(int leadingAsciiChars)
    {
        MockPipeConnection? activeConn = null;
        var connReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
            activeConn = conn;
            connReady.TrySetResult(true);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var launcher = new ToolLauncherService(client);

        var startRes = await launcher.StartAcquireAsync("store", upgrade: false);
        Assert.True(startRes.Success);
        Assert.True(launcher.IsAcquireActive);
        var busyRes = await launcher.StartAcquireAsync("store", upgrade: false);
        Assert.False(busyRes.Success);
        Assert.Equal("busy", busyRes.ErrorCode);

        var sb = new StringBuilder(70_000);
        if (leadingAsciiChars > 0) sb.Append(new string('A', leadingAsciiChars));
        for (int i = 0; i < 34_000; i++)
        {
            sb.Append("🚀");
        }
        string fullPayload = sb.ToString();

        for (int offset = 0; offset < fullPayload.Length; offset += 8192)
        {
            int len = Math.Min(8192, fullPayload.Length - offset);
            await activeConn!.SendEventAsync("acquire.output", new RunnerAcquireOutputEvent
            {
                Stream = "stdout",
                Text = fullPayload.Substring(offset, len)
            });
        }
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        string trimmed = launcher.AcquireLogText;
        Assert.True(trimmed.Length <= 48 * 1024, $"Expected trimmed length <= 49152, got {trimmed.Length}");
        Assert.True(trimmed.Length >= 48 * 1024 - 2, $"Expected trimmed length near 48 KiB, got {trimmed.Length}");
        Assert.False(char.IsLowSurrogate(trimmed[0]), "Trimmed log must never begin with an orphaned low surrogate.");

        for (int i = 0; i < trimmed.Length; i++)
        {
            if (char.IsHighSurrogate(trimmed[i]))
            {
                Assert.True(i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]),
                    $"Unpaired high surrogate at index {i}.");
                i++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(trimmed[i]), $"Unpaired low surrogate at index {i}.");
            }
        }

        var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.AcquireExit += _ => exitTcs.TrySetResult(true);
        await activeConn!.SendEventAsync("acquire.exit", new RunnerAcquireExitEvent
        {
            ExitCode = 0,
            Installed = true,
            Message = "Suite ready."
        });
        await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(launcher.IsAcquireActive);
        Assert.Contains("Suite ready.", launcher.AcquireLogText);
    }

    [Fact]
    public async Task SettingsService_SerializesConcurrentMutationsAndDeduplicatesAppliedSeqBroadcasts()
    {
        int currentInFlight = 0;
        int maxInFlight = 0;
        var themesObserved = new ConcurrentQueue<string>();

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            var current = new HubSettings();
            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "settings.patch")
                {
                    int inFlight = Interlocked.Increment(ref currentInFlight);
                    int prevMax;
                    do
                    {
                        prevMax = Volatile.Read(ref maxInFlight);
                    } while (inFlight > prevMax && Interlocked.CompareExchange(ref maxInFlight, inFlight, prevMax) != prevMax);

                    try
                    {
                        await Task.Delay(70, ct);
                        string? theme = req.Data.TryGetProperty("theme", out var tEl) ? tEl.GetString() : null;
                        if (theme is not null)
                        {
                            current.Theme = theme;
                            themesObserved.Enqueue(theme);
                        }

                        var snapshot = new HubSettings
                        {
                            Theme = current.Theme,
                            Backdrop = current.Backdrop,
                            PinnedToolIds = new List<string>(current.PinnedToolIds)
                        };

                        if (theme != "Default")
                        {
                            await conn.SendEventAsync("settings.changed", snapshot, ct);
                        }
                        await conn.SendOkAsync(req.Id, snapshot, ct);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref currentInFlight);
                    }
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        var settings = new SettingsService(client, helloReply.Settings);

        int changeEvents = 0;
        settings.SettingsChanged += (_, _) => Interlocked.Increment(ref changeEvents);

        var t1 = settings.PatchAsync(new RunnerSettingsPatch { Theme = "Dark" });
        var t2 = settings.PatchAsync(new RunnerSettingsPatch { Theme = "Light" });
        var t3 = settings.PatchAsync(new RunnerSettingsPatch { Theme = "Default" });

        bool[] results = await Task.WhenAll(t1, t2, t3);
        Assert.All(results, Assert.True);

        Assert.Equal(1, Volatile.Read(ref maxInFlight));
        Assert.Equal(3, themesObserved.Count);

        Assert.Equal(3, Volatile.Read(ref changeEvents));
        Assert.Equal("Default", settings.Current.Theme);
    }

    [Fact]
    public async Task SettingsService_SetPinnedAsync_DeduplicatesBroadcastAndChecksCaseInsensitively()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "pin.set")
                {
                    string toolId = req.Data.GetProperty("toolId").GetString()!;
                    bool pinned = req.Data.GetProperty("pinned").GetBoolean();
                    var updated = new HubSettings
                    {
                        PinnedToolIds = pinned ? new List<string> { "procexp", toolId } : new List<string> { "procexp" }
                    };
                    await conn.SendEventAsync("settings.changed", updated, ct);
                    await conn.SendOkAsync(req.Id, updated, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        var settings = new SettingsService(client, helloReply.Settings);

        int changeEvents = 0;
        settings.SettingsChanged += (_, _) => Interlocked.Increment(ref changeEvents);

        Assert.True(await settings.SetPinnedAsync("Handle", pinned: true));
        Assert.Equal(1, Volatile.Read(ref changeEvents));
        Assert.True(settings.IsPinned("handle"));
        Assert.True(settings.IsPinned("HANDLE"));

        Assert.True(await settings.SetPinnedAsync("Handle", pinned: false));
        Assert.Equal(2, Volatile.Read(ref changeEvents));
        Assert.False(settings.IsPinned("handle"));
    }

    [Fact]
    public async Task RunCliInlineAsync_StartFailureCleansUpRunId_AndTimeoutReportsTimedOutState()
    {
        int startAttempt = 0;
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "run.start")
                {
                    int attempt = Interlocked.Increment(ref startAttempt);
                    string runId = req.Data.GetProperty("runId").GetString()!;
                    if (attempt == 1)
                    {
                        await conn.SendErrorAsync(req.Id, "eula_required", "Accept EULA first", ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new { runId }, ct);
                        await conn.SendEventAsync("run.exit", new RunnerRunExitEvent
                        {
                            RunId = runId,
                            ExitCode = -1,
                            TimedOut = true,
                            Cancelled = false,
                            DurationMs = 60_000
                        }, ct);
                    }
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);

        var first = await launcher.RunCliInlineAsync("reusable-id", MakeCliTool(), "", (_, _) => { }, CancellationToken.None);
        Assert.Equal("eula_required", first.ErrorCode);
        Assert.Equal(InlineRunState.Failed, first.FinalState);
        Assert.Null(launcher.GetRunState("reusable-id"));

        var second = await launcher.RunCliInlineAsync("reusable-id", MakeCliTool(), "", (_, _) => { }, CancellationToken.None);
        Assert.True(second.TimedOut);
        Assert.Equal(InlineRunState.TimedOut, second.FinalState);
        Assert.Null(launcher.GetRunState("reusable-id"));
    }

    [Fact]
    public async Task DiscoveryService_RescanDeduplicatesBroadcastAndMutatesToolInfoInPlace()
    {
        var initialSnap = new RunnerDiscoverySnapshot
        {
            InstallInfo = new RunnerInstallInfo { IsFound = true, Version = "2026.12.0.0", TotalToolsCount = 1, CliToolsCount = 1 },
            Tools = new List<RunnerToolDto>
            {
                new() { Id = "pslist", DisplayName = "PsList", ExecutableName = "pslist.exe", Category = "process", IsInstalled = true }
            }
        };
        var updatedSnap = new RunnerDiscoverySnapshot
        {
            InstallInfo = new RunnerInstallInfo { IsFound = true, Version = "2026.12.1.0", TotalToolsCount = 1, CliToolsCount = 1 },
            Tools = new List<RunnerToolDto>
            {
                new() { Id = "pslist", DisplayName = "PsList v2", ExecutableName = "pslist.exe", Category = "process", IsInstalled = true, FileVersion = "1.41" }
            }
        };

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(catalog: initialSnap), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "tools.rescan")
                {
                    await conn.SendEventAsync("catalog.changed", updatedSnap, ct);
                    await conn.SendOkAsync(req.Id, updatedSnap, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        var settings = new SettingsService(client, helloReply.Settings);
        var discovery = new SysinternalsDiscoveryService(client, settings, helloReply.Catalog);

        var originalTool = discovery.FindTool("pslist");
        Assert.NotNull(originalTool);
        var launchedAt = DateTimeOffset.UtcNow;
        originalTool!.LastLaunchedAt = launchedAt;

        int changedCount = 0;
        discovery.Changed += (_, _) => Interlocked.Increment(ref changedCount);

        Assert.True(await discovery.RescanAsync());

        Assert.Equal(1, Volatile.Read(ref changedCount));
        var updatedTool = discovery.FindTool("pslist");
        Assert.Same(originalTool, updatedTool);
        Assert.Equal("PsList v2", updatedTool!.DisplayName);
        Assert.Equal("1.41", updatedTool.FileVersion);
        Assert.Equal(launchedAt, updatedTool.LastLaunchedAt);
        Assert.Equal("v2026.12.1.0", discovery.InstallInfo.FormattedVersion);
    }

    [Fact]
    public async Task DiscoveryService_SettingsServiceIsSinglePinAuthority()
    {
        var initialSnap = new RunnerDiscoverySnapshot
        {
            InstallInfo = new RunnerInstallInfo { IsFound = true, Version = "2026.12.0.0", TotalToolsCount = 2 },
            Tools = new List<RunnerToolDto>
            {
                new() { Id = "unpinned_tool", DisplayName = "Unpinned", ExecutableName = "u.exe", Category = "misc", IsInstalled = true, IsPinned = true },
                new() { Id = "pinned_tool", DisplayName = "Pinned", ExecutableName = "p.exe", Category = "misc", IsInstalled = true, IsPinned = false }
            }
        };

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(
                settings: new HubSettings { PinnedToolIds = new List<string> { "pinned_tool" } },
                catalog: initialSnap), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        var settings = new SettingsService(client, helloReply.Settings);
        var discovery = new SysinternalsDiscoveryService(client, settings, helloReply.Catalog);

        Assert.False(discovery.FindTool("unpinned_tool")!.IsPinned);
        Assert.True(discovery.FindTool("pinned_tool")!.IsPinned);
    }

    [Fact]
    public async Task RunCliInlineAsync_RunStartTimeout_SettlesOutcomeUnknownAndSendsBestEffortRunCancel()
    {
        var cancelReceivedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "run.start")
                {
                    await conn.SendErrorAsync(req.Id, "timeout", "Request 'run.start' timed out after 10s.", ct);
                }
                else if (req.Type == "run.cancel")
                {
                    string cancelledId = req.Data.GetProperty("runId").GetString()!;
                    await conn.SendOkAsync(req.Id, new { cancelled = true }, ct);
                    cancelReceivedTcs.TrySetResult(cancelledId);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);

        var states = new List<InlineRunState>();
        launcher.InlineRunStateChanged += (_, st) => states.Add(st);

        var result = await launcher.RunCliInlineAsync("run-timeout-i5", MakeCliTool(), "-v", (_, _) => { }, CancellationToken.None);

        Assert.Equal("timeout", result.ErrorCode);
        Assert.False(result.Cancelled);
        Assert.Equal(InlineRunState.OutcomeUnknown, result.FinalState);
        Assert.Equal(new[] { InlineRunState.OutcomeUnknown }, states);
        Assert.Null(launcher.GetRunState("run-timeout-i5"));

        string cancelledRunId = await cancelReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("run-timeout-i5", cancelledRunId);
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);
    }

    [Fact]
    public async Task RunCliInlineAsync_RunStartTimeoutWithFailedBestEffortCancel_SettlesOutcomeUnknownWithoutHang()
    {
        int runStartCount = 0;
        var cancelFailedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "run.start")
                {
                    Interlocked.Increment(ref runStartCount);
                    await conn.SendErrorAsync(req.Id, "timeout", "Request 'run.start' timed out after 10s.", ct);
                }
                else if (req.Type == "run.cancel")
                {
                    string cancelledId = req.Data.GetProperty("runId").GetString()!;
                    await conn.SendErrorAsync(req.Id, "not_found", "Run was not registered on Runner.", ct);
                    cancelFailedTcs.TrySetResult(cancelledId);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();
        var launcher = new ToolLauncherService(client);

        var result = await launcher.RunCliInlineAsync("run-timeout-cancel-err", MakeCliTool(), "-v", (_, _) => { }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("timeout", result.ErrorCode);
        Assert.False(result.Cancelled);
        Assert.Equal(InlineRunState.OutcomeUnknown, result.FinalState);
        Assert.Null(launcher.GetRunState("run-timeout-cancel-err"));

        string attemptedCancelId = await cancelFailedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("run-timeout-cancel-err", attemptedCancelId);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(1, Volatile.Read(ref runStartCount));
        Assert.Null(launcher.GetRunState("run-timeout-cancel-err"));
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);
    }
}
