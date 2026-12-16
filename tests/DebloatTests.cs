using Microsoft.Win32;
using OptiCore.Engine.Core;
using OptiCore.Engine.Journal;
using OptiCore.Engine.Modules;
using OptiCore.Engine.Platform;

namespace OptiCore.Tests;

/// <summary>
/// The tweak catalog and the debloat levels. Registry work is redirected into a throw-away key under HKCU\Software\OptiCoreTests
/// (<see cref="Reg.SandboxRoot"/>); machine environment variables use an in-memory backend. Nothing real is touched, and tweaks
/// that would change services, scheduled tasks or run programs are never applied here.
/// </summary>
[Collection("registry")]
public sealed class DebloatTests : IDisposable
{
    private readonly string _sandbox = @"HKCU\Software\OptiCoreTests\" + Guid.NewGuid().ToString("N");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oc-debloat-" + Guid.NewGuid().ToString("N"));
    private readonly MachineEnv.IBackend _realEnv = MachineEnv.Backend;

    public DebloatTests()
    {
        Reg.SandboxRoot = _sandbox;
        MachineEnv.Backend = new FakeEnv();
    }

    public void Dispose()
    {
        Reg.SandboxRoot = null;
        MachineEnv.Backend = _realEnv;
        using (var root = Registry.CurrentUser.OpenSubKey(@"Software\OptiCoreTests", true))
        {
            root?.DeleteSubKeyTree(_sandbox[(_sandbox.LastIndexOf('\\') + 1)..], false);
            if (root is not null && root.SubKeyCount == 0) Registry.CurrentUser.DeleteSubKey(@"Software\OptiCoreTests", false);
        }
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private sealed class FakeEnv : MachineEnv.IBackend
    {
        public Dictionary<string, string> Vars { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Get(string name) => Vars.GetValueOrDefault(name);
        public void Set(string name, string? value) { if (value is null) Vars.Remove(name); else Vars[name] = value; }
    }

    private ChangeJournal Journal(bool dryRun = false, JournalSigner? signer = null) => new(new DataStore(_dir), dryRun, signer);

    private (TweakService Svc, ChangeJournal Journal) Service(string? edition = null, bool dryRun = false)
    {
        var journal = Journal(dryRun);
        return (new TweakService(journal, new DataStore(_dir), () => true, 99999, edition ?? "Professional") { AssumePresent = true }, journal);
    }

    // ------------------------------------------------------------------ catalog
    private static readonly string[] Categories = ["privacy", "telemetry", "performance", "visual", "gaming", "explorer", "updates", "ai", "edge", "start", "thirdparty", "onedrive"];

    [Fact]
    public void Every_tweak_has_a_unique_id_a_bilingual_explanation_and_a_known_category()
    {
        var (svc, _) = Service();
        Assert.True(svc.Items.Count >= 90);
        Assert.Equal(svc.Items.Count, svc.Items.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var t in svc.Items)
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Title.Tr) || string.IsNullOrWhiteSpace(t.Title.En), t.Id + " title");
            Assert.False(string.IsNullOrWhiteSpace(t.Description.Tr) || string.IsNullOrWhiteSpace(t.Description.En), t.Id + " description");
            Assert.Contains(t.Category, Categories);
            Assert.Contains(t.Edition, new[] { "all", "pro", "enterprise" });
        }
    }

    [Fact]
    public void Tweaks_that_write_machine_wide_state_are_marked_as_needing_administrator_rights()
    {
        var (svc, _) = Service();
        foreach (var t in svc.Items.Where(t => t.DynamicOps is null))
        {
            bool machine = t.Ops.Any(o => Reg.Canonical(o.Path).StartsWith(@"HKLM\", StringComparison.OrdinalIgnoreCase)) || t.Service is not null || t.Tasks.Length > 0 || t.DynamicTasks is not null;
            if (machine) Assert.True(t.Admin, t.Id + " writes machine-wide state without the Admin flag");
        }
    }

    [Fact]
    public void Every_new_registry_only_tweak_round_trips_through_apply_and_revert()
    {
        var (svc, journal) = Service();
        var tweaks = svc.Items.Where(t => t.Service is null && t.AllTasks().Length == 0 && t.Apply is null && t.Detect is null && t.DynamicOps is null
            && t.Ops.Length > 0 && !t.Ops.Any(o => o.MissingIsOn)).ToList();
        Assert.True(tweaks.Count >= 60);
        foreach (var t in tweaks)
        {
            Assert.Equal("off", svc.State(t));
            var r = svc.ApplyMany([t.Id], true, "test");
            Assert.Equal(0, (int)r.GetType().GetProperty("failed")!.GetValue(r)!);
            Assert.Equal("on", svc.State(t));
            foreach (var op in t.Ops) Assert.Equal(RegState.Encode(op.On), RegState.Encode(Reg.Get(op.Path, op.Name, op.View)!));

            // switching it off restores the Windows default
            svc.ApplyMany([t.Id], false, "test");
            Assert.Equal("off", svc.State(t));
            foreach (var op in t.Ops)
            {
                var live = Reg.Get(op.Path, op.Name, op.View);
                if (op.Off is null) Assert.Null(live); else Assert.Equal(RegState.Encode(op.Off), RegState.Encode(live!));
            }

            // the journal brings back exactly what was there before (here: nothing)
            var again = svc.ApplyMany([t.Id], true, "test");
            var set = (string)again.GetType().GetProperty("changeSet")!.GetValue(again)!;
            Assert.Equal("on", svc.State(t));
            journal.Revert(set);
        }
    }

    [Fact]
    public void Reverting_the_journal_session_of_a_tweak_removes_every_value_it_wrote()
    {
        var (svc, journal) = Service();
        var t = svc.Find("edge.ads")!;
        var r = svc.ApplyMany([t.Id], true, "test");
        string id = (string)r.GetType().GetProperty("changeSet")!.GetValue(r)!;
        Assert.Equal("on", svc.State(t));
        var (restored, failed) = journal.Revert(id);
        Assert.Equal(t.Ops.Length, restored);
        Assert.Equal(0, failed);
        Assert.Equal("off", svc.State(t));
        foreach (var op in t.Ops) Assert.Null(Reg.Get(op.Path, op.Name));
    }

    [Fact]
    public void A_new_tweak_is_noticed_as_drifted_when_something_resets_it()
    {
        var (svc, _) = Service();
        var t = svc.Find("ai.edgecopilot")!;
        svc.ApplyMany([t.Id], true, "test");
        Assert.DoesNotContain(svc.Drifted(), d => d.Id == t.Id);
        using (var key = Reg.Open(t.Ops[0].Path, true)) key!.DeleteValue(t.Ops[0].Name);
        Assert.Equal("mixed", svc.State(t));
        Assert.Contains(svc.Drifted(), d => d.Id == t.Id);
    }

    [Fact]
    public void Simulation_changes_nothing_for_a_new_tweak()
    {
        var (svc, journal) = Service(dryRun: true);
        var t = svc.Find("edge.boost")!;
        var r = svc.ApplyMany([t.Id], true, "test");
        Assert.True((bool)r.GetType().GetProperty("simulated")!.GetValue(r)!);
        Assert.Equal("off", svc.State(t));
        Assert.All(journal.List(), s => Assert.True(s.Simulated));
    }

    // ------------------------------------------------------------------ editions
    [Theory]
    [InlineData("Core", "home")]
    [InlineData("CoreSingleLanguage", "home")]
    [InlineData("Professional", "pro")]
    [InlineData("ProfessionalWorkstation", "pro")]
    [InlineData("Enterprise", "enterprise")]
    [InlineData("Education", "enterprise")]
    [InlineData("", "unknown")]
    public void Windows_editions_are_classified(string editionId, string expected) => Assert.Equal(expected, TweakService.ClassifyEdition(editionId));

    [Fact]
    public void Policies_the_edition_ignores_are_flagged_and_left_out_of_presets()
    {
        var home = Service("Core").Svc;
        var pro = Service("Professional").Svc;
        var ent = Service("Enterprise").Svc;
        Assert.False(home.EffectiveHere(home.Find("update.deferfeature")!));
        Assert.True(pro.EffectiveHere(pro.Find("update.deferfeature")!));
        Assert.True(home.EffectiveHere(home.Find("ai.copilot")!)); // per-user policy, honored on Home
        Assert.False(pro.EffectiveHere(pro.Find("consumer.policy")!));
        Assert.True(ent.EffectiveHere(ent.Find("consumer.policy")!));
        // values that work on Home stay effective there
        Assert.True(home.EffectiveHere(home.Find("taskbar.copilot")!));
        Assert.True(home.EffectiveHere(home.Find("edge.sidebar")!));
        Assert.True(home.EffectiveHere(home.Find("consumer.promoted")!));
    }

    // ------------------------------------------------------------------ levels
    [Fact]
    public void Levels_are_nested_and_every_id_exists()
    {
        var (svc, _) = Service();
        var rec = DebloatPlan.TweakIds(DebloatPlan.Get("recommended")).ToHashSet();
        var strong = DebloatPlan.TweakIds(DebloatPlan.Get("strong")).ToHashSet();
        var full = DebloatPlan.TweakIds(DebloatPlan.Get("full")).ToHashSet();
        Assert.True(rec.IsSubsetOf(strong));
        Assert.True(strong.IsSubsetOf(full));
        Assert.True(rec.Count < strong.Count && strong.Count < full.Count);
        // every tweak is added by exactly one level, and each one exists
        var all = DebloatPlan.Levels.SelectMany(l => l.AddedTweaks).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
        foreach (var id in all) Assert.NotNull(svc.Find(id));
        // "safe for everyone" means exactly that: no risky tweak and nothing that needs a sign-out or reboot
        foreach (var id in rec)
        {
            var t = svc.Find(id)!;
            Assert.Equal(TweakRisk.Safe, t.Risk);
            Assert.DoesNotContain(t.Restart, new[] { "reboot", "logoff" });
        }
        Assert.Contains("onedrive.uninstall", full);
        Assert.DoesNotContain("onedrive.uninstall", strong);
        Assert.Contains("ai.copilot", strong);
        Assert.DoesNotContain("ai.copilot", rec);
    }

    [Fact]
    public void Store_app_tiers_are_nested_too()
    {
        var apps = AppsService.StoreBloat.Select(b => new InstalledApp
        {
            Id = "s:" + b.Pattern, Kind = "store", Name = b.Pattern, Bloat = true, BloatLevel = b.Level, BloatGroup = b.Group.Length > 0 ? b.Group : null,
            PackageFullName = b.Pattern.TrimEnd('.') + "_1.0.0.0_x64__abc",
        }).ToList();
        var l1 = AppsService.DebloatTargets(apps, 1, false).Select(a => a.Id).ToHashSet();
        var l2 = AppsService.DebloatTargets(apps, 2, false).Select(a => a.Id).ToHashSet();
        var l3 = AppsService.DebloatTargets(apps, 3, false).Select(a => a.Id).ToHashSet();
        var l3x = AppsService.DebloatTargets(apps, 3, true).Select(a => a.Id).ToHashSet();
        Assert.True(l1.IsSubsetOf(l2) && l2.IsSubsetOf(l3) && l3.IsSubsetOf(l3x));
        Assert.True(l1.Count > 0 && l1.Count < l2.Count && l2.Count < l3.Count && l3.Count < l3x.Count);
        Assert.DoesNotContain(l3, id => id.Contains("Xbox", StringComparison.OrdinalIgnoreCase) || id.Contains("GamingApp", StringComparison.OrdinalIgnoreCase)); // Game Pass needs them: opt-in only
        Assert.All(AppsService.StoreBloat, b => Assert.InRange(b.Level, 1, 3));
    }

    // ------------------------------------------------------------------ protected apps
    private static readonly string[] Protected =
    [
        "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller", "Microsoft.Windows.Photos", "Microsoft.WindowsCalculator",
        "Microsoft.WindowsTerminal", "Microsoft.SecHealthUI", "Microsoft.VCLibs.140.00", "Microsoft.UI.Xaml.2.8", "Microsoft.NET.Native.Runtime.2.2",
        "Microsoft.WindowsAppRuntime.1.6", "Microsoft.Services.Store.Engagement", "MicrosoftWindows.Client.CBS", "Microsoft.XboxIdentityProvider", "Microsoft.GamingServices",
        "Microsoft.Windows.ShellExperienceHost", "Microsoft.Windows.StartMenuExperienceHost", "Microsoft.WindowsNotepad", "Microsoft.Paint", "Microsoft.Winget.Source",
    ];

    [Fact]
    public void Protected_packages_are_never_classified_as_bloat_and_never_selected()
    {
        foreach (var name in Protected)
        {
            Assert.True(AppsService.IsProtectedStorePackage(name), name);
            Assert.Null(AppsService.ClassifyStore(name));
        }
        // even a (wrongly) flagged protected package is filtered out of every level
        var flagged = Protected.Select(n => new InstalledApp { Id = "s:" + n, Kind = "store", Name = n, Bloat = true, BloatLevel = 1, Removable = true, PackageFullName = n + "_1.0.0.0_x64__abc" }).ToList();
        foreach (int level in new[] { 1, 2, 3 }) Assert.Empty(AppsService.DebloatTargets(flagged, level, true));
    }

    [Fact]
    public void No_bloat_pattern_can_match_a_protected_package()
    {
        foreach (var b in AppsService.StoreBloat)
            foreach (var keep in AppsService.StoreKeep)
                Assert.False(b.Pattern.StartsWith(keep, StringComparison.OrdinalIgnoreCase) || keep.StartsWith(b.Pattern, StringComparison.OrdinalIgnoreCase), $"{b.Pattern} overlaps {keep}");
    }

    // ------------------------------------------------------------------ environment-variable journal kind
    [Fact]
    public void Environment_variable_changes_are_journaled_and_undone()
    {
        var journal = Journal();
        ChangeSet set;
        using (var scope = journal.Begin("test", "t")) { scope.EnvVar("OC_TEST_OPTOUT", "1"); set = scope.Commit(); }
        Assert.Equal("1", MachineEnv.Get("OC_TEST_OPTOUT"));
        Assert.Equal("env.machine", set.Entries[0].Kind);
        Assert.Equal((1, 0), journal.Revert(set.Id));
        Assert.Null(MachineEnv.Get("OC_TEST_OPTOUT"));
    }

    [Fact]
    public void Undoing_an_environment_variable_restores_its_previous_value()
    {
        MachineEnv.Set("OC_TEST_OPTOUT", "old");
        var journal = Journal();
        ChangeSet set;
        using (var scope = journal.Begin("test", "t")) { scope.EnvVar("OC_TEST_OPTOUT", "1"); set = scope.Commit(); }
        journal.Revert(set.Id);
        Assert.Equal("old", MachineEnv.Get("OC_TEST_OPTOUT"));
    }

    [Fact]
    public void Simulation_leaves_environment_variables_alone()
    {
        var journal = Journal(dryRun: true);
        using var scope = journal.Begin("test", "t");
        scope.EnvVar("OC_TEST_OPTOUT", "1");
        Assert.Null(MachineEnv.Get("OC_TEST_OPTOUT"));
        Assert.Single(scope.Set.Entries);
    }

    [Fact]
    public void Invalid_environment_variable_names_are_refused() =>
        Assert.Throws<ArgumentException>(() => MachineEnv.Set("BAD NAME=1", "x"));

    [Fact]
    public void Environment_variable_entries_are_machine_wide_whatever_their_target_says()
    {
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "env.machine", Target = "POWERSHELL_TELEMETRY_OPTOUT" }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "env.machine", Target = @"HKCU\Software\X", After = new() { ["path"] = @"HKCU\Software\X" } }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "onedrive.uninstall", Target = "OneDrive" }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "onedrive.newusers", Target = "x" }));
    }

    [Fact]
    public void An_unsigned_environment_entry_is_refused_by_an_elevated_revert_and_a_signed_one_is_not()
    {
        var signer = new JournalSigner(Path.Combine(_dir, "keys", "journal.key"), () => true, enforceAcl: false);
        var journal = Journal(signer: signer);
        ChangeSet set;
        using (var scope = journal.Begin("test", "t")) { scope.EnvVar("OC_TEST_OPTOUT", "1"); set = scope.Commit(); }
        var entry = set.Entries[0];
        Assert.False(string.IsNullOrEmpty(entry.Sig));
        byte[] key = signer.GetKey()!;
        Assert.False(signer.Refuses(entry, key));

        entry.Sig = null; // as if the journal file had been edited by something else
        Assert.True(signer.Refuses(entry, key));
        Assert.Equal((0, 1), journal.Revert(set.Id));
        Assert.Equal("1", MachineEnv.Get("OC_TEST_OPTOUT")); // refused: nothing was changed
    }

    // ------------------------------------------------------------------ scheduled tasks that do not exist
    [Fact]
    public void A_scheduled_task_that_does_not_exist_is_skipped_without_an_error()
    {
        var journal = Journal();
        ChangeSet set;
        using (var scope = journal.Begin("test", "t"))
        {
            var entry = scope.Task(@"\OptiCoreTests\ThisTaskDoesNotExist", enabled: false);
            Assert.Equal("task.absent", entry.Kind);
            Assert.Null(entry.Error);
            Assert.False(entry.Applied);
            set = scope.Commit();
        }
        Assert.Equal(0, set.Failed);
        Assert.Equal((0, 0), journal.Revert(set.Id));
    }

    // ------------------------------------------------------------------ OneDrive
    [Fact]
    public void Only_the_real_OneDrive_setup_may_be_run_by_an_undo()
    {
        Assert.True(OneDriveOps.IsTrustedSetup(Path.Combine(Paths.Windows, "SysWOW64", "OneDriveSetup.exe")));
        Assert.False(OneDriveOps.IsTrustedSetup(Path.Combine(Paths.Windows, "System32", "cmd.exe")));
        Assert.False(OneDriveOps.IsTrustedSetup(@"C:\Temp\evil\OneDriveSetup.exe"));
        Assert.False(OneDriveOps.IsTrustedSetup(Path.Combine(Paths.Windows, "SysWOW64", "..", "..", "..", "Temp", "OneDriveSetup.exe")));
        Assert.False(OneDriveOps.IsTrustedSetup(null));
    }
}
