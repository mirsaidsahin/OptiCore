using OptiCore.Engine.Core;
using OptiCore.Engine.Journal;
using OptiCore.Engine.Platform;

namespace OptiCore.Engine.Modules;

/// <summary>One debloat level: which tweaks it adds on top of the level below it, and how it is explained to the user.</summary>
public sealed record DebloatLevel(string Id, int Rank, LText Title, LText Description, LText? Warning, string[] AddedTweaks);

/// <summary>
/// The three debloat levels as plain data. Each level contains the one below it (Recommended is a subset of Strong, which is a
/// subset of Full) and adds only its own tweaks; Store apps follow the same rule through <see cref="AppsService.BloatApp.Level"/>.
/// </summary>
public static class DebloatPlan
{
    public static readonly DebloatLevel[] Levels =
    [
        new("recommended", 1, Loc.T("Önerilen", "Recommended"),
            Loc.T("Herkes için güvenli: reklamlar, tanıtım içeriği, ipuçları, telemetri görevleri ve üçüncü taraf telemetri. Hiçbir şey bozulmaz; üçüncü taraf tanıtım uygulamaları (Spotify, Disney, TikTok, oyun tanıtımları) kaldırılır.",
                  "Safe for everyone: ads, promoted content, tips, telemetry tasks and third-party telemetry. Nothing breaks; third-party promo apps (Spotify, Disney, TikTok, game promos) are removed."),
            null,
            [
                "privacy.adid", "privacy.tailored", "privacy.startads", "privacy.tips", "privacy.settingsads", "privacy.lockscreen", "privacy.feedback", "privacy.inputdiag",
                "consumer.promoted", "explorer.syncads", "explorer.extensions", "update.p2p", "update.norestart",
                "telemetry.level", "telemetry.ceip", "telemetry.tasks", "telemetry.feedbacktasks",
                "thirdparty.nvidia", "thirdparty.office", "thirdparty.pwsh", "thirdparty.dotnet",
            ]),
        new("strong", 2, Loc.T("Güçlü", "Strong"),
            Loc.T("Önerilenlere ek olarak: yapay zekâ/Copilot (Windows, Edge, Paint, Not Defteri, Click to Do), Edge tanıtımları ve arka plan çalışması, Gezgin'de OneDrive/Galeri/Ana Sayfa, Başlat önerileri, görev çubuğu düğmeleri, Microsoft tanıtım uygulamaları.",
                  "On top of Recommended: AI/Copilot (Windows, Edge, Paint, Notepad, Click to Do), Edge promotions and background running, OneDrive/Gallery/Home in Explorer, Start recommendations, taskbar buttons, Microsoft promo apps."),
            Loc.T("Bazı öğeler alışkanlıkları değiştirir (ör. Başlat'ta son dosyalar, Win+H sesli yazma). Hepsi tek tıkla geri alınır; kaldırılan uygulamalar Mağaza'dan yeniden kurulabilir ama Geri Alma ile geri gelmez.",
                  "Some items change habits (for example recent files in Start, Win+H voice typing). Everything can be undone in one click; removed apps can be reinstalled from the Store but do not come back through Undo."),
            [
                "ai.copilot", "ai.edgecopilot", "ai.clicktodo", "ai.paint", "ai.notepad", "privacy.recall", "taskbar.copilot", "taskbar.search", "taskbar.chat",
                "edge.boost", "edge.shopping", "edge.sidebar", "edge.ads", "edge.firstrun",
                "explorer.nav.onedrive", "explorer.nav.gallery", "explorer.nav.home",
                "start.recommended", "start.recentfiles", "start.accountnotif", "start.apps",
                "privacy.spotlight", "consumer.policy", "privacy.speech", "privacy.inking", "privacy.cloudclipboard", "privacy.searchhighlights", "privacy.bing",
                "privacy.launchtrack", "privacy.activity", "privacy.wer", "privacy.maps", "privacy.wifisense", "perf.widgets",
            ]),
        new("full", 3, Loc.T("Tam", "Full"),
            Loc.T("Güçlü'ye ek olarak: OneDrive'ı kaldırma, telemetri hizmeti ve uyumluluk değerlendiricisi, konum hizmetleri, \"Cihazımı bul\", arka plan uygulamaları, güncelleme erteleme ve isteğe bağlı uygulamalar (Hava Durumu, Haritalar, Outlook (yeni), Telefon Bağlantısı…).",
                  "On top of Strong: uninstalling OneDrive, the telemetry service and compatibility appraiser, location services, Find my device, background apps, update delay and optional apps (Weather, Maps, new Outlook, Phone Link…)."),
            Loc.T("Dikkat: bu düzey bazı özellikleri kapatır (konum, Cihazımı bul, Geri Bildirim Merkezi) ve OneDrive'ı kaldırır. OneDrive'a yedeklenen klasörleriniz varsa önce kontrol edin. Uygulama kaldırmaları Geri Alma ile geri gelmez.",
                  "Caution: this level turns off features (location, Find my device, Feedback Hub) and uninstalls OneDrive. If you back up folders to OneDrive, check them first. App removals do not come back through Undo."),
            [
                "onedrive.uninstall", "telemetry.diagtrack", "telemetry.appraiser", "privacy.location", "privacy.finddevice", "perf.backgroundapps",
                "update.deferfeature", "update.securityonly",
            ]),
    ];

