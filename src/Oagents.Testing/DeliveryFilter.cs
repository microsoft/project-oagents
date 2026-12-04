using System.Diagnostics.CodeAnalysis;
using Oagents.Runtime;
using Orleans.Durable.Messaging;

namespace Oagents.Testing;

/// <summary>Records the events that a silo's agents' inboxes accept, and fails the deliveries that the test withholds.</summary>
internal sealed class DeliveryFilter(DeliveryLog deliveries, IAgentIdResolver resolver) : IIncomingGrainCallFilter
{
    public async Task Invoke(IIncomingGrainCallContext context)
    {
        if (context.InterfaceMethod?.DeclaringType != typeof(IMessagingExtension)
            || context.Request.GetArgument(0) is not InboxMessage message
            || message.Envelope.Subject != AgentEventProtobufFormat.MediaType
            || !resolver.TryGetAgentId(context.TargetId, out var receiver)
            || !TryRead(message, out var @event))
        {
            await context.Invoke().ConfigureAwait(true);
            return;
        }

        var delivery = new Delivery(receiver, @event);
        if (deliveries.IsWithheld(delivery))
        {
            throw new InvalidOperationException($"The test withholds event '{delivery.Event.Id}' from agent '{receiver}'.");
        }

        await context.Invoke().ConfigureAwait(true);

        // The inbox accepts a message once: a delivery of one it already has is a duplicate.
        if (context.Result is DeliveryResult result && result is DeliveryResult.Accepted)
        {
            deliveries.Add(delivery);
        }
    }

    // A message that isn't an event goes on to the agent, which dead-letters it as unreadable, as it would without the test.
    private static bool TryRead(InboxMessage message, [NotNullWhen(true)] out AgentEvent? @event)
    {
        try
        {
            @event = AgentEventProtobufFormat.Deserialize(message.Envelope.Payload);
            return true;
        }
        catch (FormatException)
        {
            @event = null;
            return false;
        }
    }
}
