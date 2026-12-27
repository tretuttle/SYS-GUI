using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SysinternalsHub.Models;
using SysinternalsHub.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace SysinternalsHub.Views;

public sealed partial class ToolDetailPage : Page
{
    // WinUI lays out and draws every line of a TextBlock again after any change to its text. These limits are the most that
    // one update can cost. A single run always fits in both.
    private const int MaxShownChars = 64 * 1024;
    private const int MaxShownLineBreaks = 2048;
    private const int MaxRunChars = 2048;

    private const string EulaRequired = "eula_required";
    private static readonly TimeSpan MinFlushInterval = TimeSpan.FromMilliseconds(100);

    private static readonly Dictionary<int, (string ToolId, string Arguments)> s_argumentsByDepth = new();

    private readonly record struct ConsoleRun(string Text, int LineBreaks);

    private string? _toolId;
    private int _navigationDepth;
    private bool _hasLeft;
    private readonly HashSet<VirtualKey> _keysPressedHere = new();
    private InlineRunSession? _session;
    private InlineRunAttachment? _attachment;

    private readonly DispatcherQueueTimer _flushTimer;
    private readonly StringBuilder _pendingText = new();
    private readonly List<ConsoleRun> _shownRuns = new();
    private bool _hidesEarlierOutput;

    private readonly DispatcherQueueTimer _runPointerTimer;

    private ToolInfo? Tool { get; set; }

    public ToolDetailPage()
    {
        InitializeComponent();
        _flushTimer = DispatcherQueue.CreateTimer();
        _flushTimer.IsRepeating = false;
        _flushTimer.Tick += (_, _) => FlushOutput();
        _runPointerTimer = DispatcherQueue.CreateTimer();
        _runPointerTimer.IsRepeating = false;
        _runPointerTimer.Tick += (_, _) =>
        {
            RunButton.IsHitTestVisible = true;
            StopButton.IsHitTestVisible = true;
        };
        Loaded += (_, _) =>
        {
            if (Tool is not null) Bindings.Update();
            CompositionHelper.PlayEntranceAnimation(PageContent, delayMs: 0, offsetY: 14f);
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        App.Discovery.Changed += Discovery_Changed;
        App.Settings.SettingsChanged += Settings_Changed;
        if (App.MainWindowInstance is { } window)
        {
            window.Activated += MainWindow_Activated;
        }
        _navigationDepth = Frame?.BackStackDepth ?? 0;

        if (e.NavigationMode == NavigationMode.New)
        {
            foreach (var staleDepth in s_argumentsByDepth.Keys.Where(depth => depth >= _navigationDepth).ToList())
            {
                s_argumentsByDepth.Remove(staleDepth);
            }
        }

        var args = e.Parameter as ToolDetailNavigationArgs;
        _toolId = args?.ToolId;
        if (args is null || App.Discovery.FindTool(args.ToolId) is not { } tool)
        {
            ShowMissingTool();
            return;
        }

        bool isNewVisit = e.NavigationMode == NavigationMode.New;
        string? arguments = isNewVisit ? args.AutoRunArguments : GetPreservedArguments(args.ToolId);
        arguments ??= App.Launcher.GetInlineRunSession(tool.Id) is { IsFinished: false } active ? active.Arguments : string.Empty;
        BindTool(tool, arguments);

        if (isNewVisit && args.AutoRunArguments is not null && !tool.IsGui)
        {
            StartRun(arguments);
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _hasLeft = true;
        App.Discovery.Changed -= Discovery_Changed;
        App.Settings.SettingsChanged -= Settings_Changed;
        if (App.MainWindowInstance is { } window)
        {
            window.Activated -= MainWindow_Activated;
        }
        Bindings.StopTracking();
        _attachment?.Dispose();
        _flushTimer.Stop();
        _runPointerTimer.Stop();
        if (_toolId is not null)
        {
            s_argumentsByDepth[_navigationDepth] = (_toolId, ArgumentsTextBox.Text);
        }
    }

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _keysPressedHere.Clear();
        }
    }

    private string? GetPreservedArguments(string toolId)
        => s_argumentsByDepth.TryGetValue(_navigationDepth, out var saved)
            && string.Equals(saved.ToolId, toolId, StringComparison.OrdinalIgnoreCase)
                ? saved.Arguments
                : null;

