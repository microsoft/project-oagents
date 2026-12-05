using System.Net;
using System.Net.ServerSentEvents;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Starter.Tests;

/// <summary>
/// Starts the starter's AppHost as <c>aspire run</c> does: Redis and NATS in containers, two silos and the API. It needs
/// Docker and the Aspire CLI's bundle, so it runs with <c>OAGENTS_ASPIRE=1</c>.
/// </summary>
public sealed class AppHostTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // The silos and the API run as this assembly was built, so their builds are already done.
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    [Fact]
    public async Task TheAppHostStartsAClusterWhoseAgentsKeepTheirStateWhicheverSiloStops()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("OAGENTS_ASPIRE") == "1", "The AppHost runs with OAGENTS_ASPIRE=1, with Docker and the Aspire CLI's bundle.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(Patience);
        var cancellationToken = timeout.Token;

        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Program>([$"AppHost:BuildConfiguration={Configuration}"], cancellationToken);
        // The AppHost's and the services' logs go to the test's output, which shows when the test fails.
        appHost.Services.AddLogging(logging => logging.ClearProviders().AddProvider(new TestOutputLogs(TestContext.Current.TestOutputHelper!)));
        await using var app = await appHost.BuildAsync(cancellationToken);
        var silos = SilosAsync(app, cancellationToken);
        await app.StartAsync(cancellationToken);
        await app.ResourceNotifications.WaitForResourceHealthyAsync("api", cancellationToken);
        using var api = app.CreateHttpClient("api");

        // The API watches the greetings, which go on NATS, and the greeter counts them in its journal, in Redis.
        await using var greetings = await GreetingWatch.StartAsync(api, cancellationToken);
        await GreetAsync(api, "ada", cancellationToken);
        await GreetAsync(api, "ada", cancellationToken);
        Assert.Equal(1, await greetings.NextCountAsync("ada", cancellationToken));
        Assert.Equal(2, await greetings.NextCountAsync("ada", cancellationToken));

        // Whichever silo stops, the other takes the greeter over from its journal.
        var count = 2;
        var replicas = await silos;
        foreach (var silo in replicas)
        {
            await WaitForStartsAsync(app, silo, 1, cancellationToken);
        }

        foreach (var silo in replicas)
        {
            await app.ResourceCommands.ExecuteCommandAsync(silo, KnownResourceCommands.StopCommand, cancellationToken);
            await app.ResourceNotifications.WaitForResourceAsync(
                "silo",
                resource => resource.ResourceId == silo && resource.Snapshot.State?.Text is { } state && (state == KnownResourceStates.Exited || state == KnownResourceStates.Finished),
                cancellationToken);
            await GreetAsync(api, "ada", cancellationToken);
            Assert.Equal(++count, await greetings.NextCountAsync("ada", cancellationToken));
            await app.ResourceCommands.ExecuteCommandAsync(silo, KnownResourceCommands.StartCommand, cancellationToken);
            await WaitForStartsAsync(app, silo, 2, cancellationToken);
        }
    }

    // A silo's host starts once its silo has joined the cluster. Aspire's health checks can't tell the replicas apart, since
    // they reach them through one proxy, so this waits for a replica's host to have started so many times, by its log.
    private static async Task WaitForStartsAsync(DistributedApplication app, string silo, int starts, CancellationToken cancellationToken)
    {
        var started = 0;
        await foreach (var lines in app.Services.GetRequiredService<ResourceLoggerService>().WatchAsync(silo).WithCancellation(cancellationToken))
        {
            started += lines.Count(static line => line.Content.Contains("Application started", StringComparison.Ordinal));
            if (started >= starts)
            {
                return;
            }
        }
    }

    // The silo's replicas, which are resources of their own, as Aspire starts them.
    private static async Task<IReadOnlyList<string>> SilosAsync(DistributedApplication app, CancellationToken cancellationToken)
    {
        var silos = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var resource in app.ResourceNotifications.WatchAsync(cancellationToken))
        {
            if (resource.Resource.Name == "silo" && resource.ResourceId != resource.Resource.Name && silos.Add(resource.ResourceId) && silos.Count == 2)
            {
                break;
            }
        }

        return [.. silos.Order(StringComparer.Ordinal)];
    }

    private static async Task GreetAsync(HttpClient api, string name, CancellationToken cancellationToken)
    {
        using var response = await api.PostAsync($"/greetings/{name}", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    /// <summary>Writes logs to a test's output.</summary>
    private sealed class TestOutputLogs(ITestOutputHelper output) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            try
            {
                output.WriteLine($"{logLevel}: {formatter(state, exception)}{(exception is null ? string.Empty : Environment.NewLine + exception)}");
            }
            catch (InvalidOperationException)
            {
                // The test has finished: what the app logs while it stops goes nowhere.
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>The API's stream of greetings, from once its watch has begun.</summary>
    private sealed class GreetingWatch(HttpResponseMessage response, IAsyncEnumerator<SseItem<string>> items) : IAsyncDisposable
    {
        public static async Task<GreetingWatch> StartAsync(HttpClient api, CancellationToken cancellationToken)
        {
            var response = await api.GetAsync("/greetings", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var items = SseParser.Create(stream).EnumerateAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
            var watch = new GreetingWatch(response, items);
            Assert.True(await items.MoveNextAsync());
            Assert.Equal("ready", items.Current.EventType);
            return watch;
        }

        public async Task<int> NextCountAsync(string name, CancellationToken cancellationToken)
        {
            while (await items.MoveNextAsync())
            {
                if (items.Current.EventType != "greeted")
                {
                    continue;
                }

                using var greeting = JsonDocument.Parse(items.Current.Data);
                if (greeting.RootElement.GetProperty("name").GetString() == name)
                {
                    return greeting.RootElement.GetProperty("count").GetInt32();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The API's stream of greetings ended.");
        }

        public async ValueTask DisposeAsync()
        {
            await items.DisposeAsync();
            response.Dispose();
        }
    }
}
