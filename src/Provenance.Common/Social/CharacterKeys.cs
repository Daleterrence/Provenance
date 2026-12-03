using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Provenance.Common.Hook;
using Provenance.Common.IO;
using Serilog;

namespace Provenance.Common.Social;

// the same key and scramble as the hook's peers.c, with the same per-user secret file
public static class CharacterKeys
{
    private const int SecretSize = 32;
    private static readonly Lock Gate = new();
    private static (string Dir, byte[] Bytes, Dictionary<CharacterId, string> Keys)? _secret;
    private static int _said;

    public static string Key(CharacterId id)
    {
        var dir = HookFiles.RequiredDir;
        lock (Gate)
        {
            var s = Load(dir);
            if (!s.Keys.TryGetValue(id, out var key)) s.Keys[id] = key = Key(id, s.Bytes);
            return key;
        }
    }

    internal static string Scramble(CharacterId id) => Scramble(id, Secret);

    internal static CharacterId? Unscramble(string key, string ids)
    {
        if (key.Length != 16 || ids.Length != 24) return null;
        try
        {
            if (Unscramble(key, ids, Secret) is { } id) return id;
            Say("a character from the hook doesn't match this PC's secret, so it's left out");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            Say($"the secret couldn't be read, so the hook's characters are left out ({e.GetType().Name})");
        }
        return null;
    }

    internal static byte[] Secret
    {
        get
        {
            var dir = HookFiles.RequiredDir;
            lock (Gate) return Load(dir).Bytes;
        }
    }

    internal static string NamesCheck => Convert.ToHexStringLower(HMACSHA256.HashData(Secret, "names"u8.ToArray()), 0, 8);

    internal static string Key(CharacterId id, ReadOnlySpan<byte> secret)
    {
        var (ctsid, lo, hi) = Words(id);
        var msg = string.Create(CultureInfo.InvariantCulture, $"chr/{ctsid:x8}/{lo:x8}/{hi:x8}");
        return Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(msg)), 0, 8);
    }

    internal static string Scramble(CharacterId id, ReadOnlySpan<byte> secret)
    {
        var (ctsid, lo, hi) = Words(id);
        var m = Mask(Key(id, secret), secret);
        return string.Create(CultureInfo.InvariantCulture, $"{ctsid ^ m[0]:x8}{lo ^ m[1]:x8}{hi ^ m[2]:x8}");
    }

    internal static CharacterId? Unscramble(string key, string ids, ReadOnlySpan<byte> secret)
    {
        if (key.Length != 16 || ids.Length != 24) return null;
        Span<uint> w = stackalloc uint[3];
        for (int i = 0; i < 3; i++)
            if (!uint.TryParse(ids.AsSpan(i * 8, 8), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out w[i])) return null;
        var m = Mask(key, secret);
        var id = new CharacterId(w[0] ^ m[0], (ulong)(w[2] ^ m[2]) << 32 | (w[1] ^ m[1]));
        return Key(id, secret) == key ? id : null;
    }

    private static void Say(string line)
    {
        if (Interlocked.Exchange(ref _said, 1) == 0) Log.Warning("Character keys: {Line}", line);
    }

    private static (string Dir, byte[] Bytes, Dictionary<CharacterId, string> Keys) Load(string dir)
    {
        if (_secret is { } s && s.Dir == dir) return s;
        var loaded = (dir, LoadSecret(Path.Combine(dir, $"peerkey-{WindowsIdentity.GetCurrent().User!.Value}.bin")),
                      new Dictionary<CharacterId, string>());
        _secret = loaded;
        return loaded;
    }

    private static (uint, uint, uint) Words(CharacterId id) => (id.Ctsid, (uint)id.Ctid, (uint)(id.Ctid >> 32));

    private static uint[] Mask(string key, ReadOnlySpan<byte> secret)
    {
        var mac = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes("mask/" + key));
        return [BinaryPrimitives.ReadUInt32LittleEndian(mac), BinaryPrimitives.ReadUInt32LittleEndian(mac.AsSpan(4)),
                BinaryPrimitives.ReadUInt32LittleEndian(mac.AsSpan(8))];
    }

    private static byte[] LoadSecret(string path)
    {
        if (ReadSecret(path) is { } had) return had;
        var made = RandomNumberGenerator.GetBytes(SecretSize);
        if (AtomicFile.CreateNew(path, made)) return made;
        if (ReadSecret(path) is { } theirs) return theirs;
        AtomicFile.Write(path, made);
        return ReadSecret(path) ?? throw new InvalidDataException($"{path} isn't a secret.");
    }

    private static byte[]? ReadSecret(string path)
    {
        for (int tries = 0; ; tries++)
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                return bytes.Length >= SecretSize ? bytes[..SecretSize] : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (IOException e) when (tries < 5 && e.HResult == unchecked((int)0x80070020)) { Thread.Sleep(20); }
        }
    }
}
