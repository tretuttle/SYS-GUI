using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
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

public sealed record LaunchResult(bool Success, string Message, string? ErrorCode = null);

public sealed record InlineRunResult(
    int ExitCode,
    bool TimedOut,
    bool Cancelled,
    ulong DurationMs,
    InlineRunState FinalState,
    string? ErrorMessage = null,
    string? ErrorCode = null);

public sealed class ToolLauncherService
{
    private const int MaxReorderBufferEntries = 256;
    private const int MaxAcquireLogChars = 64 * 1024;
    private const int TrimAcquireLogToChars = 48 * 1024;
    private static readonly TimeSpan CancelExitGrace = TimeSpan.FromSeconds(2);

    private sealed class ActiveInlineRun
    {
        public required long ConnectionEpoch { get; init; }
        public required Action<string, string> OnChunk { get; init; }
        public required TaskCompletionSource<InlineRunResult> Completion { get; init; }
        public readonly TaskCompletionSource<bool> StartCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ulong NextExpectedSeq = 1;
        public readonly SortedDictionary<ulong, (string Stream, string Text)> ReorderBuffer = new();
        private int _state = (int)InlineRunState.Starting;
        private int _startGate;

        public InlineRunState State => (InlineRunState)Volatile.Read(ref _state);

        public bool TryClaimStart()
            => Interlocked.CompareExchange(ref _startGate, 1, 0) == 0;

        public bool TryCancelBeforeStart()
            => Interlocked.CompareExchange(ref _startGate, 2, 0) == 0;

        public bool TryTransition(InlineRunState expected, InlineRunState next)
            => Interlocked.CompareExchange(ref _state, (int)next, (int)expected) == (int)expected;

        public bool TryBeginCancelling()
        {
            while (true)
            {
                var cur = State;
                if (cur is not (InlineRunState.Starting or InlineRunState.Running))
                {
                    return false;
                }
                if (TryTransition(cur, InlineRunState.Cancelling))
                {
                    return true;
                }
            }
        }

        public bool TrySetTerminalState(InlineRunState terminal)
        {
            while (true)
            {
                var cur = State;
                if (cur is InlineRunState.Completed
                    or InlineRunState.Cancelled
                    or InlineRunState.TimedOut
                    or InlineRunState.Failed
                    or InlineRunState.CancelUnconfirmed
                    or InlineRunState.OutcomeUnknown)
                {
                    return false;
                }
                if (TryTransition(cur, terminal))
                {
                    return true;
                }
            }
        }
    }

    private readonly RunnerClient _runner;
    private readonly ConcurrentDictionary<string, ActiveInlineRun> _inlineRuns = new(StringComparer.Ordinal);
    private readonly StringBuilder _acquireLog = new();
    private bool _isAcquireActive;
    private long _lastAcquireEpoch;

    public event EventHandler<RunnerToolLaunchedEvent>? ToolLaunched;
    public event Action<RunnerAcquireOutputEvent>? AcquireOutput;
    public event Action<RunnerAcquireExitEvent>? AcquireExit;
    public event Action<string>? AcquireLogChanged;
    public event Action<bool>? AcquireStateChanged;
    public event Action<string, InlineRunState>? InlineRunStateChanged;

    public bool IsAcquireActive => _isAcquireActive;
    public bool HasAcquireLog => _acquireLog.Length > 0;
    public string AcquireLogText => _acquireLog.ToString();

    public InlineRunState? GetRunState(string runId)
        => _inlineRuns.TryGetValue(runId, out var active) ? active.State : null;

