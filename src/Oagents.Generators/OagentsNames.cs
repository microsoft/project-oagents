using System.Text.RegularExpressions;
using Oagents.Internal;

namespace Oagents.Generators;

/// <summary>Checks Oagents' names as the runtime does, with the same patterns.</summary>
internal static class OagentsNames
{
    /// <summary>The longest a schedule's name can be, as the runtime's <c>ScheduleTable.MaxNameLength</c> says.</summary>
    public const int ScheduleNameMaxLength = 256;

    private static readonly Regex EventType = new(NamePatterns.EventType, RegexOptions.CultureInvariant);
    private static readonly Regex Prefix = new(NamePatterns.EventTypePrefix, RegexOptions.CultureInvariant);
    private static readonly Regex AgentType = new(NamePatterns.DnsSubdomain, RegexOptions.CultureInvariant);

    // The macros that Cronos reads, whatever their case.
    private static readonly string[] CronMacros = ["@yearly", "@annually", "@monthly", "@weekly", "@daily", "@midnight", "@hourly", "@every_minute", "@every_second"];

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
    /// Whether a string is a schedule's name, as <c>AgentSchedules</c> checks it: 1 to 256 characters, none of them control
    /// characters, and no surrogate without its pair.
    /// </summary>
    public static bool IsScheduleName(string name)
    {
        if (name.Length is 0 or > ScheduleNameMaxLength)
        {
            return false;
        }

        for (var index = 0; index < name.Length; index++)
        {
            if (char.IsControl(name[index]) || char.IsLowSurrogate(name[index]))
            {
                return false;
            }

            if (char.IsHighSurrogate(name[index]) && !(++index < name.Length && char.IsLowSurrogate(name[index])))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets why a cron expression's form isn't one's, as the runtime would refuse it, or <see langword="null"/> if it is: five
    /// fields or six, apart by white space, of the characters that cron's fields take; or one of the macros, whatever their
    /// case. The runtime reads the expression with Cronos as it starts, which refuses more, such as a value outside its
    /// field's range, so this check never refuses what the runtime takes.
    /// </summary>
    public static string? CronProblem(string expression)
    {
        const string Forms = "a cron expression has five, from the minute to the day of the week, or six, with the second first, or is a macro, such as @daily";
        var trimmed = expression.Trim();
        if (trimmed.Length == 0)
        {
            return $"it has no fields: {Forms}";
        }

        if (trimmed[0] == '@')
        {
            return CronMacros.Any(macro => string.Equals(macro, trimmed, StringComparison.OrdinalIgnoreCase))
                ? null
                : $"'{trimmed}' isn't a macro: use {string.Join(", ", CronMacros.Take(CronMacros.Length - 1))} or {CronMacros[CronMacros.Length - 1]}";
        }

        var fields = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is not (5 or 6))
        {
            return $"it has {fields.Length} field{(fields.Length == 1 ? string.Empty : "s")}: {Forms}";
        }

        foreach (var field in fields)
        {
            foreach (var character in field)
            {
                if (character is not ((>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '*' or '?' or ',' or '-' or '/' or '#'))
                {
                    return $"its field '{field}' has '{character}', which no field takes: a field has numbers, names such as MON and JAN, and *, ?, ',', '-', '/', '#', L, W or H";
                }
            }
        }

        return null;
    }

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
