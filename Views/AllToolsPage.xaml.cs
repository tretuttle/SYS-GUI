using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Controls.Tabular;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.System;

namespace SysinternalsHub.Views;

public sealed partial class AllToolsPage : Page
{
    private readonly record struct AllToolsFilterState(
        string ViewMode,
        bool GroupByCategory,
        string TypeFilter,
        SysinternalsCategory? CategoryFilter,
        string SearchQuery);

    private static readonly Dictionary<int, AllToolsFilterState> s_stateByDepth = new();
    private static string s_preferredViewMode = "cards";
    private static bool s_preferredGroupByCategory;

    private readonly ObservableCollection<ToolInfo> _filteredTools = new();
    private readonly TableViewSource _tableSource;

    private string _typeFilter = "all";
    private string _viewMode = "cards";
    private bool _groupByCategory;
    private SysinternalsCategory? _categoryFilter;
    private int _navigationDepth;
    private bool _initializing = true;
    private bool _pageLoaded;
    private bool _hasEmptyResults;

    public AllToolsPage()
    {
        InitializeComponent();
        PopulateCategories();

        _tableSource = TableViewSource.From(_filteredTools);
        _tableSource.IsLiveShaping = true;
        ToolsTableView.ItemsSource = _tableSource;

        _initializing = false;
        Loaded += AllToolsPage_Loaded;
        Unloaded += AllToolsPage_Unloaded;
    }

    private void AllToolsPage_Loaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;

        // Re-apply Segmented selection after template load so CommunityToolkit Segmented
        // never clobbers restored ViewMode/TypeFilter state back to index 0.
        _initializing = true;
        try
        {
            SyncSegmentedControlsToState();
            SyncFilterControlsToState();
        }
        finally
        {
            _initializing = false;
            _pageLoaded = true;
        }

