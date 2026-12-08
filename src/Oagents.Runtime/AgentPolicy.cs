using Oagents.Expressions;
using Oagents.Runtime;

namespace Oagents;

/// <summary>
/// A rule, in CEL, that an operation must meet: who may publish, send, ask, receive or subscribe what (ADR-0012). Every
/// policy that applies to an operation must allow it; one that can't be evaluated on what it reads denies it, so policies
/// fail closed.
/// </summary>
/// <remarks>
/// <para>Rules read these variables, which have a value in every evaluation but <c>data</c> (CEL, ADR-0006):</para>
/// <list type="table">
/// <item><term><c>operation</c></term><description><c>publish</c>, <c>send</c>, <c>ask</c>, <c>receive</c> or <c>subscribe</c>.</description></item>
/// <item><term><c>event</c></term><description>
/// The event's attributes, as CloudEvents names them: <c>id</c>, <c>type</c>, <c>source</c>, <c>subject</c>, <c>time</c>,
/// <c>datacontenttype</c>, <c>dataschema</c>, <c>correlationid</c>, <c>causationid</c>, <c>tenantid</c>, <c>sessionid</c>,
/// <c>actor</c> and <c>deliverat</c>, those it has; and <c>extensions</c>, a map of its other extension attributes. For an
/// ask, the request's. Empty for a subscription.
/// </description></item>
/// <item><term><c>data</c></term><description>
/// The event's data, where it's JSON, typed by its event type's JSON Schema where the type is registered. Without JSON data,
/// and for a subscription, it has no value, so a rule that reads it denies: <see cref="EventTypes"/> says which events have it.
/// </description></item>
/// <item><term><c>sender</c></term><description>
/// The agent that publishes, sends or asks, with its <c>type</c>, <c>key</c> and <c>tenant</c>: the tenant that its key names,
/// as routing keys a tenant's agents (<c>{tenant}/{subject}</c>), if it has a <c>/</c>. Empty for a client; and where an agent
/// receives, which doesn't know who sent what it receives: an event's <c>source</c> says who published it, and can be
/// forwarded as it is.
/// </description></item>
/// <item><term><c>receiver</c></term><description>The agent that an event is sent to, a request asked, or that receives either. Empty for a publish and a subscription.</description></item>
/// <item><term><c>cause</c></term><description>The attributes of the event or the request that the sending agent handles. Empty for a client, and where an agent receives.</description></item>
/// <item><term><c>subscription</c></term><description>
/// A subscription made at run time: its <c>kind</c> (<c>type</c>, <c>prefix</c> or <c>fixed</c>), <c>eventtype</c> (or prefix),
/// <c>agenttype</c>, <c>agentkey</c> and <c>tenant</c>. Empty for the other operations.
/// </description></item>
/// </list>
/// <para>
/// A field that a value lacks is an error unless the rule asks <c>has()</c> first, and an error denies: so a rule written
/// for one operation denies the others whose values lack what it reads, and <see cref="Operations"/> says which it's for.
/// </para>
/// </remarks>
public sealed class AgentPolicy
{
    /// <summary>The longest name that a policy can have.</summary>
    public const int MaxNameLength = 253;

    private readonly string? _match;
    private readonly IReadOnlyList<string> _eventTypes = [];
    private readonly CompiledExpression? _compiledMatch;

    /// <summary>Initializes a policy.</summary>
    /// <param name="name">
    /// The policy's name, which denials and metrics name: ASCII letters, digits, <c>.</c>, <c>-</c> and <c>_</c>, at most
    /// <see cref="MaxNameLength"/>.
    /// </param>
    /// <param name="operations">The operations that it applies to.</param>
    /// <param name="rule">A CEL expression that's true where the policy allows the operation.</param>
    /// <exception cref="ArgumentException">The name isn't one, there's no operation, or the rule doesn't compile to a boolean.</exception>
    public AgentPolicy(string name, AgentOperations operations, string rule)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        if (name.Length is 0 or > MaxNameLength || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
        {
            throw new ArgumentException(
                $"'{name}' can't name a policy: a policy's name has 1 to {MaxNameLength} ASCII letters, digits, '.', '-' and '_'.",
                nameof(name));
        }

        if (operations == AgentOperations.None || (operations & ~AgentOperations.All) != 0)
        {
            throw new ArgumentException($"Policy '{name}' has operations {operations}: a policy applies to some of AgentOperations' values.", nameof(operations));
        }

        Name = name;
        Operations = operations;
        Rule = rule;
        CompiledRule = Compile(name, "rule", rule, nameof(rule));
    }

    /// <summary>
    /// Gets the policy that keeps agents' events within their tenants (P1-05's routing does for publishing): an agent that
    /// handles a tenant's event publishes, sends and asks only that tenant's; and an agent whose key names a tenant, as
    /// routing keys a tenant's agents (<c>{tenant}/{subject}</c>), receives, is sent and is asked only that tenant's.
    /// </summary>
    /// <remarks>
    /// With it, a key with a <c>/</c> is a tenant's: the part before the <c>/</c> names the tenant. A shared agent, whose key
    /// has none, such as <c>default</c>, takes every tenant's events, and its own events carry the tenant of what it handles.
    /// </remarks>
    public static AgentPolicy TenantIsolation { get; } = new(
        "oagents.tenant-isolation",
        AgentOperations.Publish | AgentOperations.Send | AgentOperations.Ask | AgentOperations.Receive,
        """
        (!has(cause.tenantid) || (has(event.tenantid) && event.tenantid == cause.tenantid))
        && (!has(receiver.tenant) || (has(event.tenantid) && event.tenantid == receiver.tenant))
        """)
    {
        Message = "An agent that handles a tenant's event publishes, sends and asks only that tenant's, and an agent whose key names a tenant receives only that tenant's events and requests.",
    };

