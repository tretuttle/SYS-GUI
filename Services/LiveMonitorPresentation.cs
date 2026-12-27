using System;
using System.Collections.Generic;
using System.Linq;

namespace SysinternalsHub.Services;

internal static class LiveMonitorPresentation
{
    private const double NarrowPageWidth = 1000;
    private const double ChartsGap = 12;
    private const double MinChartHeight = 160;
    private const double MaxChartHeight = 232;
    private const double SplitterWidth = 12;
    private const double TableBorders = 2;
    private const int SystemPid = 4;
    private const double MinPercentAxis = 4;
    private const double ReadoutGap = 8;
    private const double NoReading = -1;
    private const string NoReadingText = "—";

    // This stays well below the 2 seconds between two samples. At 2 seconds, one late re-sort makes every later one late.
    private static readonly TimeSpan s_resortInterval = TimeSpan.FromSeconds(1);

    // Six 31 px rows, the 31 px column header, the filter row, and the card and table borders and padding.
    private const double MinTableCardHeight = 288;

    internal enum ProcessColumn { Name, Pid, Cpu, Private, WorkingSet, Threads, Handles, CpuTime }

    internal enum ConnectionColumn { Process, Pid, Protocol, State, Count, LocalAddress, RemoteAddress }

    /// <summary>Each member is also the name of the page visual state that applies it.</summary>
    internal enum ChartsLayout { ChartsBeside, ChartsStacked, HistoryOnly, ChartsHidden }

    internal readonly record struct ViewPlan(
        ChartsLayout Charts,
        double ChartsHeight,
        bool InspectorOverlaysTable,
        double InspectorWidth);

    /// <summary>Most important first. The width fits the header with its sort arrow and the widest usual value.</summary>
    internal static readonly (ProcessColumn Column, double Width)[] ColumnsByPriority =
    [
        (ProcessColumn.Name, 156),
        (ProcessColumn.Private, 104),
        (ProcessColumn.Cpu, 68),
        (ProcessColumn.Pid, 68),
        (ProcessColumn.WorkingSet, 112),
        (ProcessColumn.CpuTime, 108),
        (ProcessColumn.Handles, 86),
        (ProcessColumn.Threads, 86)
    ];

    /// <summary>Most important first. The remote address also gets the width that the others leave.</summary>
    internal static readonly (ConnectionColumn Column, double Width)[] ConnectionColumnsByPriority =
    [
        (ConnectionColumn.Process, 170),
        (ConnectionColumn.RemoteAddress, 140),
        (ConnectionColumn.State, 116),
        (ConnectionColumn.Pid, 68),
        (ConnectionColumn.LocalAddress, 150),
        (ConnectionColumn.Count, 78),
        (ConnectionColumn.Protocol, 78)
    ];

    /// <summary>
    /// Gives the process table its minimum height first and the charts what is left. A chart that would
    /// be too short to read is dropped whole, the top apps chart before the history chart. The charts show
    /// processes, so the connections view has none.
    /// </summary>
    internal static ViewPlan PlanView(MonitorSection section, double pageWidth, double viewWidth, double viewHeight, double wantedInspectorWidth)
    {
        bool narrow = pageWidth < NarrowPageWidth;
        double spare = viewHeight - MinTableCardHeight - ChartsGap;
        double stackedMin = 2 * MinChartHeight + ChartsGap;
        double stackedMax = 2 * MaxChartHeight + ChartsGap;

        var (charts, height) = (narrow, spare) switch
        {
            _ when section != MonitorSection.Processes => (ChartsLayout.ChartsHidden, 0),
            (_, < MinChartHeight) => (ChartsLayout.ChartsHidden, 0),
            (false, _) => (ChartsLayout.ChartsBeside, Math.Min(spare, MaxChartHeight)),
            (true, _) when spare >= stackedMin => (ChartsLayout.ChartsStacked, Math.Clamp(Math.Min(viewHeight / 2, stackedMax), stackedMin, spare)),
            _ => (ChartsLayout.HistoryOnly, Math.Min(spare, MaxChartHeight))
        };

        return new ViewPlan(charts, height, narrow, Math.Min(wantedInspectorWidth, viewWidth - SplitterWidth));
    }

