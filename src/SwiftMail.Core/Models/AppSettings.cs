using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Models;

public sealed class AppSettings
{
    public ReadingPanePosition ReadingPane { get; set; } = ReadingPanePosition.Right;
    public bool PreferPlainText { get; set; }
    public bool LoadRemoteImages { get; set; }
    public List<string> TrustedImageSenders { get; set; } = new();
    public bool MarkAsReadOnOpen { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    public bool AutoSyncEnabled { get; set; } = true;
    /// <summary>Number of most recent messages fetched per folder on the first sync.</summary>
    public int InitialSyncCount { get; set; } = 300;
    /// <summary>Text bodies of the most recent N messages in Inbox/Sent are prefetched for offline reading and search.</summary>
    public int PrefetchBodyCount { get; set; } = 150;
    /// <summary>Messages larger than this are never prefetched (only on demand).</summary>
    public int PrefetchMaxMessageKb { get; set; } = 512;
    public int MaxBodyCacheMb { get; set; } = 300;
    public int MaxAttachmentCacheMb { get; set; } = 500;
    public double FolderPaneWidth { get; set; } = 240;
    public double MessageListSize { get; set; } = 420;
    /// <summary>Custom shortcuts: command name → gesture string (e.g. "Ctrl+Shift+R"). Empty uses defaults.</summary>
    public Dictionary<string, string> KeyBindings { get; set; } = new();
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public string? SkippedUpdateVersion { get; set; }
}
