using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SysinternalsHub.Models;

public sealed record CommandPreset(string Label, string Arguments, string Description);

/// <summary>When a launch from the window starts a tool as administrator.</summary>
public enum LaunchElevation
{
    OnRequest,
    ByDefault,
    /// <summary>SysHub runs as administrator, and a tool inherits its rights.</summary>
    Always
}

public sealed class ToolInfo : INotifyPropertyChanged
{
    private string _displayName = string.Empty;
    private string _executableName = string.Empty;
    private string _fullExecutablePath = string.Empty;
    private string _aliasName = string.Empty;
    private bool _isGui;
    private SysinternalsCategory _category;
    private string _shortDescription = string.Empty;
    private string _longDescription = string.Empty;
    private string _howToUse = string.Empty;
    private string _docsUrl = "https://learn.microsoft.com/en-us/sysinternals/";
    private bool _requiresAdminRecommended;
    private string? _iconPath;
    private bool _iconFileExists;
    private string _fallbackGlyph = "\uE756";
    private IReadOnlyList<CommandPreset> _presets = Array.Empty<CommandPreset>();
    private long _fileSizeBytes;
    private string _fileVersion = string.Empty;
    private bool _isInstalled;
    private bool _isPinned;
    private LaunchElevation _launchElevation;
    private DateTimeOffset? _lastLaunchedAt;
    private ImageSource? _cachedIconSource;

    public required string Id { get; init; }

