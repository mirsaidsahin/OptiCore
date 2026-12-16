using System.Globalization;
using System.Xml.Linq;
using OptiCore.Engine.Core;
using OptiCore.Engine.Platform;

namespace OptiCore.Engine.Modules;

/// <summary>One reading of the battery's capacity: what it could hold when new and what it can hold now (mWh).</summary>
public sealed record BatteryPoint(DateTime Date, long DesignMwh, long FullMwh, string Source)
{
    public double Health => DesignMwh <= 0 ? 0 : Math.Min(100, 100.0 * FullMwh / DesignMwh);
}

/// <summary>OptiCore's own daily capacity record (history/battery.jsonl).</summary>
public sealed class BatteryRecord
{
    public long T { get; set; }
    public long Design { get; set; }
    public long Full { get; set; }
}

public sealed record TrendFit(double Slope, double Intercept, double R2, DateTime Origin)
{
    /// <summary>Health (%) the line predicts at a date.</summary>
    public double At(DateTime date) => Intercept + Slope * (date - Origin).TotalDays;
}

public sealed class BatteryForecastResult
{
    /// <summary>collecting | ok | stable</summary>
    public string Status { get; set; } = "collecting";
    public int Points { get; set; }
    public int SpanDays { get; set; }
    public double? CurrentHealth { get; set; }
    /// <summary>Percentage points of health lost per year according to the trend (positive = wearing out).</summary>
    public double? LossPerYear { get; set; }
    public double? R2 { get; set; }
    public DateTime? Date80 { get; set; }
    public DateTime? Date70 { get; set; }
    public bool Below80 { get; set; }
    public bool Below70 { get; set; }
    /// <summary>The trend crosses the line later than the 10-year cap.</summary>
    public bool Over10y80 { get; set; }
    public bool Over10y70 { get; set; }
    public TrendFit? Fit { get; set; }
}

/// <summary>
/// Battery wear forecast: capacity history from OptiCore's own daily record merged with the Windows battery report,
/// a least-squares line through health (full charge / design capacity) and the dates it crosses 80% and 70%.
/// </summary>
public static class BatteryMath
{
    public const int MinPoints = 5;
    public const int MinSpanDays = 30;
    public const double StableLossPerYear = 0.5;
    public static readonly TimeSpan Cap = TimeSpan.FromDays(3652);

    /// <summary>
    /// Reads powercfg's battery report. Returns the capacity per report period and, when the battery was replaced,
    /// the date of the swap (earlier readings belong to another battery and are dropped).
    /// </summary>
    public static (List<BatteryPoint> Points, DateTime? ChangedAt) ParseReport(XDocument doc)
    {
        var points = new List<BatteryPoint>();
        DateTime? changed = null;
        foreach (var e in doc.Descendants().Where(x => x.Name.LocalName == "HistoryEntry"))
        {
            if (!long.TryParse(e.Attribute("FullChargeCapacity")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long full)
                || !long.TryParse(e.Attribute("DesignCapacity")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long design)
                || full <= 0 || design <= 0) continue;
            var start = Date(e.Attribute("LocalStartDate")?.Value ?? e.Attribute("StartDate")?.Value);
            var end = Date(e.Attribute("LocalEndDate")?.Value ?? e.Attribute("EndDate")?.Value);
            if (start is null) continue;
            // A period covers several days; the reading belongs to its middle.
            var when = end is not null && end > start ? start.Value.AddTicks((end.Value - start.Value).Ticks / 2) : start.Value;
            if (e.Attribute("BatteryChanged")?.Value == "1") changed = start;
            points.Add(new BatteryPoint(when.Date, design, full, "windows"));
        }
        if (changed is not null) points.RemoveAll(p => p.Date < changed.Value.Date);
        return ([.. points.OrderBy(p => p.Date)], changed);
    }

    private static DateTime? Date(string? s) =>
        DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? DateTime.SpecifyKind(d, DateTimeKind.Unspecified) : null;

