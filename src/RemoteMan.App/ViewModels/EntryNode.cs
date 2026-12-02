using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteMan.Core.Model;

namespace RemoteMan.App.ViewModels;

/// <summary>A colored initials circle: who is on an entry, or who is online.</summary>
public sealed record PresenceChip(string Initials, string ToolTip, string Color = "#5B9BEA", string? User = null)
{
    private static readonly string[] Palette = ["#D98C5F", "#B48AE6", "#5B9BEA", "#54C08A", "#E0A84A", "#3FB8A4", "#E57A9A"];

    /// <summary>Same user, same color, on every machine.</summary>
    public static string ColorFor(string user)
    {
        var h = 0;
        foreach (var c in user.ToLowerInvariant()) h = unchecked(h * 31 + c);
        return Palette[(int)((uint)h % Palette.Length)];
    }
}

/// <summary>A row in the navigation tree.</summary>
public sealed partial class EntryNode : ObservableObject
{
    public EntryNode(Entry entry, int depth)
    {
        _entry = entry;
        Depth = depth;
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Name), nameof(KindTag), nameof(IsFolder), nameof(HasLinkedCredential), nameof(FolderGlyph), nameof(FolderBrush), nameof(FolderFill), nameof(HasCustomIcon), nameof(IconImage), nameof(ConnectedIconImage), nameof(KindName))]
    private Entry _entry;

    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLinkTarget;
    /// <summary>Tiny initials badge on the corner of the protocol icon: the first person on this entry, tooltip lists everyone.</summary>
    [ObservableProperty] private PresenceChip? _badge;
    [ObservableProperty] private bool _isDropTarget;
    /// <summary>How many of your own sessions (tabs or windows) are open to this entry; 0 = not connected.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsConnected), nameof(ConnectedTip))] private int _myTabs;
    /// <summary>You have a session open to this entry: green dot on the icon and a bold name in the tree.</summary>
    public bool IsConnected => MyTabs > 0;
    public string ConnectedTip => MyTabs > 1 ? $"You're connected ({MyTabs} sessions)" : "You're connected";
    /// <summary>Picked with Ctrl+click or Shift+click as part of a multi-selection (moved together).</summary>
    [ObservableProperty] private bool _isMultiSelected;
    /// <summary>In your Favorites: small yellow star to the left of the icon, in the chevron column (entries never have a chevron).</summary>
    [ObservableProperty] private bool _isFavorite;

    /// <summary>Zabbix glyph on the right of the row: ok, warn, high, unreach, maint, or null for none.</summary>
    [ObservableProperty] private string? _health;
    [ObservableProperty] private string? _healthTip;
    /// <summary>Oxidized: fail or stale puts a small archive glyph on the right of the row; null (backed up, or not in Oxidized) shows nothing.</summary>
    [ObservableProperty] private string? _backupState;
    [ObservableProperty] private string? _backupTip;
    /// <summary>Folders: the count badge shown on the row. 0 hides it.
    /// An open folder counts only the hosts with problems directly inside it; a closed one counts everything below it,
    /// so an alarm hidden in a collapsed branch still shows on the nearest visible folder.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasProblemCount))] private int _problemCount;
    [ObservableProperty] private bool _problemCountHigh;
    public bool HasProblemCount => ProblemCount > 0;

    private int _directProblems, _allProblems;
    private bool _directHigh, _allHigh;

    /// <summary>Set by the Zabbix pass: problem hosts directly in this folder, and in this folder and every subfolder.</summary>
    public void SetProblems(int direct, bool directHigh, int all, bool allHigh)
    {
        (_directProblems, _directHigh, _allProblems, _allHigh) = (direct, directHigh, all, allHigh);
        RefreshProblemBadge();
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (IsFolder) RefreshProblemBadge();
    }

    private void RefreshProblemBadge()
    {
        var count = IsExpanded ? _directProblems : _allProblems;
        ProblemCount = count;
        ProblemCountHigh = IsExpanded ? _directHigh : _allHigh;
        HealthTip = count == 0 ? null
            : IsExpanded ? $"{count} host{(count == 1 ? "" : "s")} with problems in this folder"
            : $"{count} host{(count == 1 ? "" : "s")} with problems inside";
    }

    public int Depth { get; }
    /// <summary>18px per level; the chevron column sits inside the row template.</summary>
    public Thickness Indent => new(4 + Depth * 18, 0, 6, 0);
    /// <summary>The data source itself, shown as the top node of the navigation tree (not a stored entry).</summary>
    public bool IsRoot { get; init; }
    public string Name => Entry.Name;
    public bool IsFolder => Entry.Kind == EntryKind.Folder;
    public bool HasLinkedCredential => Entry.CredentialId is not null;
    public string KindTag => KindTagFor(Entry.Kind);
    public Guid Id => Entry.Id;
    /// <summary>A folder holding credentials (named Credentials, or only credentials inside); set by the tree.</summary>
    public bool IsCredentialsFolder { get; init; }
    /// <summary>A Credentials folder with no icon or colour picked shows orange keys instead of the plain folder.</summary>
    private bool KeysByDefault => IsCredentialsFolder && string.IsNullOrEmpty(Entry.Icon) && string.IsNullOrEmpty(Entry.IconColor);
    /// <summary>Folder icon chosen in the folder icon picker (plain folder by default).</summary>
    public System.Windows.Media.Geometry FolderGlyph => RemoteMan.App.Views.FolderIcons.GlyphFor(KeysByDefault ? "keys" : Entry.Icon);
    public System.Windows.Media.Brush FolderBrush =>
        RemoteMan.App.Views.FolderIcons.BrushFor(KeysByDefault ? RemoteMan.App.Views.FolderIcons.CredentialsColor : Entry.IconColor);
    /// <summary>Plain folders are drawn filled in their colour; folders with a glyph (server, network, keys…) stay outlined.</summary>
    public System.Windows.Media.Brush? FolderFill => !KeysByDefault && Entry.Icon is null or "" or "folder" ? FolderBrush : null;
    /// <summary>Any entry: a glyph or vendor mark picked with Change icon, shown instead of the protocol or folder icon.</summary>
    public bool HasCustomIcon => RemoteMan.App.Views.EntryIcons.IsCustom(Entry.Icon, Entry.IconColor, IsFolder);
    public System.Windows.Media.ImageSource? IconImage =>
        HasCustomIcon ? RemoteMan.App.Views.EntryIcons.Render(Entry.Icon, Entry.IconColor, IsFolder ? "DIR" : KindTag) : null;
    /// <summary>The custom icon in the connected green, swapped in by the tree while you have a session open.</summary>
    public System.Windows.Media.ImageSource? ConnectedIconImage =>
        HasCustomIcon && !IsFolder ? RemoteMan.App.Views.EntryIcons.RenderConnected(Entry.Icon, KindTag) : null;
    /// <summary>Tooltip on a custom icon, so the protocol stays visible.</summary>
    public string KindName => RemoteMan.App.Views.EntryIcons.KindName(IsFolder ? "DIR" : KindTag);

    public ObservableCollection<EntryNode> Children { get; } = new();
    public ObservableCollection<PresenceChip> People { get; } = new();

    public static string KindTagFor(EntryKind k) => k switch
    {
        EntryKind.Rdp => "RDP",
        EntryKind.Ssh => "SSH",
        EntryKind.Vnc => "VNC",
        EntryKind.Web => "WEB",
        EntryKind.Credential => "KEY",
        EntryKind.Telnet => "TEL",
        EntryKind.Serial => "SER",
        EntryKind.Sftp => "SFTP",
        EntryKind.Ftp => "FTP",
        EntryKind.Proxmox => "PVE",
        EntryKind.PowerShell => "PS",
        EntryKind.WinBox => "WBX",
        _ => "",
    };
}
