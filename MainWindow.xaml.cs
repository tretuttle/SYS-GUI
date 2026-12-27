using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using SysinternalsHub.Views;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace SysinternalsHub;

public sealed partial class MainWindow : Window
{
    private const int SW_RESTORE = 9;
    private const int DefaultLogicalWidth = 1320;
    private const int DefaultLogicalHeight = 860;
    private const int MinLogicalWidth = 640;
    private const int MinLogicalHeight = 600;
    private const int MaxToastsUntilClosed = 3;
    private const uint MinToastSeconds = 5;

    private sealed record ToastBehavior(string DefaultTitle, bool StaysUntilClosed);

    private static readonly Dictionary<InfoBarSeverity, ToastBehavior> s_toastBehaviors = new()
    {
        [InfoBarSeverity.Informational] = new("SysHub", StaysUntilClosed: false),
        [InfoBarSeverity.Success] = new("Launched", StaysUntilClosed: false),
        [InfoBarSeverity.Warning] = new("Notice", StaysUntilClosed: true),
        [InfoBarSeverity.Error] = new("Error", StaysUntilClosed: true)
    };

    private sealed record NavEntry(NavigationViewItem Item, NavigationViewItem? Category = null);

    private readonly Dictionary<string, NavEntry> _navEntriesByTag = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _headlessCaptureMode;
    private readonly bool _noActivateMode;
    private readonly ThemeSettings _themeSettings;
    private AppBackdropPreference? _appliedBackdrop;
    private readonly bool _keepsPlacement;
    private RectInt32 _restoredBounds;
    private bool _startMaximized;
    private bool _isMaximized;
    private bool _allowClose;
    private bool _closingInProgress;
    private XamlRoot? _hookedXamlRoot;
    private (int RightInset, double RasterizationScale) _titleBarFit;
    private bool _titleBarFitFailed;
    private object? _currentNavParam;
    private FrameworkElement? _focusedBeforeToasts;

    internal Frame MainContentFrame => ContentFrame;

    public MainWindow(bool headlessCaptureMode = false, bool noActivateMode = false, string? initialTarget = null)
    {
        _headlessCaptureMode = headlessCaptureMode;
        _noActivateMode = headlessCaptureMode || noActivateMode;
        bool isNamedInstance = UiLocalStateStore.ResolveInstanceName(Environment.GetCommandLineArgs()) is not null;
        _keepsPlacement = !_headlessCaptureMode && (!_noActivateMode || isNamedInstance);
        if (_noActivateMode && SetWindowsHookEx(WH_CBT, s_refuseActivation, 0, GetCurrentThreadId()) == 0)
        {
            App.LogUiError($"SetWindowsHookEx failed with error {Marshal.GetLastWin32Error()}. This no-activate run can take the foreground.");
        }
        InitializeComponent();

        _themeSettings = ThemeSettings.CreateForWindowId(AppWindow.Id);
        _themeSettings.Changed += (_, _) => DispatcherQueue.TryEnqueue(UpdateCaptionButtonColors);
        ConfigureWindowChrome();
        ApplyThemeAndBackdrop();
        PopulateSidebarCategories();

        App.Launcher.ToolLaunched += Launcher_ToolLaunched;
        App.Launcher.ToolLaunchFailed += Launcher_ToolLaunchFailed;
        App.Launcher.AcquireExit += Launcher_AcquireExit;
        App.Discovery.Changed += Discovery_Changed;
        App.Settings.SettingsChanged += Settings_Changed;
        App.Runner.UiActivate += Runner_UiActivate;
        App.Runner.AppQuitting += Runner_AppQuitting;

        NavigateToTag(string.IsNullOrWhiteSpace(initialTarget) ? "home" : initialTarget);
    }

    private void Launcher_ToolLaunched(object? sender, RunnerToolLaunchedEvent ev)
        => DispatcherQueue.TryEnqueue(() => ShowToast(ev.DisplayName, InfoBarSeverity.Success, "Launched"));

