using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Concurrency;
using Orleans.Durable.Journaling;
using Spikes.Declarative.Definitions;
using Spikes.Declarative.Hosting;

namespace Spikes.Declarative.Registry;

/// <summary>
/// One definition's registry: an append-only list of immutable versions and a rollout, both journaled. A version is
/// never changed or reused; a rollback only points new sessions at an earlier revision.
/// </summary>
public sealed class DefinitionRegistryGrain(
    [FromKeyedServices("versions")] IDurableList<DefinitionVersion> versions,
    [FromKeyedServices("rollout")] IDurableValue<Rollout?> rollout,
    DefinitionValidator validator,
    DeclarativeMeter meter,
    TimeProvider time) : DurableGrain, IDefinitionRegistryGrain
{
    private string Name => this.GetPrimaryKeyString()[(this.GetPrimaryKeyString().IndexOf('/', StringComparison.Ordinal) + 1)..];

    private Rollout Current => rollout.Value ?? Rollout.None;

    public async Task<Registration> RegisterAsync(string text, string sourceName, bool activate)
    {
        var result = validator.Validate(text, sourceName);
        if (result.Definition is not { } definition)
        {
            meter.Registered("rejected");
            return Registration.Rejected(result.Errors);
        }

        if (definition.Resource.Metadata.Name != Name)
        {
            meter.Registered("rejected");
            return Registration.Rejected([new(sourceName, 1, 1, "metadata.name", $"'{definition.Resource.Metadata.Name}' can't be registered as '{Name}'.")]);
        }

        // The same content again, such as an operator reconciling or GitOps applying it again, adds no version.
        if (versions.FirstOrDefault(version => version.Digest == definition.Digest) is { } existing)
        {
            if (activate && Current != new Rollout(existing.Revision, null, 0))
            {
                rollout.Value = new(existing.Revision, null, 0);
                await WriteStateAsync();
            }

            meter.Registered("unchanged");
            return new(true, existing.Revision, existing.Digest, false, Current, []);
        }

        var label = definition.Resource.Metadata.Labels?.GetValueOrDefault(ResourceMetadata.VersionLabel);
        if (label is not null && versions.FirstOrDefault(version => version.VersionLabel == label) is { } labeled)
        {
            meter.Registered("rejected");
            return Registration.Rejected([new(sourceName, 1, 1, $"metadata.labels[\"{ResourceMetadata.VersionLabel}\"]",
                $"version {label} already labels revision {labeled.Revision} ({labeled.Digest}), whose content differs: label this content with a new version.")]);
        }

        var added = new DefinitionVersion(Name, versions.Count + 1, definition.Digest, definition.CanonicalJson, label, time.GetUtcNow());
        versions.Add(added);
        if (activate)
        {
            rollout.Value = new(added.Revision, null, 0);
        }

        await WriteStateAsync();
        meter.Registered("created");
        return new(true, added.Revision, added.Digest, true, Current, []);
    }

    public async Task<Rollout> ActivateAsync(int revision)
    {
        RequireRevision(revision);
        rollout.Value = new(revision, null, 0);
        await WriteStateAsync();
        return Current;
    }

    public async Task<Rollout> StartCanaryAsync(int revision, int percent)
    {
        RequireRevision(revision);
        ArgumentOutOfRangeException.ThrowIfLessThan(percent, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 99);
        if (Current.Stable is not { } stable || stable == revision)
        {
            throw new InvalidOperationException($"A canary needs a stable revision other than {revision}.");
        }

        rollout.Value = Current with { Canary = revision, CanaryPercent = percent };
        await WriteStateAsync();
        return Current;
    }

    public async Task<Rollout> PromoteCanaryAsync()
    {
        var canary = Current.Canary ?? throw new InvalidOperationException("No canary is running.");
        rollout.Value = new(canary, null, 0);
        await WriteStateAsync();
        return Current;
    }

    public async Task<Rollout> AbortCanaryAsync()
    {
        rollout.Value = Current with { Canary = null, CanaryPercent = 0 };
        await WriteStateAsync();
        return Current;
    }

    public Task<DefinitionVersion?> ResolveAsync(string sessionKey)
    {
        meter.Resolved(Name);
        var current = Current;
        if (current.Stable is not { } stable)
        {
            return Task.FromResult<DefinitionVersion?>(null);
        }

        var revision = current.Canary is { } canary && BucketOf(sessionKey) < current.CanaryPercent ? canary : stable;
        return Task.FromResult<DefinitionVersion?>(versions[revision - 1]);
    }

    public Task<DefinitionVersion?> ResolveExclusiveAsync(string sessionKey) => ResolveAsync(sessionKey);

    public Task<DefinitionVersion?> GetAsync(int revision) =>
        Task.FromResult(revision >= 1 && revision <= versions.Count ? versions[revision - 1] : null);

    public Task<RegistryView> DescribeAsync() =>
        Task.FromResult(new RegistryView(Name, [.. versions.Select(version => new VersionSummary(version.Revision, version.Digest, version.VersionLabel, version.RegisteredAt))], Current));

    /// <summary>A session key's bucket, 0 to 99: the same on every silo and in every process, so a key keeps its canary assignment.</summary>
    public static int BucketOf(string sessionKey) =>
        (int)(BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(sessionKey))) % 100);

    private void RequireRevision(int revision)
    {
        if (revision < 1 || revision > versions.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(revision), revision, $"'{Name}' has revisions 1 to {versions.Count}.");
        }
    }
}

/// <summary>The registration API: validates a definition where the runtime's catalogs are, then routes it to its registry.</summary>
[StatelessWorker]
public sealed class DefinitionsGrain(DefinitionValidator validator) : Grain, IDefinitionsGrain
{
    public Task<Registration> RegisterAsync(string text, string sourceName, bool activate)
    {
        var result = validator.Validate(text, sourceName);
        return result.Definition is { } definition
            ? GrainFactory.Agent(definition.Resource.Metadata.Name).RegisterAsync(text, sourceName, activate)
            : Task.FromResult(Registration.Rejected(result.Errors));
    }
}
