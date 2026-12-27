using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.WinUI;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Controls;
using SysinternalsHub.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI.ViewManagement;
using WinUI.TableView;

namespace SysinternalsHub.Views;

public sealed partial class AllToolsPage : Page
{
    private readonly record struct VisitState(
        string ViewMode,
        bool GroupByCategory,
        string TypeFilter,
        string SearchQuery,
        double ScrollOffset,
        string? OpenedToolId);

    private readonly record struct EmptyStateContent(
        string Glyph,
        string Title,
        Func<AllToolsPage, string> Message,
        string ActionLabel,
        string ActionStyleKey,
        Action<AllToolsPage> Act);

    private static readonly Dictionary<CatalogEmptyReason, EmptyStateContent> s_emptyStates = new()
    {
        [CatalogEmptyReason.NoPinnedTools] = new(
            "\uE718",
            "No pinned tools",
            _ => "Pin the tools you use most. They appear here and in Quick access on Home.",
            "Show all tools",
            "DefaultButtonStyle",
            page => page.ShowPageWithFilters(page._categoryFilter, "all", page.FilterBox.Text).FocusFilterBox()),
        [CatalogEmptyReason.NoFilterMatches] = new(
            "\uE721",
            "No matching tools",
            page => page.DescribeNoMatches(),
            "Clear filters",
            "DefaultButtonStyle",
            page => page.ShowPageWithFilters(null, "all", string.Empty).FocusFilterBox()),
    };

    private static readonly Dictionary<MissingSuiteReason, EmptyStateContent> s_missingSuite = new()
    {
        [MissingSuiteReason.NotInstalled] = new(
            "\uE896",
            "Install the Sysinternals Suite",
            _ => "SysHub does not include the Microsoft tools. Install the official suite and SysHub finds them automatically.",
            "See install options",
            "AccentButtonStyle",
            _ => App.MainWindowInstance?.NavigateToTag("home")),
        [MissingSuiteReason.NotFoundWhileElevated] = new(
            "\uE7BA",
            "SysHub found no tools while running as administrator",
            _ => "In that mode it skips some folders, such as those in your user account. Start SysHub without administrator rights to search them too, or install the suite from Microsoft Store.",
            "See install options",
            "AccentButtonStyle",
            _ => App.MainWindowInstance?.NavigateToTag("home")),
        [MissingSuiteReason.CustomFolderHasNoTools] = new(
            "\uE8B7",
            "No Sysinternals tools in your custom folder",
            _ => "SysHub looks only in the folder you chose. Choose another one in Settings, or clear it so SysHub can look for the tools itself.",
            "Open Settings",
            "AccentButtonStyle",
            _ => App.MainWindowInstance?.NavigateToTag("settings")),
        [MissingSuiteReason.CustomFolderIgnoredWhileElevated] = new(
            "\uE8B7",
            "SysHub can't use your custom folder while it runs as administrator",
            _ => "Start SysHub without administrator rights to use the tools in it.",
            "Open Settings",
            "AccentButtonStyle",
            _ => App.MainWindowInstance?.NavigateToTag("settings")),
    };

    private static readonly UISettings s_uiSettings = new();
    private static readonly Dictionary<int, VisitState> s_stateByDepth = new();
    private static string s_preferredViewMode = "cards";
    private static bool s_preferredGroupByCategory;

    private readonly ObservableCollection<ToolInfo> _filteredTools = new();
    private readonly (TableViewColumn Column, double MinTableWidth)[] _collapsibleColumns;

    private string _typeFilter = "all";
    private string _appliedQuery = string.Empty;
    private string _viewMode = "cards";
    private bool _groupByCategory;
    private SysinternalsCategory? _categoryFilter;
    private int _navigationDepth;
    private double _scrollOffsetToRestore;
    private string? _toolIdToFocus;
    private string? _openedToolId;
    private bool _initializing = true;
    private bool _pageLoaded;
    private CatalogEmptyReason _emptyReason;
    private EmptyStateContent _emptyState;

