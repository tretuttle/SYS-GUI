using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Xunit;

namespace SysinternalsHub.Tests;

public sealed class RunnerProtocolTests
{
    [Fact]
    public void Hello_RequestAndReply_RoundTripMatchesProtocolRs()
    {
        var reqJson = JsonSerializer.Serialize(new
        {
            id = 1L,
            type = "hello",
            data = new
            {
                protocolVersion = RunnerProtocol.ProtocolVersion,
                role = "ui",
                version = RunnerProtocol.UiVersion
            }
        }, RunnerProtocol.JsonOptions);

        using (var reqDoc = JsonDocument.Parse(reqJson))
        {
            var root = reqDoc.RootElement;
            Assert.Equal(1L, root.GetProperty("id").GetInt64());
            Assert.Equal("hello", root.GetProperty("type").GetString());
            var data = root.GetProperty("data");
            Assert.Equal(1, data.GetProperty("protocolVersion").GetInt32());
            Assert.Equal("ui", data.GetProperty("role").GetString());
            Assert.Equal("1.0.0", data.GetProperty("version").GetString());
        }

        const string rustHelloReplyJson = """
        {
          "protocolVersion": 1,
          "runnerPid": 4242,
          "role": "ui",
          "isElevated": true,
          "settings": {
            "theme": "Dark",
            "backdrop": "Acrylic",
            "autoAcceptEula": false,
            "defaultRunElevated": true,
            "preferWindowsTerminal": false,
            "minimizeToTray": true,
            "customToolsDirectory": "C:\\Tools\\Sysinternals",
            "pinnedToolIds": ["procexp", "tcpview"],
            "recentToolIds": ["pslist"]
          },
          "catalog": {
            "installInfo": {
              "isFound": true,
              "isStorePackage": true,
              "isWingetPortable": false,
              "packageFamilyName": "Microsoft.SysinternalsSuite_8wekyb3d8bbwe",
              "packageFullName": "Microsoft.SysinternalsSuite_2026.12.0.0_x64__8wekyb3d8bbwe",
              "version": "2026.12.0.0",
              "installLocation": "C:\\Program Files\\WindowsApps\\Pkg",
              "toolsDirectory": "C:\\Program Files\\WindowsApps\\Pkg\\Tools",
              "resourcesDirectory": "C:\\Program Files\\WindowsApps\\Pkg\\Resources",
              "signatureStatus": "Microsoft signed",
              "powerToysInstalled": true,
              "windowsTerminalAvailable": true,
              "isRunningElevated": true,
              "totalToolsCount": 76,
              "guiToolsCount": 26,
              "cliToolsCount": 50
            },
            "categories": [],
            "tools": []
          },
          "hardware": {
            "physicalMemoryMb": 32768,
            "physicalMemoryGb": 32.0,
            "logicalCores": 16,
            "processorModel": "AMD Ryzen 9 9950X"
          },
          "acquireActive": true
        }
        """;

        var hello = JsonSerializer.Deserialize<RunnerHelloReply>(rustHelloReplyJson, RunnerProtocol.JsonOptions);
        Assert.NotNull(hello);
        Assert.Equal(1, hello.ProtocolVersion);
        Assert.Equal(4242u, hello.RunnerPid);
        Assert.True(hello.IsElevated);
        Assert.True(hello.AcquireActive);

        Assert.NotNull(hello.Settings);
        Assert.Equal("Dark", hello.Settings.Theme);
        Assert.Equal("Acrylic", hello.Settings.Backdrop);
        Assert.False(hello.Settings.AutoAcceptEula);
        Assert.True(hello.Settings.DefaultRunElevated);
        Assert.False(hello.Settings.PreferWindowsTerminal);
        Assert.True(hello.Settings.MinimizeToTray);
        Assert.Equal(@"C:\Tools\Sysinternals", hello.Settings.CustomToolsDirectory);
        Assert.Equal(new[] { "procexp", "tcpview" }, hello.Settings.PinnedToolIds);
        Assert.Equal(new[] { "pslist" }, hello.Settings.RecentToolIds);

        Assert.NotNull(hello.Catalog);
        Assert.True(hello.Catalog.InstallInfo.IsFound);
        Assert.True(hello.Catalog.InstallInfo.IsStorePackage);
        Assert.False(hello.Catalog.InstallInfo.IsWinGetPortable);
        Assert.Equal("2026.12.0.0", hello.Catalog.InstallInfo.Version);
        Assert.Equal(76, hello.Catalog.InstallInfo.TotalToolsCount);

        Assert.NotNull(hello.Hardware);
        Assert.Equal(32.0, hello.Hardware.PhysicalMemoryGb);
        Assert.Equal(16, hello.Hardware.LogicalCores);
        Assert.Equal("AMD Ryzen 9 9950X", hello.Hardware.ProcessorModel);

        var reserialized = JsonSerializer.Serialize(hello, RunnerProtocol.JsonOptions);
        using var rtDoc = JsonDocument.Parse(reserialized);
        Assert.True(rtDoc.RootElement.TryGetProperty("protocolVersion", out _));
        Assert.True(rtDoc.RootElement.TryGetProperty("runnerPid", out _));
        Assert.True(rtDoc.RootElement.TryGetProperty("isElevated", out _));
        Assert.True(rtDoc.RootElement.TryGetProperty("acquireActive", out _));
    }

