using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SysinternalsHub.Services;
using Xunit;
using static SysinternalsHub.Services.LiveMonitorPresentation;

namespace SysinternalsHub.Tests;

public sealed class LiveMonitorPresentationTests
{
    /// <summary>Both sides of HubPagePadding on the page.</summary>
    private const double PagePadding = 36 + 36;

    private static readonly LiveProcessRow Alpha = Row("alpha", 30, 500, workingSetKb: 10, cpu: 1.5, threads: 9, handles: 100, cpuSeconds: 70);
    private static readonly LiveProcessRow Beta = Row("Beta", 20, 900, workingSetKb: 90, cpu: 0.0, threads: 2, handles: 300, cpuSeconds: 10);
    private static readonly LiveProcessRow Gamma = Row("gamma", 10, 700, workingSetKb: 50, cpu: 7.0, threads: 5, handles: 200, cpuSeconds: 40);
    private static readonly LiveProcessRow Delta = Row("delta", 25, 800, workingSetKb: 5, cpu: 0.5, threads: 1, handles: 150, cpuSeconds: 90);

    public LiveMonitorPresentationTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    private static LiveProcessRow Row(
        string name,
        int pid,
        long privateKb,
        long? workingSetKb = 1000,
        double? cpu = 0,
        int threads = 5,
        int handles = 50,
        double cpuSeconds = 1)
    {
        var row = new LiveProcessRow { Pid = pid, Generation = 1 };
        row.Update(name, null, 0, 8, threads, handles, privateKb, workingSetKb, cpu, cpuSeconds, "0:00:01.000");
        return row;
    }

    private static string[] Labels(ChartAxis axis) => Enumerable.Range(0, axis.Steps + 1).Select(axis.TickLabel).ToArray();

    private static decimal Number(string label)
        => decimal.Parse(label.Split(' ')[0].TrimEnd('%'), NumberStyles.Number, CultureInfo.CurrentCulture);

    private static LiveConnectionRow Connection(string processName, int pid)
    {
        var row = new LiveConnectionRow { Key = $"TCP|{processName}|{pid}" };
        row.Update("TCP", processName, pid, "ESTABLISHED", "192.0.2.10", "203.0.113.9", 1);
        return row;
    }

    private static HistoryScale HistoryOf(int samples, double width = 498)
        => new(width, 150, samples, PercentAxis(new[] { 40.0 }));

    private static string Names(IEnumerable<LiveProcessRow> rows) => string.Join(" ", rows.Select(row => row.Name));

    private static string Sorted(ProcessSort sort) => Names(ArrangeProcesses(new[] { Alpha, Beta, Gamma, Delta }, "", null, sort));

    [Fact]
    public void PercentAxis_FitsTheData_AndLabelsEveryTickInPercent()
    {
        Assert.Equal(new[] { "0%", "5%", "10%", "15%", "20%" }, Labels(PercentAxis(new[] { 4.0, 19.2, 12 })));
        Assert.Equal(new[] { "0%", "50%", "100%" }, Labels(PercentAxis(new[] { 100.0 })));

        string[] quiet = ["0%", "1%", "2%", "3%", "4%"];
        Assert.Equal(quiet, Labels(PercentAxis(new[] { 0.0, double.NaN })));
        Assert.Equal(quiet, Labels(PercentAxis(new[] { double.NaN })));
        Assert.Equal(quiet, Labels(PercentAxis(Array.Empty<double>())));
    }

    [Fact]
    public void PercentAxis_SpacesItsTicksEvenly_CoversTheData_AndStaysWithin100()
    {
        for (double max = 0; max <= 100; max += 0.1)
        {
            var axis = PercentAxis(new[] { max });
            var values = Labels(axis).Select(Number).ToArray();
            for (int i = 0; i < values.Length; i++) Assert.Equal(values[1] * i, values[i]);
            Assert.True((double)values[^1] >= max - 1e-9 && values[^1] <= 100, $"{max}% gets an axis up to {values[^1]}%");
            Assert.InRange(axis.Steps, 2, 4);
        }
    }

    [Fact]
    public void HistoryScale_SpreadsTheSamplesOverThePlot_WithTheLatestOnTheRightEdge()
    {
        Assert.Equal(498, HistoryOf(samples: 1).SampleX(0), 9);
        for (int samples = 2; samples <= 30; samples++)
        {
            var scale = HistoryOf(samples);
            for (int i = 0; i < samples; i++)
            {
                double x = 498.0 * i / (samples - 1);
                Assert.Equal(x, scale.SampleX(i), 9);
                Assert.Equal(i, scale.NearestSample(x));
            }
        }
    }

    [Theory]
    [InlineData(29)]
    [InlineData(30)]
    [InlineData(77)]
    [InlineData(4096)]
    public void HistoryStrip_SlidToItsLeftEdge_StillSpansThePlot(int latest)
    {
        var scale = HistoryOf(samples: 30);
        double left = scale.LeftEdge(latest);
        for (int i = 0; i < 30; i++) Assert.Equal(498.0 * i / 29, scale.SampleX(latest - 29 + i) - left, 6);
    }

