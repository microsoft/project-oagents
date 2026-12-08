using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

/// <summary>The marketing sample's service defaults: telemetry to the Aspire dashboard, and health checks.</summary>
public static class ServiceDefaults
{
    private const string HealthPath = "/health";
    private const string AlivePath = "/alive";

    /// <summary>Adds OpenTelemetry, exported where the AppHost says, and the health checks.</summary>
    /// <typeparam name="TBuilder">The host's builder type.</typeparam>
    /// <param name="builder">The host's builder.</param>
    /// <returns>The host's builder.</returns>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        // Orleans, Redis' connections and ASP.NET Core say a lot as they work: the dashboard gets their warnings and errors.
        builder.Logging
            .AddFilter("Orleans", LogLevel.Warning)
            .AddFilter("StackExchange.Redis", LogLevel.Warning)
            .AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter("Microsoft.Orleans", "Oagents.Runtime"))
            // Oagents' spans follow each chain of events across its agents, one trace from the request that started it.
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName, "Oagents.Runtime", "Microsoft.Orleans.Runtime", "Microsoft.Orleans.Application")
                .AddAspNetCoreInstrumentation(aspNetCore => aspNetCore.Filter = context =>
                    !context.Request.Path.StartsWithSegments(HealthPath) && !context.Request.Path.StartsWithSegments(AlivePath))
                .AddHttpClientInstrumentation());

        // The AppHost tells each service where its dashboard takes telemetry.
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        builder.Services.AddHealthChecks().AddCheck("self", static () => HealthCheckResult.Healthy(), ["live"]);
        return builder;
    }

    /// <summary>
    /// Maps the health checks, which the AppHost waits on: <c>/health</c>, once every check passes, and <c>/alive</c>, while
    /// the process answers. They report only a status.
    /// </summary>
    /// <param name="app">The app.</param>
    /// <returns>The app.</returns>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        app.MapHealthChecks(HealthPath);
        app.MapHealthChecks(AlivePath, new HealthCheckOptions { Predicate = static check => check.Tags.Contains("live") });
        return app;
    }
}
