using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace SysinternalsHub.Views;

public sealed partial class SettingsPage : Page
{
    // Both outlive the page, because the page is created again on every visit.
    private static string? s_customDirDraft;
    // The service keeps a rejection until the next change, so the page notes which one the user has moved on from.
    private static ToolsFolderApplyResult? s_dismissedRejection;

    private bool _loading = true;
    private bool _followsAcquireLog = true;
    private double _acquireLogOffset;
    private string _lastSavedCustomDir = string.Empty;
    private (SuiteInstallInfo? Install, string Folder) _checkedCustomDir;
    // Why the saved folder gives SysHub no tools. Null when it gives some, and while the folder is being checked.
    private string? _emptyCustomDirReason;

    public SettingsPage()
    {
        InitializeComponent();
        AboutExpander.Description = $"Version {typeof(App).Assembly.GetName().Version?.ToString(3)}, MIT License";
        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;
        App.Discovery.IsRescanningChanged -= Discovery_Changed;
        App.Discovery.IsRescanningChanged += Discovery_Changed;
        App.Discovery.ToolsFolderApplyChanged -= Discovery_ToolsFolderApplyChanged;
        App.Discovery.ToolsFolderApplyChanged += Discovery_ToolsFolderApplyChanged;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Settings.SettingsChanged += Settings_Changed;
        App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
        App.Launcher.AcquireLogChanged += Launcher_AcquireLogChanged;
        App.Launcher.AcquireFlowStateChanged -= Launcher_AcquireFlowStateChanged;
        App.Launcher.AcquireFlowStateChanged += Launcher_AcquireFlowStateChanged;

        // Anything can have changed between OnNavigatedTo and these subscriptions.
        LoadSettingsIntoUi();
        RenderAcquire();
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.IsRescanningChanged -= Discovery_Changed;
        App.Discovery.ToolsFolderApplyChanged -= Discovery_ToolsFolderApplyChanged;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
        App.Launcher.AcquireFlowStateChanged -= Launcher_AcquireFlowStateChanged;
    }

    // A new catalog takes back the elevation answer, so the toggle has to lock before the next click is handled.
    private void Discovery_Changed(object? sender, EventArgs e)
    {
        RenderCustomDir();
        BindInstallInfo();
        RenderElevation();
    }

    private void Discovery_ToolsFolderApplyChanged(object? sender, EventArgs e)
    {
        Discovery_Changed(sender, e);
        if (App.Discovery.ToolsFolderApplyInProgress is null) AnnounceCustomDirNotice();
    }

    private void Settings_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(LoadSettingsIntoUi);

    private void Launcher_AcquireFlowStateChanged(AcquireFlowState state) => RenderAcquire();

