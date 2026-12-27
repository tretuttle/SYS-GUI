using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.ViewManagement;

namespace SysinternalsHub.Views;

public sealed record QuickCommand(ToolInfo Tool, string Label, string RawArguments, string CommandLine, string ClipboardText)
{
    public string RunName => $"Run: {Label}";
    public string CopyName => $"Copy command: {Label}";
}

public sealed partial class HomePage : Page
{
    private readonly record struct QuickCommandDef(string ToolId, string Label, string Arguments);

    private sealed record MissingSuiteContent(string Status, string Title, string Description);

    private static readonly QuickCommandDef[] FeaturedCommands =
    {
        new("Clockres", "Check system timer resolution", "-nobanner"),
        new("Coreinfo", "Inspect CPU features and virtualization", "-f -nobanner"),
        new("pslist", "Display running process tree", "-t"),
        new("tcpvcon", "List active TCP and UDP connections", "-a -n"),
        new("sigcheck", "Verify notepad.exe signature", "-a -h -nobanner %SystemRoot%\\System32\\notepad.exe"),
        new("PsInfo", "Summarize OS, uptime, and hardware", "-nobanner"),
    };

    private static readonly Dictionary<MissingSuiteReason, MissingSuiteContent> s_missingSuite = new()
    {
        [MissingSuiteReason.NotInstalled] = new(
            "Not installed",
            "Install the Sysinternals Suite",
            "SysHub does not include the Microsoft tools. Install the official suite and SysHub finds them automatically."),
        [MissingSuiteReason.NotFoundWhileElevated] = new(
            "No tools found",
            "SysHub found no tools while running as administrator",
            "In that mode it skips some folders, such as those in your user account. Start SysHub without administrator rights to search them too, or install the suite from Microsoft Store."),
        [MissingSuiteReason.CustomFolderHasNoTools] = new(
            "No tools found",
            "No Sysinternals tools in your custom folder",
            "SysHub looks only in this folder. Choose another one in Settings, or clear it so SysHub can look for the tools itself."),
        [MissingSuiteReason.CustomFolderIgnoredWhileElevated] = new(
            "No tools found",
            "SysHub can't use your custom folder while it runs as administrator",
            "Start SysHub without administrator rights to use the tools in this folder."),
    };

    private static readonly UISettings s_uiSettings = new();

    private readonly ObservableCollection<ToolInfo> _quickAccessTools = new();
    private string? _lastDashboardFingerprint;

    public HomePage()
    {
        InitializeComponent();
        QuickAccessRepeater.ItemsSource = _quickAccessTools;
        Loaded += (_, _) => CompositionHelper.PlayEntranceAnimation(DashboardPanel, delayMs: 0, offsetY: 18f);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        App.Discovery.Changed += Discovery_Changed;
        App.Discovery.IsRescanningChanged += Discovery_IsRescanningChanged;
        App.Settings.SettingsChanged += Settings_Changed;
        App.Launcher.AcquireLogChanged += Launcher_AcquireLogChanged;
        App.Launcher.AcquireStateChanged += Launcher_AcquireStateChanged;
        BindDashboard(force: true);
        SyncAcquireUi();
        SyncRescanUi();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.IsRescanningChanged -= Discovery_IsRescanningChanged;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
        App.Launcher.AcquireStateChanged -= Launcher_AcquireStateChanged;
        base.OnNavigatedFrom(e);
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => BindDashboard(force: false));

