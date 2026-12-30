using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Provider.Google;
using TayOs.Plugins;
using TayOs.Provider.Microsoft;
using TayOs.Services;
using TayOs.Testing.Fakes;

namespace TayOs.Tests.Infrastructure;

internal static class TestAccountProviders
{
    internal static readonly AccountAccessDefinition MailRead = new(MailAccountAccess.ReadId, "Read mail", "Read messages.")
        { WriteId = MailAccountAccess.WriteId, GroupLabel = "Mail" };
    internal static readonly AccountAccessDefinition MailWrite = new(MailAccountAccess.WriteId, "Move mail", "Read and move messages.")
        { ChoiceLabel = "Read and move", SummaryLabel = "read and move" };
    internal static readonly AccountAccessDefinition CalendarRead = new(CalendarAccountAccess.ReadId, "Read calendar", "See events.")
        { WriteId = CalendarAccountAccess.WriteId, GroupLabel = "Calendar" };
    internal static readonly AccountAccessDefinition CalendarWrite = new(CalendarAccountAccess.WriteId, "Change calendar", "Change events.")
        { ChoiceLabel = "Read and change", SummaryLabel = "read and change" };
    internal static readonly AccountAccessDefinition[] Areas =
    [
        MailRead, MailWrite, CalendarRead, CalendarWrite,
        new(TasksAccountAccess.ReadId, "Read tasks", "See tasks.")
            { WriteId = TasksAccountAccess.WriteId, GroupLabel = "Tasks", SelectedByDefault = false },
        new(TasksAccountAccess.WriteId, "Change tasks", "Change tasks.")
            { ChoiceLabel = "Read and change", SummaryLabel = "read and change", SelectedByDefault = false }
    ];

    public const string GoogleCalendarClient = "GoogleCalendarProvider";
    public const string GraphCalendarClient = "GraphCalendarProvider";
    public const string GraphCalendarWriteClient = "GraphCalendarChanges";

    public static void RegisterTestAccountProviders(this IHostApplicationBuilder builder) =>
        builder.TayOs.AddMicrosoft().AddGoogle();

    internal static ITayOsBuilder AddTestAccessAreas(this ITayOsBuilder builder)
    {
        foreach (var area in Areas)
            builder.AddAccountAccessArea(area);
        return builder;
    }

    /// <summary>
    /// Replaces the host configuration with <paramref name="settings"/> so tests don't see the process environment.
    /// Call it before anything else writes configuration.
    /// </summary>
    public static TBuilder UseSettings<TBuilder>(this TBuilder builder, IEnumerable<KeyValuePair<string, string?>> settings)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        return builder;
    }

    /// <summary>The Outlook provider kind, as its public registration supplies it.</summary>
    public static AccountProviderKind GraphKind => Settings().Kind(ConnectedAccountProviders.Graph)!;

    public static ConnectedAccountSettings Settings(Func<string, string?>? read = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.RegisterTestAccountProviders();
        return new ConnectedAccountSettings(builder.TayOs.AccountProviders, read ?? (_ => null));
    }

    /// <summary>
    /// Replaces the real Google and Microsoft provider links with one that runs the fake provider keyed for each account's
    /// provider, so a test can swap a fake in for a real provider and still use its stored rows.
    /// </summary>
    public static ITayOsBuilder UseFakeAccountLinks(this ITayOsBuilder tayOs, bool optIn = true)
    {
        var services = tayOs.Builder.Services;
        foreach (var descriptor in services.Where(IsRealProviderLink).ToArray())
        {
            services.Remove(descriptor);
        }
        if (optIn)
            tayOs.AllowFakeProviders();
        return tayOs.AddFeatureProvider<IAccountFeatureContext, FakeAccountLink>();
    }

    /// <summary>
    /// A row of the real provider's own type for <paramref name="provider"/>, saved through its public registration, or
    /// null for a provider that isn't Google or Microsoft.
    /// </summary>
    public static ProviderAccountRow? Row(string provider, string providerAccountId)
    {
        Action<ITayOsBuilder>? register = provider switch
        {
            ConnectedAccountProviders.Google => tayOs => tayOs.AddGoogle(),
            ConnectedAccountProviders.Graph => tayOs => tayOs.AddMicrosoft(),
            _ => null,
        };
        return register is null
            ? null
            : (ProviderAccountRow)ProviderAccountTestHost.DelegatedRow(register, provider, providerAccountId);
    }

    // A real provider link's registration is an instance whose type names the context and the link it runs.
    private static bool IsRealProviderLink(ServiceDescriptor descriptor) =>
        !descriptor.IsKeyedService && descriptor.ImplementationInstance?.GetType() is { IsGenericType: true } type
        && type.GetGenericArguments() is [var context, var link] && context == typeof(IAccountFeatureContext)
        && (link.Assembly == typeof(GoogleExtensions).Assembly || link.Assembly == typeof(MicrosoftExtensions).Assembly);

    private sealed class FakeAccountLink : IFeatureProvider<IAccountFeatureContext>
    {
        // A fake's kind can differ from the provider it's keyed for, so look it up by the grant's provider.
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct) =>
            context.Services.GetKeyedService<IAccountProvider>(((AccountFeatureContext)context).Grant.Provider)
                is IFeatureProvider<IAccountFeatureContext> fake
                ? fake.AddFeaturesAsync(context, next, ct)
                : next();
    }

    public static void AddTestGoogle(this IServiceCollection services) => services.AddPlugin(tayOs => tayOs.AddGoogle().AddTestAccessAreas());

    public static void AddTestMicrosoft(this IServiceCollection services) => services.AddPlugin(tayOs => tayOs.AddMicrosoft());

    private static void AddPlugin(this IServiceCollection services, Action<ITayOsBuilder> add)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var existing = builder.Services.Count;
        add(builder.TayOs);
        // Copy only the plugin registrations so collection-only fixtures don't import a second host's services.
        foreach (var descriptor in builder.Services.Skip(existing))
        {
            services.Add(descriptor);
        }
    }
}