    public ToolLauncherService(RunnerClient runner, bool initialAcquireActive = false)
    {
        _runner = runner;
        _isAcquireActive = initialAcquireActive;
        _lastAcquireEpoch = runner.ConnectionEpoch;

        _runner.ToolLaunched += ev => ToolLaunched?.Invoke(this, ev);
        _runner.RunOutput += HandleRunOutput;
        _runner.RunExit += HandleRunExit;
        _runner.AcquireOutput += HandleAcquireOutput;
        _runner.AcquireExit += HandleAcquireExit;
        _runner.DisconnectedWithEpoch += FailRunsUpToEpochOnDisconnect;
        _runner.ConnectionLostPermanently += FailAllActiveRunsOnPermanentLoss;
        _runner.InitialHelloReceived += ApplyHelloSnapshot;
        _runner.SnapshotRehydratedWithEpoch += ApplyHelloSnapshot;
    }

    private void ApplyHelloSnapshot(RunnerHelloReply hello, long epoch)
    {
        if (epoch < _lastAcquireEpoch)
        {
            return;
        }
        _lastAcquireEpoch = epoch;
        FailRunsUpToEpochOnDisconnect(epoch - 1);
        SetAcquireActiveState(hello.AcquireActive == true);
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

    public async Task<InlineRunResult> RunCliInlineAsync(
        string runId,
        ToolInfo tool,
        string arguments,
        Action<string, string> onChunk,
        CancellationToken ct)
    {
        var active = new ActiveInlineRun
        {
            ConnectionEpoch = _runner.ConnectionEpoch,
            OnChunk = onChunk,
            Completion = new TaskCompletionSource<InlineRunResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        if (!_inlineRuns.TryAdd(runId, active))
        {
            return new InlineRunResult(-1, TimedOut: false, Cancelled: false, DurationMs: 0, InlineRunState.Failed, $"Run '{runId}' is already active.", "busy");
        }

        using var cancelReg = ct.Register(() =>
        {
            _ = CancelAndCompleteRunAsync(runId, active);
        });

        try
        {
            if (!active.TryClaimStart())
            {
                return await active.Completion.Task;
            }

            var reply = await _runner.SendRequestAsync(
                "run.start",
                new
                {
                    runId,
                    toolId = tool.Id,
                    arguments = arguments ?? string.Empty
                },
                CancellationToken.None);

            if (!reply.Ok)
            {
                active.StartCompleted.TrySetResult(false);
                _inlineRuns.TryRemove(runId, out _);
                string errCode = reply.Error?.Code ?? "run_failed";
                string errMsg = reply.Error?.Message ?? "Failed to start CLI run.";
                bool isTimeout = string.Equals(errCode, "timeout", StringComparison.OrdinalIgnoreCase);
                bool isDisconnected = string.Equals(errCode, "disconnected", StringComparison.OrdinalIgnoreCase);
                var failState = (isDisconnected || isTimeout)
                    ? InlineRunState.OutcomeUnknown
                    : InlineRunState.Failed;
                if (active.TrySetTerminalState(failState))
                {
                    InlineRunStateChanged?.Invoke(runId, failState);
                }
                if (isTimeout)
                {
                    _ = SendBestEffortRunCancelAsync(runId);
                }
                var failResult = new InlineRunResult(
                    -1,
                    TimedOut: false,
                    Cancelled: false,
                    DurationMs: 0,
                    failState,
                    ErrorMessage: errMsg,
                    ErrorCode: errCode);
                active.Completion.TrySetResult(failResult);
                return failResult;
            }

            tool.LastLaunchedAt = DateTimeOffset.Now;
            if (active.TryTransition(InlineRunState.Starting, InlineRunState.Running))
            {
                InlineRunStateChanged?.Invoke(runId, InlineRunState.Running);
            }
            active.StartCompleted.TrySetResult(true);

            return await active.Completion.Task;
        }
        catch (Exception ex)
        {
            active.StartCompleted.TrySetResult(false);
            _inlineRuns.TryRemove(runId, out _);
            if (active.TrySetTerminalState(InlineRunState.Failed))
            {
                InlineRunStateChanged?.Invoke(runId, InlineRunState.Failed);
            }
            var errResult = new InlineRunResult(-1, TimedOut: false, Cancelled: false, DurationMs: 0, InlineRunState.Failed, ErrorMessage: ex.Message, ErrorCode: "io_error");
            active.Completion.TrySetResult(errResult);
            return errResult;
        }
    }

    private async Task CancelAndCompleteRunAsync(string runId, ActiveInlineRun active)
    {
        if (active.TryCancelBeforeStart())
        {
            active.StartCompleted.TrySetResult(false);
            _inlineRuns.TryRemove(runId, out _);
            if (active.TrySetTerminalState(InlineRunState.Cancelled))
            {
                InlineRunStateChanged?.Invoke(runId, InlineRunState.Cancelled);
            }
            active.Completion.TrySetResult(new InlineRunResult(-1, TimedOut: false, Cancelled: true, DurationMs: 0, InlineRunState.Cancelled));
            return;
        }

        if (!active.TryBeginCancelling())
        {
            return;
        }
        InlineRunStateChanged?.Invoke(runId, InlineRunState.Cancelling);

        string? cancelError = null;
        try
        {
            bool started = await active.StartCompleted.Task;
            if (!started)
            {
                return;
            }

            var reply = await _runner.SendRequestAsync("run.cancel", new { runId }, CancellationToken.None);
            if (!reply.Ok)
            {
                cancelError = reply.Error?.Message ?? "Failed to cancel running process.";
                App.LogUiError($"run.cancel failed for '{runId}' ({reply.Error?.Code}): {cancelError}");
            }
        }
        catch (Exception ex)
        {
            cancelError = ex.Message;
            App.LogUiError($"run.cancel exception for '{runId}': {ex.Message}");
        }

        var completed = await Task.WhenAny(active.Completion.Task, Task.Delay(CancelExitGrace));
        if (completed != active.Completion.Task)
        {
            _inlineRuns.TryRemove(runId, out _);
            if (active.TrySetTerminalState(InlineRunState.CancelUnconfirmed))
            {
                InlineRunStateChanged?.Invoke(runId, InlineRunState.CancelUnconfirmed);
            }
            active.Completion.TrySetResult(new InlineRunResult(
                -1,
                TimedOut: false,
                Cancelled: false,
                DurationMs: 0,
                InlineRunState.CancelUnconfirmed,
                ErrorMessage: cancelError ?? "Cancel requested, but Runner did not confirm process exit within grace period.",
                ErrorCode: "cancel_unconfirmed"));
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

    public async Task<LaunchResult> StartAcquireAsync(string edition, bool upgrade, string? initialStatusLine = null)
    {
        if (_isAcquireActive)
        {
            return new LaunchResult(false, "A Sysinternals installation or update is already in progress.", "busy");
        }

        _acquireLog.Clear();
        if (!string.IsNullOrWhiteSpace(initialStatusLine))
        {
            _acquireLog.AppendLine(initialStatusLine);
        }
        SetAcquireActiveState(true);
        AcquireLogChanged?.Invoke(_acquireLog.ToString());

        var reply = await _runner.StartAcquireAsync(edition, upgrade);
        if (reply.Ok)
        {
            return new LaunchResult(true, "Started official Sysinternals WinGet operation.");
        }

        string code = reply.Error?.Code ?? "acquire_failed";
        string msg = reply.Error?.Message ?? "Failed to start WinGet acquisition.";
        if (!string.Equals(code, "busy", StringComparison.OrdinalIgnoreCase))
        {
            SetAcquireActiveState(false);
        }
        AppendAcquireLogText(msg + Environment.NewLine);
        return new LaunchResult(false, msg, code);
    }

    public async Task CancelAcquireAsync()
    {
        try
        {
            var reply = await _runner.CancelAcquireAsync();
            if (!reply.Ok)
            {
                App.LogUiError($"acquire.cancel failed ({reply.Error?.Code}): {reply.Error?.Message}");
            }
        }
        catch (Exception ex)
        {
            App.LogUiError($"acquire.cancel exception: {ex.Message}");
        }
    }

    private void SetAcquireActiveState(bool active)
    {
        if (_isAcquireActive == active) return;
        _isAcquireActive = active;
        AcquireStateChanged?.Invoke(active);
    }

    private void HandleAcquireOutput(RunnerAcquireOutputEvent ev)
    {
        AppendAcquireLogText(ev.Text);
        AcquireOutput?.Invoke(ev);
    }

    private void HandleAcquireExit(RunnerAcquireExitEvent ev)
    {
        SetAcquireActiveState(false);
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
        AcquireLogChanged?.Invoke(_acquireLog.ToString());
    }

    private void HandleRunOutput(RunnerRunOutputEvent ev)
    {
        if (!_inlineRuns.TryGetValue(ev.RunId, out var active)) return;
        if (ev.Seq == 0) return;

        if (ev.Seq == active.NextExpectedSeq)
        {
            active.OnChunk(ev.Stream, ev.Text);
            active.NextExpectedSeq++;
            FlushBufferedChunks(active);
        }
        else if (ev.Seq > active.NextExpectedSeq)
        {
            active.ReorderBuffer[ev.Seq] = (ev.Stream, ev.Text);
            if (active.ReorderBuffer.Count >= MaxReorderBufferEntries)
            {
                foreach (var kv in active.ReorderBuffer)
                {
                    active.OnChunk(kv.Value.Stream, kv.Value.Text);
                    active.NextExpectedSeq = kv.Key + 1;
                }
                active.ReorderBuffer.Clear();
            }
        }
    }

    private void HandleRunExit(RunnerRunExitEvent ev)
    {
        if (!_inlineRuns.TryRemove(ev.RunId, out var active)) return;

        foreach (var kv in active.ReorderBuffer)
        {
            active.OnChunk(kv.Value.Stream, kv.Value.Text);
        }
        active.ReorderBuffer.Clear();

        var finalState = ev.TimedOut ? InlineRunState.TimedOut
            : ev.Cancelled ? InlineRunState.Cancelled
            : InlineRunState.Completed;
        if (active.TrySetTerminalState(finalState))
        {
            InlineRunStateChanged?.Invoke(ev.RunId, finalState);
        }

        active.Completion.TrySetResult(new InlineRunResult(
            ev.ExitCode,
            ev.TimedOut,
            ev.Cancelled,
            ev.DurationMs,
            finalState));
    }

    private static void FlushBufferedChunks(ActiveInlineRun active)
    {
        while (active.ReorderBuffer.TryGetValue(active.NextExpectedSeq, out var next))
        {
            active.ReorderBuffer.Remove(active.NextExpectedSeq);
            active.OnChunk(next.Stream, next.Text);
            active.NextExpectedSeq++;
        }
    }

    private void FailAllActiveRunsOnPermanentLoss()
        => FailRunsUpToEpochOnDisconnect(long.MaxValue);

    private void FailRunsUpToEpochOnDisconnect(long maxDisconnectedEpoch)
    {
        if (maxDisconnectedEpoch < 0) return;
        foreach (var kv in _inlineRuns)
        {
            if (kv.Value.ConnectionEpoch > maxDisconnectedEpoch)
            {
                continue;
            }
            if (_inlineRuns.TryRemove(kv.Key, out var active))
            {
                active.StartCompleted.TrySetResult(false);
                if (active.TrySetTerminalState(InlineRunState.OutcomeUnknown))
                {
                    InlineRunStateChanged?.Invoke(kv.Key, InlineRunState.OutcomeUnknown);
                }
                active.Completion.TrySetResult(new InlineRunResult(
                    -1,
                    TimedOut: false,
                    Cancelled: false,
                    DurationMs: 0,
                    InlineRunState.OutcomeUnknown,
                    ErrorMessage: "Runner disconnected; process exit status is unknown.",
                    ErrorCode: "disconnected"));
            }
        }
    }
}
