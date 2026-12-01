using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using PsApp.Core.Api;

namespace PsApp.Windows;

public sealed class FriendVm(Friend f)
{
    public Friend Data => f;
    public string AccountId => f.AccountId;
    public string OnlineId => f.OnlineId;
    public string? AvatarUrl => f.AvatarUrl;
    public bool IsOnline => f.IsOnline;
    public string Initials => Palette.Initials(f.OnlineId);
    public Brush AvatarBg => Palette.AvatarBackground(f.AccountId);
    public Brush AvatarFg => Palette.AvatarForeground(f.AccountId);
    public Brush StatusBrush => f.IsOnline ? Palette.Online : Palette.Offline;

    /// <summary>Highlights the row when the friend is selected (to start a party with them).</summary>
    public bool IsSelected { get; set; }
    public Brush RowBg => IsSelected ? Palette.AccentDim : Brushes.Transparent;

    public string StatusText => f.IsOnline
        ? (f.GameTitle is { Length: > 0 } g ? g
            : f.Platform is { Length: > 0 } p ? Loc.F("friend.status.onlinePlatform", p)
            : Loc.T("friend.status.online"))
        : Loc.T("friend.status.offline");
}

/// <summary>A group of friends (online or offline) for the sidebar list.</summary>
public sealed class FriendGroupVm(string title, IEnumerable<FriendVm> items)
{
    public string Title { get; } = title;
    public List<FriendVm> Items { get; } = items.ToList();
}

public sealed class PartyMemberVm
{
    private readonly PartyMemberInfo _m;

    public PartyMemberVm(PartyMemberInfo m, string myAccountId)
    {
        _m = m;
        IsMe = m.AccountId == myAccountId;
    }

    public string AccountId => _m.AccountId;
    public string OnlineId => _m.OnlineId;
    public string Platform => _m.Platform;
    public bool IsHost => _m.IsHost;
    public bool IsMe { get; }
    public bool IsSharing => _m.IsOnShareScreen;
    public bool NotSharing => !IsSharing;
    public bool VoiceChatActivated => _m.VoiceChatActivated;
    public string Initials => Palette.Initials(_m.OnlineId);
    public Brush AvatarBg => Palette.AvatarBackground(_m.AccountId);
    public Brush AvatarFg => Palette.AvatarForeground(_m.AccountId);
    public Brush MicColor => VoiceChatActivated ? Palette.Online : Palette.Offline;
    public string MicLabel => Loc.T(VoiceChatActivated ? "member.mic.on" : "member.mic.off");
    public string SharingLabel => Loc.T("member.sharing");
    public string WatchLabel => Loc.T("member.watch");
    public string WaitingText => Loc.T("member.waitingShare");
    public string HostLabel => Loc.T("member.host");

    /// <summary>True once this member's broadcastInfo has arrived via push (needed for Watch).</summary>
    public bool HasShareData { get; set; }

    public string Meta
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Platform) && Platform != "me") parts.Add(Platform);
            if (IsMe) parts.Insert(0, Loc.T("member.you"));
            if (_m.JoinTimestamp is { } t)
            {
                var span = DateTimeOffset.UtcNow - t;
                parts.Add(span.TotalMinutes < 1 ? "<1 min" : $"{(int)span.TotalMinutes} min");
            }
            return string.Join(" · ", parts);
        }
    }
}

public sealed class PartyVm
{
    private readonly PartySummary _p;

    public PartyVm(PartySummary p, string myAccountId)
    {
        _p = p;
        Members = p.MemberInfos.Select(m => new PartyMemberVm(m, myAccountId)).ToList();
    }

    public string SessionId => _p.SessionId;
    public PartySummary Data => _p;
    public List<PartyMemberVm> Members { get; }
    public bool SomeoneSharing => _p.SomeoneSharing;

    public string Title
    {
        get
        {
            var others = Members.Where(m => !m.IsMe).Select(m => m.OnlineId).ToList();
            return others.Count == 0 ? Loc.T("party.title.empty") : Loc.F("party.title.multi", string.Join(", ", others));
        }
    }

