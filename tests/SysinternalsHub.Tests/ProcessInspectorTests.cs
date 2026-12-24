using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class ProcessInspectorTests
{
    private const int SafeTargetPid = 424242;
    private const int SafeTargetPid2 = 424243;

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
                            Overview = new RunnerInspectOverviewDto
                            {
                                ImagePath = @"C:\Tools\demo.exe",
                                CommandLine = @"C:\Tools\demo.exe --serve",
                                IsProtected = false
                            },
                            Signature = new RunnerInspectSignatureDto
                            {
                                Status = "ready",
                                Verified = "Signed",
                                IsSigned = true,
                                Publisher = "Contoso Ltd."
                            },
                            CliCommands = new RunnerInspectCliCommandsDto
                            {
                                Signature = "sigcheck -q -c demo.exe",
                                Dlls = $"Listdlls {pid} -nobanner",
                                Handles = $"handle -a -g -v -p {pid} -nobanner",
                                Kill = $"pskill -nobanner {pid}",
                                KillTree = $"pskill -t -nobanner {pid}"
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

        Assert.Equal(new[] { "overview,signature", "dlls", "handles" }, facetsRequested.ToArray());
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
                                ImagePath = @"C:\STALE\session1.exe",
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
                            ImagePath = @"C:\FRESH\session2.exe",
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
        Assert.Equal(@"C:\FRESH\session2.exe", inspector.ImagePath);

        releaseSession1.TrySetResult(true);
        await s1Task.WaitAsync(TimeSpan.FromSeconds(3));
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(2UL, inspector.CurrentSessionId);
        Assert.Equal(ProcessInspectorState.Ready, inspector.State);
        Assert.Equal(SafeTargetPid2, inspector.TargetPid);
        Assert.Equal(@"C:\FRESH\session2.exe", inspector.ImagePath);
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
                            ImagePath = @"C:\RESURRECTED\should_never_apply.exe"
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
                        ImagePath = @"C:\Tools\ephemeral.exe"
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
        Assert.Equal("invalid_state", killRes.ErrorCode);
        Assert.Equal(0, Volatile.Read(ref killRpcCount));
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
                        ImagePath = $@"C:\proc_{pid}.exe"
                    }, ct);
                }
                else if (req.Type == "monitor.kill")
                {
                    Interlocked.Increment(ref killRpcCount);
                    uint pid = req.Data.GetProperty("pid").GetUInt32();
                    bool tree = req.Data.GetProperty("tree").GetBoolean();
                    Assert.True(req.Data.GetProperty("confirmed").GetBoolean());
                    await conn.SendOkAsync(req.Id, new RunnerMonitorKillReply
                    {
                        Pid = pid,
                        Tree = tree,
                        ExitCode = 0,
                        CliCommand = $"pskill -t -nobanner {pid}",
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

                    if (facets.Contains("overview"))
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

                        if (facets.Contains("overview"))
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

                    if (facets.Contains("overview"))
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
}
