using System.Globalization;
using System.Xml.Linq;
using OptiCore.Engine.Modules;

namespace OptiCore.Tests;

public class BatteryForecastTests
{
    private static readonly DateTime Start = new(2025, 1, 6);

    /// <summary>Same structure as powercfg /batteryreport /xml (namespace, History/HistoryEntry attributes); every value is made up.</summary>
    private static XDocument Report(IEnumerable<(DateTime Start, DateTime End, long Design, long Full, int Changed)> entries)
    {
        XNamespace ns = "http://schemas.microsoft.com/battery/2012";
        string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return new XDocument(new XElement(ns + "BatteryReport",
            new XElement(ns + "ReportInformation", new XElement(ns + "ReportGuid", "00000000-0000-0000-0000-000000000000")),
            new XElement(ns + "Batteries", new XElement(ns + "Battery",
                new XElement(ns + "Id", "BAT0"), new XElement(ns + "SerialNumber", "0000"), new XElement(ns + "DesignCapacity", "50000"), new XElement(ns + "FullChargeCapacity", "48000"))),
            new XElement(ns + "History", entries.Select(e => new XElement(ns + "HistoryEntry",
                new XAttribute("StartDate", Iso(e.Start) + "Z"), new XAttribute("LocalStartDate", Iso(e.Start)),
                new XAttribute("EndDate", Iso(e.End) + "Z"), new XAttribute("LocalEndDate", Iso(e.End)),
                new XAttribute("DesignCapacity", e.Design), new XAttribute("FullChargeCapacity", e.Full),
                new XAttribute("CycleCount", "0"), new XAttribute("BatteryChanged", e.Changed))))));
    }

    /// <summary>Weekly readings whose health falls linearly by <paramref name="lossPerYear"/> points a year.</summary>
    private static List<BatteryPoint> Synthetic(int weeks, double lossPerYear, double startHealth = 100, string source = "windows") =>
        [.. Enumerable.Range(0, weeks).Select(w =>
        {
            var d = Start.AddDays(w * 7);
            double health = startHealth - lossPerYear * (w * 7) / 365.25;
            return new BatteryPoint(d, 50000, (long)Math.Round(50000 * health / 100), source);
        })];

    [Fact]
    public void Parses_history_entries_from_the_battery_report_xml()
    {
        var doc = Report([
            (Start, Start.AddDays(7), 50000, 49000, 0),
            (Start.AddDays(7), Start.AddDays(14), 50000, 48900, 0),
            (Start.AddDays(14), Start.AddDays(21), 0, 48800, 0), // unusable: no design capacity
        ]);
        var (points, changed) = BatteryMath.ParseReport(doc);
        Assert.Null(changed);
        Assert.Equal(2, points.Count);
        Assert.Equal(Start.AddDays(3), points[0].Date); // the middle of the period
        Assert.Equal(98.0, points[0].Health, 3);
        Assert.Equal(97.8, points[1].Health, 3);
    }

    [Fact]
    public void A_battery_swap_drops_the_readings_before_it()
    {
        var doc = Report([
            (Start, Start.AddDays(7), 50000, 30000, 0),
            (Start.AddDays(7), Start.AddDays(14), 50000, 31000, 0),
            (Start.AddDays(14), Start.AddDays(21), 50000, 49500, 1),
            (Start.AddDays(21), Start.AddDays(28), 50000, 49400, 0),
        ]);
        var (points, changed) = BatteryMath.ParseReport(doc);
        Assert.Equal(Start.AddDays(14), changed);
        Assert.Equal(2, points.Count);
        Assert.All(points, p => Assert.True(p.Health > 98));
    }

    [Fact]
    public void Merging_keeps_one_point_per_day_and_prefers_the_own_reading()
    {
        var windows = new[] { new BatteryPoint(Start, 50000, 40000, "windows"), new BatteryPoint(Start.AddDays(7), 50000, 39000, "windows") };
        var own = new[] { new BatteryPoint(Start.AddHours(15), 50000, 41000, "opticore"), new BatteryPoint(Start.AddDays(30), 50000, 38000, "opticore") };
        var merged = BatteryMath.Merge(own, windows);
        Assert.Equal(3, merged.Count);
        Assert.Equal(41000, merged[0].FullMwh);
        Assert.Equal("opticore", merged[0].Source);
        Assert.Equal(merged.OrderBy(p => p.Date), merged);
        Assert.Single(BatteryMath.Merge(own, windows, Start.AddDays(20)));
    }

