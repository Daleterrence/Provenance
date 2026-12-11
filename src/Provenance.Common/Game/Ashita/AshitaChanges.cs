namespace Provenance.Common.Game.Ashita;

public sealed record AshitaChanges(IReadOnlyList<AshitaTreeEntry> Replace, IReadOnlyList<AshitaTreeEntry> Add)
{
    public bool Any => Replace.Count > 0 || Add.Count > 0;

    public int Count => Replace.Count + Add.Count;

    public IEnumerable<AshitaTreeEntry> All => Replace.Concat(Add);
}

public static class AshitaCompare
{
    private static readonly string[] Skipped = ["addons/", "plugins/"];
    private static readonly string[] PlayersOwn = ["config/", "scripts/"];

    // Ashita's own data, its headers say it's overwritten on update and edits go in the custom.* files instead
    private const string AshitaData = "config/ashita/ashita.";

    public static AshitaChanges? Compare(string ashitaDir, AshitaTree tree)
    {
        var root = Path.GetFullPath(ashitaDir).TrimEnd('\\') + "\\";
        List<AshitaTreeEntry> replace = [], add = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in tree.Files)
        {
            if (Skipped.Any(s => entry.Path.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
            if (LocalPath(root, entry.Path) is not { } local || !seen.Add(local)) return null;
            bool addOnly = AddOnly(entry.Path);
            if (!File.Exists(local)) (addOnly ? add : replace).Add(entry);
            else if (!addOnly && !string.Equals(GitBlob.OfFile(local), entry.Sha, StringComparison.OrdinalIgnoreCase)) replace.Add(entry);
        }
        return new AshitaChanges(replace, add);
    }

    internal static bool AddOnly(string repoPath) =>
        PlayersOwn.Any(p => repoPath.StartsWith(p, StringComparison.OrdinalIgnoreCase)) && !repoPath.StartsWith(AshitaData, StringComparison.OrdinalIgnoreCase);

    internal static string? LocalPath(string root, string repoPath)
    {
        if (repoPath.Length == 0 || repoPath.Contains(':') || repoPath.StartsWith('/') || repoPath.StartsWith('\\')) return null;
        var parts = repoPath.Split('/');
        // Windows drops a dot or space off the end of a name, which would turn "addons." into addons
        if (parts.Any(p => p is "" or "." or ".." || p.Contains('\\') || p[^1] is '.' or ' ')) return null;
        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(parts)));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }
}
