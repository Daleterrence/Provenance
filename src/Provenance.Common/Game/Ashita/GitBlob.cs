using System.Security.Cryptography;
using System.Text;

namespace Provenance.Common.Game.Ashita;

public static class GitBlob
{
    public static string Fingerprint(ReadOnlySpan<byte> bytes)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"));
        sha.AppendData(bytes);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public static string? OfFile(string path)
    {
        try { return File.Exists(path) ? Fingerprint(File.ReadAllBytes(path)) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
