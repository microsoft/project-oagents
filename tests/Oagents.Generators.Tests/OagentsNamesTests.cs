using Oagents.Runtime;

namespace Oagents.Generators.Tests;

/// <summary>
/// The analyzers check names as the runtime does, with the same patterns, refuse only cron expressions that the runtime
/// refuses, and spot event types not in the past tense.
/// </summary>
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

    public static TheoryData<string> ScheduleNames =>
    [
        "digest",
        "reply/p-1",
        "a b",
        " ",
        "jos\u00e9",
        "\ud83d\ude00",
        "",
        "bad\nname",
        "tab\t",
        "\u0085next",
        "\u007f",
        "half \ud83d",
        "\ude00 low",
        "\ude00\ud83d",

        // Both sides of the limit, with a pair at its end.
        new string('x', OagentsNames.ScheduleNameMaxLength),
        new string('x', OagentsNames.ScheduleNameMaxLength + 1),
        new string('x', OagentsNames.ScheduleNameMaxLength - 2) + "\ud83d\ude00",
        new string('x', OagentsNames.ScheduleNameMaxLength - 1) + "\ud83d\ude00",
    ];

    // Enumerated as the test runs, since a surrogate without its pair doesn't survive the serialization of discovered cases.
    [Theory]
    [MemberData(nameof(ScheduleNames), DisableDiscoveryEnumeration = true)]
    public void ChecksSchedulesNamesAsTheRuntimeDoes(string candidate) =>
        Assert.Equal(Accepts(() => AgentSchedules.CheckName(candidate)), OagentsNames.IsScheduleName(candidate));

    public static TheoryData<string> CronExpressions =>
    [
        "0 9 * * *",
        "0\t9  * * * ",
        "*/30 * * * * *",
        "H 9 * * MON-FRI",
        "H/15 * * * *",
        "0 9 * * mon-fri",
        "0 9 ? * MON",
        "0 9 LW * 5L,FRI#3",
        "0 9 L-3 * *",
        "@daily",
        "@DAILY",
        "@every_second",

        // What only the runtime refuses: values outside their fields' ranges, a lowercase h, and an expression that never occurs.
        "h 9 * * *",
        "60 9 * * *",
        "0 9 * * 8",
        "*/0 * * * *",
        "0 0 30 2 *",

        // What both refuse.
        "",
        " ",
        "9 * *",
        "0 0 9 * * ? 2030",
        "@reboot",
        "@ daily",
        "@daily x",
        "0 9 * * MON;FRI",
        "0 9 * * 1.5",
        "0 9 * * _",
        "0 9 * * +1",
        "H(0-29) * * * *",
        "0 9 * * \u0661",
    ];

    [Theory]
    [MemberData(nameof(CronExpressions))]
    public void RefusesOnlyCronExpressionsThatTheRuntimeRefuses(string candidate)
    {
        if (OagentsNames.CronProblem(candidate) is not null)
        {
            Assert.False(Accepts(() => CronSchedule.Check(candidate)), $"The runtime takes '{candidate}', which the analyzer refuses.");
        }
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

    // Whether the runtime takes what a check of its checks.
    private static bool Accepts(Action check)
    {
        try
        {
            check();
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