    public static DebloatLevel Get(string id) => Levels.FirstOrDefault(l => l.Id == id) ?? throw RpcException.NotFound("Unknown debloat level " + id);

    /// <summary>Every tweak id the level changes, including those of the levels below it.</summary>
    public static string[] TweakIds(DebloatLevel level) => [.. Levels.Where(l => l.Rank <= level.Rank).SelectMany(l => l.AddedTweaks)];
}

/// <summary>
/// Applies a debloat level as one action: optional restore point, then every tweak and app removal in one journal session
/// (so one click in the Undo Center reverts all the reversible parts). Respects simulation mode.
/// </summary>
public sealed class DebloatService(TweakService tweaks, AppsService apps, BackupService backup, ChangeJournal journal, JobManager jobs)
{
    /// <summary>What a level would change right now: tweaks that are not yet applied and that this PC and edition can use.</summary>
    private (List<TweakDef> Todo, List<TweakDef> Skipped, List<TweakDef> Done) PlanTweaks(DebloatLevel level)
    {
        var todo = new List<TweakDef>(); var skipped = new List<TweakDef>(); var done = new List<TweakDef>();
        foreach (var id in DebloatPlan.TweakIds(level))
        {
            var t = tweaks.Find(id);
            if (t is null || !tweaks.IsSupported(t)) continue; // not present on this PC (other vendor, older Windows build)
            if (!tweaks.EffectiveHere(t)) skipped.Add(t);
            else if (tweaks.State(t) == "on") done.Add(t);
            else todo.Add(t);
        }
        return (todo, skipped, done);
    }

    private object Levels() => new
    {
        edition = tweaks.EditionClass, editionName = tweaks.EditionName, elevated = Elevation.IsElevated,
        levels = DebloatPlan.Levels.Select(l =>
        {
            var (todo, skipped, done) = PlanTweaks(l);
            return new
            {
                l.Id, l.Rank, l.Title, l.Description, l.Warning,
                tweaks = todo.Count + done.Count, toChange = todo.Count, alreadyDone = done.Count, noEffect = skipped.Count,
                needAdmin = todo.Count(t => t.Admin),
                // How many Store apps the level can remove at most (what is really installed is shown in the preview).
                appPatterns = AppsService.StoreBloat.Count(b => b.Level <= l.Rank && b.Group != "xbox"), xboxPatterns = AppsService.StoreBloat.Count(b => b.Group == "xbox"),
            };
        }).ToList(),
    };

    private object Preview(string levelId, bool includeXbox)
    {
        var level = DebloatPlan.Get(levelId);
        var (todo, skipped, done) = PlanTweaks(level);
        var targets = AppsService.DebloatTargets(apps.List(), level.Rank, includeXbox);
        object Row(TweakDef t, string status) => new { t.Id, t.Title, t.Risk, t.Admin, t.Restart, status, warning = t.Warning, runtimeWarning = tweaks.WarningFor(t), edition = t.Edition, added = DebloatPlan.Levels.First(l => l.AddedTweaks.Contains(t.Id)).Id };
        return new
        {
            level = new { level.Id, level.Rank, level.Title, level.Description, level.Warning },
            edition = tweaks.EditionClass, editionName = tweaks.EditionName, elevated = Elevation.IsElevated, simulated = journal.DryRun,
            tweaks = todo.Select(t => Row(t, "todo")).Concat(skipped.Select(t => Row(t, "noEffect"))).Concat(done.Select(t => Row(t, "done"))).ToList(),
            apps = targets.Select(a => new { a.Id, a.Name, reason = a.BloatReason, warning = a.BloatWarning, group = a.BloatGroup, level = a.BloatLevel }).ToList(),
            // Xbox apps are listed separately because removing them can break Game Pass.
            xboxApps = AppsService.DebloatTargets(apps.List(), 3, true).Where(a => a.BloatGroup == "xbox").Select(a => new { a.Id, a.Name, warning = a.BloatWarning }).ToList(),
            restorePoint = backup.RestorePointReadiness(),
        };
    }

