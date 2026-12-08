using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;

namespace Oagents.Runtime.Tests;

/// <summary>
/// What policies and interceptors cost (P1-10), against spike S6's evaluations: a check of an agent's send with 0, 1 and 10
/// policies, on attributes and on data typed by its schema, on one thread and on every core; and events that a client sends
/// agents, delivered per second, without and with policies and an interceptor. A quick run checks that the measurements
/// work; <c>OAGENTS_BENCH=1</c> measures, in Release, and <c>OAGENTS_BENCH_OUT</c> names a file to append the tables to.
/// </summary>
public sealed class PolicyBenchmarks(ITestOutputHelper output)
{
    private static readonly bool Measuring = Environment.GetEnvironmentVariable("OAGENTS_BENCH") == "1";

    private static readonly AgentId Sender = new("clerk", "acme/1");
    private static readonly AgentId Receiver = new("vault", "acme/1");

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public void ACheckCostsAboutAMicrosecondAPolicy()
    {
        var types = new EventTypeMap([new EventType<OrderPlaced>(EventTypes.OrderPlaced, TestJsonContext.Default.OrderPlaced)]);
        var cause = Placement("c-1") with { TenantId = "acme" };
        var sent = Placement("e-1") with { TenantId = "acme", Subject = "o-1", CausationId = "c-1", CorrelationId = "c-1" };
        var iterations = Measuring ? 200_000 : 100;

        // Another tenant's order, too big for the rules on data, which every case's policies deny.
        var violating = Placement("e-2", 5000m) with { TenantId = "globex", Subject = "o-1", CausationId = "c-1", CorrelationId = "c-1" };

        var table = new StringBuilder("| Policies on an agent's send | ns per check | Bytes per check |\n|---|--:|--:|\n");
        foreach (var (name, policies) in Cases())
        {
            var engine = new AgentPolicies(policies, types);
            Assert.Equal(policies.Length > 0, engine.Check(AgentOperations.Send, violating, Sender, Receiver, cause) is not null);
            var (nanoseconds, bytes) = Measure(() => engine.Check(AgentOperations.Send, sent, Sender, Receiver, cause), iterations);
            table.Append(CultureInfo.InvariantCulture, $"| {name} | {nanoseconds:N0} | {bytes:N0} |\n");
        }

        // Every core checks the tenant isolation policy at once: the engine shares its compiled rules, and keeps no lock.
        var isolation = new AgentPolicies([AgentPolicy.TenantIsolation], types);
        var threads = Environment.ProcessorCount;
        Measure(() => isolation.Check(AgentOperations.Send, sent, Sender, Receiver, cause), iterations);
        var started = Stopwatch.GetTimestamp();
        var denied = 0;
        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
        {
            for (var i = 0; i < iterations; i++)
            {
                if (isolation.Check(AgentOperations.Send, sent, Sender, Receiver, cause) is not null)
                {
                    Interlocked.Increment(ref denied);
                }
            }
        });
        var perSecond = threads * iterations / Stopwatch.GetElapsedTime(started).TotalSeconds;
        Assert.Equal(0, denied);
        table.Append(CultureInfo.InvariantCulture, $"\nTenant isolation on {threads} threads: {perSecond:N0} checks/s.\n");

