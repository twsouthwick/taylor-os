using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Feeds;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Provider.Test;

internal sealed class TestNewsSources : IFeatureProvider<IUserFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        if (user.Features.Get<IUserFeedRefresh>() is { } refresh)
        {
            context.Watch(IUserProviders.Changed);
            context.Watch(IIntegrationProviderFeatures.Changed);
            var entries = new Entries(user, context.Services, refresh);
            await entries.RefreshSampleAsync(ct);
            user.Features.Set<IUserFeedRefresh>(entries);
        }
        await next();
    }

    private sealed class Entries(ITayOsUser user, IServiceProvider services, IUserFeedRefresh inner) : IUserFeedRefresh
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Guid _id = new(SHA256.HashData(Encoding.UTF8.GetBytes($"test-provider/news/{user.Id:N}")).AsSpan(0, 16));

        public async Task RefreshAsync(CancellationToken ct)
        {
            await inner.RefreshAsync(ct);
            await RefreshSampleAsync(ct);
        }

        internal async Task RefreshSampleAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (!await TestFeature.News.IsEnabledAsync(user, ct))
                {
                    await user.Features.RemoveFeedAsync(_id);
                    return;
                }
                if (user.Feed(_id) is TestNewsSource)
                    return;

                var source = new TestNewsSource(_id, services.GetRequiredService<FeatureHostLifetime>().CreateFeatures());
                await services.GetRequiredService<IFeatureChain<IFeedFeatureContext>>()
                    .AddFeaturesAsync(new TestNewsContext(source, services, user), ct);
                user.Features.AddFeed(source);
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}

internal sealed record TestNewsSource(Guid Id, IFeatureCollection Features) : IFeedSource
{
    public FeedSourceKind Kind { get; } = new("local-feed", "Local feed");
    public Uri Url { get; } = new("local-feed:test-provider/news");
    public string Title => "Sample News (Test provider)";
    public IChangeToken ChangeToken => NullChangeToken.Singleton;
}

internal sealed record TestNewsContext(IFeedSource Host, IServiceProvider Services, ITayOsUser User) : IFeedFeatureContext
{
    public Guid OwnerId => User.Id;
    public Guid CredentialRevision => Guid.Empty;
    public bool CredentialRequired => false;
    public IFeedCredential? Credential => null;

    public Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct) =>
        throw new InvalidOperationException("The sample News source has no HTTP transport.");
}

internal sealed class TestNewsLink : IFeatureProvider<IFeedFeatureContext>
{
    public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context is TestNewsContext && context.Host is TestNewsSource source)
            source.Features.Set<IFeedEntriesFeature>(new TestNews(context.User, source));
        return next();
    }

    private sealed class TestNews(ITayOsUser user, TestNewsSource source) : IFeedEntriesFeature
    {
        public IntegrationProvider Provider => TestAccounts.Provider;

        public async Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(CancellationToken ct)
        {
            await user.Providers.RequireEnabledAsync(Provider, ct);
            if (!await TestFeature.News.HasChoiceAsync(user, ct))
                throw new FeedInputException("Sample News is disabled in Development samples under Settings → Connections.");

            return new(source.Url,
            [
                new("sample-library", "Sample: Library opens a rooftop reading room", null,
                    "A fictional library adds a quiet outdoor space with shade and seating.", new(2026, 6, 16, 12, 0, 0, TimeSpan.Zero)),
                new("sample-bus", "Sample: Weekend bus loop begins", null,
                    "A fictional transit agency is testing a route linking the park and the market.", new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)),
                new("sample-garden", "Sample: Community garden swaps seeds", null,
                    "Fictional neighborhood gardeners share seeds for the next growing season.", new(2026, 6, 14, 12, 0, 0, TimeSpan.Zero))
            ], new(source.Title, null), null);
        }
    }
}
