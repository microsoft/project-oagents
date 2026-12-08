namespace Oagents.Expressions.Tests;

/// <summary>
/// Variables are typed by their JSON Schemas, as Kubernetes types a custom resource's rules: objects are struct types
/// whose fields the checker knows, numbers are ints or doubles as their schemas say, date-times are timestamps, and what a
/// schema doesn't type, or lets be null, is <c>dyn</c>.
/// </summary>
public sealed class SchemaTypingTests
{
    private static readonly ExpressionVariables Claim = Cel.Variables("""
        {
          "input": {
            "type": "object",
            "properties": {
              "amount": { "type": "number" },
              "count": { "type": "integer" },
              "first-name": { "type": "string" },
              "filedAt": { "type": "string", "format": "date-time" },
              "address": { "type": "object", "properties": { "city": { "type": "string" } } },
              "labels": { "type": "object", "additionalProperties": { "type": "string" } },
              "extra": { "type": "object" },
              "lines": { "type": "array", "items": { "type": "object", "properties": { "price": { "type": "number" } } } },
              "reviewer": { "type": ["object", "null"], "properties": { "name": { "type": "string" } } },
              "code": { "type": ["integer", "string"] },
              "detail": { "anyOf": [{ "type": "string" }, { "type": "number" }] }
            }
          }
        }
        """);

    [Fact]
    public void AnObjectsFieldsAreCheckedAsItCompilesAndAnAbsentOneFailsAsItsEvaluatedUnlessHasAsks()
    {
        var values = """{ "input": { "amount": 10 } }""";

        Assert.Contains(Cel.Evaluator.Compile("input.lines.all(l, l.prize > 0.0)", Claim).Errors, e => e.Message == "undefined field 'prize'");
        Assert.Equal("no such key: address", Cel.Evaluate("input.address.city == 'Oslo'", Claim, values).Error);
        Assert.False(Cel.Evaluate("has(input.address) && input.address.city == 'Oslo'", Claim, values).IsTrue);
        Assert.True(Cel.Evaluate("has(input.address) && input.address.city == 'Oslo'", Claim, """{ "input": { "address": { "city": "Oslo" } } }""").IsTrue);
    }

    [Fact]
    public void APropertyWhoseNameIsntAnIdentifierIsSelectedWithBackticks() =>
        Assert.Equal("\"Ada\"", Cel.Value("input.`first-name`", Claim, """{ "input": { "first-name": "Ada" } }"""));

    [Fact]
    public void AnObjectWithoutPropertiesIsAMap()
    {
        var values = """{ "input": { "labels": { "team": "billing" }, "extra": { "n": 1, "s": "x" } } }""";

        Assert.Equal("map(string, string)", Cel.Compile("input.labels", Claim).ResultType);
        Assert.Equal("map(string, dyn)", Cel.Compile("input.extra", Claim).ResultType);
        Assert.True(Cel.Evaluate("input.labels['team'] == 'billing' && input.labels.team == 'billing' && 'team' in input.labels", Claim, values).IsTrue);
        Assert.True(Cel.Evaluate("input.extra.n == 1 && input.extra.s == 'x'", Claim, values).IsTrue);
    }

    [Fact]
    public void AnIntegerIsAnIntAndANumberADoubleHoweverTheyreWritten()
    {
        var values = """{ "input": { "amount": 750, "count": 3.0 } }""";

        Assert.True(Cel.Evaluate("type(input.amount) == double && input.amount + 100.0 == 850.0", Claim, values).IsTrue);
        Assert.True(Cel.Evaluate("type(input.count) == int && input.count + 1 == 4", Claim, values).IsTrue);
        Assert.Contains(Cel.Evaluator.Compile("input.amount + 100", Claim).Errors, e => e.Message.Contains("'(double, int)'", StringComparison.Ordinal));
        Assert.Contains(Cel.Evaluator.Compile("input.count + 1.5", Claim).Errors, e => e.Message.Contains("'(int, double)'", StringComparison.Ordinal));
    }