    [Fact]
    public void HistoryScale_PutsValuesOnTheGridlineOfTheirTick()
    {
        var scale = HistoryOf(samples: 30);
        double[] gridlines = [150, 112.5, 75, 37.5, 0];
        Assert.Equal(gridlines, Enumerable.Range(0, 5).Select(scale.TickY));
        Assert.Equal(gridlines, new double[] { 0, 10, 20, 30, 40 }.Select(scale.ValueY));
    }

    [Theory]
    [InlineData(-50, 0)]
    [InlineData(0, 0)]
    [InlineData(249, 5)]
    [InlineData(274, 5)]
    [InlineData(276, 6)]
    [InlineData(900, 10)]
    public void Crosshair_SnapsToTheNearestSample(double x, int sample)
        => Assert.Equal(sample, HistoryOf(samples: 11, width: 500).NearestSample(x));

    [Fact]
    public void CrosshairReadout_StaysInsideThePlot_AndClearOfTheCrosshair()
    {
        const double readoutWidth = 230;
        var scale = HistoryOf(samples: 30);
        for (double x = 0; x <= 498; x++)
        {
            double left = scale.ReadoutLeft(x, readoutWidth);
            Assert.InRange(left, 0, 498 - readoutWidth);
            Assert.True(left >= x + 8 || left + readoutWidth <= x - 8, $"x={x} left={left}");
        }
    }

    [Theory]
    [InlineData(37.42, 12.04, "17:54:04  •  CPU 37.4%  •  Private memory 12.0%")]
    [InlineData(0, double.NaN, "17:54:04  •  CPU 0.0%  •  Private memory —")]
    public void CrosshairReadout_NamesTheTimeAndBothValues(double cpu, double memory, string expected)
        => Assert.Equal(expected, FormatSample("17:54:04", cpu, memory));

    [Fact]
    public void MemoryAxis_CountsInWholeGigabytes_ForAGigabyteSizedApp()
        => Assert.Equal(new[] { "0", "2 GB", "4 GB" }, Labels(MemoryAxis(3.43 * 1024)));

    [Fact]
    public void MemoryAxis_SpacesItsTicksEvenlyInOneUnit_AndStaysCloseToTheData()
    {
        for (double mb = 1; mb < 3_000_000; mb *= 1.013)
        {
            var axis = MemoryAxis(mb);
            string[] labels = Labels(axis);
            string unit = mb >= 1024 ? "GB" : "MB";
            Assert.Equal("0", labels[0]);
            Assert.All(labels.Skip(1), label => Assert.EndsWith(" " + unit, label));
            Assert.EndsWith(" " + unit, axis.FormatValue(mb));

            decimal step = Number(labels[1]);
            for (int i = 0; i < labels.Length; i++) Assert.Equal(step * i, Number(labels[i]));

            double top = (double)Number(labels[^1]) * (unit == "GB" ? 1024 : 1);
            Assert.True(top >= mb * 0.999999 && top <= mb * 2.51, $"{mb} MB gets an axis up to {top} MB");
            Assert.InRange(axis.Steps, 1, 3);
            Assert.Equal(mb / top, axis.Share(mb), 6);
        }
    }

    [Theory]
    [InlineData(1023, "MB")]
    [InlineData(1024, "GB")]
    public void MemoryAxis_ChangesUnitAtOneGigabyte(double mb, string unit) => Assert.EndsWith(unit, MemoryAxis(mb).TickLabel(1));

    [Fact]
    public void TopApps_SumAndCountEveryProcessWithTheSameName_AndLeaveOutWindowsItself()
    {
        long[] privateKb = [993690, 912691, 611430, 313446, 294195, 273203];
        var rows = privateKb.Select((kb, i) => Row("Contoso Chat (Nightly)", 15000 + i, kb)).Concat(new[]
        {
            Row("vmmemCmZygote", 10720, 858931),
            Row("node", 30, 500000),
            Row("NODE", 31, 400000),
            Row("nodemon", 32, 1000),
            Row("System", 4, 9_999_999),
            Row("Idle", 0, 9_999_999),
            Row("empty", 33, 0)
        });

        var apps = TopApps(rows, 5);

        Assert.Equal(new[] { "Contoso Chat (6)", "node (2)", "vmmemCmZygote", "nodemon" }, apps.Select(app => app.Label));
        Assert.Equal("Contoso Chat (Nightly)", apps[0].Name);
        Assert.Equal(6, apps[0].Instances);
        Assert.Equal(3398655 / 1024.0, apps[0].PrivateMb, 6);
        Assert.Equal(900000 / 1024.0, apps[1].PrivateMb, 6);
    }

    [Fact]
    public void TopApps_KeepFullNames_WhenShortOnesWouldMatch()
    {
        var apps = TopApps(new[] { Row("Contoso Chat (Nightly)", 10, 900), Row("Contoso Chat", 11, 800), Row("Contoso Chat", 12, 1) }, 5);
        Assert.Equal(new[] { "Contoso Chat (Nightly)", "Contoso Chat (2)" }, apps.Select(app => app.Label));
    }

