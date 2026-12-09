using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Entities;

/// <summary>A local change waiting to be replayed on the server (offline support).</summary>
public sealed class PendingOperation
{
    public long Id { get; set; }
    public long AccountId { get; set; }
    public long FolderId { get; set; }
    public uint Uid { get; set; }
    public uint UidValidity { get; set; }
    public PendingOperationType Type { get; set; }
    public long? TargetFolderId { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
