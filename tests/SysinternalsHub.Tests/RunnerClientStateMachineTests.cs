using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class RunnerClientStateMachineTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientAttempt1HelloFailure_RetriesCleanlyWithZeroRogueReconnectsAndZeroSpuriousRehydrate(
        bool dropImmediatelyOnAttempt1)
    {
        var serverReceivedHelloCount = 0;
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var req = await conn.ReadRequestAsync(ct);
            if (req is null) return;
            Assert.Equal("hello", req.Type);
            Interlocked.Increment(ref serverReceivedHelloCount);

            if (conn.ConnectionIndex == 1)
            {
                if (dropImmediatelyOnAttempt1)
                {
                    conn.Disconnect();
                    return;
                }
                await conn.SendErrorAsync(req.Id, "transient_busy", "Runner warming up", ct);
                return;
            }

            await conn.SendOkAsync(req.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
            while (await conn.ReadRequestAsync(ct) is { } next)
            {
                await conn.SendOkAsync(next.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        int rehydratedCount = 0;
        int disconnectedCount = 0;
        int permanentLossCount = 0;
        client.SnapshotRehydrated += _ => Interlocked.Increment(ref rehydratedCount);
        client.Disconnected += () => Interlocked.Increment(ref disconnectedCount);
        client.ConnectionLostPermanently += () => Interlocked.Increment(ref permanentLossCount);

        Assert.Equal(RunnerConnectionState.Disconnected, client.ConnectionState);

        var hello = await client.ConnectAndHelloAsync();
        Assert.Equal(RunnerProtocol.ProtocolVersion, hello.ProtocolVersion);
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);

        await Task.Delay(450);

        Assert.Equal(2, server.ConnectionCount);
        Assert.Equal(2, Volatile.Read(ref serverReceivedHelloCount));
        Assert.Equal(0, Volatile.Read(ref rehydratedCount));
        Assert.Equal(0, Volatile.Read(ref disconnectedCount));
        Assert.Equal(0, Volatile.Read(ref permanentLossCount));
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);

        var pipeField = typeof(RunnerClient).GetField("_pipe", BindingFlags.NonPublic | BindingFlags.Instance);
        var activePipe = Assert.IsType<NamedPipeClientStream>(pipeField?.GetValue(client));
        var impField = typeof(NamedPipeClientStream).GetField("_impersonationLevel", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.Equal(TokenImpersonationLevel.Identification, impField?.GetValue(activePipe));
    }

    [Theory]
    [InlineData("protocol_mismatch", false)]
    [InlineData("unauthorized_role", false)]
    [InlineData("wrong_reply_version", true)]
    public async Task FatalHandshakeRejection_TransitionsImmediatelyToTerminatedWithZeroReconnectAttempts(
        string mode,
        bool replyOkWithBadVersion)
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var req = await conn.ReadRequestAsync(ct);
            if (req is null) return;
            Assert.Equal("hello", req.Type);

            if (replyOkWithBadVersion)
            {
                await conn.SendOkAsync(req.Id, MockRunnerPipeServer.DefaultHelloPayload(protocolVersion: 99), ct);
            }
            else
            {
                await conn.SendErrorAsync(req.Id, mode, $"Rejected ({mode})", ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        int permanentLossCount = 0;
        int rehydratedCount = 0;
        client.ConnectionLostPermanently += () => Interlocked.Increment(ref permanentLossCount);
        client.SnapshotRehydrated += _ => Interlocked.Increment(ref rehydratedCount);

        await Assert.ThrowsAsync<FatalHandshakeException>(() => client.ConnectAndHelloAsync());

        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);

        await Task.Delay(450);

        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);
        Assert.Equal(0, Volatile.Read(ref permanentLossCount));
        Assert.Equal(0, Volatile.Read(ref rehydratedCount));
    }

    [Fact]
    public async Task ServerPidMismatch_ThrowsUnauthorizedAndTerminatesWithZeroRetries()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            await conn.ReadRequestAsync(ct);
        });

        uint wrongPid = server.ServerPid == uint.MaxValue ? 1u : server.ServerPid + 1u;
        using var client = new RunnerClient(server.PipeName, wrongPid);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.ConnectAndHelloAsync());
        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);

        await Task.Delay(350);
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task MalformedFrames_ResetOnValidFrame_ThenAbortAtCap5AndDrainPendingTcs()
    {
        var serverReadyForStorm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stormReqArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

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

            var ping = await conn.ReadRequestAsync(ct);
            if (ping is null) return;
            await conn.SendRawLineAsync("{not-valid-json", ct);
            await conn.SendRawLineAsync("[1,2,3]", ct);
            await conn.SendRawLineAsync("""{"re":"bad-string","ok":true}""", ct);
            await conn.SendRawLineAsync("""{"neitherReNorType":true}""", ct);
            await conn.SendEventAsync("ui.activate", new { target = "home" }, ct);
            await conn.SendOkAsync(ping.Id, new { ok = true }, ct);

            await serverReadyForStorm.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var hungReq = await conn.ReadRequestAsync(ct);
            if (hungReq is null) return;
            stormReqArrived.TrySetResult(true);

            await conn.SendRawLineAsync("{truncated", ct);
            await conn.SendRawLineAsync("42", ct);
            await conn.SendRawLineAsync("""{"re":null,"ok":true}""", ct);
            await conn.SendRawLineAsync("""{"re":1.5,"ok":true}""", ct);
            await conn.SendRawLineAsync("{}", ct);
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        int activateCount = 0;
        client.UiActivate += _ => Interlocked.Increment(ref activateCount);

        await client.ConnectAndHelloAsync();

        var pingReply = await client.SendRequestAsync("ping", new { }, timeout: TimeSpan.FromSeconds(5));
        Assert.True(pingReply.Ok);
        Assert.Equal(1, Volatile.Read(ref activateCount));
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);

        serverReadyForStorm.TrySetResult(true);

        var failedReply = await client.SendRequestAsync("slow.op", new { }, timeout: TimeSpan.FromSeconds(5));
        await stormReqArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(failedReply.Ok);
        Assert.Equal("disconnected", failedReply.Error?.Code);
        Assert.Equal(0, GetPendingCount(client));
    }

    [Fact]
    public async Task InboundFrameOver4MiB_AbortsCleanlyAndFailsPendingTcs()
    {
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

            var req = await conn.ReadRequestAsync(ct);
            if (req is null) return;

            byte[] chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)'x');
            int totalToWrite = RunnerProtocol.MaxRunnerToClientFrameBytes + 1024;
            int written = 0;
            while (written < totalToWrite && conn.IsConnected)
            {
                await conn.SendRawBytesAsync(chunk, ct);
                written += chunk.Length;
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();

        var reply = await client.SendRequestAsync("huge.op", new { }, timeout: TimeSpan.FromSeconds(5));
        Assert.False(reply.Ok);
        Assert.Equal("disconnected", reply.Error?.Code);
        Assert.Equal(0, GetPendingCount(client));
    }

    [Fact]
    public async Task RequestTimeout_CleansUpPendingTcsAndIsolatesPipeWithoutTeardown()
    {
        int disconnectedCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "hang.op")
                {
                    continue;
                }
                await conn.SendOkAsync(req.Id, new { echoed = req.Type }, ct);
            }
        });

        var defaultTimeoutField = typeof(RunnerClient).GetField("DefaultRequestTimeout", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.Equal(TimeSpan.FromSeconds(10), defaultTimeoutField?.GetValue(null));

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        client.Disconnected += () => Interlocked.Increment(ref disconnectedCount);

        await client.ConnectAndHelloAsync();
        long epochBefore = client.ConnectionEpoch;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var reply = await client.SendRequestAsync("hang.op", new { }, timeout: TimeSpan.FromMilliseconds(200));
        sw.Stop();

        Assert.False(reply.Ok);
        Assert.Equal("timeout", reply.Error?.Code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected fast timeout, elapsed={sw.Elapsed}");
        Assert.Equal(0, GetPendingCount(client));
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);
        Assert.Equal(0, Volatile.Read(ref disconnectedCount));
        Assert.Equal(epochBefore, client.ConnectionEpoch);

        var pingReply = await client.SendRequestAsync("ping", new { }, timeout: TimeSpan.FromSeconds(3));
        Assert.True(pingReply.Ok);
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task OutboundFrameOver64KiB_RejectedLocallyWithFrameTooLargeWithoutDroppingPipe()
    {
        int serverReceivedCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                Interlocked.Increment(ref serverReceivedCount);
                await conn.SendOkAsync(req.Id, new { ok = true }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        await client.ConnectAndHelloAsync();

        string hugeArgs = new string('A', RunnerProtocol.MaxClientToRunnerFrameBytes + 1024);
        var reply = await client.SendRequestAsync("run.start", new { runId = "big", toolId = "pslist", arguments = hugeArgs });

        Assert.False(reply.Ok);
        Assert.Equal("frame_too_large", reply.Error?.Code);
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);
        Assert.Equal(0, Volatile.Read(ref serverReceivedCount));
        Assert.Equal(0, GetPendingCount(client));

        var ping = await client.SendRequestAsync("ping", new { });
        Assert.True(ping.Ok);
        Assert.Equal(1, Volatile.Read(ref serverReceivedCount));
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task Model5_WireOrderedHelloAndImmediateEvents_NeverOverwriteNewerSettingsOrAcquireState()
    {
        var dropConn1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectDone = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveryOrder = new ConcurrentQueue<string>();

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;

            if (conn.ConnectionIndex == 1)
            {
                await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(
                    settings: new HubSettings { Theme = "Dark" },
                    acquireActive: true), ct);
                await dropConn1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                conn.Disconnect();
                return;
            }

            string helloLine = JsonSerializer.Serialize(new
            {
                re = hello.Id,
                ok = true,
                data = MockRunnerPipeServer.DefaultHelloPayload(
                    settings: new HubSettings { Theme = "Dark" },
                    acquireActive: true)
            }, RunnerProtocol.JsonOptions);
            string acquireExitLine = JsonSerializer.Serialize(new
            {
                type = "acquire.exit",
                data = new RunnerAcquireExitEvent { ExitCode = 0, Installed = true, Message = "Done" }
            }, RunnerProtocol.JsonOptions);
            string settingsChangedLine = JsonSerializer.Serialize(new
            {
                type = "settings.changed",
                data = new HubSettings { Theme = "Light" }
            }, RunnerProtocol.JsonOptions);

            byte[] batch = Encoding.UTF8.GetBytes($"{helloLine}\n{acquireExitLine}\n{settingsChangedLine}\n");
            await conn.SendRawBytesAsync(batch, ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var initialHello = await client.ConnectAndHelloAsync();
        var settings = new SettingsService(client, initialHello.Settings);
        var launcher = new ToolLauncherService(client, initialAcquireActive: initialHello.AcquireActive == true);

        client.SnapshotRehydrated += _ => deliveryOrder.Enqueue("rehydrated");
        client.AcquireExit += _ => deliveryOrder.Enqueue("acquire.exit");
        client.SettingsChanged += _ => deliveryOrder.Enqueue("settings.changed");
        client.ReconnectCompleted += epoch => reconnectDone.TrySetResult(epoch);

        Assert.True(launcher.IsAcquireActive);
        Assert.Equal("Dark", settings.Current.Theme);

        dropConn1.TrySetResult(true);
        long newEpoch = await reconnectDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(newEpoch > 1);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(new[] { "rehydrated", "acquire.exit", "settings.changed" }, deliveryOrder.ToArray());
        Assert.False(launcher.IsAcquireActive);
        Assert.Equal("Light", settings.Current.Theme);
    }

    [Fact]
    public async Task PrivateHandshakePipeAndReadableTerminalState_RejectPreConnectedSendsAndExposeReason()
    {
        var helloArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHello = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            helloArrived.TrySetResult(true);
            await releaseHello.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        Assert.False(client.IsTerminated);
        Assert.Null(client.TerminalReason);

        var connectTask = client.ConnectAndHelloAsync();
        await helloArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RunnerConnectionState.InitialConnecting, client.ConnectionState);

        var preSend = await client.SendRequestAsync("ping", new { });
        Assert.False(preSend.Ok);
        Assert.Equal("disconnected", preSend.Error?.Code);

        releaseHello.TrySetResult(true);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);
        Assert.False(client.IsTerminated);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        client.Close();
        Assert.True(client.IsTerminated);
        Assert.Equal("closed", client.TerminalReason);
        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);
    }

    [Fact]
    public async Task EpochTaggedDisconnected_AdvancesMonotonicallyAcrossReconnect()
    {
        var dropConn1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectedEpochTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rehydratedEpochTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectedEpochTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            if (conn.ConnectionIndex == 1)
            {
                await dropConn1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                conn.Disconnect();
                return;
            }

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        client.DisconnectedWithEpoch += ep => disconnectedEpochTcs.TrySetResult(ep);
        client.SnapshotRehydratedWithEpoch += (_, ep) => rehydratedEpochTcs.TrySetResult(ep);
        client.ReconnectCompleted += ep => reconnectedEpochTcs.TrySetResult(ep);

        await client.ConnectAndHelloAsync();
        long epoch1 = client.ConnectionEpoch;
        Assert.True(epoch1 >= 1);

        dropConn1.TrySetResult(true);
        long discEpoch = await disconnectedEpochTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));
        long rehydEpoch = await rehydratedEpochTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));
        long reconnEpoch = await reconnectedEpochTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(epoch1, discEpoch);
        Assert.True(rehydEpoch > epoch1);
        Assert.Equal(rehydEpoch, reconnEpoch);
        Assert.Equal(reconnEpoch, client.ConnectionEpoch);

        var reconnectNeededField = typeof(RunnerClient).GetField("_reconnectNeeded", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.Equal(false, reconnectNeededField?.GetValue(client));
    }

    [Fact]
    public async Task FirstConnect_SingleFlushHelloAndImmediateEvents_PreservesWireOrderAcross20Trials()
    {
        for (int trial = 0; trial < 20; trial++)
        {
            var deliveryOrder = new ConcurrentQueue<string>();
            var snapCatalog = new RunnerDiscoverySnapshot
            {
                InstallInfo = new RunnerInstallInfo { IsFound = true, Version = "2026.12.0.0", TotalToolsCount = 1 },
                Tools = new List<RunnerToolDto>
                {
                    new() { Id = "pslist", DisplayName = "PsList", ExecutableName = "pslist.exe", Category = "process", IsInstalled = true }
                }
            };

            await using var server = new MockRunnerPipeServer(async (conn, ct) =>
            {
                var hello = await conn.ReadRequestAsync(ct);
                if (hello is null) return;

                string helloLine = JsonSerializer.Serialize(new
                {
                    re = hello.Id,
                    ok = true,
                    data = MockRunnerPipeServer.DefaultHelloPayload(
                        settings: new HubSettings { Theme = "Dark" },
                        catalog: snapCatalog,
                        hardware: new RunnerHardwareInfo { PhysicalMemoryGb = 64.0, LogicalCores = 16, ProcessorModel = "Ryzen" },
                        acquireActive: true)
                }, RunnerProtocol.JsonOptions);
                string acqExitLine = JsonSerializer.Serialize(new
                {
                    type = "acquire.exit",
                    data = new RunnerAcquireExitEvent { ExitCode = 0, Installed = true, Message = "Installed" }
                }, RunnerProtocol.JsonOptions);
                string settingsLine = JsonSerializer.Serialize(new
                {
                    type = "settings.changed",
                    data = new HubSettings { Theme = "Light" }
                }, RunnerProtocol.JsonOptions);

                byte[] singleWrite = Encoding.UTF8.GetBytes($"{helloLine}\n{acqExitLine}\n{settingsLine}\n");
                await conn.SendRawBytesAsync(singleWrite, ct);

                while (await conn.ReadRequestAsync(ct) is { } req)
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            });

            using var client = new RunnerClient(server.PipeName, server.ServerPid);
            var settings = new SettingsService(client, initialSettings: null);
            var discovery = new SysinternalsDiscoveryService(client, settings, initialCatalog: null);
            var launcher = new ToolLauncherService(client, initialAcquireActive: false);
            using var store = new SysinternalsMonitorStore(client, initialHardware: null);

            client.InitialHelloReceived += (_, _) => deliveryOrder.Enqueue("initial.hello");
            client.AcquireExit += _ => deliveryOrder.Enqueue("acquire.exit");
            client.SettingsChanged += _ => deliveryOrder.Enqueue("settings.changed");

            await client.ConnectAndHelloAsync();
            await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

            Assert.Equal(new[] { "initial.hello", "acquire.exit", "settings.changed" }, deliveryOrder.ToArray());
            Assert.False(launcher.IsAcquireActive);
            Assert.Equal("Light", settings.Current.Theme);
            Assert.Single(discovery.Tools);
            Assert.Equal(64.0, store.PhysicalMemoryGb);
        }
    }

    [Fact]
    public async Task DeadRunnerOnDisconnect_ClearsReconnectFlagAndTerminatesAtomically()
    {
        uint deadPid;
        using (var probe = Process.Start(new ProcessStartInfo
        {
            FileName = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /c exit 0",
            UseShellExecute = false,
            CreateNoWindow = true
        })!)
        {
            Assert.True(probe.WaitForExit(5000));
            deadPid = (uint)probe.Id;
        }

        var dropConn1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var permanentLossTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int permanentLossCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(runnerPid: deadPid), ct);
            await dropConn1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            conn.Disconnect();
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        client.ConnectionLostPermanently += () =>
        {
            Interlocked.Increment(ref permanentLossCount);
            permanentLossTcs.TrySetResult(true);
        };

        await client.ConnectAndHelloAsync();
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);

        var reconnectNeededField = typeof(RunnerClient).GetField("_reconnectNeeded", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.Equal(false, reconnectNeededField?.GetValue(client));

        dropConn1.TrySetResult(true);
        await permanentLossTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);
        Assert.True(client.IsTerminated);
        Assert.Equal("runner_exited", client.TerminalReason);
        Assert.Equal(1, Volatile.Read(ref permanentLossCount));
        Assert.Equal(1, server.ConnectionCount);
    }

    [Fact]
    public async Task FailedSetMonitorRollback_NeverReplaysRejectedPauseOrSectionStateOnReconnect()
    {
        var conn1InitialSub = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropConn1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replayedSubs = new ConcurrentQueue<(string? Section, bool Paused)>();
        var conn2Replayed = new TaskCompletionSource<(string? Section, bool Paused)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rehydratedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            int conn1MonitorCalls = 0;
            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.set")
                {
                    string? section = req.Data.TryGetProperty("section", out var sEl) && sEl.ValueKind == JsonValueKind.String
                        ? sEl.GetString()
                        : null;
                    bool paused = req.Data.TryGetProperty("paused", out var pEl) && pEl.ValueKind == JsonValueKind.True;

                    if (conn.ConnectionIndex == 1)
                    {
                        conn1MonitorCalls++;
                        if (conn1MonitorCalls == 1)
                        {
                            await conn.SendOkAsync(req.Id, new { }, ct);
                            conn1InitialSub.TrySetResult(true);
                        }
                        else
                        {
                            await conn.SendErrorAsync(req.Id, "monitor_error", "Simulated monitor rejection", ct);
                        }
                    }
                    else
                    {
                        replayedSubs.Enqueue((section, paused));
                        await conn.SendOkAsync(req.Id, new { }, ct);
                        conn2Replayed.TrySetResult((section, paused));
                    }
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }

                if (conn.ConnectionIndex == 1 && dropConn1.Task.IsCompleted)
                {
                    break;
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        client.SnapshotRehydrated += _ => rehydratedTcs.TrySetResult(true);

        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        store.Attach();
        await conn1InitialSub.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(MonitorSubscriptionState.Active, store.SubscriptionState);
        Assert.False(store.IsPaused);
        Assert.Equal(MonitorSection.Processes, store.ActiveSection);

        bool pauseOk = await store.SetPausedAsync(true);
        Assert.False(pauseOk);
        Assert.False(store.IsPaused);
        Assert.Equal(MonitorSubscriptionState.Active, store.SubscriptionState);

        bool switchOk = await store.SetActiveSectionAsync(MonitorSection.Connections);
        Assert.False(switchOk);
        Assert.Equal(MonitorSection.Processes, store.ActiveSection);

        dropConn1.TrySetResult(true);
        _ = client.SendRequestAsync("ping", new { }, timeout: TimeSpan.FromSeconds(2));

        var replayed = await conn2Replayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rehydratedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("processes", replayed.Section);
        Assert.False(replayed.Paused);
        Assert.DoesNotContain(replayedSubs, sub => sub.Paused || sub.Section == "connections");
    }

    [Fact]
    public async Task IntentionalCloseAndAppQuitting_TransitionToTerminatedWithoutPermanentLossOrReconnect()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            if (conn.ConnectionIndex == 2)
            {
                await conn.SendEventAsync("app.quitting", new { reason = "tray_exit" }, ct);
                await Task.Delay(50, ct);
                conn.Disconnect();
                return;
            }

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using (var clientA = new RunnerClient(server.PipeName, server.ServerPid))
        {
            int lossCount = 0;
            clientA.ConnectionLostPermanently += () => Interlocked.Increment(ref lossCount);
            await clientA.ConnectAndHelloAsync();

            clientA.Close();
            Assert.Equal(RunnerConnectionState.Terminated, clientA.ConnectionState);

            await Task.Delay(350);
            Assert.Equal(1, server.ConnectionCount);
            Assert.Equal(0, Volatile.Read(ref lossCount));
        }

        using (var clientB = new RunnerClient(server.PipeName, server.ServerPid))
        {
            int lossCount = 0;
            var quittingTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            clientB.ConnectionLostPermanently += () => Interlocked.Increment(ref lossCount);
            clientB.AppQuitting += ev => quittingTcs.TrySetResult(ev.Reason);

            await clientB.ConnectAndHelloAsync();
            string reason = await quittingTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("tray_exit", reason);
            Assert.Equal(RunnerConnectionState.Terminated, clientB.ConnectionState);

            await Task.Delay(350);
            Assert.Equal(2, server.ConnectionCount);
            Assert.Equal(0, Volatile.Read(ref lossCount));
        }
    }

    [Fact]
    public async Task FatalRejectionOnReconnect_TransitionsToTerminatedAndFiresConnectionLostPermanentlyOnce()
    {
        var dropConn1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var permanentLossTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int permanentLossCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;

            if (conn.ConnectionIndex == 1)
            {
                await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
                await dropConn1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                conn.Disconnect();
                return;
            }

            await conn.SendErrorAsync(hello.Id, "protocol_mismatch", "Incompatible protocol after upgrade", ct);
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        client.ConnectionLostPermanently += () =>
        {
            Interlocked.Increment(ref permanentLossCount);
            permanentLossTcs.TrySetResult(true);
        };

        await client.ConnectAndHelloAsync();
        Assert.Equal(RunnerConnectionState.Connected, client.ConnectionState);

        dropConn1.TrySetResult(true);
        await permanentLossTcs.Task.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);
        await Task.Delay(350);
        Assert.Equal(2, server.ConnectionCount);
        Assert.Equal(1, Volatile.Read(ref permanentLossCount));
    }

    [Fact]
    public async Task InitialHelloSubscriberException_PropagatesAndTerminatesWithoutReconnect()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        int permanentLossCount = 0;
        client.ConnectionLostPermanently += () => Interlocked.Increment(ref permanentLossCount);
        client.InitialHelloReceived += (_, _) => throw new InvalidOperationException("initial hello subscriber failure");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAndHelloAsync());
        Assert.Equal("initial hello subscriber failure", ex.Message);
        Assert.Equal(RunnerConnectionState.Terminated, client.ConnectionState);
        Assert.True(client.IsTerminated);
        Assert.Equal("initial_hello_failed", client.TerminalReason);

        await Task.Delay(400);
        Assert.Equal(1, server.ConnectionCount);
        Assert.Equal(0, Volatile.Read(ref permanentLossCount));
    }

    public static IEnumerable<object[]> InvalidRunnerPidArgSets()
    {
        yield return new object[] { Array.Empty<string>() };
        yield return new object[] { new[] { "--pipe", "SysHub.v1.test" } };
        yield return new object[] { new[] { "--pipe", "SysHub.v1.test", "--runner-pid", "0" } };
        yield return new object[] { new[] { "--pipe", "SysHub.v1.test", "--runner-pid", "-5" } };
        yield return new object[] { new[] { "--pipe", "SysHub.v1.test", "--runner-pid", "not-a-pid" } };
        yield return new object[] { new[] { "--pipe", "SysHub.v1.test", "--runner-pid", "999999999999" } };
    }

    [Theory]
    [MemberData(nameof(InvalidRunnerPidArgSets))]
    public void RunnerCommandLine_MissingZeroOrInvalidRunnerPid_FailsClosed(string[] args)
    {
        var parsed = RunnerCommandLine.Parse(args);
        Assert.Null(parsed.RunnerPid);
    }

    [Fact]
    public void RunnerCommandLine_ValidArgsAndConstructorGuards_ValidateInputsStrictly()
    {
        var parsed = RunnerCommandLine.Parse(new[]
        {
            "--pipe", @"\\.\pipe\SysHub.v1.test",
            "--runner-pid", "12345",
            "--open-target", "tool:procexp",
            "--headless-demo", "stills", @"C:\out"
        });

        Assert.Equal(@"\\.\pipe\SysHub.v1.test", parsed.PipeName);
        Assert.Equal(12345u, parsed.RunnerPid);
        Assert.Equal("tool:procexp", parsed.OpenTarget);
        Assert.True(parsed.IsHeadlessDemo);
        Assert.Equal("stills", parsed.HeadlessDemoMode);
        Assert.Equal(@"C:\out", parsed.HeadlessDemoOutPath);

        Assert.Throws<ArgumentOutOfRangeException>(() => new RunnerClient("valid-pipe", 0));
        Assert.Throws<ArgumentException>(() => new RunnerClient("", 1234));
        Assert.Throws<ArgumentException>(() => new RunnerClient("   ", 1234));
    }

    private static int GetPendingCount(RunnerClient client)
    {
        var field = typeof(RunnerClient).GetField("_pending", BindingFlags.NonPublic | BindingFlags.Instance);
        var dict = Assert.IsAssignableFrom<ICollection>(field?.GetValue(client));
        return dict.Count;
    }
}
