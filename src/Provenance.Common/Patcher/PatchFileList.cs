using System.Text;
using System.Text.RegularExpressions;

namespace Provenance.Common.Patcher;

// directive flags 2, 0x80, 0x40, 4. The names go into patch2.cfg as they are, don't rename them
public enum BlockAttribute { None, Reset, Reset2, Option, Select }

// "<stamp> <len> <sum> <md5w> <stamp>/Direct/<p>.slc <slcLen> [<stamp>/Indirect/<p>.olc <olcLen>]"
public sealed record PatchLine(string Stamp, FileSig Sig, string SlcPath, long SlcLen, string? OlcPath, long OlcLen)
{
    public override string ToString() =>
        $"{Stamp} {Sig.Length} {Sig.Sum} {Sig.Md5Word} {SlcPath} {SlcLen}" + (OlcPath is null ? "" : $" {OlcPath} {OlcLen}");
}

public sealed record PatchFile(string Name, BlockAttribute Attribute, IReadOnlyList<PatchLine> Lines)
{
    public PatchLine Last => Lines[^1];
}

public static class PatchFileList
{
    private static readonly Regex LineRx = new(
        @"^(\S+) (-?\d+) (-?\d+) (-?\d+) (.+?\.slc) (\d+)(?: (.+?\.olc) (\d+))?\s*$", RegexOptions.CultureInvariant);

    // every "__XXX__" region marker has to be tagFilter for the file to stay, and they all come out of the name
    public static List<PatchFile> Parse(string text, string tagFilter)
    {
        var files = new List<PatchFile>();
        var attr = BlockAttribute.None;
        string? name = null;
        List<PatchLine>? lines = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;
            if (name != null)
            {
                if (line == "}")
                {
                    if (lines!.Count > 0 && Filter(name, tagFilter) is { } kept) files.Add(new PatchFile(kept, attr, lines));
                    name = null;
                    continue;
                }
                var m = LineRx.Match(line);
                if (!m.Success) throw new InvalidDataException($"patch.cfg: unreadable line in {name}: {line}");
                PatchLine entry;
                try
                {
                    entry = new PatchLine(m.Groups[1].Value,
                        new FileSig(int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), long.Parse(m.Groups[2].Value)),
                        m.Groups[5].Value, long.Parse(m.Groups[6].Value),
                        m.Groups[7].Success ? m.Groups[7].Value : null, m.Groups[8].Success ? long.Parse(m.Groups[8].Value) : 0);
                }
                catch (Exception e) when (e is OverflowException or FormatException)
                {
                    throw new InvalidDataException($"patch.cfg: unreadable number in {name}: {line}", e);
                }
                lines!.Add(entry);
                continue;
            }
            if (line.StartsWith("file ", StringComparison.OrdinalIgnoreCase) && line.EndsWith('{'))
            {
                name = line[5..^1].Trim();
                lines = [];
            }
            else if (line == "}") attr = BlockAttribute.None;
            else if (line.Equals("end", StringComparison.OrdinalIgnoreCase)) break;
            else if (line.EndsWith('{'))
            {
                attr = line[..^1].Trim().ToLowerInvariant() switch
                {
                    "reset" => BlockAttribute.Reset,
                    "reset2" => BlockAttribute.Reset2,
                    "option" => BlockAttribute.Option,
                    "select" => BlockAttribute.Select,
                    _ => BlockAttribute.None,
                };
            }
        }
        return files;
    }

    private static string? Filter(string name, string tagFilter)
    {
        var sb = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length;)
        {
            if (i + 7 <= name.Length && name[i] == '_' && name[i + 1] == '_' && name[i + 5] == '_' && name[i + 6] == '_')
            {
                if (tagFilter.Length != 3 || string.CompareOrdinal(name, i + 2, tagFilter, 0, 3) != 0) return null;
                i += 7;
                continue;
            }
            sb.Append(name[i++]);
        }
        return sb.ToString();
    }

    public static string Write(IEnumerable<PatchFile> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files)
        {
            var wrap = f.Attribute == BlockAttribute.None ? null : f.Attribute.ToString();
            if (wrap != null) sb.Append(wrap).Append(" {\n");
            sb.Append("file ").Append(f.Name).Append(" {\n");
            foreach (var l in f.Lines) sb.Append(l).Append('\n');
            sb.Append("}\n");
            if (wrap != null) sb.Append("}\n");
            sb.Append('\n');
        }
        return sb.Append("\nend\n\n").ToString();
    }
}
