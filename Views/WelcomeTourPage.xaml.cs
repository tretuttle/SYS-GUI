using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace SysinternalsHub.Views;

public sealed partial class WelcomeTourPage : Page
{
    private const double StageHeight = 362.0;
    private const double TileSize = 56.0;
    private const float ParallaxMaxOffsetX = 36f;
    private const float ParallaxMaxOffsetY = 20f;

    internal sealed class ParallaxTile
    {
        public required Button Control { get; init; }
        public required ToolInfo Tool { get; init; }
        public required int Col { get; init; }
        public required int Row { get; init; }
        public double HomeX;
        public double HomeY;
        public required float ParallaxFactor { get; init; }
        public required float BaseScale { get; init; }
        public required double BaseOpacity { get; init; }
        public required double IntroDelaySec { get; init; }
        public required int BaseZIndex { get; init; }

        public float CurrentHoverScale = 1f;
        public float CurrentHoverLift = 0f;
        public float CurrentPushX = 0f;
        public float CurrentPushY = 0f;
    }

    private sealed class WarpStreak
    {
        public required Line Shape { get; init; }
        public required double AngleRad { get; init; }
        public required double DelaySec { get; init; }
        public required double MaxRadius { get; init; }
    }

    private static readonly string[] FocalHeartToolIds =
    {
        "procexp", "Autoruns", "Procmon", "ZoomIt",
        "tcpview", "Winobj", "Desktops", "DiskView",
        "ADExplorer", "BGInfo", "CacheSet", "AccessEnum",
        "Dbgview", "Diskmon", "ADInsight", "RAMMap",
        "NotMyFault", "Disk2vhd", "LoadOrd", "CoreinfoEx",
        "CPUSTRES", "ShareEnum", "vmmap", "Autologon"
    };

    private static readonly string[] WingCliToolIds =
    {
        "sigcheck", "PsExec", "Coreinfo", "du", "tcpvcon", "accesschk",
        "procdump", "Clockres", "handle", "psping", "Sysmon", "strings",
        "sdelete", "pslist", "PsInfo", "efsdump", "streams", "junction",
        "Listdlls", "pskill", "RegJump", "ru"
    };

    private static bool _hasPlayedFullWarpOnce;

    private readonly List<ToolInfo> _tourTools = new();
    private readonly List<ParallaxTile> _tiles = new();
    private readonly List<WarpStreak> _streaks = new();
    private readonly Stopwatch _clock = new();
    private readonly UISettings _uiSettings = new();

    private ToolInfo? _selectedTool;
    private ParallaxTile? _hoveredTile;
    private ParallaxTile? _focusedTile;
    private bool _renderHooked;
    private double _lastTickSec;
    private double _stageWidth = 1040.0;

    private float _targetNormX;
    private float _targetNormY;
    private float _curNormX;
    private float _curNormY;
    private double _pointerStageX = 520.0;
    private double _pointerStageY = 140.0;
    private bool _pointerInside;
    private float _scrollParallaxY;

    private double _introStartSec;
    private bool _introPlaying;
    private bool _introIsQuickSettle;
    private double _tooltipOpacity;
    private double _tooltipX;
    private double _tooltipY;

    public WelcomeTourPage()
    {
        InitializeComponent();
        Loaded += WelcomeTourPage_Loaded;
        Unloaded += WelcomeTourPage_Unloaded;
        ActualThemeChanged += (_, _) => ApplyGlassThemeBrushes();
    }

    private void WelcomeTourPage_Loaded(object sender, RoutedEventArgs e)
    {
        var logoPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SysHubLogo.png");
        if (File.Exists(logoPath))
        {
            HeroLogoImage.Source = new BitmapImage(new Uri(logoPath));
        }

        if (ParallaxStage.ActualWidth > 100)
        {
            _stageWidth = ParallaxStage.ActualWidth;
        }

        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;

        RebuildCatalogVisuals(preserveSelection: false);

        _clock.Restart();
        _lastTickSec = 0;

        bool allowAnim = _uiSettings.AnimationsEnabled;
        StartIntroAnimation(fullWarp: allowAnim && !_hasPlayedFullWarpOnce, quickSettle: allowAnim && _hasPlayedFullWarpOnce);
        _hasPlayedFullWarpOnce = true;

        if (_introPlaying)
        {
            AttachRenderLoop();
        }
    }