    [Fact]
    public void The_report_is_aligned_to_the_own_scale_so_two_firmware_counters_do_not_fake_a_jump()
    {
        // The report reads 92% where OptiCore's own counter reads 84% (ratio 0.913).
        var windows = Enumerable.Range(0, 8).Select(i => new BatteryPoint(Start.AddDays(i * 7), 50000, 46000 - i * 10, "windows")).ToList();
        var own = new[] { new BatteryPoint(Start.AddDays(7), 50000, 42000 - 9, "opticore"), new BatteryPoint(Start.AddDays(14), 50000, 41950, "opticore") };
        var merged = BatteryMath.Merge(own, windows);
        Assert.Equal(8, merged.Count);
        Assert.All(merged, p => Assert.InRange(p.Health, 83.0, 85.0));
        Assert.Equal(1.0, BatteryMath.Calibration([], windows));                    // nothing to calibrate against
        Assert.Equal(1.0, BatteryMath.Calibration(own, [new BatteryPoint(Start.AddDays(200), 50000, 46000, "windows")])); // too far apart
    }

    [Fact]
    public void Least_squares_recovers_an_exact_line()
    {
        var pts = Enumerable.Range(0, 8).Select(i => new BatteryPoint(Start.AddDays(i * 10), 100000, (long)Math.Round(100000 * (0.99 - 0.001 * i)), "x")).ToList();
        var fit = BatteryMath.Fit(pts)!;
        Assert.Equal(-0.01, fit.Slope, 5);            // 0.1 points per 10 days = 0.01 per day
        Assert.Equal(99.0, fit.Intercept, 3);
        Assert.Equal(1.0, fit.R2, 6);
        Assert.Equal(98.3, fit.At(Start.AddDays(70)), 3);
    }

    [Fact]
    public void Fit_needs_two_distinct_dates() =>
        Assert.Null(BatteryMath.Fit([new BatteryPoint(Start, 1, 1, "x"), new BatteryPoint(Start, 1, 1, "x")]));

    [Theory]
    [InlineData(4, 90)]   // too few points
    [InlineData(10, 20)]  // enough points, span under 30 days
    public void Too_little_data_means_collecting(int count, int spanDays)
    {
        var pts = Enumerable.Range(0, count).Select(i => new BatteryPoint(Start.AddDays(spanDays * i / (double)Math.Max(1, count - 1)), 50000, 49000 - i * 10, "x")).ToList();
        var r = BatteryMath.Forecast(pts, Start.AddDays(100));
        Assert.Equal("collecting", r.Status);
        Assert.Null(r.LossPerYear);
        Assert.Null(r.Date80);
        Assert.NotNull(r.CurrentHealth);
    }

    [Fact]
    public void Linear_wear_gives_loss_per_year_and_the_80_and_70_percent_dates()
    {
        var pts = Synthetic(30, lossPerYear: 5.0);
        var now = pts[^1].Date;
        var r = BatteryMath.Forecast(pts, now);
        Assert.Equal("ok", r.Status);
        Assert.Equal(5.0, r.LossPerYear!.Value, 1);
        Assert.True(r.R2 > 0.99);
        // 100 - 5%/year reaches 80 after 4 years and 70 after 6 years.
        Assert.InRange((r.Date80!.Value - Start).TotalDays, 365.25 * 4 - 7, 365.25 * 4 + 7);
        Assert.InRange((r.Date70!.Value - Start).TotalDays, 365.25 * 6 - 7, 365.25 * 6 + 7);
        Assert.False(r.Below80);
    }

    [Fact]
    public void Flat_or_improving_trends_are_reported_as_stable_without_dates()
    {
        foreach (double loss in new[] { 0.0, 0.3, -2.0 })
        {
            var r = BatteryMath.Forecast(Synthetic(30, loss, startHealth: 96), Start.AddDays(210));
            Assert.Equal("stable", r.Status);
            Assert.Null(r.Date80);
            Assert.Null(r.Date70);
        }
    }

    [Fact]
    public void Dates_beyond_ten_years_are_capped_and_flagged()
    {
        var r = BatteryMath.Forecast(Synthetic(30, lossPerYear: 1.2), Start.AddDays(210));
        Assert.Equal("ok", r.Status);
        Assert.Null(r.Date80); // 20 points at 1.2/year is ~16 years away
        Assert.True(r.Over10y80);
        Assert.True(r.Over10y70);
    }

    [Fact]
    public void A_battery_already_below_a_threshold_has_no_future_date_for_it()
    {
        var r = BatteryMath.Forecast(Synthetic(30, lossPerYear: 14, startHealth: 85), Start.AddDays(210));
        Assert.Equal("ok", r.Status);
        Assert.True(r.Below80);
        Assert.Null(r.Date80);
        Assert.False(r.Below70);
        Assert.NotNull(r.Date70);
        Assert.True(r.Date70 >= Start.AddDays(210).Date);
    }
}
