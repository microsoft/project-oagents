# Upstream issues found by spike S6

Drafts to file in P0-10, for Celly ([bsidio/celly](https://github.com/bsidio/celly)), Power Fx ([microsoft/Power-Fx](https://github.com/microsoft/Power-Fx)), Microsoft Agent Framework ([microsoft/agent-framework](https://github.com/microsoft/agent-framework)) and Cel.NET ([rayokota/cel.net](https://github.com/rayokota/cel.net)). Versions: Celly 1.2.1, Microsoft.PowerFx.Interpreter 1.8.1, agent-framework at `2b97ed5`, Cel.NET 2.3.1. The tests named are in [`Tests/`](Tests/).

## Celly 1. `math.greatest()` and `math.least()` of a list that isn't a literal fail at runtime

```csharp
var env = CelEnv.Create(new CelEnvSettings
{
    Declarations = [new VariableDecl("xs", CelType.List(CelType.Int))],
    Libraries = [MathLibrary.Instance],
});
// with xs = [1, 3, 2]:
// math.greatest([1, 3, 2])      → 3
// math.greatest(1, 3, 2)        → 3
// math.greatest(xs)             → error: no such overload
// math.greatest(xs.map(x, x))   → error: no such overload
```

- **What happens:** the checker accepts all four, so the error appears only at evaluation, after an expression has passed validation.
- **Expected:** cel-go's math extension documents `math.greatest(numbers)` for a `list(numeric)` value, and returns its greatest element. The cel-spec conformance cases cover literal lists only, which may be why Celly's 100% conformance didn't catch it.
- **Found by:** `CorpusTests` (`value.latest-revision`), and a model's answer in the authoring benchmark.

## Celly 2. Cancellation is observed late, and doesn't stop the evaluation

`EvalContext.Charge` checks `EvalLimits.CancellationToken` on every 1,024th charge (`(++_cancellationCheck & 0x3FF) == 0`). An error from a charge ends the comprehension that asked, but the enclosing comprehensions go on, and their later charges skip the check again.

```text
size(xs.map(a, xs.map(b, xs.map(c, a + b + c))))
  120 strings (1.7 million iterations), no token:                   1,285 ms
  120 strings, a token cancelled before Eval:                          233 ms, "operation cancelled"
  300 strings (27 million iterations), a token cancelled after 50 ms:  8.7 s, "operation cancelled"
```

- **Expected:** an evaluation stops soon after its token is cancelled, as it does at once when `MaxIterations` is exceeded.
- **Suggested:**
  - Check the token on every charge, since `IsCancellationRequested` is a volatile read, or on a count of iterations rather than charges.
  - Make cancellation sticky: once seen, every later charge returns the error, as an exceeded iteration budget does.
- **Found by:** `LimitsTests.CellyNoticesCancellationOnlyEveryThousandComprehensions`.

## Celly 3. The cost estimate gives `string()` of a number no size bound

With a size bound for every variable:

```text
'revision ' + input.campaignId                  bounded
'revision ' + string(steps.audit.revision)      unbounded   (revision is an int)
```

- **Why it matters:** any text built from a number, such as a message or a key, is unbounded, so a host that rejects unbounded expressions rejects it.
- **Suggested:** `string()` of an int or a uint has at most 20 characters, of a bool 5, and of a double, a timestamp or a duration a small fixed number.
- **Found by:** `LimitsTests.CellysStaticCostEstimateSeparatesTheBombFromEveryCorpusExpression` (`value.audit-summary`).

## Celly 4. The cost estimate asks the host for the sizes of bound and iteration variables

`ICostEstimator.EstimateSize(path, type)` is called with the names of comprehension variables (`a`, `h`), `cel.bind` variables (`v1`) and accumulators (`@result`). A host can't map those names to its inputs, so it has two bad choices:

- **No answer:** every comprehension becomes unbounded, even `input.hashtags.exists(h, h == 'x')`.
- **A bound by type:** computed values look small. With strings bounded at 1,000 characters, this expression is estimated at 48,102:

  ```text
  cel.bind(v0, input.brief, cel.bind(v1, v0 + v0, … cel.bind(v24, v23 + v23, size(v24)) … ))
  ```

  It doubles a 1,000-character brief 24 times, into 16 billion characters, with no comprehension for an iteration budget to count.

**Suggested:**

- Derive an iteration variable's size from its range: the size of the list's elements or the map's values.
- Derive a bound variable's size from its initializer, and an accumulator's from its steps.
- Ask the host only about the variables it declared, with paths for list elements and map values.

**Found by:** `LimitsTests.CellysEstimateTrustsTypeBoundsForBoundVariablesSoDoublingAStringLooksCheap`.

## Power Fx 1. A long chain of binary operators overflows the stack

```csharp
var engine = new RecalcEngine(new PowerFxConfig(Features.PowerFxV1) { MaximumExpressionLength = 10_000_000 });
engine.Eval("1" + string.Concat(Enumerable.Repeat("+1", 100_000)));   // the process ends: "Stack overflow."
```

- **Thresholds:**
  - 10,000 terms evaluate.
  - `true && true && …` with 10,000 terms fails with "Max call depth exceeded", and with 100,000 it crashes the process too.
  - Nested parentheses, calls, lists and `If`s are rejected at 50 levels ("Expression nesting too deep"), but chains of binary operators aren't counted.
- **Why it matters:** the default 1,000-character limit prevents this, but hosts raise it; MAF's declarative workflows expose `MaximumExpressionLength`. A stack overflow can't be caught in .NET, so one expression ends the host process.
- **Suggested:** count operator chains toward the nesting limit, or bind and evaluate them iteratively, or call `RuntimeHelpers.EnsureSufficientExecutionStack()` in the recursive visitors.
- **Found by:** `LimitsTests.DeeplyNestedExpressionsAreRejectedOrEvaluatedOrCrashTheProcess("powerfx", 10000000)`, which runs each expression in a child process.

## Power Fx 2. `Sequence()` has no bound, and ignores deadlines and budgets

```text
CountRows(Sequence(100000000))
  no budget:                                       163 s
  a governor with a 16 MB memory budget:           151 s, then the budget's error
  a CancellationToken cancelled after 100 ms:      356 s, then OperationCanceledException
```

- **What happens:** making and counting the rows polls neither the governor nor the token, so a deadline or a budget takes effect only when the work is done. The interpreter doesn't limit `n`; Power Apps caps `Sequence` at 50,000 records.
- **Suggested:**
  - Poll the governor and the token while making rows, as `ForAll` does: a `ForAll` bomb stops within 0.1 s of its deadline.
  - Offer a configurable maximum.
- **Found by:** `LimitsTests.PowerFxSequenceNeitherPollsNorObservesCancellation`.

## Power Fx 3. The governor is asked before allocating only in `Substitute`

- **What happens:** `Governor.CanAllocateBytes` and `CanAllocateString` are called only by `Substitute` (`LibraryText.cs`). `Concat(Sequence(200000), input.brief)`, with a 1,000-character brief, builds a 200-million-character string (400 MB) without asking.
- **Workaround:** Power Fx's own sandbox tests measure memory differently. A governor reads `GC.GetAllocatedBytesForCurrentThread()` when it's polled (`SingleThreadedGovernor`, a test helper). That works, and the spike uses it, but it stops the string only after the string is built.
- **Suggested:** call `CanAllocateString` in `Concat`, `Concatenate`, `&` and the other functions that build text or tables, and ship a governor like `SingleThreadedGovernor`, so that hosts don't copy it from the tests.
- **Found by:** `LimitsTests.PowerFxMemoryBudgetStopsALargeStringAtTheNextPoll`.

## Power Fx 4. The 1.8.1 package's assemblies are stamped 1.99.0-local

- **What happens:** the assemblies of `Microsoft.PowerFx.Core` and `Microsoft.PowerFx.Interpreter` 1.8.1 have version 1.99.0.0, file version 1.99.0.0, and informational version `1.99.0-local+e67b7b31f073db1dc0a7d61358991736bdaf5e95`.
- **Why it matters:** a host can't tell from its assemblies which Power Fx it runs, for diagnostics, telemetry or binding redirects. The GitHub releases also stop at 1.2.0, from December 2023.
- **Expected:** the package's version, 1.8.1.

## MAF 1. `DeepResearch.yaml` has an expression that doesn't parse

[`declarative-agents/workflow-samples/DeepResearch.yaml`, line 245](https://github.com/microsoft/agent-framework/blob/2b97ed50988576827c333270562e11e1485243a1/declarative-agents/workflow-samples/DeepResearch.yaml#L245):

```yaml
messages: |-
  =UserMessage(
    "It's clear we aren't making as much progress as we would like, …

     Here is the old fact sheet:

     {MessageText(Local.TaskFacts)}"
```

- **What happens:** Power Fx rejects it: "Unexpected characters. The formula contains 'Eof' where 'ParenClose' is expected."
- **The causes:** `UserMessage(` never closes. And even with the parenthesis, `{MessageText(Local.TaskFacts)}` would be sent as is, since Power Fx interpolates only `$"…"` strings.
- **Suggested:** `=UserMessage($"…{MessageText(Local.TaskFacts)}")`, and a CI test that parses every sample's expressions with Power Fx.
- **Found by:** `MafTests.OneOfMafsExpressionsIsNotValidPowerFx`.

## MAF 2. Python samples use a `Concat` of text that Power Fx rejects

- **Where:** six expressions in five Python samples. Examples:
  - `Concat("Nice to meet you, ", Local.userName, "!")` (`python/samples/03-workflows/declarative/human_in_loop/workflow.yaml`, line 26)
  - `Concat(Local.greeting, ", ", Local.name, "!")` (`simple_workflow/workflow.yaml`)
  - and in `student_teacher`, `invoke_foundry_toolbox_mcp` and `devui/workflow_declarative`.
- **What happens:** Power Fx's `Concat` takes a table. Power Fx, which MAF's .NET runtime uses, rejects these: "The function 'Concat' has some invalid arguments." MAF's Python package, which implements some Power Fx functions itself, accepts them.
- **Why it matters:** the same workflow runs in Python but not in .NET.
- **Suggested:** use `Concatenate(…)` or `&`, which both accept, and validate the Python samples with the .NET engine too.
- **Found by:** `MafTests.MafsExpressionsTranslateToCelAndEveryTranslationCompiles`, whose translator notes the dialect.

## Cel.NET 1. A message shows its format string

- **What happens:** an expression longer than 100,000 code points is rejected with `expression code point size exceeds limit: size: %d, limit %d`, a format string from cel-java that was never formatted.
- **Found by:** `LimitsTests.DeeplyNestedExpressionsAreRejectedOrEvaluatedOrCrashTheProcess("cel-net", null)`.

## Cel.NET 2. Parse errors are also printed to the console

- **What happens:** ANTLR's default `ConsoleErrorListener` stays attached, so a syntax error such as `tool.name = 'x'` writes `line 1:10 token recognition error at: '= '` to standard output, besides the `ScriptCreateException` that reports it.
- **Why it matters:** a host that validates expressions from users gets their mistakes in its logs.
- **Suggested:** remove the console listener from the lexer and the parser.