    private void Discovery_IsRescanningChanged(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(SyncRescanUi);

    private void Settings_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(() => BindDashboard(force: false));

    private void Launcher_AcquireLogChanged(string logText)
        => DispatcherQueue.TryEnqueue(() => UpdateAcquireLog(logText));

    private void Launcher_AcquireStateChanged(bool active)
        => DispatcherQueue.TryEnqueue(SyncAcquireUi);

    private void BindDashboard(bool force)
    {
        var info = App.Discovery.InstallInfo;
        var settings = App.Settings.Current;

        var pinnedIds = settings.PinnedToolIds;
        var recentIds = settings.RecentToolIds;
        string fingerprint = string.Join(
            "|",
            info.IsFound,
            info.IsRunningElevated,
            info.Version,
            info.SignatureStatus,
            info.ToolsDirectory,
            info.TotalToolsCount,
            settings.CustomToolsDirectory,
            settings.AutoAcceptEula,
            string.Join(",", App.Discovery.Tools.Where(tool => tool.IsInstalled).Select(tool => tool.FullExecutablePath)),
            string.Join(",", pinnedIds),
            string.Join(",", recentIds));

        if (!force && string.Equals(_lastDashboardFingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }
        _lastDashboardFingerprint = fingerprint;

        BindInstallState(info, settings);
        BindWelcome(info.IsFound);
        BindQuickAccess(pinnedIds);
        BindQuickCommands(settings.AutoAcceptEula, info.IsStorePackage);
        BindRecentTools(recentIds);
    }

    private void BindInstallState(SuiteInstallInfo info, HubSettings settings)
    {
        var reason = MissingSuite.Classify(info, settings.CustomToolsDirectory);
        var missing = s_missingSuite.GetValueOrDefault(reason);

        InstallStatusPill.Style = (Style)Application.Current.Resources[missing is null ? "HubNeutralBadgeStyle" : "HubCautionBadgeStyle"];
        InstallStatusIcon.Glyph = missing is null ? "\uE930" : "\uE7BA";
        string status = missing?.Status ?? info.InstallLabel;
        string signatureHelp = reason is MissingSuiteReason.NotFoundWhileElevated or MissingSuiteReason.CustomFolderIgnoredWhileElevated
            ? string.Empty
            : info.SignatureStatus;
        AutomationProperties.SetName(InstallStatusText, $"Sysinternals Suite: {status}");
        AutomationProperties.SetHelpText(InstallStatusText, signatureHelp);
        LiveRegion.SetText(InstallStatusText, status);
        ToolTipService.SetToolTip(InstallStatusPill, signatureHelp.Length > 0 ? signatureHelp : null);

        OpenToolsFolderButton.Visibility = VisibleWhen(missing is null);
        DashboardPanel.Visibility = VisibleWhen(missing is null);
        MissingSuiteCard.Visibility = VisibleWhen(missing is not null);
        AllToolsLink.Content = info.TotalToolsCount == 1 ? "1 tool" : $"All {info.TotalToolsCount} tools";
        if (missing is null) return;

        bool offersInstall = reason is MissingSuiteReason.NotInstalled or MissingSuiteReason.NotFoundWhileElevated;
        OpenSettingsButton.Visibility = VisibleWhen(!offersInstall);
        InstallStoreButton.Visibility = VisibleWhen(offersInstall);
        UseFolderButton.Visibility = VisibleWhen(reason == MissingSuiteReason.NotInstalled);
        InstallPortableItem.Visibility = VisibleWhen(reason == MissingSuiteReason.NotInstalled);
        OtherInstallOptionsButton.Visibility = VisibleWhen(offersInstall);
        MissingSuiteTitle.Text = missing.Title;
        MissingSuiteFolder.Text = settings.CustomToolsDirectory;
        MissingSuiteFolder.Visibility = VisibleWhen(!offersInstall);
        MissingSuiteDescription.Text = missing.Description;
    }

    private void BindWelcome(bool suiteFound)
    {
        bool showBanner = suiteFound && !UiLocalStateStore.Shared.Current.WelcomeBannerDismissed;
        WelcomeBanner.Visibility = VisibleWhen(showBanner);
        WelcomeButton.Visibility = VisibleWhen(!showBanner);
    }

    private void BindQuickAccess(IEnumerable<string> pinnedIds)
    {
        var pinned = pinnedIds
            .Select(App.Discovery.FindTool)
            .OfType<ToolInfo>()
            .DistinctBy(tool => tool.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        NoPinnedToolsCard.Visibility = VisibleWhen(pinned.Count == 0);
        if (pinned.Count == 0 && HoldsFocus(QuickAccessRepeater))
        {
            App.MainWindowInstance?.MoveFocus(ChooseToolsButton);
        }

        foreach (var unpinned in _quickAccessTools.Except(pinned).ToList())
        {
            _quickAccessTools.Remove(unpinned);
        }
        for (int i = 0; i < pinned.Count; i++)
        {
            if (i < _quickAccessTools.Count && _quickAccessTools[i] == pinned[i]) continue;
            _quickAccessTools.Remove(pinned[i]);
            _quickAccessTools.Insert(i, pinned[i]);
        }
        QuickAccessRepeater.Visibility = VisibleWhen(pinned.Count > 0);
    }

    private bool HoldsFocus(UIElement container)
    {
        var element = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (element is not null && element != container)
        {
            element = VisualTreeHelper.GetParent(element);
        }
        return element is not null;
    }

    // Run sends the raw arguments, because the Runner takes -accepteula in them as consent
    // and Tool Detail can resend them after the user turns auto-accept off.
    private void BindQuickCommands(bool autoAcceptEula, bool isStorePackage)
    {
        string eula = autoAcceptEula ? "-accepteula " : string.Empty;
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        var commands = new List<QuickCommand>();
        foreach (var def in FeaturedCommands)
        {
            if (App.Discovery.FindTool(def.ToolId) is { IsInstalled: true } tool)
            {
                string resolved = Environment.ExpandEnvironmentVariables(eula + def.Arguments);
                string name = string.IsNullOrEmpty(tool.AliasName) ? tool.ExecutableName : tool.AliasName;
                commands.Add(new QuickCommand(
                    tool,
                    def.Label,
                    def.Arguments,
                    $"{name.ToLowerInvariant()} {resolved}",
                    ToolCommandLine.ForPowerShell(tool, resolved, isStorePackage, pathVariable)));
            }
        }
        // Replacing equal rows would drop keyboard focus from the one in use.
        if (QuickCommandsRepeater.ItemsSource is not IReadOnlyList<QuickCommand> shown || !shown.SequenceEqual(commands))
        {
            QuickCommandsRepeater.ItemsSource = commands;
        }
        QuickCommandsSection.Visibility = VisibleWhen(commands.Count > 0);
    }

    private void BindRecentTools(IEnumerable<string> recentIds)
    {
        var recent = recentIds.Select(App.Discovery.FindTool).OfType<ToolInfo>().Distinct().Take(8).ToList();
        var buttons = RecentToolsWrap.Children;
        foreach (var dropped in buttons.Where(button => !recent.Any(tool => IsFor(button, tool))).ToList())
        {
            buttons.Remove(dropped);
        }
        for (int i = 0; i < recent.Count; i++)
        {
            int shownAt = buttons.ToList().FindIndex(button => IsFor(button, recent[i]));
            if (shownAt < 0)
            {
                buttons.Insert(i, CreateRecentButton(recent[i]));
            }
            else if (shownAt != i)
            {
                // Launching a tool moves its button to the front. Move keeps keyboard focus on it, and Remove plus Insert would not.
                buttons.Move((uint)shownAt, (uint)i);
            }
        }
        RecentToolsSection.Visibility = VisibleWhen(recent.Count > 0);

        static bool IsFor(UIElement button, ToolInfo tool) => ((FrameworkElement)button).Tag == tool;
    }

    private Button CreateRecentButton(ToolInfo tool)
    {
        var button = new Button { Content = tool.DisplayName, Tag = tool };
        AutomationProperties.SetHelpText(button, tool.IsGui ? "Starts the tool" : "Opens the tool's details");
        button.Click += OpenTool_Click;
        return button;
    }

    private static Visibility VisibleWhen(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    private void SyncRescanUi()
    {
        bool scanning = App.Discovery.IsRescanning;
        RescanButton.IsEnabled = !scanning;
        RescanButton.Content = scanning ? "Scanning..." : "Rescan";
    }

    private void SyncAcquireUi()
    {
        bool active = App.Launcher.IsAcquireActive;

        // Disabling or hiding a focused button moves focus on, so the button that takes over has to be usable first.
        if (active)
        {
            CancelInstallButton.Visibility = Visibility.Visible;
            InstallStoreButton.IsEnabled = false;
        }
        else
        {
            InstallStoreButton.IsEnabled = true;
            if (HoldsFocus(CancelInstallButton)) App.MainWindowInstance?.MoveFocus(InstallStoreButton);
            CancelInstallButton.Visibility = Visibility.Collapsed;
        }
        InstallPortableItem.IsEnabled = !active;

        InstallingText.Visibility = VisibleWhen(active);
        bool showProgress = active && s_uiSettings.AnimationsEnabled;
        InstallProgress.IsIndeterminate = showProgress;
        InstallProgress.Visibility = VisibleWhen(showProgress);

        bool showLog = active || App.Launcher.HasAcquireLog;
        InstallLogBorder.Visibility = VisibleWhen(showLog);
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

    private async void OpenTool_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: ToolInfo tool }) return;
        if (tool.IsGui)
        {
            await LaunchAsync(tool, tool.LaunchesElevated);
        }
        else
        {
            App.MainWindowInstance?.NavigateToTool(tool);
        }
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
            App.LogUiError("HomePage.LaunchAsync", ex);
            App.MainWindowInstance?.ShowToast("Something went wrong while SysHub started the tool.", InfoBarSeverity.Error, title);
        }
    }

    private void RunQuickCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: QuickCommand command })
        {
            App.MainWindowInstance?.NavigateToTool(command.Tool, autoRunArguments: command.RawArguments);
        }
    }

    private void CopyQuickCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: QuickCommand command }) return;
        try
        {
            var package = new DataPackage();
            package.SetText(command.ClipboardText);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            App.MainWindowInstance?.ShowToast(command.ClipboardText, InfoBarSeverity.Informational, "Copied");
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.CopyQuickCommand_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not copy the command. Try again.", InfoBarSeverity.Error, "Copy failed");
        }
    }

    private async void ContextLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool }) await LaunchAsync(tool, tool.LaunchesElevated);
    }

    private async void ContextLaunchAlt_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolInfo tool }) await LaunchAsync(tool, !tool.LaunchesElevated);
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
                App.MainWindowInstance?.ShowToast("Could not save your pinned tools.", InfoBarSeverity.Error, "Pin not changed");
            }
            BindDashboard(force: true);
        }
        catch (Exception ex)
        {
            tool.IsPinned = previous;
            App.LogUiError("HomePage.ContextTogglePin_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not save your pinned tools.", InfoBarSeverity.Error, "Pin not changed");
            BindDashboard(force: true);
        }
    }

    private void OpenWelcome_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("tour");

    private void WelcomeBanner_CloseButtonClick(InfoBar sender, object args)
    {
        UiLocalStateStore.Shared.Update(state => state.WelcomeBannerDismissed = true);
        BindWelcome(suiteFound: true);
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("settings");

    private void OpenToolsFolder_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("openfolder");

    private void BrowseAll_Click(object sender, RoutedEventArgs e)
        => App.MainWindowInstance?.NavigateToTag("all");

    private async void InstallStoreWinGet_Click(object sender, RoutedEventArgs e)
        => await StartSuiteAcquisitionAsync(AcquireEdition.Store);

    private async void InstallPortableWinGet_Click(object sender, RoutedEventArgs e)
        => await StartSuiteAcquisitionAsync(AcquireEdition.WinGetPortable);

    private async Task StartSuiteAcquisitionAsync(AcquireEdition edition)
    {
        const string failedTitle = "Install did not start";
        try
        {
            var res = await App.Launcher.StartAcquireAsync(
                edition,
                upgrade: false,
                initialStatusLine: "Starting WinGet installation of official Microsoft Sysinternals Suite...");
            SyncAcquireUi();
            if (res.Success)
            {
                App.MainWindowInstance?.ShowToast("Follow the progress in the install log on Home.", InfoBarSeverity.Informational, "Installing the Sysinternals Suite");
            }
            else
            {
                App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Error, failedTitle);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.StartSuiteAcquisitionAsync", ex);
            App.MainWindowInstance?.ShowToast("Something went wrong while SysHub started the install.", InfoBarSeverity.Error, failedTitle);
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
            App.MainWindowInstance?.ShowToast("SysHub could not cancel the install.", InfoBarSeverity.Error, "Install not cancelled");
        }
    }

    private async void OpenMicrosoftStore_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenMicrosoftStoreAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Error, "Microsoft Store did not open");
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.OpenMicrosoftStore_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not open the Microsoft Store page.", InfoBarSeverity.Error, "Microsoft Store did not open");
        }
    }

    private async void RescanAfterInstall_Click(object sender, RoutedEventArgs e)
    {
        if (App.Discovery.IsRescanning) return;
        try
        {
            bool ok = await App.Discovery.RescanAsync();
            BindDashboard(force: true);
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast("SysHub could not look for the Sysinternals tools.", InfoBarSeverity.Error, "Rescan failed");
                return;
            }
            int count = App.Discovery.Tools.Count;
            App.MainWindowInstance?.ShowToast(
                $"Rescanned: {count} {(count == 1 ? "tool" : "tools")} found.",
                count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                "Scan complete");
        }
        catch (Exception ex)
        {
            App.LogUiError("HomePage.RescanAfterInstall_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not look for the Sysinternals tools.", InfoBarSeverity.Error, "Rescan failed");
        }
    }
}