    [Fact]
    public void ADateTimeIsATimestamp()
    {
        var values = """{ "input": { "filedAt": "2026-12-07T10:00:00Z" } }""";

        Assert.Equal("google.protobuf.Timestamp", Cel.Compile("input.filedAt", Claim).ResultType);
        Assert.True(Cel.Evaluate("input.filedAt.getHours('Europe/Amsterdam') == 11", Claim, values).IsTrue);
        Assert.True(Cel.Evaluate("input.filedAt + duration('48h') > timestamp('2026-12-09T09:59:59Z')", Claim, values).IsTrue);
    }

    [Fact]
    public void ASchemaThatTakesNullIsDynSoThatItCanBeComparedWithNull()
    {
        Assert.Equal("dyn", Cel.Compile("input.reviewer", Claim).ResultType);
        Assert.True(Cel.Evaluate("input.reviewer == null", Claim, """{ "input": { "reviewer": null } }""").IsTrue);
        Assert.True(Cel.Evaluate("input.reviewer != null && input.reviewer.name == 'Ada'", Claim, """{ "input": { "reviewer": { "name": "Ada" } } }""").IsTrue);

        // Its fields are checked as the expression is evaluated.
        Assert.Equal("no such key: nmae", Cel.Evaluate("input.reviewer.nmae == 'Ada'", Claim, """{ "input": { "reviewer": { "name": "Ada" } } }""").Error);
    }

    [Fact]
    public void ASchemaWithPropertiesAndNoTypeIsAnObject()
    {
        var untyped = Cel.Variables("""{ "input": { "properties": { "count": { "type": "integer" } } } }""");

        Assert.Equal("oagents.input", Cel.Compile("input", untyped).ResultType);
        Assert.Contains(Cel.Evaluator.Compile("input.cuont", untyped).Errors, e => e.Message == "undefined field 'cuont'");
    }

    [Theory]
    [InlineData("input.code")]
    [InlineData("input.detail")]
    public void ASchemaWithoutOneTypeIsDyn(string expression)
    {
        Assert.Equal("dyn", Cel.Compile(expression, Claim).ResultType);
        Assert.Equal("\"7\"", Cel.Value($"string({expression})", Claim, """{ "input": { "code": 7, "detail": 7 } }"""));
    }

    [Fact]
    public void AReferenceWithinTheSchemaHasItsTargetsTypeAndOneThatRefersToItselfEnds()
    {
        var tree = Cel.Variables("""
            {
              "node": {
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "children": { "type": "array", "items": { "$ref": "#" } },
                  "owner": { "$ref": "#/$defs/person" },
                  "reviewer": { "$ref": "#/$defs/person", "type": ["object", "null"] },
                  "a/b-c": { "$ref": "#/$defs/odd~1name~0" },
                  "loop": { "$ref": "#/$defs/loop" },
                  "remote": { "$ref": "https://example.com/schemas/person.json" }
                },
                "$defs": {
                  "person": { "type": "object", "properties": { "email": { "type": "string" } } },
                  "odd/name~": { "type": "integer" },
                  "loop": { "$ref": "#/$defs/loop" }
                }
              }
            }
            """);
        var values = """{ "node": { "name": "root", "owner": { "email": "a@b.c" }, "a/b-c": 2, "children": [{ "name": "leaf", "children": [] }] } }""";

        Assert.True(Cel.Evaluate("node.children.all(c, c.name != '' && c.children.size() == 0)", tree, values).IsTrue);
        Assert.Contains(Cel.Evaluator.Compile("node.children.all(c, c.nmae != '')", tree).Errors, e => e.Message == "undefined field 'nmae'");
        Assert.Equal("\"a@b.c\"", Cel.Value("node.owner.email", tree, values));
        Assert.Equal("dyn", Cel.Compile("node.reviewer", tree).ResultType);
        Assert.True(Cel.Evaluate("node.reviewer == null", tree, """{ "node": { "reviewer": null } }""").IsTrue);
        Assert.True(Cel.Evaluate("node.reviewer.email == 'a@b.c'", tree, """{ "node": { "reviewer": { "email": "a@b.c" } } }""").IsTrue);
        Assert.Equal("int", Cel.Compile("node.`a/b-c`", tree).ResultType);
        Assert.Equal("dyn", Cel.Compile("node.loop", tree).ResultType);
        Assert.Equal("dyn", Cel.Compile("node.remote", tree).ResultType);
    }

