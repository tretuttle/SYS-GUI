using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;

namespace SysinternalsHub.Services;

public enum ProcessInspectorState
{
    Closed,
    Loading,
    Ready,
    AccessDenied,
    Exited,
    MissingTool,
    Error
}

public enum ProcessInspectorTab
{
    Signature,
    Dlls,
    Handles
}

public enum ProcessInspectorTabState
{
    Idle,
    Loading,
    Ready,
    TruncatedReady,
    AccessDenied,
    Exited,
    MissingTool,
    Error
}

public sealed class ProcessInspectorService : IDisposable
{
    public const int DefaultMaxHandleRows = 4000;

    private readonly RunnerClient _runner;
    private readonly SysinternalsMonitorStore _monitorStore;
    private readonly int _uiPid;

    private ulong _sessionCounter;
    private CancellationTokenSource? _sessionCts;
    private long _sessionEpoch;
    private bool _sawLiveRowInStore;
    private bool _unloaded;
    private bool _disposed;

    public ProcessInspectorState State { get; private set; } = ProcessInspectorState.Closed;
    public ulong CurrentSessionId { get; private set; }
    public int? TargetPid { get; private set; }
    public uint? TargetGeneration { get; private set; }
    public string TargetProcessName { get; private set; } = string.Empty;
    public bool IsProtectedProcess { get; private set; }
    public bool IsKillInFlight { get; private set; }

    public bool CanKill =>
        State == ProcessInspectorState.Ready
        && !IsProtectedProcess
        && !IsKillInFlight
        && TargetPid is int pid
        && !IsProtectedPid(pid);

    public string? StatusMessage { get; private set; }
    public string? ErrorCode { get; private set; }

    public string? ImagePath { get; private set; }
    public string? CommandLine { get; private set; }
    public RunnerInspectSignatureDto? Signature { get; private set; }
    public RunnerInspectCliCommandsDto? CliCommands { get; private set; }

    public ProcessInspectorTabState SignatureState { get; private set; } = ProcessInspectorTabState.Idle;
    public ProcessInspectorTabState DllsState { get; private set; } = ProcessInspectorTabState.Idle;
    public ProcessInspectorTabState HandlesState { get; private set; } = ProcessInspectorTabState.Idle;

    public string? DllsStatusMessage { get; private set; }
    public string? DllsErrorCode { get; private set; }
    public int DllsTotalCount { get; private set; }
    public ObservableCollection<RunnerInspectDllRowDto> Dlls { get; } = new();

