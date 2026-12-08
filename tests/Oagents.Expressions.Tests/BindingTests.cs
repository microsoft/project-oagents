using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Oagents.Expressions.Tests;

/// <summary>
/// Values are converted by their variables' schemas as they're bound. A value with a part that doesn't match its schema is
/// an error, which says where the part is, so that every expression that reads the variable fails, closed: even one that
/// compares the value whole, which an error in the part's place would pass. A property that's null where its schema
/// doesn't take null counts as absent.
/// </summary>
public sealed class BindingTests
{
    private static readonly ExpressionVariables Order = Cel.Variables("""
        {
          "input": {
            "type": "object",
            "properties": {
              "name": { "type": "string" },
              "nickname": { "type": ["string", "null"] },
              "count": { "type": "integer" },
              "paid": { "type": "boolean" },
              "at": { "type": "string", "format": "date-time" },
              "first-name": { "type": "string" },
              "lines": {
                "type": "array",
                "items": { "type": "object", "properties": { "sku": { "type": "string" }, "price": { "type": "number" } } }
              },
              "notes": { "type": "object", "additionalProperties": { "type": "integer" } },
              "approver": { "$ref": "#/$defs/person" },
              "requester": { "$ref": "#/$defs/person" },
              "approvers": { "type": "array", "items": { "$ref": "#/$defs/person" } }
            },
            "$defs": { "person": { "type": ["object", "null"], "properties": { "id": { "type": "string" } } } }
          },
          "anything": true
        }
        """);

    [Theory]
    [InlineData("input.lines[1].price > 0.0")]
    [InlineData("input.lines[1].sku == 'b'")]
    [InlineData("input.lines.exists(l, l.price == 1.5)")]
    [InlineData("has(input.name)")]
    [InlineData("input")]
    public void AValueWithAPartThatDoesntMatchItsSchemaFailsEveryExpressionThatReadsIt(string expression)
    {
        var values = """{ "input": { "lines": [{ "sku": "a", "price": 1.5 }, { "sku": "b", "price": "free" }] }, "anything": 1 }""";

        var result = Cel.Evaluate(expression, Order, values);

        Assert.Equal(ExpressionOutcome.Error, result.Outcome);
        Assert.Equal("input.lines[1].price is a string, where its schema has a number", result.Error);
        Assert.True(Cel.Evaluate("anything == 1", Order, values).IsTrue);
    }

    [Theory]
    [InlineData("input.approver != input.requester")]
    [InlineData("!(input.requester in input.approvers)")]
    [InlineData("input.approvers.indexOf(input.requester) == -1")]
    public void ARuleThatComparesAValueWholeFailsWhenAPartDoesntMatchItsSchema(string rule)
    {
        // The ids are numbers, where the schema has strings: CEL's equality has no errors, so an error in their place would
        // have been unequal to the other, and these rules would have passed.
        var values = """{ "input": { "approver": { "id": 7 }, "requester": { "id": 7 }, "approvers": [{ "id": 7 }] } }""";

        var result = Cel.Evaluate(rule, Order, values);

        Assert.False(result.IsTrue);
        Assert.Equal("input.approver.id is a number, where its schema has a string", result.Error);
    }

    [Fact]
    public void NullWhereTheSchemaDoesntTakeItCountsAsAbsent()
    {
        var values = """{ "input": { "name": null, "notes": { "a": null, "b": 2 } } }""";

        Assert.True(Cel.Evaluate("!has(input.name) && !('a' in input.notes) && input.notes.b == 2", Order, values).IsTrue);
        Assert.Equal("no such key: name", Cel.Evaluate("input.name == 'Ada'", Order, values).Error);
    }

    [Theory]
    [InlineData("""{ "lines": [null] }""", "input.lines", "input.lines[0] is null, where its schema has an object")]
    [InlineData("""{ "count": 1.5 }""", "input.count", "input.count is a number that isn't an integer that CEL's int holds, where its schema has an integer")]
    [InlineData("""{ "count": 1e19 }""", "input.count", "input.count is a number that isn't an integer that CEL's int holds, where its schema has an integer")]
    [InlineData("""{ "paid": "true" }""", "input.paid", "input.paid is a string, where its schema has a boolean")]
    [InlineData("""{ "at": "yesterday" }""", "input.at", "input.at is a string that isn't an RFC 3339 date-time, where its schema has a date-time")]
    [InlineData("""{ "lines": { "sku": "a" } }""", "input.lines", "input.lines is an object, where its schema has an array")]
    [InlineData("""{ "first-name": 7 }""", "input.`first-name`", "input.`first-name` is a number, where its schema has a string")]
    [InlineData("""{ "notes": { "n-1": "x" } }""", "input.notes['n-1']", "input.notes.`n-1` is a string, where its schema has an integer")]
    public void AnErrorSaysWhereThePartIsAndWhatItsSchemaHas(string input, string expression, string error) =>
        Assert.Equal(error, Cel.Evaluate(expression, Order, $$"""{ "input": {{input}} }""").Error);

