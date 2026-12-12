namespace Provenance.Common.Game.Ashita;

public static class AshitaAddonText
{
    public const string UpdateAvailable = "Update available";
    public const string ChangedHere = "Changed on this PC";
    public const string GitCopy = "Installed with git";
    public const string NoBuild = "No build for your Ashita";
    public const string CheckForUpdates = "Check for updates";
    public const string UpdateAll = "Update All";
    public const string CheckNoConnection = "Provenance couldn't connect to check for addon and plugin updates. Check your connection and try again.";
    public const string CheckFailed = "Provenance couldn't check for addon and plugin updates right now. Try again later.";

    public const string CheckLog = "Ashita addon check: {Matched} matched, {Outdated} out of date, {Changed} changed on this PC, {Unknown} not in the index";
    public const string UpdatedLog = "Ashita {Kind} update: {Name} {From} -> {To}";
    public const string FailedLog = "Ashita {Kind} update: {Name} failed: {Reason}";

    public static string? State(UpdateState state) => state switch
    {
        UpdateState.UpdateAvailable => UpdateAvailable,
        UpdateState.ChangedHere => ChangedHere,
        UpdateState.GitCopy => GitCopy,
        UpdateState.NoBuildForAshita => NoBuild,
        _ => null,
    };

    public static string Reload(string addon) => $"{addon} was successfully updated. Type /addon reload {addon} in game to start using it.";

    public static string Updated(IReadOnlyList<string> addons, IReadOnlyList<string> plugins) => (addons.Count, plugins.Count) switch
    {
        (1, 0) => Reload(addons[0]),
        (0, 1) => For(plugins[0], AddonApply.Updated, AshitaFailure.None, null),
        _ => $"These were successfully updated: {string.Join(", ", addons.Concat(plugins))}." + (addons.Count > 0 ? " Reload the updated addons in game to start using them." : ""),
    };

    public static string PluginsWait(IEnumerable<string> plugins) => "Close the game to update these plugins: " + string.Join(", ", plugins);

    public static string IndexAge(DateTimeOffset fetched, DateTimeOffset now)
    {
        var days = (now.ToLocalTime().Date - fetched.ToLocalTime().Date).Days;
        var when = days switch { <= 0 => "today", 1 => "yesterday", _ => $"{days} days ago" };
        return $"Provenance couldn't get the latest list of addon and plugin updates, so this is from the list it got {when}.";
    }

    public static string For(string name, AddonApply applied, AshitaFailure failure, DateTimeOffset? retryAt) => (applied, failure) switch
    {
        (AddonApply.Updated, _) => AshitaUpdateText.Done.Replace("Ashita", name),
        (AddonApply.InUse, _) => $"{name} couldn't be updated as it's in use. Close the game, or anything else that's using it, and try again.",
        (AddonApply.Unfinished, _) =>
            $"The {name} update couldn't be finished, and some of its files couldn't be put back because they're in use. Close anything that's using them and try again, and Provenance will put them back first.",
        (_, AshitaFailure.RateLimited) =>
            $"Your IP is currently being rate-limited by GitHub, so Provenance couldn't update {name}. It can try again after " +
            (retryAt ?? DateTimeOffset.Now.AddHours(1)).ToLocalTime().ToString("HH:mm") + ".",
        (_, AshitaFailure.NoConnection) => $"Provenance couldn't connect to GitHub to update {name}. Check your connection and try again.",
        (_, AshitaFailure.GitHubDown) => $"GitHub may be experiencing issues currently, so Provenance couldn't update {name}.",
        _ => $"{name} could not be updated. No files have been changed.",
    };
}
