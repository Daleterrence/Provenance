using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Provenance.Common.Hook;
using Provenance.Common.PolFormat;
using Provenance.Common.Social;
using Provenance.Wpf.ViewModels.Shared;
using Serilog;

namespace Provenance.Wpf.ViewModels.Social;

public sealed partial class GroupsViewModel : ObservableObject
{
    private readonly SocialViewModel _social;

    public GroupsViewModel(SocialViewModel social) => _social = social;

    public sealed record GroupMemberItem(int Index, string Name, string Key, ImageSource? Avatar, GroupRole Role,
                                         string RoleText, string StatusLabel, bool Online, bool Me, string Comment)
    {
        public PolStatus Status { get; init; }
        public string Written { get; init; } = "";
        public bool ShowsStatus => Online && !Me && Role != GroupRole.Invited;
    }

    public sealed record GroupItem(string Id, string Name, GroupRole MyRole, string RoleText, int OnlineCount,
                                   IReadOnlyList<GroupMemberItem> Members)
    {
        public bool IsMaster => MyRole == GroupRole.Master;
        public bool CanInvite => MyRole is GroupRole.SubMaster or GroupRole.Master;
        public bool IsInvited => MyRole == GroupRole.Invited;
        public bool CanChat => MyRole is GroupRole.Member or GroupRole.SubMaster or GroupRole.Master;
        public string Summary => $"{Members.Count} {(Members.Count == 1 ? "member" : "members")}, {OnlineCount} online";
        public int Unread { get; init; }
        public bool HasUnread => Unread > 0;
        public bool Expanded { get; init; }
        public string MyComment => Members.FirstOrDefault(m => m.Me)?.Comment ?? "";
        public bool HasMyComment => MyComment.Length > 0;
        public string OpenText => $"Open {Name}'s chat";
    }

