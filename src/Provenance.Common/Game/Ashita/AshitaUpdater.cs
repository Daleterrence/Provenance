using System.Text.Json;

namespace Provenance.Common.Game.Ashita;

public enum AshitaApply { Applied, InUse, Failed, Unfinished }

public sealed record AshitaStage(string AshitaDir, string TreeSha, IReadOnlyList<AshitaTreeEntry> Files);

public sealed class AshitaUpdater(string stateDir)
{
    private string StagedDir => Path.Combine(stateDir, "staged");
    private string StagedFiles => Path.Combine(StagedDir, "files");
    private string StageFile => Path.Combine(StagedDir, "stage.json");
    private string BackupDir => Path.Combine(stateDir, "backup");
    private string CacheFile => Path.Combine(stateDir, "tree.json");

    internal Action<string>? BeforeMove { get; set; }
    internal TimeSpan RestoreWait { get; set; } = TimeSpan.FromMilliseconds(250);

    public static AshitaUpdater? Default() => AppPaths.UserData is { } data ? new(Path.Combine(data, "ashita-update")) : null;

    public IDisposable? TryHold()
    {
        try
        {
            Directory.CreateDirectory(stateDir);
            return new FileStream(Path.Combine(stateDir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public async Task<AshitaFailure> StageAsync(string ashitaDir, AshitaTree tree, AshitaChanges changes, AshitaGitHub gitHub, CancellationToken ct)
    {
        Recover();
        DropStaged();
        try
        {
            Directory.CreateDirectory(StagedDir);
            foreach (var entry in changes.All)
            {
                var (failure, bytes, _) = await gitHub.FileAsync(entry.Path, ct);
                if (failure != AshitaFailure.None || bytes is null) return Abandon(failure == AshitaFailure.None ? AshitaFailure.Broken : failure);
                if (GitBlob.Fingerprint(bytes) != entry.Sha) return Abandon(AshitaFailure.Broken);
                var to = StagedPath(entry);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                await File.WriteAllBytesAsync(to, bytes, ct);
            }
            var stage = new AshitaStage(Path.GetFullPath(ashitaDir), tree.Sha, changes.All.ToList());
            await File.WriteAllTextAsync(StageFile, JsonSerializer.Serialize(stage), ct);
            return AshitaFailure.None;
        }
        catch (OperationCanceledException)
        {
            DropStaged();
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Abandon(AshitaFailure.Broken); }
    }

    public AshitaStage? Staged()
    {
        try { return File.Exists(StageFile) ? JsonSerializer.Deserialize<AshitaStage>(File.ReadAllText(StageFile)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public bool HasStaged(out string ashitaDir)
    {
        ashitaDir = Staged()?.AshitaDir ?? "";
        return ashitaDir.Length > 0;
    }

    public AshitaApply Apply()
    {
        Recover();
        if (Staged() is not { } stage) return AshitaApply.Failed;
        var root = Root(stage);
        var moves = new List<(string Target, string Staged)>();
        foreach (var entry in stage.Files)
        {
            if (AshitaCompare.LocalPath(root, entry.Path) is not { } target || GitBlob.OfFile(StagedPath(entry)) != entry.Sha)
            {
                DropStaged();
                return AshitaApply.Failed;
            }
            if (AshitaCompare.AddOnly(entry.Path) && File.Exists(target)) continue;
            moves.Add((target, StagedPath(entry)));
        }
        if (moves.Any(m => AshitaFiles.InUse(m.Target))) return AshitaApply.InUse;

        var done = new List<(string Target, string? Backup, FileAttributes Was)>();
        var made = new List<string>();
        try
        {
            foreach (var (target, staged) in moves)
            {
                string? backup = null;
                FileAttributes was = default;
                if (File.Exists(target))
                {
                    backup = BackupOf(root, target);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    BeforeMove?.Invoke(target);
                    was = File.GetAttributes(target);
                    if (was.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(target, was & ~FileAttributes.ReadOnly);
                    File.Move(target, backup, overwrite: true);
                }
                done.Add((target, backup, was));
                AshitaFiles.MakeFolders(Path.GetDirectoryName(target)!, made);
                BeforeMove?.Invoke(target);
                File.Move(staged, target);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!Restore(done, made)) return AshitaApply.Unfinished;
            DropStaged();
            AshitaFiles.TryDeleteDir(BackupDir);
            return AshitaApply.Failed;
        }
        AshitaFiles.TryDeleteDir(BackupDir);
        DropStaged();
        return AshitaApply.Applied;
    }

    public bool Whole()
    {
        Recover();
        return !Directory.Exists(BackupDir);
    }

    public bool SafeToStart()
    {
        if (!Directory.Exists(BackupDir)) return true;
        using var hold = TryHold();
        return hold is not null && Whole();
    }

    public void Recover()
    {
        if (!Directory.Exists(BackupDir)) return;
        if (Staged() is { } stage)
        {
            var root = Root(stage);
            foreach (var entry in stage.Files)
            {
                if (AshitaCompare.LocalPath(root, entry.Path) is not { } target) continue;
                var backup = BackupOf(root, target);
                try
                {
                    if (File.Exists(backup)) File.Move(backup, target, overwrite: true);
                    else if (!File.Exists(StagedPath(entry)) && File.Exists(target) && GitBlob.OfFile(target) == entry.Sha) File.Delete(target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            }
        }
        DropStaged();
        AshitaFiles.TryDeleteDir(BackupDir);
    }

    public void DropStaged() => AshitaFiles.TryDeleteDir(StagedDir);

    public (string? ETag, AshitaTree? Tree) LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return (null, null);
            var cache = JsonSerializer.Deserialize<Cache>(File.ReadAllText(CacheFile));
            return cache is { ETag: { } etag, Tree: { } tree } ? (etag, tree) : (null, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return (null, null); }
    }

    public void SaveCache(string etag, AshitaTree tree)
    {
        try
        {
            Directory.CreateDirectory(stateDir);
            File.WriteAllText(CacheFile, JsonSerializer.Serialize(new Cache(etag, tree)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Cache(string? ETag, AshitaTree? Tree);

    private static string Root(AshitaStage stage) => stage.AshitaDir.TrimEnd('\\') + "\\";

    private string BackupOf(string root, string target) => Path.Combine(BackupDir, Path.GetRelativePath(root, target));

    private string StagedPath(AshitaTreeEntry entry) => Path.Combine(StagedFiles, Path.Combine(entry.Path.Split('/')));

    private AshitaFailure Abandon(AshitaFailure failure)
    {
        DropStaged();
        return failure;
    }

    private bool Restore(List<(string Target, string? Backup, FileAttributes Was)> done, List<string> made)
    {
        const int tries = 8;
        bool all = true;
        foreach (var (target, backup, was) in Enumerable.Reverse(done))
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    if (backup is null) { if (File.Exists(target)) File.Delete(target); }
                    else if (File.Exists(backup))
                    {
                        File.Move(backup, target, overwrite: true);
                        AshitaFiles.TrySetAttributes(target, was);
                    }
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
}
