using OptiCore.Engine;
using System.IO.Compression;
using System.Text.Json.Nodes;
using OptiCore.Engine.Core;
using OptiCore.Engine.Modules;

namespace OptiCore.Tests;

public sealed class SupportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oc-support-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* temp */ } }

    private CrashRecorder Recorder() => new(_dir);

    [Fact]
    public void A_crash_file_has_version_time_os_elevation_and_the_whole_exception_chain()
    {
        var rec = Recorder();
        Exception ex;
        try { try { throw new InvalidOperationException("inner problem"); } catch (Exception inner) { throw new ApplicationException("outer problem", inner); } }
        catch (Exception e) { ex = e; }
        var entry = rec.Record(ex, "crash", fatal: true)!;
        var file = Path.Combine(_dir, "crashes", entry.Id + ".json");
        Assert.StartsWith("crash-", Path.GetFileName(file));
        var node = JsonNode.Parse(File.ReadAllText(file))!;
        Assert.Equal(OptiCoreEngine.Version, (string?)node["version"]);
        Assert.NotNull(node["time"]);
        Assert.False(string.IsNullOrEmpty((string?)node["os"]));
        Assert.NotNull(node["elevated"]);
        var chain = node["exceptions"]!.AsArray();
        Assert.Equal(2, chain.Count);
        Assert.Equal("outer problem", (string?)chain[0]!["message"]);
        Assert.Equal("inner problem", (string?)chain[1]!["message"]);
        Assert.Contains("SupportTests", (string?)chain[1]!["stack"]);
    }

    [Fact]
    public void Only_the_newest_twenty_crash_files_are_kept()
    {
        var rec = Recorder();
        for (int i = 0; i < 27; i++) rec.Record(new Exception("e" + i), "crash", true);
        var list = rec.List();
        Assert.Equal(CrashRecorder.Keep, list.Count);
        Assert.Equal("e26", list[0].Exceptions[0].Message);   // newest first
        Assert.Equal("e7", list[^1].Exceptions[0].Message);
    }

    [Fact]
    public void A_leftover_marker_is_recorded_once_as_an_unexpected_exit_and_a_clean_exit_leaves_nothing()
    {
        var first = Recorder();
        first.BeginSession();
        first.EndSession();                       // clean exit
        var second = Recorder();
        second.BeginSession();
        Assert.Empty(second.List());              // nothing to report
        // second run dies without EndSession
        var third = Recorder();
        third.BeginSession();
        var list = third.List();
        Assert.Single(list);
        Assert.Equal("unexpected-exit", list[0].Kind);
        Assert.True(list[0].Fatal);
        Assert.Empty(list[0].Exceptions);
        Assert.Equal(1, third.Pending());
        third.EndSession();
        Recorder().BeginSession();                // the marker of 'third' was removed: no second entry
        Assert.Single(Recorder().List());
    }

    [Fact]
    public void A_crash_that_already_has_a_record_is_not_reported_again_as_an_unexpected_exit()
    {
        var run = Recorder();
        run.BeginSession();
        run.Record(new Exception("boom"), "crash", true); // the unhandled-exception handler, then the process dies with the marker in place
        var next = Recorder();
        next.BeginSession();
        Assert.Single(next.List());
        Assert.Equal("crash", next.List()[0].Kind);
    }

    [Fact]
    public void Dismissing_hides_the_prompt_until_something_new_happens_and_non_fatal_entries_never_prompt()
    {
        var rec = Recorder();
        rec.Record(new Exception("ui glitch"), "ui-exception", fatal: false);
        Assert.Equal(0, rec.Pending());
        rec.Record(new Exception("boom"), "crash", true);
        Assert.Equal(1, rec.Pending());
        rec.DismissAll();
        Assert.Equal(0, rec.Pending());
        Assert.Equal(2, rec.List().Count);        // still listed, just dismissed
        Thread.Sleep(20);
        rec.Record(new Exception("again"), "crash", true);
        Assert.Equal(1, rec.Pending());
    }

    [Fact]
    public void Redaction_replaces_user_name_profile_path_and_computer_name_in_plain_and_json_text()
    {
        var r = new Redactor("saids", @"C:\Users\saids", "DESKTOP-ABC123");
        Assert.Equal("open %USERPROFILE%\\Desktop\\a.txt on <pc> as <user>", r.Apply(@"open C:\Users\saids\Desktop\a.txt on DESKTOP-ABC123 as SAIDS"));
        Assert.Equal("{\"p\":\"%USERPROFILE%\\\\x\"}", r.Apply("{\"p\":\"C:\\\\Users\\\\saids\\\\x\"}"));
        Assert.Equal("%USERPROFILE%/AppData", r.Apply("c:/users/saids/AppData"));
        Assert.Equal("sais said saidsx", r.Apply("sais said saidsx")); // only whole words
        Assert.Equal("nothing to hide", r.Apply("nothing to hide"));
    }

    [Fact]
    public void Serial_numbers_and_mac_addresses_are_stripped_from_the_system_summary_at_any_depth()
    {
        var node = JsonNode.Parse("""{"hardware":{"computer":{"name":"x","serial":"S1"},"disks":[{"model":"m","serial":"S2"}]},"adapters":[{"name":"n","mac":"AA:BB"}],"battery":{"serialNumber":"S3","name":"b"}}""")!;
        SystemInfoService.StripIdentifiers(node);
        var text = node.ToJsonString();
        Assert.DoesNotContain("S1", text);
        Assert.DoesNotContain("S2", text);
        Assert.DoesNotContain("S3", text);
        Assert.DoesNotContain("AA:BB", text);
        Assert.Contains("\"model\":\"m\"", text);
    }

    [Fact]
    public void The_report_is_one_zip_with_the_last_three_logs_the_crashes_and_a_redacted_system_summary()
    {
        var store = new DataStore(_dir);
        string logs = store.DirOf("logs");
        foreach (var day in new[] { "20250101", "20250102", "20250103", "20250104" })
            File.WriteAllText(Path.Combine(logs, $"opticore-{day}.log"), $"{day} line from C:\\Users\\saids\\AppData by saids on PC-X\n");
        var service = new SupportService(store, new SystemInfoService(), new EngineOptions { DryRun = true });
        service.Crashes.Record(new Exception("fail at C:\\Users\\saids\\x"), "crash", true);
        string outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(outDir);

        dynamic result = service.CreateReport(outDir, new Redactor("saids", @"C:\Users\saids", "PC-X"), "report.zip");
        string path = result.path;
        Assert.Equal(Path.Combine(outDir, "report.zip"), path);
        Assert.Single(Directory.GetFiles(outDir));   // exactly one file, no temp leftovers

        using var zip = ZipFile.OpenRead(path);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("system.json", names);
        Assert.Contains("info.json", names);
        Assert.Equal(new[] { "logs/opticore-20250102.log", "logs/opticore-20250103.log", "logs/opticore-20250104.log" }, names.Where(n => n.StartsWith("logs/")).OrderBy(n => n));
        Assert.Single(names, n => n.StartsWith("crashes/crash-"));
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            string text = reader.ReadToEnd();
            Assert.DoesNotContain("saids", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("PC-X", text, StringComparison.OrdinalIgnoreCase);
        }
        using var log = new StreamReader(zip.GetEntry("logs/opticore-20250104.log")!.Open());
        Assert.Equal("20250104 line from %USERPROFILE%\\AppData by <user> on <pc>", log.ReadToEnd().Trim());
        using var sys = new StreamReader(zip.GetEntry("system.json")!.Open());
        var sysText = sys.ReadToEnd();
        Assert.DoesNotContain("\"serial\"", sysText);
        Assert.DoesNotContain("\"mac\"", sysText);
    }
}
