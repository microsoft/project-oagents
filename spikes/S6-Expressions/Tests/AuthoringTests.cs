using System.Text.Json.Nodes;
using Spikes.Expressions.Authoring;
using Spikes.Expressions.Corpus;
using Spikes.Expressions.Engines;

namespace Spikes.Expressions.Tests;

/// <summary>
/// How reliably models write each language: their recorded answers to the corpus's tasks, scored by the corpus's examples
/// on Celly and on Power Fx. A test keeps the prompts equal to what the corpus generates, and each answer file's score equal
/// to what its answers earn today, so FINDINGS.md can't drift from the evidence.
/// </summary>
public sealed class AuthoringTests(ITestOutputHelper output)
{
    public static TheoryData<string> AnswerFiles =>
        [.. Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Authoring", "answers"), "*.json").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(Language.Cel, "prompt-cel.md")]
    [InlineData(Language.PowerFx, "prompt-powerfx.md")]
    public void ThePromptsAreTheOnesTheCorpusGenerates(Language language, string file)
    {
        var path = Path.Combine(SpikeFolder.Path, "Authoring", file);
        var generated = Prompts.For(language);
        if (Environment.GetEnvironmentVariable("OAGENTS_S6_WRITE_PROMPTS") == "1")
        {
            File.WriteAllText(path, generated);
        }

        Assert.Equal(generated, File.ReadAllText(path).ReplaceLineEndings("\n"));
    }

    [Theory]
    [MemberData(nameof(AnswerFiles))]
    public void RecordedAnswersEarnTheirRecordedScore(string file)
    {
        var answers = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Authoring", "answers", file)))!.AsObject();
        var language = (string)answers["language"]! == "cel" ? Language.Cel : Language.PowerFx;
        var engine = language == Language.Cel ? (IExpressionEngine)AllEngines.Celly : AllEngines.PowerFx;
        var tasks = Prompts.Tasks(language);
        int compiled = 0, correct = 0, repaired = 0;
        foreach (var task in tasks)
        {
            var expression = (string?)answers["answers"]![task.Id];
            var result = expression is null ? new CaseRunner.Result(false, false, "no answer") : CaseRunner.Run(engine, task, expression);
            compiled += result.Compiled ? 1 : 0;
            correct += result.Passed ? 1 : 0;
            if (result.Passed)
            {
                continue;
            }

            output.WriteLine($"{task.Id}: {expression}\n    {result.Detail}");

            // A repair: the model's second answer after it was shown the engine's error.
            if ((string?)answers["repairs"]?[task.Id]?["answer"] is { } repair)
            {
                var second = CaseRunner.Run(engine, task, repair);
                repaired += second.Passed ? 1 : 0;
                output.WriteLine($"    repaired: {repair}\n    {second}");
            }
        }

        output.WriteLine($"{file}: {answers["model"]}: {compiled} of {tasks.Count} compile, {correct} are correct, {correct + repaired} after one repair");
        if (Environment.GetEnvironmentVariable("OAGENTS_S6_WRITE_SCORES") == "1")
        {
            answers["score"] = new JsonObject { ["tasks"] = tasks.Count, ["compiled"] = compiled, ["correct"] = correct, ["correctAfterRepair"] = correct + repaired };
            var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            File.WriteAllText(Path.Combine(SpikeFolder.Path, "Authoring", "answers", file), answers.ToJsonString(options) + "\n");
        }

        var score = answers["score"]!;
        Assert.Equal(tasks.Count, (int)score["tasks"]!);
        Assert.Equal((int)score["compiled"]!, compiled);
        Assert.Equal((int)score["correct"]!, correct);
        Assert.Equal((int)score["correctAfterRepair"]!, correct + repaired);
    }
}

/// <summary>The spike's source folder, found from the test's output folder.</summary>
public static class SpikeFolder
{
    public static string Path { get; } = Find();

    private static string Find()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(System.IO.Path.Combine(folder.FullName, "Spikes.Expressions.csproj")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new DirectoryNotFoundException("The spike's folder isn't above the test output.");
    }
}
