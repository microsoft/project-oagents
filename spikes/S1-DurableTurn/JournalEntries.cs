using System.Text;
using System.Text.Json;

namespace Spikes.DurableTurn;

/// <summary>A grain journal's <c>set</c> entries, parsed from the JSON Lines journal format.</summary>
/// <remarks>
/// Each line is <c>[stateId,[command,…operands]]</c>. State 0 names the grain's durable states, for example
/// <c>[0,["set","$tasks",8]]</c>. This reads the alpha format of Orleans.Durable as the spike found it, not a stable contract.
/// </remarks>
public sealed class JournalEntries
{
    public JournalEntries(string jsonLines)
    {
        ArgumentNullException.ThrowIfNull(jsonLines);
        var payloads = new StringBuilder();
        var states = new Dictionary<int, string>();
        foreach (var line in jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var document = JsonDocument.Parse(line);
            var stateId = document.RootElement[0].GetInt32();
            var operation = document.RootElement[1];
            if (operation.GetArrayLength() < 3 || operation[0].GetString() != "set" || operation[1].ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (stateId == 0)
            {
                states[operation[2].GetInt32()] = operation[1].GetString()!;
            }
            else if (states.TryGetValue(stateId, out var state))
            {
                All.Add(new(state, operation[1].GetString()!, operation[2].Clone()));
                if (operation[2].ValueKind == JsonValueKind.String && TryDecodeBase64(operation[2].GetString()!, out var payload))
                {
                    payloads.AppendLine(Encoding.Latin1.GetString(payload));
                }
            }
        }

        Payloads = payloads.ToString();
    }

    /// <summary>The decoded request and result payloads, to search for the type names which they contain.</summary>
    public string Payloads { get; }

    /// <summary>The method identities which the journal records for tasks that invoke grain methods.</summary>
    public IEnumerable<string> TaskMethods => All
        .Where(entry => entry.State == "$tasks" && entry.Value.TryGetProperty("Method", out var method) && method.ValueKind == JsonValueKind.String)
        .Select(entry => entry.Value.GetProperty("Method").GetString()!)
        .Distinct(StringComparer.Ordinal);

    /// <summary>Every <c>set</c> entry, in journal order.</summary>
    public List<JournalEntry> All { get; } = [];

    /// <summary>The task IDs whose results the journal records, once per write.</summary>
    public IEnumerable<string> TaskResults => All.Where(entry => entry.State == "$task-results").Select(entry => entry.Key);

    /// <summary>The latest recorded state of a task.</summary>
    public JsonElement LatestTaskState(string taskId) => All.Last(entry => entry.State == "$tasks" && entry.Key == taskId).Value;

    // Requests and results are Orleans-serialized payloads, which the JSON format stores as base64.
    private static bool TryDecodeBase64(string value, out byte[] payload)
    {
        payload = new byte[value.Length];
        if (value.Length % 4 == 0 && Convert.TryFromBase64String(value, payload, out var length))
        {
            payload = payload[..length];
            return true;
        }

        return false;
    }
}

/// <summary>A <c>set</c> entry: the durable state, its key and its value.</summary>
public sealed record JournalEntry(string State, string Key, JsonElement Value);
