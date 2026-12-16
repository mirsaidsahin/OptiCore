using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OptiCore.Engine.Core;
using OptiCore.Engine.Platform;

namespace OptiCore.Engine.Modules;

public sealed class CrashException
{
    public string Type { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Stack { get; set; }
}

/// <summary>One record in %LOCALAPPDATA%\OptiCore\crashes: an unhandled exception or an exit that never finished cleanly.</summary>
public sealed class CrashEntry
{
    public string Id { get; set; } = "";
    public DateTime Time { get; set; }
    /// <summary>crash (process died) | ui-exception (caught, the app kept running) | unexpected-exit (no clean shutdown, no stack)</summary>
    public string Kind { get; set; } = "crash";
    /// <summary>True when the process ended because of it. Only these make the "closed unexpectedly" prompt appear.</summary>
    public bool Fatal { get; set; }
    public string Version { get; set; } = "";
    public string Os { get; set; } = "";
    public bool Elevated { get; set; }
    public string? Session { get; set; }
    public string? Note { get; set; }
    public List<CrashException> Exceptions { get; set; } = [];
}

/// <summary>
/// Local crash record. Nothing is sent anywhere: the files stay in the data folder until the user chooses to put
/// them into a problem report. Usable before the engine exists, so the shell can install it first thing.
/// </summary>
public sealed class CrashRecorder
{
    public const int Keep = 20;
    private const string MarkerName = "running.marker";
    private const string DismissedName = "dismissed.json";

    private readonly string _dir;
    private readonly object _gate = new();
    public string Session { get; } = Guid.NewGuid().ToString("N")[..12];

    public CrashRecorder(string root) => _dir = Path.Combine(root, "crashes");

    public string Folder => _dir;

    public static string OsDescription() => $"{RuntimeInformation.OSDescription} ({Environment.OSVersion.Version}, {RuntimeInformation.OSArchitecture})";

    private sealed class Marker
    {
        public string Session { get; set; } = "";
        public DateTime Started { get; set; }
        public string Version { get; set; } = "";
        public bool Elevated { get; set; }
        public int Pid { get; set; }
    }

    // ------------------------------------------------------------------ writing
    internal static List<CrashException> Flatten(Exception? ex)
    {
        var list = new List<CrashException>();
        void Walk(Exception? e, int depth)
        {
            if (e is null || depth > 8) return;
            list.Add(new CrashException { Type = e.GetType().FullName ?? e.GetType().Name, Message = e.Message, Stack = e.StackTrace });
            if (e is AggregateException agg) foreach (var inner in agg.InnerExceptions) Walk(inner, depth + 1);
            else Walk(e.InnerException, depth + 1);
        }
        Walk(ex, 0);
        return list;
    }

    /// <summary>Writes crash-&lt;utc timestamp&gt;.json and trims the folder to the newest <see cref="Keep"/> files. Never throws.</summary>
    public CrashEntry? Record(Exception? ex, string kind, bool fatal, string? note = null, bool? elevated = null, string? version = null, string? session = null)
    {
        try
        {
            var entry = new CrashEntry
            {
                Time = DateTime.UtcNow, Kind = kind, Fatal = fatal, Version = version ?? OptiCoreEngine.Version, Os = OsDescription(),
                Elevated = elevated ?? Elevation.IsElevated, Session = session ?? Session, Note = note, Exceptions = Flatten(ex),
            };
            lock (_gate)
            {
                System.IO.Directory.CreateDirectory(_dir);
                string stamp = entry.Time.ToString("yyyyMMdd'T'HHmmssfff'Z'");
                string id = "crash-" + stamp;
                for (int i = 2; File.Exists(Path.Combine(_dir, id + ".json")); i++) id = $"crash-{stamp}-{i}";
                entry.Id = id;
                File.WriteAllText(Path.Combine(_dir, id + ".json"), JsonSerializer.Serialize(entry, Json.Store), new UTF8Encoding(false));
                Trim();
            }
            return entry;
        }
        catch { return null; }
    }

    private void Trim()
    {
        var files = System.IO.Directory.EnumerateFiles(_dir, "crash-*.json").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal).ToList();
        foreach (var old in files.Take(Math.Max(0, files.Count - Keep)))
            try { File.Delete(old); } catch { /* in use */ }
    }