    public AllToolsPage()
    {
        InitializeComponent();
        PopulateCategories();
        MovePagePaddingInsideCardScroller();

        double addedWidth = 0;
        foreach (var column in new[] { PinColumn, ActionsColumn })
        {
            double width = column.Width.Value;
            column.Width = new GridLength(width * s_uiSettings.TextScaleFactor);
            addedWidth += column.Width.Value - width;
        }

        _collapsibleColumns =
        [
            (ExecutableColumn, 860 + addedWidth),
            (VersionColumn, 860 + addedWidth),
            (SizeColumn, 620 + addedWidth),
            (TypeColumn, 540 + addedWidth),
            (CategoryColumn, 460 + addedWidth),
        ];

        ToolsGridRepeater.ItemsSource = _filteredTools;
        ToolsTableView.AllowLiveShaping = true;
        ToolsTableView.ItemsSource = _filteredTools;
        HubTable.OpenOnDoubleClick(ToolsTableView, item =>
        {
            OpenDetails((ToolInfo)item);
            return Task.CompletedTask;
        });

        _initializing = false;
        Loaded += AllToolsPage_Loaded;
        Unloaded += AllToolsPage_Unloaded;
    }

    internal static double TwoCaptionLinesHeight => 2 * 16 * s_uiSettings.TextScaleFactor;

    internal static string TypeAndCategory(string type, string category) => $"{type}  •  {category}";

    internal static string ActionName(string action, string tool) => $"{action}: {tool}";

    internal static Visibility CollapsedWhen(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    // A stretched element narrower than its slot is centered, so past its MaxWidth the page would drift right as the window grows.
    protected override Size ArrangeOverride(Size finalSize)
    {
        PageRoot.Arrange(new Rect(0, 0, Math.Min(finalSize.Width, PageRoot.MaxWidth), finalSize.Height));
        return finalSize;
    }

    private void MovePagePaddingInsideCardScroller()
    {
        var padding = PageRoot.Padding;
        CardsScrollViewer.Margin = new Thickness(-padding.Left, 0, -padding.Right, -padding.Bottom);
        ToolsGridRepeater.Margin = new Thickness(padding.Left, 0, padding.Right, padding.Bottom);
    }

    private ScrollViewer? ActiveScroller =>
        _viewMode == "table" ? ToolsTableView.FindDescendant("ScrollViewer") as ScrollViewer : CardsScrollViewer;

    private void AllToolsPage_Loaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;

        // Re-apply Segmented selection after template load so CommunityToolkit Segmented
        // never clobbers restored ViewMode/TypeFilter state back to index 0.
        _initializing = true;
        try
        {
            SyncControlsToState();
        }
        finally
        {
            _initializing = false;
            _pageLoaded = true;
        }

        UpdateViewModeVisibility();
        if (_appliedQuery.Length > 0) AnnounceResults();
        if (_scrollOffsetToRestore > 0)
        {
            UpdateLayout();
            if (ActiveScroller is { } scroller)
            {
                scroller.ViewChanged += FocusOpenedToolOnceScrolled;
                if (scroller.ChangeView(null, _scrollOffsetToRestore, null, disableAnimation: true)) return;
                scroller.ViewChanged -= FocusOpenedToolOnceScrolled;
            }
        }
        _ = FocusOpenedToolAsync();
    }

