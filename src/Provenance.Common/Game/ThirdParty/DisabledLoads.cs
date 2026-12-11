using Provenance.Common.Game.Ashita;
using Provenance.Common.Game.Windower;
using Provenance.Common.Login;
using Provenance.Common.Security;
using Serilog;

namespace Provenance.Common.Game.ThirdParty;

public sealed record DisabledResult(IReadOnlyList<string> Changed, IReadOnlyList<string> CouldNot);

public static class DisabledLoads
{
    internal static readonly Lock Gate = new();

    public static DisabledResult ApplyWindower(string windowerDir, bool autoLoginInUse)
    {
        var done = new Outcome();
        lock (Gate)
        {
            foreach (var script in WindowerScripts.All(windowerDir))
            {
                bool changed = autoLoginInUse ? script.TurnOff(AutoLogin.WindowerAddon, false, DisableWhy.AutoLogin)
                                              : script.TurnOn(AutoLogin.WindowerAddon, false, DisableWhy.AutoLogin);
                if (changed) done.Save(script.Save, script.Path, AutoLogin.WindowerAddon, autoLoginInUse);
            }
            if (autoLoginInUse && done.Result.CouldNot.Count == 0 && ScriptLoads.Read(windowerDir, null).Addons.ContainsKey(AutoLogin.WindowerAddon))
                done.Failed("scripts", AutoLogin.WindowerAddon, new IOException("a script that loads it is a link, too big to read whole or outside Windower's folder"));
        }
        return done.Result;
    }

    public static DisabledResult ApplyAshita(string ashitaDir, string? bootConfig, bool autoLoginInUse)
    {
        var done = new Outcome();
        if (bootConfig is null || AshitaBootFiles.IsShippedExample(bootConfig) || !AshitaBootFiles.IsBootFileName(bootConfig)) return done.Result;
        string boot = Path.Combine(AshitaBootFiles.Folder(ashitaDir), bootConfig);
        lock (Gate)
        {
            AshitaIniFile ini;
            try
            {
                if (!File.Exists(boot)) return done.Result;
                ini = AshitaIniFile.Load(boot);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                done.Failed(boot, "the boot configuration", e);
                return done.Result;
            }
            string? script = ini.Get("ashita.boot", "script");
            try { Scripts(ashitaDir, script, autoLoginInUse, done); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                done.Failed(AshitaScript.FileName(script ?? ""), AutoLogin.AshitaAddon, e);
            }
            string note = DisableNote.Text(DisableWhy.Always, true);
            var off = AshitaPolPlugins.TakeoverNames.Where(name => ini.CommentOut("ashita.polplugins", name, note) > 0).ToList();
            if (off.Count > 0) done.Save(() => ini.Save(boot), boot, string.Join(", ", off), true);
        }
        return done.Result;
    }

    private static void Scripts(string ashitaDir, string? script, bool autoLoginInUse, Outcome done)
    {
        if (string.IsNullOrWhiteSpace(script) || AshitaScript.Open(ashitaDir, script) is not { } top) return;
        string shipped = AshitaScript.PathFor(ashitaDir, "default.txt") ?? "";
        foreach (var file in top.Family())
        {
            if (file.FilePath is not { } path || PathInside.Same(path, shipped)) continue;
            bool changed = autoLoginInUse ? file.TurnOff(AutoLogin.AshitaAddon, false, DisableWhy.AutoLogin)
                                          : file.TurnOn(AutoLogin.AshitaAddon, false, DisableWhy.AutoLogin);
            if (changed) done.Save(file.Save, path, AutoLogin.AshitaAddon, autoLoginInUse);
        }
    }

    private sealed class Outcome
    {
        private readonly List<string> changed = [], couldNot = [];

        public DisabledResult Result => new(changed, couldNot);

        public void Save(Action save, string path, string what, bool off)
        {
            string file = Path.GetFileName(path);
            try
            {
                save();
                changed.Add($"{file}: {what}");
                if (off) Log.Information("Turned off {What} in {File}, Provenance keeps it off", what, file);
                else Log.Information("Turned back on {What} in {File}", what, file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Failed(path, what, e); }
        }

        public void Failed(string path, string what, Exception e)
        {
            string file = Path.GetFileName(path);
            couldNot.Add($"{file}: {what}");
            Log.Warning("Couldn't change {What} in {File}: {Why:l}", what, file, e.Message);
        }
    }
}
