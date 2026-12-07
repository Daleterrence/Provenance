namespace Provenance.Wpf.ViewModels.Shared;

internal static class TextBits
{
    internal static string Seconds(TimeSpan t) => t.TotalSeconds < 60
        ? $"{t.TotalSeconds:0}s"
        : $"{(int)t.TotalMinutes}m {t.Seconds:00}s";

    internal static string Preview(string text, int max)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        if (text.Length <= max) return text;
        var cut = text.LastIndexOf(' ', max);
        return (cut > max / 2 ? text[..cut] : text[..max]).TrimEnd() + "...";
    }

    internal static string OneLine(string s) => s.Replace("\r\n", " ").Replace('\n', ' ');

    internal static string Fill(string line, params string[] fill)
    {
        int from = 0;
        foreach (var f in fill)
        {
            int s = line.IndexOf("%s", from, StringComparison.Ordinal), d = line.IndexOf("%d", from, StringComparison.Ordinal);
            int at = s < 0 ? d : d < 0 ? s : Math.Min(s, d);
            if (at < 0) break;
            line = line[..at] + f + line[(at + 2)..];
            from = at + f.Length;
        }
        return line;
    }
}
