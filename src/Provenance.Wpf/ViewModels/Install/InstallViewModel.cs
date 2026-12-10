using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Provenance.Common.Security;
using Serilog;
using Provenance.Common;
using Provenance.Common.Game;
using Provenance.Common.Install;
using Provenance.Common.Mirror;
using Provenance.Common.Patcher;
using Provenance.Common.PolFormat;
using Provenance.Common.Progress;
using Provenance.Wpf.Services;

namespace Provenance.Wpf.ViewModels.Install;

public partial class InstallViewModel : ObservableObject
{
    private const long GameDriveBytes = 16_500_000_000;
    private const long DownloadDriveBytes = 15_500_000_000;
    private const string MirrorFolder = "mirror";

    private static readonly PolRegion[] RegionValues = new[] { PolRegion.UnitedStates, PolRegion.Europe, PolRegion.Japan }
        .Where(r => GameInstaller.CanInstall(r) && PolPaths.Supported(r)).ToArray();

    internal static Func<PolRegion> LocaleRegionForTest { get; set; } = PolLocale.FromWindows;

    private PolRegion _region;
    private readonly PolRegion _autoRegion;
    private readonly IDialogs _dialogs;
    private readonly Func<IDisposable>? _holdPrestarts;
    private readonly GameInstaller _installer = new();
    private readonly SeDownload _seDownload = new();
    private readonly DownloadMeter _meter;
    private CancellationTokenSource? _cts;
    private InstallFromMirror? _mirror;

    internal PolRegion Region => _region;

    public InstallViewModel(IDialogs dialogs, PolRegion? region, Func<IDisposable>? holdPrestarts = null)
    {
        _dialogs = dialogs;
        ShowRegionChoice = region is not { } r || !RegionValues.Contains(r);
        var local = LocaleRegionForTest();
        _autoRegion = RegionValues.Contains(local) ? local : RegionValues[0];
        RegionChoices = [$"Auto ({PolPaths.RegionName(_autoRegion)})", .. RegionValues.Select(PolPaths.RegionName)];
        _region = ShowRegionChoice ? _autoRegion : region!.Value;
        _holdPrestarts = holdPrestarts;
        _meter = new DownloadMeter(text => DownloadText = text, text => TimeLeftText = text, fraction => DownloadFraction = fraction);
        InstallFolder = Path.Combine(AppPaths.ProgramFilesX86, "PlayOnline");
        DownloadFolder = AppPaths.ProgramData;
        TotalGb = ByteText.Gb(SeDownload.TypicalDownloadBytes);
        UpdateSpace();
    }

    public event Action? Installed;

    public bool ShowRegionChoice { get; }

