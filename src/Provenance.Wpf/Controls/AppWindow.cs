using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Provenance.Wpf.Controls;

public class AppWindow : Window
{
    public static readonly DependencyProperty CardMarginProperty = DependencyProperty.Register(
        nameof(CardMargin), typeof(Thickness), typeof(AppWindow), new PropertyMetadata(new Thickness(14)));

    public static readonly DependencyProperty WideShadowProperty = DependencyProperty.Register(
        nameof(WideShadow), typeof(bool), typeof(AppWindow), new PropertyMetadata(false));

    public Thickness CardMargin { get => (Thickness)GetValue(CardMarginProperty); set => SetValue(CardMarginProperty, value); }

    public bool WideShadow { get => (bool)GetValue(WideShadowProperty); set => SetValue(WideShadowProperty, value); }

    public bool CloseOnEscape { get; set; } = true;

    protected bool OwnerClosing { get; private set; }

    internal static Func<Window, Rect> Room { get; set; } = WindowFrame.WorkAreaOf;

    private static readonly DependencyProperty[] Limits = [MinWidthProperty, MaxWidthProperty, MinHeightProperty, MaxHeightProperty];
    private readonly double[] _asMade = new double[4], _cappedTo = [double.NaN, double.NaN, double.NaN, double.NaN];
    private Size _room;

    public AppWindow()
    {
        Loaded += (_, _) => { if (Owner != null) Owner.Closing += OnOwnerClosing; };
        Closed += (_, _) => { if (Owner != null) Owner.Closing -= OnOwnerClosing; };
        Loaded += (_, _) => KeepInRoom();
        // a window the player can size is theirs to hang off the edge, one that grows by itself gets pulled back
        SizeChanged += (_, _) => { if (ResizeMode is not (ResizeMode.CanResize or ResizeMode.CanResizeWithGrip)) KeepInRoom(); };
        LocationChanged += (_, _) => { if (IsLoaded && Room(this).Size != _room) CapToRoom(); };
        DpiChanged += (_, _) => CapToRoom();
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        CapToRoom();
    }

    private void CapToRoom()
    {
        var room = Room(this);
        _room = room.Size;
        for (int i = 0; i < Limits.Length; i++)
        {
            double now = (double)GetValue(Limits[i]);
            if (!now.Equals(_cappedTo[i])) _asMade[i] = now;
            SetValue(Limits[i], _cappedTo[i] = Math.Min(_asMade[i], i < 2 ? room.Width : room.Height));
        }
        if (Height > room.Height) Height = room.Height;
        if (Width > room.Width) Width = room.Width;
    }

    internal void KeepInRoom()
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        var room = Room(this);
        if (Top + ActualHeight > room.Bottom) Top = Math.Max(room.Top, room.Bottom - ActualHeight);
        if (Left + ActualWidth > room.Right) Left = Math.Max(room.Left, room.Right - ActualWidth);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (!WindowFrame.Rounded && GetTemplateChild("Card") is Border card) card.CornerRadius = new CornerRadius(0);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        CapToRoom();
        WindowFrame.Apply(this);
    }

    // KeyDown, not PreviewKeyDown, so an open dropdown or menu gets its Esc first
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && CloseOnEscape && OnEscape()) e.Handled = true;
    }

    protected virtual bool OnEscape()
    {
        Close();
        return true;
    }

    public bool? ShowDialogOver(Window? owner)
    {
        if (owner is { IsVisible: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return ShowDialog();
    }

    private void OnOwnerClosing(object? sender, CancelEventArgs e) => OwnerClosing = true;
}
