using System.Text.Json;
using System.Text.Json.Serialization;

namespace Marketing.Contracts;

/// <summary>
/// The JSON contracts of the sample's events, of the request for a campaign's view and of the view, and of the API's bodies:
/// every process that sends, handles or asks for them reads and writes them with these.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(CampaignRequested))]
[JsonSerializable(typeof(ArticleDrafted))]
[JsonSerializable(typeof(ArticleAudited))]
[JsonSerializable(typeof(ArticleFinalized))]
[JsonSerializable(typeof(ArticleEscalated))]
[JsonSerializable(typeof(ImageCreated))]
[JsonSerializable(typeof(SocialPostDrafted))]
[JsonSerializable(typeof(GetCampaign))]
[JsonSerializable(typeof(CampaignView))]
[JsonSerializable(typeof(CampaignSubmission))]
[JsonSerializable(typeof(SubmittedCampaign))]
public sealed partial class MarketingJsonContext : JsonSerializerContext;
