using System.Collections.Concurrent;
using System.Net.Sockets;
using Provenance.Common.Mirror;
using Provenance.Common.Patcher;
using Provenance.Common.PolFormat;
using Provenance.Common.Progress;
using Provenance.Common.Security;
using Serilog;
using Serilog.Events;

namespace Provenance.Common.Install;

public sealed record StagedProduct(string Slug, PatchProduct Product, string Version, bool Current);

internal sealed record InstallData(MirrorPointer Pointer, string Slug, string Version, string ViewerMsi, string FfxiMsi)
{
    public string MsiFor(GameProduct product) => product == GameProduct.Viewer ? ViewerMsi : FfxiMsi;
}

public sealed class InstallFromMirror(MirrorClient client, string region, string logName = "Mirror install",
                                      LogEventLevel logLevel = LogEventLevel.Warning)
{
    private void Say(string line) => Log.Write(logLevel, "{Source}: {Message}", logName, line);

    // released apps read "install", which keeps the old installer's data
    private static readonly string[] InstallSlugs = ["install2", "install"];
    private const string PrepareStage = "Preparing";
    public const string PrepareText = "Getting the download ready...";
    public const string DownloadText = "";
    private const string ScanText = "Checking the files already downloaded...";

    private PolRegion Region => MirrorLayout.RegionOf(region);

    public Func<PatchProduct, CancellationToken, string> ServerVersion { get; init; } = (p, ct) => new PolUpdater(p).Check(PatchVer.ReadOrEmpty(p), ct).Server;

    public Func<GameProduct, string?> RegisteredFolder { get; init; } = product => PolPaths.TryGetInstallFolder(MirrorLayout.RegionOf(region), product);

    public Func<string, bool> InstalledByWindowsInstaller { get; init; } = MsiInstaller.IsInstalled;

    public string? SkipReason { get; private set; }

    public IReadOnlyList<StagedProduct> Staged { get; private set; } = [];

    public MirrorIndex? GameIndex { get; private set; }

    public async Task<string?> StageAsync(string stagingDir, string installRoot, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        Staged = [];
        SkipReason = null;
        GameIndex = null;
        if (await FetchInstallDataAsync(stagingDir, null, progress, ct) is not { } data) return null;
        var pointer = data.Pointer;

        var products = GameProduct.All;
        var folders = new string[products.Count];
        var targets = new List<string>[products.Count];
        for (int i = 0; i < products.Count; i++)
        {
            var product = products[i];
            var name = product.Name;
            var msi = data.MsiFor(product);
            if (ReadPackage(msi, installRoot, product, out var folder, out targets[i]) is { } unusable)
                return Skip<string>(unusable);
            if (RegisteredFolder(product) is { } registered)
            {
                if (!PathInside.Same(registered, folder)) return Skip<string>($"{name} is already registered in {registered}");
                if (!File.Exists(Path.Combine(folder, product.KeyFile)))
                    return Skip<string>($"{name} is registered in {registered}, but {product.KeyFile} is missing there");
            }
            else if (product.WindowsInstallerCode(Region, InstalledByWindowsInstaller) is not null)
                return Skip<string>($"{name} is installed with Windows Installer, but its install folder is not registered");
            folders[i] = folder;
        }

        var viewerDir = folders[0];
        var plans = new List<(StagedProduct Product, MirrorIndex Index, string Name)>();
        for (int i = 0; i < products.Count; i++)
        {
            var (slug, name) = (products[i].Slug, products[i].Name);
            var product = PatchProduct.For(products[i], folders[i], viewerDir, Region);
            progress?.Report(new InstallProgress(PrepareStage, $"Checking the {name} version...", -1, 0, 0));
            string? server = null;
            try { server = await Task.Run(() => ServerVersion(product, ct), ct); }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
            {
                Say($"the {name} version check failed ({ex.Message}); installing the mirror's newest version");
            }
            var index = server is null ? null : await client.GetIndexAsync(region, slug, server, ct);
            if (index is null)
            {
                if (!pointer.Versions.TryGetValue(slug, out var newest))
                    return Skip<string>($"the mirror pointer names no {slug} version");
                index = await client.GetIndexAsync(region, slug, newest, ct);
                if (index is null) return Skip<string>($"the {slug} index {newest} is missing or failed verification");
                if (server is not null) Say($"the mirror does not have {name} {server} yet; installing {newest}, and the first update brings it current");
            }
            if (products[i] == GameProduct.Game && index.Version == server) GameIndex = index;
            if (MirrorDownloads.Unusable(folders[i], index) is { } unsafePath) return Skip<string>(unsafePath);
            if (Unlisted(products[i], folders[i], targets[i], index) is { } unlisted)
            {
                var reason = $"the {slug} index {index.Version} does not list {unlisted}, which the {name} package installs";
                Say(reason);
                return Skip<string>(reason);
            }
            plans.Add((new StagedProduct(slug, product, index.Version, index.Version == server), index, name));
        }

        await FetchAsync(plans.Select(p => (p.Product.Product.Folder, p.Index, p.Name, true)).ToList(), progress, ct);

        // the downloads gave viewer\com\*.dll and their patchfiles copies different times, so pol.exe's boot step runs here
        if (ViewerQueue.QueuedWorkPending(viewerDir)) ViewerQueue.ApplyQueued(viewerDir);
        Staged = plans.Select(p => p.Product).ToList();
        return stagingDir;
    }

    public void WriteVersions()
    {
        foreach (var s in Staged) PatchVer.Write(s.Product, s.Version);
    }

    internal async Task<InstallData?> FetchInstallDataAsync(string stagingDir, Func<MirrorEntry, bool>? include,
                                                            IProgress<InstallProgress>? progress, CancellationToken ct, string? slug = null)
    {
        SkipReason = null;
        progress?.Report(new InstallProgress(PrepareStage, PrepareText, -1, 0, 0));
        var pointer = await client.GetPointerAsync(region, ct);
        if (pointer is null) return Skip<InstallData>($"the mirror has no valid pointer for {region}");
        if ((slug ?? InstallSlugs.FirstOrDefault(pointer.Versions.ContainsKey)) is not { } installSlug || !pointer.Versions.ContainsKey(installSlug))
            return Skip<InstallData>("the mirror pointer names no install data");
        var installVersion = pointer.Versions[installSlug];
        var installIndex = await client.GetIndexAsync(region, installSlug, installVersion, ct);
        if (installIndex is null) return Skip<InstallData>($"the install index {installVersion} is missing or failed verification");
        if (MirrorDownloads.Unusable(stagingDir, installIndex) is { } bad) return Skip<InstallData>(bad);
        if (include is not null) installIndex = installIndex with { Files = installIndex.Files.Where(include).ToList() };

        await FetchAsync([(stagingDir, installIndex, "installer", false)], progress, ct);
        try
        {
            var (viewerMsi, ffxiMsi) = GameInstaller.FindPackages(stagingDir);
            return new InstallData(pointer, installSlug, installVersion, viewerMsi, ffxiMsi);
        }
        catch (FileNotFoundException ex) { return Skip<InstallData>($"the install data {installVersion} is unusable: {ex.Message}"); }
    }

    internal static string? OtherSlug(MirrorPointer pointer, string slug) =>
        InstallSlugs.FirstOrDefault(s => s != slug && pointer.Versions.ContainsKey(s));

    internal static string? ReadPackage(string msi, string installRoot, GameProduct product, out string folder, out List<string> targets)
    {
        var (name, keyFile) = (product.Name, product.KeyFile);
        folder = "";
        targets = [];
        try
        {
            using var pkg = new MsiPackage(msi);
            if (pkg.Supported() is { } missing) return $"the {name} package uses {missing}";
            targets = pkg.Targets(installRoot).Select(t => t.Path).ToList();
        }
        catch (InvalidDataException ex) { return $"the {name} package cannot be read: {ex.Message}"; }
        return MsiPackage.ProductFolder(targets, installRoot, keyFile, out folder) is { } problem ? $"the {name} package {problem}" : null;
    }

    private T? Skip<T>(string reason) where T : class
    {
        SkipReason = reason;
        return null;
    }

    private static string? Unlisted(GameProduct product, string folder, IEnumerable<string> targets, MirrorIndex index)
    {
        var listed = new HashSet<string>(index.Files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var t in targets)
        {
            if (!PathInside.IsUnder(folder, t)) return t;
            var rel = Path.GetRelativePath(folder, t).Replace('\\', '/');
            if (!listed.Contains(rel) && !product.PlayersOwn(rel)) return rel;
        }
        return null;
    }

    private async Task FetchAsync(IReadOnlyList<(string Folder, MirrorIndex Index, string Name, bool Product)> targets,
                                  IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var work = new List<IReadOnlyList<MirrorEntry>>();
        foreach (var (folder, index, _, _) in targets)
        {
            progress?.Report(new InstallProgress(PrepareStage, ScanText, -1, 0, 0));
            work.Add(await MirrorDownloads.ScanAsync(folder, index, Bytes(progress, PrepareStage, ScanText, index.Files.Sum(f => f.Size)), ct,
                                                keepLargeAddressAware: true));
        }
        for (int i = 0; i < targets.Count; i++)
        {
            var (folder, index, name, isProduct) = targets[i];
            var stage = isProduct ? $"Downloading {name}" : "Downloading the installer data";
            long total = MirrorDownloads.DownloadSize(work[i]);
            progress?.Report(new InstallProgress(stage, DownloadText, 0, 0, total, Download: true));
            if (isProduct && work[i].Count > 0) PatchVer.Drop(folder);
            var reasons = new ConcurrentDictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);
            var failed = await MirrorDownloads.DownloadAllAsync(client, region, folder, work[i], MirrorDownloads.DefaultParallel,
                Bytes(progress, stage, DownloadText, total, download: true), ct,
                (e, ex) =>
                {
                    reasons[e.Path] = ex;
                    Say($"{index.Product} file {e.Path} failed: {ex.GetType().Name}: {ex.Message}");
                },
                onRetry: (e, attempt, ex) => Say($"{index.Product} file {e.Path} attempt {attempt} failed, trying again: {ex.GetType().Name}: {ex.Message}"));
            if (failed.Count > 0)
            {
                var files = failed.Select(e => e.Path).ToList();
                var names = MirrorDownloads.NameList(files);
                if (files.Any(f => reasons.TryGetValue(f, out var ex) && MirrorFailure.IsLocal(ex)))
                    throw Shown.Mark(new IOException($"{files.Count} {name} {(files.Count == 1 ? "file" : "files")} couldn't be written: {names}. Free up some space or close whatever's using them, then try again."));
                throw new MirrorUnusableException($"{files.Count} {name} file(s) could not be downloaded: {names}.", files);
            }
        }
    }

    private static IProgress<ByteProgress>? Bytes(IProgress<InstallProgress>? progress, string stage, string text, long total,
                                                             bool download = false) =>
        progress is null ? null : new InlineProgress<ByteProgress>(p => progress.Report(new InstallProgress(stage, text,
            total > 0 ? (double)p.Done / total : 1, p.Done, total, download)));
}
