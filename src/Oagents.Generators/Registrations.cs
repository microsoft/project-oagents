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
        ImmutableArray<SubscriptionDeclarations> subscriptions,
        ImmutableArray<ScheduleDeclarations> schedules)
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

        // The request types that the compilation's agents answer: one response type each, with its one JSON contract.
        var requestTypes = new List<RequestTypeRegistration>();
        var answered = agents
            .OrderBy(agent => agent.Class, StringComparer.Ordinal)
            .SelectMany(agent => agent.Requests.Select(request => (Agent: agent, Request: request)))
            .ToList();
        foreach (var requests in answered.GroupBy(entry => entry.Request.Request, StringComparer.Ordinal))
        {
            // Responses that differ only in nullable annotations or tuple names are one type at run time.
            var first = requests.First().Request;
            var responses = requests
                .GroupBy(entry => entry.Request.ResponseKey, StringComparer.Ordinal)
                .Select(response => response.First().Request.DisplayResponse)
                .OrderBy(response => response, StringComparer.Ordinal)
                .ToList();
            if (responses.Count > 1)
            {
                var all = string.Join(", ", responses.Select(response => $"'{response}'"));
                diagnostics.AddRange(requests
                    .Select(entry => entry.Agent)
                    .Distinct()
                    .Select(agent => DiagnosticInfo.Create(Descriptors.SharedRequestType, agent.Location, first.DisplayRequest, all)));
                continue;
            }

            // The first assembly with contexts that list the response decides: the response's own, then the request's. Of
            // several, the one that the request's [EventType] names, or else those that list the request too, are preferred,
            // as a framework's type such as string is often listed in more than one.
            var location = requests.First().Agent.Location;
            var listed = first.ResponseContracts
                .Select(source =>
                {
                    var contexts = source.Local ? Local(first.ResponseKey) : source.Contexts;
                    IReadOnlyList<string> preferred = first.RequestContext is { } named ? [named] : source.Local ? Local(first.Request) : source.RequestContexts;
                    var narrowed = contexts.Where(preferred.Contains).ToEquatableArray();
                    return contexts.Count > 1 && narrowed.Count > 0 ? narrowed : contexts;
                })
                .FirstOrDefault(found => found.Count > 0);
            switch (listed.Count)
            {
                case 0:
                    diagnostics.Add(DiagnosticInfo.Create(Descriptors.MissingResponseContract, location, first.DisplayRequest, first.DisplayResponse));
                    break;
                case 1:
                    requestTypes.Add(new RequestTypeRegistration(first.Request, first.Response, listed[0]));
                    break;
                default:
                    var listing = string.Join(", ", listed.Select(context => $"'{context.Replace("global::", string.Empty)}'"));
                    diagnostics.Add(DiagnosticInfo.Create(Descriptors.AmbiguousResponseContract, location, first.DisplayRequest, first.DisplayResponse, listing));
                    break;
            }
        }

        // The upcasters that lead to what the agents handle: each earlier version, named by its [EventType], upcasts to one
        // next version, and a chain of them ends.
        var upcasts = agents
            .OrderBy(agent => agent.Class, StringComparer.Ordinal)
            .SelectMany(agent => agent.Upcasts.Select(upcast => (Agent: agent, Upcast: upcast)))
            .GroupBy(entry => (entry.Upcast.Previous, entry.Upcast.Next))
            .Select(group => group.First())
            .ToList();
        var chained = new Dictionary<string, (AgentDeclaration Agent, UpcastDeclaration Upcast)>(StringComparer.Ordinal);
        foreach (var previous in upcasts.GroupBy(entry => entry.Upcast.Previous, StringComparer.Ordinal))
        {
            var first = previous.First();
            if (first.Upcast.PreviousEventType is null)
            {
                diagnostics.AddRange(previous.Select(entry => DiagnosticInfo.Create(Descriptors.UnnamedUpcast, entry.Agent.Location, entry.Upcast.DisplayNext, entry.Upcast.DisplayPrevious)));
            }
            else if (previous.Count() > 1)
            {
                var all = string.Join(", ", previous.Select(entry => $"'{entry.Upcast.DisplayNext}'").OrderBy(next => next, StringComparer.Ordinal));
                diagnostics.Add(DiagnosticInfo.Create(
                    Descriptors.UnchainedUpcasts,
                    first.Agent.Location,
                    first.Upcast.DisplayPrevious,
                    $"more than one type upcasts from it, {all}: a version upcasts from the one before it only, so that its versions make a chain"));
            }
            else
            {
                chained[previous.Key] = first;
            }
        }

        // A chain that comes back to a version it passed has no end to upcast to.
        var looped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in chained.Keys.OrderBy(previous => previous, StringComparer.Ordinal))
        {
            var passed = new List<string> { start };
            for (var current = chained[start].Upcast.Next; chained.TryGetValue(current, out var step); current = step.Upcast.Next)
            {
                if (passed.Contains(current))
                {
                    if (current == start)
                    {
                        var through = string.Join(", ", passed.Skip(1).Select(type => $"'{chained[type].Upcast.DisplayPrevious}'"));
                        diagnostics.Add(DiagnosticInfo.Create(
                            Descriptors.UnchainedUpcasts,
                            chained[start].Agent.Location,
                            chained[start].Upcast.DisplayPrevious,
                            $"its upcasts come back to it{(through.Length > 0 ? $", through {through}" : string.Empty)}: each version upcasts to a later one, so that a chain of versions ends"));
                    }

                    looped.Add(start);
                    break;
                }

                passed.Add(current);
            }
        }

        var upcasters = chained
            .Where(entry => !looped.Contains(entry.Key))
            .Select(entry => new UpcasterRegistration(entry.Value.Upcast.Previous, entry.Value.Upcast.Next))
            .OrderBy(upcaster => upcaster.Previous, StringComparer.Ordinal)
            .ToEquatableArray();

        // An interleaved request needs its event type's name: the analyzer reports a request without one (OAG0019).
        var interleaves = answered
            .Where(entry => entry.Request.Interleave && entry.Request.EventType is not null)
            .Select(entry => new InterleaveRegistration(entry.Agent.AgentType, entry.Request.EventType!))
            .Distinct()
            .OrderBy(interleave => interleave.AgentType, StringComparer.Ordinal)
            .ThenBy(interleave => interleave.RequestType, StringComparer.Ordinal)
            .ToEquatableArray();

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

        // The schedules that agent classes declare: a name of an agent type's names one, so one declared more than once is
        // none of them.
        var declaredSchedules = new List<ScheduleRegistration>();
        foreach (var named in schedules.SelectMany(declaration => declaration.Schedules).GroupBy(schedule => (schedule.AgentType, schedule.Name)))
        {
            var all = named.ToList();
            if (all.Count > 1)
            {
                diagnostics.AddRange(all.Select(schedule => DiagnosticInfo.Create(Descriptors.SharedScheduleName, schedule.Location, schedule.AgentType, schedule.Name)));
                continue;
            }

            declaredSchedules.Add(new ScheduleRegistration(all[0].AgentType, all[0].Name, all[0].Cron, all[0].TimeZone));
        }

        diagnostics.AddRange(schedules.SelectMany(declaration => declaration.Diagnostics));

        // The state that the agents declare, by agent type and name, and what of it the generator can't record.
        var states = agents
            .SelectMany(agent => agent.States.Select(state => new StateRegistration(agent.AgentType, state.Name, state.Kind, state.ValueType, state.KeyType)))
            .Distinct()
            .OrderBy(state => state.AgentType, StringComparer.Ordinal)
            .ThenBy(state => state.Name, StringComparer.Ordinal)
            .ToEquatableArray();
        diagnostics.AddRange(agents.SelectMany(agent => agent.Diagnostics));

        return new RegistrationsModel(
            target,
            eventTypes.OrderBy(eventType => eventType.EventType, StringComparer.Ordinal).ToEquatableArray(),
            requestTypes.OrderBy(requestType => requestType.Request, StringComparer.Ordinal).ToEquatableArray(),
            upcasters,
            interleaves,
            subscriptions
                .SelectMany(declaration => declaration.Subscriptions)
                .Distinct()
                .OrderBy(subscription => subscription.AgentType, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.EventType, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.Kind, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.Key, StringComparer.Ordinal)
                .ThenBy(subscription => subscription.Tenant, StringComparer.Ordinal)
                .ToEquatableArray(),
            declaredSchedules
                .OrderBy(schedule => schedule.AgentType, StringComparer.Ordinal)
                .ThenBy(schedule => schedule.Name, StringComparer.Ordinal)
                .ToEquatableArray(),
            states,
            agents.SelectMany(agent => agent.States.SelectMany(state => state.Suppressed)).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToEquatableArray(),
            diagnostics
                .OrderBy(diagnostic => diagnostic.Location?.FilePath, StringComparer.Ordinal)
                .ThenBy(diagnostic => diagnostic.Location?.TextSpan.Start)
                .ThenBy(diagnostic => diagnostic.Descriptor.Id, StringComparer.Ordinal)
                .ToEquatableArray());
    }

    private sealed record Payload(string Type, string DisplayType, string EventType, LocationInfo? Location, EquatableArray<string> Contexts);
}