    // A callback can still be queued when the page closes. Running it would attach the closed page to a run again.
    private void EnqueueWhileOpen(Action action) => DispatcherQueue.TryEnqueue(() =>
    {
        if (!_hasLeft) action();
    });

    private void Settings_Changed(object? sender, EventArgs e) => EnqueueWhileOpen(RenderToolOptions);

    private void Discovery_Changed(object? sender, EventArgs e) => EnqueueWhileOpen(() =>
    {
        var current = App.Discovery.FindTool(_toolId);
        if (current is null)
        {
            if (_session is not { IsFinished: false }) ShowMissingTool();
        }
        else if (ReferenceEquals(current, Tool))
        {
            Bindings.Update();
            RenderToolOptions();
        }
        else
        {
            BindTool(current, ArgumentsTextBox.Text);
        }
    });

    private void ShowMissingTool()
    {
        Tool = null;
        PageScroller.Visibility = Visibility.Collapsed;
        MissingToolPanel.Visibility = Visibility.Visible;
        MissingToolMessage.Text = string.IsNullOrWhiteSpace(_toolId)
            ? "No Sysinternals tool was selected."
            : $"\"{_toolId}\" is not available in the active Sysinternals tools directory.";
    }

    private void BindTool(ToolInfo tool, string arguments)
    {
        Tool = tool;
        Bindings.Update();
        MissingToolPanel.Visibility = Visibility.Collapsed;
        PageScroller.Visibility = Visibility.Visible;

        var guiOnly = tool.IsGui ? Visibility.Visible : Visibility.Collapsed;
        var cliOnly = tool.IsGui ? Visibility.Collapsed : Visibility.Visible;
        LaunchButton.Visibility = guiOnly;
        LaunchWithArgumentsButton.Visibility = guiOnly;
        RunSlot.Visibility = cliOnly;
        ConsolePanel.Visibility = cliOnly;
        ConsoleRow.Height = tool.IsGui ? GridLength.Auto : new GridLength(1, GridUnitType.Star);

        ArgumentsTextBox.Text = arguments;
        ArgumentsTextBox.PlaceholderText = tool.IsGui ? "Optional arguments" : "Optional arguments, for example -?";

        PresetsWrapPanel.Children.Clear();
        PresetsSection.Visibility = tool.Presets.Any(preset => preset.Arguments.Length > 0) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var preset in tool.Presets)
        {
            var button = new Button { Content = preset.Label, Padding = new Thickness(10, 4, 10, 4), FontSize = 12 };
            string fills = preset.Arguments.Length > 0 ? $"Fills in {preset.Arguments}" : "Clears the arguments";
            ToolTipService.SetToolTip(button, $"{preset.Description}\n{fills}");
            button.Click += (_, _) => FillArguments(preset.Arguments);
            PresetsWrapPanel.Children.Add(button);
        }

