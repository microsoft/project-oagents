using Microsoft.Extensions.AI;

namespace Spikes.Declarative.Definitions;

/// <summary>
/// What the runtime provides to declarative agents: tools written in code, and models, by name. A definition can only
/// name what a catalog holds, which is how definitions stay data and never load code.
/// </summary>
public sealed class RuntimeCatalog
{
    public const string LookupGlossary = "lookup-glossary";
    public const string DetectLanguage = "detect-language";
    public const string DefaultModel = "gpt-default";
    public const string SmallModel = "gpt-mini";

    public RuntimeCatalog()
    {
        Tools = new Dictionary<string, AIFunction>(StringComparer.Ordinal)
        {
            [LookupGlossary] = AIFunctionFactory.Create(
                (string term) => $"{term}: approved translations from the brand glossary",
                LookupGlossary,
                "Looks up a term in the brand glossary."),
            [DetectLanguage] = AIFunctionFactory.Create((string text) => "en", DetectLanguage, "Detects the language of a text."),
        };
    }

    public IReadOnlyDictionary<string, AIFunction> Tools { get; }

    public IReadOnlySet<string> Models { get; } = new SortedSet<string>(StringComparer.Ordinal) { DefaultModel, SmallModel };
}
