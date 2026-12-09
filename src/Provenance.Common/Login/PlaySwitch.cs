using System.Text;
using System.Text.RegularExpressions;
using Provenance.Common.PolFormat;
using Serilog;

namespace Provenance.Common.Login;

public sealed record PlaySwitchState(bool PlayOn, bool PatchOn, string? Status)
{
    public static readonly PlaySwitchState Open = new(true, true, null);
}

public sealed record PlaySwitchViewer(PolRegion Region, string? Version = null, int? Language = null);

internal sealed record PlaySwitchAsk(Uri Address, string Language, string ViewerVersion, bool Again, bool Japan = false);

public static partial class PlaySwitch
{
    public const string CantPlay = "You cannot play FINAL FANTASY XI. Check the current news for information.";

    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);
    private const string Page = "http://wh000.pol.com/pml/game/ff11/index.pml?SC=0&PF=WIN";
    private static readonly Dictionary<Uri, (DateTime At, PlaySwitchState State)> Kept = new();
    private static readonly Dictionary<Uri, string> Said = new();
    private static readonly HashSet<Uri> Asked = [];

    internal static HttpClient Http { get; set; } = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
    internal static Func<PlaySwitchAsk, CancellationToken, Task<string>> Fetch { get; set; } = FromSe;
    internal static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(10);
    internal static TimeSpan LongLimit { get; set; } = TimeSpan.FromSeconds(120);

    public const string Host = "wh000.pol.com";

    public static Uri Address(PolRegion region, string? language = null) =>
        new($"http://{Host}:{(region == PolRegion.Japan ? 51300 : 51304)}/pcd/sftp/{language ?? Language(region, null)}/ff11/sfst02.pml");

    public static string Language(PolRegion region, int? viewerLanguage) => region switch
    {
        PolRegion.Japan => "ja-JP",
        PolRegion.Europe => viewerLanguage switch { 2 => "en-GB", 3 => "fr-FR", 4 => "de-DE", _ => "en-US" },
        _ => "en-US",
    };

    public static string Text(PlaySwitchState state) => state.Status ?? CantPlay;

    public static AccountFailure? Failure(PlaySwitchState state) =>
        state.PlayOn ? null : new(AccountFailureKind.CantPlay, Text(state));

    public static PlaySwitchState Read(string pml)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match tag in DefineTag().Matches(pml))
        {
            string? name = null, value = null;
            foreach (Match a in Attribute().Matches(tag.Value))
            {
                var text = a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Value;
                if (a.Groups[1].Value.Equals("name", StringComparison.OrdinalIgnoreCase)) name = text;
                else if (a.Groups[1].Value.Equals("value", StringComparison.OrdinalIgnoreCase)) value = text;
            }
            // the viewer's variable store silently drops a value this long
            if (name is ['$', .. var n] && value is { Length: < 1024 }) values[n] = value;
        }
        string status = TextCode().Replace(values.GetValueOrDefault("status", ""), "").Trim();
        return new(On(values.GetValueOrDefault("playbutton_enable")), On(values.GetValueOrDefault("patch_enable")),
                   status is "" or "0" ? null : status);
    }

    // the page's ==0 reads the value with _wtol, so anything without a leading non-zero number is off
    private static bool On(string? value)
    {
        if (value is null) return true;
        var s = value.AsSpan().TrimStart();
        if (s is ['+' or '-', ..]) s = s[1..];
        foreach (char c in s)
        {
            if (c is < '0' or > '9') return false;
            if (c != '0') return true;
        }
        return false;
    }

    public static async Task<PlaySwitchState> AskAsync(PlaySwitchViewer viewer, CancellationToken ct, bool fresh = false, bool background = false)
    {
        string language = Language(viewer.Region, viewer.Language);
        var address = Address(viewer.Region, language);
        bool again;
        lock (Kept)
        {
            if (!fresh && Kept.TryGetValue(address, out var kept) && Now() - kept.At < Keep) return kept.State;
            again = !Asked.Add(address);
        }
        var ask = new PlaySwitchAsk(address, language, "Ver." + (string.IsNullOrWhiteSpace(viewer.Version) ? ViewerBuild.CurrentVersion : viewer.Version), again, viewer.Region == PolRegion.Japan);
        PlaySwitchState state;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(background ? LongLimit : Limit);
        try { state = Read(await Fetch(ask, limit.Token).ConfigureAwait(false)); }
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

    public static void NewLogin()
    {
        lock (Kept) Asked.Clear();
    }

    internal static void Forget()
    {
        lock (Kept)
        {
            Kept.Clear();
            Said.Clear();
            Asked.Clear();
        }
    }

    // the FFXI page includes anews.pml just before this file, both with the viewer's headers in its order and no login
    internal static async Task<string> FromSe(PlaySwitchAsk ask, CancellationToken ct)
    {
        try { await GetAsync(new Uri(ask.Address, "anews.pml"), ask, ct).ConfigureAwait(false); }
        catch (Exception e) when (!ct.IsCancellationRequested) { Log.Debug("PlayOnline's news file for the play switch didn't load ({Why:l})", e.Message); }
        return await GetAsync(ask.Address, ask, ct).ConfigureAwait(false);
    }

    private static async Task<string> GetAsync(Uri address, PlaySwitchAsk ask, CancellationToken ct, bool followed = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Host = address.Host;
        request.Headers.TryAddWithoutValidation("User-Agent", $"PlayOnline-PML-Viewer/1.00 [{(ask.Japan ? "jp" : "en")}] (Windows XP)");
        request.Headers.TryAddWithoutValidation("X-POL-VIEWER-VERSION", ask.ViewerVersion);
        request.Headers.TryAddWithoutValidation("Accept", "text/x-playonline-pml, image/x-playonline-ang, image/png, image/jpeg, */*");
        request.Headers.TryAddWithoutValidation("Accept-Language", ask.Language);
        request.Headers.TryAddWithoutValidation("Connection", "Keep-Alive");
        request.Headers.TryAddWithoutValidation("Referer", Page);
        if (ask.Again) request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        using var answer = await Http.SendAsync(request, ct).ConfigureAwait(false);
        if ((int)answer.StatusCode is >= 300 and < 400 && answer.Headers.Location is { } moved)
        {
            var to = moved.IsAbsoluteUri ? moved : new Uri(address, moved);
            if (followed || to.Host != Host || to.Scheme != address.Scheme || to.Port != address.Port) throw new HttpRequestException($"redirected to {to.Host}{to.AbsolutePath}");
            return await GetAsync(to, ask, ct, followed: true).ConfigureAwait(false);
        }
        answer.EnsureSuccessStatusCode();
        return Decode(await answer.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false), ask.Japan);
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    // SE sends no charset: the en-US files start with a BOM, the ja-JP ones are plain Shift-JIS
    private static string Decode(byte[] bytes, bool japan)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(japan ? 932 : 1252).GetString(bytes); }
    }

    [GeneratedRegex("""<define\s(?:[^>"']|"[^"]*"|'[^']*')*>""", RegexOptions.IgnoreCase)]
    private static partial Regex DefineTag();

    [GeneratedRegex("""(\w+)\s*=\s*(?:"([^"]*)"|'([^']*)')""")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\^\d\d|&[a-z]+=[^;]*;")]
    private static partial Regex TextCode();
}
