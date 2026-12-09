using System.ComponentModel;
using System.Diagnostics;
using Provenance.Common.Game;
using Provenance.Common.Game.Ashita;
using Provenance.Common.Game.ThirdParty;
using Provenance.Common.Game.Windower;
using Provenance.Common.Hook;
using Provenance.Common.Logging;
using Provenance.Common.Patcher;
using Provenance.Common.PolFormat;
using Provenance.Common.Progress;
using Provenance.Common.Settings;
using Provenance.Common.Social;
using Serilog;

namespace Provenance.Common.Login;

internal delegate IDisposable? HoldViewerFiles(string viewerDir, out string? problem);

public sealed partial class PolSession : IDisposable
{
    private readonly ISettingsService _settings;
    private readonly Watcher _watcher;
    private readonly OurPol _pol;
    private readonly SnapshotWatcher _snapshots;
    private readonly object _gate = new();
    private HookLog? _hookLog;
    private int? _viewerLanguage;
    public int? ViewerLanguage => _viewerLanguage;
    private bool _played;   // the held pol.exe is the game now, never kill it
    private ProcessStamp? _polStamp;
    private Process? _polProc;

    public PolSession(ISettingsService settings) : this(settings, new LaunchCredentials()) { }

    internal PolSession(ISettingsService settings, LaunchCredentials credentials, Watcher? watcher = null, Prestarter.Seams? prestart = null,
                        WindowerSetup? windowerSetup = null, OurPol? pol = null)
    {
        _settings = settings;
        Credentials = credentials;
        _watcher = watcher ?? new Watcher(settings);
        _pol = pol ?? new OurPol();
        Prestarter = new Prestarter(settings, _watcher, _pol, () => Pid is not null, _gate, prestart);
        UpdateViewer = (dir, progress, freeFiles, ct, afterQueued) => PolUpdates.UpdateViewer(dir, _settings.RegionOrDefault, progress, freeFiles, ct, afterQueued);
        Windower = new WindowerStart(settings, _watcher, windowerSetup);
        _snapshots = new SnapshotWatcher(() => Pid, snap => SnapshotUpdated?.Invoke(snap));
        Records = new SessionRecords(_pol);
    }

    private int? _pid;

    public int? Pid
    {
        get => _pid;
        internal set
        {
            if (_pid == value) return;
            _pid = value;
            if (value is { } pid) Watch(pid);
            PidChanged?.Invoke();
        }
    }

    public event Action? PidChanged;

    private sealed class Watched(IDisposable? hookLog)
    {
        public IDisposable? HookLog { get; } = hookLog;
        public DateTime? PlayedAt { get; set; }
    }

    private readonly Dictionary<int, Watched> _games = new();

    private void Watch(int pid)
    {
        lock (_games)
        {
            if (_games.Remove(pid, out var before)) before.HookLog?.Dispose();
            _games[pid] = new Watched(HookFiles.Dir is { } dir ? HookLogRelay.Follow(dir, pid, StillRunning(pid), TimeSpan.FromSeconds(2)) : null);
        }
    }

    private static Func<bool> StillRunning(int pid) =>
        ProcessStamp.Of(pid) is { } stamp ? stamp.MightBeRunning : () => ProcessStamp.PidRunning(pid);

    private void LogGameEnd(int pid, int? code)
    {
        Watched? game;
        lock (_games)
            if (!_games.Remove(pid, out game)) return;
        game.HookLog?.Dispose();
        // Provenance can close with the game, before the follower's next look
        if (HookFiles.Dir is { } dir) HookLogRelay.RelayNew(dir, pid);
        GameExit.Log(pid, code, game.PlayedAt is { } at ? DateTime.UtcNow - at : null);
    }

    public SessionRecords Records { get; }

    public LaunchCredentials Credentials { get; }

    public Prestarter Prestarter { get; }

