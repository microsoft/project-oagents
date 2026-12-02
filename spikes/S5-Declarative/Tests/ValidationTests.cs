using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Spikes.Declarative.Definitions;
using Spikes.Declarative.Hosting;

namespace Spikes.Declarative.Tests;

/// <summary>
/// The definition format: errors that say where and how to fix, YAML read the same way in every language, YAML that
/// definitions refuse, canonical digests, and a published schema that can't drift from the C# model.
/// </summary>
public sealed class ValidationTests
{
    private static readonly DefinitionValidator Validator = new(new RuntimeCatalog());

    [Fact]
    public void ErrorsGiveTheLineTheColumnThePropertyAndAFix()
    {
        var result = Validator.Validate(
            """
            apiVersion: oagents.io/v1
            kind: Agent
            metadata:
              name: Translator
              labels:
                app.kubernetes.io/version: 1.10
            spec:
              instrucitons: Translate the post into French.
              model:
                ref: gpt-default
                options:
                  temperature: 3
                  maxOutputTokens: many
            """,
            "translator.yaml");

        Assert.False(result.IsValid);
        Assert.Equal(
            [
                "translator.yaml:1:13: apiVersion: must be 'oagents.io/v1alpha1', not 'oagents.io/v1'.",
                "translator.yaml:4:9: metadata.name: 'Translator' isn't valid. The agent type: lowercase letters, digits, '-' and '.', starting and ending with a letter or digit, at most 63 characters, such as 'translator' or 'marketing.writer'.",
                "translator.yaml:6:32: metadata.labels[\"app.kubernetes.io/version\"]: expected a string, but found a number; unquoted, YAML reads 1.10 as a number, so quote it: \"1.10\".",
                "translator.yaml:7:1: spec: the required property 'instructions' is missing.",
                "translator.yaml:8:3: spec.instrucitons: unknown property 'instrucitons'; did you mean 'instructions'?",
                "translator.yaml:12:20: spec.model.options.temperature: must be at most 2, but is 3.",
                "translator.yaml:13:24: spec.model.options.maxOutputTokens: expected an integer, but found a string.",
            ],
            result.Errors.Select(error => error.ToString()));
    }

    [Fact]
    public void ReferencesToToolsAndModelsMustResolve()
    {
        var result = Validator.Validate(
            """
            apiVersion: oagents.io/v1alpha1
            kind: Agent
            metadata:
              name: translator
              labels:
                app.kubernetes.io/version: 1.0.0+build.7
            spec:
              instructions: Translate the post into French.
              model:
                ref: gpt-defualt
              tools:
                - function: {ref: lookup-glosary}
                - function: {ref: web-search}
                - function: {ref: detect-language}
                - function: {ref: detect-language}
            """,
            "translator.yaml");

        Assert.Equal(
            [
                "translator.yaml:6:32: metadata.labels[\"app.kubernetes.io/version\"]: '1.0.0+build.7' isn't a semantic version such as 1.2.0 (build metadata after '+' can't appear in a label).",
                "translator.yaml:10:10: spec.model.ref: unknown model 'gpt-defualt'; did you mean 'gpt-default'?",
                "translator.yaml:12:23: spec.tools[0].function.ref: unknown tool 'lookup-glosary'; did you mean 'lookup-glossary'?",
                "translator.yaml:13:23: spec.tools[1].function.ref: unknown tool 'web-search'. The runtime provides: detect-language, lookup-glossary.",
                "translator.yaml:15:23: spec.tools[3].function.ref: the tool 'detect-language' is listed twice.",
            ],
            result.Errors.Select(error => error.ToString()));
    }

    [Fact]
    public void PlainScalarsAreTypedByTheYaml12CoreSchema()
    {
        // YAML 1.1 parsers, such as PyYAML's safe_load, read no, yes and on as booleans; YAML 1.2 reads them as strings.
        var result = Validator.Validate(
            """
            apiVersion: oagents.io/v1alpha1
            kind: Agent
            metadata:
              name: translator
              labels:
                language: no
                review: yes
                region: on
                app.kubernetes.io/version: !!str 1.10.0
            spec:
              instructions: yes
              model:
                options: {temperature: 1e-1, maxOutputTokens: 0x400}
            """);

        Assert.True(result.IsValid, string.Join("\n", result.Errors));
        Assert.Equal(
            """{"apiVersion":"oagents.io/v1alpha1","kind":"Agent","metadata":{"labels":{"app.kubernetes.io/version":"1.10.0","language":"no","region":"on","review":"yes"},"name":"translator"},"spec":{"instructions":"yes","model":{"options":{"maxOutputTokens":1024,"temperature":0.1}}}}""",
            result.Definition!.CanonicalJson);
    }

