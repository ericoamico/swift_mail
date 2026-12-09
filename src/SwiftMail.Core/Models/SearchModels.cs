using SwiftMail.Core.Enums;

namespace SwiftMail.Core.Models;

public sealed class SearchCriteria
{
    /// <summary>Free text matched against subject, sender, recipients and body.</summary>
    public string? Text { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Subject { get; set; }
    public string? Body { get; set; }
    public DateTimeOffset? Since { get; set; }
    /// <summary>Inclusive end date.</summary>
    public DateTimeOffset? Until { get; set; }
    public long? AccountId { get; set; }
    public long? FolderId { get; set; }
    public bool? HasAttachments { get; set; }
    public ReadFilter Read { get; set; }
    public bool IncludeRemote { get; set; } = true;
    public int MaxResults { get; set; } = 500;

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Text) && string.IsNullOrWhiteSpace(From) && string.IsNullOrWhiteSpace(To)
        && string.IsNullOrWhiteSpace(Subject) && string.IsNullOrWhiteSpace(Body) && Since is null && Until is null
        && HasAttachments is null && Read == ReadFilter.Any;
}

public enum SearchResultOrigin { Local, Remote }

public sealed class SearchHit
{
    public required Entities.Message Message { get; init; }
    public SearchResultOrigin Origin { get; init; }
    public string AccountName { get; init; } = "";
    public string FolderName { get; init; } = "";
}

public sealed class SearchUpdate
{
    public IReadOnlyList<SearchHit> NewHits { get; init; } = Array.Empty<SearchHit>();
    public string Status { get; init; } = "";
    public bool Completed { get; init; }
    /// <summary>Accounts whose remote search failed or was skipped (offline, etc.).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
