using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oagents.Hosting;
using Oagents.Runtime.Tests.Agents;
using Oagents.Runtime.Tests.Hosting;
using Oagents.Runtime.Tests.Journals;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Runtime.Tests;

/// <summary>
/// The pieces of state that agent classes declare, which the source generator registers, and the JSON Schemas that a silo's
/// <see cref="IAgentStates"/> generates for them from the journal's contracts.
/// </summary>
public sealed class AgentStatesTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASilosAgentStatesHaveTheStateThatItsAgentClassesDeclare()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, configureSilo: silo => silo.UseJsonJournalFormat(WarehouseJsonContext.Default));
        var states = cluster.Cluster.Silos[0].ServiceProvider.GetRequiredService<IAgentStates>();

        Assert.Equal(
            [
                ("backlog", StateKind.Queue, null, typeof(string)),
                ("history", StateKind.Log, null, typeof(string)),
                ("items", StateKind.Set, null, typeof(string)),
                ("last", StateKind.Value, null, typeof(string)),
                ("orders", StateKind.Dictionary, typeof(string), typeof(StoredOrder)),
                ("received", StateKind.List, null, typeof(string)),
                ("stock-orders", StateKind.Dictionary, typeof(string), typeof(StockOrder)),
            ],
            states.Where(state => state.AgentType == "warehouse").Select(state => (state.Name, state.Kind, state.KeyType, state.ValueType)));

        // The pantry declares its items only in releases from version 2, and the generator registers what its class can declare.
        Assert.True(states.TryGet("pantry", "items", out var items));
        Assert.Equal((StateKind.Dictionary, typeof(string), typeof(int)), (items.Kind, items.KeyType, items.ValueType));
        Assert.True(states.TryGet("pantry", "notes", out _));
        Assert.False(states.TryGet("pantry", "oagents.state.version", out _));

        // The silo's schemas come from its journal's contracts, as the registry that options build from the same contracts has them.
        var built = new OagentsOptions().AddAssembly(typeof(WarehouseAgent).Assembly).BuildAgentStates(WarehouseJsonContext.Default);
        var warehouse = states.Where(state => state.AgentType == "warehouse").ToList();
        Assert.Equal(
            warehouse.Select(state => (state.Name, (string?)state.SchemaId)),
            warehouse.Select(state => (state.Name, built.TryGet(state.AgentType, state.Name, out var same) ? same.SchemaId : null)));
    }

    [Fact]
    public void EachKindOfStateHasTheSchemaOfTheStateAsAJsonDocumentHoldsIt()
    {
        var states = new OagentsOptions().AddAssembly(typeof(WarehouseAgent).Assembly).BuildAgentStates(WarehouseJsonContext.Default);

        // A value as its contract writes it, and null too for a reference type, which the value is until it's set.
        var last = SchemaOf(states, "warehouse", "last");
        Assert.Equal("warehouse last", last.GetProperty("title").GetString());
        Assert.Equal("value", last.GetProperty("x-oagents-state").GetString());
        Assert.Equal("""["string","null"]""", last.GetProperty("type").GetRawText());
        var version = SchemaOf(OagentsStates.Registry(), "oagents.agent", "oagents.state.version");
        Assert.Equal("\"integer\"", version.GetProperty("type").GetRawText());
        Assert.Equal(int.MaxValue, version.GetProperty("maximum").GetInt32());

        // A list, a queue and a log are arrays of their items, and a set one of unique items.
        foreach (var (name, kind) in (ReadOnlySpan<(string, string)>)[("received", "list"), ("backlog", "queue"), ("history", "log"), ("items", "set")])
        {
            var collection = SchemaOf(states, "warehouse", name);
            Assert.Equal(kind, collection.GetProperty("x-oagents-state").GetString());
            Assert.Equal("\"array\"", collection.GetProperty("type").GetRawText());
            Assert.Equal("\"string\"", collection.GetProperty("items").GetProperty("type").GetRawText());
            Assert.Equal(kind == "set", collection.TryGetProperty("uniqueItems", out var unique) && unique.GetBoolean());
        }

        // A dictionary is an array of its entries, each with its key and its value.
        var orders = SchemaOf(states, "warehouse", "stock-orders");
        Assert.Equal("dictionary", orders.GetProperty("x-oagents-state").GetString());
        var entry = orders.GetProperty("items");
        Assert.Equal("""["key","value"]""", entry.GetProperty("required").GetRawText());
        Assert.Equal("\"string\"", entry.GetProperty("properties").GetProperty("key").GetProperty("type").GetRawText());
        var line = entry.GetProperty("properties").GetProperty("value").GetProperty("properties").GetProperty("Lines").GetProperty("items");
        Assert.Equal("\"integer\"", line.GetProperty("properties").GetProperty("Quantity").GetProperty("type").GetRawText());

        // Each document's id is the digest of its content, as an event type's schema's is.
        Assert.True(states.TryGet("warehouse", "stock-orders", out var info));
        Assert.Equal(info.SchemaId, orders.GetProperty("$id").GetString());
        Assert.Equal(info.SchemaId, SchemaIds.Of(orders));
    }

    [Fact]
    public void AStateThatHoldsItselfRefersToItsOwnPartsWhereverTheStateHoldsIt()
    {
        var states = new OagentsOptions()
            .AddState("catalog", "root", StateKind.Value, typeof(Category))
            .AddState("catalog", "roots", StateKind.List, typeof(Category))
            .AddState("catalog", "by-name", StateKind.Dictionary, typeof(Category), keyType: typeof(Category))
            .BuildAgentStates(CatalogJsonContext.Default);

        // However the contracts were first looked up: here, the other way round.
        var reversed = new OagentsOptions()
            .AddState("catalog", "root", StateKind.Value, typeof(Category))
            .AddState("catalog", "roots", StateKind.List, typeof(Category))
            .AddState("catalog", "by-name", StateKind.Dictionary, typeof(Category), keyType: typeof(Category))
            .BuildAgentStates(CatalogJsonContext.Default);
        Assert.Equal(reversed.Reverse().Select(state => state.SchemaId).Reverse(), states.Select(state => state.SchemaId));

        foreach (var (name, pointers) in (ReadOnlySpan<(string, string[])>)[("root", ["#/$defs/value", "#/$defs/value"]), ("roots", ["#/items"]), ("by-name", ["#/items/properties/key", "#/items/properties/value"])])
        {
            var schema = SchemaOf(states, "catalog", name);
            var references = References(schema).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(pointers, references);
            foreach (var pointer in references)
            {
                Assert.True(Resolve(schema, pointer).GetProperty("properties").TryGetProperty("Children", out _), $"{name}: {pointer}");
            }
        }

        // The root takes null, which the value is until it's set, and the copy that the categories' children refer to, the
        // root's and the copy's own, doesn't.
        var root = SchemaOf(states, "catalog", "root");
        Assert.Equal("""["object","null"]""", root.GetProperty("type").GetRawText());
        Assert.Equal("\"object\"", root.GetProperty("$defs").GetProperty("value").GetProperty("type").GetRawText());
    }

    [Fact]
    public void AStatesReferencesPointWhereItHoldsThemWhateverItsPropertiesAreNamed()
    {
        // The exporter refers to a type that a second property has to where the first has it: here, through properties whose
        // names are keywords elsewhere, such as default.
        var states = new OagentsOptions()
            .AddState("tenant", "settings", StateKind.Value, typeof(Settings))
            .AddState("tenant", "history", StateKind.Log, typeof(Settings))
            .AddState("tenant", "by-user", StateKind.Dictionary, typeof(Settings), keyType: typeof(string))
            .BuildAgentStates(CatalogJsonContext.Default);

        foreach (var state in states)
        {
            var references = References(state.Schema).ToList();
            Assert.NotEmpty(references);
            Assert.All(references, pointer => Assert.True(Resolve(state.Schema, pointer).TryGetProperty("type", out _), $"{state.Name}: {pointer}"));
        }
    }

    [Fact]
    public void ASiloReportsAFewNamesOfAnAgentTypesStateThatIsntRegistered()
    {
        var map = new StateDeclarationMap([new StateDeclaration("pad", "notes", StateKind.List, null, typeof(string))]);
        Assert.Equal(UnregisteredState.Registered, map.Report(new StateDeclaration("pad", "notes", StateKind.List, null, typeof(string)), out _));

        // Each name once, a few names at most, and then once that there are more: names that aren't constants can be many.
        var reports = Enumerable.Range(0, StateDeclarationMap.ReportedNames + 5)
            .Select(page => map.Report(new StateDeclaration("pad", $"page-{page}", StateKind.List, null, typeof(string)), out _))
            .ToList();
        Assert.Equal(
            [.. Enumerable.Repeat(UnregisteredState.New, StateDeclarationMap.ReportedNames), UnregisteredState.More, .. Enumerable.Repeat(UnregisteredState.Reported, 4)],
            reports);
        Assert.Equal(UnregisteredState.Reported, map.Report(new StateDeclaration("pad", "page-0", StateKind.List, null, typeof(string)), out _));

        // Another agent type's are its own; and a registered name declared otherwise says how it's registered.
        Assert.Equal(UnregisteredState.New, map.Report(new StateDeclaration("board", "page-0", StateKind.List, null, typeof(string)), out var registered));
        Assert.Null(registered);
        Assert.Equal(UnregisteredState.Reported, map.Report(new StateDeclaration("pad", "notes", StateKind.Set, null, typeof(string)), out registered));
        Assert.Equal(StateKind.List, registered?.Kind);
    }

    [Fact]
    public void AStateWhoseTypesTheJournalHasNoContractForHasNoSchema()
    {
        var states = new OagentsOptions().AddState("catalog", "root", StateKind.Value, typeof(Category)).BuildAgentStates(WarehouseJsonContext.Default);
        Assert.True(states.TryGet("catalog", "root", out var root));

        var missing = Assert.Throws<InvalidOperationException>(() => root.Schema);
        Assert.StartsWith(
            $"Agent type 'catalog' has state 'root' of {typeof(Category)}, which the JSON journal has no contract for: add {typeof(Category)} to the JSON context that the silo registers with UseJsonJournalFormat",
            missing.Message,
            StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => root.SchemaId);

        // A type that only Oagents' own contracts have, which a silo's journal has too, has one.
        var visits = new OagentsOptions().AddState("catalog", "visits", StateKind.Value, typeof(uint)).BuildAgentStates(CatalogJsonContext.Default);
        Assert.Equal(uint.MaxValue, SchemaOf(visits, "catalog", "visits").GetProperty("maximum").GetUInt32());
    }

    [Fact]
    public void APieceOfStateHasOneKindAndOneType()
    {
        var once = new OagentsOptions()
            .AddState("catalog", "roots", StateKind.List, typeof(Category))
            .AddState("catalog", "roots", StateKind.List, typeof(Category))
            .BuildAgentStates(CatalogJsonContext.Default);
        Assert.Single(once);

        var twice = new OagentsOptions().AddState("catalog", "roots", StateKind.List, typeof(Category)).AddState("catalog", "roots", StateKind.Set, typeof(Category));
        var refused = Assert.Throws<InvalidOperationException>(() => twice.BuildAgentStates(CatalogJsonContext.Default));
        Assert.Equal(
            $"Agent type 'catalog' has state 'roots' registered as a list of {typeof(Category)}, and as a set of {typeof(Category)}: a piece of state has one kind and one type, which its journal holds. A piece of state whose type changes takes a new name, to which the next state version migrates it.",
            refused.Message);
    }

    [Fact]
    public void AddStateTakesWhatAnAgentClassCanDeclare()
    {
        var options = new OagentsOptions();
        var notAnAgentType = "Catalog";
        Assert.Throws<ArgumentException>(() => options.AddState(notAnAgentType, "roots", StateKind.List, typeof(Category)));
        Assert.Throws<ArgumentException>(() => options.AddState("catalog", " ", StateKind.List, typeof(Category)));
        Assert.Throws<ArgumentException>(() => options.AddState("catalog", "Oagents.roots", StateKind.List, typeof(Category)));
        Assert.Throws<ArgumentOutOfRangeException>(() => options.AddState("catalog", "roots", (StateKind)42, typeof(Category)));
        Assert.Throws<ArgumentException>(() => options.AddState("catalog", "roots", StateKind.Dictionary, typeof(Category)));
        Assert.Throws<ArgumentException>(() => options.AddState("catalog", "roots", StateKind.Set, typeof(Category), keyType: typeof(string)));
        Assert.Throws<ArgumentException>(() => options.AddState("catalog", "roots", StateKind.List, typeof(List<>)));
        Assert.Empty(options.BuildAgentStates(CatalogJsonContext.Default));
    }

    [Fact]
    public async Task AnAgentsStateThatIsntRegisteredAsItsClassDeclaresItIsReportedOnce()
    {
        var logs = new RecordingLoggerProvider();
        await using var cluster = await AgentCluster.StartAsync(
            CancellationToken,
            oagents: options => options
                .AddState("scratchpad", "drafts", StateKind.List, typeof(int))
                .AddState("scratchpad", "tags", StateKind.Set, typeof(string)),
            configureSilo: silo => silo.Services.AddSingleton<ILoggerProvider>(logs));

        foreach (var key in (string[])["s-1", "s-2"])
        {
            Assert.Empty(await cluster.Client.GetGrain<IScratchpadProbe>(cluster.Resolver.GetGrainId(new AgentId("scratchpad", key))).GetNotesAsync());
        }

        // Its notebook declares its state where the generator doesn't look: code registered its drafts otherwise, and its tags alike.
        Assert.Equal(
            [
                $"Agent type scratchpad declares state drafts, a list of {typeof(string)}, which is registered as a list of {typeof(int)}",
                $"Agent type scratchpad declares state notes, a list of {typeof(string)}, which isn't registered",
            ],
            logs.Messages(1008).Select(message => message[..message.IndexOf(": so", StringComparison.Ordinal)]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheStateThatOagentsJournalsForEveryAgentIsListed()
    {
        await using var cluster = await AgentCluster.StartAsync(CancellationToken, configureSilo: silo => silo.Services.AddSingleton(new PantryRelease { Version = 1 }));
        await cluster.Agents.SendAsync(new AgentId("pantry", "p-1"), new Reminded("pear 2"), CancellationToken);
        await cluster.SettleAsync(CancellationToken);

        var declared = cluster.Journals.Of(new AgentId("pantry", "p-1")).Entries
            .Where(entry => entry.State == "directory" && entry.Command == "set" && entry.Change[1].GetString()!.StartsWith("oagents.", StringComparison.Ordinal))
            .Select(entry => entry.Change[1].GetString()!);
        Assert.Equal(
            OagentsStates.Declarations.Where(state => state.AgentType == OagentsStates.Agent).Select(state => state.Name).Order(StringComparer.Ordinal),
            declared.Order(StringComparer.Ordinal));

        var registry = OagentsStates.Registry();
        Assert.Equal(OagentsStates.Declarations.Count, registry.Count);
        Assert.All(registry, state => Assert.StartsWith("urn:oagents:schema:", state.SchemaId, StringComparison.Ordinal));
    }

    private static JsonElement SchemaOf(IAgentStates states, string agentType, string name)
    {
        Assert.True(states.TryGet(agentType, name, out var state), $"{agentType} has no state '{name}'.");
        return state.Schema;
    }

    private static IEnumerable<string> References(JsonElement schema) => schema.ValueKind switch
    {
        JsonValueKind.Object => schema.EnumerateObject().SelectMany(property =>
            property.Name == "$ref" ? [property.Value.GetString()!] : References(property.Value)),
        JsonValueKind.Array => schema.EnumerateArray().SelectMany(References),
        _ => [],
    };

    private static JsonElement Resolve(JsonElement root, string pointer)
    {
        var resolved = root;
        foreach (var token in pointer.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = resolved.ValueKind == JsonValueKind.Array ? resolved[int.Parse(token, System.Globalization.CultureInfo.InvariantCulture)] : resolved.GetProperty(token);
        }

        return resolved;
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(int EventId, string Message)> _logs = new();

        public IEnumerable<string> Messages(int eventId) => _logs.Where(log => log.EventId == eventId).Select(log => log.Message);

        public ILogger CreateLogger(string categoryName) => new Logger(_logs);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<(int EventId, string Message)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    logs.Enqueue((eventId.Id, formatter(state, exception)));
                }
            }
        }
    }
}

