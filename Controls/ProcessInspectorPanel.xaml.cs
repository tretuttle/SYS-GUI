using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using WinUI.TableView;

namespace SysinternalsHub.Controls;

public sealed partial class ProcessInspectorPanel : UserControl
{
    private IReadOnlyDictionary<string, int>? _listedHandleTypes;
    private DrawnState? _drawn;
    private bool _dllRowsStale;
    private bool _handleRowsStale;
    private bool _syncingHandleTypes;
    private bool _isLoaded;
    private bool _dialogOpen;

    // E_ASYNC_OPERATION_NOT_STARTED, which ContentDialog.ShowAsync throws while another dialog is open.
    private const int AnotherDialogIsOpen = unchecked((int)0x80000019);
    private static readonly TimeSpan DialogRetryDelay = TimeSpan.FromMilliseconds(250);

    private static readonly Dictionary<ProcessInspectorNoticeAction, string> NoticeActionLabels = new()
    {
        [ProcessInspectorNoticeAction.RestartAsAdministrator] = "Restart as administrator",
        [ProcessInspectorNoticeAction.OpenSettings] = "Open Settings",
        [ProcessInspectorNoticeAction.Retry] = "Retry"
    };

    private sealed record TabParts(
        ProcessInspectorTab Tab,
        SelectorBarItem Item,
        FrameworkElement View,
        Func<ProcessInspectorService, bool> HasContent,
        string? LoadingText = null);
    private readonly TabParts[] _tabs;

    /// <param name="Stretching">Takes the room the other columns leave. It and the leading column are always shown.</param>
    /// <param name="Optional">The columns that hide when they do not fit, the last one first.</param>
    private sealed record TableColumns(TableViewColumn Stretching, TableViewColumn Leading, params TableViewColumn[] Optional)
    {
        public GridLength LeadingWidth { get; } = Leading.Width;
    }
    private readonly TableColumns _dllColumns;
    private readonly TableColumns _handleColumns;

    private const double ScrollBarLane = 12;

    // A table draws a 1 px border on each side of its columns.
    private const double TableBorders = 2;

    // At a fractional display scale WinUI rounds each column to device pixels, which can add up to more than the table has.
    private const double RoundingRoom = 2;

    /// <summary>
    /// Everything the drawer draws except the live metrics and the table rows. A telemetry tick leaves it equal, so a
    /// tick redraws only the metrics.
    /// </summary>
    private sealed record DrawnState(
        string ProcessName,
        ProcessInspectorState State,
        bool IsKillInFlight,
        bool IsProtectedProcess,
        bool CanKill,
        ProcessInspectorNotice? HeaderNotice,
        ProcessInspectorTab ActiveTab,
        ProcessInspectorTabState ActiveTabState,
        bool ActiveTabHasContent,
        ProcessInspectorNotice? TabNotice,
        string? ImagePath,
        ProcessCommandLine CommandLine,
        RunnerInspectSignatureDto? Signature,
        ProcessInspectorTabState SignatureState,
        RunnerInspectCliCommandsDto? CliCommands);

    public event EventHandler? CloseRequested;

    public ProcessInspectorPanel()
    {
        InitializeComponent();
        _tabs =
        [
            new(ProcessInspectorTab.Overview, OverviewTabItem, OverviewTabView, _ => true),
            new(ProcessInspectorTab.Dlls, DllsTabItem, DllsTabView,
                inspector => HasContent(inspector.DllsState, inspector.Dlls.Count), "Listing DLLs..."),
            new(ProcessInspectorTab.Handles, HandlesTabItem, HandlesTabView,
                inspector => HasContent(inspector.HandlesState, inspector.Handles.Count), "Listing open handles. This can take a minute.")
        ];
        _dllColumns = new(DllPathColumn, DllModuleColumn, DllSizeColumn, DllBaseColumn);
        _handleColumns = new(HandleNameColumn, HandleTypeColumn, HandleAccessColumn, HandleValueColumn);
    }

