using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Provenance.Common.Mirror;

namespace Provenance.Common.Game.Ashita;

// "PXA1" then Brotli'd JSON, each addon version stored as what changed since the one before
public static partial class AddonIndexCodec
{
    private const int Format = 1;
    internal const int MaxJson = 64 << 20;
    private static readonly byte[] Marker = "PXA1"u8.ToArray();

    public static byte[] Write(AddonIndex index) => Write(index, MaxJson);

    internal static byte[] Write(AddonIndex index, int maxJson)
    {
        Validate(index);
        foreach (var a in index.Repos.SelectMany(r => r.Addons))
            foreach (var v in a.Versions)
            {
                foreach (var (path, sha) in v.Files) Require(File(path, sha), $"{path} {sha} isn't a safe path and fingerprint");
                Require(new HashSet<string>(v.Files.Keys, StringComparer.OrdinalIgnoreCase).Count == v.Files.Count, $"{a.Name} has paths that only differ in case");
            }
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("format", Format);
            w.WriteString("built", index.Built.ToString("O", CultureInfo.InvariantCulture));
            w.WriteStartArray("repos");
            foreach (var r in index.Repos) WriteRepo(w, r);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        Require(ms.Length <= maxJson, $"it unpacks to {ms.Length} bytes, over the {maxJson} the app reads");
        return Pack(ms.ToArray());
    }

