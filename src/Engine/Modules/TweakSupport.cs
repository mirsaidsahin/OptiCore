using System.Diagnostics;
using OptiCore.Engine.Core;
using OptiCore.Engine.Journal;
using OptiCore.Engine.Platform;

namespace OptiCore.Engine.Modules;

/// <summary>Detects third-party software so that tweaks for it are only listed on PCs that have it.</summary>
internal static class ThirdParty
{
    public static bool OfficePresent() =>
        Reg.Exists(@"HKLM\SOFTWARE\Microsoft\Office\16.0") || Reg.Exists(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Office\16.0")
        || Reg.Exists(@"HKLM\SOFTWARE\Microsoft\Office\ClickToRun") || Reg.Exists(@"HKCU\Software\Microsoft\Office\16.0");

    public static bool PwshPresent() =>
        File.Exists(Path.Combine(Paths.ProgramFiles, "PowerShell", "7", "pwsh.exe")) || Reg.Exists(@"HKLM\SOFTWARE\Microsoft\PowerShellCore")
        || File.Exists(Path.Combine(Paths.Local, "Microsoft", "powershell", "pwsh.exe"))
        || (Directory.Exists(Path.Combine(Paths.ProgramFiles, "PowerShell")) && Directory.EnumerateFiles(Path.Combine(Paths.ProgramFiles, "PowerShell"), "pwsh.exe", SearchOption.AllDirectories).Any());

    public static bool DotnetPresent() =>
        File.Exists(Path.Combine(Paths.ProgramFiles, "dotnet", "dotnet.exe")) || File.Exists(Path.Combine(Paths.Local, "Microsoft", "dotnet", "dotnet.exe"))
        || (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root && File.Exists(Path.Combine(root, "dotnet.exe")));
}

/// <summary>
/// Uninstalling OneDrive: the sync client is removed with its own OneDriveSetup.exe (the same file Windows ships and uses),
/// and the startup entry that installs it for newly created accounts is deleted. Every step is journaled; undoing runs the
/// same setup file again. Files are never touched: synced copies stay in the user folder, online-only files stay in the cloud.
/// </summary>
internal static class OneDriveOps
{
    private const string RunKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunSub = @"\Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "OneDriveSetup";

    private static string PerUserDir => Path.Combine(Paths.Local, "Microsoft", "OneDrive");
    private static string PerMachineDir(string programFiles) => Path.Combine(programFiles, "Microsoft OneDrive");

    public static bool Installed() =>
        File.Exists(Path.Combine(PerUserDir, "OneDrive.exe")) || File.Exists(Path.Combine(PerMachineDir(Paths.ProgramFiles), "OneDrive.exe"))
        || File.Exists(Path.Combine(PerMachineDir(Paths.ProgramFilesX86), "OneDrive.exe"));

    public static bool Present() => Installed() || SetupPath() is not null;

    private static bool PerMachine() =>
        File.Exists(Path.Combine(PerMachineDir(Paths.ProgramFiles), "OneDrive.exe")) || File.Exists(Path.Combine(PerMachineDir(Paths.ProgramFilesX86), "OneDrive.exe"));

    /// <summary>The setup file to use: the per-machine install's own setup, else the copy that ships with Windows, else the one next to a per-user install.</summary>
    public static string? SetupPath()
    {
        var candidates = new List<string>();
        if (PerMachine())
            foreach (var pf in new[] { Paths.ProgramFiles, Paths.ProgramFilesX86 })
                if (Directory.Exists(PerMachineDir(pf)))
                    try { candidates.AddRange(Directory.EnumerateFiles(PerMachineDir(pf), "OneDriveSetup.exe", SearchOption.AllDirectories)); } catch { /* unreadable */ }
        candidates.Add(Path.Combine(Paths.Windows, "SysWOW64", "OneDriveSetup.exe"));
        candidates.Add(Path.Combine(Environment.SystemDirectory, "OneDriveSetup.exe"));
        if (Directory.Exists(PerUserDir))
            try { candidates.AddRange(Directory.EnumerateFiles(PerUserDir, "OneDriveSetup.exe", SearchOption.AllDirectories).OrderByDescending(f => f)); } catch { /* unreadable */ }
        return candidates.FirstOrDefault(File.Exists);
    }

    private static bool IsPerMachineSetup(string setup) =>
        setup.StartsWith(Paths.ProgramFiles, StringComparison.OrdinalIgnoreCase) || setup.StartsWith(Paths.ProgramFilesX86, StringComparison.OrdinalIgnoreCase);

