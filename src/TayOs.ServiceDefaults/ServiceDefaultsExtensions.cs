using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace TayOs.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    private const string Liveness = "live";
    private const string HostingMeter = "Microsoft.AspNetCore.Hosting";
    private static readonly string[] RequestTags = ["http.request.method", "http.response.status_code", "http.route"];

    public static void AddServiceDefaults(this IHostApplicationBuilder builder)
    {
        // Request start/finish logs include raw URLs and OAuth callback query strings.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.AddHealthChecks().AddCheck("self", () => HealthCheckResult.Healthy(), tags: [Liveness]);
        builder.Services.AddServiceDiscovery();

        if (string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            return;
        }

        // Export only server request metadata and runtime metrics, not arbitrary logs, outbound URLs or payloads.
        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddMeter("System.Runtime", HostingMeter)
                .AddView(instrument => instrument.Meter.Name != HostingMeter ? null
                    : instrument.Name == "http.server.request.duration" ? new() { TagKeys = RequestTags }
                    : MetricStreamConfiguration.Drop)
                .AddOtlpExporter())
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation(options => options.RecordException = false)
                .AddProcessor(new RequestTracePrivacyProcessor())
                .AddOtlpExporter());
    }

    public static void MapDefaultEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/alive", new HealthCheckOptions { Predicate = check => check.Tags.Contains(Liveness) })
            .AllowAnonymous()
            .WithMetadata(new SkipStatusCodePagesAttribute());
        app.MapHealthChecks("/health")
            .AllowAnonymous()
            .WithMetadata(new SkipStatusCodePagesAttribute());
    }

    private sealed class RequestTracePrivacyProcessor : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity)
        {
            foreach (var tag in activity.TagObjects.ToArray())
            {
                if (!RequestTags.Contains(tag.Key))
                {
                    activity.SetTag(tag.Key, null);
                }
            }

            var method = activity.GetTagItem("http.request.method") as string ?? "HTTP";
            activity.DisplayName = activity.GetTagItem("http.route") is string route ? $"{method} {route}" : method;
            activity.SetStatus(activity.Status);
        }
    }
}
