using System.ComponentModel;
using System.Diagnostics;
using Provenance.Common.Game;
using Provenance.Common.Hook;
using Provenance.Common.Install;
using Provenance.Common.Patcher;
using Provenance.Common.PolFormat;
using Provenance.Common.Security;
using Provenance.Common.Settings;
using Serilog;

namespace Provenance.Common.Login;

internal sealed class Watcher
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AttachLimit = TimeSpan.FromSeconds(30);

    internal enum LaunchOutcome { Started, Failed, Refused, Cancelled }

    private readonly ISettingsService _settings;

    public Watcher(ISettingsService settings)
    {
        _settings = settings;
        FindFiles = () => LaunchFiles(_settings.RegionOrDefault);
        LargeAddressAware = (viewerDir, when) =>
            LargeAddressAwareSwitch.Apply(_settings, new LargeAddressAwareSwitch.Target(viewerDir, ViewerPolRunning, () => null, () => null), when);
    }

    internal Func<(string? ViewerDir, string? PolExe, string LauncherExe)> FindFiles { get; init; }
    internal Action<string, string> LargeAddressAware { get; init; }
    internal Func<ProcessStartInfo, Process?> StartProcess { get; init; } = Process.Start;
    internal Func<bool> ViewerPolRunning { get; init; } = PolUpdates.ViewerRunning;
    internal Func<bool> AnyPolRunningNow { get; init; } = ScreenSaver.AnyPolRunning;
    internal Func<bool?> WindowsScreenSaver { get; init; } = ScreenSaver.Read;
    internal Func<DateTime, bool> CodeIntegrityRefused { get; init; } = WatcherProcess.Refused;
    internal TimeSpan[] RefusedRetryWaits { get; init; } = [TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)];

    private static (string? ViewerDir, string? PolExe, string LauncherExe) LaunchFiles(PolRegion region)
    {
        var viewerDir = PolPaths.TryGetInstallFolder(region, GameProduct.Viewer);
        var polExe = viewerDir is null ? null : Path.Combine(viewerDir, GameProduct.Viewer.KeyFile);
        var launcherExe = Path.Combine(HookFiles.NativeDir, HookFiles.WatcherExe);
        bool found = polExe != null && File.Exists(polExe) && File.Exists(launcherExe)
                     && File.Exists(WatcherProcess.HookDllPath);
        return (viewerDir, found ? polExe : null, launcherExe);
    }

    internal static void WatchForDrop(int polPid)
    {
        var psi = new ProcessStartInfo(Path.Combine(HookFiles.NativeDir, HookFiles.WatcherExe))
        {
            WorkingDirectory = HookFiles.NativeDir, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var arg in DropWatchArguments(polPid, HookFiles.RequiredDir, Environment.ProcessPath ?? "")) psi.ArgumentList.Add(arg);
        using var started = Process.Start(psi);
    }

    internal static string[] DropWatchArguments(int polPid, string hookDir, string provenance) =>
        ["--restart", polPid.ToString(System.Globalization.CultureInfo.InvariantCulture), hookDir.TrimEnd('\\', '/'), provenance];

    internal static ProcessStartInfo LauncherStart(string launcherExe, string polExe) =>
        StartInfo(launcherExe, [polExe, WatcherProcess.HookDllPath]);

    internal static ProcessStartInfo StartInfo(string launcherExe, IEnumerable<string> arguments)
    {
        var psi = WatcherProcess.StartInfo(launcherExe);
        SetArguments(psi, arguments);
        return psi;
    }

    internal static void SetArguments(ProcessStartInfo psi, IEnumerable<string> arguments)
    {
        psi.ArgumentList.Clear();
        foreach (var a in arguments) psi.ArgumentList.Add(a);
    }

    internal void BeforeStart(string viewerDir, string when)
    {
        ApplyLargeAddressAware(viewerDir, when);
        ScreenSaver.Note(_settings, AnyPolRunningNow, WindowsScreenSaver);
    }

    internal void ApplyLargeAddressAware(string viewerDir, string when) =>
        LargeAddressAware(viewerDir, when);

    internal static WatcherRun? RunLauncher(Process launcher, TimeSpan limit)
    {
        var run = WatcherProcess.Wait(launcher, limit);
        if (run is null) EndStuckLauncher(launcher, limit);
        return run;
    }

    // Smart App Control refuses a new unsigned build till Windows' cloud check knows it, so that gets retried
    internal int? Start(ProcessStartInfo psi, IProgress<LaunchProgress>? progress, CancellationToken ct, TimeSpan limit, string failText)
    {
        var (outcome, pid, text) = Retrying(() => RunOnce(psi, ct, limit, failText), progress, ct);
        switch (outcome)
        {
            case LaunchOutcome.Started:
                return pid;
            case LaunchOutcome.Cancelled:
                progress?.Report(LaunchProgress.Cancelled());
                return null;
            default:
                progress?.Report(LaunchProgress.Failed(text));
                return null;
        }
    }

    internal (LaunchOutcome Outcome, T? Value, string Text) Retrying<T>(Func<(LaunchOutcome Outcome, T? Value, string Failure)> attempt,
                                                                      IProgress<LaunchProgress>? progress, CancellationToken ct, bool checkLog = true)
    {
        for (int number = 1; ; number++)
        {
            var attemptStart = DateTime.UtcNow;
            var (outcome, value, failure) = attempt();
            if (outcome == LaunchOutcome.Started) return (outcome, value, "");
            if (outcome == LaunchOutcome.Cancelled) return (outcome, value, "");
            bool refused = outcome == LaunchOutcome.Refused || (checkLog && CodeIntegrityRefused(attemptStart));
            if (refused && number <= RefusedRetryWaits.Length)
            {
                var wait = RefusedRetryWaits[number - 1];
                Log.Warning("Windows Code Integrity refused Provenance Watcher.exe or pol_hook.dll (attempt {Attempt}); trying again in {Wait}", number, wait);
                progress?.Report(new LaunchProgress("Starting", $"Windows is checking Provenance's files. Trying again in {wait.TotalSeconds:0} seconds...", 0.02));
                if (ct.WaitHandle.WaitOne(wait)) return (LaunchOutcome.Cancelled, default, "");
                continue;
            }
            if (refused) Log.Error("Windows Code Integrity refused Provenance Watcher.exe or pol_hook.dll {Attempts} times", number);
            return (LaunchOutcome.Failed, default, refused ? CodeIntegrity.RefusedText : failure);
        }
    }

    private const string NotPickedUp = "Provenance couldn't start logging in to PlayOnline. Try again.";

    internal (LaunchOutcome Outcome, string Failure) Attach(int pid)
    {
        var psi = StartInfo(Path.Combine(HookFiles.NativeDir, HookFiles.WatcherExe), ["--attach", pid.ToString(), WatcherProcess.HookDllPath]);
        var started = DateTime.UtcNow;
        try
        {
            using var p = StartProcess(psi) ?? throw new InvalidOperationException("Provenance Watcher did not start");
            if (WatcherProcess.Wait(p, AttachLimit) is not { } run)
            {
                try { p.Kill(); } catch { }
                return (LaunchOutcome.Failed, "Provenance couldn't start logging in to PlayOnline in time. Try again.");
            }
            if (run.ExitCode == 0 && HookLog.Attached(run.Out)) return (LaunchOutcome.Started, "");
            Log.Error("Provenance Watcher --attach {Pid} failed: {Error}", pid, run.Err.Trim());
            return CodeIntegrityRefused(started) ? (LaunchOutcome.Refused, "") : (LaunchOutcome.Failed, NotPickedUp);
        }
        catch (Win32Exception ex) when (WatcherProcess.RefusedToStart(ex))
        {
            Log.Warning(ex, "Windows refused to start Provenance Watcher.exe");
            return (LaunchOutcome.Refused, "");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Provenance Watcher --attach {Pid} did not run", pid);
            return (LaunchOutcome.Failed, NotPickedUp);
        }
    }

    // killing it half way would leave a suspended pol.exe behind
    private (LaunchOutcome Outcome, int Pid, string Failure) RunOnce(ProcessStartInfo psi, CancellationToken ct, TimeSpan limit, string failText)
    {
        try
        {
            using var launcher = StartProcess(psi) ?? throw new InvalidOperationException("Provenance Watcher did not start");
            var launcherStamp = ProcessStamp.Of(launcher.Id);
            if (RunLauncher(launcher, limit) is not { } run)
                return ct.IsCancellationRequested
                    ? (LaunchOutcome.Cancelled, 0, "")
                    : (LaunchOutcome.Failed, 0, failText);
            var startedPid = HookLog.StartedPid(run.Out);
            if (ct.IsCancellationRequested)
            {
                if (startedPid is { } stray && launcherStamp is { } started) OurPol.EndNewPol(stray, started);
                return (LaunchOutcome.Cancelled, 0, "");
            }
            var stderr = run.Err.Trim();
            if (run.ExitCode == PathNotAnsiExit)
            {
                Log.Error("Provenance Watcher can't pass the hook's path to Windower: {Error}", stderr);
                return (LaunchOutcome.Failed, 0, WindowerPathText);
            }
            if (run.ExitCode != 0 || startedPid is not { } pid)
            {
                Log.Error("Provenance Watcher exited {Code}: {Error}", run.ExitCode, stderr.Length > 0 ? stderr : "no message");
                return (LaunchOutcome.Failed, 0, failText);
            }
            return (LaunchOutcome.Started, pid, "");
        }
        catch (Win32Exception ex) when (WatcherProcess.RefusedToStart(ex))
        {
            Log.Warning(ex, "Windows refused to start Provenance Watcher.exe");
            return (LaunchOutcome.Refused, 0, "");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Hold launch failed");
            return (LaunchOutcome.Failed, 0, failText);
        }
    }

    internal const string PolDidNotStart = "PlayOnline didn't start. Try again in a moment.";
    internal const string WindowerDidNotStart = "PlayOnline didn't start with Windower. Try again in a moment.";
    // PATH_NOT_ANSI_EXIT in native/watcher.c: the hook's path has characters the system code page can't spell, short name or not
    internal const int PathNotAnsiExit = 20;
    internal const string WindowerPathText = "PlayOnline couldn't start with Windower. The path to Provenance's folder has characters this PC's language settings don't support.";

    private static void EndStuckLauncher(Process launcher, TimeSpan limit)
    {
        int id = launcher.Id;
        var stamp = ProcessStamp.Of(id);
        try { launcher.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        if (stamp is { } started)
            foreach (var child in ProcessTree.ChildrenOf(id)) OurPol.EndNewPol(child, started);
        Log.Warning("Provenance Watcher (pid {Pid}) did not exit in {Limit} and was ended", id, limit);
    }
}
