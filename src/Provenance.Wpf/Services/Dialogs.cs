using Provenance.Common.Login;
using Provenance.Common.Social;
using Provenance.Wpf.ViewModels.Chat;
using Provenance.Wpf.ViewModels.Main;
using Provenance.Wpf.ViewModels.Shared;
using Provenance.Wpf.Views.Chat;
using Provenance.Wpf.Views.Dialogs;

namespace Provenance.Wpf.Services;

public enum ConfirmStyle { Normal, Destructive, SafeKeys }

public interface IDialogs
{
    void Info(string title, string body);
    void Error(string title, string body, bool offerLogs = false);
    bool Confirm(string title, string body, string ok, ConfirmStyle style = ConfirmStyle.Normal, string? cancel = null);
    int? Choose(string title, string body, string ok, string first, string second, ConfirmStyle style = ConfirmStyle.Normal);
    string? Ask(string title, string prompt, string initial = "", int maxLength = 64, bool allowEmpty = false,
                Func<string, string?>? validate = null);
    string? AskSecret(string title, string prompt, int maxLength = 64, Func<string, string?>? validate = null);
    string? PickFolder(string title);
    string? PickFile(string title, string filter, string folder);
    AccountDialogResult? AskAccount(string? accountName, bool useOtp, bool edit, string otpSource = "", string otpItem = "",
                                    bool requireAll = false, string polId = "", string squareEnixId = "", string otpAccount = "",
                                    AccountChecker? check = null);
    string? AskOtp(string source, string item, string reuseKey, string squareEnixId, string account);
    bool AskAgreement(IReadOnlyDictionary<int, string>? strings);
    ChatRoomForm? AskRoom(IReadOnlyList<ChatZone> zones, int zone, IReadOnlyList<ChatCategory> categories, Func<string, bool> confirm,
                          Func<int, string, string> text);
    ChatRoomSettings? AskRoomSettings(ChatRoomSettings now, IReadOnlyList<ChatCategory> categories, Func<int, string, string> text);
    AshitaUpdateAnswer AskAshitaUpdate(string body, bool offerUpdate, bool offerTurnOff);
}

public enum AshitaUpdateAnswer { Update, Later, TurnOff }

public static class DialogsExtensions
{
    public static bool YesNo(this IDialogs dialogs, string title, string body) =>
        dialogs.Confirm(title, body, "YES", cancel: "NO");
}

public sealed class WpfDialogs : IDialogs
{
    public static readonly IDialogs Default = new WpfDialogs();

    public void Info(string title, string body) => MessageDialog.ForNotice(title, body).ShowDialogOver(WindowOwner.Find());

    public void Error(string title, string body, bool offerLogs = false) =>
        MessageDialog.ForNotice(title, body, offerLogs).ShowDialogOver(WindowOwner.Find());

    public bool Confirm(string title, string body, string ok, ConfirmStyle style = ConfirmStyle.Normal, string? cancel = null) =>
        MessageDialog.ForConfirm(title, body, ok, style, cancel).ShowDialogOver(WindowOwner.Find()) == true;

    public int? Choose(string title, string body, string ok, string first, string second, ConfirmStyle style = ConfirmStyle.Normal) =>
        MessageDialog.Choose(WindowOwner.Find(), title, body, ok, first, second, style);

    public string? Ask(string title, string prompt, string initial = "", int maxLength = 64, bool allowEmpty = false,
                       Func<string, string?>? validate = null) =>
        InputDialog.Prompt(WindowOwner.Find(), title, prompt, initial, maxLength, allowEmpty, validate);

    public string? AskSecret(string title, string prompt, int maxLength = 64, Func<string, string?>? validate = null) =>
        InputDialog.PromptSecret(WindowOwner.Find(), title, prompt, maxLength, validate);

    public string? PickFolder(string title)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dlg.ShowDialog() == true ? dlg.FolderName : null;
    }

    public string? PickFile(string title, string filter, string folder)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = filter,
            InitialDirectory = System.IO.Directory.Exists(folder) ? folder : "",
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    }

    public AccountDialogResult? AskAccount(string? accountName, bool useOtp, bool edit, string otpSource = "", string otpItem = "",
                                           bool requireAll = false, string polId = "", string squareEnixId = "", string otpAccount = "",
                                           AccountChecker? check = null) =>
        AccountDialog.Show(WindowOwner.Find(), accountName, useOtp, edit, otpSource, otpItem, requireAll, polId, squareEnixId, otpAccount, check);

    public string? AskOtp(string source, string item, string reuseKey, string squareEnixId, string account) =>
        OtpDialog.Ask(WindowOwner.Find(), source, item, reuseKey, squareEnixId, account);

    public bool AskAgreement(IReadOnlyDictionary<int, string>? strings) => AgreementDialog.Ask(WindowOwner.Find(), strings);

    public ChatRoomForm? AskRoom(IReadOnlyList<ChatZone> zones, int zone, IReadOnlyList<ChatCategory> categories,
                                 Func<string, bool> confirm, Func<int, string, string> text) =>
        CreateRoomDialog.Prompt(WindowOwner.Find(), zones, zone, categories, confirm, text);

    public ChatRoomSettings? AskRoomSettings(ChatRoomSettings now, IReadOnlyList<ChatCategory> categories, Func<int, string, string> text) =>
        RoomSettingsDialog.Prompt(WindowOwner.Find(), now, categories, text);

    public AshitaUpdateAnswer AskAshitaUpdate(string body, bool offerUpdate, bool offerTurnOff) =>
        AshitaUpdateDialog.Prompt(WindowOwner.Find(), body, offerUpdate, offerTurnOff);
}