    [Theory]
    [InlineData("a: &a [lol, lol]\nb: [*a, *a]", "definition.yaml:1:4: Anchors (&a) aren't allowed in definitions.")]
    [InlineData("apiVersion: oagents.io/v1alpha1\nkind: *kind", "definition.yaml:2:7: Aliases (*kind) aren't allowed in definitions: write the value out.")]
    [InlineData("spec:\n  <<: {instructions: Translate.}", "definition.yaml:2:3: Merge keys (<<) aren't allowed in definitions.")]
    [InlineData("spec:\n  instructions: Translate.\n  instructions: Summarize.", "definition.yaml:3:3: Duplicate key 'instructions': line 2 already sets it.")]
    [InlineData("kind: Agent\n---\nkind: Agent", "definition.yaml:2:1: A definition is one YAML document, and this is a second one: register each definition on its own.")]
    [InlineData("spec: !!python/object:os.system {}", "definition.yaml:1:7: The tag !!python/object:os.system isn't allowed in definitions.")]
    [InlineData("? [a, b]\n: c", "definition.yaml:1:3: Mapping keys must be plain strings.")]
    [InlineData("spec:\n  temperature: .nan", "definition.yaml:2:16: '.nan' is a YAML number that JSON can't represent; quote it if it's text.")]
    [InlineData("", "definition.yaml:1:1: The definition is empty.")]
    public void YamlThatDefinitionsDoNotNeedIsRejected(string yaml, string error) =>
        Assert.Equal(error, Assert.Single(Validator.Validate(yaml).Errors).ToString());

