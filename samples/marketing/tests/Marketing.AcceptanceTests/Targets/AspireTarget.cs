using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Marketing.AcceptanceTests.Targets;

/// <summary>
/// The sample's AppHost, started as <c>aspire run</c> does: Redis and NATS in containers, two silos and the API, without the
/// front end, which the tests reach through the API's hub instead. It needs Docker and the Aspire CLI's bundle.
/// </summary>
/// <remarks>
/// Its chaos stops one of the two silos, cleanly, as a rolling update does. It can't tell which silo hosts the campaign's
/// agents, so the stop may move them, or leave them on the other silo. Stopping both would hit them for sure, but takes the
/// API's gateways away, and Orleans' client takes longer than the scenario's timeout to find the silos again.
/// </remarks>
internal sealed class AspireTarget : HttpTarget, ITargetChaos
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // The silos and the API run as this assembly was built, so their builds are already done.
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private readonly DistributedApplication _app;

    private AspireTarget(DistributedApplication app, HttpClient api)
        : base(api) => _app = app;

    /// <inheritdoc />
    public override ITargetChaos Chaos => this;

    /// <summary>Starts the AppHost, and waits for the API to be healthy.</summary>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>The target.</returns>
    public static async Task<IMarketingTarget> StartAsync(CancellationToken cancellationToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(Patience);
        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Program>(
            [$"AppHost:BuildConfiguration={Configuration}", "Marketing:FrontEnd=false"], patience.Token);

        // The AppHost's and the services' logs go to the test's output, which shows when the test fails.
        if (TestContext.Current.TestOutputHelper is { } output)
        {
            appHost.Services.AddLogging(logging => logging.ClearProviders().AddProvider(new TestOutputLogs(output)));
        }

        var app = await appHost.BuildAsync(patience.Token);
        try
        {
            await app.StartAsync(patience.Token);
            await app.ResourceNotifications.WaitForResourceHealthyAsync("api", patience.Token);
            return new AspireTarget(app, app.CreateHttpClient("api"));
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task KillSiloAsync(CancellationToken cancellationToken)
    {
        // Each replica is a resource of its own, which a resource command stops by its id.
        var silo = await FirstSiloAsync(cancellationToken);
        await _app.ResourceCommands.ExecuteCommandAsync(silo, KnownResourceCommands.StopCommand, cancellationToken);
        await _app.ResourceNotifications.WaitForResourceAsync(
            "silo",
            resource => resource.ResourceId == silo && resource.Snapshot.State?.Text is { } state && (state == KnownResourceStates.Exited || state == KnownResourceStates.Finished),
            cancellationToken);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        Api.Dispose();
        await _app.DisposeAsync();
    }

    // The silo's replicas are resources of their own, whose ids differ from their name.
    private async Task<string> FirstSiloAsync(CancellationToken cancellationToken)
    {
        await foreach (var resource in _app.ResourceNotifications.WatchAsync(cancellationToken))
        {
            if (resource.Resource.Name == "silo" && resource.ResourceId != resource.Resource.Name)
            {
                return resource.ResourceId;
            }
        }

        throw new InvalidOperationException("The AppHost has no silo.");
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
}
