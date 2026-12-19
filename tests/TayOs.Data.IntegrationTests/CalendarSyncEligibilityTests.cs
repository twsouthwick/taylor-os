using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class CalendarSyncEligibilityTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task FirstSyncListsCalendarEnabledAccountsAcrossOwners()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerDatabase(factory);
        var time = new FakeTimeProvider();
        var users = new AppUserStore(factory, time);
        var protection = new EphemeralDataProtectionProvider();
        var signals = new JobSignals();
        var changes = new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        ConnectedAccountStore accounts(Guid owner) => new(contexts.For(owner), TestUsers.User(owner), protection, time, changes);
        var options = Options.Create(new JobRunnerOptions());
        var queue = new PostgresJobQueue(contexts, options, signals,
            new ProtectedCache(protection), changes, time);
        var systemJobs = new PostgresJobSystemStore(factory, options, changes);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        const ConnectedAccountCapabilities calendar = ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar;

        var outlook = await ConnectAsync(alice, ConnectedAccountProviders.Graph, "outlook", calendar);
        var second = await ConnectAsync(alice, ConnectedAccountProviders.Graph, "second-outlook", calendar);
        var google = await ConnectAsync(bob, ConnectedAccountProviders.Google, "google-calendar", calendar);
        await ConnectAsync(bob, ConnectedAccountProviders.Google, "gmail", ConnectedAccountCapabilities.Mail);

        var due = await systemJobs.ListFirstCalendarSyncsAsync(default);
        Assert.Equal(new[] { (alice, outlook), (alice, second), (bob, google) }.Order(),
            due.Select(account => (account.OwnerId, account.Alias)).Order());

        async Task<string> ConnectAsync(Guid owner, string provider, string subject, ConnectedAccountCapabilities capabilities)
        {
            Assert.Equal("connected", await accounts(owner).SaveAsync(provider, null, new(subject, subject),
                new("synthetic-access", "synthetic-refresh", time.GetUtcNow().AddMinutes(20), "synthetic-client"),
                default, capabilities: capabilities));
            return Assert.Single(await accounts(owner).ListAsync(default), account => account.DisplayName == subject).Id;
        }
    }
}
