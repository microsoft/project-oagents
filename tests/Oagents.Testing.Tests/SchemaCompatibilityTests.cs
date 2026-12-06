using System.Text.Json;
using static Oagents.Testing.Tests.Revisions;

namespace Oagents.Testing.Tests;

/// <summary>
/// The compatibility of two revisions of an event type's schema, both ways: backward, this revision's readers and the recorded
/// revision's events; forward, the recorded revision's readers and this revision's events.
/// </summary>
public sealed class SchemaCompatibilityTests
{
    private const CompatibilityDirection Backward = CompatibilityDirection.Backward;
    private const CompatibilityDirection Forward = CompatibilityDirection.Forward;

    private static RevisionsJsonContext Json => RevisionsJsonContext.Default;

    [Fact]
    public void ASchemaIsCompatibleWithItself()
    {
        Assert.Empty(Compare(SchemaOf(Json.Order), SchemaOf(Json.Order)));
        Assert.Empty(Compare(SchemaOf(Json.Shape), SchemaOf(Json.Shape)));
        Assert.Empty(Compare(SchemaOf(Json.Folder), SchemaOf(Json.Folder)));
    }

    [Fact]
    public void AnOptionalPropertyComesAndGoes()
    {
        Assert.Empty(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithNote)));
        Assert.Empty(Compare(SchemaOf(Json.OrderWithNote), SchemaOf(Json.Order)));
    }

    [Fact]
    public void ARequiredPropertyNeitherComesNorGoes()
    {
        // New readers need the customer, which old events lack; old readers need the quantity, which new events lack.
        var added = Assert.Single(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithCustomer)));
        Assert.Equal((Backward, "$.Customer", "this revision's readers need it, and the recorded revision's events can lack it"), (added.Direction, added.Path, added.Reason));
        Assert.Equal([(Forward, "$.Quantity")], Places(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithoutQuantity))));

        // A property that becomes optional can be left out, which old readers don't expect; one that becomes required, old
        // events can lack.
        Assert.Equal([(Forward, "$.Quantity")], Places(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithOptionalQuantity))));
        Assert.Equal([(Backward, "$.Quantity")], Places(Compare(SchemaOf(Json.OrderWithOptionalQuantity), SchemaOf(Json.Order))));
    }

    [Fact]
    public void ATypeThatWidensBreaksOldReadersAndOneThatChangesBreaksBoth()
    {
        var fraction = Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithFraction));
        Assert.Equal([(Forward, "$.Quantity")], Places(fraction));
        Assert.Contains(fraction, incompatibility => incompatibility.Reason == "this revision's events can hold a number, which the recorded revision's readers don't take");
        Assert.Equal([(Backward, "$.Quantity"), (Forward, "$.Quantity")], Places(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithText))));

        // Each number type's range shows: a long holds numbers that an int doesn't.
        var wider = Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithLongQuantity));
        Assert.Equal([(Forward, "$.Quantity")], Places(wider));
        Assert.Contains(wider, incompatibility => incompatibility.Reason == "the recorded revision's readers take only numbers up to 2147483647, and this revision's events can hold larger ones");

        // A Guid is a string in a format, which old strings needn't be in.
        Assert.Equal([(Backward, "$.Id")], Places(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithGuid))));
    }

    [Fact]
    public void NumbersReadFromStringsMayBeWrittenAsStrings()
    {
        // A schema can't tell a contract that only reads numbers from strings from one that writes them so, which old
        // readers of numbers can't read.
        var lenient = SchemaOf(new RevisionsJsonContext(new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString }).Order);
        Assert.Equal([(Forward, "$.Quantity")], Places(Compare(SchemaOf(Json.Order), lenient)));
        var text = Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWrittenAsText));
        Assert.Equal([(Forward, "$.Quantity")], Places(text));
        Assert.Contains(text, incompatibility => incompatibility.Reason == "this revision's events can hold a string, which the recorded revision's readers don't take");

        // An integer's strings are a decimal's and a floating-point number's, so with web defaults too, a wider number breaks
        // only old readers.
        Assert.Equal([(Forward, "$.quantity")], Places(Compare(SchemaOf(RevisionsJsonContext.Web.Order), SchemaOf(RevisionsJsonContext.Web.OrderWithFraction))));
    }

    [Fact]
    public void APropertyThatTheContractLeavesOutWhenItsNullIsntRequired()
    {
        // Leaving out null properties makes them optional, which readers that need them can't read.
        var omitting = new RevisionsJsonContext(new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        Assert.Equal([(Forward, "$.Note")], Places(Compare(SchemaOf(Json.OrderWithRequiredNote), SchemaOf(omitting.OrderWithRequiredNote))));

        // A property's own condition comes first: one that's never left out is written, and a required member is needed.
        Assert.Empty(Compare(SchemaOf(Json.OrderWithRequiredNote), SchemaOf(Json.OrderWithAlwaysWrittenNote)));
        Assert.Equal([(Backward, "$.Note")], Places(Compare(SchemaOf(omitting.OrderWithRequiredNote), SchemaOf(omitting.OrderWithAlwaysWrittenNote))));
        Assert.Equal([(Backward, "$.Note")], Places(Compare(SchemaOf(omitting.OrderWithOptionalNote), SchemaOf(omitting.OrderWithNeededNote))));
        Assert.Equal([(Backward, "$.Note")], Places(Compare(SchemaOf(omitting.OrderWithOptionalNote), SchemaOf(omitting.OrderWithRequiredMemberNote))));
    }

    [Fact]
    public void AnEnumWrittenAsANumberHoldsItsUnderlyingTypesNumbers()
    {
        Assert.Empty(Compare(SchemaOf(Json.Prioritized), SchemaOf(Json.PrioritizedByNumber)));
    }

    [Fact]
    public void AnObjectThatHoldsAnyPropertiesHoldsWhatAReaderMightNotTake()
    {
        // A dictionary of any values, a JsonObject, and a type with extension data hold properties they don't declare.
        Assert.Equal([(Backward, "$.Values.*")], Places(Compare(SchemaOf(Json.Bag), SchemaOf(Json.BagOfTexts))));
        Assert.Equal([(Backward, "$.Meta.Count")], Places(Compare(SchemaOf(Json.Annotated), SchemaOf(Json.AnnotatedWithCount))));
        Assert.Equal([(Backward, "$.Note")], Places(Compare(SchemaOf(Json.Extensible), SchemaOf(Json.ExtensibleWithNote))));
    }

    [Fact]
    public void NullBreaksOldReaders()
    {
        var nullable = Assert.Single(Compare(SchemaOf(Json.Order), SchemaOf(Json.OrderWithoutId)));
        Assert.Equal((Forward, "$.Id", "this revision's events can hold null, which the recorded revision's readers don't take"), (nullable.Direction, nullable.Path, nullable.Reason));
    }

    [Fact]
    public void AValueOfAnEnumNeitherComesNorGoes()
    {
        var added = Assert.Single(Compare(SchemaOf(Json.Sized), SchemaOf(Json.SizedWithHuge)));
        Assert.Equal((Forward, "$.Size", "this revision's events can hold \"Huge\", which the recorded revision's readers don't take"), (added.Direction, added.Path, added.Reason));
        Assert.Equal([(Backward, "$.Size")], Places(Compare(SchemaOf(Json.SizedWithHuge), SchemaOf(Json.Sized))));
    }

    [Fact]
    public void AFormOfAPolymorphicPayloadNeitherComesNorGoes()
    {
        var added = Assert.Single(Compare(SchemaOf(Json.Shape), SchemaOf(Json.ShapeWithTriangle)));
        Assert.Equal(
            (Forward, "$<kind=\"triangle\">.kind", "this revision's events can hold \"triangle\", a form that the recorded revision's readers don't know"),
            (added.Direction, added.Path, added.Reason));
        Assert.Equal([(Backward, "$<kind=\"triangle\">.kind")], Places(Compare(SchemaOf(Json.ShapeWithTriangle), SchemaOf(Json.Shape))));

        // A form's own properties follow the rules of any object's.
        Assert.Equal([(Backward, "$<kind=\"circle\">.Name")], Places(Compare(SchemaOf(Json.Shape), SchemaOf(Json.ShapeWithNamedCircles))));
    }

    [Fact]
    public void ARecursiveSchemaIsComparedOnceThroughItsReferences()
    {
        Assert.Equal([(Backward, "$.Size")], Places(Compare(SchemaOf(Json.Folder), SchemaOf(Json.FolderWithSize))));
    }

    [Fact]
    public void ItemsOfACollectionAndValuesOfADictionaryAreCompared()
    {
        Assert.Equal([(Backward, "$.Tags[*]"), (Forward, "$.Tags[*]")], Places(Compare(SchemaOf(Json.Tagged), SchemaOf(Json.TaggedWithNumbers))));
        Assert.Equal([(Backward, "$.Counts.*"), (Forward, "$.Counts.*")], Places(Compare(SchemaOf(Json.Tagged), SchemaOf(Json.TaggedWithTexts))));
    }

    [Fact]
    public void AReaderThatRefusesPropertiesItDoesntKnowBreaksWithAnyNewOne()
    {
        var added = Assert.Single(Compare(SchemaOf(Json.StrictOrder), SchemaOf(Json.StrictOrderWithNote)));
        Assert.Equal((Forward, "$.Note", "the recorded revision's readers take no value here, and this revision's events can hold one"), (added.Direction, added.Path, added.Reason));
    }

    [Theory]
    [InlineData("""{"type":"string","maxLength":10}""", """{"type":"string","maxLength":20}""", "Forward $")]
    [InlineData("""{"type":"string"}""", """{"type":"string","minLength":1}""", "Backward $")]
    [InlineData("""{"type":"string","minLength":2}""", """{"type":"string","minLength":1}""", "Forward $")]
    [InlineData("""{"type":"integer","minimum":0}""", """{"type":"integer","exclusiveMinimum":0}""", "Backward $")]
    [InlineData("""{"type":"integer","maximum":10}""", """{"type":"integer","maximum":5}""", "Backward $")]
    [InlineData("""{"type":"array","items":{"type":"string"}}""", """{"type":"array","items":{"type":"string"},"uniqueItems":true}""", "Backward $")]
    [InlineData("""{"type":"string","pattern":"^a"}""", """{"type":"string","pattern":"^b"}""", "Backward $; Forward $")]
    [InlineData("""{"type":"string","description":"old"}""", """{"type":"string","description":"new","default":"x"}""", "")]
    [InlineData("""{"type":"string","not":{"const":"a"}}""", """{"type":"string","not":{"const":"b"}}""", "Backward $; Forward $")]
    [InlineData("""{"type":"object","properties":{"a":{"$ref":"#/$defs/text"}},"$defs":{"text":{"type":"string"}}}""", """{"type":"object","properties":{"a":{"type":"string"}}}""", "")]
    [InlineData("""{"type":"object"}""", """true""", "Forward $")]
    [InlineData("""{"enum":["a","b"]}""", """{"type":"string"}""", "Forward $")]
    public void BoundsKeywordsAndReferencesAreCompared(string recorded, string current, string expected)
    {
        Assert.Equal(expected, string.Join("; ", Places(Compare(Parse(recorded), Parse(current))).Select(place => $"{place.Direction} {place.Path}")));
    }

    [Fact]
    public void AReferenceToNothingCantBeCompared()
    {
        Assert.Throws<FormatException>(() => Compare(Parse("""{"$ref":"#/$defs/missing"}"""), Parse("""{"type":"string"}""")));
        Assert.Throws<FormatException>(() => Compare(Parse("""{"$ref":"https://example.com/schema.json"}"""), Parse("""{"type":"string"}""")));
    }

    private static IReadOnlyList<SchemaIncompatibility> Compare(JsonElement recorded, JsonElement current) => SchemaCompatibility.Compare(recorded, current);

    private static (CompatibilityDirection Direction, string Path)[] Places(IReadOnlyList<SchemaIncompatibility> incompatibilities) =>
        [.. incompatibilities.Select(incompatibility => (incompatibility.Direction, incompatibility.Path)).Distinct().Order()];

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
