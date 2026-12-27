using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public enum ToolsFolderVerdict
{
    Valid,
    /// <summary>The value is empty, so SysHub goes back to finding the tools itself.</summary>
    ClearsOverride,
    Malformed,
    Relative,
    Missing,
    /// <summary>Windows could not say whether the folder exists, as for a share that does not answer.</summary>
    Unreachable,
    NotAFolder,
    Unreadable,
    NoTools
}

/// <summary><see cref="Message"/> explains a rejection and is empty when the folder can be applied.</summary>
/// <param name="Folder">The full path to save when the folder can be applied, otherwise the text that was checked.</param>
public sealed record ToolsFolderCheck(ToolsFolderVerdict Verdict, string Folder, string Message)
{
    public bool CanApply => Verdict is ToolsFolderVerdict.Valid or ToolsFolderVerdict.ClearsOverride;
}

public enum ToolsFolderApplyStatus
{
    Applied,
    /// <summary>The setting was saved, but SysHub found no tools afterwards.</summary>
    AppliedWithoutTools,
    /// <summary>The setting was saved, but the tool list could not be refreshed.</summary>
    AppliedWithoutRescan,
    /// <summary>The folder failed validation. The setting did not change.</summary>
    Rejected,
    /// <summary>A newer change took over before this one was saved. This one changed nothing.</summary>
    Superseded,
    /// <summary>SysHub is elevated and ignores custom folders. The setting did not change.</summary>
    IgnoredWhileElevated,
    SaveFailed
}

/// <param name="PreviousFolder">
/// The setting before this call. Pass it back to apply again to revert this change, which works without a check for as long
/// as <see cref="SysinternalsDiscoveryService.RevertibleToolsFolderApply"/> is this result.
/// </param>
public sealed record ToolsFolderApplyResult(
    ToolsFolderApplyStatus Status,
    string Folder,
    string PreviousFolder,
    string Message)
{
    public bool IsApplied => Status is ToolsFolderApplyStatus.Applied
        or ToolsFolderApplyStatus.AppliedWithoutTools
        or ToolsFolderApplyStatus.AppliedWithoutRescan;
    public bool CanRevert => IsApplied && !string.Equals(Folder, PreviousFolder, StringComparison.OrdinalIgnoreCase);
}

public enum ToolsFolderApplyStage
{
    /// <summary>SysHub is reading the folder. A share that does not answer can hold it here for 20 seconds.</summary>
    CheckingFolder,
    /// <summary>The runner is saving the folder and reading the tools in it.</summary>
    Saving,
    /// <summary>The save takes longer than usual or its answer was lost, so it is not known yet whether the folder is saved.</summary>
    StillSaving,
    /// <summary>The folder is saved and SysHub is refreshing the tool list.</summary>
    Scanning
}

/// <summary>A change to the custom tools folder that has not ended.</summary>
public sealed record ToolsFolderApply(string Folder, ToolsFolderApplyStage Stage);

public enum FileSystemEntryKind
{
    Missing,
    File,
    Folder,
    Unreachable
}

/// <summary>The file system reads folder validation needs. <c>ListFileNames</c> may throw as <see cref="Directory"/> does.</summary>
/// <param name="GetKind">Follows a link to a file, and answers <see cref="FileSystemEntryKind.Missing"/> when it leads to no file.</param>
public sealed record ToolsFolderReader(
    Func<string, FileSystemEntryKind> GetKind,
    Func<string, IEnumerable<string>> ListFileNames)
{
    public static ToolsFolderReader System { get; } = new(
        ReadKind,
        static path => Directory.EnumerateFiles(path).Select(file => Path.GetFileName(file)));

    // Directory.Exists is false for every error, so a share that is offline would read as a folder that was deleted.
    private static FileSystemEntryKind ReadKind(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.Directory) ? FileSystemEntryKind.Folder
                : RunnerFileSystem.IsFile(path) ? FileSystemEntryKind.File
                : FileSystemEntryKind.Missing;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileSystemEntryKind.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileSystemEntryKind.Unreachable;
        }
    }
}

