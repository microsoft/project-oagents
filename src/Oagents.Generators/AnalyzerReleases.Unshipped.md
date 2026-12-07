; Unshipped analyzer release
; https://github.com/dotnet/roslyn/blob/main/src/RoslynAnalyzers/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
OAG0001 | Oagents | Error | Subscription on neither an agent class nor one of its handlers
OAG0002 | Oagents | Error | Subscription that doesn't name its events
OAG0003 | Oagents | Error | Event type on a type that can't be a payload
OAG0004 | Oagents | Error | Event type name of more than one payload type
OAG0005 | Oagents | Error | Agent type of more than one agent class
OAG0006 | Oagents | Warning | Event type without a JSON contract
OAG0007 | Oagents | Warning | Event type with more than one JSON contract
OAG0008 | Oagents | Error | Event type name that breaks the naming convention
OAG0009 | Oagents | Error | Event type prefix that isn't whole segments
OAG0010 | Oagents | Error | Agent type that isn't a DNS subdomain
OAG0011 | Oagents | Info | Event type name that doesn't end in a past-tense verb
OAG0012 | Oagents | Error | Agent class without [Agent]
OAG0013 | Oagents | Error | [Agent] on a class that can't be an agent
OAG0014 | Oagents | Warning | Method that looks like a handler, but handles no events
OAG0015 | Oagents | Warning | Subscription to events that the agent can't handle
OAG0016 | Oagents | Warning | Agent that takes durable state from its services
OAG0017 | Oagents | Warning | Request type without a JSON contract for its response
OAG0018 | Oagents | Warning | Request type with more than one JSON contract for its response
OAG0019 | Oagents | Warning | [Interleave] that interleaves no requests
OAG0020 | Oagents | Error | Request type answered with more than one response type
OAG0021 | Oagents | Error | Upcast from a payload type without an event type name
OAG0022 | Oagents | Error | Upcasts that don't make a chain of versions
OAG0023 | Oagents | Warning | State migration that never runs
OAG0024 | Oagents | Warning | State that the source generator can't record
OAG0025 | Oagents | Error | Schedule on a class that isn't an agent class
OAG0026 | Oagents | Error | Schedule name declared more than once
OAG0027 | Oagents | Error | Schedule name that the runtime refuses
OAG0028 | Oagents | Error | Cron expression that isn't one
OAG0029 | Oagents | Error | Agent class that declares schedules whose occurrences it doesn't handle
