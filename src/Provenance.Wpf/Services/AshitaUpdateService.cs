using System.IO;
using Provenance.Common.Game.Ashita;
using Provenance.Common.Game.ThirdParty;
using Provenance.Common.Settings;
using Serilog;

namespace Provenance.Wpf.Services;

public sealed class AshitaUpdateService(ISettingsService settings, IDialogs dialogs, Func<bool> busy, Func<bool> otherCopies,
                                        AshitaGitHub gitHub, AshitaUpdater updater, Action<Action>? onUi = null)
{
    private sealed record Found(AshitaFailure Failure, DateTimeOffset? RetryAt, AshitaTree? Tree, AshitaChanges? Changes);

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public event Action? TurnedOff;

    public Task ApplyStagedAtStartAsync(CancellationToken ct) => Alone(() => ApplyStagedAsync(ct), ct);

    public Task StartupCheckAsync(CancellationToken ct) => Alone(() => StartCheckAsync(ct), ct);

    public Task CheckNowAsync(string dir, CancellationToken ct) => Alone(() => CheckAsync(dir, ct), ct);

    private async Task Alone(Func<Task> run, CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        try { await run(); }
        finally { _oneAtATime.Release(); }
    }

    private async Task ApplyStagedAsync(CancellationToken ct)
    {
        using var hold = updater.TryHold();
        if (hold is null) return;
        updater.Recover();
        if (updater.Staged() is not { } stage) return;
        var dir = settings.Current.AshitaPath;
        if (!SameFolder(stage.AshitaDir, dir) || !AshitaInstall.IsFolder(dir))
        {
            Log.Information("Ashita update couldn't go in: {Result}", "the Ashita folder changed");
            updater.DropStaged();
            return;
        }
        var (etag, cached) = updater.LoadCache();
        var check = await gitHub.TreeAsync(etag, cached, ct);
        if ((check.Tree ?? cached)?.Sha is not { } wanted) return;
        if (wanted != stage.TreeSha)
        {
            Log.Information("Ashita update couldn't go in: {Result}", "Ashita's had a newer update since");
            updater.DropStaged();
            return;
        }
        var result = ApplyUnlessBusy();
        if (result == AshitaApply.Applied) Log.Information("Ashita updated ({Files:l})", Files(stage.Files.Count));
        else Log.Information("Ashita update couldn't go in: {Result}", result);
    }

    private async Task StartCheckAsync(CancellationToken ct)
    {
        var now = settings.Current;
        if (!now.AshitaUpdateCheck || now.ThirdPartyHookPlatform != ThirdPartyHook.Ashita || !AshitaInstall.IsFolder(now.AshitaPath)) return;
        if (IsGitCopy(now.AshitaPath) || otherCopies() || updater.Staged() is not null) return;
        if (!updater.SafeToStart())
        {
            Log.Information("Ashita update couldn't go in: {Result}", AshitaApply.Unfinished);
            return;
        }

        var found = await FindAsync(now.AshitaPath, ct);
        if (found.Failure != AshitaFailure.None)
        {
            var told = found.Failure.ToString();
            if (settings.Current.AshitaUpdateFailureTold == told) return;
            Save(s => s.AshitaUpdateFailureTold = told);
            if (Ask(AshitaUpdateText.For(found.Failure, found.RetryAt, atStart: true), offerUpdate: false, offerTurnOff: true) == AshitaUpdateAnswer.TurnOff) TurnOff();
            return;
        }
        if (settings.Current.AshitaUpdateFailureTold.Length > 0) Save(s => s.AshitaUpdateFailureTold = "");
        if (found.Changes is not { Any: true } changes) return;

        var answer = Ask(AshitaUpdateText.Offer, offerUpdate: true, offerTurnOff: true);
        if (answer == AshitaUpdateAnswer.TurnOff) TurnOff();
        else if (answer == AshitaUpdateAnswer.Update) await UpdateAsync(now.AshitaPath, found.Tree!, changes, ct);
    }

    private async Task CheckAsync(string dir, CancellationToken ct)
    {
        if (!AshitaInstall.IsFolder(dir)) return;
        if (IsGitCopy(dir))
        {
            Tell(AshitaUpdateText.GitCopy);
            return;
        }
        if (!updater.SafeToStart())
        {
            Tell(AshitaUpdateText.Unfinished);
            return;
        }
        var found = await FindAsync(dir, ct);
        if (found.Failure != AshitaFailure.None)
        {
            Tell(AshitaUpdateText.For(found.Failure, found.RetryAt, atStart: false));
            return;
        }
        if (settings.Current.AshitaUpdateFailureTold.Length > 0) Save(s => s.AshitaUpdateFailureTold = "");
        if (found.Changes is not { Any: true } changes) Tell(AshitaUpdateText.UpToDate);
        else if (Ask(AshitaUpdateText.Offer, offerUpdate: true, offerTurnOff: false) == AshitaUpdateAnswer.Update)
            await UpdateAsync(dir, found.Tree!, changes, ct);
    }

    private async Task<Found> FindAsync(string dir, CancellationToken ct)
    {
        var (etag, cached) = updater.LoadCache();
        var check = await gitHub.TreeAsync(etag, cached, ct);
        if (check.Failure != AshitaFailure.None || check.Tree is not { } tree) return Failed(check.Failure, check.RetryAt);
        if (check.ETag is { } fresh && fresh != etag) updater.SaveCache(fresh, tree);
        if (AshitaCompare.Compare(dir, tree) is not { } changes) return Failed(AshitaFailure.Broken, null);
        Log.Information("Ashita update check: {Result} ({Replace} to replace, {Add} to add)", changes.Any ? "update found" : "up to date",
                        changes.Replace.Count, changes.Add.Count);
        return new Found(AshitaFailure.None, null, tree, changes);

        static Found Failed(AshitaFailure failure, DateTimeOffset? retryAt)
        {
            if (failure == AshitaFailure.None) failure = AshitaFailure.Broken;
            Log.Information("Ashita update check failed: {Failure}", failure);
            return new Found(failure, retryAt, null, null);
        }
    }

    private async Task UpdateAsync(string dir, AshitaTree tree, AshitaChanges changes, CancellationToken ct)
    {
        using var hold = updater.TryHold();
        if (hold is null)
        {
            Log.Information("Ashita update couldn't go in: {Result}", "another copy of Provenance is updating it");
            Tell(AshitaUpdateText.PlaceFailed);
            return;
        }
        var failure = await updater.StageAsync(dir, tree, changes, gitHub, ct);
        if (failure != AshitaFailure.None)
        {
            Log.Information("Ashita update couldn't go in: {Result}", "download failed, " + failure);
            Tell(AshitaUpdateText.NoConnection);
            return;
        }
        var result = ApplyUnlessBusy();
        if (result == AshitaApply.Applied)
        {
            Log.Information("Ashita updated ({Files:l})", Files(changes.Count));
            Tell(AshitaUpdateText.Done);
        }
        else if (result == AshitaApply.InUse)
        {
            Log.Information("Ashita update staged for the next start ({Files:l})", Files(changes.Count));
            Tell(AshitaUpdateText.Staged);
        }
        else
        {
            Log.Information("Ashita update couldn't go in: {Result}", result);
            Tell(result == AshitaApply.Unfinished ? AshitaUpdateText.Unfinished : AshitaUpdateText.PlaceFailed);
        }
    }

    // a game start begins on the UI thread, so it can't begin half way through this
    private AshitaApply ApplyUnlessBusy()
    {
        var result = AshitaApply.InUse;
        OnUi(() => { if (!busy()) result = updater.Apply(); });
        return result;
    }

    private void TurnOff()
    {
        Save(s => s.AshitaUpdateCheck = false);
        OnUi(() => TurnedOff?.Invoke());
    }

    private void Save(Action<LauncherSettings> change) => settings.OnOwnerThread(() => settings.SaveChange(change));

    private void OnUi(Action run)
    {
        if (onUi is null) run();
        else onUi(run);
    }

    private void Tell(string body) => Ask(body, offerUpdate: false, offerTurnOff: false);

    private AshitaUpdateAnswer Ask(string body, bool offerUpdate, bool offerTurnOff)
    {
        var answer = AshitaUpdateAnswer.Later;
        OnUi(() => answer = dialogs.AskAshitaUpdate(body, offerUpdate, offerTurnOff));
        return answer;
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count} files";

    private static bool IsGitCopy(string dir) => Directory.Exists(Path.Combine(dir, ".git"));

    private static bool SameFolder(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
