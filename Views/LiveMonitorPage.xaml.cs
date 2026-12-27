using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using CommunityToolkit.WinUI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using SysinternalsHub.Controls;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;
using WinUI.TableView;
using static SysinternalsHub.Services.LiveMonitorPresentation;
using SortDirection = WinUI.TableView.SortDirection;

namespace SysinternalsHub.Views;

public sealed partial class LiveMonitorPage : Page
{
    private const int TopAppCount = 5;

    // Points hold single-precision numbers, so a strip that grew all day would start to blur.
    private const int MaxHistoryStrip = 4096;

    private static readonly Size s_unbounded = new(double.PositiveInfinity, double.PositiveInfinity);

    private readonly ObservableCollection<TopAppBar> _topApps = new();
    private readonly ToolTip _liveStatsToolTip = new();
    private readonly ObservableCollection<ProcessTableRow> _processRows = new();
    private readonly HashSet<LiveProcessRow> _collapsed = new();
    private readonly DispatcherTimer _resortTimer = new();
    private readonly Dictionary<ProcessColumn, TableViewColumn> _processColumns;
    private readonly Dictionary<ConnectionColumn, TableViewColumn> _connectionColumns;

    private LiveProcessRow? _selectedProcess;
    /// <summary>The process or connection whose row the inspector was opened from.</summary>
    private object? _inspectorOpener;
    /// <summary>The process or connection the open row menu is for. Its row can move or go away under the menu.</summary>
    private object? _menuTarget;
    private string? _appFilter;
    private ProcessSort _sort = ProcessSort.Default;
    private long _resortedAt;
    private bool _placingRows;
    private bool _focusIsBehind;
    private bool _showsTree;
    private HistoryScale _historyScale;
    private int _newSamples;
    private int _lastSample;
    private int? _crosshairSample;
    private LiveConnectionRow? _selectedConnection;
    private bool _connectionRestoreQueued;
    private bool _connectionFocusDropped;
    private TableViewColumn? _connectionFocusColumn;
    private bool _tableSourcesBound;
    private bool _attached;
    private bool _isActive;
    private bool _isLoaded;
    private bool _syncingControls;
    private string _lastLiveStatsSummary = string.Empty;

    public LiveMonitorPage()
    {
        InitializeComponent();
        _processColumns = new()
        {
            [ProcessColumn.Name] = NameColumn,
            [ProcessColumn.Pid] = PidColumn,
            [ProcessColumn.Cpu] = CpuColumn,
            [ProcessColumn.Private] = PrivateColumn,
            [ProcessColumn.WorkingSet] = WorkingSetColumn,
            [ProcessColumn.Threads] = ThreadsColumn,
            [ProcessColumn.Handles] = HandlesColumn,
            [ProcessColumn.CpuTime] = CpuTimeColumn
        };
        SizeColumns(_processColumns, ColumnsByPriority, stretched: ProcessColumn.Name);

        _connectionColumns = new()
        {
            [ConnectionColumn.Process] = ConnectionProcessColumn,
            [ConnectionColumn.Pid] = ConnectionPidColumn,
            [ConnectionColumn.Protocol] = ProtocolColumn,
            [ConnectionColumn.State] = StateColumn,
            [ConnectionColumn.Count] = CountColumn,
            [ConnectionColumn.LocalAddress] = LocalAddressColumn,
            [ConnectionColumn.RemoteAddress] = RemoteAddressColumn
        };
        SizeColumns(_connectionColumns, ConnectionColumnsByPriority, stretched: ConnectionColumn.RemoteAddress);
        SelectConnection(null);

        ProcessesTableView.ItemsSource = _processRows;
        HubTable.OpenOnDoubleClick(ProcessesTableView, item => InspectAsync(((ProcessTableRow)item).Process));
        HubTable.OpenOnDoubleClick(ConnectionsTableView, item => InspectAsync((LiveConnectionRow)item));
        _resortTimer.Tick += (_, _) => PlaceProcesses();
        ToolTipService.SetToolTip(LiveStatsSummary, _liveStatsToolTip);

        Loaded += LiveMonitorPage_Loaded;
        Unloaded += LiveMonitorPage_Unloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;

        AttachToStore();
        SyncTableControlsFromStore();
        SyncPauseButtonUi();
        SyncSectionUi(App.MonitorStore.ActiveSection);
        ProcessInspector.HandleHostNavigatedTo();
        RenderFromStore();
    }

    private void LiveMonitorPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (!_isActive) return;

        AttachToStore();
        SyncPauseButtonUi();
        SyncSectionUi(App.MonitorStore.ActiveSection);
        RenderFromStore();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;