    [Fact]
    public void AnExponentialAliasBombIsRejectedWithoutExpandingIt()
    {
        // Nine levels of nine aliases would expand to 387 million strings ("billion laughs").
        var bomb = new StringBuilder("l0: &l0 [lol, lol, lol, lol, lol, lol, lol, lol, lol]\n");
        for (var level = 1; level <= 9; level++)
        {
            bomb.Append(CultureInfo.InvariantCulture, $"l{level}: &l{level} [{string.Join(", ", Enumerable.Repeat($"*l{level - 1}", 9))}]\n");
        }

        var clock = Stopwatch.StartNew();
        var result = Validator.Validate(bomb.ToString());
        Assert.Equal("definition.yaml:1:5: Anchors (&l0) aren't allowed in definitions.", Assert.Single(result.Errors).ToString());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"Rejecting took {clock.Elapsed}.");
    }

    [Fact]
    public void SizeDepthAndSyntaxErrorsAreReportedWithTheirPosition()
    {
        var bounded = new DefinitionValidator(new RuntimeCatalog(), new DefinitionLimits { MaxCharacters = 100, MaxDepth = 4 });
        Assert.Equal(
            "definition.yaml:1:1: The definition has 101 characters; the limit is 100.",
            Assert.Single(bounded.Validate(new string('#', 101)).Errors).ToString());
        Assert.Equal(
            "definition.yaml:1:8: The definition nests deeper than 4 levels.",
            Assert.Single(bounded.Validate("a: [[[[[1]]]]]").Errors).ToString());

        // An unterminated string: the error points at its opening quote.
        var syntax = Assert.Single(Validator.Validate("spec:\n  instructions: \"Translate.\n  model: x").Errors);
        Assert.Equal("definition.yaml:2:17: Invalid YAML: While scanning a multi-line double-quoted scalar, found wrong indentation.", syntax.ToString());
    }

    [Fact]
    public void EqualContentHasAnEqualDigestAndWhitespaceInTextIsContent()
    {
        var v1 = Validator.Validate(Examples.Read(Examples.TranslatorV1)).Definition!;
        var reordered = Validator.Validate(
            """
            spec: {instructions: "Translate the social media post into French.\nKeep the brand's voice, its hashtags and its links.\n", tools: [{function: {ref: lookup-glossary}}], description: "Localizes the campaign's social media post.", model: {ref: gpt-default, options: {temperature: 2.0e-1}}}
            metadata: {name: translator, labels: {"app.kubernetes.io/version": '1.0.0'}}
            kind: Agent
            apiVersion: oagents.io/v1alpha1
            """).Definition!;
        Assert.Equal((v1.CanonicalJson, v1.Digest), (reordered.CanonicalJson, reordered.Digest));
        Assert.Equal(DefinitionValidator.DigestOf(v1.CanonicalJson), v1.Digest);
        Assert.Matches("^sha256:[0-9a-f]{64}$", v1.Digest);

        var stripped = Validator.Validate(Examples.Read(Examples.TranslatorV1).Replace("instructions: |", "instructions: |-", StringComparison.Ordinal)).Definition!;
        Assert.NotEqual(v1.Digest, stripped.Digest);
        Assert.Equal(v1.Resource.Spec.Instructions.TrimEnd('\n'), stripped.Resource.Spec.Instructions);
    }

    [Fact]
    public void CanonicalJsonFollowsRfc8785()
    {
        // RFC 8785 §3.2.2 and §3.2.3.
        using var sample = JsonDocument.Parse(
            """
            {
              "numbers": [333333333.33333329, 1E30, 4.50, 2e-3, 0.000000000000000000000000001],
              "string": "\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\"\/",
              "literals": [null, true, false]
            }
            """);
        Assert.Equal(
            """{"literals":[null,true,false],"numbers":[333333333.3333333,1e+30,4.5,0.002,1e-27],"string":"€$\u000f\nA'B\"\\\\\"/"}""",
            JsonCanonicalizer.Canonicalize(sample.RootElement));

        // RFC 8785 §3.2.3: properties are sorted by UTF-16 code units.
        using var names = JsonDocument.Parse("""{"\u20ac":1,"\r":2,"\ufb33":3,"1":4,"\ud83d\ude00":5,"\u0080":6,"\u00f6":7}""");
        Assert.Equal([2, 4, 6, 7, 1, 5, 3], names.RootElement.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => property.Value.GetInt32()));
        Assert.StartsWith("{\"\\r\":2,\"1\":4,", JsonCanonicalizer.Canonicalize(names.RootElement), StringComparison.Ordinal);
    }

    [Theory]
    // RFC 8785 Appendix B.
    [InlineData("0000000000000000", "0")]
    [InlineData("8000000000000000", "0")]
    [InlineData("0000000000000001", "5e-324")]
    [InlineData("8000000000000001", "-5e-324")]
    [InlineData("7fefffffffffffff", "1.7976931348623157e+308")]
    [InlineData("ffefffffffffffff", "-1.7976931348623157e+308")]
    [InlineData("4340000000000000", "9007199254740992")]
    [InlineData("c340000000000000", "-9007199254740992")]
    [InlineData("4430000000000000", "295147905179352830000")]
    [InlineData("44b52d02c7e14af5", "9.999999999999997e+22")]
    [InlineData("44b52d02c7e14af6", "1e+23")]
    [InlineData("44b52d02c7e14af7", "1.0000000000000001e+23")]
    [InlineData("444b1ae4d6e2ef4e", "999999999999999700000")]
    [InlineData("444b1ae4d6e2ef4f", "999999999999999900000")]
    [InlineData("444b1ae4d6e2ef50", "1e+21")]
    [InlineData("3eb0c6f7a0b5ed8c", "9.999999999999997e-7")]
    [InlineData("3eb0c6f7a0b5ed8d", "0.000001")]
    [InlineData("41b3de4355555553", "333333333.3333332")]
    [InlineData("41b3de4355555554", "333333333.33333325")]
    [InlineData("41b3de4355555555", "333333333.3333333")]
    [InlineData("41b3de4355555556", "333333333.3333334")]
    [InlineData("41b3de4355555557", "333333333.33333343")]
    [InlineData("becbf647612f3696", "-0.0000033333333333333333")]
    public void NumbersAreWrittenAsEcmaScriptWritesThem(string ieee754, string expected)
    {
        var builder = new StringBuilder();
        JsonCanonicalizer.WriteNumber(builder, BitConverter.Int64BitsToDouble(long.Parse(ieee754, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        Assert.Equal(expected, builder.ToString());
    }

    [Fact]
    public void TheExamplesAreValid()
    {
        var v1 = Validator.Validate(Examples.Read(Examples.TranslatorV1), Examples.TranslatorV1);
        var v2 = Validator.Validate(Examples.Read(Examples.TranslatorV2), Examples.TranslatorV2);
        Assert.True(v1.IsValid && v2.IsValid, string.Join("\n", v1.Errors.Concat(v2.Errors)));
        Assert.NotEqual(v1.Definition!.Digest, v2.Definition!.Digest);
    }

    /// <summary>
    /// The published schema is generated from the C# model. <c>OAGENTS_S5_WRITE_SCHEMA=1</c> writes it after a change to the
    /// model; otherwise this test fails until it's written, so the schema can't drift.
    /// </summary>
    [Fact]
    public void ThePublishedSchemaIsUpToDate()
    {
        var published = Path.Combine(ProjectFolder(), "schemas", DefinitionSchemas.FileName);
        if (Environment.GetEnvironmentVariable("OAGENTS_S5_WRITE_SCHEMA") == "1")
        {
            File.WriteAllText(published, DefinitionSchemas.AgentSchemaText);
        }

        Assert.Equal(DefinitionSchemas.AgentSchemaText, File.ReadAllText(published).ReplaceLineEndings("\n"));
    }

    private static string ProjectFolder()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Spikes.Declarative.csproj")))
            {
                return folder.FullName;
            }
        }

        throw new DirectoryNotFoundException("The project folder isn't above the test's output folder.");
    }
}
