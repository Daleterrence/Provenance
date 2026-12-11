using System.Text;
using Provenance.Common.Game.ThirdParty;
using Provenance.Common.Security;

namespace Provenance.Common.Game.Windower;

public sealed record ScriptLoad(int Line, string Name, bool Plugin, bool Live, DisableWhy? Note);

// Hook.dll reads a script as raw bytes, so Latin1 keeps every byte and line ending
public sealed class WindowerScript
{
    private sealed record Row(string Text, string Ending);
    private sealed record Command(string Name, bool Plugin);

    private const int MaxRead = 1 << 20;
    private const string Mark = "//", Bom = "\u00EF\u00BB\u00BF";

    private readonly List<Row> rows = [];
    private readonly string top;
    private readonly bool bom;

    public string Path { get; }
    public bool Changed { get; private set; }

    private WindowerScript(string path, string top, byte[] bytes)
    {
        Path = path;
        this.top = top;
        string text = Encoding.Latin1.GetString(bytes);
        bom = text.StartsWith(Bom, StringComparison.Ordinal);
        if (bom) text = text[Bom.Length..];
        for (int start = 0; start < text.Length;)
        {
            int nl = text.IndexOf('\n', start);
            if (nl < 0)
            {
                rows.Add(new(text[start..], ""));
                break;
            }
            int end = nl > start && text[nl - 1] == '\r' ? nl - 1 : nl;
            rows.Add(new(text[start..end], text[end..(nl + 1)]));
            start = nl + 1;
        }
    }

    public static WindowerScript? Open(string path, string windowerDir)
    {
        try
        {
            string full = System.IO.Path.GetFullPath(path), dir = System.IO.Path.GetFullPath(windowerDir);
            if (!PathInside.Contains(dir, full)) return null;
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > MaxRead) return null;
            for (string? at = full; at is not null && at.Length >= dir.Length; at = System.IO.Path.GetDirectoryName(at))
                if (LinkCheck.IsRedirect(at)) return null;
            return new(full, dir, File.ReadAllBytes(full));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    public IReadOnlyList<ScriptLoad> Loads
    {
        get
        {
            var loads = new List<ScriptLoad>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (Commented(i) is { } off) loads.Add(new(i, off.Name, off.Plugin, false, NoteAbove(i)));
                else loads.AddRange(Pieces(rows[i].Text).Select(Read).OfType<Command>().Select(c => new ScriptLoad(i, c.Name, c.Plugin, true, null)));
            }
            return loads;
        }
    }

    public IReadOnlyList<string> Runs =>
        [.. rows.Where(r => !IsComment(r.Text)).SelectMany(r => Pieces(r.Text))
                .Select(p => p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(w => w is [("exec" or "console_exec"), var name] && !name.Contains('"') && !name.Contains('\''))
                .Select(w => w[1])];

    public bool TurnOff(string name, bool plugin, DisableWhy why)
    {
        bool any = false;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (IsComment(rows[i].Text)) continue;
            var (code, tail) = Cut(rows[i].Text);
            var pieces = code.Split(';');
            var mine = pieces.Where(p => Read(p) is { } c && Same(c, name, plugin)).ToList();
            if (mine.Count == 0) continue;
            string eol = rows[i].Ending.Length > 0 ? rows[i].Ending : rows.Select(r => r.Ending).FirstOrDefault(e => e.Length > 0) ?? "\r\n";
            if (pieces.Count(p => p.Trim().Length > 0) == mine.Count) rows[i] = rows[i] with { Text = Mark + rows[i].Text };
            else
            {
                string lead = code[..(code.Length - code.TrimStart().Length)], trail = code[code.TrimEnd().Length..];
                rows[i] = rows[i] with { Text = lead + string.Join(";", pieces.Where(p => !mine.Contains(p))).Trim() + trail + tail };
                rows.Insert(i, new(Mark + string.Join(";", mine.Select(m => m.Trim())), eol));
            }
            if (NoteAbove(i) != why) rows.Insert(i, new(Mark + " " + DisableNote.Text(why, plugin), eol));
            any = Changed = true;
        }
        return any;
    }

    public bool TurnOn(string name, bool plugin, DisableWhy why)
    {
        bool any = false;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (NoteAbove(i) != why || Commented(i) is not { } c || !Same(c, name, plugin)) continue;
            string text = rows[i].Text;
            int at = text.IndexOf(Mark, StringComparison.Ordinal);
            rows[i] = rows[i] with { Text = text[..at] + text[(at + Mark.Length)..] };
            rows.RemoveAt(i - 1);
            any = Changed = true;
        }
        return any;
    }

    public byte[] ToBytes()
    {
        var sb = new StringBuilder(bom ? Bom : "");
        foreach (var r in rows) sb.Append(r.Text).Append(r.Ending);
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    public void Save()
    {
        SafeWrite.Replace(Path, ToBytes(), top, real => File.Exists(real + ".bak") ? SafeWrite.Backup.None : SafeWrite.Backup.Keep,
                          refuse: [System.IO.Path.GetDirectoryName(Path)!]);
        Changed = false;
    }

    private static bool Same(Command c, string name, bool plugin) => c.Plugin == plugin && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsComment(string text) => text.TrimStart().StartsWith(Mark, StringComparison.Ordinal);

    private static (string Code, string Tail) Cut(string text) =>
        text.IndexOf(Mark, StringComparison.Ordinal) is >= 0 and var cut ? (text[..cut], text[cut..]) : (text, "");

    private static string[] Pieces(string text) => IsComment(text) ? [] : Cut(text).Code.Split(';');

    private static Command? Read(string piece)
    {
        var words = piece.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return null;
        string Name(int i) => words[i].Trim('"', '\'');
        var verb = words[0].ToLowerInvariant();
        if (verb is "load" or "plugin_load") return new(Name(1), true);
        return verb == "lua" && words.Length >= 3 && words[1].ToLowerInvariant() is "load" or "l" ? new(Name(2), false) : null;
    }

    private Command? Commented(int i)
    {
        string text = rows[i].Text.TrimStart();
        if (!text.StartsWith(Mark, StringComparison.Ordinal)) return null;
        var loads = Cut(text[Mark.Length..]).Code.Split(';').Where(p => p.Trim().Length > 0).Select(Read).ToList();
        return loads is [{ } first, ..] && loads.All(l => l is not null && Same(l, first.Name, first.Plugin)) ? first : null;
    }

    private DisableWhy? NoteAbove(int i) =>
        i > 0 && rows[i - 1].Text.TrimStart() is var above && above.StartsWith(Mark, StringComparison.Ordinal) ? DisableNote.Read(above[Mark.Length..]) : null;
}

public static class WindowerScripts
{
    private const int MaxDepth = 8, MaxScripts = 64;

    public static IReadOnlyList<WindowerScript> All(string windowerDir)
    {
        var found = new List<WindowerScript>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(windowerDir, Path.Combine(windowerDir, "scripts"), "init.txt", 0, seen, found);
        return found;
    }

    private static void Add(string windowerDir, string scriptsDir, string name, int depth, HashSet<string> seen, List<WindowerScript> found)
    {
        if (depth > MaxDepth || seen.Count >= MaxScripts || PathInside.Collapse(scriptsDir, name) is not { } path) return;
        if (!File.Exists(path)) path += ".txt";
        if (!File.Exists(path) || !seen.Add(path) || WindowerScript.Open(path, windowerDir) is not { } script) return;
        found.Add(script);
        foreach (var next in script.Runs.Distinct(StringComparer.OrdinalIgnoreCase)) Add(windowerDir, scriptsDir, next, depth + 1, seen, found);
    }
}
