namespace Spikes.Expressions.Engines;

/// <summary>The engines the spike compares, created once: engines cache an environment per set of declarations.</summary>
public static class AllEngines
{
    public static CellyEngine Celly { get; } = new();

    public static CelNetEngine CelNet { get; } = new();

    public static TelusCelEngine Telus { get; } = new();

    public static PowerFxEngine PowerFx { get; } = new();

    public static IReadOnlyList<IExpressionEngine> List { get; } = [Celly, CelNet, Telus, PowerFx];

    public static IExpressionEngine ById(string id) =>
        List.SingleOrDefault(e => e.Id == id) ?? throw new ArgumentException($"No engine '{id}'; the engines are {string.Join(", ", List.Select(e => e.Id))}.");
}
