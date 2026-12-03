using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging.Configuration;

namespace Oagents.Runtime.Tests;

/// <summary>The durable transport end to end: crashes, undelivered events, its metrics, and how it's set up for agents.</summary>
public sealed class DurableTransportTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryEventIsHandledOnceWhenASiloCrashes()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 3);
        const int Customers = 6;
        const int Orders = 120;
        var orders = Enumerable.Range(0, Orders)
            .Select(number => (Customer: $"crash-{number % Customers}", Order: new OrderPlaced($"o-{number}", $"crash-{number % Customers}", number)))
            .ToArray();
        var crash = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A client that sends each order until an inbox accepts it: a retry is the same event, which the inbox recognizes.
        var sending = Task.Run(
            async () =>
            {
                for (var number = 0; number < Orders; number++)
                {
                    var (customer, order) = orders[number];
                    var envelope = AgentEvent.Create($"order-{number}", EventTypes.OrderPlaced, "https://shop.contoso.com", order, TestJsonContext.Default.OrderPlaced);
                    while (true)
                    {
                        try
                        {
                            await cluster.Agents.SendAsync(new AgentId("billing", customer), envelope, CancellationToken);
                            break;
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken);
                        }
                    }

                    if (number == Orders / 3)
                    {
                        crash.TrySetResult();
                    }
                }
            },
            CancellationToken);

        // The silo of a billing agent crashes while orders flow, with no chance to finish what it was doing.
        await crash.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        Assert.True(cluster.Cluster.TryGetGrainContext(cluster.Resolver.GetGrainId(new AgentId("billing", "crash-0")), out var billing));
        await cluster.Cluster.KillSiloAsync(cluster.Cluster.Silos.Single(silo => silo.SiloAddress.Equals(billing.Address.SiloAddress)), CancellationToken);
        await sending;

        // Each order was invoiced once, and each invoice reached its customer's ledger and auditor once.
        foreach (var customer in orders.Select(order => order.Customer).Distinct())
        {
            var expected = orders.Where(order => order.Customer == customer).Select(order => order.Order.OrderId).Order(StringComparer.Ordinal).ToArray();
            var entries = await Eventually.ReadAsync(
                () => cluster.Client.GetGrain<ILedgerProbe>(customer).GetEntriesAsync(), entries => entries.Length >= expected.Length, TimeSpan.FromSeconds(60));
            Assert.Equal(expected, entries.Select(entry => entry.OrderId).Order(StringComparer.Ordinal));
            var audited = await Eventually.ReadAsync(
                () => cluster.Client.GetGrain<IAuditProbe>(customer).GetSeenAsync(), seen => seen.Length >= expected.Length, TimeSpan.FromSeconds(60));
            Assert.Equal(expected.Length, audited.Distinct().Count());
            Assert.Equal(expected, (await cluster.Client.GetGrain<IBillingProbe>(customer).GetInvoicesAsync()).Keys.Order(StringComparer.Ordinal));
        }

        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);
        foreach (var customer in orders.Select(order => order.Customer).Distinct())
        {
            Assert.Equal(Orders / Customers, (await cluster.Client.GetGrain<ILedgerProbe>(customer).GetEntriesAsync()).Length);
            Assert.Equal(Orders / Customers, (await cluster.Client.GetGrain<IAuditProbe>(customer).GetSeenAsync()).Length);
        }
    }

    [Fact]
    public async Task AnUndeliveredEventIsRedrivenAsTheSameMessage()
    {
        // Inboxes hold two events, and outboxes give up on a delivery after three seconds.
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, messaging: options =>
        {
            options.MaxCapacity = 2;
            options.OutboxRetryTimeout = TimeSpan.FromSeconds(3);
            options.DeduplicationWindow = TimeSpan.FromMinutes(1);
        });
        var deadLetters = cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>();
        var forwarder = new AgentId("forwarder", "f-1");

        // The jammed agent's first handler holds its inbox, so it takes two of the forwarded events and turns the rest away.
        for (var number = 1; number <= 5; number++)
        {
            await cluster.Agents.SendAsync(forwarder, new Reminded($"r-{number}"), CancellationToken);
        }

        var letters = await Eventually.ReadAsync(
            () => deadLetters.GetAsync(forwarder, CancellationToken).AsTask(), letters => letters.Count >= 3, TimeSpan.FromSeconds(30));
        Assert.Equal(3, letters.Count);
        Assert.All(letters, letter => Assert.Equal((DeadLetterKind.Undelivered, forwarder, new AgentId("jammed", "f-1")), (letter.Kind, letter.Agent, letter.Receiver)));
        Assert.All(letters, letter => Assert.Contains("retry timeout elapsed", letter.Reason, StringComparison.Ordinal));
        var undelivered = letters.Select(letter => letter.Event?.GetData(TestJsonContext.Default.Reminded)?.Note).Order(StringComparer.Ordinal).ToArray();

        // Once the jammed agent goes on, a redrive delivers each, and each dead letter is gone.
        cluster.Hooks.Unjammed.TrySetResult();
        var seen = await Eventually.ReadAsync(() => cluster.Client.GetGrain<IJammedProbe>("f-1").GetSeenAsync(), seen => seen.Length >= 2);
        Assert.Equal(2, seen.Length);
        foreach (var letter in letters)
        {
            Assert.True(await deadLetters.RedriveAsync(forwarder, letter.Id, CancellationToken));
        }

        Assert.Empty(await deadLetters.GetAsync(forwarder, CancellationToken));
        seen = await Eventually.ReadAsync(() => cluster.Client.GetGrain<IJammedProbe>("f-1").GetSeenAsync(), seen => seen.Length >= 5);
        Assert.Equal(["r-1", "r-2", "r-3", "r-4", "r-5"], seen.Order(StringComparer.Ordinal));
        Assert.Equal(undelivered, seen.Except(seen.Take(2)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AHandlerThatItsSiloStoppingCancelsRunsAgainAtTheSameAttempt()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, silos: 2);
        var patient = new AgentId("patient", "p-1");
        await cluster.Agents.SendAsync(patient, new Reminded("wait"), CancellationToken);
        await cluster.Hooks.PatientWaiting.Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);

        // Its silo stops while the handler waits: the stop cancels the handler, which isn't a failure, whatever it throws. Its
        // policy allows one attempt, so containing it would dead-letter the event.
        Assert.True(cluster.Cluster.TryGetGrainContext(cluster.Resolver.GetGrainId(patient), out var activation));
        await cluster.Cluster.StopSiloAsync(cluster.Cluster.Silos.Single(silo => silo.SiloAddress.Equals(activation.Address.SiloAddress)), CancellationToken);

        // The agent comes back on the other silo, and handles the event from where it was: at its first attempt.
        Assert.Equal(["wait 1"], await Eventually.ReadAsync(
            () => cluster.Client.GetGrain<IPatientProbe>("p-1").GetHandledAsync(), handled => handled.Length > 0, TimeSpan.FromSeconds(30)));
        Assert.Equal(2, cluster.Hooks.AttemptsOf("patient", "wait"));
        Assert.Empty(await cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(patient, CancellationToken));
    }

    [Fact]
    public async Task ATurnThatItsAgentStoppingKeepsFromCommittingRunsAgainAtTheSameAttempt()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken);
        var patient = new AgentId("patient", "p-2");
        await cluster.Agents.SendAsync(patient, new Reminded("ignore"), CancellationToken);
        await cluster.Hooks.PatientWaiting.Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);

        // The agent stops, and its silo goes on. The handler ignores the stop, so its event meets the stopped outbox when the
        // turn commits: that isn't a failure either, or the silo's record of it would dead-letter the event.
        Assert.True(cluster.Cluster.TryGetGrainContext(cluster.Resolver.GetGrainId(patient), out var activation));
        activation.Deactivate(new DeactivationReason(DeactivationReasonCode.ApplicationRequested, "The test stops the agent."), CancellationToken);

        Assert.Equal(["ignore 1"], await Eventually.ReadAsync(
            () => cluster.Client.GetGrain<IPatientProbe>("p-2").GetHandledAsync(), handled => handled.Length > 0, TimeSpan.FromSeconds(30)));
        Assert.Equal(2, cluster.Hooks.AttemptsOf("patient", "ignore"));
        Assert.Empty(await cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(patient, CancellationToken));
    }

    [Fact]
    public async Task HandlersThatChangedStateBeforeTheyThrewInOneBatchEachRestartTheAgentOnceAnAttempt()
    {
        // Recovery comes quickly, so that the rounds of restarts don't take long.
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, messaging: options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(50));
        var flaky = new AgentId("flaky", "batch");

        // Three events, due together, so the inbox runs them in one batch with one journal write.
        var due = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
        string[] notes = ["dirty-always-x", "dirty-always-y", "dirty-always-z"];
        foreach (var note in notes)
        {
            var reminder = AgentEvent.Create(note, EventTypes.Reminded, "https://tests.contoso.com", new Reminded(note), TestJsonContext.Default.Reminded);
            await cluster.Agents.SendAsync(flaky, reminder with { DeliverAt = due }, CancellationToken);
        }

        var letters = await Eventually.ReadAsync(
            () => cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(flaky, CancellationToken).AsTask(),
            letters => letters.Count == 3,
            TimeSpan.FromSeconds(60));
        Assert.Equal(3, letters.Count);

        // Each attempt ran its handler once, and restarted the agent once, rather than again for each failure after it in its
        // batch: a failure stays contained until its containment commits.
        var runs = cluster.Hooks.FlakyAttempts.Where(attempt => notes.Contains(attempt.Note)).GroupBy(attempt => (attempt.Note, attempt.Attempt));
        Assert.Equal(9, runs.Count());
        Assert.All(runs, run => Assert.Single(run));
        Assert.Equal(10, cluster.Hooks.AttemptsOf("flaky-activation", "batch"));
        Assert.Equal(0, await cluster.Client.GetGrain<IFlakyProbe>("batch").GetChangesAsync());
    }

    [Fact]
    public async Task TheRuntimeMeasuresWhatBecameOfEachEvent()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken);
        using var metrics = new OagentsMetrics(cluster);
        var flaky = new AgentId("flaky", "measured");
        await cluster.Agents.SendAsync(flaky, new Reminded("fail-until-2"), CancellationToken);
        await cluster.Agents.SendAsync(flaky, new Reminded("permanent"), CancellationToken);
        await cluster.Agents.SendAsync(flaky, new Reminded("ok"), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("ledger", "measured"), new Reminded("unhandled"), CancellationToken);
        await Eventually.ReadAsync(() => cluster.Client.GetGrain<IFlakyProbe>("measured").GetHandledAsync(), handled => handled.Length == 2);

        const string Handled = "oagents.events.handled";
        (string, string) flakyReminders = ("oagents.agent.type", "flaky");
        (string, string) reminders = ("oagents.event.type", EventTypes.Reminded);
        Assert.Equal(2, metrics.Of(Handled, flakyReminders, reminders, ("oagents.outcome", "completed")).Length);
        Assert.Single(metrics.Of(Handled, flakyReminders, reminders, ("oagents.outcome", "retried")));
        Assert.Single(metrics.Of(Handled, flakyReminders, reminders, ("oagents.outcome", "dead_lettered"), ("oagents.dead_letter.reason", "permanent")));
        Assert.Single(metrics.Of(Handled, ("oagents.agent.type", "ledger"), ("oagents.outcome", "dead_lettered"), ("oagents.dead_letter.reason", "no_handler")));

        // Every handler's duration, and how long each event waited: the retry waited at least its delay to be due.
        Assert.Equal(4, metrics.Of("oagents.handler.duration", flakyReminders, reminders).Length);
        var ages = metrics.Of("oagents.events.age", flakyReminders, reminders);
        Assert.Equal(4, ages.Length);
        Assert.All(ages, age => Assert.InRange(age.Value, 0, 5));
    }

    [Fact]
    public async Task AClientCountsTheDeliveriesThatAFullInboxTurnsAway()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, messaging: options => options.MaxCapacity = 1);
        using var metrics = new OagentsMetrics(cluster);
        var jammed = new AgentId("jammed", "full");

        // The first event holds the jammed agent's inbox, so the second waits for room, retrying a second or more apart.
        await cluster.Agents.SendAsync(jammed, new Reminded("first"), CancellationToken);
        var second = cluster.Agents.SendAsync(jammed, new Reminded("second"), CancellationToken).AsTask();
        Assert.NotEqual(0, await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.client.backpressure_retries", ("oagents.agent.type", "jammed")).Length), count => count > 0));
        Assert.False(second.IsCompleted);

        cluster.Hooks.Unjammed.TrySetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Equal(["first", "second"], await Eventually.ReadAsync(() => cluster.Client.GetGrain<IJammedProbe>("full").GetSeenAsync(), seen => seen.Length == 2));
    }

    [Fact]
    public async Task AnAgentsInboxHoldsBurstsAndRemembersEventsForAnHourLongerThanSendersRetry()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken);
        var options = cluster.Cluster.Silos[0].ServiceProvider.GetRequiredService<IOptions<DurableMessagingOptions>>().Value;
        Assert.Equal(10_000, options.MaxCapacity);
        Assert.Equal(TimeSpan.FromHours(6), options.OutboxRetryTimeout);
        Assert.Equal(TimeSpan.FromHours(7), options.DeduplicationWindow);

        // A busy agent's state holds a record of each event it handled in the window, which every snapshot writes again.
        var counter = new AgentId("counter", "busy");
        const int Events = 300;
        for (var number = 0; number < Events; number++)
        {
            await cluster.Agents.SendAsync(counter, new Reminded($"n-{number}"), CancellationToken);
        }

        Assert.Equal(Events, await Eventually.ReadAsync(() => cluster.Client.GetGrain<ICounterProbe>("busy").GetCountAsync(), count => count == Events));
        Assert.Equal(Events, await cluster.Client.GetGrain<ICounterProbe>("busy").WatchCountAsync());
        var snapshots = cluster.Journals.SnapshotsOf(JournalId.FromGrainId(cluster.Resolver.GetGrainId(counter)));
        Assert.NotEmpty(snapshots);
        var lines = snapshots[^1].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using var directory = JsonDocument.Parse(lines[0]);
        var states = directory.RootElement[1][1].EnumerateArray().ToDictionary(state => state[0].GetString()!, state => state[1].GetInt32());
        using var inbox = JsonDocument.Parse(lines.Single(line => line.StartsWith($"[{states["orleans.messaging.inbox"]},", StringComparison.Ordinal)));
        using var count = JsonDocument.Parse(lines.Single(line => line.StartsWith($"[{states["count"]},", StringComparison.Ordinal)));
        var processed = inbox.RootElement[1][1].GetProperty("Processed");
        Assert.Equal(count.RootElement[1][1].GetInt32(), processed.GetArrayLength());

        var perRecord = (double)processed.GetRawText().Length / processed.GetArrayLength();
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Each event that an inbox handled takes {perRecord:F0} bytes of its snapshot, for one to two deduplication windows. " +
            $"At 10 events a second, that's {Size(perRecord, TimeSpan.FromDays(7))} with Orleans' default window of 7 days, and " +
            $"{Size(perRecord, options.DeduplicationWindow)} with Oagents' {options.DeduplicationWindow.TotalHours:F0} hours.");
        Assert.InRange(perRecord, 50, 200);

        static string Size(double perRecord, TimeSpan window)
        {
            var bytes = perRecord * 10 * window.TotalSeconds;
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:N0}–{2 * bytes / 1e6:N0} MB");
        }
    }
}
