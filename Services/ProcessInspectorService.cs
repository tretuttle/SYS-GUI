using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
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
    Overview,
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
    Cancelled,
    Error
}

public enum ProcessSignatureIcon
{
    Neutral,
    Verified,
    Unsigned,
    NotConfirmed
}

public enum ProcessInspectorNoticeSeverity
{
    Informational,
    Warning,
    Error
}

public enum ProcessInspectorNoticeAction
{
    RestartAsAdministrator,
    OpenSettings,
    Retry
}

public sealed record ProcessInspectorNotice(
    ProcessInspectorNoticeSeverity Severity,
    string Title,
    string Message,
    ProcessInspectorNoticeAction? Action);

/// <param name="Tab">The tab the notice is for, or null for the drawer header.</param>
/// <param name="ErrorCode">For the header of a ready session, why the last attempt to end the process failed.</param>
/// <param name="Signature">What a ready Overview tab says about the program's file.</param>
/// <param name="FailureDetail">What the runner said about the tab's last failed load.</param>
public readonly record struct ProcessInspectorFacts(
    ProcessInspectorState Session,
    ProcessInspectorTab? Tab,
    ProcessInspectorTabState TabState,
    ProcessInspectRestriction Restriction,
    bool IsElevated,
    string? ErrorCode,
    RunnerInspectSignatureDto? Signature = null,
    string? FailureDetail = null,
    bool IsTree = false)
{
    internal bool IsFailedEnd => this is { Tab: null, Session: ProcessInspectorState.Ready, ErrorCode: not null };
}

/// <summary>Holds the command line, or the reason there is none to show. Exactly one is set.</summary>
public readonly record struct ProcessCommandLine(string? Text, string? UnavailableReason);

public readonly record struct ProcessTreeEntry(string Name, int Pid)
{
    /// <summary>True for a process that SysHub never ends. "End tree" is refused when its tree contains one.</summary>
    public bool IsProtected { get; init; }

    internal string Label => string.IsNullOrWhiteSpace(Name) ? $"PID {Pid}" : $"{Name} (PID {Pid})";
}

/// <summary>The text of the "End tree" confirmation. A refused tree has nothing to confirm.</summary>
public readonly record struct EndTreeConfirmation(string Body, bool IsRefused)
{
    private const int MaxListed = 10;

    /// <param name="entries">What SysHub last saw of the tree, parents first.</param>
    /// <param name="isListUpdating">False when the entries come from a sample that no newer one will replace for now.</param>
    public static EndTreeConfirmation For(IReadOnlyList<ProcessTreeEntry> entries, bool isListUpdating)
    {
        var needed = entries.Where(entry => entry.IsProtected).Select(entry => entry.Label).ToList();
        var paragraphs = new List<string>
        {
            // The list can miss a child that the runner will find and end, so the text never treats it as complete.
            needed.Count > 0
                ? $"SysHub will refuse to end this tree, because Windows or SysHub itself depends on {string.Join(" and ", needed)}."
                : "Ending this tree ends every child process too, including any that started after SysHub last read the process list. Unsaved data will be lost."
        };
        if (!isListUpdating) paragraphs.Add("SysHub is not updating the process list right now, so what it shows here may be out of date.");
        if (entries.Count > 0)
        {
            var lines = entries.Take(MaxListed).Select(entry => entry.Label).Prepend("SysHub last saw:").ToList();
            if (entries.Count > MaxListed) lines.Add($"and {entries.Count - MaxListed:N0} more");
            paragraphs.Add(string.Join('\n', lines));
        }
        return new EndTreeConfirmation(string.Join("\n\n", paragraphs), needed.Count > 0);
    }
}

public static class ProcessInspectorNotices
{
    private sealed record Row(
        ProcessInspectorNoticeSeverity Severity,
        string Title,
        string Message,
        ProcessInspectorNoticeAction? Action = null,
        string CommandLineReason = "SysHub could not read the command line.");

    private static readonly Row Kernel = new(
        ProcessInspectorNoticeSeverity.Informational,
        "System process",
        "System (PID 4) is the Windows kernel. It has no program file, command line, or DLLs, and SysHub can't list its handles.",
        CommandLineReason: "The Windows kernel has no command line.");