        CloseInspectorOnLeave();
        DetachStore();
    }

    private void LiveMonitorPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _isActive = false;

        CloseInspectorOnLeave();
        DetachStore();
    }

    private void AttachToStore()
    {
        if (!_isActive) return;

        var store = App.MonitorStore;

        // Bind TableViews ONCE on the cached page instance so repeat visits allocate zero native rows/handles
        if (!_tableSourcesBound)
        {
            _tableSourcesBound = true;

            // Subscribed before the table, so this runs before the table rebuilds its rows.
            store.Connections.CollectionChanged += Connections_CollectionChanged;
            ConnectionsTableView.ItemsSource = store.Connections;
        }

        store.TelemetryUpdated -= Store_TelemetryUpdated;
        store.TelemetryUpdated += Store_TelemetryUpdated;
        store.TimeLabels.CollectionChanged -= TimeLabels_CollectionChanged;
        store.TimeLabels.CollectionChanged += TimeLabels_CollectionChanged;
        _historyScale = default;
        _crosshairSample = null;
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
        _resortTimer.Stop();
        App.MonitorStore.TelemetryUpdated -= Store_TelemetryUpdated;
        App.MonitorStore.TimeLabels.CollectionChanged -= TimeLabels_CollectionChanged;
        App.Discovery.Changed -= Discovery_Changed;
        if (_attached)
        {
            _attached = false;
            App.MonitorStore.Detach();
        }
    }

    private void SectionView_SizeChanged(object sender, SizeChangedEventArgs e) => ArrangeSection();

    private void InspectorWidthSplitter_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        => ArrangeSection();

    private void ArrangeSection()
    {
        if (SectionView.ActualHeight <= 0) return;

        var plan = PlanView(
            App.MonitorStore.ActiveSection,
            PageRootGrid.ActualWidth,
            SectionView.ActualWidth,
            SectionView.ActualHeight,
            InspectorWidthSplitter.Value);

        ChartsGrid.Height = plan.ChartsHeight;
        VisualStateManager.GoToState(this, plan.Charts.ToString(), useTransitions: false);
        RenderSummary();

        InspectorColumn.Width = new GridLength(plan.InspectorWidth);

        // The depth of the overlay's shadow. A visual state can't set it, because Translation is not a dependency property.
        InspectorHost.Translation = new Vector3(0, 0, plan.InspectorOverlaysTable ? 32 : 0);
        string inspectorState = ProcessInspector.Visibility != Visibility.Visible
            ? nameof(InspectorClosed)
            : plan.InspectorOverlaysTable ? nameof(InspectorOverlay) : nameof(InspectorBeside);
        VisualStateManager.GoToState(this, inspectorState, useTransitions: false);
    }

    private void ProcessesTableView_Loaded(object sender, RoutedEventArgs e)
    {
        var scroller = ProcessesTableView.FindDescendant<ScrollViewer>();
        if (scroller?.FindDescendant<ScrollBar>(bar => bar.Orientation == Orientation.Horizontal) is not { } horizontal) return;

        // By default the bar stays hidden until the pointer moves over the table, so columns past the edge go unnoticed.
        horizontal.IndicatorMode = ScrollingIndicatorMode.MouseIndicator;
    }

    private void ProcessesTableView_SizeChanged(object sender, SizeChangedEventArgs e)
        => ShowColumnsThatFit(_processColumns, ColumnsByPriority, e.NewSize.Width, _sort.Column);

    private void ConnectionsTableView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // This table sorts itself and records the order on the column.
        ConnectionColumn? sortedBy = _connectionColumns
            .Where(entry => entry.Value.SortDirection is not null)
            .Select(entry => (ConnectionColumn?)entry.Key)
            .FirstOrDefault();
        ShowColumnsThatFit(_connectionColumns, ConnectionColumnsByPriority, e.NewSize.Width, sortedBy);
    }

    private static void SizeColumns<T>(Dictionary<T, TableViewColumn> views, (T Column, double Width)[] byPriority, T stretched)
        where T : struct, Enum
    {
        foreach (var (column, width) in byPriority)
        {
            views[column].MinWidth = width;
            views[column].Width = column.Equals(stretched) ? new GridLength(1, GridUnitType.Star) : new GridLength(width);
        }
    }

    private static void ShowColumnsThatFit<T>(Dictionary<T, TableViewColumn> views, (T Column, double Width)[] byPriority, double tableWidth, T? sortedBy)
        where T : struct, Enum
    {
        var fitting = ColumnsThatFit(byPriority, tableWidth, sortedBy);
        foreach (var (column, view) in views)
        {
            view.Visibility = fitting.Contains(column) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void HistoryLines_SizeChanged(object sender, SizeChangedEventArgs e) => RenderHistory();

    private void TimeLabels_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add) _newSamples += e.NewItems!.Count;
    }

    private void RenderHistory()
    {
        var store = App.MonitorStore;
        int samples = store.CpuHistory.Count;
        var scale = new HistoryScale(
            HistoryLines.ActualWidth,
            HistoryLines.ActualHeight,
            samples,
            PercentAxis(store.CpuHistory.Concat(store.PrivateMemoryHistory)));

        // While the window is full and the scale holds, a tick adds one point and slides the strip.
        bool extend = scale == _historyScale && _newSamples < samples && _lastSample < MaxHistoryStrip;
        if (!extend)
        {
            _historyScale = scale;
            _newSamples = samples;
            _lastSample = -1;
            CpuLine.Points.Clear();
            MemoryLine.Points.Clear();
            CpuArea.Points.Clear();
            CpuArea.Points.Add(default);
            CpuArea.Points.Add(default);
            LayOutHistoryGrid(scale);
        }

        for (int i = samples - _newSamples; i < samples; i++)
        {
            double x = scale.SampleX(++_lastSample);
            var cpu = new Point(x, scale.ValueY(store.CpuHistory[i]));
            CpuLine.Points.Add(cpu);
            CpuArea.Points.Add(cpu);
            if (double.IsFinite(store.PrivateMemoryHistory[i]))
            {
                MemoryLine.Points.Add(new Point(x, scale.ValueY(store.PrivateMemoryHistory[i])));
            }
        }
        _newSamples = 0;

        HistoryEmptyText.Visibility = samples == 0 ? Visibility.Visible : Visibility.Collapsed;
        CpuDot.Visibility = MemoryDot.Visibility = Visibility.Collapsed;
        if (samples > 0)
        {
            double left = scale.LeftEdge(_lastSample);
            DropPointsBefore(left, CpuLine.Points, 0);
            DropPointsBefore(left, MemoryLine.Points, 0);
            DropPointsBefore(left, CpuArea.Points, 2);
            CpuArea.Points[0] = new Point(scale.SampleX(_lastSample), scale.Height);
            CpuArea.Points[1] = new Point(left, scale.Height);
            HistorySlide.X = -left;
            PlaceDot(CpuDot, scale, store.CpuHistory[samples - 1]);
            PlaceDot(MemoryDot, scale, store.PrivateMemoryHistory[samples - 1]);
        }

        RenderHistoryTimes(scale, store.TimeLabels);
        RenderCrosshair();
    }

    private static void DropPointsBefore(double left, PointCollection points, int start)
    {
        while (points.Count > start && points[start].X < left - 0.5) points.RemoveAt(start);
    }

    private static void PlaceDot(Ellipse dot, HistoryScale scale, double percent)
    {
        if (!double.IsFinite(percent)) return;
        Canvas.SetLeft(dot, scale.Width - dot.Width / 2);
        Canvas.SetTop(dot, scale.ValueY(percent) - dot.Height / 2);
        dot.Visibility = Visibility.Visible;
    }

    private void LayOutHistoryGrid(HistoryScale scale)
    {
        int ticks = scale.Samples == 0 ? 0 : scale.Axis.Steps + 1;
        foreach (var (line, tick) in Ticks(HistoryGrid, ticks, () => new Line { Style = (Style)Resources["GridLineStyle"] }))
        {
            line.X2 = scale.Width;
            line.Y1 = line.Y2 = scale.TickY(tick);
        }
        foreach (var (label, tick) in Ticks(HistoryAxis, ticks, NewTickLabel))
        {
            label.Text = scale.Axis.TickLabel(tick);
            label.Measure(s_unbounded);
            Canvas.SetLeft(label, HistoryAxis.ActualWidth - label.DesiredSize.Width);
            Canvas.SetTop(label, scale.TickY(tick) - label.DesiredSize.Height / 2);
        }
    }

    private void RenderHistoryTimes(HistoryScale scale, IReadOnlyList<string> times)
    {
        int middle = scale.Samples / 2;
        PlaceTime(LatestTimeText, scale.Samples > 0 ? times[scale.Samples - 1] : string.Empty, scale.Width, 1);
        PlaceTime(FirstTimeText, scale.Samples > 1 ? times[0] : string.Empty, 0, 0);
        PlaceTime(MiddleTimeText, scale.Samples > 4 ? times[middle] : string.Empty, scale.SampleX(middle), 0.5);
    }

    /// <summary>Anchor is the share of the label that lies left of x.</summary>
    private static void PlaceTime(TextBlock label, string time, double x, double anchor)
    {
        label.Text = time;
        label.Measure(s_unbounded);
        Canvas.SetLeft(label, x - label.DesiredSize.Width * anchor);
    }

    private TextBlock NewTickLabel() => new() { Style = (Style)Resources["TickLabelStyle"] };

    /// <summary>Gives the canvas one visible child per tick and reuses the children it has.</summary>
    private static IEnumerable<(T Element, int Tick)> Ticks<T>(Canvas canvas, int count, Func<T> create) where T : UIElement
    {
        while (canvas.Children.Count < count) canvas.Children.Add(create());
        for (int i = 0; i < canvas.Children.Count; i++)
        {
            canvas.Children[i].Visibility = i < count ? Visibility.Visible : Visibility.Collapsed;
        }
        return Enumerable.Range(0, count).Select(tick => ((T)canvas.Children[tick], tick));
    }

    private void HistoryPlot_PointerMoved(object sender, PointerRoutedEventArgs e)
        => ShowCrosshair(_historyScale.NearestSample(e.GetCurrentPoint(HistoryLines).Position.X));

    private void HistoryPlot_PointerExited(object sender, PointerRoutedEventArgs e) => ShowCrosshair(null);

    private void HistoryPlot_LostFocus(object sender, RoutedEventArgs e) => ShowCrosshair(null);

    private void HistoryPlot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        int latest = _historyScale.Samples - 1;
        int? sample = e.Key switch
        {
            VirtualKey.Left => _crosshairSample - 1 ?? latest,
            VirtualKey.Right => _crosshairSample + 1 ?? latest,
            VirtualKey.Home => 0,
            VirtualKey.End => latest,
            _ => null
        };
        if (sample is not int wanted || latest < 0) return;
        e.Handled = true;
        ShowCrosshair(Math.Clamp(wanted, 0, latest));
        FrameworkElementAutomationPeer.FromElement(HistoryPlot)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent,
            CrosshairText.Text,
            "HistorySample");
    }

    private void ShowCrosshair(int? sample)
    {
        _crosshairSample = sample;
        RenderCrosshair();
    }

    private void RenderCrosshair()
    {
        var scale = _historyScale;
        if (_crosshairSample is not int wanted || scale.Samples == 0)
        {
            HistoryCrosshair.Visibility = Visibility.Collapsed;
            return;
        }

        HistoryCrosshair.Visibility = Visibility.Visible;
        var store = App.MonitorStore;
        int sample = Math.Min(wanted, scale.Samples - 1);
        CrosshairText.Text = FormatSample(store.TimeLabels[sample], store.CpuHistory[sample], store.PrivateMemoryHistory[sample]);
        CrosshairReadout.Measure(s_unbounded);
        double x = scale.SampleX(sample);
        CrosshairLine.X1 = CrosshairLine.X2 = x;
        CrosshairLine.Y2 = scale.Height;
        Canvas.SetLeft(CrosshairReadout, scale.ReadoutLeft(x, CrosshairReadout.DesiredSize.Width));
    }

    private void TopAppsAxis_SizeChanged(object sender, SizeChangedEventArgs e) => RenderTopApps();

    private void RenderTopApps()
    {
        var apps = TopApps(App.MonitorStore.Processes, TopAppCount);
        var axis = MemoryAxis(apps.Count > 0 ? apps[0].PrivateMb : 0);

        while (_topApps.Count > apps.Count) _topApps.RemoveAt(_topApps.Count - 1);
        while (_topApps.Count < apps.Count) _topApps.Add(new TopAppBar());
        for (int i = 0; i < apps.Count; i++)
        {
            _topApps[i].Show(apps[i], axis, dimmed: _appFilter is not null && !IsSameApp(apps[i].Name, _appFilter));
        }

        TopAppsEmptyText.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int ticks = apps.Count == 0 ? 0 : axis.Steps + 1;
        foreach (var (label, tick) in Ticks(TopAppsAxis, ticks, NewTickLabel))
        {
            label.Text = axis.TickLabel(tick);
            label.Measure(s_unbounded);
            Canvas.SetLeft(label, axis.TickOffset(tick, TopAppsAxis.ActualWidth) - label.DesiredSize.Width / 2);
        }
    }

    private void TopApp_Click(object sender, RoutedEventArgs e)
    {
        string app = ((TopAppBar)((FrameworkElement)sender).DataContext).App;
        FilterToApp(_appFilter is not null && IsSameApp(app, _appFilter) ? null : app);
    }

    private void ClearAppFilter_Click(object sender, RoutedEventArgs e)
    {
        FilterToApp(null);
        ProcessFilterBox.Focus(FocusState.Programmatic);
    }

    private void FilterToApp(string? app)
    {
        _appFilter = app;
        AppFilterText.Text = app ?? string.Empty;
        AutomationProperties.SetName(ClearAppFilterButton, $"Clear filter: {app}");
        ClearAppFilterButton.Visibility = app is null ? Visibility.Collapsed : Visibility.Visible;
        ApplyProcessFilter();
        RenderTopApps();
        RenderSummary();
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

        if (!status.HasToolsAvailable)
        {
            (MissingToolBanner.Title, MissingToolBanner.Message) = DescribeProblem(status.State);
            ToolTipService.SetToolTip(MissingToolBanner, status.Message);
        }
        // WinUI announces a bar as it opens, with the text it has then, and only when the bar is already visible.
        MissingToolBanner.Visibility = status.HasToolsAvailable ? Visibility.Collapsed : Visibility.Visible;
        MissingToolBanner.IsOpen = !status.HasToolsAvailable;

        RenderSummary();
        if (store.ActiveSection != MonitorSection.Processes) return;

        PlaceProcesses();
        CpuUsageText.Text = CpuUsage(store);
        MemoryUsageText.Text = MemoryUsage(store);
        RenderHistory();
        RenderTopApps();
    }

    private static string CpuUsage(SysinternalsMonitorStore store) => FormatCpuUsage(store.LatestCpuPercent);

    private static string MemoryUsage(SysinternalsMonitorStore store) => FormatMemoryUsage(
        store.LatestPrivateMemoryGb,
        store.LatestPrivateMemoryPercent,
        store.PhysicalMemoryGb);

    private void RenderSummary()
    {
        var store = App.MonitorStore;
        bool connections = store.ActiveSection == MonitorSection.Connections;
        int rows = connections ? store.Connections.Count : store.Processes.Count;
        string subject = connections ? "connections" : "processes";

        if (rows == 0)
        {
            bool sampling = !store.IsPaused && store.GetSectionStatus(store.ActiveSection).HasToolsAvailable;
            SetLiveStatsSummary(store.IsPaused ? "Paused" : sampling ? $"Reading {subject}" : string.Empty);
            return;
        }

        string count = connections
            ? $"{store.TotalRawEndpoints:N0} connections ({rows:N0} unique, {store.Ipv6RawEndpoints:N0} IPv6)"
            : FormatProcessCount(store.Processes.Count(PassesFilter), rows);
        bool chartsGone = !connections && ChartsGrid.Visibility == Visibility.Collapsed;
        SetLiveStatsSummary(string.Join("  •  ", new[]
        {
            store.IsPaused ? "Paused" : null,
            count,
            chartsGone ? CpuUsage(store) : null,
            chartsGone ? MemoryUsage(store) : null
        }.OfType<string>()));
    }

    private void SetLiveStatsSummary(string text)
    {
        if (string.Equals(_lastLiveStatsSummary, text, StringComparison.Ordinal)) return;
        _lastLiveStatsSummary = text;
        LiveStatsSummary.Text = text;
        _liveStatsToolTip.Content = string.IsNullOrEmpty(text) ? null : text;
    }

    private void SyncSectionUi(MonitorSection section)
    {
        SelectTab(section);
        ProcessesCard.Visibility = section == MonitorSection.Processes ? Visibility.Visible : Visibility.Collapsed;
        ConnectionsCard.Visibility = section == MonitorSection.Connections ? Visibility.Visible : Visibility.Collapsed;
        ArrangeSection();
        LaunchGuiToolLabel.Text = section == MonitorSection.Connections ? "TCPView" : "Process Explorer";
        SyncGuiLaunchButtonUi();
    }

    private void SelectTab(MonitorSection section)
        => SectionTabs.SelectedItem = section == MonitorSection.Connections ? ConnectionsTab : ProcessesTab;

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
                : $"{displayName} is not in the Sysinternals folder that SysHub uses.");
    }

    private void SyncPauseButtonUi()
    {
        bool paused = App.MonitorStore.IsPaused;
        PauseToggleIcon.Glyph = paused ? "\uE768" : "\uE769";
        PauseToggleLabel.Text = paused ? "Resume" : "Pause";
        AutomationProperties.SetName(PauseToggleButton, paused ? "Resume monitoring" : "Pause monitoring");
    }

    /// <summary>
    /// Shows Processes, selects the live process with this PID, and opens the inspector on it. A filter
    /// that hides the process is cleared, so its row can be seen.
    /// </summary>
    internal async Task OpenInspectorAsync(int pid)
    {
        if (!_isActive) return;

        var store = App.MonitorStore;
        string endpointName = store.Connections.FirstOrDefault(endpoint => endpoint.Pid == pid)?.ProcessName ?? string.Empty;
        if (store.ActiveSection != MonitorSection.Processes)
        {
            await SwitchToSectionAsync("processes", store.ProcessTreeEnabled);
            if (!_isActive) return;
        }

        var process = store.Processes.FirstOrDefault(candidate => candidate.Pid == pid);
        if (process is not null) ShowProcess(process);
        await InspectInPlaceAsync(process, process, pid, endpointName);
    }

    /// <summary>Highlights the process and scrolls to it. A filter that hides it is cleared.</summary>
    private void ShowProcess(LiveProcessRow process)
    {
        if (!PassesFilter(process)) ClearProcessFilters();
        SelectProcess(process);
        _ = HubTable.BringIntoView(ProcessesTableView, IndexInTable(process));
    }

    /// <summary>Opens the inspector beside the view on screen. The process is null when no sample has it.</summary>
    private Task InspectInPlaceAsync(object? opener, LiveProcessRow? process, int pid, string name)
    {
        _inspectorOpener = opener;
        ShowInspector(true);
        return process is not null
            ? ProcessInspector.InspectProcessAsync(process)
            : ProcessInspector.InspectProcessAsync(pid, generation: 0, name);
    }

    private void ClearProcessFilters()
    {
        App.MonitorStore.ProcessFilterText = string.Empty;
        ProcessFilterBox.Text = string.Empty;
        FilterToApp(null);
    }

    private void ShowInspector(bool open)
    {
        ProcessInspector.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ArrangeSection();
    }

    private void CloseInspectorOnLeave()
    {
        ProcessInspector.HandleHostNavigatedFrom();
        ShowInspector(false);
    }

    private void ProcessInspector_CloseRequested(object? sender, EventArgs e)
    {
        ShowInspector(false);
        if (App.MonitorStore.ActiveSection == MonitorSection.Connections)
        {
            int highlighted = IndexInView(ConnectionsTableView, HighlightedConnection);
            int opener = IndexInView(ConnectionsTableView, _inspectorOpener as LiveConnectionRow);
            _ = HubTable.FocusRow(ConnectionsTableView, RowToFocus(highlighted, opener), ConnectionFilterBox);
        }
        else
        {
            int highlighted = IndexInTable(HighlightedProcess);
            int opener = IndexInTable(_inspectorOpener as LiveProcessRow);
            _ = HubTable.FocusRow(ProcessesTableView, RowToFocus(highlighted, opener), ProcessFilterBox);
        }
    }

    /// <summary>
    /// The process the user sees highlighted. The selected process has no highlight while a filter hides it.
    /// </summary>
    private LiveProcessRow? HighlightedProcess => (ProcessesTableView.SelectedItem as ProcessTableRow)?.Process;

    private LiveConnectionRow? HighlightedConnection => ConnectionsTableView.SelectedItem as LiveConnectionRow;

    private void SelectProcess(LiveProcessRow process)
    {
        _selectedProcess = process;
        RestoreSelection();
    }

    private void RestoreSelection()
    {
        int index = IndexInTable(_selectedProcess);
        if (index != ProcessesTableView.SelectedIndex) HubTable.Select(ProcessesTableView, index);
    }

    /// <summary>
    /// Changes the rows, then highlights the selected process again. The table can drop the highlight while its
    /// rows change. The user did not ask for that, so the selected process stays the same.
    /// </summary>
    private void ChangeRows(Action change)
    {
        bool alreadyPlacing = _placingRows;
        _placingRows = true;
        try
        {
            change();
            RestoreSelection();
        }
        finally
        {
            _placingRows = alreadyPlacing;
        }
    }

    /// <summary>The position of the process in the table. The table neither sorts nor filters, so it is the position in the rows.</summary>
    private int IndexInTable(LiveProcessRow? process)
    {
        if (process is null) return -1;
        for (int i = 0; i < _processRows.Count; i++)
        {
            if (ReferenceEquals(_processRows[i].Process, process)) return i;
        }
        return -1;
    }

    private static int IndexInView(TableView table, object? item)
        => item is null ? -1 : table.Items.IndexOf(item);

    internal async Task SwitchToSectionAsync(string tag, bool enableTree = false, bool groupState = false)
    {
        await App.MonitorStore.SetActiveSectionAsync(ParseSection(tag));
        SyncSectionUi(App.MonitorStore.ActiveSection);

        if (App.MonitorStore.ActiveSection == MonitorSection.Processes)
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

    private static MonitorSection ParseSection(string tag)
        => tag == "connections" ? MonitorSection.Connections : MonitorSection.Processes;

    internal void SetConnectionFilterForDemo(string query)
    {
        ConnectionFilterBox.Text = query;
    }

    private async void SectionTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        MonitorSection? tab = sender.SelectedItem == ConnectionsTab ? MonitorSection.Connections
            : sender.SelectedItem == ProcessesTab ? MonitorSection.Processes
            : null;
        if (tab is null)
        {
            // Ctrl+click or Ctrl+Space on the selected tab clears it. The control is still clearing it here, so put it back afterwards.
            DispatcherQueue.TryEnqueue(() => SelectTab(App.MonitorStore.ActiveSection));
        }

        if (!_isLoaded || SectionToOpen(tab, App.MonitorStore.ActiveSection) is not { } section) return;
        try
        {
            bool ok = await App.MonitorStore.SetActiveSectionAsync(section);
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast("SysHub could not switch sections. Try again.", InfoBarSeverity.Error, "Section not changed");
            }
            SyncSectionUi(App.MonitorStore.ActiveSection);
            RenderFromStore();
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.SectionTabs_SelectionChanged", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not switch sections. Try again.", InfoBarSeverity.Error, "Section not changed");
        }
    }

    // SelectorBar in Windows App SDK 2.7 answers Home and End but ignores the arrow keys.
    private void SectionTabs_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var target = e.Key switch
        {
            VirtualKey.Left => ProcessesTab,
            VirtualKey.Right => ConnectionsTab,
            _ => null
        };
        if (target is null) return;
        target.Focus(FocusState.Keyboard);
        SectionTabs.SelectedItem = target;
        e.Handled = true;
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
        if (treeEnabled && !_showsTree) _collapsed.Clear();
        _showsTree = treeEnabled;
        PlaceProcesses(sortNow: true);
    }

    private void Expander_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ProcessTableRow row) Expand(row, !row.IsExpanded);
    }

    private void Expand(ProcessTableRow row, bool expand)
    {
        if (!row.HasChildren || row.IsExpanded == expand) return;
        if (expand) _collapsed.Remove(row.Process);
        else _collapsed.Add(row.Process);
        PlaceProcesses();
    }

    private void ProcessesTableView_Sorting(object? sender, TableViewSortingEventArgs args)
    {
        args.Handled = true;
        var column = _processColumns.First(entry => entry.Value == args.Column).Key;
        _sort = _showsTree ? ProcessSort.StartingWith(column) : _sort.Next(column);

        App.MonitorStore.ProcessTreeEnabled = false;
        ProcessTreeToggle.IsChecked = false;
        ApplyProcessTreeMode(false);
    }

    private void PlaceProcesses(bool sortNow = false)
    {
        _resortTimer.Stop();
        var store = App.MonitorStore;
        long now = Environment.TickCount64;
        var wait = TimeSpan.Zero;
        List<LiveProcessRow>? wanted = null;
        List<TreeLine> lines;
        if (_showsTree)
        {
            _collapsed.IntersectWith(store.Processes);
            lines = ArrangeTree(store.Processes, store.ProcessFilterText, _appFilter, _collapsed);
        }
        else
        {
            wanted = ArrangeProcesses(store.Processes, store.ProcessFilterText, _appFilter, _sort);
            wait = sortNow ? TimeSpan.Zero : ResortWait(now - _resortedAt);
            if (wait > TimeSpan.Zero) wanted = KeepOrder(_processRows.Select(row => row.Process), wanted);
            lines = wanted.ConvertAll(TreeLine.Flat);
        }
        bool due = wait <= TimeSpan.Zero;

        var focusedRow = FocusedRow(ProcessesTableView);
        var focusedProcess = (focusedRow?.Content as ProcessTableRow)?.Process;
        var focusedColumn = HubTable.FocusedColumn(ProcessesTableView);
        bool moved = false;
        ChangeRows(() => moved = PlaceRows(lines));
        _focusIsBehind |= moved;
        if (_focusIsBehind && focusedRow is not null && (HighlightedProcess ?? focusedProcess) is { } target) FollowFocus(focusedRow, focusedColumn, target);
        ProcessesEmptyText.Visibility = lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (wanted is null)
        {
            ShowSortArrow(null);
            return;
        }
        if (moved && due) _resortedAt = now;

        // The arrow stays while a re-sort waits. Hiding it for that second would make it blink after a click on a row.
        ShowSortArrow(_sort);
        if (due || IsInOrder(wanted, _sort)) return;
        _resortTimer.Interval = wait;
        _resortTimer.Start();
    }

    /// <summary>
    /// Shows each line at its position. Rows are only added or taken off at the end, so the table sees no move and
    /// keeps its scroll position. Returns whether a position that was already there now shows another process.
    /// </summary>
    private bool PlaceRows(List<TreeLine> lines)
    {
        bool moved = false;
        while (_processRows.Count > lines.Count) _processRows.RemoveAt(_processRows.Count - 1);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i == _processRows.Count)
            {
                _processRows.Add(new ProcessTableRow(lines[i], _showsTree));
                continue;
            }
            moved |= !ReferenceEquals(_processRows[i].Process, lines[i].Process);
            _processRows[i].Show(lines[i], _showsTree);
        }
        return moved;
    }

    private void ShowSortArrow(ProcessSort? shown)
    {
        foreach (var (column, view) in _processColumns)
        {
            // The header's accessible name ("Sorted descending") comes from this property too.
            view.SortDirection = shown is not { } sort || sort.Column != column
                ? null
                : sort.Descending ? SortDirection.Descending : SortDirection.Ascending;
        }
    }

    private TableViewRow? FocusedRow(TableView table)
        => XamlRoot is { } root && HubTable.RowAt(FocusManager.GetFocusedElement(root)) is { } row && row.TableView == table
            ? row
            : null;

    private bool IsInFront()
        => App.MainWindowInstance is { } window && GetForegroundWindow() == WindowNative.GetWindowHandle(window);

    private void FollowFocus(TableViewRow from, TableViewColumn? column, LiveProcessRow process)
    {
        // Taking focus while another app is in front could pull SysHub over it. A later sample catches up.
        if (!IsInFront()) return;
        _focusIsBehind = false;

        int index = IndexInTable(process);
        if (index >= 0 && ProcessesTableView.ContainerFromIndex(index) is TableViewRow row && row != from)
        {
            HubTable.Focus(row, column);
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private void ProcessFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingControls) return;
        var q = ProcessFilterBox?.Text?.Trim() ?? string.Empty;
        App.MonitorStore.ProcessFilterText = q;
        ApplyProcessFilter();
        RenderSummary();
    }

    private bool PassesFilter(LiveProcessRow process)
        => MatchesFilter(process, App.MonitorStore.ProcessFilterText, _appFilter);

    private void ApplyProcessFilter() => PlaceProcesses(sortNow: true);

    private void ProcessesTableView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_placingRows) return;
        _selectedProcess = HighlightedProcess;

        // The first click of a double-click selects. Holding the order keeps the second click on the same process.
        _resortedAt = Environment.TickCount64;
    }

    /// <summary>
    /// The row a menu is for, and where in it the pointer is: the row under the pointer, or the highlighted one when
    /// a key asks for the menu. A key can ask from a heading, which is in no row.
    /// </summary>
    private async Task<(TableViewRow? Row, Point? Pointer)> MenuRow(TableView table, int highlighted, ContextRequestedEventArgs args)
    {
        if (args.TryGetPosition(table, out _) || highlighted < 0)
        {
            var row = HubTable.RowAt(args.OriginalSource);
            args.Handled = row is not null;
            return (row, row is not null && args.TryGetPosition(row, out var pointer) ? pointer : null);
        }
        args.Handled = true;
        var found = await HubTable.BringIntoView(table, highlighted);
        // The page can close, and the other section can open, while the table scrolls to the row.
        var section = table == ConnectionsTableView ? MonitorSection.Connections : MonitorSection.Processes;
        bool isShown = _isActive && found?.XamlRoot is not null && App.MonitorStore.ActiveSection == section;
        return (isShown ? found : null, null);
    }

    private async void ProcessesTableView_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        try
        {
            var (row, pointer) = await MenuRow(ProcessesTableView, IndexInTable(HighlightedProcess), args);
            if (row is not { Content: ProcessTableRow { Process: var process } }) return;
            SelectProcess(process);
            ShowRowMenu(ProcessRowMenu, process, row, pointer);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ProcessesTableView_ContextRequested", ex);
        }
    }

    private void ShowRowMenu(MenuFlyout menu, object target, TableViewRow row, Point? pointer)
    {
        _menuTarget = target;
        menu.ShowAt(row, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, Position = pointer });
    }

    private async void InspectProcess_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTarget is LiveProcessRow process) await InspectAsync(process);
    }

    private static async Task TryInspectAsync(string name, Func<Task> inspect)
    {
        try
        {
            await inspect();
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.TryInspectAsync", ex);
            App.MainWindowInstance?.ShowToast($"SysHub could not inspect {name}.", InfoBarSeverity.Error, "Inspector did not open");
        }
    }

    private Task InspectAsync(LiveProcessRow process) => TryInspectAsync(process.Name, () =>
    {
        // By row, not by PID: Windows can give the PID of a process that just exited to another one.
        ShowProcess(process);
        return InspectInPlaceAsync(process, process, process.Pid, process.Name);
    });

    private Task InspectAsync(LiveConnectionRow connection) => CanInspect(connection)
        ? TryInspectAsync(connection.ProcessName, () => InspectInPlaceAsync(
            connection,
            FindOwner(connection, App.MonitorStore.Processes),
            connection.Pid,
            connection.ProcessName))
        : Task.CompletedTask;

    private void CopyName_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTarget is LiveProcessRow process) CopyToClipboard(process.Name);
    }

    private void CopyPid_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTarget is LiveProcessRow process) CopyToClipboard(process.Pid.ToString());
    }

    private static void CopyToClipboard(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            App.MainWindowInstance?.ShowToast(text, InfoBarSeverity.Informational, "Copied");
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.CopyToClipboard", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not copy the text. Try again.", InfoBarSeverity.Error, "Copy failed");
        }
    }

    // The table would take Enter as a move to the next row, so the page sees keys before it does.
    private async void ProcessesTableView_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (HubTable.HandleHeadingKey(ProcessesTableView, e) || HubTable.RowAt(e.OriginalSource)?.Content is not ProcessTableRow focused) return;

        int highlighted = IndexInTable(HighlightedProcess);
        var row = highlighted >= 0 ? _processRows[highlighted] : focused;
        switch (e.Key)
        {
            case VirtualKey.Enter when !e.KeyStatus.WasKeyDown:
                e.Handled = true;

                // The focus stays with a position when its process exits, so a row that is not highlighted is only highlighted.
                if (HighlightedProcess is { } process) await InspectAsync(process);
                else SelectProcess(focused.Process);
                break;
            case VirtualKey.Right or VirtualKey.Left when _showsTree && row.HasChildren && row.IsExpanded != (e.Key == VirtualKey.Right)
                && (HubTable.FocusedColumn(ProcessesTableView) ?? NameColumn) == NameColumn:
                e.Handled = true;
                Expand(row, e.Key == VirtualKey.Right);
                break;
        }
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
        var groups = ConnectionsTableView.GroupDescriptions;
        if (groupByState == groups.Count > 0) return;
        if (groupByState)
        {
            groups.Add(new GroupDescription(nameof(LiveConnectionRow.State)));
        }
        else
        {
            groups.Clear();
        }
    }

    private void FocusFilterBox_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var box = App.MonitorStore.ActiveSection == MonitorSection.Connections ? ConnectionFilterBox : ProcessFilterBox;
        args.Handled = box.Focus(FocusState.Keyboard);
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
        if (string.IsNullOrEmpty(query))
        {
            HubTable.Filter(ConnectionsTableView, null);
        }
        else
        {
            HubTable.Filter(ConnectionsTableView, obj =>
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
        if (HighlightedConnection is { } connection || IsControlDown())
        {
            SelectConnection(HighlightedConnection);
            return;
        }

        // Ctrl+click is the only way to clear the highlight. Otherwise the table dropped it: grouped, it rebuilds
        // all its rows on any change, and a filter can hide the row. The connection stays selected while it is listed.
        QueueConnectionRestore();
    }

    private static bool IsControlDown()
        => InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

    private void Connections_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isActive || !ConnectionsTableView.IsGrouped || FocusedRow(ConnectionsTableView) is null) return;

        // The rows are about to be rebuilt, and the focused one goes with them.
        _connectionFocusDropped = true;
        _connectionFocusColumn = HubTable.FocusedColumn(ConnectionsTableView);
        QueueConnectionRestore();
    }

    private void QueueConnectionRestore()
    {
        if (_connectionRestoreQueued) return;
        _connectionRestoreQueued = true;
        DispatcherQueue.TryEnqueue(RestoreConnection);
    }

    private void RestoreConnection()
    {
        _connectionRestoreQueued = false;
        bool refocus = _connectionFocusDropped;
        _connectionFocusDropped = false;

        int index = IndexInView(ConnectionsTableView, _selectedConnection);
        if (index < 0)
        {
            SelectConnection(HighlightedConnection);
            return;
        }
        if (ConnectionsTableView.SelectedIndex != index) HubTable.Select(ConnectionsTableView, index);

        if (refocus && IsInFront() && FocusedRow(ConnectionsTableView) is null
            && ConnectionsTableView.ContainerFromIndex(index) is TableViewRow row)
        {
            HubTable.Focus(row, _connectionFocusColumn);
        }
    }

    private void SelectConnection(LiveConnectionRow? connection)
    {
        _selectedConnection = connection;
        SelectedConnLabel.Text = DescribeSelection(connection);
        ConnInspectBtn.IsEnabled = connection is not null && CanInspect(connection);
    }

    private async void ConnectionsTableView_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        try
        {
            var (row, pointer) = await MenuRow(ConnectionsTableView, IndexInView(ConnectionsTableView, HighlightedConnection), args);
            if (row is not { Content: LiveConnectionRow connection }) return;
            SelectRow(row, connection);
            InspectConnectionItem.IsEnabled = CanInspect(connection);
            ShowRowMenu(ConnectionRowMenu, connection, row, pointer);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.ConnectionsTableView_ContextRequested", ex);
        }
    }

    private void SelectRow(TableViewRow row, LiveConnectionRow connection)
    {
        SelectConnection(connection);
        HubTable.Select(ConnectionsTableView, ConnectionsTableView.IndexFromContainer(row));
    }

    private async void ConnectionsTableView_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (HubTable.HandleHeadingKey(ConnectionsTableView, e)
            || e.Key != VirtualKey.Enter || e.KeyStatus.WasKeyDown
            || HubTable.RowAt(e.OriginalSource) is not { Content: LiveConnectionRow focused } row) return;
        e.Handled = true;
        if (HighlightedConnection is { } connection) await InspectAsync(connection);
        else SelectRow(row, focused);
    }

    private async void InspectSelectedConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedConnection is { } connection) await InspectAsync(connection);
    }

    private async void InspectConnection_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTarget is LiveConnectionRow connection) await InspectAsync(connection);
    }

    private void CopyRemoteAddress_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTarget is LiveConnectionRow connection) CopyToClipboard(connection.RemoteAddress);
    }

    private void CopyConnectionPid_Click(object sender, RoutedEventArgs e)
    {
        if (_menuTarget is LiveConnectionRow connection) CopyToClipboard(connection.Pid.ToString());
    }

    private async void PauseToggleButton_Click(object sender, RoutedEventArgs e)
    {
        bool pause = !App.MonitorStore.IsPaused;
        string failedTitle = pause ? "Monitoring not paused" : "Monitoring not resumed";
        string failed = $"SysHub could not {(pause ? "pause" : "resume")} monitoring. Try again.";
        try
        {
            bool ok = await App.MonitorStore.SetPausedAsync(pause);
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast(failed, InfoBarSeverity.Error, failedTitle);
            }
            SyncPauseButtonUi();
            RenderFromStore();
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.PauseToggleButton_Click", ex);
            App.MainWindowInstance?.ShowToast(failed, InfoBarSeverity.Error, failedTitle);
        }
    }

    private async void RefreshNow_Click(object sender, RoutedEventArgs e)
    {
        // The sample the user asked for goes into order as soon as it arrives.
        _resortedAt = 0;
        try
        {
            bool ok = await App.MonitorStore.RefreshOnceAsync();
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast("SysHub could not refresh Live Monitor. Try again.", InfoBarSeverity.Error, "Refresh failed");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.RefreshNow_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not refresh Live Monitor. Try again.", InfoBarSeverity.Error, "Refresh failed");
        }
    }

    private async void LaunchGuiToolButton_Click(object sender, RoutedEventArgs e)
    {
        bool isConnections = App.MonitorStore.ActiveSection == MonitorSection.Connections;
        string toolId = isConnections ? "Tcpview" : "procexp";
        string displayName = isConnections ? "TCPView" : "Process Explorer";
        string failedTitle = $"{displayName} did not start";
        try
        {
            var tool = App.Discovery.FindTool(toolId);
            if (tool is null)
            {
                SyncGuiLaunchButtonUi();
                App.MainWindowInstance?.ShowToast(
                    $"{displayName} is not in the Sysinternals folder that SysHub uses.",
                    InfoBarSeverity.Warning,
                    "Tool unavailable");
                return;
            }

            var res = await App.Launcher.LaunchToolAsync(tool);
            if (res.Success) return;
            bool userDeclined = res.ErrorCode == "uac_cancelled";
            App.MainWindowInstance?.ShowToast(res.Message, userDeclined ? InfoBarSeverity.Warning : InfoBarSeverity.Error, failedTitle);
        }
        catch (Exception ex)
        {
            App.LogUiError("LiveMonitorPage.LaunchGuiToolButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Something went wrong while SysHub started the tool.", InfoBarSeverity.Error, failedTitle);
        }
    }
}

