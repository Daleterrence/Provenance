using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Provenance.Common.Social;
using Provenance.Wpf.Controls;
using Provenance.Wpf.ViewModels.Chat;
using Provenance.Wpf.ViewModels.Shared;

namespace Provenance.Wpf.Views.Chat;

public partial class RoomSettingsDialog : AppWindow
{
    private Func<int, string, string> _text = (_, fallback) => fallback;

    internal RoomSettingsDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => NameBox.Focus();
    }

    internal static RoomSettingsDialog For(ChatRoomSettings now, IReadOnlyList<ChatCategory> categories, Func<int, string, string> text)
    {
        var dlg = new RoomSettingsDialog { _text = text };
        dlg.Title = dlg.Heading.Text = text(0x4f68, "Room Settings");
        dlg.NameLabel.Text = text(0x4efe, "Room Name");
        dlg.OccupancyLabel.Text = text(0x4f00, "Occupancy");
        AutomationProperties.SetName(dlg.NameBox, dlg.NameLabel.Text);
        AutomationProperties.SetName(dlg.OccupancyBox, dlg.OccupancyLabel.Text);
        dlg.NameBox.Text = now.Name;
        string members = text(0x4f61, "%d members");
        for (int n = ChatRoomFiles.MinOccupancy; n <= ChatRoomFiles.MaxOccupancy; n++)
            dlg.OccupancyBox.Items.Add(new Choice<int>(n, members.Replace("%d", n.ToString())));
        Pick(dlg.OccupancyBox, Math.Clamp(now.Occupancy, ChatRoomFiles.MinOccupancy, ChatRoomFiles.MaxOccupancy));
        void Fill(ComboBox box, int from, int picked)
        {
            box.Items.Add(new Choice<int>(0, text(0x4e8e, "Not set")));
            foreach (var c in categories.Where(c => c.Code >= from && c.Code < from + 100).OrderBy(c => c.Code))
                box.Items.Add(new Choice<int>(c.Code, c.Name));
            Pick(box, picked);
            if (box.SelectedItem is null) box.SelectedIndex = 0;
        }
        Fill(dlg.MembersBox, 100, now.Members);
        Fill(dlg.PurposeBox, 200, now.Purpose);
        Fill(dlg.LanguageBox, 300, now.Language);
        return dlg;
    }

    public static ChatRoomSettings? Prompt(Window? owner, ChatRoomSettings now, IReadOnlyList<ChatCategory> categories,
                                           Func<int, string, string> text)
    {
        var dlg = For(now, categories, text);
        return dlg.ShowDialogOver(owner) == true ? dlg.Settings : null;
    }

    internal ChatRoomSettings? Settings { get; private set; }

    private static void Pick(ComboBox box, int code) =>
        box.SelectedItem = box.Items.Cast<Choice<int>>().FirstOrDefault(c => c.Code == code);

    private static int Code(ComboBox box) => (box.SelectedItem as Choice<int>)?.Code ?? 0;

    internal string? Problem() =>
        string.IsNullOrWhiteSpace(NameBox.Text) ? _text(0x4f69, "Set room name.") : ChatRoomFiles.RoomNameProblem(NameBox.Text);

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (TryAccept()) DialogResult = true;
    }

    internal bool TryAccept()
    {
        if (Problem() is { } problem)
        {
            ErrorText.Text = problem;
            ErrorText.Visibility = Visibility.Visible;
            return false;
        }
        Settings = new ChatRoomSettings(NameBox.Text.Trim(), Code(OccupancyBox), Code(MembersBox), Code(PurposeBox), Code(LanguageBox));
        return true;
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (ErrorText is not null) ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
