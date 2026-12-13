namespace Provenance.Common.Game.Ashita;

public enum UpdateState { None, UpdateAvailable, ChangedHere, GitCopy, NoBuildForAshita }

public sealed record AddonMatch(UpdateState State, IndexedRepo? Repo, IndexedAddon? Addon, AddonVersion? Have, AddonVersion? Newest);

public sealed record PluginMatch(UpdateState State, IndexedRepo? Repo, IndexedPlugin? Plugin, PluginBuild? Have, PluginBuild? Newest);

public sealed class AddonLookup
{
    private const string AshitaRepo = "AshitaXI/Ashita-v4beta";

    private static readonly AddonMatch NoAddon = new(UpdateState.None, null, null, null, null);

    private readonly Dictionary<string, List<(IndexedRepo Repo, IndexedAddon Addon)>> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IndexedRepo> _repos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(IndexedRepo Repo, IndexedPlugin Plugin, PluginBuild Build)>> _bySha = new(StringComparer.OrdinalIgnoreCase);

    public AddonLookup(AddonIndex index)
    {
        foreach (var repo in index.Repos)
        {
            _repos.TryAdd(repo.FullName, repo);
            foreach (var addon in repo.Addons)
            {
                if (!_byName.TryGetValue(addon.Name, out var list)) _byName[addon.Name] = list = [];
                list.Add((repo, addon));
            }
            foreach (var plugin in repo.Plugins)
                foreach (var build in plugin.Builds)
                {
                    if (!_bySha.TryGetValue(build.Sha, out var list)) _bySha[build.Sha] = list = [];
                    list.Add((repo, plugin, build));
                }
        }
    }

    public AddonMatch Addon(string addonDir)
    {
        addonDir = Path.GetFullPath(addonDir);
        if (Directory.Exists(Path.Combine(addonDir, ".git"))) return new(UpdateState.GitCopy, null, null, null, null);
        if (!_byName.TryGetValue(Path.GetFileName(addonDir), out var named)) return NoAddon;

        var disk = new DiskFiles(addonDir);
        bool candidate = false;
        var fits = new List<(IndexedRepo Repo, IndexedAddon Addon, int Have)>();
        foreach (var (repo, addon) in named)
        {
            int have = -1;
            for (int i = 0; i < addon.Versions.Count; i++)
            {
                int matched = 0, wrong = 0;
                foreach (var (path, sha) in addon.Versions[i].Files)
                {
                    if (disk.Matches(path, sha) is not { } same) continue;
                    if (same) matched++;
                    else wrong++;
                }
                candidate |= matched > 0;
                if (matched > 0 && wrong == 0) have = i;
            }
            if (have >= 0) fits.Add((repo, addon, have));
        }
        if (fits.Count == 0) return candidate ? new(UpdateState.ChangedHere, null, null, null, null) : NoAddon;
        if (Owner(fits.Select(f => f.Repo).Distinct().ToList()) is not { } owner) return NoAddon;

        var (_, ownAddon, at) = fits.First(f => ReferenceEquals(f.Repo, owner));
        var newest = ownAddon.Versions[^1];
        var state = at < ownAddon.Versions.Count - 1 ? UpdateState.UpdateAvailable : UpdateState.None;
        return new(state, owner, ownAddon, ownAddon.Versions[at], newest);
    }

