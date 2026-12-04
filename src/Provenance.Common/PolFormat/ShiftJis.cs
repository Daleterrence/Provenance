using System.Text;

namespace Provenance.Common.PolFormat;

public static class ShiftJis
{
    private static readonly Encoding Strict = Encoding.GetEncoding(932, new EncoderReplacementFallback(""), DecoderFallback.ReplacementFallback);

    public static int ByteCount(string text) => text.Sum(Bytes);

    // polcore's own count, whether its table has the character or not
    private static int Bytes(char c) => c == '\r' ? 0 : c < 0x80 ? 1 : 2;

    public static bool HasDoubleByte(string text) =>
        text.Any(c => !char.IsSurrogate(c) && Strict.GetByteCount(new[] { c }) == 2);

    public static string Fit(string text, int bytes)
    {
        int used = 0, i = 0;
        while (i < text.Length)
        {
            int len = char.IsSurrogatePair(text, i) ? 2 : 1;
            int n = Bytes(text[i]) + (len == 2 ? Bytes(text[i + 1]) : 0);
            if (used + n > bytes) break;
            used += n;
            i += len;
        }
        return text[..i];
    }
}
