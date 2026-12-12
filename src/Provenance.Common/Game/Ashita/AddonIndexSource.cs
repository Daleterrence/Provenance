using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Provenance.Common.IO;
using Provenance.Common.Mirror;

namespace Provenance.Common.Game.Ashita;

public sealed record IndexLoad(AddonIndex? Index, DateTimeOffset? Fetched, bool FromCache, AshitaFailure Failure, DateTimeOffset? RetryAt);

public sealed class AddonIndexSource
{
    public static readonly Uri DefaultAddress = new("https://addons.provenancexi.app/ashita/index.signed");
    private const long MaxBytes = 32 * 1024 * 1024;

    private sealed record Saved(string? ETag, DateTimeOffset Fetched);

    private readonly string _cacheDir;
    private readonly HttpMessageHandler? _handler;
    private readonly Uri _address;
    private readonly IReadOnlyDictionary<string, ECDsa> _trusted;

    internal TimeSpan RequestLimit { get; init; } = TimeSpan.FromSeconds(45);

    public AddonIndexSource(string cacheDir, HttpMessageHandler? handler = null, Uri? address = null, IReadOnlyDictionary<string, ECDsa>? trusted = null)
    {
        _cacheDir = cacheDir;
        _handler = handler;
        _address = address ?? DefaultAddress;
        _trusted = trusted ?? MirrorKeys.Trusted;
    }

    public static AddonIndexSource? Default() => AppPaths.UserData is { } data ? new(Path.Combine(data, "ashita-index")) : null;

    private string BlobFile => Path.Combine(_cacheDir, "index.signed");
    private string SavedFile => Path.Combine(_cacheDir, "index.json");

    public async Task<IndexLoad> LoadAsync(CancellationToken ct)
    {
        var (cached, saved) = ReadCache();
        var (failure, body, etag, retryAt) = await FetchAsync(cached is not null ? saved?.ETag : null, ct);
        if (failure == AshitaFailure.None && body is null && cached is not null)
        {
            var now = DateTimeOffset.UtcNow;
            try { AtomicFile.Write(SavedFile, JsonSerializer.SerializeToUtf8Bytes(new Saved(etag, now))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return new(cached, now, false, AshitaFailure.None, null);
        }
        if (failure == AshitaFailure.None && body is not null)
        {
            if (AddonIndexCodec.TryOpen(body, _trusted) is { } fresh)
            {
                var now = DateTimeOffset.UtcNow;
                try
                {
                    Directory.CreateDirectory(_cacheDir);
                    AtomicFile.Write(BlobFile, body);
                    AtomicFile.Write(SavedFile, JsonSerializer.SerializeToUtf8Bytes(new Saved(etag, now)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                return new(fresh, now, false, AshitaFailure.None, null);
            }
            failure = AshitaFailure.Broken;
        }
        return cached is not null ? new(cached, saved?.Fetched, true, AshitaFailure.None, null) : new(null, null, false, failure, retryAt);
    }

    private (AddonIndex?, Saved?) ReadCache()
    {
        try
        {
            if (!File.Exists(BlobFile) || AddonIndexCodec.TryOpen(File.ReadAllBytes(BlobFile), _trusted) is not { } index) return (null, null);
            Saved? saved = null;
            try { saved = JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(SavedFile)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return (index, saved ?? new Saved(null, File.GetLastWriteTimeUtc(BlobFile)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null); }
    }

    private async Task<(AshitaFailure, byte[]?, string?, DateTimeOffset?)> FetchAsync(string? etag, CancellationToken ct)
    {
        using var http = _handler is not null ? new HttpClient(_handler, disposeHandler: false)
                       : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
        http.Timeout = Timeout.InfiniteTimeSpan;
        HttpAgent.Set(http);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestLimit);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _address);
            if (etag is not null) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            int code = (int)resp.StatusCode;
            if (resp.StatusCode == HttpStatusCode.NotModified) return (AshitaFailure.None, null, etag, null);
            if (AshitaGitHub.RateLimit(resp) is { } retryAt) return (AshitaFailure.RateLimited, null, null, retryAt);
            if (code >= 500 || code == 429 || resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout) return (AshitaFailure.GitHubDown, null, null, null);
            if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > MaxBytes) return (AshitaFailure.Broken, null, null, null);
            await using var stream = await resp.Content.ReadAsStreamAsync(limit.Token);
            var body = await ReadCapped(stream, limit);
            return body is null ? (AshitaFailure.Broken, null, null, null) : (AshitaFailure.None, body, resp.Headers.ETag?.ToString(), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (AshitaFailure.GitHubDown, null, null, null); }
        catch (HttpRequestException e) when (AshitaGitHub.Unreachable(e)) { return (AshitaFailure.NoConnection, null, null, null); }
        catch (Exception e) when (e is HttpRequestException or IOException) { return (AshitaFailure.GitHubDown, null, null, null); }
    }

    private async Task<byte[]?> ReadCapped(Stream stream, CancellationTokenSource limit)
    {
        using var buf = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(chunk, limit.Token)) > 0)
        {
            if (buf.Length + n > MaxBytes) return null;
            buf.Write(chunk, 0, n);
            limit.CancelAfter(RequestLimit);
        }
        return buf.ToArray();
    }
}
