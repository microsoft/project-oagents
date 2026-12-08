using Oagents.Chaos.Agents;

namespace Oagents.Chaos.Api;

/// <summary>What the driver asks a source for: its events up to a number, for the sinks of its run.</summary>
/// <param name="Request">The driver's number for the request, from 1 for each source, which identifies it.</param>
/// <param name="UpTo">The sequence number to reach.</param>
/// <param name="Sinks">The keys of the run's sinks; each request of a run names the same.</param>
/// <param name="DataBytes">The size of each event's data.</param>
public sealed record AdvancePlan(long Request, long UpTo, string[] Sinks, int DataBytes = 256);

/// <summary>The agents of a run to report on: its sources, their ledgers, which have the sources' keys, and its sinks.</summary>
/// <param name="Sources">The sources' keys.</param>
/// <param name="Sinks">The sinks' keys.</param>
/// <param name="TimeoutMilliseconds">How long each agent has to answer.</param>
public sealed record ReportRequest(string[] Sources, string[] Sinks, int TimeoutMilliseconds = 5_000);

/// <summary>
/// What an agent answered: a source its sequence number and its tally of the requests it handled, a sink or a ledger its
/// tallies; and how many dead letters it keeps, with the first one's reason. Or why it didn't answer.
/// </summary>
public sealed record AgentReport(
    string Key,
    string? Pod,
    long? Sequence,
    Tally? Requests,
    IReadOnlyDictionary<string, Tally>? Tallies,
    int? DeadLetters,
    string? FirstDeadLetter,
    string? Error);

/// <summary>The agents of a run, as they answered.</summary>
public sealed record ChaosReport(AgentReport[] Sources, AgentReport[] Sinks, AgentReport[] Ledgers);

/// <summary>A row of the membership table. A silo is identified by its address, which includes its generation.</summary>
public sealed record Member(string Pod, string Address, string Status, DateTime Started, DateTime IAmAlive, int Suspicions);
