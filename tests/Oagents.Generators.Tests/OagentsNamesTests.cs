namespace Oagents.Generators.Tests;

/// <summary>The analyzers check names as the runtime does, with the same patterns, and spot event types not in the past tense.</summary>
public sealed class OagentsNamesTests
{
    public static TheoryData<string> Candidates =>
    [
        "com.contoso.orders.placed.v1",
        "com.contoso.order-items.placed.v123456789",
        "com.contoso.orders.placed.v1234567890",
        "com.contoso.orders.placed.v0",
        "com.contoso.orders.placed.v01",
        "com.contoso.orders.placed",
        "com.contoso.v1",
        "com.contoso.-orders.placed.v1",
        "com.contoso.orders-.placed.v1",
        "com.contoso..orders.placed.v1",
        "Com.contoso.orders.placed.v1",
        "com.contoso.orders.placed.v1\n",
        "com.contoso.orders.placed.v1 ",
        "com.contoso.orders.",
        "com.",
        "com",
        ".",
        "com..",
        "-com.",
        "billing",
        "marketing.writer",
        "a",
        "0",
        "billing-",
        "-billing",
        "bill--ing",
        "billing..eu",
        "Billing",
        "billing_agent",
        "bïlling",
        "",

        // Both sides of each limit.
        EventType(EventTypeName.MaxLength),
        EventType(EventTypeName.MaxLength + 1),
        new string('a', EventTypeName.MaxLength - 1) + ".",
        new string('a', EventTypeName.MaxLength) + ".",
        new string('a', AgentId.MaxTypeLength),
        new string('a', AgentId.MaxTypeLength + 1),
    ];

    [Theory]
    [MemberData(nameof(Candidates))]
    public void ChecksNamesAsTheRuntimeDoes(string candidate)
    {
        Assert.Equal(EventTypeName.IsValid(candidate), OagentsNames.IsEventType(candidate));
        Assert.Equal(EventTypeName.IsValidPrefix(candidate), OagentsNames.IsPrefix(candidate));
        Assert.Equal(AgentId.IsValidType(candidate), OagentsNames.IsAgentType(candidate));
    }

    [Theory]
    [InlineData("com.contoso.orders.placed.v1", null)]
    [InlineData("com.contoso.steps.step-taken.v1", null)]
    [InlineData("com.contoso.search.index-rebuilt.v1", null)]
    [InlineData("com.contoso.mail.sent.v1", null)]
    [InlineData("com.contoso.invoices.paid.v1", null)]
    [InlineData("com.contoso.v2.orders.seen.v12", null)]
    [InlineData("com.contoso.orders.place.v1", "place")]
    [InlineData("com.contoso.orders.order-place.v1", "place")]
    [InlineData("com.contoso.orders.update.v1", "update")]
    [InlineData("com.contoso.beds.bed.v1", "bed")]
    [InlineData("com.contoso.v1.orders.v.v1", "v")]
    public void SpotsEventTypesThatDontEndInAPastTenseVerb(string name, string? word) => Assert.Equal(word, OagentsNames.NotPastTense(name));

    // An event type name of a length.
    private static string EventType(int length) => "com.contoso." + new string('a', length - "com.contoso..v1".Length) + ".v1";
}
