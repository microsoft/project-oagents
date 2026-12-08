using System.Buffers;
using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Oagents.Expressions;
using Oagents.Hosting;

namespace Oagents.Runtime;

/// <summary>A policy's denial of an operation: the policy's name, and why.</summary>
internal sealed record PolicyDenial(string Policy, string Reason);

/// <summary>
/// The process's policies (ADR-0012): every one that applies to an operation must allow it, and one that can't be evaluated
/// on what it reads denies it. Each event type's policies are compiled once, as the type is first seen: with its data typed by
/// its JSON Schema, where the type is registered and a policy in its scope reads data; and with untyped data otherwise. An
/// operation's variables are bound once, for all of its policies, and its data only for the policies that read it.
/// </summary>
internal sealed class AgentPolicies
{
    // The unregistered event types whose policies are kept, rather than found again for each event: anything can name one.
    private const int MostUnregistered = 1024;

    // A thread's checks write their variables in one buffer, which it keeps unless a large payload grew it.
    private const int LargestKeptBuffer = 64 * 1024;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? t_buffer;

    [ThreadStatic]
    private static Utf8JsonWriter? t_writer;

    private readonly AgentPolicy[] _policies;
    private readonly EventTypeMap _eventTypes;
    private readonly ConcurrentDictionary<string, Scope> _scopes = new(StringComparer.Ordinal);
    private int _unregistered;

    public AgentPolicies(IReadOnlyList<AgentPolicy> policies, EventTypeMap eventTypes)
    {
        _policies = [.. policies];
        _eventTypes = eventTypes;
        Operations = _policies.Aggregate(AgentOperations.None, static (all, policy) => all | policy.Operations);
    }

    /// <summary>Gets the operations that some policy applies to: none, when the process has no policy.</summary>
    public AgentOperations Operations { get; }

    /// <summary>Checks an operation on an event against the policies that apply to it.</summary>
    /// <param name="operation">The operation: publish, send, ask or receive.</param>
    /// <param name="event">The event, or the request.</param>
    /// <param name="sender">The agent that publishes, sends or asks; null for a client, and where an agent receives.</param>
    /// <param name="receiver">The agent that the event is sent to, the request asked, or that receives either.</param>
    /// <param name="cause">The event or the request that the sending agent handles.</param>
    /// <returns>The first policy's denial; null where every policy allows the operation.</returns>
    public PolicyDenial? Check(AgentOperations operation, AgentEvent @event, AgentId? sender, AgentId? receiver, AgentEvent? cause)
    {
        if ((Operations & operation) == 0)
        {
            return null;
        }

        var scope = ScopeOf(@event.Type);
        return (scope.Operations & operation) == 0
            ? null
            : Evaluate(scope, new Values(operation, @event, sender, receiver, cause, Subscription: null));
    }

    /// <summary>Checks a subscription made at run time against the policies that apply to its event type or prefix.</summary>
    /// <returns>The first policy's denial; null where every policy allows the subscription.</returns>
    public PolicyDenial? Check(Subscription subscription)
    {
        if ((Operations & AgentOperations.Subscribe) == 0)
        {
            return null;
        }

        // Subscribing is rare, and a prefix names no event type: the policies in scope are found each time.
        var scope = Untyped(subscription.EventType);
        return (scope.Operations & AgentOperations.Subscribe) == 0
            ? null
            : Evaluate(scope, new Values(AgentOperations.Subscribe, Event: null, Sender: null, Receiver: null, Cause: null, subscription));
    }

    /// <summary>The variables of a registered event type's policies, with its data typed by its schema; or why there are none.</summary>
    internal static (ExpressionVariables? Variables, string? Error) VariablesOf(EventType eventType)
    {
        try
        {
            return (PolicyVariables.For(eventType.Schema.Document), null);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return (null, $"its data can't be typed by the event type's JSON Schema: {exception.Message}");
        }
    }

