using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using OptiCore.Engine.Core;
using OptiCore.Engine.Platform;

namespace OptiCore.Engine.Journal;

/// <summary>
/// The change journal is a plain JSON file the user (and therefore any program running as the user) can write.
/// If OptiCore runs elevated and reverts an entry that malware planted, it would apply that entry with admin
/// rights. Entries created by an elevated process are therefore signed (HMAC-SHA256) with a key that only
/// SYSTEM and Administrators can read, and an elevated revert of an entry that needs machine-wide rights
/// refuses anything without a valid signature.
/// </summary>
public static class JournalTrust
{
    public const string RefusedCode = "UNSIGNED_ENTRY";

    /// <summary>
    /// True when undoing the entry writes machine-wide state (HKLM and other non-user hives, services, scheduled tasks,
    /// power settings, DNS, commands, files outside the profile). Unknown kinds count as machine-wide: fail safe.
    /// </summary>
    public static bool NeedsMachineRights(ChangeEntry e) => e.Kind switch
    {
        "reg.value" => !IsUserHive(e.After.GetValueOrDefault("path") ?? PathPart(e.Target)),
        "reg.key" or "startup.uwp" => !IsUserHive(e.Target),
        "file.move" => !(UnderProfile(e.Before.GetValueOrDefault("from")) && UnderProfile(e.After.GetValueOrDefault("to"))),
        // Machine environment variables live in HKLM and every program started later inherits them: never user-level.
        "env.machine" => true,
        // OneDrive (re)installation and the new-user profile template are machine-wide as well.
        "onedrive.uninstall" or "onedrive.newusers" => true,
        _ => true, // service.start, task.enabled, power.scheme, power.value, dns.servers, command and anything unknown
    };

    private static string PathPart(string target)
    {
        int i = target.IndexOf("::", StringComparison.Ordinal);
        return i < 0 ? target : target[..i];
    }

    private static bool IsUserHive(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { return Reg.Canonical(path).StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) || Reg.Canonical(path).Equals("HKCU", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static bool UnderProfile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path);
            string profile = Path.GetFullPath(Paths.Profile).TrimEnd('\\') + "\\";
            return full.StartsWith(profile, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Unambiguous byte encoding of everything a revert depends on (null values are the same as missing ones).</summary>
    public static byte[] Canonical(ChangeEntry e)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write("OCJ1");
            w.Write(e.Kind ?? "");
            w.Write(e.Target ?? "");
            w.Write(e.Reversible);
            foreach (var map in new[] { e.Before, e.After })
            {
                var items = map.Where(kv => kv.Value is not null).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
                w.Write(items.Count);
                foreach (var (k, v) in items) { w.Write(k); w.Write(v!); }
            }
        }
        return ms.ToArray();
    }
}

/// <summary>Owns the signing key (%ProgramData%\OptiCore\journal.key) and signs / verifies journal entries.</summary>
public sealed class JournalSigner
{
    private readonly string _keyPath;
    private readonly Func<bool> _elevated;
    private readonly bool _enforceAcl;
    private readonly object _gate = new();

    public JournalSigner(string? keyPath = null, Func<bool>? isElevated = null, bool enforceAcl = true)
    {
        _keyPath = keyPath ?? Path.Combine(Paths.ProgramData, "OptiCore", "journal.key");
        _elevated = isElevated ?? (() => Elevation.IsElevated);
        _enforceAcl = enforceAcl;
    }

    public bool IsElevated => _elevated();

    /// <summary>
    /// The key, or null when this process may not use one (not elevated, or the key could not be protected).
    /// While elevated, a missing key is created, and a key or folder with a weaker ACL is replaced
    /// (which invalidates every earlier signature).
    /// </summary>
    public byte[]? GetKey()
    {
        if (!_elevated()) return null;
        lock (_gate)
        {
            try
            {
                string dir = Path.GetDirectoryName(_keyPath)!;
                if (!EnsureDirectory(dir)) return null;
                if (File.Exists(_keyPath))
                {
                    var info = new FileInfo(_keyPath);
                    if (info.Length == 32 && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && (!_enforceAcl || IsStrict(info.GetAccessControl())))
                        return File.ReadAllBytes(_keyPath);
                    File.Delete(_keyPath);
                }
                return CreateKey();
            }
            catch (Exception e)
            {
                Log.Warn("journal: signing key unavailable", e);
                return null;
            }
        }
    }

    private bool EnsureDirectory(string dir)
    {
        var di = new DirectoryInfo(dir);
        if (!_enforceAcl) { di.Create(); return true; } // tests only: a temp folder the test process owns
        if (!di.Exists) { di.Create(Strict<DirectorySecurity>()); return IsStrict(di.GetAccessControl()); }
        if (di.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        if (IsStrict(di.GetAccessControl())) return true;
        di.SetAccessControl(Strict<DirectorySecurity>());
        return IsStrict(di.GetAccessControl());
    }

    private byte[]? CreateKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var fi = new FileInfo(_keyPath);
        if (!_enforceAcl) { File.WriteAllBytes(_keyPath, key); return key; }
        using (var fs = fi.Create(FileMode.CreateNew, FileSystemRights.WriteData | FileSystemRights.ReadData | FileSystemRights.ReadAttributes | FileSystemRights.WriteAttributes | FileSystemRights.ReadPermissions | FileSystemRights.Delete,
            FileShare.None, 64, FileOptions.None, Strict<FileSecurity>()))
            fs.Write(key);
        if (!IsStrict(fi.GetAccessControl())) { try { fi.Delete(); } catch { /* best effort */ } return null; }
        return key;
    }

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>An ACL that grants full control to SYSTEM and Administrators only, with inheritance switched off.</summary>
    private static T Strict<T>() where T : FileSystemSecurity, new()
    {
        var sec = new T();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        bool dir = typeof(T) == typeof(DirectorySecurity);
        var inherit = dir ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        foreach (var sid in new[] { SystemSid, Admins })
            sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        return sec;
    }

    /// <summary>Strict means: protected from inheritance, owned by SYSTEM/Administrators, and no allow rule for anyone else.</summary>
    internal bool IsStrict(FileSystemSecurity sec)
    {
        if (!_enforceAcl) return true;
        try
        {
            if (!sec.AreAccessRulesProtected) return false;
            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || (!owner.Equals(SystemSid) && !owner.Equals(Admins))) return false;
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow) continue;
                var id = (SecurityIdentifier)r.IdentityReference;
                if (!id.Equals(SystemSid) && !id.Equals(Admins)) return false;
            }
            return true;
        }
        catch { return false; }
    }

    public string? Sign(ChangeEntry e) => Sign(e, GetKey());

    public static string? Sign(ChangeEntry e, byte[]? key) =>
        key is null ? null : Convert.ToBase64String(HMACSHA256.HashData(key, JournalTrust.Canonical(e)));

    public bool Verify(ChangeEntry e) => Verify(e, GetKey());

    public static bool Verify(ChangeEntry e, byte[]? key)
    {
        if (key is null || string.IsNullOrEmpty(e.Sig)) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(e.Sig), HMACSHA256.HashData(key, JournalTrust.Canonical(e))); }
        catch (FormatException) { return false; }
    }

    /// <summary>
    /// Whether an elevated revert of this entry must be refused: it needs machine-wide rights and carries no valid signature.
    /// Always false when the process is not elevated.
    /// </summary>
    public bool Refuses(ChangeEntry e, byte[]? key) =>
        _elevated() && JournalTrust.NeedsMachineRights(e) && !Verify(e, key);
}
