using QuickMail.Models;

namespace QuickMail.Services;

/// <summary>Authoritative operations for POP3 and local-archive accounts.</summary>
public interface ILocalMailboxStore
{
    Task<bool> ContainsPop3UidAsync(Guid accountId, string uidl, CancellationToken ct = default);
    Task SavePop3MessageAsync(string uidl, MailMessageDetail message, CancellationToken ct = default);
    Task SaveLocalMessageAsync(MailMessageDetail message, CancellationToken ct = default);
    Task<LocalSearchResult> SearchLocalMessagesAsync(LocalSearchQuery query, CancellationToken ct = default);
    Task<LocalSearchPage> SearchLocalMessagesPageAsync(LocalSearchQuery query, CancellationToken ct = default) =>
        throw new NotSupportedException("Uncounted search is not implemented by this store.");
    Task<LocalSearchPage> LoadLocalPageWithoutCountAsync(Guid? accountId, string? folderName,
        int limit, int offset, CancellationToken ct = default,
        IReadOnlyCollection<Guid>? accountIds = null,
        IReadOnlyCollection<LocalFolderScope>? excludedFolderScopes = null) =>
        throw new NotSupportedException("Uncounted local loading is not implemented by this store.");
    Task<IReadOnlyList<FolderDomainSummary>> AnalyzeFolderDomainsAsync(
        FolderDomainAnalysisQuery query, CancellationToken ct = default) =>
        throw new NotSupportedException("Folder analysis is not implemented by this store.");
    Task<LocalSearchResult> SearchLocalMessagesAdvancedAsync(AdvancedSearchQuery query, CancellationToken ct = default) =>
        throw new NotSupportedException("Advanced local search is not implemented by this store.");
    Task<LocalSearchResult> LoadLocalPageAsync(Guid? accountId, string? folderName, int limit, int offset,
        LocalSearchSort sort = LocalSearchSort.NewestFirst, bool includeDescendants = false,
        CancellationToken ct = default, IReadOnlyCollection<Guid>? accountIds = null,
        IReadOnlyCollection<LocalFolderScope>? excludedFolderScopes = null, long? knownTotal = null,
        IReadOnlyCollection<LocalFolderScope>? folderScopes = null) =>
        throw new NotSupportedException("Paged local loading is not implemented by this store.");
    Task MoveLocalMessagesAsync(Guid accountId, string sourceFolder, string destinationFolder,
        IReadOnlyCollection<string> messageIds, CancellationToken ct = default);
    Task DeleteLocalMessagesAsync(Guid accountId, string folderName,
        IReadOnlyCollection<string> messageIds, CancellationToken ct = default);
    Task SnoozeMessagesAsync(IReadOnlyCollection<SnoozedMessageKey> messages,
        DateTimeOffset wakeAtUtc, CancellationToken ct = default) =>
        throw new NotSupportedException("Snooze is not implemented by this store.");
    Task<IReadOnlyList<MailMessageSummary>> LoadSnoozedMessagesAsync(
        IReadOnlyCollection<Guid>? accountIds = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MailMessageSummary>>([]);
    Task<IReadOnlyList<MailMessageSummary>> WakeDueSnoozedMessagesAsync(
        DateTimeOffset nowUtc, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<MailMessageSummary>>([]);
    Task<string?> CancelSnoozeAsync(Guid accountId, string parkedFolder,
        string messageId, CancellationToken ct = default) => Task.FromResult<string?>(null);
}
