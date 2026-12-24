using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public sealed class SysinternalsDiscoveryService
{
    private readonly RunnerClient _runner;
    private readonly SettingsService _settings;
    private readonly DispatcherQueue? _dispatcher;
    private readonly Dictionary<string, ToolInfo> _toolsById = new(StringComparer.OrdinalIgnoreCase);
    private int _snapshotGeneration;

    public SuiteInstallInfo InstallInfo { get; private set; } = new();
    public List<ToolInfo> Tools { get; private set; } = new();

    public event EventHandler? Changed;

    public SysinternalsDiscoveryService(
        RunnerClient runner,
        SettingsService settings,
        RunnerDiscoverySnapshot? initialCatalog,
        DispatcherQueue? dispatcher = null)
    {
        _runner = runner;
        _settings = settings;
        _dispatcher = dispatcher;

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
        _settings.SettingsChanged += (_, _) => SyncPinnedStateFromSettings();
    }

    public ToolInfo? FindTool(string? toolId)
    {
        if (string.IsNullOrWhiteSpace(toolId)) return null;
        return _toolsById.TryGetValue(toolId, out var tool) ? tool : null;
    }

    public async Task<bool> RescanAsync(CancellationToken ct = default)
    {
        int genBefore = _snapshotGeneration;
        var reply = await _runner.SendRequestAsync("tools.rescan", new { }, ct);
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

    private void ApplySnapshot(RunnerDiscoverySnapshot snapshot, bool raiseEvent)
    {
        _snapshotGeneration++;
        int currentGen = _snapshotGeneration;
        var srcInfo = snapshot.InstallInfo ?? new RunnerInstallInfo();
        var resourcesDir = srcInfo.ResourcesDirectory ?? string.Empty;

        var nextTools = new List<ToolInfo>(snapshot.Tools?.Count ?? 0);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingNativeExtractions = new List<(ToolInfo Tool, string ExePath, string ToolId)>();

        if (snapshot.Tools is not null)
        {
            foreach (var dto in snapshot.Tools)
            {
                if (string.IsNullOrWhiteSpace(dto.Id) || !seenIds.Add(dto.Id)) continue;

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

        if (raiseEvent)
        {
            Changed?.Invoke(this, EventArgs.Empty);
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
                Changed?.Invoke(this, EventArgs.Empty);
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

    private void SyncPinnedStateFromSettings()
    {
        foreach (var tool in Tools)
        {
            tool.IsPinned = _settings.IsPinned(tool.Id);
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

        var cliIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "CliIcons", $"{dto.Id.ToLowerInvariant()}.png");
        if (File.Exists(cliIconPath)) return (cliIconPath, false);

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
