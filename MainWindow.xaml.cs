using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using SysinternalsHub.Views;
using Windows.Graphics;
using WinRT;
using WinRT.Interop;

namespace SysinternalsHub;

public sealed partial class MainWindow : Window
{
    private const int SW_RESTORE = 9;
    private const int DefaultLogicalWidth = 1320;
    private const int DefaultLogicalHeight = 860;
    private const int MinLogicalWidth = 920;
    private const int MinLogicalHeight = 600;

    private readonly Dictionary<string, NavigationViewItem> _navItemsByTag = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _headlessCaptureMode;
    private readonly bool _noActivateMode;
    private MicaController? _headlessMicaController;
    private SystemBackdropConfiguration? _headlessBackdropConfig;
    private AppBackdropPreference? _appliedBackdrop;
    private DispatcherTimer? _toastTimer;
    private bool _allowClose;
    private bool _closingInProgress;
    private bool _xamlRootChangedHooked;
    private XamlRoot? _hookedXamlRoot;
    private bool? _paneOpenBeforeTour;
    private object? _currentNavParam;

    internal Frame MainContentFrame => ContentFrame;

    public MainWindow(bool headlessCaptureMode = false, bool noActivateMode = false, string? initialTarget = null)
    {
        _headlessCaptureMode = headlessCaptureMode;
        _noActivateMode = headlessCaptureMode || noActivateMode;
        InitializeComponent();

        ConfigureWindowChrome();
        ApplyThemeAndBackdrop();
        PopulateSidebarCategories();

        App.Launcher.ToolLaunched += Launcher_ToolLaunched;
        App.Launcher.AcquireExit += Launcher_AcquireExit;
        App.Discovery.Changed += Discovery_Changed;
        App.Settings.SettingsChanged += Settings_Changed;
        App.Runner.UiActivate += Runner_UiActivate;
        App.Runner.AppQuitting += Runner_AppQuitting;

        NavigateToTag(string.IsNullOrWhiteSpace(initialTarget) ? "home" : initialTarget);
    }

    private void Launcher_ToolLaunched(object? sender, RunnerToolLaunchedEvent ev)
        => DispatcherQueue.TryEnqueue(() => ShowToast(ev.DisplayName, InfoBarSeverity.Success, "Launched"));

    private void Launcher_AcquireExit(RunnerAcquireExitEvent ev)
        => DispatcherQueue.TryEnqueue(() => HandleAcquireExitToast(ev));

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(PopulateSidebarCategories);

    private void Settings_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(ApplyThemeAndBackdrop);

    private void Runner_UiActivate(RunnerUiActivateEvent ev)
        => DispatcherQueue.TryEnqueue(() => HandleUiActivate(ev.Target));

