namespace QuickMail.Models;

public sealed record LocalSearchQuery(
    string Text,
    Guid? AccountId = null,
    string? FolderName = null,
    int Limit = LocalMailConstants.MaxRenderedMessages,
    int Offset = 0,
    LocalSearchSort Sort = LocalSearchSort.NewestFirst,
    bool IncludeDescendants = false,
    IReadOnlyCollection<Guid>? AccountIds = null,
    IReadOnlyCollection<LocalFolderScope>? FolderScopes = null,
    IReadOnlyCollection<LocalFolderScope>? ExcludedFolderScopes = null,
    DateTimeOffset? DateFrom = null,
    DateTimeOffset? DateToExclusive = null,
    bool? HasAttachments = null,
    string? AttachmentExtension = null,
    bool SearchAttachmentContent = false,
    bool ExcludeFutureReminders = false);

public sealed record LocalFolderScope(Guid AccountId, string FolderName, bool IncludeDescendants = false);

public sealed record FolderDomainAnalysisQuery(
    Guid? AccountId = null,
    string? FolderName = null,
    bool IncludeDescendants = false,
    IReadOnlyCollection<Guid>? AccountIds = null,
    IReadOnlyCollection<LocalFolderScope>? FolderScopes = null,
    IReadOnlyCollection<LocalFolderScope>? ExcludedFolderScopes = null,
    int Limit = 20);

public sealed record FolderDomainSummary(string Domain, long MessageCount);

public enum LocalSearchSort
{
    NewestFirst, OldestFirst, Relevance, FromAscending, FromDescending,
    SubjectAscending, SubjectDescending, ReadAscending, ReadDescending, AttachmentsFirst, AttachmentsLast
    , ToAscending, ToDescending, DirectionAscending, DirectionDescending
    , NotesAscending, NotesDescending
}

public static class LocalMailConstants
{
    /// <summary>Empirical UI safety cap. Search still counts every match in SQLite.</summary>
    public const int MaxRenderedMessages = 2000;
}

public sealed record LocalSearchResult(IReadOnlyList<MailMessageSummary> Messages, long TotalMatches);

/// <summary>A bounded page that does not require counting every matching message.</summary>
public sealed record LocalSearchPage(IReadOnlyList<MailMessageSummary> Messages, bool HasMore);

public sealed record AdvancedSearchCriterion(string Field, string Operator, string Value, string Join = "AND");
public sealed record AdvancedSearchQuery(IReadOnlyList<AdvancedSearchCriterion> Criteria,
    Guid? AccountId = null, string? FolderName = null, int Limit = LocalMailConstants.MaxRenderedMessages,
    int Offset = 0, LocalSearchSort Sort = LocalSearchSort.NewestFirst, bool IncludeDescendants = false,
    IReadOnlyCollection<Guid>? AccountIds = null,
    IReadOnlyCollection<LocalFolderScope>? FolderScopes = null,
    IReadOnlyCollection<LocalFolderScope>? ExcludedFolderScopes = null);
