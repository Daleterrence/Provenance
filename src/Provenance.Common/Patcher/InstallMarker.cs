namespace Provenance.Common.Patcher;

// the viewer sets pub\all\install.inf aside while it changes its own files, and only puts it back once they're all in
internal static class InstallMarker
{
    private static string Inf(string viewerDir) => Path.Combine(viewerDir, "pub", "all", "install.inf");

    public static void Restore(string viewerDir)
    {
        var inf = Inf(viewerDir);
        if (!File.Exists(inf) && File.Exists(inf + ".bk")) File.Move(inf + ".bk", inf);
    }

    public static bool Aside(string viewerDir)
    {
        var inf = Inf(viewerDir);
        if (!File.Exists(inf)) return false;
        File.Move(inf, inf + ".bk", overwrite: true);
        return true;
    }

    public static void Back(string viewerDir) => File.Move(Inf(viewerDir) + ".bk", Inf(viewerDir), overwrite: true);

    public static T Around<T>(string viewerDir, Func<T> apply)
    {
        bool moved = Aside(viewerDir);
        var r = apply();
        if (moved) Back(viewerDir);
        return r;
    }
}
