using Microsoft.Win32;
using OptiCore.Engine.Core;
using OptiCore.Engine.Journal;
using OptiCore.Engine.Platform;

namespace OptiCore.Tests;

/// <summary>Signed journal entries: an elevated revert never runs a machine-wide entry that carries no valid signature.</summary>
[Collection("registry")]
public sealed class JournalTrustTests : IDisposable
{
    private readonly string _sandbox = @"HKCU\Software\OptiCoreTests\" + Guid.NewGuid().ToString("N");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oc-trust-" + Guid.NewGuid().ToString("N"));
    private const string MachineKey = @"HKLM\Software\Example\Tweak";
    private const string UserKey = @"HKCU\Software\Example\Tweak";

    public JournalTrustTests() => Reg.SandboxRoot = _sandbox;

    public void Dispose()
    {
        Reg.SandboxRoot = null;
        using (var root = Registry.CurrentUser.OpenSubKey(@"Software\OptiCoreTests", true))
        {
            root?.DeleteSubKeyTree(_sandbox[(_sandbox.LastIndexOf('\\') + 1)..], false);
            if (root is not null && root.SubKeyCount == 0) Registry.CurrentUser.DeleteSubKey(@"Software\OptiCoreTests", false);
        }
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private JournalSigner Signer(bool elevated, string? name = null) =>
        new(Path.Combine(_dir, "keys", name ?? "journal.key"), () => elevated, enforceAcl: false);

    private ChangeJournal Journal(JournalSigner signer) => new(new DataStore(_dir), false, signer);

    private static ChangeEntry Sample() => new()
    {
        Kind = "reg.value", Target = @"HKLM\Software\Example::V", Reversible = true,
        Before = new() { ["exists"] = "1", ["data"] = "1", ["kind"] = "DWord" },
        After = new() { ["exists"] = "1", ["data"] = "0", ["kind"] = "DWord", ["name"] = "V", ["path"] = @"HKLM\Software\Example" },
    };

    [Theory]
    [InlineData("reg.value", @"HKLM\Software\X", true)]
    [InlineData("reg.value", @"HKEY_LOCAL_MACHINE\Software\X", true)]
    [InlineData("reg.value", @"HKCR\.txt", true)]
    [InlineData("reg.value", @"HKCU\Software\X", false)]
    [InlineData("reg.value", @"HKEY_CURRENT_USER\Software\X", false)]
    public void Registry_values_are_machine_wide_unless_they_live_in_HKCU(string kind, string path, bool machine)
    {
        var e = new ChangeEntry { Kind = kind, Target = path + "::v", After = new() { ["path"] = path } };
        Assert.Equal(machine, JournalTrust.NeedsMachineRights(e));
    }

    [Theory]
    [InlineData("service.start", true)]
    [InlineData("task.enabled", true)]
    [InlineData("power.scheme", true)]
    [InlineData("power.value", true)]
    [InlineData("dns.servers", true)]
    [InlineData("command", true)]
    [InlineData("some.future.kind", true)]
    public void Services_tasks_power_dns_commands_and_unknown_kinds_are_machine_wide(string kind, bool machine) =>
        Assert.Equal(machine, JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = kind, Target = "x" }));

    [Fact]
    public void Key_deletion_and_startup_state_follow_their_hive()
    {
        Assert.False(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "reg.key", Target = @"HKCU\Software\X" }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "reg.key", Target = @"HKLM\Software\X" }));
        Assert.False(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "startup.uwp", Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run" }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "startup.uwp", Target = @"HKLM\Software\X" }));
    }

    [Fact]
    public void File_moves_are_per_user_only_inside_the_profile()
    {
        string home = Paths.Profile;
        Assert.False(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "file.move", Before = new() { ["from"] = Path.Combine(home, "a.txt") }, After = new() { ["to"] = Path.Combine(home, "Docs", "a.txt") } }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "file.move", Before = new() { ["from"] = Path.Combine(home, "a.txt") }, After = new() { ["to"] = @"C:\Windows\System32\a.dll" } }));
        Assert.True(JournalTrust.NeedsMachineRights(new ChangeEntry { Kind = "file.move", Before = new() { ["from"] = Path.Combine(home, "..", "..", "Windows", "a.txt") }, After = new() { ["to"] = Path.Combine(home, "a.txt") } }));
    }

    [Fact]
    public void Signature_round_trips_and_survives_json()
    {
        var signer = Signer(true);
        var e = Sample();
        e.Sig = signer.Sign(e);
        Assert.NotNull(e.Sig);
        Assert.True(signer.Verify(e));
        var copy = System.Text.Json.JsonSerializer.Deserialize<ChangeEntry>(System.Text.Json.JsonSerializer.Serialize(e, Json.Store), Json.Store)!;
        Assert.True(signer.Verify(copy));
    }

    [Fact]
    public void Any_revert_relevant_change_invalidates_the_signature()
    {
        var signer = Signer(true);
        var changes = new List<Action<ChangeEntry>>
        {
            e => e.Kind = "command",
            e => e.Target += "x",
            e => e.Reversible = false,
            e => e.Before["data"] = "2",
            e => e.Before["extra"] = "1",
            e => e.Before.Remove("kind"),
            e => e.After["path"] = @"HKLM\Software\Other",
            e => e.After["data"] = "7",
            e => e.After["view"] = "32",
            e => e.After.Remove("name"),
        };
        foreach (var change in changes)
        {
            var e = Sample();
            e.Sig = signer.Sign(e);
            change(e);
            Assert.False(signer.Verify(e));
        }
        var other = Sample();
        other.Sig = Signer(true, "other.key").Sign(other);
        Assert.False(signer.Verify(other)); // signed with a different key
        other.Sig = "not base64!!";
        Assert.False(signer.Verify(other));
    }

    [Fact]
    public void Status_flags_do_not_affect_the_signature()
    {
        var signer = Signer(true);
        var e = Sample();
        e.Sig = signer.Sign(e);
        e.Applied = true; e.Reverted = true; e.Error = "x";
        Assert.True(signer.Verify(e));
    }

    [Fact]
    public void A_standard_process_has_no_key_and_signs_nothing()
    {
        var signer = Signer(false);
        Assert.Null(signer.GetKey());
        Assert.Null(signer.Sign(Sample()));
        Assert.False(signer.Verify(Sample()));
        Assert.False(File.Exists(Path.Combine(_dir, "keys", "journal.key")));
    }

    [Fact]
    public void An_ordinary_user_writable_file_or_folder_is_not_a_strict_key_location()
    {
        var signer = new JournalSigner(Path.Combine(_dir, "k", "journal.key"), () => true, enforceAcl: true);
        Directory.CreateDirectory(_dir);
        string file = Path.Combine(_dir, "weak.key");
        File.WriteAllBytes(file, new byte[32]);
        Assert.False(signer.IsStrict(new FileInfo(file).GetAccessControl()));
        Assert.False(signer.IsStrict(new DirectoryInfo(_dir).GetAccessControl()));
    }

    [Fact]
    public void The_key_is_created_once_and_reused()
    {
        var signer = Signer(true);
        var a = signer.GetKey();
        Assert.Equal(32, a!.Length);
        Assert.Equal(a, Signer(true).GetKey());
    }

    [Fact]
    public void Elevated_journal_signs_reversible_entries_and_reverts_them()
    {
        var journal = Journal(Signer(true));
        ChangeSet set;
        using (var scope = journal.Begin("test", "t")) { scope.RegSet(MachineKey, "V", RegistryValueKind.DWord, 1); set = scope.Commit(); }
        Assert.False(string.IsNullOrEmpty(set.Entries[0].Sig));
        Assert.Equal(1, Reg.GetInt(MachineKey, "V"));
        Assert.Equal((1, 0), journal.Revert(set.Id));
        Assert.Null(Reg.Get(MachineKey, "V"));
    }

    [Fact]
    public void Elevated_revert_refuses_an_unsigned_machine_wide_entry_without_touching_the_system()
    {
        var journal = Journal(Signer(true));
        using (var k = Reg.Create(MachineKey)) k.SetValue("V", 42, RegistryValueKind.DWord);
        var planted = new ChangeEntry
        {
            Kind = "reg.value", Target = MachineKey + "::V", Applied = true, Reversible = true,
            Before = new() { ["exists"] = "1", ["kind"] = "DWord", ["data"] = "666" },
            After = new() { ["exists"] = "1", ["kind"] = "DWord", ["data"] = "42", ["name"] = "V", ["path"] = MachineKey },
        };
        var set = new ChangeSet { Id = "planted-1", Time = DateTime.UtcNow, Source = "evil", Title = "t", Entries = [planted] };
        journal.Save(set);

        var (restored, failed) = journal.Revert(set.Id);
        Assert.Equal((0, 1), (restored, failed));
        Assert.Equal(JournalTrust.RefusedCode, planted.Error);
        Assert.False(planted.Reverted);
        Assert.Equal(42, Reg.GetInt(MachineKey, "V"));
        Assert.True(journal.TrustOf(planted, journal.Signer.GetKey()).Blocked);
    }

    [Fact]
    public void Elevated_revert_refuses_a_signed_entry_that_was_tampered_with()
    {
        var journal = Journal(Signer(true));
        ChangeSet set;
        using (var scope = journal.Begin("test", "t")) { scope.RegSet(MachineKey, "V", RegistryValueKind.DWord, 1); set = scope.Commit(); }
        set.Entries[0].Before["data"] = "999"; set.Entries[0].Before["exists"] = "1"; set.Entries[0].Before["kind"] = "DWord";
        Assert.Equal((0, 1), journal.Revert(set.Id));
        Assert.Equal(1, Reg.GetInt(MachineKey, "V"));
    }

    [Fact]
    public void Elevated_revert_never_runs_an_unsigned_command_or_custom_entry()
    {
        var journal = Journal(Signer(true));
        bool ran = false;
        journal.RegisterUndo("custom.kind", _ => ran = true);
        var set = new ChangeSet
        {
            Id = "planted-2", Time = DateTime.UtcNow, Source = "evil", Title = "t",
            Entries =
            [
                new() { Kind = "custom.kind", Target = "x", Applied = true, Reversible = true },
                new() { Kind = "command", Target = "x", Applied = true, Reversible = true, Before = new() { ["file"] = @"C:\Windows\System32\cmd.exe", ["args"] = "/c exit 0" } },
            ],
        };
        journal.Save(set);
        Assert.Equal((0, 2), journal.Revert(set.Id));
        Assert.False(ran);
    }

    [Fact]
    public void Elevated_revert_still_undoes_unsigned_per_user_entries()
    {
        var journal = Journal(Signer(true));
        using (var k = Reg.Create(UserKey)) k.SetValue("U", 5, RegistryValueKind.DWord);
        var entry = new ChangeEntry
        {
            Kind = "reg.value", Target = UserKey + "::U", Applied = true, Reversible = true,
            Before = new() { ["exists"] = "0" },
            After = new() { ["exists"] = "1", ["kind"] = "DWord", ["data"] = "5", ["name"] = "U", ["path"] = UserKey },
        };
        var set = new ChangeSet { Id = "old-user-1", Time = DateTime.UtcNow, Source = "old", Title = "t", Entries = [entry] };
        journal.Save(set);
        Assert.Equal((1, 0), journal.Revert(set.Id));
        Assert.Null(Reg.Get(UserKey, "U"));
    }

    [Fact]
    public void Without_elevation_behaviour_is_unchanged_for_unsigned_entries()
    {
        var journal = Journal(Signer(false));
        using (var k = Reg.Create(MachineKey)) k.SetValue("V", 42, RegistryValueKind.DWord);
        var entry = new ChangeEntry
        {
            Kind = "reg.value", Target = MachineKey + "::V", Applied = true, Reversible = true,
            Before = new() { ["exists"] = "0" },
            After = new() { ["exists"] = "1", ["kind"] = "DWord", ["data"] = "42", ["name"] = "V", ["path"] = MachineKey },
        };
        var set = new ChangeSet { Id = "old-2", Time = DateTime.UtcNow, Source = "old", Title = "t", Entries = [entry] };
        journal.Save(set);
        Assert.Equal((1, 0), journal.Revert(set.Id));
        Assert.Null(Reg.Get(MachineKey, "V"));
    }

    [Fact]
    public void A_modified_registry_backup_blob_is_refused()
    {
        var journal = Journal(Signer(true));
        using (var k = Reg.Create(MachineKey + @"\Child")) k.SetValue("A", 1, RegistryValueKind.DWord);
        ChangeSet set;
        using (var scope = journal.Begin("test", "t")) { scope.RegDeleteKey(MachineKey); set = scope.Commit(); }
        Assert.False(Reg.Exists(MachineKey));
        string blob = Path.Combine(_dir, "journal", "blobs", set.Entries[0].Before["blob"]!);
        File.AppendAllText(blob, " ");
        var (restored, failed) = journal.Revert(set.Id);
        Assert.Equal((0, 1), (restored, failed));
        Assert.False(Reg.Exists(MachineKey));
    }
}