    [Fact]
    public void TopApps_KeepOnlyTheLargest_LargestFirst()
    {
        var rows = Enumerable.Range(1, 9).Select(i => Row($"p{i}", 100 + i, i * 1000));
        Assert.Equal(new[] { "p9", "p8", "p7" }, TopApps(rows, 3).Select(app => app.Name));
    }

    [Theory]
    [InlineData("", null, true)]
    [InlineData("nod", null, true)]
    [InlineData("NODE", null, true)]
    [InlineData("300", null, true)]
    [InlineData("301", null, false)]
    [InlineData("", "node", true)]
    [InlineData("", "Node", true)]
    [InlineData("", "nod", false)]
    [InlineData("300", "node", true)]
    [InlineData("zzz", "node", false)]
    public void Filter_MatchesPartOfTheNameOrPid_AndTheAppFilterMatchesTheWholeName(string text, string? app, bool shown)
        => Assert.Equal(shown, MatchesFilter(Row("node", 30012, 1), text, app));

    [Theory]
    [InlineData(84, 84, "84 processes")]
    [InlineData(12, 1284, "12 of 1,284 processes")]
    [InlineData(0, 84, "0 of 84 processes")]
    [InlineData(1, 1, "1 process")]
    public void ProcessCount_SaysWhenAFilterHidesRows(int shown, int total, string expected)
        => Assert.Equal(expected, FormatProcessCount(shown, total));

    [Fact]
    public void Charts_NeverTakeTheHeightOfTheTablesFirstSixRows()
    {
        // The card's border and padding, the filter row, the gap, the table's border, its header, and six rows.
        const double tableCard = 2 + 24 + 32 + 10 + 2 + 31 + 6 * 31;
        const double gap = 12;

        foreach (double width in new double[] { 576, 856, 999, 1000, 1036, 1360 })
        {
            bool narrow = width < 1000;
            for (double height = 100; height < 1400; height += 7)
            {
                var plan = PlanView(MonitorSection.Processes, width, width - PagePadding, height, 420);
                Assert.Equal(narrow, plan.InspectorOverlaysTable);

                double spare = height - gap - tableCard;
                if (plan.Charts == ChartsLayout.ChartsHidden)
                {
                    Assert.True(spare < 162, $"{width}x{height} hides charts it had room for");
                    continue;
                }

                Assert.True(plan.ChartsHeight <= spare, $"{width}x{height}: charts take {plan.ChartsHeight} of {spare}");
                int rows = plan.Charts == ChartsLayout.ChartsStacked ? 2 : 1;
                Assert.True((plan.ChartsHeight - (rows - 1) * gap) / rows >= 160, $"{width}x{height}: {rows} rows of charts in {plan.ChartsHeight}");
                Assert.Equal(narrow, plan.Charts != ChartsLayout.ChartsBeside);
            }
        }

        Assert.Equal(ChartsLayout.ChartsStacked, PlanView(MonitorSection.Processes, 999, 999 - PagePadding, 700, 420).Charts);
    }

    [Theory]
    [InlineData(1036, 964, 600)]
    [InlineData(576, 504, 492)]
    public void Inspector_LeavesRoomForItsSplitter_WhenTheViewIsNarrowerThanItAsksFor(double pageWidth, double viewWidth, double expected)
        => Assert.Equal(expected, PlanView(MonitorSection.Processes, pageWidth, viewWidth, 640, 600).InspectorWidth);

    [Fact]
    public void StackedCharts_StopGrowing_SoATallWindowGivesTheTableTheRest()
        => Assert.Equal(2 * 232 + 12, PlanView(MonitorSection.Processes, 900, 900 - PagePadding, 2000, 420).ChartsHeight);

    [Fact]
    public void ProcessColumns_LeaveWhole_LeastImportantFirst_AsTheTableNarrows()
    {
        var left = new List<ProcessColumn>();
        var before = ColumnsThatFit(ColumnsByPriority, 1400);
        Assert.Equal(8, before.Count);

        for (double width = 1399; width >= 50; width--)
        {
            var shown = ColumnsThatFit(ColumnsByPriority, width);
            left.AddRange(before.Except(shown));
            before = shown;
            double used = ColumnsByPriority.Where(column => shown.Contains(column.Column)).Sum(column => column.Width);
            Assert.True(shown.Count == 1 || used <= width - 2, $"{shown.Count} columns need {used} in {width}");
        }

        Assert.Equal(
            new[]
            {
                ProcessColumn.Threads, ProcessColumn.Handles, ProcessColumn.CpuTime, ProcessColumn.WorkingSet,
                ProcessColumn.Pid, ProcessColumn.Cpu, ProcessColumn.Private
            },
            left);
        Assert.Equal(new[] { ProcessColumn.Name }, before);
    }

