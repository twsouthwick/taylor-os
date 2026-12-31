using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Home;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Media;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.Photos;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Services.News;

namespace TayOs.Panes.Tests;

/// <summary>
/// The signed-in user the dashboard's user boundary cascades to panes. Its change feature watches the test's registered
/// <see cref="IOwnerChanges"/>, like an opened user's owner-bound changes.
/// </summary>
internal sealed class TestCurrentUser : ITayOsUser
{
    public TestCurrentUser(Guid ownerId, IServiceProvider services)
        : this(ownerId, new Changes(topic => services.GetService<IOwnerChanges>()?.Watch(topic)))
    {
        this.AddPaneFeatures(services);
    }

    public TestCurrentUser(Guid ownerId, IOwnerChanges changes) : this(ownerId, new Changes(changes.Watch))
    {
    }

    private TestCurrentUser(Guid ownerId, IUserChanges changes)
    {
        Id = ownerId;
        Features.Set(changes);
    }

    public Guid Id { get; set; }
    public IFeatureCollection Features { get; } = new FeatureCollection();
    public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);

    private sealed class Changes(Func<ChangeTopic, IChangeToken?> watch) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => watch(topic) ?? new CancellationChangeToken(CancellationToken.None);
    }
}

internal static class TestCurrentUserExtensions
{
    // The pane fixtures register their doubles before rendering. Only the cascaded user hands them to the pane.
    public static ITayOsUser AddPaneFeatures(this ITayOsUser user, IServiceProvider services)
    {
        Add<IAgentOrchestratorService>();
        Add<IAccountsPaneSource>();
        Add<IAccountFolderTree>();
        Add<ICalendarPaneSource>();
        Add<ITodayPaneInbox>();
        Add<ITasksPaneInputs>();
        Add<IHomePaneInputs>();
        Add<IMediaPaneInputs>();
        Add<IPhotosPaneInputs>();
        Add<TayOs.Images.IAccountImageLinks>();
        Add<IMailboxSelection>();
        Add<IMailPaneInbox>();
        Add<IMailPaneCleanup>();
        Add<IInboxBriefingInputs>();
        Add<IMessagesPaneSource>();
        Add<IMessagesPaneDigest>();
        Add<INewsDigestRuns>();
        Add<IWeatherPaneInputs>();
        Add<IWeatherSettingsInputs>();
        Add<IUserProviders>();
        Add<IUserDisplayPreferences>();
        Add<ITrafficSettingsInputs>();
        Add<ITrafficPaneInputs>();
        Add<ISkiSettingsInputs>();
        Add<ISkiPaneInputs>();
        Add<ICopilotSessionsPaneSource>();
        Add<ICardImageStore>();
        Add<IUserPages>();
        user.Features.Set(services.GetService<IUserPageLayouts>() ?? new DefaultPageLayouts());
        if (services.GetService<INewsSubscriptionStore>() is { } subscriptions)
        {
            var news = Substitute.For<IUserNews>();
            news.Subscriptions.Returns(subscriptions);
            news.CredentialSettings.Returns(services.GetRequiredService<INewsCredentialSettings>());
            news.Publishers.Returns(services.GetRequiredService<INewsPublisherSettings>());
            news.SourceHelpers.Returns(services.GetService<INewsSourceHelpers>()!);
            news.GroupedDigest.Returns(services.GetRequiredService<INewsGroupedDigestReader>());
            news.Preferences.Returns(services.GetRequiredService<INewsPreferenceSettings>());
            user.Features.Set(news);
        }

        if (services.GetService<IAgentRunHistory>() is { } history)
            user.Features.Set<IUserAgents>(new TestAgents(history, services));
        if (services.GetService<IMailFolderBrowsing>() is not null || services.GetService<IMailFolderSelection>() is not null)
        {
            var mail = Substitute.For<IUserMail>();
            if (services.GetService<IMailFolderBrowsing>() is { } folders)
                mail.Folders.Returns(folders);
            if (services.GetService<IMailFolderSelection>() is { } selection)
                mail.FolderSelection.Returns(selection);
            user.Features.Set<IUserMail>(mail);
        }
        return user;

        void Add<T>() where T : class
        {
            if (services.GetService<T>() is { } feature)
                user.Features.Set(feature);
        }
    }

    private sealed class DefaultPageLayouts : IUserPageLayouts
    {
        public Task<PageLayout?> GetAsync(string pageId, CancellationToken ct) => Task.FromResult<PageLayout?>(null);
        public Task SaveAsync(string pageId, PageLayout layout, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(string pageId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class TestAgents(IAgentRunHistory history, IServiceProvider services) : IUserAgents
    {
        public IAgentRunHistory History => history;
        public IBuiltInAgents BuiltIn => services.GetRequiredService<IBuiltInAgents>();
        public IPrivateAgents PrivateAgents => services.GetRequiredService<IPrivateAgents>();
        public IAgentSchedules Schedules => services.GetRequiredService<IAgentSchedules>();
    }

    public static BunitContext AddCurrentUser(this BunitContext context, Guid ownerId)
    {
        context.Services.AddCascadingValue<ITayOsUser>(services => new TestCurrentUser(ownerId, services));
        return context;
    }

    /// <summary>Cascades the user whose changes the context's registered <see cref="FakeOwnerChanges"/> watches.</summary>
    public static BunitContext AddCurrentUser(this BunitContext context)
    {
        context.Services.AddCascadingValue<ITayOsUser>(services =>
            new TestCurrentUser(((FakeOwnerChanges)services.GetRequiredService<IOwnerChanges>()).Owner, services));
        return context;
    }
}
