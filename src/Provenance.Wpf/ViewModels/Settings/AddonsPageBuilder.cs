using System.Globalization;
using System.IO;
using Provenance.Common;
using Provenance.Common.Game.Ashita;
using Provenance.Common.Game.ThirdParty;
using Provenance.Common.Game.Windower;
using Provenance.Common.Hook;
using Provenance.Common.Login;
using Provenance.Common.Security;
using Provenance.Wpf.Services;
using Serilog;

namespace Provenance.Wpf.ViewModels.Settings;

internal static class AddonsPageBuilder
{
    private const string LoadedBy = "already loaded by ";

    internal static AddonsScan? Scan(AddonsTarget target) => target switch
    {
        { Platform: ThirdPartyHook.Windower, Folder: { } dir } when !FolderPins.Linked(dir) => ScanWindower(dir),
        { Platform: ThirdPartyHook.Ashita, Folder: { } dir } when !string.IsNullOrWhiteSpace(target.Profile) && File.Exists(AddonSwitches.BootPath(dir, target.Profile)) => ScanAshita(dir),
        _ => null,
    };

    private static WindowerScan ScanWindower(string dir)
    {
        var addonsXml = WindowerAddons.AddonsXml(dir);
        return new WindowerScan(WindowerPlugins.Scan(dir), WindowerAddons.Scan(dir, addonsXml, readmes: true), WindowerAddonTree.Load(WindowerAddonTree.CachePath(dir)), addonsXml);
    }

    internal static void KeepOff(AddonsTarget target, bool autoLogin)
    {
        if (target is { Platform: ThirdPartyHook.Windower, Folder: { } win } && !FolderPins.Linked(win)) DisabledLoads.ApplyWindower(win, autoLogin);
        else if (target is { Platform: ThirdPartyHook.Ashita, Folder: { } ash } && !string.IsNullOrWhiteSpace(target.Profile))
            DisabledLoads.ApplyAshita(ash, target.Profile, autoLogin);
    }

    private static AshitaScan ScanAshita(string dir)
    {
        var docs = AshitaDocs.Scan(dir);
        return new AshitaScan(AshitaAddons.Scan(dir, docs), AshitaPlugins.Scan(dir, docs));
    }

    internal static AddonsPage Build(AddonsTarget target, IReadOnlyDictionary<string, WindowerAddonList> lists, WindowerAddonList? extras, AddonsScan? scan,
                                     bool autoLogin) => target switch
    {
        { Platform: ThirdPartyHook.Windower, Folder: null } =>
            AddonsPage.Empty("Provenance couldn't find Windower. Choose its folder under Windower/Ashita first."),
        { Platform: ThirdPartyHook.Windower, Folder: { } dir } when FolderPins.Linked(dir) => AddonsPage.Empty(WindowerInstall.LinkedText),
        { Platform: ThirdPartyHook.Windower, Folder: { } dir } => BuildWindower(dir, target.Profile, lists, extras, scan as WindowerScan, autoLogin),
        { Platform: ThirdPartyHook.Ashita, Folder: null } =>
            AddonsPage.Empty("Provenance couldn't find Ashita. Choose its folder under Windower/Ashita first."),
        { Platform: ThirdPartyHook.Ashita, Folder: { } dir } => BuildAshita(dir, target.Profile, scan as AshitaScan, autoLogin),
        _ => AddonsPage.Empty("Choose Windower or Ashita and its folder under Windower/Ashita first."),
    };

