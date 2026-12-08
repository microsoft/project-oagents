using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;

namespace Oagents.Runtime.Tests;

/// <summary>
/// Policies (ADR-0012): rules in CEL on what an operation's variables hold, every one that applies to an operation must allow
/// it, and one that can't be evaluated on what it reads denies it.
/// </summary>
public sealed class PolicyTests
{
    private const string Placed = EventTypes.OrderPlaced;

    private static readonly AgentId Clerk = new("clerk", "acme/1");
    private static readonly AgentId Vault = new("vault", "default");

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("tenant/isolation")]
    [InlineData("ünïcode")]
    public void APolicysNameIsAsciiLettersDigitsDotsDashesAndUnderscores(string name) =>
        Assert.Equal("name", Assert.Throws<ArgumentException>(() => new AgentPolicy(name, AgentOperations.Publish, "true")).ParamName);

    [Fact]
    public void APolicysNameHasAtMost253Characters()
    {
        Assert.Equal("contoso.no-big_receipts.2", new AgentPolicy("contoso.no-big_receipts.2", AgentOperations.Publish, "true").Name);
        Assert.Equal(AgentPolicy.MaxNameLength, new AgentPolicy(new string('p', AgentPolicy.MaxNameLength), AgentOperations.Publish, "true").Name.Length);
        Assert.Throws<ArgumentException>(() => new AgentPolicy(new string('p', AgentPolicy.MaxNameLength + 1), AgentOperations.Publish, "true"));
    }

    [Fact]
    public void APolicyAppliesToSomeOperationsWithARuleThatsABoolean()
    {
        Assert.Equal("operations", Assert.Throws<ArgumentException>(() => new AgentPolicy("p", AgentOperations.None, "true")).ParamName);
        Assert.Equal("operations", Assert.Throws<ArgumentException>(() => new AgentPolicy("p", (AgentOperations)32, "true")).ParamName);

        var notBoolean = Assert.Throws<ArgumentException>(() => new AgentPolicy("p", AgentOperations.Publish, "size(event.id)"));
        Assert.Equal("Policy 'p' has a rule of type int: it's a boolean, true where the policy allows. (Parameter 'rule')", notBoolean.Message);

        // The variables' schemas catch a misspelled field before anything is evaluated.
        var misspelled = Assert.Throws<ArgumentException>(() => new AgentPolicy("p", AgentOperations.Publish, "event.tenant == 'acme'"));
        Assert.StartsWith("Policy 'p' has a rule that doesn't compile: 1:6: ", misspelled.Message, StringComparison.Ordinal);
        Assert.Contains("tenant", misspelled.Message, StringComparison.Ordinal);

        Assert.Equal("Match", Assert.Throws<ArgumentException>(() => new AgentPolicy("p", AgentOperations.Publish, "true") { Match = "event.id" }).ParamName);
        Assert.Equal("EventTypes", Assert.Throws<ArgumentException>(() => new AgentPolicy("p", AgentOperations.Publish, "true") { EventTypes = ["placed"] }).ParamName);

        var policy = new AgentPolicy("p", AgentOperations.Publish | AgentOperations.Send, "has(event.tenantid)")
        {
            Match = "event.subject == 'big'",
            EventTypes = [Placed, "com.contoso.billing."],
            Message = "Events carry a tenant.",
        };
        Assert.Equal(
            ("p", AgentOperations.Publish | AgentOperations.Send, "has(event.tenantid)", "event.subject == 'big'", "Events carry a tenant."),
            (policy.Name, policy.Operations, policy.Rule, policy.Match, policy.Message));
        Assert.Equal([Placed, "com.contoso.billing."], policy.EventTypes);
        Assert.Equal("p", policy.ToString());
    }

    [Fact]
    public void APolicyIsAddedOnceByItsName()
    {
        var policy = new AgentPolicy("p", AgentOperations.Publish, "true");
        var options = new OagentsOptions().AddPolicy(policy).AddPolicy(policy).AddPolicy(AgentPolicy.TenantIsolation);

        Assert.Equal([policy, AgentPolicy.TenantIsolation], options.Policies);
        var named = Assert.Throws<InvalidOperationException>(() => options.AddPolicy(new AgentPolicy("p", AgentOperations.Send, "true")));
        Assert.StartsWith("A policy named 'p' is added already", named.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPolicyThatAppliesToAnOperationMustAllowIt()
    {
        AgentPolicy[] policies =
        [
            new("subjects", AgentOperations.Publish, "event.subject == 'ok'"),
            new("tenants", AgentOperations.Publish | AgentOperations.Send, "!has(event.tenantid)") { Message = "No tenant here." },
        ];

        Assert.Null(Check(policies, AgentOperations.Publish, Event() with { Subject = "ok" }));
        Assert.Equal(
            new PolicyDenial("subjects", "Policy 'subjects' denies it: its rule, event.subject == 'ok', doesn't hold."),
            Check(policies, AgentOperations.Publish, Event() with { Subject = "other" }));
        Assert.Equal(
            new PolicyDenial("tenants", "Policy 'tenants' denies it: No tenant here."),
            Check(policies, AgentOperations.Publish, Event() with { Subject = "ok", TenantId = "acme" }));

        // The subjects' policy doesn't apply to a send, nor either to an ask.
        Assert.Null(Check(policies, AgentOperations.Send, Event() with { Subject = "other" }));
        Assert.Null(Check(policies, AgentOperations.Ask, Event() with { Subject = "other", TenantId = "acme" }));
    }

    [Fact]
    public void ARuleReadsTheOperationTheEventItsAgentsAndItsCause()
    {
        var time = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
        var @event = Event() with
        {
            Subject = "order-7",
            Time = time,
            DataSchema = "urn:contoso:schemas:placed",
            CorrelationId = "c-1",
            CausationId = "x-1",
            TenantId = "acme",
            SessionId = "s-1",
            Actor = "kosta",
            DeliverAt = time.AddMinutes(5),
            Extensions = new Dictionary<string, object>
            {
                ["flag"] = true,
                ["count"] = 3,
                ["note"] = "n",
                ["link"] = new Uri("https://contoso.com/x"),
                ["at"] = time,
                ["raw"] = new byte[] { 1, 2 },
            },
        };
        var cause = Event() with { Id = "c-0", TenantId = "acme" };
        var policy = new AgentPolicy(
            "everything",
            AgentOperations.Send,
            """
            operation == 'send'
            && event.id == 'e-1' && event.type == 'com.contoso.orders.placed.v1' && event.source == 'urn:contoso:till'
            && event.subject == 'order-7' && event.time == timestamp('2026-12-08T10:00:00Z') && event.deliverat - event.time == duration('5m')
            && event.datacontenttype == 'application/json' && event.dataschema == 'urn:contoso:schemas:placed'
            && event.correlationid == 'c-1' && event.causationid == 'x-1' && event.tenantid == 'acme' && event.sessionid == 's-1' && event.actor == 'kosta'
            && event.extensions.flag == true && event.extensions.count == 3 && event.extensions.note == 'n'
            && event.extensions.link == 'https://contoso.com/x' && timestamp(event.extensions.at) == event.time && event.extensions.raw == 'AQI='
            && sender.type == 'clerk' && sender.key == 'acme/1' && sender.tenant == 'acme'
            && receiver.type == 'vault' && receiver.key == 'default' && !has(receiver.tenant)
            && cause.id == 'c-0' && cause.tenantid == 'acme' && !has(cause.subject)
            && !has(subscription.kind)
            """);

        Assert.Null(Check([policy], AgentOperations.Send, @event, Clerk, Vault, cause));
    }

    [Fact]
    public void AValueThatAnOperationLacksIsEmptyAndReadingItsFieldsDenies()
    {
        var reads = new AgentPolicy("reads", AgentOperations.Publish, "sender.type == 'clerk'");
        var asks = new AgentPolicy("asks", AgentOperations.Publish, "!has(sender.type) || sender.type == 'clerk'");

        // A client publishes: no agent sends, and none handles a cause.
        var denial = Check([reads], AgentOperations.Publish, Event());
        Assert.Equal("reads", denial?.Policy);
        Assert.StartsWith("Policy 'reads' denies it, since its rule, sender.type == 'clerk', can't be evaluated: ", denial?.Reason, StringComparison.Ordinal);
        Assert.Null(Check([asks], AgentOperations.Publish, Event()));
        Assert.Null(Check([reads, asks], AgentOperations.Publish, Event(), sender: Clerk));
    }

    [Fact]
    public void AMatchSaysWhereAPolicyApplies()
    {
        var big = new AgentPolicy("big", AgentOperations.Publish, "false") { Match = "event.subject == 'big'" };

        Assert.Null(Check([big], AgentOperations.Publish, Event() with { Subject = "small" }));
        Assert.Equal("Policy 'big' denies it: its rule, false, doesn't hold.", Check([big], AgentOperations.Publish, Event() with { Subject = "big" })?.Reason);

        // A match that can't be evaluated, or that isn't a boolean, denies.
        Assert.StartsWith(
            "Policy 'big' denies it, since its match, event.subject == 'big', can't be evaluated: ",
            Check([big], AgentOperations.Publish, Event())?.Reason,
            StringComparison.Ordinal);
        var note = new AgentPolicy("note", AgentOperations.Publish, "true") { Match = "event.extensions.note" };
        Assert.Equal(
            "Policy 'note' denies it, since its match, event.extensions.note, can't be evaluated: it gives \"n\", which isn't a boolean",
            Check([note], AgentOperations.Publish, Event() with { Extensions = new Dictionary<string, object> { ["note"] = "n" } })?.Reason);
    }

    [Theory]
    [InlineData(Placed, true)]
    [InlineData("com.contoso.billing.invoice-issued.v1", true)]
    [InlineData("com.contoso.billing-other.invoice-issued.v1", false)]
    [InlineData("com.contoso.orders.placed.v2", false)]
    [InlineData("com.contoso.orders.placed.v12", false)]
    [InlineData("com.contoso.", true)]
    [InlineData("com.contoso.billing.", true)]
    [InlineData("com.contoso.billing.invoices.", true)]
    [InlineData("com.contoso.orders.", true)]
    [InlineData("com.contoso.shipping.", false)]
    [InlineData("com.fabrikam.", false)]
    public void APolicyAppliesToTheEventTypesItNamesAndToTheSubscriptionsThatOverlapThem(string eventTypeOrPrefix, bool covered)
    {
        var policy = new AgentPolicy("p", AgentOperations.All, "true") { EventTypes = [Placed, "com.contoso.billing."] };

        Assert.Equal(covered, policy.Covers(eventTypeOrPrefix));
        Assert.True(new AgentPolicy("p", AgentOperations.All, "true").Covers(eventTypeOrPrefix));
    }

    [Fact]
    public void AnEventTypesDataIsTypedByItsSchemaWhereItsRegistered()
    {
        var types = new EventTypeMap([new EventType<OrderPlaced>(Placed, TestJsonContext.Default.OrderPlaced)]);
        AgentPolicy[] amounts = [new("amounts", AgentOperations.Publish, "data.Amount <= 100") { EventTypes = [Placed] }];

        Assert.Null(Check(amounts, AgentOperations.Publish, Placement(50m), types: types));
        Assert.Equal("Policy 'amounts' denies it: its rule, data.Amount <= 100, doesn't hold.", Check(amounts, AgentOperations.Publish, Placement(150m), types: types)?.Reason);

        // A misspelled field doesn't compile for the registered type, which denies its events; an unregistered type's data is
        // untyped, and the field is missing where it's read.
        AgentPolicy[] misspelled = [new("misspelled", AgentOperations.Publish, "data.Amout <= 100")];
        var denial = Check(misspelled, AgentOperations.Publish, Placement(50m), types: types)?.Reason;
        Assert.StartsWith(
            $"Policy 'misspelled' denies it, since it can't be evaluated: Policy 'misspelled' has a rule that doesn't compile for event type '{Placed}', whose JSON Schema types its data: ",
            denial,
            StringComparison.Ordinal);
        Assert.Contains("Amout", denial, StringComparison.Ordinal);
        Assert.StartsWith(
            "Policy 'misspelled' denies it, since its rule, data.Amout <= 100, can't be evaluated: ",
            Check(misspelled, AgentOperations.Publish, Placement(50m) with { Type = "com.contoso.orders.unknown.v1" }, types: types)?.Reason,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ARuleThatReadsDataDeniesAnEventWithoutJsonDataAndOneThatDoesntIgnoresIt()
    {
        AgentPolicy[] reads = [new("reads", AgentOperations.Publish, "data.Amount <= 100")];
        AgentPolicy[] ignores = [new("ignores", AgentOperations.Publish, "event.type != ''")];
        var text = Placement(50m) with { DataContentType = "text/plain", Data = "fifty"u8.ToArray() };
        var broken = Placement(50m) with { Data = "{ \"Amount\": "u8.ToArray() };

        // Data that reads as JSON, but whose content type says otherwise, isn't JSON.
        var labelled = Placement(50m) with { DataContentType = "text/plain" };

        Assert.Null(Check(reads, AgentOperations.Publish, Placement(50m)));
        Assert.StartsWith("Policy 'reads' denies it, since its rule, data.Amount <= 100, can't be evaluated: ", Check(reads, AgentOperations.Publish, text)?.Reason, StringComparison.Ordinal);
        Assert.StartsWith("Policy 'reads' denies it, since its rule, data.Amount <= 100, can't be evaluated: ", Check(reads, AgentOperations.Publish, labelled)?.Reason, StringComparison.Ordinal);
        Assert.StartsWith("Policy 'reads' denies it, since its rule, data.Amount <= 100, can't be evaluated: ", Check(reads, AgentOperations.Publish, broken)?.Reason, StringComparison.Ordinal);
        Assert.Null(Check(ignores, AgentOperations.Publish, text));
        Assert.Null(Check(ignores, AgentOperations.Publish, broken));
    }

    [Fact]
    public void ARuleReadsOnlyTheDataPropertiesThatItSelects()
    {
        var types = new EventTypeMap([new EventType<OrderPlaced>(Placed, TestJsonContext.Default.OrderPlaced)]);
        AgentPolicy[] amounts = [new("amounts", AgentOperations.Publish, "data.Amount <= 100") { EventTypes = [Placed] }];
        const string Unreadable = "Policy 'amounts' denies it, since its rule, data.Amount <= 100, can't be evaluated: ";

        // A property that the rule doesn't read doesn't fail it, even one that doesn't match its schema.
        Assert.Null(Check(amounts, AgentOperations.Publish, WithData("""{ "OrderId": 7, "Amount": 50, "Lines": [{ "Sku": null }] }"""), types: types));

        // But one that a reader takes for one that it reads does: twice, or in another case, as a contract that ignores case reads.
        Assert.StartsWith(Unreadable, Check(amounts, AgentOperations.Publish, WithData("""{ "Amount": 50, "Amount": 5000 }"""), types: types)?.Reason, StringComparison.Ordinal);
        Assert.StartsWith(Unreadable, Check(amounts, AgentOperations.Publish, WithData("""{ "Amount": 50, "amount": 5000 }"""), types: types)?.Reason, StringComparison.Ordinal);
        Assert.StartsWith(Unreadable, Check(amounts, AgentOperations.Publish, WithData("""{ "Amount": "50" }"""), types: types)?.Reason, StringComparison.Ordinal);

        // A rule that reads the data whole reads all of it.
        AgentPolicy[] whole = [new("whole", AgentOperations.Publish, "data != null") { EventTypes = [Placed] }];
        Assert.StartsWith(
            "Policy 'whole' denies it, since its rule, data != null, can't be evaluated: ",
            Check(whole, AgentOperations.Publish, WithData("""{ "OrderId": 7, "Amount": 50 }"""), types: types)?.Reason,
            StringComparison.Ordinal);
        Assert.Null(Check(whole, AgentOperations.Publish, WithData("""{ "OrderId": "o-7", "Amount": 50 }"""), types: types));

        // So does a check of both, whose binding they share.
        Assert.StartsWith(
            Unreadable,
            Check([.. amounts, .. whole], AgentOperations.Publish, WithData("""{ "OrderId": 7, "Amount": 50 }"""), types: types)?.Reason,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ARuleReadsTheVariableThatALeadingDotNamesWhereAComprehensionReusesItsName()
    {
        // Each item is "data" in the comprehension, and ".data" the event's data, whose cap the rule reads too.
        AgentPolicy[] capped = [new("capped", AgentOperations.Publish, "data.items.all(data, !has(.data.cap) || data.amount <= .data.cap)")];
        var @event = Placement(10m) with { Type = "com.contoso.orders.batched.v1", Data = """{ "cap": 100, "items": [{ "amount": 5000 }] }"""u8.ToArray() };

        Assert.Equal("Policy 'capped' denies it: its rule, data.items.all(data, !has(.data.cap) || data.amount <= .data.cap), doesn't hold.", Check(capped, AgentOperations.Publish, @event)?.Reason);
        Assert.True(capped[0].ReadsData);
    }

    [Fact]
    public async Task AProcessWhoseRuleOnDataDoesntCompileForItsTypesDoesntStart()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseOrleansClient(client => client.UseLocalhostClustering().AddOagents(options => options
            .AddEventType(Placed, TestJsonContext.Default.OrderPlaced)
            .AddPolicy(new AgentPolicy("misspelled", AgentOperations.Publish, "data.Amout <= 100") { EventTypes = [Placed] })));
        using var host = builder.Build();

        var refused = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains($"Policy 'misspelled' has a rule that doesn't compile for event type '{Placed}', whose JSON Schema types its data: ", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePolicyValidatorFailsTheStartForARuleThatDoesntCompileForTheTypesItReads()
    {
        var options = new OagentsOptions()
            .AddEventType(Placed, TestJsonContext.Default.OrderPlaced)
            .AddEventType(EventTypes.Reminded, TestJsonContext.Default.Reminded)
            .AddPolicy(new AgentPolicy("amounts", AgentOperations.Publish, "data.Amount <= 100") { EventTypes = [Placed] })
            .AddPolicy(new AgentPolicy("headers", AgentOperations.Publish, "has(event.tenantid)"));

        Assert.True(new PolicyDataTypes().Validate(null, options).Succeeded);

        // The rule reads a field that reminders don't have, and it applies to every type.
        options.AddPolicy(new AgentPolicy("everywhere", AgentOperations.Publish, "data.Amount <= 100"));
        var result = new PolicyDataTypes().Validate(null, options);
        Assert.True(result.Failed);
        var failure = Assert.Single(result.Failures!);
        Assert.StartsWith(
            $"Policy 'everywhere' has a rule that doesn't compile for event type '{EventTypes.Reminded}', whose JSON Schema types its data: ",
            failure,
            StringComparison.Ordinal);

        // A match that reads data is compiled for the types as well.
        var matches = new OagentsOptions()
            .AddEventType(Placed, TestJsonContext.Default.OrderPlaced)
            .AddPolicy(new AgentPolicy("matches", AgentOperations.Publish, "true") { Match = "data.Amout > 100", EventTypes = [Placed] });
        Assert.StartsWith(
            $"Policy 'matches' has a match that doesn't compile for event type '{Placed}', whose JSON Schema types its data: ",
            Assert.Single(new PolicyDataTypes().Validate(null, matches).Failures!),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("acme/1", "acme")]
    [InlineData("acme/orders/7", "acme")]
    [InlineData("a%2Fb/7", "a/b")]
    [InlineData("50%25/7", "50%")]
    [InlineData("100%/7", "100%")]
    [InlineData("default", null)]
    [InlineData("/7", null)]
    [InlineData("acme/", "acme")]
    public void ATenantIsTheKeysPartBeforeItsFirstSlashAsRoutingEscapesIt(string key, string? tenant) =>
        Assert.Equal(tenant, PolicyVariables.TenantOf(new AgentId("clerk", key)));

    [Theory]
    [InlineData(AgentOperations.Publish, "acme", "acme", null, true)]
    [InlineData(AgentOperations.Publish, "globex", "acme", null, false)]
    [InlineData(AgentOperations.Publish, null, "acme", null, false)]
    [InlineData(AgentOperations.Publish, "globex", null, null, true)]
    [InlineData(AgentOperations.Send, "acme", "acme", "acme/1", true)]
    [InlineData(AgentOperations.Send, "acme", null, "globex/1", false)]
    [InlineData(AgentOperations.Send, null, null, "acme/1", false)]
    [InlineData(AgentOperations.Send, "globex", null, "default", true)]
    [InlineData(AgentOperations.Ask, "acme", "globex", "acme/1", false)]
    [InlineData(AgentOperations.Receive, "acme", null, "acme/1", true)]
    [InlineData(AgentOperations.Receive, "globex", null, "acme/1", false)]
    [InlineData(AgentOperations.Receive, null, null, "acme/1", false)]
    [InlineData(AgentOperations.Receive, null, null, "default", true)]
    public void TenantIsolationKeepsAgentsEventsWithinTheirTenants(AgentOperations operation, string? tenant, string? causeTenant, string? receiverKey, bool allowed)
    {
        var receiver = receiverKey is null ? (AgentId?)null : new AgentId("vault", receiverKey);
        var cause = causeTenant is null ? null : Event() with { Id = "cause", TenantId = causeTenant };

        var denial = Check([AgentPolicy.TenantIsolation], operation, Event() with { TenantId = tenant }, sender: null, receiver, cause);

        Assert.Equal(allowed, denial is null);
        Assert.False(AgentPolicy.TenantIsolation.Operations.HasFlag(AgentOperations.Subscribe));
    }

    [Fact]
    public void ASubscriptionsVariablesAreItsKindTypesAgentAndTenant()
    {
        var policies = new AgentPolicies(
            [
                new AgentPolicy(
                    "prefixes",
                    AgentOperations.Subscribe,
                    "subscription.kind == 'prefix' && subscription.eventtype == 'com.contoso.' && subscription.agenttype == 'audit' && !has(subscription.agentkey) && subscription.tenant == 'acme' && !has(event.id) && !has(sender.type)")
                {
                    Match = "subscription.kind == 'prefix'",
                },
                new AgentPolicy("fixed", AgentOperations.Subscribe, "subscription.agentkey == 'k-1' && !has(subscription.tenant)") { Match = "subscription.kind == 'fixed'" },
                new AgentPolicy("billing", AgentOperations.Subscribe, "false") { EventTypes = ["com.contoso.billing."] },
            ],
            new EventTypeMap([]));

        // The prefixes' policy allows only this prefix: the billing policy, whose types it overlaps, then denies it.
        Assert.Equal("prefixes", policies.Check(Subscription.ForPrefix("com.contoso.orders.", "audit", "acme"))?.Policy);
        Assert.Equal("billing", policies.Check(Subscription.ForPrefix("com.contoso.", "audit", "acme"))?.Policy);
        Assert.Null(policies.Check(Subscription.ForAgent(Placed, new AgentId("audit", "k-1"))));
        Assert.Equal("fixed", policies.Check(Subscription.ForAgent(Placed, new AgentId("audit", "k-2")))?.Policy);
        Assert.Equal("billing", policies.Check(Subscription.ForType("com.contoso.billing.invoice-issued.v1", "audit"))?.Policy);
        Assert.Null(policies.Check(Subscription.ForType(Placed, "audit")));
    }

    private static PolicyDenial? Check(
        AgentPolicy[] policies, AgentOperations operation, AgentEvent @event, AgentId? sender = null, AgentId? receiver = null, AgentEvent? cause = null, EventTypeMap? types = null) =>
        new AgentPolicies(policies, types ?? new EventTypeMap([])).Check(operation, @event, sender, receiver, cause);

    private static AgentEvent Event() => Placement(10m);

    private static AgentEvent WithData(string json) => Placement(10m) with { Data = Encoding.UTF8.GetBytes(json) };

    private static AgentEvent Placement(decimal amount) =>
        AgentEvent.Create("e-1", Placed, "urn:contoso:till", new OrderPlaced("o-1", "c-1", amount), TestJsonContext.Default.OrderPlaced);
}
