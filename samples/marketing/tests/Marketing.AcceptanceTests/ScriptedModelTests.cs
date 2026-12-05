using System.Diagnostics;
using Marketing.Agents;
using Marketing.Deterministic;
using Microsoft.Extensions.AI;
using Oagents;

namespace Marketing.AcceptanceTests;

/// <summary>The deterministic mode's model answers each agent from its scenario's scripts, and fails what no scenario answers.</summary>
public sealed class ScriptedModelTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(MarketingScenario.Names), MemberType = typeof(MarketingScenario))]
    public async Task AnswersEachAgentFromTheScenario(string name)
    {
        var scenario = MarketingScenario.Load(name);
        var script = scenario.Script;
        using var model = ScriptedModel.Create();
        for (var revision = 0; revision < script.Writer.Count; revision++)
        {
            // The writer's conversation: the brief, then each rejected revision with the auditor's findings.
            List<ChatMessage> conversation = [new(ChatRole.System, WriterAgent.Instructions), new(ChatRole.User, scenario.Brief)];
            foreach (var rejected in script.Writer.Take(revision))
            {
                conversation.Add(new(ChatRole.Assistant, rejected));
                conversation.Add(new(ChatRole.User, "The auditor rejected the article."));
            }

            Assert.Equal(script.Writer[revision], (await model.GetResponseAsync(conversation, cancellationToken: CancellationToken)).Text);
            var verdict = (await model.GetResponseAsync<Audit>(
                Request(AuditorAgent.Instructions, script.Writer[revision]), MarketingAgentsJsonContext.Default.Options, cancellationToken: CancellationToken)).Result;
            Assert.Equal(script.Auditor[revision].Approved, verdict.Approved);
            Assert.Equal(script.Auditor[revision].Findings, verdict.Findings);
        }

        if (script.Auditor[^1].Approved)
        {
            var image = await model.GetResponseAsync(Request(GraphicDesignerAgent.Instructions, script.Writer[^1]), cancellationToken: CancellationToken);
            Assert.Equal(script.GraphicDesigner.Single().Prompt, image.Text);
            var post = await model.GetResponseAsync(Request(CommunityManagerAgent.Instructions, script.Writer[^1]), cancellationToken: CancellationToken);
            Assert.Equal(script.CommunityManager.Single(), post.Text);
        }
    }

    [Fact]
    public async Task FailsPermanentlyWhatNoScenarioAnswers()
    {
        var golden = MarketingScenario.Golden;
        var draft = golden.Script.Writer[0];
        var escalated = MarketingScenario.Escalation.Script.Writer[^1];
        using var model = ScriptedModel.Create();
        List<ChatMessage>[] unanswerable =
        [
            // A brief of no scenario's, and a revision after the scenario's last.
            Request(WriterAgent.Instructions, "Launch Contoso Glide, our new cycling helmet."),
            [.. Request(WriterAgent.Instructions, golden.Brief), .. golden.Script.Writer.SelectMany(text => new ChatMessage[] { new(ChatRole.Assistant, text), new(ChatRole.User, "Rejected.") })],

            // An article of no scenario's to audit; and to make an image or a post of, a revision that's no scenario's last, and
            // the last of a scenario that escalates it.
            Request(AuditorAgent.Instructions, "Meet Contoso Glide."),
            Request(GraphicDesignerAgent.Instructions, draft),
            Request(CommunityManagerAgent.Instructions, draft),
            Request(GraphicDesignerAgent.Instructions, escalated),
            Request(CommunityManagerAgent.Instructions, escalated),

            // Instructions of no agent's, the instructions without the input, and the instructions from the user.
            Request("You are Contoso's poet.", golden.Brief),
            [new(ChatRole.System, WriterAgent.Instructions)],
            [new(ChatRole.User, WriterAgent.Instructions), new(ChatRole.User, golden.Brief)],
        ];

        foreach (var request in unanswerable)
        {
            await Assert.ThrowsAsync<PermanentFailureException>(() => model.GetResponseAsync(request, cancellationToken: CancellationToken));
        }
    }

    [Fact]
    public async Task TakesItsTimeToAnswer()
    {
        var latency = TimeSpan.FromMilliseconds(200);
        using var model = ScriptedModel.Create(latency);

        var answering = Stopwatch.StartNew();
        var draft = await model.GetResponseAsync(Request(WriterAgent.Instructions, MarketingScenario.Golden.Brief), cancellationToken: CancellationToken);
        Assert.Equal(MarketingScenario.Golden.Script.Writer[0], draft.Text);
        Assert.InRange(answering.Elapsed, latency - TimeSpan.FromMilliseconds(20), TimeSpan.MaxValue);
        Assert.Throws<ArgumentOutOfRangeException>(() => ScriptedModel.Create(TimeSpan.FromTicks(-1)));
    }

    private static List<ChatMessage> Request(string instructions, string input) => [new(ChatRole.System, instructions), new(ChatRole.User, input)];
}