    public string? HandlesStatusMessage { get; private set; }
    public string? HandlesErrorCode { get; private set; }
    public int HandlesTotalCount { get; private set; }
    public int HandlesReturnedCount { get; private set; }
    public bool HandlesTruncated { get; private set; }
    public IReadOnlyDictionary<string, int> HandleTypeCounts { get; private set; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public ObservableCollection<RunnerInspectHandleRowDto> Handles { get; } = new();

    public LiveProcessRow? LiveRow =>
        TargetPid is int pid && TargetGeneration is uint gen
            ? _monitorStore.FindProcess(pid, gen)
            : null;

    public event EventHandler? StateChanged;

    public ProcessInspectorService(
        RunnerClient runner,
        SysinternalsMonitorStore monitorStore,
        int? uiPidOverride = null)
    {
        _runner = runner;
        _monitorStore = monitorStore;
        _uiPid = uiPidOverride ?? Environment.ProcessId;

        _monitorStore.TelemetryUpdated += HandleTelemetryUpdated;
        _runner.DisconnectedWithEpoch += HandleRunnerDisconnected;
        _runner.ConnectionLostPermanently += HandlePermanentDisconnect;
    }

    public ProcessInspectorTabState GetTabState(ProcessInspectorTab tab) => tab switch
    {
        ProcessInspectorTab.Signature => SignatureState,
        ProcessInspectorTab.Dlls => DllsState,
        ProcessInspectorTab.Handles => HandlesState,
        _ => ProcessInspectorTabState.Idle
    };

    public bool IsProtectedPid(int pid)
        => pid <= 0
        || pid == 4
        || (uint)pid == _runner.RunnerPid
        || pid == _uiPid;

    public void OnHostLoaded()
    {
        if (_disposed) return;
        _unloaded = false;
    }

    public void OnHostUnloaded()
    {
        if (_disposed) return;
        CancelCurrentSessionAndReset(markUnloaded: true);
    }

    public void Close()
    {
        if (_disposed) return;
        CancelCurrentSessionAndReset(markUnloaded: false);
    }

    public Task InspectAsync(LiveProcessRow row, CancellationToken ct = default)
        => InspectAsync(row.Pid, row.Generation, row.Name, ct);

    public async Task InspectAsync(int pid, uint generation, string processName, CancellationToken ct = default)
    {
        if (_disposed) return;

        _unloaded = false;

        ulong previousSessionId = State != ProcessInspectorState.Closed ? CurrentSessionId : 0;
        CancelAndDisposeSessionCts();
        if (previousSessionId > 0)
        {
            _ = CancelSessionOnRunnerAsync(previousSessionId);
        }

        ulong sessionId = ++_sessionCounter;
        CurrentSessionId = sessionId;
        _sessionEpoch = _runner.ConnectionEpoch;

        TargetPid = pid;
        TargetGeneration = generation;
        TargetProcessName = processName ?? string.Empty;
        IsProtectedProcess = IsProtectedPid(pid);
        IsKillInFlight = false;
        _sawLiveRowInStore = _monitorStore.FindProcess(pid, generation) is not null;

        ClearInspectPayload();

        if (pid <= 0)
        {
            State = ProcessInspectorState.Error;
            SignatureState = ProcessInspectorTabState.Error;
            ErrorCode = "invalid_pid";
            StatusMessage = "System Idle Process (PID 0) cannot be inspected.";
            NotifyStateChanged();
            return;
        }

        State = ProcessInspectorState.Loading;
        SignatureState = ProcessInspectorTabState.Loading;
        DllsState = ProcessInspectorTabState.Idle;
        HandlesState = ProcessInspectorTabState.Idle;
        StatusMessage = null;
        ErrorCode = null;

        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sessionCts = sessionCts;
        NotifyStateChanged();

        RunnerReply reply;
        try
        {
            reply = await _runner.InspectProcessAsync(
                sessionId,
                (uint)pid,
                generation,
                new[] { "overview", "signature" },
                DefaultMaxHandleRows,
                sessionCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!IsSessionAcceptingReplies(sessionId, pid, generation)) return;
            State = ProcessInspectorState.Error;
            SignatureState = ProcessInspectorTabState.Error;
            ErrorCode = "io_error";
            StatusMessage = ex.Message;
            NotifyStateChanged();
            return;
        }

        if (!IsSessionAcceptingReplies(sessionId, pid, generation))
        {
            return;
        }

        if (!reply.Ok)
        {
            string code = reply.Error?.Code ?? "error";
            if (string.Equals(code, "session_cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var mappedState = MapShellErrorCode(code);
            string msg = reply.Error?.Message ?? "Failed to inspect process.";
            if (mappedState == ProcessInspectorState.Exited)
            {
                EnterExited(code, msg);
            }
            else
            {
                State = mappedState;
                SignatureState = MapTabErrorCode(code);
                ErrorCode = code;
                StatusMessage = msg;
            }
            NotifyStateChanged();
            return;
        }

        var data = reply.DeserializeData<RunnerMonitorInspectReply>();
        if (data is null
            || data.SessionId != sessionId
            || data.Pid != (uint)pid
            || data.Gen != generation)
        {
            return;
        }

        ApplyCommonReplyMetadata(pid, data);

        string procState = (data.ProcessState ?? string.Empty).ToLowerInvariant();
        if (procState == "exited")
        {
            EnterExited("process_exited", "This process has exited.");
            NotifyStateChanged();
            return;
        }

        if (procState == "access_denied")
        {
            State = ProcessInspectorState.AccessDenied;
            SignatureState = ProcessInspectorTabState.AccessDenied;
            ErrorCode = "access_denied";
            StatusMessage = "Access denied. Run SysHub elevated to inspect this process.";
            NotifyStateChanged();
            return;
        }

        State = ProcessInspectorState.Ready;
        ErrorCode = null;
        StatusMessage = null;

        if (data.Signature is not null)
        {
            Signature = data.Signature;
            SignatureState = MapFacetStatus(data.Signature.Status, data.Signature.ErrorCode);
        }
        else
        {
            SignatureState = ProcessInspectorTabState.Idle;
        }

        NotifyStateChanged();
    }

    public async Task EnsureTabLoadedAsync(
        ProcessInspectorTab tab,
        bool forceRefresh = false,
        int maxHandleRows = DefaultMaxHandleRows,
        CancellationToken ct = default)
    {
        if (_disposed || _unloaded || State != ProcessInspectorState.Ready || IsKillInFlight)
        {
            return;
        }

        if (TargetPid is not int pid || TargetGeneration is not uint generation || pid <= 0)
        {
            return;
        }

        var currentTabState = GetTabState(tab);
        if (!forceRefresh && currentTabState is ProcessInspectorTabState.Loading
            or ProcessInspectorTabState.Ready
            or ProcessInspectorTabState.TruncatedReady)
        {
            return;
        }

        ulong sessionId = CurrentSessionId;
        var baseToken = _sessionCts?.Token ?? CancellationToken.None;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(baseToken, ct);

        string facet = tab switch
        {
            ProcessInspectorTab.Signature => "signature",
            ProcessInspectorTab.Dlls => "dlls",
            ProcessInspectorTab.Handles => "handles",
            _ => "signature"
        };

        SetTabState(tab, ProcessInspectorTabState.Loading, errorCode: null, statusMessage: null);
        NotifyStateChanged();

        int clampedMaxHandles = Math.Clamp(maxHandleRows, 1, DefaultMaxHandleRows);

        RunnerReply reply;
        try
        {
            reply = await _runner.InspectProcessAsync(
                sessionId,
                (uint)pid,
                generation,
                new[] { facet },
                clampedMaxHandles,
                linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!IsSessionAcceptingReplies(sessionId, pid, generation)) return;
            SetTabState(tab, ProcessInspectorTabState.Error, "io_error", ex.Message);
            NotifyStateChanged();
            return;
        }

        if (!IsSessionAcceptingReplies(sessionId, pid, generation))
        {
            return;
        }

        if (!reply.Ok)
        {
            string code = reply.Error?.Code ?? "error";
            if (string.Equals(code, "session_cancelled", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (string.Equals(code, "process_exited", StringComparison.OrdinalIgnoreCase))
            {
                string exitedMsg = reply.Error?.Message ?? "This process has exited.";
                SetTabState(tab, ProcessInspectorTabState.Exited, code, exitedMsg);
                EnterExited(code, exitedMsg);
            }
            else
            {
                SetTabState(tab, MapTabErrorCode(code), code, reply.Error?.Message ?? $"Failed to load {facet}.");
            }
            NotifyStateChanged();
            return;
        }

        var data = reply.DeserializeData<RunnerMonitorInspectReply>();
        if (data is null
            || data.SessionId != sessionId
            || data.Pid != (uint)pid
            || data.Gen != generation)
        {
            return;
        }

        ApplyCommonReplyMetadata(pid, data);

        if (string.Equals(data.ProcessState, "exited", StringComparison.OrdinalIgnoreCase))
        {
            SetTabState(tab, ProcessInspectorTabState.Exited, "process_exited", "This process has exited.");
            EnterExited("process_exited", "This process has exited.");
            NotifyStateChanged();
            return;
        }

        switch (tab)
        {
            case ProcessInspectorTab.Signature:
                Signature = data.Signature;
                if (data.Signature is not null)
                {
                    SignatureState = MapFacetStatus(data.Signature.Status, data.Signature.ErrorCode);
                }
                else
                {
                    SignatureState = ProcessInspectorTabState.Error;
                }
                break;

            case ProcessInspectorTab.Dlls:
                ApplyDllsFacet(data.Dlls);
                break;

            case ProcessInspectorTab.Handles:
                ApplyHandlesFacet(data.Handles);
                break;
        }

        NotifyStateChanged();
    }

    public async Task<LaunchResult> KillTargetAsync(bool killTree, bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed)
        {
            return new LaunchResult(false, "Explicit confirmation is required before terminating a process.", "bad_request");
        }

        if (_disposed || _unloaded || State != ProcessInspectorState.Ready
            || TargetPid is not int pid || TargetGeneration is not uint generation)
        {
            return new LaunchResult(false, "Process is not currently in a killable state.", "invalid_state");
        }

        if (IsProtectedProcess || IsProtectedPid(pid))
        {
            return new LaunchResult(false, $"PID {pid} is protected and cannot be terminated.", "protected_pid");
        }

        if (IsKillInFlight)
        {
            return new LaunchResult(false, "A process termination request is already in progress.", "busy");
        }

        ulong sessionId = CurrentSessionId;
        var baseToken = _sessionCts?.Token ?? CancellationToken.None;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(baseToken, ct);

        IsKillInFlight = true;
        NotifyStateChanged();

        RunnerReply reply;
        try
        {
            reply = await _runner.KillProcessAsync((uint)pid, killTree, confirmed: true, linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            if (IsSessionStillCurrent(sessionId, pid, generation))
            {
                IsKillInFlight = false;
                NotifyStateChanged();
            }
            return new LaunchResult(false, "Termination request cancelled.", "session_cancelled");
        }
        catch (Exception ex)
        {
            if (IsSessionStillCurrent(sessionId, pid, generation))
            {
                IsKillInFlight = false;
                if (State != ProcessInspectorState.Exited)
                {
                    State = ProcessInspectorState.Error;
                    ErrorCode = "io_error";
                    StatusMessage = ex.Message;
                }
                NotifyStateChanged();
            }
            return new LaunchResult(false, ex.Message, "io_error");
        }

        if (!IsSessionStillCurrent(sessionId, pid, generation))
        {
            return new LaunchResult(false, "Inspector session closed before termination completed.", "session_cancelled");
        }

        IsKillInFlight = false;

        if (reply.Ok)
        {
            var killData = reply.DeserializeData<RunnerMonitorKillReply>();
            string killMsg = killData?.Message ?? (killTree
                ? $"Terminated process tree for PID {pid}."
                : $"Terminated PID {pid}.");
            EnterExited(null, killMsg);
            NotifyStateChanged();
            return new LaunchResult(true, killMsg);
        }

        string code = reply.Error?.Code ?? "kill_failed";
        string msg = reply.Error?.Message ?? $"Failed to terminate PID {pid}.";

        if (string.Equals(code, "protected_pid", StringComparison.OrdinalIgnoreCase))
        {
            IsProtectedProcess = true;
        }

        if (State != ProcessInspectorState.Exited)
        {
            var mappedState = MapShellErrorCode(code);
            if (mappedState == ProcessInspectorState.Exited)
            {
                EnterExited(code, msg);
            }
            else
            {
                State = mappedState;
                ErrorCode = code;
                StatusMessage = msg;
            }
        }
        NotifyStateChanged();
        return new LaunchResult(false, msg, code);
    }

    private void ApplyCommonReplyMetadata(int pid, RunnerMonitorInspectReply data)
    {
        IsProtectedProcess = IsProtectedPid(pid)
            || data.IsProtected
            || data.Overview?.IsProtected == true;

        string? nextImage = data.ImagePath ?? data.Overview?.ImagePath;
        if (!string.IsNullOrWhiteSpace(nextImage))
        {
            ImagePath = nextImage;
        }

        string? nextCmd = data.Overview?.CommandLine ?? data.Dlls?.CommandLine;
        if (!string.IsNullOrWhiteSpace(nextCmd))
        {
            CommandLine = nextCmd;
        }

        if (data.CliCommands is not null)
        {
            CliCommands = data.CliCommands;
        }
    }

    private void ApplyDllsFacet(RunnerInspectDllsDto? dlls)
    {
        Dlls.Clear();
        if (dlls is null)
        {
            DllsTotalCount = 0;
            DllsState = ProcessInspectorTabState.Error;
            DllsErrorCode = "parse_error";
            DllsStatusMessage = "Runner returned no DLL data.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(dlls.CommandLine))
        {
            CommandLine = dlls.CommandLine;
        }

        DllsTotalCount = dlls.TotalCount;
        DllsErrorCode = dlls.ErrorCode;
        DllsStatusMessage = dlls.ErrorMessage;
        DllsState = MapFacetStatus(dlls.Status, dlls.ErrorCode);

        if (dlls.Rows is not null)
        {
            foreach (var row in dlls.Rows)
            {
                Dlls.Add(row);
            }
        }

        if (DllsState == ProcessInspectorTabState.Exited)
        {
            EnterExited("process_exited", "This process has exited.");
        }
    }

    private void ApplyHandlesFacet(RunnerInspectHandlesDto? handles)
    {
        Handles.Clear();
        if (handles is null)
        {
            HandlesTotalCount = 0;
            HandlesReturnedCount = 0;
            HandlesTruncated = false;
            HandleTypeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            HandlesState = ProcessInspectorTabState.Error;
            HandlesErrorCode = "parse_error";
            HandlesStatusMessage = "Runner returned no handle data.";
            return;
        }

        HandlesTotalCount = handles.TotalCount;
        HandlesReturnedCount = handles.ReturnedCount;
        HandlesTruncated = handles.Truncated;
        HandleTypeCounts = handles.TypeCounts ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        HandlesErrorCode = handles.ErrorCode;
        HandlesStatusMessage = handles.ErrorMessage;
        HandlesState = MapFacetStatus(handles.Status, handles.ErrorCode);
        if (handles.Truncated && HandlesState == ProcessInspectorTabState.Ready)
        {
            HandlesState = ProcessInspectorTabState.TruncatedReady;
        }

        if (handles.Rows is not null)
        {
            foreach (var row in handles.Rows)
            {
                Handles.Add(row);
            }
        }

        if (HandlesState == ProcessInspectorTabState.Exited)
        {
            EnterExited("process_exited", "This process has exited.");
        }
    }

    private void HandleTelemetryUpdated(object? sender, EventArgs e)
    {
        if (_disposed || _unloaded || State is ProcessInspectorState.Closed or ProcessInspectorState.Exited)
        {
            return;
        }

        if (TargetPid is not int pid || TargetGeneration is not uint generation)
        {
            return;
        }

        bool present = _monitorStore.FindProcess(pid, generation) is not null;
        if (present)
        {
            _sawLiveRowInStore = true;
            return;
        }

        if (_sawLiveRowInStore && State == ProcessInspectorState.Ready && !IsKillInFlight)
        {
            EnterExited("process_exited", "This process has exited.");
            NotifyStateChanged();
        }
    }

    private void EnterExited(string? errorCode, string statusMessage)
    {
        State = ProcessInspectorState.Exited;
        ErrorCode = errorCode;
        StatusMessage = statusMessage;
        if (SignatureState == ProcessInspectorTabState.Loading)
        {
            SignatureState = ProcessInspectorTabState.Exited;
        }
        if (DllsState == ProcessInspectorTabState.Loading)
        {
            DllsState = ProcessInspectorTabState.Exited;
            DllsErrorCode = errorCode ?? "process_exited";
            DllsStatusMessage = statusMessage;
        }
        if (HandlesState == ProcessInspectorTabState.Loading)
        {
            HandlesState = ProcessInspectorTabState.Exited;
            HandlesErrorCode = errorCode ?? "process_exited";
            HandlesStatusMessage = statusMessage;
        }
    }

    private void HandlePermanentDisconnect()
        => HandleRunnerDisconnected(long.MaxValue);

    private void HandleRunnerDisconnected(long disconnectedEpoch)
    {
        if (_disposed || _unloaded || State == ProcessInspectorState.Closed)
        {
            return;
        }
        if (disconnectedEpoch < _sessionEpoch)
        {
            return;
        }

        bool changed = false;
        CancelAndDisposeSessionCts();

        if (IsKillInFlight)
        {
            IsKillInFlight = false;
            if (State != ProcessInspectorState.Exited)
            {
                State = ProcessInspectorState.Error;
                ErrorCode = "disconnected";
                StatusMessage = "Disconnected from SysHub Runner while terminating process.";
            }
            changed = true;
        }
        else if (State == ProcessInspectorState.Loading)
        {
            State = ProcessInspectorState.Error;
            SignatureState = ProcessInspectorTabState.Error;
            ErrorCode = "disconnected";
            StatusMessage = "Disconnected from SysHub Runner.";
            changed = true;
        }

        if (DllsState == ProcessInspectorTabState.Loading)
        {
            DllsState = State == ProcessInspectorState.Exited
                ? ProcessInspectorTabState.Exited
                : ProcessInspectorTabState.Error;
            DllsErrorCode = State == ProcessInspectorState.Exited ? "process_exited" : "disconnected";
            DllsStatusMessage = State == ProcessInspectorState.Exited
                ? "This process has exited."
                : "Disconnected from SysHub Runner.";
            changed = true;
        }

        if (HandlesState == ProcessInspectorTabState.Loading)
        {
            HandlesState = State == ProcessInspectorState.Exited
                ? ProcessInspectorTabState.Exited
                : ProcessInspectorTabState.Error;
            HandlesErrorCode = State == ProcessInspectorState.Exited ? "process_exited" : "disconnected";
            HandlesStatusMessage = State == ProcessInspectorState.Exited
                ? "This process has exited."
                : "Disconnected from SysHub Runner.";
            changed = true;
        }

        if (changed)
        {
            NotifyStateChanged();
        }
    }

    private void CancelCurrentSessionAndReset(bool markUnloaded)
    {
        ulong prevSessionId = State != ProcessInspectorState.Closed ? CurrentSessionId : 0;
        if (markUnloaded)
        {
            _unloaded = true;
        }

        CurrentSessionId = ++_sessionCounter;
        CancelAndDisposeSessionCts();

        bool wasOpen = State != ProcessInspectorState.Closed || TargetPid is not null;

        State = ProcessInspectorState.Closed;
        TargetPid = null;
        TargetGeneration = null;
        TargetProcessName = string.Empty;
        IsProtectedProcess = false;
        IsKillInFlight = false;
        _sawLiveRowInStore = false;
        StatusMessage = null;
        ErrorCode = null;
        ClearInspectPayload();

        if (prevSessionId > 0)
        {
            _ = CancelSessionOnRunnerAsync(prevSessionId);
        }

        if (wasOpen)
        {
            NotifyStateChanged();
        }
    }

    private void ClearInspectPayload()
    {
        ImagePath = null;
        CommandLine = null;
        Signature = null;
        CliCommands = null;
        SignatureState = ProcessInspectorTabState.Idle;
        DllsState = ProcessInspectorTabState.Idle;
        HandlesState = ProcessInspectorTabState.Idle;
        DllsStatusMessage = null;
        DllsErrorCode = null;
        DllsTotalCount = 0;
        Dlls.Clear();
        HandlesStatusMessage = null;
        HandlesErrorCode = null;
        HandlesTotalCount = 0;
        HandlesReturnedCount = 0;
        HandlesTruncated = false;
        HandleTypeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Handles.Clear();
    }

    private bool IsSessionStillCurrent(ulong sessionId, int pid, uint generation)
        => !_disposed
        && !_unloaded
        && State != ProcessInspectorState.Closed
        && CurrentSessionId == sessionId
        && TargetPid == pid
        && TargetGeneration == generation;

    private bool IsSessionAcceptingReplies(ulong sessionId, int pid, uint generation)
        => IsSessionStillCurrent(sessionId, pid, generation)
        && State != ProcessInspectorState.Exited;

    private void SetTabState(ProcessInspectorTab tab, ProcessInspectorTabState state, string? errorCode, string? statusMessage)
    {
        switch (tab)
        {
            case ProcessInspectorTab.Signature:
                SignatureState = state;
                break;
            case ProcessInspectorTab.Dlls:
                DllsState = state;
                DllsErrorCode = errorCode;
                DllsStatusMessage = statusMessage;
                break;
            case ProcessInspectorTab.Handles:
                HandlesState = state;
                HandlesErrorCode = errorCode;
                HandlesStatusMessage = statusMessage;
                break;
        }
    }

    private async Task CancelSessionOnRunnerAsync(ulong sessionId)
    {
        try
        {
            await _runner.CancelInspectProcessAsync(sessionId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            App.LogUiError($"monitor.inspect.cancel failed for session {sessionId}: {ex.Message}");
        }
    }

    private void CancelAndDisposeSessionCts()
    {
        var old = _sessionCts;
        _sessionCts = null;
        if (old is not null)
        {
            try { old.Cancel(); } catch { }
            try { old.Dispose(); } catch { }
        }
    }

    private static ProcessInspectorState MapShellErrorCode(string? code) => (code ?? string.Empty).ToLowerInvariant() switch
    {
        "process_exited" or "exited" => ProcessInspectorState.Exited,
        "access_denied" => ProcessInspectorState.AccessDenied,
        "missing_tool" or "eula_required" => ProcessInspectorState.MissingTool,
        _ => ProcessInspectorState.Error
    };

    private static ProcessInspectorTabState MapTabErrorCode(string? code) => (code ?? string.Empty).ToLowerInvariant() switch
    {
        "process_exited" or "exited" => ProcessInspectorTabState.Exited,
        "access_denied" => ProcessInspectorTabState.AccessDenied,
        "missing_tool" or "eula_required" => ProcessInspectorTabState.MissingTool,
        _ => ProcessInspectorTabState.Error
    };

    private static ProcessInspectorTabState MapFacetStatus(string? status, string? errorCode)
    {
        string normalized = (status ?? string.Empty).ToLowerInvariant();
        return normalized switch
        {
            "ready" => ProcessInspectorTabState.Ready,
            "truncated_ready" => ProcessInspectorTabState.TruncatedReady,
            "access_denied" => ProcessInspectorTabState.AccessDenied,
            "exited" or "process_exited" => ProcessInspectorTabState.Exited,
            "missing_tool" or "eula_required" => ProcessInspectorTabState.MissingTool,
            "timeout" or "parse_error" or "error" => ProcessInspectorTabState.Error,
            _ => !string.IsNullOrEmpty(errorCode) ? MapTabErrorCode(errorCode) : ProcessInspectorTabState.Error
        };
    }

    private void NotifyStateChanged()
        => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _monitorStore.TelemetryUpdated -= HandleTelemetryUpdated;
        _runner.DisconnectedWithEpoch -= HandleRunnerDisconnected;
        _runner.ConnectionLostPermanently -= HandlePermanentDisconnect;
        CancelAndDisposeSessionCts();
    }
}