    /// <summary>Gets the policy's name.</summary>
    public string Name { get; }

    /// <summary>Gets the operations that the policy applies to.</summary>
    public AgentOperations Operations { get; }

    /// <summary>Gets the CEL expression that's true where the policy allows the operation.</summary>
    public string Rule { get; }

    /// <summary>
    /// Gets a CEL expression, on the same variables, that's true where the policy applies: elsewhere it allows what it would
    /// otherwise judge. One that can't be evaluated denies, as the rule does. Null for everywhere.
    /// </summary>
    /// <exception cref="ArgumentException">The expression doesn't compile to a boolean.</exception>
    public string? Match
    {
        get => _match;
        init
        {
            _compiledMatch = value is null ? null : Compile(Name, "match", value, nameof(Match));
            _match = value;
        }
    }

    /// <summary>Gets what a denial says, for whoever is denied; null for one that names the policy and its rule.</summary>
    public string? Message { get; init; }

    /// <summary>
    /// Gets the event types that the policy applies to: event type names, and prefixes of whole segments ending with a dot,
    /// such as <c>com.contoso.billing.</c>. A subscription's type or prefix is in scope where it overlaps them. Empty for every
    /// type.
    /// </summary>
    /// <remarks>
    /// A rule that reads <c>data</c> is typed by each registered event type's schema in the policy's scope, as the runtime
    /// starts, which fails if it doesn't compile for one: so a policy that reads data names its types.
    /// </remarks>
    /// <exception cref="ArgumentException">An entry is neither an event type name nor a prefix.</exception>
    public IReadOnlyList<string> EventTypes
    {
        get => _eventTypes;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            foreach (var eventType in value)
            {
                if (eventType is null || !(EventTypeName.IsValid(eventType) || EventTypeName.IsValidPrefix(eventType)))
                {
                    throw new ArgumentException(
                        $"Policy '{Name}' names '{eventType}' among its event types, which is neither an event type name, such as 'com.contoso.invoices.approved.v1', nor a prefix of whole segments ending with a dot, such as 'com.contoso.invoices.'.",
                        nameof(EventTypes));
                }
            }

            _eventTypes = [.. value];
        }
    }

    /// <summary>Gets the rule, compiled with untyped data: for the event types that aren't registered, and subscriptions.</summary>
    internal CompiledExpression CompiledRule { get; }

    /// <summary>Gets the match, compiled with untyped data; null for none.</summary>
    internal CompiledExpression? CompiledMatch => _compiledMatch;

    /// <summary>Gets whether the rule or the match reads the event's data, which is then typed by its event type's schema.</summary>
    internal bool ReadsData =>
        CompiledRule.References.Contains(PolicyVariables.Data) || (_compiledMatch?.References.Contains(PolicyVariables.Data) ?? false);

    /// <summary>Gets whether the policy applies to an event type, or to a subscription's type or prefix, which overlap it.</summary>
    internal bool Covers(string eventType) =>
        _eventTypes.Count == 0 || _eventTypes.Any(scope =>
            scope == eventType
            || (scope.EndsWith('.') && eventType.StartsWith(scope, StringComparison.Ordinal))
            || (eventType.EndsWith('.') && scope.StartsWith(eventType, StringComparison.Ordinal)));

    /// <inheritdoc />
    public override string ToString() => Name;

    /// <summary>
    /// Compiles the policy's rule or match against variables, and checks that it's a boolean: with untyped data, or with the
    /// data of a registered event type, typed by its schema.
    /// </summary>
    /// <returns>The compiled expression; or, for an error, null and the error.</returns>
    internal static (CompiledExpression? Compiled, string? Error) Compile(
        string name, string part, string expression, ExpressionVariables variables, string? eventType = null)
    {
        var compiled = PolicyVariables.Evaluator.Compile(expression, variables);
        var where = eventType is null ? string.Empty : $" for event type '{eventType}', whose JSON Schema types its data";
        if (!compiled.Succeeded)
        {
            return (null, $"Policy '{name}' has a {part} that doesn't compile{where}: {string.Join("; ", compiled.Errors)}");
        }

        return compiled.ResultType is "bool" or "dyn"
            ? (compiled, null)
            : (null, $"Policy '{name}' has a {part} of type {compiled.ResultType}{where}: it's a boolean, true where the policy {(part == "rule" ? "allows" : "applies")}.");
    }

    private static CompiledExpression Compile(string name, string part, string expression, string parameter)
    {
        var (compiled, error) = Compile(name, part, expression, PolicyVariables.Untyped);
        return compiled ?? throw new ArgumentException(error, parameter);
    }
}
