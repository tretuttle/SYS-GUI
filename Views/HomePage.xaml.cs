using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.WinUI.Lottie;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.Storage;
using Windows.UI.ViewManagement;

namespace SysinternalsHub.Views;

public sealed class QuickCliShortcutItem
{
    public required ToolInfo Tool { get; init; }
    public required string Label { get; init; }
    public required string CommandKeycap { get; init; }
    public required string Args { get; init; }
}

public sealed partial class HomePage : Page
{
    private readonly record struct QuickCliShortcutDef(string ToolId, string Label, string CommandKeycap, string Args);

    private static readonly QuickCliShortcutDef[] FeaturedCliShortcuts =
    {
        new("Clockres", "Check system timer resolution", "clockres -nobanner", "-nobanner"),
        new("Coreinfo", "Inspect CPU features & virtualization", "coreinfo -f", "-f -nobanner"),
        new("pslist", "Display running process tree", "pslist -t", "-t"),
        new("tcpvcon", "List active TCP/UDP endpoints", "tcpvcon -a -n", "-a -n"),
        new("sigcheck", "Verify notepad.exe signature", "sigcheck -a -h notepad", "-a -h -nobanner %SystemRoot%\\System32\\notepad.exe"),
        new("PsInfo", "Summarize OS, uptime & hardware", "psinfo", "-nobanner"),
    };

    private static bool s_heroIntroPlayed;

    private string? _lastDashboardFingerprint;
    private bool _isLoaded;
    private bool _lottieReady;
    private bool _lottiePlaying;
    private bool? _heroStacked;

    public HomePage()
    {
        InitializeComponent();
        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
    }

    private async void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _isLoaded = true;

            CompositionHelper.AttachSpringHover(WelcomeHeroCard, 1.02f, -2f);
            CompositionHelper.AttachSpringHover(StatsHeroCard, 1.02f, -2f);
            CompositionHelper.AttachSpringHover(StatusHeroCard, 1.02f, -2f);
            CompositionHelper.PlayEntranceAnimation(HeroStripGrid, delayMs: 0, offsetY: 14f);
            CompositionHelper.PlayEntranceAnimation(DashboardGrid, delayMs: 70, offsetY: 18f);

            App.Discovery.Changed -= Discovery_Changed;
            App.Discovery.Changed += Discovery_Changed;
            App.Settings.SettingsChanged -= Settings_Changed;
            App.Settings.SettingsChanged += Settings_Changed;
            App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
            App.Launcher.AcquireLogChanged += Launcher_AcquireLogChanged;
            App.Launcher.AcquireStateChanged -= Launcher_AcquireStateChanged;
            App.Launcher.AcquireStateChanged += Launcher_AcquireStateChanged;

