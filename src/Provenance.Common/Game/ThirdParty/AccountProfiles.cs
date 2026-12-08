using Provenance.Common.Game.Ashita;
using Provenance.Common.Game.Windower;
using Provenance.Common.Settings;
using Serilog;

namespace Provenance.Common.Game.ThirdParty;

public static class AccountProfiles
{
    public static Account? Find(LauncherSettings s, string? id) => id is null ? null : s.Profiles.FirstOrDefault(a => a.Id == id);

    public static string? Of(Account account, ThirdPartyHook platform) => platform switch
    {
        ThirdPartyHook.Windower => account.WindowerProfile,
        ThirdPartyHook.Ashita => account.AshitaBootConfig,
        _ => null,
    };

    public static void Set(Account account, ThirdPartyHook platform, string? name)
    {
        if (platform == ThirdPartyHook.Windower) account.WindowerProfile = name;
        else if (platform == ThirdPartyHook.Ashita) account.AshitaBootConfig = name;
    }

    public static string? Usable(LauncherSettings s, Account? account, ThirdPartyHook platform) =>
        account is not null && Of(account, platform) is { } own ? Existing(PlayTarget.For(s, own, platform)) : null;

    public static string? ToPin(LauncherSettings s, Account account, ThirdPartyHook platform) =>
        platform is ThirdPartyHook.Windower or ThirdPartyHook.Ashita && Of(account, platform) is null ? Existing(PlayTarget.For(s, null, platform)) : null;

    private static string? Existing(PlayTarget target) =>
        target.Picked(target.Platform == ThirdPartyHook.Windower ? WindowerInstall.Profiles(target.Dir) : AshitaBootFiles.List(target.Dir));

    public static void Remember(ISettingsService settings, string? accountId, ThirdPartyHook platform, string? name)
    {
        if (accountId is null || platform is not (ThirdPartyHook.Windower or ThirdPartyHook.Ashita)) return;
        settings.SaveChange(s =>
        {
            if (Find(s, accountId) is { } a) Set(a, platform, name);
        });
    }

    public static void Pin(ISettingsService settings, string accountId, ThirdPartyHook platform, string name) =>
        settings.SaveChange(s =>
        {
            if (Find(s, accountId) is { } a && Of(a, platform) is null) Set(a, platform, name);
        });

    internal static void SayStart(LauncherSettings s, Account? account, ThirdPartyHook platform, string? given, string? used)
    {
        if (platform is not (ThirdPartyHook.Windower or ThirdPartyHook.Ashita)) return;
        string what = platform == ThirdPartyHook.Ashita ? "Ashita boot configuration" : "Windower profile";
        string name = Shown(used ?? PlayTarget.For(s, null, platform).Profile, platform);
        if (given is not null)
            Log.Information("Starting with the {What} {Name} this login was given", what, name);
        else if (used is not null)
            Log.Information("Starting with the {What} {Name}, account {Account}'s own", what, name, account?.Id);
        else if (account is not null && Of(account, platform) is { } own)
            Log.Information("The {What} {Own} saved for account {Account} isn't there any more, so it starts with the default {Name}", what, Shown(own, platform), account.Id, name);
        else
            Log.Information("Starting with the default {What} {Name}, account {Account} has none of its own", what, name, account?.Id);
    }

    private static string Shown(string name, ThirdPartyHook platform) =>
        name.Length > 0 ? name : platform == ThirdPartyHook.Windower ? "Default (no name)" : "none";

    internal static void Repoint(LauncherSettings s, ThirdPartyHook platform, string old, string? replacement)
    {
        foreach (var a in s.Profiles.Where(a => LaunchProfiles.Same(Of(a, platform), old))) Set(a, platform, replacement);
    }
}