/// <summary>
/// Decides whether the runner would find tools in a custom folder, by the same rules as <c>dir_has_catalog_tools</c> in
/// <c>discovery.rs</c>. A folder reached through a junction is fine, because the runner follows it too and never reads a
/// custom folder while elevated.
/// </summary>
public static class ToolsFolderValidator
{
    private static readonly char[] InvalidPathChars = [.. Path.GetInvalidPathChars(), '<', '>', '"', '?', '*'];

    /// <summary>The ids in <c>native/syshub-runner/assets/catalog.json</c>. A test fails when the two differ.</summary>
    public static IReadOnlySet<string> CatalogToolIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "accesschk", "AccessEnum", "ADExplorer", "ADInsight", "adrestore", "Autologon", "Autoruns", "autorunsc",
        "Bginfo", "Cacheset", "Clockres", "Contig", "Coreinfo", "CoreInfoEx", "CPUSTRES", "ctrl2cap", "Dbgview",
        "dbgviewcli", "Desktops", "disk2vhd", "diskext", "Diskmon", "DiskView", "du", "efsdump", "FindLinks", "handle", "hex2dec",
        "junction", "Listdlls", "livekd", "LoadOrd", "LoadOrdC", "logonsessions", "movefile", "notmyfault",
        "notmyfaultc", "ntfsinfo", "pendmoves", "pipelist", "procdump", "procexp", "Procmon", "procmonc", "PsExec", "psfile",
        "PsGetsid", "PsInfo", "pskill", "pslist", "PsLoggedon", "psloglist", "pspasswd", "psping", "PsService",
        "psshutdown", "pssuspend", "RAMMap", "RDCMan", "RegDelNull", "regjump", "ru", "sdelete", "ShareEnum",
        "ShellRunas", "sigcheck", "streams", "strings", "sync", "Sysmon", "tcpvcon", "tcpview", "Testlimit", "vmmap",
        "Volumeid", "whois", "Winobj", "ZoomIt"
    };

    public static ToolsFolderCheck Check(string? candidate, ToolsFolderReader reader)
    {
        string entered = candidate?.Trim() ?? string.Empty;
        if (entered.Length == 0)
        {
            return new ToolsFolderCheck(ToolsFolderVerdict.ClearsOverride, entered, string.Empty);
        }
        if (entered.IndexOfAny(InvalidPathChars) >= 0 || entered.LastIndexOf(':') > 1)
        {
            return new ToolsFolderCheck(
                ToolsFolderVerdict.Malformed,
                entered,
                "That isn't a valid folder path. Folder names can't contain quotation marks or any of these characters: < > : | ? *");
        }
        if (!Path.IsPathFullyQualified(entered))
        {
            return new ToolsFolderCheck(
                ToolsFolderVerdict.Relative,
                entered,
                @"Enter the full path to the folder, such as C:\Sysinternals.");
        }

        try
        {
            // Windows opens D:\Suite.. as D:\Suite, but the runner finds nothing when it lists the path as typed.
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entered));
            switch (reader.GetKind(folder))
            {
                case FileSystemEntryKind.Missing:
                    return new ToolsFolderCheck(ToolsFolderVerdict.Missing, entered, $"SysHub can't find a folder at {folder}.");
                case FileSystemEntryKind.Unreachable:
                    return new ToolsFolderCheck(
                        ToolsFolderVerdict.Unreachable,
                        entered,
                        $"SysHub can't reach {folder}. Check that the drive or network share is connected and that you can open it.");
                case FileSystemEntryKind.File:
                    return new ToolsFolderCheck(
                        ToolsFolderVerdict.NotAFolder,
                        entered,
                        $"{folder} is a file. Choose the folder that contains your Sysinternals tools.");
            }

            string toolsSubfolder = Path.Combine(folder, "Tools");
            bool hasTools = HoldsTools(folder, reader)
                || (reader.GetKind(toolsSubfolder) == FileSystemEntryKind.Folder && HoldsTools(toolsSubfolder, reader));
            return hasTools
                ? new ToolsFolderCheck(ToolsFolderVerdict.Valid, folder, string.Empty)
                : new ToolsFolderCheck(
                    ToolsFolderVerdict.NoTools,
                    entered,
                    $"{folder} doesn't contain any Sysinternals tools. Choose the folder that has files such as procexp.exe in it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ToolsFolderCheck(ToolsFolderVerdict.Unreadable, entered, $"SysHub can't read {entered}: {ex.Message}");
        }
    }

    private static bool HoldsTools(string folder, ToolsFolderReader reader)
        => reader.ListFileNames(folder).Any(name =>
            IsCatalogExecutable(name) && reader.GetKind(Path.Combine(folder, name)) == FileSystemEntryKind.File);

    private static bool IsCatalogExecutable(string fileName)
    {
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string stem = Path.GetFileNameWithoutExtension(fileName);
        return CatalogToolIds.Contains(stem.Length > 2 && stem.EndsWith("64", StringComparison.Ordinal) ? stem[..^2] : stem);
    }
}

