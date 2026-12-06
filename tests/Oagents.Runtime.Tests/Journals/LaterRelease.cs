using System.Text;
using System.Text.Json.Nodes;
using Oagents.Testing;

namespace Oagents.Runtime.Tests.Journals;

/// <summary>
/// What a later release of Oagents can add to the JSON journals that this build writes, which this build must recover, as
/// when a deployment rolls back: a piece of state that it doesn't know, properties that its journaled types don't have, and
/// events with an attribute and a protobuf field that it doesn't read.
/// </summary>
/// <remarks>
/// A later release adds only what an earlier one can ignore. Recovery keeps a state that no code declares, for the journal's
/// retirement grace period (seven days), so that rolling forward again finds it; an earlier release drops the properties
/// that it doesn't know at its next snapshot, while events keep their attributes, since the journal stores them as they
/// were sent. What Orleans journals, such as inboxes and outboxes, it changes only in their events: Orleans' own records
/// evolve with Orleans.
/// </remarks>
internal static class LaterRelease
{
    /// <summary>The piece of state that a later release adds to every journal of Oagents', which this build doesn't know.</summary>
    public const string State = "oagents.later";

    /// <summary>The value of that state.</summary>
    public const string StateValue = "added by a later release";

    /// <summary>The property that a later release adds to every object that Oagents journals.</summary>
    public const string Property = "AddedLater";

    /// <summary>The extension attribute that a later release adds to every event.</summary>
    public const string Attribute = "laterattribute";

    /// <summary>Adds what a later release can add to a set of JSON journals.</summary>
    public static JournalSet Of(JournalSet journals) => new(journals.Format, journals.Time, journals.Journals.Select(Of));

    private static JournalCopy Of(JournalCopy journal)
    {
        if (journal.Content.IsEmpty)
        {
            return journal;
        }

        var oagents = journal.Id.Value.StartsWith("oagents.", StringComparison.Ordinal);
        var registry = journal.Id.Value.StartsWith("oagents.subscription-registry/", StringComparison.Ordinal);
        var lines = new List<string>();
        var states = 0;
        foreach (var (number, state, change) in JournalShapes.Entries(journal))
        {
            if (oagents && number != 0 && !state.StartsWith('#') && (registry || state.StartsWith("oagents.", StringComparison.Ordinal)))
            {
                AddProperties(change);
            }

            ChangeEvents(change);
            lines.Add(new JsonArray(number, change.DeepClone()).ToJsonString());
            states = Math.Max(states, number == 0 ? MaxNamed(change) : number);
        }

        if (oagents)
        {
            var later = states + 1;
            lines.Add($"[0,[\"set\",\"{State}\",{later}]]");
            lines.Add($"[{later},[\"set\",\"{StateValue}\"]]");
        }

        return journal with { Content = Encoding.UTF8.GetBytes(string.Concat(lines.Select(line => line + "\n"))) };
    }

    // The highest number that a change of the directory gives a state.
    private static int MaxNamed(JsonArray change) => change[0]!.GetValue<string>() switch
    {
        "set" => change[2]!.GetValue<int>(),
        "snapshot" => change[1]!.AsArray().Select(pair => pair![1]!.GetValue<int>()).DefaultIfEmpty().Max(),
        _ => 0,
    };

    private static void AddProperties(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject value:
                foreach (var member in value.ToList())
                {
                    AddProperties(member.Value);
                }

                value[Property] = "kept";
                break;
            case JsonArray value:
                foreach (var element in value)
                {
                    AddProperties(element);
                }

                break;
        }
    }

    // Every event in a payload gets the attribute, and a protobuf field, number 99, that CloudEvents doesn't define.
    private static void ChangeEvents(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject value:
                foreach (var member in value.ToList())
                {
                    if (member.Key == "Payload" && member.Value?.GetValueKind() == System.Text.Json.JsonValueKind.String && Later(member.Value.GetValue<string>()) is { } payload)
                    {
                        value["Payload"] = payload;
                    }
                    else
                    {
                        ChangeEvents(member.Value);
                    }
                }

                break;
            case JsonArray value:
                foreach (var element in value)
                {
                    ChangeEvents(element);
                }

                break;
        }
    }

    private static string? Later(string payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        AgentEvent @event;
        try
        {
            @event = AgentEventProtobufFormat.Deserialize(Convert.FromBase64String(payload));
        }
        catch (FormatException)
        {
            return null;
        }

        var later = @event with { Extensions = new Dictionary<string, object>(@event.Extensions) { [Attribute] = "kept" } };

        // Field 99, length-delimited: its tag, 99 << 3 | 2, as a varint, then its length and its bytes.
        return Convert.ToBase64String([.. AgentEventProtobufFormat.Serialize(later), 0x9A, 0x06, 4, .. "kept"u8]);
    }
}
