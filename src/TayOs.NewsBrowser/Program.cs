using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using TayOs.NewsBrowser;
using TayOs.ServiceDefaults;
using TayOs.Services.News;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();
builder.Services.AddNewsBrowserWorker();
var app = builder.Build();
app.MapDefaultEndpoints();
app.MapNewsBrowserSignIn();
app.Run();

namespace TayOs.NewsBrowser
{
    internal static class NewsBrowserWorker
    {
        internal const string KeyHeader = "X-TaylorOS-Browser-Key";

        internal static IServiceCollection AddNewsBrowserWorker(this IServiceCollection services)
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddOptions<NewsBrowserWorkerOptions>().BindConfiguration("NewsBrowser")
                .Validate(options => options.MaxWindows > 0 && options.WindowLifetime > TimeSpan.Zero
                    && options.MaxConcurrentRequests > 0,
                    "NewsBrowser requires a positive window limit, lifetime and request limit.");
            services.AddHealthChecks().AddCheck<BrowserConfigurationHealthCheck>("browser-configured");
            services.TryAddSingleton(services => new BrowserUpstream(new HttpMessageInvoker(BrowserUpstream.CreateHandler()),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<IOptions<NewsBrowserWorkerOptions>>().Value.MaxConcurrentRequests));
            services.TryAddSingleton<IBrowserHost, PlaywrightBrowserHost>();
            services.TryAddSingleton<SignInWindows>();
            return services;
        }

        private sealed class BrowserConfigurationHealthCheck(IOptions<NewsBrowserWorkerOptions> options) : IHealthCheck
        {
            public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken) =>
                Task.FromResult(string.IsNullOrEmpty(options.Value.Key) ? HealthCheckResult.Unhealthy() : HealthCheckResult.Healthy());
        }

        internal static IEndpointRouteBuilder MapNewsBrowserSignIn(this IEndpointRouteBuilder app)
        {
            var group = app.MapGroup("/sign-in").AddEndpointFilter(async (context, next) =>
                IsAuthorized(context.HttpContext) ? await next(context) : Results.Unauthorized());

            group.MapPost("/", async (NewsBrowserSignInRequest request, SignInWindows windows, CancellationToken ct) =>
            {
                if (!BrowserRequestPolicy.IsValid(request))
                {
                    return Results.BadRequest();
                }
                try
                {
                    return await windows.StartAsync(request, ct) is { } id
                        ? Results.Ok(new NewsBrowserSignInStarted(id))
                        : Results.StatusCode(StatusCodes.Status429TooManyRequests);
                }
                catch (PlaywrightException)
                {
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }
            });
            group.MapPost("/{id}/finish", async (string id, SignInWindows windows, CancellationToken ct) =>
                await windows.FinishAsync(id, ct) is { } cookies ? Results.Ok(new NewsBrowserSignInResult(cookies)) : Results.NotFound());
            group.MapDelete("/{id}", async (string id, SignInWindows windows) =>
                await windows.CloseAsync(id) ? Results.NoContent() : Results.NotFound());
            return app;
        }

        private static bool IsAuthorized(HttpContext context)
        {
            var expected = context.RequestServices.GetRequiredService<IOptions<NewsBrowserWorkerOptions>>().Value.Key;
            if (string.IsNullOrEmpty(expected) || context.Request.Headers[KeyHeader] is not [{ } supplied])
            {
                return false;
            }
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(supplied));
        }
    }
}
