using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public enum InlineRunState
{
    Starting,
    Running,
    Cancelling,
    Completed,
    Cancelled,
    TimedOut,
    Failed,
    CancelUnconfirmed,
    OutcomeUnknown
}

public enum AcquireEdition
{
    Auto,
    Store,
    WinGetPortable
}

public enum AcquireFlowState
{
    /// <summary>Nothing is running and there is no log to show.</summary>
    Idle,
    Running,
    /// <summary>A cancel was requested and nothing has reported the end of the operation yet.</summary>
    Cancelling,
    /// <summary>The operation ended. Its log stays until it is dismissed or another operation starts.</summary>
    Ended
}

public enum AcquireOutcome
{
    Succeeded,
    Cancelled,
    TimedOut,
    Failed,
    /// <summary>It ended, but nothing told SysHub how, for example because the connection had dropped.</summary>
    Unknown
}

/// <summary>How an installation or update ended.</summary>
/// <param name="Message">What the runner said about it, or why SysHub does not know. It can be empty, and it can name WinGet.</param>
/// <param name="IsEditionInstalled">Whether the edition that was asked for is installed now, or null when nothing reported it.</param>
public sealed record AcquireResult(AcquireOutcome Outcome, string Message, bool? IsEditionInstalled = null);

public sealed record LaunchResult(bool Success, string Message, string? ErrorCode = null);

public sealed record InlineRunResult(
    int ExitCode,
    bool TimedOut,
    bool Cancelled,
    ulong DurationMs,
    InlineRunState FinalState,
    string? ErrorMessage = null,
    string? ErrorCode = null);

public enum ElevationRefusal
{
    None,
    FileNotFound,
    /// <summary>The runner refuses the start. The message says why.</summary>
    Untrusted,
    /// <summary>The files have not been checked yet. <see cref="SysinternalsDiscoveryService.Changed"/> is raised when they have.</summary>
    StillChecking
}

/// <summary><see cref="Message"/> is empty when the launch is allowed.</summary>
public sealed record ElevationEligibility(ElevationRefusal Refusal, string Message)
{
    public static ElevationEligibility Allowed { get; } = new(ElevationRefusal.None, string.Empty);
    public static ElevationEligibility NotInstalled { get; } = new(ElevationRefusal.FileNotFound, "This tool isn't installed.");
    public static ElevationEligibility StillChecking { get; } = new(
        ElevationRefusal.StillChecking,
        "SysHub is still checking whether it can run your tools as administrator.");

    public bool IsAllowed => Refusal == ElevationRefusal.None;

    /// <summary>The runner's answer, which it sends with the catalog.</summary>
    public static ElevationEligibility FromRunner(RunnerElevationDto? verdict) => verdict?.State switch
    {
        RunnerElevationDto.AllowedState => Allowed,
        RunnerElevationDto.RefusedState => new(ElevationRefusal.Untrusted, verdict.Reason ?? string.Empty),
        _ => StillChecking
    };
}