        RenderToolOptions();
        ShowRun(App.Launcher.GetInlineRunSession(tool.Id));
    }

    private static string CommandName(ToolInfo tool) => tool.AliasName.Length > 0 ? tool.AliasName : tool.ExecutableName;

    // A tool inherits the runner's rights, so an elevated runner cannot start one without them.
    private static bool IsSysHubElevated => App.Discovery.InstallInfo.IsRunningElevated;

    private static bool IsRefusedByRunner(ToolInfo tool)
        => IsSysHubElevated && App.Discovery.EvaluateElevation(tool).Refusal == ElevationRefusal.Untrusted;

    private void RenderToolOptions()
    {
        if (Tool is not { } tool) return;

        CommandExePrefix.Text = CommandName(tool);
        // For any other install the runner sends the file name here, and Windows has no alias for it.
        bool hasAlias = App.Discovery.InstallInfo.IsStorePackage && tool.AliasName.Length > 0;
        AliasCard.Visibility = hasAlias ? Visibility.Visible : Visibility.Collapsed;
        VersionSizeText.Text = tool.FileVersion.Length > 0 ? $"Version {tool.FileVersion}, {tool.FileSizeText}" : tool.FileSizeText;

        string terminal = App.Settings.Current.PreferWindowsTerminal && App.Discovery.InstallInfo.WindowsTerminalAvailable
            ? "Windows Terminal"
            : "Command Prompt";
        OpenTerminalItem.Text = IsSysHubElevated ? $"Open in {terminal} as administrator" : $"Open in {terminal}";
        OpenTerminalAdminItem.Visibility = IsSysHubElevated ? Visibility.Collapsed : Visibility.Visible;

        bool launchesElevated = tool.LaunchesElevated;
        LaunchButtonText.Text = launchesElevated ? "Launch as administrator" : "Launch";
        AutomationProperties.SetName(LaunchButton, LaunchButtonText.Text);
        LaunchOtherItem.Text = launchesElevated ? "Launch without administrator rights" : "Run as administrator";
        string withArguments = launchesElevated ? "Launch with arguments as administrator" : "Launch with arguments";
        LaunchWithArgumentsButton.Content = withArguments;
        AutomationProperties.SetName(LaunchWithArgumentsButton, withArguments);
        LaunchWithArgumentsOtherItem.Text = launchesElevated
            ? "Launch with arguments without administrator rights"
            : "Launch with arguments as administrator";

        string runLabel = IsSysHubElevated ? "Run as administrator" : "Run";
        RunButtonText.Text = runLabel;
        AutomationProperties.SetName(RunButton, runLabel);
        string runTooltip = IsSysHubElevated
            ? "Run here as administrator and show the output below (Enter)"
            : "Run here and show the output below (Enter)";
        ToolTipService.SetToolTip(RunButton, runTooltip);

        var elevation = App.Discovery.EvaluateElevation(tool);
        RenderElevationChoice(RunButton, OpenTerminalAdminItem, TerminalElevationNote, IsSysHubElevated ? string.Empty : elevation.Message, runTooltip);
        string otherRefusal = IsSysHubElevated
            ? "SysHub is running as administrator, so every tool it launches runs as administrator too."
            : elevation.Message;
        RenderElevationChoice(LaunchButton, LaunchOtherItem, LaunchElevationNote, otherRefusal);
        RenderElevationChoice(LaunchWithArgumentsButton, LaunchWithArgumentsOtherItem, LaunchWithArgumentsElevationNote, otherRefusal);
        bool canStart = !IsRefusedByRunner(tool);
        RunButton.IsEnabled = canStart;
        LaunchButton.IsEnabled = canStart;
        LaunchWithArgumentsButton.IsEnabled = canStart && !string.IsNullOrWhiteSpace(ArgumentsTextBox.Text);
        RenderSpecialInfoBar(tool, elevation);
    }

    // The arrow keys skip a disabled menu item, so the button that opens the menu gives the reason too.
    private static void RenderElevationChoice(SplitButton button, MenuFlyoutItem action, MenuFlyoutItem note, string refusal, string baseHelpText = "")
    {
        action.IsEnabled = refusal.Length == 0;
        AutomationProperties.SetHelpText(action, refusal);
        string buttonHelp = string.IsNullOrEmpty(baseHelpText) ? refusal
            : string.IsNullOrEmpty(refusal) ? baseHelpText
            : $"{baseHelpText}. {refusal}";
        AutomationProperties.SetHelpText(button, buttonHelp);
        note.Text = refusal;
        note.Visibility = refusal.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderSpecialInfoBar(ToolInfo tool, ElevationEligibility elevation)
    {
        (InfoBarSeverity Severity, string Title, string Message)? notice = null;
        if (IsRefusedByRunner(tool))
        {
            notice = (InfoBarSeverity.Error, "SysHub can't start this tool", elevation.Message);
        }
        else if (tool.Id.Equals("ZoomIt", StringComparison.OrdinalIgnoreCase) && App.Discovery.InstallInfo.PowerToysInstalled)
        {
            notice = (
                InfoBarSeverity.Warning,
                "PowerToys detected",
                "Running ZoomIt through PowerToys and the standalone Sysinternals ZoomIt at the same time is not supported. Disable one before using the other.");
        }
        else if (tool.Id.StartsWith("notmyfault", StringComparison.OrdinalIgnoreCase))
        {
            notice = (
                InfoBarSeverity.Error,
                "Kernel fault testing tool",
                "NotMyFault intentionally triggers Blue Screen (BSOD) crashes or kernel hangs for crash-dump debugging. Only trigger faults on test systems.");
        }
        else if (tool.RequiresAdminRecommended
            && !IsSysHubElevated
            && !(tool.IsGui && tool.LaunchesElevated))
        {
            var (menu, item) = tool.IsGui ? (LaunchButtonText.Text, LaunchOtherItem.Text) : ("Run", OpenTerminalAdminItem.Text);
            notice = (
                InfoBarSeverity.Informational,
                "Works best as administrator",
                elevation.IsAllowed
                    ? $"Choose {item} from the {menu} menu."
                    : $"SysHub can't start it that way. The {menu} menu says why.");
        }

        if (notice is { } shown)
        {
            (SpecialInfoBar.Severity, SpecialInfoBar.Title, SpecialInfoBar.Message) = shown;
        }
        SetOpen(SpecialInfoBar, notice is not null);
    }

    // WinUI announces a bar as it opens, and only when the bar is visible by then. A closed bar is collapsed, because a
    // StackPanel still leaves a gap for it.
    private static void SetOpen(InfoBar bar, bool isOpen)
    {
        if (isOpen) bar.Visibility = Visibility.Visible;
        bar.IsOpen = isOpen;
        if (!isOpen) bar.Visibility = Visibility.Collapsed;
    }

    private void InfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) => sender.Visibility = Visibility.Collapsed;

    internal Task RunInlineForDemoAsync() => StartRun(ArgumentsTextBox.Text)?.Completion ?? Task.CompletedTask;

    private InlineRunSession? StartRun(string arguments)
    {
        if (Tool is null) return null;
        var start = App.Launcher.StartInlineRun(Tool, arguments);
        if (start.Started)
        {
            ShowRun(start.Session);
        }
        else
        {
            StillRunningInfoBar.Message = start.RefusalMessage;
            SetOpen(StillRunningInfoBar, true);
        }
        return start.Session;
    }

    private void ShowRun(InlineRunSession? session)
    {
        _attachment?.Dispose();
        _attachment = null;
        _session = session;
        _flushTimer.Stop();
        _flushTimer.Interval = MinFlushInterval;
        _pendingText.Clear();
        _shownRuns.Clear();
        _hidesEarlierOutput = false;
        ConsoleOutputText.Inlines.Clear();
        if (session is not null)
        {
            _attachment = session.Attach(ReceiveOutput, _ =>
            {
                FlushOutput();
                RenderRun();
            });
            AppendConsoleText(_attachment.Output);
        }
        RenderRun();
        ConsoleScrollViewer.UpdateLayout();
        ScrollToConsoleTail();
    }

    private void RenderRun()
    {
        bool isActive = _session is { IsFinished: false };
        bool slotSwaps = isActive != (StopButton.Visibility == Visibility.Visible);
        bool slotHasFocus = RunButton.FocusState != FocusState.Unfocused || StopButton.FocusState != FocusState.Unfocused;

        VisualStateManager.GoToState(this, DescribeRun(_session).VisualState, useTransitions: false);
        RenderStatus();
        ConsoleCommandText.Text = _session is not null && Tool is not null
            ? $"{CommandName(Tool)} {_session.Arguments}".TrimEnd()
            : string.Empty;
        ConsoleCommandText.Visibility = _session is null ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(ConsoleCommandText, ConsoleCommandText.Text);

        foreach (var preset in PresetsWrapPanel.Children.OfType<Button>())
        {
            preset.IsEnabled = !isActive;
        }
        ClearOutputButton.IsEnabled = _session is { IsFinished: true };
        EulaInfoBar.Message = $"{Tool?.DisplayName} can't run until you accept the Sysinternals license terms. "
            + "Accept and run adds -accepteula to the same command.";
        SetOpen(EulaInfoBar, _session?.Result?.ErrorCode == EulaRequired);
        if (!isActive) SetOpen(StillRunningInfoBar, false);
        RenderOutputState();

        // The focused button just disappeared. An Enter meant for it must not undo what it did: the arguments box cannot stop
        // a run, and the console cannot start one.
        if (slotSwaps && slotHasFocus)
        {
            Control next = isActive ? ArgumentsTextBox : ConsoleScrollViewer;
            next.Focus(FocusState.Programmatic);
        }
        if (slotSwaps) KeepPointerOffSlot(isActive ? StopButton : RunButton);
    }

    private void KeepPointerOffSlot(Control appearing)
    {
        appearing.IsHitTestVisible = false;
        _runPointerTimer.Stop();
        _runPointerTimer.Interval = TimeSpan.FromMilliseconds(new UISettings().DoubleClickTime);
        _runPointerTimer.Start();
    }

    private void RenderStatus()
    {
        string status = DescribeRun(_session).Status;
        bool isHoldingOutput = HasSelection && (_session is { IsFinished: false } || _pendingText.Length > 0);
        string text = isHoldingOutput ? $"{status.TrimEnd('.')}. Output is paused while text in it is selected." : status;
        if (text != ConsoleStatusText.Text)
        {
            ConsoleStatusText.Text = text;
            // LiveSetting only marks the text. A screen reader reads the new text when it gets this event.
            FrameworkElementAutomationPeer.CreatePeerForElement(ConsoleStatusText)
                .RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        // Without this, focus falls to the next button when Resume disappears.
        if (!isHoldingOutput && ResumeOutputButton.FocusState != FocusState.Unfocused) ConsoleScrollViewer.Focus(FocusState.Programmatic);
        ResumeOutputButton.Visibility = isHoldingOutput ? Visibility.Visible : Visibility.Collapsed;
    }

    private static (string VisualState, string Status) DescribeRun(InlineRunSession? session)
    {
        if (session is null) return ("NoRun", "Ready");

        string took = session.Duration is { } duration ? FormatDuration(duration) : string.Empty;
        string when = $"at {session.FinishedAt:t}";
        return session.State switch
        {
            InlineRunState.Starting or InlineRunState.Running => ("Active", "Running"),
            InlineRunState.Cancelling => ("Active", "Stopping"),
            InlineRunState.Completed when session.ExitCode == 0 => ("Succeeded", $"Finished with exit code 0 in {took} {when}"),
            InlineRunState.Completed when session.ExitCode == -1 && IsHelpInvocation(session.Arguments)
                => ("Succeeded", $"Showed help and finished with exit code -1 in {took} {when}"),
            InlineRunState.Completed => ("NonzeroExit", $"Finished with exit code {session.ExitCode} in {took} {when}"),
            InlineRunState.Cancelled => ("Cancelled", $"Cancelled after {took} {when}"),
            InlineRunState.TimedOut => ("TimedOut", $"Timed out after {took} {when}"),
            InlineRunState.OutcomeUnknown or InlineRunState.CancelUnconfirmed =>
                ("OutcomeUnknown", session.Result?.ErrorMessage ?? "The run outcome is unknown."),
            _ when session.Result?.ErrorCode == EulaRequired => ("Failed", "Not started, because the license terms aren't accepted yet"),
            _ => ("Failed", session.Result?.ErrorMessage ?? "The run failed.")
        };
    }

    private static string FormatDuration(TimeSpan duration) => duration.TotalSeconds switch
    {
        < 1 => $"{duration.TotalMilliseconds:0} ms",
        < 60 => $"{duration.TotalSeconds:0.0} s",
        _ => $"{(int)duration.TotalMinutes} min {duration.Seconds} s"
    };

    private static bool IsHelpInvocation(string arguments)
        => arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token is "-?" or "/?" || token.Equals("--help", StringComparison.OrdinalIgnoreCase));

    private void ReceiveOutput(InlineRunOutput output)
    {
        _pendingText.Append(output.Text);
        if (_pendingText.Length > 2 * MaxShownChars)
        {
            // This keeps more than the console shows, so the place of the cut never becomes visible.
            _pendingText.Remove(0, _pendingText.Length - MaxShownChars - MaxRunChars);
        }
        if (!_flushTimer.IsRunning) _flushTimer.Start();
    }

    // The next batch waits four times as long as this one took, so a tool that writes without a break cannot keep the UI
    // thread busy.
    private void FlushOutput()
    {
        if (_pendingText.Length == 0 || IsSelecting) return;

        var cost = Stopwatch.StartNew();
        // A scroll takes effect in the next layout. Until then, this would look like a reader who scrolled up.
        ConsoleScrollViewer.UpdateLayout();
        bool followsTail = ShowsConsoleTail(ConsoleScrollViewer.ViewportHeight);
        double lineHeight = ConsoleOutputText.ActualHeight / (1 + _shownRuns.Sum(run => run.LineBreaks));
        int droppedLines = AppendConsoleText(_pendingText.ToString());
        _pendingText.Clear();
        if (droppedLines > 0 && !followsTail)
        {
            // The text above the reader got shorter. Moving up by the same distance keeps their line in place.
            double offset = Math.Max(0, ConsoleScrollViewer.VerticalOffset - droppedLines * lineHeight);
            ConsoleScrollViewer.ChangeView(null, offset, null, disableAnimation: true);
        }
        RenderOutputState();
        ConsoleScrollViewer.UpdateLayout();
        if (followsTail) ScrollToConsoleTail();

        var pause = cost.Elapsed * 4;
        _flushTimer.Interval = pause > MinFlushInterval ? pause : MinFlushInterval;
    }

    private bool ShowsConsoleTail(double viewportHeight)
        => ConsoleScrollViewer.VerticalOffset >= ConsoleScrollViewer.ExtentHeight - viewportHeight - 1;

    // VerticalAnchorRatio follows the output only until the console overflows for the first time.
    private void ScrollToConsoleTail()
        => ConsoleScrollViewer.ChangeView(null, ConsoleScrollViewer.ScrollableHeight, null, disableAnimation: true);

    private void ConsoleScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool isFirstLayout = e.PreviousSize.Height == 0;
        if (isFirstLayout || ShowsConsoleTail(e.PreviousSize.Height)) ScrollToConsoleTail();
    }

    /// <summary>Returns the number of lines that no longer fit and were left out.</summary>
    private int AppendConsoleText(string text)
    {
        var inlines = ConsoleOutputText.Inlines;
        if (_shownRuns.Count > 0)
        {
            // A CR and an LF in different runs show as two line breaks, and they can arrive in different batches.
            text = _shownRuns[^1].Text + text;
            _shownRuns.RemoveAt(_shownRuns.Count - 1);
            inlines.RemoveAt(inlines.Count - 1);
        }

        int kept = _shownRuns.Count;
        _shownRuns.AddRange(SplitIntoRuns(text));
        int excess = CountExcessRuns(_shownRuns);
        for (int i = 0; i < Math.Min(excess, kept); i++) inlines.RemoveAt(0);
        foreach (var run in _shownRuns.Skip(Math.Max(excess, kept))) inlines.Add(new Run { Text = run.Text });

        int droppedLines = _shownRuns.Take(excess).Sum(run => run.LineBreaks);
        _shownRuns.RemoveRange(0, excess);
        _hidesEarlierOutput |= excess > 0;
        return droppedLines;
    }

    private static int CountExcessRuns(List<ConsoleRun> runs)
    {
        int first = runs.Count;
        int chars = 0;
        int lineBreaks = 0;
        while (first > 0
            && (chars += runs[first - 1].Text.Length) <= MaxShownChars
            && (lineBreaks += runs[first - 1].LineBreaks) <= MaxShownLineBreaks)
        {
            first--;
        }
        return first;
    }

    // A run ends at the end of a line where it can, so the text that is left after a drop starts with a whole line.
    private static IEnumerable<ConsoleRun> SplitIntoRuns(string text)
    {
        for (int start = 0; start < text.Length;)
        {
            int end = Math.Min(start + MaxRunChars, text.Length);
            if (end < text.Length)
            {
                int lineEnd = text.LastIndexOf('\n', end - 1, end - start) + 1;
                if (lineEnd > start) end = lineEnd;
                else if (char.IsHighSurrogate(text[end - 1]) || (text[end - 1] == '\r' && text[end] == '\n')) end--;
            }
            string run = text[start..end];
            yield return new ConsoleRun(run, CountLineBreaks(run));
            start = end;
        }
    }

    // The console also breaks a line at a CR on its own, as progress output writes.
    private static int CountLineBreaks(ReadOnlySpan<char> text) => text.Count('\n') + text.Count('\r') - text.Count("\r\n");

    private void RenderOutputState()
    {
        OutputNote.Visibility = _hidesEarlierOutput ? Visibility.Visible : Visibility.Collapsed;

        bool hasOutput = _shownRuns.Count > 0;
        CopyOutputButton.IsEnabled = hasOutput;
        EmptyOutputText.Visibility = hasOutput ? Visibility.Collapsed : Visibility.Visible;
        EmptyOutputText.Text = _session switch
        {
            null => "Run a command to see its output here.",
            { IsFinished: false } => "Waiting for output.",
            _ => "This run produced no output."
        };
    }

    // A change to the text drops the selection without a SelectionChanged event, so the text must not change while there
    // is one. Both answers come from the control, because that event is queued and an update can run before it.
    private bool HasSelection => ConsoleOutputText.SelectionStart?.Offset != ConsoleOutputText.SelectionEnd?.Offset;

    // The control captures the pointer when a drag starts, before anything is selected.
    private bool IsSelecting => HasSelection || ConsoleOutputText.PointerCaptures is { Count: > 0 };

    // PointerCaptureLost is raised while the control still lists the capture, so the check has to wait.
    private void ConsoleOutputText_SelectionChanged(object sender, RoutedEventArgs e) => EnqueueWhileOpen(() =>
    {
        FlushOutput();
        RenderStatus();
    });

    private static bool IsClickKey(VirtualKey key) => key is VirtualKey.Enter or VirtualKey.Space or VirtualKey.GamepadA;

    // A SplitButton looks pressed when one of these keys repeats and clicks when it comes up, wherever it went down. The
    // Enter that opened this page from the All Tools table does both here, on Launch.
    private void Page_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!e.KeyStatus.WasKeyDown) _keysPressedHere.Add(e.Key);
        else if (IsClickKey(e.Key) && !_keysPressedHere.Contains(e.Key)) e.Handled = true;
    }

    private void Page_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        bool wasPressedHere = _keysPressedHere.Remove(e.Key);
        if (!wasPressedHere && IsClickKey(e.Key)) e.Handled = true;
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || !HasSelection) return;
        ClearConsoleSelection();
        e.Handled = true;
    }

    // WinUI hides the selection when focus leaves the console but keeps it, so the output can stay paused with nothing
    // highlighted. Esc doesn't reach this page from the navigation pane or the title bar.
    private void ResumeOutputButton_Click(object sender, RoutedEventArgs e) => ClearConsoleSelection();

    private void ClearConsoleSelection() => ConsoleOutputText.Select(ConsoleOutputText.SelectionStart, ConsoleOutputText.SelectionStart);

    // A star row needs a finite height, and a scroller offers its content an infinite one.
    private void FitPageToWindow(object sender, SizeChangedEventArgs e)
    {
        double fixedHeight = PageContent.Padding.Top + PageContent.Padding.Bottom + 2 * PageContent.RowSpacing
            + TopSection.ActualHeight + DetailsExpander.ActualHeight;
        double consoleHeight = ConsolePanel.Visibility == Visibility.Visible ? ConsolePanel.MinHeight : 0;
        PageContent.Height = Math.Max(PageScroller.ActualHeight, fixedHeight + consoleHeight);
    }

    private void FillArguments(string arguments)
    {
        ArgumentsTextBox.Text = arguments;
        ArgumentsTextBox.SelectionStart = arguments.Length;
        ArgumentsTextBox.Focus(FocusState.Programmatic);
    }

    private void ArgumentsTextBox_TextChanged(object sender, TextChangedEventArgs e)
        => LaunchWithArgumentsButton.IsEnabled = !string.IsNullOrWhiteSpace(ArgumentsTextBox.Text) && !(Tool is { } tool && IsRefusedByRunner(tool));

    private void ArgumentsTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || e.KeyStatus.WasKeyDown || Tool is null || IsRefusedByRunner(Tool)) return;
        e.Handled = true;
        if (!Tool.IsGui)
        {
            StartRun(ArgumentsTextBox.Text);
        }
        else if (LaunchWithArgumentsButton.IsEnabled)
        {
            Launch(ArgumentsTextBox.Text, Tool.LaunchesElevated);
        }
    }

    private void RunButton_Click(SplitButton sender, SplitButtonClickEventArgs args) => StartRun(ArgumentsTextBox.Text);

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is not null) App.Launcher.CancelInlineRun(Tool.Id);
    }

    private void AcceptEulaButton_Click(object sender, RoutedEventArgs e)
        => StartRun($"-accepteula {_session?.Arguments}".TrimEnd());

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e) => App.MainWindowInstance?.NavigateToTag("settings");

    private void BackToAllToolsButton_Click(object sender, RoutedEventArgs e) => App.MainWindowInstance?.NavigateToTag("all");

    private void LaunchButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (Tool is not null) Launch(string.Empty, Tool.LaunchesElevated);
    }

    private void LaunchOtherItem_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is not null) Launch(string.Empty, !Tool.LaunchesElevated);
    }

    private void LaunchWithArgumentsButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        if (Tool is not null) Launch(ArgumentsTextBox.Text, Tool.LaunchesElevated);
    }

    private void LaunchWithArgumentsOtherItem_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is not null) Launch(ArgumentsTextBox.Text, !Tool.LaunchesElevated);
    }

    private void Launch(string arguments, bool elevated)
        => ReportFailure(
            tool => App.Launcher.LaunchToolAsync(tool, elevated, arguments),
            $"{Tool?.DisplayName ?? "Tool"} did not start",
            "SysHub couldn't launch the tool.");

    private void OpenTerminalItem_Click(object sender, RoutedEventArgs e) => OpenTerminal(elevated: false);

    private void OpenTerminalAdminItem_Click(object sender, RoutedEventArgs e) => OpenTerminal(elevated: true);

    private void OpenTerminal(bool elevated)
        => ReportFailure(
            tool => App.Launcher.OpenInTerminalAsync(tool, ArgumentsTextBox.Text, elevated),
            "Terminal did not open",
            "SysHub couldn't open the terminal.");

    private void DocsLinkButton_Click(object sender, RoutedEventArgs e)
        => ReportFailure(
            tool => App.Launcher.OpenToolDocsAsync(tool.Id),
            "Documentation did not open",
            "SysHub couldn't open the documentation.");

    private void OpenInExplorer_Click(object sender, RoutedEventArgs e)
        => ReportFailure(
            tool => App.Launcher.OpenToolFolderAsync(tool.Id),
            "Could not open the tool's folder",
            "SysHub couldn't open the tool's folder.");

    private async void ReportFailure(
        Func<ToolInfo, Task<LaunchResult>> action,
        string failureTitle,
        string fallbackMessage,
        [CallerMemberName] string caller = "")
    {
        if (Tool is null) return;
        try
        {
            var result = await action(Tool);
            if (!result.Success)
            {
                var severity = result.ErrorCode == "uac_cancelled" ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                App.MainWindowInstance?.ShowToast(result.Message, severity, failureTitle);
            }
        }
        catch (Exception ex)
        {
            App.LogUiError($"ToolDetailPage.{caller}", ex);
            App.MainWindowInstance?.ShowToast(fallbackMessage, InfoBarSeverity.Error, failureTitle);
        }
    }

    private async void PinToggle_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is not { } tool) return;
        bool saved = false;
        try
        {
            saved = await App.Settings.SetPinnedAsync(tool.Id, PinToggle.IsChecked == true);
        }
        catch (Exception ex)
        {
            App.LogUiError("ToolDetailPage.PinToggle_Click", ex);
        }
        PinToggle.IsChecked = tool.IsPinned;
        if (!saved) App.MainWindowInstance?.ShowToast("SysHub couldn't save the change to your pinned tools.", InfoBarSeverity.Error, "Pin not changed");
    }

    private void CopyOutputButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null) CopyToClipboard(_session.Output, "Copied the output.");
    }

    private void ClearOutputButton_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is null) return;
        App.Launcher.ClearInlineRun(Tool.Id);
        ShowRun(null);
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is not null) CopyToClipboard(Tool.FullExecutablePath, "Copied the executable path.");
    }

    private void CopyAlias_Click(object sender, RoutedEventArgs e)
    {
        if (Tool is not null) CopyToClipboard(Tool.AliasName, $"Copied {Tool.AliasName}.");
    }

    private static void CopyToClipboard(string text, string toast)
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
            App.LogUiError("CopyToClipboard", ex);
            App.MainWindowInstance?.ShowToast("SysHub could not copy the text. Try again.", InfoBarSeverity.Error, "Copy failed");
        }
    }
}
