using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal sealed class NewsCredentialSettings(NewsCredentialStore store, NewsFetchCancellation fetches) : INewsCredentialSettings
{
    public Task<List<NewsCredentialView>> ListAsync(Guid owner, CancellationToken ct) => store.ListAsync(owner, ct);

    public async Task<bool> SaveAsync(Guid owner, Guid? subscription, NewsCredentialUse use, string target,
        NewsCredentialInput input, CancellationToken ct)
    {
        var uri = PublicHttpFetcher.ParseUrl(target, fromOpml: true);
        if (uri.Scheme != Uri.UriSchemeHttps || target.Contains('#')
            || (use == NewsCredentialUse.Article && (uri.AbsolutePath != "/" || subscription is null)))
        {
            throw new FeedInputException("Enter an HTTPS feed URL without a query or an HTTPS article origin without a path.");
        }
        Validate(input);
        var origin = uri.GetLeftPart(UriPartial.Authority);
        if ((input.Secret.Length >= 8 && Uri.UnescapeDataString(uri.AbsoluteUri).Contains(input.Secret, StringComparison.Ordinal))
            || uri.Segments.Any(segment => Uri.UnescapeDataString(segment.TrimEnd('/')) == input.Secret))
        {
            throw new FeedInputException("Enter the credential separately, not in the URL.");
        }
        if (!await store.SaveAsync(owner, subscription, subscription is null ? uri : null, use,
            origin, input, ct))
        {
            return false;
        }
        if (subscription is Guid id)
        {
            fetches.Cancel(owner, id);
        }
        return true;
    }

    public async Task<bool> RevokeAsync(Guid owner, Guid subscription, NewsCredentialUse use, CancellationToken ct)
    {
        var revoked = await store.RevokeAsync(owner, subscription, use, ct);
        if (revoked)
        {
            fetches.Cancel(owner, subscription);
        }
        return revoked;
    }

    public Task<bool> SetConsentAsync(Guid owner, Guid subscription, string origin, bool allow, CancellationToken ct) =>
        store.SetConsentAsync(owner, subscription, origin, allow, ct);

    private static void Validate(NewsCredentialInput input)
    {
        if (input.Secret.Length is < 1 or > 4096 || input.Secret.Any(char.IsControl))
        {
            throw new FeedInputException("Enter a valid password or token (up to 4,096 characters).");
        }
        if (input.Scheme == NewsCredentialScheme.Basic)
        {
            if (input.Username is not { Length: > 0 and <= 256 } || input.Username.Any(c => c == ':' || char.IsControl(c)))
            {
                throw new FeedInputException("Enter a Basic username without a colon or control characters.");
            }
        }
        else if (input.Scheme != NewsCredentialScheme.Bearer
            || input.Secret.TrimEnd('=') is not { Length: > 0 } token
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~' or '+' or '/')))
        {
            throw new FeedInputException("Enter a valid Bearer token.");
        }
    }
}