    [Fact]
    public void AVariableThatIsntWhatItsSchemaSaysIsAnError() =>
        Assert.Equal("input is an array, where its schema has an object", Cel.Evaluate("input.name", Order, """{ "input": [] }""").Error);

    [Fact]
    public void NullIsAValueWhereTheSchemaTakesIt() =>
        Assert.True(Cel.Evaluate("input.nickname == null && anything == null", Order, """{ "input": { "nickname": null }, "anything": null }""").IsTrue);

    [Fact]
    public void AnIntegerMayBeWrittenWithAFraction() =>
        Assert.True(Cel.Evaluate("input.count == 3 && type(input.count) == int", Order, """{ "input": { "count": 3.0 } }""").IsTrue);

    [Theory]
    [InlineData("1", "int")]
    [InlineData("-9007199254740993", "int")]
    [InlineData("1.5", "double")]
    [InlineData("1e2", "double")]
    [InlineData("\"x\"", "string")]
    [InlineData("true", "bool")]
    [InlineData("[1, \"a\"]", "list")]
    [InlineData("{ \"a\": 1 }", "map")]
    public void JsonWithoutASchemaIsReadAsCelReadsJson(string value, string type) =>
        Assert.Equal($"\"{type}\"", Cel.Value("type(anything)", Order, $$"""{ "anything": {{value}} }"""));

    [Theory]
    [InlineData("\"a\"", "\"b\"")]
    [InlineData("\"Ada\"", "null")]
    [InlineData("null", "\"Ada\"")]
    public void AnObjectWithAPropertyTwiceIsAnErrorEvenWhenOneIsNull(string first, string second) =>
        Assert.Equal("input is an object with a property twice", Cel.Evaluate("input.name == 'Ada'", Order, $$"""{ "input": { "name": {{first}}, "name": {{second}} } }""").Error);