    public PluginMatch Plugin(string dllPath, double coreInterface)
    {
        var none = new PluginMatch(UpdateState.None, null, null, null, null);
        if (GitBlob.OfFile(dllPath) is not { } sha || !_bySha.TryGetValue(sha, out var found)) return none;
        if (Owner(found.Select(f => f.Repo).Distinct().ToList()) is not { } owner) return none;
        // the same DLL can be in two releases, or up under another plugin's name by mistake
        var (_, plugin, have) = found.Where(f => ReferenceEquals(f.Repo, owner))
            .OrderByDescending(f => f.Plugin.FileName.Equals(Path.GetFileName(dllPath), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(f => f.Build.Published).First();

        bool Loads(PluginBuild b) => b.Interface is { } i && Math.Abs(i - coreInterface) < 0.001;
        var newer = plugin.Builds.Where(b => b.Published > have.Published || (b.Published == have.Published && Loads(b) && !Loads(have))).ToList();
        if (newer.Count == 0) return none with { Repo = owner, Plugin = plugin, Have = have };
        var fits = newer.Where(Loads).ToList();
        if (fits.Count == 0) return new(UpdateState.NoBuildForAshita, owner, plugin, have, null);

        var latest = fits.Max(b => b.Published);
        var release = fits.Where(b => b.Published == latest).ToList();
        if (release.Count > 1)
        {
            var want = Bare(have.Asset);
            release = release.Where(b => Bare(b.Asset).Equals(want, StringComparison.OrdinalIgnoreCase)).ToList();
            if (release.Count != 1) return none with { Repo = owner, Plugin = plugin, Have = have };
        }
        return new(UpdateState.UpdateAvailable, owner, plugin, have, release[0]);
    }

    // FindAll.1.17.-.Interface.4.30.zip and FindAll.1.18.-.Interface.4.30.zip are the same build line
    private static string Bare(string asset) => string.Concat(asset.Where(c => !char.IsAsciiDigit(c) && c != '.'));

    private IndexedRepo? Owner(List<IndexedRepo> fitting)
    {
        if (fitting.Count == 1) return fitting[0];
        if (fitting.FirstOrDefault(r => r.FullName.Equals(AshitaRepo, StringComparison.OrdinalIgnoreCase)) is { } ashita) return ashita;
        var families = fitting.GroupBy(r => Lineage(r)[^1], StringComparer.OrdinalIgnoreCase).ToList();
        if (families.Count != 1) return null;
        return fitting.FirstOrDefault(r => fitting.All(other => Lineage(other).Contains(r.FullName, StringComparer.OrdinalIgnoreCase)));
    }

    private List<string> Lineage(IndexedRepo repo)
    {
        var line = new List<string> { repo.FullName };
        for (var at = repo; at.ForkOf is { } parent && _repos.TryGetValue(parent, out var up); at = up)
        {
            if (line.Contains(up.FullName, StringComparer.OrdinalIgnoreCase)) break;
            line.Add(up.FullName);
        }
        return line;
    }

    private sealed class DiskFiles(string root)
    {
        private readonly Dictionary<string, (string Raw, string? Lf)?> _seen = new(StringComparer.OrdinalIgnoreCase);

        public bool? Matches(string path, string sha)
        {
            if (!_seen.TryGetValue(path, out var prints)) _seen[path] = prints = Read(path);
            return prints is not { } p ? null : p.Raw == sha || p.Lf == sha;
        }

        private (string, string?)? Read(string path)
        {
            if (AddonPaths.Inside(root, path) is not { } full || !File.Exists(full)) return null;
            try
            {
                var bytes = File.ReadAllBytes(full);
                return (GitBlob.Fingerprint(bytes), AddonPaths.IsText(bytes) && bytes.AsSpan().IndexOf("\r\n"u8) >= 0 ? GitBlob.Fingerprint(AddonPaths.ToLf(bytes)) : null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }
    }
}

internal static class AddonPaths
{
    public static string? Inside(string root, string relative)
    {
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(p => p is "" or "." or "..")) return null;
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    public static bool IsText(ReadOnlySpan<byte> bytes) => bytes[..Math.Min(bytes.Length, 8000)].IndexOf((byte)0) < 0;

    public static byte[] ToLf(ReadOnlySpan<byte> bytes)
    {
        var lf = new byte[bytes.Length];
        int n = 0;
        for (int i = 0; i < bytes.Length; i++)
            if (!(bytes[i] == '\r' && i + 1 < bytes.Length && bytes[i + 1] == '\n')) lf[n++] = bytes[i];
        return lf[..n];
    }
}