    public required string DisplayName
    {
        get => _displayName;
        set
        {
            if (SetField(ref _displayName, value))
            {
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }

    public required string ExecutableName
    {
        get => _executableName;
        set => SetField(ref _executableName, value);
    }

    public required string FullExecutablePath
    {
        get => _fullExecutablePath;
        set => SetField(ref _fullExecutablePath, value);
    }

    public string AliasName
    {
        get => _aliasName;
        set => SetField(ref _aliasName, value);
    }

    public bool IsGui
    {
        get => _isGui;
        set
        {
            if (SetField(ref _isGui, value))
            {
                OnPropertyChanged(nameof(TypeBadgeText));
                OnPropertyChanged(nameof(AccessibleName));
                OnPropertyChanged(nameof(MetadataLine));
                OnPropertyChanged(nameof(PrimaryActionLabel));
                OnPropertyChanged(nameof(OtherActionLabel));
            }
        }
    }

    public SysinternalsCategory Category
    {
        get => _category;
        set
        {
            if (SetField(ref _category, value))
            {
                OnPropertyChanged(nameof(CategoryName));
                OnPropertyChanged(nameof(CategoryShortName));
                OnPropertyChanged(nameof(MetadataLine));
            }
        }
    }

    public string ShortDescription
    {
        get => _shortDescription;
        set => SetField(ref _shortDescription, value);
    }

    public string LongDescription
    {
        get => _longDescription;
        set => SetField(ref _longDescription, value);
    }

    public string HowToUse
    {
        get => _howToUse;
        set => SetField(ref _howToUse, value);
    }

    public string DocsUrl
    {
        get => _docsUrl;
        set => SetField(ref _docsUrl, value);
    }

    public bool RequiresAdminRecommended
    {
        get => _requiresAdminRecommended;
        set
        {
            if (SetField(ref _requiresAdminRecommended, value))
            {
                OnPropertyChanged(nameof(AdminBadgeVisibility));
                OnPropertyChanged(nameof(AccessibleName));
                OnPropertyChanged(nameof(MetadataLine));
            }
        }
    }

    public string? IconPath
    {
        get => _iconPath;
        set => UpdateIconPath(value);
    }

    public string FallbackGlyph
    {
        get => _fallbackGlyph;
        set => SetField(ref _fallbackGlyph, value);
    }

    public IReadOnlyList<CommandPreset> Presets
    {
        get => _presets;
        set => SetField(ref _presets, value);
    }

    public long FileSizeBytes
    {
        get => _fileSizeBytes;
        set
        {
            if (SetField(ref _fileSizeBytes, value))
            {
                OnPropertyChanged(nameof(FileSizeText));
            }
        }
    }

    public string FileVersion
    {
        get => _fileVersion;
        set => SetField(ref _fileVersion, value);
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set => SetField(ref _isInstalled, value);
    }

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned != value)
            {
                _isPinned = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PinGlyph));
                OnPropertyChanged(nameof(PinTooltip));
                OnPropertyChanged(nameof(AccessibleName));
            }
        }
    }

    public LaunchElevation LaunchElevation
    {
        get => _launchElevation;
        set
        {
            if (SetField(ref _launchElevation, value))
            {
                OnPropertyChanged(nameof(LaunchesElevated));
                OnPropertyChanged(nameof(PrimaryActionLabel));
                OnPropertyChanged(nameof(PrimaryActionGlyph));
                OnPropertyChanged(nameof(OtherActionLabel));
                OnPropertyChanged(nameof(OtherActionGlyph));
                OnPropertyChanged(nameof(OtherActionVisibility));
                OnPropertyChanged(nameof(AdminActionVisibility));
            }
        }
    }

    public DateTimeOffset? LastLaunchedAt
    {
        get => _lastLaunchedAt;
        set => SetField(ref _lastLaunchedAt, value);
    }

    public bool HasCustomIcon => _iconFileExists;

    public ImageSource? IconImageSource
    {
        get
        {
            if (_cachedIconSource is not null) return _cachedIconSource;
            if (_iconFileExists && !string.IsNullOrEmpty(_iconPath))
            {
                try { _cachedIconSource = new BitmapImage(new Uri(_iconPath)); }
                catch { }
            }
            return _cachedIconSource;
        }
    }

    public Visibility CustomIconVisibility => HasCustomIcon ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackIconVisibility => HasCustomIcon ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdminBadgeVisibility => RequiresAdminRecommended ? Visibility.Visible : Visibility.Collapsed;
    public string TypeBadgeText => IsGui ? "GUI" : "CLI";
    public string MetadataLine => RequiresAdminRecommended
        ? $"{CategoryShortName}  •  {TypeBadgeText}  •  Admin"
        : $"{CategoryShortName}  •  {TypeBadgeText}";
    public string CategoryName => CategoryMeta.For(Category).DisplayName;
    public string CategoryShortName => CategoryMeta.For(Category).ShortName;

    public string PinGlyph => IsPinned ? "\uE841" : "\uE718";
    public string PinTooltip => IsPinned ? "Unpin from Quick access" : "Pin to Quick access";
    public string AccessibleName =>
        $"{DisplayName}, {TypeBadgeText}"
        + (RequiresAdminRecommended ? ", administrator recommended" : string.Empty)
        + (IsPinned ? ", pinned" : string.Empty);

    // RegJump opens Registry Editor and ends, so SysHub.exe starts it without a terminal.
    private bool OpensTerminal => !IsGui && !string.Equals(Id, "regjump", StringComparison.OrdinalIgnoreCase);

    // The labels and the clicks both read this, so a button always does what it says.
    public bool LaunchesElevated => LaunchElevation != LaunchElevation.OnRequest;
    public string PrimaryActionLabel => (OpensTerminal, LaunchesElevated) switch
    {
        (false, false) => "Launch",
        (false, true) => "Launch as administrator",
        (true, false) => "Run in Terminal",
        (true, true) => "Run as administrator"
    };
    public string OtherActionLabel => (OpensTerminal, LaunchesElevated) switch
    {
        (_, false) => "Run as administrator",
        (false, true) => "Launch without administrator rights",
        (true, true) => "Run without administrator rights"
    };
    public string PrimaryActionGlyph => ActionGlyph(LaunchesElevated);
    public string OtherActionGlyph => ActionGlyph(!LaunchesElevated);
    private static string ActionGlyph(bool elevated) => elevated ? "\uEA18" : "\uE768";
    public Visibility OtherActionVisibility => LaunchElevation == LaunchElevation.Always ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AdminActionVisibility => LaunchesElevated ? Visibility.Collapsed : Visibility.Visible;

    public string FileSizeText => FileSizeBytes switch
    {
        <= 0 => "—",
        < 1024 => $"{FileSizeBytes} B",
        < 1024 * 1024 => $"{FileSizeBytes / 1024.0:F0} KB",
        _ => $"{FileSizeBytes / (1024.0 * 1024.0):F2} MB"
    };

    public override string ToString() => DisplayName;

    public void UpdateIconPath(string? newPath)
    {
        bool exists = !string.IsNullOrEmpty(newPath) && File.Exists(newPath);
        if (string.Equals(_iconPath, newPath, StringComparison.OrdinalIgnoreCase) && _iconFileExists == exists)
        {
            return;
        }
        _iconPath = newPath;
        _iconFileExists = exists;
        _cachedIconSource = null;
        OnPropertyChanged(nameof(IconPath));
        OnPropertyChanged(nameof(HasCustomIcon));
        OnPropertyChanged(nameof(IconImageSource));
        OnPropertyChanged(nameof(CustomIconVisibility));
        OnPropertyChanged(nameof(FallbackIconVisibility));
    }

    public void UpdateFrom(
        string displayName,
        string executableName,
        string fullExecutablePath,
        string aliasName,
        bool isGui,
        SysinternalsCategory category,
        string shortDescription,
        string longDescription,
        string howToUse,
        string docsUrl,
        bool requiresAdminRecommended,
        string? iconPath,
        string fallbackGlyph,
        IReadOnlyList<CommandPreset> presets,
        long fileSizeBytes,
        string fileVersion,
        bool isInstalled,
        bool isPinned)
    {
        DisplayName = displayName;
        ExecutableName = executableName;
        FullExecutablePath = fullExecutablePath;
        AliasName = aliasName;
        IsGui = isGui;
        Category = category;
        ShortDescription = shortDescription;
        LongDescription = longDescription;
        HowToUse = howToUse;
        DocsUrl = docsUrl;
        RequiresAdminRecommended = requiresAdminRecommended;
        UpdateIconPath(iconPath);
        FallbackGlyph = fallbackGlyph;
        Presets = presets;
        FileSizeBytes = fileSizeBytes;
        FileVersion = fileVersion;
        IsInstalled = isInstalled;
        IsPinned = isPinned;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public static class ToolSearch
{
    private static readonly Func<ToolInfo, Query, bool>[] s_tiersBestFirst =
    [
        IsNamed,
        StartsName,
        StartsWordInName,
        IsInsideName,
        IsInsideDescription
    ];

    /// <summary>Returns the matching tools, best match first. Ties are ordered by display name.</summary>
    public static IReadOnlyList<ToolInfo> Rank(IEnumerable<ToolInfo> tools, string? query)
    {
        var parsed = Query.Parse(query);
        if (parsed.Key.Length == 0) return [];

        return tools
            .Select(tool => (Tool: tool, Tier: Array.FindIndex(s_tiersBestFirst, matches => matches(tool, parsed))))
            .Where(hit => hit.Tier >= 0)
            .OrderBy(hit => hit.Tier)
            .ThenBy(hit => hit.Tool.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(hit => hit.Tool)
            .ToArray();
    }

    /// <summary>Returns the tool the query names in full, or null when it names none or more than one.</summary>
    public static ToolInfo? FindExact(IEnumerable<ToolInfo> tools, string? query)
    {
        var parsed = Query.Parse(query);
        var named = tools.Where(tool => IsNamed(tool, parsed)).Take(2).ToArray();
        return named.Length == 1 ? named[0] : null;
    }

    private static bool IsNamed(ToolInfo tool, Query query)
        => TypedNames(tool).Any(name => name.Equals(query.Key, StringComparison.OrdinalIgnoreCase));

    private static bool StartsName(ToolInfo tool, Query query)
        => TypedNames(tool).Any(name => name.StartsWith(query.Key, StringComparison.OrdinalIgnoreCase));

    private static bool StartsWordInName(ToolInfo tool, Query query)
        => tool.DisplayName.Split(' ').Any(word => ToKey(word).StartsWith(query.Key, StringComparison.OrdinalIgnoreCase));

    private static bool IsInsideName(ToolInfo tool, Query query)
        => new[] { tool.Id, tool.DisplayName, ExecutableStem(tool) }
            .Any(name => ToKey(name).Contains(query.Key, StringComparison.OrdinalIgnoreCase));

    private static bool IsInsideDescription(ToolInfo tool, Query query)
        => tool.ShortDescription.Contains(query.Text, StringComparison.OrdinalIgnoreCase)
            || tool.CategoryName.Contains(query.Text, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> TypedNames(ToolInfo tool)
    {
        string stem = ExecutableStem(tool);
        return new[] { tool.Id, tool.DisplayName, stem, $"{stem}.exe", $"{stem}64", $"{stem}64.exe" }.Select(ToKey);
    }

    private static string ExecutableStem(ToolInfo tool)
    {
        string stem = Path.GetFileNameWithoutExtension(tool.ExecutableName);
        return stem.EndsWith("64", StringComparison.Ordinal) ? stem[..^2] : stem;
    }

    private static string ToKey(string text) => string.Concat(text.Where(char.IsLetterOrDigit));

    private readonly record struct Query(string Key, string Text)
    {
        public static Query Parse(string? raw)
        {
            string text = (raw ?? string.Empty).Trim();
            return new Query(ToKey(text), text);
        }
    }
}
