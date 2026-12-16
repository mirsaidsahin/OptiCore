using System.Diagnostics;
using OptiCore.Engine;
using OptiCore.Engine.Core;
using OptiCore.Engine.Modules;
using OptiCore.Engine.Platform;

namespace OptiCore.App;

internal static class Program
{
    private const string MutexName = @"Local\OptiCore.SingleInstance";
    private const string ActivateEvent = @"Local\OptiCore.Activate";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--uninstall") || Installer.IsSetupLaunch(args))
        {
            ApplicationConfiguration.Initialize();
            bool quiet = args.Contains("--quiet");
            if (args.Contains("--uninstall")) return Installer.Uninstall(quiet) ? 0 : 1;
            if (quiet) return Installer.Install(desktop: !args.Contains("--no-desktop"), autostart: args.Contains("--autostart"), launch: false, quiet: true) ? 0 : 1;
            Application.Run(new InstallerForm());
            return 0;
        }
        Engine.Modules.UpdateService.CleanupAfterUpdate(Environment.ProcessPath);

        bool dryRun = args.Contains("--dry-run");
        bool minimized = args.Contains("--minimized");
        string? dataDir = Arg(args, "--data-dir");

        // One OptiCore per user session and data folder: a second launch just brings the first window forward.
        // A separate --data-dir (testing, a portable copy) is a separate instance.
        string suffix = dataDir is null ? "" : "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir).ToLowerInvariant())))[..12];
        using var mutex = new Mutex(true, MutexName + suffix, out bool first);
        if (!first)
        {
            // An elevated relaunch waits briefly for the previous instance to exit.
            if (!args.Contains("--relaunch") || !mutex.WaitOne(TimeSpan.FromSeconds(10)))
            {
                try { using var ev = EventWaitHandle.OpenExisting(ActivateEvent + suffix); ev.Set(); } catch { /* the other instance is closing */ }
                return 0;
            }
        }
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEvent + suffix);

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        // Crash record: written locally only (nothing is sent anywhere); the user decides whether to turn it into a report.
        var crashes = new CrashRecorder(dataDir ?? Path.Combine(Paths.Local, "OptiCore"));
        Application.ThreadException += (_, e) =>
        {
            Log.Error("ui thread exception", e.Exception);
            crashes.Record(e.Exception, "ui-exception", fatal: false); // WinForms keeps running after this one
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            Log.Error("unhandled exception", ex);
            crashes.Record(ex ?? new InvalidOperationException(e.ExceptionObject?.ToString() ?? "Unknown error"), "crash", fatal: true);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Warn("unobserved task exception", e.Exception); // log only: the app is not affected
            e.SetObserved();
        };
        crashes.BeginSession(); // a marker left over from the previous run is recorded as an unexpected exit
        AppDomain.CurrentDomain.ProcessExit += (_, _) => crashes.EndSession();

        using var engine = new OptiCoreEngine(new EngineOptions { DryRun = dryRun, DataDir = dataDir, Host = "desktop" })
        {
            AppExecutable = Environment.ProcessPath,
        };
        engine.Start();

        using var form = new MainForm(engine, args, minimized || engine.Settings.Current.StartMinimized);
        var waiter = new Thread(() =>
        {
            while (activate.WaitOne())
            {
                try { form.BeginInvoke(form.BringToFrontFromTray); } catch { return; }
            }
        }) { IsBackground = true, Name = "OptiCore.Activate" };
        waiter.Start();

        Application.Run(form);
        crashes.EndSession(); // clean exit: remove the marker before the next instance (an elevated relaunch) can start
        try { mutex.ReleaseMutex(); } catch { /* not owned */ }
        return 0;
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>Starts an elevated copy with the same arguments; the caller exits when it returns true.</summary>
    public static bool RelaunchElevated(string[] args)
    {
        var keep = args.Where(a => a is not "--relaunch" and not "--minimized").Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, string.Join(" ", keep.Append("--relaunch"))) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return false; // the user declined the UAC prompt
        }
    }
}