    // ------------------------------------------------------------------ clean-exit marker
    /// <summary>
    /// Call once at start. A marker left behind by the previous run means it never shut down cleanly;
    /// that is recorded as an "unexpected exit" unless a crash file already explains it.
    /// </summary>
    public void BeginSession()
    {
        try
        {
            lock (_gate)
            {
                System.IO.Directory.CreateDirectory(_dir);
                string path = Path.Combine(_dir, MarkerName);
                if (File.Exists(path))
                {
                    Marker? old = null;
                    try { old = JsonSerializer.Deserialize<Marker>(File.ReadAllText(path, Encoding.UTF8), Json.Store); } catch { /* damaged marker still counts */ }
                    bool explained = old is not null && List().Any(c => c.Session == old.Session);
                    if (!explained && !StillRunning(old))
                        Record(null, "unexpected-exit", true,
                            old is null ? "The previous run did not shut down cleanly." : $"The previous run (started {old.Started:u}, version {old.Version}) did not shut down cleanly.",
                            elevated: old?.Elevated ?? false, version: old?.Version, session: old?.Session);
                }
                File.WriteAllText(path, JsonSerializer.Serialize(new Marker
                {
                    Session = Session, Started = DateTime.UtcNow, Version = OptiCoreEngine.Version, Elevated = Elevation.IsElevated, Pid = Environment.ProcessId,
                }, Json.Store), new UTF8Encoding(false));
            }
        }
        catch (Exception e) { Log.Warn("crash: could not start the session marker", e); }
    }

    private static bool StillRunning(Marker? m)
    {
        if (m is null || m.Pid <= 0 || m.Pid == Environment.ProcessId) return false;
        try
        {
            using var p = Process.GetProcessById(m.Pid);
            return !p.HasExited && Math.Abs((p.StartTime.ToUniversalTime() - m.Started).TotalMinutes) < 5;
        }
        catch { return false; }
    }

    /// <summary>Call on a clean shutdown: removes the marker (only our own).</summary>
    public void EndSession()
    {
        try
        {
            lock (_gate)
            {
                string path = Path.Combine(_dir, MarkerName);
                if (!File.Exists(path)) return;
                Marker? m = null;
                try { m = JsonSerializer.Deserialize<Marker>(File.ReadAllText(path, Encoding.UTF8), Json.Store); } catch { /* damaged */ }
                if (m is null || m.Session == Session) File.Delete(path);
            }
        }
        catch { /* shutting down */ }
    }

    // ------------------------------------------------------------------ reading
    public List<CrashEntry> List()
    {
        var list = new List<CrashEntry>();
        try
        {
            if (!System.IO.Directory.Exists(_dir)) return list;
            foreach (var f in System.IO.Directory.EnumerateFiles(_dir, "crash-*.json"))
            {
                try
                {
                    var e = JsonSerializer.Deserialize<CrashEntry>(File.ReadAllText(f, Encoding.UTF8), Json.Store);
                    if (e is null) continue;
                    e.Id = Path.GetFileNameWithoutExtension(f);
                    list.Add(e);
                }
                catch { /* damaged file */ }
            }
        }
        catch { /* folder unreadable */ }
        return [.. list.OrderByDescending(e => e.Time).ThenByDescending(e => e.Id, StringComparer.Ordinal)];
    }

    public DateTime? DismissedAt()
    {
        try
        {
            string p = Path.Combine(_dir, DismissedName);
            return File.Exists(p) ? JsonSerializer.Deserialize<DateTime?>(File.ReadAllText(p, Encoding.UTF8), Json.Store) : null;
        }
        catch { return null; }
    }

    public bool IsPending(CrashEntry e, DateTime? dismissed) => e.Fatal && (dismissed is null || e.Time > dismissed.Value);

    /// <summary>Number of fatal entries the user has not dismissed yet.</summary>
    public int Pending()
    {
        var d = DismissedAt();
        return List().Count(e => IsPending(e, d));
    }

    public void DismissAll()
    {
        lock (_gate)
        {
            System.IO.Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, DismissedName), JsonSerializer.Serialize(DateTime.UtcNow, Json.Store), new UTF8Encoding(false));
        }
    }
}

/// <summary>Removes who and where the user is from text that leaves the machine: the Windows user name, the profile path and the computer name.</summary>
public sealed class Redactor
{
    private readonly List<(Regex Pattern, string Replacement)> _rules = [];