    /// <summary>
    /// How much higher (or lower) OptiCore's own reading is than the Windows report's for the same time. The two read the same battery
    /// through different firmware counters and can differ by several points; mixing them unadjusted would put a fake jump into the trend.
    /// Median over the own readings that have a report period within 8 days; 1 when nothing overlaps.
    /// </summary>
    public static double Calibration(IReadOnlyList<BatteryPoint> own, IReadOnlyList<BatteryPoint> windows)
    {
        var ratios = new List<double>();
        foreach (var o in own)
        {
            var near = windows.OrderBy(w => Math.Abs((w.Date - o.Date).TotalDays)).FirstOrDefault();
            if (near is null || Math.Abs((near.Date - o.Date).TotalDays) > 8 || near.Health <= 0 || o.Health <= 0) continue;
            ratios.Add(o.Health / near.Health);
        }
        if (ratios.Count == 0) return 1;
        ratios.Sort();
        double median = ratios.Count % 2 == 1 ? ratios[ratios.Count / 2] : (ratios[ratios.Count / 2 - 1] + ratios[ratios.Count / 2]) / 2;
        return median is > 0.5 and < 1.5 ? median : 1;
    }

    /// <summary>One point per calendar day. The report's readings are aligned to OptiCore's own scale; OptiCore's own reading wins when both exist for a day.</summary>
    public static List<BatteryPoint> Merge(IEnumerable<BatteryPoint> own, IEnumerable<BatteryPoint> windows, DateTime? batteryChangedAt = null)
    {
        var ownList = own.ToList();
        var winList = windows.ToList();
        double scale = Calibration(ownList, winList);
        var byDay = new Dictionary<DateTime, BatteryPoint>();
        foreach (var p in winList) byDay[p.Date.Date] = p with { Date = p.Date.Date, FullMwh = (long)Math.Round(p.FullMwh * scale) };
        foreach (var p in ownList) byDay[p.Date.Date] = p with { Date = p.Date.Date };
        return [.. byDay.Values.Where(p => p.DesignMwh > 0 && p.FullMwh > 0 && (batteryChangedAt is null || p.Date >= batteryChangedAt.Value.Date)).OrderBy(p => p.Date)];
    }

    /// <summary>Ordinary least squares of health over time. Null when the points cannot define a line.</summary>
    public static TrendFit? Fit(IReadOnlyList<BatteryPoint> points)
    {
        if (points.Count < 2) return null;
        var origin = points[0].Date;
        var xs = points.Select(p => (p.Date - origin).TotalDays).ToList();
        var ys = points.Select(p => p.Health).ToList();
        double mx = xs.Average(), my = ys.Average();
        double sxx = xs.Sum(x => (x - mx) * (x - mx));
        if (sxx <= 0) return null;
        double sxy = xs.Zip(ys, (x, y) => (x - mx) * (y - my)).Sum();
        double slope = sxy / sxx, intercept = my - slope * mx;
        double ssTot = ys.Sum(y => (y - my) * (y - my));
        double ssRes = xs.Zip(ys, (x, y) => { double e = y - (intercept + slope * x); return e * e; }).Sum();
        double r2 = ssTot <= 1e-12 ? 0 : Math.Clamp(1 - ssRes / ssTot, 0, 1);
        return new TrendFit(slope, intercept, r2, origin);
    }

    public static BatteryForecastResult Forecast(IReadOnlyList<BatteryPoint> points, DateTime now)
    {
        var r = new BatteryForecastResult { Points = points.Count };
        if (points.Count == 0) return r;
        r.SpanDays = (int)(points[^1].Date - points[0].Date).TotalDays;
        r.CurrentHealth = points[^1].Health;
        if (points.Count < MinPoints || r.SpanDays < MinSpanDays) return r;
        var fit = Fit(points);
        if (fit is null) return r;

        r.Fit = fit;
        r.R2 = fit.R2;
        r.LossPerYear = -fit.Slope * 365.25;
        r.Below80 = r.CurrentHealth < 80;
        r.Below70 = r.CurrentHealth < 70;
        // Flat or improving: capacity readings wobble by a fraction of a percent, so a tiny loss is "stable", not a date.
        if (r.LossPerYear <= StableLossPerYear) { r.Status = "stable"; return r; }
        r.Status = "ok";

        double fittedNow = fit.At(now);
        DateTime? Cross(double target, bool already, out bool over)
        {
            over = false;
            if (already) return null;
            double days = Math.Max(0, (fittedNow - target) / -fit.Slope);
            if (days > Cap.TotalDays) { over = true; return null; }
            return now.Date.AddDays(days);
        }
        r.Date80 = Cross(80, r.Below80, out bool o80);
        r.Date70 = Cross(70, r.Below70, out bool o70);
        r.Over10y80 = o80;
        r.Over10y70 = o70;
        return r;
    }
}

