using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SysinternalsHub.Services;
using Windows.Graphics;

namespace SysinternalsHub.Models;

public enum AppThemePreference
{
    Default,
    Light,
    Dark
}

public enum AppBackdropPreference
{
    MicaAlt,
    Mica,
    Acrylic
}

public sealed class HubSettings
{
    public string Theme { get; set; } = nameof(AppThemePreference.Default);
    public string Backdrop { get; set; } = nameof(AppBackdropPreference.MicaAlt);
    public bool AutoAcceptEula { get; set; } = true;
    public bool DefaultRunElevated { get; set; } = false;
    public bool PreferWindowsTerminal { get; set; } = true;
    public bool MinimizeToTray { get; set; } = false;
    public string CustomToolsDirectory { get; set; } = string.Empty;

    [JsonIgnore]
    public AppThemePreference ThemePreference
    {
        get => ParseThemePreference(Theme);
        set => Theme = value.ToString();
    }

    [JsonIgnore]
    public AppBackdropPreference BackdropPreference
    {
        get => ParseBackdropPreference(Backdrop);
        set => Backdrop = value.ToString();
    }

    public static AppThemePreference ParseThemePreference(string? value)
        => TryParseThemePreference(value, out var parsed) ? parsed : AppThemePreference.Default;

    public static bool TryParseThemePreference(string? value, out AppThemePreference parsed)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            string trimmed = value.Trim();
            if (Enum.TryParse<AppThemePreference>(trimmed, ignoreCase: true, out var candidate) &&
                Enum.IsDefined(candidate) &&
                string.Equals(trimmed, candidate.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                parsed = candidate;
                return true;
            }
        }

        parsed = AppThemePreference.Default;
        return false;
    }

    public static AppBackdropPreference ParseBackdropPreference(string? value)
        => TryParseBackdropPreference(value, out var parsed) ? parsed : AppBackdropPreference.MicaAlt;

    public static bool TryParseBackdropPreference(string? value, out AppBackdropPreference parsed)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            string trimmed = value.Trim();
            if (Enum.TryParse<AppBackdropPreference>(trimmed, ignoreCase: true, out var candidate) &&
                Enum.IsDefined(candidate) &&
                string.Equals(trimmed, candidate.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                parsed = candidate;
                return true;
            }
        }

        parsed = AppBackdropPreference.MicaAlt;
        return false;
    }

    public List<string> PinnedToolIds { get; set; } = new()
    {
        "procexp",
        "Procmon",
        "Autoruns",
        "tcpview",
        "RAMMap",
        "ZoomIt",
        "vmmap",
        "Winobj"
    };

    public List<string> RecentToolIds { get; set; } = new();
}

/// <summary>Window bounds before maximizing, in the physical pixels AppWindow and DisplayArea report.</summary>
public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool IsMaximized);

public sealed record UiLocalState
{
    public WindowPlacement? Window { get; set; }
    public bool WelcomeBannerDismissed { get; set; }
}

public sealed class UiLocalStateStore
{
    private static readonly Lazy<UiLocalStateStore> s_shared = new(OpenForThisProcess);

    private readonly string _path;
    private readonly string? _trustedRoot;
    private Action<UiLocalState>? _unsaved;

    public UiLocalStateStore(string path, string? trustedRoot = null)
    {
        _path = path;
        _trustedRoot = trustedRoot;
        Current = Load(path, trustedRoot) is StateRead.Loaded(var saved) ? saved : new UiLocalState();
    }

    /// <summary>The one store for this process. Call it from the UI thread.</summary>
    public static UiLocalStateStore Shared => s_shared.Value;

    public UiLocalState Current { get; private set; }

    /// <summary>
    /// Rereads the file and applies the change to what it holds, so a change another SysHub process saved earlier survives.
    /// A change that cannot be saved is logged, stays in <see cref="Current"/>, and goes out with the next update that can save.
    /// </summary>
    public void Update(Action<UiLocalState> change)
    {
        var read = Load(_path, _trustedRoot);
        UiLocalState next;
        if (read is StateRead.Loaded(var saved))
        {
            next = saved;
            _unsaved?.Invoke(next);
        }
        else
        {
            next = Current with { };
        }

        change(next);
        Current = next;

        bool isSaved = read is not StateRead.Unreadable && Save(_path, next, _trustedRoot);
        _unsaved = isSaved ? null : _unsaved + change;
    }

    /// <summary>Returns the name the Runner was started with through <c>--instance</c>, or null for the default instance.</summary>
    public static string? ResolveInstanceName(IReadOnlyList<string> commandLineArgs)
    {
        string pipeName = RunnerCommandLine.Parse([.. commandLineArgs]).PipeName ?? string.Empty;
        string[] parts = pipeName[(pipeName.LastIndexOf('\\') + 1)..].Split('.');
        return parts is ["SysHub", _, _, _, _, { Length: > 0 } instanceName] ? instanceName : null;
    }