    public Redactor(string userName, string profilePath, string machineName)
    {
        if (!string.IsNullOrWhiteSpace(profilePath))
        {
            string p = profilePath.TrimEnd('\\', '/');
            // Plain text, JSON-escaped (C:\\Users\\x) and forward-slash spellings.
            foreach (var form in new[] { p, p.Replace(@"\", @"\\"), p.Replace('\\', '/') }.Distinct())
                _rules.Add((new Regex(Regex.Escape(form), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), "%USERPROFILE%"));
        }
        if (!string.IsNullOrWhiteSpace(userName)) _rules.Add((Word(userName), "<user>"));
        if (!string.IsNullOrWhiteSpace(machineName)) _rules.Add((Word(machineName), "<pc>"));
    }

    public static Redactor ForThisPc() => new(Environment.UserName, Paths.Profile, Environment.MachineName);

    private static Regex Word(string s) => new($@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(s)}(?![\p{{L}}\p{{N}}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string Apply(string text)
    {
        foreach (var (pattern, replacement) in _rules) text = pattern.Replace(text, replacement);
        return text;
    }
}

/// <summary>"Report a problem": crash list RPCs and the zip a user can attach to a GitHub issue. The app uploads nothing.</summary>
public sealed class SupportService(DataStore store, SystemInfoService system, EngineOptions options)
{
    public CrashRecorder Crashes { get; } = new(store.Root);

    private object CrashList()
    {
        var dismissed = Crashes.DismissedAt();
        var all = Crashes.List();
        return new
        {
            pending = all.Count(e => Crashes.IsPending(e, dismissed)),
            entries = all.Select(e => new
            {
                e.Id, e.Time, e.Kind, e.Fatal, e.Version, e.Os, e.Elevated, e.Note, e.Exceptions,
                dismissed = !Crashes.IsPending(e, dismissed) && e.Fatal,
                summary = e.Exceptions.Count > 0 ? $"{e.Exceptions[0].Type}: {e.Exceptions[0].Message}" : e.Note,
            }).ToList(),
        };
    }

    private static string ReadShared(string path, int maxBytes = 2 << 20)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > maxBytes) fs.Seek(-maxBytes, SeekOrigin.End);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static string DefaultFolder()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return Directory.Exists(desktop) ? desktop : Path.GetTempPath();
    }

    /// <summary>
    /// Writes ONE zip: the last three logs, the crash records and the system summary (serial numbers and MAC addresses removed).
    /// The user name, profile path and computer name are replaced in every text file.
    /// </summary>
    public object CreateReport(string? folder, Redactor? redactor = null, string? zipName = null)
    {
        redactor ??= Redactor.ForThisPc();
        string target = string.IsNullOrWhiteSpace(folder) ? DefaultFolder() : Path.GetFullPath(folder);
        if (!Directory.Exists(target)) throw RpcException.NotFound(Loc.S("Klasör bulunamadı.", "The folder was not found."));
        string path = Path.Combine(target, zipName ?? $"OptiCore-report-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        var names = new List<string>();

        string tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                void Add(string name, string text)
                {
                    var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    w.Write(redactor.Apply(text));
                    names.Add(name);
                }

                Add("README.txt",
                    "OptiCore problem report / OptiCore sorun raporu\n\n" +
                    "Generated on this PC by OptiCore. OptiCore did NOT send it anywhere; you decide whether to attach it to a GitHub issue.\n" +
                    "Bu dosya OptiCore tarafından bu bilgisayarda oluşturuldu. Hiçbir yere gönderilmedi; GitHub sorununa eklemek sizin kararınızdır.\n\n" +
                    "Contents / İçerik:\n" +
                    "  info.json      version, Windows version, run mode\n" +
                    "  system.json    hardware summary (serial numbers and MAC addresses removed)\n" +
                    "  logs\\          the last 3 OptiCore log files\n" +
                    "  crashes\\       crash and unexpected-exit records\n\n" +
                    "Your Windows user name, your profile folder and the computer name are replaced by <user>, %USERPROFILE% and <pc> in every file.\n" +
                    "Windows kullanıcı adınız, profil klasörünüz ve bilgisayar adı her dosyada <user>, %USERPROFILE% ve <pc> ile değiştirilmiştir.\n");

                Add("info.json", JsonSerializer.Serialize(new
                {
                    generated = DateTime.UtcNow,
                    version = OptiCoreEngine.Version,
                    os = CrashRecorder.OsDescription(),
                    elevated = Elevation.IsElevated,
                    dryRun = options.DryRun,
                    host = options.Host,
                    runtime = RuntimeInformation.FrameworkDescription,
                    language = Loc.Default,
                }, Json.Store));

                try { Add("system.json", JsonSerializer.Serialize(system.Report(false), Json.Store)); }
                catch (Exception e) { Add("system.json", JsonSerializer.Serialize(new { error = e.Message }, Json.Store)); }

                string logs = store.DirOf("logs");
                foreach (var log in Directory.EnumerateFiles(logs, "opticore-*.log").OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal).Take(3).Reverse())
                    try { Add("logs/" + Path.GetFileName(log), ReadShared(log)); } catch { /* locked or gone */ }

                var crashFiles = Directory.Exists(Crashes.Folder) ? Directory.EnumerateFiles(Crashes.Folder, "crash-*.json").OrderBy(f => f, StringComparer.Ordinal).ToList() : [];
                foreach (var crash in crashFiles)
                    try { Add("crashes/" + Path.GetFileName(crash), File.ReadAllText(crash, Encoding.UTF8)); } catch { /* skip */ }
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* temp */ } }

        Log.Info("support: problem report created (" + names.Count + " files)");
        return new
        {
            path, folder = target, bytes = new FileInfo(path).Length, files = names,
            version = OptiCoreEngine.Version, os = CrashRecorder.OsDescription(), elevated = Elevation.IsElevated,
        };
    }

    public void Register(RpcRouter rpc)
    {
        rpc.On("support.crashes", _ => CrashList());
        rpc.Do("support.dismissCrashes", _ => Crashes.DismissAll());
        rpc.On("support.createReport", c => CreateReport(c.StrOrNull("folder")));
    }
}