    private object Apply(string levelId, bool includeXbox, bool newUsers, bool wantRestorePoint, JobContext job)
    {
        var level = DebloatPlan.Get(levelId);
        var (todo, _, _) = PlanTweaks(level);
        var targets = AppsService.DebloatTargets(apps.List(true), level.Rank, includeXbox);
        if (todo.Count == 0 && targets.Count == 0) return new { level = level.Id, nothing = true, simulated = journal.DryRun };

        // 1. Restore point, only when Windows can make one; the reason is reported when it cannot.
        string restorePoint = "declined";
        if (wantRestorePoint)
        {
            job.Report(0.02, Loc.T("Geri yükleme noktası hazırlanıyor…", "Preparing a restore point…"));
            restorePoint = backup.RestorePointReadiness();
            if (restorePoint == "ok")
            {
                try
                {
                    var made = backup.CreateRestorePointNow("OptiCore Debloat: " + level.Title);
                    restorePoint = made.GetType().GetProperty("skipped")?.GetValue(made) is true ? "skipped-recent" : "created";
                }
                catch (RpcException e) { throw RpcException.Failed(Loc.S("Geri yükleme noktası oluşturulamadı, bu yüzden hiçbir şey değiştirilmedi: ", "The restore point could not be created, so nothing was changed: ") + e.Message); }
            }
        }
        job.ThrowIfCancelled();

        // 2. Everything else in ONE journal session.
        using var scope = journal.Begin("debloat", Loc.T("Debloat: {0}", "Debloat: {0}").F(level.Title), "debloat", level.Id);
        var skipped = new List<string>();
        int total = todo.Count + targets.Count, i = 0;
        foreach (var t in todo)
        {
            job.ThrowIfCancelled();
            job.Report(0.05 + 0.9 * i++ / Math.Max(1, total), Loc.T("Uygulanıyor: {0}", "Applying: {0}").F(t.Title));
            skipped.AddRange(tweaks.ApplyInto(scope, [t], true));
        }
        var removed = new List<object>();
        foreach (var app in targets)
        {
            job.ThrowIfCancelled();
            job.Report(0.05 + 0.9 * i++ / Math.Max(1, total), Loc.T("Kaldırılıyor: {0}", "Removing: {0}").F(app.Name));
            removed.Add(apps.RemoveStoreApp(scope, app, newUsers));
        }
        string restart = TweakService.RestartOf(todo.Where(t => !skipped.Contains(t.Id)));
        scope.Set.Restart = restart;
        var set = scope.Commit();
        if (!scope.DryRun) tweaks.MarkApplied(todo.Where(t => !skipped.Contains(t.Id)), true);
        apps.Invalidate();
        job.Report(1, Loc.T("Tamamlandı", "Done"));
        return new
        {
            level = level.Id, nothing = false, simulated = set.Simulated, changeSet = set.Id, restart, restorePoint,
            tweaksApplied = todo.Count - skipped.Count, skippedForElevation = skipped, failed = set.Failed, entries = set.Entries.Count,
            apps = removed,
        };
    }

    public void Register(RpcRouter rpc)
    {
        rpc.On("debloat.levels", _ => Levels());
        rpc.On("debloat.preview", c => Preview(c.Str("level"), c.Bool("includeXbox")));
        rpc.On("debloat.apply", c =>
        {
            string level = c.Str("level");
            DebloatPlan.Get(level);
            bool xbox = c.Bool("includeXbox"), newUsers = c.Bool("newUsers"), rp = c.Bool("restorePoint", true);
            return jobs.Start("debloat.apply", Loc.T("Debloat uygulanıyor", "Applying debloat"), job => Apply(level, xbox, newUsers, rp, job));
        });
    }
}
