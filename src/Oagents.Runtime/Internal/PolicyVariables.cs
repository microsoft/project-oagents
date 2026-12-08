using System.Text.Json;
using Oagents.Expressions;

namespace Oagents.Runtime;

/// <summary>
/// The variables that policies' rules read, each with its JSON Schema: what's done (<c>operation</c>), the event's
/// attributes (<c>event</c>) and data (<c>data</c>), the agents that send and receive it (<c>sender</c>, <c>receiver</c>),
/// the event that the sender handles (<c>cause</c>), and a subscription (<c>subscription</c>).
/// </summary>
/// <remarks>
/// Every variable has a value in every evaluation, an empty object where it doesn't apply, so that a rule tests what's there
/// with <c>has()</c>, and one that reads what isn't fails, closed. <c>data</c> is the exception: it's bound only for the rules
/// that read it, where the event has JSON data, and typed by the event type's schema where the event type is registered.
/// </remarks>
internal static class PolicyVariables
{
    public const string Operation = "operation";
    public const string Event = "event";
    public const string Data = "data";
    public const string Sender = "sender";
    public const string Receiver = "receiver";
    public const string Cause = "cause";
    public const string Subscription = "subscription";

    // An event's CloudEvents attributes, but its data, as CloudEvents names them, and its other extensions.
    private static readonly JsonElement Attributes = Schema("""
        {
          "type": "object",
          "properties": {
            "id": { "type": "string" },
            "type": { "type": "string" },
            "source": { "type": "string" },
            "subject": { "type": "string" },
            "time": { "type": "string", "format": "date-time" },
            "datacontenttype": { "type": "string" },
            "dataschema": { "type": "string" },
            "correlationid": { "type": "string" },
            "causationid": { "type": "string" },
            "tenantid": { "type": "string" },
            "sessionid": { "type": "string" },
            "actor": { "type": "string" },
            "deliverat": { "type": "string", "format": "date-time" },
            "extensions": { "type": "object" }
          }
        }
        """);

    private static readonly JsonElement AgentSchema = Schema("""
        { "type": "object", "properties": { "type": { "type": "string" }, "key": { "type": "string" }, "tenant": { "type": "string" } } }
        """);

    private static readonly JsonElement SubscriptionSchema = Schema("""
        {
          "type": "object",
          "properties": {
            "kind": { "enum": ["type", "prefix", "fixed"] },
            "eventtype": { "type": "string" },
            "agenttype": { "type": "string" },
            "agentkey": { "type": "string" },
            "tenant": { "type": "string" }
          }
        }
        """);

    private static readonly JsonElement OperationSchema = Schema("""{ "enum": ["publish", "send", "ask", "receive", "subscribe"] }""");

    private static readonly JsonElement AnyData = Schema("true");

    /// <summary>Gets the variables with untyped data: of an event type that isn't registered, or for no event.</summary>
    public static ExpressionVariables Untyped { get; } = For(AnyData);

    /// <summary>Gets the evaluator that compiles and evaluates policies.</summary>
    public static CelExpressionEvaluator Evaluator { get; } = new();

    /// <summary>The variables with data typed by an event type's schema.</summary>
    public static ExpressionVariables For(JsonElement dataSchema) => new(
    [
        KeyValuePair.Create(Operation, OperationSchema),
        KeyValuePair.Create(Event, Attributes),
        KeyValuePair.Create(Data, dataSchema),
        KeyValuePair.Create(Sender, AgentSchema),
        KeyValuePair.Create(Receiver, AgentSchema),
        KeyValuePair.Create(Cause, Attributes),
        KeyValuePair.Create(Subscription, SubscriptionSchema),
    ]);

    /// <summary>The name that an operation has in rules: <c>publish</c>, <c>send</c>, <c>ask</c>, <c>receive</c> or <c>subscribe</c>.</summary>
    public static string NameOf(AgentOperations operation) => operation switch
    {
        AgentOperations.Publish => "publish",
        AgentOperations.Send => "send",
        AgentOperations.Ask => "ask",
        AgentOperations.Receive => "receive",
        AgentOperations.Subscribe => "subscribe",
        _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, "An operation is one of AgentOperations' single values."),
    };

    /// <summary>
    /// The tenant that an agent's key names, as routing keys a tenant's agents, <c>{tenant}/{subject}</c>: the key's part
    /// before its first <c>/</c>, with <c>%2F</c> and <c>%25</c> unescaped; none for a key without <c>/</c>.
    /// </summary>
    public static string? TenantOf(AgentId agent)
    {
        var separator = agent.Key.IndexOf('/', StringComparison.Ordinal);
        if (separator <= 0)
        {
            return null;
        }

        var escaped = agent.Key.AsSpan(0, separator);
        if (escaped.IndexOf('%') < 0)
        {
            return escaped.ToString();
        }

        // Each % in a part that routing escaped starts %25 or %2F: other text is the tenant's own.
        var tenant = new System.Text.StringBuilder(escaped.Length);
        for (var i = 0; i < escaped.Length; i++)
        {
            if (escaped[i] == '%' && i + 2 < escaped.Length && escaped[i + 1] == '2' && escaped[i + 2] is 'F' or '5')
            {
                tenant.Append(escaped[i + 2] == 'F' ? '/' : '%');
                i += 2;
            }
            else
            {
                tenant.Append(escaped[i]);
            }
        }

        return tenant.ToString();
    }

    // Parsed rather than deserialized, which a process that turns off reflection-based serialization couldn't.
    private static JsonElement Schema(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
