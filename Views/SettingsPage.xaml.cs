using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SysinternalsHub.Views;

public sealed partial class SettingsPage : Page
{
    private static string? s_unsavedCustomDirDraft;

    private bool _loading = true;
    private bool _customDirDirty;
    private string _lastSyncedCustomDir = string.Empty;

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Settings.SettingsChanged += Settings_Changed;
        App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
        App.Launcher.AcquireLogChanged += Launcher_AcquireLogChanged;
        App.Launcher.AcquireStateChanged -= Launcher_AcquireStateChanged;
        App.Launcher.AcquireStateChanged += Launcher_AcquireStateChanged;
        SyncAcquireUi();
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Launcher.AcquireLogChanged -= Launcher_AcquireLogChanged;
        App.Launcher.AcquireStateChanged -= Launcher_AcquireStateChanged;
    }

    private void Discovery_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(BindInstallInfo);

    private void Settings_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(LoadSettingsIntoUi);

    private void Launcher_AcquireLogChanged(string logText)
        => DispatcherQueue.TryEnqueue(() => UpdateAcquireLog(logText));

    private void Launcher_AcquireStateChanged(bool active)
        => DispatcherQueue.TryEnqueue(SyncAcquireUi);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        string savedDir = App.Settings.Current.CustomToolsDirectory ?? string.Empty;
        if (s_unsavedCustomDirDraft is not null &&
            !string.Equals(s_unsavedCustomDirDraft, savedDir, StringComparison.Ordinal))
        {
            _loading = true;
            CustomDirBox.Text = s_unsavedCustomDirDraft;
            _customDirDirty = true;
            _loading = false;
        }
        else
        {
            s_unsavedCustomDirDraft = null;
            _customDirDirty = false;
        }
        LoadSettingsIntoUi();
        SyncAcquireUi();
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

        string syncedCustomDir = s.CustomToolsDirectory ?? string.Empty;
        if (!_customDirDirty)
        {
            CustomDirBox.Text = syncedCustomDir;
        }
        _lastSyncedCustomDir = syncedCustomDir;
        UpdateClearCustomDirButton();

        BindInstallInfo();
        _loading = false;
    }

    private void CustomDirBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateClearCustomDirButton();
        if (_loading) return;
        _customDirDirty = !string.Equals(CustomDirBox.Text, _lastSyncedCustomDir, StringComparison.Ordinal);
        s_unsavedCustomDirDraft = _customDirDirty ? CustomDirBox.Text : null;
    }

    private void UpdateClearCustomDirButton()
    {
        ClearCustomDirBtn.IsEnabled = !string.IsNullOrWhiteSpace(CustomDirBox.Text)
            || !string.IsNullOrWhiteSpace(App.Settings.Current.CustomToolsDirectory);
    }

    private void BindInstallInfo()
    {
        var info = App.Discovery.InstallInfo;
        PackageIdText.Text = !string.IsNullOrEmpty(info.PackageFullName)
            ? info.PackageFullName
            : (info.IsFound ? info.Version : "Not installed");
        PackageVersionText.Text = info.IsFound
            ? $"{info.FormattedVersion}  •  {info.TotalToolsCount} tools ({info.GuiToolsCount} GUI, {info.CliToolsCount} CLI)"
            : $"{info.FormattedVersion}  •  0 tools detected";
        SignatureStatusText.Text = info.SignatureStatus;
        ToolsDirText.Text = string.IsNullOrEmpty(info.ToolsDirectory) ? "(Not found)" : info.ToolsDirectory;

        WinGetInstallOrUpdateBtn.Content = info.IsStorePackage
            ? "Update Store Edition via WinGet"
            : info.IsWinGetPortable
                ? "Update Portable Edition via WinGet"
                : "Install via WinGet";
        SyncAcquireUi();
    }

    private void SyncAcquireUi()
    {
        bool active = App.Launcher.IsAcquireActive;
        WinGetInstallOrUpdateBtn.IsEnabled = !active;
        WinGetCancelBtn.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        bool showLog = active || App.Launcher.HasAcquireLog;
        SettingsAcquireLogBorder.Visibility = showLog ? Visibility.Visible : Visibility.Collapsed;
        if (showLog)
        {
            UpdateAcquireLog(App.Launcher.AcquireLogText);
        }
    }

    private void UpdateAcquireLog(string logText)
    {
        SettingsAcquireLogBorder.Visibility = Visibility.Visible;
        SettingsAcquireLogText.Text = logText;
        SettingsAcquireLogScrollViewer.UpdateLayout();
        SettingsAcquireLogScrollViewer.ChangeView(null, SettingsAcquireLogScrollViewer.ScrollableHeight, null, true);
    }

    private async void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        try
        {
            if (ThemeComboBox.SelectedItem is ComboBoxItem item &&
                item.Tag is string tag &&
                HubSettings.TryParseThemePreference(tag, out var themePref))
            {
                bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { Theme = themePref.ToString() });
                if (!ok)
                {
                    LoadSettingsIntoUi();
                    App.MainWindowInstance?.ShowToast("Failed to update theme setting.", InfoBarSeverity.Warning, "Settings error");
                }
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.ThemeComboBox_SelectionChanged", ex);
            LoadSettingsIntoUi();
            App.MainWindowInstance?.ShowToast("Failed to update theme setting.", InfoBarSeverity.Warning, "Settings error");
        }
    }

    private async void BackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        try
        {
            if (BackdropComboBox.SelectedItem is ComboBoxItem item &&
                item.Tag is string tag &&
                HubSettings.TryParseBackdropPreference(tag, out var backdropPref))
            {
                bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { Backdrop = backdropPref.ToString() });
                if (!ok)
                {
                    LoadSettingsIntoUi();
                    App.MainWindowInstance?.ShowToast("Failed to update backdrop setting.", InfoBarSeverity.Warning, "Settings error");
                }
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.BackdropComboBox_SelectionChanged", ex);
            LoadSettingsIntoUi();
            App.MainWindowInstance?.ShowToast("Failed to update backdrop setting.", InfoBarSeverity.Warning, "Settings error");
        }
    }

    private async void AutoEulaToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            bool desired = AutoEulaToggle.IsOn;
            bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { AutoAcceptEula = desired });
            if (!ok)
            {
                _loading = true;
                AutoEulaToggle.IsOn = App.Settings.Current.AutoAcceptEula;
                _loading = false;
                App.MainWindowInstance?.ShowToast("Failed to update auto-accept EULA setting.", InfoBarSeverity.Warning, "Settings error");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.AutoEulaToggle_Toggled", ex);
            _loading = true;
            AutoEulaToggle.IsOn = App.Settings.Current.AutoAcceptEula;
            _loading = false;
            App.MainWindowInstance?.ShowToast("Failed to update auto-accept EULA setting.", InfoBarSeverity.Warning, "Settings error");
        }
    }

    private async void DefaultAdminToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            bool desired = DefaultAdminToggle.IsOn;
            bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { DefaultRunElevated = desired });
            if (!ok)
            {
                _loading = true;
                DefaultAdminToggle.IsOn = App.Settings.Current.DefaultRunElevated;
                _loading = false;
                App.MainWindowInstance?.ShowToast("Failed to update default elevation setting.", InfoBarSeverity.Warning, "Settings error");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.DefaultAdminToggle_Toggled", ex);
            _loading = true;
            DefaultAdminToggle.IsOn = App.Settings.Current.DefaultRunElevated;
            _loading = false;
            App.MainWindowInstance?.ShowToast("Failed to update default elevation setting.", InfoBarSeverity.Warning, "Settings error");
        }
    }

    private async void PreferWtToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            bool desired = PreferWtToggle.IsOn;
            bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { PreferWindowsTerminal = desired });
            if (!ok)
            {
                _loading = true;
                PreferWtToggle.IsOn = App.Settings.Current.PreferWindowsTerminal;
                _loading = false;
                App.MainWindowInstance?.ShowToast("Failed to update Windows Terminal preference.", InfoBarSeverity.Warning, "Settings error");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.PreferWtToggle_Toggled", ex);
            _loading = true;
            PreferWtToggle.IsOn = App.Settings.Current.PreferWindowsTerminal;
            _loading = false;
            App.MainWindowInstance?.ShowToast("Failed to update Windows Terminal preference.", InfoBarSeverity.Warning, "Settings error");
        }
    }

    private async void MinimizeTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            bool desired = MinimizeTrayToggle.IsOn;
            bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { MinimizeToTray = desired });
            if (!ok)
            {
                _loading = true;
                MinimizeTrayToggle.IsOn = App.Settings.Current.MinimizeToTray;
                _loading = false;
                App.MainWindowInstance?.ShowToast("Failed to update system tray setting.", InfoBarSeverity.Warning, "Settings error");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.MinimizeTrayToggle_Toggled", ex);
            _loading = true;
            MinimizeTrayToggle.IsOn = App.Settings.Current.MinimizeToTray;
            _loading = false;
            App.MainWindowInstance?.ShowToast("Failed to update system tray setting.", InfoBarSeverity.Warning, "Settings error");
        }
    }

    private async void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            bool ok = await App.Discovery.RescanAsync();
            BindInstallInfo();
            if (!ok)
            {
                App.MainWindowInstance?.ShowToast(
                    "Could not rescan Sysinternals tools — Runner request failed.",
                    InfoBarSeverity.Warning,
                    "Rescan failed");
                return;
            }

            App.MainWindowInstance?.ShowToast(
                $"Rescanned: {App.Discovery.Tools.Count} Sysinternals tools found.",
                App.Discovery.Tools.Count > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                "Scan complete");
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.RescanButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not rescan Sysinternals tools.", InfoBarSeverity.Warning, "Rescan failed");
        }
    }

    private async void OpenToolsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenToolsFolderAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.OpenToolsFolder_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open Sysinternals Tools folder.", InfoBarSeverity.Warning);
        }
    }

    private async void BrowseCustomDir_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is null) return;
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));

            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                CustomDirBox.Text = folder.Path;
                await ApplyCustomDirectoryAsync(folder.Path);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError($"FolderPicker failed: {ex.Message}");
            App.MainWindowInstance?.ShowToast("Could not open folder picker.", InfoBarSeverity.Warning);
        }
    }

    private async void ApplyCustomDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ApplyCustomDirectoryAsync(CustomDirBox.Text.Trim());
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.ApplyCustomDir_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to save custom tools directory setting.", InfoBarSeverity.Warning, "Update failed");
        }
    }

    private async void ClearCustomDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ApplyCustomDirectoryAsync(string.Empty);
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.ClearCustomDir_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to clear custom tools directory setting.", InfoBarSeverity.Warning, "Update failed");
        }
    }

    private async Task ApplyCustomDirectoryAsync(string customDir)
    {
        bool ok = await App.Settings.PatchAsync(new RunnerSettingsPatch { CustomToolsDirectory = customDir });
        if (ok)
        {
            _loading = true;
            CustomDirBox.Text = customDir;
            _lastSyncedCustomDir = customDir;
            _customDirDirty = false;
            s_unsavedCustomDirDraft = null;
            _loading = false;
            UpdateClearCustomDirButton();
        }
        BindInstallInfo();
        if (!ok)
        {
            App.MainWindowInstance?.ShowToast(
                "Failed to save custom tools directory setting.",
                InfoBarSeverity.Warning,
                "Update failed");
            return;
        }

        var info = App.Discovery.InstallInfo;
        if (!string.IsNullOrEmpty(customDir) && info.IsRunningElevated)
        {
            App.MainWindowInstance?.ShowToast(
                "Saved setting, but custom tools directories are ignored while running elevated.",
                InfoBarSeverity.Warning,
                "Elevated security policy");
            return;
        }

        if (string.IsNullOrEmpty(customDir))
        {
            App.MainWindowInstance?.ShowToast(
                info.IsFound
                    ? $"Reverted to automatic discovery ({App.Discovery.Tools.Count} tools found)."
                    : "Reverted to automatic discovery (Sysinternals Suite not installed).",
                InfoBarSeverity.Informational,
                "Directory cleared");
            return;
        }

        if (!info.IsFound || App.Discovery.Tools.Count == 0)
        {
            string reason = string.IsNullOrWhiteSpace(info.SignatureStatus)
                ? "No Sysinternals tools were found in the selected directory."
                : info.SignatureStatus;
            App.MainWindowInstance?.ShowToast(reason, InfoBarSeverity.Warning, "Directory issue");
            return;
        }

        App.MainWindowInstance?.ShowToast(
            $"Switched tools directory ({App.Discovery.Tools.Count} tools found).",
            InfoBarSeverity.Success,
            "Directory updated");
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
            App.LogUiError("SettingsPage.OpenMicrosoftStore_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open Microsoft Store.", InfoBarSeverity.Warning);
        }
    }

    private async void WinGetInstallOrUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var info = App.Discovery.InstallInfo;
            string edition = info.IsStorePackage
                ? "store"
                : info.IsWinGetPortable
                    ? "portable"
                    : "auto";
            bool upgrade = info.IsStorePackage || info.IsWinGetPortable;

            string initialLine = upgrade
                ? $"Checking for official Microsoft Sysinternals Suite ({edition}) updates via WinGet..."
                : "Starting official Microsoft Sysinternals Suite installation via WinGet...";

            var res = await App.Launcher.StartAcquireAsync(edition, upgrade, initialLine);
            SyncAcquireUi();
            if (!res.Success)
            {
                App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.WinGetInstallOrUpdate_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not start WinGet operation.", InfoBarSeverity.Warning);
        }
    }

    private async void WinGetCancel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await App.Launcher.CancelAcquireAsync();
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.WinGetCancel_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not cancel WinGet operation.", InfoBarSeverity.Warning);
        }
    }

    private async void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenGitHubRepoAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.OpenGitHubRepo_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open GitHub repository.", InfoBarSeverity.Warning);
        }
    }

    private async void OpenSysinternalsLicense_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var res = await App.Launcher.OpenSysinternalsLicenseAsync();
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("SettingsPage.OpenSysinternalsLicense_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open Sysinternals license.", InfoBarSeverity.Warning);
        }
    }
}
