namespace Provenance.Common.Game.ThirdParty;

public enum DisableWhy { AutoLogin, Always, Player }

public static class DisableNote
{
    public static string Text(DisableWhy why, bool plugin)
    {
        string what = plugin ? "plugin" : "addon";
        return why switch
        {
            DisableWhy.AutoLogin => $"Provenance disabled this {what} whilst you were using Auto-login to prevent any conflicts.",
            DisableWhy.Always => $"Provenance disabled this {what} to prevent any conflicts.",
            _ => $"You turned this {what} off in Provenance's settings.",
        };
    }

    public static DisableWhy? Read(string commentBody)
    {
        string text = commentBody.Trim();
        foreach (var why in Enum.GetValues<DisableWhy>())
            if (text == Text(why, false) || text == Text(why, true)) return why;
        return null;
    }
}
