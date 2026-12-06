using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Oagents;

/// <summary>
/// The event types that a silo or client registered, with their JSON Schemas: the event-type registry. Every process that
/// registers an event type alike has the same schema for it, under the same id.
/// </summary>
/// <remarks>
/// <para>
/// Each event type's schema is generated from its payload's JSON contract, so that it describes the JSON that the contract
/// reads and writes: its naming policy, number handling, nullability and converters. The runtime puts the schema's id in
/// every event it creates from a payload, as the event's <see cref="AgentEvent.DataSchema"/>, so that a reader in any language
/// can tell which schema its data follows.
/// </para>
/// <para>
/// A silo's or client's services have the registry of the event types it registered, those that its agents' assemblies
/// declare with attributes included. <c>OagentsOptions.BuildEventTypes</c> builds one without a host, for tools and tests,
/// such as a test that checks the schemas' compatibility with those recorded before (<c>Oagents.Testing</c>).
/// </para>
/// </remarks>
public interface IEventTypes : IReadOnlyCollection<EventTypeInfo>
{
    /// <summary>Gets an event type by its name.</summary>
    /// <param name="eventType">The event type name.</param>
    /// <param name="info">The event type, if it's registered.</param>
    /// <returns>Whether the event type is registered.</returns>
    bool TryGet(string eventType, [NotNullWhen(true)] out EventTypeInfo? info);

    /// <summary>Gets the event type of a payload type.</summary>
    /// <param name="payloadType">The payload type.</param>
    /// <param name="info">The event type, if the payload type is registered.</param>
    /// <returns>Whether the payload type is registered.</returns>
    bool TryGet(Type payloadType, [NotNullWhen(true)] out EventTypeInfo? info);
}

/// <summary>
/// A registered event type: its name, its payload's type and JSON contract, and its JSON Schema; and for a request type, its
/// response's.
/// </summary>
public sealed class EventTypeInfo
{
    internal EventTypeInfo(string name, Type payloadType, JsonTypeInfo jsonTypeInfo, JsonElement schema, string schemaId, ResponseTypeInfo? response)
    {
        Name = name;
        PayloadType = payloadType;
        JsonTypeInfo = jsonTypeInfo;
        Schema = schema;
        SchemaId = schemaId;
        Response = response;
    }

    /// <summary>Gets the event type name, such as <c>com.contoso.orders.placed.v1</c>.</summary>
    public string Name { get; }

    /// <summary>Gets the payload type.</summary>
    public Type PayloadType { get; }

    /// <summary>Gets the payload's JSON contract, which reads and writes the events' data.</summary>
    public JsonTypeInfo JsonTypeInfo { get; }

    /// <summary>
    /// Gets the event type's JSON Schema (2020-12), generated from the payload's JSON contract: a document whose
    /// <c>$id</c> is <see cref="SchemaId"/> and whose <c>title</c> is <see cref="Name"/>.
    /// </summary>
    public JsonElement Schema { get; }

    /// <summary>
    /// Gets the schema's id, which the events that the runtime creates from payloads of this type carry as their
    /// <see cref="AgentEvent.DataSchema"/>: <c>urn:oagents:schema:</c> and the first 16 hexadecimal digits of the SHA-256 of
    /// the schema's canonical form (RFC 8785), without its <c>$id</c>.
    /// </summary>
    /// <remarks>
    /// The id names the schema's content, so every process computes the same id for the same schema, and a change to the
    /// payload's contract that changes its schema, even a compatible one, changes the id.
    /// </remarks>
    public string SchemaId { get; }

    /// <summary>Gets a value indicating whether the event type is a request type, which agents ask, and never publish nor send.</summary>
    [MemberNotNullWhen(true, nameof(Response))]
    public bool IsRequest => Response is not null;

    /// <summary>Gets the response of a request type, which agents answer it with; or <see langword="null"/> for an event type.</summary>
    public ResponseTypeInfo? Response { get; }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>The response of a request type: its type and JSON contract, and its JSON Schema.</summary>
public sealed class ResponseTypeInfo
{
    internal ResponseTypeInfo(Type type, JsonTypeInfo jsonTypeInfo, JsonElement schema, string schemaId)
    {
        Type = type;
        JsonTypeInfo = jsonTypeInfo;
        Schema = schema;
        SchemaId = schemaId;
    }

    /// <summary>Gets the response's type.</summary>
    public Type Type { get; }

    /// <summary>Gets the response's JSON contract, which writes the answers and reads them.</summary>
    public JsonTypeInfo JsonTypeInfo { get; }

    /// <summary>
    /// Gets the response's JSON Schema (2020-12), generated from its JSON contract as an event type's is: a document whose
    /// <c>$id</c> is <see cref="SchemaId"/> and whose <c>title</c> is the request type's name and <c>response</c>. A response of a
    /// reference type can be null, which a request's handler can answer.
    /// </summary>
    public JsonElement Schema { get; }

    /// <summary>Gets the schema's id: <c>urn:oagents:schema:</c> and the digest of its content, as an event type's schema's is.</summary>
    public string SchemaId { get; }
}