/// <summary>Records the battery's capacity once a day and serves the forecast (cached for six hours).</summary>
public sealed class BatteryForecastService(DataStore store)
{
    private const string HistoryFile = "history/battery.jsonl";
    private readonly object _gate = new();
    private object? _cache;
    private BatteryForecastResult? _result;
    private DateTime _cacheAt;
    private Timer? _timer;

    public void Start() => _timer = new Timer(_ => { try { RecordNow(); } catch (Exception e) { Log.Warn("battery: record", e); } }, null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(12));

    /// <summary>Appends today's capacity reading (at most one per day). Returns the battery info that was read.</summary>
    private BatteryInfo RecordNow()
    {
        var b = SystemInfoService.Battery();
        if (!b.Present || b.DesignMwh <= 0 || b.FullMwh <= 0) return b;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var last = store.ReadLines<BatteryRecord>(HistoryFile).LastOrDefault();
        if (last is not null && DateTimeOffset.FromUnixTimeMilliseconds(last.T).LocalDateTime.Date == DateTime.Now.Date) return b;
        store.Append(HistoryFile, new BatteryRecord { T = now, Design = b.DesignMwh, Full = b.FullMwh });
        return b;
    }

    private List<BatteryPoint> Own() =>
        [.. store.ReadLines<BatteryRecord>(HistoryFile).Where(r => r.Design > 0 && r.Full > 0)
            .Select(r => new BatteryPoint(DateTimeOffset.FromUnixTimeMilliseconds(r.T).LocalDateTime.Date, r.Design, r.Full, "opticore"))];

    public BatteryForecastResult? Result => _result;

    private object Remember(object value) { _cacheAt = DateTime.UtcNow; return _cache = value; }

    public object Forecast(bool refresh)
    {
        lock (_gate)
        {
            if (!refresh && _cache is not null && (DateTime.UtcNow - _cacheAt).TotalHours < 6) return _cache;
            var info = RecordNow();
            if (!info.Present) return Remember(new { present = false });

            var (doc, error) = SystemInfoService.BatteryReport();
            List<BatteryPoint> windows = []; DateTime? changed = null;
            if (doc is not null) { try { (windows, changed) = BatteryMath.ParseReport(doc); } catch (Exception e) { Log.Warn("battery: report parse", e); } }
            var own = Own();
            var merged = BatteryMath.Merge(own, windows, changed);
            // Today's live reading is the newest point even if the daily record has not been written yet.
            var result = BatteryMath.Forecast(merged, DateTime.Now);
            _result = result;

            var chart = BuildChart(merged, result);
            LText note = Loc.T("Tahmin, geçmiş yıpranma hızına dayanır; kullanım şekli değişirse değişir.", "The forecast is based on past wear; it changes if usage changes.");
            LText message = result.Status switch
            {
                "collecting" => Loc.T("Veri toplanıyor: tahmin için en az {0} ölçüm ve {1} günlük bir aralık gerekir (şu an {2} ölçüm, {3} gün).", "Collecting data: a forecast needs at least {0} readings spanning {1} days (now {2} readings, {3} days).").F(BatteryMath.MinPoints, BatteryMath.MinSpanDays, result.Points, result.SpanDays),
                "stable" => Loc.T("Pil sağlığı kararlı görünüyor: ölçülen kayıp yılda %{0:0.0} puandan az; bir tarih hesaplanamaz.", "Battery health looks stable: the measured loss is under {0:0.0} points a year, so no date can be given.").F(BatteryMath.StableLossPerYear),
                _ => Loc.T("Pil sağlığı yılda yaklaşık %{0:0.0} puan düşüyor.", "Battery health is falling about {0:0.0} points a year.").F(result.LossPerYear ?? 0),
            };
            return Remember(new
            {
                present = true,
                status = result.Status,
                points = result.Points,
                spanDays = result.SpanDays,
                currentHealth = result.CurrentHealth,
                lossPerYear = result.LossPerYear,
                r2 = result.R2,
                date80 = result.Date80, date70 = result.Date70,
                below80 = result.Below80, below70 = result.Below70,
                over10y80 = result.Over10y80, over10y70 = result.Over10y70,
                minPoints = BatteryMath.MinPoints, minSpanDays = BatteryMath.MinSpanDays,
                sources = new { opticore = own.Count, windows = windows.Count, windowsReport = doc is not null, windowsError = doc is null ? error : null },
                chart, note, message,
            });
        }
    }