public sealed partial class ProcessTableRow : INotifyPropertyChanged
{
    private const double IndentPerLevel = 16;

    private const double ChevronWidth = 22;

    private static readonly PropertyChangedEventArgs s_processChanged = new(nameof(Process));
    private static readonly PropertyChangedEventArgs s_indentChanged = new(nameof(Indent));
    private static readonly PropertyChangedEventArgs s_visibilityChanged = new(nameof(ExpanderVisibility));
    private static readonly PropertyChangedEventArgs s_glyphChanged = new(nameof(ExpanderGlyph));
    private static readonly PropertyChangedEventArgs s_nameChanged = new(nameof(ExpanderName));

    private TreeLine _line;
    private bool _inTree;

    internal ProcessTableRow(TreeLine line, bool inTree)
    {
        _line = line;
        _inTree = inTree;
    }

    public LiveProcessRow Process => _line.Process;
    public Thickness Indent => new(_line.Depth * IndentPerLevel + (_inTree && !_line.HasChildren ? ChevronWidth : 0), 0, 0, 0);
    public Visibility ExpanderVisibility => _line.HasChildren ? Visibility.Visible : Visibility.Collapsed;
    public string ExpanderGlyph => _line.IsExpanded ? "\uE70D" : "\uE76C";
    public string ExpanderName => $"{(_line.IsExpanded ? "Collapse" : "Expand")} {_line.Process.Name}";