    [Theory]
    [InlineData(1000, "Name Private Cpu Pid", "Process RemoteAddress State")]
    [InlineData(1360, "Name Private Cpu Pid WorkingSet CpuTime Handles Threads", "Process RemoteAddress State Pid LocalAddress Count Protocol")]
    public void BesideTheInspector_BothTablesKeepTheirMainColumns_WithinThePagePadding(double pageWidth, string processColumns, string connectionColumns)
    {
        const double splitter = 12;
        const double cardPaddingAndBorder = 2 * (16 + 1);
        var plan = PlanView(MonitorSection.Processes, pageWidth, pageWidth - PagePadding, 700, 420);
        Assert.False(plan.InspectorOverlaysTable);

        double table = pageWidth - PagePadding - splitter - plan.InspectorWidth - cardPaddingAndBorder;
        var processes = ColumnsThatFit(ColumnsByPriority, table);
        var connections = ColumnsThatFit(ConnectionColumnsByPriority, table);
        Assert.Equal(processColumns, string.Join(" ", ColumnsByPriority.Select(column => column.Column).Where(processes.Contains)));
        Assert.Equal(connectionColumns, string.Join(" ", ConnectionColumnsByPriority.Select(column => column.Column).Where(connections.Contains)));
    }

    private static double WidthOf(string processColumn)
        => ColumnsByPriority.Single(column => column.Column.ToString() == processColumn).Width;

    /// <summary>Text widths are measured in 14 px semibold Segoe UI Variable, the font of the table's headings.</summary>
    [Theory]
    [InlineData(nameof(ProcessColumn.Name), 47.8)]
    [InlineData(nameof(ProcessColumn.Pid), 22.3)]
    [InlineData(nameof(ProcessColumn.Cpu), 26.7)]
    [InlineData(nameof(ProcessColumn.Private), 44.0)]
    [InlineData(nameof(ProcessColumn.WorkingSet), 78.1)]
    [InlineData(nameof(ProcessColumn.Threads), 50.3)]
    [InlineData(nameof(ProcessColumn.Handles), 51.3)]
    [InlineData(nameof(ProcessColumn.CpuTime), 61.8)]
    public void ProcessColumn_FitsItsHeadingWithTheSortArrow(string column, double headingText)
    {
        const double headingPadding = 8 + 8;
        const double arrowAndGap = 10 + 4;
        const double hiddenTableArrow = 1;
        Assert.InRange(headingText + arrowAndGap + hiddenTableArrow + headingPadding, 0, WidthOf(column));
    }

    /// <summary>1000 is the narrowest page that puts the inspector beside the table, which leaves the table 462.</summary>
    [Theory]
    [InlineData(null, "Name Private Cpu Pid")]
    [InlineData(nameof(ProcessColumn.Private), "Name Private Cpu Pid")]
    [InlineData(nameof(ProcessColumn.Threads), "Name Private Cpu Threads")]
    [InlineData(nameof(ProcessColumn.CpuTime), "Name Private Cpu CpuTime")]
    public void TheSortedColumn_StaysBesideTheInspector_AndALessImportantOneMakesRoom(string? sortedBy, string expected)
    {
        ProcessColumn? sorted = sortedBy is null ? null : Enum.Parse<ProcessColumn>(sortedBy);
        var shown = ColumnsThatFit(ColumnsByPriority, 462, sorted);
        Assert.Equal(expected, string.Join(" ", ColumnsByPriority.Select(column => column.Column).Where(shown.Contains)));
    }

    [Theory]
    [InlineData(null, "Process RemoteAddress State")]
    [InlineData(nameof(ConnectionColumn.State), "Process RemoteAddress State")]
    [InlineData(nameof(ConnectionColumn.LocalAddress), "Process RemoteAddress LocalAddress")]
    [InlineData(nameof(ConnectionColumn.Protocol), "Process RemoteAddress Protocol")]
    public void TheSortedConnectionColumn_StaysBesideTheInspector_AndALessImportantOneMakesRoom(string? sortedBy, string expected)
    {
        ConnectionColumn? sorted = sortedBy is null ? null : Enum.Parse<ConnectionColumn>(sortedBy);
        var shown = ColumnsThatFit(ConnectionColumnsByPriority, 462, sorted);
        Assert.Equal(expected, string.Join(" ", ConnectionColumnsByPriority.Select(column => column.Column).Where(shown.Contains)));
    }

    [Fact]
    public void TheSortedColumn_AndTheName_ShowAtEveryWidth()
    {
        foreach (var sorted in Enum.GetValues<ProcessColumn>())
        {
            for (double width = 50; width <= 1400; width++)
            {
                var shown = ColumnsThatFit(ColumnsByPriority, width, sorted);
                Assert.Contains(sorted, shown);
                Assert.Contains(ProcessColumn.Name, shown);
                double used = ColumnsByPriority.Where(column => shown.Contains(column.Column)).Sum(column => column.Width);
                Assert.True(used <= width - 2 || shown.All(column => column == sorted || column == ProcessColumn.Name), $"sorted by {sorted}, {shown.Count} columns need {used} in {width}");
            }
        }
    }

