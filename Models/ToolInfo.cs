using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI;

namespace SysinternalsHub.Models;

public sealed record CommandPreset(string Label, string Arguments, string Description);

public sealed class ToolInfo : INotifyPropertyChanged
{
    [ThreadStatic]
    private static Dictionary<SysinternalsCategory, Brush>? s_cliTileBrushCache;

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
    private DateTimeOffset? _lastLaunchedAt;
    private ImageSource? _cachedIconSource;

    public required string Id { get; init; }

    public required string DisplayName
    {
        get => _displayName;
        set => SetField(ref _displayName, value);
    }

    public required string ExecutableName
    {
        get => _executableName;
        set
        {
            if (SetField(ref _executableName, value))
            {
                OnPropertyChanged(nameof(DefaultCommandExample));
            }
        }
    }

    public required string FullExecutablePath
    {
        get => _fullExecutablePath;
        set => SetField(ref _fullExecutablePath, value);
    }

    public string AliasName
    {
        get => _aliasName;
        set
        {
            if (SetField(ref _aliasName, value))
            {
                OnPropertyChanged(nameof(DefaultCommandExample));
            }
        }
    }

    public bool IsGui
    {
        get => _isGui;
        set
        {
            if (SetField(ref _isGui, value))
            {
                OnPropertyChanged(nameof(TypeBadgeText));
                OnPropertyChanged(nameof(MetadataLine));
                OnPropertyChanged(nameof(PrimaryActionLabel));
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
                OnPropertyChanged(nameof(CliIconTileBrush));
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
        set
        {
            if (SetField(ref _presets, value))
            {
                OnPropertyChanged(nameof(DefaultCommandExample));
            }
        }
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

    public Brush CliIconTileBrush => GetOrCreateCategoryBrush(Category);

    public string PinGlyph => IsPinned ? "\uE735" : "\uE734";
    public string PinTooltip => IsPinned ? "Unpin from Quick Access" : "Pin to Quick Access";
    public string PrimaryActionLabel => IsGui ? "Launch" : "Run in Terminal";

    public string FileSizeText => FileSizeBytes switch
    {
        <= 0 => "—",
        < 1024 => $"{FileSizeBytes} B",
        < 1024 * 1024 => $"{FileSizeBytes / 1024.0:F0} KB",
        _ => $"{FileSizeBytes / (1024.0 * 1024.0):F2} MB"
    };

    public string DefaultCommandExample =>
        Presets.Count > 0 && !string.IsNullOrWhiteSpace(Presets[0].Arguments)
            ? $"{(string.IsNullOrEmpty(AliasName) ? ExecutableName : AliasName)} {Presets[0].Arguments}"
            : (string.IsNullOrEmpty(AliasName) ? ExecutableName : AliasName);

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

    private static Brush GetOrCreateCategoryBrush(SysinternalsCategory category)
    {
        s_cliTileBrushCache ??= new Dictionary<SysinternalsCategory, Brush>(6);
        if (s_cliTileBrushCache.TryGetValue(category, out var cached))
        {
            return cached;
        }

        var (top, bottom) = category switch
        {
            SysinternalsCategory.Process => (Color.FromArgb(255, 45, 108, 176), Color.FromArgb(255, 30, 74, 130)),
            SysinternalsCategory.FileAndDisk => (Color.FromArgb(255, 34, 122, 108), Color.FromArgb(255, 22, 86, 78)),
            SysinternalsCategory.Networking => (Color.FromArgb(255, 76, 98, 196), Color.FromArgb(255, 52, 68, 150)),
            SysinternalsCategory.Security => (Color.FromArgb(255, 178, 114, 34), Color.FromArgb(255, 134, 82, 22)),
            SysinternalsCategory.SystemInfo => (Color.FromArgb(255, 36, 120, 152), Color.FromArgb(255, 24, 84, 112)),
            _ => (Color.FromArgb(255, 86, 98, 116), Color.FromArgb(255, 58, 68, 84))
        };

        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.2, 0),
            EndPoint = new Windows.Foundation.Point(0.8, 1),
            GradientStops =
            {
                new GradientStop { Color = top, Offset = 0.0 },
                new GradientStop { Color = bottom, Offset = 1.0 }
            }
        };
        s_cliTileBrushCache[category] = brush;
        return brush;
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