    private static readonly Row ProtectedProcess = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Protected process",
        "Windows protects this process from other programs, so SysHub can't {0}.",
        CommandLineReason: "Windows hides the command line of this protected process.");

    private static readonly Row IdleProcess = new(
        ProcessInspectorNoticeSeverity.Informational,
        "System Idle Process",
        "PID 0 is not a real process. Windows uses it to count idle processor time, so there is nothing to inspect.",
        CommandLineReason: "PID 0 has no command line.");

    // Windows can hide from the runner that a process it refuses is protected, so advice to restart as administrator must
    // not promise a result.
    private static readonly Row ElevationRequired = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Access denied",
        "Windows did not let SysHub {0}. Restarting SysHub as administrator may help, unless Windows protects this process.",
        ProcessInspectorNoticeAction.RestartAsAdministrator,
        CommandLineReason: "Windows did not let SysHub read the command line without administrator access.");

    private static readonly Row AccessDenied = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Access denied",
        "Windows did not let SysHub {0}. Security software can cause this.",
        ProcessInspectorNoticeAction.Retry,
        CommandLineReason: "Windows did not let SysHub read the command line.");

    private static readonly Row PartlyProtected = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Protected process",
        "Windows protects this process from other programs, so some of its details may be missing.");

    private static readonly Row PartlyWithoutElevation = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Limited access",
        "Windows shows only part of this process without administrator access. Restarting SysHub as administrator may show the rest.",
        ProcessInspectorNoticeAction.RestartAsAdministrator);

    private static readonly Row PartlyDenied = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Limited access",
        "Windows did not give SysHub full access to this process, so some of its details may be missing. Security software can cause this.");

    private static readonly Row Exited = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Process exited",
        "This process is no longer running. Everything SysHub read before it exited is still shown here.",
        CommandLineReason: "SysHub did not read a command line before this process exited.");

    private static readonly Row ExitedTooSoon = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Process exited",
        "This process exited before SysHub could {0}.");

    private static readonly Row EulaRequired = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Sysinternals EULA not accepted",
        "SysHub can't {0} until the Sysinternals EULA is accepted. You can turn on automatic acceptance in Settings.",
        ProcessInspectorNoticeAction.OpenSettings);

    private static readonly Row MissingTool = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Sysinternals Suite needed",
        "SysHub can't {0} because a Sysinternals tool is missing. Installing Sysinternals Suite fixes this.",
        ProcessInspectorNoticeAction.OpenSettings);

    private static readonly Row Cancelled = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Cancelled",
        "You cancelled before SysHub could {0}.",
        ProcessInspectorNoticeAction.Retry);

    private static readonly Row TimedOut = new(
        ProcessInspectorNoticeSeverity.Error,
        "Took too long",
        "SysHub took too long to {0} and stopped.",
        ProcessInspectorNoticeAction.Retry);

    private static readonly Row EndTimedOut = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Took too long",
        "SysHub took too long waiting for an answer, so it can't tell whether this process ended. It may still close.");

    private static readonly Row EndTreeTimedOut = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Took too long",
        "SysHub took too long waiting for an answer, so it can't tell whether this process tree ended. Part of it may have ended.");

    private static readonly Row Disconnected = new(
        ProcessInspectorNoticeSeverity.Error,
        "Connection lost",
        "SysHub lost its connection to its background service before it could {0}.",
        ProcessInspectorNoticeAction.Retry);

    private static readonly Row EndUnknown = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Connection lost",
        "SysHub lost its connection to its background service, so it can't tell whether this process ended. It may still close.");

    private static readonly Row EndTreeUnknown = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Connection lost",
        "SysHub lost its connection to its background service, so it can't tell whether this process tree ended. Part of it may have ended.");

    private static readonly Row EndRefused = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Can't end this process",
        "SysHub won't end a process that Windows or SysHub itself depends on.");

    private static readonly Row EndNotConfirmed = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Nothing was ended",
        "SysHub could not confirm that this is still the same process, so it ended nothing.");

    private static readonly Row TreeProtected = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Can't end this tree",
        "SysHub ended nothing, because this process tree contains a process that Windows or SysHub itself depends on.");

    private static readonly Row TreeIncomplete = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Process tree not fully ended",
        "Windows did not let SysHub end this whole process tree. Part of it may have ended.");

    private static readonly Row TreeNeedsElevation = TreeIncomplete with
    {
        Message = TreeIncomplete.Message + " Restarting SysHub as administrator may help, unless Windows protects the rest of it.",
        Action = ProcessInspectorNoticeAction.RestartAsAdministrator
    };

    private static readonly Row Failed = new(
        ProcessInspectorNoticeSeverity.Error,
        "Could not finish",
        "SysHub could not {0}. {2}",
        ProcessInspectorNoticeAction.Retry);

    private static readonly Row EndTreeFailed = new(
        ProcessInspectorNoticeSeverity.Error,
        "Could not finish",
        "SysHub could not end this whole process tree. Part of it may have ended.");

    private static readonly Row Unsigned = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Not signed",
        "This program has no digital signature, so Windows can't confirm who published it.");

    private static readonly Row SignatureNotConfirmed = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Signature not confirmed",
        "Windows could not confirm this program's digital signature. {1}");

    private static readonly Row RunningFileNotConfirmed = new(
        ProcessInspectorNoticeSeverity.Informational,
        "Signed file, not confirmed for this process",
        "The file at this program's path is signed, but Windows did not let SysHub confirm that this process runs that file.");

    private static readonly Row UnsignedFileNotConfirmed = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Unsigned file, not confirmed for this process",
        "The file at this program's path has no digital signature, and Windows did not let SysHub confirm that this process runs that file.");

    private static readonly Row SignatureAndFileNotConfirmed = new(
        ProcessInspectorNoticeSeverity.Warning,
        "Signature not confirmed",
        "Windows could not confirm the digital signature of the file at this program's path, or that this process runs that file. {1}");

    public static ProcessInspectorNotice? For(ProcessInspectorFacts facts)
    {
        var (outcome, attempt) = facts.Tab switch
        {
            ProcessInspectorTab.Overview => (TabOutcome(facts), "check this program's signature"),
            ProcessInspectorTab.Dlls => (TabOutcome(facts), "list this process's DLLs"),
            ProcessInspectorTab.Handles => (TabOutcome(facts), "list this process's open handles"),
            _ when facts.IsFailedEnd => (OutcomeOf(facts.ErrorCode), facts.IsTree ? "end this process tree" : "end this process"),
            _ => (SessionOutcome(facts), "inspect this process")
        };
        bool showsSignature = facts is { Tab: ProcessInspectorTab.Overview, TabState: ProcessInspectorTabState.Ready };
        if ((showsSignature ? RowFor(facts.Signature) : RowFor(outcome, facts)) is not { } row) return null;

        // Ending a process always goes through its own confirmation, never through a notice.
        var action = facts.IsFailedEnd && row.Action == ProcessInspectorNoticeAction.Retry ? null : row.Action;
        string message = string.Format(row.Message, attempt, facts.Signature?.Verified, facts.FailureDetail).TrimEnd();
        return new ProcessInspectorNotice(row.Severity, row.Title, message, action);
    }

    public static ProcessCommandLine DescribeCommandLine(string? commandLine, ProcessInspectorFacts facts)
    {
        if (!string.IsNullOrWhiteSpace(commandLine)) return new ProcessCommandLine(commandLine, null);
        string reason = RowFor(SessionOutcome(facts), facts)?.CommandLineReason
            ?? (facts.Session == ProcessInspectorState.Loading
                ? "Reading the command line."
                : "Windows reported no command line for this process.");
        return new ProcessCommandLine(null, reason);
    }

    /// <summary>The state a tab settles in when the session itself rules out loading it, or null when it can load.</summary>
    internal static ProcessInspectorTabState? BlockedTabState(
        ProcessInspectorState session,
        ProcessInspectorTab tab,
        ProcessInspectRestriction restriction) => session switch
    {
        ProcessInspectorState.Exited => ProcessInspectorTabState.Exited,
        ProcessInspectorState.AccessDenied => ProcessInspectorTabState.AccessDenied,
        ProcessInspectorState.MissingTool => ProcessInspectorTabState.MissingTool,
        ProcessInspectorState.Error => ProcessInspectorTabState.Error,
        // Every other restriction can still return rows, so the runner has to be asked.
        ProcessInspectorState.Ready when tab != ProcessInspectorTab.Overview && restriction == ProcessInspectRestriction.Kernel
            => ProcessInspectorTabState.AccessDenied,
        _ => null
    };

    internal static ProcessInspectorTabState OutcomeOf(string? errorCode) => errorCode switch
    {
        "process_exited" or "exited" or "pid_reused" => ProcessInspectorTabState.Exited,
        "access_denied" => ProcessInspectorTabState.AccessDenied,
        "missing_tool" or "eula_required" => ProcessInspectorTabState.MissingTool,
        "session_cancelled" => ProcessInspectorTabState.Cancelled,
        _ => ProcessInspectorTabState.Error
    };

    // As an outcome, Ready means SysHub is showing what Windows let it read, which may not be everything.
    private static ProcessInspectorTabState TabOutcome(ProcessInspectorFacts facts)
    {
        bool showsData = facts.TabState is ProcessInspectorTabState.Ready or ProcessInspectorTabState.TruncatedReady;
        if (!showsData) return facts.TabState;

        // The header explains a session that has ended.
        return facts.Session == ProcessInspectorState.Ready ? ProcessInspectorTabState.Ready : ProcessInspectorTabState.Idle;
    }

    private static ProcessInspectorTabState SessionOutcome(ProcessInspectorFacts facts)
        => BlockedTabState(facts.Session, ProcessInspectorTab.Dlls, facts.Restriction)
            ?? (facts.Session == ProcessInspectorState.Ready ? ProcessInspectorTabState.Ready : ProcessInspectorTabState.Idle);

    private static Row? RowFor(ProcessInspectorTabState outcome, ProcessInspectorFacts facts)
        => (outcome, facts.Restriction, facts.ErrorCode) switch
        {
            (ProcessInspectorTabState.Ready, ProcessInspectRestriction.None, _) => null,
            (ProcessInspectorTabState.Ready, ProcessInspectRestriction.ProtectedProcess, _) => PartlyProtected,
            (ProcessInspectorTabState.Ready, ProcessInspectRestriction.ElevationRequired, _) when !facts.IsElevated => PartlyWithoutElevation,
            (ProcessInspectorTabState.Ready, _, _) => PartlyDenied,
            (ProcessInspectorTabState.Exited, _, _) => facts.Tab is null ? Exited : ExitedTooSoon,
            (ProcessInspectorTabState.AccessDenied, ProcessInspectRestriction.Kernel, _) => Kernel,
            (ProcessInspectorTabState.AccessDenied, ProcessInspectRestriction.ProtectedProcess, _) => ProtectedProcess,
            (ProcessInspectorTabState.AccessDenied, ProcessInspectRestriction.AccessDenied, _) => AccessDenied,
            (ProcessInspectorTabState.AccessDenied, _, _) => facts.IsElevated ? AccessDenied : ElevationRequired,
            (ProcessInspectorTabState.MissingTool, _, "eula_required") => EulaRequired,
            (ProcessInspectorTabState.MissingTool, _, _) => MissingTool,
            (ProcessInspectorTabState.Cancelled, _, _) => Cancelled,
            (ProcessInspectorTabState.Error, _, "invalid_pid") => IdleProcess,
            (ProcessInspectorTabState.Error, _, "protected_pid") => EndRefused,
            (ProcessInspectorTabState.Error, _, "not_confirmed") => EndNotConfirmed,
            (ProcessInspectorTabState.Error, _, "tree_protected") => TreeProtected,
            (ProcessInspectorTabState.Error, ProcessInspectRestriction.None or ProcessInspectRestriction.ElevationRequired, "tree_incomplete")
                when !facts.IsElevated => TreeNeedsElevation,
            (ProcessInspectorTabState.Error, _, "tree_incomplete") => TreeIncomplete,
            (ProcessInspectorTabState.Error, _, "timeout") => facts.IsFailedEnd
                ? (facts.IsTree ? EndTreeTimedOut : EndTimedOut)
                : TimedOut,
            (ProcessInspectorTabState.Error, _, "disconnected") => facts.IsFailedEnd
                ? (facts.IsTree ? EndTreeUnknown : EndUnknown)
                : Disconnected,
            (ProcessInspectorTabState.Error, _, _) => facts is { IsFailedEnd: true, IsTree: true } ? EndTreeFailed : Failed,
            _ => null
        };

    private static Row? RowFor(RunnerInspectSignatureDto? signature) => (signature?.Verdict, signature?.RunningFileNotConfirmed) switch
    {
        (ProcessSignatureVerdict.Unsigned, true) => UnsignedFileNotConfirmed,
        (ProcessSignatureVerdict.Unsigned, _) => Unsigned,
        (ProcessSignatureVerdict.NotConfirmed, true) => SignatureAndFileNotConfirmed,
        (ProcessSignatureVerdict.NotConfirmed, _) => SignatureNotConfirmed,
        (ProcessSignatureVerdict.Signed, true) => RunningFileNotConfirmed,
        _ => null
    };

    /// <summary>
    /// The icon of the signature card. The check vouches for the process, so a signed file that Windows did not confirm as
    /// the running one gets the neutral icon, like a card that has no signature yet.
    /// </summary>
    public static ProcessSignatureIcon IconFor(RunnerInspectSignatureDto? signature)
        => (signature?.Verdict, signature?.RunningFileNotConfirmed) switch
        {
            (ProcessSignatureVerdict.Unsigned, _) => ProcessSignatureIcon.Unsigned,
            (ProcessSignatureVerdict.NotConfirmed, _) => ProcessSignatureIcon.NotConfirmed,
            (ProcessSignatureVerdict.Signed, not true) => ProcessSignatureIcon.Verified,
            _ => ProcessSignatureIcon.Neutral
        };

    /// <summary>
    /// Says who published the program, as far as Windows confirmed it. The verdict decides which name is shown. A file
    /// can claim any company, so that name never stands in for a missing signer.
    /// </summary>
    public static string DescribePublisher(RunnerInspectSignatureDto signature)
    {
        var (name, text) = (signature.Verdict, signature.RunningFileNotConfirmed) switch
        {
            (ProcessSignatureVerdict.Signed, true) => (signature.Publisher, "{0} signed the file at this program's path."),
            (ProcessSignatureVerdict.Signed, _) => (signature.Publisher, "Publisher: {0}"),
            (ProcessSignatureVerdict.Unsigned, _) => (signature.Company, "The file says it is from {0}. Nothing confirms that."),
            _ => (signature.Publisher, "The certificate names {0}, but Windows did not confirm it.")
        };
        return name is null ? "Unknown publisher" : string.Format(text, name);
    }
}

