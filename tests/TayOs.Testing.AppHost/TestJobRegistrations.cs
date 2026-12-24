using Microsoft.Extensions.DependencyInjection;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// The admission rules the host registers for the well-known job kinds, for tests that construct the queue directly.
/// <c>JobRegistrationTests</c> checks that the host registers the same lanes, coalescing and keys.
/// </summary>
internal static class TestJobRegistrations
{
    public static IReadOnlyList<JobRegistration> Platform { get; } =
    [
        Rule(MailJobKinds.SyncInbox) with { Coalescing = JobCoalescing.SameKindAndConnection },
        Rule(JobKind.AnalyzeDashboard) with { Connection = JobConnection.Optional },
        Rule(MailJobKinds.TriageInbox) with { Coalescing = JobCoalescing.SameKindAndConnection, RecordCopilotSessions = false },
        Rule(CalendarJobKinds.SyncCalendar) with { Coalescing = JobCoalescing.SameKindAndConnection },
        Rule(MailJobKinds.DigestMessages) with { Lane = ":messages", Coalescing = JobCoalescing.SameKind, Connection = JobConnection.None },
        Rule(NewsJobKinds.DigestNews) with
        {
            Lane = ":news", Coalescing = JobCoalescing.SameKind, Connection = JobConnection.None,
            ConnectionNotUsedMessage = "The News digest does not use a mailbox connection."
        },
        Rule(TodayPaperJobKinds.CurateTodayPaper) with
        {
            Lane = ":today-paper", Coalescing = JobCoalescing.SameKind, Connection = JobConnection.None
        },
        Rule(NewsJobKinds.RefreshNews) with
        {
            Lane = ":news", Coalescing = JobCoalescing.SameKindOrFinishedSinceDue, Connection = JobConnection.None,
            Labels = new(NewsRefreshRequest.Source, NewsRefreshRequest.Title),
            ConnectionNotUsedMessage = "News refresh does not use a mailbox connection."
        },
        Rule(TayOs.Weather.WeatherJobKinds.RefreshWeather) with
        {
            Lane = ":weather", Coalescing = JobCoalescing.SameKind, Connection = JobConnection.None,
            Labels = new(TayOs.Weather.WeatherRefreshRequest.Source, TayOs.Weather.WeatherRefreshRequest.Title),
            RecordCopilotSessions = false,
            ConnectionNotUsedMessage = "Weather refresh does not use a connected account."
        },
        Rule(MailJobKinds.ApplyCleanupPlan) with
        {
            IdempotencyKey = request => request.PreviewJobId is { } preview ? $"confirm:{preview:N}" : null
        },
    ];

    /// <summary>Adds the admission rules of the kinds <paramref name="services"/> doesn't register yet.</summary>
    public static IServiceCollection AddPlatformJobRules(this IServiceCollection services)
    {
        foreach (var rule in Platform.Where(rule => !services.Any(service =>
                     service.ImplementationInstance is JobRegistration registered && registered.Kind == rule.Kind)))
        {
            services.AddSingleton(rule);
        }
        return services;
    }

    /// <summary>A registration for admission only. The worker can't run it.</summary>
    public static JobRegistration Rule(JobKind kind) =>
        JobRegistration.For<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(kind);
}
