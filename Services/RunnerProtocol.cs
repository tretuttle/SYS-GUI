using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public static class RunnerProtocol
{
    public const int ProtocolVersion = 1;
    public const string UiVersion = "1.0.0";
    public const int MaxClientToRunnerFrameBytes = 64 * 1024;
    public const int MaxRunnerToClientFrameBytes = 4 * 1024 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed record RunnerCommandLine(
    string? PipeName,
    uint? RunnerPid,
    string? OpenTarget,
    bool IsHeadlessDemo,
    string? HeadlessDemoMode,
    string? HeadlessDemoOutPath)
{
    public static RunnerCommandLine Parse(string[] args)
    {
        string? pipeName = null;
        uint? runnerPid = null;
        string? openTarget = null;
        bool isHeadlessDemo = false;
        string? demoMode = null;
        string? demoOut = null;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                pipeName = args[++i];
            }
            else if (arg.Equals("--runner-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (uint.TryParse(args[++i], out uint pid) && pid > 0)
                {
                    runnerPid = pid;
                }
            }
            else if (arg.Equals("--open-target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                openTarget = args[++i];
            }
            else if (arg.Equals("--headless-demo", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
            {
                isHeadlessDemo = true;
                demoMode = args[++i];
                demoOut = args[++i];
            }
        }

        return new RunnerCommandLine(
            pipeName,
            runnerPid,
            openTarget,
            isHeadlessDemo,
            demoMode,
            demoOut);
    }
}

public sealed class RunnerErrorPayload
{
    public string Code { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RunnerReply
{
    public long Re { get; set; }
    public bool Ok { get; set; }
    public JsonElement? Data { get; set; }
    public RunnerErrorPayload? Error { get; set; }

    public T? DeserializeData<T>()
    {
        if (Data is null || Data.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return default;
        }
        return Data.Value.Deserialize<T>(RunnerProtocol.JsonOptions);
    }
}

public sealed class RunnerHelloReply
{
    public int ProtocolVersion { get; set; }
    public string Role { get; set; } = string.Empty;
    public uint RunnerPid { get; set; }
    public bool IsElevated { get; set; }
    public HubSettings? Settings { get; set; }
    public RunnerDiscoverySnapshot? Catalog { get; set; }
    public RunnerHardwareInfo? Hardware { get; set; }
    public bool? AcquireActive { get; set; }
}

public sealed class RunnerDiscoverySnapshot
{
    public RunnerInstallInfo InstallInfo { get; set; } = new();
    public List<RunnerToolDto> Tools { get; set; } = new();
    /// <summary>Whether the runner may start itself again as administrator, from <see cref="RunnerElevationDto.Path"/>.</summary>
    public RunnerElevationDto RestartAsAdministrator { get; set; } = new();
}

/// <summary>
/// Whether the runner starts a program as administrator. It sends <see cref="UncheckedState"/> first and a new catalog once
/// it has read the files.
/// </summary>
public sealed class RunnerElevationDto
{
    public const string UncheckedState = "unchecked";
    public const string AllowedState = "allowed";
    public const string RefusedState = "refused";

    public string State { get; set; } = UncheckedState;
    /// <summary>Why the runner refuses, as the user should read it.</summary>
    public string? Reason { get; set; }
    /// <summary>The file without links in its path, where the window starts it itself.</summary>
    public string? Path { get; set; }
}

public sealed class RunnerInstallInfo
{
    public bool IsFound { get; set; }
    public bool IsStorePackage { get; set; }
    [JsonPropertyName("isWingetPortable")]
    public bool IsWinGetPortable { get; set; }
    public string PackageFullName { get; set; } = string.Empty;
    public string Version { get; set; } = "Unknown";
    public string ToolsDirectory { get; set; } = string.Empty;
    public string ResourcesDirectory { get; set; } = string.Empty;
    public string SignatureStatus { get; set; } = "Unknown";
    public bool PowerToysInstalled { get; set; }
    public bool WindowsTerminalAvailable { get; set; }
    public bool IsRunningElevated { get; set; }
    public int TotalToolsCount { get; set; }
    public int GuiToolsCount { get; set; }
    public int CliToolsCount { get; set; }
}

public sealed class RunnerPresetDto
{
    public string Label { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class RunnerToolDto
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ExecutableName { get; set; } = string.Empty;
    public string FullExecutablePath { get; set; } = string.Empty;
    public string AliasName { get; set; } = string.Empty;
    public bool IsGui { get; set; }
    public string Category { get; set; } = "misc";
    public string ShortDescription { get; set; } = string.Empty;
    public string LongDescription { get; set; } = string.Empty;
    public string HowToUse { get; set; } = string.Empty;
    public string DocsUrl { get; set; } = "https://learn.microsoft.com/en-us/sysinternals/";
    public bool RequiresAdminRecommended { get; set; }
    public string? IconPath { get; set; }
    public string FallbackGlyph { get; set; } = "\uE756";
    public List<RunnerPresetDto> Presets { get; set; } = new();
    public long FileSizeBytes { get; set; }
    public string FileVersion { get; set; } = string.Empty;
    public bool IsInstalled { get; set; }
    public bool IsPinned { get; set; }
    public RunnerElevationDto Elevation { get; set; } = new();
}

public sealed class RunnerSettingsPatch
{
    public string? Theme { get; set; }
    public string? Backdrop { get; set; }
    public bool? AutoAcceptEula { get; set; }
    public bool? DefaultRunElevated { get; set; }
    public bool? PreferWindowsTerminal { get; set; }
    public bool? MinimizeToTray { get; set; }
    public string? CustomToolsDirectory { get; set; }
    public List<string>? PinnedToolIds { get; set; }
}

public sealed class RunnerHardwareInfo
{
    public double? PhysicalMemoryGb { get; set; }
    public int? LogicalCores { get; set; }
    public string ProcessorModel { get; set; } = string.Empty;
}

public sealed class RunnerToolLaunchedEvent
{
    public string ToolId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RunnerToolLaunchFailedEvent
{
    public string ToolId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ErrorCode { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RunnerRunOutputEvent
{
    public string RunId { get; set; } = string.Empty;
    public ulong Seq { get; set; }
    public string Stream { get; set; } = "stdout";
    public string Text { get; set; } = string.Empty;
}

public sealed class RunnerRunExitEvent
{
    public string RunId { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public bool Cancelled { get; set; }
    public ulong DurationMs { get; set; }
}

public sealed class RunnerAcquireOutputEvent
{
    public ulong Seq { get; set; }
    public string Stream { get; set; } = "stdout";
    public string Text { get; set; } = string.Empty;
}

public sealed class RunnerAcquireExitEvent
{
    public int ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public bool Cancelled { get; set; }
    public bool Installed { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class RunnerProcessRowDto
{
    public int Pid { get; set; }
    public uint Gen { get; set; }
    public int? ParentPid { get; set; }
    public int Depth { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Priority { get; set; }
    public int Threads { get; set; }
    public int Handles { get; set; }
    public long PrivateKb { get; set; }
    public long? WorkingSetKb { get; set; }
    public double? CpuPercent { get; set; }
    public double CpuSeconds { get; set; }
    public string CpuTime { get; set; } = "0:00:00.000";
    public double ElapsedSeconds { get; set; }
}

public sealed class RunnerMemoryBarDto
{
    public string Label { get; set; } = string.Empty;
    public double ValueMb { get; set; }
}

public sealed class RunnerMonitorProcessesEvent
{
    public string Timestamp { get; set; } = string.Empty;
    public double? SystemCpuPercent { get; set; }
    public double TotalPrivateGb { get; set; }
    public double? PrivateMemoryPercent { get; set; }
    public double? PhysicalMemoryGb { get; set; }
    public long SampleDurationMs { get; set; }
    public long IntervalMs { get; set; }
    public bool TreeRefreshed { get; set; }
    public List<RunnerMemoryBarDto> TopPrivateConsumers { get; set; } = new();
    public List<RunnerProcessRowDto> Rows { get; set; } = new();
}

public sealed class RunnerEndpointRowDto
{
    public string Key { get; set; } = string.Empty;
    public string Protocol { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public int Pid { get; set; }
    public string State { get; set; } = string.Empty;
    public string LocalAddress { get; set; } = string.Empty;
    public string RemoteAddress { get; set; } = string.Empty;
    public int Count { get; set; } = 1;
}

public sealed class RunnerMonitorEndpointsEvent
{
    public string Timestamp { get; set; } = string.Empty;
    public int TotalRawRows { get; set; }
    public int Ipv4RawRows { get; set; }
    public int Ipv6RawRows { get; set; }
    public long SampleDurationMs { get; set; }
    public long IntervalMs { get; set; }
    public List<RunnerEndpointRowDto> Rows { get; set; } = new();
}

public sealed class RunnerMonitorStatusEvent
{
    public string State { get; set; } = string.Empty;
    public string? Section { get; set; }
    public string? Tool { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class RunnerInspectOverviewDto
{
    public string? ImagePath { get; set; }
    public string? CommandLine { get; set; }
    public bool IsProtected { get; set; }
}

public enum ProcessSignatureVerdict
{
    Signed,
    Unsigned,
    NotConfirmed
}

public sealed class RunnerInspectSignatureDto
{
    public string Status { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Verified { get; set; }
    public bool IsSigned { get; set; }

    // When Windows rejects a signature, Verified holds its reason, and that file must never be called unsigned.
    [JsonIgnore]
    public ProcessSignatureVerdict Verdict => (IsSigned, Verified) switch
    {
        (true, _) => ProcessSignatureVerdict.Signed,
        (_, "Unsigned") => ProcessSignatureVerdict.Unsigned,
        _ => ProcessSignatureVerdict.NotConfirmed
    };

    public string? Date { get; set => field = ValueOrNull(value); }
    public string? Publisher { get; set => field = ValueOrNull(value); }
    public string? Company { get; set => field = ValueOrNull(value); }
    public string? Description { get; set => field = ValueOrNull(value); }
    public string? Product { get; set => field = ValueOrNull(value); }
    public string? ProductVersion { get; set => field = ValueOrNull(value); }
    public string? FileVersion { get; set => field = ValueOrNull(value); }
    public string? MachineType { get; set; }

    /// <summary>True when Windows did not confirm that the process runs the file that this is about.</summary>
    public bool? RunningFileNotConfirmed { get; set; }

    // Sigcheck prints "n/a" for a field that has no value.
    private static string? ValueOrNull(string? printed)
        => string.IsNullOrWhiteSpace(printed) || printed.Trim().Equals("n/a", StringComparison.OrdinalIgnoreCase) ? null : printed;
}

public sealed class RunnerInspectDllRowDto
{
    public string BaseAddress { get; set; } = string.Empty;
    public ulong SizeBytes { get; set; }
    public string SizeHex { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;

    [JsonIgnore]
    public string FileName => string.IsNullOrEmpty(Path)
        ? string.Empty
        : System.IO.Path.GetFileName(Path);

    [JsonIgnore]
    public string SizeText => SizeBytes switch
    {
        < 1024 => $"{SizeBytes} B",
        < 1024 * 1024 => $"{SizeBytes / 1024.0:F0} KB",
        _ => $"{SizeBytes / (1024.0 * 1024.0):F2} MB"
    };
}

public sealed class RunnerInspectDllsDto
{
    public string Status { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? CommandLine { get; set; }
    public int TotalCount { get; set; }
    public List<RunnerInspectDllRowDto> Rows { get; set; } = new();
}

public sealed class RunnerInspectHandleRowDto
{
    public string Handle { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string ShareFlags { get; set; } = string.Empty;
    public string Access { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class RunnerInspectHandlesDto
{
    public string Status { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int TotalCount { get; set; }
    public int ReturnedCount { get; set; }
    public bool Truncated { get; set; }
    public Dictionary<string, int> TypeCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<RunnerInspectHandleRowDto> Rows { get; set; } = new();
}

public sealed class RunnerInspectCliCommandsDto
{
    public string? Signature { get; set; }
    public string Dlls { get; set; } = string.Empty;
    public string Handles { get; set; } = string.Empty;
    public string Kill { get; set; } = string.Empty;
}

public enum ProcessInspectRestriction
{
    None,
    Kernel,
    ProtectedProcess,
    ElevationRequired,
    AccessDenied
}

public sealed class RunnerMonitorInspectReply
{
    public ulong SessionId { get; set; }
    public uint Pid { get; set; }
    public uint Gen { get; set; }
    public string ProcessState { get; set; } = string.Empty;
    public bool IsProtected { get; set; }
    public string? Restriction { get; set; }

    // A reason this client does not know must never turn into advice to elevate.
    [JsonIgnore]
    public ProcessInspectRestriction RestrictionKind => Restriction switch
    {
        null or "" => ProcessInspectRestriction.None,
        "kernel" => ProcessInspectRestriction.Kernel,
        "protected_process" => ProcessInspectRestriction.ProtectedProcess,
        "elevation_required" => ProcessInspectRestriction.ElevationRequired,
        _ => ProcessInspectRestriction.AccessDenied
    };

    public string? ImagePath { get; set; }

    /// <summary>
    /// The path that the program's file had when the process started, such as <c>\Device\HarddiskVolume3\Tools\demo.exe</c>.
    /// <see cref="ImagePath"/> follows a rename, and this does not. Null when Windows does not give it.
    /// </summary>
    public string? StartImagePath { get; set; }

    /// <summary>
    /// Process creation time from <c>GetProcessTimes</c> in 100-ns units, serialized as a decimal string.
    /// </summary>
    public string? CreationTime { get; set; }

    public RunnerInspectOverviewDto? Overview { get; set; }
    public RunnerInspectSignatureDto? Signature { get; set; }
    public RunnerInspectDllsDto? Dlls { get; set; }
    public RunnerInspectHandlesDto? Handles { get; set; }
    public RunnerInspectCliCommandsDto CliCommands { get; set; } = new();
}

public sealed class RunnerMonitorInspectCancelReply
{
    public bool Cancelled { get; set; }
}

public sealed class RunnerMonitorKillReply
{
    public uint Pid { get; set; }
    public bool Tree { get; set; }
    public int ExitCode { get; set; }
    public string CliCommand { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RunnerUiActivateEvent
{
    public string? Target { get; set; }
}

public sealed class RunnerAppQuittingEvent
{
    public string Reason { get; set; } = string.Empty;
}

public sealed class RunnerMessageReply
{
    public string Message { get; set; } = string.Empty;
}
