using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Services;
using Xunit;
using Limit = SysinternalsHub.Services.ProcessInspectRestriction;
using Offer = SysinternalsHub.Services.ProcessInspectorNoticeAction;
using Session = SysinternalsHub.Services.ProcessInspectorState;
using Severity = SysinternalsHub.Services.ProcessInspectorNoticeSeverity;
using Tab = SysinternalsHub.Services.ProcessInspectorTab;
using TabState = SysinternalsHub.Services.ProcessInspectorTabState;

namespace SysinternalsHub.Tests;

public sealed class ProcessInspectorTests
{
    private const int SafeTargetPid = 424242;
    private const int SafeTargetPid2 = 424243;
    private const int UiPid = 999999;
    private const string DemoFile = @"C:\Tools\demo.exe";
    private const string RenamedDemoFile = @"C:\Tools\demo.exe.old";
    private const string DemoFileElsewhere = @"C:\Other\demo.exe";
    private const string OtherFile = @"C:\Tools\other.exe";
    private const string DemoCreationTime = "134000000000000001";
    private const string OtherCreationTime = "134000000000000002";

    [Fact]
    public async Task InspectLifecycle_LoadsOverviewAndSignatureThenLazyDllsAndTruncatedHandles()
    {
        var facetsRequested = new ConcurrentQueue<string>();

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    ulong sid = req.Data.GetProperty("sessionId").GetUInt64();
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    uint gen = req.Data.GetProperty("gen").GetUInt32();
                    var facets = req.Data.GetProperty("facets").EnumerateArray().Select(e => e.GetString()!).ToArray();
                    facetsRequested.Enqueue(string.Join(",", facets));

                    if (facets.Contains("overview"))
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            IsProtected = false,
                            ImagePath = @"C:\Tools\demo.exe",
                            CreationTime = DemoCreationTime,
                            Overview = new RunnerInspectOverviewDto
                            {
                                ImagePath = @"C:\Tools\demo.exe",
                                CommandLine = @"C:\Tools\demo.exe --serve",
                                IsProtected = false
                            },
                            CliCommands = new RunnerInspectCliCommandsDto
                            {
                                Signature = "sigcheck -q -c demo.exe",
                                Dlls = $"Listdlls {pid} -nobanner",
                                Handles = $"handle -a -g -v -p {pid} -nobanner",
                                Kill = $"pskill -nobanner {pid}"
                            }
                        }, ct);
                    }
                    else if (facets.Contains("signature"))
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            Signature = new RunnerInspectSignatureDto
                            {
                                Status = "ready",
                                Verified = "Signed",
                                IsSigned = true,
                                Publisher = "Contoso Ltd."
                            }
                        }, ct);
                    }
                    else if (facets.Contains("dlls"))
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            Dlls = new RunnerInspectDllsDto
                            {
                                Status = "ready",
                                TotalCount = 2,
                                Rows = new List<RunnerInspectDllRowDto>
                                {
                                    new() { BaseAddress = "0x1000", SizeBytes = 4096, SizeHex = "0x1000", Path = @"C:\Windows\System32\ntdll.dll" },
                                    new() { BaseAddress = "0x2000", SizeBytes = 8192, SizeHex = "0x2000", Path = @"C:\Windows\System32\kernel32.dll" }
                                }
                            }
                        }, ct);
                    }
                    else if (facets.Contains("handles"))
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            Handles = new RunnerInspectHandlesDto
                            {
                                Status = "truncated_ready",
                                TotalCount = 4500,
                                ReturnedCount = 4000,
                                Truncated = true,
                                TypeCounts = new Dictionary<string, int> { ["File"] = 3000, ["Key"] = 1500 },
                                Rows = new List<RunnerInspectHandleRowDto>
                                {
                                    new() { Handle = "0x10", Type = "File", ShareFlags = "R", Access = "0x1", Name = @"\Device\HarddiskVolume1\a.log" }
                                }
                            }
                        }, ct);
                    }
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { cancelled = true }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        Assert.Equal(ProcessInspectorState.Closed, inspector.State);

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo.exe");
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.Equal(1UL, inspector.CurrentSessionId);
        Assert.Equal(@"C:\Tools\demo.exe", inspector.ImagePath);
        Assert.Equal(@"C:\Tools\demo.exe --serve", inspector.CommandLine);
        Assert.Equal(ProcessInspectorTabState.Ready, inspector.SignatureState);
        Assert.Equal(ProcessInspectorTabState.Idle, inspector.DllsState);
        Assert.Equal(ProcessInspectorTabState.Idle, inspector.HandlesState);
        Assert.True(inspector.CanKill);

        await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
        await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
        Assert.Equal(ProcessInspectorTabState.Ready, inspector.DllsState);
        Assert.Equal(2, inspector.DllsTotalCount);
        Assert.Equal(2, inspector.Dlls.Count);

        await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles);
        Assert.Equal(ProcessInspectorTabState.TruncatedReady, inspector.HandlesState);
        Assert.True(inspector.HandlesTruncated);
        Assert.Equal(4500, inspector.HandlesTotalCount);
        Assert.Equal(4000, inspector.HandlesReturnedCount);
        Assert.Equal(3000, inspector.HandleTypeCounts["File"]);
        Assert.Single(inspector.Handles);

        Assert.Equal(new[] { "overview", "signature", "dlls", "handles" }, facetsRequested.ToArray());
    }

    [Fact]
    public async Task Model4_NoStaleReplyApplied_RetargetCancelsOldSessionAndIgnoresLateReply()
    {
        var session1Arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSession1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledSessions = new ConcurrentQueue<ulong>();
        var cancelSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    ulong sid = req.Data.GetProperty("sessionId").GetUInt64();
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    uint gen = req.Data.GetProperty("gen").GetUInt32();

                    if (sid == 1)
                    {
                        session1Arrived.TrySetResult(true);
                        _ = Task.Run(async () =>
                        {
                            await releaseSession1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                            {
                                SessionId = 1,
                                Pid = pid,
                                Gen = gen,
                                ProcessState = "alive",
                                ImagePath = @"C:\STALE\old.exe",
                                Signature = new RunnerInspectSignatureDto { Status = "ready", Publisher = "Stale Corp" }
                            }, ct);
                        }, ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            ImagePath = @"C:\FRESH\new.exe",
                            Signature = new RunnerInspectSignatureDto { Status = "ready", Publisher = "Fresh Corp" }
                        }, ct);
                    }
                }
                else if (req.Type == "monitor.inspect.cancel")
                {
                    if (req.Data.TryGetProperty("sessionId", out var sEl) && sEl.TryGetUInt64(out ulong csid))
                    {
                        cancelledSessions.Enqueue(csid);
                        cancelSeen.TrySetResult(true);
                    }
                    await conn.SendOkAsync(req.Id, new RunnerMonitorInspectCancelReply { Cancelled = true }, ct);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        var s1Task = inspector.InspectAsync(SafeTargetPid, 1u, "old.exe");
        await session1Arrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ProcessInspectorState.Loading, inspector.State);

        await inspector.InspectAsync(SafeTargetPid2, 2u, "new.exe");
        await cancelSeen.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains(1UL, cancelledSessions);
        Assert.Equal(2UL, inspector.CurrentSessionId);
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.Equal(SafeTargetPid2, inspector.TargetPid);
        Assert.Equal(@"C:\FRESH\new.exe", inspector.ImagePath);

        releaseSession1.TrySetResult(true);
        await s1Task.WaitAsync(TimeSpan.FromSeconds(3));
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(2UL, inspector.CurrentSessionId);
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.Equal(SafeTargetPid2, inspector.TargetPid);
        Assert.Equal(@"C:\FRESH\new.exe", inspector.ImagePath);
        Assert.Equal("Fresh Corp", inspector.Signature?.Publisher);
    }

    [Fact]
    public async Task Model4_UnloadAlwaysQuiescesAndClosedHasNoActiveTabLoads()
    {
        var session1Arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSession1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelSeen = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        int inspectRpcCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    Interlocked.Increment(ref inspectRpcCount);
                    ulong sid = req.Data.GetProperty("sessionId").GetUInt64();
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    uint gen = req.Data.GetProperty("gen").GetUInt32();
                    session1Arrived.TrySetResult(true);

                    _ = Task.Run(async () =>
                    {
                        await releaseSession1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            ImagePath = @"C:\RESURRECTED\busy.exe"
                        }, ct);
                    }, ct);
                }
                else if (req.Type == "monitor.inspect.cancel")
                {
                    ulong csid = req.Data.GetProperty("sessionId").GetUInt64();
                    cancelSeen.TrySetResult(csid);
                    await conn.SendOkAsync(req.Id, new RunnerMonitorInspectCancelReply { Cancelled = true }, ct);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        var openTask = inspector.InspectAsync(SafeTargetPid, 1u, "busy.exe");
        await session1Arrived.Task.WaitAsync(TimeSpan.FromSeconds(3));

        inspector.OnHostUnloaded();
        Assert.Equal(ProcessInspectorState.Closed, inspector.State);
        Assert.Equal(1UL, await cancelSeen.Task.WaitAsync(TimeSpan.FromSeconds(3)));

        await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
        await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles);
        Assert.Equal(ProcessInspectorTabState.Idle, inspector.DllsState);
        Assert.Equal(ProcessInspectorTabState.Idle, inspector.HandlesState);

        releaseSession1.TrySetResult(true);
        await openTask.WaitAsync(TimeSpan.FromSeconds(3));
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(ProcessInspectorState.Closed, inspector.State);
        Assert.Null(inspector.TargetPid);
        Assert.Null(inspector.ImagePath);
        Assert.Equal(1, Volatile.Read(ref inspectRpcCount));
    }

    [Fact]
    public async Task Model4_LiveRowDisappearanceTransitionsToExitedAndDisablesKill()
    {
        MockPipeConnection? activeConn = null;
        var connReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int killRpcCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
            activeConn = conn;
            connReady.TrySetResult(true);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                    {
                        SessionId = req.Data.GetProperty("sessionId").GetUInt64(),
                        Pid = req.Data.GetProperty("pid").GetUInt32(),
                        Gen = req.Data.GetProperty("gen").GetUInt32(),
                        ProcessState = "alive",
                        ImagePath = @"C:\Tools\ephemeral.exe",
                        CreationTime = DemoCreationTime
                    }, ct);
                }
                else if (req.Type == "monitor.kill")
                {
                    Interlocked.Increment(ref killRpcCount);
                    await conn.SendOkAsync(req.Id, new RunnerMonitorKillReply(), ct);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        await activeConn!.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "11:00:00",
            SystemCpuPercent = 5.0,
            Rows = new List<RunnerProcessRowDto>
            {
                new() { Pid = SafeTargetPid, Gen = 1, Name = "ephemeral.exe" }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        var row = store.FindProcess(SafeTargetPid, 1u);
        Assert.NotNull(row);
        await inspector.InspectAsync(row!);
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.True(inspector.CanKill);

        await activeConn.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "11:00:02",
            SystemCpuPercent = 6.0,
            Rows = new List<RunnerProcessRowDto>
            {
                new() { Pid = SafeTargetPid, Gen = 2, Name = "recycled.exe" }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
        Assert.False(inspector.CanKill);

        var killRes = await inspector.KillTargetAsync(killTree: false, confirmed: true);
        Assert.False(killRes.Success);
        Assert.Equal("process_exited", killRes.ErrorCode);
        Assert.Equal($"ephemeral.exe (PID {SafeTargetPid}) had already exited. SysHub ended nothing.", killRes.Message);
        Assert.Equal(0, Volatile.Read(ref killRpcCount));

        inspector.Close();
        Assert.Equal("invalid_state", (await inspector.KillTargetAsync(killTree: false, confirmed: true)).ErrorCode);
    }

    [Fact]
    public async Task Model4_KillOnlyWhenReadyAndUnprotected_EnforcesProtectedPidsConfirmationAndTransitionsToExited()
    {
        const int fakeUiPid = 888888;
        int killRpcCount = 0;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                    {
                        SessionId = req.Data.GetProperty("sessionId").GetUInt64(),
                        Pid = pid,
                        Gen = req.Data.GetProperty("gen").GetUInt32(),
                        ProcessState = "alive",
                        IsProtected = pid is 0 or 4,
                        ImagePath = pid == SafeTargetPid ? @"C:\Tools\target.exe" : null,
                        CreationTime = pid == SafeTargetPid ? DemoCreationTime : null
                    }, ct);
                }
                else if (req.Type == "monitor.kill")
                {
                    Interlocked.Increment(ref killRpcCount);
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    bool tree = req.Data.GetProperty("tree").GetBoolean();
                    Assert.Equal(DemoCreationTime, req.Data.GetProperty("creationTime").GetString());
                    Assert.True(req.Data.GetProperty("confirmed").GetBoolean());
                    await conn.SendOkAsync(req.Id, new RunnerMonitorKillReply
                    {
                        Pid = pid,
                        Tree = tree,
                        ExitCode = 0,
                        CliCommand = string.Empty,
                        Message = $"Terminated tree for PID {pid}."
                    }, ct);
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { cancelled = true }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: fakeUiPid);

        Assert.True(inspector.IsProtectedPid(0));
        Assert.True(inspector.IsProtectedPid(4));
        Assert.True(inspector.IsProtectedPid((int)client.RunnerPid));
        Assert.True(inspector.IsProtectedPid(fakeUiPid));
        Assert.False(inspector.IsProtectedPid(SafeTargetPid));

        await inspector.InspectAsync(0, 1u, "Idle");
        Assert.Equal(ProcessInspectorState.Error, inspector.State);
        Assert.Equal("invalid_pid", inspector.ErrorCode);
        Assert.False(inspector.CanKill);

        await inspector.InspectAsync(4, 1u, "System");
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.True(inspector.IsProtectedProcess);
        Assert.False(inspector.CanKill);
        var sysKill = await inspector.KillTargetAsync(killTree: false, confirmed: true);
        Assert.False(sysKill.Success);
        Assert.Equal("protected_pid", sysKill.ErrorCode);
        Assert.Equal(0, Volatile.Read(ref killRpcCount));

        await inspector.InspectAsync((int)client.RunnerPid, 1u, "SysHub.exe");
        Assert.False(inspector.CanKill);
        await inspector.InspectAsync(fakeUiPid, 1u, "SysHub.UI.exe");
        Assert.False(inspector.CanKill);

        await inspector.InspectAsync(SafeTargetPid, 1u, "target.exe");
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.True(inspector.CanKill);

        var unconfirmed = await inspector.KillTargetAsync(killTree: true, confirmed: false);
        Assert.False(unconfirmed.Success);
        Assert.Equal("bad_request", unconfirmed.ErrorCode);
        Assert.Equal(0, Volatile.Read(ref killRpcCount));

        var killed = await inspector.KillTargetAsync(killTree: true, confirmed: true);
        Assert.True(killed.Success);
        Assert.Equal(1, Volatile.Read(ref killRpcCount));
        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
        Assert.False(inspector.CanKill);
    }

    [Theory]
    [InlineData("access_denied", null, ProcessInspectorState.AccessDenied)]
    [InlineData("exited", null, ProcessInspectorState.Exited)]
    [InlineData(null, "eula_required", ProcessInspectorState.MissingTool)]
    [InlineData(null, "missing_tool", ProcessInspectorState.MissingTool)]
    public async Task ErrorMapping_MapsProcessStatesAndRpcErrorsToExplicitShellStates(
        string? processState,
        string? rpcErrorCode,
        ProcessInspectorState expectedState)
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    if (rpcErrorCode is not null)
                    {
                        await conn.SendErrorAsync(req.Id, rpcErrorCode, $"Simulated {rpcErrorCode}", ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = req.Data.GetProperty("sessionId").GetUInt64(),
                            Pid = req.Data.GetProperty("pid").GetUInt32(),
                            Gen = req.Data.GetProperty("gen").GetUInt32(),
                            ProcessState = processState!
                        }, ct);
                    }
                }
                else
                {
                    await conn.SendOkAsync(req.Id, new { cancelled = true }, ct);
                }
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        await inspector.InspectAsync(SafeTargetPid, 1u, "probe.exe");
        Assert.Equal(expectedState, inspector.State);
        Assert.False(inspector.CanKill);
    }

    [Fact]
    public async Task ExitedProcessInspector_IsAbsorbing_DropsLateSameSessionTabReplyAndDisconnect()
    {
        MockPipeConnection? activeConn = null;
        var connReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dllReqArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDllReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
            if (conn.ConnectionIndex == 1)
            {
                activeConn = conn;
                connReady.TrySetResult(true);
            }

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    ulong sid = req.Data.GetProperty("sessionId").GetUInt64();
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    uint gen = req.Data.GetProperty("gen").GetUInt32();
                    var facets = req.Data.GetProperty("facets").EnumerateArray().Select(e => e.GetString()!).ToArray();

                    if (facets.Contains("overview") || facets.Contains("signature"))
                    {
                        await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            ImagePath = @"C:\Tools\vanishing.exe"
                        }, ct);
                    }
                    else if (facets.Contains("dlls"))
                    {
                        dllReqArrived.TrySetResult(true);
                        _ = Task.Run(async () =>
                        {
                            await releaseDllReply.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                            {
                                SessionId = sid,
                                Pid = pid,
                                Gen = gen,
                                ProcessState = "alive",
                                Dlls = new RunnerInspectDllsDto
                                {
                                    Status = "ready",
                                    TotalCount = 2,
                                    Rows = new List<RunnerInspectDllRowDto>
                                    {
                                        new() { BaseAddress = "0x1000", SizeBytes = 4096, Path = @"C:\late1.dll" },
                                        new() { BaseAddress = "0x2000", SizeBytes = 4096, Path = @"C:\late2.dll" }
                                    }
                                }
                            }, ct);
                        }, ct);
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
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        await activeConn!.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "15:00:00",
            SystemCpuPercent = 5.0,
            Rows = new List<RunnerProcessRowDto> { new() { Pid = SafeTargetPid, Gen = 1, Name = "vanishing.exe" } }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        await inspector.InspectAsync(store.FindProcess(SafeTargetPid, 1u)!);
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);

        var dllTask = inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
        await dllReqArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ProcessInspectorTabState.Loading, inspector.DllsState);

        await activeConn.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "15:00:02",
            SystemCpuPercent = 5.0,
            Rows = new List<RunnerProcessRowDto>()
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
        Assert.Equal(ProcessInspectorTabState.Exited, inspector.DllsState);
        Assert.False(inspector.CanKill);

        releaseDllReply.TrySetResult(true);
        await dllTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
        Assert.Equal(ProcessInspectorTabState.Exited, inspector.DllsState);
        Assert.Empty(inspector.Dlls);

        var disconnectedTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedWithEpoch += ep => disconnectedTcs.TrySetResult(ep);
        activeConn.Disconnect();
        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
    }

    [Fact]
    public async Task PipeDisconnectMidInspect_TransitionsLoadingShellOrLoadingTabToDisconnectedError()
    {
        var overviewReqArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MockPipeConnection? conn1 = null;

        await using (var server1 = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            if (conn.ConnectionIndex == 1)
            {
                conn1 = conn;
                while (await conn.ReadRequestAsync(ct) is { } req)
                {
                    if (req.Type == "monitor.inspect")
                    {
                        overviewReqArrived.TrySetResult(true);
                        await Task.Delay(5000, ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new { }, ct);
                    }
                }
            }
        }))
        {
            using var client1 = new RunnerClient(server1.PipeName, server1.ServerPid);
            var hello1 = await client1.ConnectAndHelloAsync();
            using var store1 = new SysinternalsMonitorStore(client1, hello1.Hardware);
            using var inspector1 = new ProcessInspectorService(client1, store1, uiPidOverride: 999999);
            var disc1 = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            client1.DisconnectedWithEpoch += ep => disc1.TrySetResult(ep);

            var openTask = inspector1.InspectAsync(SafeTargetPid, 1u, "loading.exe");
            await overviewReqArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(ProcessInspectorState.Loading, inspector1.State);

            conn1!.Disconnect();
            await disc1.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await openTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(ProcessInspectorState.Error, inspector1.State);
            Assert.Equal(ProcessInspectorTabState.Error, inspector1.SignatureState);
            Assert.Equal("disconnected", inspector1.ErrorCode);
            Assert.False(inspector1.CanKill);
        }

        var dllReqArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MockPipeConnection? conn2 = null;

        await using (var server2 = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            if (conn.ConnectionIndex == 1)
            {
                conn2 = conn;
                while (await conn.ReadRequestAsync(ct) is { } req)
                {
                    if (req.Type == "monitor.inspect")
                    {
                        ulong sid = req.Data.GetProperty("sessionId").GetUInt64();
                        uint pid = req.Data.GetProperty("pid").GetUInt32();
                        uint gen = req.Data.GetProperty("gen").GetUInt32();
                        var facets = req.Data.GetProperty("facets").EnumerateArray().Select(e => e.GetString()!).ToArray();

                        if (facets.Contains("overview") || facets.Contains("signature"))
                        {
                            await conn.SendOkAsync(req.Id, new RunnerMonitorInspectReply
                            {
                                SessionId = sid,
                                Pid = pid,
                                Gen = gen,
                                ProcessState = "alive",
                                ImagePath = @"C:\Tools\ready.exe"
                            }, ct);
                        }
                        else if (facets.Contains("dlls"))
                        {
                            dllReqArrived.TrySetResult(true);
                            await Task.Delay(5000, ct);
                        }
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new { }, ct);
                    }
                }
            }
        }))
        {
            using var client2 = new RunnerClient(server2.PipeName, server2.ServerPid);
            var hello2 = await client2.ConnectAndHelloAsync();
            using var store2 = new SysinternalsMonitorStore(client2, hello2.Hardware);
            using var inspector2 = new ProcessInspectorService(client2, store2, uiPidOverride: 999999);
            var disc2 = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            client2.DisconnectedWithEpoch += ep => disc2.TrySetResult(ep);

            await inspector2.InspectAsync(SafeTargetPid, 1u, "ready.exe");
            Assert.Equal(ProcessInspectorState.Ready, inspector2.State);

            var dllTask = inspector2.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
            await dllReqArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(ProcessInspectorTabState.Loading, inspector2.DllsState);

            conn2!.Disconnect();
            await disc2.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await dllTask.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Equal(ProcessInspectorState.Ready, inspector2.State);
            Assert.Equal(ProcessInspectorTabState.Error, inspector2.DllsState);
            Assert.Equal("disconnected", inspector2.DllsErrorCode);
        }
    }

    [Fact]
    public async Task ConcurrentTabLoads_WhenDllsReportsExited_TransitionsBothTabsToExitedAndDropsLateHandlesReply()
    {
        var dllsReqArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlesReqArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDllsReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandlesReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.inspect")
                {
                    ulong sid = req.Data.GetProperty("sessionId").GetUInt64();
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    uint gen = req.Data.GetProperty("gen").GetUInt32();
                    var facets = req.Data.GetProperty("facets").EnumerateArray().Select(e => e.GetString()!).ToArray();
                    long reqId = req.Id;

                    if (facets.Contains("overview") || facets.Contains("signature"))
                    {
                        await conn.SendOkAsync(reqId, new RunnerMonitorInspectReply
                        {
                            SessionId = sid,
                            Pid = pid,
                            Gen = gen,
                            ProcessState = "alive",
                            ImagePath = @"C:\Tools\concurrent.exe"
                        }, ct);
                    }
                    else if (facets.Contains("dlls"))
                    {
                        dllsReqArrived.TrySetResult(true);
                        _ = Task.Run(async () =>
                        {
                            await releaseDllsReply.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendOkAsync(reqId, new RunnerMonitorInspectReply
                            {
                                SessionId = sid,
                                Pid = pid,
                                Gen = gen,
                                ProcessState = "exited",
                                Dlls = new RunnerInspectDllsDto { Status = "exited", ErrorCode = "process_exited" }
                            }, ct);
                        }, ct);
                    }
                    else if (facets.Contains("handles"))
                    {
                        handlesReqArrived.TrySetResult(true);
                        _ = Task.Run(async () =>
                        {
                            await releaseHandlesReply.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendOkAsync(reqId, new RunnerMonitorInspectReply
                            {
                                SessionId = sid,
                                Pid = pid,
                                Gen = gen,
                                ProcessState = "alive",
                                Handles = new RunnerInspectHandlesDto
                                {
                                    Status = "ready",
                                    TotalCount = 1,
                                    ReturnedCount = 1,
                                    Rows = new List<RunnerInspectHandleRowDto>
                                    {
                                        new() { Handle = "0x4", Type = "File", Name = @"\Device\Late" }
                                    }
                                }
                            }, ct);
                        }, ct);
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
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        using var inspector = new ProcessInspectorService(client, store, uiPidOverride: 999999);

        await inspector.InspectAsync(SafeTargetPid, 1u, "concurrent.exe");
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);

        var dllsTask = inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
        var handlesTask = inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles);
        await dllsReqArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await handlesReqArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ProcessInspectorTabState.Loading, inspector.DllsState);
        Assert.Equal(ProcessInspectorTabState.Loading, inspector.HandlesState);

        releaseDllsReply.TrySetResult(true);
        await dllsTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
        Assert.Equal(ProcessInspectorTabState.Exited, inspector.DllsState);
        Assert.Equal(ProcessInspectorTabState.Exited, inspector.HandlesState);
        Assert.False(inspector.CanKill);

        releaseHandlesReply.TrySetResult(true);
        await handlesTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(ProcessInspectorState.Exited, inspector.State);
        Assert.Equal(ProcessInspectorTabState.Exited, inspector.DllsState);
        Assert.Equal(ProcessInspectorTabState.Exited, inspector.HandlesState);
        Assert.Empty(inspector.Handles);
    }

    [Fact]
    public async Task TelemetryTick_ThatChangesTheInspectedRow_RaisesStateChangedAndLeavesTabsAndSessionAlone()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 1024));
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
        var handles = runner.Hold("handles");
        var handlesLoad = inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles);
        await handles.Arrived;

        ulong session = inspector.CurrentSessionId;
        var dllRows = inspector.Dlls.ToArray();
        int requests = runner.Requests.Count;
        var memorySeen = new List<long>();
        inspector.StateChanged += (_, _) => memorySeen.Add(inspector.LiveRow!.PrivateKb);

        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 5000));
        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 7000));

        Assert.Equal(new long[] { 5000, 7000 }, memorySeen);
        Assert.Equal(session, inspector.CurrentSessionId);
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.Equal(ProcessInspectorTabState.Ready, inspector.DllsState);
        Assert.Equal(dllRows, inspector.Dlls);
        Assert.Equal(ProcessInspectorTabState.Loading, inspector.HandlesState);
        Assert.Equal(requests, runner.Requests.Count);

        handles.Release();
        await handlesLoad.WaitAsync(Patience);
        Assert.Equal(ProcessInspectorTabState.Ready, inspector.HandlesState);
    }

    [Fact]
    public async Task TelemetryTick_ThatOnlyChangesOtherProcesses_DoesNotRaiseStateChanged()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo"), Row(SafeTargetPid2, "other", privateKb: 1024));
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        int raised = 0;
        inspector.StateChanged += (_, _) => raised++;

        await runner.TickAsync(Row(SafeTargetPid, "demo"), Row(SafeTargetPid2, "other", privateKb: 9000));

        Assert.Equal(9000, runner.Store.FindProcess(SafeTargetPid2, 1u)!.PrivateKb);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task TelemetryTick_ThatFirstListsTheInspectedProcess_RaisesStateChanged()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Null(inspector.LiveRow);
        int raised = 0;
        inspector.StateChanged += (_, _) => raised++;

        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 2048));

        Assert.Equal(1, raised);
        Assert.Equal(2048, inspector.LiveRow!.PrivateKb);
    }

    [Theory]
    [InlineData("")]
    [InlineData("demo")]
    [InlineData("DEMO")]
    [InlineData("demo.exe")]
    public async Task ProcessOpenedBeforeAnySampleHasIt_GoesLiveWithTheFirstOneThatDoes_AndItsExitIsNoticed(string openedAs)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid2, "demo"));
        await inspector.InspectAsync(SafeTargetPid, 0u, openedAs);
        await inspector.SelectTabAsync(Tab.Dlls);
        Assert.Null(inspector.LiveRow);
        int announcements = 0;
        inspector.StateChanged += (_, _) => announcements++;

        await runner.TickAsync(Row(SafeTargetPid2, "demo"), Row(SafeTargetPid, "demo", privateKb: 5000, gen: 3));

        Assert.Equal(1, announcements);
        Assert.Equal((3u, "demo"), (inspector.TargetGeneration, inspector.TargetProcessName));
        Assert.Equal(5000, inspector.LiveRow?.PrivateKb);

        runner.Requests.Clear();
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 3u)!);
        Assert.Equal(2, inspector.Dlls.Count);
        Assert.All(runner.Requests, call => Assert.Equal(3u, call.Gen));

        await runner.TickAsync(Row(SafeTargetPid2, "demo"));
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(2, inspector.Dlls.Count);
    }

    [Fact]
    public async Task ProcessOpenedBeforeAnySampleHasIt_NeverTakesOverARowWithAnotherName_AndEndsWithTheSampleThatRulesItOut()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "other"));

        await inspector.InspectAsync(SafeTargetPid, 0u, "demo.exe");
        Assert.Null(inspector.LiveRow);
        Assert.Equal((0u, "demo.exe"), (inspector.TargetGeneration, inspector.TargetProcessName));
        Assert.Equal(Session.Ready, inspector.State);
        int announcements = 0;
        inspector.StateChanged += (_, _) => announcements++;

        await runner.TickAsync(Row(SafeTargetPid, "other"));
        Assert.Null(inspector.LiveRow);
        Assert.Equal((Session.Exited, 1), (inspector.State, announcements));
    }

    [Fact]
    public async Task ProcessOpenedWithoutItsGeneration_IsLiveAtOnce_WhenTheLastSampleHasIt()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo", gen: 3));

        await inspector.InspectAsync(SafeTargetPid, 0u, "demo.exe");

        Assert.Equal((3u, "demo"), (inspector.TargetGeneration, inspector.TargetProcessName));
        Assert.NotNull(inspector.LiveRow);
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("dlls")]
    [InlineData("kill")]
    public async Task ReplyInFlightWhenTheProcessIsFirstSampled_StillArrives(string held)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        if (held != "overview") await inspector.InspectAsync(SafeTargetPid, 0u, "demo");
        var gate = runner.Hold(held);
        Task pending = held switch
        {
            "overview" => inspector.InspectAsync(SafeTargetPid, 0u, "demo"),
            "dlls" => inspector.SelectTabAsync(Tab.Dlls),
            _ => inspector.KillTargetAsync(killTree: false, confirmed: true)
        };
        await gate.Arrived;

        await runner.TickAsync(Row(SafeTargetPid, "demo", gen: 3));
        Assert.Equal(3u, inspector.TargetGeneration);
        gate.Release();
        await pending.WaitAsync(Patience);

        Assert.Equal(held == "kill" ? Session.Exited : Session.Ready, inspector.State);
        Assert.Equal(DemoFile, inspector.ImagePath);
        Assert.Equal(held == "dlls" ? 2 : 0, inspector.Dlls.Count);
        Assert.False(inspector.IsKillInFlight);
    }

    [Fact]
    public async Task LastLiveMetrics_StayWithAProcessThatExits_AndLeaveWithTheDrawer()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 1024));
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 5000));

        await runner.TickAsync(Row(SafeTargetPid2, "other", privateKb: 7000));

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(SafeTargetPid, inspector.LiveRow?.Pid);
        Assert.Equal(5000, inspector.LiveRow?.PrivateKb);

        inspector.Close();
        Assert.Null(inspector.LiveRow);
    }

    [Theory]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.Kernel, false, "access_denied", Severity.Informational, null, "System|kernel|command line|DLLs")]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.Kernel, true, "access_denied", Severity.Informational, null, "System|kernel|command line|DLLs")]
    [InlineData(Session.AccessDenied, Tab.Dlls, TabState.AccessDenied, Limit.Kernel, true, "access_denied", Severity.Informational, null, "System|kernel")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.Kernel, true, null, Severity.Informational, null, "System|kernel")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.ProtectedProcess, false, null, Severity.Informational, null, "Windows protects|may be missing")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.ProtectedProcess, true, null, Severity.Informational, null, "Windows protects|may be missing")]
    [InlineData(Session.Ready, Tab.Handles, TabState.Ready, Limit.ProtectedProcess, true, null, Severity.Informational, null, "Windows protects|may be missing")]
    [InlineData(Session.Ready, Tab.Handles, TabState.Ready, Limit.ElevationRequired, false, null, Severity.Informational, Offer.RestartAsAdministrator, "part of this process|Restarting SysHub as administrator may show the rest")]
    [InlineData(Session.Ready, Tab.Handles, TabState.TruncatedReady, Limit.ElevationRequired, false, null, Severity.Informational, Offer.RestartAsAdministrator, "part of this process|Restarting SysHub as administrator may show the rest")]
    [InlineData(Session.Ready, Tab.Handles, TabState.Ready, Limit.ElevationRequired, true, null, Severity.Informational, null, "Windows|may be missing")]
    [InlineData(Session.Ready, Tab.Dlls, TabState.Ready, Limit.AccessDenied, true, null, Severity.Informational, null, "Windows|may be missing")]
    [InlineData(Session.Ready, Tab.Dlls, TabState.AccessDenied, Limit.ProtectedProcess, true, "access_denied", Severity.Informational, null, "Windows protects|DLLs")]
    [InlineData(Session.Ready, Tab.Handles, TabState.AccessDenied, Limit.ProtectedProcess, false, "access_denied", Severity.Informational, null, "Windows protects|handles")]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.ElevationRequired, false, "access_denied", Severity.Warning, Offer.RestartAsAdministrator, "did not let SysHub inspect this process|Restarting SysHub as administrator may help, unless Windows protects this process")]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.ProtectedProcess, false, "access_denied", Severity.Informational, null, "Windows protects|inspect this process")]
    [InlineData(Session.AccessDenied, Tab.Dlls, TabState.AccessDenied, Limit.ElevationRequired, false, "access_denied", Severity.Warning, Offer.RestartAsAdministrator, "DLLs|Restarting SysHub as administrator may help, unless Windows protects this process")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.ElevationRequired, false, null, Severity.Informational, Offer.RestartAsAdministrator, "part of this process|Restarting SysHub as administrator may show the rest")]
    [InlineData(Session.Ready, Tab.Handles, TabState.AccessDenied, Limit.None, false, "access_denied", Severity.Warning, Offer.RestartAsAdministrator, "handles|Restarting SysHub as administrator may help, unless Windows protects this process")]
    [InlineData(Session.Ready, Tab.Handles, TabState.AccessDenied, Limit.None, true, "access_denied", Severity.Warning, Offer.Retry, "Windows|handles")]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.AccessDenied, true, "access_denied", Severity.Warning, Offer.Retry, "Windows|inspect this process")]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.ElevationRequired, true, "access_denied", Severity.Warning, Offer.Retry, "Windows|inspect this process")]
    [InlineData(Session.AccessDenied, null, TabState.Idle, Limit.AccessDenied, false, "access_denied", Severity.Warning, Offer.Retry, "Windows|inspect this process")]
    [InlineData(Session.Exited, null, TabState.Idle, Limit.None, true, "process_exited", Severity.Informational, null, "no longer running|still shown")]
    [InlineData(Session.Exited, Tab.Dlls, TabState.Exited, Limit.None, true, "process_exited", Severity.Informational, null, "exited|DLLs")]
    [InlineData(Session.Exited, Tab.Handles, TabState.Exited, Limit.None, false, "process_exited", Severity.Informational, null, "exited|handles")]
    [InlineData(Session.Ready, Tab.Dlls, TabState.MissingTool, Limit.None, true, "eula_required", Severity.Warning, Offer.OpenSettings, "EULA|Settings|DLLs")]
    [InlineData(Session.Ready, Tab.Overview, TabState.MissingTool, Limit.None, false, "eula_required", Severity.Warning, Offer.OpenSettings, "EULA|Settings|signature")]
    [InlineData(Session.Ready, Tab.Dlls, TabState.MissingTool, Limit.None, true, "missing_tool", Severity.Warning, Offer.OpenSettings, "DLLs|Installing Sysinternals Suite")]
    [InlineData(Session.Ready, Tab.Handles, TabState.MissingTool, Limit.None, true, "missing_tool", Severity.Warning, Offer.OpenSettings, "handles|Installing Sysinternals Suite")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "missing_tool", Severity.Warning, Offer.OpenSettings, "end this process|Installing Sysinternals Suite")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, false, "access_denied", Severity.Warning, Offer.RestartAsAdministrator, "end this process|Restarting SysHub as administrator may help, unless Windows protects this process")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "access_denied", Severity.Warning, null, "Windows|end this process")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.ProtectedProcess, true, "access_denied", Severity.Informational, null, "Windows protects|end this process")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "protected_pid", Severity.Warning, null, "Windows|SysHub|end a process")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "not_confirmed", Severity.Warning, null, "could not confirm|same process|ended nothing")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "tree_protected", Severity.Warning, null, "ended nothing|this process tree contains")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "tree_incomplete", Severity.Warning, null, "whole process tree|Part of it may have ended")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, false, "tree_incomplete", Severity.Warning, Offer.RestartAsAdministrator, "Part of it may have ended|Restarting SysHub as administrator may help")]
    [InlineData(Session.Error, null, TabState.Idle, Limit.None, true, "invalid_pid", Severity.Informational, null, "PID 0|nothing to inspect")]
    [InlineData(Session.Error, null, TabState.Idle, Limit.None, true, "disconnected", Severity.Error, Offer.Retry, "connection|inspect this process")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "disconnected", Severity.Warning, null, "connection|can't tell whether this process ended")]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None, true, "timeout", Severity.Warning, null, "took too long|can't tell whether this process ended|may still close")]
    [InlineData(Session.Ready, Tab.Dlls, TabState.Error, Limit.None, true, "disconnected", Severity.Error, Offer.Retry, "connection|DLLs")]
    [InlineData(Session.Ready, Tab.Handles, TabState.Error, Limit.None, true, "timeout", Severity.Error, Offer.Retry, "too long|handles")]
    [InlineData(Session.Ready, Tab.Dlls, TabState.Error, Limit.None, true, "parse_error", Severity.Error, Offer.Retry, "could not|DLLs")]
    [InlineData(Session.Ready, Tab.Handles, TabState.Cancelled, Limit.None, true, "session_cancelled", Severity.Informational, Offer.Retry, "cancelled|handles")]
    public void Notice_SaysWhatHappenedAndOffersTheActionThatHelps(
        Session session, Tab? tab, TabState tabState, Limit limit, bool isElevated, string? errorCode,
        Severity severity, Offer? offer, string says)
    {
        var notice = ProcessInspectorNotices.For(new ProcessInspectorFacts(session, tab, tabState, limit, isElevated, errorCode));

        Assert.NotNull(notice);
        Assert.Equal(severity, notice.Severity);
        Assert.Equal(offer, notice.Action);
        Assert.False(string.IsNullOrWhiteSpace(notice.Title));
        Assert.All(says.Split('|'), phrase => Assert.Contains(phrase, notice.Message, StringComparison.OrdinalIgnoreCase));
        if (isElevated) AssertGivesNoElevationAdvice(notice);
    }

    [Theory]
    [InlineData(Session.Closed, null, TabState.Idle, Limit.None)]
    [InlineData(Session.Loading, null, TabState.Idle, Limit.None)]
    [InlineData(Session.Ready, null, TabState.Idle, Limit.None)]
    [InlineData(Session.Ready, Tab.Dlls, TabState.Loading, Limit.None)]
    [InlineData(Session.Ready, Tab.Dlls, TabState.Ready, Limit.None)]
    [InlineData(Session.Ready, Tab.Handles, TabState.TruncatedReady, Limit.None)]
    [InlineData(Session.Exited, Tab.Dlls, TabState.Ready, Limit.None)]
    [InlineData(Session.Exited, Tab.Handles, TabState.Ready, Limit.ElevationRequired)]
    [InlineData(Session.Ready, Tab.Handles, TabState.Loading, Limit.ElevationRequired)]
    [InlineData(Session.Ready, Tab.Handles, TabState.Idle, Limit.ProtectedProcess)]
    [InlineData(Session.Ready, Tab.Overview, TabState.Ready, Limit.ElevationRequired)]
    public void Notice_IsAbsent_WhenThereIsNothingToExplain(Session session, Tab? tab, TabState tabState, Limit limit)
        => Assert.Null(ProcessInspectorNotices.For(new ProcessInspectorFacts(session, tab, tabState, limit, false, null)));

    [Fact]
    public void EndTreeFailureNotices_MentionTheTreeAndDoNotSayStoppedOnTimeout()
    {
        var timedOut = ProcessInspectorNotices.For(new ProcessInspectorFacts(
            Session.Ready, null, TabState.Idle, Limit.None, true, "timeout", IsTree: true))!;
        Assert.Equal(Severity.Warning, timedOut.Severity);
        Assert.Null(timedOut.Action);
        Assert.DoesNotContain("stopped", timedOut.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("process tree ended", timedOut.Message);
        Assert.Contains("Part of it may have ended", timedOut.Message);

        var disconnected = ProcessInspectorNotices.For(new ProcessInspectorFacts(
            Session.Ready, null, TabState.Idle, Limit.None, true, "disconnected", IsTree: true))!;
        Assert.Contains("process tree ended", disconnected.Message);
        Assert.Contains("Part of it may have ended", disconnected.Message);

        var failed = ProcessInspectorNotices.For(new ProcessInspectorFacts(
            Session.Ready, null, TabState.Idle, Limit.None, true, "kill_failed", IsTree: true))!;
        Assert.Contains("whole process tree", failed.Message);
        Assert.Contains("Part of it may have ended", failed.Message);
    }

    [Fact]
    public void Notices_NeverAdviseAnElevatedRunnerOrARestrictedTargetToElevate_AndNeverNameABackendTool()
    {
        string?[] codes = [null, "access_denied", "eula_required", "missing_tool", "timeout", "disconnected", "invalid_pid", "protected_pid", "not_confirmed", "tree_protected", "tree_incomplete", "kill_failed", "session_cancelled"];
        RunnerInspectSignatureDto[] problems = [new() { Verified = "Unsigned" }, new() { Verified = RevokedCertificate }, new() { IsSigned = true, RunningFileNotConfirmed = true }];
        var facts =
            from session in Enum.GetValues<Session>()
            from tab in Enum.GetValues<Tab>().Select(t => (Tab?)t).Append(null)
            from tabState in Enum.GetValues<TabState>()
            from limit in Enum.GetValues<Limit>()
            from isElevated in new[] { true, false }
            from code in codes
            from isTree in tab is null && code is not null ? new[] { false, true } : [false]
            from signature in tab == Tab.Overview && tabState == TabState.Ready ? problems : [new()]
            select new ProcessInspectorFacts(session, tab, tabState, limit, isElevated, code, signature, IsTree: isTree);

        int adviceForUnelevatedUsers = 0;
        foreach (var fact in facts)
        {
            var notice = ProcessInspectorNotices.For(fact);
            string reason = ProcessInspectorNotices.DescribeCommandLine(null, fact).UnavailableReason!;
            Assert.DoesNotMatch("(?i)listdlls|handle\\.exe|sigcheck|pslist|pskill|tcpvcon|runner", $"{notice?.Title} {notice?.Message} {reason}");

            if (fact.IsElevated || fact.Restriction is Limit.Kernel or Limit.ProtectedProcess)
            {
                Assert.Contains(reason, TextsWithoutElevationAdvice);
                if (notice is not null) AssertGivesNoElevationAdvice(notice);
            }
            else if (notice?.Action == Offer.RestartAsAdministrator)
            {
                adviceForUnelevatedUsers++;
                Assert.Contains("Restarting SysHub as administrator may ", notice.Message);
            }
        }
        Assert.True(adviceForUnelevatedUsers > 0);
        Assert.All(TextsWithoutElevationAdvice, text => Assert.DoesNotMatch(@"(?i)admin|elevat|privileg|\brun as\b|\brights\b|restart", text));
    }

    [Theory]
    [InlineData(Session.Ready, Limit.None, false, null, "Windows reported no command line")]
    [InlineData(Session.Loading, Limit.None, false, null, "Reading the command line")]
    [InlineData(Session.Exited, Limit.None, true, "process_exited", "SysHub did not read a command line before this process exited")]
    [InlineData(Session.AccessDenied, Limit.Kernel, true, "access_denied", "kernel has no command line")]
    [InlineData(Session.AccessDenied, Limit.ProtectedProcess, false, "access_denied", "protected process")]
    [InlineData(Session.Ready, Limit.Kernel, true, null, "kernel has no command line")]
    [InlineData(Session.Ready, Limit.ProtectedProcess, true, null, "SysHub could not read")]
    [InlineData(Session.Ready, Limit.ElevationRequired, false, null, "SysHub could not read")]
    [InlineData(Session.Ready, Limit.AccessDenied, true, null, "SysHub could not read")]
    [InlineData(Session.AccessDenied, Limit.ElevationRequired, false, "access_denied", "Windows did not let SysHub read the command line without administrator access")]
    [InlineData(Session.AccessDenied, Limit.AccessDenied, true, "access_denied", "Windows did not let SysHub")]
    [InlineData(Session.Error, Limit.None, true, "invalid_pid", "PID 0 has no command line")]
    [InlineData(Session.Error, Limit.None, true, "timeout", "could not read")]
    [InlineData(Session.Ready, Limit.None, false, "access_denied", "Windows reported no command line")]
    public void CommandLine_IsTheTextOrAReasonItIsUnavailable(Session session, Limit limit, bool isElevated, string? errorCode, string reason)
    {
        var facts = new ProcessInspectorFacts(session, null, TabState.Idle, limit, isElevated, errorCode);

        var missing = ProcessInspectorNotices.DescribeCommandLine(" ", facts);
        Assert.Null(missing.Text);
        Assert.Contains(reason, missing.UnavailableReason);

        Assert.Equal(new ProcessCommandLine("demo.exe --serve", null), ProcessInspectorNotices.DescribeCommandLine("demo.exe --serve", facts));
    }

    [Theory]
    [InlineData("exited", null, Session.Exited, TabState.Exited)]
    [InlineData("access_denied", "kernel", Session.AccessDenied, TabState.AccessDenied)]
    [InlineData("alive", "kernel", Session.Ready, TabState.AccessDenied)]
    public async Task TargetThatCanNeverHaveRows_SettlesItsTabs_OffersNoRetry_AndIsNotAskedAgain(
        string processState, string? restriction, Session expectedSession, TabState expectedTab)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = Blocked(processState, restriction);
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(expectedSession, inspector.State);
        int requests = runner.Requests.Count;

        foreach (var tab in new[] { Tab.Dlls, Tab.Handles })
        {
            Assert.Equal(expectedTab, inspector.GetTabState(tab));
            await inspector.EnsureTabLoadedAsync(tab).WaitAsync(Patience);
            await inspector.EnsureTabLoadedAsync(tab, forceRefresh: true).WaitAsync(Patience);
            Assert.Equal(expectedTab, inspector.GetTabState(tab));
            Assert.NotEqual(Offer.Retry, inspector.GetNotice(tab)!.Action);
        }
        Assert.NotEqual(Offer.Retry, inspector.HeaderNotice!.Action);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);
        Assert.Equal(requests, runner.Requests.Count);
    }

    [Theory]
    [InlineData("access_denied", "elevation_required", null, Session.AccessDenied, Tab.Dlls)]
    [InlineData("access_denied", "access_denied", null, Session.AccessDenied, Tab.Handles)]
    [InlineData("access_denied", null, null, Session.AccessDenied, Tab.Overview)]
    [InlineData("alive", null, "missing_tool", Session.MissingTool, Tab.Dlls)]
    [InlineData("alive", null, "eula_required", Session.MissingTool, Tab.Handles)]
    [InlineData("alive", null, "timeout", Session.Error, Tab.Handles)]
    [InlineData("alive", null, "timeout", Session.Error, Tab.Overview)]
    public async Task RetryOnATabOfABlockedSession_InspectsTheProcessAgainAndLoadsThatTab(
        string processState, string? restriction, string? inspectError, Session blocked, Tab tab)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = Blocked(processState, restriction);
        runner.InspectError = inspectError;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(blocked, inspector.State);
        var reason = inspector.GetNotice(tab);
        Assert.NotNull(reason);

        await inspector.EnsureTabLoadedAsync(tab).WaitAsync(Patience);
        Assert.Single(runner.Requests);

        await inspector.EnsureTabLoadedAsync(tab, forceRefresh: true).WaitAsync(Patience);
        Assert.Equal(2, runner.Requests.Count);
        Assert.Equal(blocked, inspector.State);
        Assert.Equal(reason, inspector.GetNotice(tab));

        runner.Answer = InspectRunner.Alive;
        runner.InspectError = null;
        await inspector.EnsureTabLoadedAsync(tab, forceRefresh: true).WaitAsync(Patience);
        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(TabState.Ready, inspector.GetTabState(tab));
        Assert.Null(inspector.HeaderNotice);
    }

    [Theory]
    [InlineData("elevation_required", false, Offer.RestartAsAdministrator)]
    [InlineData("protected_process", false, null)]
    [InlineData("protected_process", true, null)]
    [InlineData("access_denied", true, null)]
    [InlineData("reason_from_a_newer_runner", false, null)]
    public async Task RestrictedProcessThatIsStillAlive_IsAsked_AndShowsItsRowsBesideTheNotice(string restriction, bool elevated, Offer? expected)
    {
        await using var runner = await InspectRunner.StartAsync(elevated);
        var inspector = runner.Inspector;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            reply.Restriction = restriction;
            return reply;
        };

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Dlls);
        await inspector.SelectTabAsync(Tab.Handles);
        await inspector.RefreshAsync();

        Assert.Equal(new[] { "overview", "signature", "dlls", "handles", "handles" }, runner.Requests.SelectMany(r => r.Facets));
        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Equal(2, inspector.Dlls.Count);
        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Single(inspector.Handles);
        foreach (var notice in new[] { inspector.HeaderNotice, inspector.GetNotice(Tab.Dlls), inspector.GetNotice(Tab.Handles) })
        {
            Assert.NotNull(notice);
            Assert.Equal(expected, notice.Action);
            if (elevated) AssertGivesNoElevationAdvice(notice);
        }
        Assert.Null(inspector.GetNotice(Tab.Overview));
    }

    [Fact]
    public async Task ElevatedProcessSeenWithoutElevation_ShowsItsHandlesAndExplainsItsMissingDlls()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            reply.Restriction = "elevation_required";
            if (reply.Dlls is not null) reply.Dlls = new RunnerInspectDllsDto { Status = "access_denied", ErrorCode = "access_denied" };
            return reply;
        };

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Dlls);
        await inspector.SelectTabAsync(Tab.Handles);

        Assert.Equal(TabState.AccessDenied, inspector.DllsState);
        Assert.Contains("list this process's DLLs", inspector.DllsStatusMessage);
        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Single(inspector.Handles);
        Assert.DoesNotContain("list this process's open handles", inspector.HandlesStatusMessage);
    }

    [Fact]
    public async Task HealthySession_LoadsDllsAndHandlesFromTheRunner_AndHasNoNotices()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.EnsureTabLoadedAsync(Tab.Dlls);
        await inspector.EnsureTabLoadedAsync(Tab.Handles);

        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Equal(new[] { "overview", "signature", "dlls", "handles" }, runner.Requests.SelectMany(r => r.Facets));
        Assert.Null(inspector.HeaderNotice);
        Assert.All(Enum.GetValues<Tab>(), tab => Assert.Null(inspector.GetNotice(tab)));
        Assert.Equal(new ProcessCommandLine($"{DemoFile} --serve", null), inspector.CommandLineInfo);
    }

    [Theory]
    [InlineData("alive", null, Session.Ready)]
    [InlineData("access_denied", null, Session.AccessDenied)]
    [InlineData("alive", "missing_tool", Session.MissingTool)]
    [InlineData("alive", "timeout", Session.Error)]
    public async Task ProcessExit_SeenInTelemetry_EndsTheSessionAndEveryTabThatHasNoData(
        string processState, string? inspectError, Session before)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = Blocked(processState, restriction: null);
        runner.InspectError = inspectError;
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        Assert.Equal(before, inspector.State);

        await runner.TickAsync();

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Contains("no longer running", inspector.HeaderNotice!.Message);
        Assert.Equal(TabState.Exited, inspector.DllsState);
        Assert.Equal(TabState.Exited, inspector.HandlesState);
        Assert.Equal("process_exited", inspector.DllsErrorCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProcessMissingFromTheTableWhenItsReplyArrives_IsExitedWithoutAnotherSample(bool isRefresh, bool isStillListed)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        var row = runner.Store.FindProcess(SafeTargetPid, 1u)!;
        if (isRefresh) await inspector.InspectAsync(row);
        var overview = runner.Hold("overview");
        var reply = isRefresh ? inspector.RefreshAsync() : inspector.InspectAsync(row);
        await overview.Arrived;
        await runner.TickAsync(isStillListed ? [Row(SafeTargetPid, "demo")] : []);
        Assert.Equal(Session.Loading, inspector.State);
        bool offeredEnd = false;
        inspector.StateChanged += (_, _) => offeredEnd |= inspector.CanKill;

        overview.Release();
        await reply.WaitAsync(Patience);

        Assert.Equal(isStillListed ? Session.Ready : Session.Exited, inspector.State);
        Assert.Equal(isStillListed, offeredEnd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessMissingFromTheTableWhenItsEndFails_IsExitedWithoutAnotherSample(bool isStillListed)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        runner.EndError = "timeout";
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;
        await runner.TickAsync(isStillListed ? [Row(SafeTargetPid, "demo")] : []);
        Assert.Equal(Session.Ready, inspector.State);

        ending.Release();
        Assert.False((await kill.WaitAsync(Patience)).Success);

        Assert.Equal(isStillListed ? Session.Ready : Session.Exited, inspector.State);
        Assert.Contains(isStillListed ? "can't tell whether this process ended" : "no longer running", inspector.HeaderNotice!.Message);
    }

    [Fact]
    public async Task ProcessMissingFromTheTableWhenTheConnectionIsLost_IsExitedWithoutAnotherSample()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        var overview = runner.Hold("overview");
        var reply = inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        await overview.Arrived;
        await runner.TickAsync();

        await runner.DisconnectAsync();
        await reply.WaitAsync(Patience);

        Assert.Equal(Session.Exited, inspector.State);
    }

    [Fact]
    public async Task IdleProcess_IsExplainedOnEveryTab_WithoutAskingTheRunner()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;

        await inspector.InspectAsync(0, 1u, "Idle");

        Assert.Equal("invalid_pid", inspector.ErrorCode);
        Assert.Contains("PID 0", inspector.StatusMessage);
        Assert.Contains("PID 0", inspector.DllsStatusMessage);
        Assert.Contains("PID 0", inspector.HandlesStatusMessage);
        Assert.Contains("PID 0", inspector.CommandLineInfo.UnavailableReason);
        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData(false, Offer.RestartAsAdministrator)]
    [InlineData(true, Offer.Retry)]
    public async Task DeniedTab_FollowsTheRunnersElevation_NotTheRunnersWording(bool elevated, Offer expected)
    {
        await using var runner = await InspectRunner.StartAsync(elevated);
        var inspector = runner.Inspector;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            if (reply.Dlls is { } dlls)
            {
                dlls.Status = dlls.ErrorCode = "access_denied";
                dlls.ErrorMessage = "Access denied reading loaded modules. Run SysHub as Administrator.";
                dlls.Rows.Clear();
            }
            return reply;
        };

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.EnsureTabLoadedAsync(Tab.Dlls);

        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(TabState.AccessDenied, inspector.DllsState);
        var notice = inspector.GetNotice(Tab.Dlls)!;
        Assert.Equal(expected, notice.Action);
        Assert.Equal(notice.Message, inspector.DllsStatusMessage);
        if (elevated) AssertGivesNoElevationAdvice(notice);
    }

    [Fact]
    public async Task TabWindowsRefuses_DoesNotRuleOutTheOtherTab()
    {
        await using var runner = await InspectRunner.StartAsync(elevated: true);
        var inspector = runner.Inspector;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            if (reply.Dlls is null) return reply;
            reply.Restriction = "access_denied";
            reply.Dlls = new RunnerInspectDllsDto { Status = "access_denied", ErrorCode = "access_denied" };
            return reply;
        };

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Dlls);
        Assert.Equal(TabState.AccessDenied, inspector.DllsState);
        Assert.Null(inspector.HeaderNotice);

        await inspector.SelectTabAsync(Tab.Handles);
        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Single(inspector.Handles);
    }

    [Theory]
    [InlineData("timeout", "sigcheck timed out after 15s.", TabState.Error, Severity.Error, Offer.Retry, "took too long")]
    [InlineData("missing_tool", "sigcheck.exe not found.", TabState.MissingTool, Severity.Warning, Offer.OpenSettings, "a Sysinternals tool is missing")]
    [InlineData("access_denied", "Windows did not provide this process's file path.", TabState.AccessDenied, Severity.Warning, Offer.RestartAsAdministrator, "Windows did not let SysHub")]
    [InlineData("error", "Windows reads this program's path as a different file.", TabState.Error, Severity.Error, Offer.Retry, "SysHub could not check this program's signature. Windows reads this program's path as a different file.")]
    public async Task SignatureCheckThatFails_SaysWhy_AndIsNeverAVerdictOnTheProgram(
        string code, string runnerSays, TabState expected, Severity severity, Offer offer, string says)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = call => WithSignature(call, new() { Status = code, ErrorCode = code, ErrorMessage = runnerSays });

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");

        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(expected, inspector.SignatureState);
        Assert.Null(inspector.Signature);
        Assert.Equal(runnerSays, inspector.GetFailureDetail(Tab.Overview));
        var notice = inspector.GetNotice(Tab.Overview)!;
        Assert.Equal((severity, offer), (notice.Severity, notice.Action));
        Assert.Contains(says, notice.Message);
        Assert.Contains("check this program's signature", notice.Message);
        Assert.DoesNotContain("no digital signature", notice.Message);
    }

    [Theory]
    [InlineData("Unsigned", "has no digital signature")]
    [InlineData(RevokedCertificate, "could not confirm this program's digital signature. A certificate was explicitly revoked by its issuer.")]
    [InlineData(null, "could not confirm this program's digital signature.")]
    public async Task SignatureCheckThatFindsNoTrustedSignature_SaysWhatWindowsFound(string? verified, string says)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = call => WithSignature(call, new() { Status = "ready", Verified = verified, Company = "Contoso" });

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");

        Assert.Equal(TabState.Ready, inspector.SignatureState);
        Assert.Equal("Contoso", inspector.Signature!.Company);
        Assert.Null(inspector.GetFailureDetail(Tab.Overview));
        var notice = inspector.GetNotice(Tab.Overview);
        Assert.NotNull(notice);
        Assert.Equal((Severity.Warning, null), (notice.Severity, notice.Action));
        Assert.Contains(says, notice.Message);
        Assert.Equal(notice.Message.Trim(), notice.Message);
    }

    [Theory]
    [InlineData("Signed", null, null, null)]
    [InlineData("Signed", true, Severity.Informational, "The file at this program's path is signed, but Windows did not let SysHub confirm that this process runs that file.")]
    [InlineData("Unsigned", null, Severity.Warning, "This program has no digital signature, so Windows can't confirm who published it.")]
    [InlineData("Unsigned", true, Severity.Warning, "The file at this program's path has no digital signature, and Windows did not let SysHub confirm that this process runs that file.")]
    [InlineData(RevokedCertificate, null, Severity.Warning, "Windows could not confirm this program's digital signature. A certificate was explicitly revoked by its issuer.")]
    [InlineData(RevokedCertificate, true, Severity.Warning, "Windows could not confirm the digital signature of the file at this program's path, or that this process runs that file. A certificate was explicitly revoked by its issuer.")]
    public async Task SignedFile_ThatWindowsDidNotConfirmToBeTheRunningOne_IsNotShownAsVerified(
        string verified, bool? runningFileNotConfirmed, Severity? severity, string? says)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = call => WithSignature(call, new()
        {
            Status = "ready",
            Verified = verified,
            IsSigned = verified == "Signed",
            RunningFileNotConfirmed = runningFileNotConfirmed
        });

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");

        Assert.Equal(TabState.Ready, inspector.SignatureState);
        var notice = inspector.GetNotice(Tab.Overview);
        Assert.Equal((severity, says), (notice?.Severity, notice?.Message));
        Assert.Null(notice?.Action);
    }

    [Theory]
    [InlineData(ProcessSignatureVerdict.Signed, "Contoso Ltd.", "Fabrikam", "Publisher: Contoso Ltd.")]
    [InlineData(ProcessSignatureVerdict.Signed, "Contoso Ltd.", null, "Publisher: Contoso Ltd.")]
    [InlineData(ProcessSignatureVerdict.Signed, null, "Fabrikam", "Unknown publisher")]
    [InlineData(ProcessSignatureVerdict.Signed, null, null, "Unknown publisher")]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, "Contoso Ltd.", "Fabrikam", "The certificate names Contoso Ltd., but Windows did not confirm it.")]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, "Contoso Ltd.", null, "The certificate names Contoso Ltd., but Windows did not confirm it.")]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, null, "Fabrikam", "Unknown publisher")]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, null, null, "Unknown publisher")]
    [InlineData(ProcessSignatureVerdict.Unsigned, "Contoso Ltd.", "Fabrikam", "The file says it is from Fabrikam. Nothing confirms that.")]
    [InlineData(ProcessSignatureVerdict.Unsigned, "Contoso Ltd.", null, "Unknown publisher")]
    [InlineData(ProcessSignatureVerdict.Unsigned, null, "Fabrikam", "The file says it is from Fabrikam. Nothing confirms that.")]
    [InlineData(ProcessSignatureVerdict.Unsigned, null, null, "Unknown publisher")]
    [InlineData(ProcessSignatureVerdict.Signed, "Contoso Ltd.", "Fabrikam", "Contoso Ltd. signed the file at this program's path.", true)]
    [InlineData(ProcessSignatureVerdict.Signed, null, "Fabrikam", "Unknown publisher", true)]
    [InlineData(ProcessSignatureVerdict.Signed, "Contoso Ltd.", "Fabrikam", "Publisher: Contoso Ltd.", false)]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, "Contoso Ltd.", "Fabrikam", "The certificate names Contoso Ltd., but Windows did not confirm it.", true)]
    [InlineData(ProcessSignatureVerdict.Unsigned, "Contoso Ltd.", "Fabrikam", "The file says it is from Fabrikam. Nothing confirms that.", true)]
    public void Publisher_IsStatedAsFactOnlyWhenWindowsConfirmedTheSignature(
        ProcessSignatureVerdict verdict, string? signer, string? company, string expected, bool? runningFileNotConfirmed = null)
    {
        var signature = SignatureOf(verdict, runningFileNotConfirmed);
        signature.Publisher = signer ?? "n/a";
        signature.Company = company ?? "n/a";

        Assert.Equal(expected, ProcessInspectorNotices.DescribePublisher(signature));
    }

    [Theory]
    [InlineData(ProcessSignatureVerdict.Signed, null, ProcessSignatureIcon.Verified)]
    [InlineData(ProcessSignatureVerdict.Signed, false, ProcessSignatureIcon.Verified)]
    [InlineData(ProcessSignatureVerdict.Signed, true, ProcessSignatureIcon.Neutral)]
    [InlineData(ProcessSignatureVerdict.Unsigned, null, ProcessSignatureIcon.Unsigned)]
    [InlineData(ProcessSignatureVerdict.Unsigned, true, ProcessSignatureIcon.Unsigned)]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, null, ProcessSignatureIcon.NotConfirmed)]
    [InlineData(ProcessSignatureVerdict.NotConfirmed, true, ProcessSignatureIcon.NotConfirmed)]
    [InlineData(null, null, ProcessSignatureIcon.Neutral)]
    public void SignatureIcon_IsTheCheckOnlyForTheFileThatTheProcessRuns(
        ProcessSignatureVerdict? verdict, bool? runningFileNotConfirmed, ProcessSignatureIcon expected)
        => Assert.Equal(expected, ProcessInspectorNotices.IconFor(verdict is { } known ? SignatureOf(known, runningFileNotConfirmed) : null));

    private static RunnerInspectSignatureDto SignatureOf(ProcessSignatureVerdict verdict, bool? runningFileNotConfirmed) => new()
    {
        IsSigned = verdict == ProcessSignatureVerdict.Signed,
        Verified = verdict switch
        {
            ProcessSignatureVerdict.Signed => "Signed",
            ProcessSignatureVerdict.Unsigned => "Unsigned",
            _ => RevokedCertificate
        },
        RunningFileNotConfirmed = runningFileNotConfirmed
    };

    [Fact]
    public async Task SignatureCheckThatFailsOnARefresh_IsExplainedBesideTheEarlierVerdict()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        runner.Answer = call => WithSignature(call, new() { Status = "timeout", ErrorCode = "timeout", ErrorMessage = "sigcheck timed out after 15s." });

        await inspector.RefreshAsync();

        Assert.Equal(TabState.Error, inspector.SignatureState);
        Assert.Contains("took too long", inspector.GetNotice(Tab.Overview)!.Message);
        Assert.Equal("sigcheck timed out after 15s.", inspector.GetFailureDetail(Tab.Overview));
        Assert.True(inspector.Signature!.IsSigned);

        await runner.TickAsync();
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(TabState.Ready, inspector.SignatureState);
        Assert.Null(inspector.GetNotice(Tab.Overview));
        Assert.Null(inspector.GetFailureDetail(Tab.Overview));
    }

    [Theory]
    [InlineData("access_denied", false, Offer.RestartAsAdministrator)]
    [InlineData("access_denied", true, null)]
    [InlineData("missing_tool", true, Offer.OpenSettings)]
    [InlineData("kill_failed", true, null)]
    public async Task FailedEndProcess_IsExplainedInTheHeader_AndLeavesTheProcessInspectable(string errorCode, bool elevated, Offer? expected)
    {
        await using var runner = await InspectRunner.StartAsync(elevated);
        var inspector = runner.Inspector;
        runner.EndError = errorCode;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");

        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.False(result.Success);
        Assert.Equal(errorCode, result.ErrorCode);
        var notice = inspector.HeaderNotice!;
        Assert.Contains("end this process", notice.Message);
        Assert.Equal(expected, notice.Action);
        Assert.Equal(notice.Message, result.Message);
        if (elevated) AssertGivesNoElevationAdvice(notice);

        Assert.Equal(Session.Ready, inspector.State);
        Assert.True(inspector.CanKill);
        await inspector.SelectTabAsync(Tab.Dlls);
        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Equal(notice, inspector.HeaderNotice);

        await inspector.RefreshAsync();
        Assert.Null(inspector.HeaderNotice);
    }

    [Fact]
    public async Task LosingTheRunnerWhileEndingAProcess_SaysThatTheResultIsUnknown_AndLeavesTheSessionReady()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        var ending = runner.Hold("kill");
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var uiThread = new BusyUiThread();
        var kill = uiThread.Start(() => inspector.KillTargetAsync(killTree: false, confirmed: true));
        await ending.Arrived;
        Assert.True(inspector.IsKillInFlight);

        await runner.DisconnectAsync();
        AssertResultIsUnknown(inspector.HeaderNotice!.Message);

        await uiThread.ContinuationQueued;
        uiThread.CatchUp();
        var result = await kill.WaitAsync(Patience);
        Assert.Equal((false, "disconnected"), (result.Success, result.ErrorCode));
        AssertResultIsUnknown(result.Message);
        AssertResultIsUnknown(inspector.HeaderNotice!.Message);

        void AssertResultIsUnknown(string message)
        {
            Assert.False(inspector.IsKillInFlight);
            Assert.Equal(Session.Ready, inspector.State);
            Assert.Contains("lost its connection", message);
            Assert.Contains("can't tell whether this process ended. It may still close", message);
        }
    }

    [Fact]
    public async Task EndWhoseRequestBreaksOffWhileItIsSent_HasAnUnknownResult()
    {
        await using var runner = await InspectRunner.StartAsync();
        await runner.Inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        runner.EndError = "io_error";

        var result = await runner.Inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.Equal((false, "disconnected"), (result.Success, result.ErrorCode));
        Assert.Contains("can't tell whether this process ended", result.Message);
    }

    [Theory]
    [InlineData("close", null)]
    [InlineData("close", "access_denied")]
    [InlineData("leave the page", null)]
    [InlineData("inspect another process", null)]
    [InlineData("inspect another process", "access_denied")]
    [InlineData("inspect another process", "process_exited")]
    [InlineData("inspect another process", "protected_pid")]
    public async Task LeavingAProcessThatIsBeingEnded_StillReportsTheRealAnswer_AndLeavesTheNewSessionAlone(string how, string? endError)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        runner.EndError = endError;
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;

        if (how == "close") inspector.Close();
        else if (how == "leave the page") inspector.OnHostUnloaded();
        else await inspector.InspectAsync(SafeTargetPid2, 1u, "other");
        var after = SessionShown();
        int announcements = 0;
        inspector.StateChanged += (_, _) => announcements++;

        ending.Release();
        var result = await kill.WaitAsync(Patience);

        Assert.Equal(endError is null, result.Success);
        Assert.Equal(endError, result.ErrorCode);
        Assert.Contains($"demo (PID {SafeTargetPid})", result.Message);
        Assert.Equal(after, SessionShown());
        Assert.Equal(how == "inspect another process", inspector.CanKill);
        Assert.Equal(0, announcements);

        (Session, int?, ulong, string?, ProcessInspectorNotice?, bool) SessionShown() =>
            (inspector.State, inspector.TargetPid, inspector.CurrentSessionId, inspector.ErrorCode, inspector.HeaderNotice, inspector.IsProtectedProcess);
    }

    [Fact]
    public async Task InspectingAProcessAgainWhileItIsBeingEnded_KeepsTheEndInFlightAndReportsIt()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        var row = runner.Store.FindProcess(SafeTargetPid, 1u)!;
        await inspector.InspectAsync(row);
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;

        await inspector.InspectAsync(row).WaitAsync(Patience);

        Assert.True(inspector.IsKillInFlight);
        Assert.Equal("busy", (await inspector.KillTargetAsync(killTree: false, confirmed: true).WaitAsync(Patience)).ErrorCode);

        ending.Release();
        Assert.True((await kill.WaitAsync(Patience)).Success);
        Assert.Equal(Session.Exited, inspector.State);
    }

    [Fact]
    public async Task CallersCancellationToken_StopsTheWaitForAnEnd_AndNeverSaysThatTheProcessWasSpared()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var ending = runner.Hold("kill");
        using var caller = new CancellationTokenSource();
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true, caller.Token);
        await ending.Arrived;

        caller.Cancel();
        var result = await kill.WaitAsync(Patience);

        Assert.False(result.Success);
        Assert.Equal("session_cancelled", result.ErrorCode);
        Assert.Contains($"demo (PID {SafeTargetPid}) may still close", result.Message);
        Assert.True(inspector.CanKill);
    }

    [Theory]
    [InlineData("process_exited", Session.Exited, "process_exited", "already exited")]
    [InlineData("pid_reused", Session.Exited, "pid_reused", "now belongs to another process")]
    [InlineData("no_creation_time", Session.Ready, "not_confirmed", "could not confirm")]
    public async Task EndOfAProcessThatIsNotConfirmedOrAlreadyGone_HandlesResultAndSaysWhy(
        string scenario, Session expected, string errorCode, string says)
    {
        await using var runner = await InspectRunner.StartAsync(elevated: true);
        var inspector = runner.Inspector;
        if (scenario == "no_creation_time")
        {
            runner.Answer = call =>
            {
                var reply = InspectRunner.Alive(call);
                reply.CreationTime = null;
                return reply;
            };
        }
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        if (scenario != "no_creation_time") runner.EndError = scenario;

        var result = await inspector.KillTargetAsync(killTree: true, confirmed: true);

        Assert.Equal(scenario == "no_creation_time" ? 0 : 1, runner.Ends.Count);
        Assert.False(result.Success);
        Assert.Equal(errorCode, result.ErrorCode);
        Assert.Contains(says, result.Message);
        Assert.Equal(expected, inspector.State);
        Assert.False(inspector.IsKillInFlight);
        Assert.Equal(expected == Session.Ready, inspector.CanKill);
        Assert.Contains(expected == Session.Ready ? "ended nothing" : "no longer running", inspector.HeaderNotice!.Message);
        Assert.Equal(expected == Session.Ready ? TabState.Idle : TabState.Exited, inspector.DllsState);
    }

    [Theory]
    [InlineData(@"C:\Tools\demo.exe", true)]
    [InlineData(@"c:\TOOLS\Demo.EXE", false)]
    public async Task EndOfTheProcessThatWasOpened_SendsCreationTimeToTheRunnerOnceWithoutExtraInspect(string opened, bool killTree)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = WithImagePath(opened);
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(opened, inspector.ImagePath);
        int inspectCountBeforeKill = runner.Requests.Count;

        var result = await inspector.KillTargetAsync(killTree, confirmed: true);

        Assert.True(result.Success);
        Assert.Contains($"demo (PID {SafeTargetPid})", result.Message);
        Assert.Equal(((uint)SafeTargetPid, DemoCreationTime, killTree), Assert.Single(runner.Ends));
        Assert.Equal(inspectCountBeforeKill, runner.Requests.Count);
        Assert.Equal(Session.Exited, inspector.State);
    }

    [Fact]
    public async Task RefreshThatReadsAnotherCreationTimeOnThePid_EndsTheSessionWithoutSendingEnd()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        runner.Answer = WithIdentity(DemoFile, DemoFile, OtherCreationTime);
        await inspector.RefreshAsync();

        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.Equal("pid_reused", result.ErrorCode);
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Empty(runner.Ends);
    }

    [Fact]
    public async Task SecondEnd_IsRefusedWhileTheFirstIsInFlight()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;

        Assert.True(inspector.IsKillInFlight);
        Assert.False(inspector.CanKill);
        Assert.Equal("busy", (await inspector.KillTargetAsync(killTree: false, confirmed: true).WaitAsync(Patience)).ErrorCode);

        ending.Release();
        Assert.True((await kill.WaitAsync(Patience)).Success);
        Assert.Single(runner.Ends);
    }

    [Fact]
    public async Task TabReplyThatReportsTheExit_AlsoFinishesAnEndStillInFlight()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var (dlls, ending) = (runner.Hold("dlls"), runner.Hold("kill"));
        var load = inspector.SelectTabAsync(Tab.Dlls);
        await dlls.Arrived;
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;

        runner.Answer = InspectRunner.Exited;
        dlls.Release();
        await load.WaitAsync(Patience);
        Assert.Equal(Session.Exited, inspector.State);
        Assert.False(inspector.IsKillInFlight);

        ending.Release();
        Assert.True((await kill.WaitAsync(Patience)).Success);
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(TabState.Exited, inspector.DllsState);
    }

    [Theory]
    [InlineData("access_denied", Session.Ready, TabState.Ready)]
    [InlineData(null, Session.Exited, TabState.Exited)]
    public async Task TabSelectedWhileTheProcessIsBeingEnded_LoadsUnlessTheProcessGoes(string? endError, Session session, TabState tab)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        runner.EndError = endError;
        var (ending, dlls) = (runner.Hold("kill"), runner.Hold("dlls"));
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;

        var load = inspector.SelectTabAsync(Tab.Dlls);
        Assert.Equal(TabState.Loading, inspector.DllsState);
        Assert.True(inspector.IsKillInFlight);
        await dlls.Arrived;

        ending.Release();
        Assert.Equal(endError is null, (await kill.WaitAsync(Patience)).Success);
        dlls.Release();
        await load.WaitAsync(Patience);
        Assert.Equal(session, inspector.State);
        Assert.Equal(tab, inspector.DllsState);
        Assert.Equal(tab == TabState.Ready ? 2 : 0, inspector.Dlls.Count);
    }

    [Fact]
    public async Task RetryWhileTheProcessIsBeingEnded_ReloadsTheTabAndStillReportsTheEnd()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        runner.InspectError = "timeout";
        await inspector.SelectTabAsync(Tab.Handles);
        runner.InspectError = null;
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;
        Assert.Equal(Offer.Retry, inspector.GetNotice(Tab.Handles)!.Action);

        await inspector.RefreshAsync().WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.HandlesState);

        await inspector.SelectTabAsync(Tab.Overview);
        await inspector.RefreshAsync().WaitAsync(Patience);
        Assert.True(inspector.IsKillInFlight);

        ending.Release();
        Assert.True((await kill.WaitAsync(Patience)).Success);
        Assert.Equal(Session.Exited, inspector.State);
    }

    [Fact]
    public async Task RetryOnATabCancelledWhileTheProcessLoads_LoadsItWithTheProcess()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        var overview = runner.Hold("overview");
        var inspect = inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await overview.Arrived;
        await inspector.SelectTabAsync(Tab.Dlls);
        inspector.CancelTabLoad(Tab.Dlls);
        Assert.Equal(Offer.Retry, inspector.GetNotice(Tab.Dlls)!.Action);

        await inspector.RefreshAsync().WaitAsync(Patience);
        Assert.Equal(TabState.Loading, inspector.DllsState);

        overview.Release();
        await inspect.WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Single(runner.Requests, r => r.Facets.Contains("overview"));
    }

    [Theory]
    [InlineData("retarget")]
    [InlineData("close")]
    [InlineData("unload")]
    public async Task LeavingAProcess_StopsEveryRequestStillRunningForIt(string how)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        var (dlls, handles) = (runner.Hold("dlls"), runner.Hold("handles"));
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var loads = Task.WhenAll(inspector.EnsureTabLoadedAsync(Tab.Dlls), inspector.EnsureTabLoadedAsync(Tab.Handles));
        await Task.WhenAll(dlls.Arrived, handles.Arrived);
        ulong[] running = runner.Requests.Where(r => r.Facets[0] is "dlls" or "handles").Select(r => r.SessionId).ToArray();

        switch (how)
        {
            case "retarget": await inspector.InspectAsync(SafeTargetPid2, 1u, "other"); break;
            case "close": inspector.Close(); break;
            case "unload": inspector.OnHostUnloaded(); break;
        }
        await loads.WaitAsync(Patience);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.Equal(running.Order(), runner.Cancels.Order());
        Assert.Equal(TabState.Idle, inspector.DllsState);
        Assert.Equal(TabState.Idle, inspector.HandlesState);
        Assert.Empty(inspector.Dlls);
        ulong[] ids = runner.Requests.Select(r => r.SessionId).ToArray();
        Assert.Equal(ids.Distinct().Order(), ids);
    }

    [Theory]
    [InlineData(Tab.Dlls, "dlls")]
    [InlineData(Tab.Handles, "handles")]
    public async Task InspectingAnotherProcess_KeepsTheActiveTabAndLoadsItForTheNewTarget(Tab tab, string facet)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(Tab.Overview, inspector.ActiveTab);
        var activeTabStates = new ConcurrentQueue<TabState>();
        inspector.StateChanged += (_, _) => activeTabStates.Enqueue(inspector.GetTabState(inspector.ActiveTab));
        await inspector.SelectTabAsync(tab);

        await inspector.InspectAsync(SafeTargetPid2, 1u, "other");

        Assert.DoesNotContain(TabState.Idle, activeTabStates);
        Assert.Equal(tab, inspector.ActiveTab);
        Assert.Equal(TabState.Ready, inspector.GetTabState(tab));
        string shown = tab == Tab.Dlls ? inspector.Dlls[0].Path : inspector.Handles[0].Name;
        Assert.Equal(tab == Tab.Dlls ? OtherFile : $@"C:\Logs\{SafeTargetPid2}.log", shown);
        Assert.Contains(OtherFile, inspector.CommandLine);
        Assert.Equal(new[] { "overview", facet }, runner.Requests.Where(r => r.Pid == SafeTargetPid2).SelectMany(r => r.Facets));

        await inspector.SelectTabAsync(Tab.Overview);
        Assert.Equal(TabState.Ready, inspector.SignatureState);
        Assert.Contains($"{SafeTargetPid2}", inspector.Signature!.Publisher);
    }

    [Fact]
    public async Task TabSelectedWhileTheProcessIsStillLoading_LoadsOnceTheProcessIsReady()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        var overview = runner.Hold("overview");
        var inspect = inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await overview.Arrived;

        await inspector.SelectTabAsync(Tab.Dlls).WaitAsync(Patience);
        Assert.Equal(TabState.Loading, inspector.DllsState);
        Assert.Single(runner.Requests);

        overview.Release();
        await inspect.WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Equal(TabState.Ready, inspector.SignatureState);
        Assert.Equal(new[] { "overview", "signature", "dlls" }, runner.Requests.SelectMany(r => r.Facets));
    }

    [Fact]
    public async Task ActiveTab_SettlesWithTheSession_WhenTheNewTargetCannotBeInspected()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Handles);
        runner.Answer = call =>
        {
            var reply = WithImagePath(null)(call);
            reply.ProcessState = "access_denied";
            reply.Restriction = "kernel";
            return reply;
        };
        int before = runner.Requests.Count;

        await inspector.InspectAsync(4, 1u, "System");

        Assert.Equal(Tab.Handles, inspector.ActiveTab);
        Assert.Equal(TabState.AccessDenied, inspector.HandlesState);
        Assert.Empty(inspector.Handles);
        Assert.Contains("kernel", inspector.HandlesStatusMessage);
        Assert.Equal(before + 1, runner.Requests.Count);
    }

    [Fact]
    public async Task ClosingTheDrawer_ReturnsToOverview()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Handles);

        inspector.Close();

        Assert.Equal(Tab.Overview, inspector.ActiveTab);
    }

    [Theory]
    [InlineData(Tab.Overview)]
    [InlineData(Tab.Dlls)]
    [InlineData(Tab.Handles)]
    public async Task RefreshThatFindsTheProcessGone_MarksItExitedAndKeepsEverythingCaptured(Tab activeTab)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.SelectTabAsync(activeTab);
        string captured = CapturedData(inspector);
        runner.Answer = InspectRunner.Exited;

        await inspector.RefreshAsync();

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(captured, CapturedData(inspector));
        Assert.Contains("no longer running", inspector.HeaderNotice!.Message);
        Assert.Null(inspector.GetNotice(activeTab));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshingAnExitedProcess_KeepsEverythingAndAsksTheRunnerNothing(bool byOpeningItsRowAgain)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        var row = runner.Store.FindProcess(SafeTargetPid, 1u)!;
        string captured = CapturedData(inspector);
        await runner.TickAsync();
        Assert.Equal(Session.Exited, inspector.State);
        int requests = runner.Requests.Count;

        await (byOpeningItsRowAgain ? inspector.InspectAsync(row) : inspector.RefreshAsync());
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(captured, CapturedData(inspector));
        Assert.Equal(requests, runner.Requests.Count);
    }

    [Theory]
    [InlineData(1u, Session.Exited)]
    [InlineData(0u, Session.Ready)]
    public async Task ExitedProcessOpenedByPidAgain_StaysOnlyWhileTheTableListsThatGeneration(uint generation, Session expected)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        await inspector.InspectAsync(SafeTargetPid, generation, "demo");
        await inspector.EnsureTabLoadedAsync(Tab.Dlls);
        runner.Answer = InspectRunner.Exited;
        await inspector.RefreshAsync();
        Assert.Equal(Session.Exited, inspector.State);

        runner.Answer = InspectRunner.Alive;
        await inspector.InspectAsync(SafeTargetPid, generation, "demo");

        Assert.Equal(expected, inspector.State);
        Assert.Equal(expected == Session.Exited ? 2 : 0, inspector.Dlls.Count);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task NewProcessOnARecycledPidAndGeneration_StartsCleanAndNeverMixesWithTheExitedOne(bool openedByPid, bool isListed)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        string captured = CapturedData(inspector);
        await runner.TickAsync();
        if (isListed) await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 9999));

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(1024, inspector.LiveRow?.PrivateKb);
        Assert.Equal(captured, CapturedData(inspector));

        runner.Answer = WithImagePath(@"C:\Newer\demo.exe");
        await (openedByPid
            ? inspector.InspectAsync(SafeTargetPid, 1u, "demo")
            : inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!));

        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(isListed ? 9999L : null, inspector.LiveRow?.PrivateKb);
        Assert.Equal(@"C:\Newer\demo.exe", inspector.ImagePath);
        Assert.Equal(TabState.Idle, inspector.DllsState);
        Assert.Empty(inspector.Dlls);
        Assert.Empty(inspector.Handles);
        Assert.Equal(0, inspector.HandlesTotalCount);

        if (!isListed) return;
        await runner.TickAsync();
        Assert.Equal(Session.Exited, inspector.State);
    }

    [Fact]
    public async Task RefreshOfARunningProcess_ReloadsOnlyTheActiveTabAndShowsTheOldRowsMeanwhile()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.SelectTabAsync(Tab.Dlls);
        int requests = runner.Requests.Count;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            reply.Dlls!.Rows.RemoveAt(1);
            reply.Dlls.TotalCount = 1;
            return reply;
        };
        var dlls = runner.Hold("dlls");

        var refresh = inspector.RefreshAsync();
        await dlls.Arrived;
        Assert.Equal(TabState.Loading, inspector.DllsState);
        Assert.Equal(2, inspector.Dlls.Count);

        dlls.Release();
        await refresh.WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Single(inspector.Dlls);
        Assert.Equal(1, inspector.DllsTotalCount);
        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Single(inspector.Handles);
        Assert.Equal(new[] { "dlls" }, runner.Requests.Skip(requests).SelectMany(r => r.Facets));
    }

    [Theory]
    [InlineData(Tab.Dlls)]
    [InlineData(Tab.Handles)]
    public async Task LoadingRows_ReplacesThemInOneReset_SoAFilteredTableRebuildsOnce(Tab tab)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        int rows = 3;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            if (reply.Dlls is not null) reply.Dlls.Rows = Enumerable.Range(1, rows).Select(n => new RunnerInspectDllRowDto { Path = $"row{n}" }).ToList();
            if (reply.Handles is not null) reply.Handles.Rows = Enumerable.Range(1, rows).Select(n => new RunnerInspectHandleRowDto { Name = $"row{n}" }).ToList();
            return reply;
        };
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var changes = new List<(NotifyCollectionChangedAction Action, string Rows)>();
        var properties = new List<string?>();
        INotifyCollectionChanged table = tab == Tab.Dlls ? inspector.Dlls : inspector.Handles;
        table.CollectionChanged += (_, e) => changes.Add((e.Action, Shown(inspector, tab)));
        ((INotifyPropertyChanged)table).PropertyChanged += (_, e) => properties.Add(e.PropertyName);

        await inspector.SelectTabAsync(tab);
        Assert.Equal((NotifyCollectionChangedAction.Reset, "row1|row2|row3"), Assert.Single(changes));
        Assert.Equal(new[] { "Count", "Item[]" }, properties);

        changes.Clear();
        rows = 2;
        await inspector.RefreshAsync();
        Assert.Equal((NotifyCollectionChangedAction.Reset, "row1|row2"), Assert.Single(changes));

        changes.Clear();
        inspector.Close();
        Assert.Equal((NotifyCollectionChangedAction.Reset, string.Empty), Assert.Single(changes));
    }

    [Theory]
    [InlineData(Tab.Overview, Tab.Dlls)]
    [InlineData(Tab.Overview, Tab.Handles)]
    [InlineData(Tab.Dlls, Tab.Handles)]
    [InlineData(Tab.Handles, Tab.Dlls)]
    [InlineData(Tab.Handles, Tab.Overview)]
    public async Task TabTheUserOpensAfterARefresh_IsReadAgainOnce_AndShowsWhatItHadUntilThen(Tab refreshed, Tab opened)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.SelectTabAsync(refreshed);
        string before = Shown(inspector, opened);
        runner.Answer = LaterReply;
        await inspector.RefreshAsync();
        Assert.Equal(before, Shown(inspector, opened));
        string facet = Facet(opened);
        int requests = runner.Requests.Count;
        var held = runner.Hold(facet);

        var load = inspector.SelectTabAsync(opened);
        Assert.Equal(TabState.Loading, inspector.GetTabState(opened));
        await held.Arrived;
        Assert.Equal(before, Shown(inspector, opened));

        held.Release();
        await load.WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.GetTabState(opened));
        Assert.Contains("later", Shown(inspector, opened));

        await inspector.SelectTabAsync(refreshed);
        await inspector.SelectTabAsync(opened);
        Assert.Equal(new[] { facet }, runner.Requests.Skip(requests).SelectMany(r => r.Facets));
    }

    [Fact]
    public async Task OldTabWhoseReloadIsCancelled_IsReadAgainOnTheNextVisit()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        runner.Answer = LaterReply;
        await inspector.RefreshAsync();
        string before = Shown(inspector, Tab.Dlls);
        var dlls = runner.Hold("dlls");
        var load = inspector.SelectTabAsync(Tab.Dlls);
        Assert.Equal(TabState.Loading, inspector.DllsState);
        await dlls.Arrived;
        inspector.CancelTabLoad(Tab.Dlls);
        await load.WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.DllsState);
        Assert.Equal(before, Shown(inspector, Tab.Dlls));

        dlls.Release();
        await inspector.SelectTabAsync(Tab.Overview);
        await inspector.SelectTabAsync(Tab.Dlls);

        Assert.Contains("later", Shown(inspector, Tab.Dlls));
    }

    [Fact]
    public async Task OldTabOfAProcessThatExitedSince_KeepsItsRowsAndIsNotAskedFor()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.RefreshAsync();
        string before = Shown(inspector, Tab.Handles);
        await runner.TickAsync();
        int requests = runner.Requests.Count;

        await inspector.SelectTabAsync(Tab.Handles).WaitAsync(Patience);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Equal(before, Shown(inspector, Tab.Handles));
        Assert.Equal(requests, runner.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TabLoadThatFails_KeepsTheTechnicalDetailUntilTheTabLoads(bool isWholeRequest)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        if (isWholeRequest) runner.InspectError = "timeout";
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            reply.Dlls = new() { Status = "timeout", ErrorCode = "timeout", ErrorMessage = "monitor.inspect failed" };
            return reply;
        };

        await inspector.SelectTabAsync(Tab.Dlls);
        Assert.Equal("monitor.inspect failed", inspector.GetFailureDetail(Tab.Dlls));
        Assert.DoesNotContain("monitor.inspect", inspector.GetNotice(Tab.Dlls)!.Message);
        Assert.Null(inspector.GetFailureDetail(Tab.Handles));

        runner.InspectError = null;
        runner.Answer = InspectRunner.Alive;
        await inspector.RefreshAsync();
        Assert.Null(inspector.GetFailureDetail(Tab.Dlls));
    }

    [Fact]
    public async Task RefreshThatFails_ReportsItAndKeepsTheRowsAlreadyRead()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.SelectTabAsync(Tab.Handles);
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            reply.Handles = new RunnerInspectHandlesDto { Status = "timeout", ErrorCode = "timeout" };
            return reply;
        };

        await inspector.RefreshAsync();

        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(TabState.Error, inspector.HandlesState);
        Assert.Equal(Offer.Retry, inspector.GetNotice(Tab.Handles)!.Action);
        Assert.Single(inspector.Handles);

        await runner.TickAsync();
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal(TabState.Ready, inspector.HandlesState);
        Assert.Equal(1, inspector.HandlesTotalCount);
    }

    [Theory]
    [InlineData(Tab.Dlls, Tab.Handles)]
    [InlineData(Tab.Handles, Tab.Dlls)]
    public async Task CancellingATabLoad_StopsItOnTheRunnerAndLeavesTheOtherTabAndOverviewAlone(Tab cancelled, Tab other)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        string facet = cancelled.ToString().ToLowerInvariant();
        var (stopped, running) = (runner.Hold(facet), runner.Hold(other.ToString().ToLowerInvariant()));
        var stoppedLoad = inspector.SelectTabAsync(cancelled);
        var otherLoad = inspector.EnsureTabLoadedAsync(other);
        await Task.WhenAll(stopped.Arrived, running.Arrived);

        inspector.CancelTabLoad(cancelled);
        await stoppedLoad.WaitAsync(Patience);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.DoesNotContain(App.RecordedUiErrors, line => line.Contains($"monitor.inspect {facet} failed (session_cancelled)"));
        Assert.Equal(TabState.Cancelled, inspector.GetTabState(cancelled));
        Assert.Equal(Offer.Retry, inspector.GetNotice(cancelled)!.Action);
        Assert.Equal(runner.Requests.Single(r => r.Facets.Contains(facet)).SessionId, Assert.Single(runner.Cancels));
        Assert.Equal(Session.Ready, inspector.State);
        Assert.NotNull(inspector.ImagePath);
        Assert.Equal(TabState.Ready, inspector.SignatureState);

        running.Release();
        await otherLoad.WaitAsync(Patience);
        Assert.Equal(TabState.Ready, inspector.GetTabState(other));
        Assert.Equal(TabState.Cancelled, inspector.GetTabState(cancelled));

        stopped.Release();
        await inspector.RefreshAsync();
        Assert.Equal(TabState.Ready, inspector.GetTabState(cancelled));
    }

    [Fact]
    public async Task ReplyThatArrivedBeforeTheCancel_IsStillDropped()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var dlls = runner.Hold("dlls");
        var uiThread = new BusyUiThread();
        var load = uiThread.Start(() => inspector.EnsureTabLoadedAsync(Tab.Dlls));
        dlls.Release();
        await uiThread.ContinuationQueued;

        inspector.CancelTabLoad(Tab.Dlls);
        uiThread.CatchUp();
        await load.WaitAsync(Patience);

        Assert.Equal(TabState.Cancelled, inspector.DllsState);
        Assert.Empty(inspector.Dlls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplyThatArrivesAfterDispose_IsDroppedAndAnnouncedToNobody(bool isDisposed)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var dlls = runner.Hold("dlls");
        var uiThread = new BusyUiThread();
        var load = uiThread.Start(() => inspector.EnsureTabLoadedAsync(Tab.Dlls));
        dlls.Release();
        await uiThread.ContinuationQueued;
        int raised = 0;
        inspector.StateChanged += (_, _) => raised++;

        if (isDisposed) inspector.Dispose();
        uiThread.CatchUp();
        await load.WaitAsync(Patience);
        if (isDisposed) inspector.CancelTabLoad(Tab.Dlls);

        Assert.Equal(isDisposed ? 0 : 1, raised);
        Assert.Equal(isDisposed ? 0 : 2, inspector.Dlls.Count);
    }

    [Fact]
    public async Task DisposeDuringALoad_StopsItOnTheRunner()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var handles = runner.Hold("handles");
        var load = inspector.EnsureTabLoadedAsync(Tab.Handles);
        await handles.Arrived;

        inspector.Dispose();
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.Equal(runner.Requests.Last().SessionId, Assert.Single(runner.Cancels));
        await load.WaitAsync(Patience);
    }

    [Fact]
    public async Task CancellingARefresh_BringsBackTheRowsThatWereThere()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.SelectTabAsync(Tab.Handles);
        string captured = CapturedData(inspector);
        var handles = runner.Hold("handles");
        var refresh = inspector.RefreshAsync();
        await handles.Arrived;
        Assert.Equal(TabState.Loading, inspector.HandlesState);

        inspector.CancelTabLoad(Tab.Handles);
        await refresh.WaitAsync(Patience);

        Assert.Equal(captured, CapturedData(inspector));
        Assert.Null(inspector.GetNotice(Tab.Handles));
    }

    [Fact]
    public async Task CancellingATabThatStillWaitsForTheProcess_DoesNotStopTheOverview()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Handles);
        var overview = runner.Hold("overview");
        var inspect = inspector.InspectAsync(SafeTargetPid2, 1u, "other");
        await overview.Arrived;
        Assert.Equal(TabState.Loading, inspector.HandlesState);

        inspector.CancelTabLoad(Tab.Handles);
        overview.Release();
        await inspect.WaitAsync(Patience);

        Assert.Empty(runner.Cancels);
        Assert.Equal(Session.Ready, inspector.State);
        Assert.Contains(OtherFile, inspector.CommandLine);
        Assert.Equal(TabState.Cancelled, inspector.HandlesState);
        Assert.Equal(new[] { "overview" }, runner.Requests.Where(r => r.Pid == SafeTargetPid2).SelectMany(r => r.Facets));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingTheSignatureCheck_StopsItForGood_AndKeepsTheProcessDetails(bool beforeTheProcessIsRead)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        var (overview, signature) = (runner.Hold("overview"), runner.Hold("signature"));
        var inspect = inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await overview.Arrived;
        if (beforeTheProcessIsRead) inspector.CancelTabLoad(Tab.Overview);
        overview.Release();
        if (!beforeTheProcessIsRead)
        {
            await signature.Arrived;
            Assert.Equal(Session.Ready, inspector.State);
            Assert.True(inspector.CanKill);
            Assert.EndsWith("--serve", inspector.CommandLine);
            inspector.CancelTabLoad(Tab.Overview);
        }
        signature.Release();
        await inspect.WaitAsync(Patience);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.Equal(TabState.Cancelled, inspector.SignatureState);
        Assert.Null(inspector.Signature);
        Assert.Equal(Offer.Retry, inspector.GetNotice(Tab.Overview)!.Action);
        Assert.Equal(Session.Ready, inspector.State);
        Assert.EndsWith("--serve", inspector.CommandLine);
        Assert.Equal(runner.Requests.Where(r => r.Facets.Contains("signature")).Select(r => r.SessionId), runner.Cancels);

        await inspector.EnsureTabLoadedAsync(Tab.Overview, forceRefresh: true);
        Assert.Equal(TabState.Ready, inspector.SignatureState);
    }

    [Fact]
    public async Task CallersCancellationToken_StopsTheLoadLikeTheUserDoes()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        var dlls = runner.Hold("dlls");
        using var caller = new CancellationTokenSource();
        var load = inspector.EnsureTabLoadedAsync(Tab.Dlls, ct: caller.Token);
        await dlls.Arrived;

        caller.Cancel();
        await load.WaitAsync(Patience);
        await MockRunnerPipeServer.FlushEventsBarrierAsync(runner.Client);

        Assert.Equal(TabState.Cancelled, inspector.DllsState);
        Assert.Single(runner.Cancels);
    }

    [Fact]
    public async Task EndTreePreview_ListsTheTargetAndEveryRunningDescendantAndNothingElse()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        RunnerProcessRowDto[] tree =
        [
            Row(100, "shell"),
            Row(300, "grandchild", parentPid: 200),
            Row(200, "child", parentPid: SafeTargetPid),
            Row(SafeTargetPid, "demo", parentPid: 100),
            Row(400, "sibling", parentPid: 100),
            Row(500, "unrelated")
        ];
        await runner.TickAsync(tree);
        Assert.Empty(inspector.GetEndTreePreview());
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);

        Assert.Equal(
            new ProcessTreeEntry[] { new("demo", SafeTargetPid), new("child", 200), new("grandchild", 300) },
            inspector.GetEndTreePreview());

        await runner.TickAsync(tree.Where(r => r.Pid != 300).ToArray());
        Assert.Equal(new[] { SafeTargetPid, 200 }, inspector.GetEndTreePreview().Select(e => e.Pid));

        await runner.TickAsync(tree.Where(r => r.Pid != SafeTargetPid).ToArray());
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Empty(inspector.GetEndTreePreview());
    }

    [Fact]
    public async Task EndTreePreview_LeavesOutAProcessThatIsOlderThanItsSupposedParent()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(
            Row(SafeTargetPid, "demo", elapsedSeconds: 60),
            Row(200, "child", parentPid: SafeTargetPid, elapsedSeconds: 30),
            Row(201, "startedTogether", parentPid: SafeTargetPid, elapsedSeconds: 60.4),
            Row(300, "olderThanChild", parentPid: 200, elapsedSeconds: 45),
            Row(400, "olderThanTarget", parentPid: SafeTargetPid, elapsedSeconds: 7200),
            Row(401, "childOfOlder", parentPid: 400, elapsedSeconds: 10),
            Row(UiPid, "SysHub.UI", parentPid: SafeTargetPid, elapsedSeconds: 3600));
        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);

        Assert.Equal(new[] { 200, 201, SafeTargetPid }, inspector.GetEndTreePreview().Select(e => e.Pid).Order());
        Assert.False(inspector.DescribeEndTree().IsRefused);
    }

    [Fact]
    public async Task EndTreePreview_MarksEveryProcessThatSysHubNeverEnds()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        int runnerPid = (int)runner.Client.RunnerPid;
        await runner.TickAsync(
            Row(4, "System"),
            Row(300, "smss", parentPid: 4),
            Row(SafeTargetPid, "demo"),
            Row(200, "notepad", parentPid: SafeTargetPid),
            Row(runnerPid, "SysHub", parentPid: SafeTargetPid),
            Row(UiPid, "SysHub.UI", parentPid: runnerPid));

        await inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        Assert.Equal(4, inspector.GetEndTreePreview().Count);
        Assert.Equal(
            new[] { "SysHub", "SysHub.UI" },
            inspector.GetEndTreePreview().Where(e => e.IsProtected).Select(e => e.Name).Order());

        runner.Answer = WithImagePath(null);
        await inspector.InspectAsync(runner.Store.FindProcess(4, 1u)!);
        Assert.Equal(
            new[] { ("System", true), ("smss", false) },
            inspector.GetEndTreePreview().Select(e => (e.Name, e.IsProtected)));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(3, true)]
    [InlineData(10, true)]
    [InlineData(11, true)]
    [InlineData(1234, false)]
    public void EndTreeConfirmation_ListsWhatWasLastSeen_AndNeverDeniesOtherChildren(int count, bool isListUpdating)
    {
        var tree = Enumerable.Range(1, count).Select(n => new ProcessTreeEntry($"app{n}", 100 + n)).ToList();

        var (body, isRefused) = EndTreeConfirmation.For(tree, isListUpdating);

        Assert.False(isRefused);
        Assert.DoesNotMatch(@"(?i)\b(no|not have|none|zero|0|without|only)\b[^.\n]*\b(child|other process)", body);
        Assert.Contains("ends every child process too, including any that started after SysHub last read the process list", body);
        Assert.Contains("Unsaved data will be lost", body);
        Assert.Equal(!isListUpdating, body.Contains("may be out of date"));
        Assert.DoesNotContain("refuse", body);

        var expected = Enumerable.Range(1, Math.Min(count, 10)).Select(n => $"app{n} (PID {100 + n})").ToList();
        if (count > 10) expected.Add(count == 11 ? "and 1 more" : $"and {1224:N0} more");
        Assert.Equal(expected, body.Split('\n').SkipWhile(line => line != "SysHub last saw:").Skip(1));
    }

    [Fact]
    public void EndTreeConfirmation_IsRefused_AndNamesEveryProcessThatSysHubNeverEnds()
    {
        var tree = Enumerable.Range(1, 12).Select(n => new ProcessTreeEntry($"app{n}", 100 + n) { IsProtected = n is 2 or 12 }).ToList();

        var (body, isRefused) = EndTreeConfirmation.For(tree, isListUpdating: true);

        Assert.True(isRefused);
        string refusal = Assert.Single(body.Split('\n'), line => line.Contains("SysHub will refuse to end this tree"));
        Assert.Contains("app2 (PID 102)", refusal);
        Assert.Contains("app12 (PID 112)", refusal);
        Assert.DoesNotContain("app3", refusal);
        Assert.DoesNotContain("Ending this tree", body);
        Assert.DoesNotContain("will be lost", body);
    }

    [Fact]
    public async Task DescribeEndTree_SaysThatTheListMayBeOld_UnlessTheProcessListIsUpdating()
    {
        await using var runner = await InspectRunner.StartAsync();
        var (inspector, store) = (runner.Inspector, runner.Store);
        await runner.TickAsync(Row(SafeTargetPid, "demo"), Row(200, "child", parentPid: SafeTargetPid), Row(UiPid, "SysHub.UI", parentPid: 200));
        await inspector.InspectAsync(store.FindProcess(SafeTargetPid, 1u)!);

        Assert.True(MayBeOld());
        store.Attach();
        Assert.False(MayBeOld());
        Assert.EndsWith($"demo (PID {SafeTargetPid})\nchild (PID 200)\nSysHub.UI (PID {UiPid})", inspector.DescribeEndTree().Body);
        Assert.True(inspector.DescribeEndTree().IsRefused);

        Assert.True(await store.SetPausedAsync(true));
        Assert.True(MayBeOld());
        Assert.True(await store.SetPausedAsync(false));
        Assert.False(MayBeOld());

        Assert.True(await store.SetActiveSectionAsync(MonitorSection.Connections));
        Assert.True(MayBeOld());

        bool MayBeOld() => inspector.DescribeEndTree().Body.Contains("may be out of date");
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("show Connections")]
    public async Task FiguresThatStopUpdating_AreCalledTheLastOnesRead_UntilTheyUpdateAgain(string how)
    {
        await using var runner = await InspectRunner.StartAsync();
        var (inspector, store) = (runner.Inspector, runner.Store);
        store.Attach();
        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 2048));
        await inspector.InspectAsync(store.FindProcess(SafeTargetPid, 1u)!);
        Assert.True(inspector.IsWatchingProcesses);
        Assert.Null(inspector.NotWatchingText);
        var announced = new List<bool>();
        inspector.StateChanged += (_, _) => announced.Add(inspector.IsWatchingProcesses);

        Assert.True(how == "pause" ? await store.SetPausedAsync(true) : await store.SetActiveSectionAsync(MonitorSection.Connections));
        Assert.Equal(new[] { false }, announced);
        for (int i = 0; i < 2; i++)
        {
            await (how == "pause"
                ? runner.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent { Section = "processes", State = "paused" })
                : runner.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent()));
        }

        Assert.Equal(new[] { false }, announced);
        Assert.Contains("not watching this process", inspector.NotWatchingText);
        Assert.Contains("the last ones it read", inspector.NotWatchingText);
        Assert.Equal(2048, inspector.LiveRow!.PrivateKb);
        Assert.True(inspector.CanKill);

        Assert.True(how == "pause" ? await store.SetPausedAsync(false) : await store.SetActiveSectionAsync(MonitorSection.Processes));
        Assert.Equal(new[] { false, true }, announced);
        await runner.TickAsync(Row(SafeTargetPid, "demo", privateKb: 2048));

        Assert.Equal(new[] { false, true }, announced);
        Assert.Null(inspector.NotWatchingText);
    }

    [Fact]
    public async Task ProcessThatWasNeverSampled_IsNotSaidToHaveFigures_AndAnExitedOneIsNotSaidToBeUnwatched()
    {
        await using var runner = await InspectRunner.StartAsync();
        var (inspector, store) = (runner.Inspector, runner.Store);
        store.Attach();
        Assert.True(await store.SetActiveSectionAsync(MonitorSection.Connections));
        Assert.Null(inspector.NotWatchingText);

        await inspector.InspectAsync(SafeTargetPid, 0u, "demo.exe");

        Assert.Null(inspector.LiveRow);
        Assert.Contains("not watching this process", inspector.NotWatchingText);
        Assert.Contains("no live figures", inspector.NotWatchingText);
        Assert.DoesNotContain("last ones", inspector.NotWatchingText);

        runner.Answer = InspectRunner.Exited;
        await inspector.RefreshAsync();
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Null(inspector.NotWatchingText);
    }

    [Fact]
    public async Task EndTreePreview_WithAParentCycle_ListsEachProcessOnce()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await runner.TickAsync(Row(SafeTargetPid, "demo"), Row(200, "child", parentPid: SafeTargetPid));
        var target = runner.Store.FindProcess(SafeTargetPid, 1u)!;
        target.Update("demo", parentPid: 200, 0, 8, 1, 1, 1024, null, null, 0, "0:00:00.000");
        await inspector.InspectAsync(target);

        var preview = await Task.Run(inspector.GetEndTreePreview).WaitAsync(Patience);

        Assert.Equal(new[] { SafeTargetPid, 200 }, preview.Select(e => e.Pid));
    }

    [Theory]
    [InlineData(Tab.Overview)]
    [InlineData(Tab.Dlls)]
    public async Task RetryAfterAFailedInspection_LoadsTheProcessAndTheActiveTab(Tab activeTab)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.InspectError = "timeout";
        await inspector.SelectTabAsync(activeTab);
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(Session.Error, inspector.State);
        Assert.Equal(Offer.Retry, inspector.HeaderNotice!.Action);
        Assert.Equal(TabState.Error, inspector.DllsState);
        Assert.Equal(TabState.Error, inspector.HandlesState);

        runner.InspectError = null;
        await inspector.RefreshAsync();

        Assert.Equal(Session.Ready, inspector.State);
        Assert.Null(inspector.HeaderNotice);
        Assert.Equal(TabState.Ready, inspector.GetTabState(activeTab));
        Assert.Equal(TabState.Idle, inspector.HandlesState);
    }

    [Theory]
    [InlineData(100, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 1)]
    public async Task ReplyThatEchoesAnotherRequest_IsNotAppliedAndCanBeRetried(int sessionIdOffset, int pidOffset, int generationOffset)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = call => InspectRunner.Alive(call with
        {
            SessionId = call.SessionId + (ulong)sessionIdOffset,
            Pid = call.Pid + (uint)pidOffset,
            Gen = call.Gen + (uint)generationOffset
        });

        await inspector.InspectAsync(SafeTargetPid, 1u, "demo").WaitAsync(Patience);

        Assert.Equal(Session.Error, inspector.State);
        Assert.Null(inspector.ImagePath);
        Assert.Null(inspector.Signature);
        Assert.Equal(Offer.Retry, inspector.HeaderNotice!.Action);

        runner.Answer = InspectRunner.Alive;
        await inspector.RefreshAsync();
        Assert.Equal(Session.Ready, inspector.State);
        Assert.NotNull(inspector.ImagePath);
    }

    [Theory]
    [InlineData("demo.exe --from-windows", "demo.exe --from-windows")]
    [InlineData(null, "demo.exe --reprinted")]
    public async Task CommandLineFromTheDllsTab_OnlyFillsAGap(string? fromWindows, string expected)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = call =>
        {
            var reply = InspectRunner.Alive(call);
            if (reply.Overview is not null) reply.Overview.CommandLine = fromWindows;
            if (reply.Dlls is not null) reply.Dlls.CommandLine = "demo.exe --reprinted";
            return reply;
        };
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(fromWindows, inspector.CommandLineInfo.Text);

        await inspector.SelectTabAsync(Tab.Dlls);

        Assert.Equal(expected, inspector.CommandLineInfo.Text);
    }

    [Fact]
    public async Task ProcessThatBecomesInaccessible_DeniesTheSessionAndKeepsWhatWasRead()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await LoadEveryTabAsync(runner);
        await inspector.SelectTabAsync(Tab.Dlls);
        string captured = CapturedData(inspector);
        runner.Answer = call =>
        {
            var reply = InspectRunner.Exited(call);
            reply.ProcessState = "access_denied";
            reply.Restriction = "elevation_required";
            return reply;
        };

        await inspector.RefreshAsync();

        Assert.Equal(Session.AccessDenied, inspector.State);
        Assert.Equal(Limit.ElevationRequired, inspector.Restriction);
        Assert.Equal(Offer.RestartAsAdministrator, inspector.HeaderNotice!.Action);
        Assert.Equal(captured, CapturedData(inspector));

        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);
        Assert.Equal((false, $"{inspector.HeaderNotice.Message} SysHub ended nothing."), (result.Success, result.Message));
        Assert.Empty(runner.Ends);
    }

    private const string WordFile = @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE";

    private static async Task AssertEndSendsNothingAsync(InspectRunner runner)
    {
        var result = await runner.Inspector.KillTargetAsync(killTree: false, confirmed: true);
        Assert.True(runner.Ends.IsEmpty, $"monitor.kill was sent. The user reads: \"{result.Message}\"");
    }

    private static async Task<(InspectRunner Runner, ProcessInspectorService Inspector)> OpenDemoAsync()
    {
        var runner = await InspectRunner.StartAsync();
        runner.Answer = WithImagePath(DemoFile);
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        await runner.Inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        return (runner, runner.Inspector);
    }

    [Fact]
    public async Task PausedListShowsNotepad_ButWordHasItsPid_AndEndSparesWord()
    {
        await using var runner = await InspectRunner.StartAsync();
        runner.Store.Attach();
        await runner.TickAsync(Row(SafeTargetPid, "notepad"));
        Assert.True(await runner.Store.SetPausedAsync(true));
        await runner.TickAsync(Row(SafeTargetPid, "WINWORD", gen: 2));
        runner.Answer = WithImagePath(WordFile);

        await runner.Inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);

        Assert.Equal(Session.Exited, runner.Inspector.State);
        Assert.Null(runner.Inspector.ImagePath);
        Assert.Null(runner.Inspector.CommandLine);
        await AssertEndSendsNothingAsync(runner);
    }

    [Theory]
    [InlineData("old connection row", 0u, WordFile)]
    [InlineData("process list names WINWORD on the PID", 0u, null)]
    public async Task SessionNamedNotepad_ButWordHasItsPid_AndEndSparesWord(string how, uint generation, string? path)
    {
        await using var runner = await InspectRunner.StartAsync();
        runner.Answer = WithImagePath(path);
        await runner.Inspector.InspectAsync(SafeTargetPid, generation, "notepad.exe");
        if (how.StartsWith("process list")) await runner.TickAsync(Row(SafeTargetPid, "WINWORD"));

        await AssertEndSendsNothingAsync(runner);
        Assert.Equal(Session.Exited, runner.Inspector.State);
    }

    [Theory]
    [InlineData("??", "C:\\Tools\\\u5FAE\u4FE1.exe", "C:\\Tools\\\u5FAE\u4FE1.exe")]
    [InlineData("", DemoFile, DemoFile)]
    [InlineData("demo", DemoFile, RenamedDemoFile)]
    public async Task NonAsciiEmptyOrRenamedProcess_WithCreationTime_CanBeEnded(string name, string startPath, string imagePath)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = WithPaths(startPath, imagePath);
        await inspector.InspectAsync(SafeTargetPid, 1u, name);
        await inspector.SelectTabAsync(Tab.Dlls);
        Assert.True(inspector is { State: Session.Ready, DllsState: TabState.Ready });

        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.True(result.Success);
        Assert.Equal(((uint)SafeTargetPid, DemoCreationTime, false), Assert.Single(runner.Ends));
    }

    [Fact]
    public async Task ProcessWithoutCreationTime_IsInspectedButNeverEnded()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        runner.Answer = WithIdentity(DemoFile, DemoFile, null);
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        await inspector.SelectTabAsync(Tab.Dlls);
        Assert.True(inspector is { State: Session.Ready, DllsState: TabState.Ready });

        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.Empty(runner.Ends);
        Assert.Equal("not_confirmed", result.ErrorCode);
        Assert.Contains("ended nothing", result.Message);
        Assert.Equal(Session.Ready, inspector.State);
    }

    [Fact]
    public async Task RefreshThatReadsAnotherProgramOnThePid_ShowsNothingOfThatProgram()
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        string? commandLine = inspector.CommandLine;
        runner.Answer = call =>
        {
            var reply = WithIdentity(WordFile, WordFile, OtherCreationTime)(call);
            if (reply.Overview is not null) reply.Overview.CommandLine = $"\"{WordFile}\" letter.docx";
            return reply;
        };

        await inspector.RefreshAsync();

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Equal((DemoFile, commandLine), (inspector.ImagePath, inspector.CommandLine));
    }

    [Theory]
    [InlineData("demo", "demo.exe", true)]
    [InlineData("DEMO.EXE", "demo.exe", true)]
    [InlineData("setup.tmp", "setup.tmp", true)]
    [InlineData("svchost.exe", "svchost.exe.exe", true)]
    [InlineData("svchost.exe.exe", "svchost.exe.exe", true)]
    [InlineData("My Tool", "My  Tool.exe", true)]
    [InlineData("setup", "setup .exe", true)]
    [InlineData("notepad", "WINWORD.EXE", false)]
    [InlineData("demo", "demo2.exe", false)]
    [InlineData("svchost", "svchost.exe.exe", false)]
    [InlineData("My Tool", "MyTool.exe", false)]
    [InlineData("", "demo.exe", false)]
    [InlineData("", "", false)]
    [InlineData(" ", ".exe", false)]
    public void ProgramName_FitsAFile_WhenAListCanPrintItForThatFile(string listed, string file, bool expected)
    {
        Assert.Equal(expected, ProcessInspectorService.IsSameProgramName(listed, file));
        Assert.Equal(expected, ProcessInspectorService.IsSameProgramName(file, listed));
    }

    // The list keeps the name from the start of the process. The image path has the name its file has now.
    [Theory]
    [InlineData("claude", @"C:\Tools\claude.exe", @"C:\Tools\claude.exe.old.1780000000000")]
    [InlineData("deno", @"C:\Tools\deno.exe", @"C:\Tools\deno.old.exe")]
    [InlineData("server", @"C:\src\server.exe", @"C:\src\server.exe~")]
    [InlineData("svchost.exe", @"C:\Temp\svchost.exe.exe", @"C:\Temp\svchost.exe.exe")]
    [InlineData("svchost.exe", null, @"C:\Temp\svchost.exe.exe")]
    [InlineData("My Tool", @"C:\Tools\My  Tool.exe", @"C:\Tools\My  Tool.exe")]
    [InlineData("My Tool", null, @"C:\Tools\My  Tool.exe")]
    [InlineData("setup", @"C:\Downloads\setup .exe", @"C:\Downloads\setup .exe")]
    [InlineData("setup", null, @"C:\Downloads\setup .exe")]
    public async Task ProgramThatStillRuns_IsNotCalledExited(string listed, string? startedFrom, string path)
    {
        await using var runner = await InspectRunner.StartAsync();
        await runner.TickAsync(Row(SafeTargetPid, listed));
        runner.Answer = WithPaths(startedFrom, path);
        await runner.Inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        await runner.TickAsync(Row(SafeTargetPid, listed, privateKb: 2048));
        Assert.Equal(Session.Ready, runner.Inspector.State);

        Assert.True((await runner.Inspector.KillTargetAsync(killTree: false, confirmed: true)).Success);
        Assert.Single(runner.Ends);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("DLLs tab")]
    public async Task RenameWhileTheDrawerIsOpen_DoesNotEndTheSession(string what)
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        runner.Answer = WithPaths(DemoFile, RenamedDemoFile);
        if (what == "refresh") await inspector.RefreshAsync();
        else await inspector.SelectTabAsync(Tab.Dlls);
        Assert.Equal(Session.Ready, inspector.State);
        Assert.Equal(RenamedDemoFile, inspector.ImagePath);
        Assert.Null(inspector.HeaderNotice);
    }

    [Fact]
    public async Task ProgramWithOnlyAStartPath_ShowsThatPath()
    {
        await using var runner = await InspectRunner.StartAsync();
        runner.Answer = WithPaths(DemoFile, null);
        await runner.Inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.Equal(DevicePath(DemoFile), runner.Inspector.ImagePath);
        runner.Answer = WithPaths(null, null);
        await runner.Inspector.RefreshAsync();
        Assert.Equal(DevicePath(DemoFile), runner.Inspector.ImagePath);
    }

    [Fact]
    public async Task RenameWhileTheDrawerIsOpen_DoesNotStopAnEnd()
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        runner.Answer = WithPaths(DemoFile, RenamedDemoFile);

        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.Equal((true, $"demo (PID {SafeTargetPid}) was ended."), (result.Success, result.Message));
        Assert.Single(runner.Ends);
    }

    [Theory]
    [InlineData("same exe restarted with another creation time", DemoFile, OtherCreationTime, true)]
    [InlineData("renamed process with same creation time", RenamedDemoFile, DemoCreationTime, false)]
    public async Task CreationTimeOverTime_DecidesWhetherSessionContinues(
        string why, string path, string creationTime, bool expectedExited)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, 1u, "demo");
        Assert.True(inspector.State == Session.Ready, why);
        runner.Answer = WithIdentity(DemoFile, path, creationTime);

        await inspector.SelectTabAsync(Tab.Dlls);

        Assert.Equal(expectedExited ? Session.Exited : Session.Ready, inspector.State);
        Assert.Equal(expectedExited ? "pid_reused" : null, inspector.ErrorCode);
        Assert.Equal(expectedExited ? 0 : 2, inspector.Dlls.Count);
    }

    // Tcpvcon prints the whole name, and PsList drops the last ".exe".
    [Fact]
    public async Task DoubleExtension_OpenedFromAConnection_IsNotCalledExited()
    {
        await using var runner = await InspectRunner.StartAsync();
        runner.Answer = WithImagePath(@"C:\Temp\svchost.exe.exe");
        await runner.Inspector.InspectAsync(SafeTargetPid, 0u, "svchost.exe.exe");
        await runner.TickAsync(Row(SafeTargetPid, "svchost.exe"));
        Assert.Equal(Session.Ready, runner.Inspector.State);
    }

    [Theory]
    [InlineData("gone from the list")]
    [InlineData("listed as a new process")]
    [InlineData("the row becomes another program")]
    public async Task ExitSeenBeforeEndStarts_SendsNothing(string what)
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;

        switch (what)
        {
            case "gone from the list":
                await runner.TickAsync();
                break;
            case "listed as a new process":
                await runner.TickAsync(Row(SafeTargetPid, "demo", gen: 2));
                break;
            case "the row becomes another program":
                await runner.TickAsync(Row(SafeTargetPid, "WINWORD"));
                break;
        }
        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);

        Assert.Empty(runner.Ends);
        Assert.Equal((false, "process_exited"), (result.Success, result.ErrorCode));
        Assert.Equal($"demo (PID {SafeTargetPid}) had already exited. SysHub ended nothing.", result.Message);
        Assert.Equal(Session.Exited, inspector.State);
        Assert.False(inspector.IsKillInFlight);
    }

    [Theory]
    [InlineData("access_denied", true)]
    [InlineData("access_denied", false)]
    public async Task EndTreeThatWasOnlyPartlyDone_SaysSo_AndTellsWhetherTheTargetItselfHasEnded(string endError, bool targetEnded)
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        runner.EndError = endError;
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: true, confirmed: true);
        await ending.Arrived;
        if (targetEnded) runner.Answer = InspectRunner.Exited;
        ending.Release();

        var result = await kill.WaitAsync(Patience);

        Assert.Equal((false, "tree_incomplete"), (result.Success, result.ErrorCode));
        Assert.DoesNotContain("already exited", result.Message);
        Assert.DoesNotContain("end this process.", result.Message);
        if (targetEnded)
        {
            Assert.StartsWith($"demo (PID {SafeTargetPid}) is no longer running", result.Message);
            Assert.Contains("child processes may still be running", result.Message);
            Assert.Equal(Session.Exited, inspector.State);
        }
        else
        {
            Assert.Contains("Part of it may have ended", result.Message);
            Assert.Equal(result.Message, inspector.HeaderNotice!.Message);
            Assert.True(inspector.CanKill);
        }
        Assert.False(inspector.IsKillInFlight);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EndThatTimesOut_DoesNotSayStopped_AndReportsIfTargetExited(bool killTree, bool targetEnded)
    {
        Assert.True(RunnerClient.KillCheckRequestTimeout <= TimeSpan.FromSeconds(5));
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        runner.EndError = "timeout";
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree, confirmed: true);
        await ending.Arrived;
        if (targetEnded) runner.Answer = InspectRunner.Exited;
        ending.Release();

        var result = await kill.WaitAsync(Patience);

        Assert.Equal((false, "timeout"), (result.Success, result.ErrorCode));
        Assert.DoesNotContain("stopped", result.Message, StringComparison.OrdinalIgnoreCase);
        if (targetEnded)
        {
            Assert.Equal(Session.Exited, inspector.State);
            Assert.Contains("is no longer running", result.Message);
            Assert.Equal(killTree, result.Message.Contains("child processes may still be running"));
        }
        else
        {
            Assert.Equal(Session.Ready, inspector.State);
            Assert.Equal(result.Message, inspector.HeaderNotice!.Message);
            Assert.Contains("can't tell whether this process", result.Message);
            Assert.Contains(killTree ? "Part of it may have ended" : "It may still close", result.Message);
        }
        Assert.False(inspector.IsKillInFlight);
    }

    [Fact]
    public async Task EndThatTimesOutAfterTelemetrySawExit_ReportsProcessGoneWithoutExtraInspect()
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        runner.EndError = "timeout";
        int inspectCountBeforeKill = runner.Requests.Count;
        var ending = runner.Hold("kill");
        var kill = inspector.KillTargetAsync(killTree: false, confirmed: true);
        await ending.Arrived;
        await runner.TickAsync();
        ending.Release();

        var result = await kill.WaitAsync(Patience);

        Assert.Equal((false, "timeout"), (result.Success, result.ErrorCode));
        Assert.Equal(Session.Exited, inspector.State);
        Assert.Contains("is no longer running", result.Message);
        Assert.Equal(inspectCountBeforeKill, runner.Requests.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndRefusedAsProtected_RulesOutThePlainEndOnlyWhenItWasOne(bool killTree)
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;
        runner.EndError = "protected_pid";

        var result = await inspector.KillTargetAsync(killTree, confirmed: true);

        Assert.Equal(killTree ? "tree_protected" : "protected_pid", result.ErrorCode);
        Assert.Equal(result.Message, inspector.HeaderNotice!.Message);
        Assert.Equal(killTree, inspector.CanKill);
    }

    [Theory]
    [InlineData("missing", 0u)]
    [InlineData("missing", 1u)]
    [InlineData("another program", 0u)]
    [InlineData("another program", 1u)]
    [InlineData("a later run", 1u)]
    public async Task ProcessWithoutARow_HasExitedOnceANewSampleRulesItOut(string listed, uint generation)
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        await inspector.InspectAsync(SafeTargetPid, generation, "demo.exe");
        Assert.True(inspector.CanKill);

        await runner.TickAsync(listed switch
        {
            "another program" => Row(SafeTargetPid, "WINWORD"),
            "a later run" => Row(SafeTargetPid, "demo", gen: 2),
            _ => Row(SafeTargetPid2, "other")
        });

        Assert.Equal(Session.Exited, inspector.State);
        Assert.False(inspector.CanKill);
        var result = await inspector.KillTargetAsync(killTree: false, confirmed: true);
        Assert.Equal(listed == "another program" ? "pid_reused" : "process_exited", result.ErrorCode);
        Assert.Empty(runner.Ends);
    }

    [Fact]
    public async Task ProcessWithoutARow_ThatASampleRulesOutBeforeTheFirstReplyArrives_ExitsWithTheReply()
    {
        await using var runner = await InspectRunner.StartAsync();
        var inspector = runner.Inspector;
        var overview = runner.Hold("overview");
        var pending = inspector.InspectAsync(SafeTargetPid, 0u, "demo.exe");
        await overview.Arrived;
        await runner.TickAsync(Row(SafeTargetPid2, "other"));
        Assert.Equal(Session.Loading, inspector.State);

        overview.Release();
        await pending.WaitAsync(Patience);

        Assert.Equal(Session.Exited, inspector.State);
        Assert.Empty(runner.Ends);
    }

    [Fact]
    public async Task RowThatBecomesAnotherProgramInPlace_EndsTheSession_AndItsFiguresAreNotShown()
    {
        var (runner, inspector) = await OpenDemoAsync();
        await using var _ = runner;

        await runner.TickAsync(Row(SafeTargetPid, "WINWORD", privateKb: 9999));

        Assert.Equal((Session.Exited, "demo"), (inspector.State, inspector.TargetProcessName));
        Assert.Null(inspector.LiveRow);
        await AssertEndSendsNothingAsync(runner);
    }

    [Theory]
    [InlineData(true, true, " and its child processes were ended.")]
    [InlineData(true, false, " was ended.")]
    [InlineData(false, true, " was ended.")]
    public async Task EndThatSucceeds_MentionsChildProcessesOnlyWhenItEndedSomeThatWereListed(bool killTree, bool hasChild, string says)
    {
        await using var runner = await InspectRunner.StartAsync();
        var child = Row(SafeTargetPid2, "other", parentPid: hasChild ? SafeTargetPid : null);
        await runner.TickAsync(Row(SafeTargetPid, "demo"), child);
        await runner.Inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);

        var result = await runner.Inspector.KillTargetAsync(killTree, confirmed: true);

        Assert.True(result.Success);
        Assert.Equal($"demo (PID {SafeTargetPid}){says}", result.Message);
    }

    private static async Task LoadEveryTabAsync(InspectRunner runner)
    {
        await runner.TickAsync(Row(SafeTargetPid, "demo"));
        await runner.Inspector.InspectAsync(runner.Store.FindProcess(SafeTargetPid, 1u)!);
        await runner.Inspector.EnsureTabLoadedAsync(Tab.Dlls);
        await runner.Inspector.EnsureTabLoadedAsync(Tab.Handles);
    }

    private static Func<InspectCall, RunnerMonitorInspectReply> Blocked(string processState, string? restriction) => call =>
    {
        var reply = InspectRunner.Alive(call);
        reply.ProcessState = processState;
        reply.Restriction = restriction;
        return reply;
    };

    private static Func<InspectCall, RunnerMonitorInspectReply> WithImagePath(string? imagePath) => WithPaths(imagePath, imagePath);

    private static Func<InspectCall, RunnerMonitorInspectReply> WithPaths(string? startedFrom, string? imagePath)
        => WithIdentity(startedFrom, imagePath, DemoCreationTime);

    private static Func<InspectCall, RunnerMonitorInspectReply> WithIdentity(
        string? startedFrom,
        string? imagePath,
        string? creationTime) => call =>
    {
        var reply = InspectRunner.Alive(call);
        reply.StartImagePath = DevicePath(startedFrom);
        reply.ImagePath = imagePath;
        reply.CreationTime = creationTime;
        if (reply.Overview is not null) reply.Overview.ImagePath = imagePath;
        return reply;
    };

    private static string? DevicePath(string? path) => path is null ? null : @"\Device\HarddiskVolume3" + path[2..];

    private static RunnerMonitorInspectReply WithSignature(InspectCall call, RunnerInspectSignatureDto signature)
    {
        var reply = InspectRunner.Alive(call);
        if (reply.Signature is not null) reply.Signature = signature;
        return reply;
    }

    private static RunnerMonitorInspectReply LaterReply(InspectCall call)
    {
        var reply = InspectRunner.Alive(call);
        if (reply.Signature is not null) reply.Signature.Publisher = "later";
        reply.Dlls?.Rows.Add(new() { Path = @"C:\Tools\later.dll" });
        reply.Handles?.Rows.Add(new() { Name = @"C:\Logs\later.log" });
        return reply;
    }

    private static string Facet(Tab tab) => tab == Tab.Overview ? "signature" : tab.ToString().ToLowerInvariant();

    private static string Shown(ProcessInspectorService inspector, Tab tab) => tab switch
    {
        Tab.Dlls => string.Join('|', inspector.Dlls.Select(r => r.Path)),
        Tab.Handles => string.Join('|', inspector.Handles.Select(r => r.Name)),
        _ => inspector.Signature!.Publisher!
    };

    private static string CapturedData(ProcessInspectorService inspector) => JsonSerializer.Serialize(new
    {
        inspector.ImagePath,
        inspector.CommandLine,
        inspector.Signature,
        inspector.SignatureState,
        inspector.CliCommands,
        inspector.DllsState,
        inspector.DllsTotalCount,
        inspector.Dlls,
        inspector.HandlesState,
        inspector.HandlesTotalCount,
        inspector.HandlesReturnedCount,
        inspector.HandlesTruncated,
        inspector.HandleTypeCounts,
        inspector.Handles
    });

    private const string RevokedCertificate = "A certificate was explicitly revoked by its issuer.";

    private const string Attempts =
        "check this program's signature|list this process's DLLs|list this process's open handles|end this process tree|end this process|inspect this process";

    // A pattern only finds the advice it knows. This is every text a user may read when administrator rights cannot
    // help, so a sentence with new advice fails for being absent here, whatever its words are.
    private static readonly HashSet<string> TextsWithoutElevationAdvice =
    [
        "System process: System (PID 4) is the Windows kernel. It has no program file, command line, or DLLs, and SysHub can't list its handles.",
        "Protected process: Windows protects this process from other programs, so SysHub can't {0}.",
        "Protected process: Windows protects this process from other programs, so some of its details may be missing.",
        "System Idle Process: PID 0 is not a real process. Windows uses it to count idle processor time, so there is nothing to inspect.",
        "Access denied: Windows did not let SysHub {0}. Security software can cause this.",
        "Limited access: Windows did not give SysHub full access to this process, so some of its details may be missing. Security software can cause this.",
        "Process exited: This process is no longer running. Everything SysHub read before it exited is still shown here.",
        "Process exited: This process exited before SysHub could {0}.",
        "Sysinternals EULA not accepted: SysHub can't {0} until the Sysinternals EULA is accepted. You can turn on automatic acceptance in Settings.",
        "Sysinternals Suite needed: SysHub can't {0} because a Sysinternals tool is missing. Installing Sysinternals Suite fixes this.",
        "Cancelled: You cancelled before SysHub could {0}.",
        "Took too long: SysHub took too long to {0} and stopped.",
        "Took too long: SysHub took too long waiting for an answer, so it can't tell whether this process ended. It may still close.",
        "Took too long: SysHub took too long waiting for an answer, so it can't tell whether this process tree ended. Part of it may have ended.",
        "Connection lost: SysHub lost its connection to its background service before it could {0}.",
        "Connection lost: SysHub lost its connection to its background service, so it can't tell whether this process ended. It may still close.",
        "Connection lost: SysHub lost its connection to its background service, so it can't tell whether this process tree ended. Part of it may have ended.",
        "Can't end this process: SysHub won't end a process that Windows or SysHub itself depends on.",
        "Nothing was ended: SysHub could not confirm that this is still the same process, so it ended nothing.",
        "Can't end this tree: SysHub ended nothing, because this process tree contains a process that Windows or SysHub itself depends on.",
        "Process tree not fully ended: Windows did not let SysHub end this whole process tree. Part of it may have ended.",
        "Could not finish: SysHub could not {0}.",
        "Could not finish: SysHub could not end this whole process tree. Part of it may have ended.",
        "Not signed: This program has no digital signature, so Windows can't confirm who published it.",
        "Signature not confirmed: Windows could not confirm this program's digital signature. A certificate was explicitly revoked by its issuer.",
        "Signed file, not confirmed for this process: The file at this program's path is signed, but Windows did not let SysHub confirm that this process runs that file.",
        "Reading the command line.",
        "SysHub could not read the command line.",
        "Windows did not let SysHub read the command line.",
        "Windows reported no command line for this process.",
        "SysHub did not read a command line before this process exited.",
        "Windows hides the command line of this protected process.",
        "The Windows kernel has no command line.",
        "PID 0 has no command line."
    ];

    private static void AssertGivesNoElevationAdvice(ProcessInspectorNotice notice)
    {
        Assert.NotEqual(Offer.RestartAsAdministrator, notice.Action);
        Assert.Contains($"{notice.Title}: {Regex.Replace(notice.Message, Attempts, "{0}")}", TextsWithoutElevationAdvice);
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static RunnerProcessRowDto Row(int pid, string name, int? parentPid = null, long privateKb = 1024, uint gen = 1, double elapsedSeconds = 0)
        => new() { Pid = pid, Gen = gen, Name = name, ParentPid = parentPid, PrivateKb = privateKb, ElapsedSeconds = elapsedSeconds };

    /// <summary>
    /// Holds continuations until the test runs them, the way a busy UI thread does. A reply that beats the await it answers
    /// queues nothing, so hold the reply until <see cref="Start"/> has returned.
    /// </summary>
    private sealed class BusyUiThread : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _posted = new();
        private readonly SemaphoreSlim _arrivals = new(0);

        public Task ContinuationQueued => _arrivals.WaitAsync().WaitAsync(Patience);

        public T Start<T>(Func<T> work) where T : Task
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { return work(); }
            finally { SetSynchronizationContext(previous); }
        }

        public void CatchUp() => Start(() =>
        {
            while (_posted.TryDequeue(out var posted)) posted.Callback(posted.State);
            return Task.CompletedTask;
        });

        public override void Post(SendOrPostCallback d, object? state)
        {
            _posted.Enqueue((d, state));
            _arrivals.Release();
        }
    }

    private sealed record InspectCall(ulong SessionId, uint Pid, uint Gen, string[] Facets);

    private sealed class Gate
    {
        public TaskCompletionSource<bool> ArrivedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Arrived => ArrivedSource.Task.WaitAsync(Patience);
        public void Release() => ReleaseSource.TrySetResult(true);
    }

    /// <summary>
    /// Answers monitor.inspect the way core.rs does: every request is a job filed under its session id,
    /// and monitor.inspect.cancel ends all jobs filed under the id it names.
    /// </summary>
    private sealed class InspectRunner : IAsyncDisposable
    {
        private readonly MockRunnerPipeServer _server;
        private readonly ConcurrentDictionary<string, Gate> _gates = new();
        private readonly ConcurrentDictionary<ulong, ConcurrentQueue<TaskCompletionSource<bool>>> _jobs = new();
        private MockPipeConnection? _connection;

        public RunnerClient Client { get; }
        public SysinternalsMonitorStore Store { get; private set; } = null!;
        public ProcessInspectorService Inspector { get; private set; } = null!;
        public ConcurrentQueue<InspectCall> Requests { get; } = new();
        public ConcurrentQueue<ulong> Cancels { get; } = new();
        public ConcurrentQueue<(uint Pid, string? CreationTime, bool Tree)> Ends { get; } = new();
        public Func<InspectCall, RunnerMonitorInspectReply> Answer { get; set; } = Alive;
        public string? InspectError { get; set; }
        public string? EndError { get; set; }

        private InspectRunner(bool elevated)
        {
            _server = new MockRunnerPipeServer(async (conn, ct) =>
            {
                var hello = await conn.ReadRequestAsync(ct);
                if (hello is null) return;
                _connection = conn;
                await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(isElevated: elevated), ct);

                while (await conn.ReadRequestAsync(ct) is { } req)
                {
                    switch (req.Type)
                    {
                        case "monitor.inspect":
                            _ = RunJobAsync(conn, req, ct);
                            break;
                        case "monitor.inspect.cancel":
                            ulong sessionId = req.Data.GetProperty("sessionId").GetUInt64();
                            Cancels.Enqueue(sessionId);
                            _jobs.TryRemove(sessionId, out var jobs);
                            foreach (var job in jobs ?? []) job.TrySetResult(true);
                            await conn.SendOkAsync(req.Id, new RunnerMonitorInspectCancelReply { Cancelled = jobs is not null }, ct);
                            break;
                        case "monitor.kill":
                            string? ctime = req.Data.TryGetProperty("creationTime", out var ctEl) ? ctEl.GetString() : null;
                            Ends.Enqueue((req.Data.GetProperty("pid").GetUInt32(), ctime, req.Data.GetProperty("tree").GetBoolean()));
                            if (_gates.TryGetValue("kill", out var held))
                            {
                                held.ArrivedSource.TrySetResult(true);
                                _ = held.ReleaseSource.Task.ContinueWith(_ => AnswerEndAsync(conn, req.Id, ct), ct);
                            }
                            else
                            {
                                await AnswerEndAsync(conn, req.Id, ct);
                            }
                            break;
                        default:
                            await conn.SendOkAsync(req.Id, new { }, ct);
                            break;
                    }
                }
            });
            Client = new RunnerClient(_server.PipeName, _server.ServerPid);
        }

        public static async Task<InspectRunner> StartAsync(bool elevated = false)
        {
            var runner = new InspectRunner(elevated);
            var hello = await runner.Client.ConnectAndHelloAsync();
            runner.Store = new SysinternalsMonitorStore(runner.Client, hello.Hardware);
            runner.Inspector = new ProcessInspectorService(runner.Client, runner.Store, uiPidOverride: UiPid);
            return runner;
        }

        private Task AnswerEndAsync(MockPipeConnection conn, long id, CancellationToken ct) => EndError is null
            ? conn.SendOkAsync(id, new RunnerMonitorKillReply { Message = "Terminated." }, ct)
            : conn.SendErrorAsync(id, EndError, "Run SysHub as Administrator to terminate it.", ct);

        public Gate Hold(string facet) => _gates[facet] = new Gate();

        public async Task DisconnectAsync()
        {
            var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Client.DisconnectedWithEpoch += _ => seen.TrySetResult(true);
            _connection!.Disconnect();
            await seen.Task.WaitAsync(Patience);
        }

        public Task TickAsync(params RunnerProcessRowDto[] rows)
            => SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent { Rows = rows.ToList() });

        public async Task SendEventAsync(string type, object data)
        {
            await _connection!.SendEventAsync(type, data);
            await MockRunnerPipeServer.FlushEventsBarrierAsync(Client);
        }

        public static RunnerMonitorInspectReply Alive(InspectCall call)
        {
            string image = call.Pid == SafeTargetPid2 ? OtherFile : DemoFile;
            var reply = new RunnerMonitorInspectReply
            {
                SessionId = call.SessionId,
                Pid = call.Pid,
                Gen = call.Gen,
                ProcessState = "alive",
                ImagePath = image,
                StartImagePath = DevicePath(image),
                CreationTime = call.Pid == SafeTargetPid2 ? OtherCreationTime : DemoCreationTime,
                CliCommands = new RunnerInspectCliCommandsDto { Signature = $"sigcheck.exe {image}", Dlls = $"Listdlls.exe {call.Pid}" }
            };
            foreach (string facet in call.Facets)
            {
                switch (facet)
                {
                    case "overview":
                        reply.Overview = new RunnerInspectOverviewDto { ImagePath = image, CommandLine = $"{image} --serve" };
                        break;
                    case "signature":
                        reply.Signature = new RunnerInspectSignatureDto { Status = "ready", IsSigned = true, Publisher = $"Publisher of {call.Pid}" };
                        break;
                    case "dlls":
                        reply.Dlls = new RunnerInspectDllsDto
                        {
                            Status = "ready",
                            TotalCount = 2,
                            Rows = { new() { Path = image }, new() { Path = @"C:\Windows\System32\ntdll.dll" } }
                        };
                        break;
                    case "handles":
                        reply.Handles = new RunnerInspectHandlesDto
                        {
                            Status = "ready",
                            TotalCount = 1,
                            ReturnedCount = 1,
                            TypeCounts = { ["File"] = 1 },
                            Rows = { new() { Handle = "0x4", Type = "File", Name = $@"C:\Logs\{call.Pid}.log" } }
                        };
                        break;
                }
            }
            return reply;
        }

        public static RunnerMonitorInspectReply Exited(InspectCall call) => new()
        {
            SessionId = call.SessionId,
            Pid = call.Pid,
            Gen = call.Gen,
            ProcessState = "exited",
            Overview = call.Facets.Contains("overview") ? new RunnerInspectOverviewDto() : null,
            CliCommands = new RunnerInspectCliCommandsDto { Dlls = $"Listdlls.exe {call.Pid}" }
        };

        private async Task RunJobAsync(MockPipeConnection conn, MockInboundRequest req, CancellationToken ct)
        {
            var call = new InspectCall(
                req.Data.GetProperty("sessionId").GetUInt64(),
                req.Data.GetProperty("pid").GetUInt32(),
                req.Data.GetProperty("gen").GetUInt32(),
                req.Data.GetProperty("facets").EnumerateArray().Select(f => f.GetString()!).ToArray());
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _jobs.GetOrAdd(call.SessionId, _ => new()).Enqueue(cancelled);
            Requests.Enqueue(call);

            foreach (string facet in call.Facets)
            {
                if (!_gates.TryGetValue(facet, out var gate)) continue;
                gate.ArrivedSource.TrySetResult(true);
                await Task.WhenAny(gate.ReleaseSource.Task, cancelled.Task);
            }
            if (cancelled.Task.IsCompleted)
            {
                await conn.SendErrorAsync(req.Id, "session_cancelled", "Inspection session was cancelled.", ct);
                return;
            }
            if (InspectError is not null)
            {
                await conn.SendErrorAsync(req.Id, InspectError, "monitor.inspect failed", ct);
                return;
            }
            await conn.SendOkAsync(req.Id, Answer(call), ct);
        }

        public async ValueTask DisposeAsync()
        {
            Inspector.Dispose();
            Store.Dispose();
            Client.Dispose();
            await _server.DisposeAsync();
        }
    }
}
