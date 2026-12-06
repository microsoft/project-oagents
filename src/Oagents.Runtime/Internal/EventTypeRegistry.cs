using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace Oagents.Runtime;

/// <summary>
/// The registered event types with their JSON Schemas, and request types' responses with theirs, which it generates when it's
/// built, with the configuration's other checks: so a contract that no schema describes fails there, rather than at the first
/// event of its type.
/// </summary>
internal sealed class EventTypeRegistry : IEventTypes
{
    private readonly EventTypeInfo[] _all;
    private readonly Dictionary<string, EventTypeInfo> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, EventTypeInfo> _byPayloadType = [];

    /// <exception cref="InvalidOperationException">An event type's contract can't be described by a JSON Schema.</exception>
    public EventTypeRegistry(EventTypeMap eventTypes, RequestTypeMap requestTypes)
    {
        foreach (var eventType in eventTypes.All)
        {
            var schema = eventType.Schema;
            ResponseTypeInfo? response = null;
            if (requestTypes.TryGet(eventType.Name, out var requestType))
            {
                var responseSchema = requestType.ResponseSchema;
                response = new ResponseTypeInfo(requestType.ResponseType, requestType.ResponseContract, responseSchema.Document, responseSchema.Id);
            }

            var info = new EventTypeInfo(
                eventType.Name,
                eventType.PayloadType,
                eventType.Contract,
                schema.Document,
                schema.Id,
                response);
            _byName.Add(info.Name, info);
            _byPayloadType.Add(info.PayloadType, info);
        }

        _all = [.. _byName.Values.OrderBy(info => info.Name, StringComparer.Ordinal)];
    }

    public int Count => _all.Length;

    public bool TryGet(string eventType, [NotNullWhen(true)] out EventTypeInfo? info) => _byName.TryGetValue(eventType, out info);

    public bool TryGet(Type payloadType, [NotNullWhen(true)] out EventTypeInfo? info) => _byPayloadType.TryGetValue(payloadType, out info);

    public IEnumerator<EventTypeInfo> GetEnumerator() => ((IEnumerable<EventTypeInfo>)_all).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
