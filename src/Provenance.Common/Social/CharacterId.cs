namespace Provenance.Common.Social;

public readonly record struct CharacterId(uint Ctsid, ulong Ctid)
{
    public string Key => CharacterKeys.Key(this);

    // a record's own ToString prints both numbers, and they mustn't end up in a log line
    public override string ToString() => "a character";
}
