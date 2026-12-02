# Upstream issues for dotnet/orleans

Two problems that spike S1 found in `Microsoft.Orleans.Durable` `10.0.0-nightly.20261130.2.alpha.1` (dotnet/orleans `8ff8c03`). Both are drafted below, ready to file. Oagents works around both until they're fixed (see [FINDINGS.md](FINDINGS.md)).

---

## 1. `DurableTaskReplayAnalyzer` throws `IndexOutOfRangeException` for a `DurableTask.Run` lambda in a loop

**Repro** (net11.0, `Microsoft.Orleans.Sdk` and `Microsoft.Orleans.Durable` at the version above):

```csharp
public interface IReproGrain : IGrainWithStringKey
{
    DurableTask<int> CountAsync(string text);
}

public sealed class ReproGrain : DurableGrain, IReproGrain
{
    public async DurableTask<int> CountAsync(string text)
    {
        var total = 0;
        foreach (var word in text.Split(' '))
        {
            total += await DurableTask.Run<int>(cancellationToken => Task.FromResult(1)).WithId("step");
        }

        return total;
    }
}
```

**Result:**

```text
warning AD0001: Analyzer 'Orleans.Durable.Analyzers.DurableTaskReplayAnalyzer' threw an exception of type
'System.IndexOutOfRangeException' with message 'Index was outside the bounds of the array.'.
System.IndexOutOfRangeException: Index was outside the bounds of the array.
   at Orleans.Durable.Analyzers.DurableTaskReplayAnalyzer.BodyAnalysis.Region.ComputeSuccessors(ControlFlowGraph graph) in /_/src/Orleans.Durable.Analyzers/DurableTaskReplayAnalyzer.cs:line 1153
   at Orleans.Durable.Analyzers.DurableTaskReplayAnalyzer.BodyAnalysis.Region..ctor(BodyAnalysis analysis, ControlFlowGraph graph, FunctionKind kind) in /_/src/Orleans.Durable.Analyzers/DurableTaskReplayAnalyzer.cs:line 711
   at Orleans.Durable.Analyzers.DurableTaskReplayAnalyzer.BodyAnalysis.AnalyzeGraph(ControlFlowGraph graph, FunctionKind kind) in /_/src/Orleans.Durable.Analyzers/DurableTaskReplayAnalyzer.cs:line 309
   at Orleans.Durable.Analyzers.DurableTaskReplayAnalyzer.BodyAnalysis.AnalyzeGraph(ControlFlowGraph graph, FunctionKind kind) in /_/src/Orleans.Durable.Analyzers/DurableTaskReplayAnalyzer.cs:line 340
   at Orleans.Durable.Analyzers.DurableTaskReplayAnalyzer.<>c__DisplayClass3_0.<Initialize>b__1(OperationBlockAnalysisContext block) in /_/src/Orleans.Durable.Analyzers/DurableTaskReplayAnalyzer.cs:line 80
```

With `TreatWarningsAsErrors`, the build fails, and the analyzer's diagnostics for the body are lost.

**When it happens:**

| Body | Crashes |
|---|---|
| A `DurableTask.Run` lambda in a `foreach` loop, whether or not it captures the loop variable | Yes |
| A `DurableTask.Run` lambda in a `while` loop inside `try`/`catch` | Yes |
| The same lambda outside any loop, in a `while` loop without `try`, or in `try`/`catch` or `try`/`finally` without a loop | No |
| A named local function passed to `DurableTask.Run` instead of a lambda, anywhere | No |

The crash is in `ComputeSuccessors` (`list.Add(blocks[handler.FirstBlockOrdinal])`) while `AnalyzeGraph` analyzes the lambda's own control-flow graph as a durable body, so a handler region's first block ordinal falls outside that graph's blocks.

**Workaround:** pass a named local function to `DurableTask.Run`.

---

## 2. Durable task method identity names grain interfaces by CLR name, ignoring `[Alias]`

**Repro:** a grain interface and its durable method, both aliased:

```csharp
[Alias("oagents.spike.turn-agent")]
public interface ITurnAgentGrain : IGrainWithStringKey
{
    [Alias("run-turn")]
    DurableTask<TurnResult> RunTurnAsync(string userMessage);
}
```

**Result:** the task state in the journal records

```text
"Method":"(\"inv\",[Orleans.Runtime.GrainReference,Orleans.Core.Abstractions],[Spikes.DurableTurn.ITurnAgentGrain,Spikes.DurableTurn],\"run-turn\")"
```

The method alias is used, and the request and result payloads honor type aliases, but the interface appears by its CLR type and assembly name. `IDurableTaskRequest.GetMethod` formats the request type with `RuntimeTypeNameFormatter`, and the runtime compares the recorded value ordinally when a task ID is scheduled again (`DurableTaskGrainRuntime.cs`, around line 1453) and when a replayed call to another grain is checked for divergence (around line 2081).

**Impact (from reading the code, not reproduced):** renaming or moving a grain interface that has durable methods, while executions are pending, would make a replayed call diverge and a re-schedule conflict, even though the interface has an alias.

**Ask:** format the method identity with type aliases, as the serializer does, or document that the CLR names of grain interfaces with durable methods are part of the persisted format.
