using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.Win32.SafeHandles;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public enum RunnerConnectionState
{
    Disconnected,
    InitialConnecting,
    Connected,
    Reconnecting,
    Terminated
}

public sealed class FatalHandshakeException : Exception
{
    public FatalHandshakeException(string message) : base(message) { }
}

internal readonly record struct MonitorSubscriptionSnapshot(string? Section, bool Paused, bool HasSubscription);

public sealed class RunnerClient : IDisposable
{
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const uint STILL_ACTIVE = 259;
    private const int MaxConsecutiveParseFailures = 5;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShellExecRequestTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan InspectRequestTimeout = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan KillRequestTimeout = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan KillCheckRequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LifecycleRequestTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly int[] InitialConnectBackoffMs = { 150, 300, 500 };
    private static readonly int[] ReconnectBackoffMs = { 250, 500, 1000, 2000 };

    // JsonDocument counts depth from the envelope, one level above the data, and stops at 64.
    private static readonly JsonSerializerOptions MonitorDataJsonOptions = new(RunnerProtocol.JsonOptions) { MaxDepth = 63 };

    private sealed class PendingHello
    {
        private long _requestId;

        public long PipeId { get; }
        public bool IsReconnect { get; }
        public TaskCompletionSource<bool>? InitialApplied { get; }

        public PendingHello(long pipeId, bool isReconnect)
        {
            PipeId = pipeId;
            IsReconnect = isReconnect;
            InitialApplied = isReconnect
                ? null
                : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Arm(long requestId) => Volatile.Write(ref _requestId, requestId);

        public bool TryConsume(long requestId, long pipeId)
            => pipeId == PipeId
            && requestId != 0
            && Interlocked.CompareExchange(ref _requestId, 0, requestId) == requestId;

        public void Cancel()
        {
            Volatile.Write(ref _requestId, 0);
            InitialApplied?.TrySetResult(false);
        }
    }

    private sealed class MonitorSubscriptionTracker
    {
        private readonly object _lock = new();
        private long _seq;
        private long _lastConfirmedSeq;
        private string? _section;
        private bool _paused;
        private bool _hasSubscription;
        private bool _lastReconnectReplayed;

        public bool LastReconnectReplayed => Volatile.Read(ref _lastReconnectReplayed);

        public long NextSequence() => Interlocked.Increment(ref _seq);

        public void Confirm(long seq, string? section, bool paused)
        {
            bool hasSub = !string.IsNullOrEmpty(section)
                && !section.Equals("none", StringComparison.OrdinalIgnoreCase);
            lock (_lock)
            {
                if (seq >= _lastConfirmedSeq)
                {
                    _lastConfirmedSeq = seq;
                    _section = hasSub ? section : null;
                    _paused = hasSub && paused;
                    _hasSubscription = hasSub;
                }
            }
        }

        public MonitorSubscriptionSnapshot GetConfirmed()
        {
            lock (_lock)
            {
                return new MonitorSubscriptionSnapshot(_section, _paused, _hasSubscription);
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _lastConfirmedSeq = Interlocked.Increment(ref _seq);
                _section = null;
                _paused = false;
                _hasSubscription = false;
            }
        }

        public (MonitorSubscriptionSnapshot Snapshot, long ReplaySeq) BeginReconnectReplay()
        {
            lock (_lock)
            {
                long replaySeq = _hasSubscription ? Interlocked.Increment(ref _seq) : 0;
                return (new MonitorSubscriptionSnapshot(_section, _paused, _hasSubscription), replaySeq);
            }
        }

        public void RecordReconnectReplay(bool replayed)
            => Volatile.Write(ref _lastReconnectReplayed, replayed);
    }

    private readonly string _pipeShortName;
    private readonly uint _expectedRunnerPid;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<RunnerReply>> _pending = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _stateLock = new();
    private readonly MonitorSubscriptionTracker _monitorSub = new();

    private NamedPipeClientStream? _pipe;
    private NamedPipeClientStream? _handshakePipe;
    private SafeProcessHandle? _runnerProcessHandle;
    private uint _runnerProcessHandlePid;
    private bool _runnerProcessHandleHasSynchronize;
    private DispatcherQueue? _dispatcher;
    private long _nextRequestId;
    private long _uiHwnd;
    private int _connectionState = (int)RunnerConnectionState.Disconnected;
    private bool _isDisposed;
    private long _activePipeId;
    private bool _activePipeClosed;
    private bool _reconnectNeeded;
    private bool _permanentLossNotified;
    private string? _terminalReason;
    private PendingHello? _pendingHello;

    public RunnerConnectionState ConnectionState => (RunnerConnectionState)Volatile.Read(ref _connectionState);
    public bool IsTerminated => ConnectionState == RunnerConnectionState.Terminated;
    public string? TerminalReason => Volatile.Read(ref _terminalReason);
    public long ConnectionEpoch => Volatile.Read(ref _activePipeId);
    internal bool LastReconnectReplayedMonitor => _monitorSub.LastReconnectReplayed;
    public uint RunnerPid { get; private set; }
    public bool IsElevated { get; private set; }

    public event Action<RunnerHelloReply, long>? InitialHelloReceived;
    public event Action<RunnerHelloReply>? SnapshotRehydrated;
    public event Action<RunnerHelloReply, long>? SnapshotRehydratedWithEpoch;
    public event Action<long>? ReconnectCompleted;
    public event Action<HubSettings>? SettingsChanged;
    public event Action<RunnerDiscoverySnapshot>? CatalogChanged;
    public event Action<RunnerToolLaunchedEvent>? ToolLaunched;
    public event Action<RunnerToolLaunchFailedEvent>? ToolLaunchFailed;
    public event Action<RunnerRunOutputEvent>? RunOutput;
    public event Action<RunnerRunExitEvent>? RunExit;
    public event Action<RunnerHardwareInfo>? MonitorHardware;
    public event Action<RunnerMonitorProcessesEvent>? MonitorProcesses;
    public event Action<RunnerMonitorEndpointsEvent>? MonitorEndpoints;
    public event Action<RunnerMonitorStatusEvent>? MonitorStatus;
    public event Action<RunnerAcquireOutputEvent>? AcquireOutput;
    public event Action<RunnerAcquireExitEvent>? AcquireExit;
    public event Action<RunnerUiActivateEvent>? UiActivate;
    public event Action<RunnerAppQuittingEvent>? AppQuitting;
    public event Action? Disconnected;
    public event Action<long>? DisconnectedWithEpoch;
    public event Action? ConnectionLostPermanently;