    public static string ResolvePath(string localAppDataRoot, string? instanceName)
    {
        string safeName = string.Concat((instanceName ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        string folder = safeName.Length == 0 ? "SysHub" : $"SysHub-inst-{safeName}";
        return Path.Combine(localAppDataRoot, folder, "ui-state.json");
    }

    private static StateRead Load(string path, string? trustedRoot)
    {
        try
        {
            if (!File.Exists(path)) return new StateRead.Missing();
            if (!LocalPathSafety.IsSafeFilePath(path, trustedRoot, mustExist: true))
            {
                App.LogUiError($"UI state was not loaded because '{path}' is not a safe file location.");
                return new StateRead.Unreadable();
            }

            using var stream = File.OpenRead(path);
            var state = JsonSerializer.Deserialize<UiLocalState>(stream, RunnerProtocol.JsonOptions);
            return new StateRead.Loaded(state ?? throw new JsonException("The file holds null."));
        }
        catch (Exception ex)
        {
            App.LogUiError($"UI state was not loaded from '{path}'", ex);
            return ex is JsonException ? new StateRead.Corrupt() : new StateRead.Unreadable();
        }
    }

    /// <summary>Writes a temp file, then replaces the target with it. Returns false and logs on failure.</summary>
    public static bool Save(string path, UiLocalState state, string? trustedRoot = null)
    {
        string? tmpPath = null;
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            if (LocalPathSafety.EnsureSafeDirectory(directory, trustedRoot))
            {
                tmpPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                using (var stream = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, state, RunnerProtocol.JsonOptions);
                    stream.Flush(flushToDisk: true);
                }

                if (LocalPathSafety.IsSafeFilePath(path, trustedRoot))
                {
                    File.Move(tmpPath, path, overwrite: true);
                    tmpPath = null;
                    return true;
                }
            }

            App.LogUiError($"UI state was not saved because '{path}' is not a safe file location.");
            return false;
        }
        catch (Exception ex)
        {
            App.LogUiError($"UI state was not saved to '{path}'", ex);
            return false;
        }
        finally
        {
            if (tmpPath is not null)
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    /// <summary>
    /// Moves and sizes the saved window to fit inside the work area that shows most of it.
    /// Returns null when no work area shows any of it.
    /// </summary>
    public static WindowPlacement? FitToWorkAreas(
        WindowPlacement saved,
        IEnumerable<RectInt32> workAreas,
        int minWidth,
        int minHeight)
    {
        var (area, visiblePixels) = workAreas
            .Select(area => (Area: area, VisiblePixels: VisiblePixels(saved, area)))
            .DefaultIfEmpty()
            .MaxBy(candidate => candidate.VisiblePixels);
        if (visiblePixels == 0) return null;

        int width = Math.Min(Math.Max(saved.Width, minWidth), area.Width);
        int height = Math.Min(Math.Max(saved.Height, minHeight), area.Height);
        return saved with
        {
            X = Math.Clamp(saved.X, area.X, area.X + area.Width - width),
            Y = Math.Clamp(saved.Y, area.Y, area.Y + area.Height - height),
            Width = width,
            Height = height
        };
    }

    private static long VisiblePixels(WindowPlacement window, RectInt32 area)
        => Overlap(window.X, window.Width, area.X, area.Width) * Overlap(window.Y, window.Height, area.Y, area.Height);

    private static long Overlap(long startA, long lengthA, long startB, long lengthB)
        => Math.Max(0, Math.Min(startA + lengthA, startB + lengthB) - Math.Max(startA, startB));

    /// <summary>
    /// Moves restored window bounds onto <paramref name="workArea"/> when the window was moved while maximized
    /// (for example via Win+Shift+Arrow), so the next launch maximizes on that display.
    /// </summary>
    public static RectInt32 FitMaximizedBoundsToDisplay(RectInt32 restoredBounds, RectInt32 workArea)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return restoredBounds;

        int width = Math.Clamp(restoredBounds.Width > 0 ? restoredBounds.Width : workArea.Width, 1, workArea.Width);
        int height = Math.Clamp(restoredBounds.Height > 0 ? restoredBounds.Height : workArea.Height, 1, workArea.Height);
        if (Overlap(restoredBounds.X, width, workArea.X, workArea.Width) > 0
            && Overlap(restoredBounds.Y, height, workArea.Y, workArea.Height) > 0)
        {
            return new RectInt32(
                Math.Clamp(restoredBounds.X, workArea.X, workArea.X + workArea.Width - width),
                Math.Clamp(restoredBounds.Y, workArea.Y, workArea.Y + workArea.Height - height),
                width,
                height);
        }

        return new RectInt32(
            workArea.X + (workArea.Width - width) / 2,
            workArea.Y + (workArea.Height - height) / 2,
            width,
            height);
    }

    /// <summary>
    /// Converts <c>AppWindowTitleBar.RightInset</c> (physical pixels) to effective pixels for <c>TitleBar</c>'s
    /// <c>RightPaddingColumn</c> (workaround for microsoft-ui-xaml issue 10344).
    /// </summary>
    public static double? ComputeTitleBarPaddingWidth(int rightInset, double rasterizationScale)
        => rightInset > 0 && rasterizationScale > 0 && double.IsFinite(rasterizationScale)
            ? rightInset / rasterizationScale
            : null;

    private abstract record StateRead
    {
        public sealed record Loaded(UiLocalState State) : StateRead;
        public sealed record Missing : StateRead;
        public sealed record Corrupt : StateRead;
        public sealed record Unreadable : StateRead;
    }

    private static UiLocalStateStore OpenForThisProcess()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? instanceName = ResolveInstanceName(Environment.GetCommandLineArgs());
        return new UiLocalStateStore(ResolvePath(localAppData, instanceName), trustedRoot: localAppData);
    }
}
