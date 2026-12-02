using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Journaling;
using Spikes.Declarative.Hosting;
using Spikes.Declarative.Registry;

namespace Spikes.Declarative.Agents;

/// <summary>
/// Runs any declarative agent. A session's first turn takes the version that the registry gives its key, and pins a
/// copy of it in the same journal write as the turn, so the session never changes version unless it is migrated, and
/// never calls the registry again: not when it's activated again, not on another silo, and not after its version stops
/// being active.
/// </summary>
public sealed class DeclarativeAgentGrain(
    [FromKeyedServices("pin")] IDurableValue<PinnedDefinition?> pin,
    [FromKeyedServices("history")] IDurableList<HistoryEntry> history,
    AgentFactory agents,
    IChatClient chatClient,
    DeclarativeMeter meter,
    ILocalSiloDetails silo,
    TimeProvider time) : DurableGrain, IDeclarativeAgentGrain
{
    private AgentKey Id => AgentKey.Parse(this.GetPrimaryKeyString());

    public async Task<AgentReply> SendAsync(string text)
    {
        var id = Id;
        var pinned = pin.Value ?? await ResolveAsync(id);
        var agent = agents.Get(pinned);

        // Fallible async work first; then the pin (on the first turn) and the turn are staged and committed together.
        var response = await chatClient.GetResponseAsync(agent.Messages(history, text), agent.Options.Clone());
        pin.Value ??= pinned;
        history.Add(new(ChatRole.User.Value, text));
        history.Add(new(ChatRole.Assistant.Value, response.Text));
        await WriteStateAsync();

        meter.Turn(id.Type, pinned.Revision);
        return new(pinned.Revision, pinned.Digest, response.Text, silo.SiloAddress.ToString());
    }

    public async Task<PinView> MigrateAsync()
    {
        var target = await ResolveAsync(Id);
        if (pin.Value?.Digest != target.Digest)
        {
            pin.Value = target;
            await WriteStateAsync();
        }

        return View(pin.Value!);
    }

    public Task<PinView?> GetPinAsync() => Task.FromResult(pin.Value is { } pinned ? View(pinned) : null);

    public Task DeactivateAsync()
    {
        this.DeactivateOnIdle();
        return Task.CompletedTask;
    }

    private async Task<PinnedDefinition> ResolveAsync(AgentKey id)
    {
        var version = await GrainFactory.Agent(id.Type).ResolveAsync(id.Key)
            ?? throw new InvalidOperationException($"No agent type '{id.Type}' is registered, or none of its revisions is active.");
        return new(version.Name, version.Revision, version.Digest, version.CanonicalJson, time.GetUtcNow());
    }

    private PinView View(PinnedDefinition pinned) => new(pinned.Revision, pinned.Digest, pinned.PinnedAt, history.Count);
}
