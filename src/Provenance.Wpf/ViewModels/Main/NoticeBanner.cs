using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Provenance.Wpf.ViewModels.Main;

public enum NoticeTarget { None, Chat, Friends, GroupChat }

public sealed record Notice(string Text, string Icon, NoticeTarget Target, string? Sender, int Request, bool Stays)
{
    public bool Kept { get; init; }
    public bool Opens => Target != NoticeTarget.None;
}

public partial class NoticeBanner : ObservableObject
{
    private DispatcherTimer? _timer;
    private readonly List<Notice> _kept = [];

    [ObservableProperty] private Notice? _current;

    public void Show(string text, string icon = "mail", NoticeTarget target = NoticeTarget.None, string? sender = null,
                     int request = 0, bool stays = false, bool kept = false)
    {
        if (Current is { Kept: true } under) _kept.Add(under);
        Current = new Notice(text, icon, target, sender, request, stays || kept) { Kept = kept };
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            _timer.Tick += (_, _) =>
            {
                _timer?.Stop();
                Clear();
            };
        }
        _timer.Stop();
        if (!Current.Stays) _timer.Start();
    }

    private void Clear()
    {
        _timer?.Stop();
        Current = _kept.Count > 0 ? _kept[^1] : null;
        if (_kept.Count > 0) _kept.RemoveAt(_kept.Count - 1);
    }

    [RelayCommand]
    private void Dismiss() => Clear();

    public Notice? Take()
    {
        var notice = Current;
        Clear();
        return notice;
    }

    public void Hold(bool hold)
    {
        if (_timer is null || Current is not { Stays: false }) return;
        if (hold) _timer.Stop();
        else _timer.Start();
    }

    public void DropRequest()
    {
        if (Current is { Request: not 0 }) Clear();
    }

    public void Drop(Notice? notice)
    {
        if (notice is not null && ReferenceEquals(Current, notice)) Clear();
    }

    public void DropIfAnswered(Func<int, bool> isWaiting)
    {
        if (Current is { Request: not 0 } n && !isWaiting(n.Request)) Clear();
    }
}
