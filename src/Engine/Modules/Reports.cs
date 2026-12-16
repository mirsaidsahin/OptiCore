using System.Globalization;
using System.Text.RegularExpressions;
using OptiCore.Engine.Core;
using OptiCore.Engine.Journal;

namespace OptiCore.Engine.Modules;

public sealed class UsageSection
{
    public bool HasData { get; set; }
    /// <summary>How many one-minute measurements the averages are based on.</summary>
    public int Minutes { get; set; }
    public double AvgCpu { get; set; }
    public double AvgRam { get; set; }
    public double PeakCpu { get; set; }
    public double? MaxTemp { get; set; }
    public double? PrevAvgCpu { get; set; }
    public double? PrevAvgRam { get; set; }
}

public sealed class HealthSection
{
    public bool HasData { get; set; }
    public int? Now { get; set; }
    public int? Previous { get; set; }
}

public sealed class BootSection
{
    public bool HasData { get; set; }
    /// <summary>Windows only lets administrators read its boot trace.</summary>
    public bool Denied { get; set; }
    public int Count { get; set; }
    public double? AvgSeconds { get; set; }
    public double? PrevAvgSeconds { get; set; }
}

public sealed class DriveTrend
{
    public string Letter { get; set; } = "";
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }
    /// <summary>Free space now minus free space at the start of the week (negative = it shrank).</summary>
    public long FreeChangeBytes { get; set; }
}

public sealed class DiskSection
{
    public bool HasData { get; set; }
    public List<DriveTrend> Drives { get; set; } = [];
}

public sealed class AppUsage
{
    public string Name { get; set; } = "";
    public double CpuSeconds { get; set; }
    public long AvgMemoryMb { get; set; }
}

public sealed class AppsSection
{
    public bool HasData { get; set; }
    public List<AppUsage> Top { get; set; } = [];
}

public sealed class StabilitySection
{
    /// <summary>False when Windows' event logs could not be read: the counts are then unknown, not zero.</summary>
    public bool HasData { get; set; }
    public int AppCrashes { get; set; }
    public int AppHangs { get; set; }
    public int BlueScreens { get; set; }
    public int UnexpectedShutdowns { get; set; }
    public List<string> TopApps { get; set; } = [];
    /// <summary>Crashes and unexpected exits of OptiCore itself (from its own crash record).</summary>
    public int OpticoreCrashes { get; set; }
}

public sealed class ReportAction
{
    public DateTime Time { get; set; }
    public string Source { get; set; } = "";
    public LText Title { get; set; }
    public int Changes { get; set; }
    public long BytesFreed { get; set; }
    public bool Undone { get; set; }
}

public sealed class ActionsSection
{
    public bool HasData { get; set; }
    public int Count { get; set; }
    public long BytesFreed { get; set; }
    public List<ReportAction> Items { get; set; } = [];
}

public sealed class ReportAdvice
{
    public string Id { get; set; } = "";
    public LText Title { get; set; }
    public LText Detail { get; set; }
    public string? Route { get; set; }
}

public sealed class WeeklyReport
{
    /// <summary>ISO week, e.g. 2026-W51.</summary>
    public string Id { get; set; } = "";
    public DateTime Generated { get; set; }
    /// <summary>Start of the week (Monday 00:00 local time) as UTC.</summary>
    public DateTime From { get; set; }
    /// <summary>End of the covered period: the end of the week, or the moment of generation for a week still in progress.</summary>
    public DateTime To { get; set; }
    public bool Partial { get; set; }
    public string Version { get; set; } = "";
    public UsageSection Usage { get; set; } = new();
    public HealthSection Health { get; set; } = new();
    public BootSection Boot { get; set; } = new();
    public DiskSection Disk { get; set; } = new();
    public AppsSection Apps { get; set; } = new();
    public StabilitySection Stability { get; set; } = new();
    public ActionsSection Actions { get; set; } = new();
    public List<ReportAdvice> Recommendations { get; set; } = [];
    /// <summary>True when at least one section has real data.</summary>
    public bool HasAnyData => Usage.HasData || Health.HasData || Boot.HasData || Disk.HasData || Apps.HasData || Stability.HasData || Actions.HasData;
}

/// <summary>The raw material of one report, already read from the stores. Keeping it separate makes the arithmetic testable.</summary>
public sealed class WeeklyInputs
{
    public List<MinuteStat> Minutes { get; set; } = [];
    public List<HealthPoint> Health { get; set; } = [];
    /// <summary>Null when Windows denied access to the boot trace.</summary>
    public List<BootRecord>? Boots { get; set; }
    public List<StoragePoint> Storage { get; set; } = [];
    /// <summary>Per-app daily usage by local date (yyyyMMdd): name → [cpu seconds, memory sum (MB), samples].</summary>
    public Dictionary<string, Dictionary<string, double[]>> AppDays { get; set; } = [];
    public EventCounts? Events { get; set; }
    public List<ChangeSet> Journal { get; set; } = [];
    public int OpticoreCrashes { get; set; }
    public List<Finding> Findings { get; set; } = [];
}

