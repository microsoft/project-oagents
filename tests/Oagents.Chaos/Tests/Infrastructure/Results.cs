namespace Oagents.Chaos.Tests.Infrastructure;

/// <summary>Writes a scenario's results to the test output, and appends them to the file in <c>OAGENTS_CHAOS_OUT</c> if set.</summary>
public static class Results
{
    private static readonly Lock Gate = new();

    public static void Record(string scenario, string text)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(text);
        if (Environment.GetEnvironmentVariable("OAGENTS_CHAOS_OUT") is { Length: > 0 } path)
        {
            lock (Gate)
            {
                File.AppendAllText(path, $"### {scenario}\n\n{text}\n\n");
            }
        }
    }

    public static string Seconds(TimeSpan? value) => value is { } time ? $"{time.TotalSeconds:F1} s" : "never";
}
