using System.Text.Json.Serialization;
using Spikes.Kubernetes.Workload;

namespace Spikes.Kubernetes.Hosting;

/// <summary>JSON contracts of the workload's journaled state: the JSON journal format resolves types through generated contexts.</summary>
[JsonSerializable(typeof(FanOutEvent))]
[JsonSerializable(typeof(PairStats))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(long))]
internal sealed partial class SpikeJsonContext : JsonSerializerContext;