    /// <summary>Text widths are measured in 14 px Segoe UI Variable, with every digit as wide as the widest one.</summary>
    [Theory]
    [InlineData(nameof(ProcessColumn.Name), "ApplicationFrameHost", 137.2)]
    [InlineData(nameof(ProcessColumn.Pid), "888888", 45.3)]
    [InlineData(nameof(ProcessColumn.Cpu), "888.8%", 44.7)]
    [InlineData(nameof(ProcessColumn.Private), "888,888.8 MB", 83.3)]
    [InlineData(nameof(ProcessColumn.WorkingSet), "888,888.8 MB", 83.3)]
    [InlineData(nameof(ProcessColumn.Threads), "8,888", 33.2)]
    [InlineData(nameof(ProcessColumn.Handles), "888,888", 48.3)]
    [InlineData(nameof(ProcessColumn.CpuTime), "888:88:88.888", 84.6)]
    public void ProcessColumn_FitsItsWidestUsualValueBetweenItsMargins(string column, string value, double valueText)
    {
        const double margins = 8 + 8;
        Assert.True(valueText + margins <= WidthOf(column), $"{value} needs {valueText + margins} px in {column}");
    }

    [Fact]
    public void ProcessColumn_ShowsAsSoonAsItFitsBetweenTheTablesBorders()
    {
        const double borders = 1 + 1;
        string[] upToWorkingSet =
        [
            nameof(ProcessColumn.Name), nameof(ProcessColumn.Private), nameof(ProcessColumn.Cpu),
            nameof(ProcessColumn.Pid), nameof(ProcessColumn.WorkingSet)
        ];
        double needed = upToWorkingSet.Sum(WidthOf) + borders;

        Assert.Contains(ProcessColumn.WorkingSet, ColumnsThatFit(ColumnsByPriority, needed));
        Assert.DoesNotContain(ProcessColumn.WorkingSet, ColumnsThatFit(ColumnsByPriority, needed - 1));
    }

    [Theory]
    [InlineData(37.4, "CPU 37%")]
    [InlineData(null, "CPU —")]
    public void CpuUsage_RoundsToWholePercent_AndShowsADashWithoutAReading(double? cpu, string expected)
        => Assert.Equal(expected, FormatCpuUsage(cpu));

    [Theory]
    [InlineData(7.6, 12.0, 63.2, "Private memory 12% (7.6 / 63.2 GB)")]
    [InlineData(7.6, null, null, "Private memory 7.6 GB")]
    public void MemoryUsage_LeavesOutTheShare_WhenTheTotalIsUnknown(double gb, double? percent, double? total, string expected)
        => Assert.Equal(expected, FormatMemoryUsage(gb, percent, total));

    [Theory]
    [InlineData(993690, "970.4 MB")]
    [InlineData(1258291, "1,228.8 MB")]
    [InlineData(12_641_894, "12,345.6 MB")]
    [InlineData(1024, "1.0 MB")]
    [InlineData(103, "0.1 MB")]
    [InlineData(52, "0.1 MB")]
    [InlineData(51, "<0.1 MB")]
    [InlineData(8, "<0.1 MB")]
    [InlineData(0, "—")]
    [InlineData(-1, "—")]
    public void Memory_IsAlwaysInMegabytes(long kb, string expected) => Assert.Equal(expected, FormatMemory(kb));

    [Fact]
    public void Memory_NeverReadsZeroMegabytes()
    {
        for (long kb = 0; kb < 5000; kb++) Assert.NotEqual("0.0 MB", FormatMemory(kb));
    }

    [Theory]
    [InlineData(1274, "1,274")]
    [InlineData(30, "30")]
    [InlineData(0, "—")]
    public void Count_UsesSeparators_AndShowsADashForNone(int count, string expected) => Assert.Equal(expected, FormatCount(count));

    [Theory]
    [InlineData(0.0, 25, "0.0%")]
    [InlineData(37.44, 25, "37.4%")]
    [InlineData(-1.0, 25, "—")]
    [InlineData(0.0, 0, "—")]
    public void Cpu_ShowsADash_OnlyWithoutAReading(double percent, int threads, string expected)
        => Assert.Equal(expected, FormatCpu(percent, threads));

    [Theory]
    [InlineData("0:02:32.134", 25, "0:02:32.134")]
    [InlineData("0:00:00.000", 25, "0:00:00.000")]
    [InlineData("0:00:00.000", 0, "—")]
    public void CpuTime_ShowsADash_OnlyWithoutThreads(string time, int threads, string expected)
        => Assert.Equal(expected, FormatCpuTime(time, threads));

    [Theory]
    [InlineData(nameof(ProcessColumn.Cpu))]
    [InlineData(nameof(ProcessColumn.CpuTime))]
    public void ProcessWithoutCpuReadings_SortsBelowARealZero(string column)
    {
        var none = Row("a-none", 1, 5, threads: 0, cpuSeconds: 0);
        var zero = Row("z-zero", 2, 5, threads: 4, cpuSeconds: 0);
        var sort = new ProcessSort(Enum.Parse<ProcessColumn>(column), Descending: true);

        Assert.Equal("z-zero a-none", Names(ArrangeProcesses(new[] { none, zero }, "", null, sort)));
        Assert.Equal("a-none z-zero", Names(ArrangeProcesses(new[] { zero, none }, "", null, sort with { Descending = false })));
    }