    /// <summary>Compiles a policy's rule and match for a registered event type, with its data typed by the type's schema.</summary>
    internal static CompiledPolicy CompileFor(AgentPolicy policy, ExpressionVariables variables, string eventType)
    {
        var (rule, error) = AgentPolicy.Compile(policy.Name, "rule", policy.Rule, variables, eventType);
        var (match, matchError) = policy.Match is { } expression
            ? AgentPolicy.Compile(policy.Name, "match", expression, variables, eventType)
            : (null, null);
        return new CompiledPolicy(policy, match, rule, error ?? matchError);
    }

    private static PolicyDenial? Evaluate(Scope scope, Values values)
    {
        BoundVariables? bound = null;
        foreach (var compiled in scope.Policies)
        {
            var policy = compiled.Policy;
            if ((policy.Operations & values.Operation) == 0)
            {
                continue;
            }

            if (compiled.Error is { } error)
            {
                return new PolicyDenial(policy.Name, $"Policy '{policy.Name}' denies it, since it can't be evaluated: {error}");
            }

            if (bound is null)
            {
                try
                {
                    bound = Bind(scope.Variables, scope.PlanFor(values.Operation), values);
                }
                catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
                {
                    return new PolicyDenial(policy.Name, $"Policy '{policy.Name}' denies it, since what it reads can't be bound: {exception.Message}");
                }
            }

            if (compiled.Match is { } match)
            {
                var applies = PolicyVariables.Evaluator.Evaluate(match, bound);
                if (applies.IsFalse)
                {
                    continue;
                }

                if (!applies.IsTrue)
                {
                    return new PolicyDenial(policy.Name, $"Policy '{policy.Name}' denies it, since its match, {policy.Match}, can't be evaluated: {applies.Error ?? $"it gives {applies}, which isn't a boolean"}");
                }
            }

            var result = PolicyVariables.Evaluator.Evaluate(compiled.Rule!, bound);
            if (result.IsTrue)
            {
                continue;
            }

            return new PolicyDenial(policy.Name, result.IsFalse
                ? $"Policy '{policy.Name}' denies it: {policy.Message ?? $"its rule, {policy.Rule}, doesn't hold."}"
                : $"Policy '{policy.Name}' denies it, since its rule, {policy.Rule}, can't be evaluated: {result.Error ?? $"it gives {result}, which isn't a boolean"}");
        }

        return null;
    }

    // The variables that the policies read, with only the fields of each that they select, are written as one JSON document,
    // which the expression engine binds by their schemas: the data among them, if it's JSON, with only its properties that they
    // select, so a large payload isn't read whole for a field. Data that isn't JSON has no value, so a rule that reads it denies.
    private static BoundVariables Bind(ExpressionVariables variables, Plan plan, Values values)
    {
        var buffer = t_buffer ??= new ArrayBufferWriter<byte>(512);
        buffer.ResetWrittenCount();
        var writer = t_writer ??= new Utf8JsonWriter(buffer);
        writer.Reset(buffer);
        try
        {
            writer.WriteStartObject();
            if (plan.Operation)
            {
                writer.WriteString(PolicyVariables.Operation, PolicyVariables.NameOf(values.Operation));
            }

            WriteAttributes(writer, PolicyVariables.Event, values.Event, plan.Event);
            WriteAgent(writer, PolicyVariables.Sender, values.Sender, plan.Sender);
            WriteAgent(writer, PolicyVariables.Receiver, values.Receiver, plan.Receiver);
            WriteAttributes(writer, PolicyVariables.Cause, values.Cause, plan.Cause);
            WriteSubscription(writer, values.Subscription, plan.Subscription);
            if (plan.Data is { } selection)
            {
                WriteData(writer, values.Event, selection);
            }

            writer.WriteEndObject();
            writer.Flush();

            // The document reads the buffer, and the bound values hold no reference to the document. Data that's as deep as a
            // document can be is one deeper here.
            using var document = JsonDocument.Parse(buffer.WrittenMemory, new JsonDocumentOptions { MaxDepth = 65 });
            var json = new Dictionary<string, JsonElement>(8, StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                json[property.Name] = property.Value;
            }

            return PolicyVariables.Evaluator.Bind(variables, json);
        }
        finally
        {
            // A thread keeps a buffer for its checks, but not one that a large payload grew.
            if (buffer.Capacity > LargestKeptBuffer)
            {
                (t_buffer, t_writer) = (null, null);
            }
        }
    }

    // An event's attributes as CloudEvents names them, and its extensions in their JSON form: those that the policies select,
    // and an empty object for no event.
    private static void WriteAttributes(Utf8JsonWriter writer, string variable, AgentEvent? @event, Selection? selection)
    {
        if (selection is null)
        {
            return;
        }

        writer.WriteStartObject(variable);
        if (@event is not null)
        {
            WriteSelected(writer, selection, "id", @event.Id);
            WriteSelected(writer, selection, "type", @event.Type);
            WriteSelected(writer, selection, "source", @event.Source);
            WriteSelected(writer, selection, "subject", @event.Subject);
            if (@event.Time is { } time && selection.Includes("time"))
            {
                writer.WriteString("time", time);
            }

            WriteSelected(writer, selection, "datacontenttype", @event.DataContentType);
            WriteSelected(writer, selection, "dataschema", @event.DataSchema);
            WriteSelected(writer, selection, "correlationid", @event.CorrelationId);
            WriteSelected(writer, selection, "causationid", @event.CausationId);
            WriteSelected(writer, selection, "tenantid", @event.TenantId);
            WriteSelected(writer, selection, "sessionid", @event.SessionId);
            WriteSelected(writer, selection, "actor", @event.Actor);
            if (@event.DeliverAt is { } deliverAt && selection.Includes("deliverat"))
            {
                writer.WriteString("deliverat", deliverAt);
            }

            if (selection.Includes("extensions"))
            {
                writer.WriteStartObject("extensions");
                foreach (var (name, value) in @event.Extensions)
                {
                    switch (value)
                    {
                        case string text:
                            writer.WriteString(name, text);
                            break;
                        case Uri uri:
                            writer.WriteString(name, uri.OriginalString);
                            break;
                        case bool flag:
                            writer.WriteBoolean(name, flag);
                            break;
                        case int number:
                            writer.WriteNumber(name, number);
                            break;
                        case DateTimeOffset at:
                            writer.WriteString(name, at);
                            break;
                        case ReadOnlyMemory<byte> bytes:
                            writer.WriteBase64String(name, bytes.Span);
                            break;
                    }
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteAgent(Utf8JsonWriter writer, string variable, AgentId? agent, Selection? selection)
    {
        if (selection is null)
        {
            return;
        }

        writer.WriteStartObject(variable);
        if (agent is { } id)
        {
            WriteSelected(writer, selection, "type", id.Type);
            WriteSelected(writer, selection, "key", id.Key);
            if (selection.Includes("tenant"))
            {
                WriteSelected(writer, selection, "tenant", PolicyVariables.TenantOf(id));
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteSubscription(Utf8JsonWriter writer, Subscription? subscription, Selection? selection)
    {
        if (selection is null)
        {
            return;
        }

        writer.WriteStartObject(PolicyVariables.Subscription);
        if (subscription is not null)
        {
            WriteSelected(writer, selection, "kind", subscription.Kind switch
            {
                SubscriptionKind.Type => "type",
                SubscriptionKind.Prefix => "prefix",
                _ => "fixed",
            });
            WriteSelected(writer, selection, "eventtype", subscription.EventType);
            WriteSelected(writer, selection, "agenttype", subscription.AgentType);
            WriteSelected(writer, selection, "agentkey", subscription.AgentKey);
            WriteSelected(writer, selection, "tenant", subscription.Tenant);
        }

        writer.WriteEndObject();
    }

    private static void WriteSelected(Utf8JsonWriter writer, Selection selection, string name, string? value)
    {
        if (value is not null && selection.Includes(name))
        {
            writer.WriteString(name, value);
        }
    }

    // The event's data, if it's JSON: whole, or with only the properties that the policies select, and those whose names differ
    // from one of them only in case, so that the binder refuses an object that a reader that ignores case would read otherwise.
    // Nothing is written for data that isn't JSON, or whose properties' names can't be read.
    private static void WriteData(Utf8JsonWriter writer, AgentEvent? @event, Selection selection)
    {
        if (@event?.Data is not { } data || !AgentEvent.IsJsonContentType(@event.DataContentType))
        {
            return;
        }

        var json = data.Span;
        List<(string Name, int Start, int Length)>? properties = null;
        try
        {
            var reader = new Utf8JsonReader(json);
            if (!reader.Read())
            {
                return;
            }

            if (selection.Whole || reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
            }
            else
            {
                properties = [];
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var name = reader.GetString()!;
                    reader.Read();
                    var start = (int)reader.TokenStartIndex;
                    reader.Skip();
                    if (selection.IncludesIgnoringCase(name))
                    {
                        properties.Add((name, start, (int)reader.BytesConsumed - start));
                    }
                }
            }

            // Nothing follows the value.
            if (reader.Read())
            {
                return;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return;
        }

        writer.WritePropertyName(PolicyVariables.Data);
        if (properties is null)
        {
            writer.WriteRawValue(json, skipInputValidation: true);
            return;
        }

        writer.WriteStartObject();
        foreach (var (name, start, length) in properties)
        {
            writer.WritePropertyName(name);
            writer.WriteRawValue(json.Slice(start, length), skipInputValidation: true);
        }

        writer.WriteEndObject();
    }

    private Scope ScopeOf(string eventType)
    {
        if (_scopes.TryGetValue(eventType, out var scope))
        {
            return scope;
        }

        if (_eventTypes.TryGet(eventType, out var registered))
        {
            return _scopes.GetOrAdd(eventType, static (_, state) => state.Policies.Typed(state.Registered), (Policies: this, Registered: registered));
        }

        scope = Untyped(eventType);
        if (Volatile.Read(ref _unregistered) < MostUnregistered && _scopes.TryAdd(eventType, scope))
        {
            Interlocked.Increment(ref _unregistered);
        }

        return scope;
    }

    // A registered event type's policies: with its data typed by its schema, if one of them reads data.
    private Scope Typed(EventType eventType)
    {
        var policies = _policies.Where(policy => policy.Covers(eventType.Name)).ToArray();
        if (!policies.Any(policy => policy.ReadsData))
        {
            return Untyped(policies);
        }

        var (variables, error) = VariablesOf(eventType);
        return variables is null
            ? new Scope(PolicyVariables.Untyped, [.. policies.Select(policy => new CompiledPolicy(policy, null, null, $"Policy '{policy.Name}' applies to event type '{eventType.Name}', but {error}"))])
            : new Scope(variables, [.. policies.Select(policy => CompileFor(policy, variables, eventType.Name))]);
    }

    private Scope Untyped(string eventTypeOrPrefix) => Untyped([.. _policies.Where(policy => policy.Covers(eventTypeOrPrefix))]);

    private static Scope Untyped(AgentPolicy[] policies) =>
        new(PolicyVariables.Untyped, [.. policies.Select(policy => new CompiledPolicy(policy, policy.CompiledMatch, policy.CompiledRule, null))]);

    /// <summary>A policy compiled for an event type's variables; or, failing that, the error, which denies what it applies to.</summary>
    internal sealed record CompiledPolicy(AgentPolicy Policy, CompiledExpression? Match, CompiledExpression? Rule, string? Error);

    /// <summary>The values of an operation's variables.</summary>
    private readonly record struct Values(
        AgentOperations Operation, AgentEvent? Event, AgentId? Sender, AgentId? Receiver, AgentEvent? Cause, Subscription? Subscription);

    /// <summary>An event type's policies, compiled against its variables, and what each operation's checks bind.</summary>
    private sealed class Scope(ExpressionVariables variables, CompiledPolicy[] policies)
    {
        // By operation: publish, send, ask, receive and subscribe.
        private readonly Plan?[] _plans = new Plan?[5];

        public ExpressionVariables Variables { get; } = variables;

        public CompiledPolicy[] Policies { get; } = policies;

        /// <summary>Gets the operations that one of the policies applies to.</summary>
        public AgentOperations Operations { get; } = policies.Aggregate(AgentOperations.None, static (all, compiled) => all | compiled.Policy.Operations);

        /// <summary>What an operation's checks bind, for the policies that apply to it: worked out once.</summary>
        public Plan PlanFor(AgentOperations operation)
        {
            var index = BitOperations.Log2((uint)operation);
            return Volatile.Read(ref _plans[index])
                ?? (_plans[index] = Plan.Of(Policies.Where(compiled => (compiled.Policy.Operations & operation) != 0)));
        }
    }

    /// <summary>What an operation's checks bind: the variables that its policies read, each with the fields that they select.</summary>
    private sealed class Plan
    {
        public bool Operation { get; private init; }

        public Selection? Event { get; private init; }

        public Selection? Sender { get; private init; }

        public Selection? Receiver { get; private init; }

        public Selection? Cause { get; private init; }

        public Selection? Subscription { get; private init; }

        public Selection? Data { get; private init; }

        public static Plan Of(IEnumerable<CompiledPolicy> policies)
        {
            var selections = new Dictionary<string, Selection>(StringComparer.Ordinal);
            foreach (var compiled in policies)
            {
                foreach (var expression in (CompiledExpression?[])[compiled.Match, compiled.Rule])
                {
                    if (expression is null)
                    {
                        continue;
                    }

                    foreach (var (variable, fields) in expression.SelectedFields)
                    {
                        selections[variable] = selections.TryGetValue(variable, out var selection) ? selection.With(fields) : Selection.Of(fields);
                    }
                }
            }

            return new Plan
            {
                Operation = selections.ContainsKey(PolicyVariables.Operation),
                Event = selections.GetValueOrDefault(PolicyVariables.Event),
                Sender = selections.GetValueOrDefault(PolicyVariables.Sender),
                Receiver = selections.GetValueOrDefault(PolicyVariables.Receiver),
                Cause = selections.GetValueOrDefault(PolicyVariables.Cause),
                Subscription = selections.GetValueOrDefault(PolicyVariables.Subscription),
                Data = selections.GetValueOrDefault(PolicyVariables.Data),
            };
        }
    }

    /// <summary>The fields of a variable's value that policies select; or all of it, which one reads whole.</summary>
    private sealed class Selection
    {
        private static readonly Selection All = new(null);

        private readonly HashSet<string>? _fields;

        private Selection(HashSet<string>? fields) => _fields = fields;

        public bool Whole => _fields is null;

        public static Selection Of(IReadOnlySet<string>? fields) => fields is null ? All : new([.. fields]);

        public Selection With(IReadOnlySet<string>? fields) => _fields is null || fields is null ? All : new([.. _fields, .. fields]);

        public bool Includes(string field) => _fields is null || _fields.Contains(field);

        public bool IncludesIgnoringCase(string field) => _fields is null || _fields.Any(selected => string.Equals(selected, field, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Checks, as the process starts, that every policy that reads events' data compiles for each registered event type in its
/// scope, with the data typed by the type's JSON Schema: a misspelled field, or a number compared with text, fails the start
/// rather than denying the type's events.
/// </summary>
internal sealed class PolicyDataTypes : IValidateOptions<OagentsOptions>
{
    public ValidateOptionsResult Validate(string? name, OagentsOptions options)
    {
        var reading = options.Policies.Where(policy => policy.ReadsData).ToList();
        if (reading.Count == 0)
        {
            return ValidateOptionsResult.Success;
        }

        EventTypeMap eventTypes;
        try
        {
            eventTypes = new EventTypeMap(options.EventTypes);
        }
        catch (InvalidOperationException)
        {
            // Registrations that conflict fail the runtime as it builds its own map, which says why.
            return ValidateOptionsResult.Success;
        }

        var failures = new List<string>();
        foreach (var eventType in eventTypes.All.OrderBy(eventType => eventType.Name, StringComparer.Ordinal))
        {
            var policies = reading.Where(policy => policy.Covers(eventType.Name)).ToList();
            if (policies.Count == 0)
            {
                continue;
            }

            var (variables, error) = AgentPolicies.VariablesOf(eventType);
            if (variables is null)
            {
                failures.AddRange(policies.Select(policy => $"Policy '{policy.Name}' reads the data of event type '{eventType.Name}', but {error}"));
                continue;
            }

            failures.AddRange(policies.Select(policy => AgentPolicies.CompileFor(policy, variables, eventType.Name).Error).OfType<string>());
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
