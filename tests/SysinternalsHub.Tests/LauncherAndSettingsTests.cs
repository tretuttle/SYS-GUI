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

        var startRes = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
        Assert.True(startRes.Success);
        Assert.True(launcher.IsAcquireActive);
        var busyRes = await launcher.StartAcquireAsync(AcquireEdition.Store, upgrade: false);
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
    public async Task SettingsService_PatchDetailedAsync_DistinguishesTimeoutFromFailure()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);

            while (await conn.ReadRequestAsync(ct) is { } req)
            {
                string? theme = req.Data.TryGetProperty("theme", out var t) ? t.GetString() : null;
                if (theme == "Dark")
                    await conn.SendErrorAsync(req.Id, "timeout", "Request timed out.", ct);
                else if (theme == "Light")
                    await conn.SendErrorAsync(req.Id, "settings_error", "Write failed.", ct);
                else
                    await conn.SendOkAsync(req.Id, new HubSettings { Theme = theme ?? "Default" }, ct);
            }
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var helloReply = await client.ConnectAndHelloAsync();
        var settings = new SettingsService(client, helloReply.Settings);

        Assert.Equal(SettingsPatchOutcome.TimedOut, await settings.PatchDetailedAsync(new RunnerSettingsPatch { Theme = "Dark" }));
        Assert.Equal(SettingsPatchOutcome.Failed, await settings.PatchDetailedAsync(new RunnerSettingsPatch { Theme = "Light" }));
        Assert.Equal(SettingsPatchOutcome.Saved, await settings.PatchDetailedAsync(new RunnerSettingsPatch { Theme = "Default" }));
    }

    [Fact]
    public async Task RunnerClient_WhenDisconnected_ReturnsPlainLanguageMessage()
    {
        await using var server = new MockRunnerPipeServer(async (conn, ct) =>
        {
            var hello = await conn.ReadRequestAsync(ct);
            if (hello is null) return;
            await conn.SendOkAsync(hello.Id, MockRunnerPipeServer.DefaultHelloPayload(), ct);
        });

        using var client = new RunnerClient(server.PipeName, server.ServerPid);
        var reply = await client.SendShellOpenAsync("tools_folder");

        Assert.False(reply.Ok);
        Assert.Equal("disconnected", reply.Error?.Code);
        Assert.DoesNotContain("SysHub Runner", reply.Error?.Message ?? string.Empty);
        Assert.Contains("reconnecting", reply.Error?.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Acquire_RecordsRequestedEditionOnAcquireResult()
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

        Assert.True((await launcher.StartAcquireAsync(AcquireEdition.WinGetPortable, upgrade: false)).Success);
        var exitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.AcquireExit += _ => exitTcs.TrySetResult(true);
        await activeConn!.SendEventAsync("acquire.exit", new RunnerAcquireExitEvent
        {
            ExitCode = 0,
            Installed = true,
            Message = "Portable installed."
        });
        await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(AcquireEdition.WinGetPortable, launcher.LastAcquireEdition);
    }
}