/// <summary>Answers questions about files as the runner's Rust code does.</summary>
internal static class RunnerFileSystem
{
    /// <summary>Follows links, as <c>Path::is_file</c> does. <see cref="File.Exists"/> is true for a link that leads to no file.</summary>
    public static bool IsFile(string path)
    {
        try
        {
            return File.Exists(path) && File.ResolveLinkTarget(path, returnFinalTarget: true) is null or { Exists: true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

public enum ElevatedRestartOutcome
{
    /// <summary>The elevated copy started, and this copy is closing.</summary>
    Started,
    /// <summary>The user declined the Windows prompt. Nothing changed.</summary>
    Declined,
    AlreadyElevated,
    /// <summary>A tool run or a WinGet operation is in progress, and quitting would end it.</summary>
    WorkInProgress,
    /// <summary>An earlier call is waiting for the Windows prompt, or its elevated copy has started.</summary>
    RestartPending,
    UnknownInstance,
    /// <summary>The runner refuses to start itself as administrator. The message says why.</summary>
    Untrusted,
    /// <summary>The runner has not checked its own files yet.</summary>
    StillChecking,
    Failed
}

public sealed record ElevatedRestartResult(ElevatedRestartOutcome Outcome, string Message);

/// <summary>What the elevated restart needs from Windows. Tests replace it so that no consent prompt can appear.</summary>
/// <param name="PipeName">The <c>--pipe</c> value the runner started this process with.</param>
/// <param name="StartProcess">Starts the process, or throws <see cref="Win32Exception"/> as <see cref="Process.Start(ProcessStartInfo)"/> does.</param>
public sealed record ElevatedRestartHost(
    string? PipeName,
    Action<ProcessStartInfo> StartProcess)
{
    public static ElevatedRestartHost System { get; } = new(
        RunnerCommandLine.Parse(Environment.GetCommandLineArgs()).PipeName,
        static startInfo => Process.Start(startInfo)?.Dispose())
    {
        CloseThisCopy = static () => Microsoft.UI.Xaml.Application.Current.Exit()
    };

    /// <summary>Closes this window and ends its process. It does nothing unless it is set, so that a test cannot end itself.</summary>
    public Action CloseThisCopy { get; init; } = static () => { };
}

/// <summary>
/// New console text. A listener that appends <see cref="Text"/> and then removes <see cref="TrimmedChars"/>
/// characters from the start of its copy stays equal to <see cref="InlineRunSession.Output"/>.
/// </summary>
public readonly record struct InlineRunOutput(string Stream, string Text, int TrimmedChars);

/// <summary>
/// The answer to a start request. When <see cref="Started"/> is false, <see cref="RefusalMessage"/> says why, and
/// <see cref="Session"/> is the run that is still in progress, or null when an elevated restart or a dropped connection is
/// in the way.
/// </summary>
public sealed record InlineRunStart(bool Started, InlineRunSession? Session, string? RefusalMessage = null);

/// <summary>
/// One inline run of one tool. It collects output whether or not anything is attached. Every member is safe to read
/// from any thread. Output and state are raised on the UI thread as long as runs are started and cancelled from it.
/// Without a dispatcher, as in the unit tests, they are raised on the pipe reader thread or a pool thread.
/// </summary>
public sealed class InlineRunSession
{
    public const int MaxRetainedChars = 256 * 1024;
    private const int TrimNewlineSearchChars = 512;
    private const int MaxReorderBufferEntries = 256;
    private static long _finishedRuns;

    private readonly object _gate = new();
    private readonly StringBuilder _output = new();
    private readonly SortedDictionary<ulong, (string Stream, string Text)> _reorderBuffer = new();
    private readonly TaskCompletionSource<bool> _startAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<InlineRunResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private InlineRunAttachment[] _attachments = [];
    private ulong _nextExpectedSeq = 1;
    private InlineRunState _state = InlineRunState.Starting;
    private InlineRunResult? _result;
    private DateTimeOffset? _finishedAt;
    private long _finishOrder;
    private bool _outputTruncated;

    internal InlineRunSession(string runId, string toolId, string arguments, long connectionEpoch)
    {
        RunId = runId;
        ToolId = toolId;
        Arguments = arguments;
        ConnectionEpoch = connectionEpoch;
    }

    public string RunId { get; }
    public string ToolId { get; }
    public string Arguments { get; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.Now;
    internal long ConnectionEpoch { get; }

    public InlineRunState State { get { lock (_gate) return _state; } }
    public bool IsFinished { get { lock (_gate) return IsFinishedLocked; } }
    public string Output { get { lock (_gate) return _output.ToString(); } }
    public bool IsOutputTruncated { get { lock (_gate) return _outputTruncated; } }
    public DateTimeOffset? FinishedAt { get { lock (_gate) return _finishedAt; } }

    /// <summary>Higher for a run that finished later, even when the clock was set back in between.</summary>
    internal long FinishOrder { get { lock (_gate) return _finishOrder; } }

    /// <summary>Null until the run is finished.</summary>
    public InlineRunResult? Result { get { lock (_gate) return _result; } }

    /// <summary>Null unless the tool ran to its own exit.</summary>
    public int? ExitCode => Result is { FinalState: InlineRunState.Completed } result ? result.ExitCode : null;

    /// <summary>Null while the run is in progress and when its outcome was never reported.</summary>
    public TimeSpan? Duration => Result is { ErrorCode: null } result ? TimeSpan.FromMilliseconds(result.DurationMs) : null;

    /// <summary>Completes with <see cref="Result"/> after every listener has seen the final state.</summary>
    public Task<InlineRunResult> Completion => _completion.Task;

    internal Task<bool> StartAcknowledged => _startAcknowledged.Task;

    private bool IsFinishedLocked =>
        _state is not (InlineRunState.Starting or InlineRunState.Running or InlineRunState.Cancelling);

    /// <summary>
    /// Returns the output retained so far and subscribes to everything after it, with no gap and no overlap.
    /// Dispose the attachment to stop listening, from inside a callback too. The run is not affected.
    /// </summary>
    public InlineRunAttachment Attach(Action<InlineRunOutput> onOutput, Action<InlineRunState> onStateChanged)
    {
        lock (_gate)
        {
            var attachment = new InlineRunAttachment(this, onOutput, onStateChanged, _output.ToString(), _outputTruncated, _state);
            _attachments = [.. _attachments, attachment];
            return attachment;
        }
    }

    internal void Detach(InlineRunAttachment attachment)
    {
        lock (_gate)
        {
            _attachments = Array.FindAll(_attachments, other => other != attachment);
        }
    }

    internal void AcknowledgeStart()
    {
        TryMove(InlineRunState.Running, InlineRunState.Starting);
        _startAcknowledged.TrySetResult(true);
    }

    internal bool TryBeginCancelling()
        => TryMove(InlineRunState.Cancelling, InlineRunState.Starting, InlineRunState.Running);

    internal void ReceiveOutput(ulong seq, string stream, string text)
    {
        List<InlineRunOutput> appended;
        InlineRunAttachment[] attachments;
        lock (_gate)
        {
            if (seq < _nextExpectedSeq || IsFinishedLocked) return;
            _reorderBuffer[seq] = (stream, text);
            bool gapIsLost = seq != _nextExpectedSeq && _reorderBuffer.Count >= MaxReorderBufferEntries;
            appended = DrainReorderBufferLocked(ignoreGaps: gapIsLost);
            attachments = _attachments;
        }
        Deliver(appended, attachments);
    }

    internal bool TryFinish(InlineRunResult result)
    {
        List<InlineRunOutput> appended;
        InlineRunAttachment[] attachments;
        lock (_gate)
        {
            if (IsFinishedLocked) return false;
            appended = DrainReorderBufferLocked(ignoreGaps: true);
            _state = result.FinalState;
            _result = result;
            _finishedAt = DateTimeOffset.Now;
            _finishOrder = Interlocked.Increment(ref _finishedRuns);
            attachments = _attachments;
        }
        Deliver(appended, attachments);
        Announce(result.FinalState, attachments);
        _startAcknowledged.TrySetResult(false);
        _completion.TrySetResult(result);
        return true;
    }

    private bool TryMove(InlineRunState next, params InlineRunState[] allowedFrom)
    {
        InlineRunAttachment[] attachments;
        lock (_gate)
        {
            if (!allowedFrom.Contains(_state)) return false;
            _state = next;
            attachments = _attachments;
        }
        Announce(next, attachments);
        return true;
    }

    private static void Deliver(List<InlineRunOutput> appended, InlineRunAttachment[] attachments)
    {
        foreach (var output in appended)
        {
            foreach (var attachment in attachments) attachment.Deliver(output);
        }
    }

    private static void Announce(InlineRunState state, InlineRunAttachment[] attachments)
    {
        foreach (var attachment in attachments) attachment.Announce(state);
    }

    private List<InlineRunOutput> DrainReorderBufferLocked(bool ignoreGaps)
    {
        var appended = new List<InlineRunOutput>();
        while (_reorderBuffer.Count > 0)
        {
            var (seq, chunk) = _reorderBuffer.First();
            if (seq != _nextExpectedSeq && !ignoreGaps) break;
            _reorderBuffer.Remove(seq);
            _nextExpectedSeq = seq + 1;
            appended.Add(new InlineRunOutput(chunk.Stream, chunk.Text, AppendAndTrimLocked(chunk.Text)));
        }
        return appended;
    }

    private int AppendAndTrimLocked(string text)
    {
        _output.Append(text);
        int excess = _output.Length - MaxRetainedChars;
        if (excess <= 0) return 0;

        int cut = excess;
        int searchLimit = Math.Min(_output.Length, excess + TrimNewlineSearchChars);
        for (int i = excess; i < searchLimit; i++)
        {
            if (_output[i] == '\n')
            {
                cut = i + 1;
                break;
            }
        }
        if (cut < _output.Length && char.IsLowSurrogate(_output[cut]))
        {
            cut++;
        }
        _output.Remove(0, cut);
        _outputTruncated = true;
        return cut;
    }
}

/// <summary>What an <see cref="InlineRunSession"/> held at the moment a listener attached to it.</summary>
public sealed class InlineRunAttachment : IDisposable
{
    private readonly InlineRunSession _session;
    private readonly Action<InlineRunOutput> _onOutput;
    private readonly Action<InlineRunState> _onStateChanged;
    private volatile bool _isDetached;

    internal InlineRunAttachment(
        InlineRunSession session,
        Action<InlineRunOutput> onOutput,
        Action<InlineRunState> onStateChanged,
        string output,
        bool isOutputTruncated,
        InlineRunState state)
    {
        _session = session;
        _onOutput = onOutput;
        _onStateChanged = onStateChanged;
        Output = output;
        IsOutputTruncated = isOutputTruncated;
        State = state;
    }

    public string Output { get; }
    public bool IsOutputTruncated { get; }
    public InlineRunState State { get; }

    // The session sends a whole batch to the listeners it had at the start, and one of them may detach part way through.
    internal void Deliver(InlineRunOutput output) => Tell(_onOutput, output);

    internal void Announce(InlineRunState state) => Tell(_onStateChanged, state);

    private void Tell<T>(Action<T> listener, T news)
    {
        if (_isDetached) return;
        try
        {
            listener(news);
        }
        catch (Exception ex)
        {
            // The run belongs to every page. One that fails must not end it, stop its cancel, or keep the others from hearing.
            App.LogUiError($"Listener of run '{_session.RunId}'", ex);
        }
    }

    public void Dispose()
    {
        _isDetached = true;
        _session.Detach(this);
    }
}

public sealed class ToolLauncherService
{
    public const int MaxFinishedInlineSessions = 16;
    private const int MaxAcquireLogChars = 64 * 1024;
    private const int TrimAcquireLogToChars = 48 * 1024;
    private const int ERROR_CANCELLED = 1223;
    private const string ReconnectingMessage =
        "SysHub is reconnecting to its background service, so nothing was started. Try again in a moment.";
    private const string TerminatedMessage =
        "SysHub lost its connection to its background service and must close.";
    private const string LostRunMessage = "SysHub lost its connection to the run, so its result is unknown.";
    private static readonly TimeSpan CancelExitGrace = TimeSpan.FromSeconds(2);

    // RunnerIdentity::pipe_name in win32.rs builds this name and strips the instance to these characters.
    private static readonly Regex RunnerPipeName = new(
        @"\A(?:\\\\\.\\pipe\\)?SysHub\.v1\.S-[0-9-]+\.s[0-9]+\.(?:medium|high)(?:\.(?<instance>[A-Za-z0-9_-]+))?\z",
        RegexOptions.CultureInvariant);

    private readonly RunnerClient _runner;
    private readonly ElevatedRestartHost _restartHost;
    private RunnerElevationDto? _restartAsAdministrator;
    private readonly ConcurrentDictionary<string, InlineRunSession> _activeRuns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InlineRunSession> _sessionsByTool = new(StringComparer.OrdinalIgnoreCase);
    private readonly StringBuilder _acquireLog = new();
    private AcquireFlowState _acquireState;
    private TaskCompletionSource _acquireEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>The newest connection that an operation started on or whose hello said whether one is running.</summary>
    private long _acquireEpoch;
    private bool _restartPending;
    private bool _elevatedCopyStarted;

    private string RestartPendingMessage => _elevatedCopyStarted
        ? "SysHub has started again as administrator, and this window is closing. Use the new window."
        : "SysHub is waiting for your answer to the Windows administrator prompt. Answer it, then try again.";

    /// <summary>How long a dropped connection may take to come back before this copy closes without asking the runner to quit.</summary>
    internal TimeSpan ReconnectPatience { get; init; } = TimeSpan.FromSeconds(5);

    public event EventHandler<RunnerToolLaunchedEvent>? ToolLaunched;
    public event EventHandler<RunnerToolLaunchFailedEvent>? ToolLaunchFailed;
    public event Action<RunnerAcquireOutputEvent>? AcquireOutput;
    public event Action<RunnerAcquireExitEvent>? AcquireExit;
    public event Action<string>? AcquireLogChanged;
    public event Action<bool>? AcquireStateChanged;

    /// <summary>
    /// Raised on every change of <see cref="AcquireState"/> or <see cref="LastAcquireResult"/>, on the UI thread when
    /// acquire methods are called from it.
    /// </summary>
    public event Action<AcquireFlowState>? AcquireFlowStateChanged;

    public AcquireFlowState AcquireState => _acquireState;
    public bool IsAcquireActive => _acquireState is AcquireFlowState.Running or AcquireFlowState.Cancelling;

    /// <summary>
    /// How the last installation or update ended, whichever page started it. Null before the first one, and while one is
    /// running. Dismissing the log keeps it.
    /// </summary>
    public AcquireResult? LastAcquireResult { get; private set; }

    /// <summary>The edition requested for the current or last installation or update, when started from this UI.</summary>
    public AcquireEdition? LastAcquireEdition { get; private set; }

    public bool HasAcquireLog => _acquireLog.Length > 0;
    public string AcquireLogText => _acquireLog.ToString();

    public ToolLauncherService(
        RunnerClient runner,
        bool initialAcquireActive = false,
        ElevatedRestartHost? restartHost = null)
    {
        _runner = runner;
        _restartHost = restartHost ?? ElevatedRestartHost.System;
        _acquireState = initialAcquireActive ? AcquireFlowState.Running : AcquireFlowState.Idle;
        _acquireEpoch = runner.ConnectionEpoch;

        _runner.ToolLaunched += ev => ToolLaunched?.Invoke(this, ev);
        _runner.ToolLaunchFailed += ev => ToolLaunchFailed?.Invoke(this, ev);
        _runner.RunOutput += HandleRunOutput;
        _runner.RunExit += HandleRunExit;
        _runner.AcquireOutput += HandleAcquireOutput;
        _runner.AcquireExit += HandleAcquireExit;
        _runner.DisconnectedWithEpoch += FailRunsUpToEpochOnDisconnect;
        _runner.ConnectionLostPermanently += EndAllWorkOnPermanentLoss;
        _runner.InitialHelloReceived += ApplyHelloSnapshot;
        _runner.SnapshotRehydratedWithEpoch += ApplyHelloSnapshot;
        _runner.InitialHelloReceived += (hello, _) => _restartAsAdministrator = hello.Catalog?.RestartAsAdministrator;
        _runner.SnapshotRehydratedWithEpoch += (hello, _) => _restartAsAdministrator = hello.Catalog?.RestartAsAdministrator;
        _runner.CatalogChanged += catalog => _restartAsAdministrator = catalog.RestartAsAdministrator;
    }

    private void ApplyHelloSnapshot(RunnerHelloReply hello, long epoch)
    {
        if (epoch < _acquireEpoch)
        {
            return;
        }
        // The hello of the connection an operation started on can be handled after that start, and doesn't know of it.
        bool canEndAcquire = epoch > _acquireEpoch;
        _acquireEpoch = epoch;
        FailRunsUpToEpochOnDisconnect(epoch - 1);
        bool runnerIsAcquiring = hello.AcquireActive == true;
        if (runnerIsAcquiring && !IsAcquireActive)
        {
            BeginAcquire();
        }
        if (!runnerIsAcquiring && canEndAcquire)
        {
            EndLostAcquire();
        }
    }

    private void EndLostAcquire()
    {
        if (!IsAcquireActive) return;
        SetAcquireState(AcquireFlowState.Ended, new AcquireResult(
            AcquireOutcome.Unknown,
            "SysHub lost its connection to the installation or update, so it can't tell how it ended."));
    }

    public Task<LaunchResult> LaunchToolAsync(
        ToolInfo tool,
        bool? forceElevated = null,
        string? extraArguments = null,
        CancellationToken ct = default)
        => SendToolLaunchInternalAsync(tool, forceElevated, extraArguments ?? string.Empty, forceTerminal: false, ct);

    public Task<LaunchResult> OpenInTerminalAsync(
        ToolInfo tool,
        string arguments,
        bool runElevated,
        CancellationToken ct = default)
        => SendToolLaunchInternalAsync(tool, runElevated, arguments ?? string.Empty, forceTerminal: true, ct);

    private async Task<LaunchResult> SendToolLaunchInternalAsync(
        ToolInfo tool,
        bool? elevated,
        string arguments,
        bool forceTerminal,
        CancellationToken ct)
    {
        var reply = await _runner.SendToolLaunchAsync(tool.Id, elevated, arguments, forceTerminal, ct);
        if (reply.Ok)
        {
            tool.LastLaunchedAt = DateTimeOffset.Now;
            var msg = reply.DeserializeData<RunnerMessageReply>()?.Message ?? $"Launched {tool.DisplayName}.";
            return new LaunchResult(true, msg);
        }

        string code = reply.Error?.Code ?? "launch_failed";
        string errMsg = code == "uac_cancelled"
            ? "Elevation prompt (UAC) was cancelled."
            : (reply.Error?.Message ?? $"Failed to launch {tool.DisplayName}.");
        return new LaunchResult(false, errMsg, code);
    }

    /// <summary>The tool's current or last run, or null when it has none or the run was cleared or evicted.</summary>
    public InlineRunSession? GetInlineRunSession(string toolId)
    {
        lock (_sessionsByTool)
        {
            return _sessionsByTool.GetValueOrDefault(toolId);
        }
    }

    /// <summary>
    /// Starts a run that lives until it ends or <see cref="CancelInlineRun"/> stops it, whatever page is open.
    /// Replaces the tool's finished session. Refuses while the tool's session is still in progress, while SysHub is
    /// reconnecting, and while an elevated restart is pending, because the restart would end the run.
    /// </summary>
    public InlineRunStart StartInlineRun(ToolInfo tool, string arguments)
    {
        if (_restartPending)
        {
            return new InlineRunStart(false, null, RestartPendingMessage);
        }
        if (_runner.ConnectionState == RunnerConnectionState.Terminated)
        {
            return new InlineRunStart(false, null, TerminatedMessage);
        }
        if (_runner.ConnectionState != RunnerConnectionState.Connected)
        {
            return new InlineRunStart(false, null, ReconnectingMessage);
        }

        InlineRunSession session;
        lock (_sessionsByTool)
        {
            if (_sessionsByTool.TryGetValue(tool.Id, out var current) && !current.IsFinished)
            {
                return new InlineRunStart(
                    false,
                    current,
                    $"{tool.DisplayName} is still running. Stop it before you start it again.");
            }
            session = new InlineRunSession($"ui-{Guid.NewGuid():N}", tool.Id, arguments ?? string.Empty, _runner.ConnectionEpoch);
            _sessionsByTool[tool.Id] = session;
        }
        _activeRuns[session.RunId] = session;
        _ = RunSessionAsync(session, tool);
        return new InlineRunStart(true, session);
    }

    /// <summary>
    /// Asks the tool's run to stop. Returns false when there is nothing to stop or a cancel is already in progress.
    /// The session ends as <see cref="InlineRunState.Cancelled"/> or <see cref="InlineRunState.CancelUnconfirmed"/>.
    /// </summary>
    public bool CancelInlineRun(string toolId)
    {
        if (GetInlineRunSession(toolId) is not { } session || !session.TryBeginCancelling()) return false;
        _ = ConfirmCancelAsync(session);
        return true;
    }

    /// <summary>Forgets the tool's finished session. Returns false when it has none or it is still in progress.</summary>
    public bool ClearInlineRun(string toolId)
    {
        lock (_sessionsByTool)
        {
            return _sessionsByTool.TryGetValue(toolId, out var session)
                && session.IsFinished
                && _sessionsByTool.Remove(toolId);
        }
    }

    private static InlineRunResult FailedRun(InlineRunState finalState, string errorCode, string message)
        => new(-1, TimedOut: false, Cancelled: false, DurationMs: 0, finalState, message, errorCode);

    /// <summary>Without an answer from the runner, the tool may be running, and the client's own error text doesn't say so.</summary>
    private static InlineRunResult FailedStart(InlineRunSession session, string code, string message)
    {
        string? unknownOutcome = code == "timeout"
            ? "SysHub couldn't confirm that the run started, so it tried to stop the run. The tool might still be running."
            : LostTheAnswer(code) ? LostRunMessage : null;
        if (unknownOutcome is null) return FailedRun(InlineRunState.Failed, code, message);

        App.LogUiError($"run.start got no answer for '{session.RunId}' ({code}): {message}");
        return FailedRun(InlineRunState.OutcomeUnknown, code, unknownOutcome);
    }

    // RunnerClient answers "io_error" when the pipe closes while it sends, and the runner can have the whole request by then.
    private static bool LostTheAnswer(string code) => code is "disconnected" or "io_error";

    private async Task RunSessionAsync(InlineRunSession session, ToolInfo tool)
    {
        try
        {
            var reply = await _runner.SendRequestAsync(
                "run.start",
                new
                {
                    runId = session.RunId,
                    toolId = tool.Id,
                    arguments = session.Arguments
                },
                CancellationToken.None);

            if (reply.Ok)
            {
                tool.LastLaunchedAt = DateTimeOffset.Now;
                session.AcknowledgeStart();
            }
            else
            {
                string code = reply.Error?.Code ?? "run_failed";
                FinishRun(session, FailedStart(session, code, reply.Error?.Message ?? "Failed to start CLI run."));
                if (code == "timeout")
                {
                    _ = SendBestEffortRunCancelAsync(session.RunId);
                }
            }
        }
        catch (Exception ex)
        {
            FinishRun(session, FailedStart(session, "io_error", ex.Message));
        }
    }

    private void FinishRun(InlineRunSession session, InlineRunResult result)
    {
        _activeRuns.TryRemove(KeyValuePair.Create(session.RunId, session));
        if (session.TryFinish(result))
        {
            EvictOldestFinishedSessions();
        }
    }

    private void EvictOldestFinishedSessions()
    {
        lock (_sessionsByTool)
        {
            var evicted = _sessionsByTool.Values
                .Where(session => session.IsFinished)
                .OrderByDescending(session => session.FinishOrder)
                .Skip(MaxFinishedInlineSessions)
                .ToList();
            foreach (var session in evicted)
            {
                _sessionsByTool.Remove(session.ToolId);
            }
        }
    }

    private async Task ConfirmCancelAsync(InlineRunSession session)
    {
        try
        {
            if (!await session.StartAcknowledged)
            {
                return;
            }

            var reply = await _runner.SendRequestAsync("run.cancel", new { runId = session.RunId }, CancellationToken.None);
            if (!reply.Ok)
            {
                App.LogUiError($"run.cancel failed for '{session.RunId}' ({reply.Error?.Code}): {reply.Error?.Message}");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError($"run.cancel exception for '{session.RunId}': {ex.Message}");
        }

        var completed = await Task.WhenAny(session.Completion, Task.Delay(CancelExitGrace));
        if (completed != session.Completion)
        {
            FinishRun(session, FailedRun(
                InlineRunState.CancelUnconfirmed,
                "cancel_unconfirmed",
                "SysHub couldn't confirm that the run stopped. It might still be running."));
        }
    }

    private async Task SendBestEffortRunCancelAsync(string runId)
    {
        try
        {
            await _runner.SendRequestAsync("run.cancel", new { runId }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            App.LogUiError($"Best-effort run.cancel after run.start timeout failed for '{runId}': {ex.Message}");
        }
    }

    /// <summary>
    /// Why <see cref="RestartAsAdministratorAsync"/> would refuse right now, or null when it would show the Windows
    /// prompt. A page can use it to disable the action and explain why.
    /// </summary>
    public ElevatedRestartResult? GetElevatedRestartBlocker()
        => PlanElevatedRestart(out var blocker) is null ? blocker : null;

    /// <summary>
    /// Starts an elevated copy of the running <c>SysHub.exe</c> through the Windows consent prompt, and closes this copy
    /// only after the elevated one has started. Call it from the UI thread. The prompt does not block that thread. Until
    /// the restart is declined or fails, new runs, new installs, and a second restart are refused.
    /// </summary>
    public async Task<ElevatedRestartResult> RestartAsAdministratorAsync()
    {
        if (PlanElevatedRestart(out var blocker) is not { } startInfo)
        {
            return blocker!;
        }

        _restartPending = true;
        try
        {
            await Task.Run(() => _restartHost.StartProcess(startInfo));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
        {
            _restartPending = false;
            return new ElevatedRestartResult(
                ElevatedRestartOutcome.Declined,
                "SysHub is still running without administrator rights, because the Windows prompt was declined.");
        }
        catch (Exception ex)
        {
            App.LogUiError("RestartAsAdministratorAsync", ex);
            _restartPending = false;
            return new ElevatedRestartResult(
                ElevatedRestartOutcome.Failed,
                $"Windows couldn't restart SysHub as administrator: {ex.Message}");
        }

        _elevatedCopyStarted = true;
        var quit = QuitThisCopyAsync();
        // A dropped connection can take seconds to come back, and the caller can already say that the restart worked.
        if (_runner.ConnectionState != RunnerConnectionState.Reconnecting) await quit;
        return new ElevatedRestartResult(ElevatedRestartOutcome.Started, "SysHub is restarting as administrator.");
    }

    /// <summary>
    /// Asks the runner to quit, which closes this window too. Without a sign that the runner does, this closes the window
    /// itself, because the elevated copy is already open.
    /// </summary>
    private async Task QuitThisCopyAsync()
    {
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool runnerIsQuitting = false;
        _runner.ReconnectCompleted += _ => reconnected.TrySetResult();
        _runner.AppQuitting += _ => runnerIsQuitting = true;

        // QuitAppAsync sends nothing while the connection is down, and it stops the reconnect.
        if (_runner.ConnectionState == RunnerConnectionState.Reconnecting)
        {
            await Task.WhenAny(reconnected.Task, Task.Delay(ReconnectPatience));
        }
        await _runner.QuitAppAsync();
        if (!runnerIsQuitting) _restartHost.CloseThisCopy();
    }

    private ProcessStartInfo? PlanElevatedRestart(out ElevatedRestartResult? blocker)
    {
        blocker = null;
        if (_runner.IsElevated)
        {
            blocker = new(ElevatedRestartOutcome.AlreadyElevated, "SysHub is already running as administrator.");
            return null;
        }
        if (_restartPending)
        {
            blocker = new(ElevatedRestartOutcome.RestartPending, RestartPendingMessage);
            return null;
        }
        if (!_activeRuns.IsEmpty || IsAcquireActive)
        {
            blocker = new(
                ElevatedRestartOutcome.WorkInProgress,
                "Restarting would stop work that is still in progress. Wait for running tools and installs to finish, or stop them first.");
            return null;
        }
        if (RunnerPipeName.Match(_restartHost.PipeName ?? string.Empty) is not { Success: true } pipe)
        {
            blocker = new(
                ElevatedRestartOutcome.UnknownInstance,
                "SysHub can't tell which instance this window belongs to, so it can't restart it. Close SysHub, then start it with Run as administrator.");
            return null;
        }

        if (_runner.ConnectionState != RunnerConnectionState.Connected)
        {
            blocker = new(
                ElevatedRestartOutcome.Failed,
                "SysHub can't find its own program file right now. Try again in a moment.");
            return null;
        }
        // The runner checked the file without links in its path, so a junction cannot lead this start elsewhere.
        string runnerPath;
        switch (_restartAsAdministrator)
        {
            case { State: RunnerElevationDto.AllowedState, Path: { Length: > 0 } checkedPath }:
                runnerPath = checkedPath;
                break;
            case { State: RunnerElevationDto.RefusedState, Reason: var reason }:
                blocker = new(ElevatedRestartOutcome.Untrusted, reason ?? string.Empty);
                return null;
            default:
                blocker = new(
                    ElevatedRestartOutcome.StillChecking,
                    "SysHub is still checking whether it can restart as administrator. Try again in a moment.");
                return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = runnerPath,
            WorkingDirectory = Path.GetDirectoryName(runnerPath),
            UseShellExecute = true,
            Verb = "runas"
        };
        if (pipe.Groups["instance"] is { Success: true } instance)
        {
            startInfo.ArgumentList.Add("--instance");
            startInfo.ArgumentList.Add(instance.Value);
        }
        return startInfo;
    }

    public Task<LaunchResult> OpenToolsFolderAsync() => OpenShellTargetAsync("tools_folder");
    public Task<LaunchResult> OpenToolFolderAsync(string toolId) => OpenShellTargetAsync("tool_folder", toolId);
    public Task<LaunchResult> OpenToolDocsAsync(string toolId) => OpenShellTargetAsync("tool_docs", toolId);
    public Task<LaunchResult> OpenMicrosoftStoreAsync() => OpenShellTargetAsync("microsoft_store");
    public Task<LaunchResult> OpenSysinternalsDocsAsync() => OpenShellTargetAsync("sysinternals_docs");
    public Task<LaunchResult> OpenSysinternalsLicenseAsync() => OpenShellTargetAsync("sysinternals_license");
    public Task<LaunchResult> OpenGitHubRepoAsync() => OpenShellTargetAsync("github_repo");

    private async Task<LaunchResult> OpenShellTargetAsync(string target, string? toolId = null)
    {
        var reply = await _runner.SendShellOpenAsync(target, toolId);
        if (reply.Ok)
        {
            var msg = reply.DeserializeData<RunnerMessageReply>()?.Message ?? "Opened.";
            return new LaunchResult(true, msg);
        }

        string code = reply.Error?.Code ?? "shell_open_failed";
        string msgErr = reply.Error?.Message ?? $"Failed to open '{target}'.";
        return new LaunchResult(false, msgErr, code);
    }

    public async Task<LaunchResult> StartAcquireAsync(AcquireEdition edition, bool upgrade, string? initialStatusLine = null)
    {
        string wireEdition = edition switch
        {
            AcquireEdition.Auto => "auto",
            AcquireEdition.Store => "store",
            AcquireEdition.WinGetPortable => "portable",
            _ => throw new ArgumentOutOfRangeException(nameof(edition), edition, null)
        };
        if (IsAcquireActive)
        {
            return new LaunchResult(false, "A Sysinternals installation or update is already in progress.", "busy");
        }
        if (_restartPending)
        {
            return new LaunchResult(false, RestartPendingMessage, "restart_pending");
        }
        if (_runner.ConnectionState == RunnerConnectionState.Terminated)
        {
            return new LaunchResult(false, TerminatedMessage, "disconnected");
        }
        if (_runner.ConnectionState != RunnerConnectionState.Connected)
        {
            return new LaunchResult(false, ReconnectingMessage, "disconnected");
        }

        _acquireLog.Clear();
        if (!string.IsNullOrWhiteSpace(initialStatusLine))
        {
            _acquireLog.AppendLine(initialStatusLine);
        }
        long epoch = _runner.ConnectionEpoch;
        _acquireEpoch = epoch;
        LastAcquireEdition = edition;
        BeginAcquire();
        RaiseSafely(AcquireLogChanged, _acquireLog.ToString());

        var started = new LaunchResult(true, "Started official Sysinternals WinGet operation.");
        var reply = await _runner.StartAcquireAsync(wireEdition, upgrade);
        if (reply.Ok)
        {
            return started;
        }

        string code = reply.Error?.Code ?? "acquire_failed";
        if (_acquireEpoch > epoch)
        {
            // The connection this answer is about is gone, and the hello of a newer one has already said what is running.
            return IsAcquireActive ? started : new LaunchResult(false, LastAcquireResult!.Message, code);
        }

        string msg = code switch
        {
            "timeout" => "The installation or update is slow to start. SysHub is still waiting for it. You can wait or cancel it.",
            _ when LostTheAnswer(code) => "SysHub lost its connection, so it can't tell whether the installation or update started.",
            _ => reply.Error?.Message ?? "Failed to start WinGet acquisition."
        };
        bool mayBeRunning = code is "busy" or "timeout";
        if (!mayBeRunning)
        {
            SetAcquireState(
                AcquireFlowState.Ended,
                new AcquireResult(LostTheAnswer(code) ? AcquireOutcome.Unknown : AcquireOutcome.Failed, msg));
        }
        AppendAcquireLogText(msg + Environment.NewLine);
        return new LaunchResult(false, msg, code);
    }

    /// <summary>
    /// Asks the running operation to stop. The state is <see cref="AcquireFlowState.Cancelling"/> until the operation
    /// ends, and goes back to <see cref="AcquireFlowState.Running"/> if the request itself fails. When the runner has
    /// nothing to cancel, the operation has ended, and this waits up to two seconds for the report of how.
    /// </summary>
    public async Task<LaunchResult> CancelAcquireAsync()
    {
        if (_acquireState != AcquireFlowState.Running)
        {
            return IsAcquireActive
                ? new LaunchResult(true, "Cancelling...")
                : NothingToCancel;
        }

        Task ended = _acquireEnded.Task;
        SetAcquireState(AcquireFlowState.Cancelling);
        RunnerErrorPayload? error;
        try
        {
            var reply = await _runner.CancelAcquireAsync();
            if (reply.Ok && FoundNothingToCancel(reply))
            {
                // This answer can overtake the report of how the operation ended. The report names no operation, so it
                // would end one that started before it arrived.
                await Task.WhenAny(ended, Task.Delay(CancelExitGrace));
                if (!ended.IsCompleted)
                {
                    SetAcquireState(
                        AcquireFlowState.Ended,
                        new AcquireResult(AcquireOutcome.Unknown, "The installation or update has ended, but SysHub wasn't told how."));
                }
                return NothingToCancel;
            }
            if (reply.Ok)
            {
                return new LaunchResult(true, "Cancelling...");
            }
            error = reply.Error;
        }
        catch (Exception ex)
        {
            error = new RunnerErrorPayload { Code = "io_error", Message = ex.Message };
        }

        App.LogUiError($"acquire.cancel failed ({error?.Code}): {error?.Message}");
        if (!IsAcquireActive)
        {
            return new LaunchResult(false, "The installation or update ended before SysHub could cancel it.", "not_running");
        }
        SetAcquireState(AcquireFlowState.Running);
        return new LaunchResult(false, "SysHub couldn't cancel the operation. It is still running.", error?.Code);
    }

    private static LaunchResult NothingToCancel => new(false, "There is no installation or update to cancel.", "not_running");

    private static bool FoundNothingToCancel(RunnerReply reply)
        => reply.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("cancelled", out var cancelled)
            && cancelled.ValueKind == JsonValueKind.False;

    /// <summary>Clears the log of an operation that has ended. Returns false in every other state.</summary>
    public bool DismissAcquireLog()
    {
        if (_acquireState != AcquireFlowState.Ended) return false;
        _acquireLog.Clear();
        SetAcquireState(AcquireFlowState.Idle, LastAcquireResult);
        return true;
    }

    private void BeginAcquire()
    {
        _acquireEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SetAcquireState(AcquireFlowState.Running);
    }

    private void SetAcquireState(AcquireFlowState next, AcquireResult? lastResult = null)
    {
        if (_acquireState == next && LastAcquireResult == lastResult) return;
        bool wasActive = IsAcquireActive;
        _acquireState = next;
        LastAcquireResult = lastResult;
        if (!IsAcquireActive) _acquireEnded.TrySetResult();
        RaiseSafely(AcquireFlowStateChanged, next);
        if (IsAcquireActive != wasActive)
        {
            RaiseSafely(AcquireStateChanged, IsAcquireActive);
        }
    }

    private static void RaiseSafely<T>(Action<T>? handler, T value)
    {
        if (handler is null) return;
        foreach (var listener in handler.GetInvocationList())
        {
            try
            {
                ((Action<T>)listener)(value);
            }
            catch (Exception ex)
            {
                App.LogUiError("ToolLauncherService listener failed", ex);
            }
        }
    }

    private void HandleAcquireOutput(RunnerAcquireOutputEvent ev)
    {
        AppendAcquireLogText(ev.Text);
        AcquireOutput?.Invoke(ev);
    }

    private void HandleAcquireExit(RunnerAcquireExitEvent ev)
    {
        var outcome = ev.Cancelled ? AcquireOutcome.Cancelled
            : ev.TimedOut ? AcquireOutcome.TimedOut
            : ev.ExitCode == 0 ? AcquireOutcome.Succeeded
            : AcquireOutcome.Failed;
        SetAcquireState(AcquireFlowState.Ended, new AcquireResult(outcome, ev.Message, ev.Installed));
        if (!string.IsNullOrWhiteSpace(ev.Message))
        {
            AppendAcquireLogText(Environment.NewLine + ev.Message + Environment.NewLine);
        }
        AcquireExit?.Invoke(ev);
    }

    private void AppendAcquireLogText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _acquireLog.Append(text);
        if (_acquireLog.Length > MaxAcquireLogChars)
        {
            int cut = _acquireLog.Length - TrimAcquireLogToChars;
            if (cut < _acquireLog.Length && char.IsLowSurrogate(_acquireLog[cut]))
            {
                cut++;
            }
            if (cut > 0 && cut < _acquireLog.Length)
            {
                _acquireLog.Remove(0, cut);
            }
        }
        RaiseSafely(AcquireLogChanged, _acquireLog.ToString());
    }

    private void HandleRunOutput(RunnerRunOutputEvent ev)
    {
        if (!_activeRuns.TryGetValue(ev.RunId, out var session)) return;
        session.AcknowledgeStart();
        session.ReceiveOutput(ev.Seq, ev.Stream, ev.Text);
    }

    private void HandleRunExit(RunnerRunExitEvent ev)
    {
        if (!_activeRuns.TryGetValue(ev.RunId, out var session)) return;
        session.AcknowledgeStart();
        var finalState = ev.TimedOut ? InlineRunState.TimedOut
            : ev.Cancelled ? InlineRunState.Cancelled
            : InlineRunState.Completed;
        FinishRun(session, new InlineRunResult(ev.ExitCode, ev.TimedOut, ev.Cancelled, ev.DurationMs, finalState));
    }

    private void EndAllWorkOnPermanentLoss()
    {
        FailRunsUpToEpochOnDisconnect(long.MaxValue);
        EndLostAcquire();
    }

    private void FailRunsUpToEpochOnDisconnect(long maxDisconnectedEpoch)
    {
        foreach (var session in _activeRuns.Values.Where(session => session.ConnectionEpoch <= maxDisconnectedEpoch))
        {
            FinishRun(session, FailedRun(
                InlineRunState.OutcomeUnknown,
                "disconnected",
                LostRunMessage));
        }
    }
}
