using System.Text;
using System.Text.Json;
using Spikes.Declarative.Hosting;

namespace Spikes.Declarative.Tests;

/// <summary>Two problems of Orleans' JSON journal that the spike found, each drafted as an upstream issue.</summary>
public sealed class JournalTests
{
    private const string Translator = "translator";

    /// <summary>Upstream issue 1.</summary>
    [Fact]
    public async Task JournalingWithoutDurableJobsActivatesNoGrainUntilTheAppAddsOrleansOwnTypes()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var cluster = await DeclarativeCluster.StartAsync(new DeclarativeSetup { JournalTypes = GrainStateOnlyJsonContext.Default }, cancellationToken);

        // The application's context covers every type its grains journal; the state manager's own directory needs uint.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cluster.Registry(Translator).RegisterAsync(Examples.Read(Examples.TranslatorV1), Examples.TranslatorV1, true));
        Assert.StartsWith("Failed to create an instance of grain type 'Spikes.Declarative.Registry.DefinitionRegistryGrain'.", failure.Message, StringComparison.Ordinal);
        Assert.StartsWith(
            "JSON journaling requires System.Text.Json metadata for journaled payload type 'System.UInt32'.",
            failure.InnerException?.Message,
            StringComparison.Ordinal);
    }

    /// <summary>Upstream issue 2.</summary>
    [Fact]
    public async Task TheJournalEscapesNonAsciiTextWhateverItsEncoder()
    {
        const string Post = "Unsere neuen Laufschuhe sind da! Fabriqués à partir de plastique océanique. 新しいランニングシューズ。";
        var defaultEncoder = await BytesOfATurnAsync(relaxedEscaping: false);
        var relaxedEncoder = await BytesOfATurnAsync(relaxedEscaping: true);

        // The relaxed encoder would write each character as UTF-8; the journal ignores it and escapes them.
        Assert.Equal(defaultEncoder, relaxedEncoder);
        var utf8 = Encoding.UTF8.GetByteCount(Post);
        var escaped = JsonSerializer.Serialize(Post, DeclarativeJournalContext.Default.String).Length - 2;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"A turn journals the post twice: {defaultEncoder} bytes with the default encoder and {relaxedEncoder} with the relaxed one. The post is {Post.Length} characters, {utf8} bytes as UTF-8 and {escaped} escaped.");
        Assert.True(escaped > utf8, $"The post is {utf8} bytes as UTF-8 and {escaped} escaped.");

        async Task<long> BytesOfATurnAsync(bool relaxedEscaping)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await using var cluster = await DeclarativeCluster.StartAsync(new DeclarativeSetup { RelaxedJournalEscaping = relaxedEscaping }, cancellationToken);
            await cluster.RegisterExampleAsync(Examples.TranslatorV1);
            var session = cluster.Agent(Translator, "campaign-1");
            await session.SendAsync("Warm up.");
            cluster.Journal.Reset();
            await session.SendAsync(Post);
            return cluster.Journal.Bytes;
        }
    }
}
