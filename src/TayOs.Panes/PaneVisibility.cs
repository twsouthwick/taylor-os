using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Components.Panes;

public sealed class UserFeatureRequirement
{
    private readonly Func<ITayOsUser, CancellationToken, Task<bool>> _read;

    private UserFeatureRequirement(Func<ITayOsUser, CancellationToken, Task<bool>> read) => _read = read;

    public static UserFeatureRequirement Never { get; } = new((_, _) => Task.FromResult(false));

    public static UserFeatureRequirement Any<T>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where T : class => Create(refresh, user => user.Features.Get<T>() is not null || user.Features.GetAll<T>().Any());

    public static UserFeatureRequirement Any<THost, TFeature>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where THost : class, IFeatureHost where TFeature : class =>
        Create(refresh, user => user.Features.Get<THost>()?.Features.Get<TFeature>() is not null
            || user.Features.GetAll<THost>().Any(host => host.Features.Get<TFeature>() is not null));

    public UserFeatureRequirement Or(UserFeatureRequirement other) =>
        new(async (user, ct) => await _read(user, ct) || await other._read(user, ct));

    public async Task<bool?> ReadAsync(ITayOsUser user, IPaneFailures failures, ILogger logger, CancellationToken ct)
    {
        try
        {
            return await _read(user, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            && (exception is InvalidOperationException || failures.IsTransient(exception) || failures.IsSavedDataUnavailable(exception)))
        {
            logger.LogWarning("Could not read a dashboard user feature requirement ({FailureType}).", exception.GetType().Name);
            return null;
        }
    }

    private static UserFeatureRequirement Create(Func<ITayOsUser, CancellationToken, Task>? refresh, Func<ITayOsUser, bool> matches) =>
        new(async (user, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (refresh is not null)
                await refresh(user, ct);
            return matches(user);
        });
}

public sealed record PaneVisibility(UserFeatureRequirement? Requirement)
{
    public static PaneVisibility Always { get; } = new((UserFeatureRequirement?)null);

    public static PaneVisibility WhenUserHas<T>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where T : class => new(UserFeatureRequirement.Any<T>(refresh));

    public static PaneVisibility WhenUserHas<THost, TFeature>(Func<ITayOsUser, CancellationToken, Task>? refresh = null)
        where THost : class, IFeatureHost where TFeature : class => new(UserFeatureRequirement.Any<THost, TFeature>(refresh));
}
