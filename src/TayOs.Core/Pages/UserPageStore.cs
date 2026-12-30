using TayOs.Services;

namespace TayOs.Pages;

/// <summary>One saved custom page, without its layout.</summary>
public sealed record SavedPage(string Id, string Title, string IconId, string LayoutStyleId, int Order, bool IsHidden,
    string? TemplateId);

/// <summary>A saved custom page with its saved layout JSON, or null when it has none.</summary>
public sealed record SavedPageEntry(SavedPage Page, string? Layout);

/// <summary>Reads one user's saved pages and layouts, within a store read or write.</summary>
public interface IUserPageReader
{
    /// <summary>Whether the starter templates were already copied in for the user.</summary>
    Task<bool> IsSeededAsync(CancellationToken ct);

    /// <summary>The user's pages with their saved layouts, ordered by <see cref="SavedPage.Order"/> and then ID.</summary>
    Task<IReadOnlyList<SavedPageEntry>> ListAsync(CancellationToken ct);

    /// <summary>One page with its saved layout, or null when the user has no page with that ID.</summary>
    Task<SavedPageEntry?> FindAsync(string pageId, CancellationToken ct);

    /// <summary>The saved layout JSON for any page ID, custom or not, or null when none is saved.</summary>
    Task<string?> ReadLayoutAsync(string pageId, CancellationToken ct);
}

/// <summary>
/// Changes one user's saved pages and layouts within <see cref="IUserPageStore.WriteAsync{T}"/>. Changes are saved together
/// when the write returns; reads see the state from before them.
/// </summary>
public interface IUserPageWriter : IUserPageReader
{
    /// <summary>Adds the page, or replaces the saved page with the same ID.</summary>
    void SavePage(SavedPage page);

    /// <summary>Removes the page. Its saved layout stays unless <see cref="DeleteLayout"/> is also called.</summary>
    void DeletePage(string pageId);

    /// <summary>Saves the layout JSON for a page ID, replacing any saved layout.</summary>
    void SaveLayout(string pageId, string layout);

    /// <summary>Removes the page ID's saved layout, if any.</summary>
    void DeleteLayout(string pageId);

    /// <summary>Records that the starter templates were copied in for the user.</summary>
    void MarkSeeded();
}

/// <summary>The saved custom pages and page layouts of the user each call names.</summary>
public interface IUserPageStore
{
    /// <summary>Runs <paramref name="read"/> over the user's saved pages and layouts.</summary>
    Task<T> ReadAsync<T>(ITayOsUser user, Func<IUserPageReader, CancellationToken, Task<T>> read, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="change"/> under the owner lock, then saves and commits its changes before returning. An
    /// exception from <paramref name="change"/> saves nothing.
    /// </summary>
    Task<T> WriteAsync<T>(ITayOsUser user, Func<IUserPageWriter, CancellationToken, Task<T>> change, CancellationToken ct);
}