    [Fact]
    public void TwoPartsOfASchemaWithOnePathHaveTypesOfTheirOwn()
    {
        // A property named "value" beside additionalProperties, whose objects' path is .value too; and a property named
        // "a.b" beside one named "a" with a property "b".
        var shared = Cel.Variables("""
            {
              "x": {
                "type": "object",
                "properties": {
                  "value": { "type": "object", "properties": { "a": { "type": "string" } } },
                  "a.b": { "type": "object", "properties": { "s": { "type": "string" } } },
                  "a": { "type": "object", "properties": { "b": { "type": "object", "properties": { "t": { "type": "string" } } } } }
                },
                "additionalProperties": { "type": "object", "properties": { "b": { "type": "integer" } } }
              }
            }
            """);
        var values = """{ "x": { "value": { "a": "hi" }, "a.b": { "s": "s" }, "a": { "b": { "t": "t" } } } }""";

        Assert.True(Cel.Evaluate("x.value.a == 'hi' && x.`a.b`.s == 's' && x.a.b.t == 't'", shared, values).IsTrue);
        Assert.Contains(Cel.Evaluator.Compile("x.value.b == 1", shared).Errors, e => e.Message == "undefined field 'b'");
    }

    [Fact]
    public void AStringOrIntegerWithAPatternOfItsOwnAndAnAnyOfWithABooleanSchemaAreDyn()
    {
        var unions = Cel.Variables("""
            {
              "x": {
                "type": "object",
                "properties": {
                  "code": { "type": ["string", "integer"], "pattern": "^[A-Z]{3}$" },
                  "either": { "anyOf": [true, { "enum": ["NaN"] }] }
                }
              }
            }
            """);

        Assert.Equal("dyn", Cel.Compile("x.code", unions).ResultType);
        Assert.Equal("dyn", Cel.Compile("x.either", unions).ResultType);
        Assert.True(Cel.Evaluate("x.code == 'ABC' && x.either == 1", unions, """{ "x": { "code": "ABC", "either": 1 } }""").IsTrue);
    }

    [Fact]
    public void AnEventTypesSchemaTypesItsEvents()
    {
        // io.oagents.schedule.triggered.v1, as the event-type registry generates it (tests/Oagents.Runtime.Tests/Journals/Schemas).
        var triggered = Cel.Variables("""
            {
              "event": {
                "$schema": "https://json-schema.org/draft/2020-12/schema",
                "$id": "urn:oagents:schema:29eb155f065f4222",
                "title": "io.oagents.schedule.triggered.v1",
                "type": "object",
                "properties": {
                  "name": { "type": "string" },
                  "occurrence": { "type": "string", "format": "date-time" },
                  "previous": { "type": ["string", "null"], "format": "date-time" }
                },
                "required": ["name", "occurrence", "previous"]
              }
            }
            """);
        var rule = "event.name == 'census' && (event.previous == null || event.occurrence - event.previous >= duration('1h'))";

        Assert.True(Cel.Evaluate(rule, triggered, """{ "event": { "name": "census", "occurrence": "2026-12-07T10:00:00Z", "previous": null } }""").IsTrue);
        Assert.True(Cel.Evaluate(rule, triggered, """{ "event": { "name": "census", "occurrence": "2026-12-07T10:00:00Z", "previous": "2026-12-07T09:00:00Z" } }""").IsTrue);
        Assert.False(Cel.Evaluate(rule, triggered, """{ "event": { "name": "census", "occurrence": "2026-12-07T10:00:00Z", "previous": "2026-12-07T09:30:00Z" } }""").IsTrue);
    }
}