    internal Func<string, IProgress<PatchProgress>?, Action, CancellationToken, Action<bool>?, PatchResult> UpdateViewer { get; init; }
    internal HoldViewerFiles HoldViewer { get; init; } = SignedBuilds.Hold;
    internal Action<string, CancellationToken> FindBuild { get; init; } = SignedBuilds.FetchIfUnknown;
    internal Action ScreenSaverBack { get; init; } = ScreenSaver.PutBack;
    internal Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;
    // the hook only logs when the login moves on, so this is how long one step can stay quiet
    internal TimeSpan StallLimit { get; init; } = TimeSpan.FromSeconds(260);
    internal WindowerStart Windower { get; }
    internal ThirdPartyHookTracker HookTracker { get; } = new();
    // the hook only looks for the stop file every 150ms, then gives writes under way 5s before it logs out
    internal static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);

    public event Action<PolSocialSnapshot>? SnapshotUpdated;

    public event Action<string>? SessionEnded;

    public int? LastRefusalReason { get; internal set; }

    public ThirdPartyHook Platform => _settings.Current.ThirdPartyHookPlatform;

    internal ThirdPartyHook PlatformFor(SessionOptions options) => options.Plain ? ThirdPartyHook.None : options.Platform ?? Platform;

    private (ThirdPartyHook Platform, string? HookProfile)? _launched;

    public ThirdPartyHook SessionPlatform => _launched?.Platform ?? Platform;

    public string? SessionHookProfile => _launched?.HookProfile;

    internal void NoteLaunch(SessionOptions options) =>
        _launched = options.Platform is null && options.ThirdPartyHookProfile is null ? null : (PlatformFor(options), options.ThirdPartyHookProfile);

    public async Task<int> ConnectAsync(LoginRequest request, CancellationToken ct = default)
    {
        // no gate here, StopHold can hold it for seconds and this is the UI thread
        if (Volatile.Read(ref _played))
            throw Shown.Mark(new InvalidOperationException("Provenance is still finishing your last game. Close Provenance and open it again, then log in."));
        LastRefusalReason = null;
        NameCharacter(request.Options?.CharacterOverride, request.Options?.WorldOverride);
        var options = ForLaunch(request.Options, request.ProfileId);
        AccountProfiles.SayStart(_settings.Current, AccountProfiles.Find(_settings.Current, request.ProfileId), PlatformFor(options),
                                 request.Options?.ThirdPartyHookProfile, options.ThirdPartyHookProfile);
        NoteLaunch(options);
        var launch = request with { Options = options };
        int rc = LoginCodes.LauncherFailed;
        try
        {
            rc = await Task.Run(() => ConnectCore(launch, ct), ct);
            return rc;
        }
        finally { if (rc != 0) Records.ReleaseClaim(); }
    }

    private (string? Name, string? World) _named;

    // kept from the login, since Play works its lobby choices out afresh
    internal void NameCharacter(string? name, string? world) => _named = (name, world);

    internal SessionOptions ForLaunch(SessionOptions? options, string? profileId = null)
    {
        var s = _settings.Current;
        var account = AccountProfiles.Find(s, profileId);
        var launch = options ?? new SessionOptions(false, null);
        if (launch.ThirdPartyHookProfile is null && AccountProfiles.Usable(s, account, PlatformFor(launch)) is { } own)
            launch = launch with { ThirdPartyHookProfile = own };
        return AutoLogin.Apply(launch with
        {
            CharacterOverride = _named.Name,
            WorldOverride = _named.World,
            SkipMovie = SkipMovie,
            WindowerLists = WindowerLauncher.Snapshot(s.WindowerAddonLists),
            WindowerShared = s.WindowerSharedExtras?.Copy(),
        }, account, s);
    }

    private int ConnectCore(LoginRequest request, CancellationToken ct)
    {
        _hookLog = null;
        _viewerLanguage = null;
        _played = false;
        PlaySwitch.NewLogin();
        var ahead = TakeAhead(request.ProfileId, request.Options);
        if (request.Pol.Password.Length > HookExitText.MaxPolPasswordLength)
        {
            ahead?.Abandon();
            request.Progress?.Report(LaunchProgress.Failed(HookExitText.PolPasswordTooLongText));
            return LoginCodes.DetailsUnreadable;
        }
        if (ahead is not null) return FinishAhead(ahead, request, ct);
        using var stage = new LoginStage();
        return Prepare(request, ct, stage) ?? Finish(request, ct, stage);
    }

    private sealed class LoginStage : IDisposable
    {
        internal EarlyLogin? Early;
        internal IDisposable? ViewerHold;
        internal string ViewerDir = "", PolExe = "", LauncherExe = "";

        public void Dispose()
        {
            ViewerHold?.Dispose();
            Early?.Drop();
            Early?.End();
        }
    }

    private int? Prepare(LoginRequest request, CancellationToken ct, LoginStage stage, bool ahead = false)
    {
        var progress = request.Progress;
        int Fail(string text, int code = LoginCodes.LauncherFailed)
        {
            stage.Early?.Drop();
            stage.Early?.End();
            progress?.Report(LaunchProgress.Failed(text));
            return code;
        }
        var region = _settings.DetectedRegion;
        if (!PolPaths.Supported(region))
            return Fail(region is null
                ? "PlayOnline isn't installed." : $"Provenance doesn't support the {PolPaths.VersionName(region.Value)} version of PlayOnline yet.");
        var (viewerDir, polExe, launcherExe) = _watcher.FindFiles();
        if (polExe is null)
            return Fail("Some of the files needed to start PlayOnline are missing. Check FINAL FANTASY XI is installed, and if it is, reinstall Provenance.");
        if (Credentials.KeyForLogIn() is { } keyProblem) return Fail(keyProblem);
        var launch = stage.Early = new EarlyLogin(this, request, viewerDir!, polExe, launcherExe, ct, ahead);
        stage.ViewerDir = viewerDir!;
        stage.PolExe = polExe;
        stage.LauncherExe = launcherExe;
        launch.BeforeLock();
        // the viewer checks for its own update on every connect and always says yes
        try
        {
            UpdateViewer(viewerDir!, new InlineProgress<PatchProgress>(
                p => progress?.Report(LaunchProgress.Updating("Starting", p, 0.02, LaunchProgress.LogInUpdateEnd))),
                () => { launch.End(); Prestarter.FreeViewerFiles(); }, ct, launch.OnLocked);
        }
        catch (OperationCanceledException)
        {
            progress?.Report(LaunchProgress.Cancelled(launch.End()));
            return LoginCodes.Cancelled;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PlayOnline Viewer update failed");
            return Fail(ErrorText.Of(ex, "The PlayOnline Viewer couldn't be updated. Try logging in again in a moment."),
                        IsOffline(ex) ? LoginCodes.Offline : LoginCodes.LauncherFailed);
        }
        if (launch.Failed is { } startFailed) return Fail(startFailed);
        launch.Release(withLine: launch.Active);
        return null;
    }

    private int Finish(LoginRequest request, CancellationToken ct, LoginStage stage)
    {
        var progress = request.Progress;
        var launch = stage.Early!;
        int Fail(string text, int code = LoginCodes.LauncherFailed)
        {
            launch.Drop();
            launch.End();
            progress?.Report(LaunchProgress.Failed(text));
            return code;
        }
        int Cancelled()
        {
            progress?.Report(LaunchProgress.Cancelled(launch.End()));
            return LoginCodes.Cancelled;
        }
        if (request.Options.Lean && request.BeforePol is { } stillLean && !stillLean())
            request = request with { Options = request.Options with { Lean = false } };
        if (ct.IsCancellationRequested) return Cancelled();
        // the hook patches fixed offsets in pol.exe and polcore.dll, so both stay locked until the login ends
        stage.ViewerHold = HoldForLogin(stage.ViewerDir, launch, ct, out var buildProblem);
        if (ct.IsCancellationRequested) return Cancelled();
        if (buildProblem != null)
        {
            Log.Warning("PlayOnline Viewer build not supported: {Problem}", buildProblem);
            return Fail(buildProblem);
        }
        string launchId;
        lock (_gate) launchId = launch.Active ? launch.LaunchId! : Credentials.NewLaunchId();
        var keys = new List<string>();
        try
        {
            return ConnectHeld(request, stage.PolExe, stage.LauncherExe, launchId, keys, launch, ct);
        }
        finally
        {
            Credentials.CleanupOneShots(keys);
        }
    }

    private IDisposable? HoldForLogin(string viewerDir, EarlyLogin early, CancellationToken ct, out string? problem)
    {
        if (early.Active)
        {
            var held = HoldViewer(viewerDir, out problem);
            if (problem is null) return held;
            held?.Dispose();
            early.End();
        }
        _watcher.BeforeStart(viewerDir, "before the login");
        return HoldBuild(viewerDir, ct, out problem);
    }

    private IDisposable? HoldBuild(string viewerDir, CancellationToken ct, out string? problem)
    {
        var held = HoldViewer(viewerDir, out problem);
        if (problem is null) return held;
        held?.Dispose();
        FindBuild(viewerDir, ct);
        if (ct.IsCancellationRequested) return null;
        _watcher.ApplyLargeAddressAware(viewerDir, "before the login");
        return HoldViewer(viewerDir, out problem);
    }

    private int ConnectHeld(LoginRequest request, string polExe, string launcherExe, string launchId, List<string> keys, EarlyLogin early,
                            CancellationToken ct)
    {
        var progress = request.Progress;
        var psi = BuildEnvironment(request, polExe, launcherExe, keys);
        if (ct.IsCancellationRequested) return Stopped(progress, early.End());
        progress?.Report(new LaunchProgress("Starting", "Starting PlayOnline...", 0.02));
        int? started;
        if (early.Active) started = early.Take(psi, ct);
        else
        {
            Windower.Forget();
            started = StartPol(request, psi, polExe, launchId, early.Answers, ct);
        }
        if (started is not { } pid)
            return ct.IsCancellationRequested ? LoginCodes.Cancelled : LoginCodes.LauncherFailed;
        AdoptPid(pid, request.ProfileId);
        progress?.Report(new LaunchProgress("Starting", "Starting PlayOnline...", 0.04));
        HookFiles.ClearFor(pid);
        Credentials.DropChatPassword();
        HookFiles.Delete(pid, HookContract.Files.Stop);
        HookFiles.Delete(pid, HookContract.Files.Ended);
        return WaitForLogin(request, pid, ct);
    }

    private static int Stopped(IProgress<LaunchProgress>? progress, bool polClosed = false)
    {
        progress?.Report(LaunchProgress.Cancelled(polClosed));
        return LoginCodes.Cancelled;
    }

    private ProcessStartInfo BuildEnvironment(LoginRequest request, string polExe, string launcherExe, List<string> keys)
    {
        var targets = Credentials.TargetsFor(request, keys);
        var psi = Watcher.LauncherStart(launcherExe, polExe);
        HookEnvironment.SetLogin(psi.Environment, targets, request.Options);
        return psi;
    }

    private int? StartPol(LoginRequest request, ProcessStartInfo psi, string polExe, string launchId, WindowerUpdateAnswers answers, CancellationToken ct)
    {
        var progress = request.Progress;
        var options = request.Options;
        var platform = PlatformFor(options);
        if (platform == ThirdPartyHook.Ashita)
        {
            return AshitaLauncher.StartViaAshita(_settings, _watcher, psi, polExe, launchId, options.ThirdPartyHookProfile,
                                                 progress, ct, hookStarted: HookTracker.Track, leaveOut: options.AshitaLeaveOut,
                                                 skipMovie: options.SkipMovie, fromMultiAccount: options.FromMultiAccount);
        }
        if (platform == ThirdPartyHook.Windower)
            return Windower.Start(psi, polExe, launchId, options, progress, ct, answers);
        if (Prestarter.TakePrestarted(psi, ct) is { } pre) return pre;
        if (ct.IsCancellationRequested)
        {
            progress?.Report(LaunchProgress.Cancelled());
            return null;
        }
        return _watcher.Start(psi, progress, ct, Watcher.Limit, Watcher.PolDidNotStart);
    }

    internal void AdoptPid(int pid, string? profileId)
    {
        lock (_gate)
        {
            Pid = pid;
            _polProc?.Dispose();
            try { _polProc = Process.GetProcessById(pid); _ = _polProc.Handle; _polStamp = ProcessStamp.Of(pid); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { _polProc = null; _polStamp = null; }
        }
        SaveSession(profileId);
        Log.Information("Hold session: pol.exe pid {Pid}", pid);
    }

    private int WaitForLogin(LoginRequest request, int pid, CancellationToken ct)
    {
        var progress = request.Progress;
        int Fail(int code, string detail)
        {
            if (code == LoginCodes.DetailsUnreadable) Credentials.DropKey();
            progress?.Report(LaunchProgress.Failed(detail));
            return code;
        }
        var logPath = HookFiles.PathFor(pid, HookContract.Files.Log);
        var hookLog = _hookLog = HookLog.OfThisRun(logPath);
        using var wake = HookWake.Of(logPath, SocialSnapshotFiles.PathForPid(pid));
        var progressOf = new HookProgress(request.Options.Lean);
        var lastActivity = DateTime.UtcNow;
        string? handleProblem = null;
        int? Ending(HookEvent? e)
        {
            if (e is ViewerStarted { Language: { } lang }) _viewerLanguage = lang;
            if (e is AuthRefused refused) LastRefusalReason = refused.Reason;
            return HookExitText.LoginEnd(e, _settings.RegionOrDefault, _viewerLanguage) is var (code, text) ? Fail(code, text) : null;
        }
        while (!ct.IsCancellationRequested)
        {
            foreach (var line in hookLog.ReadNewLines())
            {
                lastActivity = DateTime.UtcNow;
                var e = HookLog.Parse(line);
                if (progressOf.Step(e) is { } step) progress?.Report(step);
                if (Ending(e) is { } result) return result;
                if (e is HandleRefused) { handleProblem = HookExitText.HandleTryAnotherText; continue; }
                if (e is not HandleWanted) continue;
                progress?.Report(new LaunchProgress("PlayOnline handle", "This account needs a PlayOnline handle."));
                var name = request.AskHandleName?.Invoke(handleProblem);
                handleProblem = null;
                Credentials.SaveHandle(name);
                lastActivity = DateTime.UtcNow;
            }
            if (ct.IsCancellationRequested) break;
            var timer = new StepTimer("First friends and messages load in");
            if (SocialSnapshotFiles.TryRead(pid) is { } snap)
            {
                timer.Lap("read");
                var stored = SocialSnapshotFiles.TryReadStore(pid);
                timer.Lap("store read");
                SnapshotUpdated?.Invoke(snap with { Stored = stored });
                timer.Lap("handed to the window");
                _snapshots.Start(pid);
                timer.Lap("watcher start");
                SaveSession(request.ProfileId);
                timer.Lap("session saved");
                progress?.Report(new LaunchProgress("Connected", "You're logged in.", 1.0));
                return 0;
            }
            if (!ProcessStamp.PidRunning(pid))
            {
                foreach (var line in hookLog.ReadRemainingLines())
                    if (Ending(HookLog.Parse(line)) is { } result) return result;
                int? exit = null;
                try { if (_polProc is { HasExited: true } ended) exit = ended.ExitCode; }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                ScreenSaver.PutBack();
                LogEarlyExit(pid, exit, logPath);
                var (endedCode, endedText) = HookExitText.EndedBeforeLogIn(exit);
                return Fail(endedCode, endedText);
            }
            if (DateTime.UtcNow - lastActivity > StallLimit)
                return Fail(LoginCodes.Stalled, HookExitText.StalledText);
            wake.Wait(TimeSpan.FromMilliseconds(250), ct);
        }
        return Stopped(progress, polClosed: true);
    }

    private static void LogEarlyExit(int pid, int? exit, string hookLog)
    {
        Log.Warning("pol.exe {Pid} ended before the login finished, exit code {Exit}", pid, exit is { } e ? $"0x{e:X8}" : "unknown");
        try
        {
            var crashes = HookLog.EventsOfThisRun(hookLog).OfType<Crashed>();
            foreach (var crash in crashes.Take(16)) Log.Warning("pol_hook: {Line}", crash.Line.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void SaveSession(string? profileId)
    {
        if (Pid is not { } || _polStamp is not { } stamp) return;
        Records.Save(stamp, profileId);
    }

    public void Poll()
    {
        if (Pid is not { } pid) return;
        if (_played || ProcessStamp.PidRunning(pid))
        {
            if (!_snapshots.Watching) ThreadPool.QueueUserWorkItem(_ => _snapshots.Read());
            return;
        }
        if (!Monitor.TryEnter(_gate)) return;   // StopHold has it, so skip this tick rather than block the UI thread
        int? exit;
        try
        {
            if (Pid != pid) return;
            exit = ForgetEndedPol(pid);
        }
        finally { Monitor.Exit(_gate); }
        ForgetEndedSession();
        SessionEnded?.Invoke(LostSessionText(pid) ?? HookExitText.SessionClosedText(exit));
    }

    private int? ForgetEndedPol(int pid)
    {
        int? exit = null;
        try { if (_polProc is { HasExited: true } gone && gone.Id == pid) exit = gone.ExitCode; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        Log.Warning("Held PlayOnline session (pid {Pid}) ended on its own (exit code {Exit})", pid, exit);
        ScreenSaver.PutBack();
        HookFiles.ClearFor(pid);
        Credentials.DropChatPassword();
        Pid = null;
        _polStamp = null;
        return exit;
    }

    private void ForgetEndedSession()
    {
        _snapshots.Stop();
        Records.Clear();
        var hook = HookTracker.Take();
        Task.Run(() => ThirdPartyHookTracker.End(hook));
    }

    public Task<GoFullResult> GoFullAsync(CancellationToken ct) => Task.Run(() => GoFull(ct));

    private GoFullResult GoFull(CancellationToken ct)
    {
        if (Pid is not { } pid || !SocialRequests.GoFull(pid))
        {
            StopHold();
            return new(LoginCodes.Unfinished, HookExitText.UnfinishedText);
        }
        var hookLog = LogOf(pid);
        var watch = new HookJobWatch();
        watch.Begin(HookLimits.GoFull, Now());
        (int Code, string Text)? ended = null;
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                StopHold();
                return new(LoginCodes.Cancelled, null);
            }
            bool alive = ProcessStamp.PidRunning(pid);
            foreach (var line in alive ? hookLog.ReadNewLines() : hookLog.ReadRemainingLines())
                ended ??= HookExitText.LoginEnd(HookLog.Parse(line), _settings.RegionOrDefault, _viewerLanguage);
            if (!alive)
            {
                int? exit;
                lock (_gate) exit = Pid == pid ? ForgetEndedPol(pid) : null;
                ForgetEndedSession();
                var (code, text) = ended ?? HookExitText.EndedBeforeLogIn(exit);
                return new(code, text);
            }
            if (ended is null && SocialSnapshotFiles.TryRead(pid) is { Lean: false, StatusBusy: false } snap)
                return new(0, null, snap with { Stored = SocialSnapshotFiles.TryReadStore(pid) });
            if (watch.Reached(Now()))
            {
                StopHold();
                return new(LoginCodes.Stalled, HookExitText.StalledText);
            }
            Thread.Sleep(150);
        }
    }

    private string? LostSessionText(int pid)
    {
        string? why = null;
        var ended = HookFiles.PathFor(pid, HookContract.Files.Ended);
        try
        {
            if (File.Exists(ended) && int.TryParse(File.ReadAllText(ended).Trim(), out var reason))
                why = PolAccountNotices.SessionLost(reason, _settings.RegionOrDefault);
            File.Delete(ended);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return why;
    }

    // the game's up, and with a hook that keeps the friends list going it writes snapshots again
    public void WatchGame()
    {
        if (Volatile.Read(ref _played) && Pid is { } pid) _snapshots.Start(pid);
    }

    public void SignalPlay()
    {
        if (Credentials.LaunchId is null) return;
        if (Pid is { } pid)
            try { LogOf(pid).ReadNewLines(); } catch (Exception ex) { Log.Warning(ex, "Could not read the hook log before Play"); }
        Windower.PutValuesBack(SkipMovie);
        if (Pid is { } game) WriteLobbyFile(game);
        Credentials.SavePlay();
        if (Pid is { } playing) NudgeHold(playing);
        _played = true;
        if (Pid is { } started)
            lock (_games)
                if (_games.TryGetValue(started, out var watched)) watched.PlayedAt = DateTime.UtcNow;
        _snapshots.Stop();
        if (Pid is not null) Records.MarkPlayed();
    }

    // read by the hook as it takes Play, so what's chosen in Settings after the login still counts
    private void WriteLobbyFile(int pid)
    {
        try
        {
            HookFiles.Transient(HookFiles.PathFor(pid, HookContract.Files.Lobby),
                                HookEnvironment.LobbyFile(ForLaunch(null, Records.Profile) with { Restart = RestartsOnDrop() }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Warning(e, "Could not write the lobby choices for Play, the ones from the login are used");
        }
    }

    private static void NudgeHold(int pid)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(string.Format(System.Globalization.CultureInfo.InvariantCulture, HookContract.Files.PlayEvent, pid), out var hold))
                using (hold) hold.Set();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or ArgumentException)
        {
            Log.Debug(e, "Couldn't nudge the hold for Play, it'll find it on its own beat");
        }
    }

    public void StopHold()
    {
        _snapshots.Stop();
        // the gate serialises this with ConnectCore's pid hand-over, so a slow stop can't clear a new session's pid
        lock (_gate)
        {
            if (_played) return;
            Records.Clear();
            if (Pid is { } pid)
            {
                var stamp = _polStamp;
                HookFiles.TryRequestStop(pid);
                if (stamp is { } game && _pol.End(game, (int)StopGrace.TotalMilliseconds, afterMs: 2000))
                    Log.Warning("pol.exe {Pid} hadn't logged out {Seconds}s after its stop file, so it was ended", pid,
                                (int)StopGrace.TotalSeconds);
                HookFiles.ClearFor(pid);
                Credentials.DropChatPassword();
                Log.Information("Stopped held PlayOnline session (pid {Pid})", pid);
                Pid = null;
                _polStamp = null;
            }
            HookTracker.EndNow();
        }
    }

    public void Dispose()
    {
        lock (_games)
        {
            foreach (var game in _games.Values) game.HookLog?.Dispose();
            _games.Clear();
        }
        Prestarter.Close();
        CloseAhead();
        PutMovieBack();
        Credentials.StopSweeps();
        try
        {
            try { Prestarter.StopPrestart(); }
            finally { StopHold(); }
        }
        finally { Credentials.DeleteLaunches(); }
    }

    public void GameExited()
    {
        _snapshots.Stop();
        PutMovieBack();
        ScreenSaver.PutBack();
        lock (_gate)
        {
            if (!_played) return;
            Pid = null;
            _polStamp = null;
            _played = false;
        }
        Records.Clear();
        HookTracker.Forget();
    }

    public void ReleasePlayedSession()
    {
        lock (_gate)
        {
            if (!_played) return;
            _snapshots.Stop();
            Log.Information("Let go of the played session (pid {Pid}); the game keeps running", Pid);
            Pid = null;
            _polStamp = null;
            Credentials.ForgetLaunch();
            _played = false;
            Records.Forget();
            if (_polProc is { } game)
                game.WaitForExitAsync().ContinueWith(_ => { LogLetGoEnd(game); game.Dispose(); ScreenSaverBack(); }, TaskScheduler.Default);
            _polProc = null;
            HookTracker.Forget();
        }
    }

    private void LogLetGoEnd(Process game)
    {
        try { LogGameEnd(game.Id, game.ExitCode); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
    }

    public Task<string?> WaitForPlayAnswerAsync(TimeSpan timeout) => Task.Run(() =>
    {
        if (Pid is not { } pid)
        {
            EndUnstartedPlay();
            return HookExitText.PlaySessionClosedText;
        }
        var hookLog = LogOf(pid);
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            bool alive = ProcessStamp.PidRunning(pid);
            foreach (var line in alive ? hookLog.ReadNewLines() : hookLog.ReadRemainingLines())
            {
                switch (HookLog.Parse(line))
                {
                    case PlayStarted:
                        WatchForDrop(pid);
                        return null;
                    case PlayUnreadable:
                        Log.Error("The hook could not read the Play entry (pol.exe {Pid}): the game did not start; ending the session", pid);
                        Credentials.DropKey();
                        EndUnstartedPlay();
                        return HookExitText.PlayUnreadableText;
                    case PlayRefused:
                        Log.Warning("The hook refused Play (pol.exe {Pid}): {Line}; the game did not start, ending the session", pid, line.Trim());
                        EndUnstartedPlay();
                        return HookExitText.PlayRefusedText;
                }
            }
            if (!alive)
            {
                Log.Warning("pol.exe {Pid} ended before the game started, the PlayOnline session was lost", pid);
                var why = LostSessionText(pid) ?? HookExitText.PlaySessionClosedText;
                ScreenSaver.PutBack();
                EndUnstartedPlay();
                HookFiles.Delete(pid, HookContract.Files.Stop);
                return why;
            }
            if (DateTime.UtcNow >= until)
            {
                Log.Error("No answer from the hook to Play within {Seconds}s (pol.exe {Pid}): the game did not start; ending the session",
                          timeout.TotalSeconds, pid);
                EndUnstartedPlay();
                return HookExitText.PlayUnreadableText;
            }
            Thread.Sleep(150);
        }
    });

    public int QuickDrops { get; set; }

    public bool SkipMovie { get; set; }

    public void PutMovieBack() => Windower.PutMovieBack();

    internal Action<int> StartDropWatch { get; set; } = Watcher.WatchForDrop;

    internal static bool IsOffline(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is IOException or HttpRequestException or System.Net.Sockets.SocketException) return true;
        return false;
    }

    private bool RestartsOnDrop() =>
        SessionPlatform != ThirdPartyHook.None && _settings.Current.Profiles.FirstOrDefault(a => a.Id == Records.Profile) is { RestartOnDrop: true } account
        && Restart.IsId(account.Id);

    internal void WatchForDrop(int pid)
    {
        if (_settings.Current.Profiles.FirstOrDefault(a => a.Id == Records.Profile) is not { RestartOnDrop: true } account) return;
        if (!RestartsOnDrop())
        {
            Log.Information("Logging back in after a lost connection needs Windower or Ashita, so pol.exe {Pid} isn't watched for account {Account}", pid, account.Id);
            return;
        }
        try
        {
            HookFiles.Delete(pid, HookContract.Files.Dropped);
            Restart.Write(new RestartRecord(account.Id, SessionPlatform, SessionHookProfile, pid, ProcessStamp.Of(pid)?.StartUtcTicks ?? 0, QuickDrops));
            StartDropWatch(pid);
            Log.Information("pol.exe {Pid} is watched for a lost connection, to log account {Account} back in", pid, account.Id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            HookFiles.Delete(pid, HookContract.Files.Restart);
            Log.Warning(e, "Could not set up logging back in for pol.exe {Pid}", pid);
        }
    }

    private void EndUnstartedPlay()
    {
        // the Play entry goes first, a hook that wakes late checks Play before the stop file and would boot the game
        Credentials.DeletePlay();
        lock (_gate) _played = false;
        StopHold();
    }

    public async Task<int?> WaitForExitAsync()
    {
        if (Pid is not { } pid) return null;
        int? code = await ExitCodeAsync(pid).ConfigureAwait(false);
        LogGameEnd(pid, code);
        return code;
    }

    private async Task<int?> ExitCodeAsync(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        var kept = _polProc;
        try { return kept is { HasExited: true } && kept.Id == pid ? kept.ExitCode : null; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private HookLog LogOf(int pid)
    {
        var path = HookFiles.PathFor(pid, HookContract.Files.Log);
        return _hookLog is { } log && log.Path == path ? log : _hookLog = new HookLog(path);
    }
}
