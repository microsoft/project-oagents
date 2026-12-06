using System.Text.Json;
using System.Text.Json.Serialization;
using Marketing.Contracts;

namespace Marketing.Agents;

/// <summary>
/// The JSON contracts of the agents' state, which the silos' JSON journals write, of the answers that the agents ask the model
/// for, and of the campaign board's updates. They're strict, so that an answer that misses a value, or that holds a null where
/// its contract has none, fails the attempt that asked for it, which the runtime retries.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Manuscript))]
[JsonSerializable(typeof(CampaignView))]
[JsonSerializable(typeof(Audit))]
[JsonSerializable(typeof(CampaignViewUpdated))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
public sealed partial class MarketingAgentsJsonContext : JsonSerializerContext;
