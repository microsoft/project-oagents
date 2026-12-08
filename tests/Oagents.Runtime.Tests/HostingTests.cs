using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Warehouse = Oagents.Runtime.Tests.Journals;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Runtime.Tests;

public sealed class HostingTests
{
    // Without this metadata no agent activates, unless a Durable Jobs store happens to bring it (spike S5, upstream issue 1).
    [Fact]
    public void TheJsonJournalCanWriteTheStateManagersOwnTypes()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseOrleans(silo => silo.UseLocalhostClustering().AddOagents());
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<JsonJournalOptions>>().Value.SerializerOptions;
        Assert.All([typeof(string), typeof(uint), typeof(DateTime)], type => Assert.NotNull(options.TypeInfoResolver?.GetTypeInfo(type, options)));
    }

    [Fact]
    public void AnAssemblysAttributesDeclareItsEventTypesAndSubscriptions()
    {
        var options = new OagentsOptions().AddAssembly(typeof(LedgerAgent).Assembly);

        Assert.Equal(
            [
                (AskTypes.Tallied, typeof(Tallied)),
                (AskTypes.GetAnswers, typeof(GetAnswers)),
                (AskTypes.WhoAsked, typeof(WhoAsked)),
                (AskTypes.Misbehave, typeof(Misbehave)),
                (AskTypes.Relayed, typeof(Relayed)),
                (AskTypes.GetReceipt, typeof(GetReceipt)),
                (AskTypes.Strayed, typeof(Strayed)),
                (AskTypes.PeekTally, typeof(PeekTally)),
                (AskTypes.GetTally, typeof(GetTally)),
                (EventTypes.Reminded, typeof(Reminded)),
                (EventTypes.InvoiceIssued, typeof(InvoiceIssued)),
                (EventTypes.Audited, typeof(Audited)),
                (EphemeralEventTypes.Requested, typeof(AnnouncementRequested)),
                (EphemeralEventTypes.Announced, typeof(Announced)),
                (EventTypes.StepTaken, typeof(Step)),
                (EventTypes.TickCounted, typeof(Tick)),
                (EventTypes.OrderPlaced, typeof(OrderPlaced)),
                (PaymentTypes.TakenV1, typeof(PaymentTakenV1)),
                (PaymentTypes.TakenV2, typeof(PaymentTakenV2)),
                (PaymentTypes.TakenV3, typeof(PaymentTaken)),
                (ScheduleTypes.Planned, typeof(Plan)),
                (ScheduleTypes.PeekPlans, typeof(PeekPlans)),
                (PolicyTypes.Charged, typeof(Charged)),
                (PolicyTypes.GetLog, typeof(GetLog)),
                (PolicyTypes.Receipted, typeof(Receipted)),
                (Warehouse.WarehouseTypes.ClockStarted, typeof(Warehouse.ClockStarted)),
                (Warehouse.WarehouseTypes.CountRequested, typeof(Warehouse.CountRequested)),
                (Warehouse.WarehouseTypes.DispatchDue, typeof(Warehouse.DispatchDue)),
                (Warehouse.WarehouseTypes.OrderPicked, typeof(Warehouse.OrderPicked)),
                (Warehouse.WarehouseTypes.OrderReceived, typeof(Warehouse.OrderReceived)),
                (Warehouse.WarehouseTypes.ShelfCounted, typeof(Warehouse.ShelfCounted)),
                (Warehouse.WarehouseTypes.TaskAssigned, typeof(Warehouse.TaskAssigned)),
                (ScheduleTriggered.TypeName, typeof(ScheduleTriggered)),
            ],
            options.EventTypes.Select(eventType => (eventType.Name, eventType.PayloadType)));
        Assert.Same(TestJsonContext.Default.Reminded, new EventTypeMap(options.EventTypes).Get<Reminded>().JsonTypeInfo);

        // The runtime's own event, which the assembly's agents handle, with the runtime's contract.
        Assert.Same(OagentsEventsJsonContext.Default.ScheduleTriggered, new EventTypeMap(options.EventTypes).Get<ScheduleTriggered>().JsonTypeInfo);
        Assert.Equal([Subscription.ForType(EventTypes.InvoiceIssued, "ledger"), Subscription.ForType(PolicyTypes.Receipted, "vault")], options.Subscriptions);
        Assert.Equal(
            [
                (typeof(GetAnswers), typeof(AskerView[])),
                (typeof(GetLog), typeof(string[])),
                (typeof(GetReceipt), typeof(Receipt)),
                (typeof(GetTally), typeof(TallyView)),
                (typeof(Misbehave), typeof(string)),
                (typeof(PeekPlans), typeof(string[])),
                (typeof(PeekTally), typeof(TallyView)),
                (typeof(WhoAsked), typeof(AskerView)),
            ],
            options.RequestTypes.Select(requestType => (requestType.PayloadType, requestType.ResponseType)));
        Assert.Same(TestJsonContext.Default.TallyView, RequestTypes(options).Get<GetTally, TallyView>().ResponseJsonTypeInfo);
        Assert.True(options.Interleaves("tally", AskTypes.PeekTally));
        Assert.True(options.Interleaves("planner", ScheduleTypes.PeekPlans));
        Assert.False(options.Interleaves("tally", AskTypes.GetTally));
    }

    [Fact]
    public void SilosAndClientsAddTheRegistrationsOfTheAgentsTheyFind()
    {
        var silo = Host.CreateApplicationBuilder();
        silo.UseOrleans(builder => builder.UseLocalhostClustering().AddOagents());
        var client = Host.CreateApplicationBuilder();
        client.UseOrleansClient(builder => builder.UseLocalhostClustering().AddOagents());
        using var silos = silo.Build();
        using var clients = client.Build();

        Assert.All([silos, clients], host =>
        {
            var options = host.Services.GetRequiredService<IOptions<OagentsOptions>>().Value;
            Assert.Contains(Subscription.ForType(EventTypes.InvoiceIssued, "ledger"), options.Subscriptions);
            Assert.Contains(options.EventTypes, eventType => eventType.Name == EventTypes.Reminded);
        });
    }

    [Fact]
    public void TheClusterNameComesFromConfigurationUnlessTheCodeSetsIt()
    {
        var configured = Host.CreateApplicationBuilder();
        configured.Configuration["Oagents:ClusterName"] = "eu-west";
        configured.UseOrleansClient(client => client.UseLocalhostClustering().AddOagents());
        var coded = Host.CreateApplicationBuilder();
        coded.Configuration["Oagents:ClusterName"] = "eu-west";
        coded.UseOrleans(silo => silo.UseLocalhostClustering().AddOagents(options => options.ClusterName = "prod"));
        var unconfigured = Host.CreateApplicationBuilder();
        unconfigured.UseOrleans(silo => silo.UseLocalhostClustering().AddOagents());

        using var configuredHost = configured.Build();
        using var codedHost = coded.Build();
        using var unconfiguredHost = unconfigured.Build();
        Assert.Equal("eu-west", configuredHost.Services.GetRequiredService<IOptions<OagentsOptions>>().Value.ClusterName);
        Assert.Equal("prod", codedHost.Services.GetRequiredService<IOptions<OagentsOptions>>().Value.ClusterName);
        Assert.Equal("local", unconfiguredHost.Services.GetRequiredService<IOptions<OagentsOptions>>().Value.ClusterName);
    }

    [Fact]
    public void AnAssemblysRegistrationsAreAddedOnce()
    {
        var options = new OagentsOptions().AddAssembly(typeof(LedgerAgent).Assembly);
        var added = (options.EventTypes.Count, options.Subscriptions.Count);

        options.AddAssembly(typeof(LedgerAgent).Assembly).AddAgentAssemblies([typeof(LedgerAgent), typeof(RecorderAgent)]);

        Assert.Equal(added, (options.EventTypes.Count, options.Subscriptions.Count));
    }

    [Fact]
    public void OnlyAnAssemblyWithRegistrationsCanBeAdded()
    {
        var options = new OagentsOptions();

        var refused = Assert.Throws<ArgumentException>(() => options.AddAssembly(typeof(OagentsOptions).Assembly));
        Assert.Contains("has no Oagents registrations", refused.Message, StringComparison.Ordinal);

        // Of the grain classes Orleans finds, only agents' assemblies are added, and those without registrations are skipped.
        options.AddAgentAssemblies([typeof(string), typeof(OagentsOptions), typeof(CartGrain)]);
        Assert.Empty(options.EventTypes);
        options.AddAgentAssemblies([typeof(string), typeof(LedgerAgent)]);
        Assert.NotEmpty(options.EventTypes);
    }

    [Fact]
    public void APayloadTypeRegisteredInCodeKeepsItsJsonContract()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = TestJsonContext.Default };
        var contract = (JsonTypeInfo<Reminded>)web.GetTypeInfo(typeof(Reminded));

        var options = new OagentsOptions().AddEventType(EventTypes.Reminded, contract).AddAssembly(typeof(LedgerAgent).Assembly);

        Assert.Same(contract, new EventTypeMap(options.EventTypes).Get<Reminded>().JsonTypeInfo);
    }

    [Fact]
    public void ConfigurationInCodeComesBeforeTheRegistrationsOfTheAgentsFound()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = TestJsonContext.Default };
        var contract = (JsonTypeInfo<Reminded>)web.GetTypeInfo(typeof(Reminded));
        var builder = Host.CreateApplicationBuilder();
        builder.UseOrleans(silo => silo.UseLocalhostClustering().AddOagents());
        builder.Services.Configure<OagentsOptions>(options => options.AddEventType(EventTypes.Reminded, contract));
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<OagentsOptions>>().Value;

        Assert.Same(contract, new EventTypeMap(options.EventTypes).Get<Reminded>().JsonTypeInfo);
    }

    [Fact]
    public void APayloadTypeNamedOtherwiseInCodeThanByItsAttributeIsRefused()
    {
        var options = new OagentsOptions()
            .AddEventType("com.contoso.billing.customer-nudged.v1", TestJsonContext.Default.Reminded)
            .AddAssembly(typeof(LedgerAgent).Assembly);

        var refused = Assert.Throws<InvalidOperationException>(() => new EventTypeMap(options.EventTypes));
        Assert.Contains("a payload type has one name", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequestTypeHasAnEventTypeNameAndOneResponseTypeAndIsNoTopic()
    {
        var unnamed = Assert.Throws<InvalidOperationException>(() => RequestTypes(new OagentsOptions().AddRequestType<LedgerEntry, string>(TestJsonContext.Default.String)));
        var twice = Assert.Throws<InvalidOperationException>(
            () => RequestTypes(new OagentsOptions().AddRequestType<GetTally, string>(TestJsonContext.Default.String).AddAssembly(typeof(TallyAgent).Assembly)));
        var topic = Assert.Throws<InvalidOperationException>(() => RequestTypes(new OagentsOptions().AddOrderedTopic(AskTypes.GetTally).AddAssembly(typeof(TallyAgent).Assembly)));

        Assert.Equal(
            "Oagents.Runtime.Tests.Agents.LedgerEntry is registered as a request type, but has no event type name: give it one with [EventType], or register it with OagentsOptions.AddEventType.",
            unnamed.Message);
        Assert.Equal(
            $"Request type '{AskTypes.GetTally}' is registered with the responses System.String and Oagents.Runtime.Tests.Agents.TallyView: a request type has one response type.",
            twice.Message);
        Assert.Equal($"'{AskTypes.GetTally}' is a request type, which agents ask and never publish, so it can't be an ordered topic too.", topic.Message);
    }

    [Fact]
    public void ARequestTypeRegisteredInCodeKeepsItsResponsesJsonContract()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = TestJsonContext.Default };
        var contract = (JsonTypeInfo<TallyView>)web.GetTypeInfo(typeof(TallyView));

        var options = new OagentsOptions().AddRequestType<GetTally, TallyView>(contract).AddAssembly(typeof(TallyAgent).Assembly);

        Assert.Same(contract, RequestTypes(options).Get<GetTally, TallyView>().ResponseJsonTypeInfo);
        Assert.Throws<ArgumentException>(() => options.AddRequestType<AgentEvent, string>(TestJsonContext.Default.String));
    }

    [Fact]
    public void ATopicIsOrderedOrAStreamTopicNotBoth()
    {
        const string Topic = "com.contoso.billing.invoiced.v1";

        var ordered = Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddOrderedTopic(Topic).AddStreamTopic(Topic));
        var streamed = Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddStreamTopic(Topic).AddOrderedTopic(Topic));

        Assert.Contains("not both", ordered.Message, StringComparison.Ordinal);
        Assert.Contains("not both", streamed.Message, StringComparison.Ordinal);
    }

    private static RequestTypeMap RequestTypes(OagentsOptions options) => new(options.RequestTypes, new EventTypeMap(options.EventTypes), options.TopicOf);
}
