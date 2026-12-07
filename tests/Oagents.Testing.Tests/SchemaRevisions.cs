using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Oagents.Hosting;

namespace Oagents.Testing.Tests;

// Revisions of one event type's payload, as an application would change it: each record is another revision of the same
// event type, since a schema names no CLR type.
public sealed record Order(string Id, int Quantity);

public sealed record OrderWithNote(string Id, int Quantity, string? Note = null);

public sealed record OrderWithNumberNote(string Id, int Quantity, int? Note = null);

public sealed record OrderWithCustomer(string Id, int Quantity, string Customer);

public sealed record OrderWithoutQuantity(string Id);

public sealed record OrderWithOptionalQuantity(string Id, int Quantity = 1);

public sealed record OrderWithFraction(string Id, double Quantity);

public sealed record OrderWithText(string Id, string Quantity);

public sealed record OrderWithoutId(string? Id, int Quantity);

public sealed record OrderWithGuid(Guid Id, int Quantity);

public sealed record OrderWithLongQuantity(string Id, long Quantity);

public sealed record OrderWrittenAsText(string Id, [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] int Quantity);

public sealed record OrderWithRequiredNote(string Id, int Quantity, string? Note);

public sealed record OrderWithAlwaysWrittenNote(string Id, int Quantity, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Note);

public sealed record OrderWithOptionalNote(string Id, int Quantity)
{
    public string? Note { get; init; }
}

public sealed record OrderWithNeededNote(string Id, int Quantity)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? Note { get; init; }
}

public sealed record OrderWithRequiredMemberNote(string Id, int Quantity)
{
    public required string? Note { get; init; }
}

public enum Priority
{
    Low,
    High,
}

public sealed record Prioritized(string Id, Priority Priority);

public sealed record PrioritizedByNumber(string Id, int Priority);

public sealed record Bag(string Id, Dictionary<string, object> Values);

public sealed record BagOfTexts(string Id, Dictionary<string, string> Values);

public sealed record Annotated(string Id, JsonObject? Meta);

public sealed record Counted(int? Count = null);

public sealed record AnnotatedWithCount(string Id, Counted? Meta);

public sealed record Extensible(string Id)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed record ExtensibleWithNote(string Id, string? Note = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<Size>))]
public enum Size
{
    Small,
    Large,
}

[JsonConverter(typeof(JsonStringEnumConverter<SizeWithHuge>))]
public enum SizeWithHuge
{
    Small,
    Large,
    Huge,
}

public sealed record Sized(string Id, Size Size);

public sealed record SizedWithHuge(string Id, SizeWithHuge Size);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Circle), "circle")]
[JsonDerivedType(typeof(Square), "square")]
public abstract record Shape;

public sealed record Circle(double Radius) : Shape;

public sealed record Square(double Side) : Shape;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Circle2), "circle")]
[JsonDerivedType(typeof(Square2), "square")]
[JsonDerivedType(typeof(Triangle2), "triangle")]
public abstract record ShapeWithTriangle;

public sealed record Circle2(double Radius) : ShapeWithTriangle;

public sealed record Square2(double Side) : ShapeWithTriangle;

public sealed record Triangle2(double Base, double Height) : ShapeWithTriangle;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Circle3), "circle")]
[JsonDerivedType(typeof(Square3), "square")]
public abstract record ShapeWithNamedCircles;

public sealed record Circle3(double Radius, string Name) : ShapeWithNamedCircles;

public sealed record Square3(double Side) : ShapeWithNamedCircles;

public sealed record Folder(string Name, IReadOnlyList<Folder> Children);

/// <summary>A folder's JSON, written out by a type that doesn't hold itself.</summary>
public sealed record FolderTree(string Name, IReadOnlyList<Folder> Children);

/// <summary>A tree's node: a value that holds others of its type.</summary>
public readonly record struct TreeNode(string Name, TreeNode[] Children);