public sealed class SysinternalsDiscoveryService
{
    public const string CustomToolsFolderIgnoredMessage =
        "SysHub is running as administrator, so it ignores custom tools folders. Start SysHub without administrator rights to use or change this setting.";

    private readonly RunnerClient _runner;
    private readonly SettingsService _settings;
    private readonly DispatcherQueue? _dispatcher;
    private readonly ToolsFolderReader _folderReader;
    private readonly Dictionary<string, ToolInfo> _toolsById = new(StringComparer.OrdinalIgnoreCase);
    private int _snapshotGeneration;
    private Task<bool> _rescan = Task.FromResult(false);
    private Dictionary<string, ElevationEligibility> _elevationById = new(StringComparer.OrdinalIgnoreCase);
    private ApplyCall? _newestApply;
    private ApplyCall? _savingApply;
    private ToolsFolderApplyResult? _lastRevertibleApply;
    private int _catalogGenAtLastApply;

    public SuiteInstallInfo InstallInfo { get; private set; } = new();
    public List<ToolInfo> Tools { get; private set; } = new();

    /// <summary>
    /// Raised for every new catalog, and so again when the runner has checked the files of the last one. The app raises it
    /// on the UI thread.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The change to the custom tools folder that is in progress, or null. It goes on when its page is left. While a
    /// newer change waits for an older one that is being saved, this is the older one.
    /// </summary>
    public ToolsFolderApply? ToolsFolderApplyInProgress => (_savingApply ?? _newestApply)?.State;

    /// <summary>How the last change to the custom tools folder ended, or null before the first one ends.</summary>
    public ToolsFolderApplyResult? LastToolsFolderApply { get; private set; }

    /// <summary>Whether the current catalog reflects the setting saved by <see cref="LastToolsFolderApply"/>.</summary>
    public bool IsCatalogCurrentForLastApply
        => LastToolsFolderApply is not { Status: ToolsFolderApplyStatus.AppliedWithoutRescan }
            || _snapshotGeneration != _catalogGenAtLastApply;

    /// <summary>
    /// The change that can be reverted now, or null. Pass its <see cref="ToolsFolderApplyResult.PreviousFolder"/> to
    /// <see cref="ApplyCustomToolsFolderAsync"/>, which then saves it without a check. A later attempt that changed nothing,
    /// such as a rejected folder, leaves this in place. It is null once the setting is not the folder that the change
    /// saved, whoever changed it.
    /// </summary>
    public ToolsFolderApplyResult? RevertibleToolsFolderApply
        => _lastRevertibleApply?.Folder == _settings.Current.CustomToolsDirectory ? _lastRevertibleApply : null;

    /// <summary>
    /// Raised when <see cref="ToolsFolderApplyInProgress"/> or <see cref="LastToolsFolderApply"/> changes, on the UI thread
    /// when <see cref="ApplyCustomToolsFolderAsync"/> is called from it.
    /// </summary>
    public event EventHandler? ToolsFolderApplyChanged;

