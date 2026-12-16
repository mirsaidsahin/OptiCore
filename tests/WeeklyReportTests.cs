using OptiCore.Engine.Core;
using OptiCore.Engine.Journal;
using OptiCore.Engine.Modules;

namespace OptiCore.Tests;

public class WeeklyReportTests
{
    // Monday 2026-12-07 00:00 local is the start of ISO week 2026-W50.
    private static readonly DateTime Week = new(2026, 12, 7);
    private static DateTime Utc(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
    private static long Ms(DateTime local) => new DateTimeOffset(Utc(local)).ToUnixTimeMilliseconds();

    [Theory]
    [InlineData(2026, 12, 7, "2026-W50")]
    [InlineData(2026, 12, 13, "2026-W50")]   // Sunday still belongs to the week that started on Monday
    [InlineData(2026, 12, 14, "2026-W51")]
    [InlineData(2027, 1, 1, "2026-W53")]     // ISO year differs from the calendar year
    [InlineData(2024, 12, 30, "2025-W01")]
    public void Weeks_follow_ISO_8601(int y, int m, int d, string id) => Assert.Equal(id, WeeklyReportService.WeekId(new DateTime(y, m, d, 15, 0, 0)));

    [Fact]
    public void Week_start_is_the_Monday_and_ids_round_trip()
    {
        Assert.Equal(Week, WeeklyReportService.WeekStart(new DateTime(2026, 12, 13, 23, 59, 0)));
        Assert.Equal(Week, WeeklyReportService.WeekStartOf("2026-W50"));
        Assert.Throws<RpcException>(() => WeeklyReportService.WeekStartOf("../../x"));
    }

    private static List<MinuteStat> Minutes(DateTime startLocal, int count, double cpu, double mem) =>
        [.. Enumerable.Range(0, count).Select(i => new MinuteStat { T = Ms(startLocal.AddMinutes(i)), Cpu = cpu, CpuMax = cpu + 10, Mem = mem, Temp = 50 + i % 5 })];

    [Fact]
    public void Averages_and_the_comparison_with_the_previous_week_come_from_the_measured_minutes()
    {
        var inputs = new WeeklyInputs
        {
            Minutes = [.. Minutes(Week.AddDays(-7), 120, 40, 60), .. Minutes(Week.AddHours(1), 200, 20, 50), .. Minutes(Week.AddDays(10), 50, 99, 99)],
        };
        var r = WeeklyReportService.Compose(inputs, Week, Utc(Week.AddDays(8)));
        Assert.True(r.Usage.HasData);
        Assert.Equal(200, r.Usage.Minutes);
        Assert.Equal(20, r.Usage.AvgCpu, 6);
        Assert.Equal(50, r.Usage.AvgRam, 6);
        Assert.Equal(30, r.Usage.PeakCpu);
        Assert.Equal(40, r.Usage.PrevAvgCpu!.Value, 6);
        Assert.Equal(60, r.Usage.PrevAvgRam!.Value, 6);
        Assert.False(r.Partial);
        Assert.Equal("2026-W50", r.Id);
    }

    [Fact]
    public void Sections_without_data_say_so_and_nothing_is_invented()
    {
        var r = WeeklyReportService.Compose(new WeeklyInputs { Boots = null }, Week, Utc(Week.AddDays(3)));
        Assert.True(r.Partial);
        Assert.False(r.Usage.HasData);
        Assert.False(r.Health.HasData);
        Assert.False(r.Boot.HasData);
        Assert.True(r.Boot.Denied);
        Assert.False(r.Disk.HasData);
        Assert.False(r.Apps.HasData);
        Assert.False(r.Stability.HasData);        // unknown, not zero
        Assert.False(r.Actions.HasData);
        Assert.Empty(r.Recommendations);
        Assert.False(r.HasAnyData);
        Assert.Null(r.Usage.PrevAvgCpu);
    }

    [Fact]
    public void Too_few_minutes_are_not_enough_for_an_average() =>
        Assert.False(WeeklyReportService.Compose(new WeeklyInputs { Minutes = Minutes(Week.AddHours(2), 5, 50, 50) }, Week, Utc(Week.AddDays(2))).Usage.HasData);

    [Fact]
    public void Health_score_boot_time_and_disk_trend_compare_with_last_week()
    {
        var inputs = new WeeklyInputs
        {
            Health = [new HealthPoint { T = Ms(Week.AddDays(-3)), Score = 70 }, new HealthPoint { T = Ms(Week.AddDays(-1)), Score = 72 }, new HealthPoint { T = Ms(Week.AddDays(1)), Score = 80 }, new HealthPoint { T = Ms(Week.AddDays(4)), Score = 85 }],
            Boots =
            [
                new BootRecord { Time = Utc(Week.AddDays(-2)), TotalMs = 60000 },
                new BootRecord { Time = Utc(Week.AddDays(1)), TotalMs = 30000 }, new BootRecord { Time = Utc(Week.AddDays(2)), TotalMs = 50000 },
            ],
            Storage =
            [
                new StoragePoint { T = Ms(Week.AddHours(-5)), Letter = "C", Free = 100L << 30, Total = 500L << 30 },
                new StoragePoint { T = Ms(Week.AddDays(3)), Letter = "C", Free = 90L << 30, Total = 500L << 30 },
                new StoragePoint { T = Ms(Week.AddDays(2)), Letter = "D", Free = 50L << 30, Total = 100L << 30 }, // only one point: no trend
            ],
        };
        var r = WeeklyReportService.Compose(inputs, Week, Utc(Week.AddDays(8)));
        Assert.Equal((85, 72), (r.Health.Now, r.Health.Previous));
        Assert.Equal(2, r.Boot.Count);
        Assert.Equal(40, r.Boot.AvgSeconds!.Value, 6);
        Assert.Equal(60, r.Boot.PrevAvgSeconds!.Value, 6);
        var c = Assert.Single(r.Disk.Drives);
        Assert.Equal("C", c.Letter);
        Assert.Equal(-(10L << 30), c.FreeChangeBytes);
    }

    [Fact]
    public void Top_five_apps_are_ranked_by_cpu_time_across_the_days_of_the_week()
    {
        var days = new Dictionary<string, Dictionary<string, double[]>>
        {
            ["20261207"] = new() { ["a"] = [100, 1000, 10], ["b"] = [50, 400, 10], ["c"] = [1, 1, 1], ["d"] = [2, 2, 1], ["e"] = [3, 3, 1], ["f"] = [4, 4, 1] },
            ["20261208"] = new() { ["b"] = [80, 600, 10], ["g"] = [10, 10, 1] },
            ["20261130"] = new() { ["zzz"] = [9999, 1, 1] }, // last week: ignored
        };
        var r = WeeklyReportService.Compose(new WeeklyInputs { AppDays = days }, Week, Utc(Week.AddDays(8)));
        Assert.Equal(["b", "a", "g", "f", "e"], r.Apps.Top.Select(x => x.Name));
        Assert.Equal(130, r.Apps.Top[0].CpuSeconds);
        Assert.Equal(50, r.Apps.Top[0].AvgMemoryMb);   // (400 + 600) / 20 samples
    }

    [Fact]
    public void Actions_come_from_the_journal_without_simulations_and_recommendations_from_open_findings()
    {
        var real = new ChangeSet { Id = "a", Time = Utc(Week.AddDays(1)), Source = "cleanup", Title = Loc.T("Temizlik", "Cleanup"), BytesFreed = 1000, Entries = [new() { Kind = "reg.value", Applied = true }] };
        var sim = new ChangeSet { Id = "b", Time = Utc(Week.AddDays(1)), Source = "tweaks", Title = "sim", Simulated = true, Entries = [new() { Kind = "reg.value", Applied = true }] };
        var old = new ChangeSet { Id = "c", Time = Utc(Week.AddDays(-9)), Source = "tweaks", Title = "old", Entries = [new() { Kind = "reg.value", Applied = true }] };
        var findings = new List<Finding>
        {
            new() { Id = "x.info", Severity = Severity.Info, Penalty = 0, Title = "info" },
            new() { Id = "x.warn", Severity = Severity.Warning, Penalty = 5, Title = "warn", Actions = [new FindingAction { Route = "cleanup" }] },
            new() { Id = "x.crit", Severity = Severity.Critical, Penalty = 20, Title = "crit" },
            new() { Id = "x.ign", Severity = Severity.Critical, Penalty = 30, Title = "ignored", Ignored = true },
            new() { Id = "x.warn2", Severity = Severity.Warning, Penalty = 9, Title = "warn2" },
            new() { Id = "x.warn3", Severity = Severity.Warning, Penalty = 1, Title = "warn3" },
        };
        var r = WeeklyReportService.Compose(new WeeklyInputs { Journal = [real, sim, old], Findings = findings }, Week, Utc(Week.AddDays(8)));
        Assert.Equal(1, r.Actions.Count);
        Assert.Equal(1000, r.Actions.BytesFreed);
        Assert.Equal(["x.crit", "x.warn2", "x.warn"], r.Recommendations.Select(x => x.Id));
        Assert.Equal("cleanup", r.Recommendations[2].Route);
    }

    [Fact]
    public void Crash_counts_are_shown_only_when_the_event_logs_could_be_read()
    {
        var read = WeeklyReportService.Compose(new WeeklyInputs { Events = new EventCounts(3, 1, 0, 2, ["app (3)"]), OpticoreCrashes = 1 }, Week, Utc(Week.AddDays(8)));
        Assert.True(read.Stability.HasData);
        Assert.Equal((3, 1, 0, 2, 1), (read.Stability.AppCrashes, read.Stability.AppHangs, read.Stability.BlueScreens, read.Stability.UnexpectedShutdowns, read.Stability.OpticoreCrashes));
        var unread = WeeklyReportService.Compose(new WeeklyInputs { OpticoreCrashes = 1 }, Week, Utc(Week.AddDays(8)));
        Assert.False(unread.Stability.HasData);
        Assert.Equal(1, unread.Stability.OpticoreCrashes);
    }
}
