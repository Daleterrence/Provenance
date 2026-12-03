using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Provenance.Common.Hook;
using Provenance.Common.IO;
using Provenance.Common.Security;
using Serilog;

namespace Provenance.Common.Social;

// Heard is a name from the search server for a character whose profile gives none. Only the game's chat lines use it
public sealed record KnownCharacter(string Name, string Why = "", string Heard = "");

public sealed class CharacterNames
{
    private const int Version = 2;
    private readonly string? _path;
    private readonly Dictionary<string, KnownCharacter> _known = new(StringComparer.Ordinal);
    private (DateTime, long) _fileWas;
    private readonly bool _forHook;

    private sealed class Saved
    {
        public int Version { get; set; }
        public string Check { get; set; } = "";
        public Dictionary<string, KnownCharacter> Characters { get; set; } = new();
    }

    public CharacterNames(string? path = null, bool forHook = false)
    {
        _forHook = forHook || path is null;
        if (path is null)
        {
            if (AppPaths.UserData is not { } userData) return;
            path = Path.Combine(userData, "characters.json");
        }
        _path = path;
        Load();
        TellHook();
    }

    private static readonly Regex Plain = new(@"^[A-Za-z]{1,15}\z");
    private static readonly Regex KeyText = new(@"^[0-9a-f]{16}\z");

    // the hook reads only the first 256KB, and a name that isn't plain letters never reaches the game's chat
    internal static string HookText(IEnumerable<KeyValuePair<string, KnownCharacter>> known)
    {
        var text = new StringBuilder();
        foreach (var (id, name) in FfxiWorlds.All) text.Append("w ").Append(id).Append(' ').Append(name).Append('\n');
        int written = 0;
        foreach (var (key, c) in known)
        {
            if (!KeyText.IsMatch(key)) continue;
            if ((c?.Name is { Length: > 0 } shown ? shown : c?.Heard) is not { } name || !Plain.IsMatch(name)) continue;
            if (++written > 5000) break;
            text.Append("c ").Append(key).Append(' ').Append(name).Append('\n');
        }
        return text.ToString();
    }

    private void TellHook()
    {
        if (!_forHook) return;
        try { HookFiles.WriteShared(HookContract.Files.Characters, HookText(_known)); }
        catch (Exception e)
        {
            Log.Warning("Character names: {Line}", $"the names for the game's chat lines couldn't be written ({e.GetType().Name}: {e.Message})");
        }
    }

    public int Count => _known.Count;

    public KnownCharacter? Get(string key) => _known.TryGetValue(key, out var c) ? c : null;

    public void Remember(string key, KnownCharacter c)
    {
        var was = Get(key);
        if (c.Heard.Length == 0 && was is { Heard.Length: > 0 }) c = c with { Heard = was.Heard };
        if (c == was) return;
        _known[key] = c;
        Save();
    }

    // only ever fills in Heard, never the shown name, as only the profile says whether that's private
    public bool Learn(string key, string? name)
    {
        if (name is null || !Plain.IsMatch(name)) return false;
        var known = Get(key);
        if (known is { Name.Length: > 0 } || known?.Heard == name) return false;
        Remember(key, (known ?? new KnownCharacter("")) with { Heard = name });
        return true;
    }

    public void Refresh()
    {
        if (Load()) TellHook();
    }

    private bool Load()
    {
        if (_path is null) return false;
        var info = new FileInfo(_path);
        var now = info.Exists ? (info.LastWriteTimeUtc, info.Length) : default;
        if (now == _fileWas) return false;
        int had = _known.Count;
        if (Read(_path, out bool old) is not { } read) return false;
        _fileWas = now;
        foreach (var (key, c) in read) _known.TryAdd(key, c);
        if (old) Save();
        return _known.Count != had;
    }

    // other error codes and an empty name aren't kept, nobody's seen what those mean for an FFXI profile yet
    public static KnownCharacter? FromAnswer(string state, PolCharacterLookup? r) => state switch
    {
        "done" when r is { NameState: ProfileFieldState.Shown, Name.Length: > 0 } => new(r.Name),
        "done" when r is { NameState: ProfileFieldState.Private } => new("", "private"),
        // -0x14cc, the viewer's "Selected profile is hidden."
        "failed:-5324" => new("", "private"),
        "failed:no profile" => new("", "not found"),
        _ => null,
    };

    public static KnownCharacter? FromProfile(PolFfxiProfile r) =>
        r is { NameState: ProfileFieldState.Shown, Name.Length: > 0 } ? new(r.Name)
        : r.NameState == ProfileFieldState.Private ? new("", "private") : null;

    private static Dictionary<string, KnownCharacter>? Read(string path, out bool old)
    {
        old = false;
        Saved? saved;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return new();
            saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(path));
        }
        catch { return new(); }
        if (saved is not { Version: 1 or Version, Characters: not null }) return new();
        old = saved.Version == 1;
        var all = new Dictionary<string, KnownCharacter>(StringComparer.Ordinal);
        try
        {
            if (!old && saved.Check != CharacterKeys.NamesCheck) return all;
            foreach (var (key, c) in saved.Characters)
                if (c is not null && (old ? OldKey(key) : key) is { } k)
                    all[k] = c with { Name = c.Name ?? "", Why = c.Why ?? "", Heard = c.Heard ?? "" };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException) { return null; }
        return all;
    }

    private static string? OldKey(string key) =>
        key.Split(':') is [var sid, var id] && uint.TryParse(sid, out var ctsid) && ulong.TryParse(id, out var ctid)
            ? new CharacterId(ctsid, ctid).Key : null;

    private void Save()
    {
        if (_path is null) return;
        using var gate = Lock(_path + ".lock");
        try
        {
            if (Read(_path, out _) is not { } all)
            {
                Log.Warning("Character names: {Line}", $"{Path.GetFileName(_path)} couldn't be read to add to it, so it's left as it is");
                return;
            }
            foreach (var (key, c) in _known) all[key] = c;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            AtomicFile.Write(_path, JsonSerializer.Serialize(new Saved { Version = Version, Check = CharacterKeys.NamesCheck, Characters = all }));
            foreach (var (key, c) in all) _known.TryAdd(key, c);
            var info = new FileInfo(_path);
            _fileWas = (info.LastWriteTimeUtc, info.Length);
            TellHook();
        }
        catch (Exception e)
        {
            Log.Warning("Character names: {Line}", $"{Path.GetFileName(_path)} couldn't be saved ({e.GetType().Name}: {e.Message})");
        }
    }

    private static IDisposable? Lock(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return AdminLock.TryAcquireFile(path, TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