            SyncAcquireUi();
            await LoadHeroLottieAsync();
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.HomePage_Loaded", ex);
        }
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _lottieReady = false;
        _lottiePlaying = false;

        HeroLottiePlayer.Stop();
        HeroLottiePlayer.Source = null;

        App.Discovery.Changed -= Discovery_Changed;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
        App.Launcher.AcquireStateChanged -= Launcher_AcquireStateChanged;
    }

    private async Task LoadHeroLottieAsync()
    {
        try
        {
            var jsonPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Animations", "sysinternals-pulse.json");
            if (!File.Exists(jsonPath)) return;

            var file = await StorageFile.GetFileFromPathAsync(jsonPath);
            var source = new LottieVisualSource();
            await source.SetSourceAsync(file);

            if (!_isLoaded) return;

            HeroLottiePlayer.Source = source;
            HeroLottiePlayer.PlaybackRate = 2.0;
            _lottieReady = true;

            if (!s_heroIntroPlayed && new UISettings().AnimationsEnabled)
            {
                s_heroIntroPlayed = true;
                await PlayHeroLottieOnceAsync();
            }
            else
            {
                HeroLottiePlayer.Stop();
                HeroLottiePlayer.SetProgress(0.12);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError($"HomePage.LoadHeroLottieAsync failed: {ex}");
        }
    }

    private async Task PlayHeroLottieOnceAsync()
    {
        if (!_isLoaded || !_lottieReady || _lottiePlaying) return;
        if (!new UISettings().AnimationsEnabled) return;

        _lottiePlaying = true;
        try
        {
            await HeroLottiePlayer.PlayAsync(0, 0.5, looped: false);
        }
        catch (Exception ex)
        {
            App.LogUiError($"HomePage.PlayHeroLottieOnceAsync failed: {ex}");
        }
        finally
        {
            _lottiePlaying = false;
            if (_isLoaded)
            {
                HeroLottiePlayer.Stop();
                HeroLottiePlayer.SetProgress(0.12);
            }
        }
    }

    private void WelcomeHeroCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _ = PlayHeroLottieOnceAsync();
    }

    private void HeroStripGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0) return;
        bool stackVertically = e.NewSize.Width < 760;
        if (_heroStacked == stackVertically) return;
        _heroStacked = stackVertically;

        if (stackVertically)
        {
            HeroCol0.Width = new GridLength(1, GridUnitType.Star);
            HeroCol1.Width = new GridLength(0);
            HeroCol2.Width = new GridLength(0);
            HeroStripGrid.ColumnSpacing = 0;
            HeroStripGrid.RowSpacing = 10;

            Grid.SetRow(WelcomeHeroCard, 0);
            Grid.SetColumn(WelcomeHeroCard, 0);
            Grid.SetRow(StatsHeroCard, 1);
            Grid.SetColumn(StatsHeroCard, 0);
            Grid.SetRow(StatusHeroCard, 2);
            Grid.SetColumn(StatusHeroCard, 0);
        }
        else
        {
            HeroCol0.Width = new GridLength(1.2, GridUnitType.Star);
            HeroCol1.Width = new GridLength(1, GridUnitType.Star);
            HeroCol2.Width = new GridLength(1, GridUnitType.Star);
            HeroStripGrid.ColumnSpacing = 14;
            HeroStripGrid.RowSpacing = 0;

            Grid.SetRow(WelcomeHeroCard, 0);
            Grid.SetColumn(WelcomeHeroCard, 0);
            Grid.SetRow(StatsHeroCard, 0);
            Grid.SetColumn(StatsHeroCard, 1);
            Grid.SetRow(StatusHeroCard, 0);
            Grid.SetColumn(StatusHeroCard, 2);
        }
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => BindDashboard(force: false));

    private void Settings_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => BindDashboard(force: false));

    private void Launcher_AcquireLogChanged(string logText)
        => DispatcherQueue.TryEnqueue(() => UpdateAcquireLog(logText));

    private void Launcher_AcquireStateChanged(bool active)
        => DispatcherQueue.TryEnqueue(SyncAcquireUi);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        BindDashboard(force: true);
        SyncAcquireUi();
    }

    private void BindDashboard(bool force)
    {
        var info = App.Discovery.InstallInfo;
        var settings = App.Settings.Current;

        var pinnedIds = settings.PinnedToolIds;
        var recentIds = settings.RecentToolIds;
        string fingerprint = string.Join(
            "|",
            info.IsFound,
            info.IsStorePackage,
            info.Version,
            info.SignatureStatus,
            info.TotalToolsCount,
            info.GuiToolsCount,
            info.CliToolsCount,
            settings.CustomToolsDirectory,
            string.Join(",", pinnedIds),
            string.Join(",", recentIds));

        if (!force && string.Equals(_lastDashboardFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _lastDashboardFingerprint = fingerprint;

        bool hasCustomDirActive = !info.IsRunningElevated && !string.IsNullOrWhiteSpace(settings.CustomToolsDirectory);

        MissingPackageBanner.Visibility = info.IsFound ? Visibility.Collapsed : Visibility.Visible;
        if (!info.IsFound && hasCustomDirActive)
        {
            MissingBannerTitle.Text = "Custom tools directory has no Sysinternals tools";
            MissingBannerDescription.Text = $"{info.SignatureStatus}. Clear the custom tools directory in Settings to auto-detect Microsoft Sysinternals Suite, or install the official suite below.";
        }
        else
        {
            MissingBannerTitle.Text = "Install official Microsoft Sysinternals Suite";
            MissingBannerDescription.Text = "SysHub does not bundle Microsoft binaries. Install the official Sysinternals Suite from Microsoft Store or WinGet below and SysHub will detect all installed tools automatically.";
        }

        WelcomeSubtitleText.Text = info.TotalToolsCount > 0
            ? $"Explore all {info.TotalToolsCount} utilities"
            : "Explore Microsoft Sysinternals";
        StatsTitleText.Text = $"{info.TotalToolsCount} utilities ready";
        StatsSubtitleText.Text = $"{info.GuiToolsCount} GUI apps • {info.CliToolsCount} CLI tools";

        PackageStatusFoundIcon.Visibility = info.IsFound ? Visibility.Visible : Visibility.Collapsed;
        PackageStatusMissingIcon.Visibility = info.IsFound ? Visibility.Collapsed : Visibility.Visible;

        PackageStatusTitle.Text = info.IsFound
            ? (info.IsStorePackage ? "Store package linked" : "Sysinternals linked")
            : (hasCustomDirActive ? "Custom directory invalid" : "Sysinternals not installed");
        PackageStatusSubtitle.Text = info.IsFound
            ? $"{info.FormattedVersion} • {(info.IsStorePackage ? "Microsoft signed" : info.SignatureStatus)}"
            : (hasCustomDirActive
                ? "Clear custom directory in Settings"
                : "Click Install below to get official suite");
        OpenToolsFolderHeroBtn.IsEnabled = info.IsFound;

        var pinned = new List<ToolInfo>();
        var seenPinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in pinnedIds)
        {
            var tool = App.Discovery.FindTool(id);
            if (tool is not null && seenPinned.Add(tool.Id))
            {
                pinned.Add(tool);
            }
        }
        QuickAccessRepeater.ItemsSource = pinned;

        PopulateQuickCliShortcuts();
        PopulateRecentTools();
    }

    private void SyncAcquireUi()
    {
        bool active = App.Launcher.IsAcquireActive;
        InstallStoreWinGetBtn.IsEnabled = !active;
        InstallPortableWinGetBtn.IsEnabled = !active;
        CancelInstallBtn.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        bool showLog = active || App.Launcher.HasAcquireLog;
        InstallLogBorder.Visibility = showLog ? Visibility.Visible : Visibility.Collapsed;
        if (showLog)
        {
            UpdateAcquireLog(App.Launcher.AcquireLogText);
        }
    }

    private void UpdateAcquireLog(string logText)
    {
        InstallLogBorder.Visibility = Visibility.Visible;
        InstallLogText.Text = logText;
        InstallLogScrollViewer.UpdateLayout();
        InstallLogScrollViewer.ChangeView(null, InstallLogScrollViewer.ScrollableHeight, null, true);
    }

    private void PopulateQuickCliShortcuts()
    {
        var items = new List<QuickCliShortcutItem>();
        foreach (var def in FeaturedCliShortcuts)
        {
            var tool = App.Discovery.FindTool(def.ToolId);
            if (tool is null) continue;
            items.Add(new QuickCliShortcutItem
            {
                Tool = tool,
                Label = def.Label,
                CommandKeycap = def.CommandKeycap,
                Args = def.Args
            });
        }
        QuickCliCommandsRepeater.ItemsSource = items;
    }

    private void PopulateRecentTools()
    {
        RecentToolsWrap.Children.Clear();
        var recentIds = App.Settings.Current.RecentToolIds;
        var recentTools = recentIds
            .Select(id => App.Discovery.FindTool(id))
            .Where(t => t is not null)
            .Cast<ToolInfo>()
            .Take(8)
            .ToList();

        RecentToolsCard.Visibility = recentTools.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tool in recentTools)
        {
            var btn = new Button
            {
                Content = tool.DisplayName,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12
            };
            btn.Click += (_, _) => App.MainWindowInstance?.NavigateToTool(tool);
            RecentToolsWrap.Children.Add(btn);
        }
    }

    private void QuickTile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement el)
        {
            CompositionHelper.AttachSpringHover(el, 1.045f, -3f);
        }
    }

    private async void QuickTile_Click(object sender, RoutedEventArgs e)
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
            App.LogUiError("HomePage.QuickTile_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility.", InfoBarSeverity.Warning);
        }
    }

    private void QuickCliCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCliShortcutItem item })
        {
            App.MainWindowInstance?.NavigateToTool(item.Tool, autoRunArguments: item.Args);
        }
    }

    private async void ContextLaunch_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is FrameworkElement { Tag: ToolInfo tool })
            {
                var res = await App.Launcher.LaunchToolAsync(tool, forceElevated: null);
                if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.ContextLaunch_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility.", InfoBarSeverity.Warning);
        }
    }

    private async void ContextLaunchAdmin_Click(object sender, RoutedEventArgs e)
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
            App.LogUiError("HomePage.ContextLaunchAdmin_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility as Administrator.", InfoBarSeverity.Warning);
        }
    }

    private void ContextDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool })
        {
            App.MainWindowInstance?.NavigateToTool(tool);
        }
    }

    private async void ContextTogglePin_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ToolInfo tool }) return;
        bool previous = tool.IsPinned;
        try
        {
            tool.IsPinned = !previous;
            bool ok = await App.Settings.SetPinnedAsync(tool.Id, tool.IsPinned);
            if (!ok)
            {
                tool.IsPinned = previous;
                App.MainWindowInstance?.ShowToast("Failed to update pinned tools.", InfoBarSeverity.Warning, "Settings error");
            }
            BindDashboard(force: true);
        }
        catch (Exception ex)
        {
            tool.IsPinned = previous;
            App.LogUiError("HomePage.ContextTogglePin_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to update pinned tools.", InfoBarSeverity.Warning, "Settings error");
            BindDashboard(force: true);
        }
    }

    private void WelcomeHeroCard_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("tour");

    private void StatsHeroCard_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("all");

    private void StatusHeroCard_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("settings");

    private void OpenToolsFolder_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("openfolder");

    private void BrowseAll_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("all");

    private async void InstallStoreWinGet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await StartSuiteAcquisitionAsync(edition: "store");
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.InstallStoreWinGet_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to start WinGet installation.", InfoBarSeverity.Warning);
        }
    }

    private async void InstallPortableWinGet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await StartSuiteAcquisitionAsync(edition: "portable");
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.InstallPortableWinGet_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to start WinGet installation.", InfoBarSeverity.Warning);
        }
    }

    private async Task StartSuiteAcquisitionAsync(string edition)
    {
        var res = await App.Launcher.StartAcquireAsync(
            edition,
            upgrade: false,
            initialStatusLine: "Starting WinGet installation of official Microsoft Sysinternals Suite...");
        SyncAcquireUi();
        if (!res.Success)
        {
            App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
    }

    private async void CancelInstall_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await App.Launcher.CancelAcquireAsync();
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.CancelInstall_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not cancel WinGet operation.", InfoBarSeverity.Warning);
        }
    }

    private async void OpenMicrosoftStore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenMicrosoftStoreAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.OpenMicrosoftStore_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open Microsoft Store.", InfoBarSeverity.Warning);
        }
    }

    private async void RescanAfterInstall_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await App.Discovery.RescanAsync();
            BindDashboard(force: true);
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast("Could not rescan Sysinternals tools.", InfoBarSeverity.Warning, "Rescan failed");
                return;
            }
            App.MainWindowInstance?.ShowToast(
                $"Rescanned: {App.Discovery.Tools.Count} Sysinternals tools found.",
                App.Discovery.Tools.Count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                "Scan complete");
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.RescanAfterInstall_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not rescan Sysinternals tools.", InfoBarSeverity.Warning, "Rescan failed");
        }
    }
}
