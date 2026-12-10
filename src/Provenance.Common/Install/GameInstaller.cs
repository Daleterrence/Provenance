using System.Diagnostics;
using Microsoft.Win32;
using Provenance.Common.Game;
using Provenance.Common.PolFormat;
using Provenance.Common.Progress;
using Provenance.Common.Security;

namespace Provenance.Common.Install;

public sealed record InstallProgress(string Stage, string Detail, double Fraction, long DoneBytes, long TotalBytes, bool Download = false,
                              GameProduct? Product = null);

public sealed class GameInstaller
{
    public const long RequiredFreeBytes = 32_000_000_000;

    public static bool CanInstall(PolRegion region) => GameProduct.Installs(region);

    private const string NeedsAdmin =
        "Windows didn't let Provenance save where the game is installed.";

    public async Task<IReadOnlyList<string>> RunInstallAsync(string unpackedDir, string installRoot, string logDir, PolRegion region,
                                                             IProgress<InstallProgress>? progress, CancellationToken ct,
                                                             bool payloadInPlace = false)
    {
        var warnings = new List<string>();
        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(logDir);

        var dxsetup = Path.Combine(unpackedDir, "redist", "Directx_Jun2010", "DXSETUP.exe");
        if (File.Exists(dxsetup) && DirectXJun2010Present())
            Say(progress, "The DirectX runtime is already installed.");
        else if (File.Exists(dxsetup))
        {
            Say(progress, "Installing the DirectX runtime...");
            await RunDirectXAsync(dxsetup, warnings, ct, () => Say(progress, "The install will stop once the DirectX runtime has finished installing."));
        }

        var dism = Path.Combine(AppPaths.Windows,
            Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ? "Sysnative" : "System32", "dism.exe");
        bool restartPending = false;
        if (File.Exists(dism))
        {
            Say(progress, "Turning on DirectPlay...");
            int dp = await RunAsync(dism, "/online /Enable-Feature /all /FeatureName:DirectPlay /NoRestart", ct,
                                    () => Say(progress, "The install will stop once Windows has finished turning on DirectPlay."));
            if (dp == 3010) restartPending = true;
            else if (dp != 0) throw Shown.Mark(new InvalidOperationException($"Windows couldn't turn on DirectPlay, which FINAL FANTASY XI needs (DISM code {dp})."));
        }

        var polMsi = Package(unpackedDir, GameProduct.Viewer);
        await InstallPackageAsync(polMsi, GameProduct.Viewer, region, installRoot, Path.Combine(logDir, GameProduct.Viewer.LogFile),
                                  progress, warnings, ct, payloadInPlace);

        if (PolPaths.TryGetInstallFolder(region, GameProduct.Viewer) is { } viewer &&
            Directory.GetParent(viewer.TrimEnd('\\'))?.Parent is { } polRoot &&
            !PathInside.Same(polRoot.FullName, installRoot))
        {
            warnings.Add($"The {GameProduct.Viewer.Name} was already installed in {polRoot.FullName}, so {GameProduct.Game.Name} was installed there too.");
            installRoot = polRoot.FullName;
        }

        var ffxiMsi = Package(unpackedDir, GameProduct.Game);
        await InstallPackageAsync(ffxiMsi, GameProduct.Game, region, installRoot, Path.Combine(logDir, GameProduct.Game.LogFile),
                                  progress, warnings, ct, payloadInPlace);
        if (restartPending) warnings.Add("Restart Windows before you play, because DirectPlay (which the game needs) only turns on after a restart.");
        return warnings;
    }

    // June 2010 was the last DirectX runtime, if these are here DXSETUP changes nothing and just adds minutes
    public static bool DirectXJun2010Present()
    {
        var sys = AppPaths.SystemX86;
        return new[] { "d3dx9_43.dll", "xinput1_3.dll", "D3DCompiler_43.dll", "d3dx11_43.dll", "XAudio2_7.dll", "X3DAudio1_7.dll" }
            .All(f => File.Exists(Path.Combine(sys, f)));
    }

    internal static async Task RunDirectXAsync(string dxsetup, List<string> warnings, CancellationToken ct, Action? stopping = null)
    {
        if (DirectXRedist.Check(Path.GetDirectoryName(dxsetup)!, DirectXRedist.Pins) is { } why) throw SeDownload.Refused(why);
        int code = await RunAsync(dxsetup, "/silent", ct, stopping);
        if (code != 0) warnings.Add($"The DirectX runtime installer stopped with code {code}. Game controllers in XInput mode might need it.");
    }

    private static void Say(IProgress<InstallProgress>? progress, string text, double fraction = -1, GameProduct? product = null) =>
        progress?.Report(new InstallProgress("Installing", text, fraction, 0, 0, Product: product));

