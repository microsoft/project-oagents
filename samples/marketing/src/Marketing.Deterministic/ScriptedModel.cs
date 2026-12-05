using System.Text.Json;
using System.Text.Json.Serialization;
using Marketing.Agents;
using Microsoft.Extensions.AI;
using Oagents;
using Oagents.Testing;

namespace Marketing.Deterministic;

/// <summary>
/// The model of the sample's deterministic mode, which runs without one (SCENARIO.md, deterministic mode): it answers each
/// agent from the scripts of the scenario files, the same on every silo and at every attempt.
/// </summary>
/// <remarks>
/// <para>
/// It knows the agent by the instructions that its request starts with, and the scenario by the campaign's brief, which only
/// the writer gets, or by the article that the request is about. The writer's answer to a brief, after as many revisions as
/// the conversation has, is the scenario's next one; the auditor's verdict on a revision is the scenario's verdict at the
/// revision's place; and the graphic designer and the community manager answer the scenario's last revision.
/// </para>
/// <para>
/// A request that no scenario answers, such as one with a brief of no scenario's, fails permanently: retrying it can't help,
/// so its event is dead-lettered.
/// </para>
/// </remarks>
public static class ScriptedModel
{
    private static readonly IReadOnlyList<Scenario> Scenarios = Load();

    /// <summary>Creates the model.</summary>
    /// <param name="latency">How long it takes to answer, as a model does: no time, unless set.</param>
    /// <returns>The model, which the silos' agents share.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="latency"/> is negative.</exception>
    public static IChatClient Create(TimeSpan latency = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(latency, TimeSpan.Zero);
        IChatClient model = new FakeChatClient(Answer) { RecordsRequests = false };
        return latency == TimeSpan.Zero
            ? model
            : model.AsBuilder().Use(async (messages, options, next, cancellationToken) =>
            {
                await Task.Delay(latency, cancellationToken);
                await next(messages, options, cancellationToken);
            }).Build();
    }

    private static ScriptedResponse Answer(RecordedChatRequest request)
    {
        var messages = request.Messages;
        if (messages.Count < 2 || messages[0].Role != ChatRole.System)
        {
            return Unanswerable("The request has no instructions and input: each agent's request starts with them.");
        }

        var input = messages[1].Text;
        return messages[0].Text switch
        {
            WriterAgent.Instructions => Write(input, messages.Count(message => message.Role == ChatRole.Assistant)),
            AuditorAgent.Instructions => Audit(input),
            GraphicDesignerAgent.Instructions => Finish(input, script => [.. script.GraphicDesigner.Select(image => image.Prompt)], "image"),
            CommunityManagerAgent.Instructions => Finish(input, script => script.CommunityManager, "social post"),
            _ => Unanswerable("The request's instructions are no agent's."),
        };
    }

    private static ScriptedResponse Write(string brief, int revisions)
    {
        if (Scenarios.FirstOrDefault(scenario => scenario.Brief == brief) is not { } scenario)
        {
            return Unanswerable($"No scenario has the brief '{brief}': the deterministic mode answers the briefs of its scenarios only.");
        }

        return revisions < scenario.Script.Writer.Count
            ? scenario.Script.Writer[revisions]
            : Unanswerable($"Scenario '{scenario.Name}' has {scenario.Script.Writer.Count} revisions, and the writer asks for revision {revisions + 1}.");
    }

    // Each revision has its verdict, at the same place in the scenario's scripts.
    private static ScriptedResponse Audit(string article)
    {
        foreach (var scenario in Scenarios)
        {
            for (var revision = 0; revision < scenario.Script.Writer.Count; revision++)
            {
                if (scenario.Script.Writer[revision] == article)
                {
                    return JsonSerializer.Serialize(scenario.Script.Auditor[revision], MarketingAgentsJsonContext.Default.Audit);
                }
            }
        }

        return Unanswerable("No scenario has the revision that the auditor audits.");
    }

    // A scenario has one revision at least: its last is the final article, of which an approved scenario makes an image and a post.
    private static ScriptedResponse Finish(string article, Func<ScenarioScript, IReadOnlyList<string>> answers, string what) =>
        Scenarios.FirstOrDefault(scenario => scenario.Script.Writer[^1] == article) is { } scenario && answers(scenario.Script) is [var answer, ..]
            ? answer
            : Unanswerable($"No scenario makes a {what} of the final article.");

    private static ScriptedResponse Unanswerable(string reason) => ScriptedResponse.Fail(new PermanentFailureException(reason));

    // The assembly's resources are the scenario files.
    private static List<Scenario> Load()
    {
        var assembly = typeof(ScriptedModel).Assembly;
        return
        [
            .. assembly.GetManifestResourceNames().Select(name =>
            {
                using var file = assembly.GetManifestResourceStream(name)!;
                return JsonSerializer.Deserialize(file, ScenarioJsonContext.Default.Scenario)
                    ?? throw new InvalidOperationException($"Scenario file '{name}' is empty.");
            }),
        ];
    }
}

/// <summary>What the model needs of a scenario file: its brief, and the agents' scripted answers.</summary>
internal sealed record Scenario(string Name, string Brief, ScenarioScript Script);

/// <summary>The agents' scripted answers, each agent's in the order that it asks.</summary>
internal sealed record ScenarioScript(
    IReadOnlyList<string> Writer,
    IReadOnlyList<Audit> Auditor,
    IReadOnlyList<ScriptedImage> GraphicDesigner,
    IReadOnlyList<string> CommunityManager);

/// <summary>The graphic designer's scripted image: its prompt, since every image is the placeholder until stage 2.</summary>
internal sealed record ScriptedImage(string Prompt);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(Scenario))]
internal sealed partial class ScenarioJsonContext : JsonSerializerContext;
