using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal sealed class NewsPaneView : PaneView<NewsTab>, IPaneView
{
    public override string Id => "news";
    public override string Title => "News";
    public override string Icon => "▤";

    public static void RegisterServices(IServiceCollection services)
    {
        services.TryAddSingleton<NewsSubscriptionStore>();
        services.TryAddSingleton(_ => new PublicHttpFetcher(new HttpClient(PublicHttpFetcher.CreateHandler())));
        services.TryAddScoped<INewsSubscriptionStore, NewsSubscriptions>();
    }
}
