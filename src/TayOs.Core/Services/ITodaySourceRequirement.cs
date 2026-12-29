namespace TayOs.Services;

/// <summary>One module's test for whether an owner has a source that can supply Today content.</summary>
public interface ITodaySourceRequirement
{
    /// <summary>Whether this source also makes Newspaper available.</summary>
    bool SuppliesNewspaper => true;

    /// <summary>Reads source configuration or bound capabilities without fetching content from a provider.</summary>
    Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct);
}