    /// <summary>Health history plus the trend line, on one time grid so a plain line chart can draw both.</summary>
    private static object? BuildChart(List<BatteryPoint> points, BatteryForecastResult r)
    {
        if (points.Count < 2) return null;
        var first = points[0].Date;
        var last = points[^1].Date;
        DateTime end = last.AddDays(30);
        if (r.Fit is not null)
        {
            var target = r.Date70 ?? (r.Status == "stable" ? DateTime.Now.AddYears(1) : DateTime.Now.AddYears(3));
            end = new[] { target, DateTime.Now.AddYears(3) }.Min();
            if (end < last.AddDays(30)) end = last.AddDays(30);
        }
        const int n = 60;
        var times = Enumerable.Range(0, n).Select(i => first.AddTicks((end - first).Ticks * i / (n - 1))).ToList();
        double? Actual(DateTime t)
        {
            if (t > last) return null;
            for (int i = 1; i < points.Count; i++)
                if (t <= points[i].Date)
                {
                    var a = points[i - 1]; var b = points[i];
                    double span = (b.Date - a.Date).TotalDays;
                    return span <= 0 ? b.Health : a.Health + (b.Health - a.Health) * (t - a.Date).TotalDays / span;
                }
            return points[^1].Health;
        }
        return new
        {
            t = times.Select(x => new DateTimeOffset(x).ToUnixTimeMilliseconds()).ToList(),
            actual = times.Select(Actual).ToList(),
            // Flat or improving wear is drawn as a flat line at today's level: extrapolating noise upwards would promise a recovery that does not exist.
            trend = times.Select(x => r.Fit is null ? (double?)null : r.Status == "stable" ? Math.Min(100, r.Fit.At(last)) : Math.Min(100, r.Fit.At(x))).ToList(),
            measured = points.Select(p => new { t = new DateTimeOffset(p.Date).ToUnixTimeMilliseconds(), health = p.Health, source = p.Source }).ToList(),
        };
    }

    public IEnumerable<Finding> Findings()
    {
        if (!SystemInfoService.Battery().Present) yield break;
        Forecast(false);
        var r = _result;
        if (r is null || r.Status != "ok" || r.CurrentHealth is not double health) yield break;
        bool soon = r.Date80 is DateTime d80 && d80 <= DateTime.Now.AddMonths(6);
        if (!soon && !(health < 70)) yield break;
        string when = r.Below80 || r.Date80 is null ? "" : r.Date80.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var f = new Finding
        {
            Id = "battery.forecast", Group = "maintenance", Severity = Severity.Info, Penalty = 0,
            Title = soon
                ? Loc.T("Pil sağlığı yaklaşık {0} tarihinde %80'in altına inecek", "Battery health will drop below 80% around {0}").F(when)
                : Loc.T("Pil sağlığı %{0:0} ve yılda ~%{1:0.0} puan düşüyor", "Battery health is {0:0}% and falling ~{1:0.0} points a year").F(health, r.LossPerYear ?? 0),
            Detail = Loc.T("Tahmin, geçmiş yıpranma hızına dayanır; kullanım şekli değişirse değişir. Sürekli prizde kullanıyorsanız şarj sınırı yıpranmayı yavaşlatır.", "The forecast is based on past wear; it changes if usage changes. If the laptop is mostly plugged in, a charge limit slows the wear."),
        }
        .Ev(Loc.T("Şimdiki sağlık", "Health now"), Loc.T("%{0:0.0}", "{0:0.0}%").F(health))
        .Ev(Loc.T("Yıllık kayıp", "Loss per year"), Loc.T("%{0:0.0} puan", "{0:0.0} points").F(r.LossPerYear ?? 0))
        .Go(Loc.T("Pil ayrıntıları", "Battery details"), "system/battery");
        yield return f;
    }

    public void Register(RpcRouter rpc) => rpc.On("battery.forecast", c => Forecast(c.Bool("refresh")));
}
