using Provenance.Common.Game.ThirdParty;
using Provenance.Common.Hook;
using Provenance.Common.Settings;

namespace Provenance.Common.Login;

public sealed record RestartTarget(CommandLineTarget Target, int PolPid, string Error, int QuickDrops);

public static class RestartStart
{
    public static RestartTarget? Resolve(LauncherSettings settings, int polPid, Func<string, bool> inGame, DateTime nowUtc, out string? why)
    {
        var record = Restart.Take(polPid);
        var note = DropNote.Take(polPid);
        var account = record is null ? null : settings.Profiles.FirstOrDefault(a => a.Id == record.ProfileId);
        why = record is null ? "there's no record of that game"
            : note is null ? "the hook left no note for it"
            : !Restart.IsId(record.ProfileId) ? "its account's id isn't one Provenance made"
            : record.Platform is not (ThirdPartyHook.Windower or ThirdPartyHook.Ashita) ? "it wasn't started through Windower or Ashita"
            : StillWanted(settings, record.ProfileId, inGame);
        return why is null
            ? new(new CommandLineTarget(account!, record!.Platform, record.HookProfile, note!.Character, note.World), polPid, note.Error,
                  Restart.QuickDropsAfter(record, nowUtc))
            : null;
    }

    public static string? StillWanted(LauncherSettings settings, string profileId, Func<string, bool> inGame) =>
        settings.Profiles.FirstOrDefault(a => a.Id == profileId) is not { } account ? "its account isn't saved any more"
        : !account.RestartOnDrop ? "logging back in is switched off for its account"
        : Restart.Stopped(account.Id) ? "a login was refused for its account, so it waits for a login by hand"
        : inGame(account.Id) ? "its account is already back in the game"
        : null;

    public static void Done(int polPid)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(string.Format(System.Globalization.CultureInfo.InvariantCulture, HookContract.Files.RestartDone, polPid), out var done))
                using (done) done.Set();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or ObjectDisposedException) { }
    }
}