/// <summary>Replaces its rows with a single reset, because a filtered table rebuilds itself after every change.</summary>
internal sealed partial class InspectorRowCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> rows)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

public sealed class ProcessInspectorService : IDisposable
{
    public const int DefaultMaxHandleRows = 4000;

    private sealed class TabSlot(string facet)
    {
        private ProcessInspectorTabState? _captured;

        // A refresh reads only the tab on screen, so what the other tabs hold is stale until their next load.
        private bool _stale;

        public string Facet { get; } = facet;
        public ProcessInspectorTabState State { get; private set; }
        public string? ErrorCode { get; private set; }
        public string? FailureDetail { get; private set; }

        public bool IsLoadingOrCurrent => State == ProcessInspectorTabState.Loading
            || (!_stale && State is ProcessInspectorTabState.Ready or ProcessInspectorTabState.TruncatedReady);

        // The runner cancels every request filed under a session id, so each load gets an id of its own.
        public ulong? LoadId { get; set; }

        public void Set(ProcessInspectorTabState state, string? errorCode = null, string? failureDetail = null)
        {
            State = state;
            ErrorCode = errorCode;
            FailureDetail = failureDetail;
        }

        public void Capture(ProcessInspectorTabState state)
        {
            _captured = state;
            _stale = false;
            Set(state);
        }

        public void MarkStale()
        {
            _stale = true;
            if (State != ProcessInspectorTabState.Loading) Settle(ProcessInspectorTabState.Idle, null);
        }

        // Data already read from the process stays usable after a load is abandoned or the session ends.
        public void Settle(ProcessInspectorTabState state, string? errorCode)
        {
            if (_captured is { } captured) Set(captured);
            else Set(state, errorCode);
        }

        public void Clear()
        {
            _captured = null;
            _stale = false;
            Set(ProcessInspectorTabState.Idle);
        }
    }

    /// <summary>An End in flight. It outlives its session when the user leaves, so what settles it early is kept here.</summary>
    private sealed class PendingEnd(bool killTree)
    {
        public bool KillTree { get; } = killTree;
        /// <summary>Why the target must not be ended any more.</summary>
        public string? StopCode { get; set; }
    }

    // Listing a process that the runner spares is better than hiding one that it ends.
    private const double AgeToleranceSeconds = 1;

    private readonly RunnerClient _runner;
    private readonly SysinternalsMonitorStore _monitorStore;
    private readonly int _uiPid;
    private readonly TabSlot _overview = new("signature");
    private readonly TabSlot _dlls = new("dlls");
    private readonly TabSlot _handles = new("handles");
    private readonly InspectorRowCollection<RunnerInspectDllRowDto> _dllRows = new();
    private readonly InspectorRowCollection<RunnerInspectHandleRowDto> _handleRows = new();

    private ulong _sessionCounter;
    private CancellationTokenSource? _sessionCts;
    private long _sessionEpoch;
    private LiveProcessRow? _trackedRow;
    private bool _trackedRowChanged;
    private string? _unlistedCode;
    private PendingEnd? _pendingEnd;
    private bool _lastEndWasTree;
    private bool _wasWatching;
    private bool _unloaded;
    private bool _disposed;

