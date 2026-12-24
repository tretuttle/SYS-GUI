using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Tabular;
using Microsoft.UI.Xaml.Input;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;

namespace SysinternalsHub.Controls;

public sealed partial class ProcessInspectorPanel : UserControl
{
    private TableViewSource? _dllTableSource;
    private TableViewSource? _handleTableSource;
    private string _activeTab = "overview";
    private string _selectedHandleType = string.Empty;
    private string _lastHandleTypeCountsKey = string.Empty;
    private ulong _lastRenderedSessionId;
    private bool _syncingTabs;
    private bool _syncingHandleTypes;
    private bool _isLoaded;
    private bool _confirmDialogOpen;

    public event EventHandler? CloseRequested;

    public ProcessInspectorPanel()
    {
        InitializeComponent();
    }

    private void ProcessInspectorPanel_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        var inspector = App.Inspector;
        if (inspector is null) return;

        inspector.StateChanged -= Inspector_StateChanged;
        inspector.StateChanged += Inspector_StateChanged;

        SelectTabUi(_activeTab);
        RenderFromService();
    }

    private void ProcessInspectorPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        if (App.Inspector is not null)
        {
            App.Inspector.StateChanged -= Inspector_StateChanged;
        }
        DetachTableSources();
    }

    public void HandleHostNavigatedTo()
    {
        App.Inspector?.OnHostLoaded();
        if (_isLoaded && App.Inspector is not null)
        {
            App.Inspector.StateChanged -= Inspector_StateChanged;
            App.Inspector.StateChanged += Inspector_StateChanged;
            RenderFromService();
        }
    }

    public void HandleHostNavigatedFrom()
    {
        App.Inspector?.OnHostUnloaded();
        DetachTableSources();
        ResetLocalFilterState();
    }

    public async Task InspectProcessAsync(LiveProcessRow row)
    {
        if (App.Inspector is null) return;
        App.Inspector.OnHostLoaded();
        ResetLocalFilterState();
        SelectTabUi("overview");
        await App.Inspector.InspectAsync(row);
    }

    public async Task InspectProcessAsync(int pid, uint generation, string processName)
    {
        if (App.Inspector is null) return;
        App.Inspector.OnHostLoaded();
        ResetLocalFilterState();
        SelectTabUi("overview");
        await App.Inspector.InspectAsync(pid, generation, processName);
    }

    public void CloseInspector()
    {
        App.Inspector?.Close();
        DetachTableSources();
        ResetLocalFilterState();
    }

    private void ResetLocalFilterState()
    {
        _activeTab = "overview";
        _selectedHandleType = string.Empty;
        _lastHandleTypeCountsKey = string.Empty;
        if (DllFilterBox is not null) DllFilterBox.Text = string.Empty;
        if (HandleFilterBox is not null) HandleFilterBox.Text = string.Empty;
        _dllTableSource?.ClearFilter();
        _handleTableSource?.ClearFilter();
    }

    private void DetachTableSources()
    {
        if (DllsTableView is not null) DllsTableView.ItemsSource = null;
        if (HandlesTableView is not null) HandlesTableView.ItemsSource = null;
    }

    private void EnsureDllTableSourceBound()
    {
        var inspector = App.Inspector;
        if (inspector is null || DllsTableView is null) return;
        if (_dllTableSource is null)
        {
            _dllTableSource = TableViewSource.From(inspector.Dlls);
            _dllTableSource.IsLiveShaping = false;
        }
        if (!ReferenceEquals(DllsTableView.ItemsSource, _dllTableSource))
        {
            DllsTableView.ItemsSource = _dllTableSource;
        }
    }

    private void EnsureHandleTableSourceBound()
    {
        var inspector = App.Inspector;
        if (inspector is null || HandlesTableView is null) return;
        if (_handleTableSource is null)
        {
            _handleTableSource = TableViewSource.From(inspector.Handles);
            _handleTableSource.IsLiveShaping = false;
        }
        if (!ReferenceEquals(HandlesTableView.ItemsSource, _handleTableSource))
        {
            HandlesTableView.ItemsSource = _handleTableSource;
        }
    }

    private void Inspector_StateChanged(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            RenderFromService();
            return;
        }

        DispatcherQueue.TryEnqueue(RenderFromService);
    }

    private void SelectTabUi(string tabTag)
    {
        _activeTab = tabTag;
        int idx = tabTag switch
        {
            "dlls" => 1,
            "handles" => 2,
            _ => 0
        };

        _syncingTabs = true;
        try
        {
            if (InspectorTabs.SelectedIndex != idx)
            {
                InspectorTabs.SelectedIndex = idx;
            }
        }
        finally
        {
            _syncingTabs = false;
        }

        OverviewTabView.Visibility = tabTag == "overview" ? Visibility.Visible : Visibility.Collapsed;
        DllsTabView.Visibility = tabTag == "dlls" ? Visibility.Visible : Visibility.Collapsed;
        HandlesTabView.Visibility = tabTag == "handles" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderFromService()
    {
        var inspector = App.Inspector;
        if (inspector is null) return;

        if (inspector.State == ProcessInspectorState.Closed)
        {
            DetachTableSources();
            return;
        }

        if (_lastRenderedSessionId != inspector.CurrentSessionId)
        {
            ResetForNewSession(inspector.CurrentSessionId);
        }

        RenderProcessHeader(inspector);
        UpdateShellBanner(inspector);
        RenderTabLabelsAndKillLock(inspector);
        RenderOverviewSection(inspector);
        RenderSignatureCard(inspector);
        RenderCliCommandMenu(inspector);
        RenderDllsTab(inspector);
        RenderHandlesTab(inspector);
    }

    private void ResetForNewSession(ulong sessionId)
    {
        _lastRenderedSessionId = sessionId;
        _selectedHandleType = string.Empty;
        _lastHandleTypeCountsKey = string.Empty;
        DllFilterBox.Text = string.Empty;
        HandleFilterBox.Text = string.Empty;
        _dllTableSource?.ClearFilter();
        _handleTableSource?.ClearFilter();
        SelectTabUi("overview");
    }

    private void RenderProcessHeader(ProcessInspectorService inspector)
    {
        string procName = string.IsNullOrWhiteSpace(inspector.TargetProcessName)
            ? $"PID {inspector.TargetPid}"
            : inspector.TargetProcessName;
        ProcessNameText.Text = procName;

        var live = inspector.LiveRow;
        if (live is not null)
        {
            ProcessMetaText.Text = $"PID {live.Pid}  •  {live.PrivateText}  •  {live.Threads} threads  •  {live.Handles} handles";
            string parentInfo = live.ParentPid is int pp ? $"Parent PID {pp}" : "Root process";
            OverviewMetricsText.Text = $"{parentInfo}  •  CPU {live.CpuText}  •  Working Set {live.WorkingSetText}  •  CPU Time {live.CpuTime}";
        }
        else if (inspector.TargetPid is int pid)
        {
            ProcessMetaText.Text = $"PID {pid}";
            OverviewMetricsText.Text = inspector.State == ProcessInspectorState.Exited
                ? "Process is no longer running."
                : string.Empty;
        }
        else
        {
            ProcessMetaText.Text = string.Empty;
            OverviewMetricsText.Text = string.Empty;
        }

        StateBadgeText.Text = inspector.IsKillInFlight
            ? "Ending..."
            : inspector.State switch
            {
                ProcessInspectorState.Loading => "Loading",
                ProcessInspectorState.Ready => inspector.IsProtectedProcess ? "Protected" : "Ready",
                ProcessInspectorState.AccessDenied => "Access denied",
                ProcessInspectorState.Exited => "Exited",
                ProcessInspectorState.MissingTool => "Tool required",
                ProcessInspectorState.Error => "Error",
                _ => "Closed"
            };
    }

    private void RenderTabLabelsAndKillLock(ProcessInspectorService inspector)
    {
        DllsTabItem.Content = inspector.DllsState == ProcessInspectorTabState.Ready
            ? $"DLLs ({inspector.DllsTotalCount})"
            : "DLLs";
        HandlesTabItem.Content = inspector.HandlesState switch
        {
            ProcessInspectorTabState.TruncatedReady => $"Handles ({inspector.HandlesReturnedCount}+)",
            ProcessInspectorTabState.Ready => $"Handles ({inspector.HandlesTotalCount})",
            _ => "Handles"
        };

        bool busyKill = inspector.IsKillInFlight;
        InspectorTabs.IsEnabled = !busyKill;
        RefreshInspectorBtn.IsEnabled = !busyKill && inspector.State != ProcessInspectorState.Loading;

        bool canKill = inspector.CanKill;
        EndProcessButton.IsEnabled = canKill;
        EndTreeButton.IsEnabled = canKill;
        ProtectedNoticeText.Visibility = inspector.IsProtectedProcess ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderOverviewSection(ProcessInspectorService inspector)
    {
        bool overviewLoading = inspector.State == ProcessInspectorState.Loading;
        OverviewLoadingPanel.Visibility = overviewLoading ? Visibility.Visible : Visibility.Collapsed;
        OverviewProgressRing.IsActive = overviewLoading;

        ImagePathText.Text = string.IsNullOrWhiteSpace(inspector.ImagePath) ? "—" : inspector.ImagePath;
        CopyImagePathBtn.IsEnabled = !string.IsNullOrWhiteSpace(inspector.ImagePath);
        CommandLineText.Text = !string.IsNullOrWhiteSpace(inspector.CommandLine)
            ? inspector.CommandLine
            : (inspector.DllsState == ProcessInspectorTabState.Idle
                ? "(Open the DLLs tab to capture full command line via Listdlls)"
                : "—");
    }

    private void RenderCliCommandMenu(ProcessInspectorService inspector)
    {
        var cli = inspector.CliCommands;
        CopySigcheckCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Signature);
        CopyDllsCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Dlls);
        CopyHandlesCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Handles);
        CopyKillCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.Kill);
        CopyKillTreeCliItem.IsEnabled = !string.IsNullOrWhiteSpace(cli?.KillTree);
        CopyCliButton.IsEnabled = cli is not null;
    }

    private void UpdateShellBanner(ProcessInspectorService inspector)
    {
        switch (inspector.State)
        {
            case ProcessInspectorState.Exited:
                ShellBanner.Severity = InfoBarSeverity.Informational;
                ShellBanner.Title = "Process exited";
                ShellBanner.Message = inspector.StatusMessage ?? "This process has terminated. Process termination actions are disabled.";
                ShellBanner.IsOpen = true;
                break;

            case ProcessInspectorState.AccessDenied:
                ShellBanner.Severity = InfoBarSeverity.Warning;
                ShellBanner.Title = "Access denied";
                ShellBanner.Message = inspector.StatusMessage ?? "Run SysHub as Administrator to inspect protected or elevated processes.";
                ShellBanner.IsOpen = true;
                break;

            case ProcessInspectorState.MissingTool:
                ShellBanner.Severity = InfoBarSeverity.Warning;
                ShellBanner.Title = string.Equals(inspector.ErrorCode, "eula_required", StringComparison.OrdinalIgnoreCase)
                    ? "Sysinternals EULA required"
                    : "Sysinternals CLI required";
                ShellBanner.Message = inspector.StatusMessage ?? "Install Microsoft Sysinternals Suite or enable Auto-Accept EULA in Settings.";
                ShellBanner.IsOpen = true;
                break;

            case ProcessInspectorState.Error:
                ShellBanner.Severity = InfoBarSeverity.Error;
                ShellBanner.Title = "Inspection error";
                ShellBanner.Message = inspector.StatusMessage ?? "Could not inspect this process.";
                ShellBanner.IsOpen = true;
                break;

            default:
                ShellBanner.IsOpen = false;
                break;
        }
    }

    private void RenderSignatureCard(ProcessInspectorService inspector)
    {
        var sig = inspector.Signature;
        var sigState = inspector.SignatureState;

        SigVerifiedIcon.Visibility = Visibility.Collapsed;
        SigCautionIcon.Visibility = Visibility.Collapsed;
        SigNeutralIcon.Visibility = Visibility.Collapsed;

        if (sigState == ProcessInspectorTabState.Loading || inspector.State == ProcessInspectorState.Loading)
        {
            SigNeutralIcon.Visibility = Visibility.Visible;
            SigHeaderText.Text = "Digital signature (sigcheck)";
            SigDetailsPanel.Visibility = Visibility.Collapsed;
            SigStatusMessageText.Visibility = Visibility.Visible;
            SigStatusMessageText.Text = "Checking signature via sigcheck...";
            return;
        }

        if (sigState == ProcessInspectorTabState.Ready && sig is not null)
        {
            if (sig.IsSigned)
            {
                SigVerifiedIcon.Visibility = Visibility.Visible;
                SigHeaderText.Text = string.IsNullOrWhiteSpace(sig.Verified) ? "Verified signature" : sig.Verified;
            }
            else
            {
                SigCautionIcon.Visibility = Visibility.Visible;
                SigHeaderText.Text = string.IsNullOrWhiteSpace(sig.Verified) ? "Unsigned binary" : sig.Verified;
            }

            SigDetailsPanel.Visibility = Visibility.Visible;
            SigStatusMessageText.Visibility = Visibility.Collapsed;

            string pub = !string.IsNullOrWhiteSpace(sig.Publisher) ? sig.Publisher : (sig.Company ?? "Unknown publisher");
            SigPublisherText.Text = $"Publisher: {pub}";
            SigDescriptionText.Text = !string.IsNullOrWhiteSpace(sig.Description)
                ? sig.Description
                : (sig.Product ?? string.Empty);
            SigDescriptionText.Visibility = string.IsNullOrWhiteSpace(SigDescriptionText.Text) ? Visibility.Collapsed : Visibility.Visible;

            var verParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(sig.Product)) verParts.Add(sig.Product);
            if (!string.IsNullOrWhiteSpace(sig.FileVersion)) verParts.Add($"v{sig.FileVersion}");
            else if (!string.IsNullOrWhiteSpace(sig.ProductVersion)) verParts.Add($"v{sig.ProductVersion}");
            SigVersionText.Text = string.Join("  •  ", verParts);
            SigVersionText.Visibility = verParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(sig.Date)) metaParts.Add($"Signed {sig.Date}");
            if (!string.IsNullOrWhiteSpace(sig.MachineType)) metaParts.Add(sig.MachineType);
            SigDateMachineText.Text = string.Join("  •  ", metaParts);
            SigDateMachineText.Visibility = metaParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        SigDetailsPanel.Visibility = Visibility.Collapsed;
        SigStatusMessageText.Visibility = Visibility.Visible;
        if (sigState is ProcessInspectorTabState.MissingTool or ProcessInspectorTabState.AccessDenied or ProcessInspectorTabState.Error)
        {
            SigCautionIcon.Visibility = Visibility.Visible;
        }
        else
        {
            SigNeutralIcon.Visibility = Visibility.Visible;
        }

        SigHeaderText.Text = "Digital signature (sigcheck)";
        SigStatusMessageText.Text = !string.IsNullOrWhiteSpace(sig?.ErrorMessage)
            ? sig.ErrorMessage
            : sigState switch
            {
                ProcessInspectorTabState.AccessDenied => "Image path unavailable without elevated privileges.",
                ProcessInspectorTabState.Exited => "Process exited before signature check completed.",
                ProcessInspectorTabState.MissingTool => "sigcheck.exe is unavailable or EULA is not accepted.",
                ProcessInspectorTabState.Error => "Signature verification failed.",
                _ => "Signature details unavailable."
            };
    }

    private void RenderDllsTab(ProcessInspectorService inspector)
    {
        var state = inspector.DllsState;
        DllCountText.Text = state == ProcessInspectorTabState.Ready ? $"{inspector.DllsTotalCount} modules" : string.Empty;

        if (state == ProcessInspectorTabState.Ready)
        {
            EnsureDllTableSourceBound();
            ApplyDllFilter();
            bool empty = inspector.Dlls.Count == 0;
            DllsTableView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            DllsStatePanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            DllsProgressRing.IsActive = false;
            DllsProgressRing.Visibility = Visibility.Collapsed;
            DllsRetryBtn.Visibility = Visibility.Collapsed;
            if (empty) DllsStateText.Text = "No loaded modules reported by Listdlls.";
            return;
        }

        DllsTableView.Visibility = Visibility.Collapsed;
        DllsStatePanel.Visibility = Visibility.Visible;
        bool loading = state == ProcessInspectorTabState.Loading;
        DllsProgressRing.IsActive = loading;
        DllsProgressRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        DllsRetryBtn.Visibility = state is ProcessInspectorTabState.Error or ProcessInspectorTabState.AccessDenied or ProcessInspectorTabState.MissingTool
            ? Visibility.Visible
            : Visibility.Collapsed;

        DllsStateText.Text = !string.IsNullOrWhiteSpace(inspector.DllsStatusMessage)
            ? inspector.DllsStatusMessage
            : state switch
            {
                ProcessInspectorTabState.Loading => "Running Listdlls.exe...",
                ProcessInspectorTabState.AccessDenied => "Access denied by Listdlls. Run SysHub as Administrator to inspect protected processes.",
                ProcessInspectorTabState.Exited => "Process exited.",
                ProcessInspectorTabState.MissingTool => "Listdlls.exe is missing or Sysinternals EULA is not accepted.",
                ProcessInspectorTabState.Error => "Failed to enumerate loaded DLLs.",
                _ => "Select DLLs to inspect loaded modules via Listdlls."
            };
    }

    private void RenderHandlesTab(ProcessInspectorService inspector)
    {
        var state = inspector.HandlesState;

        if (state == ProcessInspectorTabState.TruncatedReady)
        {
            HandlesTruncatedBanner.Title = "Handle list truncated";
            HandlesTruncatedBanner.Message = $"Showing first {inspector.HandlesReturnedCount:N0} of {inspector.HandlesTotalCount:N0} open handles.";
            HandlesTruncatedBanner.IsOpen = true;
        }
        else
        {
            HandlesTruncatedBanner.IsOpen = false;
        }

        SyncHandleTypeComboBox(inspector.HandleTypeCounts);

        if (state is ProcessInspectorTabState.Ready or ProcessInspectorTabState.TruncatedReady)
        {
            EnsureHandleTableSourceBound();
            ApplyHandleFilter();
            bool empty = inspector.Handles.Count == 0;
            HandlesTableView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            HandlesStatePanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            HandlesProgressRing.IsActive = false;
            HandlesProgressRing.Visibility = Visibility.Collapsed;
            HandlesRetryBtn.Visibility = Visibility.Collapsed;
            if (empty) HandlesStateText.Text = "No matching handles found for this process.";
            return;
        }

        HandlesTableView.Visibility = Visibility.Collapsed;
        HandlesStatePanel.Visibility = Visibility.Visible;
        bool loading = state == ProcessInspectorTabState.Loading;
        HandlesProgressRing.IsActive = loading;
        HandlesProgressRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        HandlesRetryBtn.Visibility = state is ProcessInspectorTabState.Error or ProcessInspectorTabState.AccessDenied or ProcessInspectorTabState.MissingTool
            ? Visibility.Visible
            : Visibility.Collapsed;

        HandlesStateText.Text = !string.IsNullOrWhiteSpace(inspector.HandlesStatusMessage)
            ? inspector.HandlesStatusMessage
            : state switch
            {
                ProcessInspectorTabState.Loading => "Running handle.exe...",
                ProcessInspectorTabState.AccessDenied => "Access denied by handle.exe. Run SysHub as Administrator to inspect handles.",
                ProcessInspectorTabState.Exited => "Process exited.",
                ProcessInspectorTabState.MissingTool => "handle.exe is missing or Sysinternals EULA is not accepted.",
                ProcessInspectorTabState.Error => "Failed to enumerate open handles.",
                _ => "Select Handles to inspect open kernel handles via handle.exe."
            };
    }

    private void SyncHandleTypeComboBox(IReadOnlyDictionary<string, int> counts)
    {
        var ordered = counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string key = string.Join("|", ordered.Select(kv => $"{kv.Key}={kv.Value}"));
        if (string.Equals(_lastHandleTypeCountsKey, key, StringComparison.Ordinal) && HandleTypeComboBox.Items.Count > 0)
        {
            return;
        }
        _lastHandleTypeCountsKey = key;

        _syncingHandleTypes = true;
        try
        {
            HandleTypeComboBox.Items.Clear();
            HandleTypeComboBox.Items.Add(new ComboBoxItem { Content = "All types", Tag = string.Empty });
            int selectedIdx = 0;
            int idx = 1;
            foreach (var kv in ordered)
            {
                HandleTypeComboBox.Items.Add(new ComboBoxItem { Content = $"{kv.Key} ({kv.Value})", Tag = kv.Key });
                if (string.Equals(_selectedHandleType, kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = idx;
                }
                idx++;
            }
            if (selectedIdx == 0) _selectedHandleType = string.Empty;
            HandleTypeComboBox.SelectedIndex = selectedIdx;
        }
        finally
        {
            _syncingHandleTypes = false;
        }
    }

    private void ApplyDllFilter()
    {
        if (_dllTableSource is null) return;
        string q = DllFilterBox?.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q))
        {
            _dllTableSource.ClearFilter();
        }
        else
        {
            _dllTableSource.Filter(obj =>
                obj is RunnerInspectDllRowDto row &&
                (row.Path.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 row.BaseAddress.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 row.SizeHex.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private void ApplyHandleFilter()
    {
        if (_handleTableSource is null) return;
        string q = HandleFilterBox?.Text?.Trim() ?? string.Empty;
        string typeFilter = _selectedHandleType;

        if (string.IsNullOrEmpty(q) && string.IsNullOrEmpty(typeFilter))
        {
            _handleTableSource.ClearFilter();
        }
        else
        {
            _handleTableSource.Filter(obj =>
                obj is RunnerInspectHandleRowDto row &&
                (string.IsNullOrEmpty(typeFilter) || row.Type.Equals(typeFilter, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrEmpty(q) ||
                 row.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 row.Type.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 row.Handle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                 row.Access.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }
    }

    private async void InspectorTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingTabs || !_isLoaded) return;
        try
        {
            if (InspectorTabs.SelectedItem is SegmentedItem item && item.Tag is string tag)
            {
                SelectTabUi(tag);
                if (tag == "dlls")
                {
                    EnsureDllTableSourceBound();
                    if (App.Inspector is not null)
                    {
                        await App.Inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls);
                    }
                }
                else if (tag == "handles")
                {
                    EnsureHandleTableSourceBound();
                    if (App.Inspector is not null)
                    {
                        await App.Inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.InspectorTabs_SelectionChanged", ex);
        }
    }

    private async void RefreshInspectorBtn_Click(object sender, RoutedEventArgs e)
    {
        var inspector = App.Inspector;
        if (inspector is null || inspector.TargetPid is not int pid) return;
        try
        {
            if (inspector.State == ProcessInspectorState.Ready && _activeTab == "dlls")
            {
                await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls, forceRefresh: true);
            }
            else if (inspector.State == ProcessInspectorState.Ready && _activeTab == "handles")
            {
                await inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles, forceRefresh: true);
            }
            else if (inspector.LiveRow is LiveProcessRow live)
            {
                await inspector.InspectAsync(live);
            }
            else
            {
                await inspector.InspectAsync(pid, inspector.TargetGeneration ?? 0, inspector.TargetProcessName);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.RefreshInspectorBtn_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to refresh process inspector.", InfoBarSeverity.Warning);
        }
    }

    private void CloseInspectorBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseInspector();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Visibility != Visibility.Visible || _confirmDialogOpen) return;
        args.Handled = true;
        CloseInspector();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void DllFilterBox_TextChanged(object sender, TextChangedEventArgs e)
        => ApplyDllFilter();

    private void HandleFilterBox_TextChanged(object sender, TextChangedEventArgs e)
        => ApplyHandleFilter();

    private void HandleTypeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingHandleTypes) return;
        if (HandleTypeComboBox.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
        {
            _selectedHandleType = tag;
            ApplyHandleFilter();
        }
    }

    private async void DllsRetryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.Inspector is null) return;
        try
        {
            await App.Inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Dlls, forceRefresh: true);
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.DllsRetryBtn_Click", ex);
        }
    }

    private async void HandlesRetryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (App.Inspector is null) return;
        try
        {
            await App.Inspector.EnsureTabLoadedAsync(ProcessInspectorTab.Handles, forceRefresh: true);
        }
        catch (Exception ex)
        {
            App.LogUiError("ProcessInspectorPanel.HandlesRetryBtn_Click", ex);
        }
    }

    private void CopyImagePathBtn_Click(object sender, RoutedEventArgs e)
    {
        var path = App.Inspector?.ImagePath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            CopyTextToClipboard(path, "Copied executable path.");
        }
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
            "killTree" => cli.KillTree,
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(cmd))
        {
            CopyTextToClipboard(cmd, "Copied Sysinternals CLI command to clipboard.");
        }
        else
        {
            App.MainWindowInstance?.ShowToast("No CLI command is available for this facet yet.", InfoBarSeverity.Informational);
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
            App.MainWindowInstance?.ShowToast("Failed to end process.", InfoBarSeverity.Warning);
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
            App.MainWindowInstance?.ShowToast("Failed to end process tree.", InfoBarSeverity.Warning);
        }
    }

    private async Task ConfirmAndKillAsync(bool killTree)
    {
        var inspector = App.Inspector;
        if (inspector is null || !inspector.CanKill || inspector.TargetPid is not int pid || _confirmDialogOpen || XamlRoot is null)
        {
            return;
        }

        string procName = string.IsNullOrWhiteSpace(inspector.TargetProcessName) ? $"PID {pid}" : inspector.TargetProcessName;
        string cliCmd = killTree
            ? (inspector.CliCommands?.KillTree ?? $"pskill.exe -t -nobanner {pid}")
            : (inspector.CliCommands?.Kill ?? $"pskill.exe -nobanner {pid}");

        _confirmDialogOpen = true;
        ContentDialogResult result;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = killTree ? $"End process tree for {procName}?" : $"End {procName}?",
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = killTree
                                ? $"This will terminate {procName} (PID {pid}) and all of its child processes using Sysinternals PsKill. Unsaved data will be lost."
                                : $"This will terminate {procName} (PID {pid}) using Sysinternals PsKill. Unsaved data will be lost.",
                            TextWrapping = TextWrapping.Wrap
                        },
                        new Border
                        {
                            Style = Application.Current.Resources.TryGetValue("KeycapBadgeStyle", out var styleObj) ? styleObj as Style : null,
                            Padding = new Thickness(8, 5, 8, 5),
                            Child = new TextBlock
                            {
                                Text = cliCmd,
                                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas"),
                                FontSize = 12,
                                TextWrapping = TextWrapping.Wrap,
                                IsTextSelectionEnabled = true
                            }
                        }
                    }
                },
                PrimaryButtonText = killTree ? "End tree" : "End process",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            result = await dialog.ShowAsync();
        }
        finally
        {
            _confirmDialogOpen = false;
        }

        if (result != ContentDialogResult.Primary) return;

        var res = await inspector.KillTargetAsync(killTree, confirmed: true);
        App.MainWindowInstance?.ShowToast(
            res.Message,
            res.Success ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
            res.Success ? "Process terminated" : "Kill failed");
    }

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
            App.MainWindowInstance?.ShowToast("Could not copy to clipboard.", InfoBarSeverity.Warning);
        }
    }
}
