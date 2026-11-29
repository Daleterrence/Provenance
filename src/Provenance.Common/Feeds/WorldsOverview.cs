namespace Provenance.Common.Feeds;

public static class WorldsOverview
{
    public static (string State, string Text) Of(IReadOnlyCollection<WorldStatus> worlds)
    {
        var notUp = worlds.Where(w => !w.IsUp).ToList();
        if (notUp.Count == 0) return ("up", "All Worlds Online");
        bool all = notUp.Count == worlds.Count;
        bool Only(params string[] kinds) => notUp.All(w => kinds.Contains(w.Status));
        if (!Only("maintenance", "partial-maintenance"))
            return ("down", all && Only("down") ? "All Worlds Down" : Only("partially-down") ? "Some Worlds Partially Down" : "Some Worlds Down");
        return ("maintenance", all && Only("maintenance") ? "All Worlds In Maintenance"
                               : Only("partial-maintenance") ? "Some Worlds In Partial Maintenance" : "Some Worlds In Maintenance");
    }
}