    public static AddonIndex? TryRead(ReadOnlySpan<byte> payload)
    {
        try
        {
            if (Unpack(payload) is not { } json) return null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.GetProperty("format").GetInt32() != Format) return null;
            var index = new AddonIndex(Date(root.GetProperty("built")), [.. root.GetProperty("repos").EnumerateArray().Select(ReadRepo)]);
            Validate(index);
            return index;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
                                     or ArgumentException or InvalidDataException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    public static AddonIndex? TryOpen(ReadOnlySpan<byte> blob, IReadOnlyDictionary<string, ECDsa> trusted) =>
        SignedBlob.TryOpen(blob, trusted, out var payload) ? TryRead(payload) : null;

    internal static byte[] Pack(byte[] json)
    {
        using var ms = new MemoryStream();
        ms.Write(Marker);
        using (var brotli = new BrotliStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) brotli.Write(json);
        return ms.ToArray();
    }

    private static byte[]? Unpack(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= Marker.Length || !payload[..Marker.Length].SequenceEqual(Marker)) return null;
        using var input = new MemoryStream(payload[Marker.Length..].ToArray());
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = brotli.Read(buffer)) > 0)
        {
            if (output.Length + n > MaxJson) return null;
            output.Write(buffer, 0, n);
        }
        return output.ToArray();
    }

    private static void WriteRepo(Utf8JsonWriter w, IndexedRepo r)
    {
        w.WriteStartObject();
        w.WriteString("o", r.Owner);
        w.WriteString("n", r.Name);
        if (r.ForkOf is { } fork) w.WriteString("f", fork);
        if (r.Addons.Count > 0)
        {
            w.WriteStartArray("a");
            foreach (var a in r.Addons)
            {
                w.WriteStartObject();
                w.WriteString("d", a.Folder);
                w.WriteString("n", a.Name);
                w.WriteStartArray("v");
                IReadOnlyDictionary<string, string> before = new Dictionary<string, string>();
                foreach (var v in a.Versions)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(v.Commit);
                    w.WriteStartObject();
                    foreach (var (path, sha) in v.Files.OrderBy(f => f.Key, StringComparer.Ordinal))
                        if (!before.TryGetValue(path, out var was) || was != sha) w.WriteString(path, sha);
                    w.WriteEndObject();
                    var gone = before.Keys.Where(p => !v.Files.ContainsKey(p)).Order(StringComparer.Ordinal).ToList();
                    if (gone.Count > 0)
                    {
                        w.WriteStartArray();
                        foreach (var p in gone) w.WriteStringValue(p);
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                    before = v.Files;
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        if (r.Plugins.Count > 0)
        {
            w.WriteStartArray("p");
            foreach (var p in r.Plugins)
            {
                w.WriteStartObject();
                w.WriteString("f", p.FileName);
                w.WriteStartArray("b");
                foreach (var b in p.Builds)
                {
                    w.WriteStartObject();
                    w.WriteString("s", b.Source);
                    w.WriteString("t", b.Published.ToString("O", CultureInfo.InvariantCulture));
                    w.WriteString("a", b.Asset);
                    w.WriteString("u", b.Url);
                    if (b.PathInZip is { } z) w.WriteString("z", z);
                    w.WriteString("h", b.Sha);
                    if (b.Version is { } ver) w.WriteNumber("ver", ver);
                    if (b.Interface is { } i) w.WriteNumber("i", i);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    private static IndexedRepo ReadRepo(JsonElement r)
    {
        var addons = r.TryGetProperty("a", out var a) ? a.EnumerateArray().Select(ReadAddon).ToList() : [];
        var plugins = r.TryGetProperty("p", out var p) ? p.EnumerateArray().Select(ReadPlugin).ToList() : [];
        return new IndexedRepo(Text(r, "o"), Text(r, "n"), r.TryGetProperty("f", out var f) ? f.GetString() : null, addons, plugins);
    }

    private static IndexedAddon ReadAddon(JsonElement a)
    {
        var versions = new List<AddonVersion>();
        // immutable so versions share what didn't change, XIUI alone has 120 of them with thousands of icons in each
        var files = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in a.GetProperty("v").EnumerateArray())
        {
            if (v.GetArrayLength() is not (2 or 3)) throw new FormatException("a version is a commit, its changes and what went");
            var now = files.ToBuilder();
            if (v.GetArrayLength() == 3)
                foreach (var gone in v[2].EnumerateArray())
                    if (!now.Remove(gone.GetString() ?? "") || !names.Remove(gone.GetString()!)) throw new FormatException("a file went that wasn't there");
            foreach (var changed in v[1].EnumerateObject())
            {
                Require(File(changed.Name, changed.Value.GetString()), $"{changed.Name} isn't a safe path with a fingerprint");
                Require(now.ContainsKey(changed.Name) || names.Add(changed.Name), $"{changed.Name} only differs in case from another");
                now[changed.Name] = changed.Value.GetString()!;
            }
            files = now.ToImmutable();
            versions.Add(new AddonVersion(v[0].GetString() ?? "", files));
        }
        return new IndexedAddon(Text(a, "d", allowEmpty: true), Text(a, "n"), versions);
    }

    private static IndexedPlugin ReadPlugin(JsonElement p) =>
        new(Text(p, "f"), [.. p.GetProperty("b").EnumerateArray().Select(b => new PluginBuild(
            Text(b, "s"), Date(b.GetProperty("t")), Text(b, "a"), Text(b, "u"), b.TryGetProperty("z", out var z) ? z.GetString() : null, Text(b, "h"),
            b.TryGetProperty("ver", out var ver) ? ver.GetDouble() : null, b.TryGetProperty("i", out var i) ? i.GetDouble() : null))]);

    private static string Text(JsonElement e, string name, bool allowEmpty = false) =>
        e.GetProperty(name).GetString() is { } s && (allowEmpty || s.Length > 0) ? s : throw new FormatException($"{name} is missing");

    private static DateTimeOffset Date(JsonElement e) =>
        DateTimeOffset.Parse(e.GetString() ?? "", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static void Validate(AddonIndex index)
    {
        foreach (var r in index.Repos)
        {
            Require(RepoPart(r.Owner) && RepoPart(r.Name), $"{r.Owner}/{r.Name} isn't a repo name");
            Require(r.ForkOf is null || (r.ForkOf.Split('/') is [var o, var n] && RepoPart(o) && RepoPart(n)), $"{r.ForkOf} isn't a repo name");
            foreach (var a in r.Addons)
            {
                Require(a.Folder.Length == 0 || SafePath(a.Folder), $"{a.Folder} isn't a safe folder");
                Require(SafePath(a.Name) && !a.Name.Contains('/'), $"{a.Name} isn't an addon name");
                Require(a.Versions.Count > 0, $"{a.Name} has no versions");
                foreach (var v in a.Versions)
                {
                    Require(Hex40().IsMatch(v.Commit), $"{v.Commit} isn't a commit");
                    Require(v.Files.Count > 0, $"{a.Name} has a version with no files");
                }
            }
            foreach (var p in r.Plugins)
            {
                Require(SafePath(p.FileName) && !p.FileName.Contains('/') && p.FileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase), $"{p.FileName} isn't a DLL name");
                Require(p.Builds.Count > 0, $"{p.FileName} has no builds");
                foreach (var b in p.Builds)
                {
                    Require(Label(b.Source) && Label(b.Asset), $"{b.Source} {b.Asset} isn't a release and asset name");
                    Require(GitHubUrl(b.Url, r), $"{b.Url} isn't a GitHub download address for {r.FullName}");
                    Require(b.PathInZip is null || SafePath(b.PathInZip), $"{b.PathInZip} isn't a safe path");
                    Require(Hex40().IsMatch(b.Sha), $"{b.Sha} isn't a fingerprint");
                }
            }
        }
    }

    private static void Require(bool ok, string why)
    {
        if (!ok) throw new ArgumentException(why);
    }

    private static bool File(string path, string? sha) => SafePath(path) && sha is not null && Hex40().IsMatch(sha);

    private static bool Label(string s) => s.Length is > 0 and <= 255 && !s.Any(char.IsControl);

    private static bool GitHubUrl(string url, IndexedRepo r) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && u.UserInfo.Length == 0
        && u.Host is "github.com" or "raw.githubusercontent.com" && u.AbsolutePath.StartsWith($"/{r.Owner}/{r.Name}/", StringComparison.OrdinalIgnoreCase);

    private static bool RepoPart(string s) => s is not ("." or "..") && RepoChars().IsMatch(s);

    // every path ends up under a player's addon or plugin folder, so anything Windows would read oddly is out
    internal static bool SafePath(string path) =>
        path.Length is > 0 and <= 400 && path.Split('/').All(s => s.Length > 0 && s is not ("." or "..") && !s.EndsWith('.') && !s.EndsWith(' ')
                                                              && !s.Any(c => c < 0x20 || "\\:*?\"<>|".Contains(c)) && !Device().IsMatch(s));

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoChars();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Hex40();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Device();
}
