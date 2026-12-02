using System.Text;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Authoring;

/// <summary>
/// The authoring benchmark's prompts: the corpus's tasks and variables, and nothing of its answers. Both languages get the
/// same tasks in the same words, and one paragraph on how JSON values appear in the language, which an authoring kit would
/// also give (design plan §7.3). Power Fx can't express a task whose reference answer is null, so its prompt leaves it out.
/// </summary>
public static class Prompts
{
    public static IReadOnlyList<Case> Tasks(Language language) => [.. CorpusFile.All.Where(c => c.In(language) is not null)];

    public static string For(Language language)
    {
        var text = new StringBuilder();
        if (language == Language.Cel)
        {
            text.Append("""
                # Write CEL expressions

                Write each expression below in CEL, the Common Expression Language (cel.dev), as Kubernetes uses it in validating admission policies. The environment has CEL's standard library and the strings, math, optionals and bindings extensions of cel-go.

                Each task names the variables that its expression may use, with their types. An object's fields are read with a dot, and a field marked with ? may be absent. A list is a CEL list; an integer is an int and a number is a double; a timestamp is a google.protobuf.Timestamp.

                """);
        }
        else
        {
            text.Append("""
                # Write Power Fx formulas

                Write each formula below in Power Fx, the formula language of Power Apps and Microsoft Copilot Studio, which the declarative workflows of Microsoft Agent Framework use. Write the formula itself, without a leading =.

                Each task names the variables that its formula may use, with their types. An object is a record whose fields are read with a dot, and a field marked with ? may be absent. A list of objects is a table, and a list of text, numbers or booleans is a single-column table whose column is named Value; integers and numbers are numbers; a timestamp is a date and time.

                """);
        }

        foreach (var @case in Tasks(language))
        {
            text.Append($"\n## {@case.Id}\n\n{@case.Task}\n\nVariables:\n");
            foreach (var (name, schema) in @case.Declarations.Variables)
            {
                text.Append($"- `{name}`: {schema.Describe()}\n");
            }
        }

        text.Append("\nAnswer with one JSON object that maps the id of each task to its ")
            .Append(language == Language.Cel ? "expression" : "formula")
            .Append(" as a JSON string, and nothing else.\n");
        return text.ToString().ReplaceLineEndings("\n");
    }
}
