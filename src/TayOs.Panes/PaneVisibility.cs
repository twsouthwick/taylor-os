using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Components.Panes;

public sealed class UserFeatureRequirement
{
    private readonly Func<ITayOsUser, IPaneFailures, ILogger, CancellationToken, Task<bool?>> _read;

    private UserFeatureRequirement(Func<ITayOsUser, IPaneFailures, ILogger, CancellationToken, Task<bool?>> read) => _read = read;

    public static UserFeatureRequirement Never { get; } = new((_, _, _, _) => Task.FromResult<bool?>(false));

    public static UserFeatureRequirement Any<T>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where T : class => Create(refresh, user => user.Features.Get<T>() is not null || user.Features.GetAll<T>().Any());

    public static UserFeatureRequirement Any<THost, TFeature>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where THost : class, IFeatureHost where TFeature : class =>
        Create(refresh, user => user.Features.Get<THost>()?.Features.Get<TFeature>() is not null
            || user.Features.GetAll<THost>().Any(host => host.Features.Get<TFeature>() is not null));

    /// <summary>True if any read confirms a match, unknown if none match and at least one could not be read.</summary>
    public static UserFeatureRequirement Any(IEnumerable<Func<ITayOsUser, CancellationToken, Task<bool>>> reads)
    {
        var requirements = reads.Select(read => new UserFeatureRequirement(async (user, _, _, ct) => await read(user, ct))).ToArray();
        return new(async (user, failures, logger, ct) =>
        {
            bool? result = false;
            foreach (var requirement in requirements)
            {
                var read = await requirement.ReadAsync(user, failures, logger, ct);
                if (read is true)
                    return true;
                if (read is null)
                    result = null;
            }
            return result;
        });
    }

    /// <summary>True if either confirms a match, unknown if neither does and either could not be read.</summary>
    public UserFeatureRequirement Or(UserFeatureRequirement other) =>
        new(async (user, failures, logger, ct) =>
        {
            var result = await ReadAsync(user, failures, logger, ct);
            return result is true ? true : result | await other.ReadAsync(user, failures, logger, ct);
        });

    /// <summary>True if both confirm a match, unknown if neither rules it out and either could not be read.</summary>
    public UserFeatureRequirement And(UserFeatureRequirement other) =>
        new(async (user, failures, logger, ct) =>
        {
            var result = await ReadAsync(user, failures, logger, ct);
            return result is false ? false : result & await other.ReadAsync(user, failures, logger, ct);
        });

    public async Task<bool?> ReadAsync(ITayOsUser user, IPaneFailures failures, ILogger logger, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            return await _read(user, failures, logger, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            && (exception is InvalidOperationException || failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception)))
        {
            logger.LogWarning("Could not read a dashboard user feature requirement ({FailureType}).", exception.GetType().Name);
            return null;
        }
    }

    private static UserFeatureRequirement Create(Func<ITayOsUser, CancellationToken, Task>? refresh, Func<ITayOsUser, bool> matches) =>
        new(async (user, _, _, ct) =>
        {
            if (refresh is not null)
                await refresh(user, ct);
            return matches(user);
        });
}

public sealed record PaneVisibility(UserFeatureRequirement? Requirement)
{
    public static PaneVisibility Always { get; } = new((UserFeatureRequirement?)null);

    /// <summary>Hides the pane once the requirement holds. A read that fails keeps the last known state.</summary>
    public bool HiddenWhenMet { get; private init; }

    public static PaneVisibility UntilUserHas(UserFeatureRequirement requirement) => new(requirement) { HiddenWhenMet = true };

    public static PaneVisibility WhenUserHas<T>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where T : class => new(UserFeatureRequirement.Any<T>(refresh));

    public static PaneVisibility WhenUserHas<THost, TFeature>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where THost : class, IFeatureHost where TFeature : class => new(UserFeatureRequirement.Any<THost, TFeature>(refresh));
}
