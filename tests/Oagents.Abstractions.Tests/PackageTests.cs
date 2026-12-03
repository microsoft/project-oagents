using System.Reflection;

namespace Oagents.Abstractions.Tests;

/// <summary>Checks that the contracts stay free of Orleans, so that clients and tools can use them without a silo's dependencies.</summary>
public sealed class PackageTests
{
    private static readonly Assembly Abstractions = typeof(AgentId).Assembly;

    [Fact]
    public void TheContractsReferenceNoOrleansAssembly() =>
        Assert.DoesNotContain(
            Abstractions.GetReferencedAssemblies(),
            name => name.Name!.StartsWith("Orleans", StringComparison.OrdinalIgnoreCase) || name.Name.StartsWith("Microsoft.Orleans", StringComparison.OrdinalIgnoreCase));

    // A stricter rule than the item asks for: the contracts depend on nothing but .NET, so that a dependency is a decision.
    [Fact]
    public void TheContractsReferenceOnlyTheRuntime()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        Assert.All(
            Abstractions.GetReferencedAssemblies(),
            name => Assert.Equal(runtime, Path.GetDirectoryName(Assembly.Load(name).Location)));
    }
}
