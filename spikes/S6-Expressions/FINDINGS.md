# Spike S6: CEL or Power Fx for Oagents' expressions, compared in .NET

- **Item:** P0-08 (#135). **Decides:** D6, recorded as [ADR-0006](../../docs/vnext/adr/0006-expression-language.md). **Informs:** ADR-0012 (policies), ADR-0019 (MAF workflows); design plan §4.3, §4.8, §7.1 to §7.3, §8, §15 and §16; P0-10, P1-10, P3-02, P4-01, P4-03, P4-05, P4-07, P4-08, PM-04 and PM-05.
- **Built on:** Celly 1.2.1, Cel.NET 2.3.1, TELUS' Cel 0.3.3, Microsoft.PowerFx.Interpreter and .Json 1.8.1; Microsoft Agent Framework at [`2b97ed5`](https://github.com/microsoft/agent-framework/tree/2b97ed50988576827c333270562e11e1485243a1); .NET 11.
- **Verdict:**
  - **CEL, evaluated by Celly behind an Oagents interface, for every expression:** workflow conditions, approval rules, policies, subscription filters and value mappings. Power Fx stays at the edge: MAF definitions are imported by translating their Power Fx to CEL.
  - **Both languages express what Oagents needs.** Of 29 tasks taken from the marketing sample, the design plan's examples and `AgentPolicy`, Power Fx can't express one: it has no named time zones. Every reference answer passes its examples on Cel.NET and on Power Fx, and all but one on Celly, which has a bug; TELUS' Cel fails three.
  - **Policies need CEL's semantics.**
    - **Missing data:** a missing field is an error in CEL, so a rule fails closed. In Power Fx it's blank, which counts as 0, false or empty text. A filter for rejected audits delivers an audit event that lacks `approved` as if it were a rejection.
    - **Case:** Power Fx's `in`, `StartsWith` and `EndsWith` ignore case, so an allow-list of tools matches `GENERATE_IMAGE` for `generate_image`.
  - **Durable workflows need determinism.** They evaluate their conditions again when they replay. Power Fx's engine has `Rand()`, `Now()` and `GUID()`, which only a subclass of `Engine` can remove; CEL has no clock, randomness or identifiers, so time comes in a variable.
  - **Celly contains hostile expressions; Power Fx needs its host to.**
    - **Celly:** its iteration budget stopped 8 million iterations after 100,000, in about 0.1 s. Its recursion and depth limits reject deep nesting, and its regular expressions run in linear time. Once inputs have size bounds, its cost estimate separates a comprehension bomb (6×10⁹) from the corpus's expressions (at most 10⁶), except one that a gap in the estimate leaves unbounded.
    - **Power Fx:** its default 1,000-character limit keeps it safe, but with the limit raised a 200 KB chain of `+` crashes the process with a stack overflow. `Sequence(n)` has no bound and ignores deadlines and budgets until it's done, and its memory governor is consulted by `Substitute` alone.
    - **TELUS' Cel:** 20 KB of nested parentheses crash the process, and 22 a's followed by "!" take its regular expressions 0.3 s.
  - **Celly is the fastest:**
    - **Evaluation:** 0.2 to 1.6 µs with 0.3 to 2 KB allocated, against Power Fx's 2.5 to 9 µs with 6 to 20 KB.
    - **Throughput:** 6.5 million policy evaluations a second on 10 cores, against Power Fx's 0.24 million.
    - **Compilation:** about 23 µs, as fast as Power Fx; Cel.NET takes a millisecond.
  - **Mistakes are caught at registration** by both typed engines, with a line and column: misspelled and undeclared fields, numbers compared with text, the other language's syntax. CEL also rejects `args.amount + 100` for a `number` field (it wants `100.0`), where Power Fx accepts text in arithmetic and fails at evaluation. CEL engines without types catch syntax errors only.
  - **Models write both well.**
    - **High-capability model:** CEL 28 of 29 (the 29th is valid CEL that trips Celly's bug), Power Fx 28 of 28.
    - **Lightweight model:** CEL 28 of 29, and Power Fx 26 of 28, which became 28 after one repair, because Power Fx's message named the fix. CEL's message didn't help with the failed answer: the model invented a `reduce()`.
  - **MAF compatibility comes by translation.**
    - **Coverage:** 137 of the 138 distinct Power Fx expressions in MAF's declarative samples and tests translate mechanically to CEL and compile, and 16 sampled translations give Power Fx's results.
    - **The 138th:** it isn't valid Power Fx, a bug in MAF's DeepResearch sample.
    - **A Python dialect:** MAF's Python samples use a `Concat` of text that Power Fx itself rejects.
  - **CEL is portable; Power Fx isn't.** CEL has official implementations in Go, Java, C++, Python and C, community ones in Rust and JavaScript, and runs Kubernetes admission and agentgateway's authorization. Power Fx exists in .NET only: MAF's Python package reaches it through pythonnet, and only below Python 3.14.
  - **The risk is the .NET library.** Google publishes no CEL for .NET. Celly is five months old and has one maintainer, and this spike found four issues in it; Power Fx is Microsoft's, with 98 contributors. ADR-0006 contains the risk: an interface of Oagents' own, a pinned version, the conformance suite and this corpus in CI, upstream fixes, and Cel.NET as a fallback, since it passes the corpus.
  - **Twelve upstream issues** are [drafted](UPSTREAM.md): four for Celly, four for Power Fx, two for MAF and two for Cel.NET.

## What was built

| Folder | Contents |
|---|---|
| [`Engines/`](Engines/) | One interface, `IExpressionEngine`, and four implementations: [`CellyEngine`](Engines/CellyEngine.cs), [`CelNetEngine`](Engines/CelNetEngine.cs), [`TelusCelEngine`](Engines/TelusCelEngine.cs) and [`PowerFxEngine`](Engines/PowerFxEngine.cs). Variables are declared with JSON Schemas ([`TypeSchema`](Engines/TypeSchema.cs)), as Oagents' payloads are (ADR-0005), and every engine converts JSON by them. Celly and Power Fx type-check against them: object schemas become CEL struct types and Power Fx record types |
| [`Corpus/`](Corpus/) | [`cases.yaml`](Corpus/cases.yaml): 29 tasks with their variables, a reference answer in each language and 77 examples. They come from the marketing sample (its campaign workflow, approvals and agents' tools), the design plan's claims workflow and invoice agent, `AgentPolicy` rules and CloudEvents filters |
| [`Maf/`](Maf/) | [`maf-expressions.json`](Maf/maf-expressions.json): every Power Fx expression of MAF's declarative samples and tests, with where it came from; [`PowerFxToCel`](Maf/PowerFxToCel.cs): a translator that walks Power Fx's own syntax tree |
| [`Authoring/`](Authoring/) | The prompts of the authoring benchmark, generated from the corpus ([CEL](Authoring/prompt-cel.md), [Power Fx](Authoring/prompt-powerfx.md)), and four models' [answers](Authoring/answers/) with their scores and repairs |
| [`Probe/`](Probe/) | A console program that compiles and evaluates one deeply nested expression, so that a test can watch a stack overflow end a process other than its own |
| [`Tests/`](Tests/) | 66 tests and 3 opt-in benchmarks |

## Results

| Scope of P0-08 | Result | Evidence |
|---|---|---|
| **Comparison report** | ✅ | This file |
| **D6 recorded as an ADR** | ✅ | [ADR-0006](../../docs/vnext/adr/0006-expression-language.md) |
| Maturity | CEL: a language with a specification, a conformance suite and official implementations in five languages, but only community ones in .NET. Power Fx: one Microsoft implementation | [The candidates](#the-candidates) |
| Performance | Celly evaluates 5 to 10 times faster than Power Fx, with 10 to 20 times fewer allocations, and scales to 6.5 million evaluations a second | [Measurements](#measurements) |
| Sandboxing and limits | Celly: iteration budget, recursion and depth limits, linear regular expressions, static cost estimates. Power Fx: length, nesting and call-depth limits, a governor the host implements; `Sequence` escapes all of them | `LimitsTests` |
| Error messages | Celly rejects 12 of 13 mistakes before evaluation and Power Fx 10, both with positions; Celly's messages are cel-go's, with a caret, and Power Fx's are friendlier and cascade | `DiagnosticsTests`, [Mistakes](#mistakes-and-their-messages) |
| Cross-language portability | CEL: Go, Java, C++, Python, C, Rust, JavaScript. Power Fx: .NET, with Python bridged | [The candidates](#the-candidates) |
| How reliably models write it | Within one or two tasks of each other, for a high-capability and a lightweight model | `AuthoringTests`, [Authoring](#authoring) |
| MAF compatibility | 137 of 138 expressions translate to CEL; 16 sampled give Power Fx's results | `MafTests`, [MAF's expressions](#mafs-expressions) |

## The candidates

| Library | Latest (first release) | Downloads | Maintainers | Conformance | Type checker | Budgets | Dependencies |
|---|---|--:|---|---|---|---|---|
| [Celly](https://github.com/bsidio/celly) | 1.2.1 (July 2026) | 30,000 | 1 | 2,456 of the 2,456 cel-spec cases, it says | Yes; JSON Schema through struct types (this spike) | Iterations, cancellation; static cost estimate | None |
| [Cel.NET](https://github.com/rayokota/cel.net) | 2.3.1 (September 2022) | 146,000, through Confluent's Schema Registry rules | 1 | A conformance server for cel-spec's runner, as cel-java has; no published pass rate | Yes, over protobuf or CLR types; JSON as `dyn` | None | ANTLR, Apache Avro, Protobuf, gRPC, Newtonsoft.Json, NodaTime |
| [Cel (TELUS)](https://github.com/telus-labs/cel-net) | 0.3.3 (November 2023) | 1,040,000 | 3 | None | No | None | ANTLR, Protobuf, TimeZoneConverter |
| [Power Fx](https://github.com/microsoft/Power-Fx) | 1.8.1 (November 2021) | 2,270,000 | Microsoft; 98 contributors | Its own tests | Yes, over record and table types | Length, nesting, call depth; a governor the host implements | Few; `netstandard2.0` |

Four more .NET CEL packages are younger than six months or have fewer than 10,000 downloads (Cel.Compiled, Great.Parts.Cel, DotnetCel, CelDotNet), so they weren't evaluated.

- **CEL** began at Google. Its specification is [cel-expr/cel-spec](https://github.com/cel-expr/cel-spec), with a [conformance suite](https://github.com/cel-expr/cel-conformance) and official implementations in Go, Java, C++, Python and C. Community implementations in Rust and JavaScript are widely used; agentgateway uses a fork of the Rust one. It runs Kubernetes' admission policies and CRD validation, Envoy's RBAC, Google Cloud IAM conditions and protovalidate. Its maintainers publish [skills and an MCP server](https://github.com/cel-expr/skills) that help coding agents write and test it, and [CEL Policy](https://github.com/cel-expr/cel-policy), a YAML policy format with its own conformance suite.
- **Power Fx** is the formula language of Power Apps and Copilot Studio. MAF's declarative workflows use it with `RecalcEngine`. It has one implementation, in .NET. MAF's Python package calls it through the [`powerfx`](https://pypi.org/project/powerfx/) bridge (pythonnet), only below Python 3.14. It also implements some Power Fx functions in Python itself, and its samples use a `Concat` of text that Power Fx rejects ([MAF's expressions](#mafs-expressions)).
- **Release hygiene:** the assemblies of Power Fx's 1.8.1 package are stamped 1.99.0-local, and its GitHub releases stop at 1.2.0 (December 2023).

## Measurements

macOS on Apple Silicon, 10 cores, .NET 11; one process, workstation garbage collection, as the test host runs. The benchmarks ran twice, and evaluation twice more on its own. A single thread's time varied by up to 4 times between runs for the same expression and allocation, as the operating system moved it between performance and efficiency cores, so ranges are shown.

**Compiling:** parse, type-check where the engine can, and plan, with the variables' environment already built. The mean µs of 2,000 compilations, after a warm-up; each cell shows run 1, then run 2.

| Case | Celly | Cel.NET | Cel (TELUS) | Power Fx |
|---|--:|--:|--:|--:|
| `claims.fraud-review` | 38.7, 38.5 | 1,028, 1,122 | 8.9, 8.2 | 23.6, 19.7 |
| `approval.credit-note` | 17.1, 18.1 | 958, 1,082 | 6.9, 7.6 | 8.6, 9.1 |
| `filter.rejected-audit` | 14.7, 16.1 | 977, 1,042 | 6.0, 6.5 | 8.4, 8.7 |
| `policy.invoke` | 21.6, 26.1 | 1,089, 1,090 | 14.3, 14.3 | 37.6, 36.8 |
| `approval.social-post` | 17.2, 19.8 | 1,005, 1,106 | 10.8, 11.8 | 38.1, 41.5 |
| `value.writer-input` | 23.6, 24.7 | 1,075, 1,164 | 19.0, 20.9 | 35.1, 38.8 |
| **Mean of the corpus** | **21.9, 23.1** | **1,031, 1,086** | **9.9, 10.4** | **25.8, 26.6** |

TELUS' Cel compiles fastest because it doesn't type-check. Cel.NET builds a checker environment for each expression.

**Evaluating:** each case's first example, already bound. ns per evaluation, the fastest and slowest of four runs of 200,000 evaluations on one thread; and bytes allocated per evaluation, which didn't vary.

| Case | Celly | Cel.NET | Cel (TELUS) | Power Fx | Bytes: Celly, Cel.NET, TELUS, Power Fx |
|---|--:|--:|--:|--:|--:|
| `claims.fraud-review` | 658–995 | 800–990 | 7,869–9,137 | 2,507–2,968 | 352, 352, 13,800, 5,936 |
| `approval.credit-note` | 246–1,063 | 366–1,156 | 5,429–6,520 | 2,562–2,838 | 360, 512, 9,416, 5,664 |
| `filter.rejected-audit` | 309–1,081 | 429–502 | 7,603–9,302 | 3,523–3,908 | 416, 488, 13,376, 8,392 |
| `policy.invoke` | 845–877 | 1,153–1,246 | 7,892–9,096 | 8,146–9,238 | 776, 1,120, 13,992, 19,728 |
| `approval.social-post` | 167–252 | 250–276 | 5,065–6,097 | 2,510–2,686 | 256, 432, 8,288, 5,688 |
| `value.writer-input` | 1,498–1,571 | 2,562–2,675 | 17,783–19,433 | 6,511–7,467 | 2,024, 3,712, 29,552, 15,608 |

**Binding:** converting an example's JSON into the engine's values by the schemas took 0.4 to 1.6 µs for the CEL engines and 3.0 to 5.3 µs for Power Fx, which reads a `JsonElement`.

**Throughput:** `policy.invoke`, an `exists()` over the caller's groups, evaluated for 2 seconds; each thread binds its variables once.

| Engine | 1 thread, evaluations/s | 10 threads, evaluations/s | Scaling |
|---|--:|--:|--:|
| Celly | 2,206,000, 2,118,000 | 6,706,000, 6,546,500 | 3.0×, 3.1× |
| Cel.NET | 1,314,000, 1,222,000 | 1,567,500, 1,428,000 | 1.2×, 1.2× |
| Cel (TELUS) | 116,500, 114,500 | 203,000, 211,000 | 1.7×, 1.8× |
| Power Fx | 109,000, 110,500 | 209,000, 237,000 | 1.9×, 2.1× |

Celly allocates about 5 GB/s at that rate, so workstation garbage collection limits its scaling; silos run server garbage collection. Cel.NET barely scales.

## How the comparison works

### Variables are typed by their JSON Schemas

Oagents' payloads have JSON Schemas (ADR-0005), so an expression's variables are declared with them.

- **Celly:**
  - An object schema becomes a struct type whose fields the checker knows: `oagents.steps.audit` has `revision: int`, `approved: bool` and `findings: list(oagents.steps.audit.findings.item)`. That's how Kubernetes types the CEL rules of a custom resource by its OpenAPI schema.
  - At runtime an object is a map. A field that's absent is a `no such key` error, unless the expression asks `has()` first.
  - `integer` is int, `number` is double, even when the JSON says `750`, and `date-time` is a timestamp.
- **Power Fx:** objects become records, lists of objects tables, and lists of scalars single-column tables with a `Value` column. Numbers are decimals.
- **Cel.NET and TELUS' Cel** see objects as `map(string, dyn)`, so they check field names and types only at runtime.

The Oagents CEL environment also declares **cross-type numeric comparisons, equality included.** Without them, Celly's checker rejects `args.amount > 500` and `args.amount == 750`, since `amount` is a double and the literal an int, although CEL evaluates both. Kubernetes and cel-go's `CrossTypeNumericComparisons` declare the ordering operators. Equality is safe to add too: CEL's equality is heterogeneous at runtime, and `750.0 == 750` is true. Arithmetic across types stays an error, as the specification says.

### Mistakes and their messages

`DiagnosticsTests` makes 13 common mistakes against the corpus's variables. `WriteTheTableOfMessages` prints every message.

| Mistake | Celly | Power Fx | Cel.NET, TELUS' Cel |
|---|---|---|---|
| A misspelled field, `steps.audit.aproved` | `1:13: undefined field 'aproved'` | `1:13: Name isn't valid. 'aproved' isn't recognized.` | Accepted; fails at evaluation |
| A field the schema lacks | `1:42: undefined field 'priority'` | `1:41: Name isn't valid. 'priority' isn't recognized.`, and a second error | Accepted; fails at evaluation |
| The other language's equality | `1:11: unexpected character '=' (did you mean '==' ?)` | Three errors, the first `1:12: Unexpected characters…` | Rejected |
| A number compared with text | `found no matching overload for '_<_' applied to '(int, string)'` | `Invalid argument type. Expecting one of the following: Number, Decimal, …` | Accepted; Cel.NET's `approved == 'false'` returns false instead of failing |
| A function from the other language | `undeclared reference to 'CountIf'` | `'exists' is an unknown or unsupported function…` | Cel.NET rejects; TELUS accepts |
| An integer literal added to a `number` field | `found no matching overload for '_+_' applied to '(double, int)'` | Accepted, and correct | Cel.NET fails at evaluation; TELUS adds them, against the specification |
| A number joined to text with `+` | Rejected | Accepted: `+` converts text to a number, and fails at evaluation | Fail at evaluation |

- **Same mistakes caught:** both typed engines reject 10 of the 13 before evaluation, with the line and column of the mistake.
- **Celly's messages** are cel-go's: precise, with a caret under the mistake, and the parser suggests fixes.
- **Power Fx's messages** are friendlier but cascade: a stray `==` gives three errors.
- **Integer literals:** CEL's one real stumbling block is an integer literal in arithmetic with a `number` field. Oagents' validator should add the fix to the message: "write 100.0".

### Semantics

`SemanticsTests` pins where the languages give different answers:

| | CEL | Power Fx |
|---|---|---|
| A missing field | An error, unless `has()` asks first; `&&` and `\|\|` absorb an error when the other side decides | Blank, which counts as 0, false or "": `!event.data.approved` is true when `approved` is missing |
| Text comparisons | Exact | `in`, `StartsWith` and `EndsWith` ignore case; `=` doesn't |
| `7 / 2` for integers | 3 | 3.5 |
| `Coalesce` of "" | `has()` sees the field: "" | Treats "" as blank |
| The length of "Run 🏃" | 5 code points | 6 UTF-16 units |
| Clock, randomness, identifiers | None; time is a variable | `Now()`, `Today()`, `Rand()`, `RandBetween()` and `GUID()` by default |
| Named time zones | `getHours('Europe/Amsterdam')` | None: the host sets one time zone for an evaluation |

For a policy or a filter, which run on data their author never saw, CEL's answers are the safe ones.

### Limits

`LimitsTests` gives each engine expressions that would run too long, allocate too much or crash. One silo evaluates the policies, filters and conditions of every agent it hosts, so each must be bounded.

| Threat | Celly | Power Fx | Cel.NET | TELUS' Cel |
|---|---|---|---|---|
| A comprehension bomb, n³ iterations | Iteration budget: 8 million iterations stopped after 100,000, in 67–132 ms | Governor polls (several per iteration) or a deadline: stopped within 30 and 102 ms | Runs to the end | Runs to the end |
| Cancellation | Checked every 1,024 iteration charges and not sticky: a 50 ms deadline returned after 8.7 s | Observed at once, except in `Sequence` | None | None |
| Memory | No budget | A governor that measures the thread's allocations at each poll stopped a 200-million-character `Concat`, after it was built | None | None |
| `Sequence(100000000)` | – | No bound: 2.5 minutes; a 100 ms deadline was honored after 356 s | – | – |
| `^(a+)+$` on 30 a's and a "!" | 18 ms (linear) | 30 ms | 3 ms | Exponential: 307 ms for 22 a's |
| 10,000 or 100,000 nested `(`, `[`, `!`, `+`, `&&`, `?:` | Rejected (recursion limit 250, depth limit 1,000), or evaluated | Rejected by the 1,000-character default; with a larger limit, a 100,000-term `+` or `&&` chain crashes the process | Rejected or evaluated | Crashes the process at 10,000 parentheses or brackets |
| Static cost estimate | Separates the bomb (6.0×10⁹) from every corpus expression (at most 1.0×10⁶), given size bounds; but `string()` of a number makes text unbounded, and a type bound for `cel.bind` variables makes doubling a string 24 times look cheap (48,102) | None | None | None |

### MAF's expressions

[`maf-expressions.json`](Maf/maf-expressions.json) holds every Power Fx expression of MAF's declarative workflow samples and tests: 285 occurrences, 138 distinct. Two test files aren't valid YAML (`value: =[{id: 3}]`), so they were read line by line. The expressions are simple: names in MAF's scopes (`Local`, `System`, `Env`, `Workflow`, `inputs`), comparisons, `And`, `Or` and `Not`, `IsBlank`, `If`, text functions, a few table functions, and MAF's message functions.

- **137 translate to CEL, and all of them compile** in an environment with MAF's scopes as `dyn` variables and its message functions declared (`userMessage`, `agentMessage`, `messageText`).
- **16 sampled translations give Power Fx's results**, from `Local.TurnCount < 4` to `Concat(ForAll(Local.AvailableAgents, $"- " & name & $": " & description), Value, "\n")`.
- **The translation keeps Power Fx's meaning, and notes where CEL differs:**
  - `IsBlank(System.LastMessage.Id)` becomes a `has()` chain;
  - `Search` and `StartsWith` lower both sides;
  - `Find` counts from 1;
  - `Upper` becomes `upperAscii()`, which changes ASCII letters only (3 expressions);
  - `First` of an empty table is blank in Power Fx and an error in CEL (1).
- **The 138th isn't valid Power Fx.** In [`DeepResearch.yaml`](https://github.com/microsoft/agent-framework/blob/2b97ed50988576827c333270562e11e1485243a1/declarative-agents/workflow-samples/DeepResearch.yaml#L245), `UserMessage(` never closes, and its `{MessageText(Local.TaskFacts)}` is inside a plain string, which Power Fx doesn't interpolate.
- **MAF Python has a dialect.** Six of its samples use `Concat("Nice to meet you, ", Local.userName, "!")`. Power Fx rejects that, because `Concat` takes a table, but MAF's Python implementation accepts it. The translator accepts the dialect and notes it.

### Authoring

How reliably models write each language was measured, not argued.

- **Prompts:** both prompts give the same tasks in the same words, the variables with their types, and one paragraph on how JSON values appear in the language. Power Fx's leaves out the task it can't express.
- **Models:** a subagent on the runtime's default high-capability model and one on its default lightweight model wrote each language. They had no tools: they couldn't see the corpus or test their answers. They named themselves Claude and ChatGPT, without versions.
- **Scoring:** the corpus's examples score the answers, on Celly and on Power Fx. The lightweight model then saw the engine's message for each failure, once.

| Model | Language | Compile | Correct | After one repair |
|---|---|--:|--:|--:|
| High-capability | CEL | 29 of 29 | 28 | 28 |
| High-capability | Power Fx | 28 of 28 | 28 | 28 |
| Lightweight | CEL | 28 of 29 | 28 | 28 |
| Lightweight | Power Fx | 26 of 28 | 26 | 28 |

- **The failures are dialect slips:**
  - **CEL:** `list.max()` comes from Kubernetes' list library, which the prompt's mention of Kubernetes invited. The high-capability model's `math.greatest(steps.drafts.map(d, d.revision))` is valid CEL that fails on Celly's bug.
  - **Power Fx:** `principal.groups.Value`, a column projection that Power Fx V1 deprecates.
- **Repairs:** Power Fx's message, "Please use the 'ShowColumns' function instead", led to a fix. Celly's, "undeclared reference to 'max'", led to an invented `reduce()`.
- **Style:**
  - **CEL:** the models guarded fields with `has()`.
  - **Power Fx:** the high-capability model avoided Power Fx's case-insensitive `in` and `StartsWith`, writing `CountIf(…, Value = tool.name)` and `Left(…) = …` instead.
- **Independence:** only 5 and 7 of the 29 CEL answers, and 13 and 18 of the 28 Power Fx answers, equal the reference answers ignoring quotes and spaces, mostly the simplest ones.
- **Caveats:**
  - **Small sample:** this is one run per model, of 29 tasks.
  - **Examples aren't everything:** the examples don't catch every slip. The lightweight model's `DateDiff(input.requestedAt, now, TimeUnit.Hours) > 48` passes them, but is false at 48½ hours, because `DateDiff` truncates.

## Problems found, and how they're handled

| Problem | Where | Handling |
|---|---|---|
| `math.greatest()` and `math.least()` of a list that isn't a literal fail at runtime | Celly | [Upstream](UPSTREAM.md#celly-1-mathgreatest-and-mathleast-of-a-list-that-isnt-a-literal-fail-at-runtime); the corpus test records it |
| Cancellation is observed every 1,024 charges and doesn't stop the enclosing comprehensions | Celly | [Upstream](UPSTREAM.md#celly-2-cancellation-is-observed-late-and-doesnt-stop-the-evaluation); Oagents relies on the iteration budget, which is exact |
| `string()` of a number has no size bound in the cost estimate | Celly | [Upstream](UPSTREAM.md#celly-3-the-cost-estimate-gives-string-of-a-number-no-size-bound) |
| The cost estimate asks the host for the sizes of bound and iteration variables by name | Celly | [Upstream](UPSTREAM.md#celly-4-the-cost-estimate-asks-the-host-for-the-sizes-of-bound-and-iteration-variables); until then, Oagents derives them from the AST (P4-03) |
| Celly's checker rejects comparisons across int and double unless they're declared | Celly, as cel-go | The Oagents environment declares them, equality included |
| A long chain of binary operators overflows the stack when the length limit is raised | Power Fx | [Upstream](UPSTREAM.md#power-fx-1-a-long-chain-of-binary-operators-overflows-the-stack) |
| `Sequence(n)` has no bound and ignores deadlines and budgets while it runs | Power Fx | [Upstream](UPSTREAM.md#power-fx-2-sequence-has-no-bound-and-ignores-deadlines-and-budgets) |
| The memory governor is consulted only by `Substitute` | Power Fx | [Upstream](UPSTREAM.md#power-fx-3-the-governor-is-asked-before-allocating-only-in-substitute); the spike measures allocations at each poll, as Power Fx's own tests do |
| The 1.8.1 package's assemblies are stamped 1.99.0-local | Power Fx | [Upstream](UPSTREAM.md#power-fx-4-the-181-packages-assemblies-are-stamped-1990-local) |
| A sample's expression doesn't parse; Python samples use a `Concat` that Power Fx rejects | MAF | [Upstream](UPSTREAM.md#maf-1-deepresearchyaml-has-an-expression-that-doesnt-parse) (two issues) |
| An unformatted message, and parse errors printed to the console | Cel.NET | [Upstream](UPSTREAM.md#celnet-1-a-message-shows-its-format-string) (two issues) |
| Stack overflows on nesting, a backtracking regular expression engine, `int + double` accepted, no type checker | TELUS' Cel | Not used; noted here |
| On macOS, `corpus/` and `Corpus/` are one folder, but on Linux they're two | The spike | One folder per concern, with code and data together |

## Recommendations

- **ADR-0006:** CEL for every expression, on Celly behind an Oagents interface. ADR-0012 follows: policies use the same language and engine.
- **P1-10 (policy hooks):**
  - Build the expression engine as part of the policy hooks, because policies need it first: an `IExpressionEvaluator` with compile, bind and evaluate, over Celly.
  - Start from [`CellyEngine`](Engines/CellyEngine.cs): variables typed by their JSON Schemas; cross-type numeric comparisons, equality included; the strings, math, optionals, bindings and two-variable comprehension libraries; and an iteration budget on every evaluation, with a deadline as a backstop.
  - Add Kubernetes' list functions (`max`, `min`, `sum`, `indexOf` and the like): models reach for them.
  - Pin Celly, run cel-spec's conformance suite and this corpus in CI, and keep Cel.NET passing the corpus as the fallback.
- **P3-02 and P4-05 (workflows):**
  - **Conditions:** `when`, `switch` and loop conditions are CEL booleans.
  - **Mappings:** a mapping's value is a CEL expression.
  - **Time:** `now` is a variable that the run records, so a replayed condition gives the same answer.
- **P4-01 (schemas):** a schema's lists and texts need `maxItems` and `maxLength`, or a payload limit stands in for them, so that cost estimates are bounded. Kubernetes asks the same of CRDs with CEL rules.
- **P4-03 (validation and admission):**
  - **Compile at registration:** compile every expression against its variables' schemas, and reject an estimated cost above a budget. Derive the sizes of bound and iteration variables from the AST until Celly does.
  - **Hints:** add a fix to the messages for the mistakes this spike found. `+ 100` with a double: write `100.0`. `=`: `==`. `and`, `or`, `not`: `&&`, `||`, `!`. `max()`: `math.greatest()`. Power Fx functions: their CEL equivalents.
- **P4-07 (MCP server):** the skill bundle should state the environment, as the prompts here do, and can build on Google's [CEL skills](https://github.com/cel-expr/skills). `validate_definition` returns the hints above.
- **P4-08 (MAF import):** start from [`PowerFxToCel`](Maf/PowerFxToCel.cs). Translate at import, reject what can't be translated with the construct named, and report the notes: case, blanks, `upperAscii()`, `First` of an empty table. MAF's message functions become Oagents functions, and MAF Python's `Concat` dialect is accepted.
- **PM-04 and PM-05 (the marketing sample):** the campaign workflow's conditions and approvals are this corpus's `campaign.*`, `approval.*` and `review.*` cases, with their examples as tests.
- **P0-10:** file the [twelve issues](UPSTREAM.md).

## Running it

```bash
dotnet test --project spikes/S6-Expressions/Spikes.Expressions.csproj -c Release
```

- The probe is built with the tests; `LimitsTests` runs it with the same `dotnet`.
- `OAGENTS_S6_BENCH=1` runs the benchmarks, and `OAGENTS_S6_OUT=<file>` appends their tables, and the table of messages, to a file.
- `OAGENTS_S6_WRITE_PROMPTS=1` rewrites the prompts from the corpus. `OAGENTS_S6_WRITE_SCORES=1` rewrites the scores of the answer files.
- To add a model's answers: give it a prompt, without tools, and save its JSON in `Authoring/answers/` with a `language`, an `agent`, a `model` and a `score`. Running the tests with `OAGENTS_S6_WRITE_SCORES=1` scores it.