    private void Runner_AppQuitting(RunnerAppQuittingEvent ev)
        => DispatcherQueue.TryEnqueue(ForceCloseFromRunner);

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        UpdateTitleBarRegions();
        var curWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this)));
        ApplyMinimumWindowSize(curWindow, sender.RasterizationScale);
    }

    public void ShowHeadlessBehindWindows()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        const int GWL_EXSTYLE = -20;
        const nint WS_EX_NOACTIVATE = 0x08000000;
        const nint WS_EX_TOOLWINDOW = 0x00000080;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint SWP_SHOWWINDOW = 0x0040;
        IntPtr HWND_BOTTOM = new(1);

        var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        uint dpi = GetDpiForWindow(hwnd);
        double dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;

        int targetW = (int)Math.Round(DefaultLogicalWidth * dpiScale);
        int targetH = (int)Math.Round(DefaultLogicalHeight * dpiScale);

        var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
        if (displayArea is not null)
        {
            var work = displayArea.WorkArea;
            targetW = Math.Min(targetW, work.Width);
            targetH = Math.Min(targetH, work.Height);

            int x = work.X + Math.Max(0, (work.Width - targetW) / 2);
            int y = work.Y + Math.Max(0, (work.Height - targetH) / 2);
            appWindow.MoveAndResize(new RectInt32(x, y, targetW, targetH));
        }
        else
        {
            appWindow.Resize(new SizeInt32(targetW, targetH));
        }

        ApplyMinimumWindowSize(appWindow, dpiScale);

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            appWindow.SetIcon(icoPath);
        }

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SysHubLogo.png");
        if (File.Exists(logoPath))
        {
            TitleBarIcon.Source = new BitmapImage(new Uri(logoPath));
        }

        if (App.Discovery.InstallInfo.IsRunningElevated)
        {
            Title = "Administrator: SysHub";
            TitleBarText.Text = "Administrator: SysHub";
        }

        UpdateAllToolsBadge(App.Discovery.Tools.Count);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
            appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        }

        AppTitleBar.Loaded += (_, _) =>
        {
            if (!_xamlRootChangedHooked && AppTitleBar.XamlRoot is not null)
            {
                _xamlRootChangedHooked = true;
                _hookedXamlRoot = AppTitleBar.XamlRoot;
                _hookedXamlRoot.Changed += XamlRoot_Changed;
            }
            UpdateTitleBarRegions();
        };
        AppTitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        GlobalSearchBox.SizeChanged += (_, _) => UpdateTitleBarRegions();
        HeaderActionsPanel.SizeChanged += (_, _) => UpdateTitleBarRegions();
        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionButtonColors();

        appWindow.Closing += AppWindow_Closing;
    }

    private static void ApplyMinimumWindowSize(AppWindow appWindow, double scale)
    {
        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            double safeScale = Math.Max(1.0, scale);
            int minW = (int)Math.Round(MinLogicalWidth * safeScale);
            int minH = (int)Math.Round(MinLogicalHeight * safeScale);

            var displayArea = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
            if (displayArea is not null)
            {
                var work = displayArea.WorkArea;
                minW = Math.Min(minW, Math.Max(320, work.Width - 40));
                minH = Math.Min(minH, Math.Max(320, work.Height - 40));
            }

            presenter.PreferredMinimumWidth = minW;
            presenter.PreferredMinimumHeight = minH;
        }
    }

    private void UpdateAllToolsBadge(int count)
    {
        AllToolsBadge.Value = count;
        AllToolsBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTitleBarRegions()
    {
        if (AppTitleBar.XamlRoot is null) return;
        var scale = AppTitleBar.XamlRoot.RasterizationScale;
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            RightPaddingColumn.Width = new GridLength(appWindow.TitleBar.RightInset / scale);
        }

        var rects = new List<RectInt32>();
        AddPassthroughRect(rects, GlobalSearchBox, scale);
        AddPassthroughRect(rects, HeaderActionsPanel, scale);

        var nonClientInputSrc = InputNonClientPointerSource.GetForWindowId(windowId);
        nonClientInputSrc.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
    }

    private static void AddPassthroughRect(List<RectInt32> rects, FrameworkElement element, double scale)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
        var transform = element.TransformToVisual(null);
        var bounds = transform.TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        rects.Add(new RectInt32(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale)));
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            CleanupAndReleaseResources();
            return;
        }

        args.Cancel = true;
        if (_closingInProgress) return;
        _closingInProgress = true;
        _ = HandleUserCloseAsync();
    }

    private async Task HandleUserCloseAsync()
    {
        try
        {
            if (!_headlessCaptureMode &&
                App.Launcher.IsAcquireActive &&
                !App.Settings.Current.MinimizeToTray &&
                RootGrid.XamlRoot is not null)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = "Installation in progress",
                    Content = "A Microsoft Sysinternals Suite WinGet installation is currently running. If you close this window now, SysHub Runner will finish the installation in the background and then exit. Close window?",
                    PrimaryButtonText = "Close window",
                    CloseButtonText = "Keep open",
                    DefaultButton = ContentDialogButton.Close
                };
                var result = await dialog.ShowAsync();
                if (result != ContentDialogResult.Primary)
                {
                    _closingInProgress = false;
                    return;
                }
            }

            await App.Runner.SendUiClosingAsync("user_close");
            _allowClose = true;
            CleanupAndReleaseResources();
            Close();
        }
        catch
        {
            _allowClose = true;
            CleanupAndReleaseResources();
            Close();
        }
    }

    public void ForceCloseFromRunner()
    {
        if (_allowClose) return;
        _allowClose = true;
        _closingInProgress = true;
        CleanupAndReleaseResources();
        Close();
    }

    private void CleanupAndReleaseResources()
    {
        if (App.Launcher is not null)
        {
            App.Launcher.ToolLaunched -= Launcher_ToolLaunched;
            App.Launcher.AcquireExit -= Launcher_AcquireExit;
        }
        if (App.Discovery is not null)
        {
            App.Discovery.Changed -= Discovery_Changed;
        }
        if (App.Settings is not null)
        {
            App.Settings.SettingsChanged -= Settings_Changed;
        }
        if (App.Runner is not null)
        {
            App.Runner.UiActivate -= Runner_UiActivate;
            App.Runner.AppQuitting -= Runner_AppQuitting;
        }
        if (_hookedXamlRoot is not null)
        {
            try
            {
                _hookedXamlRoot.Changed -= XamlRoot_Changed;
            }
            catch
            {
                // Ignore if XamlRoot is already torn down during window close
            }
            _hookedXamlRoot = null;
            _xamlRootChangedHooked = false;
        }

        _toastTimer?.Stop();
        App.Inspector?.Dispose();
        App.MonitorStore?.Dispose();
        _headlessMicaController?.Dispose();
        _headlessMicaController = null;
        App.Runner?.Dispose();
    }

    private void HandleAcquireExitToast(RunnerAcquireExitEvent ev)
    {
        if (ev.Cancelled)
        {
            ShowToast("Sysinternals WinGet operation cancelled.", InfoBarSeverity.Informational, "Cancelled");
            return;
        }

        if (ev.ExitCode == 0)
        {
            string msg = !string.IsNullOrWhiteSpace(ev.Message)
                ? ev.Message
                : $"Detected {App.Discovery.Tools.Count} official Sysinternals tools.";
            ShowToast(msg, InfoBarSeverity.Success, "WinGet complete");
            return;
        }

        string errMsg = !string.IsNullOrWhiteSpace(ev.Message)
            ? ev.Message
            : $"WinGet exited with code {ev.ExitCode}.";
        ShowToast(errMsg, InfoBarSeverity.Warning, "WinGet notice");
    }

    private void HandleUiActivate(string? target)
    {
        if (!_noActivateMode)
        {
            RestoreAndFocusWindow();
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            NavigateToTag(target);
        }
    }

    public void RestoreAndFocusWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        appWindow.Show();
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }
        SetForegroundWindow(hwnd);
        Activate();
    }

    internal void SetThemeForHeadlessCapture(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        if (_headlessBackdropConfig is not null)
        {
            _headlessBackdropConfig.Theme = theme == ElementTheme.Light
                ? SystemBackdropTheme.Light
                : SystemBackdropTheme.Dark;
            _headlessMicaController?.SetSystemBackdropConfiguration(_headlessBackdropConfig);
        }
        UpdateCaptionButtonColors();
    }

    public void ApplyThemeAndBackdrop()
    {
        var themeSetting = App.Settings.Current.ThemePreference;

        if (_headlessCaptureMode)
        {
            var requested = themeSetting switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                _ => ElementTheme.Dark
            };
            RootGrid.RequestedTheme = requested;
            if (_headlessMicaController is null && MicaController.IsSupported())
            {
                _headlessBackdropConfig = new SystemBackdropConfiguration
                {
                    IsInputActive = true,
                    Theme = requested == ElementTheme.Light
                        ? SystemBackdropTheme.Light
                        : SystemBackdropTheme.Dark
                };
                _headlessMicaController = new MicaController { Kind = MicaKind.BaseAlt };
                _headlessMicaController.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>());
                _headlessMicaController.SetSystemBackdropConfiguration(_headlessBackdropConfig);
            }
            else if (_headlessBackdropConfig is not null)
            {
                _headlessBackdropConfig.Theme = requested == ElementTheme.Light
                    ? SystemBackdropTheme.Light
                    : SystemBackdropTheme.Dark;
                _headlessMicaController?.SetSystemBackdropConfiguration(_headlessBackdropConfig);
            }
            UpdateCaptionButtonColors();
            return;
        }

        RootGrid.RequestedTheme = themeSetting switch
        {
            AppThemePreference.Dark => ElementTheme.Dark,
            AppThemePreference.Light => ElementTheme.Light,
            _ => ElementTheme.Default
        };

        var backdropSetting = App.Settings.Current.BackdropPreference;
        if (_appliedBackdrop != backdropSetting)
        {
            _appliedBackdrop = backdropSetting;
            SystemBackdrop = backdropSetting switch
            {
                AppBackdropPreference.Mica => new MicaBackdrop { Kind = MicaKind.Base },
                AppBackdropPreference.Acrylic => new DesktopAcrylicBackdrop(),
                _ => new MicaBackdrop { Kind = MicaKind.BaseAlt }
            };
        }

        UpdateCaptionButtonColors();
    }

    private void UpdateCaptionButtonColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var hwnd = WindowNative.GetWindowHandle(this);
        var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        var isDark = RootGrid.RequestedTheme == ElementTheme.Dark
            || (RootGrid.RequestedTheme == ElementTheme.Default && RootGrid.ActualTheme == ElementTheme.Dark);

        var fg = isDark ? Colors.White : Colors.Black;
        appWindow.TitleBar.ButtonForegroundColor = fg;
        appWindow.TitleBar.ButtonHoverForegroundColor = fg;
        appWindow.TitleBar.ButtonPressedForegroundColor = fg;
        appWindow.TitleBar.ButtonInactiveForegroundColor = isDark
            ? Windows.UI.Color.FromArgb(160, 255, 255, 255)
            : Windows.UI.Color.FromArgb(160, 0, 0, 0);
        appWindow.TitleBar.ButtonHoverBackgroundColor = isDark
            ? Windows.UI.Color.FromArgb(30, 255, 255, 255)
            : Windows.UI.Color.FromArgb(20, 0, 0, 0);
        appWindow.TitleBar.ButtonPressedBackgroundColor = isDark
            ? Windows.UI.Color.FromArgb(45, 255, 255, 255)
            : Windows.UI.Color.FromArgb(32, 0, 0, 0);
    }

    private int ResolveStaticNavItemCount()
    {
        int sepIndex = NavView.MenuItems.IndexOf(NavCategoriesSeparator);
        if (sepIndex >= 0) return sepIndex + 1;

        for (int i = 0; i < NavView.MenuItems.Count; i++)
        {
            if (NavView.MenuItems[i] is NavigationViewItemSeparator)
            {
                return i + 1;
            }
        }

        return NavView.MenuItems.Count;
    }

    public void PopulateSidebarCategories()
    {
        int staticItemCount = ResolveStaticNavItemCount();

        var expandedCatTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = staticItemCount; i < NavView.MenuItems.Count; i++)
        {
            if (NavView.MenuItems[i] is NavigationViewItem existingCat &&
                existingCat.IsExpanded &&
                existingCat.Tag is string catTag)
            {
                expandedCatTags.Add(catTag);
            }
        }
        string? selectedTag = (NavView.SelectedItem as NavigationViewItem)?.Tag as string;

        while (NavView.MenuItems.Count > staticItemCount)
        {
            NavView.MenuItems.RemoveAt(NavView.MenuItems.Count - 1);
        }

        _navItemsByTag.Clear();
        for (int i = 0; i < staticItemCount && i < NavView.MenuItems.Count; i++)
        {
            if (NavView.MenuItems[i] is NavigationViewItem staticItem && staticItem.Tag is string sTag)
            {
                _navItemsByTag[sTag] = staticItem;
            }
        }
        foreach (var footerObj in NavView.FooterMenuItems)
        {
            if (footerObj is NavigationViewItem fi && fi.Tag is string fTag)
            {
                _navItemsByTag[fTag] = fi;
            }
        }

        UpdateAllToolsBadge(App.Discovery.Tools.Count);

        foreach (var catMeta in CategoryMeta.All)
        {
            var catTools = App.Discovery.Tools
                .Where(t => t.Category == catMeta.Category)
                .OrderByDescending(t => t.IsGui)
                .ThenBy(t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var catTag = $"cat:{catMeta.Key}";
            var catItem = new NavigationViewItem
            {
                Content = catMeta.DisplayName,
                Tag = catTag,
                Icon = new FontIcon { Glyph = catMeta.Glyph },
                SelectsOnInvoked = true,
                IsExpanded = expandedCatTags.Contains(catTag)
            };

            foreach (var tool in catTools)
            {
                var toolTag = $"tool:{tool.Id}";
                IconElement iconEl = tool.HasCustomIcon && !string.IsNullOrEmpty(tool.IconPath)
                    ? new ImageIcon { Source = new BitmapImage(new Uri(tool.IconPath)) }
                    : new FontIcon { Glyph = tool.FallbackGlyph, FontSize = 14 };

                var childItem = new NavigationViewItem
                {
                    Content = tool.DisplayName,
                    Tag = toolTag,
                    Icon = iconEl
                };
                ToolTipService.SetToolTip(childItem, $"{tool.DisplayName} ({tool.TypeBadgeText}) — {tool.ShortDescription}");

                catItem.MenuItems.Add(childItem);
                _navItemsByTag[toolTag] = childItem;
            }

            NavView.MenuItems.Add(catItem);
            _navItemsByTag[catTag] = catItem;
        }

        if (!string.IsNullOrEmpty(selectedTag))
        {
            SyncSelectedNavItem(selectedTag);
        }
    }

    private bool NavigateIfChanged(Type pageType, object? parameter, NavigationTransitionInfo transition)
    {
        if (ContentFrame.Content?.GetType() == pageType && Equals(_currentNavParam, parameter))
        {
            return false;
        }
        return ContentFrame.Navigate(pageType, parameter, transition);
    }

    public void NavigateToTag(string tag, object? parameter = null)
    {
        if (tag.Equals("home", StringComparison.OrdinalIgnoreCase))
        {
            NavigateIfChanged(typeof(HomePage), null, new EntranceNavigationTransitionInfo());
        }
        else if (tag.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            NavigateIfChanged(typeof(AllToolsPage), parameter, new EntranceNavigationTransitionInfo());
        }
        else if (tag.Equals("monitor", StringComparison.OrdinalIgnoreCase))
        {
            NavigateIfChanged(typeof(LiveMonitorPage), null, new EntranceNavigationTransitionInfo());
        }
        else if (tag.Equals("tour", StringComparison.OrdinalIgnoreCase))
        {
            NavigateIfChanged(typeof(WelcomeTourPage), parameter, new DrillInNavigationTransitionInfo());
        }
        else if (tag.Equals("settings", StringComparison.OrdinalIgnoreCase))
        {
            NavigateIfChanged(typeof(SettingsPage), null, new EntranceNavigationTransitionInfo());
        }
        else if (tag.Equals("openfolder", StringComparison.OrdinalIgnoreCase))
        {
            if (ContentFrame.Content is null)
            {
                ContentFrame.Navigate(typeof(HomePage), null, new EntranceNavigationTransitionInfo());
                SyncSelectedNavItem("home");
            }
            _ = OpenToolsFolderWithToastAsync();
            return;
        }
        else if (tag.StartsWith("cat:", StringComparison.OrdinalIgnoreCase))
        {
            var key = tag.Substring(4);
            var meta = CategoryMeta.All.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (meta is not null)
            {
                NavigateIfChanged(
                    typeof(AllToolsPage),
                    new AllToolsNavigationArgs(Category: meta.Category),
                    new EntranceNavigationTransitionInfo());
            }
            else if (ContentFrame.Content is null)
            {
                ContentFrame.Navigate(typeof(HomePage), null, new EntranceNavigationTransitionInfo());
                tag = "home";
            }
            else
            {
                return;
            }
        }
        else if (tag.StartsWith("tool:", StringComparison.OrdinalIgnoreCase))
        {
            var toolId = tag.Substring(5);
            if (App.Discovery.FindTool(toolId) is not null)
            {
                var navArg = new ToolDetailNavigationArgs(toolId, parameter as string);
                if (navArg.AutoRunArguments is not null)
                {
                    ContentFrame.Navigate(typeof(ToolDetailPage), navArg, new DrillInNavigationTransitionInfo());
                }
                else
                {
                    NavigateIfChanged(typeof(ToolDetailPage), navArg, new DrillInNavigationTransitionInfo());
                }
            }
            else if (ContentFrame.Content is null)
            {
                ContentFrame.Navigate(typeof(HomePage), null, new EntranceNavigationTransitionInfo());
                tag = "home";
            }
            else
            {
                ShowToast($"Tool '{toolId}' was not found.", InfoBarSeverity.Warning);
                return;
            }
        }
        else if (ContentFrame.Content is null)
        {
            ContentFrame.Navigate(typeof(HomePage), null, new EntranceNavigationTransitionInfo());
            tag = "home";
        }
        else
        {
            return;
        }

        SyncSelectedNavItem(tag);
    }

    private async Task OpenToolsFolderWithToastAsync()
    {
        try
        {
            var res = await App.Launcher.OpenToolsFolderAsync();
            ShowToast(
                res.Success ? "Opened Sysinternals Tools directory in File Explorer." : res.Message,
                res.Success ? InfoBarSeverity.Informational : InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("MainWindow.OpenToolsFolderWithToastAsync", ex);
            ShowToast("Could not open Sysinternals Tools folder.", InfoBarSeverity.Warning);
        }
    }

    public void NavigateToTool(ToolInfo tool, string? autoRunArguments = null)
    {
        NavigateToTag($"tool:{tool.Id}", autoRunArguments);
    }

    private void SyncSelectedNavItem(string tag)
    {
        if (_navItemsByTag.TryGetValue(tag, out var item))
        {
            NavView.SelectedItem = item;
        }
    }

    public void ShowToast(string message, InfoBarSeverity severity = InfoBarSeverity.Informational, string? title = null)
    {
        ToastInfoBar.Title = title ?? severity switch
        {
            InfoBarSeverity.Success => "Launched",
            InfoBarSeverity.Warning => "Notice",
            InfoBarSeverity.Error => "Error",
            _ => "SysHub"
        };
        ToastInfoBar.Message = message;
        ToastInfoBar.Severity = severity;
        ToastBackdrop.Visibility = Visibility.Visible;
        ToastInfoBar.IsOpen = true;

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastInfoBar.IsOpen = false;
            ToastBackdrop.Visibility = Visibility.Collapsed;
            _toastTimer?.Stop();
        };
        _toastTimer.Start();
    }

    private void ToastInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        ToastBackdrop.Visibility = Visibility.Collapsed;
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is string tag)
        {
            NavigateToTag(tag);
        }
    }

    private void NavView_BackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _currentNavParam = e.Parameter;
        NavView.IsBackEnabled = ContentFrame.CanGoBack;

        if (e.SourcePageType == typeof(WelcomeTourPage))
        {
            if (!_paneOpenBeforeTour.HasValue && NavView.DisplayMode == NavigationViewDisplayMode.Expanded)
            {
                _paneOpenBeforeTour = NavView.IsPaneOpen;
            }
            NavView.IsPaneOpen = false;
            SyncSelectedNavItem("tour");
            return;
        }

        if (_paneOpenBeforeTour.HasValue)
        {
            if (NavView.DisplayMode == NavigationViewDisplayMode.Expanded)
            {
                NavView.IsPaneOpen = _paneOpenBeforeTour.Value;
            }
            _paneOpenBeforeTour = null;
        }

        if (e.SourcePageType == typeof(HomePage)) SyncSelectedNavItem("home");
        else if (e.SourcePageType == typeof(LiveMonitorPage)) SyncSelectedNavItem("monitor");
        else if (e.SourcePageType == typeof(SettingsPage)) SyncSelectedNavItem("settings");
        else if (e.SourcePageType == typeof(AllToolsPage))
        {
            if (e.Parameter is AllToolsNavigationArgs a && a.Category is SysinternalsCategory cat)
                SyncSelectedNavItem($"cat:{CategoryMeta.For(cat).Key}");
            else
                SyncSelectedNavItem("all");
        }
        else if (e.SourcePageType == typeof(ToolDetailPage) && e.Parameter is ToolDetailNavigationArgs t)
        {
            SyncSelectedNavItem($"tool:{t.ToolId}");
        }
    }

    private void GlobalSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        var query = sender.Text.Trim();
        if (string.IsNullOrEmpty(query))
        {
            sender.ItemsSource = null;
            return;
        }

        var matches = App.Discovery.Tools
            .Where(t =>
                t.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.ExecutableName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.ShortDescription.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                t.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.DisplayName.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(t => t.IsGui)
            .Take(10)
            .ToList();

        sender.ItemsSource = matches;
    }

    private void GlobalSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is ToolInfo chosen)
        {
            sender.Text = string.Empty;
            sender.ItemsSource = null;
            NavigateToTool(chosen);
            return;
        }

        var query = args.QueryText?.Trim();
        if (!string.IsNullOrEmpty(query))
        {
            NavigateIfChanged(
                typeof(AllToolsPage),
                new AllToolsNavigationArgs(SearchQuery: query),
                new EntranceNavigationTransitionInfo());
        }
    }

    private async void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var isCurrentlyDark = RootGrid.ActualTheme == ElementTheme.Dark;
        var previousTheme = RootGrid.RequestedTheme;
        var nextTheme = isCurrentlyDark ? ElementTheme.Light : ElementTheme.Dark;
        var nextPreference = isCurrentlyDark ? AppThemePreference.Light : AppThemePreference.Dark;
        ThemeToggleButton.IsEnabled = false;
        try
        {
            RootGrid.RequestedTheme = nextTheme;
            UpdateCaptionButtonColors();

            bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch
            {
                Theme = nextPreference.ToString()
            });
            if (!ok)
            {
                RootGrid.RequestedTheme = previousTheme;
                ApplyThemeAndBackdrop();
                ShowToast("Failed to update theme setting.", InfoBarSeverity.Warning, "Settings error");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("MainWindow.ThemeToggleButton_Click", ex);
            RootGrid.RequestedTheme = previousTheme;
            ApplyThemeAndBackdrop();
            ShowToast("Failed to update theme setting.", InfoBarSeverity.Warning, "Settings error");
        }
        finally
        {
            ThemeToggleButton.IsEnabled = true;
        }
    }
}