    /// <summary>Journal entries are plain JSON the user can write: only OneDriveSetup.exe from the usual places may be executed on undo.</summary>
    internal static bool IsTrustedSetup(string? setup)
    {
        if (string.IsNullOrWhiteSpace(setup)) return false;
        try
        {
            string full = Path.GetFullPath(setup);
            if (!Path.GetFileName(full).Equals("OneDriveSetup.exe", StringComparison.OrdinalIgnoreCase)) return false;
            return new[] { Paths.Windows, Paths.ProgramFiles, Paths.ProgramFilesX86, PerUserDir }.Any(root =>
                !string.IsNullOrEmpty(root) && full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public static void Remove(ChangeScope s)
    {
        string? setup = SetupPath();
        bool machine = setup is not null && IsPerMachineSetup(setup);
        var before = new Dictionary<string, string?> { ["setup"] = setup, ["args"] = machine ? "/allusers" : "" };
        var uninstall = s.Custom("onedrive.uninstall", "OneDrive", before, new() { ["removed"] = "1" }, () =>
        {
            if (setup is null) throw new FileNotFoundException(Loc.S("OneDriveSetup.exe bulunamadı.", "OneDriveSetup.exe was not found."));
            foreach (var p in Process.GetProcessesByName("OneDrive"))
            {
                try { p.Kill(); p.WaitForExit(5000); } catch { /* already gone or another session */ } finally { p.Dispose(); }
            }
            var r = Proc.Run(setup, machine ? "/uninstall /allusers" : "/uninstall", 300000);
            if (!r.Ok) throw r.ExitCode == 5 ? new UnauthorizedAccessException(r.Text) : new InvalidOperationException(r.Text.Length > 0 ? r.Text : $"exit code {r.ExitCode}");
            for (int i = 0; i < 30 && Installed(); i++) Thread.Sleep(500); // the uninstaller can return before the files are gone
            if (Installed()) throw new InvalidOperationException(Loc.S("OneDrive kaldırıcı bittikten sonra hâlâ kurulu görünüyor.", "OneDrive still looks installed after its uninstaller finished."));
        }, reversible: setup is not null);
        if (uninstall.Error is not null) return; // nothing else to do when the app is still there

        // Keep it from coming back: the current user's startup entry, and the profile template new accounts are built from.
        if (Reg.Get(RunKey, ValueName) is not null) s.RegDeleteValue(RunKey, ValueName);
        RemoveFromNewUsers(s);
    }

    private static void RemoveFromNewUsers(ChangeScope s)
    {
        if (!DefaultUserHive.Exists) return;
        var before = new Dictionary<string, string?> { ["exists"] = "?" };
        if (!s.DryRun)
        {
            try { DefaultUserHive.Edit(() => before = RegState.Read(DefaultUserHive.Mount + RunSub, ValueName, Microsoft.Win32.RegistryView.Registry64)); }
            catch (Exception e) { Log.Warn("onedrive: default user hive", e); return; }
            if (before.GetValueOrDefault("exists") != "1") return; // nothing to remove: Windows build without that entry
        }
        s.Custom("onedrive.newusers", "Default user profile: Run\\OneDriveSetup", before, new() { ["exists"] = "0" },
            () => DefaultUserHive.Edit(() =>
            {
                using var key = Reg.Open(DefaultUserHive.Mount + RunSub, true);
                key?.DeleteValue(ValueName, throwOnMissingValue: false);
            }));
    }

    /// <summary>Journal undo of the uninstall: runs the recorded setup file again.</summary>
    public static void UndoUninstall(ChangeEntry e)
    {
        string? setup = e.Before.GetValueOrDefault("setup");
        if (string.IsNullOrEmpty(setup) || !File.Exists(setup))
            throw new InvalidOperationException(Loc.S("OneDrive kurulum dosyası artık yok; OneDrive'ı onedrive.com/download adresinden yeniden kurun.", "The OneDrive setup file is gone; reinstall OneDrive from onedrive.com/download."));
        if (!IsTrustedSetup(setup)) throw new InvalidOperationException("Refusing to run " + setup);
        var r = Proc.Run(setup, e.Before.GetValueOrDefault("args") ?? "", 300000);
        if (!r.Ok) throw r.ExitCode == 5 ? new UnauthorizedAccessException(r.Text) : new InvalidOperationException(r.Text.Length > 0 ? r.Text : $"exit code {r.ExitCode}");
    }

    /// <summary>Journal undo of the new-user change: puts the startup entry back into the profile template.</summary>
    public static void UndoNewUsers(ChangeEntry e)
    {
        if (e.Before.GetValueOrDefault("exists") != "1") return;
        DefaultUserHive.Edit(() => RegState.Write(DefaultUserHive.Mount + RunSub, ValueName, e.Before, Microsoft.Win32.RegistryView.Registry64));
    }

    /// <summary>The tweak switched off again: reinstall with the setup file Windows ships (cannot be undone itself, hence no undo command).</summary>
    public static void Reinstall(ChangeScope s)
    {
        string? setup = SetupPath();
        if (setup is null || !IsTrustedSetup(setup))
        {
            var note = s.Note("onedrive.reinstall", "OneDrive", new() { ["reason"] = "setup not found" }, applied: false);
            note.Error = Loc.S("OneDriveSetup.exe bulunamadı; OneDrive'ı onedrive.com/download adresinden kurun.", "OneDriveSetup.exe was not found; install OneDrive from onedrive.com/download.");
            return;
        }
        s.Command("OneDrive setup", setup, IsPerMachineSetup(setup) ? "/allusers" : "", null, null, 300000);
    }

    /// <summary>Warns when Desktop/Documents/Pictures currently live inside the OneDrive folder (Known Folder Move).</summary>
    public static LText? KnownFolderWarning()
    {
        const string key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
        var moved = new[] { "Desktop", "Personal", "My Pictures" }.Where(n => (Reg.GetStr(key, n) ?? "").Contains("OneDrive", StringComparison.OrdinalIgnoreCase)).ToList();
        if (moved.Count == 0) return null;
        return Loc.T("Dikkat: Masaüstü/Belgeler/Resimler şu anda OneDrive klasörüne yönlendirilmiş. Kaldırınca bu klasörler aynı yeri göstermeye devam eder (dosyalar yerinde kalır) ama artık eşitlenmez. Normal konuma taşımak için önce Windows'un \"Konum\" sekmesini kullanın.",
                     "Heads up: Desktop/Documents/Pictures currently point into the OneDrive folder. After uninstalling they keep pointing there (files stay put) but no longer sync. To move them back first, use the \"Location\" tab in each folder's properties.");
    }
}
