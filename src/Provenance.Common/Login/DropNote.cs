using Provenance.Common.Hook;
using Provenance.Common.IO;

namespace Provenance.Common.Login;

public sealed record DropNote(string Error, string? Character, string? World)
{
    public static readonly IReadOnlyList<string> Errors =
    [
        "FFXI-3115", "FFXI-3331", "FFXI-2001", "FFXI-3001", "FFXI-4001", "FFXI-4002", "FFXI-4003", "FFXI-3109",
        "POL-2059", "POL-0024", "POL-0035", "POL-0128", "POL-0207", "POL-0250", "POL-0251", "POL-0252", "POL-0512", "POL-0515",
        "POL-1024", "POL-1025", "POL-1055", "POL-2063", "POL-4534",
    ];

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
