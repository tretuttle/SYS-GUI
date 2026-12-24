using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Tabular;

namespace SysinternalsHub.Services;

public enum MonitorSection
{
    Processes,
    Connections,
    Scratchpad
}

public enum MonitorSubscriptionState
{
    Detached,
    Active,
    Paused,
    PausedRefreshing,
    Idle,
    Disposed
}

public readonly record struct SectionMonitorStatus(bool HasToolsAvailable, string State, string Message);

public sealed class LiveProcessRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs s_nameChanged = new(nameof(Name));
    private static readonly PropertyChangedEventArgs s_parentPidChanged = new(nameof(ParentPid));
    private static readonly PropertyChangedEventArgs s_depthChanged = new(nameof(Depth));
    private static readonly PropertyChangedEventArgs s_priorityChanged = new(nameof(Priority));
    private static readonly PropertyChangedEventArgs s_threadsChanged = new(nameof(Threads));
    private static readonly PropertyChangedEventArgs s_handlesChanged = new(nameof(Handles));
    private static readonly PropertyChangedEventArgs s_privateKbChanged = new(nameof(PrivateKb));
    private static readonly PropertyChangedEventArgs s_privateTextChanged = new(nameof(PrivateText));
    private static readonly PropertyChangedEventArgs s_workingSetKbChanged = new(nameof(WorkingSetKb));
    private static readonly PropertyChangedEventArgs s_workingSetSortValueChanged = new(nameof(WorkingSetSortValue));
    private static readonly PropertyChangedEventArgs s_workingSetTextChanged = new(nameof(WorkingSetText));
    private static readonly PropertyChangedEventArgs s_cpuPercentChanged = new(nameof(CpuPercent));
    private static readonly PropertyChangedEventArgs s_cpuSortValueChanged = new(nameof(CpuSortValue));
    private static readonly PropertyChangedEventArgs s_cpuTextChanged = new(nameof(CpuText));
    private static readonly PropertyChangedEventArgs s_cpuSecondsChanged = new(nameof(CpuSeconds));
    private static readonly PropertyChangedEventArgs s_cpuTimeChanged = new(nameof(CpuTime));

    private string _name = string.Empty;
    private int? _parentPid;
    private int _depth;
    private int _priority;
    private int _threads;
    private int _handles;
    private long _privateKb;
    private long? _workingSetKb;
    private double? _cpuPercent;
    private double _cpuSeconds;
    private string _cpuTime = "0:00:00.000";
    private string _privateText = "0.0 MB";
    private string _workingSetText = "—";
    private string _cpuText = "—";

    public int Pid { get; init; }
    public uint Generation { get; init; }

    public string Name
    {
        get => _name;
        private set => SetField(ref _name, value, s_nameChanged);
    }

    public int? ParentPid
    {
        get => _parentPid;
        private set => SetField(ref _parentPid, value, s_parentPidChanged);
    }

    public int Depth
    {
        get => _depth;
        private set => SetField(ref _depth, value, s_depthChanged);
    }

    public int Priority
    {
        get => _priority;
        private set => SetField(ref _priority, value, s_priorityChanged);
    }

    public int Threads
    {
        get => _threads;
        private set => SetField(ref _threads, value, s_threadsChanged);
    }

    public int Handles
    {
        get => _handles;
        private set => SetField(ref _handles, value, s_handlesChanged);
    }

    public long PrivateKb
    {
        get => _privateKb;
        private set
        {
            if (SetField(ref _privateKb, value, s_privateKbChanged))
            {
                string next = FormatKb(value);
                if (!string.Equals(_privateText, next, StringComparison.Ordinal))
                {
                    _privateText = next;
                    OnPropertyChanged(s_privateTextChanged);
                }
            }
        }
    }

    public long? WorkingSetKb
    {
        get => _workingSetKb;
        private set
        {
            if (SetField(ref _workingSetKb, value, s_workingSetKbChanged))
            {
                OnPropertyChanged(s_workingSetSortValueChanged);
                string next = value is long ws ? FormatKb(ws) : "—";
                if (!string.Equals(_workingSetText, next, StringComparison.Ordinal))
                {
                    _workingSetText = next;
                    OnPropertyChanged(s_workingSetTextChanged);
                }
            }
        }
    }

    public long WorkingSetSortValue => _workingSetKb ?? -1L;

    public double? CpuPercent
    {
        get => _cpuPercent;
        private set
        {
            if (SetField(ref _cpuPercent, value, s_cpuPercentChanged))
            {
                OnPropertyChanged(s_cpuSortValueChanged);
                string next = FormatCpu(value);
                if (!string.Equals(_cpuText, next, StringComparison.Ordinal))
                {
                    _cpuText = next;
                    OnPropertyChanged(s_cpuTextChanged);
                }
            }
        }
    }

    public double CpuSortValue => _cpuPercent ?? -1.0;

    public double CpuSeconds
    {
        get => _cpuSeconds;
        private set => SetField(ref _cpuSeconds, value, s_cpuSecondsChanged);
    }

    public string CpuTime
    {
        get => _cpuTime;
        private set => SetField(ref _cpuTime, value, s_cpuTimeChanged);
    }

    public string PrivateText => _privateText;
    public string WorkingSetText => _workingSetText;
    public string CpuText => _cpuText;

    public void Update(
        string name,
        int? parentPid,
        int depth,
        int priority,
        int threads,
        int handles,
        long privateKb,
        long? workingSetKb,
        double? cpuPercent,
        double cpuSeconds,
        string cpuTime)
    {
        Name = name;
        ParentPid = parentPid;
        Depth = depth;
        Priority = priority;
        Threads = threads;
        Handles = handles;
        PrivateKb = privateKb;
        WorkingSetKb = workingSetKb;
        CpuPercent = cpuPercent;
        CpuSeconds = cpuSeconds;
        CpuTime = cpuTime;
    }

    private static string FormatKb(long kb)
    {
        double mb = kb / 1024.0;
        if (mb >= 1024.0) return $"{mb / 1024.0:F2} GB";
        return $"{mb:F1} MB";
    }

    private static string FormatCpu(double? cpu)
        => cpu is double c ? (c >= 0.05 ? $"{c:F1}%" : "0.0%") : "—";

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, PropertyChangedEventArgs args)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, args);
        return true;
    }

    private void OnPropertyChanged(PropertyChangedEventArgs args) =>
        PropertyChanged?.Invoke(this, args);
}