    private void ProcessInspectorPanel_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        if (App.Inspector is { } inspector) Attach(inspector);
    }

    private void ProcessInspectorPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        if (App.Inspector is { } inspector) Detach(inspector);
        DetachTableSources();
    }

    private void Attach(ProcessInspectorService inspector)
    {
        Detach(inspector);
        inspector.StateChanged += Inspector_StateChanged;
        inspector.Dlls.CollectionChanged += Dlls_CollectionChanged;
        inspector.Handles.CollectionChanged += Handles_CollectionChanged;

        // The service may have changed while the panel was not listening.
        _drawn = null;
        _dllRowsStale = true;
        _handleRowsStale = true;
        RenderFromService();
    }

    private void Detach(ProcessInspectorService inspector)
    {
        inspector.StateChanged -= Inspector_StateChanged;
        inspector.Dlls.CollectionChanged -= Dlls_CollectionChanged;
        inspector.Handles.CollectionChanged -= Handles_CollectionChanged;
    }

    public void HandleHostNavigatedTo()
    {
        if (App.Inspector is not { } inspector) return;
        inspector.OnHostLoaded();
        if (_isLoaded) Attach(inspector);
    }

    public void HandleHostNavigatedFrom()
    {
        App.Inspector?.OnHostUnloaded();
        DetachTableSources();
        ResetLocalFilterState();
    }

    public Task InspectProcessAsync(LiveProcessRow row)
        => InspectAsync(inspector => inspector.InspectAsync(row));

    public Task InspectProcessAsync(int pid, uint generation, string processName)
        => InspectAsync(inspector => inspector.InspectAsync(pid, generation, processName));

    private async Task InspectAsync(Func<ProcessInspectorService, Task> inspect)
    {
        if (App.Inspector is not { } inspector) return;
        bool opening = inspector.State == ProcessInspectorState.Closed;
        inspector.OnHostLoaded();
        var load = inspect(inspector);
        ResetLocalFilterState();
        if (opening)
        {
            // The host makes the drawer visible just before this call, and an element without layout refuses focus.
            UpdateLayout();
            OverviewTabItem.Focus(FocusState.Programmatic);
        }
        await load;
    }

    public void CloseInspector()
    {
        App.Inspector?.Close();
        DetachTableSources();
        ResetLocalFilterState();
    }

    private void ResetLocalFilterState()
    {
        DllFilterBox.Text = string.Empty;
        HandleFilterBox.Text = string.Empty;
        if (HandleTypeComboBox.Items.Count > 0) HandleTypeComboBox.SelectedIndex = 0;
    }

    private void DetachTableSources()
    {
        DllsTableView.ItemsSource = null;
        HandlesTableView.ItemsSource = null;
    }

    private static void Bind<TRow>(TableView table, ObservableCollection<TRow> rows)
    {
        if (!ReferenceEquals(table.ItemsSource, rows)) table.ItemsSource = rows;
    }

    private void Dlls_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => _dllRowsStale = true;

    private void Handles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => _handleRowsStale = true;

    private void Inspector_StateChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            RenderFromService();
            return;
        }

        DispatcherQueue.TryEnqueue(RenderFromService);
    }

    private TabParts PartsOf(ProcessInspectorTab tab) => _tabs.First(parts => parts.Tab == tab);

    private void ShowActiveTab(DrawnState state)
    {
        foreach (var tab in _tabs)
        {
            bool isActive = tab.Tab == state.ActiveTab;
            if (isActive) InspectorTabs.SelectedItem = tab.Item;
            SetVisible(tab.View, isActive && state.ActiveTabHasContent);
        }
    }

    private bool HoldsFocus(UIElement element)
    {
        var node = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (node is not null && node != element) node = VisualTreeHelper.GetParent(node);
        return node is not null;
    }

    // When the element with the focus is disabled or hidden, WinUI gives the focus to another part of the window.
    // SetEnabled and SetVisible move it within the drawer first, so that a keyboard user keeps their place there.
    private void MoveFocusOutOf(UIElement element)
    {
        if (HoldsFocus(element)) FocusLastingControl(leaving: element);
    }

    private void FocusLastingControl(UIElement? leaving = null)
    {
        // The selected tab comes first, because a second press of Enter would close the drawer from the Close button.
        bool tabsStay = InspectorTabs.IsEnabled && leaving != InspectorTabs;
        if (tabsStay && InspectorTabs.SelectedItem?.Focus(FocusState.Programmatic) == true) return;
        CloseInspectorBtn.Focus(FocusState.Programmatic);
    }

    private void SetEnabled(Control control, bool isEnabled)
    {
        if (!isEnabled) MoveFocusOutOf(control);
        control.IsEnabled = isEnabled;
    }

    private void SetVisible(UIElement element, bool isVisible)
    {
        if (!isVisible) MoveFocusOutOf(element);
        element.Visibility = isVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    // Rows already read stay on screen while a refresh runs, and after it fails or is cancelled.
    private static bool HasContent(ProcessInspectorTabState state, int rows)
        => rows > 0 || state is ProcessInspectorTabState.Ready or ProcessInspectorTabState.TruncatedReady;

    private void RenderFromService()
    {
        if (App.Inspector is not { } inspector) return;

        if (inspector.State == ProcessInspectorState.Closed)
        {
            DetachTableSources();
            return;
        }

        RenderMetrics(inspector);
        var state = ReadState(inspector);
        if (state != _drawn)
        {
            RenderState(state);
            _drawn = state;
        }
        if (_dllRowsStale) RenderDllRows(inspector);
        if (_handleRowsStale) RenderHandleRows(inspector);
    }

    private DrawnState ReadState(ProcessInspectorService inspector)
    {
        var activeTab = PartsOf(inspector.ActiveTab);
        return new DrawnState(
            string.IsNullOrWhiteSpace(inspector.TargetProcessName) ? $"PID {inspector.TargetPid}" : inspector.TargetProcessName,
            inspector.State,
            inspector.IsKillInFlight,
            inspector.IsProtectedProcess,
            inspector.CanKill,
            inspector.HeaderNotice,
            activeTab.Tab,
            inspector.GetTabState(activeTab.Tab),
            activeTab.HasContent(inspector),
            inspector.GetNotice(activeTab.Tab),
            inspector.ImagePath,
            inspector.CommandLineInfo,
            inspector.Signature,
            inspector.SignatureState,
            inspector.CliCommands);
    }

    private void RenderState(DrawnState state)
    {
        ProcessNameText.Text = state.ProcessName;
        ToolTipService.SetToolTip(ProcessNameText, state.ProcessName);
        ShowActiveTab(state);
        RenderStateBadge(state);
        ShowNotice(HeaderNoticeBar, HeaderNoticeButton, state.HeaderNotice);
        // The messages of a repeated notice differ only in what SysHub was trying to do.
        bool repeatsHeader = state.TabNotice?.Title == state.HeaderNotice?.Title && state.TabNotice?.Action == state.HeaderNotice?.Action;
        var tabNotice = repeatsHeader ? null : state.TabNotice;
        bool isOverview = state.ActiveTab == ProcessInspectorTab.Overview;
        ShowNotice(TabNoticeBar, TabNoticeButton, isOverview ? null : tabNotice);
        RenderTabLoading(state);
        RenderAvailableActions(state);
        RenderOverviewSection(state);
        // The notice of a finished check is the verdict, and the card itself states that.
        bool isVerdict = state.SignatureState == ProcessInspectorTabState.Ready;
        RenderSignatureCard(state, isOverview && !isVerdict ? tabNotice : null);
        RenderCliCommandMenu(state.CliCommands);
    }

    private void RenderMetrics(ProcessInspectorService inspector)
    {
        SetLine(NotWatchingText, inspector.NotWatchingText ?? string.Empty);
        string pid = $"PID {inspector.TargetPid}";
        if (inspector.LiveRow is not { } live)
        {
            SetLine(ProcessMetaText, pid);
            SetLine(OverviewMetricsText);
            return;
        }

        SetLine(ProcessMetaText, pid, $"{live.PrivateText} private", $"{live.Threads} threads", $"{live.Handles} handles");
        SetLine(
            OverviewMetricsText,
            live.ParentPid is int parentPid ? $"Parent PID {parentPid}" : "Root process",
            $"CPU {live.CpuText}",
            $"Working set {live.WorkingSetText}",
            $"CPU time {live.CpuTime}");
    }

    private void RenderStateBadge(DrawnState state)
    {
        var (label, severity) = state switch
        {
            { IsKillInFlight: true } => ("Ending...", ProcessInspectorNoticeSeverity.Informational),
            { State: ProcessInspectorState.Loading } => ("Loading", ProcessInspectorNoticeSeverity.Informational),
            { HeaderNotice: { } notice } => (notice.Title, notice.Severity),
            { IsProtectedProcess: true } => ("Protected", ProcessInspectorNoticeSeverity.Informational),
            _ => (string.Empty, ProcessInspectorNoticeSeverity.Informational)
        };
        StateBadgeText.Text = label;
        StateBadgeBorder.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        VisualStateManager.GoToState(this, $"Badge{severity}", false);
    }

    private void RenderAvailableActions(DrawnState state)
    {
        SetEnabled(InspectorTabs, !state.IsKillInFlight);
        SetEnabled(RefreshInspectorBtn, !state.IsKillInFlight
            && state.State is not (ProcessInspectorState.Loading or ProcessInspectorState.Exited));
        SetEnabled(EndProcessButton, state.CanKill);
        SetEnabled(EndTreeButton, state.CanKill);
        ProtectedNoticeText.Visibility = state.IsProtectedProcess ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderOverviewSection(DrawnState state)
    {
        string imagePath = string.IsNullOrWhiteSpace(state.ImagePath) ? "—" : state.ImagePath;
        // A zero-width space lets a line end after each backslash. Selecting the text would copy those spaces into a
        // path that then opens nothing, so only the copy button gives out the path.
        ImagePathText.Text = imagePath.Replace("\\", "\\\u200B");
        AutomationProperties.SetName(ImagePathText, imagePath);
        SetEnabled(CopyImagePathBtn, !string.IsNullOrWhiteSpace(state.ImagePath));

        var (commandLine, unavailableReason) = state.CommandLine;
        CommandLineText.Text = commandLine ?? string.Empty;
        CommandLineReasonText.Text = unavailableReason ?? string.Empty;
        SetVisible(CommandLineView, commandLine is not null);
        SetVisible(CopyCommandLineBtn, commandLine is not null);
        CommandLineReasonText.Visibility = commandLine is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderCliCommandMenu(RunnerInspectCliCommandsDto? cli)
    {
        CopySigcheckCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Signature);
        CopyDllsCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Dlls);
        CopyHandlesCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Handles);
        CopyKillCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Kill);
        SetEnabled(CopyCliButton, cli is not null);
    }

    private void ShowNotice(InfoBar bar, Button button, ProcessInspectorNotice? notice)
    {
        if (notice is null)
        {
            // Closing the bar hides its button too.
            MoveFocusOutOf(bar);
            bar.IsOpen = false;
            bar.Visibility = Visibility.Collapsed;
            return;
        }

        bool isNewText = (notice.Title, notice.Message) != (bar.Title, bar.Message);
        bar.Severity = notice.Severity switch
        {
            ProcessInspectorNoticeSeverity.Warning => InfoBarSeverity.Warning,
            ProcessInspectorNoticeSeverity.Error => InfoBarSeverity.Error,
            _ => InfoBarSeverity.Informational
        };
        bar.Title = notice.Title;
        bar.Message = notice.Message;
        SetVisible(button, notice.Action is not null);
        if (notice.Action is { } action) button.Content = NoticeActionLabels[action];

        if (!bar.IsOpen)
        {
            // A bar announces itself as it opens, and WinUI announces nothing for a collapsed element.
            bar.Visibility = Visibility.Visible;
            bar.IsOpen = true;
        }
        else if (isNewText)
        {
            // Closing the bar and opening it again would make a screen reader say that it was dismissed.
            FrameworkElementAutomationPeer.CreatePeerForElement(bar)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other,
                AutomationNotificationProcessing.All,
                $"{notice.Title}. {notice.Message}",
                "ProcessInspectorNotice");
        }
    }

    private void RenderTabLoading(DrawnState state)
    {
        string? loadingText = state.ActiveTabState == ProcessInspectorTabState.Loading
            ? PartsOf(state.ActiveTab).LoadingText
            : null;
        SetVisible(TabLoadingStrip, loadingText is not null);
        TabProgressRing.IsActive = loadingText is not null;
        TabLoadingText.Text = loadingText ?? string.Empty;
    }

    private void RenderSignatureCard(DrawnState state, ProcessInspectorNotice? notice)
    {
        var sig = state.Signature;
        bool isChecking = state.SignatureState == ProcessInspectorTabState.Loading;
        // The card shows before its notice opens, because a notice inside a hidden card is not announced.
        SetVisible(SignatureCard, sig is not null || isChecking || notice is not null);
        ShowNotice(SignatureNoticeBar, SignatureNoticeButton, notice);
        SigCheckingText.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
        SigCheckingText.Text = sig is null ? "Checking the signature..." : "Checking the signature again...";
        var icon = ProcessInspectorNotices.IconFor(sig);
        SigNeutralIcon.Visibility = icon == ProcessSignatureIcon.Neutral ? Visibility.Visible : Visibility.Collapsed;
        SigVerifiedIcon.Visibility = icon == ProcessSignatureIcon.Verified ? Visibility.Visible : Visibility.Collapsed;
        SigUnsignedIcon.Visibility = icon == ProcessSignatureIcon.Unsigned ? Visibility.Visible : Visibility.Collapsed;
        SigNotConfirmedIcon.Visibility = icon == ProcessSignatureIcon.NotConfirmed ? Visibility.Visible : Visibility.Collapsed;
        SigDetailsPanel.Visibility = sig is null ? Visibility.Collapsed : Visibility.Visible;
        var problem = sig is null ? null : DescribeProblem(sig);
        SetLine(SigReasonText, problem?.Message ?? string.Empty);
        SigHeaderText.Text = sig is null ? "Digital signature" : problem?.Title ?? "Signature verified";
        if (sig is null) return;

        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Once(string? value) => !string.IsNullOrWhiteSpace(value) && shown.Add(value.Trim()) ? value.Trim() : string.Empty;

        string version = Once(sig.FileVersion ?? sig.ProductVersion);
        string date = Once(sig.Date);
        SetLine(SigPublisherText, ProcessInspectorNotices.DescribePublisher(sig));
        SetLine(SigDescriptionText, Once(sig.Description));
        SetLine(SigVersionText, Once(sig.Product), version.Length > 0 ? $"v{version}" : string.Empty);
        SetLine(SigDateMachineText, date.Length > 0 ? $"{(sig.Verdict == ProcessSignatureVerdict.Signed ? "Signed" : "Built")} {date}" : string.Empty, Once(sig.MachineType));
    }

    // The service words a verdict only while its check is the latest one. The card also shows it during and after a newer check.
    private static ProcessInspectorNotice? DescribeProblem(RunnerInspectSignatureDto signature)
        => ProcessInspectorNotices.For(new ProcessInspectorFacts(
            ProcessInspectorState.Ready,
            ProcessInspectorTab.Overview,
            ProcessInspectorTabState.Ready,
            ProcessInspectRestriction.None,
            IsElevated: false,
            ErrorCode: null,
            signature));

    private static void SetLine(TextBlock line, params string[] parts)
    {
        line.Text = string.Join(" • ", parts.Where(p => p.Length > 0));
        line.Visibility = line.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderDllRows(ProcessInspectorService inspector)
    {
        _dllRowsStale = false;
        Bind(DllsTableView, inspector.Dlls);
        int total = inspector.Dlls.Count;
        int matches = ApplyDllFilter(inspector.Dlls);
        DllsTabItem.Text = total > 0 ? $"DLLs ({inspector.DllsTotalCount})" : "DLLs";
        DllCountText.Text = matches == total ? $"{total:N0} DLLs" : $"{matches:N0} of {total:N0} match";
        ShowRowsOrMessage(DllsTableView, DllsEmptyText, matches, total, "No DLLs were reported for this process.");
    }

    private void RenderHandleRows(ProcessInspectorService inspector)
    {
        _handleRowsStale = false;
        Bind(HandlesTableView, inspector.Handles);
        ListHandleTypes(inspector.HandleTypeCounts);
        int total = inspector.Handles.Count;
        int matches = ApplyHandleFilter(inspector.Handles);
        HandlesTabItem.Text = total == 0 ? "Handles"
            : inspector.HandlesTruncated ? $"Handles ({inspector.HandlesReturnedCount}+)"
            : $"Handles ({inspector.HandlesTotalCount})";
        string loaded = inspector.HandlesTruncated
            ? $"First {total:N0} of {inspector.HandlesTotalCount:N0} handles"
            : $"{total:N0} handles";
        HandleCountText.Text = matches == total ? loaded : $"{matches:N0} of {total:N0} match • {loaded}";
        ShowRowsOrMessage(HandlesTableView, HandlesEmptyText, matches, total, "No open handles were reported for this process.");
        // The strip stays when a filter has no matches, so that typing in the filter box does not move the layout.
        SetVisible(HandleDetailStrip, total > 0);
        RenderHandleDetail();
    }

    private void ShowRowsOrMessage(TableView table, TextBlock message, int matches, int total, string noRows)
    {
        SetVisible(table, matches > 0);
        message.Visibility = matches > 0 ? Visibility.Collapsed : Visibility.Visible;
        message.Text = total == 0 ? noRows : $"0 of {total:N0} match";
    }

    private void RenderHandleDetail()
    {
        var row = HandlesTableView.SelectedItem as RunnerInspectHandleRowDto;
        string name = row?.Name.Trim() ?? string.Empty;
        HandleDetailText.Text = name;
        HandleHintText.Text = row is null ? "Select a handle to see its full name."
            : name.Length == 0 ? "This handle has no name."
            : string.Empty;
        SetEnabled(CopyHandleNameBtn, name.Length > 0);
    }

    private string SelectedHandleType => (HandleTypeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

    private void ListHandleTypes(IReadOnlyDictionary<string, int> counts)
    {
        // Every load brings a new dictionary, and typing in the filter box brings none.
        if (ReferenceEquals(counts, _listedHandleTypes)) return;
        _listedHandleTypes = counts;

        string selected = SelectedHandleType;
        _syncingHandleTypes = true;
        try
        {
            HandleTypeComboBox.Items.Clear();
            HandleTypeComboBox.Items.Add(new ComboBoxItem { Content = "All types", Tag = string.Empty });
            HandleTypeComboBox.SelectedIndex = 0;
            foreach (var (type, count) in counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                var item = new ComboBoxItem { Content = $"{type} ({count})", Tag = type };
                HandleTypeComboBox.Items.Add(item);
                if (string.Equals(selected, type, StringComparison.OrdinalIgnoreCase)) HandleTypeComboBox.SelectedItem = item;
            }
        }
        finally
        {
            _syncingHandleTypes = false;
        }
    }

    private int ApplyDllFilter(IReadOnlyCollection<RunnerInspectDllRowDto> rows)
    {
        string q = DllFilterBox.Text.Trim();
        if (q.Length == 0)
        {
            HubTable.Filter(DllsTableView, null);
            return rows.Count;
        }

        bool Matches(RunnerInspectDllRowDto row) =>
            row.Path.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            row.BaseAddress.Contains(q, StringComparison.OrdinalIgnoreCase);

        HubTable.Filter(DllsTableView, obj => obj is RunnerInspectDllRowDto row && Matches(row));
        return rows.Count(Matches);
    }

    private int ApplyHandleFilter(IReadOnlyCollection<RunnerInspectHandleRowDto> rows)
    {
        string q = HandleFilterBox.Text.Trim();
        string typeFilter = SelectedHandleType;
        if (q.Length == 0 && typeFilter.Length == 0)
        {
            HubTable.Filter(HandlesTableView, null);
            return rows.Count;
        }

        bool Matches(RunnerInspectHandleRowDto row) =>
            (typeFilter.Length == 0 || row.Type.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)) &&
            (row.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             row.Type.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             row.Handle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             row.Access.Contains(q, StringComparison.OrdinalIgnoreCase));

        HubTable.Filter(HandlesTableView, obj => obj is RunnerInspectHandleRowDto row && Matches(row));
        return rows.Count(Matches);
    }

    private async void InspectorTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (App.Inspector is not { } inspector) return;
        var selected = _tabs.FirstOrDefault(tab => tab.Item == sender.SelectedItem);
        if (selected is null)
        {
            // Ctrl+click or Ctrl+Space on the selected tab clears it. The control is still clearing it here, so put it back afterwards.
            DispatcherQueue.TryEnqueue(() => InspectorTabs.SelectedItem = PartsOf(inspector.ActiveTab).Item);
            return;
        }

        selected.Item.StartBringIntoView();

        // Drawing the service's own tab also raises this event.
        if (selected.Tab == inspector.ActiveTab) return;
        try
        {
            await inspector.SelectTabAsync(selected.Tab);
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.InspectorTabs_SelectionChanged", ex);
        }
    }

    private void TabStrip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The scroll bar lies over its content, so it gets a lane under the tabs.
        InspectorTabs.Margin = new Thickness(0, 0, 0, TabStrip.ScrollableWidth > 0 ? ScrollBarLane : 0);
        InspectorTabs.SelectedItem?.StartBringIntoView();
    }

    private void InspectorTabs_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        int selected = Array.FindIndex(_tabs, tab => tab.Item == InspectorTabs.SelectedItem);
        int? target = e.Key switch
        {
            VirtualKey.Left => selected - 1,
            VirtualKey.Right => selected + 1,
            VirtualKey.Home => 0,
            VirtualKey.End => _tabs.Length - 1,
            _ => null
        };
        if (target is not int index || e.KeyStatus.IsMenuKeyDown) return;

        // SelectorBar steps from the last item that had keyboard focus, which is not always the selected one.
        e.Handled = true;
        var next = _tabs[Math.Clamp(index, 0, _tabs.Length - 1)].Item;
        InspectorTabs.SelectedItem = next;
        next.Focus(FocusState.Keyboard);
    }

    private async void RefreshInspectorBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.Inspector is not { } inspector) return;
        try
        {
            await inspector.RefreshAsync();
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.RefreshInspectorBtn_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not refresh the process. Try again.", InfoBarSeverity.Error, "Refresh failed");
        }
    }

    private void CloseInspectorBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseInspector();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Visibility != Visibility.Visible || _dialogOpen) return;

        // The accelerator is window-wide, so this also sees Escape from text boxes outside the drawer.
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox box)
        {
            if (box != DllFilterBox && box != HandleFilterBox) return;
            if (box.Text.Length > 0)
            {
                box.Text = string.Empty;
                args.Handled = true;
                return;
            }
        }

        args.Handled = true;
        CloseInspector();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void DllFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _dllRowsStale = true;
        RenderFromService();
    }

    private void HandleFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _handleRowsStale = true;
        RenderFromService();
    }

    private void HandlesTableView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => RenderHandleDetail();

    private void HandleTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHandleTypes) return;
        _handleRowsStale = true;
        RenderFromService();
    }

    private async void NoticeButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.Inspector is not { } inspector) return;
        var notice = (Button)sender == HeaderNoticeButton ? inspector.HeaderNotice : inspector.GetNotice(inspector.ActiveTab);
        try
        {
            switch (notice?.Action)
            {
                case ProcessInspectorNoticeAction.RestartAsAdministrator:
                    await RestartAsAdministratorAsync();
                    break;

                case ProcessInspectorNoticeAction.OpenSettings:
                    App.MainWindowInstance?.NavigateToTag("settings");
                    break;

                case ProcessInspectorNoticeAction.Retry:
                    await inspector.RefreshAsync();
                    break;
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.NoticeButton_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not do that. Try again.", InfoBarSeverity.Error, "Something went wrong");
        }
    }

    private async Task RestartAsAdministratorAsync()
    {
        ElevatedRestartResult result;
        // A second click while the Windows prompt is open would ask again.
        SetNoticeButtonsEnabled(false);
        try
        {
            result = await App.Launcher.RestartAsAdministratorAsync();
        }
        finally
        {
            SetNoticeButtonsEnabled(true);
        }

        if (result.Outcome is ElevatedRestartOutcome.Started or ElevatedRestartOutcome.Declined)
        {
            App.MainWindowInstance?.ShowToast(result.Message, InfoBarSeverity.Informational);
            return;
        }

        // A refusal says what to do instead, and a toast closes before anyone can read that much.
        await ShowMessageAsync("SysHub did not restart", result.Message);
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        while (XamlRoot is not null)
        {
            var closed = await ShowDialogAsync(new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "Close"
            });
            if (closed is not null) return;

            // Nothing reports when a dialog elsewhere in the window closes, so a blocked message tries again until it is shown.
            await Task.Delay(DialogRetryDelay);
        }

        // The user left Live Monitor, and a dialog needs the page.
        App.MainWindowInstance?.ShowToast(message, InfoBarSeverity.Error, title);
    }

    private void SetNoticeButtonsEnabled(bool isEnabled)
    {
        foreach (var button in new[] { HeaderNoticeButton, TabNoticeButton, SignatureNoticeButton }) SetEnabled(button, isEnabled);
    }

    /// <summary>Shows a dialog, or returns null when another one is open. WinUI allows one dialog per window.</summary>
    private async Task<ContentDialogResult?> ShowDialogAsync(ContentDialog dialog)
    {
        if (_dialogOpen) return null;
        bool hadFocus = HoldsFocus(this);
        dialog.XamlRoot = XamlRoot;
        // A dialog opens outside the page, so it does not inherit the theme chosen in Settings.
        dialog.RequestedTheme = ActualTheme;
        _dialogOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex.HResult == AnotherDialogIsOpen)
        {
            return null;
        }
        finally
        {
            _dialogOpen = false;
            // A dialog can't give the focus back to a control that was disabled meanwhile, such as End after the process exited.
            if (hadFocus && !HoldsFocus(this)) FocusLastingControl();
        }
    }

    private void ContentArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // A table needs a fixed height inside the scroller. Without one it would lay out all of its rows at once.
        double height = Math.Max(0, ContentScroller.ActualHeight - NoticeArea.ActualHeight);
        DllsTabView.Height = height;
        HandlesTabView.Height = height;
    }

    private void EndButtons_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double pairWidth = EndProcessButton.ActualWidth + EndButtons.Spacing + EndTreeButton.ActualWidth;
        EndButtons.Orientation = pairWidth <= FooterArea.ActualWidth ? Orientation.Horizontal : Orientation.Vertical;
    }

    private void CancelTabLoadBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.Inspector is { } inspector) inspector.CancelTabLoad(inspector.ActiveTab);
    }

    private void CopyImagePathBtn_Click(object sender, RoutedEventArgs e)
    {
        var path = App.Inspector?.ImagePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            CopyTextToClipboard(path, "Copied executable path.");
        }
    }

    private void CopyCommandLineBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.Inspector?.CommandLineInfo.Text is { } commandLine) CopyTextToClipboard(commandLine, "Copied the command line.");
    }

    private void DllsTableView_SizeChanged(object sender, SizeChangedEventArgs e)
        => FitColumns(e, _dllColumns);

    private void HandlesTableView_SizeChanged(object sender, SizeChangedEventArgs e)
        => FitColumns(e, _handleColumns);

    private static void FitColumns(SizeChangedEventArgs e, TableColumns columns)
    {
        // The user can drag a column into the rounding room, so a table that did not get narrower keeps what it shows.
        bool mustFit = e.PreviousSize.Width == 0 || e.NewSize.Width < e.PreviousSize.Width;
        double room = e.NewSize.Width - TableBorders - RoundingRoom - columns.Stretching.MinWidth.GetValueOrDefault();
        if (mustFit && columns.Leading.Width.Value > room) columns.Leading.Width = columns.LeadingWidth;
        room -= columns.Leading.Width.Value;
        foreach (var column in columns.Optional)
        {
            room -= column.Width.Value;
            if (room >= 0) column.Visibility = Visibility.Visible;
            else if (mustFit) column.Visibility = Visibility.Collapsed;
        }
    }

    private void TableView_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var table = (TableView)sender;
        if (HubTable.RowAt(args.OriginalSource) is not { } row) return;

        args.Handled = true;
        HubTable.Select(table, table.IndexFromContainer(row));
        var options = new FlyoutShowOptions();
        if (args.TryGetPosition(row, out var point)) options.Position = point;
        FlyoutBase.GetAttachedFlyout(table).ShowAt(row, options);
    }

    private void TableView_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        => HubTable.HandleHeadingKey((TableView)sender, e);

    private static readonly Dictionary<string, Func<RunnerInspectDllRowDto, string>> DllCopyFormats = new()
    {
        ["path"] = r => r.Path,
        ["module"] = r => r.FileName,
        ["base"] = r => r.BaseAddress,
        ["row"] = r => string.Join('\t', r.FileName, r.SizeText, r.BaseAddress, r.Path)
    };

    private static readonly Dictionary<string, Func<RunnerInspectHandleRowDto, string>> HandleCopyFormats = new()
    {
        ["name"] = r => r.Name,
        ["handle"] = r => r.Handle,
        ["access"] = r => r.Access,
        ["row"] = r => string.Join('\t', r.Type, r.Access, r.Handle, r.Name)
    };

    private void CopyDllItem_Click(object sender, RoutedEventArgs e)
        => CopyRowField(sender, DllsTableView.SelectedItem, DllCopyFormats);

    private void CopyHandleItem_Click(object sender, RoutedEventArgs e)
        => CopyRowField(sender, HandlesTableView.SelectedItem, HandleCopyFormats);

    private static void CopyRowField<TRow>(object sender, object? selected, Dictionary<string, Func<TRow, string>> formats)
    {
        if (sender is not FrameworkElement { Tag: string field } || selected is not TRow row) return;
        string text = formats[field](row);
        if (text.Length == 0)
        {
            App.MainWindowInstance?.ShowToast("This row has no value to copy there.", InfoBarSeverity.Informational);
            return;
        }
        CopyTextToClipboard(text, "Copied to the clipboard.");
    }

    private void CopyCliItem_Click(object sender, RoutedEventArgs e)
    {
        var cli = App.Inspector?.CliCommands;
        if (cli is null || sender is not FrameworkElement { Tag: string kind }) return;

        string? cmd = kind switch
        {
            "signature" => cli.Signature,
            "dlls" => cli.Dlls,
            "handles" => cli.Handles,
            "kill" => cli.Kill,
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(cmd))
        {
            CopyTextToClipboard(cmd, "Copied Sysinternals CLI command to clipboard.");
        }
        else
        {
            App.MainWindowInstance?.ShowToast("That command is not available yet.", InfoBarSeverity.Informational);
        }
    }

    private async void EndProcessButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ConfirmAndKillAsync(killTree: false);
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.EndProcessButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Something went wrong while SysHub ended the process.", InfoBarSeverity.Error, "Could not end the process");
        }
    }

    private async void EndTreeButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ConfirmAndKillAsync(killTree: true);
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.EndTreeButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Something went wrong while SysHub ended the process tree.", InfoBarSeverity.Error, "Could not end the process tree");
        }
    }

    private async Task ConfirmAndKillAsync(bool killTree)
    {
        var inspector = App.Inspector;
        if (inspector is null || !inspector.CanKill || inspector.TargetPid is not int pid || _dialogOpen || XamlRoot is null)
        {
            return;
        }

        string target = Describe(inspector.TargetProcessName, pid);
        var (body, isRefused) = killTree
            ? inspector.DescribeEndTree()
            : new EndTreeConfirmation("This process will close. Unsaved data will be lost.", IsRefused: false);
        string title = isRefused ? $"SysHub won't end {target} and its child processes"
            : killTree ? $"End {target} and its child processes?"
            : $"End {target}?";
        var result = await ShowDialogAsync(new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = isRefused ? string.Empty : killTree ? "End tree" : "End process",
            CloseButtonText = isRefused ? "Close" : "Cancel",
            DefaultButton = ContentDialogButton.Close
        });
        if (result is null)
        {
            App.MainWindowInstance?.ShowToast(
                "Another SysHub dialog is open. Close it, then try again.", InfoBarSeverity.Warning, "Nothing was ended");
            return;
        }
        if (result != ContentDialogResult.Primary) return;

        var res = await inspector.KillTargetAsync(killTree, confirmed: true);
        var (outcome, severity) = DescribeEndResult(res, killTree);
        App.MainWindowInstance?.ShowToast(res.Message, severity, outcome);
    }

    // A refused tree can have ended part of itself, so only a result that came before the request says that nothing was ended.
    private static (string Title, InfoBarSeverity Severity) DescribeEndResult(LaunchResult result, bool killTree) => result switch
    {
        { Success: true } => (killTree ? "Process tree ended" : "Process ended", InfoBarSeverity.Success),
        { ErrorCode: "process_exited" or "exited" or "pid_reused" } => ("Process already exited", InfoBarSeverity.Informational),
        { ErrorCode: "not_confirmed" } => ("Nothing was ended", InfoBarSeverity.Warning),
        { ErrorCode: "disconnected" } => ("Result unknown", InfoBarSeverity.Warning),
        { ErrorCode: "tree_incomplete" } => ("Process tree not fully ended", InfoBarSeverity.Warning),
        _ => (killTree ? "Could not end the process tree" : "Could not end the process", InfoBarSeverity.Error)
    };

    private static string Describe(string processName, int pid)
        => string.IsNullOrWhiteSpace(processName) ? $"PID {pid}" : $"{processName} (PID {pid})";

    private static void CopyTextToClipboard(string text, string toast)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            App.MainWindowInstance?.ShowToast(toast, InfoBarSeverity.Informational, "Copied");
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.CopyTextToClipboard", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not copy the text. Try again.", InfoBarSeverity.Error, "Copy failed");
        }
    }
}
