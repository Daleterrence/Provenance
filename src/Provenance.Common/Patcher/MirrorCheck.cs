using Provenance.Common.Install;
using Provenance.Common.Mirror;
using Provenance.Common.PolFormat;
using Provenance.Common.Settings;
using Serilog;

namespace Provenance.Common.Patcher;

public sealed class MirrorCheck
{
    internal static MirrorCheck Shared { get; } = new((folder, ct) => MirrorClient.Shared.GetPointerAsync(folder, ct));

    internal TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(10);
    internal TimeSpan FailedLifetime { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan FetchLimit { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan WaitLimit { get; init; } = TimeSpan.FromSeconds(3);
    internal TimeSpan SeWait { get; init; } = TimeSpan.FromSeconds(3);
    internal Func<PolUpdater, string, CancellationToken, VersionCheck> AskSe { get; init; } = (updater, local, ct) => updater.Check(local, ct, reset: false);
    internal Func<long> Clock { get; init; } = () => Environment.TickCount64;

    private sealed class Entry(Task<MirrorPointer?> task)
    {
        public Task<MirrorPointer?> Task { get; } = task;
        public long DoneAt;
    }

    private readonly Func<string, CancellationToken, Task<MirrorPointer?>> _fetch;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _byFolder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<VersionCheck?>> _seAsked = new(StringComparer.Ordinal);

    internal MirrorCheck(Func<string, CancellationToken, Task<MirrorPointer?>> fetch) => _fetch = fetch;

    public static void StartAtOpen(ISettingsService settings)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (settings.DetectedRegion is not { } region || !PolPaths.Supported(region)) return;
                Shared.Fetching(MirrorLayout.RegionFolder(region));
            }
            catch (Exception e) { Log.Warning(e, "The patch mirror's pointer couldn't be fetched at start"); }
        });
    }

    internal VersionCheck Check(PolUpdater updater, CancellationToken ct)
    {
        var product = updater.Product;
        product.CheckStream();
        var local = PatchVer.ReadOrEmpty(product);
        lock (_gate) _seAsked.Remove(product.Folder);
        if (Answer(product, local, ct) is { } mirror)
        {
            Log.Information("{Product} version check: the mirror answered {Version}", product.Name, mirror.Server);
            // the mirror can lag SE after a patch, so SE is asked on the side and the answer is read before the game starts
            if (product.Game == GameProduct.Game)
                lock (_gate) _seAsked[product.Folder] = Task.Run(() => Se(updater, local));
            return mirror;
        }
        var check = updater.Check(local, ct);
        Log.Information("{Product} version check: PlayOnline answered {Version}, installed {Local}", product.Name, check.Server, check.Local);
        return check;
    }

    private VersionCheck? Se(PolUpdater updater, string local)
    {
        try
        {
            using var limit = new CancellationTokenSource(FetchLimit);
            return AskSe(updater, local, limit.Token);
        }
        catch (Exception e)
        {
            Log.Information("{Product} version check: PlayOnline wasn't reached behind the mirror's answer: {Reason}", updater.Product.Name, e.Message);
            return null;
        }
    }

    public VersionCheck? SeAnswer(PatchProduct product, CancellationToken ct)
    {
        Task<VersionCheck?>? asked;
        lock (_gate)
            if (!_seAsked.Remove(product.Folder, out asked)) return null;
        if (!asked.Wait(SeWait, ct))
        {
            Log.Information("{Product} version check: PlayOnline hadn't answered in {Seconds}s, starting on the mirror's answer", product.Name, SeWait.TotalSeconds);
            return null;
        }
        if (asked.Result is not { UpToDate: false } se) return null;
        Log.Information("{Product} version check: PlayOnline answered {Version} after the mirror's {Local}", product.Name, se.Server, se.Local);
        return se;
    }

    internal VersionCheck? Answer(PatchProduct product, string local, CancellationToken ct)
    {
        if (local.Length == 0) return null;
        var folder = MirrorLayout.RegionFolder(product.Region);
        var fetching = Fetching(folder);
        if (!fetching.Wait(WaitLimit, ct)) return null;
        var pointer = fetching.Result;
        return pointer is not null && pointer.Versions.TryGetValue(product.Game.Slug, out var named)
               && string.Equals(named, local, StringComparison.Ordinal)
            ? VersionCheck.Mirror(local) : null;
    }

    private Task<MirrorPointer?> Fetching(string folder)
    {
        lock (_gate)
        {
            if (_byFolder.TryGetValue(folder, out var have) && Usable(have)) return have.Task;
            Entry? entry = null;
            var task = Task.Run(() => Fetch(folder, () => entry!));
            entry = new Entry(task);
            _byFolder[folder] = entry;
            return task;
        }
    }

    private bool Usable(Entry e)
    {
        if (!e.Task.IsCompleted) return true;
        var age = Clock() - Volatile.Read(ref e.DoneAt);
        return age < (e.Task.Result is null ? FailedLifetime : Lifetime).TotalMilliseconds;
    }

    private async Task<MirrorPointer?> Fetch(string folder, Func<Entry> entry)
    {
        MirrorPointer? pointer = null;
        try
        {
            using var limit = new CancellationTokenSource(FetchLimit);
            pointer = await _fetch(folder, limit.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Information("The patch mirror's pointer for {Region} couldn't be fetched: {Reason}", folder, e.Message);
        }
        lock (_gate) Volatile.Write(ref entry().DoneAt, Clock());
        return pointer;
    }
}