    public ProcessInspectorState State { get; private set; } = ProcessInspectorState.Closed;
    public ulong CurrentSessionId { get; private set; }
    public ProcessInspectorTab ActiveTab { get; private set; }
    public int? TargetPid { get; private set; }
    public uint? TargetGeneration { get; private set; }
    public string? TargetCreationTime { get; private set; }
    public string TargetProcessName { get; private set; } = string.Empty;
    public ProcessInspectRestriction Restriction { get; private set; }
    public bool IsProtectedProcess { get; private set; }
    public bool IsKillInFlight => _pendingEnd is not null;

    public bool CanKill =>
        State == ProcessInspectorState.Ready
        && !IsProtectedProcess
        && !IsKillInFlight
        && TargetPid is int pid
        && !IsProtectedPid(pid);

    public string? ErrorCode { get; private set; }
    public ProcessInspectorNotice? HeaderNotice => ProcessInspectorNotices.For(FactsFor(null));
    public string? StatusMessage => HeaderNotice?.Message;

    /// <summary>The newest path of the program's file, or the path it started from while Windows gives no newer one.</summary>
    public string? ImagePath { get; private set; }
    public string? CommandLine { get; private set; }
    public ProcessCommandLine CommandLineInfo => ProcessInspectorNotices.DescribeCommandLine(CommandLine, FactsFor(null));

    /// <summary>
    /// The last verdict on the program's file. A check that fails leaves it alone, because a result without a verdict
    /// would read as an unsigned program. <see cref="GetNotice"/> and <see cref="GetFailureDetail"/> explain the failure.
    /// </summary>
    public RunnerInspectSignatureDto? Signature { get; private set; }
    public RunnerInspectCliCommandsDto? CliCommands { get; private set; }

    public ProcessInspectorTabState SignatureState => _overview.State;
    public ProcessInspectorTabState DllsState => _dlls.State;
    public ProcessInspectorTabState HandlesState => _handles.State;

    public string? DllsStatusMessage => GetNotice(ProcessInspectorTab.Dlls)?.Message;
    public string? DllsErrorCode => _dlls.ErrorCode;
    public int DllsTotalCount { get; private set; }
    public ObservableCollection<RunnerInspectDllRowDto> Dlls => _dllRows;

    public string? HandlesStatusMessage => GetNotice(ProcessInspectorTab.Handles)?.Message;
    public string? HandlesErrorCode => _handles.ErrorCode;
    public int HandlesTotalCount { get; private set; }
    public int HandlesReturnedCount { get; private set; }
    public bool HandlesTruncated { get; private set; }
    public IReadOnlyDictionary<string, int> HandleTypeCounts { get; private set; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    public ObservableCollection<RunnerInspectHandleRowDto> Handles => _handleRows;

    /// <summary>
    /// The target's latest live metrics. After the target exits, its last ones stay, unless the store has given its row to
    /// another program.
    /// </summary>
    public LiveProcessRow? LiveRow => _trackedRow is { } row && FitsName(TargetProcessName, row.Name) ? row : null;

    /// <summary>
    /// False while Live Monitor is paused or shows another section. No process is sampled then, so
    /// <see cref="LiveRow"/> stands still and an exit goes unnoticed. While the drawer is open, the next telemetry
    /// after a change raises <see cref="StateChanged"/>.
    /// </summary>
    public bool IsWatchingProcesses => _monitorStore is
    {
        IsPaused: false,
        ActiveSection: MonitorSection.Processes,
        SubscriptionState: MonitorSubscriptionState.Active
    };

    /// <summary>What to say beside the metrics of a running target that SysHub is not watching, or null.</summary>
    public string? NotWatchingText
    {
        get
        {
            if (IsWatchingProcesses || State is ProcessInspectorState.Closed or ProcessInspectorState.Exited) return null;
            string figures = LiveRow is null
                ? "It has no live figures to show."
                : "The CPU, memory, thread, and handle figures are the last ones it read.";
            return $"SysHub is not watching this process right now, so it won't notice if the process exits. {figures} "
                + "It watches the process while Live Monitor shows Processes and is not paused.";
        }
    }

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
        _runner.MonitorProcesses += HandleProcessSample;
        _runner.DisconnectedWithEpoch += HandleRunnerDisconnected;
        _runner.ConnectionLostPermanently += HandlePermanentDisconnect;
    }

    public ProcessInspectorTabState GetTabState(ProcessInspectorTab tab) => Slot(tab).State;

    public ProcessInspectorNotice? GetNotice(ProcessInspectorTab tab) => ProcessInspectorNotices.For(FactsFor(tab));

    /// <summary>
    /// The technical detail behind the tab's last failed load, or null when it did not fail. The text can name a
    /// Sysinternals tool, so it suits a tooltip. <see cref="GetNotice"/> has the explanation to show.
    /// </summary>
    public string? GetFailureDetail(ProcessInspectorTab tab) => Slot(tab).FailureDetail;

    private TabSlot Slot(ProcessInspectorTab tab) => tab switch
    {
        ProcessInspectorTab.Dlls => _dlls,
        ProcessInspectorTab.Handles => _handles,
        _ => _overview
    };

    private ProcessInspectorFacts FactsFor(ProcessInspectorTab? tab)
    {
        var slot = tab is { } shown ? Slot(shown) : null;
        return new ProcessInspectorFacts(
            State,
            tab,
            slot?.State ?? ProcessInspectorTabState.Idle,
            Restriction,
            _runner.IsElevated,
            slot is null ? ErrorCode : slot.ErrorCode,
            Signature,
            slot?.FailureDetail,
            IsTree: tab is null && _lastEndWasTree);
    }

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
        => InspectTargetAsync(row.Pid, row.Generation, row.Name, row, ct);

    /// <summary>
    /// Inspects a process by PID. When the live table does not list it, a target that has exited never counts as the
    /// same process, because its PID may belong to a new one by now. Generation 0 means that no process sample had it
    /// yet. The session then takes over the first row with its PID and name, and that row's generation. A process without
    /// a row has exited once a new sample does not list it.
    /// </summary>
    public Task InspectAsync(int pid, uint generation, string processName, CancellationToken ct = default)
        => InspectTargetAsync(pid, generation, processName ?? string.Empty, row: null, ct);

    /// <summary>
    /// Reloads what the active tab shows, and the other tabs when they are next opened. Everything on screen stays until
    /// newer data replaces it, and a process that has exited keeps all of it.
    /// </summary>
    public Task RefreshAsync(CancellationToken ct = default)
    {
        if (State == ProcessInspectorState.Exited) return Task.CompletedTask;

        // Inspecting again starts a new session, and that would lose the answer a loading session or an End waits for.
        bool mustKeepSession = State == ProcessInspectorState.Loading || IsKillInFlight;
        bool reloadsTabOnly = State == ProcessInspectorState.Ready
            && ActiveTab != ProcessInspectorTab.Overview
            && ProcessInspectorNotices.BlockedTabState(State, ActiveTab, Restriction) is null;
        if (!mustKeepSession && !reloadsTabOnly) return InspectAgainAsync(ct);
        MarkOtherTabsStale();
        ErrorCode = null;
        _lastEndWasTree = false;
        return EnsureTabLoadedAsync(ActiveTab, forceRefresh: true, ct);
    }

    private Task InspectAgainAsync(CancellationToken ct)
        => TargetPid is int pid && TargetGeneration is uint generation
            ? InspectTargetAsync(pid, generation, TargetProcessName, _trackedRow, ct)
            : Task.CompletedTask;