    /// <summary>
    /// The section to switch to when the selected tab changes, or null to stay. Ctrl+click on the selected tab
    /// leaves no tab selected, and that asks for no other section.
    /// </summary>
    internal static MonitorSection? SectionToOpen(MonitorSection? selectedTab, MonitorSection active)
        => selectedTab == active ? null : selectedTab;

    /// <summary>
    /// An axis that starts at zero. Every tick is an exact multiple of Step, and Step is counted in Unit.
    /// UnitSize converts a raw value to the unit. Zero needs no unit, except on a percent axis.
    /// </summary>
    internal readonly record struct ChartAxis(double Step, int Steps, string Unit, double UnitSize)
    {
        internal string TickLabel(int tick)
            => Unit == "%" ? $"{tick * Step:0.##}%" : tick == 0 ? "0" : $"{tick * Step:#,0.##} {Unit}";

        internal double TickOffset(int tick, double length) => length * tick / Steps;

        internal double Share(double value) => Math.Clamp(value / UnitSize / (Step * Steps), 0, 1);

        internal string FormatValue(double value) => value / UnitSize is var scaled && UnitSize > 1
            ? $"{scaled:N2} {Unit}"
            : $"{scaled:N0} {Unit}";
    }

    /// <summary>Private memory of every process that shares a name. Label is what the chart shows.</summary>
    internal readonly record struct AppMemory(string Name, string Label, int Instances, double PrivateMb);

    /// <summary>One unit for the whole chart, chosen from its largest value.</summary>
    internal static ChartAxis MemoryAxis(double maxMb)
    {
        double unitSize = maxMb >= 1024 ? 1024 : 1;
        var (step, steps) = NiceSteps(Math.Max(maxMb, 1) / unitSize, maxSteps: 3);
        return new ChartAxis(step, steps, unitSize > 1 ? "GB" : "MB", unitSize);
    }

    /// <summary>A percent axis just tall enough for the data. Samples without a reading are NaN and do not count.</summary>
    internal static ChartAxis PercentAxis(IEnumerable<double> percents)
    {
        double max = percents.Where(double.IsFinite).DefaultIfEmpty(0).Max();
        var (step, steps) = NiceSteps(Math.Max(max, MinPercentAxis), maxSteps: 4);
        return new ChartAxis(step, steps, "%", UnitSize: 1);
    }

    /// <summary>
    /// Maps a window of samples to pixels. Sample 0 is on the left edge and the latest on the right edge.
    /// Later sample numbers continue to the right at the same spacing.
    /// </summary>
    internal readonly record struct HistoryScale(double Width, double Height, int Samples, ChartAxis Axis)
    {
        private double Spacing => Width / Math.Max(1, Samples - 1);

        internal double SampleX(int number) => Width - (Samples - 1 - number) * Spacing;

        internal double ValueY(double percent) => Height * (1 - Axis.Share(percent));

        internal double TickY(int tick) => Height - Axis.TickOffset(tick, Height);

        /// <summary>Where the window that ends with this sample number begins.</summary>
        internal double LeftEdge(int latest) => SampleX(latest - Samples + 1);

        internal int NearestSample(double x) => Math.Clamp((int)Math.Round(x / Spacing), 0, Math.Max(0, Samples - 1));

        /// <summary>Puts the readout right of the crosshair, or left of it when it would leave the plot.</summary>
        internal double ReadoutLeft(double x, double readoutWidth)
            => x + ReadoutGap + readoutWidth <= Width ? x + ReadoutGap : Math.Max(0, x - ReadoutGap - readoutWidth);
    }

