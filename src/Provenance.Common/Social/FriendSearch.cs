using Provenance.Common.PolFormat;

namespace Provenance.Common.Social;

public enum FriendSearchKind { Handle, Hid, Character }

public static class FriendSearch
{
    public static string Wire(FriendSearchKind kind) => kind switch
    {
        FriendSearchKind.Hid => "hid",
        FriendSearchKind.Character => "character",
        _ => "handle",
    };

    public static FriendSearchKind FromWire(string s) => s switch
    {
        "hid" => FriendSearchKind.Hid,
        "character" => FriendSearchKind.Character,
        _ => FriendSearchKind.Handle,
    };

    public static bool HandleOk(string s) =>
        s.Length >= 1 && !s.Any(char.IsControl) && ShiftJis.ByteCount(s) <= PolLimits.HandleName;

    public static bool HidOk(string s) => s.Length is >= 1 and <= PolLimits.HidSearch && s.All(c => c is >= '0' and <= '9');

    public static bool CharacterOk(string s) => s.Length is >= 1 and <= 15 && s.All(char.IsAsciiLetter);

    public static bool Ok(FriendSearchKind kind, string s) => kind switch
    {
        FriendSearchKind.Hid => HidOk(s),
        FriendSearchKind.Character => CharacterOk(s),
        _ => HandleOk(s),
    };
}
