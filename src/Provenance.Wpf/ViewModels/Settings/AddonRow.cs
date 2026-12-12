using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Provenance.Common.Game.Ashita;
using Provenance.Common.Game.ThirdParty;

namespace Provenance.Wpf.ViewModels.Settings;

public sealed partial class AddonRow : ObservableObject
{
    private readonly AddonsPluginsViewModel _owner;
    private bool _on;

    internal AddonRow(AddonsPluginsViewModel owner, RowData d)
    {
        _owner = owner;
        Kind = d.Kind;
        Key = d.Listing.Key;
        UpdateCommand = new AsyncRelayCommand(() => _owner.UpdateAsync(this), () => CanUpdate);
        Update(d);
    }

    public AddonKind Kind { get; }
    public string Key { get; }

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _details;
    [ObservableProperty] private string? _description;
    [ObservableProperty] private IReadOnlyList<AddonBadge> _badges = [];
    [ObservableProperty] private bool _hasSwitch;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SwitchEnabled))] private bool _canChange;
    [ObservableProperty] private bool _canInstall;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Greyed))] private bool _incompatible;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Greyed))] private bool _replacedByAutoLogin;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SwitchEnabled))] private bool _installing;
    [ObservableProperty] private bool _visible = true;
    [ObservableProperty] private string? _verifiedTip;
    [ObservableProperty] private string? _team;
    [ObservableProperty] private string? _location;
    [ObservableProperty] private AddonDocs? _docs;
    [ObservableProperty] private string? _updateText;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpdate))] private bool _updateAvailable;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanUpdate))] private bool _updating;
    private string? _author;

    public bool SwitchEnabled => CanChange && !Installing && !_owner.Busy;
    public bool CanUpdate => UpdateAvailable && !Updating && !_owner.Busy && !_owner.UpdatingAny && !_owner.CheckingAny;
    public IAsyncRelayCommand UpdateCommand { get; }
    internal AddonMatch? AddonMatch { get; private set; }
    internal PluginMatch? PluginMatch { get; private set; }

    internal void OwnerBusyChanged()
    {
        OnPropertyChanged(nameof(SwitchEnabled));
        OnPropertyChanged(nameof(CanUpdate));
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(CanUpdate)) UpdateCommand?.NotifyCanExecuteChanged();
    }

    internal void Matched(UpdateState state, AddonMatch? addon, PluginMatch? plugin)
    {
        (AddonMatch, PluginMatch) = (addon, plugin);
        UpdateText = AshitaAddonText.State(state);
        UpdateAvailable = state == UpdateState.UpdateAvailable;
    }

    public bool Greyed => Incompatible || ReplacedByAutoLogin;
    internal bool FromInitCommand { get; private set; }

    public bool On
    {
        get => _on;
        set
        {
            if (value == _on) return;
            if (HasSwitch && SwitchEnabled)
            {
                var before = _on;
                _on = value;
                if (!_owner.Switch(this, value)) _on = before;
            }
            OnPropertyChanged();
        }
    }

    internal AddonRow Update(RowData d)
    {
        var l = d.Listing;
        Name = l.Name;
        _author = l.Author;
        Details = l.Version is { } v ? l.Author is { } a ? $"{v} by {a}" : v : l.Author is { } by ? "by " + by : null;
        Description = l.Description;
        if (!d.Badges.SequenceEqual(Badges)) Badges = d.Badges;
        HasSwitch = d.HasSwitch;
        CanChange = d.CanChange;
        CanInstall = d.CanInstall;
        Incompatible = d.Incompatible;
        ReplacedByAutoLogin = d.ReplacedByAutoLogin;
        FromInitCommand = d.FromInitCommand;
        Team = d.Team;
        VerifiedTip = d.Team is { } team ? $"This {(Kind == AddonKind.Addon ? "addon" : "plugin")} is in {team}'s official list." : null;
        Location = l.Location;
        Docs = l.Docs;
        if (_on != d.On)
        {
            _on = d.On;
            OnPropertyChanged(nameof(On));
        }
        return this;
    }

    internal bool Matches(string[] words) =>
        words.All(w => Name.Contains(w, StringComparison.OrdinalIgnoreCase) || Key.Contains(w, StringComparison.OrdinalIgnoreCase)
                       || _author?.Contains(w, StringComparison.OrdinalIgnoreCase) == true
                       || Description?.Contains(w, StringComparison.OrdinalIgnoreCase) == true);
}