    internal TimeSpan UsualSaveTime { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether a rescan that <see cref="RescanAsync"/> asked for is running. Tools on a slow share can take minutes to scan.
    /// </summary>
    public bool IsRescanning { get; private set; }

    /// <summary>
    /// Raised when <see cref="IsRescanning"/> changes, on the UI thread when <see cref="RescanAsync"/> is called from it.
    /// The new catalog is in <see cref="Tools"/> before a rescan ends.
    /// </summary>
    public event EventHandler? IsRescanningChanged;

    public SysinternalsDiscoveryService(
        RunnerClient runner,
        SettingsService settings,
        RunnerDiscoverySnapshot? initialCatalog,
        DispatcherQueue? dispatcher = null,
        ToolsFolderReader? folderReader = null)
    {
        _runner = runner;
        _settings = settings;
        _dispatcher = dispatcher;
        _folderReader = folderReader ?? ToolsFolderReader.System;

        if (initialCatalog is not null)
        {
            ApplySnapshot(initialCatalog, raiseEvent: false);
        }

        _runner.CatalogChanged += snapshot => ApplySnapshot(snapshot, raiseEvent: true);
        _runner.InitialHelloReceived += (hello, _) =>
        {
            if (hello.Catalog is not null)
            {
                ApplySnapshot(hello.Catalog, raiseEvent: true);
            }
        };
        _runner.SnapshotRehydrated += hello =>
        {
            if (hello.Catalog is not null)
            {
                ApplySnapshot(hello.Catalog, raiseEvent: true);
            }
        };
        _settings.SettingsChanged += (_, _) => SyncToolsWithSettings();
    }

    public ToolInfo? FindTool(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        return _toolsById.TryGetValue(toolId, out var tool) ? tool : null;
    }

    /// <summary>
    /// Asks the runner to look for the tools again, or joins the rescan that is running. Returns false only when the runner
    /// says that the scan failed or the connection to it is lost. Cancelling ends this caller's wait and not the rescan.
    /// </summary>
    public Task<bool> RescanAsync(CancellationToken ct = default)
    {
        if (!IsRescanning) _rescan = RunRescanAsync();
        return _rescan.WaitAsync(ct);
    }

    private async Task<bool> RunRescanAsync()
    {
        SetIsRescanning(true);
        try
        {
            int genBefore = _snapshotGeneration;
            // The runner answers after the scan, and a slow share can take minutes. A lost connection ends the wait.
            var reply = await _runner.SendRequestAsync("tools.rescan", new { }, CancellationToken.None, Timeout.InfiniteTimeSpan);
            if (!reply.Ok)
            {
                return false;
            }

            if (_snapshotGeneration == genBefore)
            {
                var snapshot = reply.DeserializeData<RunnerDiscoverySnapshot>();
                if (snapshot is not null)
                {
                    ApplySnapshot(snapshot, raiseEvent: true);
                }
            }
            return true;
        }
        finally
        {
            SetIsRescanning(false);
        }
    }

    private void SetIsRescanning(bool isRescanning)
    {
        IsRescanning = isRescanning;
        RaiseSafely(IsRescanningChanged);
    }

    private void RaiseSafely(EventHandler? handler)
    {
        if (handler is null) return;
        foreach (var listener in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler)listener)(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                App.LogUiError("SysinternalsDiscoveryService listener failed", ex);
            }
        }
    }

    /// <summary>
    /// Whether the runner will start this tool as administrator, and why not when it will not, as the runner said with the
    /// catalog. It answers <see cref="ElevationEligibility.StillChecking"/> until the runner has checked the files.
    /// </summary>
    public ElevationEligibility EvaluateElevation(ToolInfo tool)
        => tool.IsInstalled ? _elevationById.GetValueOrDefault(tool.Id, ElevationEligibility.NotInstalled) : ElevationEligibility.NotInstalled;

    /// <summary>
    /// Whether the runner will start every installed tool as administrator. Refuses when it would refuse one of them,
    /// because "Default to Run as Administrator" would then break that tool. Never reads the disk.
    /// </summary>
    public ElevationEligibility EvaluateInstalledToolsElevation()
    {
        var answers = Tools.Where(tool => tool.IsInstalled).Select(EvaluateElevation).ToList();
        return answers.Count == 0
            ? new ElevationEligibility(ElevationRefusal.FileNotFound, "The Sysinternals tools aren't installed.")
            : answers.Find(answer => !answer.IsAllowed) ?? ElevationEligibility.Allowed;
    }

    /// <summary>True when the runner is elevated and so ignores the custom folder. <see cref="CustomToolsFolderIgnoredMessage"/> says why.</summary>
    public bool IsCustomToolsFolderIgnored => _runner.IsElevated;

    /// <summary>
    /// Validates off the calling thread, because a network path can take seconds to answer. Cancelling ends the wait at
    /// once, although Windows may keep the read itself going.
    /// </summary>
    public Task<ToolsFolderCheck> CheckCustomToolsFolderAsync(string? candidate, CancellationToken ct = default)
        => Task.Run(() => ToolsFolderValidator.Check(candidate, _folderReader), ct).WaitAsync(ct);

    /// <summary>One call to change the tools folder. A newer one replaces it until its save starts, and waits for it after that.</summary>
    private sealed class ApplyCall(string entered)
    {
        public ToolsFolderApply State { get; set; } = new(entered, ToolsFolderApplyStage.CheckingFolder);
        public CancellationTokenSource Replaced { get; } = new();
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Validates the folder, saves it only when it is valid, and rescans. An empty value clears the override.
    /// <para>
    /// Until the save is sent, <paramref name="ct"/> cancels the call, and a newer call ends it as
    /// <see cref="ToolsFolderApplyStatus.Superseded"/>. The runner cannot take back a save, so after that the call runs to
    /// its end and returns how it ended. A newer call starts then, with this folder as its
    /// <see cref="ToolsFolderApplyResult.PreviousFolder"/> when it was saved.
    /// </para>
    /// Call it from the UI thread, so that its events and <see cref="SettingsService.SettingsChanged"/> are raised there.
    /// </summary>
    public async Task<ToolsFolderApplyResult> ApplyCustomToolsFolderAsync(string? candidate, CancellationToken ct = default)
    {
        string entered = candidate?.Trim() ?? string.Empty;
        var call = new ApplyCall(entered);
        var olderCall = _newestApply;
        _newestApply = call;
        olderCall?.Replaced.Cancel();
        RaiseSafely(ToolsFolderApplyChanged);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, call.Replaced.Token);
        ToolsFolderApplyResult? result = null;
        try
        {
            if (_savingApply is { } saving) await saving.Ended.Task.WaitAsync(stop.Token);
            return result = await RunToolsFolderApplyAsync(call, entered, stop.Token);
        }
        catch (OperationCanceledException) when (call.Replaced.IsCancellationRequested)
        {
            return new ToolsFolderApplyResult(
                ToolsFolderApplyStatus.Superseded,
                entered,
                _settings.Current.CustomToolsDirectory,
                "A newer change to the tools folder replaced this one.");
        }
        finally
        {
            if (_newestApply == call || _savingApply == call)
            {
                if (_newestApply == call) _newestApply = null;
                if (_savingApply == call) _savingApply = null;
                LastToolsFolderApply = result ?? LastToolsFolderApply;
                if (result is { IsApplied: true }) _catalogGenAtLastApply = _snapshotGeneration;
                if (result is { CanRevert: true }) _lastRevertibleApply = result;
                RaiseSafely(ToolsFolderApplyChanged);
            }
            call.Ended.SetResult();
        }
    }

    private void SetStage(ApplyCall call, string folder, ToolsFolderApplyStage stage)
    {
        call.State = new ToolsFolderApply(folder, stage);
        RaiseSafely(ToolsFolderApplyChanged);
    }

    private async Task<ToolsFolderApplyResult> RunToolsFolderApplyAsync(ApplyCall call, string entered, CancellationToken stop)
    {
        string previous = _settings.Current.CustomToolsDirectory;
        if (IsCustomToolsFolderIgnored)
        {
            return new ToolsFolderApplyResult(
                ToolsFolderApplyStatus.IgnoredWhileElevated, previous, previous, CustomToolsFolderIgnoredMessage);
        }

        var check = RevertOf(entered) ?? await CheckCustomToolsFolderAsync(entered, stop);
        if (!check.CanApply)
        {
            return new ToolsFolderApplyResult(ToolsFolderApplyStatus.Rejected, check.Folder, previous, check.Message);
        }

        // A newer change can start between the end of the check and this line.
        stop.ThrowIfCancellationRequested();
        int catalogBefore = _snapshotGeneration;
        if (!await SaveToolsFolderAsync(call, check.Folder, stop))
        {
            return new ToolsFolderApplyResult(
                ToolsFolderApplyStatus.SaveFailed, check.Folder, previous, "SysHub couldn't save the tools folder. Try again.");
        }

        // The runner sends a new catalog before it confirms a folder that changed. Asking for one more would scan a slow
        // share twice.
        if (_snapshotGeneration != catalogBefore)
        {
            return DescribeChange(check, previous);
        }

        SetStage(call, check.Folder, ToolsFolderApplyStage.Scanning);
        return await RescanAsync()
            ? DescribeChange(check, previous)
            : new ToolsFolderApplyResult(
                ToolsFolderApplyStatus.AppliedWithoutRescan,
                check.Folder,
                previous,
                "The tools folder is saved, but SysHub couldn't refresh the tool list. Rescan to try again.");
    }

    private async Task<bool> SaveToolsFolderAsync(ApplyCall call, string folder, CancellationToken stop)
    {
        _savingApply = call;
        SetStage(call, folder, ToolsFolderApplyStage.Saving);
        var save = _settings.SaveCustomToolsFolderAsync(folder, stop);
        await Task.WhenAny(save, Task.Delay(UsualSaveTime));
        if (!save.IsCompleted) SetStage(call, folder, ToolsFolderApplyStage.StillSaving);
        return await save;
    }

    private ToolsFolderApplyResult DescribeChange(ToolsFolderCheck check, string previous)
    {
        int installed = Tools.Count(tool => tool.IsInstalled);
        string change = check.Verdict == ToolsFolderVerdict.ClearsOverride
            ? "SysHub now finds the tools folder automatically"
            : $"SysHub now uses {check.Folder}";
        return installed > 0
            ? new ToolsFolderApplyResult(
                ToolsFolderApplyStatus.Applied, check.Folder, previous, $"{change}. Tools found: {installed}.")
            : new ToolsFolderApplyResult(
                ToolsFolderApplyStatus.AppliedWithoutTools, check.Folder, previous, $"{change}, but it found no Sysinternals tools.");
    }

    /// <summary>
    /// The value that the last change replaced is accepted without a check. It was the user's setting a moment ago, and it
    /// may fail the check only for now, for example because its share is offline.
    /// </summary>
    private ToolsFolderCheck? RevertOf(string entered)
        => RevertibleToolsFolderApply is { } last && entered == last.PreviousFolder
            ? new ToolsFolderCheck(
                entered.Length == 0 ? ToolsFolderVerdict.ClearsOverride : ToolsFolderVerdict.Valid, entered, string.Empty)
            : null;

    private void ApplySnapshot(RunnerDiscoverySnapshot snapshot, bool raiseEvent)
    {
        _snapshotGeneration++;
        int currentGen = _snapshotGeneration;
        var srcInfo = snapshot.InstallInfo ?? new RunnerInstallInfo();
        var resourcesDir = srcInfo.ResourcesDirectory ?? string.Empty;

        var nextTools = new List<ToolInfo>(snapshot.Tools?.Count ?? 0);
        var nextElevation = new Dictionary<string, ElevationEligibility>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingNativeExtractions = new List<(ToolInfo Tool, string ExePath, string ToolId)>();

        if (snapshot.Tools is not null)
        {
            foreach (var dto in snapshot.Tools)
            {
                if (string.IsNullOrWhiteSpace(dto.Id) || !seenIds.Add(dto.Id)) continue;
                nextElevation[dto.Id] = ElevationEligibility.FromRunner(dto.Elevation);

                var presets = dto.Presets is { Count: > 0 }
                    ? dto.Presets.Select(p => new CommandPreset(p.Label, p.Arguments, p.Description)).ToArray()
                    : Array.Empty<CommandPreset>();

                var (iconPath, needsAsyncExtract) = ResolveLocalIconFast(dto, resourcesDir);
                bool pinned = _settings.IsPinned(dto.Id);
                var category = MapCategory(dto.Category);
                string docsUrl = string.IsNullOrWhiteSpace(dto.DocsUrl)
                    ? "https://learn.microsoft.com/en-us/sysinternals/"
                    : dto.DocsUrl;
                string fallbackGlyph = string.IsNullOrEmpty(dto.FallbackGlyph) ? "\uE756" : dto.FallbackGlyph;

                if (_toolsById.TryGetValue(dto.Id, out var existing))
                {
                    existing.UpdateFrom(
                        dto.DisplayName,
                        dto.ExecutableName,
                        dto.FullExecutablePath,
                        dto.AliasName,
                        dto.IsGui,
                        category,
                        dto.ShortDescription,
                        dto.LongDescription,
                        dto.HowToUse,
                        docsUrl,
                        dto.RequiresAdminRecommended,
                        iconPath,
                        fallbackGlyph,
                        presets,
                        dto.FileSizeBytes,
                        dto.FileVersion,
                        dto.IsInstalled,
                        pinned);
                    nextTools.Add(existing);
                    if (needsAsyncExtract)
                    {
                        pendingNativeExtractions.Add((existing, dto.FullExecutablePath, dto.Id));
                    }
                }
                else
                {
                    var created = new ToolInfo
                    {
                        Id = dto.Id,
                        DisplayName = dto.DisplayName,
                        ExecutableName = dto.ExecutableName,
                        FullExecutablePath = dto.FullExecutablePath,
                        AliasName = dto.AliasName,
                        IsGui = dto.IsGui,
                        Category = category,
                        ShortDescription = dto.ShortDescription,
                        LongDescription = dto.LongDescription,
                        HowToUse = dto.HowToUse,
                        DocsUrl = docsUrl,
                        RequiresAdminRecommended = dto.RequiresAdminRecommended,
                        IconPath = iconPath,
                        FallbackGlyph = fallbackGlyph,
                        Presets = presets,
                        FileSizeBytes = dto.FileSizeBytes,
                        FileVersion = dto.FileVersion,
                        IsInstalled = dto.IsInstalled,
                        IsPinned = pinned
                    };
                    _toolsById[dto.Id] = created;
                    nextTools.Add(created);
                    if (needsAsyncExtract)
                    {
                        pendingNativeExtractions.Add((created, dto.FullExecutablePath, dto.Id));
                    }
                }
            }
        }

        var staleIds = _toolsById.Keys.Where(id => !seenIds.Contains(id)).ToList();
        foreach (var stale in staleIds)
        {
            _toolsById.Remove(stale);
        }

        nextTools.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        Tools = nextTools;

        InstallInfo = new SuiteInstallInfo
        {
            IsFound = srcInfo.IsFound,
            IsStorePackage = srcInfo.IsStorePackage,
            IsWinGetPortable = srcInfo.IsWinGetPortable,
            PackageFullName = srcInfo.PackageFullName,
            Version = srcInfo.Version,
            ToolsDirectory = srcInfo.ToolsDirectory,
            ResourcesDirectory = resourcesDir,
            SignatureStatus = srcInfo.SignatureStatus,
            PowerToysInstalled = srcInfo.PowerToysInstalled,
            WindowsTerminalAvailable = srcInfo.WindowsTerminalAvailable,
            IsRunningElevated = srcInfo.IsRunningElevated,
            TotalToolsCount = srcInfo.TotalToolsCount > 0 ? srcInfo.TotalToolsCount : nextTools.Count,
            GuiToolsCount = srcInfo.GuiToolsCount > 0 ? srcInfo.GuiToolsCount : nextTools.Count(t => t.IsGui),
            CliToolsCount = srcInfo.CliToolsCount > 0 ? srcInfo.CliToolsCount : nextTools.Count(t => !t.IsGui)
        };

        _elevationById = nextElevation;
        SyncToolsWithSettings();
        if (raiseEvent)
        {
            RaiseSafely(Changed);
        }

        if (pendingNativeExtractions.Count > 0)
        {
            _ = ExtractIconsInBackgroundAsync(pendingNativeExtractions, currentGen);
        }
    }

    private async Task ExtractIconsInBackgroundAsync(
        List<(ToolInfo Tool, string ExePath, string ToolId)> items,
        int expectedGeneration)
    {
        var extracted = await Task.Run(() =>
        {
            var results = new List<(ToolInfo Tool, string Path)>();
            foreach (var (tool, exePath, toolId) in items)
            {
                var bmp = NativeIconExtractor.ExtractOrGetCachedBmpPath(exePath, toolId);
                if (!string.IsNullOrEmpty(bmp))
                {
                    results.Add((tool, bmp));
                }
            }
            return results;
        }).ConfigureAwait(false);

        if (extracted.Count == 0 || _snapshotGeneration != expectedGeneration) return;

        void ApplyOnUi()
        {
            if (_snapshotGeneration != expectedGeneration) return;
            bool anyUpdated = false;
            foreach (var (tool, bmp) in extracted)
            {
                string? before = tool.IconPath;
                tool.UpdateIconPath(bmp);
                if (!string.Equals(before, tool.IconPath, StringComparison.OrdinalIgnoreCase))
                {
                    anyUpdated = true;
                }
            }

            if (anyUpdated)
            {
                RaiseSafely(Changed);
            }
        }

        var dq = _dispatcher ?? App.MainWindowInstance?.DispatcherQueue;
        if (dq is not null)
        {
            dq.TryEnqueue(ApplyOnUi);
        }
        else
        {
            ApplyOnUi();
        }
    }

    private void SyncToolsWithSettings()
    {
        foreach (var tool in Tools)
        {
            tool.IsPinned = _settings.IsPinned(tool.Id);
            tool.LaunchElevation = InstallInfo.IsRunningElevated ? LaunchElevation.Always
                : _settings.Current.DefaultRunElevated && EvaluateElevation(tool).IsAllowed ? LaunchElevation.ByDefault
                : LaunchElevation.OnRequest;
        }
    }

    private static (string? IconPath, bool NeedsAsyncExtract) ResolveLocalIconFast(RunnerToolDto dto, string resourcesDir)
    {
        if (!string.IsNullOrEmpty(dto.IconPath) && File.Exists(dto.IconPath))
        {
            return (dto.IconPath, false);
        }

        if (!string.IsNullOrEmpty(resourcesDir) && Directory.Exists(resourcesDir))
        {
            var byId = Path.Combine(resourcesDir, $"{dto.Id}-AppIcon.altform-unplated.png");
            if (File.Exists(byId)) return (byId, false);
        }

        if (dto.IsGui && !string.IsNullOrEmpty(dto.FullExecutablePath) && File.Exists(dto.FullExecutablePath))
        {
            var cached = NativeIconExtractor.TryGetCachedBmpPath(dto.FullExecutablePath, dto.Id);
            if (!string.IsNullOrEmpty(cached))
            {
                return (cached, false);
            }
            return (null, true);
        }

        return (null, false);
    }

    private static SysinternalsCategory MapCategory(string? key) => (key ?? string.Empty).ToLowerInvariant() switch
    {
        "process" => SysinternalsCategory.Process,
        "filedisk" or "fileanddisk" => SysinternalsCategory.FileAndDisk,
        "networking" => SysinternalsCategory.Networking,
        "security" => SysinternalsCategory.Security,
        "sysinfo" or "systeminfo" => SysinternalsCategory.SystemInfo,
        _ => SysinternalsCategory.Miscellaneous
    };
}
