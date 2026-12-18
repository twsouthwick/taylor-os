using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public enum ImportDisposition { New, Duplicate, Rejected }

public sealed record ImportRow(int Entry, string? Url, string? Group, ImportDisposition Disposition, string Reason,
    ValidatedFeed? Feed = null);

public sealed record NewsImportPreview(Guid OwnerId, IReadOnlyList<ImportRow> Rows);

public interface INewsSubscriptionStore
{
    const int MaxOpmlBytes = 1024 * 1024;

    Task<List<NewsSubscriptionView>> ListAsync(Guid owner, CancellationToken ct = default);
    Task<List<NewsDigestEntry>> ReadDigestAsync(Guid owner, CancellationToken ct);
    Task<bool> AddAsync(Guid owner, string url, CancellationToken ct = default);
    Task<NewsImportPreview> PreviewAsync(Guid owner, Stream opml, CancellationToken ct = default);
    Task<int> ConfirmAsync(Guid owner, NewsImportPreview preview, CancellationToken ct = default);
    Task<NewsEditResult> EditAsync(Guid owner, Guid id, uint version, string title, string? group,
        bool paused, CancellationToken ct = default);
    Task<bool> RemoveAsync(Guid owner, Guid id, CancellationToken ct = default);
}

public interface INewsCredentialSettings
{
    Task<List<NewsCredentialView>> ListAsync(Guid owner, CancellationToken ct);
    Task<bool> SaveAsync(Guid owner, Guid? subscription, NewsCredentialUse use, string target,
        NewsCredentialInput input, CancellationToken ct);
    Task<bool> RevokeAsync(Guid owner, Guid subscription, NewsCredentialUse use, CancellationToken ct);
    Task<bool> SetConsentAsync(Guid owner, Guid subscription, string origin, bool allow, CancellationToken ct);
}
