using Provenance.Common.Game;
using Provenance.Common.Login;
using Provenance.Common.Patcher;
using Provenance.Common.Progress;
using Provenance.Common.Settings;
using Provenance.Common.Social;
using Provenance.Wpf.Services;
using Serilog;

namespace Provenance.Wpf.ViewModels.Main;

internal sealed record LeanStartLinks(
    Func<bool> GameInstalled,
    Action<SessionPhase> SetPhase,
    Action<LaunchProgress> Report,
    Action<string, string> NewProgress,
    Action EndCancellable,
    Func<string?, Action<string>?, Task> BackUpGameSettings,
    Action<string> StartSocial,
    Action<PolSocialSnapshot> ApplySnapshot,
    Func<Task> Play,
    Action ShowFull,
    Action<string> Exit,
    Action GameUp);

internal sealed record LeanEnd(int Code, string? Failure, bool Handled);

internal sealed class LeanStartViewModel(IDialogs dialogs, IWindowManager windows, ISettingsService settings, PolSession pol, UiThread ui,
                                         AccountsViewModel accounts, GameLaunch launch, MainViewModel main, LeanStartLinks links)
{
    private const string CantStart = "Can't start FINAL FANTASY XI";
    private const string NoticeTitle = "PlayOnline Notification";

    private bool _lean, _shown, _madeHandle;
    private PolSocialSnapshot? _held;
    private Func<Task>? _next;

    internal bool Wanted => accounts.StartGameImmediately && Ready;

    internal bool Ready => links.GameInstalled() && launch.GameFolders() is not null;

    internal bool Running => _lean;

    internal const string AutoLoginTip = "Tip: Hold shift whilst starting the app to disable automatic log in!";

    internal bool AtOpen { get; set; }

    internal bool TipShown { get; set; }

    internal bool Open(bool force = false)
    {
        _madeHandle = false;
        _held = null;
        _next = null;
        _lean = _shown = force ? Ready : Wanted;
        TipShown = _shown && AtOpen;
        if (!_shown) return false;
        if (main.Notice.Current is { Stays: false }) main.Notice.Take();
        windows.ShowLeanStart(main);
        return true;
    }

    internal void ShowFull()
    {
        if (!_shown) return;
        _shown = false;
        windows.CloseLeanStart();
        links.ShowFull();
    }

    internal void Finish(bool showFull = true)
    {
        _lean = false;
        if (showFull) ShowFull();
        else if (_shown)
        {
            _shown = false;
            windows.CloseLeanStart();
        }
    }

    internal bool Hold(PolSocialSnapshot snap)
    {
        if (!_lean) return false;
        _held = snap;
        accounts.LearnIdentity(snap);
        return true;
    }

    internal void HandleAsked()
    {
        if (!_lean) return;
        _madeHandle = true;
        ShowFull();
    }

    private Task PlayAsync()
    {
        if (main.Social.AccountNotice is not { } notice) return links.Play();
        dialogs.Info(NoticeTitle, notice);
        return notice == PolAccountNotices.BadPassword ? links.Play() : Task.CompletedTask;
    }

    internal async Task FollowUpAsync()
    {
        var next = _next;
        _next = null;
        if (next is not null) await next();
    }

    internal async Task<LeanEnd> AfterLogInAsync(string profileId, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new(LoginCodes.Cancelled, null, false);
        var snap = _held ?? (pol.Pid is { } pid ? SocialSnapshotFiles.TryRead(pid) : null);
        _next = Fallback(snap);
        if (_next is null && snap is { BadPassword: true }) dialogs.Info(NoticeTitle, PolAccountNotices.BadPassword);
        if (_next is null && await launch.PlaySwitchAsync(ct, fresh: true) is { PlayOn: false } off)
            _next = Told(() => dialogs.Error(CantStart, PlaySwitch.Text(off)));
        if (_next is null && !await UpdateGameAsync(ct)) return new(LoginCodes.Cancelled, null, false);
        if (_next is null)
        {
            if (await StartGameAsync(profileId) is { } end) return end;
            ct = CancellationToken.None;
        }
        links.Report(new LaunchProgress("Logged in", "Loading your friends and profile..."));
        var full = await launch.GoFullAsync(ct);
        if (full.Code != 0)
        {
            _next = null;
            return new(full.Code, full.Text, false);
        }
        _lean = false;
        links.StartSocial(profileId);
        if (full.Snapshot is { } now) links.ApplySnapshot(now);
        return new(0, null, false);
    }

    private Func<Task>? Fallback(PolSocialSnapshot? snap)
    {
        if (snap is null) return Told(() => dialogs.Error(CantStart, AccountRules.PlayGateFailure(null)!.Text));
        if (PolAccountNotices.For(snap.Notice, settings.RegionOrDefault, snap.NoticeDays) is { } notice)
            return Told(() => dialogs.Info(NoticeTitle, $"{notice.Text} ({notice.Code})"));
        if (AccountRules.PlayGateFailure(snap) is { } gate) return Told(() => dialogs.Error(CantStart, gate.Text));
        if (_madeHandle || PreLaunchLink.AnyUnlinked(snap)) return PlayAsync;
        return null;
    }

    private async Task<bool> UpdateGameAsync(CancellationToken ct)
    {
        var said = new InlineProgress<PatchProgress>(p => ui.Post(() => links.Report(new LaunchProgress("Checking", p.Text))));
        var check = await Task.Run(() => launch.CheckGame(said, ct));
        if (ct.IsCancellationRequested) return false;
        return check is null or { UpToDate: true } || await UpdateGameAsync(check, ct);
    }

    private async Task<bool> UpdateGameAsync(GameCheck check, CancellationToken ct)
    {
        links.NewProgress("Updating FINAL FANTASY XI", "Checking for FINAL FANTASY XI updates...");
        var progress = new Progress<PatchProgress>(p => links.Report(LaunchProgress.Updating("Updating", p, 0.01, 0.99)));
        var result = await launch.UpdateGameAsync(progress, ct, check);
        if (result.Cancelled || ct.IsCancellationRequested) return false;
        if (result.Done) return true;
        Log.Error(result.Error, "FINAL FANTASY XI update failed, so the login carries on in the full window");
        _next = Told(() => GameStart.TellUpdateFailed(dialogs, result.Error!));
        return true;
    }

    private static Func<Task> Told(Action tell) => () =>
    {
        tell();
        return Task.CompletedTask;
    };

    private async Task<LeanEnd?> StartGameAsync(string profileId)
    {
        links.EndCancellable();
        var notice = await launch.FinishWindowerUpdateAsync(text => links.NewProgress("Starting FINAL FANTASY XI", text));
        if (notice is not null) links.Report(LaunchProgress.Notice(notice));
        launch.WriteOptions(profileId);
        links.NewProgress("Starting FINAL FANTASY XI", "Starting FINAL FANTASY XI...");
        await links.BackUpGameSettings(null, text => links.Report(new LaunchProgress("Starting game", text)));
        if (await launch.SeAnswerAsync(CancellationToken.None) is { } se)
        {
            if (!await UpdateGameAsync(se, CancellationToken.None) || _next is not null) return null;
            links.NewProgress("Starting FINAL FANTASY XI", "Starting FINAL FANTASY XI...");
        }
        links.Report(new LaunchProgress("Starting game", "Starting FINAL FANTASY XI...", 0.5));
        var signal = launch.SignalPlay();
        if (!signal.Sent)
        {
            Log.Error(signal.Error, "Could not signal Play");
            var why = signal.KeyProblem ?? "Provenance couldn't tell PlayOnline to start the game. Try again.";
            _next = Told(() => dialogs.Error(CantStart, why, offerLogs: true));
            return null;
        }
        links.SetPhase(SessionPhase.StartingGame);
        links.SetPhase(SessionPhase.InGame);
        if (await launch.WaitForPlayAnswerAsync() is { } failed)
        {
            links.SetPhase(SessionPhase.LoggedOut);
            pol.Prestarter.Prestart();
            Finish();
            links.GameUp();
            dialogs.Error(CantStart, failed);
            return new(0, null, true);
        }
        try { if (pol.Pid is { } game) await GameWindow.BringForwardWhenUpAsync(game); }
        catch (Exception ex) { Log.Warning(ex, "Could not bring the game window to the front"); }
        pol.PutMovieBack();
        _shown = false;
        windows.CloseLeanStart();
        links.EndCancellable();
        links.GameUp();
        var exit = await pol.WaitForExitAsync();
        pol.GameExited();
        if (HookExitText.GameEndedText(exit) is not { } ended)
        {
            links.Exit("the game ended, and this copy only ever showed the small login window");
            return new(0, null, true);
        }
        Log.Error("FINAL FANTASY XI didn't start (pol.exe exit code {Code})", exit);
        links.SetPhase(SessionPhase.LoggedOut);
        _lean = false;
        links.ShowFull();
        pol.Prestarter.Prestart();
        dialogs.Error(CantStart, ended, offerLogs: true);
        return new(0, null, true);
    }
}