    private void WelcomeTourPage_Unloaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        DetachRenderLoop();
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            RebuildCatalogVisuals(preserveSelection: true);
        });

    private void RebuildCatalogVisuals(bool preserveSelection)
    {
        string? selectedId = preserveSelection ? _selectedTool?.Id : null;

        int count = App.Discovery.Tools.Count;
        WelcomeSubtitleText.Text = count > 0
            ? $"{count} Windows diagnostic utilities from Microsoft Sysinternals, organized into one native launcher."
            : "Windows diagnostic utilities from Microsoft Sysinternals, organized into one native launcher.";

        _hoveredTile = null;
        _focusedTile = null;
        BuildSidebar();
        BuildHoneycombCanopy();
        BuildWarpStreaks();
        LayoutCanopyForCurrentWidth();
        ApplyGlassThemeBrushes();

        if (!_introPlaying)
        {
            foreach (var t in _tiles)
            {
                t.Control.Opacity = t.BaseOpacity;
                t.Control.Scale = new Vector3(t.BaseScale, t.BaseScale, 1f);
                t.Control.Translation = Vector3.Zero;
            }
        }

        if (!string.IsNullOrEmpty(selectedId))
        {
            var match = _tourTools.FirstOrDefault(t => t.Id.Equals(selectedId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectToolInSidebar(match);
            }
        }
    }

    private void ParallaxStage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 10) return;
        _stageWidth = e.NewSize.Width;
        StageClipRect.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height + 24);
        LayoutCanopyForCurrentWidth();
    }

    private void LayoutCanopyForCurrentWidth()
    {
        double w = Math.Max(200.0, _stageWidth);
        double centerX = w * 0.5;

        Canvas.SetLeft(GlowLeft, w * 0.04 - 120);
        Canvas.SetLeft(GlowCenter, centerX - 260);
        Canvas.SetLeft(GlowRight, w * 0.96 - 460);
        Canvas.SetLeft(GlowApex, centerX - 140);

        double pitchX = Math.Clamp(w / 12.2, 32.0, 94.0);
        const double pitchY = 64.0;
        const double topY = -8.0;

        foreach (var pt in _tiles)
        {
            double colOffsetY = IsOddColumn(pt.Col) ? pitchY * 0.5 : 0.0;
            pt.HomeX = centerX + pt.Col * pitchX - TileSize * 0.5;
            pt.HomeY = topY + colOffsetY + pt.Row * pitchY;
            Canvas.SetLeft(pt.Control, pt.HomeX);
            Canvas.SetTop(pt.Control, pt.HomeY);
        }
    }

    private static bool IsOddColumn(int col) => (Math.Abs(col) % 2) == 1;

    private (float X, float Y) GetParallaxOffset(ParallaxTile tile)
        => (_curNormX * tile.ParallaxFactor * ParallaxMaxOffsetX,
            _curNormY * tile.ParallaxFactor * ParallaxMaxOffsetY);

    private void ApplyGlassThemeBrushes()
    {
        bool isDark = ActualTheme != ElementTheme.Light;

        var tileBg = new SolidColorBrush(isDark
            ? Color.FromArgb(28, 255, 255, 255)
            : Color.FromArgb(175, 255, 255, 255));

        var tileBorder = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = isDark ? Color.FromArgb(72, 255, 255, 255) : Color.FromArgb(230, 255, 255, 255), Offset = 0.0 },
                new GradientStop { Color = isDark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(35, 0, 0, 0), Offset = 1.0 }
            }
        };

        foreach (var pt in _tiles)
        {
            pt.Control.Background = tileBg;
            pt.Control.BorderBrush = tileBorder;
        }

        HeroBadge.Background = new SolidColorBrush(isDark
            ? Color.FromArgb(52, 255, 255, 255)
            : Color.FromArgb(225, 255, 255, 255));
        HeroBadge.BorderBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 0),
            EndPoint = new Point(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = isDark ? Color.FromArgb(115, 255, 255, 255) : Color.FromArgb(245, 255, 255, 255), Offset = 0.0 },
                new GradientStop { Color = isDark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(48, 0, 0, 0), Offset = 1.0 }
            }
        };

        GlowLeft.Opacity = isDark ? 0.34 : 0.22;
        GlowCenter.Opacity = isDark ? 0.26 : 0.16;
        GlowRight.Opacity = isDark ? 0.34 : 0.22;
        GlowApex.Opacity = isDark ? 0.22 : 0.14;

        Color[] streakPalette = isDark
            ? new[]
            {
                Color.FromArgb(165, 255, 255, 255),
                Color.FromArgb(140, 96, 165, 250),
                Color.FromArgb(135, 245, 158, 11),
                Color.FromArgb(120, 148, 163, 184),
            }
            : new[]
            {
                Color.FromArgb(170, 30, 64, 175),
                Color.FromArgb(165, 2, 132, 199),
                Color.FromArgb(170, 217, 119, 6),
                Color.FromArgb(145, 71, 85, 105),
            };
        for (int i = 0; i < _streaks.Count; i++)
        {
            _streaks[i].Shape.Stroke = new SolidColorBrush(streakPalette[i % streakPalette.Length]);
        }
    }

    private void AttachRenderLoop()
    {
        if (_renderHooked) return;
        _lastTickSec = _clock.Elapsed.TotalSeconds;
        CompositionTarget.Rendering += OnCompositionRendering;
        _renderHooked = true;
    }

    private void DetachRenderLoop()
    {
        if (!_renderHooked) return;
        CompositionTarget.Rendering -= OnCompositionRendering;
        _renderHooked = false;
    }

    internal void ReplayFullWarpIntro()
    {
        if (!_uiSettings.AnimationsEnabled) return;
        StartIntroAnimation(fullWarp: true, quickSettle: false);
        AttachRenderLoop();
    }

    internal void SetSimulatedPointer(double normX, double normY, bool inside)
    {
        _pointerInside = inside;
        _targetNormX = (float)Math.Clamp(normX, -1.0, 1.0);
        _targetNormY = (float)Math.Clamp(normY, -1.0, 1.0);
        _pointerStageX = (normX * 0.5 + 0.5) * _stageWidth;
        _pointerStageY = (normY * 0.5 + 0.5) * StageHeight;

        ParallaxTile? nearest = null;
        if (inside)
        {
            double bestDist = 42.0;
            foreach (var t in _tiles)
            {
                var (paraX, paraY) = GetParallaxOffset(t);
                double cx = t.HomeX + TileSize * 0.5 + paraX;
                double cy = t.HomeY + TileSize * 0.5 + paraY;
                double d = double.Hypot(_pointerStageX - cx, _pointerStageY - cy);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearest = t;
                }
            }
        }

        if (_hoveredTile != nearest)
        {
            if (_hoveredTile is not null)
                VisualStateManager.GoToState(_hoveredTile.Control, "Normal", true);
            _hoveredTile = nearest;
            if (_hoveredTile is not null)
                VisualStateManager.GoToState(_hoveredTile.Control, "PointerOver", true);
        }

        AttachRenderLoop();
    }

    internal void SelectToolById(string toolId)
    {
        var tool = _tourTools.FirstOrDefault(t => t.Id.Equals(toolId, StringComparison.OrdinalIgnoreCase));
        if (tool is not null) SelectToolInSidebar(tool);
    }

    private void StartIntroAnimation(bool fullWarp, bool quickSettle)
    {
        _introStartSec = _clock.Elapsed.TotalSeconds;
        _introPlaying = fullWarp || quickSettle;
        _introIsQuickSettle = !fullWarp && quickSettle;

        if (!_introPlaying)
        {
            foreach (var t in _tiles)
            {
                t.Control.Opacity = t.BaseOpacity;
                t.Control.Scale = new Vector3(t.BaseScale, t.BaseScale, 1f);
                t.Control.Translation = Vector3.Zero;
            }
            HeroBadge.Opacity = 1;
            HeroBadge.Scale = Vector3.One;
            HeroBadge.Translation = Vector3.Zero;
            HeroHaloRing.Opacity = 0;
            WelcomeCopyPanel.Opacity = 1;
            WelcomeCopyPanel.Translation = Vector3.Zero;
            AmbientGlowCanvas.Opacity = 1;
            foreach (var s in _streaks) s.Shape.Opacity = 0;
        }
    }

    private void BuildSidebar()
    {
        TourListView.Items.Clear();
        _tourTools.Clear();

        TourListView.Items.Add(CreateSidebarItem("\uE734", null, "Getting started", null));

        var guiTools = App.Discovery.Tools.Where(t => t.IsGui).OrderBy(t => t.DisplayName).ToList();
        var cliTools = WingCliToolIds
            .Select(id => App.Discovery.Tools.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            .Where(t => t is not null)
            .Cast<ToolInfo>()
            .ToList();

        _tourTools.AddRange(guiTools);
        _tourTools.AddRange(cliTools);

        foreach (var tool in _tourTools)
        {
            TourListView.Items.Add(CreateSidebarItem(tool.FallbackGlyph, tool.IconPath, tool.DisplayName, tool));
        }

        TourListView.SelectedIndex = 0;
    }

    private static ListViewItem CreateSidebarItem(string glyph, string? iconPath, string label, ToolInfo? tool)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Padding = new Thickness(2, 4, 2, 4) };
        if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
        {
            panel.Children.Add(new Image
            {
                Source = new BitmapImage(new Uri(iconPath)),
                Width = 18,
                Height = 18,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else if (tool is not null)
        {
            panel.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Background = tool.CliIconTileBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 10,
                    Foreground = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255))
                }
            });
        }
        else
        {
            panel.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });

        return new ListViewItem { Content = panel, Tag = tool };
    }

    private void BuildHoneycombCanopy()
    {
        MosaicCanvas.Children.Clear();
        _tiles.Clear();

        var orderedSlots = BuildCanopySlots();
        var combinedTools = SelectCanopyTools(orderedSlots.Count);
        var readingOrderedTiles = OrderCanopyTilesByReadingOrder(orderedSlots, combinedTools);

        foreach (var (col, row, heartDist, effRow, tool) in readingOrderedTiles)
        {
            var pt = CreateCanopyTile(col, row, heartDist, effRow, tool);
            MosaicCanvas.Children.Add(pt.Control);
            _tiles.Add(pt);
        }

        HeroBadge.CenterPoint = new Vector3(37f, 37f, 0f);
        HeroHaloRing.CenterPoint = new Vector3(110f, 110f, 0f);
    }

    private List<ToolInfo> SelectCanopyTools(int capacity)
    {
        var iconPool = new List<ToolInfo>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in FocalHeartToolIds)
        {
            var t = App.Discovery.Tools.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && x.HasCustomIcon && File.Exists(x.IconPath!));
            if (t is not null && usedIds.Add(t.Id)) iconPool.Add(t);
        }
        foreach (var t in App.Discovery.Tools.Where(x => x.IsGui && x.HasCustomIcon && File.Exists(x.IconPath!)))
        {
            if (usedIds.Add(t.Id)) iconPool.Add(t);
        }

        var wingPool = new List<ToolInfo>();
        foreach (var id in WingCliToolIds)
        {
            var t = App.Discovery.Tools.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (t is not null && usedIds.Add(t.Id)) wingPool.Add(t);
        }
        foreach (var t in App.Discovery.Tools)
        {
            if (usedIds.Add(t.Id)) wingPool.Add(t);
        }

        var combined = new List<ToolInfo>(capacity);
        combined.AddRange(iconPool);
        combined.AddRange(wingPool);
        return combined;
    }

    private static List<(int Col, int Row, double HeartDist)> BuildCanopySlots()
    {
        var columnDepths = new (int Col, int Rows)[]
        {
            (-6, 2), (-5, 2), (-4, 3), (-3, 3), (-2, 4), (-1, 4),
            ( 0, 3),
            ( 1, 4), ( 2, 4), ( 3, 3), ( 4, 3), ( 5, 2), ( 6, 2),
        };

        var allSlots = new List<(int Col, int Row, double HeartDist)>();
        foreach (var (col, rows) in columnDepths)
        {
            double stagger = IsOddColumn(col) ? 0.5 : 0.0;
            for (int r = 0; r < rows; r++)
            {
                double effRow = r + stagger;
                double heartDist = double.Hypot(col * 0.92, (effRow - 2.1) * 1.15);
                allSlots.Add((col, r, heartDist));
            }
        }

        return allSlots.OrderBy(s => s.HeartDist).ToList();
    }

    private static List<(int Col, int Row, double HeartDist, double EffRow, ToolInfo Tool)> OrderCanopyTilesByReadingOrder(
        List<(int Col, int Row, double HeartDist)> orderedSlots,
        List<ToolInfo> combinedTools)
    {
        int count = Math.Min(orderedSlots.Count, combinedTools.Count);

        // Assign tools radially (iconic GUI tools in the focal heart, CLI tools in outer wings),
        // then add controls in visual reading order (top-to-bottom, left-to-right) for natural Tab order.
        var readingOrderedTiles = new List<(int Col, int Row, double HeartDist, double EffRow, ToolInfo Tool)>(count);
        for (int i = 0; i < count; i++)
        {
            var (col, row, heartDist) = orderedSlots[i];
            double effRow = row + (IsOddColumn(col) ? 0.5 : 0.0);
            readingOrderedTiles.Add((col, row, heartDist, effRow, combinedTools[i]));
        }

        readingOrderedTiles.Sort((a, b) =>
        {
            int rowCmp = a.EffRow.CompareTo(b.EffRow);
            return rowCmp != 0 ? rowCmp : a.Col.CompareTo(b.Col);
        });

        return readingOrderedTiles;
    }

    private static UIElement CreateTileIconVisual(ToolInfo tool)
    {
        if (tool.HasCustomIcon && File.Exists(tool.IconPath!))
        {
            return new Image
            {
                Source = new BitmapImage(new Uri(tool.IconPath!)),
                Width = 32,
                Height = 32
            };
        }

        return new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(7),
            Background = tool.CliIconTileBrush,
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Child = new FontIcon
            {
                Glyph = tool.FallbackGlyph,
                FontSize = 16,
                Foreground = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255))
            }
        };
    }

    private ParallaxTile CreateCanopyTile(int col, int row, double heartDist, double effRow, ToolInfo tool)
    {
        double normX = Math.Abs(col) / 6.0;
        double normY = effRow / 3.5;

        float parallaxFactor = (float)Math.Clamp(-0.98 + (1.0 - normX) * 0.72 + normY * 0.52, -1.0, 0.30);
        float baseScale = (float)Math.Clamp(0.84 + (1.0 - normX) * 0.12 + normY * 0.06, 0.84, 1.02);

        double edgeFade = 1.0 - Math.Pow(normX, 1.85) * 0.62;
        double topSoften = (row == 0 && !IsOddColumn(col)) ? 0.88 : 1.0;
        double baseOpacity = Math.Clamp(edgeFade * topSoften, 0.34, 1.0);

        double introDelay = Math.Clamp((heartDist / 6.2) * 0.24, 0.0, 0.26);
        int baseZ = (int)((parallaxFactor + 1.2f) * 20);

        var tileBtn = new Button
        {
            Width = TileSize,
            Height = TileSize,
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            CenterPoint = new Vector3((float)(TileSize * 0.5), (float)(TileSize * 0.5), 0f),
            Content = CreateTileIconVisual(tool)
        };
        AutomationProperties.SetName(tileBtn, tool.DisplayName);
        AutomationProperties.SetHelpText(tileBtn, tool.ShortDescription);
        ToolTipService.SetToolTip(tileBtn, $"{tool.DisplayName} — {tool.ShortDescription}");

        Canvas.SetZIndex(tileBtn, baseZ);

        var pt = new ParallaxTile
        {
            Control = tileBtn,
            Tool = tool,
            Col = col,
            Row = row,
            ParallaxFactor = parallaxFactor,
            BaseScale = baseScale,
            BaseOpacity = baseOpacity,
            IntroDelaySec = introDelay,
            BaseZIndex = baseZ
        };

        tileBtn.PointerEntered += (_, _) =>
        {
            _hoveredTile = pt;
            AttachRenderLoop();
        };
        tileBtn.PointerExited += (_, _) =>
        {
            if (_hoveredTile == pt) _hoveredTile = null;
            AttachRenderLoop();
        };
        tileBtn.GotFocus += (_, _) =>
        {
            _focusedTile = pt;
            if (_uiSettings.AnimationsEnabled)
            {
                AttachRenderLoop();
            }
            else
            {
                PositionFloatingTooltipImmediate(pt);
            }
        };
        tileBtn.LostFocus += (_, _) =>
        {
            if (_focusedTile == pt)
            {
                _focusedTile = null;
                if (_uiSettings.AnimationsEnabled)
                {
                    AttachRenderLoop();
                }
                else if (_hoveredTile is null)
                {
                    _tooltipOpacity = 0.0;
                    FloatingTileTooltip.Opacity = 0.0;
                }
            }
        };
        tileBtn.Click += (_, _) =>
        {
            if (_tourTools.Any(x => x.Id.Equals(tool.Id, StringComparison.OrdinalIgnoreCase)))
            {
                SelectToolInSidebar(tool);
            }
            else
            {
                App.MainWindowInstance?.NavigateToTool(tool);
            }
        };

        return pt;
    }

    private void BuildWarpStreaks()
    {
        WarpStreaksCanvas.Children.Clear();
        _streaks.Clear();

        Color[] palette =
        {
            Color.FromArgb(165, 255, 255, 255),
            Color.FromArgb(140, 96, 165, 250),
            Color.FromArgb(135, 245, 158, 11),
            Color.FromArgb(120, 148, 163, 184),
        };

        for (int i = 0; i < 20; i++)
        {
            double angle = (i / 20.0) * Math.PI * 2.0 + (i % 2 == 0 ? 0.06 : -0.05);
            var line = new Line
            {
                Stroke = new SolidColorBrush(palette[i % palette.Length]),
                StrokeThickness = i % 3 == 0 ? 1.4 : 0.9,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Opacity = 0
            };
            WarpStreaksCanvas.Children.Add(line);
            _streaks.Add(new WarpStreak
            {
                Shape = line,
                AngleRad = angle,
                DelaySec = (i % 5) * 0.03,
                MaxRadius = 280.0 + (i % 4) * 75.0
            });
        }
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        if (GettingStartedView.Visibility != Visibility.Visible) return;

        double now = _clock.Elapsed.TotalSeconds;
        float dt = (float)Math.Clamp(now - _lastTickSec, 0.001, 0.05);
        _lastTickSec = now;

        float smooth = 1f - MathF.Exp(-7.5f * dt);
        float goalX = _pointerInside ? _targetNormX : 0f;
        float goalY = _pointerInside ? _targetNormY : 0f;
        _curNormX += (goalX - _curNormX) * smooth;
        _curNormY += (goalY - _curNormY) * smooth;

        double elapsedIntro = now - _introStartSec;
        double warpTotalDuration = _introIsQuickSettle ? 0.55 : 1.35;
        if (_introPlaying && elapsedIntro > warpTotalDuration + 0.35)
        {
            _introPlaying = false;
        }

        float hoverLerp = 1f - MathF.Exp(-15f * dt);
        var activeTile = _hoveredTile ?? _focusedTile;

        UpdateAmbientGlow(elapsedIntro);
        UpdateWarpStreaks(elapsedIntro);
        UpdateHoneycombTiles(elapsedIntro, hoverLerp, activeTile);
        UpdateHeroCenterLogo(elapsedIntro);
        var (targetTipOp, goalTipX, goalTipY) = UpdateFloatingTooltip(activeTile, hoverLerp);
        TryDetachSettledRenderLoop(activeTile, targetTipOp, goalTipX, goalTipY);
    }

    private void UpdateAmbientGlow(double elapsedIntro)
    {
        AmbientGlowCanvas.Translation = new Vector3(-_curNormX * 44f, -_curNormY * 22f + _scrollParallaxY * 0.25f, 0f);
        AmbientGlowCanvas.Opacity = (_introPlaying && !_introIsQuickSettle)
            ? EaseOutCubic(Math.Clamp((elapsedIntro - 0.50) / 0.72, 0.0, 1.0))
            : 1.0;
    }

    private void UpdateWarpStreaks(double elapsedIntro)
    {
        double originX = _stageWidth * 0.5;
        double originY = 148.0;
        foreach (var s in _streaks)
        {
            if (_introPlaying && !_introIsQuickSettle)
            {
                double t = (elapsedIntro - s.DelaySec) / 0.52;
                if (t > 0 && t < 1)
                {
                    double headR = EaseOutCubic(t) * s.MaxRadius;
                    double tailR = EaseOutCubic(Math.Max(0, t - 0.24)) * s.MaxRadius;
                    double cos = Math.Cos(s.AngleRad);
                    double sin = Math.Sin(s.AngleRad);
                    s.Shape.X1 = originX + cos * tailR;
                    s.Shape.Y1 = originY + sin * tailR;
                    s.Shape.X2 = originX + cos * headR;
                    s.Shape.Y2 = originY + sin * headR;
                    s.Shape.Opacity = Math.Sin(t * Math.PI) * 0.68;
                }
                else
                {
                    s.Shape.Opacity = 0;
                }
            }
            else if (s.Shape.Opacity > 0)
            {
                s.Shape.Opacity = 0;
            }
        }
    }

    private void UpdateHoneycombTiles(double elapsedIntro, float hoverLerp, ParallaxTile? activeTile)
    {
        MosaicProjection.RotationY = _curNormX * 5.5;
        MosaicProjection.RotationX = -_curNormY * 4.0;

        double burstCenterX = _stageWidth * 0.5 - TileSize * 0.5;
        double burstCenterY = 122.0;

        foreach (var tile in _tiles)
        {
            var (baseParaX, baseParaY) = GetParallaxOffset(tile);
            float paraX = baseParaX;
            float paraY = baseParaY + _scrollParallaxY * (0.28f - tile.ParallaxFactor * 0.14f);

            float introX = 0f;
            float introY = 0f;
            float introScale = 1f;
            double introOpacity = 1.0;

            if (_introPlaying)
            {
                if (_introIsQuickSettle)
                {
                    double t = EaseOutCubic(Math.Clamp((elapsedIntro - tile.IntroDelaySec * 0.35) / 0.42, 0.0, 1.0));
                    introY = (float)((1.0 - t) * 16.0);
                    introScale = (float)(0.92 + 0.08 * t);
                    introOpacity = t;
                }
                else
                {
                    double rawT = Math.Clamp((elapsedIntro - tile.IntroDelaySec) / 0.72, 0.0, 1.0);
                    double posT = EaseOutBack(rawT, overshoot: 1.08);
                    double opT = EaseOutCubic(Math.Clamp(rawT * 2.2, 0.0, 1.0));
                    introX = (float)((burstCenterX - tile.HomeX) * (1.0 - posT));
                    introY = (float)((burstCenterY - tile.HomeY) * (1.0 - posT));
                    introScale = (float)(0.22 + 0.78 * posT);
                    introOpacity = opT;
                }
            }

            bool isFocused = activeTile == tile;
            float targetHoverScale = 1f;
            float targetLift = 0f;
            float targetPushX = 0f;
            float targetPushY = 0f;
            double hoverOpacity = tile.BaseOpacity;

            if (isFocused)
            {
                targetHoverScale = 1.24f;
                targetLift = -4f;
                hoverOpacity = 1.0;
            }
            else if (_pointerInside)
            {
                double cx = tile.HomeX + TileSize * 0.5 + paraX;
                double cy = tile.HomeY + TileSize * 0.5 + paraY;
                double dx = cx - _pointerStageX;
                double dy = cy - _pointerStageY;
                double dist = double.Hypot(dx, dy);
                if (dist > 1.0 && dist < 145.0)
                {
                    float falloff = (float)(1.0 - dist / 145.0);
                    falloff *= falloff;
                    targetHoverScale = 1f + 0.07f * falloff;
                    targetPushX = (float)(dx / dist) * 5.0f * falloff;
                    targetPushY = (float)(dy / dist) * 5.0f * falloff;
                    hoverOpacity = Math.Min(1.0, tile.BaseOpacity + 0.30 * falloff);
                }
            }

            tile.CurrentHoverScale += (targetHoverScale - tile.CurrentHoverScale) * hoverLerp;
            tile.CurrentHoverLift += (targetLift - tile.CurrentHoverLift) * hoverLerp;
            tile.CurrentPushX += (targetPushX - tile.CurrentPushX) * hoverLerp;
            tile.CurrentPushY += (targetPushY - tile.CurrentPushY) * hoverLerp;

            float finalScale = introScale * tile.BaseScale * tile.CurrentHoverScale;
            tile.Control.Scale = new Vector3(finalScale, finalScale, 1f);
            tile.Control.Translation = new Vector3(
                paraX + introX + tile.CurrentPushX,
                paraY + introY + tile.CurrentHoverLift + tile.CurrentPushY,
                0f);
            tile.Control.Opacity = hoverOpacity * introOpacity;
            Canvas.SetZIndex(tile.Control, isFocused ? 120 : tile.BaseZIndex);
        }
    }

    private void UpdateHeroCenterLogo(double elapsedIntro)
    {
        float heroParaX = _curNormX * 8f;
        float heroParaY = _curNormY * 5f + _scrollParallaxY * 0.12f;

        if (_introPlaying && !_introIsQuickSettle)
        {
            double rawBadge = Math.Clamp((elapsedIntro - 0.38) / 0.68, 0.0, 1.0);
            double badgeEase = EaseOutCubic(rawBadge);
            double badgeOp = EaseOutCubic(Math.Clamp((elapsedIntro - 0.34) / 0.25, 0.0, 1.0));
            HeroBadge.Opacity = badgeOp;
            float s = (float)(1.85 - 0.85 * badgeEase);
            HeroBadge.Scale = new Vector3(s, s, 1f);
            HeroBadge.Translation = new Vector3(heroParaX, heroParaY + (float)((1.0 - badgeEase) * -28.0), 0f);

            double ringRaw = (elapsedIntro - 0.56) / 0.72;
            if (ringRaw > 0 && ringRaw < 1)
            {
                double rEase = EaseOutCubic(ringRaw);
                float rScale = (float)(0.60 + 1.30 * rEase);
                HeroHaloRing.Scale = new Vector3(rScale, rScale, 1f);
                HeroHaloRing.Translation = new Vector3(heroParaX, heroParaY, 0f);
                HeroHaloRing.Opacity = Math.Sin(ringRaw * Math.PI) * 0.65;
            }
            else
            {
                HeroHaloRing.Opacity = 0;
            }

            double copyT = EaseOutCubic(Math.Clamp((elapsedIntro - 0.70) / 0.48, 0.0, 1.0));
            WelcomeCopyPanel.Opacity = copyT;
            WelcomeCopyPanel.Translation = new Vector3(0f, (float)((1.0 - copyT) * 14.0), 0f);
        }
        else
        {
            HeroBadge.Opacity = 1.0;
            HeroBadge.Scale = Vector3.One;
            HeroBadge.Translation = new Vector3(heroParaX, heroParaY, 0f);
            HeroHaloRing.Opacity = 0;
            WelcomeCopyPanel.Opacity = 1.0;
            WelcomeCopyPanel.Translation = Vector3.Zero;
        }
    }

    private (double TargetOpacity, double GoalX, double GoalY) UpdateFloatingTooltip(ParallaxTile? activeTile, float hoverLerp)
    {
        double targetTipOp = activeTile is not null ? 1.0 : 0.0;
        double goalTipX = _tooltipX;
        double goalTipY = _tooltipY;
        if (activeTile is not null)
        {
            FloatingTileTooltipText.Text = activeTile.Tool.DisplayName;
            double tipHalfW = Math.Max(42.0, FloatingTileTooltip.ActualWidth * 0.5);
            var (paraX, paraY) = GetParallaxOffset(activeTile);
            double tileCenterX = activeTile.HomeX + TileSize * 0.5 + paraX;
            goalTipX = Math.Clamp(tileCenterX - tipHalfW, 8.0, Math.Max(8.0, _stageWidth - tipHalfW * 2 - 8.0));

            double tileTopY = activeTile.HomeY + paraY;
            bool placeBelow = tileTopY < 40.0;
            goalTipY = placeBelow ? tileTopY + TileSize + 12.0 : tileTopY - 38.0;

            if (_tooltipOpacity < 0.05)
            {
                _tooltipX = goalTipX;
                _tooltipY = goalTipY + (placeBelow ? -4.0 : 4.0);
            }
            else
            {
                _tooltipX += (goalTipX - _tooltipX) * hoverLerp;
                _tooltipY += (goalTipY - _tooltipY) * hoverLerp;
            }
        }

        _tooltipOpacity += (targetTipOp - _tooltipOpacity) * hoverLerp;
        FloatingTileTooltip.Opacity = _tooltipOpacity;
        Canvas.SetLeft(FloatingTileTooltip, _tooltipX);
        Canvas.SetTop(FloatingTileTooltip, _tooltipY);
        return (targetTipOp, goalTipX, goalTipY);
    }

    private void TryDetachSettledRenderLoop(ParallaxTile? activeTile, double targetTipOp, double goalTipX, double goalTipY)
    {
        if (_introPlaying || _pointerInside
            || MathF.Abs(_curNormX) >= 0.001f
            || MathF.Abs(_curNormY) >= 0.001f
            || Math.Abs(_tooltipOpacity - targetTipOp) >= 0.005
            || (activeTile is not null && (Math.Abs(_tooltipX - goalTipX) >= 0.25 || Math.Abs(_tooltipY - goalTipY) >= 0.25)))
        {
            return;
        }

        foreach (var tile in _tiles)
        {
            float expectedScale = activeTile == tile ? 1.24f : 1f;
            float expectedLift = activeTile == tile ? -4f : 0f;
            if (MathF.Abs(tile.CurrentHoverScale - expectedScale) >= 0.001f
                || MathF.Abs(tile.CurrentHoverLift - expectedLift) >= 0.05f
                || MathF.Abs(tile.CurrentPushX) >= 0.05f
                || MathF.Abs(tile.CurrentPushY) >= 0.05f)
            {
                return;
            }
        }

        _curNormX = 0f;
        _curNormY = 0f;
        _tooltipOpacity = targetTipOp;
        FloatingTileTooltip.Opacity = targetTipOp;
        DetachRenderLoop();
    }

    private void PositionFloatingTooltipImmediate(ParallaxTile tile)
    {
        FloatingTileTooltipText.Text = tile.Tool.DisplayName;
        double tipHalfW = Math.Max(42.0, FloatingTileTooltip.ActualWidth * 0.5);
        double tileCenterX = tile.HomeX + TileSize * 0.5;
        _tooltipX = Math.Clamp(tileCenterX - tipHalfW, 8.0, Math.Max(8.0, _stageWidth - tipHalfW * 2 - 8.0));
        bool placeBelow = tile.HomeY < 40.0;
        _tooltipY = placeBelow ? tile.HomeY + TileSize + 12.0 : tile.HomeY - 38.0;
        _tooltipOpacity = 1.0;
        FloatingTileTooltip.Opacity = 1.0;
        Canvas.SetLeft(FloatingTileTooltip, _tooltipX);
        Canvas.SetTop(FloatingTileTooltip, _tooltipY);
    }

    private void WelcomeRootGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_uiSettings.AnimationsEnabled) return;
        var pt = e.GetCurrentPoint(MosaicCanvas).Position;
        _pointerInside = true;
        _pointerStageX = pt.X;
        _pointerStageY = pt.Y;
        _targetNormX = (float)Math.Clamp((pt.X / Math.Max(1.0, _stageWidth)) * 2.0 - 1.0, -1.0, 1.0);
        _targetNormY = (float)Math.Clamp((pt.Y / StageHeight) * 2.0 - 1.0, -1.0, 1.0);
        AttachRenderLoop();
    }

    private void WelcomeRootGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerInside = false;
        _hoveredTile = null;
        if (_uiSettings.AnimationsEnabled)
        {
            AttachRenderLoop();
        }
    }

    private void GettingStartedView_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        _scrollParallaxY = (float)(-GettingStartedView.VerticalOffset * 0.35);
        if (_uiSettings.AnimationsEnabled)
        {
            AttachRenderLoop();
        }
    }

    private void HeroBadge_Click(object sender, RoutedEventArgs e)
    {
        ReplayFullWarpIntro();
    }

    private static double EaseOutCubic(double t)
    {
        double u = 1.0 - t;
        return 1.0 - u * u * u;
    }

    private static double EaseOutBack(double t, double overshoot = 1.2)
    {
        double c1 = overshoot;
        double c3 = c1 + 1.0;
        double u = t - 1.0;
        return 1.0 + c3 * u * u * u + c1 * u * u;
    }

    private void SelectToolInSidebar(ToolInfo tool)
    {
        for (int i = 0; i < TourListView.Items.Count; i++)
        {
            if (TourListView.Items[i] is ListViewItem lvi &&
                lvi.Tag is ToolInfo t &&
                string.Equals(t.Id, tool.Id, StringComparison.OrdinalIgnoreCase))
            {
                TourListView.SelectedIndex = i;
                TourListView.ScrollIntoView(lvi);
                return;
            }
        }
    }

    private void TourListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GettingStartedView is null || ToolShowcaseView is null) return;
        if (TourListView.SelectedItem is not ListViewItem item) return;

        if (item.Tag is ToolInfo tool)
        {
            _selectedTool = tool;
            ShowToolSlide(tool);
        }
        else
        {
            _selectedTool = null;
            GettingStartedView.Visibility = Visibility.Visible;
            ToolShowcaseView.Visibility = Visibility.Collapsed;
            if (_uiSettings.AnimationsEnabled && _tiles.Count > 0)
            {
                StartIntroAnimation(fullWarp: false, quickSettle: true);
                AttachRenderLoop();
            }
        }
    }

    private void ShowToolSlide(ToolInfo tool)
    {
        GettingStartedView.Visibility = Visibility.Collapsed;
        ToolShowcaseView.Visibility = Visibility.Visible;
        _hoveredTile = null;
        _focusedTile = null;
        DetachRenderLoop();

        var catMeta = CategoryMeta.For(tool.Category);

        if (tool.HasCustomIcon && !string.IsNullOrEmpty(tool.IconPath))
        {
            ShowcaseIcon.Source = new BitmapImage(new Uri(tool.IconPath));
            ShowcaseIcon.Visibility = Visibility.Visible;
            ShowcaseCliBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            ShowcaseIcon.Visibility = Visibility.Collapsed;
            ShowcaseCliBadge.Background = tool.CliIconTileBrush;
            ShowcaseFallbackGlyph.Glyph = tool.FallbackGlyph;
            ShowcaseCliBadge.Visibility = Visibility.Visible;
        }

        bool useWt = App.Settings.Current.PreferWindowsTerminal && App.Discovery.InstallInfo.WindowsTerminalAvailable;
        ShowcaseMetaText.Text = $"{catMeta.DisplayName}  •  {(tool.IsGui ? "GUI" : "CLI")}  •  {tool.FileSizeText}";
        ShowcaseTitle.Text = tool.DisplayName;
        ShowcaseDescription.Text = tool.LongDescription;
        ShowcaseHowToUse.Text = tool.HowToUse;
        ShowcaseCommandKeycap.Text = tool.DefaultCommandExample;
        ShowcaseLaunchText.Text = tool.IsGui
            ? $"Launch {tool.DisplayName}"
            : (useWt ? "Run in Windows Terminal" : "Run in Command Prompt");
        AutomationProperties.SetName(ShowcaseLaunchButton, ShowcaseLaunchText.Text);

        CompositionHelper.PlayEntranceAnimation(ShowcaseHeroCard, delayMs: 0, offsetY: 14f);
    }

    private void BrowseAllTools_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("all");

    private async void OpenSysinternalsDocs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenSysinternalsDocsAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("WelcomeTourPage.OpenSysinternalsDocs_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open Sysinternals documentation.", InfoBarSeverity.Warning);
        }
    }

    private async void ShowcaseLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTool is null) return;
        try
        {
            var res = await App.Launcher.LaunchToolAsync(_selectedTool);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("WelcomeTourPage.ShowcaseLaunch_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility.", InfoBarSeverity.Warning);
        }
    }

    private async void ShowcaseLaunchAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTool is null) return;
        try
        {
            var res = await App.Launcher.LaunchToolAsync(_selectedTool, forceElevated: true);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("WelcomeTourPage.ShowcaseLaunchAdmin_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility as Administrator.", InfoBarSeverity.Warning);
        }
    }

    private void ShowcaseOpenDetail_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTool is not null) App.MainWindowInstance?.NavigateToTool(_selectedTool);
    }

    private async void ShowcaseLearnMore_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedTool is null) return;
        try
        {
            var res = await App.Launcher.OpenToolDocsAsync(_selectedTool.Id);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("WelcomeTourPage.ShowcaseLearnMore_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open tool documentation.", InfoBarSeverity.Warning);
        }
    }
}
