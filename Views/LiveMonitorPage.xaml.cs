using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls.Tabular;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Services;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace SysinternalsHub.Views;

public sealed partial class LiveMonitorPage : Page
{
    private const int TopMemorySlotCount = 5;

    private static readonly Color DarkDefaultInkColor = Color.FromArgb(255, 243, 244, 246);
    private static readonly Color LightDefaultInkColor = Color.FromArgb(255, 24, 24, 27);
    private static readonly Color PureWhiteColor = Color.FromArgb(255, 255, 255, 255);
    private static readonly Color PureBlackColor = Color.FromArgb(255, 0, 0, 0);

    private sealed class TopMemoryBarSlot
    {
        public required Grid RowRoot { get; init; }
        public required TextBlock NameText { get; init; }
        public required Border TrackBorder { get; init; }
        public required Border BarFill { get; init; }
        public required TextBlock ValueText { get; init; }
        public required ToolTip RowToolTip { get; init; }
    }

    private readonly TopMemoryBarSlot[] _topMemorySlots = new TopMemoryBarSlot[TopMemorySlotCount];
    private readonly ToolTip _liveStatsToolTip = new();

    private LiveProcessRow? _selectedProcess;
    private LiveConnectionRow? _selectedConnection;
    private bool _tableSourcesBound;
    private bool _attached;
    private bool _isActive;
    private bool _isLoaded;
    private bool _syncingControls;
    private bool _scratchpadInitialized;
    private bool _inkEventsHooked;
    private bool _scratchpadRestored;
    private bool _inkSaving;
    private bool _inkSavePending;
    private double _lastRootWidth;
    private double _lastRootHeight;
    private double _lastTopBarsWidth = -1;
    private string _lastLiveStatsSummary = string.Empty;
    private string _lastCpuMemReadout = string.Empty;
    private string _lastTopMemoryFingerprint = string.Empty;
    private ElementTheme _lastAppliedTheme = ElementTheme.Default;

    public LiveMonitorPage()
    {
        InitializeComponent();
        InitializeTopMemoryBarSlots();
        ToolTipService.SetToolTip(LiveStatsSummary, _liveStatsToolTip);

        Loaded += LiveMonitorPage_Loaded;
        Unloaded += LiveMonitorPage_Unloaded;
        ActualThemeChanged += (_, _) => OnThemeChanged();
    }

    private void InitializeTopMemoryBarSlots()
    {
        for (int i = 0; i < TopMemorySlotCount; i++)
        {
            var rowGrid = new Grid
            {
                ColumnSpacing = 6,
                Visibility = Visibility.Collapsed
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });

            var nameText = new TextBlock
            {
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameText, 0);

            var barFill = new Border
            {
                Height = 16,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 4
            };

            var track = new Border
            {
                Height = 16,
                CornerRadius = new CornerRadius(4),
                Child = barFill
            };
            Grid.SetColumn(track, 1);

            var valueText = new TextBlock
            {
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(valueText, 2);

            rowGrid.Children.Add(nameText);
            rowGrid.Children.Add(track);
            rowGrid.Children.Add(valueText);

            var tip = new ToolTip();
            ToolTipService.SetToolTip(rowGrid, tip);

            TopMemoryBarsPanel.Children.Add(rowGrid);
            _topMemorySlots[i] = new TopMemoryBarSlot
            {
                RowRoot = rowGrid,
                NameText = nameText,
                TrackBorder = track,
                BarFill = barFill,
                ValueText = valueText,
                RowToolTip = tip
            };
        }
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;

        ApplyChartColorsForTheme();
        AttachToStore();
        SyncTableControlsFromStore();
        SyncPauseButtonUi();
        SyncSectionUi(App.MonitorStore.ActiveSection);
        ProcessInspector.HandleHostNavigatedTo();
        RenderFromStore();

        if (App.MonitorStore.ActiveSection == MonitorSection.Scratchpad)
        {
            _ = EnsureScratchpadInitializedAsync();
        }
    }

    private async void LiveMonitorPage_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _isLoaded = true;
            if (!_isActive) return;

            ApplyChartColorsForTheme();
            AttachToStore();
            SyncPauseButtonUi();
            SyncSectionUi(App.MonitorStore.ActiveSection);
            UpdateProcessesInspectorLayout();
            RenderFromStore();

            if (App.MonitorStore.ActiveSection == MonitorSection.Scratchpad)
            {
                await EnsureScratchpadInitializedAsync();
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.LiveMonitorPage_Loaded", ex);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;

        if (_scratchpadInitialized)
        {
            _ = PersistScratchpadInkAsync();
        }

        CloseInspectorDrawer(notifyService: true);
        DetachStore();
    }

    private void LiveMonitorPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _isActive = false;

        if (_scratchpadInitialized)
        {
            _ = PersistScratchpadInkAsync();
        }