    internal bool HasChildren => _line.HasChildren;
    internal bool IsExpanded => _line.IsExpanded;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Show(TreeLine line, bool inTree)
    {
        var was = _line;
        bool wasInTree = _inTree;
        _line = line;
        _inTree = inTree;

        bool otherProcess = !ReferenceEquals(was.Process, line.Process);
        if (otherProcess) Raise(s_processChanged);
        if (was.Depth != line.Depth || was.HasChildren != line.HasChildren || wasInTree != inTree) Raise(s_indentChanged);
        if (was.HasChildren != line.HasChildren) Raise(s_visibilityChanged);
        if (was.IsExpanded != line.IsExpanded) Raise(s_glyphChanged);
        if (otherProcess || was.IsExpanded != line.IsExpanded) Raise(s_nameChanged);
    }

    private void Raise(PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, args);
}

/// <summary>One bar of the top apps chart. It is updated in place so a focused bar keeps the focus.</summary>
public sealed partial class TopAppBar : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs s_everythingChanged = new(string.Empty);

    public string App { get; private set; } = string.Empty;
    public string Label { get; private set; } = string.Empty;
    public string Value { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public GridLength FilledWidth { get; private set; }
    public GridLength EmptyWidth { get; private set; }
    public double FillOpacity { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void Show(AppMemory app, ChartAxis axis, bool dimmed)
    {
        double share = axis.Share(app.PrivateMb);
        App = app.Name;
        Label = app.Label;
        Value = axis.FormatValue(app.PrivateMb);
        Description = $"{app.Name}, {FormatProcessCount(app.Instances)}, {Value} private memory";
        FilledWidth = new GridLength(share, GridUnitType.Star);
        EmptyWidth = new GridLength(1 - share, GridUnitType.Star);
        FillOpacity = dimmed ? 0.35 : 1;
        PropertyChanged?.Invoke(this, s_everythingChanged);
    }
}

/// <summary>Drag handle on the inspector's left edge. Its value is the inspector's width.</summary>
public sealed partial class InspectorSplitter : RangeBase
{
    private double _pressedX;
    private double _pressedValue;

    public InspectorSplitter()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new RangeBaseAutomationPeer(this);

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        if (!CapturePointer(e.Pointer)) return;
        _pressedX = e.GetCurrentPoint(null).Position.X;
        _pressedValue = Value;
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        if (PointerCaptures is not { Count: > 0 }) return;
        Value = _pressedValue + _pressedX - e.GetCurrentPoint(null).Position.X;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e) => ReleasePointerCapture(e.Pointer);

    protected override void OnPointerEntered(PointerRoutedEventArgs e)
        => VisualStateManager.GoToState(this, "PointerOver", useTransitions: false);

    protected override void OnPointerExited(PointerRoutedEventArgs e)
        => VisualStateManager.GoToState(this, "Normal", useTransitions: false);

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        double? next = e.Key switch
        {
            VirtualKey.Left => Value + SmallChange,
            VirtualKey.Right => Value - SmallChange,
            VirtualKey.Home => Minimum,
            VirtualKey.End => Maximum,
            _ => null
        };
        if (next is not double value) return;
        Value = value;
        e.Handled = true;
    }
}
