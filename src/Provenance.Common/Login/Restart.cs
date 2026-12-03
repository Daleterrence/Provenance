using System.Globalization;
using System.Text.Json;
using Provenance.Common.Game;
using Provenance.Common.Game.ThirdParty;
using Provenance.Common.Hook;

namespace Provenance.Common.Login;

public sealed record RestartRecord(string ProfileId, ThirdPartyHook Platform, string? HookProfile, int PolPid, long PolStartTicks, int QuickDrops)
{
    public ProcessStamp Game => new(PolPid, PolStartTicks);
}

public enum RestartEnd { TryAgain, Give, GiveAndStop }

public static class Restart
{
    public static readonly TimeSpan Settled = TimeSpan.FromMinutes(10);

    // after a POL link reset the server can still hold the old session, and a login straight onto it gets -201
    public static TimeSpan Delay(int goesBefore, string? error = null) =>
        TimeSpan.FromMinutes(goesBefore switch { <= 0 when error == "POL-2059" => 1, <= 0 => 0, 1 => 1, 2 => 2, _ => 5 });

    public static int QuickDropsAfter(RestartRecord was, DateTime nowUtc) =>
        nowUtc - was.Game.StartUtc < Settled ? was.QuickDrops + 1 : 0;

    public static void Write(RestartRecord record) =>
        HookFiles.Transient(HookFiles.PathFor(record.PolPid, HookContract.Files.Restart), JsonSerializer.Serialize(record));

    public static RestartRecord? Take(int polPid)
    {
        var path = HookFiles.PathFor(polPid, HookContract.Files.Restart);
        try
        {
            if (!File.Exists(path)) return null;
            var record = JsonSerializer.Deserialize<RestartRecord>(File.ReadAllText(path));
            HookFiles.Delete(polPid, HookContract.Files.Restart);
            return record is { ProfileId.Length: > 0 } && record.PolPid == polPid && !record.Game.IsRunning() ? record : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Forget(string profileId)
    {
        foreach (var path in Directory.EnumerateFiles(HookFiles.RequiredDir, string.Format(CultureInfo.InvariantCulture, HookContract.Files.Name, "*", HookContract.Files.Restart)))
            try
            {
                if (JsonSerializer.Deserialize<RestartRecord>(File.ReadAllText(path))?.ProfileId == profileId) IO.FileDelete.Try(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public static bool IsId(string? profileId) => profileId is { Length: > 0 } && profileId.All(char.IsAsciiLetterOrDigit);

    // settings.json is the player's own file and this runs as admin, so an id only becomes a file name if it's one Provenance made
    private static string StopFile(string profileId) => IsId(profileId)
        ? Path.Combine(HookFiles.RequiredDir, string.Format(CultureInfo.InvariantCulture, HookContract.Files.NoRestart, profileId))
        : throw new ArgumentException("not an account id", nameof(profileId));

    public static bool Stopped(string profileId) => IsId(profileId) && File.Exists(StopFile(profileId));

    public static void Stop(string profileId) => HookFiles.Transient(StopFile(profileId), "");

    public static void Clear(string profileId)
    {
        if (IsId(profileId)) IO.FileDelete.Try(StopFile(profileId));
    }

    public static RestartEnd Judge(int code, int? refusal, string? text) => code switch
    {
        LoginCodes.Stalled or LoginCodes.Offline => RestartEnd.TryAgain,
        LoginCodes.Unfinished when text is not null && HookExitText.IsLoadFailed(text) => RestartEnd.TryAgain,
        LoginCodes.AccountBlocked or LoginCodes.DetailsUnreadable => RestartEnd.GiveAndStop,
        LoginCodes.AuthFailed => refusal switch
        {
            null or -201 or -202 or -203 or -205 => RestartEnd.GiveAndStop,
            -5426 => RestartEnd.Give,
            <= -5300 and >= -5499 => RestartEnd.GiveAndStop,
            -2076 => RestartEnd.TryAgain,
            < 0 and > -0x800 when !ViewerNeverRetries(-refusal.Value) => RestartEnd.TryAgain,
            _ => RestartEnd.Give,
        },
        _ => RestartEnd.Give,
    };

    // the viewer's own table of errors it offers no Retry for. -2076 is past the table: it's what a blocked connection gave, seen live
    private static bool ViewerNeverRetries(int n) =>
        n is 35 or (>= 201 and <= 205) or (>= 221 and <= 262) or (>= 512 and <= 515) or 1536 or (>= 1538 and <= 1540) or 1542
            or (>= 1544 and <= 1557) or (>= 1559 and <= 1565) or 1660;
}