    public string Subtitle
    {
        get
        {
            var parts = new List<string> { Loc.T("party.subtitle.invite") };
            if (_p.MaxMembers is { } max) parts.Add(Loc.F("party.subtitle.seats", Members.Count, max));
            if (_p.CreatedTimestamp is { } created)
                parts.Add(Loc.F("party.subtitle.created", DateTimeOffset.FromUnixTimeMilliseconds(created).ToLocalTime().ToString("t")));
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>An entry in the Activity list, worded for non-technical users.</summary>
public sealed class ActivityItemVm(string icon, Brush iconBg, Brush iconFg, string? who, string text, DateTimeOffset when)
{
    public string Icon { get; } = icon; // SVG path data (see the icons in MainWindow.xaml)
    public Brush IconBg { get; } = iconBg;
    public Brush IconFg { get; } = iconFg;
    public string? Who { get; } = who;
    public string Text { get; } = text;
    public string When { get; } = when.ToLocalTime().ToString("HH:mm:ss");

    private static Brush Dim(byte r, byte g, byte b) => Freeze(Color.FromRgb(r, g, b));
    private static Brush Freeze(Color c) { var br = new SolidColorBrush(c); br.Freeze(); return br; }

    public static ActivityItemVm PartyCreated(DateTimeOffset when) =>
        new(Icons.Party, Dim(0x1E, 0x22, 0x33), Dim(0xAE, 0xB7, 0xC9), null, Loc.T("activity.partyCreated"), when);

    public static ActivityItemVm Invited(string who, DateTimeOffset when) =>
        new(Icons.Invite, Dim(0x1E, 0x22, 0x33), Dim(0xAE, 0xB7, 0xC9), null, Loc.F("activity.invited", who), when);

    public static ActivityItemVm MemberJoined(string who, DateTimeOffset when) =>
        new(Icons.Join, Dim(0x13, 0x30, 0x1F), Dim(0x7B, 0xE3, 0xB0), who, Loc.T("activity.memberJoined"), when);

    public static ActivityItemVm MemberLeft(string who, DateTimeOffset when) =>
        new(Icons.Join, Dim(0x30, 0x1E, 0x1E), Dim(0xE3, 0x9B, 0x9B), who, Loc.T("activity.memberLeft"), when);

    public static ActivityItemVm ShareStarted(string who, DateTimeOffset when) =>
        new(Icons.Share, Dim(0x3A, 0x1C, 0x1A), Dim(0xFF, 0x9B, 0x90), who, Loc.T("activity.shareStarted"), when);

    public static ActivityItemVm ShareStopped(string who, DateTimeOffset when) =>
        new(Icons.Share, Dim(0x1E, 0x22, 0x33), Dim(0xAE, 0xB7, 0xC9), who, Loc.T("activity.shareStopped"), when);

    public static ActivityItemVm QualityChanged(string res, DateTimeOffset when) =>
        new(Icons.Hd, Dim(0x16, 0x22, 0x3A), Dim(0x8F, 0xB2, 0xFF), null, Loc.F("activity.qualityChanged", res), when);

    public static ActivityItemVm Connected(string who, DateTimeOffset when) =>
        new(Icons.Hd, Dim(0x16, 0x22, 0x3A), Dim(0x8F, 0xB2, 0xFF), who, Loc.T("activity.videoConnected"), when);

    public static ActivityItemVm Generic(string text, DateTimeOffset when) =>
        new(Icons.Party, Dim(0x1E, 0x22, 0x33), Dim(0xAE, 0xB7, 0xC9), null, text, when);
}

/// <summary>
/// Data for the profile panel, similar to a friend's card in the PS App. The trophy summary loads
/// asynchronously after the panel opens and is often unavailable (the API returns 403 for many accounts),
/// so INotifyPropertyChanged is implemented for that field only.
/// </summary>
public sealed class FriendProfileVm(Friend data, string accountId, bool isSharing) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public Friend Data => data;
    public string AccountId => accountId;
    public string OnlineId => data.OnlineId;
    public string? AvatarUrl => data.AvatarUrl;
    public string Initials => Palette.Initials(data.OnlineId);
    public Brush AvatarBg => Palette.AvatarBackground(accountId);
    public Brush AvatarFg => Palette.AvatarForeground(accountId);
    public Brush StatusDot => data.IsOnline ? Palette.Online : Palette.Offline;
    public bool HasAboutMe => !string.IsNullOrWhiteSpace(data.AboutMe);
    public string AboutMe => data.AboutMe ?? "";
    public bool IsSharing => isSharing;

    public string StatusLine => data.IsOnline
        ? (data.GameTitle is { Length: > 0 } g ? g : Loc.T("friend.status.online"))
        : Loc.T("friend.status.offline");

    public string PlatformLine
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(data.Platform)) parts.Add(data.Platform!);
            return string.Join(" · ", parts);
        }
    }

    public string PrimaryActionText => Loc.T(isSharing ? "friendPanel.watchShare" : "party.createGeneric");

    private TrophySummary? _trophy;
    public bool HasTrophy => _trophy is not null;
    public int TrophyLevel => _trophy?.Level ?? 0;
    public int TrophyProgress => _trophy?.Progress ?? 0;
    public int Platinum => _trophy?.Platinum ?? 0;
    public int Gold => _trophy?.Gold ?? 0;
    public int Silver => _trophy?.Silver ?? 0;
    public int Bronze => _trophy?.Bronze ?? 0;

    public void SetTrophy(TrophySummary trophy)
    {
        _trophy = trophy;
        Raise(nameof(HasTrophy)); Raise(nameof(TrophyLevel)); Raise(nameof(TrophyProgress));
        Raise(nameof(Platinum)); Raise(nameof(Gold)); Raise(nameof(Silver)); Raise(nameof(Bronze));
    }
}

/// <summary>SVG paths reused for the small icons in the activity list (0..24 viewBox).</summary>
public static class Icons
{
    public const string Share = "M4 6h16v10H4zM9 20h6M12 16v4";
    public const string Join = "M15 12H3M10 7l5 5-5 5M21 4v16";
    public const string Party = "M17 20v-2a4 4 0 0 0-4-4H7a4 4 0 0 0-4 4v2M10 10a4 4 0 1 0 0-8 4 4 0 0 0 0 8M21 20v-2a4 4 0 0 0-3-3.9";
    public const string Invite = "M4 6h16v12H4zM4 7l8 6 8-6";
    public const string Hd = "M3 12h4l3-8 4 16 3-8h4";
}