    [Fact]
    public void Processes_StartWithTheLargestPrivateMemoryFirst() => Assert.Equal("Beta delta gamma alpha", Sorted(ProcessSort.Default));

    /// <summary>No two columns share an order, so a column that sorts by another one's value fails.</summary>
    [Theory]
    [InlineData(nameof(ProcessColumn.Name), "alpha Beta delta gamma", "gamma delta Beta alpha")]
    [InlineData(nameof(ProcessColumn.Pid), "gamma Beta delta alpha", "alpha delta Beta gamma")]
    [InlineData(nameof(ProcessColumn.Cpu), "Beta delta alpha gamma", "gamma alpha delta Beta")]
    [InlineData(nameof(ProcessColumn.Private), "alpha gamma delta Beta", "Beta delta gamma alpha")]
    [InlineData(nameof(ProcessColumn.WorkingSet), "delta alpha gamma Beta", "Beta gamma alpha delta")]
    [InlineData(nameof(ProcessColumn.Threads), "delta Beta gamma alpha", "alpha gamma Beta delta")]
    [InlineData(nameof(ProcessColumn.Handles), "alpha delta gamma Beta", "Beta gamma delta alpha")]
    [InlineData(nameof(ProcessColumn.CpuTime), "Beta gamma alpha delta", "delta alpha gamma Beta")]
    public void EveryColumn_SortsByItsOwnValue_BothWays(string column, string ascending, string descending)
    {
        var parsed = Enum.Parse<ProcessColumn>(column);
        Assert.Equal(ascending, Sorted(new ProcessSort(parsed, Descending: false)));
        Assert.Equal(descending, Sorted(new ProcessSort(parsed, Descending: true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Ties_GoByNameThenPid_InEitherDirection(bool descending)
    {
        var rows = new[] { Row("b", 9, 5), Row("a", 8, 5), Row("a", 3, 5) };
        var arranged = ArrangeProcesses(rows, "", null, new ProcessSort(ProcessColumn.Private, descending));
        Assert.Equal(new[] { 3, 8, 9 }, arranged.Select(row => row.Pid));
    }

    [Fact]
    public void ClickingAHeader_StartsReadingsHighestFirstAndNamesLowestFirst_AndASecondClickTurnsItAround()
    {
        var cpu = ProcessSort.Default.Next(ProcessColumn.Cpu);
        Assert.Equal(new ProcessSort(ProcessColumn.Cpu, Descending: true), cpu);

        var turned = cpu.Next(ProcessColumn.Cpu);
        Assert.Equal(new ProcessSort(ProcessColumn.Cpu, Descending: false), turned);
        Assert.Equal(new ProcessSort(ProcessColumn.Cpu, Descending: true), turned.Next(ProcessColumn.Cpu));

        Assert.Equal(new ProcessSort(ProcessColumn.Name, Descending: false), cpu.Next(ProcessColumn.Name));
        Assert.Equal(new ProcessSort(ProcessColumn.Pid, Descending: false), cpu.Next(ProcessColumn.Pid));
    }

    [Fact]
    public void Arranging_AppliesTheTextFilter_TheAppFilter_AndTheOrder()
    {
        var rows = new[] { Row("node", 2, 5), Row("node", 21, 5), Row("node", 10, 5), Row("nodemon", 22, 5), Row("dwm", 23, 5) };
        var arranged = ArrangeProcesses(rows, "2", "node", new ProcessSort(ProcessColumn.Pid, Descending: true));
        Assert.Equal(new[] { 21, 2 }, arranged.Select(row => row.Pid));
    }

    [Fact]
    public void Order_IsReported_OnlyWhenItHolds()
    {
        Assert.True(IsInOrder(new[] { Beta, Gamma, Alpha }, ProcessSort.Default));
        Assert.False(IsInOrder(new[] { Gamma, Beta, Alpha }, ProcessSort.Default));
        Assert.False(IsInOrder(new[] { Beta, Alpha, Gamma }, ProcessSort.Default));
        Assert.True(IsInOrder(Array.Empty<LiveProcessRow>(), ProcessSort.Default));
        Assert.True(IsInOrder(new[] { Alpha }, ProcessSort.Default));
    }

    private static LiveProcessRow Child(string name, int pid, int? parentPid)
    {
        var row = new LiveProcessRow { Pid = pid, Generation = 1 };
        row.Update(name, parentPid, 0, 8, 5, 50, 1000, 1000, 0, 1, "0:00:01.000");
        return row;
    }

    private static string Tree(IEnumerable<TreeLine> lines) => string.Join(" ", lines.Select(line =>
        $"{line.Process.Name}:{line.Depth}{(!line.HasChildren ? "." : line.IsExpanded ? "+" : "-")}"));

    private static readonly LiveProcessRow[] Family =
    [
        Child("explorer", 500, null),
        Child("code", 600, 500),
        Child("services", 100, null),
        Child("svchost", 110, 100),
        Child("node", 610, 600),
        Child("orphan", 700, 999),
        Child("notepad", 510, 500),
    ];

    [Fact]
    public void Tree_PutsEachProcessUnderItsParent_InTheOrderTheyCameIn()
        => Assert.Equal(
            "explorer:0+ code:1+ node:2. notepad:1. services:0+ svchost:1. orphan:0.",
            Tree(ArrangeTree(Family, "", null, new HashSet<LiveProcessRow>())));

    [Fact]
    public void Tree_HidesWhatIsUnderACollapsedProcess()
        => Assert.Equal(
            "explorer:0+ code:1- notepad:1. services:0- orphan:0.",
            Tree(ArrangeTree(Family, "", null, new HashSet<LiveProcessRow> { Family[1], Family[2] })));

    [Fact]
    public void Tree_WithAFilter_ShowsEveryMatchUnderItsParents()
    {
        var collapsed = new HashSet<LiveProcessRow> { Family[0], Family[1] };
        Assert.Equal("explorer:0+ code:1+ node:2.", Tree(ArrangeTree(Family, "nod", null, collapsed)));
        Assert.Equal("explorer:0+ notepad:1.", Tree(ArrangeTree(Family, "", "notepad", collapsed)));
        Assert.Equal("services:0+ svchost:1.", Tree(ArrangeTree(Family, "110", null, collapsed)));
        Assert.Empty(ArrangeTree(Family, "nothing", null, collapsed));
    }

    [Fact]
    public void Tree_StartsATreeAtAProcessThatIsItsOwnParent()
        => Assert.Equal("idle:0. system:0.", Tree(ArrangeTree(new[] { Child("idle", 0, 0), Child("system", 4, null) }, "", null, new HashSet<LiveProcessRow>())));

    [Fact]
    public void HoldingTheOrder_DropsProcessesThatExited_AndAppendsNewOnes()
    {
        var gone = Row("gone", 77, 1);
        var fresh = Row("fresh", 78, 9999);
        Assert.Equal("gamma alpha fresh Beta", Names(KeepOrder(new[] { Gamma, gone, Alpha }, new[] { fresh, Beta, Gamma, Alpha })));
    }

    [Fact]
    public void AChangedReading_PutsTheListOutOfOrder_UntilItIsArrangedAgain()
    {
        var x = Row("x", 1, 300);
        var y = Row("y", 2, 200);
        var shown = new List<LiveProcessRow> { x, y };
        Assert.True(IsInOrder(shown, ProcessSort.Default));

        y.Update("y", null, 0, 8, 5, 50, 400, 1000, 0, 1, "0:00:01.000");
        Assert.False(IsInOrder(shown, ProcessSort.Default));

        var arranged = ArrangeProcesses(shown, "", null, ProcessSort.Default);
        Assert.Equal("y x", Names(arranged));
        Assert.True(IsInOrder(arranged, ProcessSort.Default));
    }

    [Theory]
    [InlineData(0, 1000)]
    [InlineData(400, 600)]
    public void Resort_WaitsOutOneSecond(long millisecondsSinceLast, int expectedWait)
        => Assert.Equal(TimeSpan.FromMilliseconds(expectedWait), ResortWait(millisecondsSinceLast));

    [Theory]
    [InlineData(1000)]
    [InlineData(60000)]
    public void Resort_IsDue_AfterOneSecond(long millisecondsSinceLast)
        => Assert.True(ResortWait(millisecondsSinceLast) <= TimeSpan.Zero);

    [Fact]
    public void AfterOneLateResort_TheNextSamplesAreSortedAsTheyArrive()
    {
        // The runner samples every 2 seconds. The first sample here comes 400 ms after a re-sort, so it has to wait.
        long resortedAt = 0;
        var waits = new List<double>();
        for (long sample = 400; sample <= 8400; sample += 2000)
        {
            double wait = Math.Max(0, ResortWait(sample - resortedAt).TotalMilliseconds);
            waits.Add(wait);
            resortedAt = sample + (long)wait;
        }
        Assert.Equal([600, 0, 0, 0, 0], waits);
    }

    [Theory]
    [InlineData(1360, 1288)]
    [InlineData(1000, 928)]
    [InlineData(999, 927)]
    [InlineData(576, 504)]
    public void Connections_GiveTheInspectorTheSamePlaceAsProcesses_AndHaveNoCharts(double pageWidth, double viewWidth)
    {
        var processes = PlanView(MonitorSection.Processes, pageWidth, viewWidth, 700, 420);
        var connections = PlanView(MonitorSection.Connections, pageWidth, viewWidth, 700, 420);

        Assert.NotEqual(ChartsLayout.ChartsHidden, processes.Charts);
        Assert.Equal(ChartsLayout.ChartsHidden, connections.Charts);
        Assert.Equal(0, connections.ChartsHeight);
        Assert.Equal(pageWidth < 1000, connections.InspectorOverlaysTable);
        Assert.Equal(420, connections.InspectorWidth);
        Assert.Equal((processes.InspectorOverlaysTable, processes.InspectorWidth), (connections.InspectorOverlaysTable, connections.InspectorWidth));
    }

    [Theory]
    [InlineData(null, MonitorSection.Connections, null)]
    [InlineData(null, MonitorSection.Processes, null)]
    [InlineData(MonitorSection.Processes, MonitorSection.Processes, null)]
    [InlineData(MonitorSection.Connections, MonitorSection.Connections, null)]
    [InlineData(MonitorSection.Processes, MonitorSection.Connections, MonitorSection.Processes)]
    [InlineData(MonitorSection.Connections, MonitorSection.Processes, MonitorSection.Connections)]
    public void OnlyAnotherSelectedTab_ChangesTheSection(MonitorSection? selectedTab, MonitorSection active, MonitorSection? expected)
        => Assert.Equal(expected, SectionToOpen(selectedTab, active));

    [Fact]
    public void ConnectionColumns_LeaveWhole_AndTheProcessAndRemoteAddressStayLongest()
    {
        var left = new List<ConnectionColumn>();
        var before = ColumnsThatFit(ConnectionColumnsByPriority, 1254);
        Assert.Equal(7, before.Count);

        for (double width = 1253; width >= 330; width--)
        {
            var shown = ColumnsThatFit(ConnectionColumnsByPriority, width);
            left.AddRange(before.Except(shown));
            before = shown;
        }

        Assert.Equal(
            new[]
            {
                ConnectionColumn.Protocol, ConnectionColumn.Count, ConnectionColumn.LocalAddress,
                ConnectionColumn.Pid, ConnectionColumn.State
            },
            left);
    }

    [Theory]
    [InlineData(7, 2, 7)]
    [InlineData(0, 2, 0)]
    [InlineData(7, -1, 7)]
    [InlineData(-1, 2, 2)]
    [InlineData(-1, -1, -1)]
    public void ClosingTheInspector_FocusesTheHighlightedRow_ThenTheOneItWasOpenedFrom(int highlighted, int opener, int expected)
        => Assert.Equal(expected, RowToFocus(highlighted, opener));

    [Theory]
    [InlineData("sshd.exe", 4192, true, "sshd.exe (PID 4192)")]
    [InlineData("Secure System", 236, true, "Secure System (PID 236)")]
    [InlineData("System", 4, false, "System (PID 4) belongs to the system and can't be inspected")]
    [InlineData("[System Process]", 0, false, "[System Process] (PID 0) belongs to the system and can't be inspected")]
    public void SelectedConnection_NamesItsProcess_AndSaysWhenItCannotBeInspected(string name, int pid, bool canInspect, string expected)
    {
        var connection = Connection(name, pid);
        Assert.Equal(canInspect, CanInspect(connection));
        Assert.Equal(expected, DescribeSelection(connection));
    }

    [Fact]
    public void WithoutASelectedConnection_TheUserIsAskedToSelectOne()
        => Assert.Equal("Select a connection to inspect its process", DescribeSelection(null));

    [Theory]
    [InlineData("node.exe", 30, "node")]
    [InlineData("helper.EXE", 31, "helper")]
    [InlineData("Contoso Chat (Nightly).exe", 32, "Contoso Chat (Nightly)")]
    [InlineData("Secure System", 33, "Secure System")]
    [InlineData("chrome.exe", 30, null)]
    [InlineData("node.exe", 99, null)]
    public void ConnectionOwner_HasTheSamePidAndName_SoAReusedPidIsNotMistakenForIt(string processName, int pid, string? expected)
    {
        var processes = new[] { Row("node", 30, 1), Row("helper", 31, 1), Row("Contoso Chat (Nightly)", 32, 1), Row("Secure System", 33, 1) };
        Assert.Equal(expected, FindOwner(Connection(processName, pid), processes)?.Name);
    }

    [Theory]
    [InlineData("missing_tool", "Settings")]
    [InlineData("eula_required", "Settings")]
    [InlineData("error", "Refresh")]
    [InlineData("a state this version does not know", "Refresh")]
    public void SamplingProblem_SaysWhereToFixIt_WithoutNamingACommandLineTool(string state, string whereToFixIt)
    {
        var (title, message) = DescribeProblem(state);

        Assert.Contains(whereToFixIt, message);
        foreach (string tool in new[] { "pslist", "psinfo", "tcpvcon", "tcpview", ".exe", "CLI", state })
        {
            Assert.DoesNotContain(tool, $"{title} {message}", StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SamplingProblems_WithDifferentFixes_HaveDifferentTitles()
    {
        string[] titles = [DescribeProblem("missing_tool").Title, DescribeProblem("eula_required").Title, DescribeProblem("error").Title];
        Assert.Equal(3, titles.Distinct().Count());
    }
}
