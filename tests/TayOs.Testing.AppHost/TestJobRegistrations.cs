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
        Rule(MailJobKinds.TriageInbox) with { Coalescing = JobCoalescing.SameKindAndConnection },
        Rule(CalendarJobKinds.SyncCalendar) with { Coalescing = JobCoalescing.SameKindAndConnection },
        Rule(MailJobKinds.DigestMessages) with { Lane = ":messages", Coalescing = JobCoalescing.SameKind, Connection = JobConnection.None },
        Rule(NewsJobKinds.DigestNews) with { Lane = ":news", Coalescing = JobCoalescing.SameKind, Connection = JobConnection.None },
        Rule(NewsJobKinds.RefreshNews) with { Lane = ":news", Coalescing = JobCoalescing.SameKindOrFinishedSinceDue, Connection = JobConnection.None },
        Rule(MailJobKinds.ApplyCleanupPlan) with
        {
            IdempotencyKey = request => request.PreviewJobId is { } preview ? JobAdmission.CleanupConfirmKey(preview) : null
        },
        Rule(CalendarJobKinds.ApplyCalendarChanges) with
        {
            IdempotencyKey = request => request.PreviewJobId is { } preview ? JobAdmission.CalendarConfirmKey(preview) : null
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
