using System.Text.Json;

namespace Oagents.Runtime.Tests.Hosting;

/// <summary>An entry of a JSON journal: the write it's in, the state it changes, and the change.</summary>
public sealed record JournalEntry(int Write, string State, JsonElement Change)
{
    /// <summary>The kind of an inbox or outbox record: <c>accept</c>, <c>complete</c>, <c>enqueue</c>, <c>retire</c>…</summary>
    public string? Kind => Change.GetArrayLength() > 1 && Change[1].ValueKind == JsonValueKind.Object && Change[1].TryGetProperty("kind", out var kind)
        ? kind.GetString()
        : null;

    /// <summary>Reads a journal's writes: each line is <c>[stateId, change]</c>, and state 0 names the others.</summary>
    public static IReadOnlyList<JournalEntry> Parse(IReadOnlyList<string> writes)
    {
        var names = new Dictionary<int, string> { [0] = "directory" };
        var entries = new List<JournalEntry>();
        for (var write = 0; write < writes.Count; write++)
        {
            foreach (var line in writes[write].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                using var document = JsonDocument.Parse(line);
                var state = document.RootElement[0].GetInt32();
                var change = document.RootElement[1].Clone();
                if (state == 0 && change[0].GetString() == "set")
                {
                    names[change[2].GetInt32()] = change[1].GetString()!;
                }

                entries.Add(new JournalEntry(write, names.GetValueOrDefault(state, $"#{state}"), change));
            }
        }

        return entries;
    }
}

public static class Eventually
{
    /// <summary>
    /// Reads until the value is done or the time is up, and returns the last value read, for the test to assert. A read that
    /// fails, as while an agent restarts, is read again, until the time is up.
    /// </summary>
    public static async Task<T> ReadAsync<T>(Func<Task<T>> read, Func<T, bool> done, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            T value;
            try
            {
                value = await read();
            }
            catch (Exception) when (DateTime.UtcNow <= deadline && !TestContext.Current.CancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
                continue;
            }

            if (done(value) || DateTime.UtcNow > deadline)
            {
                return value;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>One cluster for a test class, whose tests use agents of their own.</summary>
/// <summary>A cluster whose ordered topics' gaps time out after 2 seconds, and whose outboxes retry from 100 ms.</summary>
public sealed class OrderedClusterFixture : IAsyncLifetime
{
    public static readonly TimeSpan GapTimeout = TimeSpan.FromSeconds(2);

    public AgentCluster Cluster { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Cluster = await AgentCluster.StartAsync(
        TestContext.Current.CancellationToken,
        messaging: options => options.RetryInitialInterval = TimeSpan.FromMilliseconds(100),
        oagents: options => options.Ordering = new OrderingPolicy { GapTimeout = GapTimeout });

    public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
}

public sealed class AgentClusterFixture : IAsyncLifetime
{
    public AgentCluster Cluster { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Cluster = await AgentCluster.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await Cluster.DisposeAsync();
}