    public ObservableCollection<GroupItem> Items { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NoGroups))] private bool _hasGroups;
    public bool NoGroups => !HasGroups;

    public ObservableCollection<FriendItem> Invites { get; } = new();
    [ObservableProperty] private bool _hasInvites;

    private sealed class PerLogin
    {
        public bool Dirty = true;
        public readonly HookJobWatch Group = new();
        public string Done = "";
        public string? Leaving;
        public bool BySend;
        public FriendItem? InviteFor;
        public bool InviteAccepted;
        public Func<int, string?>? Refused;
        public readonly HashSet<string> Expanded = [];
    }

    private PerLogin _login = new();
    internal string? LeavingGroupId => _login.Leaving;

    internal bool Writing => _login.Group.Running;

    internal void MarkDirty() => _login.Dirty = true;

    internal void Reset()
    {
        _login = new();
        Items.Clear();
        HasGroups = false;
        Invites.Clear();
        HasInvites = false;
    }

    internal void SyncInvites(IEnumerable<FriendItem> friends)
    {
        Invites.Patch(friends.Where(f => f.IsGroupInvite).ToList(), (a, b) => a.RequestMid == b.RequestMid, (a, b) => a == b);
        HasInvites = Invites.Count > 0;
    }

    [RelayCommand]
    private void ToggleMembers(GroupItem? g)
    {
        int i = g is null ? -1 : Items.ToList().FindIndex(x => x.Id == g.Id);
        if (i < 0) return;
        bool open = _login.Expanded.Add(g!.Id);
        if (!open) _login.Expanded.Remove(g.Id);
        Items[i] = Items[i] with { Expanded = open };
    }

    private static string RoleText(GroupRole role) => role switch
    {
        GroupRole.Master => "Group master",
        GroupRole.SubMaster => "Group sub-master",
        GroupRole.Invited => "Invited",
        _ => "Member",
    };

    private static string StatusText(PolGroupMember m) => m switch
    {
        { Me: true } => "You",
        { Role: GroupRole.Invited } => "Invited",
        { Online: false } => "Offline",
        { Status: MemberStatus.Away } => "Away",
        { Status: MemberStatus.Busy } => "Busy",
        _ => "Online",
    };

    internal void Rebuild(PolSocialSnapshot snap)
    {
        var groups = snap.GroupList.Select(g =>
        {
            var members = g.Members
                .OrderByDescending(m => m.Role).ThenByDescending(m => m.Online)
                .ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(m => new GroupMemberItem(m.Index, m.Name, m.Key, _social.Avatars.ProfilePicture(m.ProfilePictureId),
                                                 m.Role, RoleText(m.Role), StatusText(m), m.Online, m.Me,
                                                 _social.Viewer.Filtered(m.Comment))
                    { Status = m.Status.ToPolStatus(), Written = m.Me ? m.Comment : "" })
                .ToList();
            int online = g.Members.Count(m => m.Online && !m.Me);
            return new GroupItem(g.Id, g.Name, g.MyRole, RoleText(g.MyRole), online, members) { Unread = _social.GroupChat.UnreadFor(g.Id), Expanded = _login.Expanded.Contains(g.Id) };
        }).ToList();
        if (!_login.Dirty && groups.Count == Items.Count && groups.Zip(Items).All(p => SameGroup(p.First, p.Second))) return;
        _login.Dirty = false;
        Items.Patch(groups, (a, b) => a.Id == b.Id, SameGroup);
        HasGroups = Items.Count > 0;
    }

    private static bool SameGroup(GroupItem a, GroupItem b) =>
        a.Id == b.Id && a.Name == b.Name && a.MyRole == b.MyRole && a.OnlineCount == b.OnlineCount && a.Unread == b.Unread && a.Expanded == b.Expanded &&
        a.Members.SequenceEqual(b.Members);

    private void BeginGroup(Func<int, string, bool> write, string doneText, bool bySend = false, string? leaving = null,
                            FriendItem? invite = null, Func<int, string?>? refused = null)
    {
        if (!_social.BeginEdit(out var pid, out var token, followSend: true, group: true)) return;
        _login.Group.Begin(token, HookLimits.Group, _social.Now);
        _login.Done = doneText;
        _login.BySend = bySend;
        _login.Leaving = leaving;
        _login.InviteFor = invite;
        _login.Refused = refused;
        if (invite != null) _social.AnswerStarted(invite.RequestMid);
        if (write(pid, token)) return;
        _login.Group.Forget();
        _login.InviteFor = null;
        if (invite != null) _social.AnswerFailed(invite.RequestMid);
        _social.WriteOrFail(false);
    }

    public bool CanCreate => Items.Count < PolLimits.MaxGroups;
    public string LimitText => ViewerLine(0x3e9a, "Unable to create new Group. You already belong to %d friend groups.")
        .Replace("%d", PolLimits.MaxGroups.ToString(CultureInfo.InvariantCulture));

    public void Create(string name)
    {
        if (!CanCreate)
        {
            _social.EditNote.Fail(LimitText);
            return;
        }
        BeginGroup((pid, token) => SocialRequests.CreateGroup(pid, token, name.Trim()),
                   ViewerLine(0x3e98, "The group \"%s\" has been created.", name.Trim()));
    }

    public void Disband(GroupItem g)
    {
        if (g.IsMaster)
            BeginGroup((pid, token) => SocialRequests.DisbandGroup(pid, token, g.Id),
                       ViewerLine(0x3e9e, "The group \"%s\" has been disbanded.", g.Name), leaving: g.Id);
    }

    public void Leave(GroupItem g)
    {
        if (g.MyRole is not (< GroupRole.Member or GroupRole.Master))
            BeginGroup((pid, token) => SocialRequests.LeaveGroup(pid, token, g.Id),
                       _social.Viewer.Text(0x3eab, "You have left the group \"%s.\"").Replace("%s", g.Name), leaving: g.Id);
    }

    public static bool CanSetRole(GroupItem g, GroupMemberItem m, GroupRole role) => !m.Me && role switch
    {
        GroupRole.Remove => g.CanInvite && m.Role != GroupRole.Master,
        GroupRole.Member => g.CanInvite && m.Role == GroupRole.SubMaster,
        GroupRole.SubMaster => g.IsMaster && m.Role == GroupRole.Member,
        GroupRole.Master => g.IsMaster && m.Role is GroupRole.Member or GroupRole.SubMaster,
        _ => false,
    };

    public void SetMemberRole(GroupItem g, GroupMemberItem m, GroupRole role)
    {
        if (CanSetRole(g, m, role))
            BeginGroup((pid, token) => SocialRequests.SetMemberRole(pid, token, g.Id, m.Index, role, m.Key), role switch
            {
                GroupRole.Remove => ViewerLine(0x3ea8, "%s has been removed from the group.", m.Name),
                GroupRole.Member => ViewerLine(0x3ea5, "%s has been relieved as group sub-master.", m.Name),
                _ => ViewerLine(0x3ea1, "%s has been assigned %s.", m.Name,
                                role == GroupRole.Master ? ViewerLine(0x3e8b, "Group Master") : ViewerLine(0x3e8c, "Group Sub-master")),
            });
    }

    public void SetComment(GroupItem g, string text)
    {
        if (g.MyRole >= GroupRole.Member)
            BeginGroup((pid, token) => SocialRequests.SetGroupComment(pid, token, g.Id, text.Trim()), "Your group comment was saved.");
    }

    public void Invite(GroupItem g, FriendItem f)
    {
        if (!f.IsFriend || f.Pending || f.IsMe || !g.CanInvite) return;
        if (f.Key.Length > 0 && g.Members.Any(m => m.Key == f.Key))
        {
            _social.EditNote.Fail($"{f.Name} is already in this group, or already invited.");
            return;
        }
        if (g.Members.Count >= PolLimits.MaxGroupMembers)
        {
            _social.EditNote.Fail(HookFailures.Groups.Full);
            return;
        }
        var text = _social.Viewer.Text(0x46d5, "Would you like to join the group \"%s\"?").Replace("%s", g.Name);
        var subject = _social.Viewer.Text(0x46d4, "Would you like to join a friend group?");
        BeginGroup((pid, token) => SocialRequests.InviteToGroup(pid, token, g.Id, f.Row, subject, text, f.Key),
                   $"Invitation to \"{g.Name}\" sent to {f.Name}.", bySend: true, refused: code => code switch
                   {
                       5320 => ViewerLine(0x3eb3, "You cannot invite additional members into the group \"%s.\" This group already has %d members.", g.Name,
                           PolLimits.MaxGroupMembers.ToString(CultureInfo.InvariantCulture)),
                       5317 => ViewerLine(0x3eb1, "Unable to invite this PlayOnline member."),
                       5315 => ViewerLine(0x3eb4, "Unable to invite %s. This PlayOnline member already belongs to 4 groups.", f.Name),
                       _ => null,
                   });
    }

    public void AnswerInvite(FriendItem invite, bool accept)
    {
        if (!invite.IsGroupInvite || !_social.CanEditGroups || !_social.OtherHandleOk(invite)) return;
        var subject = accept ? _social.Viewer.Text(0x46d6, "Group registration accepted")
                             : _social.Viewer.Text(0x46d1, "Friend registration declined");
        _login.InviteAccepted = accept;
        BeginGroup((pid, token) => SocialRequests.AnswerGroupInvite(pid, token, accept, invite.RequestMid, subject),
                   accept ? "You accepted the group invitation." : "You declined the group invitation.",
                   bySend: true, invite: invite, refused: code => !accept || invite.Group.Length == 0 ? null : code switch
                   {
                       5319 => ViewerLine(0x3eb6, "Unable to join the group \"%s.\" You have either left this group or have been removed.", invite.Group),
                       5318 => ViewerLine(0x3eb5, "Unable to join the group \"%s.\" This group has been disbanded.", invite.Group),
                       _ => null,
                   });
    }

    private string ViewerLine(int id, string fallback, params string[] fill) =>
        TextBits.Fill(TextBits.OneLine(_social.Viewer.Text(id, fallback)), fill);

    internal void Apply(PolSocialSnapshot snap)
    {
        if (!_login.Group.Running) return;
        if (snap.SendRetrying(_login.Group.Token)) _login.Group.Restart(_social.Now);
        bool mine = snap.GroupJob.Token == _login.Group.Token;
        string state;
        if (!_login.BySend) state = mine ? snap.GroupJob.State : "";
        else if (snap.SendStateFor(_login.Group.Token) is { } sent) state = sent;
        else if (mine && snap.GroupJob.State.StartsWith("failed", StringComparison.Ordinal)) state = snap.GroupJob.State;
        else state = "";
        bool done = state is "sent" or "saved";
        if (_login.Group.Settle(done ? "ok" : state, "ok", _social.Now) is not { } st) return;
        var invite = _login.InviteFor is { IsGroupInvite: true } inv ? inv : null;
        var left = _login.Leaving;
        var refused = _login.Refused;
        _login.Leaving = null;
        _login.Refused = null;
        _login.InviteFor = null;
        _social.EditBusy = false;
        if (invite != null && st is "ok" or "timeout") _social.Answered(invite.RequestMid, ack: st == "ok");
        else if (invite != null) _social.AnswerFailed(invite.RequestMid);
        if (invite != null)
        {
            var answer = _login.InviteAccepted ? "accepted" : "declined";
            if (st == "ok") Log.Information("A group invitation was answered ({Answer})", answer);
            else Log.Warning("Answering a group invitation ({Answer}) failed: {State}", answer, st);
        }
        if (st == "ok")
        {
            if (left != null && _social.GroupChat.GroupLeft(left, _login.Done)) return;
            _social.EditNote.Show(_login.Done, TimeSpan.FromSeconds(12));
            return;
        }
        if (refused != null && st.StartsWith("failed:-", StringComparison.Ordinal) &&
            int.TryParse(st[8..], NumberStyles.None, CultureInfo.InvariantCulture, out var code) && refused(code) is { } viewerLine)
        {
            _social.EditNote.Fail($"{viewerLine} (POL-{code:0000})");
            return;
        }
        _social.EditNote.Fail(st switch
        {
            "timeout" => HookFailures.Groups.NoAnswer,
            "failed:busy" => HookFailures.Busy,
            "failed:not master" => HookFailures.Groups.DisbandMasterOnly,
            "failed:handle changing" => HookFailures.Groups.HandleChanging,
            "failed:not allowed" => HookFailures.Groups.NotAllowed,
            "failed:self" => HookFailures.Groups.InviteSelf,
            "failed:not a member" => HookFailures.Groups.OnlyInvited,
            "failed:already in group" => HookFailures.Groups.AlreadyIn,
            "failed:group full" => HookFailures.Groups.Full,
            "failed:-7206" => HookFailures.Groups.TooManyGroups,
            "failed:master cannot leave" => HookFailures.Groups.MasterCannotLeave,
            "failed:bad name" => HookFailures.Groups.NeedName,
            "failed:name too long" => HookFailures.Groups.NameTooLong,
            "failed:already a member" => HookFailures.Groups.AlreadyMember,
            "failed:no such group" or "failed:no such member" or "failed:no such invitation" => HookFailures.Groups.Changed,
            "failed:no handle" when invite != null => HookFailures.Groups.HandleGone,
            "failed:no handle" => HookFailures.Groups.Changed,
            "failed:no such friend" => HookFailures.Groups.FriendGone,
            "failed:stopped" => HookFailures.Groups.Stopped,
            "failed:hourly limit" => HookFailures.Groups.HourlyLimit,
            var s when SocialRequests.PolLine(s) is { } line => line,
            var s => HookFailures.ChangeRejected(SocialRequests.FailReason(s)),
        });
    }

    public void ShowLimit() => _social.Dialogs.Info("Friend groups", LimitText);

    public string? AskName() => _social.Dialogs.Ask("Create a group",
        "Give the new friend group a name (up to 20 English letters, or 10 Japanese characters).", maxLength: PolLimits.GroupName,
        validate: NameProblem);

    // the viewer counts the name in Shift-JIS bytes, a Japanese character's two
    public static string? NameProblem(string name) =>
        !PolCharacters.All(name) ? PolCharacters.CantSend
        : ShiftJis.ByteCount(PolCharacters.FullWidth(name.Trim())) > PolLimits.GroupName ? "Group names can be up to 20 English letters, or 10 Japanese characters." : null;

    public GroupItem? GroupOf(GroupMemberItem m) => Items.FirstOrDefault(g => g.Members.Any(x => ReferenceEquals(x, m)));

    public IReadOnlyList<MenuAction>? RowMenu(object? row) => row switch
    {
        GroupItem g => GroupMenu(g),
        GroupMemberItem { Me: false } m when GroupOf(m) is { } mg => MemberMenu(mg, m),
        _ => null,
    };

    public IReadOnlyList<MenuAction> GroupMenu(GroupItem g)
    {
        if (g.IsInvited)
            return [new("Accept or decline it under Group invitations", false)];
        bool can = _social.CanEditGroups;
        var menu = new List<MenuAction>();
        if (g.CanChat)
        {
            menu.Add(new("Group Chat", _social.CanGroupChat, () => _social.OpenGroupChatCommand.Execute(g)));
            menu.Add(MenuAction.Separator);
        }
        menu.Add(new("Edit my group comment...", can, () =>
        {
            var mine = g.Members.FirstOrDefault(m => m.Me)?.Written ?? "";
            var text = _social.Dialogs.Ask("Group comment", $"Your comment in \"{g.Name}\" (up to 50 characters).", mine,
                                    maxLength: PolLimits.Comment, allowEmpty: true, validate: t => PolCharacters.All(t) ? null : PolCharacters.CantSend);
            if (text != null && text != mine) SetComment(g, text);
        }));
        if (g.CanInvite)
        {
            var invite = _social.Friends.Where(f => f.IsFriend && !f.IsMe && !f.Pending && !g.Members.Any(m => m.Key.Length > 0 && m.Key == f.Key))
                                .Select(f => new MenuAction(f.Name, can, () => Invite(g, f))).ToList();
            menu.Add(new("Invite a friend", can && invite.Count > 0) { Items = invite });
        }
        menu.Add(MenuAction.Separator);
        menu.Add(new("Leave group...", can && !g.IsMaster, () =>
        {
            if (_social.ConfirmDestructive("Leave group", $"Leave the group \"{g.Name}\"?", "LEAVE")) Leave(g);
        })
        {
            Tip = g.IsMaster ? "The group master can't leave. Make another member the group master first, or disband the group." : null,
        });
        menu.Add(new("Disband group...", can && g.IsMaster, () =>
        {
            if (_social.ConfirmDestructive("Disband group", $"Disband the group \"{g.Name}\"? The group will be gone for everyone in it.", "DISBAND"))
                Disband(g);
        }));
        return menu;
    }

    public IReadOnlyList<MenuAction> MemberMenu(GroupItem g, GroupMemberItem m)
    {
        bool Can(GroupRole role) => _social.CanEditGroups && !g.IsInvited && CanSetRole(g, m, role);
        var friend = m.Key.Length > 0 ? _social.Friends.FirstOrDefault(f => f.IsFriend && f.Key == m.Key) : null;
        return
        [
            new("Send message", friend is { CanMessage: true }, () =>
                _social.OpenConversation(friend!)),
            new("View profile", friend is { IsFriend: true, Pending: false }, () => _social.ShowProfile(friend!)),
            MenuAction.Separator,
            new("Make group master...", Can(GroupRole.Master), () =>
            {
                if (_social.ConfirmDestructive("Make group master", $"Make {m.Name} the master of \"{g.Name}\"?", "MAKE MASTER"))
                    SetMemberRole(g, m, GroupRole.Master);
            }),
            m.Role == GroupRole.SubMaster
                ? new("Relieve sub-master", Can(GroupRole.Member), () => SetMemberRole(g, m, GroupRole.Member))
                : new("Make sub-master", Can(GroupRole.SubMaster), () => SetMemberRole(g, m, GroupRole.SubMaster)),
            new("Remove from group...", Can(GroupRole.Remove), () =>
            {
                if (_social.ConfirmDestructive("Remove from group", $"Remove {m.Name} from \"{g.Name}\"?", "REMOVE"))
                    SetMemberRole(g, m, GroupRole.Remove);
            }),
        ];
    }
}
