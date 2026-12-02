using System.Text.Json.Serialization;

namespace Spikes.Messaging.Hosting;

/// <summary>JSON contracts of the spike's journaled state: the JSON journal format resolves types through generated contexts.</summary>
[JsonSerializable(typeof(TopicEvent))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
internal sealed partial class SpikeJsonContext : JsonSerializerContext;
