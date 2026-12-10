using System.Text.RegularExpressions;
using Provenance.Common.PolFormat;

namespace Provenance.Common.Install;

public sealed record GameProduct
{
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public required string ShortName { get; init; }
    public required string FolderName { get; init; }
    public required string KeyFile { get; init; }
    public required int PatchId { get; init; }
    public required string Package { get; init; }
    public required string ShortcutProperty { get; init; }
    public required string NewShortcutProperty { get; init; }
    public required string Uninstaller { get; init; }
    public required string LogFile { get; init; }
    public required IReadOnlyList<(PolRegion Region, string Code)> ProductCodes { get; init; }
    public required IReadOnlyList<(PolRegion Region, string Code)> NewProductCodes { get; init; }
    public required Func<PolRegion, string> SettingsKey { get; init; }

    public string InstallValue => PatchId.ToString("0000");

    public string NoPackageText => $"The unpacked installer doesn't have a {Name} package in it.";

    public static readonly GameProduct Viewer = new()
    {
        Slug = "viewer", Name = "PlayOnline Viewer", ShortName = "PlayOnline", FolderName = "PlayOnlineViewer",
        KeyFile = "pol.exe", PatchId = 1000, Package = @"PlayOnline\PlayOnlineViewer.msi",
        ShortcutProperty = "MAKEPOLSHORTCUT", NewShortcutProperty = "POL_CREATE_DESKTOP_SHORTCUT",
        Uninstaller = "Provenance - PlayOnline Uninstall.exe", LogFile = "playonline.log",
        SettingsKey = PolPaths.ViewerKey,
        ProductCodes =
        [
            (PolRegion.UnitedStates, "{81784E3A-1BDA-4743-B5F8-04E59DC7E031}"),
            (PolRegion.Europe, "{F65CC5FB-3089-483C-8504-14EA5F58DD1D}"),
            (PolRegion.Japan, "{E58BCEA5-A722-4FCA-89D5-C89E18B4E3FE}"),
        ],
        NewProductCodes =
        [
            (PolRegion.UnitedStates, "{2ABC4D4E-39EB-400F-AE38-EC51FB4E3DB8}"),
            (PolRegion.Europe, "{BB4EA1F9-D349-4B8B-895E-F7392DABF03C}"),
            (PolRegion.Japan, "{CD29A879-F8C4-472A-83F1-CC65B9ACA3F5}"),
        ],
    };

    public static readonly GameProduct Game = new()
    {
        Slug = "ffxi", Name = "FINAL FANTASY XI", ShortName = "FINAL FANTASY XI", FolderName = "FINAL FANTASY XI",
        KeyFile = "FFXiMain.dll", PatchId = 1, Package = @"FINAL_FANTASY_XI\FINAL_FANTASY_XI.msi",
        ShortcutProperty = "MAKEFFXISHORTCUT", NewShortcutProperty = "FFXI_CREATE_DESKTOP_SHORTCUT",
        Uninstaller = "Provenance - FINAL FANTASY XI Uninstall.exe", LogFile = "ffxi.log",
        SettingsKey = PolPaths.FfxiKey,
        ProductCodes =
        [
            (PolRegion.UnitedStates, "{07EB4C8B-3869-49B4-8CF8-D6D9FB8C8026}"),
            (PolRegion.Europe, "{549BFF68-9B3D-46BE-88E3-BD4F7C6DEB36}"),
            (PolRegion.Japan, "{55DAC7CD-71AF-40DA-9BE0-AB5358EA0069}"),
        ],
        NewProductCodes =
        [
            (PolRegion.UnitedStates, "{B589D99F-FF39-48D9-A1A1-FC4900E33663}"),
            (PolRegion.Europe, "{7B6638BB-1A99-4490-8B9E-FDDCB679547F}"),
            (PolRegion.Japan, "{CCCD5335-B307-485F-B9D7-581D279C291D}"),
        ],
    };

    public static readonly IReadOnlyList<GameProduct> All = [Viewer, Game];

    public static GameProduct? FromSlug(string slug) => All.FirstOrDefault(p => p.Slug == slug);

    public static bool Installs(PolRegion region) => Viewer.ProductCodes.Any(c => c.Region == region);

    public string ProductCode(PolRegion region) =>
        ProductCodes.FirstOrDefault(c => c.Region == region) is { Code: not null } c
            ? c.Code
            : throw new ArgumentOutOfRangeException(nameof(region), region, "Provenance doesn't install this region.");

    public IReadOnlyList<string> CodesFor(PolRegion region) =>
        [ProductCode(region), .. NewProductCodes.Where(c => c.Region == region).Select(c => c.Code)];

    public string? WindowsInstallerCode(PolRegion region, Func<string, bool> isInstalled) =>
        CodesFor(region).FirstOrDefault(isInstalled);

    public string PackageIn(string root) => Path.Combine(root, Package);

    // the viewer makes these itself, SE's new US package just seeds a few (saved logins included), so they're the player's
    public bool PlayersOwn(string rel) =>
        Slug == Viewer.Slug && Regex.IsMatch(rel.Replace('\\', '/'), "^(usr|tmp|pub/home[0-9]{2})/", RegexOptions.IgnoreCase);
}
