using System.Diagnostics.CodeAnalysis;

namespace Oagents.Runtime;

/// <summary>Makes a payload of one event type into one of the next version's, which agents that handle only that one take.</summary>
internal abstract class Upcaster
{
    public abstract Type From { get; }

    public abstract Type To { get; }

    /// <summary>Upcasts a payload of <see cref="From"/>.</summary>
    /// <exception cref="InvalidOperationException">The upcaster returned null.</exception>
    public abstract object Apply(object previous);
}

internal sealed class Upcaster<TPrevious, TNext>(Func<TPrevious, TNext> upcast) : Upcaster
    where TPrevious : notnull
    where TNext : notnull
{
    public override Type From => typeof(TPrevious);

    public override Type To => typeof(TNext);

    public override object Apply(object previous) =>
        upcast((TPrevious)previous) ?? throw new InvalidOperationException($"The upcaster from {typeof(TPrevious)} to {typeof(TNext)} returned null.");
}

/// <summary>
/// The registered upcasters, as chains of versions: each event type upcasts to one other at most, and no chain comes back to
/// a version it passed.
/// </summary>
internal sealed class UpcasterMap
{
    private readonly Dictionary<EventType, (EventType Next, Upcaster Upcaster)> _next = [];

    /// <exception cref="InvalidOperationException">
    /// An upcaster's payload types have no event type names, are request types, or are one; an event type upcasts to two
    /// others; or a chain comes back to a version it passed.
    /// </exception>
    public UpcasterMap(IEnumerable<Upcaster> upcasters, EventTypeMap eventTypes, RequestTypeMap requestTypes)
    {
        foreach (var upcaster in upcasters)
        {
            var previous = Named(upcaster.From, upcaster, eventTypes);
            var next = Named(upcaster.To, upcaster, eventTypes);
            if (previous == next)
            {
                throw new InvalidOperationException($"{upcaster.From} is registered to upcast to itself: an upcaster makes an event type's payload into the next version's.");
            }

            if (requestTypes.IsRequest(previous.Name) || requestTypes.IsRequest(next.Name))
            {
                throw new InvalidOperationException(
                    $"'{previous.Name}' is registered to upcast to '{next.Name}', but request types aren't upcast: an asker reads the response of the request type it asks, so ask the next version's request type instead.");
            }

            if (_next.TryGetValue(previous, out var known))
            {
                // Registered again, such as by two assemblies of agents that handle the next version, it keeps its first upcaster.
                if (known.Next != next)
                {
                    throw new InvalidOperationException(
                        $"'{previous.Name}' is registered to upcast to '{known.Next.Name}' and to '{next.Name}': an event type upcasts to its next version only, which upcasts to the one after it.");
                }

                continue;
            }

            _next.Add(previous, (next, upcaster));
        }

        foreach (var start in _next.Keys)
        {
            var passed = new HashSet<EventType> { start };
            for (var current = _next[start].Next; _next.TryGetValue(current, out var step); current = step.Next)
            {
                if (!passed.Add(current))
                {
                    throw new InvalidOperationException(
                        $"The upcasters from '{start.Name}' come back to '{current.Name}': each version upcasts to a later one, so a chain of versions ends.");
                }
            }
        }
    }

    /// <summary>Gets the first version up the chain from an event type that an agent handles, if any.</summary>
    public bool TryFind(EventType eventType, object agent, [NotNullWhen(true)] out EventType? handled)
    {
        for (var current = eventType; _next.TryGetValue(current, out var step);)
        {
            current = step.Next;
            if (current.CanHandle(agent))
            {
                handled = current;
                return true;
            }
        }

        handled = null;
        return false;
    }

    /// <summary>Upcasts a payload of an event type up its chain, to a version that <see cref="TryFind"/> found.</summary>
    /// <exception cref="Exception">An upcaster threw, or returned null.</exception>
    public object Upcast(EventType eventType, object payload, EventType handled)
    {
        for (var current = eventType; current != handled;)
        {
            var step = _next[current];
            payload = step.Upcaster.Apply(payload);
            current = step.Next;
        }

        return payload;
    }

    private static EventType Named(Type payloadType, Upcaster upcaster, EventTypeMap eventTypes) =>
        eventTypes.TryGet(payloadType, out var eventType)
            ? eventType
            : throw new InvalidOperationException(
                $"{upcaster.From} is registered to upcast to {upcaster.To}, but {payloadType} has no event type name: give it one with [EventType], or register it with OagentsOptions.AddEventType.");
}
