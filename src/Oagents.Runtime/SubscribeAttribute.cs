namespace Oagents;

/// <summary>Subscribes an agent type to events, so that the Oagents source generator declares the subscription.</summary>
/// <remarks>
/// <para>
/// On an agent class, it names an event type: each published event of that type goes to the agent whose key is the event's
/// subject, or, with <see cref="Key"/>, to that one agent. With <see cref="Prefix"/>, it names a prefix of event types
/// instead. On a handler, an implementation of <see cref="IHandle{TEvent}.HandleAsync"/>, it subscribes to its payload's
/// event type, which <see cref="EventTypeAttribute"/> names:
/// </para>
/// <code>
/// [Agent("billing")]
/// [Subscribe("com.contoso.orders.cancelled.v1")]
/// public sealed class BillingAgent(AgentContext context) : Agent(context), IHandle&lt;OrderPlaced&gt;, IHandle&lt;AgentEvent&gt;
/// {
///     [Subscribe]
///     public ValueTask HandleAsync(OrderPlaced order, EventContext context) { … }
///
///     public ValueTask HandleAsync(AgentEvent cancelled, EventContext context) { … }
/// }
/// </code>
/// <para>
/// It declares the subscription as <see cref="Hosting.OagentsOptions.Subscribe(Subscription)"/> does: the generator
/// registers it with its assembly's other declarations, and every process whose Oagents configuration has that assembly
/// routes with it (<see cref="Hosting.OagentsOptions.AddAssembly(System.Reflection.Assembly)"/>).
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class SubscribeAttribute : Attribute
{
    /// <summary>Subscribes a handler's agent type to the event type of the handler's payload.</summary>
    public SubscribeAttribute()
    {
    }

    /// <summary>Subscribes an agent type to an event type, or with <see cref="Prefix"/> to the event types with a prefix.</summary>
    /// <param name="eventType">
    /// The event type name, such as <c>com.contoso.orders.placed.v1</c>, or with <see cref="Prefix"/> a prefix of whole
    /// segments ending with a dot, such as <c>com.contoso.orders.</c>.
    /// </param>
    public SubscribeAttribute(string eventType) => EventType = eventType;

    /// <summary>Gets the event type name or prefix, or <see langword="null"/> on a handler, for its payload's.</summary>
    public string? EventType { get; }

    /// <summary>Gets or sets whether <see cref="EventType"/> is a prefix, which every event type that starts with it matches.</summary>
    public bool Prefix { get; set; }

    /// <summary>
    /// Gets or sets the key of the one agent that receives the events, whatever their subject, or <see langword="null"/>
    /// for the agent whose key is each event's subject.
    /// </summary>
    public string? Key { get; set; }

    /// <summary>
    /// Gets or sets the tenant whose events the subscription matches, or <see langword="null"/> for every tenant's; with a
    /// <see cref="Key"/>, only events without a tenant (<see cref="Subscription.Tenant"/>).
    /// </summary>
    public string? Tenant { get; set; }
}
