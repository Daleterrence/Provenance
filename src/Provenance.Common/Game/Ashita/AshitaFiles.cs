namespace Provenance.Common.Game.Ashita;

internal static class AshitaFiles
{
    private const int SharingViolation = 32, LockViolation = 33, MappedFile = 1224;

    // a loaded dll can still be renamed, so asking to write to it is the only way to find out the game has it
    public static bool InUse(string target)
    {
        if (!File.Exists(target)) return false;
        FileAttributes? readOnly = null;
        try
        {
            var attrs = File.GetAttributes(target);
            if (attrs.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(target, attrs & ~FileAttributes.ReadOnly);
                readOnly = attrs;
            }
            using var _ = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException e) when ((e.HResult & 0xFFFF) is SharingViolation or LockViolation or MappedFile) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            if (readOnly is { } was) TrySetAttributes(target, was);
        }
    }

    public static void ClearReadOnly(string path)
    {
        var attrs = File.GetAttributes(path);
        if (attrs.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    public static void MakeFolders(string dir, List<string> made)
    {
        for (var d = dir; !Directory.Exists(d); d = Path.GetDirectoryName(d)!) made.Add(d);
        Directory.CreateDirectory(dir);
    }

    public static void RemoveMadeFolders(List<string> made)
    {
        foreach (var dir in made.OrderByDescending(d => d.Length))
        {
            try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void TrySetAttributes(string path, FileAttributes attrs)
    {
        try { File.SetAttributes(path, attrs); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
