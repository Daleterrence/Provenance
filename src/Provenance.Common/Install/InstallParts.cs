using Serilog;
using Provenance.Common.PolFormat;

namespace Provenance.Common.Install;

public static class InstallParts
{
    public const string PartsFolder = "parts";
    public const string UnpackedFolder = "unpacked";

    // the old five-part download's files, so leftovers from an older Provenance still get cleaned up
    public static IEnumerable<string> OldPartNames(PolRegion region)
    {
        var tag = region switch { PolRegion.Europe => "EU", PolRegion.Japan => "JP", _ => "US" };
        return Enumerable.Range(1, 5).Select(i => $"FFXIFullSetup_{tag}.part{i}.{(i == 1 ? "exe" : "rar")}").SelectMany(n => new[] { n, n + ".part" });
    }

    public static IEnumerable<string> WorkNames(PolRegion region) => [PartsFolder, UnpackedFolder, .. OldPartNames(region)];

    public static void RemoveDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (Exception e) { Log.Warning(e, "Could not remove {Dir}", dir); }
    }

    public static void RemoveParts(string work, PolRegion region)
    {
        foreach (var dir in new[] { UnpackedFolder, PartsFolder }.Select(d => Path.Combine(work, d)))
            if (Directory.Exists(dir)) RemoveDir(dir);
        foreach (var name in OldPartNames(region))
            try { File.Delete(Path.Combine(work, name)); } catch (Exception e) { Log.Warning(e, "Could not remove {Part}", name); }
    }
}