    private async Task InspectTargetAsync(int pid, uint generation, string processName, LiveProcessRow? row, CancellationToken ct)
    {
        if (_disposed) return;

        _unloaded = false;

        // The runner starts over at generation 1 when a PID comes back, so a different row is a different process.
        row ??= _monitorStore.FindProcess(pid, generation);
        bool isSameProcess = TargetPid == pid && TargetGeneration == generation && TargetProcessName == processName
            && (row is null ? State != ProcessInspectorState.Exited : ReferenceEquals(row, _trackedRow));
        if (isSameProcess && (State == ProcessInspectorState.Exited || IsKillInFlight)) return;

        CancelOverviewRequest();
        if (!isSameProcess)
        {
            ClearInspectPayload();
            TargetPid = pid;
            TargetGeneration = generation;
            TargetProcessName = processName;
            TrackRow(row);
        }

        ulong sessionId = ++_sessionCounter;
        CurrentSessionId = sessionId;
        _sessionEpoch = _runner.ConnectionEpoch;
        IsProtectedProcess = IsProtectedPid(pid);
        _pendingEnd = null;

        if (pid <= 0)
        {
            EndSession(ProcessInspectorState.Error, "invalid_pid");
            NotifyStateChanged();
            return;
        }

        State = ProcessInspectorState.Loading;
        ErrorCode = null;
        _lastEndWasTree = false;
        MarkOtherTabsStale();
        var shown = Slot(ActiveTab);
        DropLoad(shown);
        shown.Set(ProcessInspectorTabState.Loading);

        var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sessionCts = sessionCts;
        NotifyStateChanged();

        RunnerMonitorInspectReply? data;
        string errorCode;
        try
        {
            // Checking a signature takes seconds, so it is a load of the Overview tab and never holds up this request.
            (data, errorCode, _) = await RequestInspectAsync(sessionId, pid, generation, ["overview"], sessionCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (!IsSessionStillCurrent(sessionId) || State == ProcessInspectorState.Exited) return;

        if (data is null)
        {
            EndSession(MapShellErrorCode(errorCode), errorCode);
            NotifyStateChanged();
            return;
        }

        State = ProcessInspectorState.Ready;
        ApplyProcessState(pid, data);
        NotifyStateChanged();
        await LoadQueuedTabsAsync(ct);
    }

    public Task SelectTabAsync(ProcessInspectorTab tab, CancellationToken ct = default)
    {
        if (_disposed) return Task.CompletedTask;
        bool changed = ActiveTab != tab;
        ActiveTab = tab;
        var load = EnsureTabLoadedAsync(tab, ct: ct);
        if (changed) NotifyStateChanged();
        return load;
    }

    /// <summary>
    /// Loads a tab that has nothing to show yet, or that a refresh has left behind. What the tab shows stays until newer
    /// data replaces it. With <paramref name="forceRefresh"/> it loads the tab in any case, and when the process itself
    /// could not be inspected it inspects the process again first. A tab of an exited process, and the DLLs and handles
    /// of the kernel, never load.
    /// </summary>
    public Task EnsureTabLoadedAsync(ProcessInspectorTab tab, bool forceRefresh = false, CancellationToken ct = default)
    {
        var slot = Slot(tab);
        if (_disposed || _unloaded || (slot.IsLoadingOrCurrent && !forceRefresh)) return Task.CompletedTask;

        if (State == ProcessInspectorState.Loading)
        {
            slot.Set(ProcessInspectorTabState.Loading);
            NotifyStateChanged();
            return Task.CompletedTask;
        }

        if (State == ProcessInspectorState.Ready && ProcessInspectorNotices.BlockedTabState(State, tab, Restriction) is null)
        {
            return LoadTabAsync(tab, ct);
        }

        bool canRetry = forceRefresh
            && State is ProcessInspectorState.AccessDenied or ProcessInspectorState.MissingTool or ProcessInspectorState.Error
            && Restriction != ProcessInspectRestriction.Kernel;
        if (!canRetry) return Task.CompletedTask;

        slot.Set(ProcessInspectorTabState.Loading);
        return InspectAgainAsync(ct);
    }

    /// <summary>
    /// Stops a tab's load, on the runner too. The tab goes back to what it already showed, or to Cancelled when that was
    /// nothing, and can be loaded again. The load of the Overview tab is its signature check. The request that reads the
    /// process itself belongs to no tab and keeps running.
    /// </summary>
    public void CancelTabLoad(ProcessInspectorTab tab)
    {
        var slot = Slot(tab);
        if (slot.State != ProcessInspectorTabState.Loading) return;
        DropLoad(slot);
        slot.Settle(ProcessInspectorTabState.Cancelled, "session_cancelled");
        NotifyStateChanged();
    }

    private void MarkOtherTabsStale()
    {
        foreach (var tab in Enum.GetValues<ProcessInspectorTab>())
        {
            if (tab != ActiveTab) Slot(tab).MarkStale();
        }
    }

    // The session's first reply decides whether a tab can load at all, so tabs asked for earlier wait for it.
    private Task LoadQueuedTabsAsync(CancellationToken ct)
        => Task.WhenAll(Enum.GetValues<ProcessInspectorTab>()
            .Where(tab => Slot(tab) is { State: ProcessInspectorTabState.Loading, LoadId: null })
            .Select(tab => LoadTabAsync(tab, ct)));

    private async Task LoadTabAsync(ProcessInspectorTab tab, CancellationToken ct)
    {
        if (TargetPid is not int pid || TargetGeneration is not uint generation) return;

        var slot = Slot(tab);
        DropLoad(slot);
        ulong loadId = ++_sessionCounter;
        slot.LoadId = loadId;
        slot.Set(ProcessInspectorTabState.Loading);
        NotifyStateChanged();

        RunnerMonitorInspectReply? data;
        string errorCode;
        string? detail;
        try
        {
            (data, errorCode, detail) = await RequestInspectAsync(loadId, pid, generation, [slot.Facet], ct);
        }
        catch (OperationCanceledException)
        {
            if (slot.LoadId == loadId) CancelTabLoad(tab);
            return;
        }
        if (slot.LoadId != loadId) return;
        slot.LoadId = null;

        if (data is null)
        {
            FailTab(slot, errorCode, detail);
        }
        else if (ApplyProcessState(pid, data))
        {
            switch (tab)
            {
                case ProcessInspectorTab.Overview:
                    ApplySignatureFacet(data.Signature);
                    break;

                case ProcessInspectorTab.Dlls:
                    ApplyDllsFacet(data.Dlls);
                    break;

                case ProcessInspectorTab.Handles:
                    ApplyHandlesFacet(data.Handles);
                    break;
            }
        }
        NotifyStateChanged();
    }

    /// <summary>Sends one inspect request. When there is no usable reply, the code says why.</summary>
    private async Task<(RunnerMonitorInspectReply? Data, string ErrorCode, string? Detail)> RequestInspectAsync(
        ulong sessionId,
        int pid,
        uint generation,
        string[] facets,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        string code;
        string? detail;
        try
        {
            var reply = await _runner.InspectProcessAsync(sessionId, (uint)pid, generation, facets, DefaultMaxHandleRows, ct, timeout);
            var data = reply.Ok ? reply.DeserializeData<RunnerMonitorInspectReply>() : null;
            if (data is not null && data.SessionId == sessionId && data.Pid == (uint)pid && data.Gen == generation)
            {
                return (data, string.Empty, null);
            }
            code = reply.Ok ? "parse_error" : reply.Error?.Code ?? "error";
            detail = reply.Ok ? "the reply does not match the request" : reply.Error?.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            (code, detail) = ("io_error", ex.Message);
        }
        if (code != "session_cancelled") LogFailure(string.Join(", ", facets), code, detail);
        return (null, code, detail);
    }

    private void DropLoad(TabSlot slot)
    {
        if (slot.LoadId is not { } loadId) return;
        slot.LoadId = null;
        _ = CancelSessionOnRunnerAsync(loadId);
    }

    private void CancelOverviewRequest()
    {
        CancelAndDisposeSessionCts();
        if (State == ProcessInspectorState.Loading) _ = CancelSessionOnRunnerAsync(CurrentSessionId);
    }

    /// <summary>
    /// Lists what "End tree" would end, parents first: the target and its descendants in the latest telemetry.
    /// Empty when there is no running target. The list is a snapshot. The runner refreshes parent links with every third
    /// sample, so a child that started since then is missing here and "End tree" ends it all the same.
    /// Windows keeps the ID of a parent that has exited, so a process older than its parent belongs to an earlier process
    /// with that ID. The runner spares it, and it is not listed.
    /// </summary>
    public IReadOnlyList<ProcessTreeEntry> GetEndTreePreview()
    {
        if (TargetPid is not int targetPid || State == ProcessInspectorState.Exited) return Array.Empty<ProcessTreeEntry>();

        var childrenByParent = _monitorStore.Processes.ToLookup(row => row.ParentPid);
        double targetAge = FindRow(targetPid, TargetGeneration ?? 0, TargetProcessName)?.ElapsedSeconds ?? double.PositiveInfinity;
        var tree = new List<(string Name, int Pid, double Age)> { (TargetProcessName, targetPid, targetAge) };
        var listed = new HashSet<int> { targetPid };
        for (int i = 0; i < tree.Count; i++)
        {
            foreach (var child in childrenByParent[tree[i].Pid])
            {
                if (child.ElapsedSeconds <= tree[i].Age + AgeToleranceSeconds && listed.Add(child.Pid))
                {
                    tree.Add((child.Name, child.Pid, child.ElapsedSeconds));
                }
            }
        }
        return tree.Select(entry => new ProcessTreeEntry(entry.Name, entry.Pid) { IsProtected = IsProtectedPid(entry.Pid) }).ToList();
    }

    /// <summary>The text that asks the user to confirm "End tree" for the target, from what SysHub knows right now.</summary>
    public EndTreeConfirmation DescribeEndTree() => EndTreeConfirmation.For(GetEndTreePreview(), IsWatchingProcesses);

    public async Task<LaunchResult> KillTargetAsync(bool killTree, bool confirmed, CancellationToken ct = default)
    {
        if (!confirmed)
        {
            return new LaunchResult(false, "Explicit confirmation is required before terminating a process.", "bad_request");
        }

        // The process can exit while the user reads the confirmation.
        if (State == ProcessInspectorState.Exited && TargetPid is int exitedPid)
        {
            string exited = new ProcessTreeEntry(TargetProcessName, exitedPid).Label;
            return new LaunchResult(false, $"{DescribeExit(exited, exitedPid, ErrorCode)} SysHub ended nothing.", ErrorCode ?? "process_exited");
        }

        if (_disposed || _unloaded || State != ProcessInspectorState.Ready
            || TargetPid is not int pid || TargetGeneration is not uint generation)
        {
            string why = HeaderNotice is { } notice ? $"{notice.Message} SysHub ended nothing." : "Process is not currently in a killable state.";
            return new LaunchResult(false, why, "invalid_state");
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
        var facts = FactsFor(null);
        string name = TargetProcessName;
        string target = new ProcessTreeEntry(name, pid).Label;
        var row = _trackedRow;
        bool hasListedChildren = killTree && GetEndTreePreview().Count > 1;

        if (TargetCreationTime is not { } creationTime)
        {
            ErrorCode = "not_confirmed";
            _lastEndWasTree = killTree;
            NotifyStateChanged();
            string notConfirmed = ProcessInspectorNotices.For(facts with { ErrorCode = "not_confirmed", IsTree = killTree })!.Message;
            return new LaunchResult(false, notConfirmed, "not_confirmed");
        }

        var end = new PendingEnd(killTree);
        _pendingEnd = end;
        ErrorCode = null;
        _lastEndWasTree = false;
        NotifyStateChanged();

        bool isSent = false;
        string? code;
        string? targetCode;
        try
        {
            bool isListed = row is null || ReferenceEquals(row, FindRow(pid, generation, name));
            code = targetCode = end.StopCode ?? (isListed ? null : "process_exited");
            if (code is null)
            {
                // The runner can't take a kill back, so only the caller can stop the wait. Leaving the session does not.
                isSent = true;
                code = targetCode = await RequestKillAsync(pid, creationTime, killTree, ct);
                if (killTree) code = TreeCodeOf(targetCode);
                if (code is "tree_incomplete" or "timeout" or "disconnected" && end.StopCode is not null)
                {
                    targetCode = end.StopCode;
                }
                else if (code is "tree_incomplete" or "timeout")
                {
                    targetCode = await CheckRootAfterEndAsync(pid, generation, creationTime, ct) ?? targetCode;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (IsSessionStillCurrent(sessionId))
            {
                _pendingEnd = null;
                NotifyStateChanged();
            }
            string outcome = isSent
                ? killTree
                    ? $"SysHub stopped waiting for an answer. {target} and its child processes may still close."
                    : $"SysHub stopped waiting for an answer. {target} may still close."
                : $"Cancelled. {target} was not ended.";
            return new LaunchResult(false, outcome, "session_cancelled");
        }

        bool isGone = code is null || MapShellErrorCode(targetCode) == ProcessInspectorState.Exited;
        bool isShown = IsSessionStillCurrent(sessionId);
        if (isShown)
        {
            if (code == "protected_pid") IsProtectedProcess = true;
            if (isGone)
            {
                EndSession(ProcessInspectorState.Exited, targetCode);
            }
            else
            {
                // The process is still running and still readable, so the session stays ready.
                _pendingEnd = null;
                if (State == ProcessInspectorState.Ready)
                {
                    ErrorCode = code;
                    _lastEndWasTree = killTree;
                }
            }
            NotifyStateChanged();
        }

        if (code is null)
        {
            return new LaunchResult(true, hasListedChildren ? $"{target} and its child processes were ended." : $"{target} was ended.");
        }
        if (isGone)
        {
            string exit = code switch
            {
                "tree_incomplete" => $"{target} is no longer running, but SysHub could not end its whole tree. Some of its child processes may still be running.",
                "timeout" or "disconnected" when killTree => $"{target} is no longer running, but SysHub could not confirm whether its child processes ended. Some of its child processes may still be running.",
                "timeout" or "disconnected" => targetCode == "pid_reused" ? DescribeExit(target, pid, targetCode) : $"{target} is no longer running.",
                _ => DescribeExit(target, pid, code)
            };
            return new LaunchResult(false, isSent ? exit : $"{exit} SysHub ended nothing.", code);
        }

        // "This process" in a notice is the one on screen, so a result for any other has to name its own.
        string reason = ProcessInspectorNotices.For(facts with { ErrorCode = code, IsTree = killTree })!.Message;
        return new LaunchResult(false, isShown ? reason : $"{target}: {reason}", code);
    }

    private static string? TreeCodeOf(string? code) => code switch
    {
        "access_denied" => "tree_incomplete",
        "protected_pid" => "tree_protected",
        _ => code
    };

    private static string DescribeExit(string target, int pid, string? code) => code == "pid_reused"
        ? $"{target} has exited, and PID {pid} now belongs to another process."
        : $"{target} had already exited.";

    private async Task<string?> CheckRootAfterEndAsync(int pid, uint generation, string expectedCreationTime, CancellationToken ct)
    {
        var (data, errorCode, _) = await RequestInspectAsync(
            ++_sessionCounter, pid, generation, ["overview"], ct, RunnerClient.KillCheckRequestTimeout);
        string processState = data?.ProcessState?.ToLowerInvariant() ?? errorCode;
        if (MapShellErrorCode(processState) == ProcessInspectorState.Exited) return "process_exited";
        if (data is not null && !string.IsNullOrWhiteSpace(data.CreationTime) && data.CreationTime != expectedCreationTime) return "pid_reused";
        return null;
    }

    /// <summary>True when the lists can print one name for both.</summary>
    internal static bool IsSameProgramName(string a, string b)
        => PrintedForms(a).Intersect(PrintedForms(b), StringComparer.OrdinalIgnoreCase).Any();

    // PsList drops one ".exe", and Tcpvcon keeps it. The runner joins a run of spaces to one and trims the ends.
    private static IEnumerable<string> PrintedForms(string name)
    {
        string[] forms = [name, name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name];
        return forms
            .Select(form => string.Join(' ', form.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(form => form.Length > 0);
    }

    /// <summary>Returns why the runner did not end the process, or null when it did.</summary>
    private async Task<string?> RequestKillAsync(int pid, string creationTime, bool killTree, CancellationToken ct)
    {
        try
        {
            var reply = await _runner.KillProcessAsync((uint)pid, creationTime, killTree, confirmed: true, ct);
            string? code = reply.Ok ? null : reply.Error?.Code ?? "kill_failed";
            // A pipe that breaks while the request is written may still have delivered it.
            return code == "io_error" ? "disconnected" : code;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.LogUiError($"monitor.kill failed: {ex.Message}");
            return "io_error";
        }
    }

    /// <summary>Applies what a reply says about the process itself. Returns false when that ends the session.</summary>
    private bool ApplyProcessState(int pid, RunnerMonitorInspectReply data)
    {
        string processState = (data.ProcessState ?? string.Empty).ToLowerInvariant();
        if (TargetCreationTime is not null)
        {
            if (!string.IsNullOrWhiteSpace(data.CreationTime) && data.CreationTime != TargetCreationTime)
            {
                EndSession(ProcessInspectorState.Exited, "pid_reused");
                return false;
            }
        }
        else if (processState is not ("exited" or "access_denied")
            && IsInitialAsciiNameMismatch(TargetProcessName, data))
        {
            EndSession(ProcessInspectorState.Exited, "pid_reused");
            return false;
        }

        ApplyCommonReplyMetadata(pid, data);
        // A reply that only covers a refused tab says nothing about the other tabs.
        if (data.Overview is not null || processState == "access_denied") Restriction = data.RestrictionKind;
        switch (processState)
        {
            case "exited":
                EndSession(ProcessInspectorState.Exited, "process_exited");
                return false;
            case "access_denied":
                EndSession(ProcessInspectorState.AccessDenied, "access_denied");
                return false;
            default:
                SettleBlockedTabs();
                return true;
        }
    }

    private static bool IsInitialAsciiNameMismatch(string targetName, RunnerMonitorInspectReply data)
    {
        if (string.IsNullOrWhiteSpace(targetName)) return false;
        string? path = !string.IsNullOrWhiteSpace(data.StartImagePath) ? data.StartImagePath
            : !string.IsNullOrWhiteSpace(data.ImagePath) ? data.ImagePath
            : data.Overview?.ImagePath;
        if (string.IsNullOrWhiteSpace(path)) return false;
        string file = Path.GetFileName(path);
        return Ascii.IsValid(file) && !IsSameProgramName(file, targetName);
    }

    private void EndSession(ProcessInspectorState state, string? errorCode)
    {
        State = state;
        ErrorCode = errorCode;
        SettlePendingEnd(state == ProcessInspectorState.Exited ? errorCode : "not_confirmed");
        SettleBlockedTabs();
    }

    private void SettlePendingEnd(string? stopCode)
    {
        if (_pendingEnd is not { } end) return;
        end.StopCode = stopCode;
        _pendingEnd = null;
    }

    private void SettleBlockedTabs()
    {
        string code = State == ProcessInspectorState.Ready ? "access_denied" : ErrorCode ?? "process_exited";
        foreach (var tab in Enum.GetValues<ProcessInspectorTab>())
        {
            if (ProcessInspectorNotices.BlockedTabState(State, tab, Restriction) is not { } blocked) continue;
            var slot = Slot(tab);
            DropLoad(slot);
            slot.Settle(blocked, code);
        }
    }

    private void FailTab(TabSlot slot, string code, string? detail)
    {
        var state = ProcessInspectorNotices.OutcomeOf(code);
        if (state == ProcessInspectorTabState.Exited) EndSession(ProcessInspectorState.Exited, code);
        else slot.Set(state, code, detail);
    }

    private static void LogFailure(string facet, string code, string? detail)
        => App.LogUiError($"monitor.inspect {facet} failed ({code}): {detail}");

    private void ApplyCommonReplyMetadata(int pid, RunnerMonitorInspectReply data)
    {
        IsProtectedProcess = IsProtectedPid(pid)
            || data.IsProtected
            || data.Overview?.IsProtected == true;

        if (TargetCreationTime is null && !string.IsNullOrWhiteSpace(data.CreationTime))
        {
            TargetCreationTime = data.CreationTime;
        }

        string? newestPath = data.ImagePath ?? data.Overview?.ImagePath;
        if (!string.IsNullOrWhiteSpace(newestPath))
        {
            ImagePath = newestPath;
        }
        else if (ImagePath is null && !string.IsNullOrWhiteSpace(data.StartImagePath))
        {
            ImagePath = data.StartImagePath;
        }

        // Listdlls reprints the command line, so its copy only fills a gap.
        string? nextCmd = data.Overview?.CommandLine ?? CommandLine ?? data.Dlls?.CommandLine;
        if (!string.IsNullOrWhiteSpace(nextCmd))
        {
            CommandLine = nextCmd;
        }

        // Without an image path the runner cannot build the signature command, so an earlier one is kept.
        if (data.CliCommands is { } cli && (cli.Signature is not null || CliCommands?.Signature is null))
        {
            CliCommands = cli;
        }
    }

    private void ApplySignatureFacet(RunnerInspectSignatureDto? signature)
    {
        if (TryCapture(_overview, signature?.Status, signature?.ErrorCode, signature?.ErrorMessage)) Signature = signature;
    }

    private void ApplyDllsFacet(RunnerInspectDllsDto? dlls)
    {
        if (!TryCapture(_dlls, dlls?.Status, dlls?.ErrorCode, dlls?.ErrorMessage) || dlls is null) return;
        DllsTotalCount = dlls.TotalCount;
        _dllRows.ReplaceAll(dlls.Rows ?? []);
    }

    private void ApplyHandlesFacet(RunnerInspectHandlesDto? handles)
    {
        string? status = handles is { Status: "ready", Truncated: true } ? "truncated_ready" : handles?.Status;
        if (!TryCapture(_handles, status, handles?.ErrorCode, handles?.ErrorMessage) || handles is null) return;
        HandlesTotalCount = handles.TotalCount;
        HandlesReturnedCount = handles.ReturnedCount;
        HandlesTruncated = handles.Truncated;
        HandleTypeCounts = handles.TypeCounts ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _handleRows.ReplaceAll(handles.Rows ?? []);
    }

    /// <summary>Returns false, leaving earlier data alone, when the facet brought none.</summary>
    private bool TryCapture(TabSlot slot, string? status, string? errorCode, string? detail)
    {
        switch (status)
        {
            case "ready":
                slot.Capture(ProcessInspectorTabState.Ready);
                return true;
            case "truncated_ready":
                slot.Capture(ProcessInspectorTabState.TruncatedReady);
                return true;
            default:
                string code = errorCode ?? status ?? "parse_error";
                LogFailure(slot.Facet, code, detail);
                FailTab(slot, code, detail);
                return false;
        }
    }

    private void HandleTelemetryUpdated(object? sender, EventArgs e)
    {
        bool watchingChanged = State != ProcessInspectorState.Closed && IsWatchingProcesses != _wasWatching;
        if (CatchUpWithTelemetry() || watchingChanged) NotifyStateChanged();
    }

    /// <summary>Compares the target with the live table. Returns true when what the drawer shows has changed.</summary>
    private bool CatchUpWithTelemetry()
    {
        if (_disposed || _unloaded || State is ProcessInspectorState.Closed or ProcessInspectorState.Exited)
        {
            return false;
        }

        if (TargetPid is not int pid || TargetGeneration is not uint generation)
        {
            return false;
        }

        var row = FindRow(pid, generation, TargetProcessName);
        if (_trackedRow is null && _unlistedCode is null)
        {
            if (row is null) return false;
            if (generation == 0) (TargetGeneration, TargetProcessName) = (row.Generation, row.Name);
            TrackRow(row);
            return true;
        }

        if (_unlistedCode is not null || !ReferenceEquals(row, _trackedRow))
        {
            string code = _unlistedCode ?? "process_exited";
            if (_pendingEnd is { } end) end.StopCode ??= code;
            // A reply still in flight reports how a loading or ending process finished.
            if (State == ProcessInspectorState.Loading || IsKillInFlight) return false;
            EndSession(ProcessInspectorState.Exited, code);
            return true;
        }

        bool changed = _trackedRowChanged;
        _trackedRowChanged = false;
        return changed;
    }

    // The store keeps no trace of a sample that lacks a process, so a target without a row is looked up in the sample itself.
    private void HandleProcessSample(RunnerMonitorProcessesEvent sample)
    {
        if (_trackedRow is not null || TargetPid is not int pid || TargetGeneration is not uint generation) return;

        var listed = sample.Rows.FirstOrDefault(row => row.Pid == pid);
        _unlistedCode ??= listed is null ? "process_exited"
            : !FitsName(TargetProcessName, listed.Name) ? "pid_reused"
            : generation != 0 && listed.Gen != generation ? "process_exited"
            : null;
        if (CatchUpWithTelemetry()) NotifyStateChanged();
    }

    // The store can update a row in place when another program gets its PID, so a generation does not stand in for the name.
    private LiveProcessRow? FindRow(int pid, uint generation, string name)
        => _monitorStore.Processes.FirstOrDefault(row => row.Pid == pid
            && (generation == 0 || row.Generation == generation)
            && FitsName(name, row.Name));

    private static bool FitsName(string target, string listed) => string.IsNullOrWhiteSpace(target) || IsSameProgramName(target, listed);

    private void TrackRow(LiveProcessRow? row)
    {
        if (_trackedRow is not null) _trackedRow.PropertyChanged -= HandleTrackedRowChanged;
        _trackedRow = row;
        _trackedRowChanged = false;
        _unlistedCode = null;
        if (row is not null) row.PropertyChanged += HandleTrackedRowChanged;
    }

    private void HandleTrackedRowChanged(object? sender, PropertyChangedEventArgs e)
        => _trackedRowChanged = true;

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

        CancelAndDisposeSessionCts();

        bool changed = false;
        if (State == ProcessInspectorState.Loading)
        {
            EndSession(ProcessInspectorState.Error, "disconnected");
            changed = true;
        }

        if (_pendingEnd is { } pending)
        {
            _lastEndWasTree = pending.KillTree;
            SettlePendingEnd("not_confirmed");
            ErrorCode = "disconnected";
            changed = true;
        }

        foreach (var tab in Enum.GetValues<ProcessInspectorTab>())
        {
            var slot = Slot(tab);
            if (slot.LoadId is null) continue;
            DropLoad(slot);
            slot.Set(ProcessInspectorTabState.Error, "disconnected");
            changed = true;
        }

        if (changed)
        {
            NotifyStateChanged();
        }
    }

    private void CancelCurrentSessionAndReset(bool markUnloaded)
    {
        if (markUnloaded)
        {
            _unloaded = true;
        }

        CancelOverviewRequest();
        CurrentSessionId = ++_sessionCounter;

        bool wasOpen = State != ProcessInspectorState.Closed || TargetPid is not null;

        State = ProcessInspectorState.Closed;
        ActiveTab = ProcessInspectorTab.Overview;
        TargetPid = null;
        TargetGeneration = null;
        TargetProcessName = string.Empty;
        IsProtectedProcess = false;
        _pendingEnd = null;
        TrackRow(null);
        ErrorCode = null;
        _lastEndWasTree = false;
        ClearInspectPayload();

        if (wasOpen)
        {
            NotifyStateChanged();
        }
    }

    private void ClearInspectPayload()
    {
        TargetCreationTime = null;
        ImagePath = null;
        CommandLine = null;
        Signature = null;
        CliCommands = null;
        Restriction = ProcessInspectRestriction.None;
        DllsTotalCount = 0;
        Dlls.Clear();
        HandlesTotalCount = 0;
        HandlesReturnedCount = 0;
        HandlesTruncated = false;
        HandleTypeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Handles.Clear();
        foreach (var tab in Enum.GetValues<ProcessInspectorTab>())
        {
            DropLoad(Slot(tab));
            Slot(tab).Clear();
        }
    }

    // Each target gets a session id of its own. The generation can change within a session, when it takes over a row.
    private bool IsSessionStillCurrent(ulong sessionId)
        => !_disposed
        && !_unloaded
        && State != ProcessInspectorState.Closed
        && CurrentSessionId == sessionId;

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
        "process_exited" or "exited" or "pid_reused" => ProcessInspectorState.Exited,
        "access_denied" => ProcessInspectorState.AccessDenied,
        "missing_tool" or "eula_required" => ProcessInspectorState.MissingTool,
        _ => ProcessInspectorState.Error
    };

    private void NotifyStateChanged()
    {
        // The target can leave the table while a reply is pending, and the next sample may be seconds away. Looking here
        // means that no state is announced for a process that is already gone.
        CatchUpWithTelemetry();
        _wasWatching = IsWatchingProcesses;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _monitorStore.TelemetryUpdated -= HandleTelemetryUpdated;
        _runner.MonitorProcesses -= HandleProcessSample;
        _runner.DisconnectedWithEpoch -= HandleRunnerDisconnected;
        _runner.ConnectionLostPermanently -= HandlePermanentDisconnect;
        StateChanged = null;
        TrackRow(null);
        CancelAndDisposeSessionCts();
        foreach (var tab in Enum.GetValues<ProcessInspectorTab>()) DropLoad(Slot(tab));
    }
}
