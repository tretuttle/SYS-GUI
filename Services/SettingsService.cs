using System;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public enum SettingsPatchOutcome
{
    Saved,
    TimedOut,
    Failed
}

public sealed class SettingsService
{
    // The runner reads the whole folder before it answers, and a share can take minutes.
    private static readonly TimeSpan ToolsFolderSaveTimeout = TimeSpan.FromMinutes(5);

    private readonly RunnerClient _runner;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);
    private long _appliedSeq;
    private long _lastAppliedEpoch;

    public HubSettings Current { get; private set; }

    public event EventHandler? SettingsChanged;

    public SettingsService(RunnerClient runner, HubSettings? initialSettings)
    {
        _runner = runner;
        _lastAppliedEpoch = runner.ConnectionEpoch;
        Current = initialSettings ?? new HubSettings();

        _runner.SettingsChanged += ApplySettingsFromRunner;
        _runner.InitialHelloReceived += ApplyHelloSnapshot;
        _runner.SnapshotRehydratedWithEpoch += ApplyHelloSnapshot;
    }

    private void ApplyHelloSnapshot(RunnerHelloReply hello, long epoch)
    {
        if (epoch < _lastAppliedEpoch)
        {
            return;
        }
        _lastAppliedEpoch = epoch;
        if (hello.Settings is not null)
        {
            ApplySettingsFromRunner(hello.Settings);
        }
    }

    public bool IsPinned(string toolId) =>
        Current.PinnedToolIds.Exists(id => string.Equals(id, toolId, StringComparison.OrdinalIgnoreCase));

    public async Task<bool> PatchAsync(RunnerSettingsPatch patch, CancellationToken ct = default)
        => await PatchDetailedAsync(patch, ct) == SettingsPatchOutcome.Saved;

    public async Task<SettingsPatchOutcome> PatchDetailedAsync(RunnerSettingsPatch patch, CancellationToken ct = default)
    {
        var (reply, _) = await ApplyMutationAsync("settings.patch", patch, ct);
        return reply.Ok ? SettingsPatchOutcome.Saved
            : reply.Error?.Code == "timeout" ? SettingsPatchOutcome.TimedOut
            : SettingsPatchOutcome.Failed;
    }

    public async Task<bool> SetPinnedAsync(string toolId, bool pinned, CancellationToken ct = default)
        => (await ApplyMutationAsync("pin.set", new { toolId, pinned }, ct)).Reply.Ok;

    /// <summary>
    /// Saves the custom tools folder and returns whether it is saved. A lost answer is not a failure, because the runner
    /// may have saved the folder. The next settings that the runner sends decide then. Cancelling works only until the
    /// save is sent.
    /// </summary>
    public async Task<bool> SaveCustomToolsFolderAsync(string folder, CancellationToken ct = default)
    {
        var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool isAnswerLost = false;
        void Compare(object? sender, EventArgs e)
        {
            bool isSaved = Current.CustomToolsDirectory == folder;
            if (isSaved || isAnswerLost) settled.TrySetResult(isSaved);
        }
        void OnPermanentLoss() => settled.TrySetResult(false);

        SettingsChanged += Compare;
        _runner.ConnectionLostPermanently += OnPermanentLoss;
        try
        {
            var patch = new RunnerSettingsPatch { CustomToolsDirectory = folder };
            var answer = ApplyMutationAsync("settings.patch", patch, ct, ToolsFolderSaveTimeout);
            if (await Task.WhenAny(answer, settled.Task) == answer)
            {
                var (reply, wasSent) = await answer;
                if (!wasSent) return false;
                if (reply.Ok || reply.Error?.Code is not ("timeout" or "disconnected" or "io_error")) return reply.Ok;
                if (_runner.ConnectionState == RunnerConnectionState.Terminated) return false;
                isAnswerLost = true;
            }
            return await settled.Task;
        }
        finally
        {
            SettingsChanged -= Compare;
            _runner.ConnectionLostPermanently -= OnPermanentLoss;
        }
    }

    private async Task<(RunnerReply Reply, bool WasSent)> ApplyMutationAsync(
        string requestType,
        object payload,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        await _mutationLock.WaitAsync(ct);
        try
        {
            if (_runner.ConnectionState != RunnerConnectionState.Connected)
            {
                return (new RunnerReply
                {
                    Ok = false,
                    Error = new RunnerErrorPayload { Code = "disconnected", Message = "SysHub is reconnecting to the runner." }
                }, false);
            }

            long seqBefore = _appliedSeq;
            // Cancelling would only drop the answer. The runner saves what it was sent.
            var reply = await _runner.SendRequestAsync(requestType, payload, CancellationToken.None, timeout);
            if (reply.Ok && reply.DeserializeData<HubSettings>() is { } updated && _appliedSeq == seqBefore)
            {
                ApplySettingsFromRunner(updated);
            }
            return (reply, true);
        }
        finally
        {
            _mutationLock.Release();
        }
    }

    private void ApplySettingsFromRunner(HubSettings updated)
    {
        _appliedSeq++;
        Current = updated;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }
}