public sealed record EventCounts(int Crashes, int Hangs, int BlueScreens, int Unexpected, List<string> TopApps);

/// <summary>
/// Builds a weekly summary from data OptiCore already keeps (nothing new is measured), compares it with the
/// previous week where data exists, and says "no data" for any section it cannot back with numbers.
/// </summary>
public sealed class WeeklyReportService
{
    private static readonly Regex IdPattern = new(@"^\d{4}-W\d{2}$", RegexOptions.Compiled);
    private const string AutoFile = "reports/auto.json";

    private readonly DataStore _store;
    private readonly InsightsEngine _insights;
    private readonly DiagnosticsService _diagnostics;
    private readonly ChangeJournal _journal;
    private readonly NotificationCenter _notices;
    private readonly CrashRecorder _crashes;
    private readonly object _gate = new();
    private Timer? _timer;

    public WeeklyReportService(DataStore store, InsightsEngine insights, DiagnosticsService diagnostics, ChangeJournal journal, NotificationCenter notices, CrashRecorder crashes)
    {
        _store = store; _insights = insights; _diagnostics = diagnostics; _journal = journal; _notices = notices; _crashes = crashes;
    }

    // ------------------------------------------------------------------ weeks
    public static string WeekId(DateTime local) => $"{ISOWeek.GetYear(local):D4}-W{ISOWeek.GetWeekOfYear(local):D2}";

    public static DateTime WeekStart(DateTime local) => local.Date.AddDays(-(((int)local.DayOfWeek + 6) % 7));

    public static DateTime WeekStartOf(string id)
    {
        var m = IdPattern.Match(id);
        if (!m.Success) throw RpcException.Invalid("Bad week id");
        int year = int.Parse(id[..4], CultureInfo.InvariantCulture), week = int.Parse(id[6..], CultureInfo.InvariantCulture);
        if (week is < 1 or > 53) throw RpcException.Invalid("Bad week id");
        return ISOWeek.ToDateTime(year, week, DayOfWeek.Monday);
    }

