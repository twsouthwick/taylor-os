using Microsoft.EntityFrameworkCore;
using TayOs.Services;

namespace TayOs.Data;

internal sealed class ProviderOptIn : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string ProviderId { get; init; }
    public bool Enabled { get; set; } = true;
}

internal sealed class UserProviders(ITayOsUser user, IReadOnlyDictionary<string, IntegrationProvider> registered,
    IOwnerChangePublisher changes, IReadOnlySet<string>? unconfigured = null) : IUserProviders
{
    private bool IsConfigured(string providerId) => unconfigured?.Contains(providerId) != true;

    public async Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        var choices = await db.ProviderOptIns.ToDictionaryAsync(choice => choice.ProviderId, choice => choice.Enabled, ct);
        return [.. registered.Values.OrderBy(provider => provider.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(provider => new IntegrationProviderChoice(provider,
                IsConfigured(provider.Id) && (!provider.RequiresSetup || choices.GetValueOrDefault(provider.Id)))
                { Configured = IsConfigured(provider.Id), PreviouslyEnabled = choices.ContainsKey(provider.Id) })];
    }

    public async Task<bool> IsEnabledAsync(string providerId, CancellationToken ct)
    {
        if (!registered.TryGetValue(providerId, out var provider) || !IsConfigured(providerId))
            return false;
        if (!provider.RequiresSetup)
            return true;

        await using var db = await user.Data.CreatePlatformDbContextAsync(ct);
        return await db.ProviderOptIns.AnyAsync(choice => choice.ProviderId == providerId && choice.Enabled, ct);
    }

    public async Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct)
    {
        if (!registered.TryGetValue(providerId, out var provider))
            throw new ArgumentException("The integration provider is not registered.", nameof(providerId));
        // Other providers are set up by configuring their accounts, sources or places, so there's no choice to save.
        if (!provider.RequiresSetup)
            return;

        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var choice = await db.ProviderOptIns.SingleOrDefaultAsync(choice => choice.ProviderId == providerId, ct);
        if (enabled == (choice?.Enabled ?? false))
            return;

        if (choice is null)
            db.ProviderOptIns.Add(new ProviderOptIn { OwnerId = user.Id, ProviderId = providerId });
        else
            choice.Enabled = enabled;

        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(user.Id, IUserProviders.Changed);
    }
}
