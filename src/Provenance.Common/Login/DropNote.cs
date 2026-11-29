using Provenance.Common.Hook;
using Provenance.Common.IO;

namespace Provenance.Common.Login;

public sealed record DropNote(string Error, string? Character, string? World)
{
    public static readonly IReadOnlyList<string> Errors =
        ["FFXI-3115", "FFXI-3331", "FFXI-2001", "FFXI-3001", "FFXI-4001", "FFXI-4002", "FFXI-4003", "POL-2059"];

    private const int MaxBytes = 256;

    public static DropNote? Take(int polPid)
    {
        var path = HookFiles.PathFor(polPid, HookContract.Files.Dropped);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            var text = file.Length > MaxBytes ? "" : SharedFile.ReadAllText(path);
            HookFiles.Delete(polPid, HookContract.Files.Dropped);
            return Parse(text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static DropNote? Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.Split('=', 2) is [var key, var value]) values[key] = value;
        if (values.GetValueOrDefault("error") is not { } error || !Errors.Contains(error)) return null;
        return values.GetValueOrDefault("name") is { } name && AutoLogin.IsName(name)
            ? new(error, name, AutoLogin.WorldNamed(values.GetValueOrDefault("world")))
            : new(error, null, null);
    }
}