    public RunnerClient(string pipeName, uint expectedRunnerPid)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Named pipe name is required.", nameof(pipeName));
        }
        if (expectedRunnerPid == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRunnerPid), "Expected runner PID must be > 0.");
        }

        _pipeShortName = NormalizePipeShortName(pipeName);
        _expectedRunnerPid = expectedRunnerPid;
        RunnerPid = expectedRunnerPid;
        TrackRunnerProcess(expectedRunnerPid);
    }

    public void SetDispatcher(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public async Task<RunnerHelloReply> ConnectAndHelloAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(RunnerClient));
            }
            if (_connectionState != (int)RunnerConnectionState.Disconnected)
            {
                throw new InvalidOperationException(
                    $"Cannot start initial connection while RunnerClient is in state '{(RunnerConnectionState)_connectionState}'.");
            }
            SetStateLocked(RunnerConnectionState.InitialConnecting);
        }

        RunnerHelloReply? connectedHello = null;
        TaskCompletionSource<bool>? connectedInitialHelloApplied = null;
        Exception? lastEx = null;
        for (int attempt = 0; attempt <= InitialConnectBackoffMs.Length; attempt++)
        {
            if (ConnectionState != RunnerConnectionState.InitialConnecting)
            {
                throw new OperationCanceledException("RunnerClient was closed before initial connection completed.");
            }

            if (attempt > 0)
            {
                if (!IsTrackedProcessAlive(_expectedRunnerPid))
                {
                    break;
                }
                await Task.Delay(InitialConnectBackoffMs[attempt - 1], ct).ConfigureAwait(false);
                if (ConnectionState != RunnerConnectionState.InitialConnecting)
                {
                    throw new OperationCanceledException("RunnerClient was closed during initial connection retry.");
                }
            }

            NamedPipeClientStream? connectedPipe = null;
            try
            {
                var (hello, pipe, pipeId, initialHelloApplied) = await ConnectOnceAndHelloAsync(
                    ct,
                    RunnerConnectionState.InitialConnecting,
                    isReconnect: false).ConfigureAwait(false);
                connectedPipe = pipe;

                lock (_stateLock)
                {
                    // The runner can say that it quits right after its hello. The caller then exits as it does for a
                    // quit that comes later, instead of reporting a failed start.
                    bool isQuitting = _connectionState == (int)RunnerConnectionState.Terminated
                        && _terminalReason == "app_quitting"
                        && pipeId == Volatile.Read(ref _activePipeId);
                    if (_connectionState == (int)RunnerConnectionState.Terminated && !isQuitting)
                    {
                        throw new OperationCanceledException("RunnerClient was terminated during initial handshake.");
                    }
                    if (!isQuitting && (_connectionState != (int)RunnerConnectionState.InitialConnecting
                        || pipeId != Volatile.Read(ref _activePipeId)
                        || _activePipeClosed
                        || !ReferenceEquals(_handshakePipe, pipe)
                        || !pipe.IsConnected))
                    {
                        throw new IOException("Runner pipe closed immediately after initial hello.");
                    }

                    _pipe = pipe;
                    _handshakePipe = null;
                    _reconnectNeeded = false;
                    if (!isQuitting) SetStateLocked(RunnerConnectionState.Connected);
                }

                connectedHello = hello;
                connectedInitialHelloApplied = initialHelloApplied;
                break;
            }
            catch (FatalHandshakeException)
            {
                TransitionToTerminated(
                    reason: "fatal_handshake",
                    cancelLifetime: true,
                    failCode: "unauthorized",
                    failMessage: "Runner handshake rejected.");
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                TransitionToTerminated(
                    reason: "pid_mismatch",
                    cancelLifetime: true,
                    failCode: "unauthorized",
                    failMessage: "Runner pipe identity mismatch.");
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || ConnectionState == RunnerConnectionState.Terminated)
            {
                if (connectedPipe is not null) AbortPipe(connectedPipe, "initial_connect_cancelled");
                RevertInitialConnectingToDisconnected();
                throw;
            }
            catch (Exception ex)
            {
                if (connectedPipe is not null) AbortPipe(connectedPipe, "initial_connect_post_hello_drop");
                lastEx = ex;
                App.LogUiError($"Initial Runner connect attempt {attempt + 1} failed: {ex.Message}");
            }
        }

        if (connectedHello is null)
        {
            RevertInitialConnectingToDisconnected();
            throw lastEx ?? new IOException($"Could not connect to SysHub Runner PID {_expectedRunnerPid}.");
        }

        if (connectedInitialHelloApplied is not null)
        {
            try
            {
                await connectedInitialHelloApplied.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                TransitionToTerminated(
                    reason: "initial_hello_failed",
                    cancelLifetime: true,
                    failCode: "disconnected",
                    failMessage: "Initial hello subscriber failed.");
                throw;
            }
        }

        return connectedHello;
    }

    private async Task<(RunnerHelloReply Hello, NamedPipeClientStream Pipe, long PipeId, TaskCompletionSource<bool>? InitialHelloApplied)> ConnectOnceAndHelloAsync(
        CancellationToken ct,
        RunnerConnectionState expectedState,
        bool isReconnect)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            _pipeShortName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);

        long pipeId = 0;
        PendingHello? pendingHello = null;
        try
        {
            await pipe.ConnectAsync(5000, ct).ConfigureAwait(false);

            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint serverPid))
            {
                int err = Marshal.GetLastWin32Error();
                throw new IOException($"GetNamedPipeServerProcessId failed (err={err}).");
            }

            if (serverPid != _expectedRunnerPid)
            {
                throw new UnauthorizedAccessException(
                    $"Named pipe server PID {serverPid} does not match expected runner PID {_expectedRunnerPid}.");
            }

            TrackRunnerProcess(serverPid);

            lock (_stateLock)
            {
                if (_connectionState != (int)expectedState)
                {
                    throw new OperationCanceledException(
                        $"RunnerClient transitioned to '{(RunnerConnectionState)_connectionState}' during connect.");
                }
                RunnerPid = serverPid;
                pipeId = Interlocked.Increment(ref _activePipeId);
                _handshakePipe = pipe;
                _activePipeClosed = false;
                _reconnectNeeded = false;
            }

            pendingHello = new PendingHello(pipeId, isReconnect);
            Volatile.Write(ref _pendingHello, pendingHello);

            _ = Task.Run(() => ReadLoopAsync(pipe, pipeId, isReconnect, _lifetimeCts.Token));

            var reply = await SendOnPipeAsync(
                pipe,
                "hello",
                new
                {
                    protocolVersion = RunnerProtocol.ProtocolVersion,
                    role = "ui",
                    version = RunnerProtocol.UiVersion
                },
                ct,
                HelloTimeout,
                pendingHello: pendingHello).ConfigureAwait(false);

            if (!reply.Ok)
            {
                string code = reply.Error?.Code ?? "hello_rejected";
                string msg = $"Runner hello rejected ({code}): {reply.Error?.Message}";
                if (code is "unauthorized_role" or "protocol_mismatch")
                {
                    throw new FatalHandshakeException(msg);
                }
                throw new IOException(msg);
            }

            var hello = reply.DeserializeData<RunnerHelloReply>()
                ?? throw new IOException("Runner hello reply was empty.");

            if (hello.ProtocolVersion != RunnerProtocol.ProtocolVersion)
            {
                throw new FatalHandshakeException(
                    $"Runner protocol version {hello.ProtocolVersion} does not match UI protocol version {RunnerProtocol.ProtocolVersion}.");
            }

            uint resolvedRunnerPid = hello.RunnerPid != 0 ? hello.RunnerPid : serverPid;
            RunnerPid = resolvedRunnerPid;
            TrackRunnerProcess(resolvedRunnerPid);
            IsElevated = hello.IsElevated;
            return (hello, pipe, pipeId, pendingHello.InitialApplied);
        }
        catch
        {
            if (pendingHello is not null)
            {
                pendingHello.Cancel();
                Interlocked.CompareExchange(ref _pendingHello, null, pendingHello);
            }
            AbortPipe(pipe, "connect_or_hello_failed");
            throw;
        }
    }

    public async Task<bool> SendUiReadyAsync(long hwnd, CancellationToken ct = default)
    {
        _uiHwnd = hwnd;
        var reply = await SendRequestAsync("ui.ready", new { hwnd }, ct).ConfigureAwait(false);
        return reply.Ok;
    }

    public Task SendUiClosingAsync(string reason = "user_close", CancellationToken ct = default)
        => SendLifecycleRequestAsync("ui_closing", "ui.closing", new { reason }, nameof(SendUiClosingAsync), ct);

    public Task QuitAppAsync(CancellationToken ct = default)
        => SendLifecycleRequestAsync("app_quit", "app.quit", new { }, nameof(QuitAppAsync), ct);

    private async Task SendLifecycleRequestAsync(
        string terminalReason,
        string requestType,
        object payload,
        string callerName,
        CancellationToken ct)
    {
        MarkTerminatedWithoutCancellingPipe(terminalReason);
        ct.ThrowIfCancellationRequested();
        try
        {
            using var timeoutCts = new CancellationTokenSource(LifecycleRequestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            await SendRequestAsyncInternal(
                requestType,
                payload,
                linkedCts.Token,
                LifecycleRequestTimeout,
                allowWhenTerminating: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.LogUiError($"{callerName} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Intentionally closes the client and permanently transitions to <see cref="RunnerConnectionState.Terminated"/>
    /// without firing <see cref="ConnectionLostPermanently"/>.
    /// </summary>
    public void Close()
    {
        TransitionToTerminated(
            reason: "closed",
            cancelLifetime: true,
            failCode: "disconnected",
            failMessage: "Runner client closed.");
    }

    public async Task<RunnerReply> SendToolLaunchAsync(
        string toolId,
        bool? elevated,
        string arguments,
        bool forceTerminal,
        CancellationToken ct = default)
    {
        AllowRunnerForeground();
        return await SendRequestAsync(
            "tool.launch",
            new
            {
                toolId,
                elevated,
                arguments = arguments ?? string.Empty,
                forceTerminal
            },
            ct,
            ShellExecRequestTimeout).ConfigureAwait(false);
    }

    public async Task<RunnerReply> SendShellOpenAsync(string target, string? toolId = null, CancellationToken ct = default)
    {
        AllowRunnerForeground();
        return await SendRequestAsync(
            "shell.open",
            new
            {
                target,
                toolId
            },
            ct,
            ShellExecRequestTimeout).ConfigureAwait(false);
    }

    public async Task<bool> SetMonitorAsync(string? section, bool paused, CancellationToken ct = default)
    {
        long seq = _monitorSub.NextSequence();
        var reply = await SendRequestAsync(
            "monitor.set",
            new
            {
                section,
                paused
            },
            ct).ConfigureAwait(false);

        if (reply.Ok)
        {
            _monitorSub.Confirm(seq, section, paused);
        }

        return reply.Ok;
    }

    internal MonitorSubscriptionSnapshot GetConfirmedMonitorSubscription()
        => _monitorSub.GetConfirmed();

    internal void ClearCachedMonitorSubscription()
        => _monitorSub.Clear();

    public Task<RunnerReply> RefreshMonitorAsync(CancellationToken ct = default)
        => SendRequestAsync("monitor.refresh", new { }, ct);

    public Task<RunnerReply> InspectProcessAsync(
        ulong sessionId,
        uint pid,
        uint? gen = null,
        IReadOnlyList<string>? facets = null,
        int? maxHandleRows = null,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
        => SendRequestAsync(
            "monitor.inspect",
            new
            {
                sessionId,
                pid,
                gen,
                facets,
                maxHandleRows
            },
            ct,
            timeout ?? InspectRequestTimeout);

    public Task<RunnerReply> CancelInspectProcessAsync(ulong? sessionId = null, CancellationToken ct = default)
        => SendRequestAsync("monitor.inspect.cancel", new { sessionId }, ct);

    public Task<RunnerReply> KillProcessAsync(
        uint pid,
        string? creationTime,
        bool tree,
        bool confirmed,
        CancellationToken ct = default)
        => SendRequestAsync(
            "monitor.kill",
            new
            {
                pid,
                creationTime,
                tree,
                confirmed
            },
            ct,
            KillRequestTimeout);

    public Task<RunnerReply> StartAcquireAsync(string edition, bool upgrade, CancellationToken ct = default)
        => SendRequestAsync("acquire.start", new { edition, upgrade }, ct);

    public Task<RunnerReply> CancelAcquireAsync(CancellationToken ct = default)
        => SendRequestAsync("acquire.cancel", new { }, ct);

    public Task<RunnerReply> SendRequestAsync(
        string type,
        object data,
        CancellationToken ct = default,
        TimeSpan? timeout = null)
        => SendRequestAsyncInternal(type, data, ct, timeout, allowWhenTerminating: false);

    private Task<RunnerReply> SendRequestAsyncInternal(
        string type,
        object data,
        CancellationToken ct,
        TimeSpan? timeout,
        bool allowWhenTerminating)
    {
        NamedPipeClientStream? pipe;
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return Task.FromResult(new RunnerReply
                {
                    Ok = false,
                    Error = new RunnerErrorPayload { Code = "disposed", Message = "Runner client is disposed." }
                });
            }
            if (!allowWhenTerminating && _connectionState == (int)RunnerConnectionState.Terminated)
            {
                return Task.FromResult(new RunnerReply
                {
                    Ok = false,
                    Error = new RunnerErrorPayload { Code = "disconnected", Message = "SysHub lost its connection to the runner and must close." }
                });
            }
            if (!allowWhenTerminating && _connectionState != (int)RunnerConnectionState.Connected)
            {
                return Task.FromResult(new RunnerReply
                {
                    Ok = false,
                    Error = new RunnerErrorPayload { Code = "disconnected", Message = "SysHub is reconnecting to the runner. Try again in a moment." }
                });
            }
            pipe = _pipe;
        }

        if (pipe is null || !pipe.IsConnected)
        {
            return Task.FromResult(new RunnerReply
            {
                Ok = false,
                Error = new RunnerErrorPayload { Code = "disconnected", Message = "SysHub is reconnecting to the runner. Try again in a moment." }
            });
        }

        return SendOnPipeAsync(pipe, type, data, ct, timeout, pendingHello: null);
    }

    private async Task<RunnerReply> SendOnPipeAsync(
        NamedPipeClientStream pipe,
        string type,
        object data,
        CancellationToken ct,
        TimeSpan? timeout,
        PendingHello? pendingHello)
    {
        if (IsDisposedSnapshot())
        {
            return new RunnerReply
            {
                Ok = false,
                Error = new RunnerErrorPayload { Code = "disposed", Message = "Runner client is disposed." }
            };
        }

        if (!pipe.IsConnected)
        {
            return new RunnerReply
            {
                Ok = false,
                Error = new RunnerErrorPayload { Code = "disconnected", Message = "SysHub is reconnecting to the runner. Try again in a moment." }
            };
        }

        long id = Interlocked.Increment(ref _nextRequestId);
        var envelope = new { id, type, data };
        string json = JsonSerializer.Serialize(envelope, RunnerProtocol.JsonOptions) + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        if (bytes.Length - 1 > RunnerProtocol.MaxClientToRunnerFrameBytes)
        {
            return new RunnerReply
            {
                Re = id,
                Ok = false,
                Error = new RunnerErrorPayload
                {
                    Code = "frame_too_large",
                    Message = $"Request '{type}' exceeded the {RunnerProtocol.MaxClientToRunnerFrameBytes} byte IPC frame limit."
                }
            };
        }

        TimeSpan effectiveTimeout = timeout ?? DefaultRequestTimeout;
        var tcs = new TaskCompletionSource<RunnerReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        if (pendingHello is not null)
        {
            pendingHello.Arm(id);
        }

        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        CancellationTokenRegistration reg = default;
        bool writeStarted = false;
        bool writeCompleted = false;
        try
        {
            timeoutCts = new CancellationTokenSource(effectiveTimeout);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token, _lifetimeCts.Token);

            reg = linkedCts.Token.Register(() =>
            {
                if (_pending.TryRemove(id, out var pending))
                {
                    if (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested && !_lifetimeCts.IsCancellationRequested)
                    {
                        pending.TrySetResult(new RunnerReply
                        {
                            Re = id,
                            Ok = false,
                            Error = new RunnerErrorPayload
                            {
                                Code = "timeout",
                                Message = $"Request '{type}' timed out after {(int)effectiveTimeout.TotalSeconds}s."
                            }
                        });
                    }
                    else
                    {
                        pending.TrySetCanceled(ct.IsCancellationRequested ? ct : linkedCts.Token);
                    }
                }
            });

            await _writeLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            try
            {
                if (!pipe.IsConnected)
                {
                    throw new IOException("Named pipe disconnected before write.");
                }
                writeStarted = true;
                await pipe.WriteAsync(bytes, 0, bytes.Length, linkedCts.Token).ConfigureAwait(false);
                await pipe.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                writeCompleted = true;
            }
            finally
            {
                _writeLock.Release();
            }

            var reply = await tcs.Task.ConfigureAwait(false);
            if (!reply.Ok && reply.Error?.Code == "timeout")
            {
                App.LogUiError($"IPC request '{type}' (id={id}) timed out waiting for reply after {effectiveTimeout.TotalSeconds:F0}s.");
            }
            return reply;
        }
        catch (OperationCanceledException)
        {
            _pending.TryRemove(id, out _);
            if (writeStarted && !writeCompleted)
            {
                App.LogUiError($"IPC write for '{type}' (id={id}) was aborted mid-write; tearing down pipe.");
                AbortPipe(pipe, $"write_aborted:{type}");
            }

            if (timeoutCts is not null
                && timeoutCts.IsCancellationRequested
                && !ct.IsCancellationRequested
                && !_lifetimeCts.IsCancellationRequested)
            {
                return new RunnerReply
                {
                    Re = id,
                    Ok = false,
                    Error = new RunnerErrorPayload
                    {
                        Code = "timeout",
                        Message = $"Request '{type}' timed out after {(int)effectiveTimeout.TotalSeconds}s."
                    }
                };
            }
            throw;
        }
        catch (ObjectDisposedException) when (IsDisposedSnapshot())
        {
            _pending.TryRemove(id, out _);
            return new RunnerReply
            {
                Re = id,
                Ok = false,
                Error = new RunnerErrorPayload { Code = "disposed", Message = "Runner client is disposed." }
            };
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            // The read loop can close the pipe between the write and its flush. A request that the pipe's end
            // already answered keeps that answer, and one that the closed pipe refused was lost with the connection.
            bool wasAnswered = tcs.Task.IsCompletedSuccessfully;
            bool isPipeGone = ex is (IOException or ObjectDisposedException) && !pipe.IsConnected;
            if (writeStarted && !writeCompleted)
            {
                AbortPipe(pipe, $"write_io_error:{type}");
            }
            if (wasAnswered) return tcs.Task.Result;
            App.LogUiError($"IPC request '{type}' (id={id}) I/O error: {ex.Message}");
            return new RunnerReply
            {
                Re = id,
                Ok = false,
                Error = isPipeGone
                    ? new RunnerErrorPayload { Code = "disconnected", Message = "Connection to SysHub Runner closed." }
                    : new RunnerErrorPayload { Code = "io_error", Message = ex.Message }
            };
        }
        finally
        {
            reg.Dispose();
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    private void SetStateLocked(RunnerConnectionState next)
    {
        Volatile.Write(ref _connectionState, (int)next);
    }

    private bool IsDisposedSnapshot()
    {
        lock (_stateLock)
        {
            return _isDisposed;
        }
    }

    private void RevertInitialConnectingToDisconnected()
    {
        lock (_stateLock)
        {
            if (_connectionState == (int)RunnerConnectionState.InitialConnecting)
            {
                SetStateLocked(RunnerConnectionState.Disconnected);
            }
        }
    }

    private void MarkTerminatedWithoutCancellingPipe(string reason)
    {
        lock (_stateLock)
        {
            _terminalReason ??= reason;
            SetStateLocked(RunnerConnectionState.Terminated);
        }
    }

    private void TransitionToTerminated(string reason, bool cancelLifetime, string failCode, string failMessage)
    {
        NamedPipeClientStream? pipeToDispose;
        NamedPipeClientStream? handshakeToDispose;
        lock (_stateLock)
        {
            _terminalReason ??= reason;
            SetStateLocked(RunnerConnectionState.Terminated);
            pipeToDispose = _pipe;
            handshakeToDispose = _handshakePipe;
            _pipe = null;
            _handshakePipe = null;
            _activePipeClosed = true;
        }

        if (cancelLifetime)
        {
            try { _lifetimeCts.Cancel(); } catch { }
        }
        try { pipeToDispose?.Dispose(); } catch { }
        if (handshakeToDispose is not null && !ReferenceEquals(handshakeToDispose, pipeToDispose))
        {
            try { handshakeToDispose.Dispose(); } catch { }
        }
        FailAllPending(failCode, failMessage);
    }

    private void AbortPipe(NamedPipeClientStream pipe, string reason)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(_pipe, pipe))
            {
                _pipe = null;
            }
            if (ReferenceEquals(_handshakePipe, pipe))
            {
                _handshakePipe = null;
            }
        }
        try { pipe.Dispose(); }
        catch (Exception ex) { App.LogUiError($"AbortPipe({reason}) dispose error: {ex.Message}"); }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, long pipeId, bool isReconnect, CancellationToken ct)
    {
        byte[] buffer = new byte[16384];
        using var lineStream = new MemoryStream(4096);
        int consecutiveParseFailures = 0;

        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                int read = await pipe.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                bool abortConnection = false;
                int offset = 0;
                while (offset < read)
                {
                    int newline = Array.IndexOf(buffer, (byte)'\n', offset, read - offset);
                    int end = newline < 0 ? read : newline;
                    if (lineStream.Length + (end - offset) > RunnerProtocol.MaxRunnerToClientFrameBytes)
                    {
                        App.LogUiError($"Inbound frame exceeded {RunnerProtocol.MaxRunnerToClientFrameBytes} byte limit; aborting pipe.");
                        abortConnection = true;
                        break;
                    }
                    lineStream.Write(buffer, offset, end - offset);
                    offset = end + 1;
                    if (newline >= 0)
                    {
                        if (lineStream.Length > 0)
                        {
                            var raw = lineStream.GetBuffer();
                            int len = (int)lineStream.Length;
                            if (len > 0 && raw[len - 1] == (byte)'\r')
                            {
                                len--;
                            }
                            if (len > 0)
                            {
                                if (TryProcessInboundLine(raw.AsSpan(0, len), pipeId))
                                {
                                    consecutiveParseFailures = 0;
                                }
                                else
                                {
                                    consecutiveParseFailures++;
                                    if (consecutiveParseFailures >= MaxConsecutiveParseFailures)
                                    {
                                        App.LogUiError($"Aborting Runner pipe after {consecutiveParseFailures} consecutive malformed frames.");
                                        abortConnection = true;
                                        break;
                                    }
                                }
                            }
                            lineStream.SetLength(0);
                        }
                    }
                }

                if (abortConnection)
                {
                    AbortPipe(pipe, "protocol_violation");
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ConnectionState == RunnerConnectionState.Terminated || ct.IsCancellationRequested)
        {
            try { pipe.Dispose(); } catch { }
            return;
        }
        catch (OperationCanceledException ex)
        {
            App.LogUiError($"Runner pipe read cancelled unexpectedly: {ex.Message}");
        }
        catch (Exception ex)
        {
            if (ConnectionState != RunnerConnectionState.Terminated)
            {
                App.LogUiError($"Runner pipe read loop ended with error: {ex.Message}");
            }
        }

        bool isCurrentPipe = false;
        bool shouldNotifyDisconnected = false;
        bool shouldStartReconnect = false;

        lock (_stateLock)
        {
            if (pipeId == Volatile.Read(ref _activePipeId))
            {
                isCurrentPipe = true;
                _activePipeClosed = true;
                if (ReferenceEquals(_pipe, pipe))
                {
                    _pipe = null;
                }
                if (ReferenceEquals(_handshakePipe, pipe))
                {
                    _handshakePipe = null;
                }

                if (_connectionState == (int)RunnerConnectionState.Connected)
                {
                    shouldNotifyDisconnected = true;
                    if (!ct.IsCancellationRequested)
                    {
                        SetStateLocked(RunnerConnectionState.Reconnecting);
                        _reconnectNeeded = true;
                        shouldStartReconnect = true;
                    }
                }
                else if (_connectionState == (int)RunnerConnectionState.Reconnecting && !ct.IsCancellationRequested)
                {
                    _reconnectNeeded = true;
                }
            }
        }

        try { pipe.Dispose(); } catch { }

        if (!isCurrentPipe)
        {
            return;
        }

        FailAllPending("disconnected", "Connection to SysHub Runner closed.");

        if (shouldNotifyDisconnected)
        {
            DispatchForEpoch(pipeId, () => Disconnected?.Invoke());
            Dispatch(() => DisconnectedWithEpoch?.Invoke(pipeId));
        }

        if (shouldStartReconnect)
        {
            await TryReconnectAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task TryReconnectAsync(CancellationToken ct)
    {
        bool fatalRejection = false;
        bool runnerExited = false;
        string? fatalReason = null;
        int attempt = 0;

        while (!ct.IsCancellationRequested && ConnectionState == RunnerConnectionState.Reconnecting)
        {
            if (!IsTrackedProcessAlive(RunnerPid))
            {
                App.LogUiError($"Runner PID {RunnerPid} exited; stopping reconnect loop.");
                runnerExited = true;
                break;
            }

            int delayMs = ReconnectBackoffMs[Math.Min(attempt, ReconnectBackoffMs.Length - 1)];
            attempt++;

            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (ct.IsCancellationRequested || ConnectionState != RunnerConnectionState.Reconnecting)
            {
                return;
            }

            if (!IsTrackedProcessAlive(RunnerPid))
            {
                App.LogUiError($"Runner PID {RunnerPid} exited during reconnect backoff.");
                runnerExited = true;
                break;
            }

            NamedPipeClientStream? attemptPipe = null;
            try
            {
                lock (_stateLock)
                {
                    if (_connectionState != (int)RunnerConnectionState.Reconnecting)
                    {
                        return;
                    }
                    _reconnectNeeded = false;
                }

                var (_, pipe, pipeId, _) = await ConnectOnceAndHelloAsync(
                    ct,
                    RunnerConnectionState.Reconnecting,
                    isReconnect: true).ConfigureAwait(false);
                attemptPipe = pipe;

                if (_uiHwnd != 0)
                {
                    var readyReply = await SendOnPipeAsync(
                        pipe,
                        "ui.ready",
                        new { hwnd = _uiHwnd },
                        ct,
                        DefaultRequestTimeout,
                        pendingHello: null).ConfigureAwait(false);
                    if (!readyReply.Ok)
                    {
                        throw new IOException("Runner rejected or dropped ui.ready during reconnect.");
                    }
                }

                var (replaySub, replaySeq) = _monitorSub.BeginReconnectReplay();
                if (replaySub.HasSubscription)
                {
                    var monitorReply = await SendOnPipeAsync(
                        pipe,
                        "monitor.set",
                        new { section = replaySub.Section, paused = replaySub.Paused },
                        ct,
                        DefaultRequestTimeout,
                        pendingHello: null).ConfigureAwait(false);
                    if (!monitorReply.Ok)
                    {
                        throw new IOException("Runner rejected or dropped monitor.set during reconnect.");
                    }
                    _monitorSub.Confirm(replaySeq, replaySub.Section, replaySub.Paused);
                }

                bool committed = false;
                bool terminated = false;
                lock (_stateLock)
                {
                    if (_connectionState == (int)RunnerConnectionState.Terminated || ct.IsCancellationRequested)
                    {
                        terminated = true;
                    }
                    else if (_connectionState == (int)RunnerConnectionState.Reconnecting
                        && pipeId == Volatile.Read(ref _activePipeId)
                        && !_activePipeClosed
                        && ReferenceEquals(_handshakePipe, pipe)
                        && pipe.IsConnected
                        && !_reconnectNeeded)
                    {
                        _pipe = pipe;
                        _handshakePipe = null;
                        _reconnectNeeded = false;
                        _monitorSub.RecordReconnectReplay(replaySub.HasSubscription);
                        SetStateLocked(RunnerConnectionState.Connected);
                        committed = true;
                    }
                }

                if (terminated)
                {
                    AbortPipe(pipe, "terminated_during_reconnect");
                    return;
                }

                if (committed)
                {
                    DispatchForEpoch(pipeId, () => ReconnectCompleted?.Invoke(pipeId));
                    return;
                }

                AbortPipe(pipe, "dropped_before_reconnect_commit");
                FailAllPending("disconnected", "Reconnected pipe dropped during replay.");
                attempt = 0;
            }
            catch (FatalHandshakeException ex)
            {
                App.LogUiError($"Fatal Runner handshake rejection on reconnect: {ex.Message}");
                fatalRejection = true;
                fatalReason = "fatal_handshake";
                if (attemptPipe is not null) AbortPipe(attemptPipe, "fatal_handshake");
                FailAllPending("unauthorized", ex.Message);
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                App.LogUiError($"Runner PID mismatch on reconnect: {ex.Message}");
                fatalRejection = true;
                fatalReason = "pid_mismatch";
                if (attemptPipe is not null) AbortPipe(attemptPipe, "pid_mismatch");
                FailAllPending("unauthorized", ex.Message);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || ConnectionState == RunnerConnectionState.Terminated)
            {
                if (attemptPipe is not null) AbortPipe(attemptPipe, "reconnect_cancelled");
                return;
            }
            catch (Exception ex)
            {
                App.LogUiError($"Runner reconnect attempt {attempt} failed: {ex.Message}");
                if (attemptPipe is not null)
                {
                    AbortPipe(attemptPipe, "reconnect_failed");
                }
                FailAllPending("disconnected", "Reconnect attempt failed.");
            }
        }

        // Transition permanently to Terminated on fatal rejection or Runner exit without a second
        // IsProcessAlive re-check (C4: prevents PID reuse from stranding ConnectionState in Reconnecting),
        // and guard ConnectionLostPermanently so intentional close/dispose/cancellation never fires it.
        bool shouldNotifyPermanentLoss = false;
        lock (_stateLock)
        {
            if (_connectionState == (int)RunnerConnectionState.Reconnecting
                && !ct.IsCancellationRequested
                && (fatalRejection || runnerExited))
            {
                _terminalReason ??= fatalReason ?? "runner_exited";
                SetStateLocked(RunnerConnectionState.Terminated);
                if (!_permanentLossNotified)
                {
                    _permanentLossNotified = true;
                    shouldNotifyPermanentLoss = true;
                }
            }
        }

        if (shouldNotifyPermanentLoss)
        {
            try { _lifetimeCts.Cancel(); } catch { }
            FailAllPending(
                fatalRejection ? "unauthorized" : "disconnected",
                "Connection to SysHub Runner was lost permanently.");
            Dispatch(() => ConnectionLostPermanently?.Invoke());
        }
    }

    /// <summary>
    /// Returns the data of a line that has exactly the envelope the Runner writes. Every other line, malformed or not,
    /// returns null and goes through <see cref="JsonDocument"/>.
    /// </summary>
    private static T? TryReadMonitorData<T>(ReadOnlySpan<byte> line, ReadOnlySpan<byte> envelopeStart)
        where T : class
    {
        if (!line.StartsWith(envelopeStart) || line[^1] != (byte)'}')
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(line[envelopeStart.Length..^1], MonitorDataJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private bool TryProcessInboundLine(ReadOnlySpan<byte> line, long pipeId)
    {
        try
        {
            if (TryReadMonitorData<RunnerMonitorProcessesEvent>(line, """{"type":"monitor.processes","data":"""u8) is { } processes)
            {
                DispatchForEpoch(pipeId, () => MonitorProcesses?.Invoke(processes));
                return true;
            }
            if (TryReadMonitorData<RunnerMonitorEndpointsEvent>(line, """{"type":"monitor.endpoints","data":"""u8) is { } endpoints)
            {
                DispatchForEpoch(pipeId, () => MonitorEndpoints?.Invoke(endpoints));
                return true;
            }

            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(line));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                App.LogUiError("Inbound Runner frame was not a JSON object.");
                return false;
            }

            if (root.TryGetProperty("re", out var reEl))
            {
                if (!reEl.TryGetInt64(out long reId))
                {
                    App.LogUiError("Inbound Runner reply had non-integer 're' field.");
                    return false;
                }

                var reply = new RunnerReply
                {
                    Re = reId,
                    Ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True,
                    Data = root.TryGetProperty("data", out var dataEl) ? dataEl.Clone() : null,
                    Error = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object
                        ? errEl.Deserialize<RunnerErrorPayload>(RunnerProtocol.JsonOptions)
                        : null
                };

                var pendingHello = Volatile.Read(ref _pendingHello);
                if (reply.Ok && pendingHello is not null && pendingHello.TryConsume(reId, pipeId))
                {
                    Interlocked.CompareExchange(ref _pendingHello, null, pendingHello);
                    var hello = reply.DeserializeData<RunnerHelloReply>();
                    if (hello is not null && hello.ProtocolVersion == RunnerProtocol.ProtocolVersion)
                    {
                        if (hello.RunnerPid != 0)
                        {
                            RunnerPid = hello.RunnerPid;
                            TrackRunnerProcess(hello.RunnerPid);
                        }
                        IsElevated = hello.IsElevated;
                        if (pendingHello.IsReconnect)
                        {
                            DispatchForEpoch(pipeId, () =>
                            {
                                SnapshotRehydrated?.Invoke(hello);
                                SnapshotRehydratedWithEpoch?.Invoke(hello, pipeId);
                            });
                        }
                        else
                        {
                            var appliedTcs = pendingHello.InitialApplied;
                            DispatchForEpoch(
                                pipeId,
                                () =>
                                {
                                    try
                                    {
                                        InitialHelloReceived?.Invoke(hello, pipeId);
                                        appliedTcs?.TrySetResult(true);
                                    }
                                    catch (Exception ex)
                                    {
                                        App.LogUiError($"InitialHelloReceived subscriber failed: {ex.Message}");
                                        appliedTcs?.TrySetException(ex);
                                    }
                                },
                                onDropped: () => appliedTcs?.TrySetResult(false));
                        }
                    }
                    else
                    {
                        pendingHello.InitialApplied?.TrySetResult(false);
                    }
                }

                if (_pending.TryRemove(reId, out var tcs))
                {
                    tcs.TrySetResult(reply);
                }
                return true;
            }

            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                App.LogUiError("Inbound Runner frame missing both 're' and 'type'.");
                return false;
            }

            string? msgType = typeEl.GetString();
            if (string.IsNullOrEmpty(msgType)) return false;
            JsonElement data = root.TryGetProperty("data", out var evData) ? evData : default;

            switch (msgType)
            {
                case "settings.changed":
                {
                    var s = data.Deserialize<HubSettings>(RunnerProtocol.JsonOptions);
                    if (s is not null) DispatchForEpoch(pipeId, () => SettingsChanged?.Invoke(s));
                    break;
                }
                case "catalog.changed":
                {
                    var c = data.Deserialize<RunnerDiscoverySnapshot>(RunnerProtocol.JsonOptions);
                    if (c is not null) DispatchForEpoch(pipeId, () => CatalogChanged?.Invoke(c));
                    break;
                }
                case "tool.launched":
                {
                    var ev = data.Deserialize<RunnerToolLaunchedEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => ToolLaunched?.Invoke(ev));
                    break;
                }
                case "tool.launch_failed":
                {
                    var ev = data.Deserialize<RunnerToolLaunchFailedEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => ToolLaunchFailed?.Invoke(ev));
                    break;
                }
                case "run.output":
                {
                    var ev = data.Deserialize<RunnerRunOutputEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => RunOutput?.Invoke(ev));
                    break;
                }
                case "run.exit":
                {
                    var ev = data.Deserialize<RunnerRunExitEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => RunExit?.Invoke(ev));
                    break;
                }
                case "monitor.hardware":
                {
                    var ev = data.Deserialize<RunnerHardwareInfo>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => MonitorHardware?.Invoke(ev));
                    break;
                }
                case "monitor.processes":
                {
                    var ev = data.Deserialize<RunnerMonitorProcessesEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => MonitorProcesses?.Invoke(ev));
                    break;
                }
                case "monitor.endpoints":
                {
                    var ev = data.Deserialize<RunnerMonitorEndpointsEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => MonitorEndpoints?.Invoke(ev));
                    break;
                }
                case "monitor.status":
                {
                    var ev = data.Deserialize<RunnerMonitorStatusEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => MonitorStatus?.Invoke(ev));
                    break;
                }
                case "acquire.output":
                {
                    var ev = data.Deserialize<RunnerAcquireOutputEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => AcquireOutput?.Invoke(ev));
                    break;
                }
                case "acquire.exit":
                {
                    var ev = data.Deserialize<RunnerAcquireExitEvent>(RunnerProtocol.JsonOptions);
                    if (ev is not null) DispatchForEpoch(pipeId, () => AcquireExit?.Invoke(ev));
                    break;
                }
                case "ui.activate":
                {
                    var ev = data.Deserialize<RunnerUiActivateEvent>(RunnerProtocol.JsonOptions) ?? new RunnerUiActivateEvent();
                    DispatchForEpoch(pipeId, () => UiActivate?.Invoke(ev));
                    break;
                }
                case "app.quitting":
                {
                    MarkTerminatedWithoutCancellingPipe("app_quitting");
                    var ev = data.Deserialize<RunnerAppQuittingEvent>(RunnerProtocol.JsonOptions) ?? new RunnerAppQuittingEvent();
                    Dispatch(() => AppQuitting?.Invoke(ev));
                    break;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            App.LogUiError($"Malformed Runner JSON frame: {ex.Message}");
            return false;
        }
    }

    private void DispatchForEpoch(long sourceEpoch, Action action, Action? onDropped = null)
    {
        void Guarded()
        {
            if (Volatile.Read(ref _activePipeId) != sourceEpoch)
            {
                onDropped?.Invoke();
                return;
            }
            action();
        }

        Dispatch(Guarded, onDropped);
    }

    private void Dispatch(Action action, Action? onDropped = null)
    {
        var dq = _dispatcher;
        if (dq is not null)
        {
            if (dq.HasThreadAccess)
            {
                action();
            }
            else if (!dq.TryEnqueue(() => action()))
            {
                onDropped?.Invoke();
            }
        }
        else
        {
            action();
        }
    }

    private void FailAllPending(string code, string message)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetResult(new RunnerReply
                {
                    Re = kv.Key,
                    Ok = false,
                    Error = new RunnerErrorPayload { Code = code, Message = message }
                });
            }
        }
    }

    private void AllowRunnerForeground()
    {
        if (RunnerPid != 0)
        {
            try { AllowSetForegroundWindow(RunnerPid); } catch { }
        }
    }

    private static string NormalizePipeShortName(string pipeName)
    {
        const string prefix = @"\\.\pipe\";
        if (pipeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return pipeName[prefix.Length..];
        }
        return pipeName;
    }

    private void TrackRunnerProcess(uint pid)
    {
        if (pid == 0)
        {
            ReplaceRunnerProcessHandle(null, 0, hasSynchronize: false);
            return;
        }

        lock (_stateLock)
        {
            if (_isDisposed)
            {
                return;
            }
            if (_runnerProcessHandle is not null
                && !_runnerProcessHandle.IsInvalid
                && !_runnerProcessHandle.IsClosed
                && _runnerProcessHandlePid == pid)
            {
                return;
            }
        }

        bool hasSynchronize = true;
        SafeProcessHandle handle = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            hasSynchronize = false;
            handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        }

        if (handle.IsInvalid)
        {
            handle.Dispose();
            ReplaceRunnerProcessHandle(null, 0, hasSynchronize: false);
            return;
        }

        ReplaceRunnerProcessHandle(handle, pid, hasSynchronize);
    }

    private void ReplaceRunnerProcessHandle(SafeProcessHandle? nextHandle, uint nextPid, bool hasSynchronize)
    {
        SafeProcessHandle? oldHandle;
        bool disposeNext = false;
        lock (_stateLock)
        {
            if (_isDisposed)
            {
                oldHandle = _runnerProcessHandle;
                _runnerProcessHandle = null;
                _runnerProcessHandlePid = 0;
                _runnerProcessHandleHasSynchronize = false;
                disposeNext = true;
            }
            else
            {
                oldHandle = _runnerProcessHandle;
                _runnerProcessHandle = nextHandle;
                _runnerProcessHandlePid = nextPid;
                _runnerProcessHandleHasSynchronize = hasSynchronize;
            }
        }

        try { oldHandle?.Dispose(); } catch { }
        if (disposeNext)
        {
            try { nextHandle?.Dispose(); } catch { }
        }
    }

    private bool IsTrackedProcessAlive(uint pid)
    {
        if (pid == 0) return false;
        lock (_stateLock)
        {
            if (_runnerProcessHandle is not null
                && !_runnerProcessHandle.IsInvalid
                && !_runnerProcessHandle.IsClosed
                && _runnerProcessHandlePid == pid)
            {
                return _runnerProcessHandleHasSynchronize
                    ? WaitForSingleObject(_runnerProcessHandle, 0) == WAIT_TIMEOUT
                    : GetExitCodeProcess(_runnerProcessHandle, out uint exitCode) && exitCode == STILL_ACTIVE;
            }
        }

        using var syncHandle = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (!syncHandle.IsInvalid)
        {
            return WaitForSingleObject(syncHandle, 0) == WAIT_TIMEOUT;
        }

        using var queryHandle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        return !queryHandle.IsInvalid && GetExitCodeProcess(queryHandle, out uint code) && code == STILL_ACTIVE;
    }

    public void Dispose()
    {
        NamedPipeClientStream? pipeToDispose;
        NamedPipeClientStream? handshakeToDispose;
        SafeProcessHandle? runnerHandleToDispose;
        lock (_stateLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _terminalReason ??= "disposed";
            SetStateLocked(RunnerConnectionState.Terminated);
            pipeToDispose = _pipe;
            handshakeToDispose = _handshakePipe;
            runnerHandleToDispose = _runnerProcessHandle;
            _pipe = null;
            _handshakePipe = null;
            _runnerProcessHandle = null;
            _runnerProcessHandlePid = 0;
            _runnerProcessHandleHasSynchronize = false;
            _activePipeClosed = true;
        }

        Interlocked.Exchange(ref _pendingHello, null)?.Cancel();
        try { _lifetimeCts.Cancel(); } catch { }
        try { pipeToDispose?.Dispose(); } catch { }
        if (handshakeToDispose is not null && !ReferenceEquals(handshakeToDispose, pipeToDispose))
        {
            try { handshakeToDispose.Dispose(); } catch { }
        }
        try { runnerHandleToDispose?.Dispose(); } catch { }
        FailAllPending("disposed", "Runner client disposed.");
        try { _lifetimeCts.Dispose(); } catch { }
        try { _writeLock.Dispose(); } catch { }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