    private static DateTime Utc(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();
    private static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    // ------------------------------------------------------------------ composition (pure)
    internal static WeeklyReport Compose(WeeklyInputs i, DateTime weekStartLocal, DateTime nowUtc)
    {
        var from = Utc(weekStartLocal);
        var end = Utc(weekStartLocal.AddDays(7));
        var to = nowUtc < end ? nowUtc : end;
        var prevFrom = Utc(weekStartLocal.AddDays(-7));
        var r = new WeeklyReport
        {
            Id = WeekId(weekStartLocal), Generated = nowUtc, From = from, To = to, Partial = nowUtc < end, Version = OptiCoreEngine.Version,
        };
        long f = Ms(from), t = Ms(to), pf = Ms(prevFrom);

        // ---- processor and memory
        var cur = i.Minutes.Where(m => m.T >= f && m.T < t).ToList();
        var prev = i.Minutes.Where(m => m.T >= pf && m.T < f).ToList();
        if (cur.Count >= 10)
        {
            r.Usage = new UsageSection
            {
                HasData = true, Minutes = cur.Count, AvgCpu = cur.Average(m => m.Cpu), AvgRam = cur.Average(m => m.Mem), PeakCpu = cur.Max(m => m.CpuMax),
                MaxTemp = cur.Where(m => m.Temp is not null).Select(m => m.Temp).Max(),
                PrevAvgCpu = prev.Count >= 10 ? prev.Average(m => m.Cpu) : null, PrevAvgRam = prev.Count >= 10 ? prev.Average(m => m.Mem) : null,
            };
        }

        // ---- health score
        var health = i.Health.OrderBy(h => h.T).ToList();
        var nowPoint = health.LastOrDefault(h => h.T >= f && h.T < t);
        if (nowPoint is not null)
            r.Health = new HealthSection { HasData = true, Now = nowPoint.Score, Previous = health.LastOrDefault(h => h.T >= pf && h.T < f)?.Score };

        // ---- boot time
        if (i.Boots is null) r.Boot = new BootSection { Denied = true };
        else
        {
            var b = i.Boots.Where(x => x.Time >= from && x.Time < to && x.TotalMs > 0).ToList();
            var pb = i.Boots.Where(x => x.Time >= prevFrom && x.Time < from && x.TotalMs > 0).ToList();
            if (b.Count > 0)
                r.Boot = new BootSection { HasData = true, Count = b.Count, AvgSeconds = b.Average(x => x.TotalMs) / 1000.0, PrevAvgSeconds = pb.Count > 0 ? pb.Average(x => x.TotalMs) / 1000.0 : null };
        }

        // ---- free disk space
        foreach (var g in i.Storage.GroupBy(p => p.Letter, StringComparer.OrdinalIgnoreCase))
        {
            var points = g.OrderBy(p => p.T).ToList();
            var inWeek = points.Where(p => p.T >= f && p.T < t).ToList();
            if (inWeek.Count == 0) continue;
            // The last measurement before the week is the fairest starting line; otherwise the first one inside it.
            var start = points.LastOrDefault(p => p.T < f && p.T >= f - 3 * 86400000L) ?? inWeek[0];
            var last = inWeek[^1];
            if (ReferenceEquals(start, last)) continue;
            r.Disk.Drives.Add(new DriveTrend { Letter = g.Key, TotalBytes = last.Total, FreeBytes = last.Free, FreeChangeBytes = last.Free - start.Free });
        }
        r.Disk.HasData = r.Disk.Drives.Count > 0;

        // ---- heaviest apps (by CPU time)
        var days = new Dictionary<string, (double Cpu, double Mem, double Samples)>(StringComparer.OrdinalIgnoreCase);
        for (var d = weekStartLocal.Date; d < weekStartLocal.Date.AddDays(7) && Utc(d) < to; d = d.AddDays(1))
        {
            if (!i.AppDays.TryGetValue(d.ToString("yyyyMMdd", CultureInfo.InvariantCulture), out var day)) continue;
            foreach (var (name, v) in day)
            {
                if (v.Length != 3) continue;
                var c = days.GetValueOrDefault(name);
                days[name] = (c.Cpu + v[0], c.Mem + v[1], c.Samples + v[2]);
            }
        }
        var top = days.OrderByDescending(x => x.Value.Cpu).Take(5)
            .Select(x => new AppUsage { Name = x.Key, CpuSeconds = x.Value.Cpu, AvgMemoryMb = (long)(x.Value.Mem / Math.Max(1, x.Value.Samples)) }).ToList();
        r.Apps = new AppsSection { HasData = top.Count > 0, Top = top };

        // ---- crashes and blue screens
        if (i.Events is { } ev)
            r.Stability = new StabilitySection
            {
                HasData = true, AppCrashes = ev.Crashes, AppHangs = ev.Hangs, BlueScreens = ev.BlueScreens, UnexpectedShutdowns = ev.Unexpected, TopApps = ev.TopApps,
                OpticoreCrashes = i.OpticoreCrashes,
            };
        else r.Stability.OpticoreCrashes = i.OpticoreCrashes;

        // ---- what OptiCore did
        var sets = i.Journal.Where(s => !s.Simulated && s.Time >= from && s.Time < to && s.Entries.Any(e => e.Applied)).OrderByDescending(s => s.Time).ToList();
        r.Actions = new ActionsSection
        {
            HasData = sets.Count > 0, Count = sets.Count, BytesFreed = sets.Sum(s => s.BytesFreed),
            Items = [.. sets.Take(8).Select(s => new ReportAction { Time = s.Time, Source = s.Source, Title = s.Title, Changes = s.Applied, BytesFreed = s.BytesFreed, Undone = s.RevertedAt is not null })],
        };

        // ---- recommendations: the open findings of Performance Intelligence, worst first
        r.Recommendations = [.. i.Findings.Where(x => !x.Ignored && x.Severity >= Severity.Warning)
            .OrderByDescending(x => x.Severity).ThenByDescending(x => x.Penalty).Take(3)
            .Select(x => new ReportAdvice { Id = x.Id, Title = x.Title, Detail = x.Detail, Route = x.Actions.FirstOrDefault(a => a.Route is not null)?.Route })];
        return r;
    }

    // ------------------------------------------------------------------ gathering
    private WeeklyReport Build(DateTime weekStartLocal)
    {
        var nowUtc = DateTime.UtcNow;
        var from = Utc(weekStartLocal.AddDays(-7));
        var to = Utc(weekStartLocal.AddDays(7));
        var inputs = new WeeklyInputs { OpticoreCrashes = _crashes.List().Count(c => c.Fatal && c.Time >= Utc(weekStartLocal) && c.Time < to) };

        try
        {
            for (var m = new DateTime(from.Year, from.Month, 1); m <= to; m = m.AddMonths(1))
                inputs.Minutes.AddRange(_store.ReadLines<MinuteStat>(Path.Combine("history", $"metrics-{m:yyyyMM}.jsonl")));
        }
        catch (Exception e) { Log.Warn("report: metrics", e); }
        try { inputs.Health = _store.ReadLines<HealthPoint>(Path.Combine("history", "health.jsonl")); } catch (Exception e) { Log.Warn("report: health", e); }
        try { var (boots, denied) = StartupService.BootHistory(); inputs.Boots = denied ? null : boots; } catch (Exception e) { Log.Warn("report: boots", e); inputs.Boots = null; }
        try { inputs.Storage = _store.ReadLines<StoragePoint>("history/storage.jsonl"); } catch (Exception e) { Log.Warn("report: storage", e); }
        try
        {
            for (var d = weekStartLocal.Date; d < weekStartLocal.Date.AddDays(7); d = d.AddDays(1))
            {
                string key = d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var day = _store.Load(Path.Combine("history", "apps", $"apps-{key}.json"), () => new Dictionary<string, double[]>());
                if (day.Count > 0) inputs.AppDays[key] = day;
            }
        }
        catch (Exception e) { Log.Warn("report: apps", e); }
        try
        {
            var s = _diagnostics.Stability(Utc(weekStartLocal), Utc(weekStartLocal.AddDays(7)));
            if (s.Readable) inputs.Events = new EventCounts(s.Crashes, s.Hangs, s.BlueScreens, s.Unexpected, [.. s.TopApps.Select(a => $"{a.App} ({a.Count})")]);
        }
        catch (Exception e) { Log.Warn("report: events", e); }
        inputs.Journal = _journal.List();
        try { inputs.Findings = (_insights.Last ?? _insights.Analyze(false)).Findings; } catch (Exception e) { Log.Warn("report: findings", e); }
        return Compose(inputs, weekStartLocal, nowUtc);
    }

    // ------------------------------------------------------------------ storage
    private static string FileOf(string id) => Path.Combine("reports", $"weekly-{id}.json");

    private WeeklyReport? Load(string id) => IdPattern.IsMatch(id) ? _store.Load<WeeklyReport?>(FileOf(id), () => null) : null;

    private void Save(WeeklyReport r) { lock (_gate) _store.Save(FileOf(r.Id), r); }

    public object List()
    {
        string dir = _store.DirOf("reports");
        return Directory.EnumerateFiles(dir, "weekly-*.json").Select(f => Path.GetFileNameWithoutExtension(f)["weekly-".Length..]).Where(id => IdPattern.IsMatch(id))
            .OrderByDescending(id => id, StringComparer.Ordinal)
            .Select(id => Load(id)).OfType<WeeklyReport>()
            .Select(r => new { r.Id, r.From, r.To, r.Generated, r.Partial, hasData = r.HasAnyData }).ToList();
    }

    /// <summary>Generates (or regenerates) the report of the current week so far, or of the last full week.</summary>
    public WeeklyReport Generate(string which)
    {
        var start = WeekStart(DateTime.Now);
        if (which == "last") start = start.AddDays(-7);
        else if (which != "current" && IdPattern.IsMatch(which)) start = WeekStartOf(which);
        var report = Build(start);
        Save(report);
        return report;
    }

    // ------------------------------------------------------------------ automatic weekly run
    public void Start() => _timer = new Timer(_ => { try { Tick(); } catch (Exception e) { Log.Warn("report: weekly tick", e); } }, null, TimeSpan.FromMinutes(3), TimeSpan.FromHours(6));

    /// <summary>Once per ISO week (on the first run in a new week): report on the week that just ended and say so.</summary>
    internal void Tick()
    {
        var now = DateTime.Now;
        string thisWeek = WeekId(now);
        if (_store.Load<string?>(AutoFile, () => null) == thisWeek) return;
        var lastStart = WeekStart(now).AddDays(-7);
        string lastId = WeekId(lastStart);
        if (Load(lastId) is null)
        {
            var report = Build(lastStart);
            if (report.HasAnyData)
            {
                Save(report);
                _notices.Add(NoticeLevel.Info, Loc.T("Haftalık rapor hazır", "Your weekly report is ready"),
                    Loc.T("{0} haftasının özeti hazır: ortalama kullanım, sağlık puanı, en çok kaynak kullanan uygulamalar ve öneriler.", "The summary of week {0} is ready: average usage, health score, the heaviest apps and recommendations.").F(lastId),
                    "insights/weekly/" + lastId, "weekly-report:" + lastId, coolDownHours: 24 * 7);
            }
        }
        _store.Save(AutoFile, thisWeek);
    }

    public void Register(RpcRouter rpc)
    {
        rpc.On("reports.weekly.list", _ => List());
        rpc.On("reports.weekly.get", c => Load(c.Str("id")) ?? throw RpcException.NotFound(Loc.S("Bu hafta için rapor yok.", "There is no report for this week.")));
        rpc.On("reports.weekly.generate", c => Generate(c.Str("week", "current")));
    }
}
