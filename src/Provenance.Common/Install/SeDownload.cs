using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Provenance.Common.PolFormat;
using Provenance.Common.Progress;
using Serilog;

namespace Provenance.Common.Install;

public sealed record SePart(int Index, string Name, long Size, string Sha256);

public sealed record SeManifest(Uri Folder, string PayloadName, string PayloadVersion, long UnpackedBytes, string ArchiveSha256,
                                IReadOnlyList<SePart> Parts)
{
    public long DownloadBytes => Parts.Sum(p => p.Size);
}

public sealed record PartStep(SePart Part, int Index, int Count, long DoneBefore, long Total);

public sealed class DownloadSteps
{
    public Action? Downloading { get; init; }
    public Func<PartStep, IProgress<long>?>? Part { get; init; }
    public Action? Unpacking { get; init; }
    public Func<IProgress<ByteProgress>?>? UnpackProgress { get; init; }
    public Func<IProgress<ByteProgress>?>? CheckProgress { get; init; }
    public Action<DamagedPartException>? Damaged { get; init; }
}

public sealed class DamagedPartException : IOException
{
    public DamagedPartException(string part)
        : base($"The installer part {part} was damaged, so Provenance deleted it. Press Try again to download a fresh copy.")
    {
        Part = part;
        Shown.Mark(this);
    }

    public string Part { get; }
}

public sealed partial class SeDownload
{
    private const string Agent = "FFXIDownloader/1.0";
    private const int ManifestLimit = 16 * 1024 * 1024;
    private const int ManifestTries = 4;

    // the install screen shows a size before the manifest's fetched, this is the US one's
    public const long TypicalDownloadBytes = 6_785_015_270;

    internal const string RefusedText = "Unable to download the installer. Please make sure you're using the latest version of Provenance.";

    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(2);
    internal static TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;

    public SeDownload(HttpClient? http = null)
    {
#pragma warning disable RS0030
        _http = http ?? new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None, ConnectTimeout = TimeSpan.FromSeconds(30),
        }) { Timeout = Timeout.InfiniteTimeSpan };
