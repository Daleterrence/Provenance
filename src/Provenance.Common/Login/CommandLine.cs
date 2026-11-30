using Provenance.Common.Game.ThirdParty;

namespace Provenance.Common.Login;

public sealed record PlayRequest(string Handle, ThirdPartyHook? Platform, string? Profile, string? Character = null, string? World = null);

public static class CommandLine
{
    public const string BothPlatforms = "Choose either --windower or --ashita, not both.";

    public const string NeedsPlay = "Add --play \"<handle name>\" to say which account to log in.";

    public static string NeedsName(string flag) => $"{flag} needs a name after it.";

    public const string BadCharacter = "--character needs a character's name: letters only, up to 15.";

    public const string BadWorld = "--world needs a world's name: letters and numbers only, up to 15.";

    public const string WorldNeedsCharacter = "--world goes with --character, to say which world that character is on.";

    public static string UnknownSwitch(string name) =>
        $"Provenance doesn't know the switch {name}. To log in from the command line, use --play \"<handle name>\" with --windower or --ashita.";

    public static PlayRequest? Parse(IReadOnlyList<string> args, out string? problem, IReadOnlyCollection<string>? appSwitches = null)
    {
        problem = null;
        string? handle = null, profile = null, character = null, world = null;
        bool ours = false, windower = false, ashita = false;
        for (int i = 0; i < args.Count; i++)
        {
            var (name, inline) = Split(args[i]);
            switch (name)
            {
                case "--play" or "--profile" or "--character" or "--world":
                    ours = true;
                    var value = (inline ?? (i + 1 < args.Count && !IsSwitch(args[i + 1]) ? args[++i] : null))?.Trim();
                    if (string.IsNullOrEmpty(value))
                    {
                        problem = NeedsName(name);
                        return null;
                    }
                    if (name == "--play") handle = value;
                    else if (name == "--profile") profile = value;
                    else if (name == "--character") character = value;
                    else world = value;
                    break;
                case "--windower":
                    ours = windower = true;
                    break;
                case "--ashita":
                    ours = ashita = true;
                    break;
                default:
                    if ((args[i].StartsWith('-') || args[i].StartsWith('/')) && appSwitches?.Contains(name, StringComparer.OrdinalIgnoreCase) != true)
                    {
                        problem = UnknownSwitch(args[i].Split('=', 2)[0]);
                        return null;
                    }
                    break;
            }
        }
        if (!ours) return null;
        problem = handle is null ? NeedsPlay : windower && ashita ? BothPlatforms : character is not null && !AutoLogin.IsName(character) ? BadCharacter
            : world is not null && character is null ? WorldNeedsCharacter : world is not null && !AutoLogin.IsWorld(world) ? BadWorld : null;
        if (problem is not null) return null;
        return new PlayRequest(handle!, windower ? ThirdPartyHook.Windower : ashita ? ThirdPartyHook.Ashita : null, profile, character, world);
    }

    private static bool IsSwitch(string arg) => arg.StartsWith("--", StringComparison.Ordinal);

    private static (string Name, string? Value) Split(string arg)
    {
        int eq = IsSwitch(arg) ? arg.IndexOf('=') : -1;
        return eq < 0 ? (arg.ToLowerInvariant(), null) : (arg[..eq].ToLowerInvariant(), arg[(eq + 1)..]);
    }
}
