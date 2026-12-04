using System.Text.RegularExpressions;
using Oagents.Internal;

namespace Oagents.Generators;

/// <summary>Checks Oagents' names as the runtime does, with the same patterns.</summary>
internal static class OagentsNames
{
    private static readonly Regex EventType = new(NamePatterns.EventType, RegexOptions.CultureInvariant);
    private static readonly Regex Prefix = new(NamePatterns.EventTypePrefix, RegexOptions.CultureInvariant);
    private static readonly Regex AgentType = new(NamePatterns.DnsSubdomain, RegexOptions.CultureInvariant);

    // Past forms that end in neither -ed nor -en; a word that ends in one of four letters or more counts too, such as
    // "rebuilt" or "withheld".
    private static readonly HashSet<string> IrregularPastForms = new(StringComparer.Ordinal)
    {
        "arose", "ate", "awoke", "became", "began", "begun", "bent", "bet", "bit", "bled", "blew", "bore", "bought", "bound",
        "bred", "broke", "brought", "built", "burnt", "burst", "came", "cast", "caught", "chose", "clung", "come", "cost",
        "crept", "cut", "dealt", "did", "done", "drawn", "drew", "drove", "drunk", "dug", "fed", "fell", "felt", "fled",
        "flew", "flown", "flung", "forbade", "forgave", "forgot", "fought", "found", "froze", "gave", "gone", "got", "grew",
        "grown", "had", "heard", "held", "hid", "hit", "hung", "hurt", "kept", "knelt", "knew", "known", "laid", "lain",
        "leapt", "learnt", "led", "left", "lent", "let", "lit", "lost", "made", "meant", "met", "mown", "paid", "put", "quit",
        "ran", "rang", "read", "rid", "rode", "rose", "run", "rung", "said", "sang", "sank", "sat", "saw", "sent", "set",
        "sewn", "shed", "shone", "shook", "shot", "shown", "shrank", "shrunk", "shut", "slept", "slid", "sold", "sought",
        "sown", "spat", "spent", "spoke", "sprang", "spread", "sprung", "spun", "stood", "stole", "struck", "strung",
        "stuck", "stung", "sung", "sunk", "swept", "swore", "sworn", "swung", "taught", "thought", "threw", "thrown",
        "told", "took", "tore", "torn", "understood", "upset", "wept", "went", "woke", "won", "wore", "worn", "wound",
        "wove", "wrote",
    };

    /// <summary>Whether a string is an event type name (D20), as <c>EventTypeName.IsValid</c> checks.</summary>
    public static bool IsEventType(string name) => name.Length <= NamePatterns.EventTypeMaxLength && EventType.IsMatch(name);

    /// <summary>Whether a string is a prefix of event type names, as <c>EventTypeName.IsValidPrefix</c> checks.</summary>
    public static bool IsPrefix(string prefix) => prefix.Length <= NamePatterns.EventTypeMaxLength && Prefix.IsMatch(prefix);

    /// <summary>Whether a string is an agent type, as <c>AgentId.IsValidType</c> checks.</summary>
    public static bool IsAgentType(string type) => type.Length <= NamePatterns.AgentTypeMaxLength && AgentType.IsMatch(type);

    /// <summary>
    /// Gets the last word of an event type name, before its version, if it doesn't look like a past-tense verb: a word that
    /// ends in -ed or -en, or a common irregular past form. The check is a heuristic, which only spots names that are
    /// unlikely to name what happened.
    /// </summary>
    public static string? NotPastTense(string name)
    {
        var version = name.LastIndexOf(".v", StringComparison.Ordinal);
        var segment = name.LastIndexOf('.', version - 1) + 1;
        var word = name.Substring(segment, version - segment);
        word = word.Substring(word.LastIndexOf('-') + 1);
        var past = (word.Length > 3 && (word.EndsWith("ed", StringComparison.Ordinal) || word.EndsWith("en", StringComparison.Ordinal)))
            || IrregularPastForms.Contains(word)
            || IrregularPastForms.Any(form => form.Length >= 4 && word.Length > form.Length && word.EndsWith(form, StringComparison.Ordinal));
        return past ? null : word;
    }
}
