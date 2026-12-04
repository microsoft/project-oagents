namespace Oagents;

/// <summary>Names the event type of a payload type (ADR-0020), so that the Oagents source generator registers it.</summary>
/// <remarks>
/// <para>
/// An assembly that references the Oagents runtime registers, with the generator, every payload type with this attribute
/// that it declares, and those its agents handle, wherever they're declared:
/// </para>
/// <code>
/// [EventType("com.contoso.orders.placed.v1")]
/// public sealed record OrderPlaced(string OrderId, decimal Total);
///
/// [JsonSerializable(typeof(OrderPlaced))]
/// public sealed partial class OrdersJsonContext : JsonSerializerContext;
/// </code>
/// <para>
/// A payload's JSON contract comes from the <see cref="System.Text.Json.Serialization.JsonSerializerContext"/> of its own
/// assembly that lists it with <see cref="System.Text.Json.Serialization.JsonSerializableAttribute"/>, so that every
/// process reads and writes its events alike. Every assembly that registers the payload must be able to use that context:
/// make it public when other assemblies handle the payload. When more than one context lists the payload,
/// <see cref="JsonContext"/> names the one.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class EventTypeAttribute : Attribute
{
    /// <summary>Names the event type of the payload type.</summary>
    /// <param name="name">
    /// The event type name: reverse DNS, a dot-separated name ending in a past-tense verb, and the major version, such as
    /// <c>com.contoso.orders.placed.v1</c>.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="name"/> isn't an event type name.</exception>
    public EventTypeAttribute(string name)
    {
        if (!EventTypeName.IsValid(name))
        {
            throw new ArgumentException(
                $"'{name}' isn't an event type name: use reverse DNS, a name ending in a past-tense verb, and the major version, such as 'com.contoso.orders.placed.v1'.",
                nameof(name));
        }

        Name = name;
    }

    /// <summary>Gets the event type name.</summary>
    public string Name { get; }

    /// <summary>
    /// Gets or sets the <see cref="System.Text.Json.Serialization.JsonSerializerContext"/> with the payload's contract, among
    /// those of the payload's assembly that list it, or <see langword="null"/> for the only one that does.
    /// </summary>
    public Type? JsonContext { get; set; }
}