public sealed class LiveConnectionRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs s_protocolChanged = new(nameof(Protocol));
    private static readonly PropertyChangedEventArgs s_processNameChanged = new(nameof(ProcessName));
    private static readonly PropertyChangedEventArgs s_pidChanged = new(nameof(Pid));
    private static readonly PropertyChangedEventArgs s_stateChanged = new(nameof(State));
    private static readonly PropertyChangedEventArgs s_localAddressChanged = new(nameof(LocalAddress));
    private static readonly PropertyChangedEventArgs s_remoteAddressChanged = new(nameof(RemoteAddress));
    private static readonly PropertyChangedEventArgs s_countChanged = new(nameof(Count));

    private string _protocol = string.Empty;
    private string _processName = string.Empty;
    private int _pid;
    private string _state = string.Empty;
    private string _localAddress = string.Empty;
    private string _remoteAddress = string.Empty;
    private int _count = 1;

    public string Key { get; init; } = string.Empty;

    public string Protocol
    {
        get => _protocol;
        private set => SetField(ref _protocol, value, s_protocolChanged);
    }

    public string ProcessName
    {
        get => _processName;
        private set => SetField(ref _processName, value, s_processNameChanged);
    }

    public int Pid
    {
        get => _pid;
        private set => SetField(ref _pid, value, s_pidChanged);
    }

    public string State
    {
        get => _state;
        private set => SetField(ref _state, value, s_stateChanged);
    }

    public string LocalAddress
    {
        get => _localAddress;
        private set => SetField(ref _localAddress, value, s_localAddressChanged);
    }

    public string RemoteAddress
    {
        get => _remoteAddress;
        private set => SetField(ref _remoteAddress, value, s_remoteAddressChanged);
    }

    public int Count
    {
        get => _count;
        private set => SetField(ref _count, value, s_countChanged);
    }

    public void Update(
        string protocol,
        string processName,
        int pid,
        string state,
        string localAddress,
        string remoteAddress,
        int count)
    {
        Protocol = protocol;
        ProcessName = processName;
        Pid = pid;
        State = state;
        LocalAddress = localAddress;
        RemoteAddress = remoteAddress;
        Count = count;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool SetField<T>(ref T field, T value, PropertyChangedEventArgs args)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, args);
        return true;
    }
}

public readonly record struct TelemetryBarItem(string Label, double ValueMb);

public sealed class SysinternalsMonitorStore : IDisposable
{
    private const int MaxTelemetryPoints = 30;
    private const int MaxParentChainDepth = 64;