    private void Launcher_ToolLaunchFailed(object? sender, RunnerToolLaunchFailedEvent ev)
        => DispatcherQueue.TryEnqueue(() =>
        {
            var title = ev.ToolId == "tools_folder"
                ? "Could not open tools folder"
                : string.IsNullOrWhiteSpace(ev.DisplayName)
                    ? "Could not launch tool"
                    : $"Could not launch {ev.DisplayName}";
            var severity = string.Equals(ev.ErrorCode, "uac_cancelled", StringComparison.Ordinal)
                ? InfoBarSeverity.Warning
                : InfoBarSeverity.Error;
            ShowToast(ev.Message, severity, title);
        });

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
        var curWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(this)));
        ApplyMinimumWindowSize(curWindow, sender.RasterizationScale);
        FitTitleBarToScale();
    }

    // WinUI's TitleBar sets the width of the column under the caption buttons once, and reads RightInset, which is in
    // physical pixels, as effective pixels (microsoft-ui-xaml issue 10344). Its click regions miss a scale change too.
    private void FitTitleBarToScale()
    {
        if (_titleBarFitFailed || AppTitleBar.XamlRoot is not { } xamlRoot) return;
        try
        {
            if (UiLocalStateStore.ComputeTitleBarPaddingWidth(AppWindow.TitleBar.RightInset, xamlRoot.RasterizationScale) is not { } width) return;
            var fit = (AppWindow.TitleBar.RightInset, xamlRoot.RasterizationScale);
            if (fit == _titleBarFit) return;

            AppTitleBar.ApplyTemplate();
            var templateRoot = VisualTreeHelper.GetChild(AppTitleBar, 0) as FrameworkElement;
            var insetColumn = templateRoot?.FindName("RightPaddingColumn") as ColumnDefinition
                ?? throw new InvalidOperationException("The TitleBar template has no column named RightPaddingColumn.");

            insetColumn.Width = new GridLength(width);
            AppTitleBar.RecomputeDragRegions();
            _titleBarFit = fit;
        }
        catch (Exception ex)
        {
            _titleBarFitFailed = true;
            App.LogUiError("MainWindow.FitTitleBarToScale", ex);
        }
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

    private const int WH_CBT = 5;
    private const int HCBT_ACTIVATE = 5;
    private const int HCBT_SETFOCUS = 9;

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    // A focus change inside WinUI, or a UI Automation client acting on a control, brings even a WS_EX_NOACTIVATE
    // window to the foreground. Windows asks this hook first, and 1 refuses the request.
    private static readonly HookProc s_refuseActivation = (code, wParam, lParam)
        => code is HCBT_ACTIVATE or HCBT_SETFOCUS ? 1 : CallNextHookEx(0, code, wParam, lParam);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int idHook, HookProc proc, nint module, uint threadId);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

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
    private static extern IntPtr GetForegroundWindow();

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

        PlaceWindow(appWindow);
        ApplyMinimumWindowSize(appWindow, GetWindowScale());

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            appWindow.SetIcon(icoPath);
        }

        var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "SysHubLogo.png");
        if (File.Exists(logoPath))
        {
            AppTitleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(logoPath)) };
        }

        if (App.Discovery.InstallInfo.IsRunningElevated)
        {
            Title = "Administrator: SysHub";
            AppTitleBar.Title = Title;
        }

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }

        // Loading comes before the first layout, where a TitleBar that finds too little room hides its title.
        AppTitleBar.Loading += (_, _) => FitTitleBarToScale();
        AppTitleBar.SizeChanged += (_, _) => FitTitleBarToScale();
        NavView.Loaded += (_, _) => SetNavigationLandmark();
        RootGrid.Loaded += (_, _) =>
        {
            _hookedXamlRoot = RootGrid.XamlRoot;
            _hookedXamlRoot.Changed += XamlRoot_Changed;
            FitTitleBarToScale();
            (FocusManager.FindFirstFocusableElement(ContentFrame) as Control)?.Focus(FocusState.Programmatic);
        };
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_PointerPressed), handledEventsToo: true);
        RootGrid.ActualThemeChanged += (_, _) => ShowCurrentTheme();

        appWindow.Closing += AppWindow_Closing;
    }

    private void PlaceWindow(AppWindow appWindow)
    {
        if (FitSavedPlacement() is { } onItsDisplay)
        {
            // Windows can rescale a window during a move to a display with a different scale. This move gets it there,
            // and the next one, fitted at that display's scale, sets its bounds. WinUI's PlacementEx does the same.
            appWindow.MoveAndResize(ToRect(onItsDisplay));
        }

        var fitted = FitSavedPlacement();
        _startMaximized = fitted is { IsMaximized: true };
        _restoredBounds = fitted is null ? GetDefaultBounds(appWindow, GetWindowScale()) : ToRect(fitted);
        appWindow.MoveAndResize(_restoredBounds);
        appWindow.Changed += (window, _) =>
        {
            RememberPlacement(window);
            FitTitleBarToScale();
        };
    }

    private void SetNavigationLandmark()
    {
        if (VisualTreeHelper.GetChild(NavView, 0) is FrameworkElement root
            && root.FindName("PaneContentGrid") is UIElement pane)
        {
            AutomationProperties.SetLandmarkType(pane, AutomationLandmarkType.Navigation);
            AutomationProperties.SetName(pane, "Main navigation");
        }
    }

    private void RememberPlacement(AppWindow window)
    {
        if (window.Presenter is not OverlappedPresenter presenter || presenter.State == OverlappedPresenterState.Minimized) return;

        _isMaximized = presenter.State == OverlappedPresenterState.Maximized;
        if (_isMaximized)
        {
            var display = DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest);
            if (display is not null)
            {
                _restoredBounds = UiLocalStateStore.FitMaximizedBoundsToDisplay(_restoredBounds, display.WorkArea);
            }
        }
        else
        {
            _restoredBounds = new RectInt32(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height);
        }
    }

    private WindowPlacement? FitSavedPlacement()
    {
        if (!_keepsPlacement || UiLocalStateStore.Shared.Current.Window is not { } saved) return null;
        double scale = GetWindowScale();
        return UiLocalStateStore.FitToWorkAreas(
            saved,
            GetWorkAreas(),
            (int)Math.Round(MinLogicalWidth * scale),
            (int)Math.Round(MinLogicalHeight * scale));
    }

    private static RectInt32 ToRect(WindowPlacement placement)
        => new(placement.X, placement.Y, placement.Width, placement.Height);

    private double GetWindowScale()
    {
        uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private static IEnumerable<RectInt32> GetWorkAreas()
    {
        var displays = DisplayArea.FindAll();
        for (int i = 0; i < displays.Count; i++)
        {
            yield return displays[i].WorkArea;
        }
    }

    private static RectInt32 GetDefaultBounds(AppWindow appWindow, double scale)
    {
        var work = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min((int)Math.Round(DefaultLogicalWidth * scale), work.Width);
        int height = Math.Min((int)Math.Round(DefaultLogicalHeight * scale), work.Height);
        return new RectInt32(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height);
    }

    public void MaximizeIfSaved()
    {
        if (_startMaximized && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.Maximize();
        }
    }

    private void SavePlacement()
    {
        if (!_keepsPlacement) return;
        RememberPlacement(AppWindow);
        var placement = new WindowPlacement(
            _restoredBounds.X, _restoredBounds.Y, _restoredBounds.Width, _restoredBounds.Height, _isMaximized);
        UiLocalStateStore.Shared.Update(state => state.Window = placement);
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
                    RequestedTheme = RootGrid.ActualTheme,
                    Title = "Installation in progress",
                    Content = "The Sysinternals tools are still being installed or updated. If you close this window now, that finishes in the background and then SysHub exits.",
                    PrimaryButtonText = "Close window",
                    CloseButtonText = "Keep open",
                    DefaultButton = ContentDialogButton.Close
                };
                try
                {
                    var result = await dialog.ShowAsync();
                    if (result != ContentDialogResult.Primary)
                    {
                        _closingInProgress = false;
                        return;
                    }
                }
                catch (COMException)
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

    public async Task<bool> TryShowFatalErrorAsync(string message)
    {
        if (RootGrid.XamlRoot is null || !AppWindow.IsVisible) return false;
        try
        {
            await new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.ActualTheme,
                Title = "SysHub must close",
                Content = message,
                CloseButtonText = "Close SysHub",
                DefaultButton = ContentDialogButton.Close
            }.ShowAsync();
            return true;
        }
        catch (COMException)
        {
            // WinUI throws when another dialog is already open.
            return false;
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
        SavePlacement();
        if (App.Launcher is not null)
        {
            App.Launcher.ToolLaunched -= Launcher_ToolLaunched;
            App.Launcher.ToolLaunchFailed -= Launcher_ToolLaunchFailed;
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
        }

        App.Inspector?.Dispose();
        App.MonitorStore?.Dispose();
#if DEBUG || ENABLE_HEADLESS_CAPTURE
        _captureMica?.Dispose();
#endif
        App.Runner?.Dispose();
    }

    private void HandleAcquireExitToast(RunnerAcquireExitEvent ev)
    {
        if (ev.Cancelled)
        {
            ShowToast("The install or update was cancelled.", InfoBarSeverity.Informational, "Cancelled");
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
        ShowToast(errMsg, InfoBarSeverity.Error, "Install or update failed");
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

    public void ApplyThemeAndBackdrop()
    {
        var themeSetting = App.Settings.Current.ThemePreference;

#if DEBUG || ENABLE_HEADLESS_CAPTURE
        if (_headlessCaptureMode)
        {
            SetThemeForHeadlessCapture(themeSetting == AppThemePreference.Light ? ElementTheme.Light : ElementTheme.Dark);
            return;
        }
#endif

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

        ShowCurrentTheme();
    }

    private void ShowCurrentTheme()
    {
        bool isDark = RootGrid.ActualTheme == ElementTheme.Dark;
        ThemeIcon.Glyph = isDark ? "\uE708" : "\uE706";
        foreach (var choice in ThemeMenu.Items.OfType<RadioMenuFlyoutItem>())
        {
            choice.IsChecked = (string)choice.Tag == App.Settings.Current.ThemePreference.ToString();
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

        // Null resets a caption button color to the Windows default.
        bool highContrast = _themeSettings.HighContrast;
        Windows.UI.Color? OrWindowsDefault(Windows.UI.Color color) => highContrast ? null : color;

        var fg = OrWindowsDefault(isDark ? Colors.White : Colors.Black);
        appWindow.TitleBar.ButtonBackgroundColor = OrWindowsDefault(Colors.Transparent);
        appWindow.TitleBar.ButtonInactiveBackgroundColor = OrWindowsDefault(Colors.Transparent);
        appWindow.TitleBar.ButtonForegroundColor = fg;
        appWindow.TitleBar.ButtonHoverForegroundColor = fg;
        appWindow.TitleBar.ButtonPressedForegroundColor = fg;
        appWindow.TitleBar.ButtonInactiveForegroundColor = OrWindowsDefault(isDark
            ? Windows.UI.Color.FromArgb(160, 255, 255, 255)
            : Windows.UI.Color.FromArgb(160, 0, 0, 0));
        appWindow.TitleBar.ButtonHoverBackgroundColor = OrWindowsDefault(isDark
            ? Windows.UI.Color.FromArgb(30, 255, 255, 255)
            : Windows.UI.Color.FromArgb(20, 0, 0, 0));
        appWindow.TitleBar.ButtonPressedBackgroundColor = OrWindowsDefault(isDark
            ? Windows.UI.Color.FromArgb(45, 255, 255, 255)
            : Windows.UI.Color.FromArgb(32, 0, 0, 0));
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
        string? focusedTag = (GetFocusedElement() as NavigationViewItem)?.Tag as string;

        while (NavView.MenuItems.Count > staticItemCount)
        {
            NavView.MenuItems.RemoveAt(NavView.MenuItems.Count - 1);
        }

        _navEntriesByTag.Clear();
        for (int i = 0; i < staticItemCount && i < NavView.MenuItems.Count; i++)
        {
            if (NavView.MenuItems[i] is NavigationViewItem staticItem && staticItem.Tag is string sTag)
            {
                _navEntriesByTag[sTag] = new(staticItem);
            }
        }
        foreach (var footerObj in NavView.FooterMenuItems)
        {
            if (footerObj is NavigationViewItem fi && fi.Tag is string fTag)
            {
                _navEntriesByTag[fTag] = new(fi);
            }
        }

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
                    : new FontIcon { Glyph = tool.FallbackGlyph };

                var childItem = new NavigationViewItem
                {
                    Content = tool.DisplayName,
                    Tag = toolTag,
                    Icon = iconEl
                };
                ToolTipService.SetToolTip(childItem, $"{tool.DisplayName} ({tool.TypeBadgeText}) — {tool.ShortDescription}");

                catItem.MenuItems.Add(childItem);
                _navEntriesByTag[toolTag] = new(childItem, catItem);
            }

            NavView.MenuItems.Add(catItem);
            _navEntriesByTag[catTag] = new(catItem);
        }

        if (!string.IsNullOrEmpty(selectedTag))
        {
            SyncSelectedNavItem(selectedTag);
        }
        if (focusedTag is not null && _navEntriesByTag.TryGetValue(focusedTag, out var focused))
        {
            WhenLoaded(focused.Item, () => MoveFocus(focused.Item));
        }
    }

    private object? GetFocusedElement()
        => RootGrid.XamlRoot is { } xamlRoot ? FocusManager.GetFocusedElement(xamlRoot) : null;

    internal void MoveFocus(DependencyObject? target)
    {
        // Focus can also activate the window, which would pull SysHub in front of the app the user is working in.
        if (GetForegroundWindow() != WindowNative.GetWindowHandle(this)) return;
        (target as UIElement)?.Focus(FocusState.Programmatic);
    }

    private static void WhenLoaded(FrameworkElement element, Action action)
    {
        if (element.IsLoaded)
        {
            action();
            return;
        }

        void RunOnce(object sender, RoutedEventArgs e)
        {
            element.Loaded -= RunOnce;
            if (element.IsLoaded) action();
        }
        element.Loaded += RunOnce;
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
                ShowToast($"SysHub did not find a tool named \"{toolId}\".", InfoBarSeverity.Error, "Tool not found");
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
        string failure;
        try
        {
            var res = await App.Launcher.OpenToolsFolderAsync();
            if (res.Success)
            {
                ShowToast("Opened the tools folder in File Explorer.");
                return;
            }
            failure = res.Message;
        }
        catch (Exception ex)
        {
            App.LogUiError("MainWindow.OpenToolsFolderWithToastAsync", ex);
            failure = "SysHub hit an unexpected error. Try again.";
        }
        ShowToast(failure, InfoBarSeverity.Error, "Could not open the tools folder");
    }

    public void NavigateToTool(ToolInfo tool, string? autoRunArguments = null)
    {
        NavigateToTag($"tool:{tool.Id}", autoRunArguments);
    }

    private void SyncSelectedNavItem(string tag)
    {
        var entry = _navEntriesByTag.GetValueOrDefault(tag);
        NavView.SelectedItem = entry?.Category is { IsExpanded: false } collapsed ? collapsed : entry?.Item;
    }

    public void ShowToast(string message, InfoBarSeverity severity = InfoBarSeverity.Informational, string? title = null)
    {
        var behavior = s_toastBehaviors[severity];
        title ??= behavior.DefaultTitle;

        foreach (var shown in ToastHost.Children.OfType<Border>().ToList())
        {
            var bar = (InfoBar)shown.Child;
            bool isRepeat = bar.Severity == severity && bar.Title == title && bar.Message == message;
            bool bothTimed = !behavior.StaysUntilClosed && !StaysUntilClosed(shown);
            if (isRepeat || bothTimed) CloseToast(shown);
        }

        if (behavior.StaysUntilClosed)
        {
            var untilClosed = ToastHost.Children.OfType<Border>().Where(StaysUntilClosed).ToList();
            if (untilClosed.Count >= MaxToastsUntilClosed) CloseToast(untilClosed[0]);
        }

        var toast = new Border
        {
            Style = (Style)Application.Current.Resources["HubToastStyle"],
            Translation = new Vector3(0, 0, 32),
            Child = new InfoBar
            {
                Title = title,
                Message = message,
                Severity = severity,
                IsOpen = true,
                BorderThickness = new Thickness(0),
                CornerRadius = (CornerRadius)Application.Current.Resources["OverlayCornerRadius"]
            }
        };
        // Closed comes too late to return focus. WinUI has hidden the close button and moved focus by then.
        ((InfoBar)toast.Child).CloseButtonClick += (_, _) => CloseToast(toast);

        if (!behavior.StaysUntilClosed)
        {
            uint seconds = Math.Max(MinToastSeconds, new UISettings().MessageDuration);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                CloseToast(toast);
            };

            bool isHovered = false;
            void RunUnlessInUse()
            {
                if (isHovered || IsWithin(GetFocusedElement(), toast)) timer.Stop();
                else timer.Start();
            }
            toast.PointerEntered += (_, _) => { isHovered = true; RunUnlessInUse(); };
            toast.PointerExited += (_, _) => { isHovered = false; RunUnlessInUse(); };
            toast.GotFocus += (_, _) => RunUnlessInUse();
            toast.LostFocus += (_, _) => RunUnlessInUse();
            timer.Start();
        }

        ToastHost.Children.Add(toast);
    }

    private static bool StaysUntilClosed(Border toast)
        => s_toastBehaviors[((InfoBar)toast.Child).Severity].StaysUntilClosed;

    private void CloseToast(Border toast)
    {
        if (IsWithin(GetFocusedElement(), toast))
        {
            MoveFocus(_focusedBeforeToasts is { IsLoaded: true } previous
                ? previous
                : FocusManager.FindFirstFocusableElement(ContentFrame));
        }
        ToastHost.Children.Remove(toast);
    }

    private void ToastHost_GettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (args.OldFocusedElement is FrameworkElement previous && !IsWithin(previous, ToastHost))
        {
            _focusedBeforeToasts = previous;
        }
    }

    private static bool IsWithin(object? element, UIElement container)
    {
        for (var node = element as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node == container) return true;
        }
        return false;
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is string tag)
        {
            NavigateToTag(tag);
        }
    }

    private void GoBack()
    {
        if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
    }

    private void AppTitleBar_BackRequested(TitleBar sender, object args) => GoBack();

    private void AppTitleBar_PaneToggleRequested(TitleBar sender, object args)
        => NavView.IsPaneOpen = !NavView.IsPaneOpen;

    private void GoBack_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        GoBack();
    }

    private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(RootGrid).Properties.IsXButton1Pressed) return;
        e.Handled = true;
        GoBack();
    }

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        GlobalSearchBox.Focus(FocusState.Keyboard);
    }

    private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
    {
        _currentNavParam = e.Parameter;
        AppTitleBar.IsBackButtonEnabled = ContentFrame.CanGoBack;

        if (e.SourcePageType == typeof(HomePage)) SyncSelectedNavItem("home");
        else if (e.SourcePageType == typeof(LiveMonitorPage)) SyncSelectedNavItem("monitor");
        else if (e.SourcePageType == typeof(SettingsPage)) SyncSelectedNavItem("settings");
        else if (e.SourcePageType == typeof(WelcomeTourPage)) SyncSelectedNavItem("tour");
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

    private void GlobalSearchBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape
            && !GlobalSearchBox.IsSuggestionListOpen
            && ToastHost.Children.LastOrDefault() is Border newest)
        {
            e.Handled = true;
            CloseToast(newest);
        }
    }

    private void GlobalSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        sender.ItemsSource = App.Discovery.Tools.Count == 0
            ? null
            : SearchSuggestion.For(App.Discovery.Tools, sender.Text);
    }

    private void GlobalSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string query = args.QueryText.Trim();
        var tool = args.ChosenSuggestion is SearchSuggestion chosen
            ? chosen.Tool
            : ToolSearch.FindExact(App.Discovery.Tools, query);

        sender.Text = string.Empty;
        sender.ItemsSource = null;

        if (tool is not null)
        {
            NavigateToTool(tool);
        }
        else if (query.Length > 0)
        {
            ContentFrame.Navigate(
                typeof(AllToolsPage),
                new AllToolsNavigationArgs(SearchQuery: query),
                new EntranceNavigationTransitionInfo());
        }
        else
        {
            return;
        }

        if (ContentFrame.Content is FrameworkElement page)
        {
            WhenLoaded(page, () => MoveFocus(FocusManager.FindFirstFocusableElement(page)));
        }
    }

    private async void ThemeChoice_Click(object sender, RoutedEventArgs e)
    {
        bool saved = false;
        try
        {
            saved = await App.Settings.PatchAsync(new RunnerSettingsPatch { Theme = (string)((FrameworkElement)sender).Tag });
        }
        catch (Exception ex)
        {
            App.LogUiError("MainWindow.ThemeChoice_Click", ex);
        }

        if (!saved)
        {
            ShowCurrentTheme();
            ShowToast("SysHub could not save your choice. Try again.", InfoBarSeverity.Error, "Theme not changed");
        }
    }

    private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.KeyStatus.WasKeyDown) return;
        if (e.Key == VirtualKey.F5)
        {
            e.Handled = true;
            await RescanToolsAsync();
        }
        else if (e.Key == VirtualKey.Escape && ToastHost.Children.LastOrDefault() is Border newest)
        {
            e.Handled = true;
            CloseToast(newest);
        }
    }

    private async Task RescanToolsAsync()
    {
        bool rescanned = false;
        try
        {
            rescanned = await App.Discovery.RescanAsync();
        }
        catch (Exception ex)
        {
            App.LogUiError("MainWindow.RescanToolsAsync", ex);
        }

        if (rescanned)
        {
            int count = App.Discovery.Tools.Count;
            ShowToast(
                $"Rescanned: {count} {(count == 1 ? "tool" : "tools")} found.",
                count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                "Scan complete");
        }
        else
        {
            ShowToast("The tool list was not updated. Try again.", InfoBarSeverity.Error, "Rescan failed");
        }
    }
}