/// <summary>A tree's node's JSON, written out by a value type that doesn't hold itself.</summary>
public readonly record struct TreeRoot(string Name, TreeNode[] Children);

public sealed record FolderWithSize(string Name, IReadOnlyList<FolderWithSize> Children, long Size);

public sealed record Tagged(IReadOnlyList<string> Tags, Dictionary<string, int> Counts);

public sealed record TaggedWithNumbers(IReadOnlyList<int> Tags, Dictionary<string, int> Counts);

public sealed record TaggedWithTexts(IReadOnlyList<string> Tags, Dictionary<string, string> Counts);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StrictOrder(string Id, int Quantity);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StrictOrderWithNote(string Id, int Quantity, string? Note = null);

[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(OrderWithNote))]
[JsonSerializable(typeof(OrderWithNumberNote))]
[JsonSerializable(typeof(OrderWithCustomer))]
[JsonSerializable(typeof(OrderWithoutQuantity))]
[JsonSerializable(typeof(OrderWithOptionalQuantity))]
[JsonSerializable(typeof(OrderWithFraction))]
[JsonSerializable(typeof(OrderWithText))]
[JsonSerializable(typeof(OrderWithoutId))]
[JsonSerializable(typeof(OrderWithGuid))]
[JsonSerializable(typeof(OrderWithLongQuantity))]
[JsonSerializable(typeof(OrderWrittenAsText))]
[JsonSerializable(typeof(OrderWithRequiredNote))]
[JsonSerializable(typeof(OrderWithAlwaysWrittenNote))]
[JsonSerializable(typeof(OrderWithOptionalNote))]
[JsonSerializable(typeof(OrderWithNeededNote))]
[JsonSerializable(typeof(OrderWithRequiredMemberNote))]
[JsonSerializable(typeof(Prioritized))]
[JsonSerializable(typeof(PrioritizedByNumber))]
[JsonSerializable(typeof(Bag))]
[JsonSerializable(typeof(BagOfTexts))]
[JsonSerializable(typeof(Annotated))]
[JsonSerializable(typeof(AnnotatedWithCount))]
[JsonSerializable(typeof(Extensible))]
[JsonSerializable(typeof(ExtensibleWithNote))]
[JsonSerializable(typeof(Sized))]
[JsonSerializable(typeof(SizedWithHuge))]
[JsonSerializable(typeof(Shape))]
[JsonSerializable(typeof(ShapeWithTriangle))]
[JsonSerializable(typeof(ShapeWithNamedCircles))]
[JsonSerializable(typeof(Folder))]
[JsonSerializable(typeof(FolderTree))]
[JsonSerializable(typeof(TreeNode))]
[JsonSerializable(typeof(TreeRoot))]
[JsonSerializable(typeof(FolderWithSize))]
[JsonSerializable(typeof(Tagged))]
[JsonSerializable(typeof(TaggedWithNumbers))]
[JsonSerializable(typeof(TaggedWithTexts))]
[JsonSerializable(typeof(StrictOrder))]
[JsonSerializable(typeof(StrictOrderWithNote))]
public sealed partial class RevisionsJsonContext : JsonSerializerContext
{
    /// <summary>The same contracts with web defaults: camel case, and numbers read from strings too.</summary>
    public static RevisionsJsonContext Web { get; } = new(new JsonSerializerOptions(JsonSerializerDefaults.Web));
}

/// <summary>Schemas of payload revisions, as the event-type registry generates them for one event type.</summary>
public static class Revisions
{
    public const string EventType = "com.contoso.tests.order-placed.v1";

    public static JsonElement SchemaOf<T>(JsonTypeInfo<T> contract)
        where T : notnull => RegistryOf(contract).Single().Schema;

    public static IEventTypes RegistryOf<T>(JsonTypeInfo<T> contract)
        where T : notnull => new OagentsOptions().AddEventType(EventType, contract).BuildEventTypes();
}