#pragma warning restore RS0030
    }

    public static Uri ManifestUri(PolRegion region)
    {
        var tag = region switch { PolRegion.Europe => "eu", PolRegion.Japan => "jp", _ => "us" };
        return new Uri($"https://download.playonline.com/installer/{tag}/manifest_{tag}.json");
    }

    internal static InvalidDataException Refused(string why) => Shown.Mark(new InvalidDataException(RefusedText, new InvalidDataException(why)));

    private static HttpRequestMessage Get(Uri url, long from = 0)
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, url);
        msg.Headers.TryAddWithoutValidation("User-Agent", Agent);
        if (from > 0) msg.Headers.Range = new RangeHeaderValue(from, null);
        return msg;
    }

    public async Task<SeManifest> ManifestAsync(PolRegion region, CancellationToken ct)
    {
        var url = ManifestUri(region);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return Parse(url, await FetchManifestAsync(url, ct));
            }
            catch (Exception e) when (attempt < ManifestTries && e is HttpRequestException or IOException or TimeoutException && e is not InvalidDataException)
            {
                Log.Warning("Square Enix's install manifest didn't come (try {Attempt}): {Reason}", attempt, e.Message);
                await Task.Delay(RetryDelay, ct);
            }
        }
    }

    private async Task<byte[]> FetchManifestAsync(Uri url, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var msg = Get(url);
            using var res = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            res.EnsureSuccessStatusCode();
            if (res.Content.Headers.ContentLength > ManifestLimit) throw Refused("the manifest is over 16 MiB");
            await using var src = await res.Content.ReadAsStreamAsync(limit.Token);
            using var body = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = await src.ReadAsync(buf, limit.Token)) > 0)
            {
                body.Write(buf, 0, n);
                if (body.Length > ManifestLimit) throw Refused("the manifest is over 16 MiB");
            }
            return body.ToArray();
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Square Enix's download server didn't send the install manifest within 60s", e);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*(?<!\\.)$")]
    private static partial Regex PlainName();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();

    internal static SeManifest Parse(Uri url, byte[] json)
    {
        JsonElement m;
        try
        {
            using var doc = JsonDocument.Parse(json);
            m = doc.RootElement.Clone();
        }
        catch (JsonException e) { throw Refused($"the manifest isn't JSON ({e.Message})"); }
        try
        {
            if (m.GetProperty("formatVersion").GetInt32() is var format and not 1) throw Refused($"formatVersion is {format}, not 1");
            if (m.GetProperty("archive").GetString() is var archive and not "tar") throw Refused($"the archive is {archive}, not tar");
            if (m.GetProperty("compression").GetString() is var compression and not "lzms-block") throw Refused($"the compression is {compression}, not lzms-block");
            var list = m.GetProperty("parts").EnumerateArray().ToList();
            if (list.Count is < 1 or > 99) throw Refused($"the manifest has {list.Count} parts");
            var parts = new List<SePart>();
            foreach (var p in list)
            {
                int index = p.GetProperty("index").GetInt32();
                var name = p.GetProperty("name").GetString() ?? "";
                long size = p.GetProperty("size").GetInt64();
                var sha = p.GetProperty("sha256").GetString() ?? "";
                if (index != parts.Count + 1) throw Refused($"part {parts.Count + 1} has the index {index}");
                if (!PlainName().IsMatch(name) || DeviceName().IsMatch(name) || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    parts.Any(q => q.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw Refused($"part {index} has the name '{name}'");
                if (size <= 0 || !IsSha256(sha)) throw Refused($"part {index} has the size {size} and the hash '{sha}'");
                parts.Add(new SePart(index, name, size, sha));
            }
            var archiveSha = m.GetProperty("archiveSha256").GetString() ?? "";
            if (!IsSha256(archiveSha)) throw Refused($"the archive's hash is '{archiveSha}'");
            return new SeManifest(new Uri(url, "."), m.GetProperty("payloadName").GetString() ?? "", m.GetProperty("payloadVersion").GetString() ?? "",
                                  Math.Max(0, m.GetProperty("totalUncompressedSize").GetInt64()), archiveSha, parts);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Refused($"the manifest is missing a field, or has one of the wrong type ({e.Message})");
        }
    }

    private static bool IsSha256(string s) => s.Length == 64 && s.All(Uri.IsHexDigit);

    public async Task<string> DownloadAndUnpackAsync(SeManifest manifest, string partsDir, string unpackedDir, DownloadSteps steps, CancellationToken ct)
    {
        var parts = manifest.Parts;
        long total = manifest.DownloadBytes;
        StampParts(partsDir, manifest.ArchiveSha256);
        var checkedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int attempt = 1; ; attempt++)
        {
            steps.Downloading?.Invoke();
            long doneBefore = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                var progress = steps.Part?.Invoke(new PartStep(parts[i], i, parts.Count, doneBefore, total));
                if (await DownloadPartAsync(manifest, parts[i], partsDir, progress, ct)) checkedParts.Add(parts[i].Name);
                doneBefore += parts[i].Size;
            }
            steps.Unpacking?.Invoke();
            var check = steps.CheckProgress?.Invoke();
            try
            {
                await Task.Run(() => CheckParts(parts, partsDir, checkedParts, check, ct), ct);
            }
            catch (DamagedPartException e) when (attempt < 2)
            {
                steps.Damaged?.Invoke(e);
                continue;
            }
            var unpack = steps.UnpackProgress?.Invoke();
            return await Task.Run(() => Unpack(manifest, partsDir, unpackedDir, unpack, ct), ct);
        }
    }

    // a new SE build keeps the part names and sizes, so its old parts would only fail the hash one Try again at a time
    private static void StampParts(string dir, string build)
    {
        var stamp = Path.Combine(dir, "build.sha256");
        if (Directory.Exists(dir) && !(File.Exists(stamp) && File.ReadAllText(stamp).Trim().Equals(build, StringComparison.OrdinalIgnoreCase)))
            Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        File.WriteAllText(stamp, build);
    }

    private async Task<bool> DownloadPartAsync(SeManifest manifest, SePart part, string dir, IProgress<long>? bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, part.Name);
        if (File.Exists(dest) && new FileInfo(dest).Length == part.Size)
        {
            bytes?.Report(part.Size);
            return false;
        }
        var partial = dest + ".part";
        long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have > part.Size) { File.Delete(partial); have = 0; }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[1 << 20];
        int n;
        if (have == part.Size)
        {
            await using (var whole = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                while ((n = await whole.ReadAsync(buf, ct)) > 0) sha.AppendData(buf, 0, n);
            bytes?.Report(part.Size);
            Verify(part, sha, partial, dest);
            return true;
        }
        if (have > 0)
            await using (var kept = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
                while ((n = await kept.ReadAsync(buf, ct)) > 0) sha.AppendData(buf, 0, n);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var msg = Get(new Uri(manifest.Folder, part.Name), have);
            idle.CancelAfter(IdleTimeout);
            using var res = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0)
            {
                File.Delete(partial);
                return await DownloadPartAsync(manifest, part, dir, bytes, ct);
            }
            res.EnsureSuccessStatusCode();
            bool resumed = have > 0 && res.StatusCode == HttpStatusCode.PartialContent &&
                           res.Content.Headers.ContentRange is { From: { } from, Length: { } length } && from == have && length == part.Size;
            if (!resumed && have > 0)
            {
                sha.GetHashAndReset();
                have = 0;
            }
            if (res.Content.Headers.ContentLength != part.Size - have)
                throw Refused($"the server's size for {part.Name} ({res.Content.Headers.ContentLength?.ToString() ?? "none"}) isn't the manifest's ({part.Size - have} of {part.Size})");
            await using var src = await res.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(partial, resumed ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
            dst.Seek(have, SeekOrigin.Begin);
            long done = have;
            while (true)
            {
                idle.CancelAfter(IdleTimeout);
                n = await src.ReadAsync(buf, idle.Token);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (n == 0) break;
                if (done + n > part.Size) throw Refused($"the server sent more of {part.Name} than its size, {part.Size}");
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                sha.AppendData(buf, 0, n);
                done += n;
                bytes?.Report(done);
            }
            if (done != part.Size) throw new IOException($"{part.Name} stopped at {done:N0} of {part.Size:N0} bytes");
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{part.Name} stopped downloading, nothing came for {IdleTimeout.TotalSeconds:0}s", e);
        }
        Verify(part, sha, partial, dest);
        return true;
    }

    private static void Verify(SePart part, IncrementalHash sha, string partial, string dest)
    {
        if (!Convert.ToHexString(sha.GetHashAndReset()).Equals(part.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partial);
            throw new DamagedPartException(part.Name);
        }
        File.Move(partial, dest, overwrite: true);
    }

    private static void CheckParts(IReadOnlyList<SePart> parts, string dir, ISet<string> checkedParts, IProgress<ByteProgress>? progress, CancellationToken ct)
    {
        var left = parts.Where(p => !checkedParts.Contains(p.Name)).ToList();
        long total = left.Sum(p => p.Size), done = 0;
        var buf = new byte[1 << 20];
        foreach (var part in left)
        {
            var path = Path.Combine(dir, part.Name);
            bool good;
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                int n;
                while ((n = file.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha.AppendData(buf, 0, n);
                    done += n;
                    progress?.Report(new ByteProgress(done, total));
                }
                good = file.Length == part.Size && Convert.ToHexString(sha.GetHashAndReset()).Equals(part.Sha256, StringComparison.OrdinalIgnoreCase);
            }
            if (!good)
            {
                File.Delete(path);
                throw new DamagedPartException(part.Name);
            }
            checkedParts.Add(part.Name);
        }
    }

    private static string Unpack(SeManifest manifest, string partsDir, string unpackedDir, IProgress<ByteProgress>? progress, CancellationToken ct)
    {
        // emptied first so only what this run unpacked ever runs elevated
        if (Directory.Exists(unpackedDir)) Directory.Delete(unpackedDir, recursive: true);
        Directory.CreateDirectory(unpackedDir);
        using var joined = new JoinedParts(manifest.Parts.Select(p => Path.Combine(partsDir, p.Name)).ToList());
        using (var fxpk = new FxpkReader(joined))
        {
            TarReader.Extract(fxpk, unpackedDir, done => progress?.Report(new ByteProgress(done, Math.Max(done, manifest.UnpackedBytes))), ct);
            fxpk.CopyTo(Stream.Null);
        }
        if (!joined.Sha256().Equals(manifest.ArchiveSha256, StringComparison.OrdinalIgnoreCase)) throw Refused("the archive's SHA256 isn't the manifest's");
        if (File.Exists(Path.Combine(unpackedDir, "FFXISetup.exe"))) return unpackedDir;
        return Directory.GetDirectories(unpackedDir).FirstOrDefault(d => File.Exists(Path.Combine(d, "FFXISetup.exe")))
               ?? throw Refused("the unpacked installer has no FFXISetup.exe");
    }

    private sealed class JoinedParts(IReadOnlyList<string> paths) : Stream
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private FileStream? _current;
        private int _next;

        public string Sha256() => Convert.ToHexString(_sha.GetHashAndReset());

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                if (_current is null)
                {
                    if (_next == paths.Count) return 0;
                    _current = new FileStream(paths[_next++], FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
                }
                int n = _current.Read(buffer);
                if (n > 0)
                {
                    _sha.AppendData(buffer[..n]);
                    return n;
                }
                _current.Dispose();
                _current = null;
            }
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            _current?.Dispose();
            _sha.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