public sealed record SearchSuggestion(string Text, string Description, string Badge, string Glyph, ToolInfo? Tool)
{
    // WinUI cuts the open list off at 374 px.
    private const int MaxToolRows = 6;

    public ImageSource? Icon => Tool?.IconImageSource;
    public Visibility IconVisibility => Tool?.CustomIconVisibility ?? Visibility.Collapsed;
    public Visibility GlyphPlateVisibility => Tool?.FallbackIconVisibility ?? Visibility.Collapsed;
    public Visibility PlainGlyphVisibility => Tool is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DescriptionVisibility => Description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public static List<SearchSuggestion> For(IEnumerable<ToolInfo> tools, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        var matches = ToolSearch.Rank(tools, query);
        if (matches.Count == 0)
        {
            return [new("No matching tools", "Try a tool name, a file name, or a category", string.Empty, "\uE721", null)];
        }

        var rows = matches
            .Take(MaxToolRows)
            .Select(tool => new SearchSuggestion(tool.DisplayName, tool.ShortDescription, tool.TypeBadgeText, tool.FallbackGlyph, tool))
            .ToList();
        if (matches.Count > MaxToolRows)
        {
            rows.Add(new($"See all {matches.Count} matches", string.Empty, string.Empty, "\uE71D", null));
        }
        return rows;
    }

    // Screen readers announce a suggestion through ToString.
    public override string ToString()
        => string.Join(", ", new[] { Text, Badge, Description }.Where(part => part.Length > 0));
}
