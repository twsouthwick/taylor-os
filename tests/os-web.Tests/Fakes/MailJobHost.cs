using Xunit;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;

namespace TayOs.Tests.Fakes;

/// <summary>
/// The mail module's job registrations from <c>AddMail()</c>, with the host's Copilot chat client and whatever public
/// fakes a test registers first. A registered <see cref="IMailContentSource"/> or <see cref="IMailClassificationStore"/>
/// instance replaces that read API on the user the jobs run as. No database is configured, so only jobs whose inputs the
/// fakes provide can run.
/// </summary>
internal static class MailJobHost
{
    public static ServiceProvider Create(Action<IServiceCollection> configure)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddLogging();
        configure(builder.Services);
        var content = Instance<IMailContentSource>(builder.Services);
        var classifications = Instance<IMailClassificationStore>(builder.Services);
        builder.Services.AddSingleton(new UserMailOverrides
        {
            Content = content is null ? null : _ => content,
            Classifications = classifications is null ? null : _ => classifications
        });
        builder.Services.TryAddSingleton(TimeProvider.System);
        UserMailOverrides.Register(builder.TayOs.AddMail().AllowFakeProviders());
        builder.Services.AddJobTestUser();
        builder.Services.AddTaylorOsExecutionScopes();
        return builder.Services.BuildServiceProvider();
    }

    /// <summary>The module's jobs for <paramref name="owner"/>, answered by <paramref name="agent"/>.</summary>
    public static ServiceProvider ForAgent(Guid owner, Microsoft.Agents.AI.AIAgent agent, IMailContentSource mail,
        IMailClassificationStore? classifications = null) => Create(services => services
        .AddSingleton<IAgentFactory>(new FakeAgentFactory(agent))
        .AddSingleton(mail)
        .AddSingleton(classifications ?? new RecordingClassifications())
        .AddSingleton<ICurrentUser>(new TayOs.Tests.Infrastructure.TestCurrentUser(owner))
        .AddSingleton(Microsoft.Extensions.Options.Options.Create(new CopilotOptions())));

    public static JobContext Execution(Guid owner, JobKind kind, string? alias = "personal", ITayOsUser? user = null) =>
        TestUsers.Execution(new JobSnapshot
        {
            Id = Guid.NewGuid(), OwnerId = owner, Kind = kind,
            ConnectionAlias = alias
        }, leases: null!, user: user);

    public static async Task<JobOutcome> RunJobAsync(this IServiceProvider services, JobKind kind, DashboardJobPayload payload,
        JobContext execution, CancellationToken ct)
    {
        var registration = Assert.Single(services.GetServices<JobRegistration>(), registration => registration.Kind == kind);
        // As the worker does, the handler runs in the scope of the job owner's opened user.
        await using var user = await services.GetRequiredService<TayOsUsers>()
            .OpenAsync(TestUsers.Identity(execution.User.Id), ct);
        var scope = Assert.IsAssignableFrom<IServiceScope>(user);
        if (execution.User.Features.Get<IUserMail>() is null)
            await execution.User.AddLinkedFeaturesAsync(scope.ServiceProvider, ct);
        var chat = ActivatorUtilities.CreateInstance<CopilotChatClient>(scope.ServiceProvider, execution.User);
        await using var chatLifetime = chat.Lifetime;
        execution.User.Features.Set<IChatClient>(chat);
        return await registration.RunAsync(scope.ServiceProvider, JsonSerializer.Serialize(payload), execution, ct);
    }

    /// <summary>Runs one job kind, as a handler would be called.</summary>
    public sealed class Job(IServiceProvider services, JobKind kind)
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext execution, CancellationToken ct) =>
            services.RunJobAsync(kind, payload, execution, ct);
    }

    private static T? Instance<T>(IServiceCollection services) where T : class =>
        services.LastOrDefault(service => service.ServiceType == typeof(T))?.ImplementationInstance as T;

    /// <summary>Keeps every saved classification batch, in order.</summary>
    public sealed class RecordingClassifications : IMailClassificationStore
    {
        public List<(string? Alias, IReadOnlyList<MailClassification> Results)> Saves { get; } = [];

        public Task SaveAsync(string? connectionAlias, IReadOnlyList<MailClassification> classifications, CancellationToken ct)
        {
            Saves.Add((connectionAlias, classifications));
            return Task.CompletedTask;
        }
    }
}
