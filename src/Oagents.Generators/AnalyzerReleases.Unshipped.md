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
