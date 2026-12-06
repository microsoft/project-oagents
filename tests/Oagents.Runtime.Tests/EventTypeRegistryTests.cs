using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;

namespace Oagents.Runtime.Tests;

/// <summary>The event-type registry: each event type's JSON Schema, generated from its contract, and the schema's id, which events carry.</summary>
public sealed class EventTypeRegistryTests(AgentClusterFixture fixture) : IClassFixture<AgentClusterFixture>
{
    private const string ReadingTaken = "com.contoso.sensors.reading-taken.v1";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public void EachEventTypeHasTheSchemaOfItsContract()
    {
        var eventTypes = new OagentsOptions().AddAssembly(typeof(LedgerAgent).Assembly).BuildEventTypes();

        Assert.Equal(20, eventTypes.Count);
        Assert.Equal(eventTypes.Select(eventType => eventType.Name).Order(StringComparer.Ordinal), eventTypes.Select(eventType => eventType.Name));
        Assert.True(eventTypes.TryGet(EventTypes.OrderPlaced, out var order));
        Assert.True(eventTypes.TryGet(typeof(OrderPlaced), out var sameOrder));
        Assert.Same(order, sameOrder);
        Assert.Equal((EventTypes.OrderPlaced, typeof(OrderPlaced), false), (order.Name, order.PayloadType, order.IsRequest));
        Assert.Same(TestJsonContext.Default.OrderPlaced, order.JsonTypeInfo);

        // A JSON Schema document, which names its dialect, its id and its event type, and describes the contract's JSON.
        var schema = order.Schema;
        Assert.Equal(
            ["$schema", "$id", "title", "type", "properties", "required"],
            schema.EnumerateObject().Select(property => property.Name));
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema.GetProperty("$schema").GetString());
        Assert.Equal(order.SchemaId, schema.GetProperty("$id").GetString());
        Assert.Equal(EventTypes.OrderPlaced, schema.GetProperty("title").GetString());
        Assert.Equal(["OrderId", "CustomerId", "Amount"], schema.GetProperty("properties").EnumerateObject().Select(property => property.Name));
        Assert.Equal(["OrderId", "CustomerId", "Amount"], schema.GetProperty("required").EnumerateArray().Select(name => name.GetString()));

        // The id digests the document without it, so any reader can check it.
        Assert.Matches("^urn:oagents:schema:[0-9a-f]{16}$", order.SchemaId);
        Assert.Equal(order.SchemaId, SchemaIds.Of(schema));

