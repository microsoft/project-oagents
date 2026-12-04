using System.Collections.Immutable;

namespace Oagents.Generators;

/// <summary>Decides what a compilation registers, from all its declarations at once.</summary>
internal static class Registrations
{
    public static RegistrationsModel Build(
        Target target,
        ImmutableArray<DeclaredEventType> declared,
        ImmutableArray<JsonContextDeclaration> contexts,
        ImmutableArray<AgentDeclaration> agents,
        ImmutableArray<SubscriptionDeclarations> subscriptions)
    {
        var diagnostics = new List<DiagnosticInfo>();

        // The compilation's JSON contexts, by the types they list: a partial context can list them on several declarations.
        var local = contexts
            .SelectMany(context => context.Listed.Select(listed => (Listed: listed, context.Context)))
            .GroupBy(entry => entry.Listed, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Context).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToEquatableArray(), StringComparer.Ordinal);
        EquatableArray<string> Local(string type) => local.TryGetValue(type, out var listed) ? listed : EquatableArray<string>.Empty;

        // The payloads to register: those the compilation declares, then those its agents handle from other assemblies. Each
        // takes its contract from its own assembly, so that every assembly that registers it gives it the same.
        var payloads = new Dictionary<string, Payload>(StringComparer.Ordinal);
        foreach (var payload in declared.OrderBy(payload => payload.Type, StringComparer.Ordinal))
        {
            if (payload.Problem is not null)
            {
                diagnostics.Add(payload.Problem);
            }
            else if (payload.EventType is not null)
            {
                var allowed = Local(payload.Type).Where(context => payload.JsonContext is null || context == payload.JsonContext).ToEquatableArray();
                payloads[payload.Type] = new Payload(payload.Type, payload.DisplayType, payload.EventType, payload.Location, allowed);
            }
        }

        foreach (var agent in agents.OrderBy(agent => agent.Class, StringComparer.Ordinal))
        {
            foreach (var handled in agent.Handled.Where(handled => !payloads.ContainsKey(handled.Type)))
            {
                payloads[handled.Type] = new Payload(handled.Type, handled.DisplayType, handled.EventType, agent.Location, handled.Contexts);
            }
        }

        var eventTypes = new List<EventTypeRegistration>();
        foreach (var named in payloads.Values.GroupBy(payload => payload.EventType, StringComparer.Ordinal))
        {
            var types = named.OrderBy(payload => payload.Type, StringComparer.Ordinal).ToList();
            if (types.Count > 1)
            {
                var all = string.Join(", ", types.Select(payload => $"'{payload.DisplayType}'"));
                diagnostics.AddRange(types.Select(payload => DiagnosticInfo.Create(Descriptors.SharedEventType, payload.Location, named.Key, all)));
                continue;
            }

            var only = types[0];
            switch (only.Contexts.Count)
            {
                case 0:
                    diagnostics.Add(DiagnosticInfo.Create(Descriptors.MissingContract, only.Location, only.EventType, only.DisplayType));
                    break;
                case 1:
                    eventTypes.Add(new EventTypeRegistration(only.EventType, only.Type, only.Contexts[0]));
                    break;
                default:
                    var listing = string.Join(", ", only.Contexts.Select(context => $"'{context.Replace("global::", string.Empty)}'"));
                    diagnostics.Add(DiagnosticInfo.Create(Descriptors.AmbiguousContract, only.Location, only.EventType, only.DisplayType, listing));
                    break;
            }
        }

        foreach (var shared in agents.GroupBy(agent => agent.AgentType, StringComparer.Ordinal))
        {
            var classes = shared.GroupBy(agent => agent.Class, StringComparer.Ordinal).Select(group => group.First()).OrderBy(agent => agent.Class, StringComparer.Ordinal).ToList();
            if (classes.Count > 1)
            {
                var all = string.Join(", ", classes.Select(agent => $"'{agent.DisplayClass}'"));
                diagnostics.AddRange(classes.Select(agent => DiagnosticInfo.Create(Descriptors.SharedAgentType, agent.Location, shared.Key, all)));
            }
        }

        diagnostics.AddRange(subscriptions.SelectMany(declaration => declaration.Diagnostics));

        return new RegistrationsModel(
            target,
            eventTypes.OrderBy(eventType => eventType.EventType, StringComparer.Ordinal).ToEquatableArray(),
            subscriptions
                .SelectMany(declaration => declaration.Subscriptions)
                .Distinct()
                .OrderBy(subscription => subscription.AgentType, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.EventType, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.Kind, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.Key, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.Tenant, StringComparer.Ordinal)
                .ToEquatableArray(),
            diagnostics
                .OrderBy(diagnostic => diagnostic.Location?.FilePath, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.Location?.TextSpan.Start)
                .ThenBy(diagnostic => diagnostic.Descriptor.Id, StringComparer.Ordinal)
                .ToEquatableArray());
    }

    private sealed record Payload(string Type, string DisplayType, string EventType, LocationInfo? Location, EquatableArray<string> Contexts);
}
