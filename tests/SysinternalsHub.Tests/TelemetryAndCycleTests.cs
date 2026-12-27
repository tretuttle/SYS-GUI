using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class TelemetryAndCycleTests
{
    [Fact]
    public async Task ProcessRowIdentity_SamePidGenMutatesInPlace_RecycledGenReplacesRow()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:00:01",
            SystemCpuPercent = 12.0,
            TotalPrivateGb = 8.0,
            PrivateMemoryPercent = 25.0,
            PhysicalMemoryGb = 32.0,
            Rows = new List<RunnerProcessRowDto>
            {
                MakeProc(100, gen: 1, parentPid: null, name: "procA", privateKb: 1024, cpuPercent: 5.0),
                MakeProc(200, gen: 1, parentPid: 100, name: "procB", privateKb: 2048, cpuPercent: 1.0)
            }
        });

        Assert.Equal(2, store.Processes.Count);
        var row100Gen1 = store.Processes.Single(p => p.Pid == 100);
        var row200Gen1 = store.Processes.Single(p => p.Pid == 200);
        Assert.Equal(1u, row100Gen1.Generation);
        Assert.Equal(1u, row200Gen1.Generation);

        var row100Changes = new List<string>();
        row100Gen1.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) row100Changes.Add(e.PropertyName);
        };

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:00:03",
            SystemCpuPercent = 18.5,
            TotalPrivateGb = 8.5,
            PrivateMemoryPercent = 26.5,
            PhysicalMemoryGb = 32.0,
            Rows = new List<RunnerProcessRowDto>
            {
                MakeProc(100, gen: 1, parentPid: null, name: "procA", privateKb: 4096, workingSetKb: 8192, cpuPercent: 14.2),
                MakeProc(200, gen: 2, parentPid: null, name: "procC_recycled", privateKb: 512, cpuPercent: 0.2)
            }
        });

        Assert.Equal(2, store.Processes.Count);
        var row100After = store.Processes.Single(p => p.Pid == 100);
        var row200After = store.Processes.Single(p => p.Pid == 200);

        Assert.True(ReferenceEquals(row100Gen1, row100After), "Same (Pid, Gen) must mutate in-place.");
        Assert.Equal(4096L, row100After.PrivateKb);
        Assert.Equal("4.0 MB", row100After.PrivateText);
        Assert.Equal("8.0 MB", row100After.WorkingSetText);
        Assert.Equal("14.2%", row100After.CpuText);
        Assert.Contains(nameof(LiveProcessRow.PrivateKb), row100Changes);
        Assert.Contains(nameof(LiveProcessRow.PrivateText), row100Changes);
        Assert.Contains(nameof(LiveProcessRow.WorkingSetKb), row100Changes);
        Assert.Contains(nameof(LiveProcessRow.CpuPercent), row100Changes);
        Assert.Contains(nameof(LiveProcessRow.CpuText), row100Changes);

        Assert.False(ReferenceEquals(row200Gen1, row200After), "Recycled PID with new Gen must replace row instance.");
        Assert.Equal(2u, row200After.Generation);
        Assert.Equal("procC_recycled", row200After.Name);
        Assert.Null(row200After.ParentPid);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:00:05",
            SystemCpuPercent = 8.0,
            TotalPrivateGb = 7.0,
            PrivateMemoryPercent = 22.0,
            PhysicalMemoryGb = 32.0,
            Rows = new List<RunnerProcessRowDto>
            {
                MakeProc(100, gen: 1, parentPid: null, name: "procA", privateKb: 4096, cpuPercent: 8.0)
            }
        });

        var soleRemaining = Assert.Single(store.Processes);
        Assert.Same(row100Gen1, soleRemaining);
    }

    [Fact]
    public async Task ResolveAcyclicParent_Breaks2CycleSelfLoopStemIntoCycleDepth64AndKeepsValidTree()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        var rows = new List<RunnerProcessRowDto>
        {
            MakeProc(10, 1, parentPid: 20, name: "cycleA"),
            MakeProc(20, 1, parentPid: 10, name: "cycleB"),
            MakeProc(30, 1, parentPid: 30, name: "selfLoop"),
            MakeProc(40, 1, parentPid: 10, name: "stemIntoCycle"),
            MakeProc(50, 1, parentPid: 9999, name: "orphan"),
            MakeProc(500, 1, parentPid: null, name: "root"),
            MakeProc(501, 1, parentPid: 500, name: "child"),
            MakeProc(502, 1, parentPid: 501, name: "grandchild"),
        };

        rows.Add(MakeProc(1000, 1, parentPid: null, name: "chain0"));
        for (int i = 1; i <= 65; i++)
        {
            rows.Add(MakeProc(1000 + i, 1, parentPid: 1000 + i - 1, name: $"chain{i}"));
        }

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:01:00",
            SystemCpuPercent = 5.0,
            TotalPrivateGb = 4.0,
            Rows = rows
        });

        var byPid = store.Processes.ToDictionary(p => p.Pid);

        Assert.Null(byPid[10].ParentPid);
        Assert.Null(byPid[20].ParentPid);
        Assert.Null(byPid[30].ParentPid);
        Assert.Null(byPid[40].ParentPid);
        Assert.Null(byPid[50].ParentPid);

        Assert.Null(byPid[1064].ParentPid);
        Assert.Null(byPid[1065].ParentPid);
        Assert.Equal(1000, byPid[1001].ParentPid);
        Assert.Equal(1062, byPid[1063].ParentPid);

        Assert.Null(byPid[500].ParentPid);
        Assert.Equal(500, byPid[501].ParentPid);
        Assert.Equal(501, byPid[502].ParentPid);
    }

    [Fact]
    public async Task ParentPid_MatchesAWalkToTheRootInRandomForests()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        const int missingPid = 9999;
        var random = new Random(64);
        int[] pids = [.. Enumerable.Range(1, 300)];
        for (int forest = 0; forest < 200; forest++)
        {
            random.Shuffle(pids);
            var parents = new Dictionary<int, int?>();
            for (int i = 0; i < pids.Length; i++)
            {
                parents[pids[i]] = i switch
                {
                    0 => pids[0],
                    1 => pids[2],
                    2 => pids[1],
                    3 => null,
                    4 => missingPid,
                    < 90 => pids[i - 1], // a chain longer than the limit of 64
                    _ => pids[random.Next(i)] // a branch, or a stem into a cycle
                };
            }
            for (int i = 0; i < 5; i++)
            {
                parents[pids[random.Next(90, pids.Length)]] = pids[random.Next(pids.Length)]; // may close a longer cycle
            }

            await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
            {
                Rows = [.. parents.OrderBy(row => row.Key).Select(row => MakeProc(row.Key, 1, row.Value, "p"))]
            });

            Assert.Equal(
                parents.Keys.Order().Select(pid => (pid, WalkToRoot(pid, parents))),
                store.Processes.OrderBy(row => row.Pid).Select(row => (row.Pid, row.ParentPid)));
        }

        static int? WalkToRoot(int pid, Dictionary<int, int?> parents)
        {
            var chain = new HashSet<int> { pid };
            int? next = parents[pid];
            while (next is int ancestor && parents.TryGetValue(ancestor, out next))
            {
                if (!chain.Add(ancestor) || chain.Count > 64) return null;
            }
            return chain.Count > 1 ? parents[pid] : null;
        }
    }

    [Fact]
    public async Task NullRamLateArrival_ProducesZeroFabricatedHistoryPoints()
    {
        MockPipeConnection? activeConn = null;
        var connReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(hardware: new RunnerHardwareInfo()), ct);
            activeConn = conn;
            connReady.TrySetResult(true);
            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                await conn.SendOkAsync(req.Id, new { }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:02:00",
            SystemCpuPercent = null,
            TotalPrivateGb = 10.0,
            PrivateMemoryPercent = null,
            PhysicalMemoryGb = null,
            Rows = new List<RunnerProcessRowDto> { MakeProc(1, 1, null, "init") }
        });
        Assert.Empty(store.TimeLabels);
        Assert.Empty(store.CpuHistory);
        Assert.Empty(store.PrivateMemoryHistory);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:02:02",
            SystemCpuPercent = 11.5,
            TotalPrivateGb = 10.0,
            PrivateMemoryPercent = null,
            PhysicalMemoryGb = null,
            Rows = new List<RunnerProcessRowDto> { MakeProc(1, 1, null, "init") }
        });
        Assert.Single(store.TimeLabels);
        Assert.Single(store.CpuHistory);
        Assert.Single(store.PrivateMemoryHistory);
        Assert.Equal(11.5, store.CpuHistory[0]);
        Assert.True(double.IsNaN(store.PrivateMemoryHistory[0]));

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:02:04",
            SystemCpuPercent = 16.0,
            TotalPrivateGb = 12.8,
            PrivateMemoryPercent = 40.0,
            PhysicalMemoryGb = 32.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(1, 1, null, "init") }
        });
        Assert.Equal(2, store.TimeLabels.Count);
        Assert.Equal(2, store.CpuHistory.Count);
        Assert.Equal(2, store.PrivateMemoryHistory.Count);
        Assert.True(double.IsNaN(store.PrivateMemoryHistory[0]), "Early sample must remain NaN when RAM arrives late.");
        Assert.Equal(40.0, store.PrivateMemoryHistory[1]);
        Assert.Equal(32.0, store.PhysicalMemoryGb);
    }

    [Fact]
    public async Task PausedStore_DropsUnsolicitedSamples_AndAcceptsSingleExplicitRefreshOnce()
    {
        MockPipeConnection? activeConn = null;
        var connReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool failNextRefresh = false;

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
            activeConn = conn;
            connReady.TrySetResult(true);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.refresh")
                {
                    if (Volatile.Read(ref failNextRefresh))
                    {
                        await conn.SendErrorAsync(req.Id, "refresh_failed", "Simulated refresh error", ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new { }, ct);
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

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:03:00",
            SystemCpuPercent = 10.0,
            TotalPrivateGb = 6.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(10, 1, null, "baseline") }
        });
        Assert.Equal(10.0, store.LatestCpuPercent);

        Assert.True(await store.SetPausedAsync(true));
        Assert.True(store.IsPaused);

        await activeConn!.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:03:02",
            SystemCpuPercent = 99.0,
            TotalPrivateGb = 20.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(99, 1, null, "unsolicited") }
        });
        await activeConn.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent
        {
            TotalRawRows = 50,
            Ipv6RawRows = 10,
            Rows = new List<RunnerEndpointRowDto>
            {
                new() { Key = "k1", Protocol = "TCP", ProcessName = "svchost", Pid = 4, State = "LISTEN", LocalAddress = "0.0.0.0:80", RemoteAddress = "0.0.0.0:0", Count = 1 }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal(10.0, store.LatestCpuPercent);
        Assert.Single(store.Processes);
        Assert.Equal("baseline", store.Processes[0].Name);
        Assert.Empty(store.Connections);

        Volatile.Write(ref failNextRefresh, true);
        Assert.False(await store.RefreshOnceAsync());
        await activeConn.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:03:03",
            SystemCpuPercent = 88.0,
            TotalPrivateGb = 19.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(88, 1, null, "after_failed_refresh") }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal(10.0, store.LatestCpuPercent);

        Volatile.Write(ref failNextRefresh, false);
        Assert.True(await store.RefreshOnceAsync());
        Assert.Equal(MonitorSubscriptionState.PausedRefreshing, store.SubscriptionState);

        await SendProcessesAndWaitAsync(activeConn, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:03:04",
            SystemCpuPercent = 33.5,
            TotalPrivateGb = 7.5,
            Rows = new List<RunnerProcessRowDto> { MakeProc(33, 1, null, "refreshed_once") }
        });
        Assert.Equal(33.5, store.LatestCpuPercent);
        Assert.Equal("refreshed_once", store.Processes[0].Name);
        Assert.True(store.IsPaused);

        await activeConn.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "10:03:06",
            SystemCpuPercent = 77.0,
            TotalPrivateGb = 15.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(77, 1, null, "dropped_after_refresh") }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal(33.5, store.LatestCpuPercent);
        Assert.Equal("refreshed_once", store.Processes[0].Name);
    }

    [Fact]
    public void LiveConnectionRow_Update_NotifiesAllSevenPropertiesOnChangeAndZeroOnNoOp()
    {
        var row = new LiveConnectionRow { Key = "TCP|100|ESTABLISHED|127.0.0.1:443|10.0.0.5:51234" };
        var notified = new List<string>();
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) notified.Add(e.PropertyName);
        };

        row.Update("TCP", "msedge.exe", 100, "ESTABLISHED", "127.0.0.1:443", "10.0.0.5:51234", 4);

        Assert.Equal(
            new[]
            {
                nameof(LiveConnectionRow.Protocol),
                nameof(LiveConnectionRow.ProcessName),
                nameof(LiveConnectionRow.Pid),
                nameof(LiveConnectionRow.State),
                nameof(LiveConnectionRow.LocalAddress),
                nameof(LiveConnectionRow.RemoteAddress),
                nameof(LiveConnectionRow.Count)
            },
            notified);

        notified.Clear();
        row.Update("TCP", "msedge.exe", 100, "ESTABLISHED", "127.0.0.1:443", "10.0.0.5:51234", 4);
        Assert.Empty(notified);

        row.Update("TCP", "msedge.exe", 100, "TIME_WAIT", "127.0.0.1:443", "10.0.0.5:51234", 2);
        Assert.Equal(new[] { nameof(LiveConnectionRow.State), nameof(LiveConnectionRow.Count) }, notified);
    }

    [Fact]
    public async Task PersistentChartSeries_MutateInPlaceAcross35Ticks_CapAt30()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        var initialTimeLabels = store.TimeLabels;
        var initialCpuHistory = store.CpuHistory;
        var initialPrivateMemHistory = store.PrivateMemoryHistory;

        for (int i = 1; i <= 35; i++)
        {
            await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
            {
                Timestamp = $"10:00:{i:D2}",
                SystemCpuPercent = i * 1.5,
                TotalPrivateGb = 10.0 + i * 0.1,
                PrivateMemoryPercent = 30.0 + i * 0.5,
                PhysicalMemoryGb = 32.0,
                Rows = new List<RunnerProcessRowDto> { MakeProc(1, 1, null, "sys") }
            });

            Assert.Same(initialTimeLabels, store.TimeLabels);
            Assert.Same(initialCpuHistory, store.CpuHistory);
            Assert.Same(initialPrivateMemHistory, store.PrivateMemoryHistory);
        }

        Assert.Equal(30, store.TimeLabels.Count);
        Assert.Equal(30, store.CpuHistory.Count);
        Assert.Equal(30, store.PrivateMemoryHistory.Count);
        Assert.Equal("10:00:06", store.TimeLabels[0]);
        Assert.Equal("10:00:35", store.TimeLabels[^1]);
        Assert.Equal(6 * 1.5, store.CpuHistory[0]);
        Assert.Equal(35 * 1.5, store.CpuHistory[^1]);
    }

    [Fact]
    public async Task ConnectionsStoreAndPerSectionStatus_MutateInPlaceAndIsolateErrors()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        await activeConn!.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "eula_required",
            Tool = "tcpvcon",
            Message = "Accept tcpvcon EULA"
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.False(store.GetSectionStatus(MonitorSection.Connections).HasToolsAvailable);
        Assert.Equal("eula_required", store.GetSectionStatus(MonitorSection.Connections).State);
        Assert.True(store.GetSectionStatus(MonitorSection.Processes).HasToolsAvailable);

        await activeConn.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent
        {
            TotalRawRows = 12,
            Ipv6RawRows = 5,
            Rows = new List<RunnerEndpointRowDto>
            {
                new() { Key = "k1", Protocol = "TCP", ProcessName = "app.exe", Pid = 10, State = "ESTABLISHED", LocalAddress = "127.0.0.1:443", RemoteAddress = "10.0.0.1:50000", Count = 2 },
                new() { Key = "k2", Protocol = "UDP", ProcessName = "dns.exe", Pid = 20, State = "LISTEN", LocalAddress = "0.0.0.0:53", RemoteAddress = "*:*", Count = 1 }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.True(store.GetSectionStatus(MonitorSection.Connections).HasToolsAvailable);
        Assert.Equal(12, store.TotalRawEndpoints);
        Assert.Equal(5, store.Ipv6RawEndpoints);
        Assert.Equal(2, store.Connections.Count);
        var k1Before = store.Connections.Single(c => c.Key == "k1");

        await activeConn.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent
        {
            TotalRawRows = 7,
            Ipv6RawRows = 1,
            Rows = new List<RunnerEndpointRowDto>
            {
                new() { Key = "k1", Protocol = "TCP", ProcessName = "app.exe", Pid = 10, State = "CLOSE_WAIT", LocalAddress = "127.0.0.1:443", RemoteAddress = "10.0.0.1:50000", Count = 7 }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        var k1After = Assert.Single(store.Connections);
        Assert.Same(k1Before, k1After);
        Assert.Equal("CLOSE_WAIT", k1After.State);
        Assert.Equal(7, k1After.Count);
        Assert.Equal(7, store.TotalRawEndpoints);
        Assert.Equal(1, store.Ipv6RawEndpoints);
    }

    [Fact]
    public async Task OverlappingFailedSectionAndPauseIntents_NeverRollBackNewerUserIntent()
    {
        var firstAttachDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirstSectionArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailedSection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newerIntentArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNewerIntent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.set")
                {
                    string? sec = req.Data.TryGetProperty("section", out var sEl) && sEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? sEl.GetString()
                        : null;
                    bool paused = req.Data.TryGetProperty("paused", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.True;
                    if (sec == "processes" && paused)
                    {
                        newerIntentArrived.TrySetResult(true);
                        _ = Task.Run(async () =>
                        {
                            await releaseNewerIntent.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendOkAsync(req.Id, new { }, ct);
                        }, ct);
                    }
                    else if (sec == "processes")
                    {
                        await conn.SendOkAsync(req.Id, new { }, ct);
                        firstAttachDone.TrySetResult(true);
                    }
                    else if (sec == "connections")
                    {
                        failFirstSectionArrived.TrySetResult(true);
                        _ = Task.Run(async () =>
                        {
                            await releaseFailedSection.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendErrorAsync(req.Id, "monitor_error", "Late stale failure", ct);
                        }, ct);
                    }
                    else
                    {
                        await conn.SendOkAsync(req.Id, new { }, ct);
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

        store.Attach();
        await firstAttachDone.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var staleConnectionsTask = store.SetActiveSectionAsync(MonitorSection.Connections);
        await failFirstSectionArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(await store.SetActiveSectionAsync(MonitorSection.Processes).WaitAsync(TimeSpan.FromSeconds(3)));
        var newerPause = store.SetPausedAsync(true);
        await newerIntentArrived.Task.WaitAsync(TimeSpan.FromSeconds(3));

        releaseFailedSection.TrySetResult(true);
        bool connectionsOk = await staleConnectionsTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(connectionsOk);
        Assert.Equal(MonitorSection.Processes, store.ActiveSection);
        Assert.True(store.IsPaused);

        releaseNewerIntent.TrySetResult(true);
        Assert.True(await newerPause.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(MonitorSection.Processes, store.ActiveSection);
        Assert.True(store.IsPaused);
        Assert.Equal(MonitorSubscriptionState.Paused, store.SubscriptionState);
    }

    [Fact]
    public async Task PausedRefresh_ScopedToRequestedSectionAndClearedOnExplicitSectionStatusError()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "12:00:00",
            SystemCpuPercent = 10.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(1, 1, null, "base") }
        });
        Assert.True(await store.SetPausedAsync(true));

        Assert.True(await store.RefreshOnceAsync());
        Assert.Equal(MonitorSubscriptionState.PausedRefreshing, store.SubscriptionState);

        await activeConn!.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent
        {
            TotalRawRows = 99,
            Rows = new List<RunnerEndpointRowDto>
            {
                new() { Key = "late", Protocol = "TCP", ProcessName = "x", Pid = 1, State = "LISTEN" }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Empty(store.Connections);
        Assert.Equal(MonitorSubscriptionState.PausedRefreshing, store.SubscriptionState);

        await SendProcessesAndWaitAsync(activeConn, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "12:00:02",
            SystemCpuPercent = 25.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(2, 1, null, "refreshed") }
        });
        Assert.Equal(25.0, store.LatestCpuPercent);

        Assert.True(await store.RefreshOnceAsync());
        await activeConn.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "error",
            Section = "processes",
            Tool = null,
            Message = "pslist failed"
        });
        await activeConn.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "12:00:04",
            SystemCpuPercent = 99.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(9, 1, null, "must_drop") }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal("error", store.GetSectionStatus(MonitorSection.Processes).State);
        Assert.Equal("ok", store.GetSectionStatus(MonitorSection.Connections).State);
        Assert.Equal(25.0, store.LatestCpuPercent);
        Assert.Equal("refreshed", store.Processes[0].Name);
    }

    [Fact]
    public void LiveProcessRow_SuppressesRedundantFormattedTextNotificationsWhenDisplayUnchanged()
    {
        var row = new LiveProcessRow { Pid = 42, Generation = 1 };
        row.Update("demo", null, 0, 8, 4, 100, privateKb: 1024, workingSetKb: 2048, cpuPercent: 0.01, cpuSeconds: 1.0, cpuTime: "0:00:01.000");

        var changed = new List<string>();
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) changed.Add(e.PropertyName);
        };

        row.Update("demo", null, 0, 8, 4, 100, privateKb: 1025, workingSetKb: 2049, cpuPercent: 0.02, cpuSeconds: 1.0, cpuTime: "0:00:01.000");

        Assert.Contains(nameof(LiveProcessRow.PrivateKb), changed);
        Assert.Contains(nameof(LiveProcessRow.WorkingSetKb), changed);
        Assert.Contains(nameof(LiveProcessRow.CpuPercent), changed);
        Assert.DoesNotContain(nameof(LiveProcessRow.PrivateText), changed);
        Assert.DoesNotContain(nameof(LiveProcessRow.WorkingSetText), changed);
        Assert.DoesNotContain(nameof(LiveProcessRow.CpuText), changed);
    }

    [Fact]
    public async Task ProcessesDefaultOrderAndIncrementalInsert_NeverEmitsResetOrMove()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        var actions = new List<NotifyCollectionChangedAction>();
        store.Processes.CollectionChanged += (_, e) => actions.Add(e.Action);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "13:00:00",
            SystemCpuPercent = 12.0,
            Rows = new List<RunnerProcessRowDto>
            {
                MakeProc(50, 1, null, "alpha", privateKb: 1000),
                MakeProc(10, 1, null, "zeta", privateKb: 4000),
                MakeProc(30, 1, null, "Beta", privateKb: 2000),
                MakeProc(20, 1, null, "beta", privateKb: 2000),
                MakeProc(25, 1, null, "Alpha", privateKb: 2000)
            }
        });

        Assert.Equal(new[] { 10, 25, 20, 30, 50 }, store.Processes.Select(p => p.Pid).ToArray());
        var row10 = store.Processes[0];
        var row30Gen1 = store.Processes[3];

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "13:00:02",
            SystemCpuPercent = 15.0,
            Rows = new List<RunnerProcessRowDto>
            {
                MakeProc(10, 1, null, "zeta", privateKb: 4096),
                MakeProc(25, 1, null, "Alpha", privateKb: 2000),
                MakeProc(20, 1, null, "beta", privateKb: 2000),
                MakeProc(30, 2, null, "Beta", privateKb: 2000),
                MakeProc(60, 1, null, "mid", privateKb: 3000),
                MakeProc(70, 1, null, "top", privateKb: 9000)
            }
        });

        Assert.Equal(new[] { 70, 10, 60, 25, 20, 30 }, store.Processes.Select(p => p.Pid).ToArray());
        Assert.Same(row10, store.Processes[1]);
        Assert.NotSame(row30Gen1, store.Processes[5]);
        Assert.Equal(2u, store.Processes[5].Generation);

        Assert.NotEmpty(actions);
        Assert.All(actions, a => Assert.True(
            a is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove,
            $"Unexpected CollectionChanged action '{a}'. A Reset or Move rebuilds every row of a bound table."));
    }

    [Fact]
    public async Task ConnectionsDefaultOrderAndIncrementalInsert_NeverEmitsResetOrMove()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        var actions = new List<NotifyCollectionChangedAction>();
        store.Connections.CollectionChanged += (_, e) => actions.Add(e.Action);

        await activeConn!.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent
        {
            TotalRawRows = 5,
            Ipv6RawRows = 1,
            Rows = new List<RunnerEndpointRowDto>
            {
                new() { Key = "k_tw", Protocol = "TCP", ProcessName = "app.exe", Pid = 100, State = "TIME_WAIT" },
                new() { Key = "k_est_b", Protocol = "TCP", ProcessName = "beta.exe", Pid = 50, State = "ESTABLISHED" },
                new() { Key = "k_est_a2", Protocol = "TCP", ProcessName = "Alpha.exe", Pid = 20, State = "ESTABLISHED" },
                new() { Key = "k_est_a1_z", Protocol = "TCP", ProcessName = "alpha.exe", Pid = 10, State = "ESTABLISHED" },
                new() { Key = "k_est_a1_a", Protocol = "TCP", ProcessName = "alpha.exe", Pid = 10, State = "ESTABLISHED" }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(
            new[] { "k_est_a1_a", "k_est_a1_z", "k_est_a2", "k_est_b", "k_tw" },
            store.Connections.Select(c => c.Key).ToArray());
        var estBetaRow = store.Connections[3];

        await activeConn.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent
        {
            TotalRawRows = 6,
            Ipv6RawRows = 2,
            Rows = new List<RunnerEndpointRowDto>
            {
                new() { Key = "k_listen", Protocol = "TCP", ProcessName = "svc.exe", Pid = 4, State = "LISTEN" },
                new() { Key = "k_est_b", Protocol = "TCP", ProcessName = "beta.exe", Pid = 50, State = "ESTABLISHED", Count = 9 },
                new() { Key = "k_est_a2", Protocol = "TCP", ProcessName = "Alpha.exe", Pid = 20, State = "ESTABLISHED" },
                new() { Key = "k_est_a1_z", Protocol = "TCP", ProcessName = "alpha.exe", Pid = 10, State = "ESTABLISHED" },
                new() { Key = "k_est_a1_a", Protocol = "TCP", ProcessName = "alpha.exe", Pid = 10, State = "ESTABLISHED" },
                new() { Key = "k_close", Protocol = "TCP", ProcessName = "z.exe", Pid = 1, State = "CLOSE_WAIT" }
            }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(
            new[] { "k_close", "k_est_a1_a", "k_est_a1_z", "k_est_a2", "k_est_b", "k_listen" },
            store.Connections.Select(c => c.Key).ToArray());
        Assert.Same(estBetaRow, store.Connections[4]);
        Assert.Equal(9, estBetaRow.Count);

        Assert.NotEmpty(actions);
        Assert.All(actions, a => Assert.True(
            a is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Remove,
            $"Unexpected CollectionChanged action '{a}' on Connections."));
    }

    [Fact]
    public void CachedPropertyChangedEventArgs_ReusedAcrossRepeatedUpdatesOnProcessAndConnectionRows()
    {
        var proc = new LiveProcessRow { Pid = 99, Generation = 1 };
        var procPass1 = new Dictionary<string, PropertyChangedEventArgs>(StringComparer.Ordinal);
        var procPass2 = new Dictionary<string, PropertyChangedEventArgs>(StringComparer.Ordinal);
        var targetProcDict = procPass1;
        proc.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) targetProcDict[e.PropertyName] = e;
        };

        proc.Update("procA", 1, 1, 8, 2, 10, privateKb: 2048, workingSetKb: 4096, cpuPercent: 1.5, cpuSeconds: 1.5, cpuTime: "0:00:01.500");
        targetProcDict = procPass2;
        proc.Update("procB", 2, 2, 10, 4, 20, privateKb: 8192, workingSetKb: 16384, cpuPercent: 4.5, cpuSeconds: 4.5, cpuTime: "0:00:04.500");

        string[] expectedProcProps =
        {
            nameof(LiveProcessRow.Name),
            nameof(LiveProcessRow.ParentPid),
            nameof(LiveProcessRow.Depth),
            nameof(LiveProcessRow.Priority),
            nameof(LiveProcessRow.Threads),
            nameof(LiveProcessRow.Handles),
            nameof(LiveProcessRow.PrivateKb),
            nameof(LiveProcessRow.PrivateText),
            nameof(LiveProcessRow.WorkingSetKb),
            nameof(LiveProcessRow.WorkingSetSortValue),
            nameof(LiveProcessRow.WorkingSetText),
            nameof(LiveProcessRow.CpuPercent),
            nameof(LiveProcessRow.CpuSortValue),
            nameof(LiveProcessRow.CpuText),
            nameof(LiveProcessRow.CpuSeconds),
            nameof(LiveProcessRow.CpuTime)
        };
        Assert.Equal(expectedProcProps.Length, procPass1.Count);
        Assert.Equal(expectedProcProps.Length, procPass2.Count);
        foreach (string prop in expectedProcProps)
        {
            Assert.Same(procPass1[prop], procPass2[prop]);
        }

        var conn = new LiveConnectionRow { Key = "k-cache" };
        var connPass1 = new Dictionary<string, PropertyChangedEventArgs>(StringComparer.Ordinal);
        var connPass2 = new Dictionary<string, PropertyChangedEventArgs>(StringComparer.Ordinal);
        var targetConnDict = connPass1;
        conn.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) targetConnDict[e.PropertyName] = e;
        };

        conn.Update("TCP", "a.exe", 10, "LISTEN", "0.0.0.0:80", "0.0.0.0:0", 2);
        targetConnDict = connPass2;
        conn.Update("TCPV6", "b.exe", 20, "ESTABLISHED", "[::1]:443", "[::1]:50000", 5);

        string[] expectedConnProps =
        {
            nameof(LiveConnectionRow.Protocol),
            nameof(LiveConnectionRow.ProcessName),
            nameof(LiveConnectionRow.Pid),
            nameof(LiveConnectionRow.State),
            nameof(LiveConnectionRow.LocalAddress),
            nameof(LiveConnectionRow.RemoteAddress),
            nameof(LiveConnectionRow.Count)
        };
        Assert.Equal(expectedConnProps.Length, connPass1.Count);
        Assert.Equal(expectedConnProps.Length, connPass2.Count);
        foreach (string prop in expectedConnProps)
        {
            Assert.Same(connPass1[prop], connPass2[prop]);
        }
    }

    [Fact]
    public async Task PartialErrorStatus_PreservedAcrossProcessFramesAndClearedOnlyByExplicitOk()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        await activeConn!.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "error",
            Section = "processes",
            Tool = "PsInfo",
            Message = "PsInfo failed to query physical memory"
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal("error", store.GetSectionStatus(MonitorSection.Processes).State);
        Assert.False(store.GetSectionStatus(MonitorSection.Processes).HasToolsAvailable);

        await SendProcessesAndWaitAsync(activeConn, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "14:00:00",
            SystemCpuPercent = 22.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(42, 1, null, "alive_proc") }
        });
        Assert.Single(store.Processes);
        Assert.Equal("error", store.GetSectionStatus(MonitorSection.Processes).State);
        Assert.Equal("PsInfo failed to query physical memory", store.GetSectionStatus(MonitorSection.Processes).Message);

        await activeConn.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "ok",
            Section = "processes",
            Tool = "pslist",
            Message = string.Empty
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal("ok", store.GetSectionStatus(MonitorSection.Processes).State);
        Assert.True(store.GetSectionStatus(MonitorSection.Processes).HasToolsAvailable);
    }

    [Fact]
    public async Task PausedRefresh_KeepsValidProcessFrameOnPartialError_ClearsOnFatalPslistError()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        store.Attach();
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        await SendProcessesAndWaitAsync(activeConn!, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "14:01:00",
            SystemCpuPercent = 10.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(1, 1, null, "initial") }
        });
        Assert.True(await store.SetPausedAsync(true));
        Assert.Equal(MonitorSubscriptionState.Paused, store.SubscriptionState);

        Assert.True(await store.RefreshOnceAsync());
        Assert.Equal(MonitorSubscriptionState.PausedRefreshing, store.SubscriptionState);

        await activeConn!.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "error",
            Section = "processes",
            Tool = "pslist -t",
            Message = "pslist -t timed out while building process tree"
        });
        await activeConn.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "error",
            Section = "processes",
            Tool = "PsInfo",
            Message = "PsInfo unavailable"
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

        Assert.Equal(MonitorSubscriptionState.PausedRefreshing, store.SubscriptionState);

        await SendProcessesAndWaitAsync(activeConn, store, new RunnerMonitorProcessesEvent
        {
            Timestamp = "14:01:02",
            SystemCpuPercent = 44.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(2, 1, null, "refreshed_with_partial_warn") }
        });
        Assert.Equal(44.0, store.LatestCpuPercent);
        Assert.Equal("refreshed_with_partial_warn", store.Processes[0].Name);
        Assert.Equal("error", store.GetSectionStatus(MonitorSection.Processes).State);

        Assert.True(await store.RefreshOnceAsync());
        await activeConn.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
        {
            State = "error",
            Section = "processes",
            Tool = "pslist",
            Message = "pslist returned no parseable process rows."
        });
        await activeConn.SendEventAsync("monitor.processes", new RunnerMonitorProcessesEvent
        {
            Timestamp = "14:01:04",
            SystemCpuPercent = 99.0,
            Rows = new List<RunnerProcessRowDto> { MakeProc(9, 1, null, "dropped_after_fatal") }
        });
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal(MonitorSubscriptionState.Paused, store.SubscriptionState);
        Assert.Equal(44.0, store.LatestCpuPercent);
        Assert.Equal("refreshed_with_partial_warn", store.Processes[0].Name);
    }

    [Fact]
    public async Task StatusEvent_RaisesTelemetryUpdatedUnlessItRepeatsOk()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        int raised = 0;
        MonitorSection watched = MonitorSection.Processes;
        SectionMonitorStatus statusAtEvent = default;
        store.TelemetryUpdated += (_, _) =>
        {
            raised++;
            statusAtEvent = store.GetSectionStatus(watched);
        };

        (MonitorSection Section, string State, string Message, int Raises)[] steps =
        [
            (MonitorSection.Processes, "ok", "", 0),
            (MonitorSection.Processes, "error", "pslist failed", 1),
            (MonitorSection.Processes, "error", "pslist failed", 1),
            (MonitorSection.Processes, "error", "pslist timed out", 1),
            (MonitorSection.Connections, "error", "pslist timed out", 1),
            (MonitorSection.Connections, "error", "pslist timed out", 1),
            (MonitorSection.Processes, "ok", "", 1),
            (MonitorSection.Processes, "ok", "", 0),
            (MonitorSection.Processes, "missing_tool", "pslist is missing", 1),
            (MonitorSection.Processes, "missing_tool", "pslist is missing", 1),
            (MonitorSection.Processes, "eula_required", "accept the EULA", 1),
            (MonitorSection.Processes, "eula_required", "accept the EULA", 1),
            (MonitorSection.Processes, "paused", "Live Monitor paused.", 1),
            (MonitorSection.Processes, "paused", "Live Monitor paused.", 1),
            (MonitorSection.Connections, "ok", "", 1)
        ];
        for (int i = 0; i < steps.Length; i++)
        {
            var (section, state, message, raises) = steps[i];
            raised = 0;
            watched = section;
            await activeConn!.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
            {
                State = state,
                Section = section == MonitorSection.Processes ? "processes" : "connections",
                Message = message
            });
            await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
            Assert.Equal((i, raises), (i, raised));
            if (raises == 1)
            {
                // A handler must already find the status that the event announces.
                Assert.Equal((i, new SectionMonitorStatus(state is "ok" or "paused", state, message)), (i, statusAtEvent));
            }
        }

        raised = 0;
        for (int tick = 0; tick < 3; tick++)
        {
            await activeConn!.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent { State = "ok", Section = "connections" });
            await activeConn.SendEventAsync("monitor.endpoints", new RunnerMonitorEndpointsEvent());
        }
        await MockRunnerPipeServer.FlushEventsBarrierAsync(client);
        Assert.Equal(3, raised);
    }

    [Fact]
    public async Task RepeatedFatalStatus_RaisesTelemetryUpdatedWhenItClearsThePausedRefresh()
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
        var helloReply = await client.ConnectAndHelloAsync();
        await connReady.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);
        store.Attach();
        Assert.True(await store.SetPausedAsync(true));

        int raised = 0;
        store.TelemetryUpdated += (_, _) => raised++;
        for (int refresh = 1; refresh <= 2; refresh++)
        {
            Assert.True(await store.RefreshOnceAsync());
            Assert.Equal(MonitorSubscriptionState.PausedRefreshing, store.SubscriptionState);

            await activeConn!.SendEventAsync("monitor.status", new RunnerMonitorStatusEvent
            {
                State = "error",
                Section = "processes",
                Tool = "pslist",
                Message = "pslist failed"
            });
            await MockRunnerPipeServer.FlushEventsBarrierAsync(client);

            Assert.Equal(MonitorSubscriptionState.Paused, store.SubscriptionState);
            Assert.Equal(refresh, raised);
        }
    }

    [Fact]
    public async Task DoubleFailedSectionSwitchRollsBackToConfirmedState_AndDetachDuringReconnectStopsRunner()
    {
        var attachConfirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail1Arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail2Arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFail1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFail2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropConn1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn2ReplayArrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConn2Replay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn2StopReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                if (req.Type == "monitor.set")
                {
                    string? sec = req.Data.TryGetProperty("section", out var sEl) && sEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? sEl.GetString()
                        : null;
                    bool paused = req.Data.TryGetProperty("paused", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.True;

                    if (conn.ConnectionIndex == 1)
                    {
                        if (sec == "processes")
                        {
                            await conn.SendOkAsync(req.Id, new { }, ct);
                            attachConfirmed.TrySetResult(true);
                        }
                        else if (sec == "connections" && !paused)
                        {
                            fail1Arrived.TrySetResult(true);
                            _ = Task.Run(async () =>
                            {
                                await releaseFail1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                                await conn.SendErrorAsync(req.Id, "monitor_error", "fail 1", ct);
                            }, ct);
                        }
                        else if (sec == "connections")
                        {
                            fail2Arrived.TrySetResult(true);
                            _ = Task.Run(async () =>
                            {
                                await releaseFail2.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                                await conn.SendErrorAsync(req.Id, "monitor_error", "fail 2", ct);
                            }, ct);
                        }
                    }
                    else
                    {
                        if (sec == "processes")
                        {
                            conn2ReplayArrived.TrySetResult(true);
                            await releaseConn2Replay.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                            await conn.SendOkAsync(req.Id, new { }, ct);
                        }
                        else if (sec is null && !paused)
                        {
                            await conn.SendOkAsync(req.Id, new { }, ct);
                            conn2StopReceived.TrySetResult(true);
                        }
                        else
                        {
                            await conn.SendOkAsync(req.Id, new { }, ct);
                        }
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
        var helloReply = await client.ConnectAndHelloAsync();
        using var store = new SysinternalsMonitorStore(client, helloReply.Hardware);

        store.Attach();
        await attachConfirmed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(MonitorSection.Processes, store.ActiveSection);

        var tFail1 = store.SetActiveSectionAsync(MonitorSection.Connections);
        await fail1Arrived.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var tFail2 = store.SetPausedAsync(true);
        await fail2Arrived.Task.WaitAsync(TimeSpan.FromSeconds(3));

        releaseFail1.TrySetResult(true);
        Assert.False(await tFail1.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(MonitorSection.Connections, store.ActiveSection);
        Assert.True(store.IsPaused);

        releaseFail2.TrySetResult(true);
        Assert.False(await tFail2.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(MonitorSection.Processes, store.ActiveSection);
        Assert.False(store.IsPaused);
        Assert.Equal(MonitorSubscriptionState.Active, store.SubscriptionState);

        dropConn1.TrySetResult(true);
        _ = client.SendRequestAsync("ping", new { }, timeout: TimeSpan.FromSeconds(2));

        await conn2ReplayArrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.Detach();
        Assert.Equal(MonitorSubscriptionState.Detached, store.SubscriptionState);

        releaseConn2Replay.TrySetResult(true);
        await conn2StopReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static RunnerProcessRowDto MakeProc(
        int pid,
        uint gen,
        int? parentPid,
        string name,
        long privateKb = 1024,
        long? workingSetKb = null,
        double? cpuPercent = null) => new()
        {
            Pid = pid,
            Gen = gen,
            ParentPid = parentPid,
            Depth = parentPid is null ? 0 : 1,
            Name = name,
            Priority = 8,
            Threads = 4,
            Handles = 100,
            PrivateKb = privateKb,
            WorkingSetKb = workingSetKb,
            CpuPercent = cpuPercent,
            CpuSeconds = 1.0,
            CpuTime = "0:00:01.000"
        };

    private static async Task SendProcessesAndWaitAsync(
        MockPipeConnection conn,
        SysinternalsMonitorStore store,
        RunnerMonitorProcessesEvent payload)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(object? sender, EventArgs e) => tcs.TrySetResult(true);
        store.TelemetryUpdated += Handler;
        try
        {
            await conn.SendEventAsync("monitor.processes", payload);
            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            store.TelemetryUpdated -= Handler;
        }
    }
}