    private readonly RunnerClient _runner;
    private readonly Dictionary<(int Pid, uint Gen), LiveProcessRow> _processMap = new(384);
    private readonly Dictionary<string, LiveConnectionRow> _connectionMap = new(256, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<MonitorSection, SectionMonitorStatus> _sectionStatuses = new()
    {
        [MonitorSection.Processes] = new SectionMonitorStatus(true, "ok", string.Empty),
        [MonitorSection.Connections] = new SectionMonitorStatus(true, "ok", string.Empty),
        [MonitorSection.Scratchpad] = new SectionMonitorStatus(true, "ok", string.Empty)
    };

    private readonly HashSet<(int Pid, uint Gen)> _liveKeysScratch = new(384);
    private readonly Dictionary<int, int?> _rawParentsScratch = new(384);
    private readonly HashSet<int> _cycleVisitedScratch = new(16);
    private readonly List<LiveProcessRow> _newProcessRowsScratch = new(32);
    private readonly HashSet<string> _seenConnKeysScratch = new(256, StringComparer.OrdinalIgnoreCase);
    private readonly List<LiveConnectionRow> _newConnectionRowsScratch = new(32);

    private int _attachCount;
    private bool _isPaused;
    private MonitorSection? _pendingRefreshSection;
    private long _intentSeq;
    private long _lastConfirmedIntentSeq;
    private MonitorSection _activeSection = MonitorSection.Processes;
    private MonitorSection _lastConfirmedSection = MonitorSection.Processes;
    private bool _lastConfirmedPaused;
    private bool _pendingDetachStop;
    private MonitorSubscriptionState _subscriptionState = MonitorSubscriptionState.Detached;

    public double? PhysicalMemoryGb { get; private set; }
    public int LogicalCores { get; private set; } = Math.Max(1, Environment.ProcessorCount);
    public string ProcessorModel { get; private set; } = string.Empty;

    public double? LatestCpuPercent { get; private set; }
    public double? LatestPrivateMemoryPercent { get; private set; }
    public double LatestPrivateMemoryGb { get; private set; }
    public int TotalRawEndpoints { get; private set; }
    public int Ipv6RawEndpoints { get; private set; }
    public IReadOnlyList<TelemetryBarItem> TopPrivateConsumers { get; private set; } = Array.Empty<TelemetryBarItem>();

    public bool ProcessTreeEnabled { get; set; }
    public string ProcessFilterText { get; set; } = string.Empty;
    public bool ConnectionGroupByState { get; set; }
    public string ConnectionFilterText { get; set; } = string.Empty;
    public byte[]? ScratchpadInkBytes { get; set; }
    public ElementTheme? ScratchpadInkTheme { get; set; }

    public ObservableCollection<LiveProcessRow> Processes { get; } = new();
    public ObservableCollection<LiveConnectionRow> Connections { get; } = new();
    public TableViewSource? ProcessTableSource { get; private set; }
    public TableViewSource? ConnectionsTableSource { get; private set; }

    public ObservableCollection<string> TimeLabels { get; } = new();
    public ObservableCollection<double> CpuHistory { get; } = new();
    public ObservableCollection<double> PrivateMemoryHistory { get; } = new();
    public ObservableCollection<string> TopProcessNames { get; } = new();
    public ObservableCollection<double> TopProcessMemoryMb { get; } = new();

    public bool HasPrivateMemoryPercentHistory
    {
        get
        {
            if (PrivateMemoryHistory.Count != TimeLabels.Count || PrivateMemoryHistory.Count == 0)
            {
                return false;
            }
            for (int i = 0; i < PrivateMemoryHistory.Count; i++)
            {
                if (!double.IsNaN(PrivateMemoryHistory[i])) return true;
            }
            return false;
        }
    }

    public bool IsPaused => _isPaused;
    public MonitorSection ActiveSection => _activeSection;
    public MonitorSubscriptionState SubscriptionState => _subscriptionState;

    public event EventHandler? TelemetryUpdated;

    public SysinternalsMonitorStore(RunnerClient runner, RunnerHardwareInfo? initialHardware)
    {
        _runner = runner;
        if (initialHardware is not null)
        {
            ApplyHardware(initialHardware, notify: false);
        }

        _runner.MonitorHardware += hw => ApplyHardware(hw, notify: true);
        _runner.MonitorProcesses += ApplyProcessesEvent;
        _runner.MonitorEndpoints += ApplyEndpointsEvent;
        _runner.MonitorStatus += ApplyStatusEvent;
        _runner.InitialHelloReceived += (hello, _) =>
        {
            if (hello.Hardware is not null)
            {
                ApplyHardware(hello.Hardware, notify: true);
            }
        };
        _runner.SnapshotRehydrated += hello =>
        {
            if (hello.Hardware is not null)
            {
                ApplyHardware(hello.Hardware, notify: true);
            }
        };
        _runner.ReconnectCompleted += _ => ReconcileSubscriptionAfterReconnect();
    }

    public LiveProcessRow? FindProcess(int pid, uint generation)
        => _processMap.TryGetValue((pid, generation), out var row) ? row : null;

    public SectionMonitorStatus GetSectionStatus(MonitorSection section)
    {
        if (section == MonitorSection.Scratchpad)
        {
            return new SectionMonitorStatus(true, "ok", string.Empty);
        }
        return _sectionStatuses.TryGetValue(section, out var st)
            ? st
            : new SectionMonitorStatus(true, "ok", string.Empty);
    }

    /// <summary>
    /// Creates persistent <see cref="TableViewSource"/> wrappers for <see cref="Processes"/> and
    /// <see cref="Connections"/> with <see cref="TableViewSource.IsLiveShaping"/> disabled and no
    /// active default <c>Sort(...)</c> descriptor.
    ///
    /// In <c>Microsoft.UI.Xaml.Controls.Tabular.dll</c> (WinAppSDK 2.7.1-experimental), enabling
    /// <c>IsLiveShaping</c> queues a full <c>TableViewSource::Rebuild()</c> (<c>Clear()</c> +
    /// <c>CollectionChange::Reset</c>) on every 2s tick, and keeping any <c>Sort</c> active causes
    /// <c>TableViewSource::OnVectorChanged</c> to bypass O(1) incremental <c>ItemInserted</c>/<c>ItemRemoved</c>
    /// updates and invoke <c>Rebuild()</c> + <c>Reset</c> synchronously on every individual <c>Add</c>/<c>RemoveAt</c>
    /// — leaking native memory on every reset. Pre-ordering <see cref="Processes"/> (by <see cref="LiveProcessRow.PrivateKb"/>
    /// descending) and <see cref="Connections"/> (by <see cref="LiveConnectionRow.State"/> ascending) in C# keeps
    /// default live updates on the zero-reset incremental path while preserving interactive column-header sorting,
    /// filtering, Tree (<c>ParentBy</c>), and Grouping (<c>GroupBy</c>).
    /// </summary>
    public void EnsureTableSourcesInitialized()
    {
        if (ProcessTableSource is null)
        {
            ProcessTableSource = TableViewSource.From(Processes);
            ProcessTableSource.IsLiveShaping = false;
        }

        if (ConnectionsTableSource is null)
        {
            ConnectionsTableSource = TableViewSource.From(Connections);
            ConnectionsTableSource.IsLiveShaping = false;
        }
    }

    public void Attach()
    {
        if (_subscriptionState == MonitorSubscriptionState.Disposed) return;
        try
        {
            EnsureTableSourcesInitialized();
        }
        catch (COMException)
        {
            // WinUI Tabular COM activation is unavailable in headless test hosts;
            // LiveMonitorPage calls EnsureTableSourcesInitialized() directly on the UI thread.
        }
        long seq = ++_intentSeq;
        _pendingDetachStop = false;
        _attachCount++;
        UpdateSubscriptionState();
        if (_attachCount == 1)
        {
            _ = PushMonitorSubscriptionAsync(_activeSection, _isPaused, seq);
        }
    }

    public void Detach()
    {
        if (_attachCount > 0) _attachCount--;
        if (_attachCount == 0 && _subscriptionState != MonitorSubscriptionState.Disposed)
        {
            long seq = ++_intentSeq;
            _pendingRefreshSection = null;
            _lastConfirmedIntentSeq = seq;
            _lastConfirmedSection = _activeSection;
            _lastConfirmedPaused = _isPaused;
            _pendingDetachStop = true;
            UpdateSubscriptionState();
            _runner.ClearCachedMonitorSubscription();
            _ = PushDetachStopAsync(seq);
        }
    }

    public Task<bool> SetPausedAsync(bool paused)
    {
        if (_isPaused == paused) return Task.FromResult(true);
        return CommitMonitorIntentAsync(_activeSection, paused, clearPendingRefresh: !paused);
    }

    public Task<bool> SetActiveSectionAsync(MonitorSection section)
    {
        if (_activeSection == section) return Task.FromResult(true);
        return CommitMonitorIntentAsync(section, _isPaused, clearPendingRefresh: true);
    }

    private async Task<bool> CommitMonitorIntentAsync(
        MonitorSection nextSection,
        bool nextPaused,
        bool clearPendingRefresh)
    {
        long seq = ++_intentSeq;
        _activeSection = nextSection;
        _isPaused = nextPaused;
        if (clearPendingRefresh)
        {
            _pendingRefreshSection = null;
        }
        UpdateSubscriptionState();

        if (_attachCount == 0 || _subscriptionState == MonitorSubscriptionState.Disposed)
        {
            _lastConfirmedIntentSeq = seq;
            _lastConfirmedSection = _activeSection;
            _lastConfirmedPaused = _isPaused;
            return true;
        }

        bool ok = await PushMonitorSubscriptionAsync(_activeSection, _isPaused, seq);
        if (!ok && seq == _intentSeq)
        {
            _activeSection = _lastConfirmedSection;
            _isPaused = _lastConfirmedPaused;
            _pendingRefreshSection = null;
            UpdateSubscriptionState();
            TelemetryUpdated?.Invoke(this, EventArgs.Empty);
        }
        return ok;
    }

    public async Task<bool> RefreshOnceAsync()
    {
        if (_subscriptionState == MonitorSubscriptionState.Disposed || _activeSection == MonitorSection.Scratchpad)
        {
            return false;
        }

        MonitorSection requestedSection = _activeSection;
        long intentAtStart = _intentSeq;
        if (_isPaused)
        {
            _pendingRefreshSection = requestedSection;
            UpdateSubscriptionState();
        }

        var reply = await _runner.RefreshMonitorAsync();
        if (!reply.Ok && intentAtStart == _intentSeq && _pendingRefreshSection == requestedSection)
        {
            _pendingRefreshSection = null;
            UpdateSubscriptionState();
        }
        return reply.Ok;
    }

    private void UpdateSubscriptionState()
    {
        if (_subscriptionState == MonitorSubscriptionState.Disposed) return;

        bool hasPendingRefresh = _isPaused
            && _pendingRefreshSection is MonitorSection reqSec
            && reqSec == _activeSection
            && _activeSection != MonitorSection.Scratchpad;

        if (_attachCount == 0)
        {
            _subscriptionState = hasPendingRefresh
                ? MonitorSubscriptionState.PausedRefreshing
                : MonitorSubscriptionState.Detached;
        }
        else if (_activeSection == MonitorSection.Scratchpad)
        {
            _subscriptionState = MonitorSubscriptionState.Idle;
        }
        else if (_isPaused)
        {
            _subscriptionState = hasPendingRefresh
                ? MonitorSubscriptionState.PausedRefreshing
                : MonitorSubscriptionState.Paused;
        }
        else
        {
            _subscriptionState = MonitorSubscriptionState.Active;
        }
    }

    private void ReconcileSubscriptionAfterReconnect()
    {
        var confirmed = _runner.GetConfirmedMonitorSubscription();
        if (_subscriptionState == MonitorSubscriptionState.Disposed || _attachCount == 0)
        {
            if (RequiresDetachedStopOnReconnect(confirmed))
            {
                _runner.ClearCachedMonitorSubscription();
                _ = PushDetachStopAsync(_intentSeq);
            }
            return;
        }

        string? desiredSection = ToWireSection(_activeSection);
        bool desiredHasSub = desiredSection is not null;
        bool desiredPaused = desiredHasSub && _isPaused;

        bool matches = confirmed.HasSubscription == desiredHasSub
            && (!desiredHasSub
                || (string.Equals(confirmed.Section, desiredSection, StringComparison.OrdinalIgnoreCase)
                    && confirmed.Paused == desiredPaused));

        if (matches)
        {
            if (_intentSeq >= _lastConfirmedIntentSeq)
            {
                _lastConfirmedIntentSeq = _intentSeq;
                _lastConfirmedSection = _activeSection;
                _lastConfirmedPaused = _isPaused;
            }
            return;
        }

        _ = PushMonitorSubscriptionAsync(_activeSection, _isPaused, _intentSeq);
    }

    private bool RequiresDetachedStopOnReconnect(MonitorSubscriptionSnapshot confirmed)
        => _pendingDetachStop
        || confirmed.HasSubscription
        || _runner.LastReconnectReplayedMonitor;

    private static string? ToWireSection(MonitorSection section) => section switch
    {
        MonitorSection.Processes => "processes",
        MonitorSection.Connections => "connections",
        _ => null
    };

    private async Task<bool> PushMonitorSubscriptionAsync(MonitorSection targetSection, bool targetPaused, long intentSeq)
    {
        string? section = ToWireSection(targetSection);
        bool ok = await _runner.SetMonitorAsync(section, targetPaused);
        if (ok && intentSeq >= _lastConfirmedIntentSeq && _subscriptionState != MonitorSubscriptionState.Disposed)
        {
            _lastConfirmedIntentSeq = intentSeq;
            _lastConfirmedSection = targetSection;
            _lastConfirmedPaused = targetPaused;
        }
        return ok;
    }

    private async Task PushDetachStopAsync(long intentSeq)
    {
        bool ok = await _runner.SetMonitorAsync(null, false);
        if (ok && intentSeq == _intentSeq && _attachCount == 0)
        {
            _pendingDetachStop = false;
        }
    }

    private void ApplyHardware(RunnerHardwareInfo hw, bool notify)
    {
        if (hw.PhysicalMemoryGb is double gb && gb > 0)
        {
            PhysicalMemoryGb = gb;
        }
        if (hw.LogicalCores is int cores && cores > 0)
        {
            LogicalCores = cores;
        }
        if (!string.IsNullOrWhiteSpace(hw.ProcessorModel))
        {
            ProcessorModel = hw.ProcessorModel;
        }

        if (notify)
        {
            TelemetryUpdated?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ApplyStatusEvent(RunnerMonitorStatusEvent ev)
    {
        var targetSection = ResolveStatusSection(ev);
        if (targetSection == MonitorSection.Scratchpad) return;

        bool hasTools = ev.State is "ok" or "paused";
        _sectionStatuses[targetSection] = new SectionMonitorStatus(hasTools, ev.State, ev.Message);

        if (!hasTools
            && _pendingRefreshSection == targetSection
            && !IsPartialProcessesStatusError(targetSection, ev))
        {
            _pendingRefreshSection = null;
            UpdateSubscriptionState();
        }

        TelemetryUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsPartialProcessesStatusError(MonitorSection targetSection, RunnerMonitorStatusEvent ev)
    {
        if (targetSection != MonitorSection.Processes)
        {
            return false;
        }

        string tool = ev.Tool?.Trim() ?? string.Empty;
        return tool.Equals("psinfo", StringComparison.OrdinalIgnoreCase)
            || tool.Equals("pslist -t", StringComparison.OrdinalIgnoreCase);
    }

    private MonitorSection ResolveStatusSection(RunnerMonitorStatusEvent ev)
    {
        if (!string.IsNullOrWhiteSpace(ev.Section))
        {
            if (ev.Section.Equals("connections", StringComparison.OrdinalIgnoreCase))
            {
                return MonitorSection.Connections;
            }
            if (ev.Section.Equals("processes", StringComparison.OrdinalIgnoreCase))
            {
                return MonitorSection.Processes;
            }
            if (ev.Section.Equals("scratchpad", StringComparison.OrdinalIgnoreCase))
            {
                return MonitorSection.Scratchpad;
            }
        }

        if (!string.IsNullOrEmpty(ev.Tool))
        {
            if (ev.Tool.Equals("tcpvcon", StringComparison.OrdinalIgnoreCase) ||
                ev.Tool.Equals("TCPView", StringComparison.OrdinalIgnoreCase))
            {
                return MonitorSection.Connections;
            }
            if (ev.Tool.Equals("pslist", StringComparison.OrdinalIgnoreCase) ||
                ev.Tool.Equals("PsList", StringComparison.OrdinalIgnoreCase) ||
                ev.Tool.Equals("PsInfo", StringComparison.OrdinalIgnoreCase) ||
                ev.Tool.Equals("psinfo", StringComparison.OrdinalIgnoreCase))
            {
                return MonitorSection.Processes;
            }
        }
        return _activeSection;
    }

    private void ApplyProcessesEvent(RunnerMonitorProcessesEvent ev)
    {
        if (_subscriptionState == MonitorSubscriptionState.Disposed)
        {
            return;
        }
        if (_isPaused)
        {
            if (_pendingRefreshSection != MonitorSection.Processes)
            {
                return;
            }
            _pendingRefreshSection = null;
            UpdateSubscriptionState();
        }

        if (!_sectionStatuses.TryGetValue(MonitorSection.Processes, out var currentStatus)
            || string.IsNullOrEmpty(currentStatus.State))
        {
            _sectionStatuses[MonitorSection.Processes] = new SectionMonitorStatus(true, "ok", string.Empty);
        }

        if (ev.PhysicalMemoryGb is double phys && phys > 0)
        {
            PhysicalMemoryGb = phys;
        }

        LatestPrivateMemoryGb = ev.TotalPrivateGb;
        LatestPrivateMemoryPercent = ev.PrivateMemoryPercent;
        if (ev.SystemCpuPercent is double cpu)
        {
            LatestCpuPercent = cpu;
        }

        _liveKeysScratch.Clear();
        _rawParentsScratch.Clear();
        foreach (var dto in ev.Rows)
        {
            _liveKeysScratch.Add((dto.Pid, dto.Gen));
            _rawParentsScratch[dto.Pid] = dto.ParentPid;
        }

        for (int i = Processes.Count - 1; i >= 0; i--)
        {
            var key = (Processes[i].Pid, Processes[i].Generation);
            if (!_liveKeysScratch.Contains(key))
            {
                Processes.RemoveAt(i);
                _processMap.Remove(key);
            }
        }

        // Add or mutate existing (Pid, Gen) rows in-place; maintain default PrivateKb-descending order
        // via incremental Insert/Add (never Move/Reset) so TableViewSource stays on its O(1) incremental path.
        _newProcessRowsScratch.Clear();
        foreach (var dto in ev.Rows)
        {
            int? safeParent = ResolveAcyclicParent(dto.Pid, _rawParentsScratch, _cycleVisitedScratch);
            var key = (dto.Pid, dto.Gen);

            if (_processMap.TryGetValue(key, out var existing))
            {
                existing.Update(
                    dto.Name,
                    safeParent,
                    dto.Depth,
                    dto.Priority,
                    dto.Threads,
                    dto.Handles,
                    dto.PrivateKb,
                    dto.WorkingSetKb,
                    dto.CpuPercent,
                    dto.CpuSeconds,
                    dto.CpuTime);
            }
            else
            {
                var row = new LiveProcessRow { Pid = dto.Pid, Generation = dto.Gen };
                row.Update(
                    dto.Name,
                    safeParent,
                    dto.Depth,
                    dto.Priority,
                    dto.Threads,
                    dto.Handles,
                    dto.PrivateKb,
                    dto.WorkingSetKb,
                    dto.CpuPercent,
                    dto.CpuSeconds,
                    dto.CpuTime);
                _processMap[key] = row;
                _newProcessRowsScratch.Add(row);
            }
        }

        if (_newProcessRowsScratch.Count > 0)
        {
            if (Processes.Count == 0)
            {
                if (_newProcessRowsScratch.Count > 1)
                {
                    _newProcessRowsScratch.Sort(CompareProcessDefaultOrder);
                }
                for (int i = 0; i < _newProcessRowsScratch.Count; i++)
                {
                    Processes.Add(_newProcessRowsScratch[i]);
                }
            }
            else
            {
                for (int i = 0; i < _newProcessRowsScratch.Count; i++)
                {
                    var row = _newProcessRowsScratch[i];
                    Processes.Insert(FindProcessInsertIndex(row), row);
                }
            }
            _newProcessRowsScratch.Clear();
        }

        UpdateTopPrivateConsumersInPlace(ev.TopPrivateConsumers);

        if (ev.SystemCpuPercent is double measuredCpu)
        {
            if (TimeLabels.Count >= MaxTelemetryPoints)
            {
                TimeLabels.RemoveAt(0);
                CpuHistory.RemoveAt(0);
                PrivateMemoryHistory.RemoveAt(0);
            }

            TimeLabels.Add(ev.Timestamp);
            CpuHistory.Add(measuredCpu);
            PrivateMemoryHistory.Add(ev.PrivateMemoryPercent is double privPct ? privPct : double.NaN);
        }

        TelemetryUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateTopPrivateConsumersInPlace(List<RunnerMemoryBarDto> incoming)
    {
        int count = incoming.Count;
        bool unchanged = count == TopProcessNames.Count && count == TopProcessMemoryMb.Count;
        if (unchanged)
        {
            for (int i = 0; i < count; i++)
            {
                if (!string.Equals(TopProcessNames[i], incoming[i].Label, StringComparison.Ordinal)
                    || Math.Abs(TopProcessMemoryMb[i] - incoming[i].ValueMb) > 1e-6)
                {
                    unchanged = false;
                    break;
                }
            }
        }

        if (unchanged)
        {
            return;
        }

        var bars = new TelemetryBarItem[count];
        for (int i = 0; i < count; i++)
        {
            bars[i] = new TelemetryBarItem(incoming[i].Label, incoming[i].ValueMb);
        }
        TopPrivateConsumers = bars;

        int shared = Math.Min(TopProcessNames.Count, count);
        for (int i = 0; i < shared; i++)
        {
            if (!string.Equals(TopProcessNames[i], incoming[i].Label, StringComparison.Ordinal))
            {
                TopProcessNames[i] = incoming[i].Label;
            }
            if (Math.Abs(TopProcessMemoryMb[i] - incoming[i].ValueMb) > 1e-6)
            {
                TopProcessMemoryMb[i] = incoming[i].ValueMb;
            }
        }

        for (int i = shared; i < count; i++)
        {
            TopProcessNames.Add(incoming[i].Label);
            TopProcessMemoryMb.Add(incoming[i].ValueMb);
        }

        while (TopProcessNames.Count > count)
        {
            TopProcessNames.RemoveAt(TopProcessNames.Count - 1);
        }
        while (TopProcessMemoryMb.Count > count)
        {
            TopProcessMemoryMb.RemoveAt(TopProcessMemoryMb.Count - 1);
        }
    }

    private static int? ResolveAcyclicParent(
        int pid,
        Dictionary<int, int?> rawParents,
        HashSet<int> visited)
    {
        if (!rawParents.TryGetValue(pid, out int? immediateParent)
            || immediateParent is not int pp
            || pp == pid
            || !rawParents.ContainsKey(pp))
        {
            return null;
        }

        visited.Clear();
        visited.Add(pid);
        int? cur = pp;
        int steps = 0;
        while (cur is int ancestor && steps < MaxParentChainDepth)
        {
            if (!visited.Add(ancestor))
            {
                return null;
            }
            if (!rawParents.TryGetValue(ancestor, out cur))
            {
                break;
            }
            steps++;
        }

        return steps >= MaxParentChainDepth ? null : pp;
    }

    private void ApplyEndpointsEvent(RunnerMonitorEndpointsEvent ev)
    {
        if (_subscriptionState == MonitorSubscriptionState.Disposed)
        {
            return;
        }
        if (_isPaused)
        {
            if (_pendingRefreshSection != MonitorSection.Connections)
            {
                return;
            }
            _pendingRefreshSection = null;
            UpdateSubscriptionState();
        }

        _sectionStatuses[MonitorSection.Connections] = new SectionMonitorStatus(true, "ok", string.Empty);

        TotalRawEndpoints = ev.TotalRawRows;
        Ipv6RawEndpoints = ev.Ipv6RawRows;

        _seenConnKeysScratch.Clear();
        foreach (var dto in ev.Rows)
        {
            _seenConnKeysScratch.Add(dto.Key);
        }

        for (int i = Connections.Count - 1; i >= 0; i--)
        {
            var key = Connections[i].Key;
            if (!_seenConnKeysScratch.Contains(key))
            {
                Connections.RemoveAt(i);
                _connectionMap.Remove(key);
            }
        }
        _seenConnKeysScratch.Clear();

        _newConnectionRowsScratch.Clear();
        foreach (var dto in ev.Rows)
        {
            if (_connectionMap.TryGetValue(dto.Key, out var existing))
            {
                existing.Update(
                    dto.Protocol,
                    dto.ProcessName,
                    dto.Pid,
                    dto.State,
                    dto.LocalAddress,
                    dto.RemoteAddress,
                    dto.Count);
            }
            else
            {
                var row = new LiveConnectionRow { Key = dto.Key };
                row.Update(
                    dto.Protocol,
                    dto.ProcessName,
                    dto.Pid,
                    dto.State,
                    dto.LocalAddress,
                    dto.RemoteAddress,
                    dto.Count);
                _connectionMap[dto.Key] = row;
                _newConnectionRowsScratch.Add(row);
            }
        }

        if (_newConnectionRowsScratch.Count > 0)
        {
            if (Connections.Count == 0)
            {
                if (_newConnectionRowsScratch.Count > 1)
                {
                    _newConnectionRowsScratch.Sort(CompareConnectionDefaultOrder);
                }
                for (int i = 0; i < _newConnectionRowsScratch.Count; i++)
                {
                    Connections.Add(_newConnectionRowsScratch[i]);
                }
            }
            else
            {
                for (int i = 0; i < _newConnectionRowsScratch.Count; i++)
                {
                    var row = _newConnectionRowsScratch[i];
                    Connections.Insert(FindConnectionInsertIndex(row), row);
                }
            }
            _newConnectionRowsScratch.Clear();
        }

        TelemetryUpdated?.Invoke(this, EventArgs.Empty);
    }

    private static int CompareProcessDefaultOrder(LiveProcessRow a, LiveProcessRow b)
    {
        int cmp = b.PrivateKb.CompareTo(a.PrivateKb);
        if (cmp != 0) return cmp;
        cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (cmp != 0) return cmp;
        cmp = a.Pid.CompareTo(b.Pid);
        if (cmp != 0) return cmp;
        return a.Generation.CompareTo(b.Generation);
    }

    private int FindProcessInsertIndex(LiveProcessRow row)
    {
        int count = Processes.Count;
        for (int i = 0; i < count; i++)
        {
            if (CompareProcessDefaultOrder(row, Processes[i]) < 0)
            {
                return i;
            }
        }
        return count;
    }

    private static int CompareConnectionDefaultOrder(LiveConnectionRow a, LiveConnectionRow b)
    {
        int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.State, b.State);
        if (cmp != 0) return cmp;
        cmp = StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
        if (cmp != 0) return cmp;
        cmp = a.Pid.CompareTo(b.Pid);
        if (cmp != 0) return cmp;
        return StringComparer.OrdinalIgnoreCase.Compare(a.Key, b.Key);
    }

    private int FindConnectionInsertIndex(LiveConnectionRow row)
    {
        int count = Connections.Count;
        for (int i = 0; i < count; i++)
        {
            if (CompareConnectionDefaultOrder(row, Connections[i]) < 0)
            {
                return i;
            }
        }
        return count;
    }

    public void Dispose()
    {
        if (_subscriptionState == MonitorSubscriptionState.Disposed) return;
        _intentSeq++;
        bool wasAttached = _attachCount > 0;
        _attachCount = 0;
        _pendingRefreshSection = null;
        _subscriptionState = MonitorSubscriptionState.Disposed;
        if (wasAttached)
        {
            _runner.ClearCachedMonitorSubscription();
            _ = _runner.SetMonitorAsync(null, false);
        }
    }
}
