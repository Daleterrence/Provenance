using Provenance.Common.Hook;
using Provenance.Common.PolFormat;

namespace Provenance.Common.Login;

public static class HookExitText
{
    public const string DetailsAgainLead = "Provenance needs this account's login details again.";
    public const string DetailsAgainText = DetailsAgainLead + " Press Manage Accounts and edit this account to add them.";

    // PlayOnline passwords are 8-15 characters, and polcore overruns its buffer on a 16th
    public const int MaxPolPasswordLength = 15;
    public const string PolPasswordTooLongText =
        "Your saved PlayOnline password is longer than 15 characters, which PlayOnline doesn't allow. Press Manage Accounts, edit this account and enter it again.";

    public const string PlayUnreadableText = "Provenance couldn't start the game. Close Provenance and open it again.";
    public const string PlayRefusedText = "PlayOnline didn't let the game start. Log in again and try once more.";
    public const string PlaySessionClosedText = "Your PlayOnline session closed before the game could start. Log in again and try once more.";
    public const string PrivateFolderText = "Provenance couldn't use its own folder. Restart Provenance and try again.";
    public const string UnsafeStartText = "Provenance couldn't start PlayOnline safely. Restart Provenance and try again.";
    public const string RefusedText = "PlayOnline didn't accept your login details. Check your PlayOnline ID, passwords and one-time password.";

    public const string GameStartFailedText = "FINAL FANTASY XI couldn't start. Try again, and if it keeps happening, check the game's files with Repair.";
    public const string NoPolHandleText = "This PlayOnline account doesn't have a handle, and none was created.";

    public const string UnfinishedText = "The PlayOnline login didn't finish. Try again.";
    public const string StalledText = "PlayOnline stopped responding during the login. Try again in a moment.";
    private const string ClosedBeforeLogInText = "PlayOnline closed before the login finished.";

    internal static (int Code, string Text) EndedBeforeLogIn(int? exitCode) => (HookExit?)exitCode switch
    {
        HookExit.AddressesNotFound => (LoginCodes.Unfinished, ViewerBuild.UnsupportedText),
        HookExit.DetailsUnreadable => (LoginCodes.DetailsUnreadable, DetailsAgainText),
        HookExit.NoHandle => (LoginCodes.NoPolHandle, NoPolHandleText),
        HookExit.BadIpcFolder => (LoginCodes.LauncherFailed, PrivateFolderText),
        HookExit.UnsafeStart => (LoginCodes.LauncherFailed, UnsafeStartText),
        HookExit.GameStartFailed => (LoginCodes.LauncherFailed, GameStartFailedText),
        HookExit.Refused => (LoginCodes.AuthFailed, RefusedText),
        HookExit.TurnedAway => (LoginCodes.AccountBlocked, TurnedAwayText),
        HookExit.ListLoadFailed => (LoginCodes.Unfinished, LoadFailedText("")),
        HookExit.HandleRefused => (LoginCodes.HandleRejected, HandleRejectedText),
        _ => (LoginCodes.Unfinished, ClosedBeforeLogInText),
    };

    private const string HandleRejectedText = "PlayOnline didn't accept that handle name. Log in again to try a different one.";
    public const string HandleTryAnotherText = "Cannot register selected handle. Please try another.";

    private const string TurnedAwayText = "PlayOnline turned this account away. Log in with the PlayOnline Viewer to see why.";

    internal static string SessionClosedText(int? exitCode) => (HookExit?)exitCode switch
    {
        HookExit.BadIpcFolder => PrivateFolderText,
        HookExit.UnsafeStart => UnsafeStartText,
        HookExit.GameStartFailed => GameStartFailedText,
        HookExit.TurnedAway => TurnedAwayText,
        HookExit.ListLoadFailed => LoadFailedText(""),
        _ => "Your PlayOnline session has closed. Log in again to see your friends and messages.",
    };

    public static string? GameEndedText(int? exitCode) => exitCode == (int)HookExit.GameStartFailed ? GameStartFailedText : null;

    internal static (int Code, string Text)? LoginEnd(HookEvent? e, PolRegion region, int? viewerLanguage) => e switch
    {
        DetailsUnreadable => (LoginCodes.DetailsUnreadable, DetailsAgainText),
        AuthRefused { Reason: { } reason } => (LoginCodes.AuthFailed, PolAccountNotices.LogInRefused(reason, region)),
        AuthRefused => (LoginCodes.AuthFailed, RefusedText),
        // the hook can't tell an outage from a block, both come back in the account range
        AccountBlocked blocked when PolAccountNotices.ServerProblem(blocked.Notice) is { } outage => (LoginCodes.Unfinished, outage),
        AccountBlocked blocked => (LoginCodes.AccountBlocked, PolAccountNotices.Blocked(blocked.Notice, region, viewerLanguage)),
        ListLoadFailed failed => (LoginCodes.Unfinished, LoadFailedText(failed.List)),
        NoHandle => (LoginCodes.NoPolHandle, NoPolHandleText),
        NoSession => (LoginCodes.Unfinished, UnfinishedText),
        _ => null,
    };

    private static string LoadFailedText(string list) =>
        $"PlayOnline didn't send {list switch { "status" => "your status", "friends" => "your friend list", "handles" => "your handles", "content_ids" => "your Content ID list", "groups" => "your friend groups", _ => "everything it needs at login" }}{LoadFailedEnd}";

    private const string LoadFailedEnd = ", so you've been logged out. Try again in a moment.";

    internal static bool IsLoadFailed(string text) => text.EndsWith(LoadFailedEnd, StringComparison.Ordinal);
}