    [Theory]
    [InlineData("""{ "name": "Ada", "Name": "Eve" }""")]
    [InlineData("""{ "Name": "Eve" }""")]
    [InlineData("""{ "lines": [{ "sku": "a", "SKU": "b" }] }""")]
    public void APropertyWhoseNameDiffersFromADeclaredOneOnlyInCaseFailsItsVariable(string input)
    {
        // A contract with JsonSerializerDefaults.Web reads "Name" as name, and keeps the last: the rule and the handler would
        // see different names.
        var result = Cel.Evaluate("!has(input.name) || input.name != 'Eve'", Order, $$"""{ "input": {{input}} }""");

        Assert.False(result.IsTrue);
        Assert.EndsWith("has a property whose name differs from a declared one only in case", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void PropertiesThatASchemaDeclaresInTwoCasesAreTwoProperties()
    {
        var both = Cel.Variables("""{ "input": { "type": "object", "properties": { "id": { "type": "string" }, "ID": { "type": "integer" } } } }""");

        Assert.True(Cel.Evaluate("input.id == 'a' && input.ID == 1", both, """{ "input": { "id": "a", "ID": 1 } }""").IsTrue);
    }

    [Theory]
    [InlineData("""{ "input": { "name": "\uD800" } }""", "input.name is a string that isn't valid UTF-16")]
    [InlineData("""{ "input": { "at": "\uDC00" } }""", "input.at is a string that isn't valid UTF-16")]
    [InlineData("""{ "input": { "zzz\uD800": 1 } }""", "input has a property whose name isn't valid UTF-16")]
    [InlineData("""{ "input": { "notes": { "\uDC00x": 1 } } }""", "input.notes has a property whose name isn't valid UTF-16")]
    [InlineData("""{ "anything": ["\uD800"] }""", "anything[0] is a string that isn't valid UTF-16")]
    public void TextThatIsntValidUtf16FailsItsVariable(string values, string error)
    {
        // System.Text.Json parses an escaped lone surrogate, but won't return it as a string.
        var variable = error[..error.IndexOfAny(['.', ' ', '['])];

        Assert.Equal(error, Cel.Evaluate($"size([{variable}]) == 1", Order, values).Error);
    }

    /// <summary>
    /// An account's schema as System.Text.Json's exporter writes it for a contract with JsonSerializerDefaults.Web and
    /// JsonStringEnumConverter: numbers that may be read from strings, a double that may be NaN, and enums.
    /// </summary>
    private static readonly ExpressionVariables Account = Cel.Variables("""
        {
          "account": {
            "type": "object",
            "properties": {
              "accountId": { "type": ["string", "integer"], "pattern": "^-?(?:0|[1-9]\\d*)$" },
              "big": { "type": ["string", "integer", "null"], "pattern": "^-?(?:0|[1-9]\\d*)$" },
              "balance": {
                "anyOf": [
                  { "type": ["string", "number"], "pattern": "^-?(?:0|[1-9]\\d*)(?:\\.\\d+)?(?:[eE][+-]?\\d+)?$" },
                  { "enum": ["NaN", "Infinity", "-Infinity"] }
                ]
              },
              "price": { "type": ["string", "number"], "pattern": "^-?(?:0|[1-9]\\d*)(?:\\.\\d+)?$" },
              "status": { "enum": ["Active", "Suspended"] },
              "maybe": { "enum": ["Active", "Suspended", null] },
              "code": { "type": ["string", "integer"] }
            }
          }
        }
        """);

    [Theory]
    [InlineData("account.accountId", "int")]
    [InlineData("account.big", "dyn")]
    [InlineData("account.balance", "double")]
    [InlineData("account.price", "double")]
    [InlineData("account.status", "string")]
    [InlineData("account.maybe", "dyn")]
    [InlineData("account.code", "dyn")]
    public void ANumberThatMayBeAStringIsANumberAndAnEnumAString(string expression, string type) =>
        Assert.Equal(type, Cel.Compile(expression, Account).ResultType);

    [Fact]
    public void ValuesBindAsTheirContractReadsThem()
    {
        var values = """{ "account": { "accountId": "042", "big": null, "balance": "1e3", "price": "9.5", "status": "Suspended", "maybe": null, "code": "7" } }""";

        Assert.True(Cel.Evaluate("account.accountId == 42 && account.big == null && account.balance == 1000.0 && account.price == 9.5", Account, values).IsTrue);
        Assert.True(Cel.Evaluate("account.status == 'Suspended' && account.maybe == null && type(account.code) == string", Account, values).IsTrue);
        Assert.True(Cel.Evaluate("account.accountId == 42 && math.isNaN(account.balance)", Account, """{ "account": { "accountId": 42, "balance": "NaN" } }""").IsTrue);

        // "42" isn't 42 in CEL, so these passed while the account's handler read 42.
        Assert.False(Cel.Evaluate("!(account.accountId in [42, 43]) || account.accountId != 42", Account, """{ "account": { "accountId": "42" } }""").IsTrue);
    }

    [Theory]
    [InlineData("""{ "accountId": "4.2e1" }""", "account.accountId is a string that isn't an integer that CEL's int holds, where its schema has an integer")]
    [InlineData("""{ "accountId": " 42" }""", "account.accountId is a string that isn't an integer that CEL's int holds, where its schema has an integer")]
    [InlineData("""{ "price": "nine" }""", "account.price is a string that isn't a number, where its schema has a number")]
    [InlineData("""{ "status": "SUSPENDED" }""", "account.status is a string that isn't one of the values that its schema lists")]
    [InlineData("""{ "status": 1 }""", "account.status is a number, where its schema has a string")]
    [InlineData("""{ "maybe": "suspended" }""", "account.maybe is a string that isn't one of the values that its schema lists")]
    public void AValueThatItsContractWouldReadOtherwiseFailsItsVariable(string account, string error) =>
        // A contract that ignores the case of an enum's names, or reads it from its number, would read a value here that a
        // rule wouldn't.
        Assert.Equal(error, Cel.Evaluate("account.status != 'Suspended'", Account, $$"""{ "account": {{account}} }""").Error);

    public enum Standing
    {
        Active,
        Suspended,
    }

    public sealed record Ledger(int AccountId, long? Big, double Balance, decimal Price, Standing Status, Standing? Maybe);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWebContractsSchemaFromSystemTextJsonTypesItsNumbersAndEnumsAsTheContractReadsThem(bool namedLiterals)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            NumberHandling = JsonNumberHandling.AllowReadingFromString | (namedLiterals ? JsonNumberHandling.AllowNamedFloatingPointLiterals : 0),
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        var schema = JsonSerializer.SerializeToElement(options.GetJsonSchemaAsNode(typeof(Ledger), new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true }));
        var ledger = new ExpressionVariables([KeyValuePair.Create("ledger", schema)]);
        var payload = """{ "accountId": "42", "big": "7", "balance": "1e3", "price": "9.5", "status": "Suspended", "maybe": null }""";
        var read = JsonSerializer.Deserialize<Ledger>(payload, options)!;

        Assert.Equal(
            ["int", "dyn", "double", "double", "string", "dyn"],
            new[] { "accountId", "big", "balance", "price", "status", "maybe" }.Select(field => Cel.Compile($"ledger.{field}", ledger).ResultType));
        Assert.Equal(new Ledger(42, 7, 1000, 9.5m, Standing.Suspended, null), read);
        Assert.True(Cel.Evaluate("ledger.accountId == 42 && ledger.big == 7 && ledger.balance == 1000.0 && ledger.price == 9.5 && ledger.status == 'Suspended' && ledger.maybe == null", ledger, $$"""{ "ledger": {{payload}} }""").IsTrue);
    }

    [Fact]
    public void BoundValuesHoldNoReferenceToTheirJson()
    {
        BoundVariables bound;
        using (var document = JsonDocument.Parse("""{ "name": "Ada", "lines": [{ "sku": "a", "price": 2 }] }"""))
        {
            bound = Cel.Evaluator.Bind(Order, new Dictionary<string, JsonElement> { ["input"] = document.RootElement });
        }

        Assert.True(Cel.Evaluator.Evaluate(Cel.Compile("input.name == 'Ada' && input.lines[0].price == 2.0", Order), bound).IsTrue);
    }
}
