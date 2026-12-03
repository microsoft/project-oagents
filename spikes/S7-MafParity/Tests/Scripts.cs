using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Spikes.MafParity.Agents;
using Spikes.MafParity.Hosting;
using Spikes.MafParity.Scenarios;
using Spikes.MafParity.Workflows;

namespace Spikes.MafParity.Tests;

/// <summary>What the scripted model answers for each scenario's agents.</summary>
public static partial class Scripts
{
    public const string Topic = "The Future of Artificial Intelligence";

    /// <summary>
    /// The writer drafts round 1, then rewrites with the reviewer's feedback, which the rewrite's content repeats so a test
    /// can see that it reached the writer.
    /// </summary>
    public static ModelReply Writer(ModelCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        var round = int.Parse(call.TurnId["draft-".Length..], System.Globalization.CultureInfo.InvariantCulture);
        var feedback = FeedbackIn().Match(call.LastUserText);
        var content = feedback.Success
            ? new GeneratedContent($"Draft {round}", $"A rewrite that addresses: {feedback.Groups[1].Value.Trim()}")
            : new GeneratedContent($"Draft {round}", "An article about how AI will change work, science and creativity.");
        return ModelReply.Words(content.ToJson());
    }

    /// <summary>
    /// The publisher maps each request to one tool call, then answers with the tool's result, as sample 06's model does. It
    /// finds the workflow's ID in the conversation's earlier tool results, as the sample's agent does.
    /// </summary>
    public static ModelReply Publisher(ModelCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Step != "model-1")
        {
            var result = call.Messages[^1].Contents.OfType<FunctionResultContent>().Single();
            return ModelReply.Words($"Done. {result.Result}");
        }

        var request = call.LastUserText;
        var callId = $"call-{call.TurnId}";
        return request switch
        {
            _ when request.StartsWith("Start", StringComparison.Ordinal) =>
                ModelReply.Calls(ModelReply.Call(callId, PublisherTools.Start, ("topic", Topic))),
            _ when request.StartsWith("Run", StringComparison.Ordinal) =>
                ModelReply.Calls(ModelReply.Call(callId, PublisherTools.RunAndWait, ("topic", Topic))),
            _ when request.StartsWith("Reject: ", StringComparison.Ordinal) =>
                ModelReply.Calls(ModelReply.Call(callId, PublisherTools.SubmitFeedback,
                    ("instanceId", WorkflowIdIn(call)), ("approved", false), ("feedback", request["Reject: ".Length..]))),
            _ when request.StartsWith("Approve", StringComparison.Ordinal) =>
                ModelReply.Calls(ModelReply.Call(callId, PublisherTools.SubmitFeedback,
                    ("instanceId", WorkflowIdIn(call)), ("approved", true), ("feedback", "Approved."))),
            _ when request.StartsWith("Status", StringComparison.Ordinal) =>
                ModelReply.Calls(ModelReply.Call(callId, PublisherTools.Status, ("instanceId", WorkflowIdIn(call)))),
            _ => ModelReply.Words("I can start, monitor and pass feedback to content generation workflows."),
        };
    }

    /// <summary>The travel planner calls both tools, then streams a long itinerary which uses their results.</summary>
    public static ModelReply TravelPlanner(ModelCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (call.Step == "model-1")
        {
            return ModelReply.Calls(
                ModelReply.Call($"weather-{call.TurnId}", TravelTools.Weather, ("destination", "Tokyo"), ("date", "2027-03-01")),
                ModelReply.Call($"events-{call.TurnId}", TravelTools.Events, ("destination", "Tokyo"), ("date", "2027-03-01")));
        }

        return ModelReply.Words(Itinerary(call.ToolResults[$"weather-{call.TurnId}"], call.ToolResults[$"events-{call.TurnId}"]))
            with { FragmentDelay = TimeSpan.FromMilliseconds(10) };
    }

    /// <summary>The itinerary which <see cref="TravelPlanner"/> streams: about 120 fragments.</summary>
    public static string Itinerary(string weather, string events) =>
        $"# Seven days in Tokyo\n{weather}\n{events}\n"
        + string.Concat(Enumerable.Range(1, 7).Select(day =>
            $"## Day {day}\nMorning: a walk through a new neighborhood. Afternoon: a museum and a garden. Evening: dinner at an izakaya.\n"));

    private static string WorkflowIdIn(ModelCall call) =>
        call.ToolResults.Values.Select(result => WorkflowStarted().Match(result)).First(match => match.Success).Groups[1].Value;

    [GeneratedRegex(@"Human Feedback:\s*(.+)", RegexOptions.Singleline)]
    private static partial Regex FeedbackIn();

    [GeneratedRegex(@"(content-[A-Za-z0-9.\-]+)")]
    private static partial Regex WorkflowStarted();
}