    private static async Task InstallPackageAsync(string msi, GameProduct product, PolRegion region, string installRoot, string logPath,
                                                  IProgress<InstallProgress>? progress, List<string> warnings, CancellationToken ct,
                                                  bool payloadInPlace)
    {
        var name = product.Name;
        if (product.WindowsInstallerCode(region, MsiInstaller.IsInstalled) is not null ||
            (PolPaths.TryGetInstallFolder(region, product) is { } dir && File.Exists(Path.Combine(dir, product.KeyFile))))
        {
            Say(progress, $"{name} is already installed.", 1, product);
            warnings.Add($"{name} was already installed, so it's been left as it is.");
            return;
        }
        Say(progress, $"Preparing {name}...", product: product);
        var report = new Progress<ByteProgress>(p => progress?.Report(new InstallProgress("Installing",
            $"Installing {name}: {ByteText.GbNumber(p.Done, 2)} of {ByteText.GbNumber(p.Total, 2)} GB",
            p.Total > 0 ? (double)p.Done / p.Total : -1, p.Done, p.Total, Product: product)));
        var (props, uninstall) = DirectApplySetup(msi, installRoot, product, region);
        var result = await Task.Run(() =>
        {
            using var pkg = new MsiPackage(msi);
            return pkg.Apply(installRoot, props, report, ct, uninstall: uninstall,
                             status: text => Say(progress, $"{name}: {text}", product: product), payloadInPlace: payloadInPlace, product: product);
        }, ct);
        File.WriteAllText(logPath, $"{name} applied directly: {result.Files:N0} files ({result.Bytes:N0} bytes), " +
                                   $"{result.RegistryValues} registry values, {result.Classes} COM classes, {result.TypeLibs} type libraries, " +
                                   $"{result.Shortcuts} shortcuts.\r\n");
    }

    internal static (Dictionary<string, string> Properties, MsiPackage.UninstallSetup Uninstall) DirectApplySetup(
        string msi, string installRoot, GameProduct product, PolRegion region)
    {
        var props = new Dictionary<string, string> { ["ALLUSERS"] = "1", [product.ShortcutProperty] = "1", [product.NewShortcutProperty] = "1" };
        var uninstaller = Path.Combine(AppContext.BaseDirectory, "native", product.Uninstaller);
        if (!File.Exists(uninstaller)) throw Shown.Mark(new FileNotFoundException("Some of Provenance's own files are missing. Reinstall Provenance, then try again."));
        return (props, new MsiPackage.UninstallSetup(uninstaller, Path.Combine(installRoot, "Uninstall"), Path.GetDirectoryName(msi)! + "\\",
                                                     PolPaths.Hive(region), product.InstallValue, product.SettingsKey(region)));
    }

    public static (string Viewer, string Ffxi) FindPackages(string unpackedDir) =>
        (Package(unpackedDir, GameProduct.Viewer), Package(unpackedDir, GameProduct.Game));

    private static string Package(string root, GameProduct product) =>
        File.Exists(product.PackageIn(root)) ? product.PackageIn(root) : throw Shown.Mark(new FileNotFoundException(product.NoPackageText));

    // DXSETUP or DISM killed part way can leave the DirectX runtime half installed
    internal static async Task<int> RunAsync(string exe, string args, CancellationToken ct, Action? stopping = null)
    {
        ct.ThrowIfCancellationRequested();
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })
                      ?? throw Shown.Mark(new InvalidOperationException($"Windows couldn't start {Path.GetFileName(exe)}."));
        using (ct.Register(() => stopping?.Invoke()))
            await p.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        return p.ExitCode;
    }

    public static string? LocateExisting(string folder, PolRegion region, Action<Exception>? failed = null)
    {
        try
        {
            var ffxi = FindGameFolder(folder, GameProduct.Game.KeyFile);
            var viewer = FindGameFolder(folder, GameProduct.Viewer.KeyFile);
            if (ffxi == null && viewer == null)
                return $"Couldn't find {GameProduct.Game.Name} in that folder.";
            if (viewer != null && PolEnv.Region(viewer) is { } own) region = own;
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = baseKey.CreateSubKey(PolPaths.Hive(region) + @"\InstallFolder", writable: true)
                            ?? throw Shown.Mark(new InvalidOperationException(NeedsAdmin));
            if (viewer != null) key.SetValue(GameProduct.Viewer.InstallValue, viewer.TrimEnd('\\') + "\\", RegistryValueKind.String);
            if (ffxi != null) key.SetValue(GameProduct.Game.InstallValue, ffxi.TrimEnd('\\') + "\\", RegistryValueKind.String);
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return NeedsAdmin;
        }
        catch (Exception ex)
        {
            failed?.Invoke(ex);
            return Shown.Is(ex) ? ex.Message : "Provenance couldn't save where the game is installed.";
        }
    }

    private static string? FindGameFolder(string start, string marker)
    {
        if (!Directory.Exists(start)) return null;
        if (File.Exists(Path.Combine(start, marker))) return start;
        return Directory.EnumerateDirectories(start).FirstOrDefault(d => File.Exists(Path.Combine(d, marker)))
               ?? Directory.EnumerateDirectories(start).SelectMany(SafeDirs)
                      .FirstOrDefault(e => File.Exists(Path.Combine(e, marker)));
    }

    private static IEnumerable<string> SafeDirs(string d)
    {
        try { return Directory.EnumerateDirectories(d); } catch { return []; }
    }
}
