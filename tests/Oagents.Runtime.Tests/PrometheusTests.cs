using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Oagents' and Orleans' metrics in Prometheus, which a silo pushes them to with OTLP, as spike S4's pipeline has it: these run
/// with <c>OAGENTS_PROMETHEUS_URL</c> set to a Prometheus whose OTLP receiver is on, such as <c>http://localhost:9090</c>.
/// </summary>
public sealed class PrometheusTests
{
    private static readonly string? PrometheusUrl = Environment.GetEnvironmentVariable("OAGENTS_PROMETHEUS_URL");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OagentsAndOrleansMetricsReachPrometheusWithTheirLabels()
    {
        Assert.SkipWhen(
            string.IsNullOrEmpty(PrometheusUrl),
            "Set OAGENTS_PROMETHEUS_URL to a Prometheus whose OTLP receiver is on (--web.enable-otlp-receiver), such as http://localhost:9090.");
        var url = new Uri(PrometheusUrl!.TrimEnd('/') + "/");

        // The silo is the series' instance, which no other run shares.
        var instance = Guid.NewGuid().ToString("N");
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            configureSilo: silo => silo.Services.AddOpenTelemetry()
                .ConfigureResource(resource => resource.AddService("oagents-runtime-tests", serviceInstanceId: instance))
                .WithMetrics(metrics => metrics
                    .AddMeter(OagentsTelemetry.MeterName, "Microsoft.Orleans")
                    .AddOtlpExporter((exporter, reader) =>
                    {
                        exporter.Endpoint = new Uri(url, "api/v1/otlp/v1/metrics");
                        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 1000;
                    })));
        var customer = $"prometheus-{instance}";
        await cluster.Agents.SendAsync(new AgentId("billing", customer), new OrderPlaced($"o-{instance}", customer, 5m), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("flaky", customer), new Reminded("permanent"), CancellationToken);

        using var prometheus = new HttpClient { BaseAddress = url };

        // Counters, by agent type, event type, outcome and dead letter's reason, and operation: OTel's dots are underscores.
        await SeriesAsync(
            prometheus,
            $"oagents_events_handled_total{{instance=\"{instance}\"}}",
            ("oagents_agent_type", "billing"), ("oagents_event_type", EventTypes.OrderPlaced), ("oagents_outcome", "completed"));
        await SeriesAsync(
            prometheus,
            $"oagents_events_handled_total{{instance=\"{instance}\"}}",
            ("oagents_agent_type", "flaky"), ("oagents_outcome", "dead_lettered"), ("oagents_dead_letter_reason", "permanent"));
        await SeriesAsync(
            prometheus,
            $"oagents_events_published_total{{instance=\"{instance}\"}}",
            ("oagents_agent_type", "billing"), ("oagents_event_type", EventTypes.InvoiceIssued), ("oagents_operation", "publish"));

        // A histogram, in seconds, with the instrument's buckets.
        var buckets = await SeriesAsync(
            prometheus,
            $"oagents_handler_duration_seconds_bucket{{instance=\"{instance}\",oagents_agent_type=\"billing\"}}",
            ("le", "+Inf"));
        Assert.Equal(
            ["+Inf", "0.005", "0.01", "0.025", "0.05", "0.1", "0.25", "0.5", "1", "10", "120", "2.5", "30", "300", "5", "60"],
            buckets.Select(series => series["le"]).Order(StringComparer.Ordinal));

        // Orleans' messaging, by grain type, which is the agent type's for an agent class.
        await SeriesAsync(
            prometheus,
            $"{{__name__=~\"orleans_messaging_inbox.*\",instance=\"{instance}\"}}",
            ("grain_type", "oagents.agent.billing"));
    }

    // Waits until a query has a series with the labels, and returns the query's series, each by its labels.
    private static async Task<Dictionary<string, string>[]> SeriesAsync(HttpClient prometheus, string query, params (string Name, string Value)[] labels)
    {
        var series = await Eventually.ReadAsync(
            () => QueryAsync(prometheus, query),
            series => series.Any(Matches),
            timeout: TimeSpan.FromSeconds(30),
            cancellationToken: CancellationToken);
        Assert.True(series.Any(Matches), $"Prometheus has no series of '{query}' with {string.Join(", ", labels.Select(label => $"{label.Name}=\"{label.Value}\""))}: {series.Length} other series.");
        return series;

        bool Matches(Dictionary<string, string> series) => labels.All(label => series.GetValueOrDefault(label.Name) == label.Value);
    }

    private static async Task<Dictionary<string, string>[]> QueryAsync(HttpClient prometheus, string query)
    {
        using var response = await prometheus.GetAsync($"api/v1/query?query={Uri.EscapeDataString(query)}", CancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(CancellationToken), cancellationToken: CancellationToken);
        return
        [
            .. document.RootElement.GetProperty("data").GetProperty("result").EnumerateArray()
                .Select(series => series.GetProperty("metric").EnumerateObject().ToDictionary(label => label.Name, label => label.Value.GetString() ?? string.Empty, StringComparer.Ordinal)),
        ];
    }
}
