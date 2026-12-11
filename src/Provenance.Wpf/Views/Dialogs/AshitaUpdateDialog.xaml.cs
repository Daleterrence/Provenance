using System.Windows;
using Provenance.Wpf.Controls;
using Provenance.Wpf.Services;

namespace Provenance.Wpf.Views.Dialogs;

public partial class AshitaUpdateDialog : AppWindow
{
    public AshitaUpdateAnswer Answer { get; private set; } = AshitaUpdateAnswer.Later;

    public AshitaUpdateDialog(string body, bool offerUpdate, bool offerTurnOff)
    {
        InitializeComponent();
        BodyText.Text = body;
        if (SvgIcons.Notice is { } notice)
        {
            AssetNotice.Source = notice;
            AssetNotice.Visibility = Visibility.Visible;
            KindIcon.Visibility = Visibility.Collapsed;
        }
        if (!offerTurnOff) TurnOffButton.Visibility = Visibility.Collapsed;
        if (!offerUpdate)
        {
            UpdateButton.Visibility = Visibility.Collapsed;
            LaterButton.Content = "OK";
            LaterButton.IsDefault = true;
        }
    }

    internal bool ShowsNotice => AssetNotice.Visibility == Visibility.Visible;

    internal static AshitaUpdateAnswer Prompt(Window? owner, string body, bool offerUpdate, bool offerTurnOff)
    {
        var dlg = new AshitaUpdateDialog(body, offerUpdate, offerTurnOff);
        dlg.ShowDialogOver(owner);
        return dlg.Answer;
    }

    private void Finish(AshitaUpdateAnswer answer)
    {
        Answer = answer;
        DialogResult = answer != AshitaUpdateAnswer.Later;
    }

    private void OnUpdate(object sender, RoutedEventArgs e) => Finish(AshitaUpdateAnswer.Update);

    private void OnLater(object sender, RoutedEventArgs e) => Finish(AshitaUpdateAnswer.Later);

    private void OnTurnOff(object sender, RoutedEventArgs e) => Finish(AshitaUpdateAnswer.TurnOff);
}
