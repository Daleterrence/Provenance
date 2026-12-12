using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Provenance.Common.IO;
using Serilog;

namespace Provenance.Common.Game.Ashita;

public enum AddonApply { Updated, InUse, Failed, Unfinished }

public sealed record AddonUpdateResult(AddonApply Applied, AshitaFailure Failure, DateTimeOffset? RetryAt);

public sealed class AshitaAddonUpdater
{
    private const string AshitaRepo = "AshitaXI/Ashita-v4beta";
    private const int MaxRedirects = 3;
    private const long MaxFile = 64L << 20, MaxZip = 512L << 20;
    private static readonly HashSet<string> GitHubHosts = new(StringComparer.OrdinalIgnoreCase)
        { "raw.githubusercontent.com", "codeload.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };

    private sealed record Op(string Target, string? Staged, string? Backup, string? NewSha, string Keep, string? WasSha);

    private sealed record Change(string Dir, string Keep, IndexedRepo Repo, IndexedAddon Addon, AddonVersion Have, AddonVersion Newest);

    private sealed class Refused(AshitaFailure failure, DateTimeOffset? retryAt = null) : Exception
    {
        public AshitaFailure Failure { get; } = failure;
        public DateTimeOffset? RetryAt { get; } = retryAt;
    }

    private readonly string _stateDir;
    private readonly HttpMessageHandler? _handler;

    public AshitaAddonUpdater(string stateDir, HttpMessageHandler? handler = null)
    {
        _stateDir = stateDir;
        _handler = handler;
    }

    internal int RawLimit { get; init; } = 8;
    internal TimeSpan RequestLimit { get; init; } = TimeSpan.FromSeconds(45);
    internal TimeSpan RestoreWait { get; init; } = TimeSpan.FromMilliseconds(250);
    internal Action<string>? BeforeMove { get; set; }
    internal Action<string>? BeforeRestore { get; set; }

    public static AshitaAddonUpdater? Default() => AppPaths.UserData is { } data ? new(Path.Combine(data, "ashita-addons")) : null;

    private string WorkDir => Path.Combine(_stateDir, "work");
    private string StagedDir => Path.Combine(WorkDir, "staged");
    private string WorkBackup => Path.Combine(WorkDir, "backup");
    private string Journal => Path.Combine(_stateDir, "journal.json");
    private string KeptDir => Path.Combine(_stateDir, "backup");

    private static AddonUpdateResult Result(AddonApply applied, AshitaFailure failure = AshitaFailure.None, DateTimeOffset? retryAt = null) => new(applied, failure, retryAt);

    public async Task<AddonUpdateResult> AddonAsync(string addonDir, AddonMatch match, CancellationToken ct)
    {
        if (match is not { State: UpdateState.UpdateAvailable, Repo: { } repo, Addon: { } addon, Have: { } have, Newest: { } newest })
            return Result(AddonApply.Failed, AshitaFailure.Broken);
        addonDir = Path.GetFullPath(addonDir);
        using var hold = TryHold();
        if (hold is null) return Result(AddonApply.Failed, AshitaFailure.Broken);
        if (!RecoverHeld()) return Result(AddonApply.Unfinished, AshitaFailure.Broken);

        var changes = new List<Change>();
        if (repo.FullName.Equals(AshitaRepo, StringComparison.OrdinalIgnoreCase) && !addon.Name.Equals("libs", StringComparison.OrdinalIgnoreCase)
            && repo.Addons.FirstOrDefault(a => a.Name.Equals("libs", StringComparison.OrdinalIgnoreCase)) is { } libsAddon
            && Path.Combine(Path.GetDirectoryName(addonDir)!, "libs") is var libsDir && Directory.Exists(libsDir))
        {
            var libs = new AddonLookup(new AddonIndex(DateTimeOffset.MinValue, [repo with { Addons = [libsAddon] }])).Addon(libsDir);
            if (libs is { State: UpdateState.UpdateAvailable, Have: { } lh, Newest: { } ln }) changes.Add(new(libsDir, Path.Combine(Slot(libsDir), "libs"), repo, libsAddon, lh, ln));
            else if (libs.State == UpdateState.ChangedHere) Log.Information("Ashita addon update: {Name} left alone, it's changed on this PC", "libs");
        }
        changes.Add(new(addonDir, Path.Combine(Slot(addonDir), Path.GetFileName(addonDir)), repo, addon, have, newest));

        try
        {
            DropWork();
            var ops = new List<Op>();
            var zips = new Dictionary<string, string>();
            foreach (var change in changes) ops.AddRange(await StageAsync(change, ops.Count, zips, ct));
            if (ops.Count == 0) return Result(AddonApply.Failed, AshitaFailure.Broken);
            return Apply(ops);
        }
        catch (Refused r)
        {
            DropWork();
            return Result(AddonApply.Failed, r.Failure, r.RetryAt);
        }
        catch (OperationCanceledException)
        {
            DropWork();
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DropWork();
            return Result(AddonApply.Failed, AshitaFailure.Broken);
        }
    }

    public async Task<AddonUpdateResult> PluginAsync(string dllPath, PluginMatch match, double coreInterface, CancellationToken ct)
    {
        if (match is not { State: UpdateState.UpdateAvailable, Newest: { } newest }) return Result(AddonApply.Failed, AshitaFailure.Broken);
        dllPath = Path.GetFullPath(dllPath);
        using var hold = TryHold();
        if (hold is null) return Result(AddonApply.Failed, AshitaFailure.Broken);
        if (!RecoverHeld()) return Result(AddonApply.Unfinished, AshitaFailure.Broken);
        if (AshitaFiles.InUse(dllPath)) return Result(AddonApply.InUse);
        if (match.Have is not { } had || !Same(dllPath, had.Sha)) return Result(AddonApply.Failed, AshitaFailure.Broken);

        try
        {
            DropWork();
            byte[] bytes;
            using (var ms = new MemoryStream())
            {
                await DownloadAsync(new Uri(newest.Url), ms, newest.PathInZip is null ? MaxFile : MaxZip, ct);
                bytes = newest.PathInZip is { } inZip ? FromZip(ms, inZip) : ms.ToArray();
            }
            if (GitBlob.Fingerprint(bytes) != newest.Sha) throw new Refused(AshitaFailure.Broken);
            var name = Path.GetFileNameWithoutExtension(dllPath);
            var was = AshitaPlugins.Read(File.ReadAllBytes(dllPath), dllPath, name, coreInterface);
            var now = AshitaPlugins.Read(bytes, dllPath, name, coreInterface);
            if (was is null || now is null || now.Kind != was.Kind || now.InterfaceVersion is not { } i || Math.Abs(i - coreInterface) > 0.001)
                throw new Refused(AshitaFailure.Broken);

            var staged = Path.Combine(StagedDir, "0");
            Directory.CreateDirectory(StagedDir);
            await File.WriteAllBytesAsync(staged, bytes, ct);
            return Apply([new Op(dllPath, staged, Path.Combine(WorkBackup, "0"), newest.Sha, Path.Combine(Slot(dllPath), name, Path.GetFileName(dllPath)), had.Sha)]);
        }
        catch (Refused r)
        {
            DropWork();
            return Result(AddonApply.Failed, r.Failure, r.RetryAt);
        }
        catch (OperationCanceledException)
        {
            DropWork();
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            DropWork();
            return Result(AddonApply.Failed, AshitaFailure.Broken);
        }
    }

    private async Task<List<Op>> StageAsync(Change c, int first, Dictionary<string, string> zips, CancellationToken ct)
    {
        var fetch = new List<(string Path, string Sha, string Target, string? Was)>();
        var ops = new List<Op>();
        var have = new Dictionary<string, string>(c.Have.Files, StringComparer.OrdinalIgnoreCase);
        var newest = new HashSet<string>(c.Newest.Files.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (path, sha) in c.Newest.Files)
        {
            if (AddonPaths.Inside(c.Dir, path) is not { } target) continue;
            if (!File.Exists(target)) fetch.Add((path, sha, target, null));
            else if (!Same(target, sha) && have.TryGetValue(path, out var had) && Same(target, had)) fetch.Add((path, sha, target, had));
        }
        foreach (var (path, had) in c.Have.Files)
            if (!newest.Contains(path) && AddonPaths.Inside(c.Dir, path) is { } target && File.Exists(target) && Same(target, had))
                ops.Add(new Op(target, null, Path.Combine(WorkBackup, (first + ops.Count).ToString()), null, Path.Combine(c.Keep, path), had));

        Directory.CreateDirectory(StagedDir);
        var folder = c.Addon.Folder.Length > 0 ? c.Addon.Folder + "/" : "";
        string? zip = null;
        if (fetch.Count > RawLimit && !zips.TryGetValue(c.Newest.Commit, out zip))
        {
            zip = zips[c.Newest.Commit] = Path.Combine(WorkDir, c.Newest.Commit + ".zip");
            await using var file = File.Create(zip);
            await DownloadAsync(new Uri($"https://codeload.github.com/{c.Repo.Owner}/{c.Repo.Name}/zip/{c.Newest.Commit}"), file, MaxZip, ct);
        }
        using var archive = zip is not null ? ZipFile.OpenRead(zip) : null;
        foreach (var (path, sha, target, was) in fetch)
        {
            byte[] bytes;
            if (archive is not null)
                bytes = Entry(archive, folder + path) ?? throw new Refused(AshitaFailure.Broken);
            else
            {
                using var ms = new MemoryStream();
                var url = $"https://raw.githubusercontent.com/{c.Repo.Owner}/{c.Repo.Name}/{c.Newest.Commit}/" +
                          string.Join('/', (folder + path).Split('/').Select(Uri.EscapeDataString));
                await DownloadAsync(new Uri(url), ms, MaxFile, ct);
                bytes = ms.ToArray();
            }
            if (GitBlob.Fingerprint(bytes) != sha) throw new Refused(AshitaFailure.Broken);
            var n = (first + ops.Count).ToString();
            var staged = Path.Combine(StagedDir, n);
            await File.WriteAllBytesAsync(staged, bytes, ct);
            ops.Add(new Op(target, staged, Path.Combine(WorkBackup, n), sha, Path.Combine(c.Keep, path), was));
        }
        return ops;
    }

    private AddonUpdateResult Apply(List<Op> ops)
    {
        if (ops.Any(o => AshitaFiles.InUse(o.Target)))
        {
            DropWork();
            return Result(AddonApply.InUse);
        }
        if (ops.Any(o => o.WasSha is { } was ? !Same(o.Target, was) : File.Exists(o.Target)))
        {
            DropWork();
            return Result(AddonApply.Failed, AshitaFailure.Broken);
        }
        AtomicFile.Write(Journal, JsonSerializer.SerializeToUtf8Bytes(ops));
        var done = new List<(Op Op, bool BackedUp, bool Placed)>();
        var made = new List<string>();
        try
        {
            foreach (var op in ops)
            {
                bool backedUp = false;
                if (File.Exists(op.Target))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(op.Backup)!);
                    BeforeMove?.Invoke(op.Target);
                    AshitaFiles.ClearReadOnly(op.Target);
                    File.Move(op.Target, op.Backup!);
                    backedUp = true;
                }
                done.Add((op, backedUp, false));
                if (op.Staged is null) continue;
                AshitaFiles.MakeFolders(Path.GetDirectoryName(op.Target)!, made);
                BeforeMove?.Invoke(op.Target);
                File.Move(op.Staged, op.Target);
                done[^1] = (op, backedUp, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!Restore(done, made)) return Result(AddonApply.Unfinished, AshitaFailure.Broken);
            TryDelete(Journal);
            DropWork();
            return Result(AddonApply.Failed, AshitaFailure.Broken);
        }

        if (!TryDelete(Journal))
        {
            if (!Restore(done, made)) return Result(AddonApply.Unfinished, AshitaFailure.Broken);
            DropWork();
            return Result(AddonApply.Failed, AshitaFailure.Broken);
        }
        foreach (var keep in ops.Select(o => Path.Combine(o.Keep.Split(Path.DirectorySeparatorChar, '/')[..2])).Distinct(StringComparer.OrdinalIgnoreCase))
            AshitaFiles.TryDeleteDir(Path.Combine(KeptDir, keep));
        foreach (var (op, backedUp, _) in done.Where(d => d.BackedUp))
        {
            try
            {
                var to = Path.Combine(KeptDir, op.Keep);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(op.Backup!, to, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        DropWork();
        return Result(AddonApply.Updated);
    }

    public bool Recover()
    {
        using var hold = TryHold();
        return hold is not null && RecoverHeld();
    }

    private bool RecoverHeld()
    {
        if (!File.Exists(Journal))
        {
            DropWork();
            return true;
        }
        List<Op>? ops;
        try { ops = JsonSerializer.Deserialize<List<Op>>(File.ReadAllBytes(Journal)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        catch (JsonException) { ops = null; }
        if (ops is null) return SetAside();
        foreach (var op in Enumerable.Reverse(ops))
        {
            try
            {
                if (op.Backup is { } backup && File.Exists(backup)) File.Move(backup, op.Target, overwrite: true);
                else if (op.NewSha is { } sha && op.Staged is { } staged && !File.Exists(staged) && File.Exists(op.Target) && GitBlob.OfFile(op.Target) == sha) File.Delete(op.Target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        if (!TryDelete(Journal)) return false;
        DropWork();
        return true;
    }

    // an unreadable journal can't be undone, so its backups get set aside and updates carry on
    private bool SetAside()
    {
        var aside = Path.Combine(_stateDir, "unrecovered-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"));
        try
        {
            if (Directory.Exists(WorkDir)) Directory.Move(WorkDir, aside);
            File.Delete(Journal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        Log.Warning("Ashita addon update: a journal that couldn't be read was set aside with its backups in {Folder}", aside);
        return true;
    }

    private bool Restore(List<(Op Op, bool BackedUp, bool Placed)> done, List<string> made)
    {
        const int tries = 8;
        bool all = true;
        foreach (var (op, backedUp, placed) in Enumerable.Reverse(done))
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    BeforeRestore?.Invoke(op.Target);
                    if (backedUp) File.Move(op.Backup!, op.Target, overwrite: true);
                    else if (placed && File.Exists(op.Target)) File.Delete(op.Target);
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (attempt == tries)
                    {
                        all = false;
                        break;
                    }
                    Thread.Sleep(RestoreWait);
                }
            }
        }
        AshitaFiles.RemoveMadeFolders(made);
        return all;
    }

    private async Task DownloadAsync(Uri uri, Stream into, long max, CancellationToken ct)
    {
        using var http = _handler is not null ? new HttpClient(_handler, disposeHandler: false)
                       : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
        http.Timeout = Timeout.InfiniteTimeSpan;
        HttpAgent.Set(http);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RequestLimit);
        try
        {
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (uri.Scheme != Uri.UriSchemeHttps || !GitHubHosts.Contains(uri.Host)) throw new Refused(AshitaFailure.Broken);
                using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                int code = (int)resp.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308)
                {
                    if (resp.Headers.Location is not { } to) throw new Refused(AshitaFailure.Broken);
                    uri = to.IsAbsoluteUri ? to : new Uri(uri, to);
                    continue;
                }
                if (AshitaGitHub.RateLimit(resp) is { } retryAt) throw new Refused(AshitaFailure.RateLimited, retryAt);
                if (code == 429) throw new Refused(AshitaFailure.RateLimited);
                if (code >= 500 || resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout) throw new Refused(AshitaFailure.GitHubDown);
                if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentLength > max) throw new Refused(AshitaFailure.Broken);
                await using var body = await resp.Content.ReadAsStreamAsync(limit.Token);
                var chunk = new byte[81920];
                long total = 0;
                int n;
                while ((n = await body.ReadAsync(chunk, limit.Token)) > 0)
                {
                    if ((total += n) > max) throw new Refused(AshitaFailure.Broken);
                    await into.WriteAsync(chunk.AsMemory(0, n), limit.Token);
                    limit.CancelAfter(RequestLimit);
                }
                return;
            }
            throw new Refused(AshitaFailure.Broken);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new Refused(AshitaFailure.GitHubDown); }
        catch (HttpRequestException e) when (AshitaGitHub.Unreachable(e)) { throw new Refused(AshitaFailure.NoConnection); }
        catch (Exception e) when (e is HttpRequestException or SocketException) { throw new Refused(AshitaFailure.GitHubDown); }
    }

    // codeload zips put everything under <repo>-<commit>/, so the first folder is skipped
    private static byte[]? Entry(ZipArchive archive, string path)
    {
        var entry = archive.Entries.FirstOrDefault(e => e.FullName.IndexOf('/') is var cut and > 0 && e.FullName[(cut + 1)..] == path);
        return entry is null ? null : ReadEntry(entry);
    }

    private static byte[] FromZip(MemoryStream zipBytes, string pathInZip)
    {
        zipBytes.Position = 0;
        using var archive = new ZipArchive(zipBytes, ZipArchiveMode.Read, leaveOpen: true);
        var want = pathInZip.Replace('\\', '/');
        var entry = archive.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/') == want) ?? throw new Refused(AshitaFailure.Broken);
        return ReadEntry(entry);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxFile) throw new Refused(AshitaFailure.Broken);
        using var s = entry.Open();
        using var ms = new MemoryStream();
        var chunk = new byte[81920];
        int n;
        while ((n = s.Read(chunk)) > 0)
        {
            if (ms.Length + n > MaxFile) throw new Refused(AshitaFailure.Broken);
            ms.Write(chunk, 0, n);
        }
        return ms.ToArray();
    }

    private static bool Same(string file, string sha)
    {
        try
        {
            var bytes = File.ReadAllBytes(file);
            return GitBlob.Fingerprint(bytes) == sha || AddonPaths.IsText(bytes) && GitBlob.Fingerprint(AddonPaths.ToLf(bytes)) == sha;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private IDisposable? TryHold()
    {
        try
        {
            Directory.CreateDirectory(_stateDir);
            return new FileStream(Path.Combine(_stateDir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Slot(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetDirectoryName(path)!.ToUpperInvariant())))[..12];

    private void DropWork() => AshitaFiles.TryDeleteDir(WorkDir);

    private static bool TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
