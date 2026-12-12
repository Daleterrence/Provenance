namespace Provenance.Common.Game.Ashita;

public sealed record AddonIndex(DateTimeOffset Built, IReadOnlyList<IndexedRepo> Repos);

public sealed record IndexedRepo(string Owner, string Name, string? ForkOf, IReadOnlyList<IndexedAddon> Addons, IReadOnlyList<IndexedPlugin> Plugins)
{
    public string FullName => $"{Owner}/{Name}";
}

public sealed record IndexedAddon(string Folder, string Name, IReadOnlyList<AddonVersion> Versions);

public sealed record AddonVersion(string Commit, IReadOnlyDictionary<string, string> Files);

public sealed record IndexedPlugin(string FileName, IReadOnlyList<PluginBuild> Builds);

public sealed record PluginBuild(string Source, DateTimeOffset Published, string Asset, string Url, string? PathInZip, string Sha, double? Version, double? Interface);
