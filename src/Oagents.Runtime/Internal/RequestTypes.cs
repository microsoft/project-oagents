using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Oagents.Runtime;

/// <summary>
/// A request type: a payload type registered with an event type name, for asks only, with the type of its response and the
/// response's JSON contract.
/// </summary>
internal abstract class RequestType
{
    private readonly Lazy<SchemaDocument> _responseSchema;

    protected RequestType() => _responseSchema = new(() => SchemaDocuments.CreateResponse(Name, ResponseContract));

    public abstract Type PayloadType { get; }

    public abstract Type ResponseType { get; }

    /// <summary>The response's JSON contract.</summary>
    public abstract JsonTypeInfo ResponseContract { get; }

    /// <summary>The response's JSON Schema, generated from its contract when it's first asked for, once the request type is bound.</summary>
    /// <exception cref="InvalidOperationException">The contract can't be described by a JSON Schema.</exception>
    public SchemaDocument ResponseSchema => _responseSchema.Value;

    /// <summary>The request payload's event type, which names the request and reads it.</summary>
    public abstract EventType Event { get; }

    public string Name => Event.Name;

    /// <summary>Whether <paramref name="agent"/> answers this request type.</summary>
    public abstract bool CanAnswer(object agent);

    /// <summary>Has <paramref name="agent"/> answer a request, and writes its response as JSON.</summary>
    public abstract ValueTask<byte[]> AnswerAsync(object agent, object payload, AgentRequestContext context);

    /// <summary>Gets this request type with the request payload's event type, as the event type map has it.</summary>
    public abstract RequestType Bind(EventType eventType);
}

internal sealed class RequestType<TRequest, TResponse>(JsonTypeInfo<TResponse> responseJsonTypeInfo, EventType<TRequest>? eventType = null)
    : RequestType
    where TRequest : notnull
{
    public override Type PayloadType => typeof(TRequest);

    public override Type ResponseType => typeof(TResponse);

    public override EventType Event => Request;

    /// <summary>The request payload's event type, which writes and reads the request.</summary>
    public EventType<TRequest> Request => eventType ?? throw new InvalidOperationException($"{typeof(TRequest)} isn't bound to its event type yet.");

    public JsonTypeInfo<TResponse> ResponseJsonTypeInfo => responseJsonTypeInfo;

    public override JsonTypeInfo ResponseContract => responseJsonTypeInfo;

    public override bool CanAnswer(object agent) => agent is IHandleRequest<TRequest, TResponse>;

    public override async ValueTask<byte[]> AnswerAsync(object agent, object payload, AgentRequestContext context)
    {
        var response = await ((IHandleRequest<TRequest, TResponse>)agent).HandleAsync((TRequest)payload, context);
        return JsonSerializer.SerializeToUtf8Bytes(response, responseJsonTypeInfo);
    }

    /// <summary>Reads a response that the agent wrote.</summary>
    /// <exception cref="JsonException">The response isn't the response type's JSON.</exception>
    /// <remarks>The response type's own checks can throw other exceptions, as when it reads a payload.</remarks>
    public TResponse Read(byte[] response) => JsonSerializer.Deserialize(response, responseJsonTypeInfo)!;

    public override RequestType Bind(EventType bound) => new RequestType<TRequest, TResponse>(responseJsonTypeInfo, (EventType<TRequest>)bound);
}

/// <summary>
/// The registered request types, by name and by payload type: one response type for each request type. A request type
/// registered again keeps its first registration, so a JSON contract registered in code comes before an assembly's.
/// </summary>
internal sealed class RequestTypeMap
{
    private readonly Dictionary<string, RequestType> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, RequestType> _byPayloadType = [];

    /// <exception cref="InvalidOperationException">
    /// A request type has no event type name, two response types, or is a topic, ordered, a stream topic or ephemeral.
    /// </exception>
    public RequestTypeMap(IEnumerable<RequestType> requestTypes, EventTypeMap eventTypes, Func<string, string?> topicOf)
    {
        foreach (var requestType in requestTypes)
        {
            if (!eventTypes.TryGet(requestType.PayloadType, out var eventType))
            {
                throw new InvalidOperationException(
                    $"{requestType.PayloadType} is registered as a request type, but has no event type name: give it one with [EventType], or register it with OagentsOptions.AddEventType.");
            }

            if (_byPayloadType.TryGetValue(requestType.PayloadType, out var known))
            {
                if (known.ResponseType != requestType.ResponseType)
                {
                    throw new InvalidOperationException(
                        $"Request type '{eventType.Name}' is registered with the responses {known.ResponseType} and {requestType.ResponseType}: a request type has one response type.");
                }

                continue;
            }

            if (topicOf(eventType.Name) is { } topic)
            {
                throw new InvalidOperationException(
                    $"'{eventType.Name}' is a request type, which agents ask and never publish, so it can't be {topic} topic too.");
            }

            var bound = requestType.Bind(eventType);
            _byName.Add(bound.Name, bound);
            _byPayloadType.Add(bound.PayloadType, bound);
        }
    }

    public bool TryGet(string name, [NotNullWhen(true)] out RequestType? requestType) => _byName.TryGetValue(name, out requestType);

    /// <summary>Whether an event type name is a request type's, which agents ask, never publish nor send.</summary>
    public bool IsRequest(string name) => _byName.ContainsKey(name);

    /// <exception cref="InvalidOperationException">
    /// <typeparamref name="TRequest"/> isn't a request type, or <typeparamref name="TResponse"/> isn't its response type.
    /// </exception>
    public RequestType<TRequest, TResponse> Get<TRequest, TResponse>()
        where TRequest : notnull
    {
        if (!_byPayloadType.TryGetValue(typeof(TRequest), out var requestType))
        {
            throw new InvalidOperationException(
                $"{typeof(TRequest)} isn't a request type: an agent class that implements IHandleRequest<{typeof(TRequest).Name}, {typeof(TResponse).Name}> registers it, in the processes that reference its assembly, or OagentsOptions.AddRequestType does.");
        }

        return requestType as RequestType<TRequest, TResponse> ?? throw new InvalidOperationException(
            $"Request type '{requestType.Name}' is answered with a {requestType.ResponseType}, not a {typeof(TResponse)}.");
    }
}
