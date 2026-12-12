using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace Provenance.Common.Game.Ashita;

public sealed record AshitaRepo(Uri Api, Uri Raw)
{
    public static AshitaRepo Default { get; } =
        new(new Uri("https://api.github.com/repos/AshitaXI/Ashita-v4beta/"), new Uri("https://raw.githubusercontent.com/AshitaXI/Ashita-v4beta/"));
}

public sealed record AshitaTreeEntry(string Path, string Sha, long Size);

public sealed record AshitaTree(string Sha, IReadOnlyList<AshitaTreeEntry> Files);

public enum AshitaFailure { None, RateLimited, GitHubDown, NoConnection, Broken }

public sealed record AshitaCheck(AshitaFailure Failure, AshitaTree? Tree, string? ETag, DateTimeOffset? RetryAt);

public sealed class AshitaGitHub : IDisposable
{
    private const string Branch = "main";
    private const int MaxRedirects = 3;
    private const long MaxBytes = 16 * 1024 * 1024;

    internal TimeSpan RequestLimit { get; init; } = TimeSpan.FromSeconds(45);

    private readonly HttpClient _http;
    private readonly AshitaRepo _repo;
    private readonly HashSet<string> _hosts;

    public AshitaGitHub(HttpMessageHandler? handler = null, AshitaRepo? repo = null)
    {
        _repo = repo ?? AshitaRepo.Default;
        _hosts = new(StringComparer.OrdinalIgnoreCase) { _repo.Api.Host, _repo.Raw.Host };
        _http = handler is not null ? new HttpClient(handler, disposeHandler: false)
              : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
        _http.Timeout = Timeout.InfiniteTimeSpan;
        HttpAgent.Set(_http);
    }

    public async Task<AshitaCheck> TreeAsync(string? etag, AshitaTree? cached, CancellationToken ct)
    {
        var uri = new Uri(_repo.Api, $"git/trees/{Branch}?recursive=1");
        var (failure, body, headers, retryAt) = await GetAsync(uri, cached is not null ? etag : null, api: true, ct);
        if (failure != AshitaFailure.None) return new(failure, null, null, retryAt);
        if (body is null) return new(AshitaFailure.None, cached, etag, null);
        var tree = Parse(body);
        return tree is null ? new(AshitaFailure.Broken, null, null, null) : new(AshitaFailure.None, tree, headers?.ETag?.ToString(), null);
    }

    public async Task<(AshitaFailure Failure, byte[]? Bytes, DateTimeOffset? RetryAt)> FileAsync(string path, CancellationToken ct)
    {
        var uri = new Uri(_repo.Raw, Branch + "/" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)));
        var (failure, body, _, retryAt) = await GetAsync(uri, null, api: false, ct);
        return (failure == AshitaFailure.None && body is null ? AshitaFailure.Broken : failure, body, retryAt);
    }

    internal static AshitaTree? Parse(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.TryGetProperty("truncated", out var cut) && cut.ValueKind == JsonValueKind.True) return null;
            if (!root.TryGetProperty("sha", out var sha) || !root.TryGetProperty("tree", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return null;
            var files = new List<AshitaTreeEntry>();
            foreach (var e in entries.EnumerateArray())
            {
                if (e.GetProperty("type").GetString() != "blob" || e.GetProperty("mode").GetString() is not ("100644" or "100755")) continue;
                var path = e.GetProperty("path").GetString();
                var blob = e.GetProperty("sha").GetString();
                if (string.IsNullOrEmpty(path) || blob is not { Length: 40 }) return null;
                files.Add(new AshitaTreeEntry(path, blob.ToLowerInvariant(), e.TryGetProperty("size", out var s) ? s.GetInt64() : 0));
            }
            return new AshitaTree(sha.GetString() ?? "", files);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return null; }
    }

    private async Task<(AshitaFailure, byte[]?, HttpResponseHeaders?, DateTimeOffset?)> GetAsync(Uri uri, string? etag, bool api, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestLimit);
        try
        {
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                if (api)
                {
                    req.Headers.Accept.ParseAdd("application/vnd.github+json");
                    req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
                }
                if (etag is not null) req.Headers.TryAddWithoutValidation("If-None-Match", etag);
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                int code = (int)resp.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308)
                {
                    if (resp.Headers.Location is not { } to) return (AshitaFailure.Broken, null, null, null);
                    uri = to.IsAbsoluteUri ? to : new Uri(uri, to);
                    if (uri.Scheme != Uri.UriSchemeHttps || !_hosts.Contains(uri.Host)) return (AshitaFailure.Broken, null, null, null);
                    continue;
                }
                if (resp.StatusCode == HttpStatusCode.NotModified) return (AshitaFailure.None, null, resp.Headers, null);
                if (RateLimit(resp) is { } retryAt) return (AshitaFailure.RateLimited, null, null, retryAt);
                if (code >= 500 || code == 429 || resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout) return (AshitaFailure.GitHubDown, null, null, null);
                if (!resp.IsSuccessStatusCode) return (AshitaFailure.Broken, null, null, null);
                if (resp.Content.Headers.ContentLength > MaxBytes) return (AshitaFailure.Broken, null, null, null);
                var body = await ReadCapped(resp.Content, limit);
                return body is null ? (AshitaFailure.Broken, null, null, null) : (AshitaFailure.None, body, resp.Headers, null);
            }
            return (AshitaFailure.Broken, null, null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (AshitaFailure.GitHubDown, null, null, null); }
        catch (HttpRequestException e) when (Unreachable(e)) { return (AshitaFailure.NoConnection, null, null, null); }
        catch (HttpRequestException) { return (AshitaFailure.GitHubDown, null, null, null); }
        catch (IOException) { return (AshitaFailure.GitHubDown, null, null, null); }
    }

    internal static DateTimeOffset? RateLimit(HttpResponseMessage resp)
    {
        bool limited = (int)resp.StatusCode == 429
                       || resp.StatusCode == HttpStatusCode.Forbidden && (Header(resp, "x-ratelimit-remaining") == "0" || resp.Headers.RetryAfter is not null);
        if (!limited) return null;
        if (resp.Headers.RetryAfter is { } after && (after.Date ?? DateTimeOffset.UtcNow + after.Delta) is { } at) return at;
        return long.TryParse(Header(resp, "x-ratelimit-reset"), out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
    }

    private static string? Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault() : null;

    internal static bool Unreachable(HttpRequestException e) =>
        e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError || e.InnerException is SocketException;

    private async Task<byte[]?> ReadCapped(HttpContent content, CancellationTokenSource limit)
    {
        await using var stream = await content.ReadAsStreamAsync(limit.Token);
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

    public void Dispose() => _http.Dispose();
}
