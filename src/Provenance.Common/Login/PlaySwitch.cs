using System.Text.RegularExpressions;
using Provenance.Common.PolFormat;
using Serilog;

namespace Provenance.Common.Login;

public sealed record PlaySwitchState(bool PlayOn, bool PatchOn, string? Status)
{
    public static readonly PlaySwitchState Open = new(true, true, null);
}

public static partial class PlaySwitch
{
    public const string CantPlay = "You cannot play FINAL FANTASY XI. Check the current news for information.";

    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private static readonly Dictionary<Uri, (DateTime At, PlaySwitchState State)> Kept = new();
    private static readonly Dictionary<Uri, string> Said = new();

    internal static Func<Uri, CancellationToken, Task<string>> Fetch { get; set; } = FromSe;
    internal static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(10);

    public const string Host = "wh000.pol.com";

    public static Uri Address(PolRegion region) =>
        new($"http://{Host}:51304/pcd/sftp/{(region == PolRegion.Japan ? "ja-JP" : "en-US")}/ff11/sfst02.pml");

    public static string Text(PlaySwitchState state) => state.Status ?? CantPlay;

    public static AccountFailure? Failure(PlaySwitchState state) =>
        state.PlayOn ? null : new(AccountFailureKind.CantPlay, Text(state));

    public static PlaySwitchState Read(string pml)
    {
        var values = Define().Matches(pml).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);
        string status = TextCode().Replace(values.GetValueOrDefault("status", ""), "").Trim();
        return new(values.GetValueOrDefault("playbutton_enable") != "0", values.GetValueOrDefault("patch_enable") != "0",
                   status is "" or "0" ? null : status);
    }

    public static async Task<PlaySwitchState> AskAsync(PolRegion region, CancellationToken ct, bool fresh = false)
    {
        var address = Address(region);
        lock (Kept)
            if (!fresh && Kept.TryGetValue(address, out var kept) && Now() - kept.At < Keep) return kept.State;
        PlaySwitchState state;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try { state = Read(await Fetch(address, limit.Token).ConfigureAwait(false)); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or IOException)
        {
            if (Changed(address, "no answer"))
                Log.Information("Couldn't ask PlayOnline whether Play is switched on ({Why:l}), so Play goes ahead", e.Message);
            return PlaySwitchState.Open;
        }
        lock (Kept) Kept[address] = (Now(), state);
        if (!Changed(address, $"{state.PlayOn} {state.PatchOn}")) return state;
        if (state.PlayOn) Log.Debug("PlayOnline has Play switched on for FINAL FANTASY XI");
        else Log.Information("PlayOnline has Play switched off for FINAL FANTASY XI, patching {Patch:l}", state.PatchOn ? "on" : "off");
        return state;
    }

    private static bool Changed(Uri address, string answer)
    {
        lock (Kept)
        {
            if (Said.GetValueOrDefault(address) == answer) return false;
            Said[address] = answer;
            return true;
        }
    }

    internal static void Forget()
    {
        lock (Kept)
        {
            Kept.Clear();
            Said.Clear();
        }
    }

    // the viewer's own headers for this file. It sends no login with it
    private static async Task<string> FromSe(Uri address, CancellationToken ct)
    {
        using var ask = new HttpRequestMessage(HttpMethod.Get, address);
        ask.Headers.Host = address.Host;
        ask.Headers.TryAddWithoutValidation("User-Agent", "PlayOnline-PML-Viewer/1.00 [en] (Windows XP)");
        ask.Headers.TryAddWithoutValidation("Accept", "text/x-playonline-pml, image/x-playonline-ang, image/png, image/jpeg, */*");
        ask.Headers.TryAddWithoutValidation("Accept-Language", address.Segments[3].TrimEnd('/'));
        using var answer = await Http.SendAsync(ask, ct).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        return await answer.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    [GeneratedRegex("""<define\s+name="\$(\w+)"\s+value="([^"]*)"\s*>""", RegexOptions.IgnoreCase)]
    private static partial Regex Define();

    [GeneratedRegex(@"\^\d\d|&[a-z]+=[^;]*;")]
    private static partial Regex TextCode();
}