    /// <summary>The smallest 1, 2 or 5 step that covers the value in at most this many steps.</summary>
    private static (double Step, int Steps) NiceSteps(double max, int maxSteps)
    {
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(max / maxSteps)));
        double step = new[] { 1, 2, 5, 10 }
            .Select(multiple => multiple * magnitude)
            .First(candidate => Math.Ceiling(max / candidate) <= maxSteps);
        return (step, (int)Math.Ceiling(max / step));
    }

    /// <summary>
    /// The apps that use the most private memory, largest first. An app is every process with the same
    /// name. The Idle and System processes are not apps.
    /// </summary>
    internal static IReadOnlyList<AppMemory> TopApps(IEnumerable<LiveProcessRow> processes, int count)
    {
        var top = processes
            .Where(process => process.Pid > SystemPid && process.PrivateKb > 0)
            .GroupBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Name: group.Key, Instances: group.Count(), PrivateKb: group.Sum(process => process.PrivateKb)))
            .OrderByDescending(app => app.PrivateKb)
            .ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
            .Take(count)
            .ToList();

        return top.ConvertAll(app =>
        {
            string shortName = WithoutSuffix(app.Name);
            bool ambiguous = top.Count(other => IsSameApp(WithoutSuffix(other.Name), shortName)) > 1;
            string shown = ambiguous ? app.Name : shortName;
            return new AppMemory(
                app.Name,
                app.Instances > 1 ? $"{shown} ({app.Instances:N0})" : shown,
                app.Instances,
                app.PrivateKb / 1024.0);
        });
    }

    /// <summary>"Contoso Chat (Nightly)" becomes "Contoso Chat", so the count is the only thing in parentheses.</summary>
    private static string WithoutSuffix(string name)
        => name.IndexOf(" (", StringComparison.Ordinal) is > 0 and int cut ? name[..cut] : name;

    internal static bool IsSameApp(string name, string other)
        => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>Text matches any part of the name or the PID. The app filter matches the whole name.</summary>
    internal static bool MatchesFilter(LiveProcessRow process, string text, string? app)
        => (app is null || IsSameApp(process.Name, app))
            && (text.Length == 0
                || process.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || process.Pid.ToString().Contains(text, StringComparison.Ordinal));

    /// <summary>A table order. Rows that tie go by name, then PID, so equal values never trade places.</summary>
    internal readonly record struct ProcessSort(ProcessColumn Column, bool Descending)
    {
        internal static ProcessSort Default => new(ProcessColumn.Private, Descending: true);

        /// <summary>Names and PIDs start from the lowest, and readings from the highest.</summary>
        internal static ProcessSort StartingWith(ProcessColumn column)
            => new(column, column is not (ProcessColumn.Name or ProcessColumn.Pid));

        /// <summary>The order after a click on a header. A second click on the same header turns it around.</summary>
        internal ProcessSort Next(ProcessColumn clicked)
            => clicked == Column ? this with { Descending = !Descending } : StartingWith(clicked);

        internal int Compare(LiveProcessRow a, LiveProcessRow b)
        {
            int byColumn = Column switch
            {
                ProcessColumn.Name => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name),
                ProcessColumn.Pid => a.Pid.CompareTo(b.Pid),
                ProcessColumn.Cpu => CpuReading(a.CpuSortValue, a.Threads).CompareTo(CpuReading(b.CpuSortValue, b.Threads)),
                ProcessColumn.Private => a.PrivateKb.CompareTo(b.PrivateKb),
                ProcessColumn.WorkingSet => a.WorkingSetSortValue.CompareTo(b.WorkingSetSortValue),
                ProcessColumn.Threads => a.Threads.CompareTo(b.Threads),
                ProcessColumn.Handles => a.Handles.CompareTo(b.Handles),
                ProcessColumn.CpuTime => CpuReading(a.CpuSeconds, a.Threads).CompareTo(CpuReading(b.CpuSeconds, b.Threads)),
                _ => throw new ArgumentOutOfRangeException(nameof(Column), Column, null)
            };
            if (byColumn != 0) return Descending ? -byColumn : byColumn;

            int byName = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            if (byName != 0) return byName;
            int byPid = a.Pid.CompareTo(b.Pid);
            return byPid != 0 ? byPid : a.Generation.CompareTo(b.Generation);
        }
    }

    /// <summary>The processes that pass the filters, in table order.</summary>
    internal static List<LiveProcessRow> ArrangeProcesses(
        IEnumerable<LiveProcessRow> processes,
        string text,
        string? app,
        ProcessSort sort)
    {
        var arranged = processes.Where(process => MatchesFilter(process, text, app)).ToList();
        arranged.Sort(sort.Compare);
        return arranged;
    }

    internal readonly record struct TreeLine(LiveProcessRow Process, int Depth, bool HasChildren, bool IsExpanded)
    {
        internal static TreeLine Flat(LiveProcessRow process) => new(process, 0, false, false);
    }

    internal static List<TreeLine> ArrangeTree(
        IReadOnlyList<LiveProcessRow> processes,
        string text,
        string? app,
        IReadOnlySet<LiveProcessRow> collapsed)
    {
        var byPid = new Dictionary<int, LiveProcessRow>(processes.Count);
        foreach (var process in processes) byPid.TryAdd(process.Pid, process);

        var children = new Dictionary<LiveProcessRow, List<LiveProcessRow>>();
        var roots = new List<LiveProcessRow>();
        foreach (var process in processes)
        {
            if (process.ParentPid is int parentPid && byPid.TryGetValue(parentPid, out var parent) && !ReferenceEquals(parent, process))
            {
                if (!children.TryGetValue(parent, out var siblings)) children[parent] = siblings = new();
                siblings.Add(process);
            }
            else
            {
                roots.Add(process);
            }
        }

        bool filtering = text.Length > 0 || app is not null;
        var shown = new HashSet<LiveProcessRow>();
        bool Keep(LiveProcessRow process)
        {
            bool keep = !filtering || MatchesFilter(process, text, app);
            if (children.TryGetValue(process, out var below))
            {
                foreach (var child in below) keep |= Keep(child);
            }
            if (keep) shown.Add(process);
            return keep;
        }
        foreach (var root in roots) Keep(root);

        var lines = new List<TreeLine>(shown.Count);
        void Add(LiveProcessRow process, int depth)
        {
            var below = children.TryGetValue(process, out var all) ? all.Where(shown.Contains).ToList() : new();
            bool expanded = below.Count > 0 && (filtering || !collapsed.Contains(process));
            lines.Add(new TreeLine(process, depth, below.Count > 0, expanded));
            if (!expanded) return;
            foreach (var child in below) Add(child, depth + 1);
        }
        foreach (var root in roots.Where(shown.Contains)) Add(root, 0);
        return lines;
    }

    /// <summary>The wanted processes in the order they are shown now. Processes not shown yet go last.</summary>
    internal static List<LiveProcessRow> KeepOrder(IEnumerable<LiveProcessRow> shown, IEnumerable<LiveProcessRow> wanted)
    {
        var rest = wanted.ToList();
        var pending = rest.ToHashSet();
        var kept = shown.Where(pending.Remove).ToList();
        kept.AddRange(rest.Where(pending.Contains));
        return kept;
    }

    internal static bool IsInOrder(IReadOnlyList<LiveProcessRow> processes, ProcessSort sort)
    {
        for (int i = 1; i < processes.Count; i++)
        {
            if (sort.Compare(processes[i - 1], processes[i]) > 0) return false;
        }
        return true;
    }

    /// <summary>How long to hold the next re-sort. Zero or less means it is due.</summary>
    internal static TimeSpan ResortWait(long millisecondsSinceLast)
        => s_resortInterval - TimeSpan.FromMilliseconds(millisecondsSinceLast);

    /// <summary>
    /// A process without threads reports no CPU figures. The zeros it carries are not readings, so they
    /// show as a dash and sort below a real zero.
    /// </summary>
    private static double CpuReading(double value, int threads) => threads > 0 ? value : NoReading;

    internal static string FormatCpu(double percent, int threads)
        => CpuReading(percent, threads) is >= 0 and var reading ? $"{reading:F1}%" : NoReadingText;

    internal static string FormatCpuTime(string cpuTime, int threads) => threads > 0 ? cpuTime : NoReadingText;

    /// <summary>Always in MB, so the numbers in a column compare at a glance.</summary>
    internal static string FormatMemory(long kb) => kb switch
    {
        <= 0 => NoReadingText,
        < 52 => "<0.1 MB",
        _ => $"{kb / 1024.0:N1} MB"
    };

    internal static string FormatCount(int count) => count > 0 ? $"{count:N0}" : NoReadingText;

    internal static string FormatProcessCount(int count) => $"{count:N0} {(count == 1 ? "process" : "processes")}";

    internal static string FormatProcessCount(int shown, int total)
        => shown == total ? FormatProcessCount(total) : $"{shown:N0} of {FormatProcessCount(total)}";

    internal static string FormatCpuUsage(double? percent) => percent is double value ? $"CPU {value:F0}%" : $"CPU {NoReadingText}";

    internal static string FormatMemoryUsage(double privateGb, double? percent, double? physicalGb)
        => percent is double share && physicalGb is double total
            ? $"Private memory {share:F0}% ({privateGb:F1} / {total:F1} GB)"
            : $"Private memory {privateGb:F1} GB";

    internal static string FormatSample(string time, double cpuPercent, double memoryPercent)
    {
        string memory = double.IsFinite(memoryPercent) ? $"{memoryPercent:F1}%" : NoReadingText;
        return $"{time}  •  CPU {cpuPercent:F1}%  •  Private memory {memory}";
    }

    /// <summary>
    /// Columns to show in a table this wide. The most important column and the one the table is sorted by always
    /// show. Any other column shows only when every more important one fits too.
    /// </summary>
    internal static IReadOnlySet<T> ColumnsThatFit<T>((T Column, double Width)[] byPriority, double tableWidth, T? sortedBy = null)
        where T : struct
    {
        var always = byPriority.Where((entry, index) => index == 0 || entry.Column.Equals(sortedBy)).ToList();
        var fitting = always.Select(entry => entry.Column).ToHashSet();
        double used = always.Sum(entry => entry.Width);
        foreach (var (column, width) in byPriority.Except(always))
        {
            used += width;
            if (used > tableWidth - TableBorders) break;
            fitting.Add(column);
        }
        return fitting;
    }

    /// <summary>
    /// What the page says when sampling stops or falls short. The runner's own message names its command-line
    /// tools, so the page keeps that for a tooltip. Some of what the page shows can still be current.
    /// </summary>
    internal static (string Title, string Message) DescribeProblem(string state) => state switch
    {
        "missing_tool" => (
            "Sysinternals Suite required",
            "SysHub can't read this list because part of Sysinternals Suite is missing. Install the suite in Settings."),
        "eula_required" => (
            "Sysinternals EULA acceptance required",
            "SysHub can't read everything on this page until the Sysinternals EULA is accepted. Turn on automatic acceptance in Settings."),
        _ => (
            "The last reading did not finish",
            "Some values on this page can be missing or out of date. Choose Refresh to try again.")
    };

    /// <summary>
    /// The row that takes the focus when the inspector closes. Enter acts on the highlighted row, so that row comes
    /// before the one the inspector was opened from. A row that is not in the table is -1.
    /// </summary>
    internal static int RowToFocus(int highlighted, int opener) => highlighted >= 0 ? highlighted : opener;

    /// <summary>PID 0 and PID 4 are Windows itself, so there is no program to inspect.</summary>
    internal static bool CanInspect(LiveConnectionRow connection) => connection.Pid > SystemPid;

    internal static string DescribeSelection(LiveConnectionRow? connection)
    {
        if (connection is null) return "Select a connection to inspect its process";
        string owner = $"{connection.ProcessName} (PID {connection.Pid})";
        return CanInspect(connection) ? owner : $"{owner} belongs to the system and can't be inspected";
    }

    /// <summary>
    /// The connection's process in the last process sample. That sample can be old and Windows reuses PIDs,
    /// so the name has to match as well. Only connections carry the ".exe".
    /// </summary>
    internal static LiveProcessRow? FindOwner(LiveConnectionRow connection, IEnumerable<LiveProcessRow> processes)
    {
        string name = connection.ProcessName;
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return processes.FirstOrDefault(process => process.Pid == connection.Pid && IsSameApp(process.Name, name));
    }
}