    private static AddonsPage BuildWindower(string dir, string profileName, IReadOnlyDictionary<string, WindowerAddonList> lists, WindowerAddonList? extras,
                                      WindowerScan? scan, bool autoLogin)
    {
        scan ??= (WindowerScan)Scan(new AddonsTarget(ThirdPartyHook.Windower, dir, profileName))!;
        var page = new AddonsPage { Platform = ThirdPartyHook.Windower };
        WindowerSettingsFile file;
        bool locked = false;
        try { file = WindowerSettingsFile.Load(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not read Windower's settings.xml");
            file = WindowerSettingsFile.Empty();
            locked = true;
            page.Problem = "Provenance couldn't read Windower's settings.xml, so its list can't be changed right now. Close anything that has it open, then come back to this page.";
        }
        if (file.LoadError is not null)
        {
            locked = true;
            page.Problem = AddonSwitches.Unreadable(file);
        }
        var profile = file.Find(profileName);
        page.Key = profile?.Name ?? profileName;
        page.Display = WindowerInstall.DisplayName(page.Key, file.Profiles.Select(p => p.Name).ToList());
        page.Branch = file.Branch;
        page.Intro = "Turn addons and plugins on or off. Changes save straight away.";
        var effective = WindowerAddonList.Effective(file, lists, page.Key, extras);
        page.UseGlobal = effective.UseGlobal;
        page.ListLocked = locked;
        profile ??= new WindowerProfile();
        bool frozen = locked && effective.UseGlobal;

        bool Listed(List<string> names, string name) => names.Contains(name, StringComparer.OrdinalIgnoreCase);
        var plugins = scan.Plugins.Where(p => !p.Required && (!p.Hidden || p.Installed || Listed(effective.Plugins, p.Listing.Key))).ToList();
        var missingPlugins = Missing(effective.Plugins, scan.Plugins.Select(p => p.Listing.Key));
        var pluginNames = plugins.Select(p => p.Listing.Key).Concat(missingPlugins).ToList();
        var installed = scan.Addons.Select(a => a.Listing.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notInstalled = (scan.Tree?.Addons ?? []).Where(t => !installed.Contains(t.Name)).ToList();
        var missingAddons = Missing(effective.Addons, scan.Addons.Select(a => a.Listing.Key).Concat(notInstalled.Select(t => t.Name)));
        var addonNames = scan.Addons.Select(a => a.Listing.Key).Concat(notInstalled.Select(t => t.Name)).Concat(missingAddons).ToList();

        var loadedPlugins = Reasons(dir, profile, scan, AddonKind.Plugin, pluginNames);
        var loadedAddons = Reasons(dir, profile, scan, AddonKind.Addon, addonNames);
        var inScripts = WindowerScripts.All(dir)
            .SelectMany(s => s.Loads.Where(l => l.Live).Select(l => (l.Name, l.Plugin, File: Path.GetFileName(s.Path)))).ToList();
        var scriptPlugins = new Lazy<Dictionary<string, string>>(() => Reasons(dir, new WindowerProfile(), scan, AddonKind.Plugin, pluginNames));
        var scriptAddons = new Lazy<Dictionary<string, string>>(() => Reasons(dir, new WindowerProfile(), scan, AddonKind.Addon, addonNames));
        static bool ByFile(Dictionary<string, string> reasons, string key) => reasons.TryGetValue(key, out var why) && why.StartsWith(LoadedBy, StringComparison.Ordinal);

        RowData Row(AddonKind kind, AddonListing listing, bool isInstalled, bool installable, bool windowerPlugin = true, bool official = false,
                    AddonBadge? problem = null)
        {
            var key = listing.Key;
            var badges = new List<AddonBadge>();
            bool canTurnOn = true;
            if (!isInstalled) badges.Add(installable ? Badges.Install : Badges.NotInWindower);
            else if (!windowerPlugin)
            {
                badges.Add(Badges.NotAPlugin);
                canTurnOn = false;
            }
            else if (problem is not null)
            {
                badges.Add(problem);
                canTurnOn = false;
            }
            bool replaced = autoLogin && kind == AddonKind.Addon && Same(key, AutoLogin.WindowerAddon);
            var reasons = kind == AddonKind.Addon ? loadedAddons : loadedPlugins;
            bool loads = ByFile(reasons, key), byCommand = loads && !reasons[key].EndsWith("init.txt", StringComparison.Ordinal);
            bool byScript = loads && (!byCommand || ByFile((kind == AddonKind.Addon ? scriptAddons : scriptPlugins).Value, key));
            // "" is a script Provenance can't edit: a link, or too big to read whole
            string? script = inScripts.FirstOrDefault(l => l.Plugin == (kind == AddonKind.Plugin) && Same(l.Name, key)).File ?? (byScript ? "" : null);
            if (replaced) badges.Add(script is null ? Badges.Replaced : script.Length > 0 ? Badges.StillLoaded("Windower", script) : Badges.StillLocked("Windower"));
            else if (byCommand) badges.Add(Badges.InitCommand);
            else if (byScript) badges.Add(script!.Length > 0 ? Badges.Script(script) : Badges.LockedScript);
            bool on = replaced ? script is not null : loads || Listed(kind == AddonKind.Addon ? effective.Addons : effective.Plugins, key);
            return new RowData(kind, listing)
            {
                On = on, HasSwitch = replaced || byCommand || script != "", CanChange = !frozen && !replaced && (canTurnOn || on), CanInstall = !isInstalled && installable,
                Badges = badges, Team = official ? "Windower" : null, ReplacedByAutoLogin = replaced, FromInitCommand = byCommand && !replaced,
            };
        }

        var repo = (scan.Tree?.Addons ?? []).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AddonListing Offered(WindowerAddon t) => scan.AddonsXml.TryGetValue(t.Name, out var x)
            ? new AddonListing(t.Name, t.Name, null, x.Author, x.Description, null) : AddonListing.Named(t.Name);
        AddonListing Linked(AddonListing l) =>
            scan.AddonsXml.ContainsKey(l.Key) && scan.Tree?.Find(l.Key) is { } t && WindowerAddonTree.ReadmeLink(t, file.Branch) is { } link
                ? l with { Docs = new AddonDocs(AddonDocsKind.Link, link) } : l;
        page.Plugins = plugins.Select(p => Row(AddonKind.Plugin, p.Listing, p.Installed, p.InManifest, p.IsWindowerPlugin, official: p.InManifest, problem: WindowerProblem(p)))
            .Concat(missingPlugins.Select(n => Row(AddonKind.Plugin, AddonListing.Named(n), false, false)))
            .OrderByDescending(r => r.On).ThenBy(r => r.Listing.Name, StringComparer.OrdinalIgnoreCase).ToList();
        page.Addons = scan.Addons.Select(a => Row(AddonKind.Addon, Linked(a.Listing), true, false, official: repo.Contains(a.Listing.Key)))
            .Concat(notInstalled.Select(t => Row(AddonKind.Addon, Linked(Offered(t)), false, true, official: true)))
            .Concat(missingAddons.Select(n => Row(AddonKind.Addon, AddonListing.Named(n), false, false)))
            .OrderByDescending(r => r.On).ThenBy(r => r.Listing.Name, StringComparer.OrdinalIgnoreCase).ToList();
        page.NoAddons = $"No addons found in {Path.Combine(dir, "addons")}.";
        page.NoPlugins = $"No plugins found in {Path.Combine(dir, "plugins")}.";
        return page;
    }

    private static List<string> Missing(IEnumerable<string> listed, IEnumerable<string> known)
    {
        var seen = new HashSet<string>(known, StringComparer.OrdinalIgnoreCase);
        return listed.Where(n => !string.IsNullOrWhiteSpace(n) && seen.Add(n)).ToList();
    }

    private static Dictionary<string, string> Reasons(string dir, WindowerProfile profile, WindowerScan scan, AddonKind kind, List<string> names)
    {
        var list = kind == AddonKind.Addon ? new WindowerAddonList { Addons = names } : new WindowerAddonList { Plugins = names };
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var launch = WindowerAddonList.ForLaunch(dir, profile, list, scan.Plugins, scan.Addons);
        foreach (var s in launch.Skipped)
        {
            int at = s.LastIndexOf(" (", StringComparison.Ordinal);
            if (at > 0 && s.EndsWith(')')) reasons.TryAdd(s[..at], s[(at + 2)..^1]);
        }
        foreach (var n in kind == AddonKind.Addon ? launch.InitCommandAddons : launch.InitCommandPlugins) reasons.TryAdd(n, LoadedBy + "the profile's init command");
        return reasons;
    }

    private static AddonsPage BuildAshita(string dir, string bootName, AshitaScan? scan, bool autoLogin)
    {
        if (string.IsNullOrWhiteSpace(bootName)) return AddonsPage.Empty("Choose a boot configuration under Windower/Ashita first.");
        var path = AddonSwitches.BootPath(dir, bootName);
        if (!File.Exists(path))
            return AddonsPage.Empty($"The boot configuration {bootName} isn't in Ashita's config\\boot folder any more. Choose another one under Windower/Ashita.");
        scan ??= ScanAshita(dir);
        var page = new AddonsPage
        {
            Platform = ThirdPartyHook.Ashita, Key = bootName, Display = AshitaBootFiles.ShownName(dir, bootName),
            Intro = "Turn addons and plugins on or off for this boot configuration. Changes save straight away.",
        };
        AshitaBootConfig boot;
        try { boot = AshitaBootConfig.Load(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not read the Ashita boot configuration {Boot}", bootName);
            return AddonsPage.Empty($"Provenance couldn't read the boot configuration {bootName}. If it's open in another program, close it and come back to this page.");
        }
        bool readOnly = AshitaBootFiles.IsShippedExample(bootName);
        if (readOnly)
            page.Problem = HookFailures.AshitaExampleFile(page.Display);
        AshitaScript script;
        try
        {
            var opened = AddonSwitches.OpenScript(dir, boot.Script);
            if (opened is null) page.Problem ??= $"The script {boot.Script} isn't in Ashita's scripts folder, so Provenance can't read what it loads.";
            script = opened ?? AshitaScript.FromBytes([]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not read the Ashita script {Script}", boot.Script);
            script = AshitaScript.FromBytes([]);
            readOnly = true;
            page.Problem = ErrorText.Of(e, $"Provenance couldn't read the script {boot.Script}.");
        }

        var family = script.Family();
        string shipped = AshitaScript.PathFor(dir, "default.txt") ?? "";
        string? LoadedIn(AddonKind kind, string key) =>
            family.Where((s, i) => s.FilePath is { } file && (i == 0 || !PathInside.Same(file, shipped)))
                  .FirstOrDefault(s => s.HasLoad(key, kind == AddonKind.Plugin))?.FilePath is { } found ? Path.GetFileName(found) : null;

        RowData Row(AddonKind kind, AddonListing listing, AshitaLoad state, bool installed, AddonBadge? problem = null)
        {
            var key = listing.Key;
            var badges = new List<AddonBadge>();
            if (!installed) badges.Add(Badges.NotInAshita);
            if (problem is not null) badges.Add(problem);
            else if (installed && !AddonSwitches.Loadable(kind, key)) badges.Add(problem = Badges.BadName);
            bool replaced = autoLogin && kind == AddonKind.Addon && Same(key, AutoLogin.AshitaAddon);
            bool on = state == AshitaLoad.On, canTurnOn = installed && problem is null, hasSwitch = true;
            // the launch copy turns it off in the boot configuration's own script whatever happens, a script that one pulls in is all that's left
            string? still = replaced ? family.Skip(1).FirstOrDefault(s => s.FilePath is not null && s.HasLoad(key, false))?.FilePath : null;
            if (still is not null) badges.Add(PathInside.Same(still, shipped) ? Badges.StillLocked("Ashita") : Badges.StillLoaded("Ashita", Path.GetFileName(still)));
            else if (replaced) badges.Add(Badges.Replaced);
            else if (state == AshitaLoad.ByScript)
            {
                on = script.EndsLoaded(kind == AddonKind.Addon, key);
                var file = on ? LoadedIn(kind, key) : null;
                hasSwitch = file is not null;
                badges.Add(file is not null ? Badges.AshitaScript(file) : Badges.SetByScript);
            }
            return new RowData(kind, listing)
            {
                On = replaced ? still is not null : on, HasSwitch = hasSwitch, CanChange = !readOnly && !replaced && (canTurnOn || on), Badges = badges,
                Team = AshitaTeam(kind, key), ReplacedByAutoLogin = replaced,
            };
        }

        List<RowData> Rows(AddonKind kind, IEnumerable<(AddonListing Listing, AddonBadge? Problem)> found, IEnumerable<string> loaded,
                           Func<string, AshitaLoad> state)
        {
            var list = found.ToList();
            return list.Select(f => Row(kind, f.Listing, state(f.Listing.Key), true, f.Problem))
                .Concat(Missing(loaded, list.Select(f => f.Listing.Key)).Select(n => Row(kind, AddonListing.Named(n), state(n), false)))
                .OrderByDescending(r => r.On).ThenBy(r => r.Listing.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        page.Addons = Rows(AddonKind.Addon,
            scan.Addons.Select(a => (a.Listing, a.NotForAshitaV4 ? Badges.NotForV4 : (AddonBadge?)null)),
            script.Addons.Select(a => a.Name), script.Addon);
        page.Plugins = Rows(AddonKind.Plugin,
            scan.Plugins.Where(p => p.Kind == AshitaPluginKind.Plugin)
                .Select(p => (p.Listing, AshitaProblem(p))),
            script.Plugins.Select(p => p.Name), script.Plugin);

        var pol = boot.PolPlugins;
        AshitaLoad PolState(string n) => pol.Any(p => Same(p.Name, n) && p.On) ? AshitaLoad.On : AshitaLoad.Off;
        var polFound = scan.Plugins.Where(p => p.Kind == AshitaPluginKind.PolPlugin).ToList();
        var polRows = polFound.Select(p => AshitaPolPlugins.IsTakeover(p.Listing.Key)
            ? new RowData(AddonKind.PolPlugin, p.Listing with { Description = AshitaPolPlugins.IncompatibleReason(p.Listing.Key) })
                { CanChange = false, Incompatible = true, Badges = [Badges.Incompatible], Team = AshitaTeam(AddonKind.PolPlugin, p.Listing.Key) }
            : Row(AddonKind.PolPlugin, p.Listing, PolState(p.Listing.Key), true, AshitaProblem(p))).ToList();
        var turnedOn = pol.Where(p => p.On && !AshitaPolPlugins.IsTakeover(p.Name)).Select(p => p.Name);
        polRows.AddRange(Missing(turnedOn, polFound.Select(p => p.Listing.Key))
            .Select(n => Row(AddonKind.PolPlugin, AddonListing.Named(n), AshitaLoad.On, false)));
        page.PolPlugins = polRows.OrderByDescending(r => r.On).ThenBy(r => r.Incompatible).ThenBy(r => r.Listing.Name, StringComparer.OrdinalIgnoreCase).ToList();

        page.NoAddons = $"No addons found in {Path.Combine(dir, "addons")}.";
        page.NoPlugins = $"No plugins found in {Path.Combine(dir, "plugins")}.";
        page.NoPolPlugins = $"No PlayOnline plugins found in {Path.Combine(dir, "polplugins")}.";
        return page;
    }

    private static string? AshitaTeam(AddonKind kind, string name) => kind switch
    {
        AddonKind.Addon => AshitaShipped.IsAddon(name),
        AddonKind.Plugin => AshitaShipped.IsPlugin(name),
        _ => AshitaShipped.IsPolPlugin(name),
    } ? "Ashita" : null;

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static AddonBadge? WindowerProblem(WindowerPluginInfo p) =>
        p is { Outdated: true, InterfaceVersion: { } v } ? Badges.Outdated(WindowerPlugins.InterfaceName(v)) : p.NeedsNewerWindower ? Badges.OtherWindower : null;

    // Ashita shows interface versions to two places itself (4.20, 4.30)
    private static AddonBadge? AshitaProblem(AshitaPlugin p) =>
        p is { Outdated: true, InterfaceVersion: { } v } ? Badges.Outdated("Ashita " + v.ToString("0.00", CultureInfo.InvariantCulture))
        : p.ForOtherAshita ? Badges.OtherAshita : null;

    private static class Badges
    {
        public static readonly AddonBadge Install = new("Not installed", "Press Install to add it to your Windower folder.");
        public static readonly AddonBadge NotInWindower = new("Not installed", "It's turned on, but it isn't in your Windower folder.");
        public static readonly AddonBadge NotInAshita = new("Not installed", "It's named in this boot configuration, but it isn't in your Ashita folder.");
        public static readonly AddonBadge NotAPlugin = new("Not a Windower plugin",
            "This file in Windower's plugins folder isn't a Windower 4 plugin, so it can't be turned on.", Warn: true);
        public static AddonBadge Outdated(string madeFor) =>
            new("Outdated", $"This plugin was made for {madeFor}. It needs updating before it will work again.", Warn: true);
        public static readonly AddonBadge OtherWindower = new("Built for a different Windower",
            "This plugin was built for a different version of Windower, so Windower won't load it.", Warn: true);
        public static readonly AddonBadge NotForV4 = new("Not for Ashita v4",
            "This addon was written for Windower or an older Ashita, so it won't run in Ashita v4.", Warn: true);
        public static readonly AddonBadge OtherAshita = new("Built for a different Ashita",
            "This plugin was built for a different version of Ashita, so Ashita won't load it.", Warn: true);
        public static readonly AddonBadge Incompatible = new(AshitaInstall.IncompatibleText, "Provenance keeps this off whenever it starts the game.", Warn: true);
        public static readonly AddonBadge Replaced = new("Replaced by Auto-login",
            "This addon/plugin has been disabled to prevent conflicts with your Auto-login settings.");
        public static readonly AddonBadge BadName = new("Name Ashita can't load",
            "Ashita can't load a name like this one from a script or boot configuration. Rename it to plain letters and numbers to use it.", Warn: true);
        public static AddonBadge Script(string file) =>
            new($"Loaded by {file}", $"Windower's script {file} loads this. Turning it off here comments out the line that loads it.");
        public static readonly AddonBadge InitCommand = new("Loaded by the init command",
            "This profile's init command loads this. Turning it off here takes it out of the init command.");
        public static readonly AddonBadge LockedScript = new("Loaded by a script",
            "One of Windower's scripts loads this, in a file Provenance can't change, so it loads no matter what the list says.");
        public static AddonBadge StillLoaded(string tool, string file) => new($"Still loaded by {file}",
            $"Provenance couldn't change {file}, so {tool} still loads this, which can conflict with Auto-login. "
            + "Check the file isn't read-only or open in another program, then press Refresh.", Warn: true);
        public static AddonBadge StillLocked(string tool) => new("Still loaded by a script",
            $"A script Provenance can't change loads this, so {tool} still loads it, which can conflict with Auto-login.", Warn: true);
        public static AddonBadge AshitaScript(string file) =>
            new($"Loaded by {file}", $"Your Ashita script {file} loads this. Turning it off here comments out the line that loads it.");
        public static readonly AddonBadge SetByScript = new("Set by your script",
            "Your Ashita script loads or unloads this in a way Provenance can't safely change, so it's left as it is.");
    }
}