    [Fact]
    public void SettingsPatch_CamelCaseAndNullOmission_MatchesSettingsRs()
    {
        var patch = new RunnerSettingsPatch
        {
            Theme = "Light",
            MinimizeToTray = true,
            CustomToolsDirectory = @"C:\Custom\Sys",
            PinnedToolIds = new List<string> { "procexp", "Procmon" }
        };

        string json = JsonSerializer.Serialize(patch, RunnerProtocol.JsonOptions);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Assert.Equal("Light", root.GetProperty("theme").GetString());
            Assert.True(root.GetProperty("minimizeToTray").GetBoolean());
            Assert.Equal(@"C:\Custom\Sys", root.GetProperty("customToolsDirectory").GetString());
            Assert.Equal(2, root.GetProperty("pinnedToolIds").GetArrayLength());

            Assert.False(root.TryGetProperty("backdrop", out _));
            Assert.False(root.TryGetProperty("autoAcceptEula", out _));
            Assert.False(root.TryGetProperty("defaultRunElevated", out _));
            Assert.False(root.TryGetProperty("preferWindowsTerminal", out _));
        }

        var roundTrip = JsonSerializer.Deserialize<RunnerSettingsPatch>(json, RunnerProtocol.JsonOptions);
        Assert.NotNull(roundTrip);
        Assert.Equal("Light", roundTrip.Theme);
        Assert.Null(roundTrip.Backdrop);
        Assert.True(roundTrip.MinimizeToTray);
        Assert.Equal(@"C:\Custom\Sys", roundTrip.CustomToolsDirectory);
        Assert.Equal(new[] { "procexp", "Procmon" }, roundTrip.PinnedToolIds);
    }

    [Fact]
    public void PinSet_MonitorSet_RunStart_RunCancel_AcquireStart_WireNamesMatchProtocolRs()
    {
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { toolId = "procexp", pinned = true }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("procexp", doc.RootElement.GetProperty("toolId").GetString());
            Assert.True(doc.RootElement.GetProperty("pinned").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { section = "processes", paused = false }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("processes", doc.RootElement.GetProperty("section").GetString());
            Assert.False(doc.RootElement.GetProperty("paused").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { section = (string?)null, paused = false }, RunnerProtocol.JsonOptions)))
        {
            Assert.False(doc.RootElement.TryGetProperty("section", out _));
            Assert.False(doc.RootElement.GetProperty("paused").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { runId = "run-1", toolId = "pslist", arguments = "-t" }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("run-1", doc.RootElement.GetProperty("runId").GetString());
            Assert.Equal("pslist", doc.RootElement.GetProperty("toolId").GetString());
            Assert.Equal("-t", doc.RootElement.GetProperty("arguments").GetString());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { runId = "run-1" }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("run-1", doc.RootElement.GetProperty("runId").GetString());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { edition = "store", upgrade = true }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("store", doc.RootElement.GetProperty("edition").GetString());
            Assert.True(doc.RootElement.GetProperty("upgrade").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { toolId = "procexp", elevated = (bool?)true, arguments = "/t", forceTerminal = false }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("procexp", doc.RootElement.GetProperty("toolId").GetString());
            Assert.True(doc.RootElement.GetProperty("elevated").GetBoolean());
            Assert.Equal("/t", doc.RootElement.GetProperty("arguments").GetString());
            Assert.False(doc.RootElement.GetProperty("forceTerminal").GetBoolean());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { target = "tool_docs", toolId = "pslist" }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("tool_docs", doc.RootElement.GetProperty("target").GetString());
            Assert.Equal("pslist", doc.RootElement.GetProperty("toolId").GetString());
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { hwnd = 123456L }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal(123456L, doc.RootElement.GetProperty("hwnd").GetInt64());
        }
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { reason = "user_close" }, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("user_close", doc.RootElement.GetProperty("reason").GetString());
        }
    }

    [Fact]
    public void RunAndAcquireEvents_RoundTripMatchesProtocolRs()
    {
        const string runOutJson = """{"runId":"r-9","seq":17,"stream":"stderr","text":"hello\n"}""";
        var runOut = JsonSerializer.Deserialize<RunnerRunOutputEvent>(runOutJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal("r-9", runOut.RunId);
        Assert.Equal(17UL, runOut.Seq);
        Assert.Equal("stderr", runOut.Stream);
        Assert.Equal("hello\n", runOut.Text);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(runOut, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("r-9", doc.RootElement.GetProperty("runId").GetString());
            Assert.Equal(17UL, doc.RootElement.GetProperty("seq").GetUInt64());
            Assert.Equal("stderr", doc.RootElement.GetProperty("stream").GetString());
            Assert.Equal("hello\n", doc.RootElement.GetProperty("text").GetString());
        }

        const string runExitJson = """{"runId":"r-9","exitCode":2,"timedOut":true,"cancelled":false,"durationMs":1234}""";
        var runExit = JsonSerializer.Deserialize<RunnerRunExitEvent>(runExitJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal("r-9", runExit.RunId);
        Assert.Equal(2, runExit.ExitCode);
        Assert.True(runExit.TimedOut);
        Assert.False(runExit.Cancelled);
        Assert.Equal(1234UL, runExit.DurationMs);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(runExit, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("r-9", doc.RootElement.GetProperty("runId").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("exitCode").GetInt32());
            Assert.True(doc.RootElement.GetProperty("timedOut").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("cancelled").GetBoolean());
            Assert.Equal(1234UL, doc.RootElement.GetProperty("durationMs").GetUInt64());
        }

        const string acqOutJson = """{"seq":3,"stream":"stdout","text":"Downloading..."}""";
        var acqOut = JsonSerializer.Deserialize<RunnerAcquireOutputEvent>(acqOutJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal("stdout", acqOut.Stream);
        Assert.Equal("Downloading...", acqOut.Text);

        const string acqExitJson = """{"exitCode":0,"timedOut":false,"cancelled":false,"installed":true,"message":"Installed cleanly."}""";
        var acqExit = JsonSerializer.Deserialize<RunnerAcquireExitEvent>(acqExitJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal(0, acqExit.ExitCode);
        Assert.False(acqExit.TimedOut);
        Assert.False(acqExit.Cancelled);
        Assert.True(acqExit.Installed);
        Assert.Equal("Installed cleanly.", acqExit.Message);
    }

    [Fact]
    public void MonitorProcesses_MonitorEndpoints_MonitorHardware_RoundTripMatchesProtocolRs()
    {
        const string procJson = """
        {
          "timestamp": "12:34:56",
          "systemCpuPercent": 24.5,
          "totalPrivateGb": 14.25,
          "privateMemoryPercent": 44.5,
          "physicalMemoryGb": 32.0,
          "sampleDurationMs": 210,
          "intervalMs": 2000,
          "treeRefreshed": true,
          "topPrivateConsumers": [
            { "label": "msedge", "valueMb": 1420.5 }
          ],
          "rows": [
            {
              "pid": 1234,
              "gen": 3,
              "parentPid": 4,
              "depth": 2,
              "name": "procexp64",
              "priority": 8,
              "threads": 14,
              "handles": 512,
              "privateKb": 65536,
              "workingSetKb": 98304,
              "cpuPercent": 3.2,
              "cpuSeconds": 12.75,
              "cpuTime": "0:00:12.750",
              "elapsedSeconds": 3600.0
            }
          ]
        }
        """;

        var procEv = JsonSerializer.Deserialize<RunnerMonitorProcessesEvent>(procJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal("12:34:56", procEv.Timestamp);
        Assert.Equal(24.5, procEv.SystemCpuPercent);
        Assert.Equal(14.25, procEv.TotalPrivateGb);
        Assert.Equal(44.5, procEv.PrivateMemoryPercent);
        Assert.Equal(32.0, procEv.PhysicalMemoryGb);
        Assert.Single(procEv.TopPrivateConsumers);
        Assert.Equal("msedge", procEv.TopPrivateConsumers[0].Label);
        Assert.Equal(1420.5, procEv.TopPrivateConsumers[0].ValueMb);

        var row = Assert.Single(procEv.Rows);
        Assert.Equal(1234, row.Pid);
        Assert.Equal(3u, row.Gen);
        Assert.Equal(4, row.ParentPid);
        Assert.Equal(2, row.Depth);
        Assert.Equal("procexp64", row.Name);
        Assert.Equal(8, row.Priority);
        Assert.Equal(14, row.Threads);
        Assert.Equal(512, row.Handles);
        Assert.Equal(65536L, row.PrivateKb);
        Assert.Equal(98304L, row.WorkingSetKb);
        Assert.Equal(3.2, row.CpuPercent);
        Assert.Equal(12.75, row.CpuSeconds);
        Assert.Equal("0:00:12.750", row.CpuTime);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(procEv, RunnerProtocol.JsonOptions)))
        {
            var r0 = doc.RootElement.GetProperty("rows")[0];
            Assert.Equal(3u, r0.GetProperty("gen").GetUInt32());
            Assert.Equal(4, r0.GetProperty("parentPid").GetInt32());
            Assert.Equal(65536L, r0.GetProperty("privateKb").GetInt64());
            Assert.Equal(98304L, r0.GetProperty("workingSetKb").GetInt64());
            Assert.Equal(3.2, r0.GetProperty("cpuPercent").GetDouble());
            Assert.Equal("0:00:12.750", r0.GetProperty("cpuTime").GetString());
        }

        const string endpJson = """
        {
          "timestamp": "12:34:58",
          "totalRawRows": 240,
          "ipv4RawRows": 196,
          "ipv6RawRows": 44,
          "sampleDurationMs": 180,
          "intervalMs": 3000,
          "rows": [
            {
              "key": "TCP|444|ESTABLISHED|127.0.0.1:443|10.0.0.2:51000",
              "protocol": "TCPV6",
              "processName": "svchost.exe",
              "pid": 444,
              "state": "ESTABLISHED",
              "localAddress": "[::1]:443",
              "remoteAddress": "[::1]:51000",
              "count": 3
            }
          ]
        }
        """;

        var endpEv = JsonSerializer.Deserialize<RunnerMonitorEndpointsEvent>(endpJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal(240, endpEv.TotalRawRows);
        Assert.Equal(44, endpEv.Ipv6RawRows);
        var er = Assert.Single(endpEv.Rows);
        Assert.Equal("TCPV6", er.Protocol);
        Assert.Equal("svchost.exe", er.ProcessName);
        Assert.Equal(444, er.Pid);
        Assert.Equal("ESTABLISHED", er.State);
        Assert.Equal("[::1]:443", er.LocalAddress);
        Assert.Equal("[::1]:51000", er.RemoteAddress);
        Assert.Equal(3, er.Count);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(endpEv, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal(240, doc.RootElement.GetProperty("totalRawRows").GetInt32());
            Assert.Equal(44, doc.RootElement.GetProperty("ipv6RawRows").GetInt32());
            var e0 = doc.RootElement.GetProperty("rows")[0];
            Assert.Equal("svchost.exe", e0.GetProperty("processName").GetString());
            Assert.Equal("[::1]:443", e0.GetProperty("localAddress").GetString());
            Assert.Equal("[::1]:51000", e0.GetProperty("remoteAddress").GetString());
        }

        const string hwJson = """{"physicalMemoryMb":65536,"physicalMemoryGb":64.0,"logicalCores":24,"processorModel":"Intel Core Ultra 9"}""";
        var hw = JsonSerializer.Deserialize<RunnerHardwareInfo>(hwJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal(64.0, hw.PhysicalMemoryGb);
        Assert.Equal(24, hw.LogicalCores);
        Assert.Equal("Intel Core Ultra 9", hw.ProcessorModel);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(hw, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal(64.0, doc.RootElement.GetProperty("physicalMemoryGb").GetDouble());
            Assert.Equal(24, doc.RootElement.GetProperty("logicalCores").GetInt32());
            Assert.Equal("Intel Core Ultra 9", doc.RootElement.GetProperty("processorModel").GetString());
        }
    }

    [Fact]
    public void CatalogChanged_UiActivate_MonitorStatus_ToolLaunched_RoundTripMatchesProtocolRs()
    {
        const string catalogJson = """
        {
          "installInfo": {
            "isFound": true,
            "isStorePackage": false,
            "isWingetPortable": true,
            "packageFullName": "",
            "version": "WinGet Portable",
            "toolsDirectory": "C:\\Users\\Test\\AppData\\Local\\Microsoft\\WinGet\\Packages\\Sysinternals",
            "resourcesDirectory": "",
            "signatureStatus": "Authenticode",
            "powerToysInstalled": false,
            "windowsTerminalAvailable": true,
            "isRunningElevated": false,
            "totalToolsCount": 1,
            "guiToolsCount": 0,
            "cliToolsCount": 1
          },
          "tools": [
            {
              "id": "pslist",
              "displayName": "PsList",
              "executableName": "pslist.exe",
              "fullExecutablePath": "C:\\Tools\\pslist.exe",
              "aliasName": "pslist",
              "isGui": false,
              "skipEula": false,
              "usesUnpackagedWrapper": false,
              "category": "process",
              "shortDescription": "Show process stats",
              "longDescription": "Detailed process stats",
              "howToUse": "Run pslist",
              "docsUrl": "https://learn.microsoft.com/en-us/sysinternals/downloads/pslist",
              "requiresAdminRecommended": false,
              "iconPath": null,
              "fallbackGlyph": "\uE756",
              "presets": [
                { "label": "Tree", "arguments": "-t", "description": "Show process tree" }
              ],
              "fileSizeBytes": 245760,
              "fileVersion": "1.40",
              "isInstalled": true,
              "isPinned": true
            }
          ]
        }
        """;

        var snap = JsonSerializer.Deserialize<RunnerDiscoverySnapshot>(catalogJson, RunnerProtocol.JsonOptions)!;
        Assert.True(snap.InstallInfo.IsFound);
        Assert.True(snap.InstallInfo.IsWinGetPortable);
        Assert.Equal("WinGet Portable", snap.InstallInfo.Version);
        var tool = Assert.Single(snap.Tools);
        Assert.Equal("pslist", tool.Id);
        Assert.Equal("PsList", tool.DisplayName);
        Assert.Equal("pslist.exe", tool.ExecutableName);
        Assert.Equal("process", tool.Category);
        Assert.Equal(245760L, tool.FileSizeBytes);
        Assert.Equal("1.40", tool.FileVersion);
        Assert.True(tool.IsInstalled);
        Assert.True(tool.IsPinned);
        var preset = Assert.Single(tool.Presets);
        Assert.Equal("Tree", preset.Label);
        Assert.Equal("-t", preset.Arguments);
        Assert.Equal("Show process tree", preset.Description);

        var actWithTarget = JsonSerializer.Deserialize<RunnerUiActivateEvent>("""{"target":"tool:procexp"}""", RunnerProtocol.JsonOptions)!;
        Assert.Equal("tool:procexp", actWithTarget.Target);
        var actEmpty = JsonSerializer.Deserialize<RunnerUiActivateEvent>("""{}""", RunnerProtocol.JsonOptions)!;
        Assert.Null(actEmpty.Target);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(actWithTarget, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("tool:procexp", doc.RootElement.GetProperty("target").GetString());
        }

        var status = JsonSerializer.Deserialize<RunnerMonitorStatusEvent>("""{"state":"eula_required","tool":"pslist","message":"Accept EULA"}""", RunnerProtocol.JsonOptions)!;
        Assert.Equal("eula_required", status.State);
        Assert.Equal("pslist", status.Tool);
        Assert.Equal("Accept EULA", status.Message);

        var launched = JsonSerializer.Deserialize<RunnerToolLaunchedEvent>("""{"toolId":"procexp","displayName":"Process Explorer","message":"Launched"}""", RunnerProtocol.JsonOptions)!;
        Assert.Equal("Process Explorer", launched.DisplayName);

        var quitting = JsonSerializer.Deserialize<RunnerAppQuittingEvent>("""{"reason":"tray_exit"}""", RunnerProtocol.JsonOptions)!;
        Assert.Equal("tray_exit", quitting.Reason);

        var msgReply = JsonSerializer.Deserialize<RunnerMessageReply>("""{"message":"Opened folder"}""", RunnerProtocol.JsonOptions)!;
        Assert.Equal("Opened folder", msgReply.Message);
    }

    [Fact]
    public void RunnerReply_DeserializeData_HandlesNullUndefinedAndTypedPayloads()
    {
        var nullReply = new RunnerReply { Re = 1, Ok = true, Data = null };
        Assert.Null(nullReply.DeserializeData<RunnerMessageReply>());

        using var jsonNullDoc = JsonDocument.Parse("null");
        var jsonNullReply = new RunnerReply { Re = 2, Ok = true, Data = jsonNullDoc.RootElement.Clone() };
        Assert.Null(jsonNullReply.DeserializeData<RunnerMessageReply>());

        using var validDoc = JsonDocument.Parse("""{"message":"ok"}""");
        var validReply = new RunnerReply { Re = 3, Ok = true, Data = validDoc.RootElement.Clone() };
        Assert.Equal("ok", validReply.DeserializeData<RunnerMessageReply>()?.Message);
    }

    [Fact]
    public void ProtocolParity_IsWingetPortableCasing_MonitorStatusSection_AndMaxInboundCap()
    {
        Assert.Equal(65536, RunnerProtocol.MaxClientToRunnerFrameBytes);

        var install = new RunnerInstallInfo { IsWinGetPortable = true };
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(install, RunnerProtocol.JsonOptions)))
        {
            Assert.True(doc.RootElement.TryGetProperty("isWingetPortable", out var prop));
            Assert.True(prop.GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("isWinGetPortable", out _));
        }

        const string statusJson = """{"state":"error","section":"connections","tool":"tcpvcon","message":"Failed"}""";
        var status = JsonSerializer.Deserialize<RunnerMonitorStatusEvent>(statusJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal("error", status.State);
        Assert.Equal("connections", status.Section);
        Assert.Equal("tcpvcon", status.Tool);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(status, RunnerProtocol.JsonOptions)))
        {
            Assert.Equal("connections", doc.RootElement.GetProperty("section").GetString());
        }
    }

    [Fact]
    public void ProcessInspectorDtos_RoundTripMatchesRustWireSchema()
    {
        const string inspectReplyJson = """
        {
          "sessionId": 7,
          "pid": 1234,
          "gen": 2,
          "processState": "alive",
          "isProtected": false,
          "imagePath": "C:\\Program Files\\App\\app.exe",
          "overview": {
            "imagePath": "C:\\Program Files\\App\\app.exe",
            "commandLine": "\"C:\\Program Files\\App\\app.exe\" --flag",
            "isProtected": false
          },
          "signature": {
            "status": "ready",
            "verified": "Signed",
            "isSigned": true,
            "date": "12:00 PM 1/1/2026",
            "publisher": "Microsoft Corporation",
            "company": "Microsoft",
            "description": "Test App",
            "product": "SysHub",
            "productVersion": "1.0.0",
            "fileVersion": "1.0.0.0",
            "machineType": "64-bit"
          },
          "dlls": {
            "status": "ready",
            "commandLine": "\"C:\\Program Files\\App\\app.exe\" --flag",
            "totalCount": 2,
            "rows": [
              { "baseAddress": "0x00007ff600000000", "sizeBytes": 65536, "sizeHex": "0x10000", "path": "C:\\Windows\\System32\\ntdll.dll" },
              { "baseAddress": "0x00007ff600100000", "sizeBytes": 2097152, "sizeHex": "0x200000", "path": "C:\\Windows\\System32\\kernel32.dll" }
            ]
          },
          "handles": {
            "status": "truncated_ready",
            "totalCount": 5200,
            "returnedCount": 4000,
            "truncated": true,
            "typeCounts": { "File": 3000, "Key": 2200 },
            "rows": [
              { "handle": "0x44", "type": "File", "shareFlags": "RW", "access": "0x120089", "name": "\\Device\\HarddiskVolume3\\test.txt" }
            ]
          },
          "cliCommands": {
            "signature": "sigcheck -nobanner -q -c -utf8 \"C:\\Program Files\\App\\app.exe\"",
            "dlls": "Listdlls 1234 -nobanner",
            "handles": "handle -a -g -v -p 1234 -nobanner",
            "kill": "pskill -nobanner 1234"
          }
        }
        """;

        var inspect = JsonSerializer.Deserialize<RunnerMonitorInspectReply>(inspectReplyJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal(7UL, inspect.SessionId);
        Assert.Equal(1234u, inspect.Pid);
        Assert.Equal(2u, inspect.Gen);
        Assert.Equal("alive", inspect.ProcessState);
        Assert.False(inspect.IsProtected);
        Assert.Equal(@"C:\Program Files\App\app.exe", inspect.ImagePath);
        Assert.NotNull(inspect.Signature);
        Assert.True(inspect.Signature!.IsSigned);
        Assert.Equal("Microsoft Corporation", inspect.Signature.Publisher);

        Assert.NotNull(inspect.Dlls);
        Assert.Equal(2, inspect.Dlls!.TotalCount);
        Assert.Equal("ntdll.dll", inspect.Dlls.Rows[0].FileName);
        Assert.Equal("64 KB", inspect.Dlls.Rows[0].SizeText);
        Assert.Equal("2.00 MB", inspect.Dlls.Rows[1].SizeText);

        Assert.NotNull(inspect.Handles);
        Assert.Equal("truncated_ready", inspect.Handles!.Status);
        Assert.Equal(5200, inspect.Handles.TotalCount);
        Assert.Equal(4000, inspect.Handles.ReturnedCount);
        Assert.True(inspect.Handles.Truncated);
        Assert.Equal(3000, inspect.Handles.TypeCounts["File"]);
        Assert.Single(inspect.Handles.Rows);
        Assert.Equal("0x44", inspect.Handles.Rows[0].Handle);

        Assert.Equal("pskill -nobanner 1234", inspect.CliCommands.Kill);

        var cancelReply = JsonSerializer.Deserialize<RunnerMonitorInspectCancelReply>("""{"cancelled":true}""", RunnerProtocol.JsonOptions)!;
        Assert.True(cancelReply.Cancelled);

        var killReply = JsonSerializer.Deserialize<RunnerMonitorKillReply>(
            """{"pid":1234,"tree":true,"exitCode":0,"cliCommand":"","message":"Killed tree"}""",
            RunnerProtocol.JsonOptions)!;
        Assert.Equal(1234u, killReply.Pid);
        Assert.True(killReply.Tree);
        Assert.Equal(0, killReply.ExitCode);
        Assert.Equal(string.Empty, killReply.CliCommand);
        Assert.Equal("Killed tree", killReply.Message);
    }

    [Theory]
    [InlineData("""{"status":"ready","verified":"Signed","isSigned":true}""", ProcessSignatureVerdict.Signed)]
    [InlineData("""{"status":"ready","verified":"Unsigned","isSigned":false}""", ProcessSignatureVerdict.Unsigned)]
    [InlineData("""{"status":"ready","verified":"A certificate was explicitly revoked by its issuer.","isSigned":false}""", ProcessSignatureVerdict.NotConfirmed)]
    [InlineData("""{"status":"ready","isSigned":false}""", ProcessSignatureVerdict.NotConfirmed)]
    [InlineData("""{"status":"timeout","errorCode":"timeout","isSigned":false}""", ProcessSignatureVerdict.NotConfirmed)]
    public void InspectSignature_IsOnlyUnsignedWhenWindowsSaysSo(string json, ProcessSignatureVerdict expected)
        => Assert.Equal(expected, JsonSerializer.Deserialize<RunnerInspectSignatureDto>(json, RunnerProtocol.JsonOptions)!.Verdict);

    [Theory]
    [InlineData("""{"status":"ready","verified":"Signed","isSigned":true,"runningFileNotConfirmed":true}""", true)]
    [InlineData("""{"status":"ready","verified":"Signed","isSigned":true}""", null)]
    public void InspectSignature_IsSignedWithOrWithoutAConfirmedRunningFile(string json, bool? notConfirmed)
    {
        var signature = JsonSerializer.Deserialize<RunnerInspectSignatureDto>(json, RunnerProtocol.JsonOptions)!;

        Assert.Equal(ProcessSignatureVerdict.Signed, signature.Verdict);
        Assert.Equal(notConfirmed, signature.RunningFileNotConfirmed);
    }

    [Theory]
    [InlineData("""{"imagePath":"C:\\Tools\\demo.exe.old","startImagePath":"\\Device\\HarddiskVolume3\\Tools\\demo.exe","creationTime":"134000000000000001"}""", @"\Device\HarddiskVolume3\Tools\demo.exe", "134000000000000001")]
    [InlineData("""{"imagePath":"C:\\Tools\\demo.exe.old"}""", null, null)]
    public void InspectReply_ReadsWithOrWithoutThePathTheProcessStartedFrom(string json, string? startedFrom, string? creationTime)
    {
        var reply = JsonSerializer.Deserialize<RunnerMonitorInspectReply>(json, RunnerProtocol.JsonOptions)!;

        Assert.Equal((@"C:\Tools\demo.exe.old", startedFrom, creationTime), (reply.ImagePath, reply.StartImagePath, reply.CreationTime));
    }

    [Theory]
    [InlineData("n/a", null)]
    [InlineData(" N/A ", null)]
    [InlineData("", null)]
    [InlineData("n/a Software", "n/a Software")]
    [InlineData("Contoso", "Contoso")]
    public void InspectSignature_HasNoValueWhereSigcheckPrintsNone(string printed, string? expected)
    {
        string[] fields = ["publisher", "company", "description", "product", "productVersion", "fileVersion", "date"];
        string json = JsonSerializer.Serialize(fields.ToDictionary(name => name, _ => printed));

        var signature = JsonSerializer.Deserialize<RunnerInspectSignatureDto>(json, RunnerProtocol.JsonOptions)!;

        string?[] read = [signature.Publisher, signature.Company, signature.Description, signature.Product, signature.ProductVersion, signature.FileVersion, signature.Date];
        Assert.All(read, value => Assert.Equal(expected, value));
    }

    [Theory]
    [InlineData("kernel", ProcessInspectRestriction.Kernel)]
    [InlineData("protected_process", ProcessInspectRestriction.ProtectedProcess)]
    [InlineData("elevation_required", ProcessInspectRestriction.ElevationRequired)]
    [InlineData("access_denied", ProcessInspectRestriction.AccessDenied)]
    [InlineData("reason_from_a_newer_runner", ProcessInspectRestriction.AccessDenied)]
    public void InspectRestriction_ParsesToItsMemberAndRoundTripsItsWireValue(string wire, ProcessInspectRestriction expected)
    {
        string json = $$"""{"sessionId":7,"pid":1234,"gen":2,"processState":"alive","isProtected":false,"cliCommands":{},"restriction":"{{wire}}"}""";
        var reply = JsonSerializer.Deserialize<RunnerMonitorInspectReply>(json, RunnerProtocol.JsonOptions)!;
        Assert.Equal(expected, reply.RestrictionKind);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(reply, RunnerProtocol.JsonOptions));
        Assert.Equal(wire, doc.RootElement.GetProperty("restriction").GetString());
        Assert.False(doc.RootElement.TryGetProperty("restrictionKind", out _));
    }

    [Fact]
    public void InspectRestriction_WhenAbsentOrEmpty_MeansNothingRestrictsInspection()
    {
        const string absentJson = """{"sessionId":7,"pid":1234,"gen":2,"processState":"alive","isProtected":false,"cliCommands":{}}""";
        var absent = JsonSerializer.Deserialize<RunnerMonitorInspectReply>(absentJson, RunnerProtocol.JsonOptions)!;
        Assert.Equal(ProcessInspectRestriction.None, absent.RestrictionKind);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(absent, RunnerProtocol.JsonOptions));
        Assert.False(doc.RootElement.TryGetProperty("restriction", out _));

        var empty = JsonSerializer.Deserialize<RunnerMonitorInspectReply>("""{"restriction":""}""", RunnerProtocol.JsonOptions)!;
        Assert.Equal(ProcessInspectRestriction.None, empty.RestrictionKind);
    }
}
