using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace SysinternalsHub.Views;

public sealed partial class ToolDetailPage : Page
{
    private const int MaxOutputTailChars = 256 * 1024;
    private const string TruncationNotice = "[Earlier output truncated — showing last 256K characters]\n";

    private static readonly Dictionary<int, (string ToolId, string Arguments)> s_argumentsByDepth = new();

    private string? _toolId;
    private ToolInfo? _tool;
    private int _navigationDepth;
    private CancellationTokenSource? _cliCts;
    private string? _activeRunId;
    private bool _isRunning;
    private readonly StringBuilder _outputBuffer = new();
    private bool _outputTruncated;
    private bool _outputDirty;
    private DispatcherTimer? _flushTimer;
    private bool _suppressPinToggle;

    public ToolDetailPage()
    {
        InitializeComponent();
        Loaded += ToolDetailPage_Loaded;
        Unloaded += ToolDetailPage_Unloaded;
    }

    private void ToolDetailPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (MainStack.Visibility == Visibility.Visible)
        {
            CompositionHelper.PlayEntranceAnimation(MainStack, delayMs: 0, offsetY: 14f);
        }
        App.Discovery.Changed -= Discovery_Changed;
        App.Discovery.Changed += Discovery_Changed;
        App.Settings.SettingsChanged -= Settings_Changed;
        App.Settings.SettingsChanged += Settings_Changed;
        UpdateTerminalLabels();
    }

    private void ToolDetailPage_Unloaded(object sender, RoutedEventArgs e)
    {
        App.Discovery.Changed -= Discovery_Changed;
        App.Settings.SettingsChanged -= Settings_Changed;
        StopFlushTimer();
        _cliCts?.Cancel();
    }

    private void Settings_Changed(object? sender, EventArgs e)
        => DispatcherQueue.TryEnqueue(UpdateTerminalLabels);

    private void Discovery_Changed(object? sender, EventArgs e)
    {
        if (string.IsNullOrEmpty(_toolId)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            var refreshed = App.Discovery.FindTool(_toolId);
            if (refreshed is null)
            {
                if (!_isRunning)
                {
                    _tool = null;
                    ShowMissingTool(_toolId);
                }
                return;
            }

            bool wasMissing = _tool is null;
            _tool = refreshed;
            if (wasMissing)
            {
                BindTool(refreshed);
                return;
            }

            BindHeroIcon(refreshed);
            _suppressPinToggle = true;
            PinToggleSwitch.IsOn = refreshed.IsPinned;
            _suppressPinToggle = false;
            FullPathText.Text = refreshed.FullExecutablePath;
            AliasText.Text = string.IsNullOrEmpty(refreshed.AliasName) ? refreshed.ExecutableName : refreshed.AliasName;
            VersionSizeText.Text = string.IsNullOrEmpty(refreshed.FileVersion)
                ? refreshed.FileSizeText
                : $"Version {refreshed.FileVersion}  •  {refreshed.FileSizeText}";
            ConfigureSpecialInfoBar(refreshed);
            UpdateTerminalLabels();
        });
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        try
        {
            _navigationDepth = Frame?.BackStackDepth ?? 0;

            if (e.NavigationMode == NavigationMode.New)
            {
                var staleDepths = s_argumentsByDepth.Keys.Where(k => k >= _navigationDepth).ToList();
                foreach (var depth in staleDepths)
                {
                    s_argumentsByDepth.Remove(depth);
                }
            }

            if (e.Parameter is ToolDetailNavigationArgs args)
            {
                string? preservedArgs = null;
                if (e.NavigationMode is NavigationMode.Back or NavigationMode.Forward &&
                    s_argumentsByDepth.TryGetValue(_navigationDepth, out var saved) &&
                    string.Equals(saved.ToolId, args.ToolId, StringComparison.OrdinalIgnoreCase))
                {
                    preservedArgs = saved.Arguments;
                }

                _toolId = args.ToolId;
                _tool = App.Discovery.FindTool(args.ToolId);
                if (_tool is null)
                {
                    ShowMissingTool(args.ToolId);
                    return;
                }

                BindTool(_tool, preservedArgs);

                if (e.NavigationMode == NavigationMode.New && args.AutoRunArguments is not null)
                {
                    ArgumentsTextBox.Text = args.AutoRunArguments;
                    CliRunnerExpander.IsExpanded = true;
                    await RunInlineInternalAsync();
                }
            }
            else
            {
                ShowMissingTool(null);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.OnNavigatedTo", ex);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        if (!string.IsNullOrEmpty(_toolId))
        {
            s_argumentsByDepth[_navigationDepth] = (_toolId, ArgumentsTextBox?.Text ?? string.Empty);
        }
        StopFlushTimer();
        _cliCts?.Cancel();
    }

    private void ShowMissingTool(string? toolId)
    {
        MainStack.Visibility = Visibility.Collapsed;
        MissingToolPanel.Visibility = Visibility.Visible;
        MissingToolMessage.Text = string.IsNullOrWhiteSpace(toolId)
            ? "No Sysinternals utility was selected."
            : $"\"{toolId}\" is not available in the active Sysinternals tools directory.";
    }

    private void BindHeroIcon(ToolInfo tool)
    {
        if (tool.HasCustomIcon && !string.IsNullOrEmpty(tool.IconPath) && File.Exists(tool.IconPath))
        {
            HeroIconImage.Source = tool.IconImageSource ?? new BitmapImage(new Uri(tool.IconPath));
            HeroIconImage.Visibility = Visibility.Visible;
            HeroCliBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            HeroIconImage.Visibility = Visibility.Collapsed;
            HeroCliBadge.Background = tool.CliIconTileBrush;
            HeroFallbackGlyph.Glyph = tool.FallbackGlyph;
            HeroCliBadge.Visibility = Visibility.Visible;
        }
    }

    private string ResolveTerminalDisplayName()
    {
        bool useWt = App.Settings.Current.PreferWindowsTerminal && App.Discovery.InstallInfo.WindowsTerminalAvailable;
        return useWt ? "Windows Terminal" : "Command Prompt";
    }

    private void UpdateTerminalLabels()
    {
        var termName = ResolveTerminalDisplayName();
        OpenTerminalLabel.Text = termName;
        AutomationProperties.SetName(OpenTerminalButton, $"Open in {termName}");
        var adminTip = $"Open elevated in {termName}";
        ToolTipService.SetToolTip(OpenTerminalAdminButton, adminTip);
        AutomationProperties.SetName(OpenTerminalAdminButton, adminTip);

        if (_tool is not null)
        {
            PrimaryLaunchText.Text = _tool.IsGui ? $"Launch {_tool.DisplayName}" : $"Open in {termName}";
            AutomationProperties.SetName(PrimaryLaunchButton, PrimaryLaunchText.Text);
        }
    }

    private void BindTool(ToolInfo tool, string? preservedArguments = null)
    {
        MissingToolPanel.Visibility = Visibility.Collapsed;
        MainStack.Visibility = Visibility.Visible;

        ToolBreadcrumb.ItemsSource = new[] { "Home", tool.CategoryName, tool.DisplayName };
        ToolTitleText.Text = tool.DisplayName;

        BindHeroIcon(tool);

        LongDescriptionText.Text = tool.LongDescription;
        DocsLinkText.Text = $"Learn more about {tool.DisplayName}";
        AutomationProperties.SetName(DocsLinkButton, DocsLinkText.Text);
        HowToUseText.Text = tool.HowToUse;

        LaunchSettingsCard.Header = tool.IsGui ? $"Launch {tool.DisplayName}" : $"Run {tool.DisplayName}";
        UpdateTerminalLabels();

        _suppressPinToggle = true;
        PinToggleSwitch.IsOn = tool.IsPinned;
        _suppressPinToggle = false;

        ConfigureSpecialInfoBar(tool);

        CommandExePrefix.Text = string.IsNullOrEmpty(tool.AliasName) ? tool.ExecutableName : tool.AliasName;
        CliRunnerExpander.IsExpanded = !tool.IsGui;
        ConsoleOutputBorder.Visibility = tool.IsGui ? Visibility.Collapsed : Visibility.Visible;
        RunInlineButton.Visibility = tool.IsGui ? Visibility.Collapsed : Visibility.Visible;

        if (preservedArguments is not null)
        {
            ArgumentsTextBox.Text = preservedArguments;
        }
        else if (!tool.IsGui && tool.Presets.Count > 0)
        {
            ArgumentsTextBox.Text = tool.Presets[0].Arguments;
        }
        else
        {
            ArgumentsTextBox.Text = string.Empty;
        }

        PresetsWrapPanel.Children.Clear();
        PresetsSection.Visibility = tool.Presets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var preset in tool.Presets)
        {
            var btn = new Button
            {
                Content = preset.Label,
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 12
            };
            ToolTipService.SetToolTip(btn, $"{preset.Description}\nArgs: {(string.IsNullOrEmpty(preset.Arguments) ? "(none)" : preset.Arguments)}");
            btn.Click += async (_, _) =>
            {
                try
                {
                    ArgumentsTextBox.Text = preset.Arguments;
                    if (!tool.IsGui)
                    {
                        await RunInlineInternalAsync();
                    }
                    else
                    {
                        var res = await App.Launcher.LaunchToolAsync(tool, extraArguments: preset.Arguments);
                        if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
                    }
                }
                catch (Exception ex)
                {
                    App.LogUiError("ToolDetailPage.PresetButton_Click", ex);
                    App.MainWindowInstance?.ShowToast("Failed to run preset.", InfoBarSeverity.Warning);
                }
            };
            PresetsWrapPanel.Children.Add(btn);
        }

        FullPathText.Text = tool.FullExecutablePath;
        AliasText.Text = string.IsNullOrEmpty(tool.AliasName) ? tool.ExecutableName : tool.AliasName;
        VersionSizeText.Text = string.IsNullOrEmpty(tool.FileVersion)
            ? tool.FileSizeText
            : $"Version {tool.FileVersion}  •  {tool.FileSizeText}";

        _outputBuffer.Clear();
        _outputTruncated = false;
        _outputDirty = false;
        ConsoleOutputText.Text = string.Empty;
        ConsoleStatusText.Text = "Ready";
    }

    private void ConfigureSpecialInfoBar(ToolInfo tool)
    {
        SpecialInfoBar.IsOpen = false;
        SpecialInfoBar.ActionButton = null;

        if (tool.Id.Equals("ZoomIt", StringComparison.OrdinalIgnoreCase) && App.Discovery.InstallInfo.PowerToysInstalled)
        {
            SpecialInfoBar.Severity = InfoBarSeverity.Warning;
            SpecialInfoBar.Title = "PowerToys detected";
            SpecialInfoBar.Message = "Running ZoomIt through PowerToys and the standalone Sysinternals ZoomIt at the same time is not supported. Disable one before using the other.";
            SpecialInfoBar.IsOpen = true;
            return;
        }

        if (tool.Id.StartsWith("notmyfault", StringComparison.OrdinalIgnoreCase))
        {
            SpecialInfoBar.Severity = InfoBarSeverity.Error;
            SpecialInfoBar.Title = "Kernel fault testing tool";
            SpecialInfoBar.Message = "NotMyFault intentionally triggers Blue Screen (BSOD) crashes or kernel hangs for crash-dump debugging. Only trigger faults on test systems.";
            SpecialInfoBar.IsOpen = true;
            return;
        }

        if (tool.RequiresAdminRecommended && !App.Discovery.InstallInfo.IsRunningElevated)
        {
            SpecialInfoBar.Severity = InfoBarSeverity.Informational;
            SpecialInfoBar.Title = "Administrator privileges recommended";
            SpecialInfoBar.Message = $"{tool.DisplayName} inspects protected kernel, disk, or system resources and works best when launched elevated.";
            var btn = new Button { Content = "Launch as Administrator" };
            btn.Click += async (_, _) =>
            {
                try
                {
                    var res = await App.Launcher.LaunchToolAsync(tool, forceElevated: true, extraArguments: ArgumentsTextBox.Text);
                    if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
                }
                catch (Exception ex)
                {
                    App.LogUiError("ToolDetailPage.SpecialInfoBarAdmin_Click", ex);
                    App.MainWindowInstance?.ShowToast("Failed to launch utility as Administrator.", InfoBarSeverity.Warning);
                }
            };
            SpecialInfoBar.ActionButton = btn;
            SpecialInfoBar.IsOpen = true;
        }
    }

    internal Task RunInlineForDemoAsync() => RunInlineInternalAsync();

    private void StartFlushTimer(string runId)
    {
        StopFlushTimer();
        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _flushTimer.Tick += (_, _) =>
        {
            if (_activeRunId != runId)
            {
                StopFlushTimer();
                return;
            }
            FlushOutputToUi();
        };
        _flushTimer.Start();
    }

    private void StopFlushTimer()
    {
        if (_flushTimer is not null)
        {
            _flushTimer.Stop();
            _flushTimer = null;
        }
    }

    private void AppendChunkBounded(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        _outputBuffer.Append(text);
        if (_outputBuffer.Length > MaxOutputTailChars)
        {
            int excess = _outputBuffer.Length - MaxOutputTailChars;
            int cut = excess;
            int searchLimit = Math.Min(_outputBuffer.Length, excess + 512);
            for (int i = excess; i < searchLimit; i++)
            {
                if (_outputBuffer[i] == '\n')
                {
                    cut = i + 1;
                    break;
                }
            }
            if (cut < _outputBuffer.Length && char.IsLowSurrogate(_outputBuffer[cut]))
            {
                cut++;
            }
            _outputBuffer.Remove(0, Math.Min(cut, _outputBuffer.Length));
            _outputTruncated = true;
        }
        _outputDirty = true;
    }

    private void FlushOutputToUi()
    {
        if (!_outputDirty) return;
        _outputDirty = false;

        ConsoleOutputText.Text = _outputTruncated
            ? TruncationNotice + _outputBuffer.ToString()
            : _outputBuffer.ToString();
        ConsoleScrollViewer.ChangeView(null, ConsoleScrollViewer.ScrollableHeight, null, true);
    }

    private static bool IsHelpInvocation(string args)
    {
        if (string.IsNullOrWhiteSpace(args)) return false;
        var tokens = args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (token.Equals("-?", StringComparison.Ordinal) ||
                token.Equals("/?", StringComparison.Ordinal) ||
                token.Equals("--help", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private async Task RunInlineInternalAsync()
    {
        if (_tool is null) return;

        _cliCts?.Cancel();
        var cts = new CancellationTokenSource();
        _cliCts = cts;

        var runId = $"ui-{Guid.NewGuid():N}";
        var invokedArgs = ArgumentsTextBox.Text ?? string.Empty;
        _activeRunId = runId;
        _isRunning = true;

        _outputBuffer.Clear();
        _outputTruncated = false;
        _outputDirty = false;
        ConsoleOutputText.Text = string.Empty;
        ConsoleOutputBorder.Visibility = Visibility.Visible;
        RunInlineButton.IsEnabled = false;
        StopInlineButton.Visibility = Visibility.Visible;
        ConsoleProgressRing.Visibility = Visibility.Visible;
        ConsoleProgressRing.IsActive = true;
        ConsoleStatusText.Text = string.IsNullOrWhiteSpace(invokedArgs)
            ? $"Running {_tool.ExecutableName}..."
            : $"Running {_tool.ExecutableName} {invokedArgs}...";

        StartFlushTimer(runId);

        try
        {
            var result = await App.Launcher.RunCliInlineAsync(
                runId,
                _tool,
                invokedArgs,
                (_, text) =>
                {
                    if (_activeRunId != runId) return;
                    AppendChunkBounded(text);
                },
                cts.Token);

            if (_activeRunId != runId) return;

            StopFlushTimer();
            FlushOutputToUi();

            if (string.Equals(result.ErrorCode, "eula_required", StringComparison.OrdinalIgnoreCase))
            {
                ConsoleStatusText.Text = "Sysinternals EULA acceptance required — enable Auto-Accept EULA in Settings or accept once in Terminal.";
                App.MainWindowInstance?.ShowToast(
                    result.ErrorMessage ?? "Accept the Sysinternals EULA in Settings or Terminal before running inline.",
                    InfoBarSeverity.Warning);
            }
            else if (!string.IsNullOrEmpty(result.ErrorMessage))
            {
                ConsoleStatusText.Text = $"Execution error: {result.ErrorMessage}";
            }
            else if (result.Cancelled)
            {
                ConsoleStatusText.Text = $"Cancelled — {DateTime.Now:HH:mm:ss}";
            }
            else if (result.TimedOut)
            {
                ConsoleStatusText.Text = $"Timed out — {DateTime.Now:HH:mm:ss}";
            }
            else if (result.ExitCode == -1 && IsHelpInvocation(invokedArgs))
            {
                ConsoleStatusText.Text = $"Displayed help — {DateTime.Now:HH:mm:ss}";
            }
            else
            {
                ConsoleStatusText.Text = result.ExitCode == 0
                    ? $"Completed (exit code 0) — {DateTime.Now:HH:mm:ss}"
                    : $"Finished with exit code {result.ExitCode} — {DateTime.Now:HH:mm:ss}";
            }

            if (_outputBuffer.Length == 0 && !result.Cancelled && string.IsNullOrEmpty(result.ErrorMessage))
            {
                ConsoleOutputText.Text = "(No console output returned. Some tools require Administrator privileges — try the elevated Terminal button above.)";
            }
        }
        catch (Exception ex)
        {
            if (_activeRunId == runId)
            {
                ConsoleStatusText.Text = $"Execution error: {ex.Message}";
            }
        }
        finally
        {
            if (_activeRunId == runId)
            {
                _isRunning = false;
                StopFlushTimer();
                RunInlineButton.IsEnabled = true;
                StopInlineButton.Visibility = Visibility.Collapsed;
                ConsoleProgressRing.IsActive = false;
                ConsoleProgressRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void BackToAllToolsButton_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToTag("all");
    }

    private void ToolBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (_tool is null) return;
        if (args.Index == 0)
        {
            App.MainWindowInstance?.NavigateToTag("home");
        }
        else if (args.Index == 1)
        {
            App.MainWindowInstance?.NavigateToTag($"cat:{CategoryMeta.For(_tool.Category).Key}");
        }
    }

    private async void PrimaryLaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is null) return;
        try
        {
            var res = await App.Launcher.LaunchToolAsync(_tool, extraArguments: ArgumentsTextBox.Text);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.PrimaryLaunchButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility.", InfoBarSeverity.Warning);
        }
    }

    private async void AdminLaunchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is null) return;
        try
        {
            var res = await App.Launcher.LaunchToolAsync(_tool, forceElevated: true, extraArguments: ArgumentsTextBox.Text);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.AdminLaunchButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to launch utility as Administrator.", InfoBarSeverity.Warning);
        }
    }

    private async void PinToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressPinToggle || _tool is null) return;
        bool target = PinToggleSwitch.IsOn;
        bool previous = _tool.IsPinned;
        try
        {
            _tool.IsPinned = target;

            bool ok = await App.Settings.SetPinnedAsync(_tool.Id, target);
            if (!ok)
            {
                _tool.IsPinned = previous;
                _suppressPinToggle = true;
                PinToggleSwitch.IsOn = previous;
                _suppressPinToggle = false;
                App.MainWindowInstance?.ShowToast("Could not update pinned tools in SysHub Runner.", InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            _tool.IsPinned = previous;
            _suppressPinToggle = true;
            PinToggleSwitch.IsOn = previous;
            _suppressPinToggle = false;
            App.LogUiError("ToolDetailPage.PinToggleSwitch_Toggled", ex);
            App.MainWindowInstance?.ShowToast("Could not update pinned tools in SysHub Runner.", InfoBarSeverity.Warning);
        }
    }

    private async void RunInlineButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunInlineInternalAsync();
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.RunInlineButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to run utility inline.", InfoBarSeverity.Warning);
        }
    }

    private async void ArgumentsTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _tool is null) return;
        try
        {
            if (!_tool.IsGui)
            {
                await RunInlineInternalAsync();
            }
            else
            {
                var res = await App.Launcher.LaunchToolAsync(_tool, extraArguments: ArgumentsTextBox.Text);
                if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.ArgumentsTextBox_KeyDown", ex);
            App.MainWindowInstance?.ShowToast("Failed to run utility.", InfoBarSeverity.Warning);
        }
    }

    private void StopInlineButton_Click(object sender, RoutedEventArgs e)
    {
        _cliCts?.Cancel();
    }

    private async void OpenTerminalButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is null) return;
        try
        {
            var res = await App.Launcher.OpenInTerminalAsync(_tool, ArgumentsTextBox.Text, runElevated: false);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.OpenTerminalButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to open terminal.", InfoBarSeverity.Warning);
        }
    }

    private async void OpenTerminalAdminButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is null) return;
        try
        {
            var res = await App.Launcher.OpenInTerminalAsync(_tool, ArgumentsTextBox.Text, runElevated: true);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.OpenTerminalAdminButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Failed to open elevated terminal.", InfoBarSeverity.Warning);
        }
    }

    private void CopyOutputButton_Click(object sender, RoutedEventArgs e)
    {
        CopyToClipboard(ConsoleOutputText.Text, "Copied console output to clipboard.");
    }

    private void ClearOutputButton_Click(object sender, RoutedEventArgs e)
    {
        _outputBuffer.Clear();
        _outputTruncated = false;
        _outputDirty = false;
        ConsoleOutputText.Text = string.Empty;
        if (!_isRunning)
        {
            ConsoleStatusText.Text = "Output cleared.";
        }
    }

    private async void DocsLinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is null) return;
        try
        {
            var res = await App.Launcher.OpenToolDocsAsync(_tool.Id);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.DocsLinkButton_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open tool documentation.", InfoBarSeverity.Warning);
        }
    }

    private async void OpenInExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is null) return;
        try
        {
            var res = await App.Launcher.OpenToolFolderAsync(_tool.Id);
            if (!res.Success) App.MainWindowInstance?.ShowToast(res.Message, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.OpenInExplorer_Click", ex);
            App.MainWindowInstance?.ShowToast("Could not open tool folder in Explorer.", InfoBarSeverity.Warning);
        }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is not null) CopyToClipboard(_tool.FullExecutablePath, "Copied executable path.");
    }

    private void CopyAlias_Click(object sender, RoutedEventArgs e)
    {
        if (_tool is not null)
        {
            var alias = string.IsNullOrEmpty(_tool.AliasName) ? _tool.ExecutableName : _tool.AliasName;
            CopyToClipboard(alias, $"Copied '{alias}' to clipboard.");
        }
    }

    private static void CopyToClipboard(string text, string toast)
    {
        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            App.MainWindowInstance?.ShowToast(toast, InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            App.LogUiError("CopyToClipboard", ex);
            App.MainWindowInstance?.ShowToast("Could not copy text to clipboard.", InfoBarSeverity.Warning);
        }
    }
}