    private void FocusOpenedToolOnceScrolled(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate || sender is not ScrollViewer scroller) return;
        scroller.ViewChanged -= FocusOpenedToolOnceScrolled;
        double reachable = Math.Min(_scrollOffsetToRestore, scroller.ScrollableHeight);
        if (Math.Abs(scroller.VerticalOffset - reachable) < 1) DispatcherQueue.TryEnqueue(() => _ = FocusOpenedToolAsync());
    }

    private async Task FocusOpenedToolAsync()
    {
        if (!_pageLoaded || _filteredTools.FirstOrDefault(t => t.Id == _toolIdToFocus) is not { } tool) return;

        UpdateLayout();
        if (_viewMode == "table")
        {
            if (await HubTable.BringIntoView(ToolsTableView, ToolsTableView.Items.IndexOf(tool)) is { } row)
            {
                HubTable.Focus(row, column: null);
            }
            return;
        }

        var card = (Control)ToolsGridRepeater.GetOrCreateElement(_filteredTools.IndexOf(tool));
        UpdateLayout();
        card.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        card.Focus(FocusState.Programmatic);
    }

    private void OpenDetails(ToolInfo tool)
    {
        _openedToolId = tool.Id;
        App.MainWindowInstance?.NavigateToTool(tool);
    }

    private void ScrollTo(double offset)
        => ActiveScroller?.ChangeView(null, offset, null, disableAnimation: true);

    private void AllToolsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _pageLoaded = false;
        App.Discovery.Changed -= Discovery_Changed;
        ToolsTableView.ItemsSource = null;
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => ApplyFilters(announce: false));

    private void PopulateCategories()
    {
        CategoryComboBox.Items.Clear();
        CategoryComboBox.Items.Add(new ComboBoxItem { Content = "All categories", Tag = "all" });
        foreach (var meta in CategoryMeta.All)
        {
            CategoryComboBox.Items.Add(new ComboBoxItem { Content = meta.DisplayName, Tag = meta.Category });
        }
        CategoryComboBox.SelectedIndex = 0;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _initializing = true;

        _navigationDepth = Frame?.BackStackDepth ?? 0;

        if (e.NavigationMode == NavigationMode.New)
        {
            foreach (var depth in s_stateByDepth.Keys.Where(k => k >= _navigationDepth).ToList())
            {
                s_stateByDepth.Remove(depth);
            }
        }

        var args = e.Parameter as AllToolsNavigationArgs;
        var visit = s_stateByDepth.TryGetValue(_navigationDepth, out var saved)
            ? saved
            : new VisitState(s_preferredViewMode, s_preferredGroupByCategory, "all", args?.SearchQuery ?? string.Empty, ScrollOffset: 0, OpenedToolId: null);

        _categoryFilter = args?.Category;
        _viewMode = visit.ViewMode;
        _groupByCategory = visit.GroupByCategory;
        _typeFilter = visit.TypeFilter;
        _scrollOffsetToRestore = visit.ScrollOffset;
        _toolIdToFocus = visit.OpenedToolId;
        FilterBox.Text = visit.SearchQuery;

        GroupByCategoryToggle.IsChecked = _groupByCategory;
        SyncControlsToState();
        ApplyTableGrouping(_groupByCategory);

        _initializing = false;
        ApplyFilters();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        s_preferredViewMode = _viewMode;
        s_preferredGroupByCategory = _groupByCategory;
        s_stateByDepth[_navigationDepth] = new VisitState(
            _viewMode, _groupByCategory, _typeFilter, FilterBox.Text, ActiveScroller?.VerticalOffset ?? 0, _openedToolId);
    }

    private void SyncControlsToState()
    {
        ViewModeSegmented.SelectedIndex = _viewMode == "table" ? 1 : 0;
        TypeSegmented.SelectedIndex = _typeFilter switch
        {
            "gui" => 1,
            "cli" => 2,
            "pinned" => 3,
            _ => 0
        };
        CategoryComboBox.SelectedItem = CategoryComboBox.Items
            .OfType<ComboBoxItem>()
            .First(item => item.Tag as SysinternalsCategory? == _categoryFilter);
    }

    private void FilterBarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;

        bool twoRows = width < 740;
        FilterBarGrid.RowSpacing = twoRows ? FilterBarGrid.ColumnSpacing : 0;
        Grid.SetColumnSpan(TypeSegmented, twoRows ? 3 : 1);
        Grid.SetRow(CategoryComboBox, twoRows ? 1 : 0);
        Grid.SetColumn(CategoryComboBox, twoRows ? 0 : 1);
        Grid.SetRow(FilterBox, twoRows ? 1 : 0);
        Grid.SetColumn(FilterBox, twoRows ? 1 : 2);
        Grid.SetColumnSpan(FilterBox, twoRows ? 2 : 1);

        GroupByCategoryLabel.Visibility = CollapsedWhen(width < 620);
        ToolsTableView.FrozenColumnCount = width < 900 ? 0 : 1;
        foreach (var (column, minTableWidth) in _collapsibleColumns)
        {
            column.Visibility = CollapsedWhen(width < minTableWidth);
        }
    }

    private void ApplyFilters(bool announce = true)
    {
        if (_initializing || ToolsGridRepeater is null) return;

        var query = FilterBox.Text.Trim();
        _appliedQuery = query;
        UpdatePageTitle(query);

        IEnumerable<ToolInfo> items = App.Discovery.Tools;

        if (_categoryFilter is SysinternalsCategory cat)
        {
            items = items.Where(t => t.Category == cat);
        }

        items = _typeFilter switch
        {
            "gui" => items.Where(t => t.IsGui),
            "cli" => items.Where(t => !t.IsGui),
            "pinned" => items.Where(t => t.IsPinned),
            _ => items
        };

        UpdateFilteredToolsInPlace(query.Length > 0
            ? ToolSearch.Rank(items, query)
            : items
                .OrderByDescending(t => t.IsGui)
                .ThenBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToArray());

        var suite = App.Discovery.InstallInfo;
        _emptyReason = CatalogEmptyState.Classify(
            suite,
            App.Discovery.Tools,
            pinnedOnly: _typeFilter == "pinned",
            _filteredTools.Count);
        if (_emptyReason != CatalogEmptyReason.None)
        {
            _emptyState = _emptyReason == CatalogEmptyReason.SuiteNotInstalled
                ? s_missingSuite[MissingSuite.Classify(suite, App.Settings.Current.CustomToolsDirectory)]
                : s_emptyStates[_emptyReason];
            EmptyStateIcon.Glyph = _emptyState.Glyph;
            EmptyStateTitle.Text = _emptyState.Title;
            EmptyStateMessage.Text = _emptyState.Message(this);
            EmptyStateButton.Content = _emptyState.ActionLabel;
            EmptyStateButton.Style = (Style)Application.Current.Resources[_emptyState.ActionStyleKey];
        }
        UpdateViewModeVisibility();
        if (announce && _pageLoaded) AnnounceResults();
    }

    private void AnnounceResults()
    {
        string message = _emptyReason == CatalogEmptyReason.SuiteNotInstalled ? $"No tools found. {EmptyStateTitle.Text}"
            : _emptyReason != CatalogEmptyReason.None ? EmptyStateTitle.Text
            : _filteredTools.Count == 1 ? "1 tool found"
            : $"{_filteredTools.Count} tools found";
        FrameworkElementAutomationPeer.CreatePeerForElement(PageTitleText)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent,
            message,
            "AllToolsFilterResults");
    }

    private string DescribeNoMatches()
    {
        string tool = _typeFilter switch
        {
            "gui" => "GUI app",
            "cli" => "CLI tool",
            "pinned" => "pinned tool",
            _ => "tool"
        };
        string scope = _categoryFilter is { } category ? $" in {CategoryMeta.For(category).DisplayName}" : string.Empty;
        return _appliedQuery.Length > 0
            ? $"No {tool}{scope} matches \"{_appliedQuery}\"."
            : $"There is no {tool}{scope}.";
    }

    private void UpdatePageTitle(string query)
    {
        if (!string.IsNullOrEmpty(query))
        {
            PageTitleText.Text = $"Search: \"{query}\"";
        }
        else if (_categoryFilter is SysinternalsCategory cat)
        {
            PageTitleText.Text = CategoryMeta.For(cat).DisplayName;
        }
        else
        {
            PageTitleText.Text = "All Tools";
        }
    }

    private void UpdateFilteredToolsInPlace(IReadOnlyList<ToolInfo> desired)
    {
        var desiredSet = new HashSet<ToolInfo>(desired);
        for (int i = _filteredTools.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(_filteredTools[i])) _filteredTools.RemoveAt(i);
        }

        for (int i = 0; i < desired.Count; i++)
        {
            if (i < _filteredTools.Count && _filteredTools[i] == desired[i]) continue;

            _filteredTools.Remove(desired[i]);
            _filteredTools.Insert(i, desired[i]);
        }

        for (int i = 0; i < _filteredTools.Count; i++)
        {
            if (ToolsGridRepeater.TryGetElement(i) is { } card) SetPositionInSet(card, i);
        }
    }

    private void ToolsGridRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
        => SetPositionInSet(args.Element, args.Index);

    private void SetPositionInSet(UIElement card, int index)
    {
        AutomationProperties.SetPositionInSet(card, index + 1);
        AutomationProperties.SetSizeOfSet(card, _filteredTools.Count);
    }

    private void ApplyTableGrouping(bool groupByCategory)
    {
        var groups = ToolsTableView.GroupDescriptions;
        if (groupByCategory == groups.Count > 0) return;
        if (groupByCategory)
        {
            groups.Add(new GroupDescription(nameof(ToolInfo.CategoryName)));
        }
        else
        {
            groups.Clear();
        }
    }

    internal void SetViewMode(string mode, bool groupByCategory = false)
    {
        _initializing = true;
        _viewMode = mode;
        _groupByCategory = groupByCategory;
        ViewModeSegmented.SelectedIndex = mode == "table" ? 1 : 0;
        if (GroupByCategoryToggle is not null) GroupByCategoryToggle.IsChecked = groupByCategory;
        ApplyTableGrouping(groupByCategory);
        _initializing = false;

        UpdateViewModeVisibility();
        ApplyFilters();
    }

    private void UpdateViewModeVisibility()
    {
        if (CardsScrollViewer is null || ToolsTableContainer is null || EmptyStatePanel is null) return;

        bool isTable = _viewMode == "table";
        if (GroupByCategoryToggle is not null)
        {
            GroupByCategoryToggle.Visibility = isTable ? Visibility.Visible : Visibility.Collapsed;
        }

        FilterBarGrid.Visibility = CollapsedWhen(_emptyReason == CatalogEmptyReason.SuiteNotInstalled);
        bool isEmpty = _emptyReason != CatalogEmptyReason.None;
        EmptyStatePanel.Visibility = CollapsedWhen(!isEmpty);
        CardsScrollViewer.Visibility = CollapsedWhen(isEmpty || isTable);
        ToolsTableContainer.Visibility = CollapsedWhen(isEmpty || !isTable);
    }

    private void ViewModeSegmented_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || !_pageLoaded) return;
        if (ViewModeSegmented.SelectedItem is SegmentedItem item && item.Tag is string tag)
        {
            _viewMode = tag;
            UpdateViewModeVisibility();
        }
    }

    private void GroupByCategoryToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _groupByCategory = GroupByCategoryToggle.IsChecked == true;
        ApplyTableGrouping(_groupByCategory);
    }

    // The table would take Enter as a move to the next row, so the page sees keys before it does.
    private void ToolsTableView_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (HubTable.HandleHeadingKey(ToolsTableView, e)
            || e.Key != VirtualKey.Enter
            || HubTable.IsInsideButton(e.OriginalSource)
            || HubTable.RowAt(e.OriginalSource)?.Content is not ToolInfo tool) return;
        e.Handled = true;
        OpenDetails(tool);
    }

    private void EmptyStateButton_Click(object sender, RoutedEventArgs e)
        => _emptyState.Act(this);

    private AllToolsPage ShowPageWithFilters(SysinternalsCategory? category, string typeFilter, string query)
    {
        var page = this;
        if (category != _categoryFilter && App.MainWindowInstance is { } window)
        {
            window.NavigateToTag(category is { } c ? $"cat:{CategoryMeta.For(c).Key}" : "all");
            page = window.MainContentFrame.Content as AllToolsPage ?? this;
        }

        page._initializing = true;
        page._typeFilter = typeFilter;
        page.FilterBox.Text = query;
        page.SyncControlsToState();
        page._initializing = false;
        page.ApplyFilters();
        return page;
    }

    private void FocusFilterBox()
    {
        if (_pageLoaded) FilterBox.Focus(FocusState.Programmatic);
        else Loaded += (_, _) => FilterBox.Focus(FocusState.Programmatic);
    }

    // Left unhandled while the filter box is hidden, so the window's own Ctrl+F still reaches the titlebar search.
    private void FocusFilterBox_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (FilterBarGrid.Visibility == Visibility.Collapsed) return;
        args.Handled = true;
        FilterBox.Focus(FocusState.Keyboard);
    }

    private void TypeSegmented_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || !_pageLoaded) return;
        if (TypeSegmented.SelectedItem is SegmentedItem item && item.Tag is string tag)
        {
            _typeFilter = tag;
            ApplyFilters();
            ScrollTo(0);
        }
    }

    private void CategoryComboBox_Loaded(object sender, RoutedEventArgs e)
    {
        // The box acts on the wheel before its own event is raised, so the wheel has to be stopped one level inside it.
        if (VisualTreeHelper.GetChildrenCount(CategoryComboBox) == 0) return;
        ((UIElement)VisualTreeHelper.GetChild(CategoryComboBox, 0)).PointerWheelChanged += (_, args) => args.Handled = !CategoryComboBox.IsDropDownOpen;
    }

    private void CategoryComboBox_DropDownOpened(object sender, object e) => CategoryComboBox.IsTextSearchEnabled = true;

    private void CategoryComboBox_DropDownClosed(object sender, object e) => CategoryComboBox.IsTextSearchEnabled = false;

    private void CategoryComboBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (CategoryComboBox.IsDropDownOpen || e.Key is not (VirtualKey.Up or VirtualKey.Down or VirtualKey.Home or VirtualKey.End)) return;
        CategoryComboBox.IsDropDownOpen = true;
        e.Handled = true;
    }

    private void CategoryComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || CategoryComboBox.SelectedItem is not ComboBoxItem item) return;
        var page = ShowPageWithFilters(item.Tag as SysinternalsCategory?, _typeFilter, FilterBox.Text);
        page.Loaded += (_, _) => page.CategoryComboBox.Focus(FocusState.Programmatic);
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // TextChanged arrives after the Text assignment returns, so a search restored by Back would scroll to the top here.
        if (_initializing || FilterBox.Text.Trim() == _appliedQuery) return;
        ApplyFilters();
        ScrollTo(0);
    }

    private async void LaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool }) await LaunchAsync(tool, tool.LaunchesElevated);
    }

    private async void LaunchOtherButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool }) await LaunchAsync(tool, !tool.LaunchesElevated);
    }

    private static async Task LaunchAsync(ToolInfo tool, bool elevated)
    {
        string title = $"{tool.DisplayName} did not start";
        try
        {
            var res = await App.Launcher.LaunchToolAsync(tool, elevated);
            if (res.Success) return;
            bool userDeclined = res.ErrorCode == "uac_cancelled";
            App.MainWindowInstance?.ShowToast(res.Message, userDeclined ? InfoBarSeverity.Warning : InfoBarSeverity.Error, title);
        }
        catch (Exception ex)
        {
            App.LogUiError("AllToolsPage.LaunchAsync", ex);
            App.MainWindowInstance?.ShowToast("Something went wrong while SysHub started the tool.", InfoBarSeverity.Error, title);
        }
    }

    private void DetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool })
        {
            OpenDetails(tool);
        }
    }

    private async void PinButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ToolInfo tool }) return;
        bool previous = tool.IsPinned;
        bool next = !previous;
        try
        {
            tool.IsPinned = next;

            bool ok = await App.Settings.SetPinnedAsync(tool.Id, next);
            if (!ok)
            {
                tool.IsPinned = previous;
                App.MainWindowInstance?.ShowToast("Could not save your pinned tools.", InfoBarSeverity.Error, "Pin not changed");
                return;
            }

            if (_typeFilter == "pinned") ApplyFilters();
        }
        catch (Exception ex)
        {
            tool.IsPinned = previous;
            App.LogUiError("AllToolsPage.PinButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not save your pinned tools.", InfoBarSeverity.Error, "Pin not changed");
        }
    }
}
