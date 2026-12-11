using Provenance.Common.Game.ThirdParty;

namespace Provenance.Common.Game.Ashita;

public sealed partial class AshitaScript
{
    public bool TurnOff(string name, bool plugin, DisableWhy why)
    {
        bool any = false;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string text = lines[i].Text;
            if (!Live(text)) continue;
            var pieces = text.Split(';');
            var mine = pieces.Where(p => LoadsIt(p, name, plugin)).ToList();
            if (mine.Count == 0) continue;
            if (pieces.Count(p => p.Trim(Blank).Length > 0) == mine.Count) Edit(i, "#" + text);
            else
            {
                string lead = text[..(text.Length - text.TrimStart(Blank).Length)], trail = text[text.TrimEnd(Blank).Length..];
                Edit(i, lead + string.Join(";", pieces.Where(p => !mine.Contains(p))).Trim(Blank) + trail);
                Insert(i, "#" + string.Join(";", mine.Select(m => m.Trim(Blank))));
            }
            if (NoteAbove(i) != why) Insert(i, NoteLine(why, plugin));
            any = true;
        }
        return any;
    }

    public bool TurnOn(string name, bool plugin, DisableWhy why)
    {
        bool any = false;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string text = lines[i].Text;
            if (text.Length == 0 || text[0] != '#' || NoteAbove(i) != why) continue;
            var pieces = text[1..].Split(';').Where(p => p.Trim(Blank).Length > 0).ToList();
            if (pieces.Count == 0 || !pieces.All(p => LoadsIt(p, name, plugin))) continue;
            Uncomment(i);
            any = true;
        }
        return any;
    }

    public bool HasLoad(string name, bool plugin) => lines.Any(l => Live(l.Text) && l.Text.Split(';').Any(piece => LoadsIt(piece, name, plugin)));

    public IReadOnlyList<AshitaScript> Family()
    {
        var all = new List<AshitaScript> { this };
        all.AddRange(Analyse().Files.Where(f => f.Value is not null).Select(f => Load(f.Key, scriptsDir)));
        return all;
    }

    private static readonly char[] Blank = [' ', '\t'];

    private static bool Live(string text) => text.Length > 0 && text[0] != '#' && !text.StartsWith("/bind ", StringComparison.Ordinal);

    private static string NoteLine(DisableWhy why, bool plugin) => "# " + DisableNote.Text(why, plugin);

    private static bool LoadsIt(string piece, string name, bool plugin)
    {
        var c = Parse(piece.TrimStart(Blank));
        return c.Verb == Verb.Load && c.Addon != plugin && !c.Name.Contains('"') && !ArgToken().IsMatch(c.Name)
               && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    }

    private DisableWhy? NoteAbove(int i) => i > 0 && lines[i - 1].Text is ['#', .. var body] ? DisableNote.Read(body) : null;

    private void Uncomment(int i)
    {
        bool noted = NoteAbove(i) is not null;
        Edit(i, lines[i].Text[1..]);
        if (noted) lines.RemoveAt(i - 1);
    }
}