        Assert.Null(order.Response);
        Assert.False(eventTypes.TryGet("com.contoso.orders.lost.v1", out _));
        Assert.False(eventTypes.TryGet(typeof(LedgerEntry), out _));
    }

    [Fact]
    public void ARequestTypesResponseHasASchemaOfItsOwn()
    {
        var eventTypes = new OagentsOptions().AddAssembly(typeof(TallyAgent).Assembly).BuildEventTypes();

        Assert.True(eventTypes.TryGet(AskTypes.GetTally, out var getTally));
        Assert.True(getTally.IsRequest);
        var response = getTally.Response;
        Assert.Equal(typeof(TallyView), response.Type);
        Assert.Same(TestJsonContext.Default.TallyView, response.JsonTypeInfo);

        // Titled for its request type, so two request types with one response type have two schemas; and a reference type
        // can be null, which a handler can answer.
        var schema = response.Schema;
        Assert.Equal($"{AskTypes.GetTally} response", schema.GetProperty("title").GetString());
        Assert.Equal(["object", "null"], schema.GetProperty("type").EnumerateArray().Select(type => type.GetString()));
        Assert.Equal(response.SchemaId, schema.GetProperty("$id").GetString());
        Assert.Equal(response.SchemaId, SchemaIds.Of(schema));
        Assert.True(eventTypes.TryGet(AskTypes.PeekTally, out var peekTally));
        Assert.NotEqual(response.SchemaId, peekTally.Response!.SchemaId);

        // A value type can't be null.
        var counted = Assert.Single(
            new OagentsOptions()
                .AddEventType(AskTypes.GetTally, TestJsonContext.Default.GetTally)
                .AddRequestType<GetTally, decimal>(TestJsonContext.Default.Decimal)
                .BuildEventTypes());
        Assert.Equal("number", counted.Response!.Schema.GetProperty("type").GetString());
    }

    [Fact]
    public void TheSchemaFollowsTheContractSoItsIdChangesWithIt()
    {
        var plain = Single(TestJsonContext.Default.OrderPlaced);
        var web = Single(new TestJsonContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)).OrderPlaced);

        // Every process that registers a payload with the same contract computes the same schema, under the same id.
        Assert.Equal(plain.SchemaId, Single(TestJsonContext.Default.OrderPlaced).SchemaId);

        // Web defaults name properties in camel case, and read numbers from strings too.
        Assert.NotEqual(plain.SchemaId, web.SchemaId);
        Assert.Equal(["orderId", "customerId", "amount"], web.Schema.GetProperty("properties").EnumerateObject().Select(property => property.Name));
        Assert.Equal("number", plain.Schema.GetProperty("properties").GetProperty("Amount").GetProperty("type").GetString());
        Assert.Equal(["string", "number"], web.Schema.GetProperty("properties").GetProperty("amount").GetProperty("type").EnumerateArray().Select(type => type.GetString()));

        static EventTypeInfo Single(JsonTypeInfo<OrderPlaced> contract) =>
            Assert.Single(new OagentsOptions().AddEventType(EventTypes.OrderPlaced, contract).BuildEventTypes());
    }

    [Fact]
    public void ASchemaSaysWhatItsWritersCanWrite()
    {
        var schema = Assert.Single(new OagentsOptions().AddEventType(ReadingTaken, SchemasJsonContext.Default.Reading).BuildEventTypes()).Schema;
        var properties = schema.GetProperty("properties");

        // Properties that it doesn't declare: its extension data's, a dictionary's of any values, and a JsonObject's.
        Assert.True(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.True(properties.GetProperty("Values").GetProperty("additionalProperties").GetBoolean());
        Assert.True(properties.GetProperty("Meta").GetProperty("additionalProperties").GetBoolean());

        // The contract leaves null properties out, so they aren't required; and each number type has its range.
        Assert.Equal(["SensorId", "Values", "Total", "Celsius", "Serial", "Gain"], schema.GetProperty("required").EnumerateArray().Select(name => name.GetString()));
        Assert.Equal(((double)long.MinValue, (double)long.MaxValue), (properties.GetProperty("Total").GetProperty("minimum").GetDouble(), properties.GetProperty("Total").GetProperty("maximum").GetDouble()));
        Assert.False(properties.GetProperty("Celsius").TryGetProperty("minimum", out _));
        Assert.Equal((0d, (double)UInt128.MaxValue), (properties.GetProperty("Serial").GetProperty("minimum").GetDouble(), properties.GetProperty("Serial").GetProperty("maximum").GetDouble()));

        // Bounds beyond 2^53 are the doubles they round to, which I-JSON, and so RFC 8785 in every language, takes.
        Assert.Equal("9.223372036854776E+18", properties.GetProperty("Total").GetProperty("maximum").GetRawText());
        Assert.Equal((-65504d, 65504d), (properties.GetProperty("Gain").GetProperty("minimum").GetDouble(), properties.GetProperty("Gain").GetProperty("maximum").GetDouble()));

        // A property's own condition leaves it out too.
        var tally = Assert.Single(new OagentsOptions().AddEventType(ReadingTaken, TallyJsonContext.Default.Tally).BuildEventTypes()).Schema;
        Assert.Equal(["SensorId"], tally.GetProperty("required").EnumerateArray().Select(name => name.GetString()));
    }

    [Fact]
    public void AContractThatNoSchemaDescribesIsRefused()
    {
        var preserving = new TestJsonContext(new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve }).OrderPlaced;

        var exception = Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddEventType(EventTypes.OrderPlaced, preserving).BuildEventTypes());
        Assert.Contains($"Event type '{EventTypes.OrderPlaced}' has no JSON Schema", exception.Message, StringComparison.Ordinal);

        // JSON has no NaN, so a default of NaN can't be written in a schema.
        var calibrated = Assert.Throws<InvalidOperationException>(() => new OagentsOptions().AddEventType(ReadingTaken, SchemasJsonContext.Default.Calibration).BuildEventTypes());
        Assert.Contains($"Event type '{ReadingTaken}' has no JSON Schema", calibrated.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistrationsThatConflictAreRefusedAsAHostRefusesThem()
    {
        var options = new OagentsOptions()
            .AddEventType(EventTypes.OrderPlaced, TestJsonContext.Default.OrderPlaced)
            .AddEventType(EventTypes.OrderPlaced, TestJsonContext.Default.InvoiceIssued);

        Assert.Throws<InvalidOperationException>(options.BuildEventTypes);
    }

    [Fact]
    public async Task EventsCreatedFromPayloadsCarryTheirSchemasId()
    {
        var cluster = fixture.Cluster;
        var client = cluster.Client.ServiceProvider.GetRequiredService<IEventTypes>();
        var silo = cluster.Cluster.Silos[0].ServiceProvider.GetRequiredService<IEventTypes>();
        Assert.Equal(client.Select(eventType => (eventType.Name, eventType.SchemaId)), silo.Select(eventType => (eventType.Name, eventType.SchemaId)));
        string SchemaOf(string eventType) => client.TryGet(eventType, out var info) ? info.SchemaId : throw new KeyNotFoundException(eventType);

        // From the client, and from an agent's handler, published and sent.
        await cluster.Agents.SendAsync(new AgentId("billing", "schemas"), new OrderPlaced("o-s", "schemas", 5m), CancellationToken);
        var order = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == new AgentId("billing", "schemas"), cancellationToken: CancellationToken);
        var published = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == new AgentId("ledger", "schemas"), cancellationToken: CancellationToken);
        var sent = await cluster.Deliveries.WaitForAsync(delivery => delivery.Receiver == new AgentId("audit", "schemas"), cancellationToken: CancellationToken);
        Assert.Equal(SchemaOf(EventTypes.OrderPlaced), order.Event.DataSchema);
        Assert.Equal(SchemaOf(EventTypes.InvoiceIssued), published.Event.DataSchema);
        Assert.Equal(SchemaOf(EventTypes.InvoiceIssued), sent.Event.DataSchema);

        // An event passed in its envelope keeps what it has.
        await cluster.Agents.SendAsync(
            new AgentId("audit", "schemas"),
            new AgentEvent { Id = "as-is", Source = "https://ops.contoso.com", Type = EventTypes.Reminded, DataContentType = AgentEvent.JsonContentType, Data = "{\"Note\":\"as is\"}"u8.ToArray() },
            CancellationToken);
        Assert.Null((await cluster.Deliveries.WaitForAsync(delivery => delivery.Event.Id == "as-is", cancellationToken: CancellationToken)).Event.DataSchema);
    }
}

public sealed record Reading(string SensorId, Dictionary<string, object> Values, JsonObject? Meta, string? Note, long Total, double Celsius, UInt128 Serial, Half Gain)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed record Calibration(string SensorId, double Offset = double.NaN);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Reading))]
[JsonSerializable(typeof(Calibration))]
internal sealed partial class SchemasJsonContext : JsonSerializerContext;

public sealed record Tally(
    string SensorId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Count,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label);

[JsonSerializable(typeof(Tally))]
internal sealed partial class TallyJsonContext : JsonSerializerContext;
