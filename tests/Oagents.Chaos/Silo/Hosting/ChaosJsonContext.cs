using System.Text.Json;
using System.Text.Json.Serialization;
using Oagents.Chaos.Agents;
using Oagents.Chaos.Api;

namespace Oagents.Chaos.Hosting;

/// <summary>
/// The JSON contracts of the agents' events, requests and state, which the silos' JSON journals write, and of the API. One
/// context holds them all, since an event type or a response has one contract.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AdvanceRequested))]
[JsonSerializable(typeof(Ticked))]
[JsonSerializable(typeof(ProgressRequested))]
[JsonSerializable(typeof(SourceProgress))]
[JsonSerializable(typeof(TalliesRequested))]
[JsonSerializable(typeof(Tallies))]
[JsonSerializable(typeof(Tally))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(AdvancePlan))]
[JsonSerializable(typeof(ReportRequest))]
[JsonSerializable(typeof(ChaosReport))]
[JsonSerializable(typeof(Member[]))]
public sealed partial class ChaosJsonContext : JsonSerializerContext;
