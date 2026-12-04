using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Testing;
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
        await cluster.Test.KillSiloHostingAsync(new AgentId("billing", "crash-0"), CancellationToken);
        await sending;

        // Each order was invoiced once, and each invoice reached its customer's ledger and auditor once.
        foreach (var customer in orders.Select(order => order.Customer).Distinct())
        {
            var expected = orders.Where(order => order.Customer == customer).Select(order => order.Order.OrderId).Order(StringComparer.Ordinal).ToArray();
            var entries = await Eventually.ReadAsync(
                () => cluster.Client.GetGrain<ILedgerProbe>(customer).GetEntriesAsync(), entries => entries.Length >= expected.Length, TimeSpan.FromSeconds(60), cancellationToken: CancellationToken);
            Assert.Equal(expected, entries.Select(entry => entry.OrderId).Order(StringComparer.Ordinal));
            var audited = await Eventually.ReadAsync(
                () => cluster.Client.GetGrain<IAuditProbe>(customer).GetSeenAsync(), seen => seen.Length >= expected.Length, TimeSpan.FromSeconds(60), cancellationToken: CancellationToken);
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
            () => deadLetters.GetAsync(forwarder, CancellationToken).AsTask(), letters => letters.Count >= 3, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken);
        Assert.Equal(3, letters.Count);
        Assert.All(letters, letter => Assert.Equal((DeadLetterKind.Undelivered, forwarder, new AgentId("jammed", "f-1")), (letter.Kind, letter.Agent, letter.Receiver)));
        Assert.All(letters, letter => Assert.Contains("retry timeout elapsed", letter.Reason, StringComparison.Ordinal));
        var undelivered = letters.Select(letter => letter.Event?.GetData(TestJsonContext.Default.Reminded)?.Note).Order(StringComparer.Ordinal).ToArray();

        // Once the jammed agent goes on, a redrive delivers each, and each dead letter is gone.
        cluster.Hooks.Unjammed.TrySetResult();
        var seen = await Eventually.ReadAsync(() => cluster.Client.GetGrain<IJammedProbe>("f-1").GetSeenAsync(), seen => seen.Length >= 2, cancellationToken: CancellationToken);
        Assert.Equal(2, seen.Length);
        foreach (var letter in letters)
        {
            Assert.True(await deadLetters.RedriveAsync(forwarder, letter.Id, CancellationToken));
        }

        Assert.Empty(await deadLetters.GetAsync(forwarder, CancellationToken));
        seen = await Eventually.ReadAsync(() => cluster.Client.GetGrain<IJammedProbe>("f-1").GetSeenAsync(), seen => seen.Length >= 5, cancellationToken: CancellationToken);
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
        await cluster.Test.StopSiloHostingAsync(patient, CancellationToken);

        // The agent comes back on the other silo, and handles the event from where it was: at its first attempt.
        Assert.Equal(["wait 1"], await Eventually.ReadAsync(
            () => cluster.Client.GetGrain<IPatientProbe>("p-1").GetHandledAsync(), handled => handled.Length > 0, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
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
            () => cluster.Client.GetGrain<IPatientProbe>("p-2").GetHandledAsync(), handled => handled.Length > 0, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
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
            TimeSpan.FromSeconds(60), cancellationToken: CancellationToken);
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
        using var metrics = new MetricRecorder(cluster.Test);
        var flaky = new AgentId("flaky", "measured");
        await cluster.Agents.SendAsync(flaky, new Reminded("fail-until-2"), CancellationToken);
        await cluster.Agents.SendAsync(flaky, new Reminded("permanent"), CancellationToken);
        await cluster.Agents.SendAsync(flaky, new Reminded("ok"), CancellationToken);
        await cluster.Agents.SendAsync(new AgentId("ledger", "measured"), new Reminded("unhandled"), CancellationToken);
        await Eventually.ReadAsync(() => cluster.Client.GetGrain<IFlakyProbe>("measured").GetHandledAsync(), handled => handled.Length == 2, cancellationToken: CancellationToken);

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
        using var metrics = new MetricRecorder(cluster.Test);
        var jammed = new AgentId("jammed", "full");

        // The first event holds the jammed agent's inbox, so the second waits for room, retrying a second or more apart.
        await cluster.Agents.SendAsync(jammed, new Reminded("first"), CancellationToken);
        var second = cluster.Agents.SendAsync(jammed, new Reminded("second"), CancellationToken).AsTask();
        Assert.NotEqual(0, await Eventually.ReadAsync(
            () => Task.FromResult(metrics.Of("oagents.client.backpressure_retries", ("oagents.agent.type", "jammed")).Length), count => count > 0, cancellationToken: CancellationToken));
        Assert.False(second.IsCompleted);

        cluster.Hooks.Unjammed.TrySetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        Assert.Equal(["first", "second"], await Eventually.ReadAsync(() => cluster.Client.GetGrain<IJammedProbe>("full").GetSeenAsync(), seen => seen.Length == 2, cancellationToken: CancellationToken));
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

        Assert.Equal(Events, await Eventually.ReadAsync(() => cluster.Client.GetGrain<ICounterProbe>("busy").GetCountAsync(), count => count == Events, cancellationToken: CancellationToken));
        Assert.Equal(Events, await cluster.Client.GetGrain<ICounterProbe>("busy").WatchCountAsync());
        var snapshots = cluster.Journals.Of(counter).Snapshots;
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

    [Fact]
    public async Task TheEventsThatAnAgentHoldsSurviveItsRestart()
    {
        var released = 0;
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            messaging: options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100),
            oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = TimeSpan.FromMinutes(1) });
        var recorder = new AgentId("recorder", "restart");
        using var withholding = cluster.Deliveries.Withhold(delivery =>
            Volatile.Read(ref released) == 0 && delivery.Receiver == recorder && delivery.Event.GetData(TestJsonContext.Default.Step)?.Number == 1);
        await cluster.Agents.SendAsync(new AgentId("sequencer", "s-restart"), new Reminded("step 1 3 restart"), CancellationToken);

        // The recorder holds 2 and 3 in its journal while it waits for 1, and then deactivates.
        Assert.Equal(2, (await Eventually.ReadAsync(() => Task.FromResult(OrderedTopicTests.HeldIn(cluster.Journals.Of(recorder))), held => held.Now == 2, cancellationToken: CancellationToken)).Now);
        await cluster.Cluster.DeactivateAsync(cluster.Client.GetGrain<IRecorderProbe>("restart"));

        // Its next activation recovers them, and handles them after 1.
        Interlocked.Exchange(ref released, 1);
        Assert.Equal(
            ["step 1", "step 2", "step 3"],
            await Eventually.ReadAsync(() => cluster.Client.GetGrain<IRecorderProbe>("restart").GetHandledAsync(), handled => handled.Length == 3, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
    }

    [Fact]
    public async Task AnAgentHoldsBoundedEarlyEventsAndTurnsTheOthersAwayForTheirSendersToRetry()
    {
        var released = 0;
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            messaging: options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100),
            oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = TimeSpan.FromMinutes(1), MaxHeldEvents = 3 });
        var recorder = new AgentId("recorder", "bounded");
        using var withholding = cluster.Deliveries.Withhold(delivery =>
            Volatile.Read(ref released) == 0 && delivery.Receiver == recorder && delivery.Event.GetData(TestJsonContext.Default.Step)?.Number == 1);
        await cluster.Agents.SendAsync(new AgentId("sequencer", "s-bounded"), new Reminded("step 1 10 bounded"), CancellationToken);

        // While 1 is missing, the recorder holds 3 early events, and the one that started its gap's timer.
        await Eventually.ReadAsync(() => Task.FromResult(OrderedTopicTests.HeldIn(cluster.Journals.Of(recorder))), held => held.Now >= 3, cancellationToken: CancellationToken);
        await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);
        Interlocked.Exchange(ref released, 1);

        // The senders retry the others, which the recorder handles once it has room, in order.
        Assert.Equal(
            Enumerable.Range(1, 10).Select(number => $"step {number}"),
            await Eventually.ReadAsync(() => cluster.Client.GetGrain<IRecorderProbe>("bounded").GetHandledAsync(), handled => handled.Length == 10, TimeSpan.FromSeconds(60), cancellationToken: CancellationToken));
        Assert.InRange(OrderedTopicTests.HeldIn(cluster.Journals.Of(recorder)).Most, 3, 4);
    }

    [Fact]
    public async Task AnUndeliveredEventOfAnOrderedTopicIsRedrivenOutOfOrder()
    {
        var released = 0;
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            messaging: options => (options.RetryInitialInterval, options.OutboxRetryTimeout) = (TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2)),
            oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = TimeSpan.FromSeconds(1) });
        var recorder = new AgentId("recorder", "undelivered");
        var sequencer = new AgentId("sequencer", "s-undelivered");
        using var withholding = cluster.Deliveries.Withhold(delivery =>
            Volatile.Read(ref released) == 0 && delivery.Receiver == recorder && delivery.Event.GetData(TestJsonContext.Default.Step)?.Number == 2);
        var deadLetters = cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>();
        await cluster.Agents.SendAsync(sequencer, new Reminded("step 1 3 undelivered"), CancellationToken);

        // The recorder gives up on 2, and its sender's outbox too.
        var recorderProbe = cluster.Client.GetGrain<IRecorderProbe>("undelivered");
        Assert.Equal(["step 1", "step 3"], await Eventually.ReadAsync(() => recorderProbe.GetHandledAsync(), handled => handled.Length == 2, cancellationToken: CancellationToken));
        var undelivered = Assert.Single(await Eventually.ReadAsync(() => deadLetters.GetAsync(sequencer, CancellationToken).AsTask(), letters => letters.Count > 0, TimeSpan.FromSeconds(30), cancellationToken: CancellationToken));
        Assert.Equal((DeadLetterKind.Undelivered, recorder), (undelivered.Kind, undelivered.Receiver));

        // Redriven, it's no longer numbered, so the recorder handles it, out of order, rather than as late.
        Interlocked.Exchange(ref released, 1);
        Assert.True(await deadLetters.RedriveAsync(sequencer, undelivered.Id, CancellationToken));
        Assert.Equal(["step 1", "step 3", "step 2"], await Eventually.ReadAsync(() => recorderProbe.GetHandledAsync(), handled => handled.Length == 3, cancellationToken: CancellationToken));
        Assert.Equal(DeadLetterKind.Missing, Assert.Single(await deadLetters.GetAsync(recorder, CancellationToken)).Kind);
    }

    [Fact]
    public async Task AGapTimesOutEvenWhenAFullInboxTurnedItsFirstEarlyEventAway()
    {
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            messaging: options => (options.RetryInitialInterval, options.MaxCapacity) = (TimeSpan.FromMilliseconds(100), 1),
            oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = TimeSpan.FromSeconds(1) });
        var recorder = new AgentId("recorder", "full");
        using var withholding = cluster.Deliveries.Withhold(delivery => delivery.Receiver == recorder && delivery.Event.GetData(TestJsonContext.Default.Step)?.Number == 1);

        // The recorder's inbox holds one event, which it's handling, so it turns away the first early step that comes, which
        // only the dispatcher can start the gap's timer with, and holds the other, while step 1 never arrives.
        var sequencer = new AgentId("sequencer", "s-full");
        await cluster.Agents.SendAsync(sequencer, new Reminded("tick 0 0 full"), CancellationToken);
        await cluster.Hooks.RecorderJammed.Task.WaitAsync(TimeSpan.FromSeconds(15), CancellationToken);
        await cluster.Agents.SendAsync(sequencer, new Reminded("step 1 3 full"), CancellationToken);
        Assert.Equal(1, (await Eventually.ReadAsync(() => Task.FromResult(OrderedTopicTests.HeldIn(cluster.Journals.Of(recorder))), held => held.Now == 1, cancellationToken: CancellationToken)).Now);
        await Task.Delay(TimeSpan.FromMilliseconds(500), CancellationToken);
        Assert.Equal(1, OrderedTopicTests.HeldIn(cluster.Journals.Of(recorder)).Now);

        // Once the tick is done, the turned-away step gets in when its sender retries it, and starts the gap's timer: so the
        // recorder gives up on 1 and goes on.
        cluster.Hooks.Unjammed.TrySetResult();
        Assert.Equal(
            ["tick 0", "step 2", "step 3"],
            await Eventually.ReadAsync(() => cluster.Client.GetGrain<IRecorderProbe>("full").GetHandledAsync(), handled => handled.Length == 3, cancellationToken: CancellationToken));
        Assert.Equal(DeadLetterKind.Missing, Assert.Single(await cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(recorder, CancellationToken)).Kind);
    }

    [Fact]
    public async Task MissingEventsFollowTheDeadLetterRetention()
    {
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            messaging: options => (options.RetryInitialInterval, options.MaxRetainedDeadLetters) = (TimeSpan.FromMilliseconds(100), 1),
            oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = TimeSpan.FromSeconds(1) });
        var recorder = new AgentId("recorder", "retained");
        using var withholding = cluster.Deliveries.Withhold(delivery => delivery.Receiver == recorder && delivery.Event.GetData(TestJsonContext.Default.Step)?.Number is 2 or 4);
        await cluster.Agents.SendAsync(new AgentId("sequencer", "s-retained"), new Reminded("step 1 5 retained"), CancellationToken);

        // Two gaps time out, and the recorder keeps the latest of their dead letters, as durable messaging keeps its own.
        Assert.Equal(
            ["step 1", "step 3", "step 5"],
            await Eventually.ReadAsync(() => cluster.Client.GetGrain<IRecorderProbe>("retained").GetHandledAsync(), handled => handled.Length == 3, cancellationToken: CancellationToken));
        var missing = Assert.Single(await cluster.Client.ServiceProvider.GetRequiredService<IDeadLetters>().GetAsync(recorder, CancellationToken));
        Assert.Contains("Event 4 of", missing.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFanOutJournalsItsEventOnceForAllItsReceivers()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, oagents: options =>
        {
            for (var listener = 0; listener < 10; listener++)
            {
                options.Subscribe(new Subscription(SubscriptionKind.Fixed, EventTypes.TextShared, "listener", $"many-{listener}"));
            }

            options.Subscribe(new Subscription(SubscriptionKind.Fixed, EventTypes.TextNoted, "listener", "one"));
        });

        // As spike S2 measured: events with 256 bytes of data, and with 4 KB, for one receiver and for ten.
        const int Events = 20;
        var rows = new Dictionary<(int Size, int Receivers), (double Publisher, double Receivers)>();
        foreach (var size in (int[])[256, 4096])
        {
            rows[(size, 1)] = await MeasureAsync(cluster, EventTypes.TextNoted, ["one"], Events, size);
            rows[(size, 10)] = await MeasureAsync(cluster, EventTypes.TextShared, [.. Enumerable.Range(0, 10).Select(listener => $"many-{listener}")], Events, size);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(string.Join(
            Environment.NewLine,
            rows.Select(row => string.Create(
                CultureInfo.InvariantCulture,
                $"{row.Key.Size} bytes, {row.Key.Receivers} receiver(s): {row.Value.Publisher / 1024:F1} KB journaled per event by the publisher, {row.Value.Receivers / 1024:F1} KB by its receivers, {(row.Value.Publisher + row.Value.Receivers) / 1024:F1} KB in all"))));

        // The publisher journals each event once, whatever its receivers: ten cost it less than twice what one does when the
        // event is large. A copy for each would cost it about what its receivers' inboxes journal, each taking its own.
        Assert.InRange(rows[(4096, 10)].Publisher, rows[(4096, 1)].Publisher, 2 * rows[(4096, 1)].Publisher);
        Assert.True(rows[(4096, 10)].Publisher < rows[(4096, 10)].Receivers / 4);
        Assert.True(rows[(256, 10)].Publisher < rows[(256, 10)].Receivers);
    }

    // Publishes events from a new broadcaster, and returns what its journal and its receivers' grew by, per event, once every
    // delivery is done.
    private static async Task<(double Publisher, double Receivers)> MeasureAsync(AgentCluster cluster, string eventType, string[] listeners, int events, int size)
    {
        var publisher = new AgentId("broadcaster", $"{eventType}-{size}");
        long Bytes(AgentId agent) => cluster.Journals.Of(agent).Writes.Sum(write => (long)System.Text.Encoding.UTF8.GetByteCount(write));
        int Completed(AgentId agent) => cluster.Journals.Of(agent).Entries.Count(change => change.State == "orleans.messaging.inbox" && change.Kind == "complete");
        var receivers = listeners.Select(listener => new AgentId("listener", listener)).ToArray();
        var before = receivers.ToDictionary(receiver => receiver, receiver => (Bytes: Bytes(receiver), Completed: Completed(receiver)));

        await cluster.Agents.SendAsync(publisher, new Reminded($"{eventType} {events} {size}"), CancellationToken);
        foreach (var receiver in receivers)
        {
            await Eventually.ReadAsync(() => Task.FromResult(Completed(receiver)), completed => completed == before[receiver].Completed + events, cancellationToken: CancellationToken);
        }

        await Eventually.ReadAsync(
            () => Task.FromResult(cluster.Journals.Of(publisher).Entries.Count(change => change.State == "oagents.sent.deliveries" && change.Change[0].GetString() == "remove")),
            removed => removed == events * receivers.Length, cancellationToken: CancellationToken);
        return ((double)Bytes(publisher) / events, (double)receivers.Sum(receiver => Bytes(receiver) - before[receiver].Bytes) / events);
    }
}