        CloseInspectorDrawer(notifyService: true);
        DetachStore();
    }

    private void AttachToStore()
    {
        if (!_isActive) return;

        var store = App.MonitorStore;
        store.EnsureTableSourcesInitialized();

        // Bind TableViews ONCE on the cached page instance so repeat visits allocate zero native rows/handles
        if (!_tableSourcesBound)
        {
            _tableSourcesBound = true;
            ProcessesTableView.ItemsSource = store.ProcessTableSource;
            ConnectionsTableView.ItemsSource = store.ConnectionsTableSource;
        }

        store.TelemetryUpdated -= Store_TelemetryUpdated;
        store.TelemetryUpdated += Store_TelemetryUpdated;
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;

        if (!_attached)
        {
            _attached = true;
            store.Attach();
        }
    }

    private void DetachStore()
    {
        App.MonitorStore.TelemetryUpdated -= Store_TelemetryUpdated;
        App.Discovery.Changed -= Discovery_Changed;
        if (_attached)
        {
            _attached = false;
            App.MonitorStore.Detach();
        }
    }

    private async Task EnsureScratchpadInitializedAsync()
    {
        if (!_isActive) return;

        try
        {
            if (!_scratchpadInitialized)
            {
                // Materialize deferred x:Load="False" ScratchpadHostGrid ONLY on first Scratchpad visit
                FindName(nameof(ScratchpadHostGrid));
                if (ScratchpadInkCanvas is null || ScratchpadInkToolbar is null) return;

                ScratchpadInkToolbar.TargetInkCanvas = ScratchpadInkCanvas;

                var presenter = ScratchpadInkCanvas.InkPresenter;
                presenter.InputDeviceTypes =
                    Windows.UI.Core.CoreInputDeviceTypes.Mouse |
                    Windows.UI.Core.CoreInputDeviceTypes.Pen |
                    Windows.UI.Core.CoreInputDeviceTypes.Touch;

                if (!_inkEventsHooked)
                {
                    _inkEventsHooked = true;
                    presenter.StrokesCollected += InkPresenter_StrokesCollected;
                    presenter.StrokesErased += InkPresenter_StrokesErased;
                }

                _scratchpadInitialized = true;
                _scratchpadRestored = false;
                _lastAppliedTheme = ActualTheme;
                SyncInkPenColorForTheme(recolorExistingStrokes: false);
                await RestoreScratchpadInkAsync();
                if (!_isActive) return;
            }
            else if (_lastAppliedTheme != ActualTheme)
            {
                SyncInkPenColorForTheme(recolorExistingStrokes: true);
                _lastAppliedTheme = ActualTheme;
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.EnsureScratchpadInitializedAsync", ex);
        }
    }

    private void InkPresenter_StrokesCollected(InkPresenter sender, InkStrokesCollectedEventArgs args)
        => _ = PersistScratchpadInkAsync();

    private void InkPresenter_StrokesErased(InkPresenter sender, InkStrokesErasedEventArgs args)
        => _ = PersistScratchpadInkAsync();

    private void PageRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _lastRootWidth = e.NewSize.Width;
        _lastRootHeight = e.NewSize.Height;
        UpdateProcessesInspectorLayout();

        bool narrow = e.NewSize.Width < 860;
        Grid.SetColumnSpan(HeaderTitlePanel, narrow ? 2 : 1);
        Grid.SetRow(HeaderControlsWrap, narrow ? 1 : 0);
        Grid.SetColumn(HeaderControlsWrap, narrow ? 0 : 1);
        Grid.SetColumnSpan(HeaderControlsWrap, narrow ? 2 : 1);
        HeaderControlsWrap.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private void TelemetryPlotCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        LayoutTelemetryGridLines(e.NewSize.Width, e.NewSize.Height);
        RenderTelemetryChart(App.MonitorStore);
    }

    private void TopMemoryBarsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - _lastTopBarsWidth) > 0.5)
        {
            _lastTopBarsWidth = e.NewSize.Width;
            _lastTopMemoryFingerprint = string.Empty;
            RenderTopMemoryBars(App.MonitorStore);
        }
    }

    private void UpdateProcessesInspectorLayout()
    {
        bool inspectorOpen = ProcessInspector.Visibility == Visibility.Visible;
        bool sideDrawer = _lastRootWidth <= 0 || _lastRootWidth >= 1000;

        if (!inspectorOpen)
        {
            InspectorDrawerColumn.Width = new GridLength(0);
            InspectorBottomRow.Height = new GridLength(0);
            InspectorBottomRow.MinHeight = 0;
            ProcessesHostGrid.ColumnSpacing = 0;
            ProcessesHostGrid.RowSpacing = 0;
        }
        else if (sideDrawer)
        {
            Grid.SetRow(ProcessInspector, 0);
            Grid.SetColumn(ProcessInspector, 1);
            InspectorDrawerColumn.Width = new GridLength(420);
            InspectorBottomRow.Height = new GridLength(0);
            InspectorBottomRow.MinHeight = 0;
            ProcessesHostGrid.ColumnSpacing = 14;
            ProcessesHostGrid.RowSpacing = 0;
        }
        else
        {
            Grid.SetRow(ProcessInspector, 1);
            Grid.SetColumn(ProcessInspector, 0);
            InspectorDrawerColumn.Width = new GridLength(0);
            InspectorBottomRow.MinHeight = 260;
            InspectorBottomRow.Height = new GridLength(1, GridUnitType.Star);
            ProcessesHostGrid.ColumnSpacing = 0;
            ProcessesHostGrid.RowSpacing = 12;
        }

        UpdateChartsRowHeight(stackedInspectorOpen: inspectorOpen && !sideDrawer);
    }

    private void UpdateChartsRowHeight(bool stackedInspectorOpen)
    {
        bool collapseForBanner = MissingToolBanner.IsOpen && _lastRootHeight > 0 && _lastRootHeight < 640;
        bool collapseForStackedInspector = stackedInspectorOpen && _lastRootHeight > 0 && _lastRootHeight < 760;

        if (collapseForBanner || collapseForStackedInspector)
        {
            ChartsGrid.Visibility = Visibility.Collapsed;
            if (ChartsRowDefinition.Height.Value > 0.5)
            {
                ChartsRowDefinition.Height = new GridLength(0);
            }
            return;
        }

        ChartsGrid.Visibility = Visibility.Visible;
        double chartHeight = _lastRootHeight switch
        {
            > 0 and < 640 => 184,
            > 0 and < 740 => 206,
            _ => 232
        };
        if (Math.Abs(ChartsRowDefinition.Height.Value - chartHeight) > 0.5)
        {
            ChartsRowDefinition.Height = new GridLength(chartHeight);
        }
    }

    private void OnThemeChanged()
    {
        ApplyChartColorsForTheme();
        if (_scratchpadInitialized)
        {
            SyncInkPenColorForTheme(recolorExistingStrokes: true);
            _lastAppliedTheme = ActualTheme;
        }
    }

    private ElementTheme ResolveEffectiveTheme()
    {
        if (IsLoaded) return ActualTheme;
        if (App.MainWindowInstance?.Content is FrameworkElement root) return root.ActualTheme;
        return ActualTheme;
    }

    private void ApplyChartColorsForTheme()
    {
        bool isLight = ResolveEffectiveTheme() == ElementTheme.Light;

        var cpuStroke = new SolidColorBrush(isLight
            ? Color.FromArgb(255, 2, 132, 199)
            : Color.FromArgb(255, 56, 189, 248));

        var cpuAreaFill = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops =
            {
                new GradientStop
                {
                    Color = isLight ? Color.FromArgb(68, 2, 132, 199) : Color.FromArgb(74, 56, 189, 248),
                    Offset = 0.0
                },
                new GradientStop
                {
                    Color = isLight ? Color.FromArgb(10, 2, 132, 199) : Color.FromArgb(10, 56, 189, 248),
                    Offset = 1.0
                }
            }
        };

        var privStroke = new SolidColorBrush(isLight
            ? Color.FromArgb(255, 13, 148, 136)
            : Color.FromArgb(255, 45, 212, 191));

        var gridStroke = new SolidColorBrush(isLight
            ? Color.FromArgb(26, 0, 0, 0)
            : Color.FromArgb(26, 255, 255, 255));

        var barFill = new SolidColorBrush(isLight
            ? Color.FromArgb(255, 37, 99, 235)
            : Color.FromArgb(255, 96, 165, 250));
        var barBorder = new SolidColorBrush(isLight
            ? Color.FromArgb(255, 29, 78, 216)
            : Color.FromArgb(255, 59, 130, 246));
        var trackBg = new SolidColorBrush(isLight
            ? Color.FromArgb(14, 0, 0, 0)
            : Color.FromArgb(18, 255, 255, 255));
        var valueFg = new SolidColorBrush(isLight
            ? Color.FromArgb(166, 0, 0, 0)
            : Color.FromArgb(200, 255, 255, 255));

        CpuLinePolyline.Stroke = cpuStroke;
        CpuAreaPolygon.Fill = cpuAreaFill;
        CpuEndDot.Fill = cpuStroke;
        CpuLegendDot.Fill = cpuStroke;

        PrivateMemPolyline.Stroke = privStroke;
        PrivateMemEndDot.Fill = privStroke;
        PrivateMemLegendDot.Fill = privStroke;

        GridLine100.Stroke = gridStroke;
        GridLine75.Stroke = gridStroke;
        GridLine50.Stroke = gridStroke;
        GridLine25.Stroke = gridStroke;
        GridLine0.Stroke = gridStroke;

        foreach (var slot in _topMemorySlots)
        {
            slot.TrackBorder.Background = trackBg;
            slot.BarFill.Background = barFill;
            slot.BarFill.BorderBrush = barBorder;
            slot.ValueText.Foreground = valueFg;
        }
    }

    private void LayoutTelemetryGridLines(double width, double height)
    {
        if (width <= 2 || height <= 2) return;
        const double padTop = 4;
        const double padBottom = 4;
        double innerH = Math.Max(1, height - padTop - padBottom);

        PositionGridLine(GridLine100, width, padTop);
        PositionGridLine(GridLine75, width, padTop + innerH * 0.25);
        PositionGridLine(GridLine50, width, padTop + innerH * 0.50);
        PositionGridLine(GridLine25, width, padTop + innerH * 0.75);
        PositionGridLine(GridLine0, width, padTop + innerH);
    }

    private static void PositionGridLine(Microsoft.UI.Xaml.Shapes.Line line, double width, double y)
    {
        line.X1 = 0;
        line.X2 = width;
        line.Y1 = y;
        line.Y2 = y;
    }

    private void RenderTelemetryChart(SysinternalsMonitorStore store)
    {
        var labels = store.TimeLabels;
        var cpu = store.CpuHistory;
        int count = Math.Min(labels.Count, cpu.Count);

        double w = TelemetryPlotCanvas.ActualWidth;
        double h = TelemetryPlotCanvas.ActualHeight;

        if (count == 0)
        {
            TelemetryChartEmptyText.Visibility = Visibility.Visible;
            CpuAreaPolygon.Points.Clear();
            CpuLinePolyline.Points.Clear();
            PrivateMemPolyline.Points.Clear();
            CpuEndDot.Visibility = Visibility.Collapsed;
            PrivateMemEndDot.Visibility = Visibility.Collapsed;
            PrivateMemPolyline.Visibility = Visibility.Collapsed;
            PrivateMemLegendItem.Visibility = Visibility.Collapsed;
            TimeAxisStartText.Text = string.Empty;
            TimeAxisMidText.Text = string.Empty;
            TimeAxisEndText.Text = string.Empty;
            return;
        }

        TelemetryChartEmptyText.Visibility = Visibility.Collapsed;
        if (w <= 8 || h <= 8) return;

        LayoutTelemetryGridLines(w, h);

        const double padTop = 4;
        const double padBottom = 4;
        double innerH = Math.Max(1, h - padTop - padBottom);
        double baselineY = padTop + innerH;

        RenderCpuSeries(cpu, count, w, h, padTop, innerH, baselineY);
        RenderPrivateMemorySeries(store, count, w, h, padTop, innerH);
        RenderTimeAxis(labels, count);
    }

    private static double MapPercentToY(double pct, double padTop, double innerH)
        => padTop + (1.0 - Math.Clamp(pct, 0.0, 100.0) / 100.0) * innerH;

    private void RenderCpuSeries(
        System.Collections.Generic.IReadOnlyList<double> cpu,
        int count,
        double width,
        double height,
        double padTop,
        double innerH,
        double baselineY)
    {
        var cpuLinePts = CpuLinePolyline.Points;
        var cpuAreaPts = CpuAreaPolygon.Points;
        cpuLinePts.Clear();
        cpuAreaPts.Clear();

        if (count == 1)
        {
            double y = MapPercentToY(cpu[0], padTop, innerH);
            double xRight = Math.Max(8, width - 4);
            double xLeft = Math.Max(0, xRight - 16);

            cpuLinePts.Add(new Point(xLeft, y));
            cpuLinePts.Add(new Point(xRight, y));

            cpuAreaPts.Add(new Point(xLeft, baselineY));
            cpuAreaPts.Add(new Point(xLeft, y));
            cpuAreaPts.Add(new Point(xRight, y));
            cpuAreaPts.Add(new Point(xRight, baselineY));

            Canvas.SetLeft(CpuEndDot, xRight - 3.5);
            Canvas.SetTop(CpuEndDot, y - 3.5);
            CpuEndDot.Visibility = Visibility.Visible;
            return;
        }

        cpuAreaPts.Add(new Point(0, baselineY));
        double lastX = 0;
        double lastY = baselineY;
        for (int i = 0; i < count; i++)
        {
            double x = (i / (double)(count - 1)) * width;
            double y = MapPercentToY(cpu[i], padTop, innerH);
            var pt = new Point(x, y);
            cpuLinePts.Add(pt);
            cpuAreaPts.Add(pt);
            lastX = x;
            lastY = y;
        }
        cpuAreaPts.Add(new Point(lastX, baselineY));

        Canvas.SetLeft(CpuEndDot, Math.Clamp(lastX - 3.5, 0, Math.Max(0, width - 7)));
        Canvas.SetTop(CpuEndDot, Math.Clamp(lastY - 3.5, 0, Math.Max(0, height - 7)));
        CpuEndDot.Visibility = Visibility.Visible;
    }

    private void RenderPrivateMemorySeries(
        SysinternalsMonitorStore store,
        int count,
        double width,
        double height,
        double padTop,
        double innerH)
    {
        var priv = store.PrivateMemoryHistory;
        var privPts = PrivateMemPolyline.Points;
        privPts.Clear();

        if (!store.HasPrivateMemoryPercentHistory || priv.Count < count)
        {
            PrivateMemPolyline.Visibility = Visibility.Collapsed;
            PrivateMemEndDot.Visibility = Visibility.Collapsed;
            PrivateMemLegendItem.Visibility = Visibility.Collapsed;
            return;
        }

        PrivateMemLegendItem.Visibility = Visibility.Visible;
        PrivateMemPolyline.Visibility = Visibility.Visible;

        double lastPrivX = -1;
        double lastPrivY = -1;

        if (count == 1)
        {
            if (!double.IsNaN(priv[0]))
            {
                double y = MapPercentToY(priv[0], padTop, innerH);
                double xRight = Math.Max(8, width - 4);
                double xLeft = Math.Max(0, xRight - 16);
                privPts.Add(new Point(xLeft, y));
                privPts.Add(new Point(xRight, y));
                lastPrivX = xRight;
                lastPrivY = y;
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                if (double.IsNaN(priv[i])) continue;
                double x = (i / (double)(count - 1)) * width;
                double y = MapPercentToY(priv[i], padTop, innerH);
                privPts.Add(new Point(x, y));
                lastPrivX = x;
                lastPrivY = y;
            }
        }

        if (lastPrivX >= 0)
        {
            Canvas.SetLeft(PrivateMemEndDot, Math.Clamp(lastPrivX - 3.5, 0, Math.Max(0, width - 7)));
            Canvas.SetTop(PrivateMemEndDot, Math.Clamp(lastPrivY - 3.5, 0, Math.Max(0, height - 7)));
            PrivateMemEndDot.Visibility = Visibility.Visible;
        }
        else
        {
            PrivateMemEndDot.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderTimeAxis(System.Collections.Generic.IReadOnlyList<string> labels, int count)
    {
        string endLbl = labels[count - 1];
        string startLbl = count >= 2 ? labels[0] : string.Empty;
        string midLbl = count >= 4 ? labels[count / 2] : string.Empty;
        if (!string.Equals(TimeAxisStartText.Text, startLbl, StringComparison.Ordinal)) TimeAxisStartText.Text = startLbl;
        if (!string.Equals(TimeAxisMidText.Text, midLbl, StringComparison.Ordinal)) TimeAxisMidText.Text = midLbl;
        if (!string.Equals(TimeAxisEndText.Text, endLbl, StringComparison.Ordinal)) TimeAxisEndText.Text = endLbl;
    }

    private void RenderTopMemoryBars(SysinternalsMonitorStore store)
    {
        var top = store.TopPrivateConsumers;
        if (top.Count == 0)
        {
            if (_lastTopMemoryFingerprint.Length > 0 || TopMemoryEmptyText.Visibility != Visibility.Visible)
            {
                _lastTopMemoryFingerprint = string.Empty;
                TopMemoryEmptyText.Visibility = Visibility.Visible;
                TopMemoryScaleLabel.Text = string.Empty;
                TopMemoryMidAxisText.Text = string.Empty;
                TopMemoryMaxAxisText.Text = string.Empty;
                foreach (var slot in _topMemorySlots)
                {
                    slot.RowRoot.Visibility = Visibility.Collapsed;
                }
            }
            return;
        }

        TopMemoryEmptyText.Visibility = Visibility.Collapsed;

        double panelW = TopMemoryBarsPanel.ActualWidth;
        double trackWidth = Math.Max(24.0, panelW - 108.0 - 68.0 - 12.0);

        var fp = new StringBuilder(128);
        fp.Append((int)Math.Round(trackWidth)).Append('|');
        int visibleCount = Math.Min(TopMemorySlotCount, top.Count);
        for (int i = 0; i < visibleCount; i++)
        {
            fp.Append(top[i].Label).Append(':').Append(Math.Round(top[i].ValueMb, 1)).Append(';');
        }
        string fingerprint = fp.ToString();
        if (string.Equals(_lastTopMemoryFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _lastTopMemoryFingerprint = fingerprint;

        double maxMb = top[0].ValueMb;
        double step = NiceAxisStep(maxMb, 4);
        double axisMax = Math.Max(1.0, Math.Ceiling(maxMb / step) * step);

        for (int i = 0; i < TopMemorySlotCount; i++)
        {
            var slot = _topMemorySlots[i];
            if (i < visibleCount)
            {
                var item = top[i];
                slot.RowRoot.Visibility = Visibility.Visible;
                slot.NameText.Text = item.Label;
                slot.ValueText.Text = FormatMemoryMb(item.ValueMb);
                slot.BarFill.Width = Math.Clamp((item.ValueMb / axisMax) * trackWidth, 4.0, trackWidth);
                slot.RowToolTip.Content = $"{item.Label} — {item.ValueMb:N1} MB private memory";
            }
            else
            {
                slot.RowRoot.Visibility = Visibility.Collapsed;
            }
        }

        TopMemoryMidAxisText.Text = FormatAxisMb(axisMax * 0.5);
        TopMemoryMaxAxisText.Text = FormatAxisMb(axisMax);
        TopMemoryScaleLabel.Text = $"Scale: {FormatAxisMb(axisMax)}";
    }

    private static string FormatMemoryMb(double mb)
    {
        if (mb >= 1024.0) return $"{mb / 1024.0:F2} GB";
        return $"{mb:F0} MB";
    }

    private static string FormatAxisMb(double mb)
    {
        if (mb >= 1024.0) return $"{mb / 1024.0:F1} GB";
        return $"{mb:F0} MB";
    }

    private void SyncTableControlsFromStore()
    {
        var store = App.MonitorStore;
        _syncingControls = true;
        try
        {
            ProcessFilterBox.Text = store.ProcessFilterText;
            ProcessTreeToggle.IsChecked = store.ProcessTreeEnabled;
            ConnectionFilterBox.Text = store.ConnectionFilterText;
            GroupStateToggle.IsChecked = store.ConnectionGroupByState;
        }
        finally
        {
            _syncingControls = false;
        }

        ApplyProcessFilter(store.ProcessFilterText);
        ApplyProcessTreeMode(store.ProcessTreeEnabled);
        ApplyConnectionFilter(store.ConnectionFilterText);
        ApplyConnectionGrouping(store.ConnectionGroupByState);
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() =>
        {
            if (_isActive) SyncGuiLaunchButtonUi();
        });

    private void Store_TelemetryUpdated(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            if (_isActive) RenderFromStore();
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isActive) RenderFromStore();
        });
    }

    private void RenderFromStore()
    {
        if (!_isActive) return;

        var store = App.MonitorStore;
        var status = store.GetSectionStatus(store.ActiveSection);

        bool bannerWasOpen = MissingToolBanner.IsOpen;
        MissingToolBanner.IsOpen = !status.HasToolsAvailable;
        MissingToolBanner.Title = status.State switch
        {
            "eula_required" => "Sysinternals EULA acceptance required",
            "error" => "Sysinternals sampling error",
            _ => "Sysinternals CLI required"
        };
        MissingToolBanner.Message = status.Message;
        if (bannerWasOpen != MissingToolBanner.IsOpen)
        {
            UpdateProcessesInspectorLayout();
        }

        if (store.ActiveSection == MonitorSection.Scratchpad)
        {
            SetLiveStatsSummary(string.Empty);
            return;
        }

        if (store.ActiveSection == MonitorSection.Connections)
        {
            if (store.Connections.Count > 0)
            {
                SetLiveStatsSummary(store.IsPaused
                    ? $"Paused  •  {store.TotalRawEndpoints} connections ({store.Connections.Count} unique, {store.Ipv6RawEndpoints} IPv6)"
                    : $"{store.TotalRawEndpoints} connections ({store.Connections.Count} unique, {store.Ipv6RawEndpoints} IPv6) via tcpvcon");
            }
            else if (store.IsPaused)
            {
                SetLiveStatsSummary("Paused");
            }
            else if (!status.HasToolsAvailable)
            {
                SetLiveStatsSummary(string.Empty);
            }
            else
            {
                SetLiveStatsSummary("Sampling tcpvcon...");
            }
            return;
        }

        if (store.Processes.Count > 0)
        {
            SetLiveStatsSummary(store.IsPaused
                ? $"Paused  •  {store.Processes.Count} processes"
                : $"{store.Processes.Count} processes via pslist");
        }
        else if (store.IsPaused)
        {
            SetLiveStatsSummary("Paused");
        }
        else if (!status.HasToolsAvailable)
        {
            SetLiveStatsSummary(string.Empty);
        }
        else
        {
            SetLiveStatsSummary("Sampling pslist...");
        }

        string cpuText = store.LatestCpuPercent is double cpuPct
            ? $"CPU {cpuPct:F0}%"
            : "CPU —";

        string privText;
        if (store.PhysicalMemoryGb is double physGb && physGb > 0 && store.LatestPrivateMemoryPercent is double privPct)
        {
            privText = $"Private memory {privPct:F0}% ({store.LatestPrivateMemoryGb:F1} / {physGb:F1} GB)";
        }
        else
        {
            privText = $"Private memory {store.LatestPrivateMemoryGb:F1} GB";
        }
        string readout = $"{cpuText}  •  {privText}";
        if (!string.Equals(_lastCpuMemReadout, readout, StringComparison.Ordinal))
        {
            _lastCpuMemReadout = readout;
            CpuMemReadout.Text = readout;
        }

        RenderTelemetryChart(store);
        RenderTopMemoryBars(store);
    }

    private void SetLiveStatsSummary(string text)
    {
        if (string.Equals(_lastLiveStatsSummary, text, StringComparison.Ordinal)) return;
        _lastLiveStatsSummary = text;
        LiveStatsSummary.Text = text;
        LiveStatsSummary.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        _liveStatsToolTip.Content = string.IsNullOrEmpty(text) ? null : text;
    }

    private void SyncSectionUi(MonitorSection section)
    {
        int idx = section switch
        {
            MonitorSection.Connections => 1,
            MonitorSection.Scratchpad => 2,
            _ => 0
        };
        if (ModeSegmented.SelectedIndex != idx)
        {
            _syncingControls = true;
            try
            {
                ModeSegmented.SelectedIndex = idx;
            }
            finally
            {
                _syncingControls = false;
            }
        }

        ProcessesView.Visibility = section == MonitorSection.Processes ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsView.Visibility = section == MonitorSection.Connections ? Visibility.Visible : Visibility.Collapsed;
        ScratchpadView.Visibility = section == MonitorSection.Scratchpad ? Visibility.Visible : Visibility.Collapsed;
        TelemetryHeaderActions.Visibility = section == MonitorSection.Scratchpad ? Visibility.Collapsed : Visibility.Visible;
        LaunchGuiToolLabel.Text = section == MonitorSection.Connections ? "TCPView" : "Process Explorer";
        SyncGuiLaunchButtonUi();
    }

    private void SyncGuiLaunchButtonUi()
    {
        bool isConnections = App.MonitorStore.ActiveSection == MonitorSection.Connections;
        string toolId = isConnections ? "Tcpview" : "procexp";
        string displayName = isConnections ? "TCPView" : "Process Explorer";
        var tool = App.Discovery.FindTool(toolId);
        LaunchGuiToolButton.IsEnabled = tool is not null;
        AutomationProperties.SetName(LaunchGuiToolButton, displayName);
        ToolTipService.SetToolTip(
            LaunchGuiToolButton,
            tool is not null
                ? $"Launch {tool.DisplayName}"
                : $"{displayName} is not installed in the active Sysinternals directory.");
    }

    private void SyncPauseButtonUi()
    {
        bool paused = App.MonitorStore.IsPaused;
        PauseToggleIcon.Glyph = paused ? "\uE768" : "\uE769";
        PauseToggleLabel.Text = paused ? "Resume" : "Pause";
        AutomationProperties.SetName(PauseToggleButton, paused ? "Resume monitoring" : "Pause monitoring");
    }

    private void SyncInkPenColorForTheme(bool recolorExistingStrokes)
    {
        if (!_scratchpadInitialized || ScratchpadInkToolbar is null || ScratchpadInkCanvas is null) return;
        try
        {
            bool isDark = ActualTheme == ElementTheme.Dark;
            Color nextDefault = isDark ? DarkDefaultInkColor : LightDefaultInkColor;

            if (ScratchpadInkToolbar.GetToolButton(InkToolbarTool.BallpointPen) is InkToolbarBallpointPenButton pen)
            {
                pen.SelectedBrushIndex = isDark ? 1 : 0;
            }
            if (ScratchpadInkToolbar.GetToolButton(InkToolbarTool.Pencil) is InkToolbarPencilButton pencil)
            {
                pencil.SelectedBrushIndex = isDark ? 1 : 0;
            }

            if (ScratchpadInkToolbar.ActiveTool is not InkToolbarHighlighterButton)
            {
                var attrs = ScratchpadInkCanvas.InkPresenter.CopyDefaultDrawingAttributes();
                if (!attrs.DrawAsHighlighter)
                {
                    attrs.Color = nextDefault;
                    ScratchpadInkCanvas.InkPresenter.UpdateDefaultDrawingAttributes(attrs);
                }
            }

            if (recolorExistingStrokes && _lastAppliedTheme != ElementTheme.Default && _lastAppliedTheme != ActualTheme)
            {
                if (RecolorDefaultStrokes(_lastAppliedTheme, ActualTheme))
                {
                    _ = PersistScratchpadInkAsync();
                }
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.SyncInkPenColorForTheme", ex);
        }
    }

    private bool RecolorDefaultStrokes(ElementTheme fromTheme, ElementTheme toTheme)
    {
        if (!_scratchpadInitialized || ScratchpadInkCanvas is null) return false;

        bool wasDark = fromTheme == ElementTheme.Dark;
        Color nextDefault = toTheme == ElementTheme.Dark ? DarkDefaultInkColor : LightDefaultInkColor;
        bool changedAny = false;

        foreach (var stroke in ScratchpadInkCanvas.InkPresenter.StrokeContainer.GetStrokes())
        {
            var strokeAttrs = stroke.DrawingAttributes;
            if (strokeAttrs.DrawAsHighlighter) continue;

            bool matchesPriorDefault = wasDark
                ? (strokeAttrs.Color == DarkDefaultInkColor || strokeAttrs.Color == PureWhiteColor)
                : (strokeAttrs.Color == LightDefaultInkColor || strokeAttrs.Color == PureBlackColor);

            if (matchesPriorDefault)
            {
                strokeAttrs.Color = nextDefault;
                stroke.DrawingAttributes = strokeAttrs;
                changedAny = true;
            }
        }

        return changedAny;
    }

    private async Task PersistScratchpadInkAsync()
    {
        if (!_scratchpadInitialized || !_scratchpadRestored || ScratchpadInkCanvas is null)
        {
            return;
        }

        if (_inkSaving)
        {
            _inkSavePending = true;
            return;
        }

        _inkSaving = true;
        try
        {
            do
            {
                _inkSavePending = false;
                var container = ScratchpadInkCanvas.InkPresenter.StrokeContainer;
                if (container.GetStrokes().Count == 0)
                {
                    App.MonitorStore.ScratchpadInkBytes = null;
                    App.MonitorStore.ScratchpadInkTheme = null;
                    continue;
                }

                using var stream = new InMemoryRandomAccessStream();
                await container.SaveAsync(stream);
                stream.Seek(0);
                using var ms = new MemoryStream();
                await stream.AsStreamForRead().CopyToAsync(ms);
                App.MonitorStore.ScratchpadInkBytes = ms.ToArray();
                App.MonitorStore.ScratchpadInkTheme = ActualTheme;
            }
            while (_inkSavePending);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.PersistScratchpadInk", ex);
        }
        finally
        {
            _inkSaving = false;
        }
    }

    private async Task RestoreScratchpadInkAsync()
    {
        if (!_scratchpadInitialized || ScratchpadInkCanvas is null) return;

        var bytes = App.MonitorStore.ScratchpadInkBytes;
        if (bytes is null || bytes.Length == 0)
        {
            _scratchpadRestored = true;
            return;
        }

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            await ScratchpadInkCanvas.InkPresenter.StrokeContainer.LoadAsync(stream);
            _scratchpadRestored = true;

            if (!_isActive) return;

            if (App.MonitorStore.ScratchpadInkTheme is ElementTheme savedTheme &&
                savedTheme != ElementTheme.Default &&
                savedTheme != ActualTheme)
            {
                RecolorDefaultStrokes(savedTheme, ActualTheme);
                App.MonitorStore.ScratchpadInkTheme = ActualTheme;
                await PersistScratchpadInkAsync();
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.RestoreScratchpadInk", ex);
        }
    }

    private async Task OpenInspectorForProcessAsync(LiveProcessRow row)
    {
        if (!_isActive) return;
        ProcessInspector.Visibility = Visibility.Visible;
        UpdateProcessesInspectorLayout();
        await ProcessInspector.InspectProcessAsync(row);
    }

    private async Task OpenInspectorForPidAsync(int pid, uint generation, string processName)
    {
        if (!_isActive) return;
        ProcessInspector.Visibility = Visibility.Visible;
        UpdateProcessesInspectorLayout();
        await ProcessInspector.InspectProcessAsync(pid, generation, processName);
    }

    private void CloseInspectorDrawer(bool notifyService)
    {
        if (notifyService)
        {
            ProcessInspector.HandleHostNavigatedFrom();
        }
        ProcessInspector.Visibility = Visibility.Collapsed;
        UpdateProcessesInspectorLayout();
    }

    private void ProcessInspector_CloseRequested(object? sender, EventArgs e)
    {
        ProcessInspector.Visibility = Visibility.Collapsed;
        UpdateProcessesInspectorLayout();
    }

    internal async Task SwitchToSectionAsync(string tag, bool enableTree = false, bool groupState = false)
    {
        var section = tag switch
        {
            "connections" => MonitorSection.Connections,
            "scratchpad" => MonitorSection.Scratchpad,
            _ => MonitorSection.Processes
        };

        if (App.MonitorStore.ActiveSection == MonitorSection.Scratchpad && section != MonitorSection.Scratchpad)
        {
            await PersistScratchpadInkAsync();
        }

        await App.MonitorStore.SetActiveSectionAsync(section);
        SyncSectionUi(App.MonitorStore.ActiveSection);

        if (App.MonitorStore.ActiveSection == MonitorSection.Scratchpad)
        {
            await EnsureScratchpadInitializedAsync();
        }
        else if (App.MonitorStore.ActiveSection == MonitorSection.Processes)
        {
            App.MonitorStore.ProcessTreeEnabled = enableTree;
            _syncingControls = true;
            ProcessTreeToggle.IsChecked = enableTree;
            _syncingControls = false;
            ApplyProcessTreeMode(enableTree);
        }
        else if (App.MonitorStore.ActiveSection == MonitorSection.Connections)
        {
            App.MonitorStore.ConnectionGroupByState = groupState;
            _syncingControls = true;
            GroupStateToggle.IsChecked = groupState;
            _syncingControls = false;
            ApplyConnectionGrouping(groupState);
        }

        RenderFromStore();
    }

    internal Task SwitchToScratchpadAsync() => SwitchToSectionAsync("scratchpad");

    internal void SetConnectionFilterForDemo(string query)
    {
        ConnectionFilterBox.Text = query;
    }

    private async void ModeSegmented_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls || !_isLoaded || ProcessesView is null || ConnectionsView is null || ScratchpadView is null) return;
        try
        {
            if (ModeSegmented.SelectedItem is SegmentedItem item && item.Tag is string tag)
            {
                var section = tag switch
                {
                    "connections" => MonitorSection.Connections,
                    "scratchpad" => MonitorSection.Scratchpad,
                    _ => MonitorSection.Processes
                };

                if (App.MonitorStore.ActiveSection == MonitorSection.Scratchpad && section != MonitorSection.Scratchpad)
                {
                    await PersistScratchpadInkAsync();
                }

                bool ok = await App.MonitorStore.SetActiveSectionAsync(section);
                if (!ok)
                {
                    App.MainWindowInstance?.ShowToast("Could not switch Live Monitor section in SysHub Runner.", InfoBarSeverity.Warning);
                }
                SyncSectionUi(App.MonitorStore.ActiveSection);

                if (App.MonitorStore.ActiveSection == MonitorSection.Scratchpad)
                {
                    await EnsureScratchpadInitializedAsync();
                }

                RenderFromStore();
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ModeSegmented_SelectionChanged", ex);
            App.MainWindowInstance?.ShowToast("Could not switch Live Monitor section.", InfoBarSeverity.Warning);
        }
    }

    private void ProcessTreeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        bool enabled = ProcessTreeToggle.IsChecked == true;
        App.MonitorStore.ProcessTreeEnabled = enabled;
        ApplyProcessTreeMode(enabled);
    }

    private void ApplyProcessTreeMode(bool treeEnabled)
    {
        var src = App.MonitorStore.ProcessTableSource;
        if (src is null) return;

        if (treeEnabled)
        {
            src.ClearSort();
            src.ParentBy(
                item => ((LiveProcessRow)item).Pid,
                item => ((LiveProcessRow)item).ParentPid);
            ProcessesTableView.ExpandAllRows();
        }
        else
        {
            src.ClearParentBy();
        }
    }

    private void ProcessFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingControls) return;
        var q = ProcessFilterBox?.Text?.Trim() ?? string.Empty;
        App.MonitorStore.ProcessFilterText = q;
        ApplyProcessFilter(q);
    }

    private void ApplyProcessFilter(string query)
    {
        var src = App.MonitorStore.ProcessTableSource;
        if (src is null) return;

        if (string.IsNullOrEmpty(query))
        {
            src.ClearFilter();
        }
        else
        {
            src.Filter(obj =>
                obj is LiveProcessRow row &&
                (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.Pid.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ProcessesTableView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedProcess = ProcessesTableView.SelectedItem as LiveProcessRow;
        bool has = _selectedProcess is not null;
        InspectProcessBtn.IsEnabled = has;
        SelectedProcLabel.Text = has
            ? $"{_selectedProcess!.Name} (PID {_selectedProcess.Pid})"
            : "Select a process";
    }

    private async void InspectProcessBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedProcess is null) return;
        try
        {
            await OpenInspectorForProcessAsync(_selectedProcess);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.InspectProcessBtn_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to open process inspector.", InfoBarSeverity.Warning);
        }
    }

    private async void RowInspectBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: LiveProcessRow row }) return;
        try
        {
            _selectedProcess = row;
            InspectProcessBtn.IsEnabled = true;
            SelectedProcLabel.Text = $"{row.Name} (PID {row.Pid})";
            await OpenInspectorForProcessAsync(row);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.RowInspectBtn_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to open process inspector.", InfoBarSeverity.Warning);
        }
    }

    private async void ProcessesTableView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        try
        {
            var source = e.OriginalSource as DependencyObject;
            var tableRow = FindAncestorTableViewRow(source);
            if (tableRow is null || IsInsideButton(source)) return;

            if ((tableRow.DataContext as LiveProcessRow ?? ProcessesTableView.SelectedItem as LiveProcessRow) is LiveProcessRow row)
            {
                e.Handled = true;
                await OpenInspectorForProcessAsync(row);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ProcessesTableView_DoubleTapped", ex);
        }
    }

    private async void ProcessesTableView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        try
        {
            var source = e.OriginalSource as DependencyObject;
            var tableRow = FindAncestorTableViewRow(source);
            if (tableRow is null || IsInsideButton(source)) return;

            if ((tableRow.DataContext as LiveProcessRow ?? ProcessesTableView.SelectedItem as LiveProcessRow) is LiveProcessRow row)
            {
                e.Handled = true;
                await OpenInspectorForProcessAsync(row);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ProcessesTableView_KeyDown", ex);
        }
    }

    private static TableViewRow? FindAncestorTableViewRow(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is TableViewRow row) return row;
            if (cur is TableViewColumnHeader || cur is TableViewGroupHeader || cur is TableView) return null;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is ButtonBase) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void GroupStateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_syncingControls) return;
        bool group = GroupStateToggle.IsChecked == true;
        App.MonitorStore.ConnectionGroupByState = group;
        ApplyConnectionGrouping(group);
    }

    private void ApplyConnectionGrouping(bool groupByState)
    {
        var src = App.MonitorStore.ConnectionsTableSource;
        if (src is null) return;

        if (groupByState)
        {
            src.GroupBy(item => ((LiveConnectionRow)item).State);
            ConnectionsTableView.ExpandAllGroups();
        }
        else
        {
            src.ClearGroupBy();
        }
    }

    private void ConnectionFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingControls) return;
        var q = ConnectionFilterBox?.Text?.Trim() ?? string.Empty;
        App.MonitorStore.ConnectionFilterText = q;
        ApplyConnectionFilter(q);
    }

    private void ApplyConnectionFilter(string query)
    {
        var src = App.MonitorStore.ConnectionsTableSource;
        if (src is null) return;

        if (string.IsNullOrEmpty(query))
        {
            src.ClearFilter();
        }
        else
        {
            src.Filter(obj =>
                obj is LiveConnectionRow row &&
                (row.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.Pid.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.State.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.LocalAddress.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.RemoteAddress.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ConnectionsTableView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedConnection = ConnectionsTableView.SelectedItem as LiveConnectionRow;
        bool has = _selectedConnection is not null && _selectedConnection.Pid > 0;
        ConnInspectBtn.IsEnabled = has;
        ConnHandlesBtn.IsEnabled = has;
        ConnPsListBtn.IsEnabled = has;
        SelectedConnLabel.Text = has
            ? $"{_selectedConnection!.ProcessName} (PID {_selectedConnection.Pid})"
            : "Select an endpoint";
    }

    private async void ConnInspect_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedConnection is null || _selectedConnection.Pid <= 0) return;
        try
        {
            int pid = _selectedConnection.Pid;
            string name = _selectedConnection.ProcessName;

            await SwitchToSectionAsync("processes", enableTree: App.MonitorStore.ProcessTreeEnabled);
            if (!_isActive) return;
            var live = App.MonitorStore.Processes.FirstOrDefault(p => p.Pid == pid);
            if (live is not null)
            {
                _selectedProcess = live;
                InspectProcessBtn.IsEnabled = true;
                SelectedProcLabel.Text = $"{live.Name} (PID {live.Pid})";
                await OpenInspectorForProcessAsync(live);
            }
            else
            {
                await OpenInspectorForPidAsync(pid, 0, name);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ConnInspect_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to open process inspector.", InfoBarSeverity.Warning);
        }
    }

    private async void PauseToggleButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await App.MonitorStore.SetPausedAsync(!App.MonitorStore.IsPaused);
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast("Could not update monitor pause state in SysHub Runner.", InfoBarSeverity.Warning);
            }
            SyncPauseButtonUi();
            RenderFromStore();
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.PauseToggleButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not update monitor pause state.", InfoBarSeverity.Warning);
        }
    }

    private async void RefreshNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await App.MonitorStore.RefreshOnceAsync();
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast("Could not trigger monitor refresh.", InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.RefreshNow_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not trigger monitor refresh.", InfoBarSeverity.Warning);
        }
    }

    private async void LaunchGuiToolButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool isConnections = App.MonitorStore.ActiveSection == MonitorSection.Connections;
            string toolId = isConnections ? "Tcpview" : "procexp";
            string displayName = isConnections ? "TCPView" : "Process Explorer";
            var tool = App.Discovery.FindTool(toolId);
            if (tool is null)
            {
                SyncGuiLaunchButtonUi();
                App.MainWindowInstance?.ShowToast(
                    $"{displayName} is not installed in the active Sysinternals directory.",
                    InfoBarSeverity.Warning,
                    "Tool unavailable");
                return;
            }

            var res = await App.Launcher.LaunchToolAsync(tool);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.LaunchGuiToolButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch Sysinternals utility.", InfoBarSeverity.Warning);
        }
    }

    private void ConnHandles_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedConnection is null || _selectedConnection.Pid <= 0) return;
        NavigateToHandle(_selectedConnection.Pid);
    }

    private void ConnPsList_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedConnection is null || _selectedConnection.Pid <= 0) return;
        NavigateToPsList(_selectedConnection.Pid);
    }

    private static void NavigateToHandle(int pid)
    {
        var tool = App.Discovery.FindTool("handle");
        if (tool is null)
        {
            App.MainWindowInstance?.ShowToast(
                "Handle (handle.exe) is not installed in the active Sysinternals directory.",
                InfoBarSeverity.Warning,
                "Tool unavailable");
            return;
        }
        App.MainWindowInstance?.NavigateToTool(tool, autoRunArguments: $"-p {pid} -nobanner");
    }

    private static void NavigateToPsList(int pid)
    {
        var tool = App.Discovery.FindTool("pslist");
        if (tool is null)
        {
            App.MainWindowInstance?.ShowToast(
                "PsList (pslist.exe) is not installed in the active Sysinternals directory.",
                InfoBarSeverity.Warning,
                "Tool unavailable");
            return;
        }
        App.MainWindowInstance?.NavigateToTool(tool, autoRunArguments: $"-nobanner -t {pid}");
    }

    private async void OpenZoomIt_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var tool = App.Discovery.FindTool("ZoomIt");
            if (tool is null)
            {
                App.MainWindowInstance?.ShowToast(
                    "ZoomIt is not installed in the active Sysinternals directory.",
                    InfoBarSeverity.Warning,
                    "Tool unavailable");
                return;
            }

            var res = await App.Launcher.LaunchToolAsync(tool);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.OpenZoomIt_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch ZoomIt.", InfoBarSeverity.Warning);
        }
    }

    private void ClearInk_Click(object sender, RoutedEventArgs e)
    {
        if (!_scratchpadInitialized || ScratchpadInkCanvas is null) return;
        try
        {
            ScratchpadInkCanvas.InkPresenter.StrokeContainer.Clear();
            _scratchpadRestored = true;
            App.MonitorStore.ScratchpadInkBytes = null;
            App.MonitorStore.ScratchpadInkTheme = null;
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ClearInk", ex);
        }
    }

    private static double NiceAxisStep(double maxValue, int targetTicks)
    {
        if (maxValue <= 0) return 250;
        double raw = maxValue / Math.Max(1, targetTicks);
        double mag = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double norm = raw / mag;
        double nice = norm <= 1.25 ? 1 : norm <= 2.5 ? 2.5 : norm <= 5 ? 5 : 10;
        return nice * mag;
    }
}
