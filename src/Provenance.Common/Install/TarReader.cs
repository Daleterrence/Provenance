using System.Text;
using Provenance.Common.Security;

namespace Provenance.Common.Install;

internal static class TarReader
{
    private const int MostPax = 1024 * 1024;

    public static void Extract(Stream tar, string root, Action<long>? progress, CancellationToken ct)
    {
        var head = new byte[512];
        var buf = new byte[1 << 20];
        string? paxPath = null;
        long done = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!ReadFull(tar, head)) throw SeDownload.Refused("the tar ends without its end marker");
            done += head.Length;
            if (head.All(b => b == 0)) return;
            char type = (char)head[156];
            long size = Octal(head, 124, 12);
            var name = Text(head, 0, 100);
            if (head.AsSpan(257, 6).SequenceEqual("ustar\0"u8) && Text(head, 345, 155) is { Length: > 0 } prefix) name = prefix + "/" + name;
            long padding = (512 - size % 512) % 512;
            if (type == 'x')
            {
                if (size > MostPax) throw SeDownload.Refused($"a pax header of {size} bytes");
                var pax = new byte[size];
                if (!ReadFull(tar, pax) || !Skip(tar, padding, buf)) throw SeDownload.Refused("the tar is cut off");
                paxPath = PaxPath(pax) ?? paxPath;
                done += size + padding;
                continue;
            }
            if (type is not ('0' or '\0' or '5')) throw SeDownload.Refused($"an entry of type '{type}' in the tar ({name})");
            var path = paxPath ?? name;
            paxPath = null;
            if (type == '5') path = path.TrimEnd('/');
            var full = Target(root, path);
            if (type == '5') Directory.CreateDirectory(full);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                using var dst = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
                for (long left = size; left > 0;)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = tar.Read(buf, 0, (int)Math.Min(buf.Length, left));
                    if (n == 0) throw SeDownload.Refused($"the tar is cut off in {path}");
                    dst.Write(buf, 0, n);
                    left -= n;
                    progress?.Invoke(done + size - left);
                }
            }
            if (type == '5' && !Skip(tar, size, buf) || !Skip(tar, padding, buf)) throw SeDownload.Refused("the tar is cut off");
            done += size + padding;
            progress?.Invoke(done);
        }
    }

    private static string Target(string root, string path)
    {
        if (path.Length == 0 || path[0] is '/' or '\\' || path.Contains(':') || path.Contains('\\') || path.Split('/').Contains("..") ||
            PathInside.Collapse(root, path) is not { } full)
            throw SeDownload.Refused($"the path '{path}' in the tar");
        return full;
    }

    private static string? PaxPath(byte[] pax)
    {
        string? path = null;
        for (int at = 0; at < pax.Length;)
        {
            int space = Array.IndexOf(pax, (byte)' ', at);
            if (space < 0 || !int.TryParse(Encoding.ASCII.GetString(pax, at, space - at), out int len) || len <= space - at + 1 ||
                len > pax.Length - at || pax[at + len - 1] != '\n')
                throw SeDownload.Refused("a pax header that can't be read");
            var record = Encoding.UTF8.GetString(pax, space + 1, at + len - space - 2);
            if (record.StartsWith("path=", StringComparison.Ordinal)) path = record[5..];
            at += len;
        }
        return path;
    }

    private static long Octal(byte[] head, int at, int len)
    {
        var text = Encoding.ASCII.GetString(head, at, len).Trim(' ', '\0');
        long value = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '7' || value > long.MaxValue / 8) throw SeDownload.Refused($"a size in the tar that isn't octal ({text})");
            value = value * 8 + (c - '0');
        }
        return value;
    }

    private static string Text(byte[] head, int at, int len)
    {
        int end = Array.IndexOf(head, (byte)0, at, len);
        return Encoding.UTF8.GetString(head, at, (end < 0 ? at + len : end) - at);
    }

    private static bool Skip(Stream tar, long count, byte[] buf)
    {
        for (int n; count > 0; count -= n)
            if ((n = tar.Read(buf, 0, (int)Math.Min(buf.Length, count))) == 0) return false;
        return true;
    }

    private static bool ReadFull(Stream tar, byte[] buf)
    {
        int got = 0, n;
        while (got < buf.Length && (n = tar.Read(buf, got, buf.Length - got)) > 0) got += n;
        return got == buf.Length;
    }
}
