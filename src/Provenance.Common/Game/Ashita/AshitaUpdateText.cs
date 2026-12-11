namespace Provenance.Common.Game.Ashita;

public static class AshitaUpdateText
{
    public const string Title = "Ashita Update";
    public const string Offer = "An update to Ashita has been found. Would you like to update it now?";
    public const string TurnOff = "Turn these notifications off";
    public const string RateLimited =
        "Your IP is currently being rate-limited by GitHub, so Provenance couldn't check for an Ashita update. It can check again after <time>.";
    public const string GitHubDown = "GitHub may be experiencing issues currently, so Provenance couldn't check for an Ashita update.";
    public const string NextStart = " It'll try again next time Provenance starts.";
    public const string NoConnection =
        "Provenance couldn't connect to GitHub to check for an Ashita update. Check your connection and try again.";
    public const string PlaceFailed = "Ashita could not be updated as files could not be placed. No files have been changed.";
    public const string Unfinished =
        "An Ashita update couldn't be finished, and some of its files couldn't be put back because they're in use. Close anything that's using " +
        "your Ashita folder and try again.";
    public const string UpToDate = "Ashita is up to date.";
    public const string GitCopy =
        "Your Ashita was installed with git, so it's updated through git instead of Provenance. To have Provenance update it, delete the " +
        "hidden .git folder inside your Ashita folder. None of your Ashita files or settings are affected.";
    public const string Staged =
        "Ashita is currently running. Its update has been successfully downloaded and will be put in place the next time Provenance starts.";
    public const string Done = "Ashita was successfully updated.";

    public static string For(AshitaFailure failure, DateTimeOffset? retryAt, bool atStart) => failure switch
    {
        AshitaFailure.RateLimited => RateLimited.Replace("<time>", (retryAt ?? DateTimeOffset.Now.AddHours(1)).ToLocalTime().ToString("HH:mm")),
        AshitaFailure.NoConnection => NoConnection,
        _ => atStart ? GitHubDown + NextStart : GitHubDown,
    };
}
