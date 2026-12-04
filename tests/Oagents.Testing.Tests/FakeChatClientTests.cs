using System.Net;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using static Oagents.Testing.Tests.Kit;

namespace Oagents.Testing.Tests;

/// <summary>The fake chat client answers from scripts, as a model would, and records the requests it gets.</summary>
public sealed class FakeChatClientTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnswersFromItsScriptInOrderAndFailsARequestThatNoScriptAnswers()
    {
        using var model = new FakeChatClient().Script("Hello!", "Goodbye!");

        var hello = Assert.Single((await model.GetResponseAsync("Hi", cancellationToken: CancellationToken)).Messages);
        Assert.Equal((ChatRole.Assistant, "Hello!"), (hello.Role, hello.Text));
        Assert.Equal("Goodbye!", (await model.GetResponseAsync("Bye", cancellationToken: CancellationToken)).Text);
        var unscripted = await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync("Again?", cancellationToken: CancellationToken));
        Assert.Equal("No script answers request 3, whose last message is user's 'Again?'. Script an answer for it, or give the client a function that answers it.", unscripted.Message);
        Assert.Equal(["Hi", "Bye", "Again?"], model.Requests.Select(request => request.Messages[^1].Text));
    }

    [Fact]
    public async Task AScriptForTheRequestsThatMatchAnswersThemBeforeTheClientsOwnScript()
    {
        static bool Writer(RecordedChatRequest request) => request.Options?.Instructions == "You write.";
        using var model = new FakeChatClient()
            .Script("For anyone.", "For anyone else.")
            .Script(Writer, "Draft 1.", "Draft 2.")
            .Script(Writer, "Draft 3.");
        var writer = new ChatOptions { Instructions = "You write." };

        Assert.Equal("For anyone.", (await model.GetResponseAsync("Hi", cancellationToken: CancellationToken)).Text);
        Assert.Equal("Draft 1.", (await model.GetResponseAsync("Brief", writer, CancellationToken)).Text);
        Assert.Equal("Draft 2.", (await model.GetResponseAsync("Revise", writer, CancellationToken)).Text);

        // Once the first of the writer's scripts runs out, the next answers; once both have, the client's own script does.
        Assert.Equal("Draft 3.", (await model.GetResponseAsync("Revise", writer, CancellationToken)).Text);
        Assert.Equal("For anyone else.", (await model.GetResponseAsync("Revise", writer, CancellationToken)).Text);
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync("Revise", writer, CancellationToken));
    }

    [Fact]
    public async Task AFunctionAnswersFromTheRequestAloneTheRequestsThatNoScriptDoes()
    {
        // Text, or none for a request that it has no answer for.
        static string? Echo(RecordedChatRequest request) =>
            request.Messages[^1].Text is var text && text.StartsWith("Echo", StringComparison.Ordinal) ? $"{text} ({request.Options?.ModelId ?? "no model"})" : null;
        static ScriptedResponse? Answer(RecordedChatRequest request) =>
            request.Messages[^1].Text == "Weather?" ? ScriptedResponse.ToolCall("weather") : Echo(request);

        // Two clients, as each silo of a deployment has, give a request the same answer, however often it comes.
        using var model = new FakeChatClient(Answer).Script(ScriptedResponse.From(request => new ChatResponse(new ChatMessage(ChatRole.Assistant, $"Scripted: {request.Messages[^1].Text}"))));
        using var another = new FakeChatClient(Answer) { RecordsRequests = false };
        Assert.Equal("Scripted: Echo first", (await model.GetResponseAsync("Echo first", cancellationToken: CancellationToken)).Text);
        List<string> callIds = [];
        foreach (var client in new[] { model, model, another })
        {
            Assert.Equal("Echo (gpt-test)", (await client.GetResponseAsync("Echo", new ChatOptions { ModelId = "gpt-test" }, CancellationToken)).Text);
            var call = Assert.Single((await client.GetResponseAsync("Weather?", cancellationToken: CancellationToken)).Messages[0].Contents);
            callIds.Add(Assert.IsType<FunctionCallContent>(call).CallId);
        }

        Assert.StartsWith("call-1-", Assert.Single(callIds.Distinct()), StringComparison.Ordinal);

        // A request that the function has no answer for fails, as one that nothing answers does.
        var unanswered = await Assert.ThrowsAsync<InvalidOperationException>(() => another.GetResponseAsync("Hello?", cancellationToken: CancellationToken));
        Assert.StartsWith("No script answers request 3, whose last message is user's 'Hello?'.", unanswered.Message, StringComparison.Ordinal);
        Assert.Equal(5, model.Requests.Count);
        Assert.Empty(another.Requests);
    }

    [Fact]
    public async Task RecordsEachRequestAsItWasWhenTheClientGotIt()
    {
        using var model = new FakeChatClient().Script("One.", "Two.");
        List<ChatMessage> messages = [new(ChatRole.System, "You answer."), new(ChatRole.User, "Question?")];
        var options = new ChatOptions { ModelId = "gpt-test", Temperature = 0.5f };

        await model.GetResponseAsync(messages, options, CancellationToken);
        messages.Add(new(ChatRole.User, "Another?"));
        options.Temperature = 1;
        await foreach (var _ in model.GetStreamingResponseAsync(messages, cancellationToken: CancellationToken))
        {
        }

        var (first, second) = (model.Requests[0], model.Requests[1]);
        Assert.Equal(2, first.Messages.Count);
        Assert.Equal(0.5f, first.Options?.Temperature);
        Assert.Equal("gpt-test", first.Options?.ModelId);
        Assert.False(first.Streaming);
        Assert.Equal(3, second.Messages.Count);
        Assert.Null(second.Options);
        Assert.True(second.Streaming);
    }

    [Fact]
    public async Task AScriptedToolCallsResultComesBackInTheNextRequest()
    {
        using var model = new FakeChatClient()
            .Script(ScriptedResponse.ToolCall("weather", new Dictionary<string, object?> { ["city"] = "Oslo" }), "It's sunny in Oslo.");
        List<ChatMessage> conversation = [new(ChatRole.User, "What's the weather in Oslo?")];

        var response = await model.GetResponseAsync(conversation, cancellationToken: CancellationToken);
        Assert.Equal(ChatRole.Assistant, Assert.Single(response.Messages).Role);
        var call = Assert.Single(response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>());
        Assert.StartsWith("call-1-", call.CallId, StringComparison.Ordinal);
        Assert.Equal("weather", call.Name);
        Assert.Equal("Oslo", call.Arguments?["city"]);

        conversation.AddRange(response.Messages);
        conversation.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, "sunny")]));
        Assert.Equal("It's sunny in Oslo.", (await model.GetResponseAsync(conversation, cancellationToken: CancellationToken)).Text);
        Assert.Equal("sunny", Assert.Single(model.Requests[1].Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()).Result);
    }

    [Fact]
    public async Task AConversationThatAModelProviderWouldRejectFailsWithoutTakingAnAnswer()
    {
        using var model = new FakeChatClient().Script("Sunny.");
        ChatMessage[] unanswered = [new(ChatRole.User, "Weather?"), new(ChatRole.Assistant, [new FunctionCallContent("call-7", "weather")]), new(ChatRole.User, "Well?")];
        ChatMessage[] late = [.. unanswered, new(ChatRole.Tool, [new FunctionResultContent("call-7", "sunny")])];
        ChatMessage[] stray = [new(ChatRole.User, "Weather?"), new(ChatRole.Tool, [new FunctionResultContent("call-8", "sunny")])];

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync(unanswered, cancellationToken: CancellationToken));
        Assert.Equal("Request 1's conversation is one that a model provider would reject: tool calls that their results don't follow: 'call-7'.", rejected.Message);
        rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync(late, cancellationToken: CancellationToken));
        Assert.Equal("Request 2's conversation is one that a model provider would reject: tool calls that their results don't follow: 'call-7'.", rejected.Message);
        rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync(stray, cancellationToken: CancellationToken));
        Assert.Equal(
            "Request 3's conversation is one that a model provider would reject: a result for tool call 'call-8', which no call before it made, or another result answered.",
            rejected.Message);

        // A call that a tool loop ran, and marked informational, still needs its result, as a provider sends it on.
        ChatMessage[] ran = [new(ChatRole.User, "Weather?"), new(ChatRole.Assistant, [new FunctionCallContent("call-9", "weather") { InformationalOnly = true }])];
        rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => model.GetResponseAsync(ran, cancellationToken: CancellationToken));
        Assert.EndsWith("tool calls that their results don't follow: 'call-9'.", rejected.Message, StringComparison.Ordinal);

        // A call that the provider ran itself has its result in the same message; a provider that keeps the conversation gets
        // only what's new to it. The answer that the rejected requests didn't take is still there.
        ChatMessage[] ranByProvider = [new(ChatRole.User, "Weather?"), new(ChatRole.Assistant, [new FunctionCallContent("call-10", "search"), new FunctionResultContent("call-10", "sunny")])];
        ChatMessage[] keptByProvider = [new(ChatRole.Tool, [new FunctionResultContent("call-11", "sunny")])];
        using var kept = new FakeChatClient().Script("Sunny.", "Still sunny.");
        Assert.Equal("Sunny.", (await kept.GetResponseAsync(ranByProvider, cancellationToken: CancellationToken)).Text);
        Assert.Equal("Still sunny.", (await kept.GetResponseAsync(keptByProvider, new ChatOptions { ConversationId = "conversation-1" }, CancellationToken)).Text);
        Assert.Equal("Sunny.", (await model.GetResponseAsync([.. ran, new(ChatRole.Tool, [new FunctionResultContent("call-9", "sunny")])], cancellationToken: CancellationToken)).Text);
        Assert.Equal(5, model.Requests.Count);
    }

    [Fact]
    public async Task EachToolCallInAConversationThatTheProviderKeepsHasAnIdOfItsOwn()
    {
        // The provider keeps the conversation, so each request holds only what's new to it: one message, each time.
        using var model = new FakeChatClient().Script(ScriptedResponse.ToolCall("weather"), ScriptedResponse.ToolCall("weather"), ScriptedResponse.ToolCall("weather"));
        var kept = new ChatOptions { ConversationId = "conversation-1" };
        async Task<string> CallIdAsync(params ChatMessage[] messages) =>
            Assert.IsType<FunctionCallContent>(Assert.Single((await model.GetResponseAsync(messages, kept, CancellationToken)).Messages[0].Contents)).CallId;

        var first = await CallIdAsync(new ChatMessage(ChatRole.User, "Weather in Oslo, Bergen and Tromsø?"));
        var second = await CallIdAsync(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(first, "sunny")]));
        var third = await CallIdAsync(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(second, "sunny")]));
        Assert.Equal(3, new[] { first, second, third }.Distinct().Count());
    }

    [Fact]
    public async Task EachRequestGetsACopyOfItsAnswerWithTheValuesThatItsScriptHolds()
    {
        var raw = new object();
        var marker = new Marker();
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("Done."), new TextReasoningContent("Thought."), marker]))
        {
            AdditionalProperties = new() { ["step"] = 3 },
            RawRepresentation = raw,
            Usage = new UsageDetails { InputTokenCount = 12 },
        };
        using var model = new FakeChatClient().Script(response, response);

        // A caller changes what it gets, as M.E.AI's tool loop adds usage up, or a step that redacts text: the next answer, and
        // the script's, don't change.
        var first = await model.GetResponseAsync("One", cancellationToken: CancellationToken);
        first.Usage!.InputTokenCount = 99;
        Assert.IsType<TextContent>(first.Messages[0].Contents[0]).Text = "[redacted]";
        Assert.IsType<TextReasoningContent>(first.Messages[0].Contents[1]).Text = "[redacted]";
        var second = await model.GetResponseAsync("Two", cancellationToken: CancellationToken);
        Assert.Equal(12, second.Usage?.InputTokenCount);
        Assert.Equal(12, response.Usage.InputTokenCount);
        Assert.Equal("Done.", second.Text);
        Assert.Equal("Done.", response.Text);
        Assert.Equal("Thought.", Assert.IsType<TextReasoningContent>(second.Messages[0].Contents[1]).Text);

        // Its values are the script's, of their types, and contents that callers don't change are the script's own.
        Assert.True(second.AdditionalProperties?.TryGetValue("step", out int step) is true && step == 3);
        Assert.Same(raw, second.RawRepresentation);
        Assert.Same(marker, second.Messages[0].Contents[2]);
    }

    [Fact]
    public async Task ToolCallsRunThroughMicrosoftExtensionsAIsToolLoop()
    {
        // A response that a test shares, which the tool loop changes, as it marks the calls it ran: each request gets a copy.
        var calls = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-a", "weather", new Dictionary<string, object?> { ["city"] = "Oslo" })]));
        using var model = new FakeChatClient().Script(calls, "It's sunny in Oslo.", calls, "Still sunny in Oslo.");
        using var client = model.AsBuilder().UseFunctionInvocation().Build();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string city) => $"sunny in {city}", "weather")] };

        Assert.Equal("It's sunny in Oslo.", (await client.GetResponseAsync("Weather in Oslo?", options, CancellationToken)).Text);
        Assert.Equal("Still sunny in Oslo.", (await client.GetStreamingResponseAsync("And now?", options, CancellationToken).ToChatResponseAsync(CancellationToken)).Text);
        Assert.False(Assert.IsType<FunctionCallContent>(calls.Messages[0].Contents[0]).InformationalOnly);

        // Each tool result went back to the model in the next request.
        Assert.Equal(4, model.Requests.Count);
        Assert.All([model.Requests[1], model.Requests[3]], request =>
            Assert.Equal("sunny in Oslo", Assert.Single(request.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()).Result?.ToString()));
    }

    [Fact]
    public async Task StreamsAnAnswerAWordAtATimeAmongItsOtherContents()
    {
        AIContent[] contents = [new TextReasoningContent("The user asks about the weather."), new TextContent("Let me check the weather."), new FunctionCallContent("call-1", "weather")];
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = ChatFinishReason.ToolCalls,
            Usage = new UsageDetails { InputTokenCount = 12, OutputTokenCount = 7 },
        };
        var filtered = new ChatResponse(new ChatMessage(ChatRole.Assistant, [])) { FinishReason = ChatFinishReason.ContentFilter };
        var empty = new ChatResponse(new ChatMessage(ChatRole.Assistant, "")) { FinishReason = ChatFinishReason.Length };
        var cited = new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextContent("Stride is made of recycled plastic.") { Annotations = [new CitationAnnotation { Title = "Contoso" }] }]));
        using var model = new FakeChatClient().Script(response, filtered, empty, cited);

        // Its contents come in their order, the text a word at a time.
        var updates = await StreamAsync(model, "Weather?");
        Assert.IsType<TextReasoningContent>(Assert.Single(updates[0].Contents));
        Assert.Equal(["Let ", "me ", "check ", "the ", "weather."], updates[1..6].Select(update => Assert.IsType<TextContent>(Assert.Single(update.Contents)).Text));
        Assert.IsType<FunctionCallContent>(updates[6].Contents[0]);
        var streamed = updates.ToChatResponse();
        Assert.Equal("Let me check the weather.", streamed.Text);
        Assert.Equal("call-1", Assert.Single(streamed.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>()).CallId);
        Assert.Equal(ChatFinishReason.ToolCalls, streamed.FinishReason);
        Assert.Equal(12, streamed.Usage?.InputTokenCount);
        Assert.Equal(7, streamed.Usage?.OutputTokenCount);

        // An answer without contents, or without text, still says why it stopped; text with citations comes whole, with them.
        Assert.Equal(ChatFinishReason.ContentFilter, (await StreamAsync(model, "Weather?")).ToChatResponse().FinishReason);
        Assert.Equal(ChatFinishReason.Length, (await StreamAsync(model, "Weather?")).ToChatResponse().FinishReason);
        var citation = Assert.Single(await StreamAsync(model, "Weather?"));
        Assert.Equal("Contoso", Assert.IsType<CitationAnnotation>(Assert.Single(Assert.Single(citation.Contents).Annotations!)).Title);

        static async Task<List<ChatResponseUpdate>> StreamAsync(FakeChatClient model, string message)
        {
            List<ChatResponseUpdate> updates = [];
            await foreach (var update in model.GetStreamingResponseAsync(message, cancellationToken: CancellationToken))
            {
                updates.Add(update);
            }

            return updates;
        }
    }

    [Fact]
    public async Task AScriptedFailureFailsItsRequestStreamedOrNot()
    {
        var throttled = new HttpRequestException("Too many requests.", inner: null, HttpStatusCode.TooManyRequests);
        using var model = new FakeChatClient().Script(ScriptedResponse.Fail(throttled), ScriptedResponse.Fail(throttled), "Done.");

        Assert.Same(throttled, await Assert.ThrowsAsync<HttpRequestException>(() => model.GetResponseAsync("One", cancellationToken: CancellationToken)));
        Assert.Same(throttled, await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in model.GetStreamingResponseAsync("Two", cancellationToken: CancellationToken))
            {
            }
        }));
        Assert.Equal("Done.", (await model.GetResponseAsync("Three", cancellationToken: CancellationToken)).Text);
    }

    [Fact]
    public async Task EachAnswerGoesToOneRequestWhenRequestsComeAtOnce()
    {
        var answers = Enumerable.Range(1, 200).Select(number => $"Answer {number}.").ToArray();
        using var model = new FakeChatClient().Script(answers.Select(ScriptedResponse.Text));

        var responses = await Task.WhenAll(Enumerable.Range(1, 200).Select(number =>
            Task.Run(() => model.GetResponseAsync($"Question {number}?", cancellationToken: CancellationToken), CancellationToken)));
        Assert.Equal(answers.Order(), responses.Select(response => response.Text).Order());
        Assert.Equal(200, model.Requests.Count);
    }

    [Fact]
    public void DescribesItselfAsAFakeModel()
    {
        using var model = new FakeChatClient();

        Assert.Equal("fake", model.GetService<ChatClientMetadata>()?.ProviderName);
        Assert.Same(model, model.GetService<IChatClient>());
        Assert.Null(model.GetService<IChatClient>("keyed"));
    }

    private sealed class Marker : AIContent;

    [Fact]
    public async Task AnAgentAsksTheModelThatEverySiloShares()
    {
        // The silos are in the test's process, so they can share one client, which records every agent's requests.
        using var model = new FakeChatClient().Script(request => request.Messages[^1].Text.Contains("Contoso Stride", StringComparison.Ordinal), "Meet Contoso Stride.");
        await using var cluster = await Cluster().WithSilos(2).ConfigureSilo(silo => silo.Services.AddSingleton<IChatClient>(model)).StartAsync(CancellationToken);

        await cluster.Agents.SendAsync(new AgentId("writer", "w-1"), new Briefed("Launch Contoso Stride."), CancellationToken);
        var drafted = await cluster.Deliveries.WaitForAsync(delivery => delivery.Event.Type == "com.contoso.kit.drafted.v1", cancellationToken: CancellationToken);
        Assert.Equal(new Drafted("Meet Contoso Stride."), drafted.Event.GetData(KitJsonContext.Default.Drafted));
        Assert.Equal([ChatRole.System, ChatRole.User], Assert.Single(model.Requests).Messages.Select(message => message.Role));
    }
}
