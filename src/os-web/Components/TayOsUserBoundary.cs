using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components;

/// <summary>
/// Hands its content the signed-in owner's <see cref="ITayOsUser"/>, cascaded with <c>IsFixed</c>. Static and prerendered
/// renders use the user the request opened. An interactive circuit opens its own user behind a loading state and disposes
/// it when the circuit ends; a circuit that continues a prerender opens it before its first render, so the prerendered
/// page stays in place instead of flashing the loading state.
/// </summary>
public sealed class TayOsUserBoundary : ComponentBase, IAsyncDisposable
{
    internal const string PrerenderedKey = "TayOsUserBoundary.Prerendered";

    private readonly CancellationTokenSource _lifetime = new();
    private PersistingComponentStateSubscription? _persisting;
    private IOpenTayOsUser? _owned;
    private ITayOsUser? _user;
    private bool _started;
    private bool _ready;
    private bool _disposed;

    [Parameter]
    public RenderFragment? ChildContent { get; set; }

    /// <summary>Shown while the circuit opens its user. Defaults to a status message.</summary>
    [Parameter]
    public RenderFragment? Loading { get; set; }

    [CascadingParameter]
    private HttpContext? HttpContext { get; set; }

    [CascadingParameter]
    private Task<AuthenticationState>? AuthenticationState { get; set; }

    [Inject]
    private TayOsUsers Users { get; set; } = default!;

    [Inject]
    private PersistentComponentState State { get; set; } = default!;

    [Inject]
    private IServiceProvider Services { get; set; } = default!;

    public override async Task SetParametersAsync(ParameterView parameters)
    {
        parameters.SetParameterProperties(this);
        if (!_started)
        {
            _started = true;
            if (HttpContext is not null)
            {
                // The request owns its user and disposes it after the response.
                _user = HttpContext.Features.Get<ITayOsUser>();
                _ready = true;
                _persisting = State.RegisterOnPersisting(() =>
                {
                    State.PersistAsJson(PrerenderedKey, true);
                    return Task.CompletedTask;
                }, RenderMode.InteractiveServer);
            }
            else if (State.TryTakeFromJson<bool>(PrerenderedKey, out var prerendered) && prerendered)
            {
                // Rendering nothing until the user opens keeps the prerendered markup on screen.
                await OpenAsync();
            }
        }

        await base.SetParametersAsync(ParameterView.Empty);
    }

    protected override Task OnInitializedAsync() => _ready ? Task.CompletedTask : OpenAsync();

    private async Task OpenAsync()
    {
        try
        {
            var owner = AuthenticationState is null ? null : OwnerIdentity.GetTayOsUser((await AuthenticationState).User);
            if (owner is not null)
            {
                var user = await Users.OpenAsync(owner, _lifetime.Token);
                if (_disposed)
                {
                    await user.DisposeAsync();
                    return;
                }

                _owned = user;
                // Services that still resolve the user from the circuit scope see the same user until they move onto it.
                Services.GetService<TayOsUserHost>()?.Adopt(user);
                _user = user;
            }

            _ready = true;
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        if (!_ready)
        {
            if (Loading is not null)
            {
                builder.AddContent(0, Loading);
            }
            else
            {
                builder.OpenElement(1, "p");
                builder.AddAttribute(2, "role", "status");
                builder.AddAttribute(3, "class", "user-loading");
                builder.AddContent(4, "Opening your dashboard…");
                builder.CloseElement();
            }
        }
        else if (_user is null)
        {
            builder.AddContent(5, ChildContent);
        }
        else
        {
            builder.OpenComponent<CascadingValue<ITayOsUser>>(6);
            builder.AddComponentParameter(7, nameof(CascadingValue<ITayOsUser>.Value), _user);
            builder.AddComponentParameter(8, nameof(CascadingValue<ITayOsUser>.IsFixed), true);
            builder.AddComponentParameter(9, nameof(CascadingValue<ITayOsUser>.ChildContent), ChildContent);
            builder.CloseComponent();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _persisting?.Dispose();
        await _lifetime.CancelAsync();
        if (_owned is not null)
        {
            await _owned.DisposeAsync();
        }
    }
}
