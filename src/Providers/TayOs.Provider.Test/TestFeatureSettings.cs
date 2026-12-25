using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Provider.Test;

internal sealed record TestFeature(string Id, string DisplayName)
{
    internal static TestFeature Tasks { get; } = new("tasks", "Sample Tasks");
    internal static TestFeature News { get; } = new("news", "Sample News");
    internal static IReadOnlyList<TestFeature> All { get; } = [Tasks, News];

    internal async Task<bool> IsEnabledAsync(ITayOsUser user, CancellationToken ct)
    {
        return await user.Providers.IsEnabledAsync(TestAccounts.Provider.Id, ct) && await HasChoiceAsync(user, ct);
    }

    internal async Task<bool> HasChoiceAsync(ITayOsUser user, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.Set<TestFeatureChoice>().AnyAsync(choice => choice.FeatureId == Id, ct);
    }
}

internal sealed class TestFeatureChoice : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string FeatureId { get; init; }
}

internal sealed class TestFeatureModel : IDbModelBuilderPlugin
{
    public string Name => "test_provider";
    public string Schema => Name;

    public void Configure(ModelBuilder modelBuilder)
    {
        var choices = modelBuilder.Entity<TestFeatureChoice>();
        choices.ToTable("feature_choices");
        choices.HasKey(choice => new { choice.OwnerId, choice.FeatureId });
        choices.Property(choice => choice.FeatureId).HasMaxLength(64).AsOrdinal();
        var owner = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);
        choices.HasOne(owner, null).WithMany().HasForeignKey(nameof(TestFeatureChoice.OwnerId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class TestSettingsLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Host.Features.AddKeyed<IIntegrationProviderFeatures>(TestAccounts.Kind.Id,
            new TestFeatureSettings(context.Host, context.Services.GetRequiredService<IOwnerChangePublisher>(),
                context.Services.GetRequiredService<TimeProvider>()));
        return next();
    }
}

internal sealed class TestFeatureSettings(ITayOsUser user, IOwnerChangePublisher changes, TimeProvider clock)
    : IIntegrationProviderFeatures
{
    public async Task<IReadOnlyList<IntegrationFeatureChoice>> ListAsync(CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(TestAccounts.Provider, ct);
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var enabled = await db.Set<TestFeatureChoice>().Select(choice => choice.FeatureId).ToHashSetAsync(ct);
        return [.. TestFeature.All.Select(feature => new IntegrationFeatureChoice(feature.Id, feature.DisplayName, enabled.Contains(feature.Id)))];
    }

    public async Task SetEnabledAsync(string featureId, bool enabled, CancellationToken ct)
    {
        var feature = TestFeature.All.SingleOrDefault(feature => feature.Id == featureId)
            ?? throw new ArgumentException("The sample feature is not registered.", nameof(featureId));
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        await user.Providers.RequireEnabledAsync(TestAccounts.Provider, ct);
        var choice = await db.Set<TestFeatureChoice>().SingleOrDefaultAsync(choice => choice.FeatureId == feature.Id, ct);
        if (enabled == (choice is not null))
            return;

        if (enabled)
        {
            db.Set<TestFeatureChoice>().Add(new TestFeatureChoice { OwnerId = user.Id, FeatureId = feature.Id });
            if (feature == TestFeature.Tasks)
                await TestAccounts.EnsureConnectionAsync(db, user.Id, clock, ct);
        }
        else if (choice is not null)
        {
            db.Set<TestFeatureChoice>().Remove(choice);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(user.Id, IIntegrationProviderFeatures.Changed);
        if (feature == TestFeature.Tasks)
        {
            changes.Publish(user.Id, ChangeTopic.Account(TestAccounts.Alias));
            changes.Publish(user.Id, TaskChangeTopics.Sources(TestAccounts.Alias));
        }
    }
}