        UpdateViewModeVisibility();
    }

    private void AllToolsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _pageLoaded = false;
        App.Discovery.Changed -= Discovery_Changed;
        ToolsTableView.ItemsSource = null;
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(ApplyFilters);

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
            var staleDepths = s_stateByDepth.Keys.Where(k => k >= _navigationDepth).ToList();
            foreach (var depth in staleDepths)
            {
                s_stateByDepth.Remove(depth);
            }

            _viewMode = s_preferredViewMode;
            _groupByCategory = s_preferredGroupByCategory;
            _categoryFilter = null;
            _typeFilter = "all";
            FilterBox.Text = string.Empty;

            if (e.Parameter is AllToolsNavigationArgs args)
            {
                if (args.Category is SysinternalsCategory cat)
                {
                    _categoryFilter = cat;
                }

                if (!string.IsNullOrWhiteSpace(args.SearchQuery))
                {
                    FilterBox.Text = args.SearchQuery;
                }
            }
        }
        else if (s_stateByDepth.TryGetValue(_navigationDepth, out var saved))
        {
            _viewMode = saved.ViewMode;
            _groupByCategory = saved.GroupByCategory;
            _typeFilter = saved.TypeFilter;
            _categoryFilter = saved.CategoryFilter;
            FilterBox.Text = saved.SearchQuery;
        }
        else
        {
            _viewMode = s_preferredViewMode;
            _groupByCategory = s_preferredGroupByCategory;
            _categoryFilter = null;
            _typeFilter = "all";
            FilterBox.Text = string.Empty;

            if (e.Parameter is AllToolsNavigationArgs args)
            {
                if (args.Category is SysinternalsCategory cat)
                {
                    _categoryFilter = cat;
                }
                if (!string.IsNullOrWhiteSpace(args.SearchQuery))
                {
                    FilterBox.Text = args.SearchQuery;
                }
            }
        }

        GroupByCategoryToggle.IsChecked = _groupByCategory;
        SyncSegmentedControlsToState();
        SyncFilterControlsToState();
        ApplyTableGrouping(_groupByCategory);

        _initializing = false;
        ApplyFilters();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        SaveSessionState();
    }

    private void SaveSessionState()
    {
        s_preferredViewMode = _viewMode;
        s_preferredGroupByCategory = _groupByCategory;
        s_stateByDepth[_navigationDepth] = new AllToolsFilterState(
            ViewMode: _viewMode,
            GroupByCategory: _groupByCategory,
            TypeFilter: _typeFilter,
            CategoryFilter: _categoryFilter,
            SearchQuery: FilterBox?.Text ?? string.Empty);
    }

    private void SyncSegmentedControlsToState()
    {
        ViewModeSegmented.SelectedIndex = _viewMode == "table" ? 1 : 0;
        TypeSegmented.SelectedIndex = _typeFilter switch
        {
            "gui" => 1,
            "cli" => 2,
            "pinned" => 3,
            _ => 0
        };
    }

    private void SyncFilterControlsToState()
    {
        TypeSegmented.SelectedIndex = _typeFilter switch
        {
            "gui" => 1,
            "cli" => 2,
            "pinned" => 3,
            _ => 0
        };

        CategoryComboBox.SelectedIndex = 0;
        if (_categoryFilter is SysinternalsCategory cat)
        {
            for (int i = 0; i < CategoryComboBox.Items.Count; i++)
            {
                if (CategoryComboBox.Items[i] is ComboBoxItem ci && ci.Tag is SysinternalsCategory c && c == cat)
                {
                    CategoryComboBox.SelectedIndex = i;
                    break;
                }
            }
        }
    }

    private void FilterBarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wrapFilter = e.NewSize.Width < 740;
        Grid.SetRow(FilterBox, wrapFilter ? 1 : 0);
        Grid.SetColumn(FilterBox, wrapFilter ? 0 : 2);
        Grid.SetColumnSpan(FilterBox, wrapFilter ? 3 : 1);
    }

    private void ApplyFilters()
    {
        if (_initializing || ToolsGridRepeater is null) return;

        var query = FilterBox.Text?.Trim() ?? string.Empty;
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

        if (!string.IsNullOrEmpty(query))
        {
            items = items.Where(t =>
                t.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.ExecutableName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.ShortDescription.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        var result = items
            .OrderByDescending(t => t.IsGui)
            .ThenBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _hasEmptyResults = result.Count == 0;
        ToolsGridRepeater.ItemsSource = result;
        SyncFilteredCollection(result);
        UpdateViewModeVisibility();
        SaveSessionState();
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

    /// <summary>
    /// Mutates _filteredTools in place so TableViewSource preserves the user's active column sort.
    /// </summary>
    private void SyncFilteredCollection(List<ToolInfo> desired)
    {
        var desiredSet = new HashSet<ToolInfo>(desired);
        for (int i = _filteredTools.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(_filteredTools[i]))
            {
                _filteredTools.RemoveAt(i);
            }
        }

        var existingSet = new HashSet<ToolInfo>(_filteredTools);
        foreach (var tool in desired)
        {
            if (!existingSet.Contains(tool))
            {
                _filteredTools.Add(tool);
            }
        }
    }

    private void ApplyTableGrouping(bool groupByCategory)
    {
        if (groupByCategory)
        {
            _tableSource.GroupBy(obj => obj is ToolInfo t ? t.CategoryName : string.Empty);
        }
        else
        {
            _tableSource.ClearGroupBy();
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

        if (_hasEmptyResults)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            CardsScrollViewer.Visibility = Visibility.Collapsed;
            ToolsTableContainer.Visibility = Visibility.Collapsed;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        CardsScrollViewer.Visibility = isTable ? Visibility.Collapsed : Visibility.Visible;
        ToolsTableContainer.Visibility = isTable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ViewModeSegmented_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || !_pageLoaded) return;
        if (ViewModeSegmented.SelectedItem is SegmentedItem item && item.Tag is string tag)
        {
            _viewMode = tag;
            UpdateViewModeVisibility();
            SaveSessionState();
        }
    }

    private void GroupByCategoryToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _groupByCategory = GroupByCategoryToggle.IsChecked == true;
        ApplyTableGrouping(_groupByCategory);
        SaveSessionState();
    }

    private void ToolCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionHelper.AttachSpringHover(el, 1.022f, -2.5f);
        }
    }

    private void ToolCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }
        if (sender is FrameworkElement { Tag: ToolInfo tool })
        {
            e.Handled = true;
            App.MainWindowInstance?.NavigateToTool(tool);
        }
    }

    private void ToolsTableView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        var row = FindAncestorTableViewRow(source);
        if (row is null || IsInsideButton(source))
        {
            return;
        }
        if ((row.DataContext as ToolInfo ?? ToolsTableView.SelectedItem as ToolInfo) is ToolInfo tool)
        {
            e.Handled = true;
            App.MainWindowInstance?.NavigateToTool(tool);
        }
    }

    private void ToolsTableView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var source = e.OriginalSource as DependencyObject;
        var row = FindAncestorTableViewRow(source);
        if (row is null || IsInsideButton(source))
        {
            return;
        }
        if ((row.DataContext as ToolInfo ?? ToolsTableView.SelectedItem as ToolInfo) is ToolInfo tool)
        {
            e.Handled = true;
            App.MainWindowInstance?.NavigateToTool(tool);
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

    private void ClearFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        _initializing = true;
        _typeFilter = "all";
        _categoryFilter = null;
        FilterBox.Text = string.Empty;
        SyncFilterControlsToState();
        _initializing = false;
        ApplyFilters();
    }

    private void TypeSegmented_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || !_pageLoaded) return;
        if (TypeSegmented.SelectedItem is SegmentedItem item && item.Tag is string tag)
        {
            _typeFilter = tag;
            ApplyFilters();
        }
    }

    private void CategoryComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (CategoryComboBox.SelectedItem is ComboBoxItem ci)
        {
            _categoryFilter = ci.Tag is SysinternalsCategory cat ? cat : null;
            ApplyFilters();
        }
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_initializing) return;
        ApplyFilters();
    }

    private async void LaunchButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement { Tag: ToolInfo tool })
            {
                var res = await App.Launcher.LaunchToolAsync(tool);
                if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("AllToolsPage.LaunchButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility.", InfoBarSeverity.Warning);
        }
    }

    private async void LaunchAdminButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement { Tag: ToolInfo tool })
            {
                var res = await App.Launcher.LaunchToolAsync(tool, forceElevated: true);
                if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("AllToolsPage.LaunchAdminButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility as Administrator.", InfoBarSeverity.Warning);
        }
    }

    private void DetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool })
        {
            App.MainWindowInstance?.NavigateToTool(tool);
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
                App.MainWindowInstance?.ShowToast("Could not update pinned tools in SysHub Runner.", InfoBarSeverity.Warning);
                return;
            }

            App.MainWindowInstance?.ShowToast(
                next ? $"Pinned {tool.DisplayName} to Quick Access." : $"Unpinned {tool.DisplayName}.",
                InfoBarSeverity.Informational);
            if (_typeFilter == "pinned") ApplyFilters();
        }
        catch (Exception ex)
        {
            tool.IsPinned = previous;
            App.LogUiError("AllToolsPage.PinButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not update pinned tools in SysHub Runner.", InfoBarSeverity.Warning);
        }
    }
}