/// <summary>A category of a catalog, which holds categories of its own.</summary>
public sealed record Category(string Name, Category[] Children);

/// <summary>A tenant's settings: the current profile, and the default, which properties of the same type hold.</summary>
public sealed record Settings(Profile Current, [property: JsonPropertyName("default")] Profile Fallback);

public sealed record Profile(List<string> Tags);

[JsonSerializable(typeof(Category))]
[JsonSerializable(typeof(Settings))]
public sealed partial class CatalogJsonContext : JsonSerializerContext;

public interface IScratchpadProbe : IGrainWithStringKey
{
    Task<string[]> GetNotesAsync();
}

/// <summary>Keeps notes in a notebook, which declares them where the source generator doesn't look.</summary>
[Agent("scratchpad")]
public sealed class ScratchpadAgent(AgentContext context) : Agent(context), IScratchpadProbe
{
    private readonly Notebook _notebook = new(context.State);

    public Task<string[]> GetNotesAsync() => Task.FromResult<string[]>([.. _notebook.Notes, .. _notebook.Drafts, .. _notebook.Tags]);
}

/// <summary>Notes, drafts and tags, which an agent keeps in its state.</summary>
public sealed class Notebook(AgentState state)
{
    public IDurableList<string> Notes { get; } = state.GetOrAddList<string>("notes");

    public IDurableList<string> Drafts { get; } = state.GetOrAddList<string>("drafts");

    public IDurableSet<string> Tags { get; } = state.GetOrAddSet<string>("tags");
}