        Report(table.ToString());
    }

    [Fact]
    public async Task PoliciesAndAnInterceptorCostLittleOfADelivery()
    {
        Assert.SkipUnless(Measuring, "Measures with OAGENTS_BENCH=1: it starts eight clusters.");
        const int Events = 10_000;
        const int Rounds = 3;

        // A round of each warms the process up, and isn't counted; then they alternate, since a run varies with the machine.
        await DeliverAsync(Events, policed: false);
        await DeliverAsync(Events, policed: true);
        List<double> without = [];
        List<double> with = [];
        for (var round = 0; round < Rounds; round++)
        {
            without.Add(await DeliverAsync(Events, policed: false));
            with.Add(await DeliverAsync(Events, policed: true));
        }

        Report(string.Create(
            CultureInfo.InvariantCulture,
            $"""
            | A client sends {Events:N0} events to 20 agents, 64 at a time | Deliveries/s, median | Rounds |
            |---|--:|---|
            | No policy, no interceptor | {Median(without):N0} | {string.Join(", ", without.Select(rate => rate.ToString("N0", CultureInfo.InvariantCulture)))} |
            | Tenant isolation and a rule on data, in the client and the silo, and an interceptor that lets everything through | {Median(with):N0} | {string.Join(", ", with.Select(rate => rate.ToString("N0", CultureInfo.InvariantCulture)))} |

            """));
    }

    private static double Median(List<double> rates) => rates.Order().ElementAt(rates.Count / 2);

    private static IEnumerable<(string Name, AgentPolicy[] Policies)> Cases()
    {
        yield return ("None", []);
        yield return ("1 on attributes: tenant isolation", [AgentPolicy.TenantIsolation]);
        yield return ("10 on attributes", [AgentPolicy.TenantIsolation, .. Enumerable.Range(1, 9).Select(OnAttributes)]);
        yield return ("1 on data", [OnData(0)]);
        yield return ("10, 1 of them on data", [AgentPolicy.TenantIsolation, .. Enumerable.Range(1, 8).Select(OnAttributes), OnData(9)]);
        yield return ("10 on data", [.. Enumerable.Range(0, 10).Select(OnData)]);
    }

    private static AgentPolicy OnAttributes(int i) => new(
        $"attributes-{i}",
        AgentOperations.Send,
        $"event.type != 'com.contoso.blocked{i}.v1' && (!has(sender.type) || sender.type != 'blocked-{i}') && size(event.id) < 100");

    private static AgentPolicy OnData(int i) =>
        new($"data-{i}", AgentOperations.Send, $"data.Amount <= {1000 + i} && data.OrderId != 'blocked-{i}'") { EventTypes = [EventTypes.OrderPlaced] };

    private static (double Nanoseconds, double Bytes) Measure(Func<PolicyDenial?> check, int iterations)
    {
        // Long enough for tiered compilation to optimize what the checks run, when measuring.
        var warming = Stopwatch.GetTimestamp();
        do
        {
            Assert.Null(check());
        }
        while (Measuring && Stopwatch.GetElapsedTime(warming) < TimeSpan.FromSeconds(1));

        var denied = 0;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < iterations; i++)
        {
            if (check() is not null)
            {
                denied++;
            }
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(0, denied);
        return (elapsed.TotalNanoseconds / iterations, (double)bytes / iterations);
    }

    private static AgentEvent Placement(string id, decimal amount = 10m) =>
        AgentEvent.Create(id, EventTypes.OrderPlaced, "urn:contoso:till", new OrderPlaced("o-1", "c-1", amount), TestJsonContext.Default.OrderPlaced);

    // The events go to agents of tenant acme, which they carry, so that tenant isolation judges each where it's sent and
    // where it's received; the data's rule reads each charge's amount.
    private static async Task<double> DeliverAsync(int events, bool policed)
    {
        var amounts = new AgentPolicy("charges-up-to-1000", AgentOperations.Send | AgentOperations.Receive, "data.Amount <= 1000") { EventTypes = [PolicyTypes.Charged] };
        var counting = new CountingInterceptor();
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            oagents: policed ? options => options.AddPolicy(AgentPolicy.TenantIsolation).AddPolicy(amounts) : null,
            configureSilo: policed ? silo => silo.Services.AddSingleton<IAgentInterceptor>(counting) : null,
            test: policed ? builder => builder.ConfigureClient(client => client.Services.AddSingleton<IAgentInterceptor>(counting)) : null);
        using var metrics = new MetricRecorder(cluster.Test);

        // A first event activates each agent.
        await SendAsync(cluster, 20, CancellationToken);
        await HandledAsync(metrics, 20);

        var started = Stopwatch.GetTimestamp();
        await SendAsync(cluster, events, CancellationToken);
        await HandledAsync(metrics, 20 + events);
        var rate = events / Stopwatch.GetElapsedTime(started).TotalSeconds;

        // Each event went past the interceptor as the client sent it and as its agent received it, and past the policies,
        // which deny one too big.
        if (policed)
        {
            Assert.True(counting.Outgoing >= 20 + events && counting.Incoming >= 20 + events, $"The interceptor saw {counting.Outgoing} events go and {counting.Incoming} arrive.");
            await Assert.ThrowsAsync<OperationDeniedException>(() => cluster.Agents.SendAsync(new AgentId("clerk", "acme/0"), Charge(5000m), CancellationToken).AsTask());
        }

        return rate;
    }

    private static Task SendAsync(AgentCluster cluster, int events, CancellationToken cancellationToken) =>
        Parallel.ForEachAsync(
            Enumerable.Range(0, events),
            new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = cancellationToken },
            async (i, cancellationToken) => await cluster.Agents.SendAsync(
                new AgentId("clerk", string.Create(CultureInfo.InvariantCulture, $"acme/{i % 20}")), Charge(10m), cancellationToken));

    private static AgentEvent Charge(decimal amount) =>
        AgentEvent.Create(Guid.NewGuid().ToString(), PolicyTypes.Charged, "urn:contoso:till", new Charged("4111", amount), TestJsonContext.Default.Charged) with { TenantId = "acme" };

    private static async Task HandledAsync(MetricRecorder metrics, int events) =>
        Assert.True(
            await Eventually.ReadAsync(
                () => Task.FromResult(metrics.Of("oagents.events.handled", ("oagents.agent.type", "clerk"), ("oagents.outcome", "completed")).Length),
                handled => handled >= events,
                TimeSpan.FromMinutes(5),
                CancellationToken) >= events,
            $"The agents didn't handle {events} events within 5 minutes.");

    private void Report(string table)
    {
        output.WriteLine(table);
        if (Measuring && Environment.GetEnvironmentVariable("OAGENTS_BENCH_OUT") is { Length: > 0 } file)
        {
            File.AppendAllText(file, table + Environment.NewLine);
        }
    }

    // Lets everything through, and counts what it sees, in the client and the silo alike.
    private sealed class CountingInterceptor : IAgentInterceptor
    {
        private int _outgoing;
        private int _incoming;

        public int Outgoing => Volatile.Read(ref _outgoing);

        public int Incoming => Volatile.Read(ref _incoming);

        Interception IAgentInterceptor.Outgoing(OutgoingEvent outgoing)
        {
            Interlocked.Increment(ref _outgoing);
            return Interception.Proceed;
        }

        Interception IAgentInterceptor.Incoming(IncomingEvent incoming)
        {
            Interlocked.Increment(ref _incoming);
            return Interception.Proceed;
        }
    }
}