    public IReadOnlyList<string> RegionChoices { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseRegion))]
    private bool _regionLocked;

    public bool CanChooseRegion => !RegionLocked;

    [ObservableProperty] private int _regionIndex;

    partial void OnRegionIndexChanged(int value)
    {
        if (RegionLocked || value < 0 || value > RegionValues.Length) return;
        _region = value == 0 ? _autoRegion : RegionValues[value - 1];
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GameFolderText))]
    private string _installFolder = "";

    public string GameFolderText => string.IsNullOrWhiteSpace(InstallFolder) ? "" :
        $"The game will be installed in {Path.Combine(InstallFolder, "SquareEnix")}.";

    [ObservableProperty] private string _downloadFolder = "";
    [ObservableProperty] private string _totalGb = "";
    [ObservableProperty] private string _freeSpaceText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private bool _enoughSpace = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StepText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    private bool _running;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart))]
    private bool _done;

    public bool CanStart => !Running && !Done;

    [ObservableProperty] private string _startLabel = "DOWNLOAD AND INSTALL";
    [ObservableProperty] private string _stage = "Ready to install";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private double _downloadFraction;
    [ObservableProperty] private string _downloadText = "";
    [ObservableProperty] private string _timeLeftText = "";
    [ObservableProperty] private bool _stageIndeterminate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText))]
    private int _currentStep;    // 0 download, 1 unpack, 2 install, 3 done

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText))]
    private bool _fromMirror;

    public string StepText => !Running ? "" : CurrentStep switch
    {
        0 => $"Step 1 of {(FromMirror ? 2 : 3)}: Download",
        1 => "Step 2 of 3: Unpack",
        2 => FromMirror ? "Step 2 of 2: Install" : "Step 3 of 3: Install",
        _ => "Finishing",
    };

    internal static string StoppedText(int step) => step switch
    {
        0 => "The download was stopped. It'll carry on from where it left off.",
        1 => "Unpacking was stopped. The download is kept, so press Continue to carry on with the install.",
        _ => "The install was stopped before it finished. Press Continue to finish it.",
    };

    private bool CanStartInstall() => !Running && !Done && EnoughSpace;

    partial void OnInstallFolderChanged(string value) => UpdateSpace();
    partial void OnDownloadFolderChanged(string value) => UpdateSpace();

    private void UpdateSpace()
    {
        var install = InstallFolder;
        var download = DownloadFolder;
        if (!Path.IsPathFullyQualified(install) || !Path.IsPathFullyQualified(download))
        {
            EnoughSpace = false;
            FreeSpaceText = "Choose full folder paths, such as C:\\Program Files (x86)\\PlayOnline.";
            return;
        }
        if (InstallFolderCheck.PathProblem(install) is { } problem)
        {
            EnoughSpace = false;
            FreeSpaceText = problem;
            return;
        }
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(install))!;
            if (root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                EnoughSpace = true;
                FreeSpaceText = "Provenance can't check the free space on a network folder.";
            }
            else
            {
                var d = new DriveInfo(root);
                var dlRoot = Path.GetPathRoot(Path.GetFullPath(download))!;
                bool split = !dlRoot.StartsWith(@"\\", StringComparison.Ordinal) &&
                             !string.Equals(dlRoot, root, StringComparison.OrdinalIgnoreCase);
                if (!split)
                {
                    EnoughSpace = d.AvailableFreeSpace >= GameInstaller.RequiredFreeBytes;
                    FreeSpaceText = $"There's {ByteText.Gb(d.AvailableFreeSpace)} free on {root}, and the install needs about {ByteText.Gb(GameInstaller.RequiredFreeBytes, 0)}.";
                }
                else
                {
                    long dlFree = new DriveInfo(dlRoot).AvailableFreeSpace;
                    EnoughSpace = d.AvailableFreeSpace >= GameDriveBytes && dlFree >= DownloadDriveBytes;
                    FreeSpaceText = $"There's {ByteText.Gb(d.AvailableFreeSpace)} free on {root} for the game, which needs about {ByteText.Gb(GameDriveBytes)}. " +
                                    $"There's {ByteText.Gb(dlFree)} free on {dlRoot} for the download, which needs about {ByteText.Gb(DownloadDriveBytes)}.";
                }
            }
        }
        catch
        {
            EnoughSpace = false;
            FreeSpaceText = "Provenance can't read how much space is free on that drive.";
        }
    }

    [RelayCommand]
    private void BrowseInstall()
    {
        if (_dialogs.PickFolder("Choose where to install FINAL FANTASY XI") is { } d) InstallFolder = d;
    }

    [RelayCommand]
    private void BrowseDownload()
    {
        if (_dialogs.PickFolder("Choose where to keep the downloaded installer") is { } d) DownloadFolder = d;
    }

    internal bool ConfirmStop()
    {
        var what = CurrentStep switch
        {
            0 => "Closing this window stops the download. It'll carry on from where it left off next time.",
            1 => "Closing this window stops unpacking. The download is kept, so you can carry on with the install next time.",
            _ => "Closing this window stops the install before it finishes. You can finish it next time.",
        };
        return _dialogs.Confirm("Stop the install?", what, "STOP", ConfirmStyle.Destructive);
    }

    private InstallWorkFolder.WorkFolder LockWorkFolder(IEnumerable<string> ownNames)
    {
        var chosen = Path.TrimEndingDirectorySeparator(Path.GetFullPath(DownloadFolder));
        if (!PathSafety.OnLocalFixedDrive(chosen))
        {
            Log.Warning("Download folder {Folder} refused: it isn't on a fixed drive in this PC", chosen);
            throw Shown.Mark(new InvalidOperationException(
                "The download folder has to be on a drive in this PC, not a network or removable one. " +
                "Choose another folder, such as C:\\ProgramData\\Provenance."));
        }
        try
        {
            return InstallWorkFolder.HoldWorkFolder(chosen, ownNames.ToList(), PathSafety.AdminOnlyProblem)
                   ?? throw Shown.Mark(new InvalidOperationException($"Provenance couldn't make its own folder in {chosen}. Choose another download folder."));
        }
        catch (InstallWorkFolder.FolderRefusedException e)
        {
            Log.Warning("Download folder {Folder} refused: {Why}", chosen, e.Message);
            throw Shown.Mark(new InvalidOperationException(
                "The installer runs as admin, so its download folder has to be one only administrators can change. " +
                "Choose another folder, such as C:\\ProgramData\\Provenance."));
        }
    }

    private Progress<InstallProgress> InstallStepProgress() => new(p =>
    {
        Detail = p.Detail;
        StageIndeterminate = p.Fraction < 0;
        object step = p.Product?.Slug ?? p.Detail;
        if (p.TotalBytes > 0) _meter.Update(p.DoneBytes, p.TotalBytes, p.Fraction, download: false, amount: false, step: step);
        else
        {
            _meter.Bar(p.Fraction, step);
            _meter.Clear();
        }
    });

    private Progress<ByteProgress> LocalProgress(string? detail = null)
    {
        var step = new object();
        return new(p =>
        {
            if (detail != null) Detail = detail;
            _meter.Update(p.Done, p.Total, p.Total > 0 ? (double)p.Done / p.Total : 0, download: false, step: step);
        });
    }

    private void Finished(string? next, IReadOnlyList<string> warnings)
    {
        CurrentStep = 3;
        StageIndeterminate = false;
        Stage = "Installed";
        Detail = (next is null
                     ? "PlayOnline Viewer and FINAL FANTASY XI have been successfully installed and updated."
                     : "PlayOnline Viewer and FINAL FANTASY XI have been successfully installed. " + next)
                 + (warnings.Count == 0 ? "" : " " + string.Join(" ", warnings));
        Done = true;
        Installed?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanStartInstall))]
    private async Task Start()
    {
        if (Running) return;
        Running = true;
        Done = false;
        _meter.Restart();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        KeepAwake.Hold();
        IDisposable? hold = null;
        InstallWorkFolder.WorkFolder? workFolder = null;
        try
        {
            StageIndeterminate = true;
            Stage = "Preparing";
            Detail = "Checking this PC...";
            Log.Information("Install: region {Region}", _region);
            if (_holdPrestarts is not null)
            {
                await Task.Run(() =>
                {
                    hold = _holdPrestarts();
                    for (int i = 0; i < 10 && PolUpdates.ViewerRunning(); i++) Thread.Sleep(300);
                });
            }
            var running = Process.GetProcesses()
                .Where(p => p.ProcessName.Equals("pol", StringComparison.OrdinalIgnoreCase) ||
                            p.ProcessName.Equals("polboot", StringComparison.OrdinalIgnoreCase))
                .ToList();
            running.ForEach(p => p.Dispose());
            if (running.Count > 0)
                throw Shown.Mark(new InvalidOperationException("PlayOnline or FINAL FANTASY XI is running, or another copy of Provenance has it open in the background. Close it or exit that copy of Provenance, then press Try again."));
            if (InstallFolderCheck.OtherVersionIn(InstallFolder, _region, PolPaths.TryGetInstallFolder) is { } clash)
                throw Shown.Mark(new InvalidOperationException(clash));
            RegionLocked = true;

            var ownNames = InstallParts.WorkNames(_region).Concat(["logs", MirrorFolder]);
            Detail = "Checking the download folder...";
            workFolder = await Task.Run(() => LockWorkFolder(ownNames), ct);
            var work = workFolder.Path;
            if (await InstallFromMirrorAsync(work, ct)) return;
            Detail = "Checking Installer Files...";
            var manifest = await _seDownload.ManifestAsync(_region, ct);
            Log.Information("Install: Square Enix's download is {Payload} {Version}, {Parts} parts, {Bytes:N0} bytes",
                            manifest.PayloadName, manifest.PayloadVersion, manifest.Parts.Count, manifest.DownloadBytes);
            var root = await _seDownload.DownloadAndUnpackAsync(manifest, Path.Combine(work, InstallParts.PartsFolder),
                                                                Path.Combine(work, InstallParts.UnpackedFolder), new DownloadSteps
            {
                Downloading = () =>
                {
                    CurrentStep = 0;
                    Stage = "Downloading FINAL FANTASY XI";
                    StageIndeterminate = false;
                },
                Part = step =>
                {
                    Detail = $"Part {step.Index + 1} of {step.Count}";
                    return new Progress<long>(b =>
                    {
                        long overall = step.DoneBefore + b;
                        _meter.Update(overall, step.Total, (double)overall / step.Total, step: "parts");
                    });
                },
                Unpacking = () =>
                {
                    CurrentStep = 1;
                    Stage = "Unpacking";
                    Detail = "Checking the downloaded files...";
                    DownloadFraction = 0;
                },
                UnpackProgress = () => LocalProgress("Unpacking the installer..."),
                CheckProgress = () => LocalProgress(),
                Damaged = e => Log.Warning("{Part} failed its SHA256 check before unpacking; downloading it again", e.Part),
            }, ct);

            CurrentStep = 2;
            Stage = "Installing";
            _meter.Clear();
            IReadOnlyList<string> warnings;
            using (await UpdateLockAsync(ct))
            {
                warnings = await _installer.RunInstallAsync(root, InstallFolder, Path.Combine(work, "logs"), _region, InstallStepProgress(), ct);
                FfxiSettings.WriteFirstStartSettings(_region);
            }

            StageIndeterminate = true;
            Detail = "Removing the installer files...";
            await Task.Run(() => InstallParts.RemoveParts(work, _region), CancellationToken.None);

            var updateBytes = await FirstUpdateSizeAsync(ct);
            Log.Information("Install finished in {Folder}; warnings: {Warnings}", InstallFolder, warnings);
            Finished(PartsNextText(updateBytes), warnings);
        }
        catch (OperationCanceledException)
        {
            Stage = "Cancelled";
            StartLabel = "CONTINUE";
            Detail = StoppedText(CurrentStep);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Install failed");
            Stage = "The install didn't finish";
            StartLabel = "TRY AGAIN";
            Detail = ErrorText.Of(ex, "Provenance ran into a problem during the install. Press Try again.");
        }
        finally
        {
            if (hold is not null)
            {
                try { hold.Dispose(); }
                catch (Exception e) { Log.Warning(e, "Could not let pre-starts go again after the install"); }
            }
            workFolder?.Dispose();
            KeepAwake.Release();
            _meter.End();
            StageIndeterminate = false;
            Running = false;
        }
    }

    internal async Task<bool> InstallFromMirrorAsync(string work, CancellationToken ct)
    {
        _mirror = null;
        var mirrorRegion = MirrorLayout.RegionFolder(_region);
        FromMirror = true;
        CurrentStep = 0;
        Stage = "Preparing";
        Detail = InstallFromMirror.PrepareText;
        Log.Information("Install source: trying the Provenance mirror");
        var staging = Path.Combine(work, MirrorFolder);
        var mirror = _mirror = new InstallFromMirror(MirrorClient.Shared, mirrorRegion);
        var progress = new Progress<InstallProgress>(p =>
        {
            Stage = p.Stage;
            Detail = p.Detail;
            StageIndeterminate = p.Fraction < 0;
            if (p.Fraction < 0) { _meter.Clear(); return; }
            _meter.Update(p.DoneBytes, p.TotalBytes, p.Fraction, download: p.Download, step: (p.Stage, p.TotalBytes));
        });
        async Task<bool> SquareEnixAsync(string reason)
        {
            Log.Information("Install source: Square Enix's parts ({Reason})", reason);
            FromMirror = false;
            StageIndeterminate = true;
            _meter.Restart();
            await Task.Run(() => { if (Directory.Exists(staging)) InstallParts.RemoveDir(staging); }, CancellationToken.None);
            return false;
        }
        string? staged;
        IReadOnlyList<string> warnings;
        using (await UpdateLockAsync(ct))
        {
            try
            {
                staged = await Task.Run(() => mirror.StageAsync(staging, InstallFolder, progress, ct), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                return await SquareEnixAsync($"the Provenance mirror is unreachable: {ex.Message}");
            }
            catch (MirrorUnusableException ex)
            {
                return await SquareEnixAsync(ex.Message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("Install source: the Provenance mirror, which failed: {Reason}", ex.Message);
                throw;
            }
            if (staged is null) return await SquareEnixAsync(mirror.SkipReason ?? "the mirror cannot serve this install");
            Log.Information("Install source: the Provenance mirror ({Products})",
                            string.Join(", ", mirror.Staged.Select(s => $"{s.Product.Name} {s.Version}{(s.Current ? "" : ", older than PlayOnline's")}")));

            CurrentStep = 2;
            Stage = "Installing";
            _meter.End();
            try
            {
                warnings = await _installer.RunInstallAsync(staged, InstallFolder, Path.Combine(work, "logs"), _region, InstallStepProgress(), ct, payloadInPlace: true);
                FfxiSettings.WriteFirstStartSettings(_region);
                mirror.WriteVersions();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error("Install source: the Provenance mirror, whose install steps failed: {Reason}", ex.Message);
                throw;
            }
        }

        StageIndeterminate = true;
        Detail = "Removing the installer files...";
        await Task.Run(() =>
        {
            InstallParts.RemoveDir(staged);
            InstallParts.RemoveParts(work, _region);
        }, CancellationToken.None);

        Log.Information("Install finished in {Folder} from the Provenance mirror; warnings: {Warnings}", InstallFolder, warnings);
        var next = mirror.Staged.All(s => s.Current)
            ? null
            : "PlayOnline and the game finish updating the first time you log in and press Play.";
        Finished(next, warnings);
        return true;
    }

    internal static string PartsNextText(long? gameUpdateBytes) =>
        "PlayOnline updates itself the first time you log in, and the game updates the first time you press Play" +
        (gameUpdateBytes is long b && b > 0 ? $" ({ByteText.Size(b, kb: true)} to download)." : ".");

    private async Task<long?> FirstUpdateSizeAsync(CancellationToken ct)
    {
        if (_mirror?.GameIndex is not { } index
            || PolPaths.TryGetInstallFolder(_region, GameProduct.Game) is not { } ffxiDir
            || PolPaths.TryGetInstallFolder(_region, GameProduct.Viewer) is not { } viewerDir)
            return null;
        Detail = "Checking how big the game's first update is...";
        var step = new object();
        var scanned = new Progress<ByteProgress>(p =>
        {
            StageIndeterminate = false;
            _meter.Update(p.Done, p.Total, p.Total > 0 ? (double)p.Done / p.Total : 1, download: false, step: step);
        });
        try
        {
            var local = PatchVer.Read(PatchProduct.Ffxi(ffxiDir, viewerDir, _region));
            var bytes = await Task.Run(() => MirrorUpdater.DownloadSizeAsync(MirrorClient.Shared, MirrorLayout.RegionFolder(_region), GameProduct.Game.Slug,
                ffxiDir, local, index, scanned, ct), ct);
            Log.Information("First game update size: {Size}", bytes is { } n ? $"{n:N0} bytes from the Provenance mirror" : "the mirror has no usable copy");
            return bytes;
        }
        catch (Exception e)
        {
            Log.Information("First game update size not worked out: {Reason}", e.Message);
            return null;
        }
        finally { _meter.Clear(); }
    }

    private async Task<IDisposable> UpdateLockAsync(CancellationToken ct)
    {
        var waiting = new Progress<PatchProgress>(p =>
        {
            StageIndeterminate = true;
            Detail = p.Text;
        });
        return await Task.Run(() => GameFilesLock.Lock(GameFilesLock.Job.Install, ct, waiting), ct);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_cts is not { IsCancellationRequested: false } cts) return;
        cts.Cancel();
        Stage = "Stopping...";
        if (CurrentStep == 2) Detail = "The install will stop after its current step.";
    }
}
