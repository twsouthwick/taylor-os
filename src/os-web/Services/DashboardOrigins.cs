using Microsoft.Extensions.DependencyInjection.Extensions;
namespace TayOs.Services;

/// <summary>
/// Rejects cross-origin browser requests to the Blazor hub. The WebSocket middleware the hub uses
/// accepts every origin, and a same-site sibling origin would still send the Lax session cookie.
/// </summary>
internal sealed class DashboardOrigins
{
    internal const string EnvironmentVariable = "TAYOS_DASHBOARD_ORIGINS";
    private readonly HashSet<string> _configured;

    public DashboardOrigins(string? configured)
    {
        _configured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in (configured ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Normalize(value) is not { } origin || !origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{EnvironmentVariable} must list absolute HTTPS origins such as https://dashboard.example.");
            }

            _configured.Add(origin);
        }
    }

    public static DashboardOrigins FromEnvironment() => new(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public bool IsAllowed(HttpRequest request)
    {
        // Browsers always send Origin on WebSocket handshakes and cross-origin requests; clients
        // that omit it cannot carry another site's ambient cookie.
        if (!request.Headers.TryGetValue("Origin", out var values))
        {
            return true;
        }

        if (values.Count != 1 || Normalize(values.ToString()) is not { } origin)
        {
            return false;
        }

        var own = $"{request.Scheme}://{request.Host.Value}";
        return string.Equals(origin, Normalize(own), StringComparison.OrdinalIgnoreCase) || _configured.Contains(origin);
    }

    internal async Task RejectUntrustedAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.StartsWithSegments("/_blazor") && !IsAllowed(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next(context);
    }

    private static string? Normalize(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")
            || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0
            || uri.PathAndQuery is not ("/" or "") || uri.Fragment.Length > 0)
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }
}

internal static class DashboardOriginsExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the trusted dashboard origins read from the environment.</summary>
        public IServiceCollection AddDashboardOrigins()
        {
            services.TryAddSingleton(DashboardOrigins.FromEnvironment());
            return services;
        }
    }

    extension(IApplicationBuilder app)
    {
        /// <summary>Rejects requests from origins the dashboard doesn't trust.</summary>
        public IApplicationBuilder UseDashboardOrigins() =>
            app.Use(app.ApplicationServices.GetRequiredService<DashboardOrigins>().RejectUntrustedAsync);
    }
}