    private void Launcher_AcquireLogChanged(string logText) => RenderAcquireLog();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _lastSavedCustomDir = App.Settings.Current.CustomToolsDirectory;
        CustomDirBox.Text = s_customDirDraft ?? _lastSavedCustomDir;
        LoadSettingsIntoUi();
        RenderAcquire();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        string entered = CustomDirBox.Text.Trim();
        bool isUntriedEdit = entered != App.Settings.Current.CustomToolsDirectory
            && entered != App.Discovery.ToolsFolderApplyInProgress?.Folder
            && entered != LastRejection?.Folder;
        s_customDirDraft = isUntriedEdit ? CustomDirBox.Text : null;
    }

    private void LoadSettingsIntoUi()
    {
        _loading = true;
        var s = App.Settings.Current;

        ThemeComboBox.SelectedIndex = s.ThemePreference switch
        {
            AppThemePreference.Dark => 1,
            AppThemePreference.Light => 2,
            _ => 0
        };

        BackdropComboBox.SelectedIndex = s.BackdropPreference switch
        {
            AppBackdropPreference.Mica => 1,
            AppBackdropPreference.Acrylic => 2,
            _ => 0
        };

        AutoEulaToggle.IsOn = s.AutoAcceptEula;
        DefaultAdminToggle.IsOn = s.DefaultRunElevated;
        PreferWtToggle.IsOn = s.PreferWindowsTerminal;
        MinimizeTrayToggle.IsOn = s.MinimizeToTray;

        RenderCustomDir();

        BindInstallInfo();
        RenderElevation();
        RenderInstallUnusedNotice();
        _loading = false;
    }

    private void RenderElevation()
    {
        var eligibility = App.Discovery.EvaluateInstalledToolsElevation();
        bool isChecking = eligibility.Refusal == ElevationRefusal.StillChecking;
        bool isChangingFolder = App.Discovery.ToolsFolderApplyInProgress is not null;
        bool isOn = App.Settings.Current.DefaultRunElevated;
        // Every rescan checks again, usually in an instant. Changing the notice for that would move the page, so the check
        // closes it only when the setting that it warns about is off.
        bool isWarningOver = !isOn && ElevationNotice.Severity == InfoBarSeverity.Warning;
        bool isNoticeOpen = isChecking ? ElevationNotice.IsOpen && !isWarningOver : !eligibility.IsAllowed;
        bool offersTurnOff = isOn && isNoticeOpen;
        if (!offersTurnOff) PassFocus(TurnOffDefaultAdminBtn, DefaultAdminToggle);

        string description = IsSysHubElevated
            ? "SysHub is running as administrator, so every tool it starts runs as administrator too, whether this is on or off."
            : "Launch, the tray menu, and the Process Explorer and TCPView buttons in Live Monitor ask Windows for administrator rights. This does not apply to the data that Live Monitor shows, to tools that you run inside SysHub, or to the terminal commands on a tool's page.";
        string lockReason = (isOn, isChangingFolder, isChecking) switch
        {
            (true, _, _) => string.Empty,
            (_, true, _) => " You can turn this on after the change to the tools folder ends.",
            (_, _, true) => $" {eligibility.Message}",
            _ => string.Empty
        };
        DefaultAdminCard.Description = description + lockReason;
        // The answer is for the old folder until the change ends.
        DefaultAdminToggle.IsEnabled = isOn || (eligibility.IsAllowed && !isChangingFolder);
        ElevationCheckRing.IsActive = isChecking;
        ElevationCheckRing.Visibility = ShowIf(isChecking);

        if (!isChecking)
        {
            (ElevationNotice.Severity, ElevationNotice.Title, ElevationNotice.Message) = eligibility switch
            {
                // The service says that the tools aren't installed, but they can be in a place that SysHub skips.
                _ when !App.Discovery.InstallInfo.IsFound =>
                    (InfoBarSeverity.Informational, string.Empty, "SysHub found no Sysinternals tools that it could run as administrator."),
                { Refusal: ElevationRefusal.Untrusted } when isOn => (
                    InfoBarSeverity.Warning,
                    "Some tools will not start until this setting is off",
                    $"This affects Live Monitor and the tray menu. Home, All Tools, and a tool's page start those tools without administrator rights. {eligibility.Message}"),
                _ => (InfoBarSeverity.Informational, string.Empty, eligibility.Message)
            };
        }
        TurnOffDefaultAdminBtn.Visibility = ShowIf(offersTurnOff);
        SetOpen(ElevationNotice, isNoticeOpen);
    }

    private static ToolsFolderApplyResult? LastRejection
        => App.Discovery.LastToolsFolderApply is { IsApplied: false } rejected ? rejected : null;

    /// <summary>The last change that was saved, for as long as the setting still has its value.</summary>
    private static ToolsFolderApplyResult? CurrentChange
        => App.Discovery.LastToolsFolderApply is { IsApplied: true } applied
            && applied.Folder == App.Settings.Current.CustomToolsDirectory ? applied : App.Discovery.RevertibleToolsFolderApply;

    private void CustomDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // This event also comes late for text that the page put in the box, which is the saved folder or the one it tried.
        string entered = CustomDirBox.Text.Trim();
        if (entered != App.Settings.Current.CustomToolsDirectory && entered != LastRejection?.Folder)
        {
            s_dismissedRejection = LastRejection;
        }
        RenderCustomDir();
    }

    private void RenderCustomDir()
    {
        CheckEmptyCustomDir();

        string saved = App.Settings.Current.CustomToolsDirectory;
        var apply = App.Discovery.ToolsFolderApplyInProgress;
        bool editable = apply is null && !App.Discovery.IsCustomToolsFolderIgnored;
        bool offersRevert = editable && App.Discovery.RevertibleToolsFolderApply is not null;
        if (!offersRevert) PassFocus(RevertCustomDirBtn, CustomDirBox);

        bool followsSaved = saved != _lastSavedCustomDir && CustomDirBox.Text.Trim() == _lastSavedCustomDir;
        _lastSavedCustomDir = saved;
        if (apply is not null) CustomDirBox.Text = apply.Folder;
        else if (followsSaved) CustomDirBox.Text = saved;
        string entered = CustomDirBox.Text.Trim();

        CustomDirBox.IsEnabled = editable;
        BrowseCustomDirBtn.IsEnabled = editable;
        ApplyCustomDirBtn.IsEnabled = editable && entered != saved;
        ClearCustomDirBtn.IsEnabled = editable && (entered.Length > 0 || saved.Length > 0);
        UseInstalledEditionBtn.IsEnabled = editable;
        RevertCustomDirBtn.Visibility = ShowIf(offersRevert);

        var notice = DescribeCustomDir();
        if (notice is { } shown)
        {
            (CustomDirNotice.Severity, CustomDirNotice.Title, CustomDirNotice.Message) = shown;
            // Only a rejection is an error. The other notices describe what SysHub does now, so they stay.
            CustomDirNotice.IsClosable = shown.Severity == InfoBarSeverity.Error;
        }
        SetOpen(CustomDirNotice, notice is not null);
    }

    // WinUI announces an InfoBar only when it opens, and this one stays open while the result replaces the progress text.
    private void AnnounceCustomDirNotice()
        => FrameworkElementAutomationPeer.CreatePeerForElement(CustomDirNotice)?.RaiseNotificationEvent(
            AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.ImportantMostRecent,
            CustomDirNotice.Title.Length == 0 ? CustomDirNotice.Message : $"{CustomDirNotice.Title}. {CustomDirNotice.Message}",
            "CustomToolsFolderResult");

    private static bool LacksCustomDirTools => UsesCustomDir && !App.Discovery.InstallInfo.IsFound;

    // The catalog says only that the saved folder has no tools, not whether the folder is missing or out of reach.
    private async void CheckEmptyCustomDir()
    {
        var subject = (App.Discovery.InstallInfo, App.Settings.Current.CustomToolsDirectory);
        if (subject == _checkedCustomDir) return;
        _checkedCustomDir = subject;
        _emptyCustomDirReason = null;
        if (!LacksCustomDirTools) return;

        string reason = $"SysHub found no Sysinternals tools in {subject.CustomToolsDirectory}. Rescan to look again.";
        await ReportFailureAsync("Tools folder check failed", "SysHub couldn't check the custom tools folder.", async () =>
        {
            var check = await App.Discovery.CheckCustomToolsFolderAsync(subject.CustomToolsDirectory);
            reason = check.Verdict switch
            {
                ToolsFolderVerdict.Missing or ToolsFolderVerdict.Unreachable or ToolsFolderVerdict.Unreadable =>
                    $"{check.Message} Rescan when the folder is available again.",
                _ when check.CanApply => reason,
                _ => check.Message
            };
        });
        if (subject != _checkedCustomDir) return;
        _emptyCustomDirReason = reason;
        RenderCustomDir();
    }

    private (InfoBarSeverity Severity, string Title, string Message)? DescribeCustomDir()
    {
        if (App.Discovery.IsCustomToolsFolderIgnored)
        {
            return (InfoBarSeverity.Informational, string.Empty, SysinternalsDiscoveryService.CustomToolsFolderIgnoredMessage);
        }
        if (App.Discovery.ToolsFolderApplyInProgress is { } apply)
        {
            return (InfoBarSeverity.Informational, string.Empty, DescribeProgress(apply));
        }
        if (LastRejection is { } rejected && !ReferenceEquals(rejected, s_dismissedRejection))
        {
            string title = rejected.Folder switch
            {
                "" => "SysHub didn't clear the custom tools folder",
                // This folder is the setting already, so there was nothing to change it to.
                var folder when IsSavedFolder(folder) => string.Empty,
                var folder => $"SysHub didn't change the tools folder to {folder}"
            };
            bool isInBox = CustomDirBox.Text.Trim() != App.Settings.Current.CustomToolsDirectory;
            string hint = isInBox ? " Press Esc in the box to go back to the saved setting." : string.Empty;
            return (InfoBarSeverity.Error, title, $"{rejected.Message}{hint}{DescribeRevert()}");
        }
        if (CurrentChange is { } applied)
        {
            var info = App.Discovery.InstallInfo;
            bool isCatalogCurrent = applied.Status != ToolsFolderApplyStatus.AppliedWithoutRescan
                || App.Discovery.IsCatalogCurrentForLastApply;
            bool isGood = isCatalogCurrent && info.IsFound;
            return (
                isGood ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                string.Empty,
                $"{(isCatalogCurrent ? DescribeChange(applied) : applied.Message)}{DescribeRevert()}");
        }
        if (_emptyCustomDirReason is { } reason) return (InfoBarSeverity.Warning, string.Empty, reason);
        return LacksCustomDirTools
            ? (InfoBarSeverity.Informational, string.Empty, $"Checking {App.Settings.Current.CustomToolsDirectory}...")
            : null;
    }

    private static string DescribeProgress(ToolsFolderApply apply) => apply switch
    {
        { Stage: ToolsFolderApplyStage.StillSaving } =>
            "SysHub is still saving this change and can't tell yet whether it worked. A slow drive or network share can take a few minutes. You can leave this page.",
        { Stage: ToolsFolderApplyStage.Scanning, Folder: "" } => "Cleared the custom tools folder. Scanning for tools...",
        { Stage: ToolsFolderApplyStage.Scanning } => $"Saved {apply.Folder}. Scanning for tools...",
        { Folder: "" } => "Clearing the custom tools folder...",
        { Stage: ToolsFolderApplyStage.CheckingFolder } => $"Checking {apply.Folder}...",
        _ => $"Saving {apply.Folder}..."
    };

    // The result keeps the tool count of its own time. A later rescan changes the count, so this reads the current catalog.
    private string DescribeChange(ToolsFolderApplyResult applied)
    {
        string change = applied.Folder.Length == 0
            ? "SysHub now finds the tools folder automatically."
            : $"SysHub now uses {applied.Folder}.";
        string found = App.Discovery.InstallInfo.IsFound
            ? $"Tools found: {App.Discovery.Tools.Count(tool => tool.IsInstalled)}."
            : _emptyCustomDirReason ?? "It found no Sysinternals tools.";
        return $"{change} {found}";
    }

    private static string DescribeRevert() => App.Discovery.RevertibleToolsFolderApply switch
    {
        null => string.Empty,
        { PreviousFolder: "" } => " Revert makes this setting blank again.",
        { PreviousFolder: var previous } => $" Revert goes back to {previous}."
    };

    // The setting is a full path, but a rejection keeps the text as it was entered.
    private static bool IsSavedFolder(string entered)
        => string.Equals(
            Path.TrimEndingDirectorySeparator(entered),
            App.Settings.Current.CustomToolsDirectory,
            StringComparison.OrdinalIgnoreCase);

    private static bool UsesCustomDir
        => !App.Discovery.IsCustomToolsFolderIgnored && App.Settings.Current.CustomToolsDirectory.Length > 0;

    private static bool IsSysHubElevated => App.Discovery.InstallInfo.IsRunningElevated;

    private void BindInstallInfo()
    {
        var info = App.Discovery.InstallInfo;

        RescanBtn.IsEnabled = !App.Discovery.IsRescanning && App.Discovery.ToolsFolderApplyInProgress is null;
        InstallExpander.Description = info switch
        {
            _ when App.Discovery.IsRescanning => "SysHub is still scanning for your tools. A network folder can take a few minutes.",
            { IsFound: true } => $"{info.TotalToolsCount} {(info.TotalToolsCount == 1 ? "tool" : "tools")} ({info.GuiToolsCount} GUI, {info.CliToolsCount} CLI)",
            _ when IsSysHubElevated =>
                @"No tools found in the places SysHub uses while it runs as administrator. It skips your custom tools folder, your user profile, C:\Sysinternals, and PATH, so tools there are not listed.",
            _ => UsesCustomDir ? "Not installed in the custom tools folder" : "Not installed"
        };
        CustomDirCard.Description = IsSysHubElevated
            ? @"While SysHub runs as administrator, it looks only in the Microsoft Store edition, WinGet installs for all users, and the Sysinternals folder in Program Files, in this order. It starts a tool only if programs without administrator rights can't change it and, outside the Store edition, Microsoft signed it and every program file beside it. It skips this setting, WinGet installs in your user profile, folders such as C:\Sysinternals, and PATH."
            : @"Leave this blank to use the first install SysHub finds, in this order: Microsoft Store, WinGet, a standard Sysinternals folder such as C:\Sysinternals, then PATH.";
        InstallSourceText.Text = info switch
        {
            { IsStorePackage: true } => "Microsoft Store edition",
            { IsWinGetPortable: true } => "WinGet portable edition",
            _ => UsesCustomDir ? "Custom tools folder" : "Local folder"
        };
        PackageIdText.Text = info.PackageFullName;
        PackageVersionText.Text = info.FormattedVersion;
        ToolsDirText.Text = info.ToolsDirectory;

        InstallSourceCard.Visibility = ShowIf(info.IsFound);
        PackageIdCard.Visibility = ShowIf(info.IsFound && info.PackageFullName.Length > 0);
        // Every other install type puts a label such as "Local ZIP" in Version.
        PackageVersionCard.Visibility = ShowIf(info.IsStorePackage);
        ToolsDirCard.Visibility = ShowIf(info.IsFound);

        AcquireExpander.Description = UsesCustomDir
            ? "Choose an edition. SysHub installs it with WinGet, but keeps using your custom tools folder until you clear it."
            : "Choose an edition. SysHub installs it with WinGet.";

        PreferWtToggle.IsEnabled = info.WindowsTerminalAvailable;
        PreferWtCard.Description = info switch
        {
            _ when IsSysHubElevated => "Command-line tools open in Command Prompt while SysHub runs as administrator.",
            { WindowsTerminalAvailable: true } =>
                "Windows Terminal is available. Command-line tools open in a new Windows Terminal tab, or in Command Prompt when this is off. A terminal that runs as administrator always opens in Command Prompt.",
            _ => "SysHub can't find Windows Terminal, so command-line tools open in Command Prompt."
        };

        bool allUsersPortableNeedsAdmin = !IsSysHubElevated
            && info.IsWinGetPortable
            && IsInstalledForAllUsers(info.ToolsDirectory);
        PortableEditionCard.Description = (IsSysHubElevated, allUsersPortableNeedsAdmin) switch
        {
            (true, _) =>
                "Installs for all users, because SysHub is running as administrator. SysHub can run these tools as administrator if their files pass its checks.",
            (_, true) =>
                "Installed for all users. SysHub can run these tools as administrator if their files pass its checks. Run SysHub as administrator to update this edition.",
            _ => "Installs to your user profile, because SysHub isn't running as administrator. SysHub can't run tools from there as administrator."
        };
        NameAcquireButton(AcquireStoreBtn, info.IsStorePackage, "Microsoft Store edition");
        NameAcquireButton(AcquirePortableBtn, info.IsWinGetPortable, "WinGet portable edition");
        string portableTip = allUsersPortableNeedsAdmin
            ? "Run SysHub as administrator to update the all-users WinGet portable edition."
            : string.Empty;
        ToolTipService.SetToolTip(AcquirePortableBtn, portableTip.Length > 0 ? portableTip : null);
        AutomationProperties.SetHelpText(AcquirePortableBtn, portableTip);
    }

    private static bool IsInstalledForAllUsers(string folder)
        => folder.StartsWith(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"WinGet\Packages\"),
            StringComparison.OrdinalIgnoreCase);

    private static Visibility ShowIf(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    // A StackPanel leaves a gap for a closed bar, but not for a collapsed one. A bar must be visible to announce itself as
    // it opens.
    private static void SetOpen(InfoBar bar, bool isOpen)
    {
        bar.Visibility = ShowIf(isOpen);
        bar.IsOpen = isOpen;
    }

    // WinUI moves the focus of a control that goes away to the next one, where a second key press would change that setting.
    private static void PassFocus(Control leaving, Control heir)
    {
        if (leaving.FocusState != FocusState.Unfocused) App.MainWindowInstance?.MoveFocus(heir);
    }

    private static void NameAcquireButton(Button button, bool isInstalled, string edition)
    {
        string verb = isInstalled ? "Update" : "Install";
        button.Content = verb;
        AutomationProperties.SetName(button, $"{verb} the {edition}");
    }

    private void RenderAcquire()
    {
        var state = App.Launcher.AcquireState;
        bool isActive = App.Launcher.IsAcquireActive;
        Visibility whileActive = ShowIf(isActive);

        bool allUsersPortableNeedsAdmin = !IsSysHubElevated
            && App.Discovery.InstallInfo.IsWinGetPortable
            && IsInstalledForAllUsers(App.Discovery.InstallInfo.ToolsDirectory);
        AcquireStoreBtn.IsEnabled = !isActive;
        AcquirePortableBtn.IsEnabled = !isActive && !allUsersPortableNeedsAdmin;

        AcquireCard.Visibility = ShowIf(state != AcquireFlowState.Idle);
        (AcquireCard.Header, AcquireCard.Description) = state switch
        {
            AcquireFlowState.Running => ("Installing or updating the Sysinternals Suite", string.Empty),
            AcquireFlowState.Cancelling => ("Cancelling...", string.Empty),
            _ => DescribeAcquireResult(App.Launcher.LastAcquireResult)
        };
        AcquireProgressBar.Visibility = whileActive;
        CancelAcquireBtn.Visibility = whileActive;
        CancelAcquireBtn.IsEnabled = state == AcquireFlowState.Running;
        CancelAcquireBtn.Content = state == AcquireFlowState.Cancelling ? "Cancelling..." : "Cancel";
        DismissAcquireLogBtn.Visibility = ShowIf(state == AcquireFlowState.Ended);

        RenderInstallUnusedNotice();
        RenderAcquireLog();
    }

    private static (string Headline, string Detail) DescribeAcquireResult(AcquireResult? result) => result switch
    {
        { Outcome: AcquireOutcome.Succeeded, IsEditionInstalled: true } => ("The Sysinternals Suite is installed", result.Message),
        { Outcome: AcquireOutcome.Cancelled } => ("The installation or update was cancelled", string.Empty),
        { Outcome: AcquireOutcome.TimedOut } => ("The installation or update timed out", result.Message),
        { Outcome: AcquireOutcome.Failed } => ("The installation or update failed", result.Message),
        _ => ("The installation or update has ended", result?.Message ?? string.Empty)
    };

    private void RenderInstallUnusedNotice()
    {
        var lastAcquire = App.Launcher.LastAcquireResult;
        bool succeeded = App.Launcher.AcquireState == AcquireFlowState.Ended
            && lastAcquire is { Outcome: AcquireOutcome.Succeeded, IsEditionInstalled: true };
        bool shadowedByCustomDir = succeeded && UsesCustomDir;
        bool shadowedByStore = succeeded && !UsesCustomDir
            && App.Launcher.LastAcquireEdition == AcquireEdition.WinGetPortable
            && App.Discovery.InstallInfo.IsStorePackage;

        // Discovery reports only the install in use, so the page can't know whether the Store edition is present too.
        InstallUnusedNotice.Message = shadowedByStore
            ? "The WinGet portable edition is installed, but SysHub continues using the Microsoft Store edition because it takes priority."
            : $"The edition you chose is installed, but SysHub still uses your custom tools folder, {App.Settings.Current.CustomToolsDirectory}. If you clear that folder, SysHub uses the Microsoft Store edition when it is installed, and the WinGet portable edition when it is not.";
        UseInstalledEditionBtn.Visibility = ShowIf(shadowedByCustomDir);
        bool isOpen = shadowedByCustomDir || shadowedByStore;
        if (!shadowedByCustomDir) PassFocus(UseInstalledEditionBtn, CustomDirBox);
        SetOpen(InstallUnusedNotice, isOpen);
    }

    private void RenderAcquireLog()
    {
        AcquireLogText.Text = App.Launcher.AcquireLogText;
        AcquireLogBorder.Visibility = ShowIf(App.Launcher.HasAcquireLog);
        CopyAcquireLogBtn.IsEnabled = App.Launcher.HasAcquireLog;
        if (_followsAcquireLog) ScrollAcquireLogToEnd();
    }

    // A scroll to the end takes effect a frame later, when more text can have moved the end. Only a move up is the user's.
    private void AcquireLogScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        double offset = AcquireLogScrollViewer.VerticalOffset;
        bool isAtEnd = offset >= AcquireLogScrollViewer.ScrollableHeight - 1;
        bool movedUp = offset < _acquireLogOffset;
        _followsAcquireLog = isAtEnd || (_followsAcquireLog && !movedUp);
        _acquireLogOffset = offset;
    }

    // The expander unloads the log when it is scrolled far out of view, and loads it again on the way back.
    private void AcquireLogScrollViewer_Loaded(object sender, RoutedEventArgs e)
    {
        if (_followsAcquireLog) ScrollAcquireLogToEnd();
    }

    private void ScrollAcquireLogToEnd()
    {
        AcquireLogScrollViewer.UpdateLayout();
        // The service trims a long log from the start, which also moves the view up.
        _acquireLogOffset = Math.Min(_acquireLogOffset, AcquireLogScrollViewer.ScrollableHeight);
        AcquireLogScrollViewer.ChangeView(null, AcquireLogScrollViewer.ScrollableHeight, null, true);
    }

    private async void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeComboBox.SelectedItem is ComboBoxItem { Tag: string theme })
        {
            await SaveAsync(new RunnerSettingsPatch { Theme = theme });
        }
    }

    private async void BackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BackdropComboBox.SelectedItem is ComboBoxItem { Tag: string backdrop })
        {
            await SaveAsync(new RunnerSettingsPatch { Backdrop = backdrop });
        }
    }

    private async void AutoEulaToggle_Toggled(object sender, RoutedEventArgs e)
        => await SaveAsync(new RunnerSettingsPatch { AutoAcceptEula = AutoEulaToggle.IsOn });

    private async void DefaultAdminToggle_Toggled(object sender, RoutedEventArgs e)
        => await SaveAsync(new RunnerSettingsPatch { DefaultRunElevated = DefaultAdminToggle.IsOn });

    private async void TurnOffDefaultAdmin_Click(object sender, RoutedEventArgs e)
        => await RunWhileDisabledAsync(
            sender,
            "Setting not saved",
            "SysHub couldn't save that setting. Try again.",
            () => SaveAsync(new RunnerSettingsPatch { DefaultRunElevated = false }));

    private async void PreferWtToggle_Toggled(object sender, RoutedEventArgs e)
        => await SaveAsync(new RunnerSettingsPatch { PreferWindowsTerminal = PreferWtToggle.IsOn });

    private async void MinimizeTrayToggle_Toggled(object sender, RoutedEventArgs e)
        => await SaveAsync(new RunnerSettingsPatch { MinimizeToTray = MinimizeTrayToggle.IsOn });

    private async Task SaveAsync(RunnerSettingsPatch patch)
    {
        if (_loading) return;

        var outcome = SettingsPatchOutcome.Failed;
        try
        {
            outcome = await App.Settings.PatchDetailedAsync(patch);
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.SaveAsync", ex);
        }
        if (outcome == SettingsPatchOutcome.Saved) return;

        if (outcome == SettingsPatchOutcome.TimedOut)
        {
            App.MainWindowInstance?.ShowToast(
                "Saving this setting is taking longer than usual, so SysHub can't tell yet whether it worked.",
                InfoBarSeverity.Warning,
                "Save delayed");
            return;
        }

        LoadSettingsIntoUi();
        App.MainWindowInstance?.ShowToast("SysHub couldn't save that setting. Try again.", InfoBarSeverity.Error, "Setting not saved");
    }

    private async void RescanButton_Click(object sender, RoutedEventArgs e)
        => await ReportFailureAsync("Rescan failed", "SysHub couldn't rescan your tools. Try again.", async () =>
        {
            if (!await App.Discovery.RescanAsync())
            {
                App.MainWindowInstance?.ShowToast("SysHub couldn't rescan your tools. Try again.", InfoBarSeverity.Error, "Rescan failed");
                return;
            }

            int count = App.Discovery.Tools.Count;
            App.MainWindowInstance?.ShowToast(
                count == 1 ? "Rescanned: 1 tool found." : $"Rescanned: {count} tools found.",
                count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
                "Scan complete");
        });

    private async void OpenToolsFolder_Click(object sender, RoutedEventArgs e)
        => await OpenAsync(sender, "Could not open the tools folder", "SysHub couldn't open the tools folder.", App.Launcher.OpenToolsFolderAsync);

    private static Task OpenAsync(object sender, string failureTitle, string failureMessage, Func<Task<LaunchResult>> open)
        => RunWhileDisabledAsync(sender, failureTitle, failureMessage, async () =>
        {
            var result = await open();
            if (!result.Success) App.MainWindowInstance?.ShowToast(result.Message, InfoBarSeverity.Error, failureTitle);
        });

    private static async Task RunWhileDisabledAsync(object sender, string failureTitle, string failureMessage, Func<Task> action)
    {
        var button = (Button)sender;
        button.IsEnabled = false;
        await ReportFailureAsync(failureTitle, failureMessage, action);
        button.IsEnabled = true;
    }

    private async void BrowseCustomDir_Click(object sender, RoutedEventArgs e)
    {
        StorageFolder? picked = null;
        await RunWhileDisabledAsync(sender, "Could not open folder picker", "SysHub couldn't open the folder picker.", async () =>
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
            picked = await picker.PickSingleFolderAsync();
        });
        if (picked is not null)
        {
            if (string.IsNullOrWhiteSpace(picked.Path))
            {
                App.MainWindowInstance?.ShowToast(
                    "Choose a folder on a drive or network share with a path, not a virtual library or device.",
                    InfoBarSeverity.Warning,
                    "Folder cannot be used");
                return;
            }
            await ApplyCustomDirAsync(picked.Path);
        }
    }

    private async void ApplyCustomDir_Click(object sender, RoutedEventArgs e)
        => await ApplyCustomDirAsync(CustomDirBox.Text);

    private async void CustomDirBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ApplyCustomDirBtn.IsEnabled)
        {
            e.Handled = true;
            await ApplyCustomDirAsync(CustomDirBox.Text);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            RestoreSavedCustomDir();
        }
    }

    private async void ClearCustomDir_Click(object sender, RoutedEventArgs e)
    {
        if (App.Settings.Current.CustomToolsDirectory.Length == 0)
        {
            RestoreSavedCustomDir();
            return;
        }
        await ApplyCustomDirAsync(string.Empty);
    }

    private void CustomDirNotice_CloseButtonClick(InfoBar sender, object args)
    {
        s_dismissedRejection = LastRejection;
        CustomDirBox.Focus(FocusState.Programmatic);
    }

    // The bar closes itself after its button is clicked, so a notice that the rejection hid can only open afterwards.
    private void CustomDirNotice_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (args.Reason == InfoBarCloseReason.CloseButton) DispatcherQueue.TryEnqueue(RenderCustomDir);
    }

    private void RestoreSavedCustomDir()
    {
        s_dismissedRejection = LastRejection;
        CustomDirBox.Text = App.Settings.Current.CustomToolsDirectory;
        RenderCustomDir();
    }

    private async void RevertCustomDir_Click(object sender, RoutedEventArgs e)
    {
        if (App.Discovery.RevertibleToolsFolderApply is { } change) await ApplyCustomDirAsync(change.PreviousFolder);
    }

    private Task ApplyCustomDirAsync(string folder)
        => ReportFailureAsync("Custom tools folder not changed", "SysHub couldn't change the tools folder.", async () =>
        {
            var change = App.Discovery.ApplyCustomToolsFolderAsync(folder);
            BringCustomDirNoticeIntoView();
            // A slow change can end minutes later, when the user is reading something else on the page or has left it.
            bool isQuick = await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(2))) == change;
            var result = await change;
            if (!IsLoaded && result.Status != ToolsFolderApplyStatus.Superseded)
            {
                var severity = result.Status switch
                {
                    ToolsFolderApplyStatus.Applied => InfoBarSeverity.Success,
                    ToolsFolderApplyStatus.AppliedWithoutTools or ToolsFolderApplyStatus.AppliedWithoutRescan => InfoBarSeverity.Warning,
                    _ => InfoBarSeverity.Error
                };
                App.MainWindowInstance?.ShowToast(result.Message, severity, "Custom tools folder");
            }
            else if (IsLoaded && isQuick)
            {
                BringCustomDirNoticeIntoView();
            }
        });

    private void BringCustomDirNoticeIntoView()
    {
        CustomDirNotice.UpdateLayout();
        CustomDirNotice.StartBringIntoView();
    }

    private static async Task ReportFailureAsync(string failureTitle, string failureMessage, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            App.LogUiError($"SettingsPage: {failureMessage}", ex);
            App.MainWindowInstance?.ShowToast(failureMessage, InfoBarSeverity.Error, failureTitle);
        }
    }

    private async void OpenMicrosoftStore_Click(object sender, RoutedEventArgs e)
        => await OpenAsync(sender, "Microsoft Store did not open", "SysHub couldn't open the Microsoft Store.", App.Launcher.OpenMicrosoftStoreAsync);

    private async void AcquireStore_Click(object sender, RoutedEventArgs e)
        => await StartAcquireAsync(AcquireEdition.Store, App.Discovery.InstallInfo.IsStorePackage, "Microsoft Store edition");

    private async void AcquirePortable_Click(object sender, RoutedEventArgs e)
        => await StartAcquireAsync(AcquireEdition.WinGetPortable, App.Discovery.InstallInfo.IsWinGetPortable, "WinGet portable edition");

    // The service writes most failures to the log, where the user is looking. A refusal that leaves the log alone, such as
    // one while SysHub reconnects, would show nothing.
    private Task StartAcquireAsync(AcquireEdition edition, bool upgrade, string name)
    {
        string failureTitle = upgrade ? "Update did not start" : "Install did not start";
        return ReportFailureAsync(failureTitle, "SysHub couldn't start the installation or update.", async () =>
        {
            _followsAcquireLog = true;
            string logBefore = App.Launcher.AcquireLogText;
            var start = App.Launcher.StartAcquireAsync(edition, upgrade, $"{(upgrade ? "Updating" : "Installing")} the {name}...");
            AcquireCard.UpdateLayout();
            AcquireCard.StartBringIntoView();
            var result = await start;
            if (!result.Success && App.Launcher.AcquireLogText == logBefore)
            {
                var severity = result.ErrorCode is "busy" or "restart_pending"
                    ? InfoBarSeverity.Warning
                    : InfoBarSeverity.Error;
                App.MainWindowInstance?.ShowToast(result.Message, severity, failureTitle);
            }
        });
    }

    private async void CancelAcquire_Click(object sender, RoutedEventArgs e)
        => await ReportFailureAsync("Install not cancelled", "SysHub couldn't cancel the operation.", async () =>
        {
            var result = await App.Launcher.CancelAcquireAsync();
            if (!result.Success)
            {
                var severity = result.ErrorCode == "not_running" ? InfoBarSeverity.Informational : InfoBarSeverity.Error;
                App.MainWindowInstance?.ShowToast(result.Message, severity, "Install not cancelled");
            }
        });

    private void DismissAcquireLog_Click(object sender, RoutedEventArgs e) => App.Launcher.DismissAcquireLog();

    private void CopyAcquireLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(App.Launcher.AcquireLogText);
            Clipboard.SetContent(package);
            App.MainWindowInstance?.ShowToast("Copied the log.", InfoBarSeverity.Informational, "Copied");
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.CopyAcquireLog_Click", ex);
            App.MainWindowInstance?.ShowToast("SysHub couldn't copy the log.", InfoBarSeverity.Error, "Copy failed");
        }
    }

    private async void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
        => await OpenAsync(sender, "GitHub did not open", "SysHub couldn't open the GitHub repository.", App.Launcher.OpenGitHubRepoAsync);

    private async void OpenSysinternalsLicense_Click(object sender, RoutedEventArgs e)
        => await OpenAsync(sender, "License did not open", "SysHub couldn't open the Sysinternals license.", App.Launcher.OpenSysinternalsLicenseAsync);
}
