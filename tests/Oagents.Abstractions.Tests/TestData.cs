using System.Text;
using System.Text.Json.Serialization;

namespace Oagents.Abstractions.Tests;

/// <summary>A payload of the marketing sample.</summary>
public sealed record ArticleDrafted(string CampaignId, int Revision, string Text);

/// <summary>A type that holds an event, as a journal tap's record or an API response would.</summary>
public sealed record Delivery(string Inbox, AgentEvent Event);

[JsonSerializable(typeof(ArticleDrafted))]
[JsonSerializable(typeof(Delivery))]
internal sealed partial class TestJsonContext : JsonSerializerContext;

internal static class Events
{
    public const string Drafted = "com.contoso.marketing.article.drafted.v1";

    public static readonly DateTimeOffset Time = new(2026, 12, 3, 11, 59, 0, TimeSpan.FromHours(1));

    /// <summary>An event with only the required attributes.</summary>
    public static AgentEvent Minimal() => new() { Id = "evt-1", Source = "oagents://prod/writer/campaign-1", Type = Drafted };

    /// <summary>An event with every attribute, extensions of the types the JSON format keeps, and a JSON payload.</summary>
    public static AgentEvent Full() => AgentEvent.Create(
            "evt-2",
            Drafted,
            new AgentId("writer", "tenant-a/campaign-1").ToSource("prod"),
            new ArticleDrafted("campaign-1", 2, "Fresh coffee, made by robots ☕"),
            TestJsonContext.Default.ArticleDrafted) with
    {
        Subject = "campaign-1",
        Time = Time.AddTicks(1234567),
        DataSchema = "https://schemas.contoso.com/marketing/article.drafted.v1.json",
        TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
        TraceState = "congo=t61rcWkgMzE",
        CorrelationId = "campaign-1",
        CausationId = "evt-1",
        TenantId = "tenant-a",
        SessionId = "session-42",
        Actor = "user:kosta",
        DeliverAt = Time.AddMinutes(5),
        Extensions = new Dictionary<string, object> { ["priority"] = "high", ["retries"] = -3, ["urgent"] = true },
    };

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
