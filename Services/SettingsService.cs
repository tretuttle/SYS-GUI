using System;
using System.Threading;
using System.Threading.Tasks;
using SysinternalsHub.Models;

namespace SysinternalsHub.Services;

public sealed class SettingsService
{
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

    public Task<bool> PatchAsync(RunnerSettingsPatch patch, CancellationToken ct = default)
        => ApplyMutationAsync("settings.patch", patch, ct);

    public Task<bool> SetPinnedAsync(string toolId, bool pinned, CancellationToken ct = default)
        => ApplyMutationAsync("pin.set", new { toolId, pinned }, ct);

    private async Task<bool> ApplyMutationAsync(string requestType, object payload, CancellationToken ct)
    {
        await _mutationLock.WaitAsync(ct);
        try
        {
            long seqBefore = _appliedSeq;
            var reply = await _runner.SendRequestAsync(requestType, payload, ct);
            if (!reply.Ok)
            {
                return false;
            }

            var updated = reply.DeserializeData<HubSettings>();
            if (updated is not null && _appliedSeq == seqBefore)
            {
                ApplySettingsFromRunner(updated);
            }
            return true;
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
