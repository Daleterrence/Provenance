using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Provenance.Common.Login;
using Provenance.Common.Settings;

namespace Provenance.Wpf.ViewModels.Settings;

internal sealed record AutoLoginChoice(string Text, string? Character = null, string? World = null, int? Slot = null);

public sealed partial class AutoLoginRow : ObservableObject
{
    public required string ProfileId { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<string> Choices { get; init; }
    // what each choice stood for when the page was filled, the account's list can change under it
    internal IReadOnlyList<AutoLoginChoice> Picks { get; init; } = [];
    public required bool HasCharacters { get; init; }
    public string DropdownName => $"Character for {Name}";
    public string RestartName => $"Log back in for {Name}";
    public bool UsesOtp { get; init; }
    [ObservableProperty] private int _index;
    [ObservableProperty] private bool _restart;
    internal Action<AutoLoginRow>? Changed, RestartChanged;

    partial void OnIndexChanged(int value) => Changed?.Invoke(this);

    partial void OnRestartChanged(bool value) => RestartChanged?.Invoke(this);
}

public sealed partial class AutoLoginSettings : ObservableObject
{
    public const string IntroText = "Choose a character for each account and Provenance logs in to it once the game starts.";
    public const string NoneText = "Don't log in to a character";
    public const string NoCharactersText = "This account's characters appear here after it has logged in once. Until then you can pick by slot on the game's character list.";
    public const string LicenceText = "Accepts the licence agreement window when the game shows it, for every account.";
    public const string LicenceForcedText = LicenceText + " This stays on while any account has a character chosen or logs back in automatically.";
    public const string RestartText = "Automatically log back in";
    public const string RestartHelpText = "If FINAL FANTASY XI is disconnected, Provenance closes it and starts it again on the same character. This will not attempt to log you back in for anything other than connection-related errors.";
    public const string RestartNeedsText = "Needs Windower or Ashita.";
    public const string RestartOtpText = "This account uses a one-time password. Provenance can only log it back in by itself if it can get a new code without you. Otherwise the login window waits for you.";
    public const string OthersText = "Anything that affects login in Windower/Ashita does not load and is disabled whenever Auto-login is doing its job.";

    private readonly ISettingsService _settings;
    private bool _loading;

    internal AutoLoginSettings(ISettingsService settings)
    {
        _settings = settings;
        TakeList = () => LobbyList.Take(settings);
        Load();
    }

    public ObservableCollection<AutoLoginRow> Rows { get; } = [];

    [ObservableProperty] private bool _acceptLicence;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(LicenceHelp))] private bool _licenceForced;

    public string LicenceHelp => LicenceForced ? LicenceForcedText : LicenceText;

    partial void OnAcceptLicenceChanged(bool value) { if (!_loading) _settings.SaveChange(s => s.AcceptLicenceAgreement = value); }

    internal Action TakeList { get; set; }

    internal void Load()
    {
        TakeList();
        _loading = true;
        var s = _settings.Current;
        Rows.Clear();
        foreach (var p in s.Profiles)
        {
            var picks = ChoicesFor(p);
            var row = new AutoLoginRow
            {
                ProfileId = p.Id,
                Name = AccountNames.Of(s.Profiles, p),
                Choices = picks.Select(c => c.Text).ToList(),
                Picks = picks,
                HasCharacters = p.Characters.Count > 0,
                Index = IndexOf(p),
                UsesOtp = p.UseOtp,
                Restart = p.RestartOnDrop,
            };
            row.Changed = Picked;
            row.RestartChanged = Switched;
            Rows.Add(row);
        }
        _loading = false;
        ShowLicence();
    }

    private void ShowLicence()
    {
        _loading = true;
        LicenceForced = AutoLogin.LicenceForced(_settings.Current);
        AcceptLicence = AutoLogin.AcceptsLicence(_settings.Current);
        _loading = false;
    }

    private static IEnumerable<AutoLoginChoice> Shown(Account p) =>
        p.Characters.Select(c => new AutoLoginChoice(c.World is not null ? $"{c.Name} ({c.World})" : c.Name, c.Name, c.World));

    private static AutoLoginChoice Slot(int n) => new($"Slot {n}", Slot: n);

    private static bool BySlot(Account p) => p.AutoLoginCharacter is null && AutoLogin.IsSlot(p.AutoLoginSlot);

    // slots until the characters are known. A slot picked before they were stays on the end of the list, still selected
    private static List<AutoLoginChoice> ChoicesFor(Account p) =>
        p.Characters.Count == 0 ? [new(NoneText), .. Enumerable.Range(1, AutoLogin.Slots).Select(Slot)]
        : BySlot(p) ? [new(NoneText), .. Shown(p), Slot(p.AutoLoginSlot!.Value)]
        : [new(NoneText), .. Shown(p)];

    private static int IndexOf(Account p) =>
        BySlot(p) ? (p.Characters.Count == 0 ? p.AutoLoginSlot!.Value : p.Characters.Count + 1)
        : Math.Max(0, p.Characters.FindIndex(c => AutoLogin.Chosen(p, c) && p.AutoLoginCharacter is not null) + 1);

    private void Switched(AutoLoginRow row)
    {
        if (_loading) return;
        _settings.SaveChange(s =>
        {
            if (s.Profiles.FirstOrDefault(p => p.Id == row.ProfileId) is { } p) p.RestartOnDrop = row.Restart;
        });
        if (!row.Restart && Provenance.Common.Hook.HookFiles.Dir is not null) Restart.Forget(row.ProfileId);
        ShowLicence();
    }

    private void Picked(AutoLoginRow row)
    {
        if (_loading || row.Index < 0 || row.Index >= row.Picks.Count) return;
        var pick = row.Picks[row.Index];
        _settings.SaveChange(s =>
        {
            if (s.Profiles.FirstOrDefault(p => p.Id == row.ProfileId) is not { } p) return;
            (p.AutoLoginCharacter, p.AutoLoginWorld, p.AutoLoginSlot) = (pick.Character, pick.World, pick.Slot);
        });
        ShowLicence();
    }
}
