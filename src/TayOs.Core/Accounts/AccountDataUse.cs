using TayOs.Services;

namespace TayOs.Accounts;

/// <summary>Whether data from an account's sources may reach the model.</summary>
public enum ModelUse
{
    /// <summary>Agents and automatic summaries, such as Today Paper curation, may send it to the model.</summary>
    Allowed,

    /// <summary>Only runs whose owner selected the account as a source may send it to the model, including saved, approved selections.</summary>
    OnlyWhenSelected,

    /// <summary>The account's data is display-only and never reaches the model.</summary>
    Never
}

/// <summary>
/// An account feature that says whether its data may reach the model and how long cached copies may be kept. Providers
/// declare it per provider kind; shared code enforces it. An account without one is <see cref="Unrestricted"/>.
/// </summary>
public sealed record AccountDataUse
{
    public AccountDataUse(ModelUse model, TimeSpan? maxCacheAge = null)
    {
        if (!Enum.IsDefined(model))
            throw new ArgumentOutOfRangeException(nameof(model));
        if (maxCacheAge is { } age && age <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(maxCacheAge), "A maximum cache age must be positive.");
        Model = model;
        MaxCacheAge = maxCacheAge;
    }

    public static AccountDataUse Unrestricted { get; } = new(ModelUse.Allowed);

    public ModelUse Model { get; }

    /// <summary>The longest a cached copy of the account's data may be kept, or null when there is no limit.</summary>
    public TimeSpan? MaxCacheAge { get; }

    /// <summary>Whether an owner-selected source, such as an approved agent run source, may reach the model.</summary>
    public bool AllowsSelectedUse => Model != ModelUse.Never;

    /// <summary>Whether a summary the owner didn't select sources for, such as Today Paper curation, may use it.</summary>
    public bool AllowsAutomaticUse => Model == ModelUse.Allowed;
}

public static class AccountDataUseExtensions
{
    extension(IConnectedAccount account)
    {
        /// <summary>The account's data-use policy, or <see cref="AccountDataUse.Unrestricted"/> when its provider sets none.</summary>
        public AccountDataUse DataUse => account.Features.Get<AccountDataUse>() ?? AccountDataUse.Unrestricted;
    }
}
