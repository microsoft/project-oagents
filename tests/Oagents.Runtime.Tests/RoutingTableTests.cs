using Oagents.Runtime.Tests.Agents;

namespace Oagents.Runtime.Tests;

/// <summary>How a routing table resolves a published event to the agents that receive it.</summary>
public sealed class RoutingTableTests
{
    private const string Placed = EventTypes.OrderPlaced;
    private const string Issued = EventTypes.InvoiceIssued;

    [Fact]
    public void EachKindOfSubscriptionRoutesToItsAgents()
    {
        var table = Table(
            Subscription.ForType(Placed, "billing"),
            Subscription.ForPrefix("com.contoso.billing.", "audit"),
            Subscription.ForAgent(Issued, new AgentId("ledger", "all")));

        Assert.Equal([new AgentId("billing", "acme")], table.Resolve(Placed, "acme", tenant: null));
        Assert.Equal([new AgentId("ledger", "all"), new AgentId("audit", "acme")], table.Resolve(Issued, "acme", tenant: null));

        // A prefix is whole segments, and the type must start with it; other types reach no one.
        Assert.Empty(Table(Subscription.ForPrefix("com.contoso.bill.", "audit")).Resolve(Issued, "acme", tenant: null));
        Assert.Empty(table.Resolve("com.contoso.orders.shipped.v1", "acme", tenant: null));
    }

    [Fact]
    public void AnEventReachesEachAgentOnce()
    {
        var table = Table(
            Subscription.ForType(Issued, "audit"),
            Subscription.ForPrefix("com.contoso.", "audit"),
            Subscription.ForPrefix("com.contoso.billing.", "audit"));
        Assert.Equal([new AgentId("audit", "acme")], table.Resolve(Issued, "acme", tenant: null));
    }

    [Fact]
    public void ATenantsEventsReachOnlyThatTenantsAgents()
    {
        var table = Table(
            Subscription.ForType(Issued, "ledger"),
            Subscription.ForType(Issued, "contoso-ledger", tenant: "contoso"),
            Subscription.ForAgent(Issued, new AgentId("audit", "all")),
            Subscription.ForAgent(Issued, new AgentId("audit", "contoso"), tenant: "contoso"));

        // A tenant's agents are keyed within the tenant, so tenants that use the same subject never share an agent.
        Assert.Equal(
            [new AgentId("ledger", "contoso/acme"), new AgentId("contoso-ledger", "contoso/acme"), new AgentId("audit", "contoso")],
            table.Resolve(Issued, "acme", "contoso"));
        Assert.Equal([new AgentId("ledger", "fabrikam/acme")], table.Resolve(Issued, "acme", "fabrikam"));

        // An event without a tenant reaches the subscriptions without one: a fixed one's agent receives those alone.
        Assert.Equal([new AgentId("ledger", "acme"), new AgentId("audit", "all")], table.Resolve(Issued, "acme", tenant: null));
    }

    [Fact]
    public void AnEventWithoutASubjectReachesOnlyFixedSubscriptions()
    {
        // Subscriptions that key agents by subject don't match it, so adding one never stops the event reaching another.
        var table = Table(
            Subscription.ForType(Issued, "ledger"),
            Subscription.ForPrefix("com.contoso.", "audit"),
            Subscription.ForAgent(Issued, new AgentId("audit", "all")));
        Assert.Equal([new AgentId("audit", "all")], table.Resolve(Issued, null, null));
        Assert.Empty(Table(Subscription.ForType(Issued, "ledger")).Resolve(Issued, null, null));

        // Nor do they match a subject that can't make a key.
        Assert.Empty(Table(Subscription.ForType(Issued, "ledger")).Resolve(Issued, ".", null));
        Assert.Empty(Table(Subscription.ForType(Issued, "ledger")).Resolve(Issued, new string('s', 1000), new string('t', 100)));
    }

    [Fact]
    public void NoTwoSubjectsAndTenantsMakeTheSameKey()
    {
        Assert.Equal("initech", RoutingTable.KeyOf("initech", null));
        Assert.Equal("contoso/initech", RoutingTable.KeyOf("initech", "contoso"));

        // A subject or tenant with a slash can't pass for another tenant's agent, or for a tenant's from no tenant.
        Assert.Equal("contoso%2Finitech", RoutingTable.KeyOf("contoso/initech", null));
        Assert.Equal("contoso/eu%2Finitech", RoutingTable.KeyOf("eu/initech", "contoso"));
        Assert.Equal("contoso%2Feu/initech", RoutingTable.KeyOf("initech", "contoso/eu"));
        Assert.Equal("100%25%2F2", RoutingTable.KeyOf("100%/2", null));
        Assert.NotEqual(RoutingTable.KeyOf("contoso%2Finitech", null), RoutingTable.KeyOf("contoso/initech", null));

        var table = Table(Subscription.ForType(Issued, "ledger"));
        Assert.NotEqual(table.Resolve(Issued, "contoso/initech", null), table.Resolve(Issued, "initech", "contoso"));
    }

    [Fact]
    public void ATableRoutesWithTheSubscriptionsDeclaredInCodeAndTheRegistrys()
    {
        var declared = new[] { Subscription.ForType(Placed, "billing") };
        var epoch = Guid.NewGuid();
        var table = RoutingTable.Create(declared, epoch, 3, [Subscription.ForType(Placed, "audit"), Subscription.ForType(Placed, "billing")]);
        Assert.Equal([new AgentId("billing", "acme"), new AgentId("audit", "acme")], table.Resolve(Placed, "acme", null));
        Assert.Equal(2, table.Count);

        // A newer version replaces it, and so does any version of a registry that started again.
        Assert.True(RoutingTable.Initial(declared).IsOlderThan(epoch, 0));
        Assert.True(table.IsOlderThan(epoch, 4));
        Assert.False(table.IsOlderThan(epoch, 3));
        Assert.False(table.IsOlderThan(epoch, 2));
        Assert.True(table.IsOlderThan(Guid.NewGuid(), 1));
    }

    [Theory]
    [InlineData(SubscriptionKind.Type, "com.contoso.orders.placed", "billing", null, null, "eventType")]
    [InlineData(SubscriptionKind.Prefix, "com.contoso", "billing", null, null, "eventType")]
    [InlineData(SubscriptionKind.Prefix, "Com.contoso.", "billing", null, null, "eventType")]
    [InlineData(SubscriptionKind.Prefix, ".", "billing", null, null, "eventType")]
    [InlineData(SubscriptionKind.Type, Placed, "Billing", null, null, "agentType")]
    [InlineData(SubscriptionKind.Type, Placed, "billing", "acme", null, "agentKey")]
    [InlineData(SubscriptionKind.Fixed, Placed, "billing", null, null, "agentKey")]
    [InlineData(SubscriptionKind.Type, Placed, "billing", null, "", "tenant")]
    [InlineData((SubscriptionKind)7, Placed, "billing", null, null, "kind")]
    public void ASubscriptionIsCheckedWhenItsMade(SubscriptionKind kind, string eventType, string agentType, string? agentKey, string? tenant, string parameter)
    {
        var error = Assert.Throws<ArgumentException>(() => new Subscription(kind, eventType, agentType, agentKey, tenant));
        Assert.Equal(parameter, error.ParamName);
    }

    private static RoutingTable Table(params Subscription[] subscriptions) => RoutingTable.Initial(subscriptions);
}
