using Provenance.Common.Hook;

namespace Provenance.Common.Social;

public sealed class StoredSend
{
    private readonly HookJobWatch _watch = new();
    private readonly Dictionary<string, string> _states = new(StringComparer.Ordinal);
    private string? _key;

    public bool Running => _watch.Running;

    public ChatEntry Shown(ChatEntry e) =>
        e.State == "unsent" && _states.TryGetValue(e.Key, out var state) ? e with { State = state } : e;

    public bool Start(ChatEntry e, int pid, DateTime now)
    {
        if (Running || !e.CanSendStored || e.Time <= 0 || e.PeerKey.Length == 0 || !e.PeerKey.All(Uri.IsHexDigit) ||
            SocialRequests.SendPending(pid))
            return false;
        var token = HookFiles.NewToken();
        if (!SocialRequests.SendStored(pid, token, e)) return false;
        _watch.Begin(token, HookLimits.MailInFlight, now);
        _key = e.Key;
        _states[e.Key] = "unsent:sending";
        return true;
    }

    public bool Apply(ChatStore chat, PolSocialSnapshot snap, DateTime now)
    {
        if (!Running || _key is not { } key) return false;
        if (snap.SendRetrying(_watch.Token)) _watch.Restart(now);
        if (_watch.Settle(snap.SendStateFor(_watch.Token), "sent", now) is not { } end) return false;
        _key = null;
        if (end == "sent")
        {
            _states.Remove(key);
            chat.MarkStoredSent(key);
        }
        else _states[key] = "unsent:" + (end == "timeout" ? "failed:timeout" : end);
        return true;
    }

    public void Forget(string key) => _states.Remove(key);

    public bool Stop(int? pid)
    {
        bool shown = _states.Count > 0;
        if (Running && pid is { } p && Waiting(p)) HookFiles.Withdraw(p, HookContract.Requests.Send);
        _watch.Forget();
        _key = null;
        _states.Clear();
        return shown;
    }

    private static bool Waiting(int pid)
    {
        try { return File.ReadAllText(HookFiles.PathFor(pid, HookContract.Requests.Send)).StartsWith("s|", StringComparison.Ordinal); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
