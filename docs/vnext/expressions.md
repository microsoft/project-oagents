# Expressions in CEL

> **Status:** v0.2 · **Date:** 2026-12-08 · the expression engine that Oagents' conditions, approval rules, policies, filters and mappings are written for: CEL, evaluated by Celly behind `IExpressionEvaluator`, with variables typed by their JSON Schemas, each evaluation's comprehensions bounded by an iteration budget and a deadline, and the engine checked in CI against cel-spec's conformance suite and spike S6's corpus (P1-10, part 1); v0.2 adds which variables, and which of their fields, an expression reads, which policies bind alone (P1-10, part 2)
> **Companions:** [ADR-0006](adr/0006-expression-language.md) (CEL for every expression) · [ADR-0012](adr/0012-cel-policies.md) (CEL policies) · [spike S6](../../spikes/S6-Expressions/FINDINGS.md) (the comparison behind them) · [`02-design-plan.md`](02-design-plan.md) §3.1 (packages), §4.8 (interceptors and policy hooks) · [`event-types.md`](event-types.md) (the schemas that type variables) · [`policies.md`](policies.md) (the policies written in it) · [`03-implementation-plan.md`](03-implementation-plan.md) (P1-10)

Oagents evaluates expressions in five places: workflow conditions, the approval rules of agents' tools, `AgentPolicy` rules, content filters on subscriptions, and the mappings that pass values between workflow steps. All of them are [CEL](https://github.com/cel-expr/cel-spec), the language of Kubernetes' admission policies and agentgateway's authorization ([ADR-0006](adr/0006-expression-language.md)). `Oagents.Expressions` compiles and evaluates them: on [Celly](https://github.com/bsidio/celly), the .NET CEL engine that spike S6 chose, behind an interface of Oagents' own, so that the engine can change without the expressions changing.

## Evaluating an expression

```csharp
IExpressionEvaluator evaluator = new CelExpressionEvaluator();

// The variables, each with its JSON Schema: here an event type's, from the event-type registry.
eventTypes.TryGet("com.contoso.claims.filed.v1", out var claimFiled);
var variables = new ExpressionVariables([KeyValuePair.Create("claim", claimFiled!.Schema)]);

// Compiled once, as the rule is registered: a mistake is an error with its position, before anything is evaluated.
var review = evaluator.Compile("claim.amount > 500 && claim.lines.exists(l, l.category == 'medical')", variables);
if (!review.Succeeded)
{
    throw new InvalidOperationException(string.Join("; ", review.Errors)); // such as 1:6: undefined field 'amout'
}

// Evaluated for each event, here `filed`: its data bound once, for every rule over the same variables.
using var data = JsonDocument.Parse(filed.Data!.Value);
var bound = evaluator.Bind(variables, new Dictionary<string, JsonElement> { ["claim"] = data.RootElement });
if (evaluator.Evaluate(review, bound).IsTrue)
{
    // …
}
```

- **Compile once, evaluate often.** `Compile` parses the expression, type-checks it against the variables' schemas and plans its evaluation; spike S6 measured that at about 20 µs for Celly, and an evaluation at 0.2 to 1.6 µs. A compiled expression, its variables and a binding don't change, so any thread can evaluate them.
- **Mistakes before evaluation.** A misspelled field, a number compared with text, an undeclared function, or the syntax of another language, such as `and` or `=`, are `Errors` of the compiled expression, each with its line and column (`1:6: undefined field 'amout'`). `Compile` doesn't throw for a bad expression. `ResultType` is the type that the checker deduced: a condition or a rule is a `bool`.
- **Variables are declared once.** `ExpressionVariables` builds the environment that compiles expressions against them, which every expression compiled against the same instance shares: build it once for a set of rules, not for each.
- **Values are bound once.** `Bind` converts the variables' JSON by their schemas, for any expression compiled against the same variables, so a set of rules can share one binding. It copies what it needs, so the JSON's document can be disposed of. A variable without a value fails an expression that reads it.
- **Bind only what's read.** `References` are the variables that a compiled expression reads, and `SelectedFields` the fields of each that it selects: `tenantid` for `has(event.tenantid)`, `address` for `claim.address.city`, and none, null, for a variable that it reads whole, as by comparing it, indexing it or passing it to a function. So a host can bind a payload with only the properties that its expressions read, rather than whole, as [policies](policies.md#what-a-rule-reads) do. Binding checks less of it then: the properties left out aren't checked against their schemas. To keep the checks that stop an expression and a .NET handler from reading different values, keep every occurrence of each property read, and the properties whose names differ from one only in case, which `Bind` refuses.
- **Evaluating doesn't throw** for the expression's errors, which are failed results: so a rule on data that it didn't expect fails, closed, instead of passing ([results](#results)).

## Variables and their schemas

Variables are typed by their JSON Schemas (2020-12), the schemas of Oagents' payloads ([ADR-0005](adr/0005-json-schema-first.md)): an event type's, a response's or a piece of state's, as the event-type registry generates them ([event types](event-types.md)), or any other. They type the variables as Kubernetes types the CEL rules of a custom resource by its OpenAPI schema:

| Schema | CEL type | So |
|---|---|---|
| An object with `properties` | A struct type, named by its path: `oagents.claim.address` | A field that the object doesn't declare is an error as the expression compiles. One that it declares but a value lacks is an error as it's evaluated, unless the expression asks `has()` first, so a rule fails closed: `has(claim.address) && claim.address.country == 'NO'`. A property whose name isn't an identifier is selected with backticks: ``claim.`first-name` ``. |
| An object without `properties` | A map from strings to its `additionalProperties`' type, or to `dyn` | `claim.labels['team']`, `claim.labels.team`, `'team' in claim.labels` |
| An array | A list of its `items`' type | `claim.lines.all(l, l.amount > 0.0)` |
| `string` | string; with `format: date-time`, a timestamp | `claim.filedAt + duration('48h') < now`, where `now` is a variable |
| `integer` | int, even for a value written `750.0` | `claim.count + 1` |
| `number` | double, even for a value written `750` | `claim.amount + 100.0`; `claim.amount + 100` doesn't compile, as CEL doesn't add a double and an int |
| `boolean` | bool | |
| A number that may be written as a string, as System.Text.Json writes a contract's that reads numbers from strings (`JsonSerializerDefaults.Web`): `"type": ["string", "integer"]`, or `"number"`, with the `pattern` that it writes, and NaN and the infinities in `anyOf` beside it where the contract reads them | int or double | `"42"` binds as 42, as the contract reads it. A string-or-number union with another pattern is `dyn` |
| An `enum` of strings, as System.Text.Json writes an enum's names (`JsonStringEnumConverter`) | string | A value must be one of the names, exactly |
| A schema that takes null too: `"type": ["string", "null"]` | `dyn` | The expression can compare it with null; its fields and operations are checked as it's evaluated. |
| A schema without one type: several types, `anyOf`, `oneOf`, none | `dyn` | As above |
| `$ref` within the schema, such as `#` or `#/$defs/node` | Its target's type, so a schema can refer to itself | `node.children.all(c, c.name != '')`; a reference to another document is `dyn` |

Binding converts values by the same schemas. A value with a part that doesn't match its schema, such as text where the schema has a number, is an error, which says where the part is: `claim.lines[1].amount is a string, where its schema has a number`. Every expression that reads the variable fails with it, so a rule that compares the value whole, such as `claim.approver != claim.requester`, fails too, rather than passing on a part that it couldn't compare. So does a value that a .NET handler would read otherwise than the expression: an object with a property twice, or with one whose name differs from a declared one only in case, which a contract that ignores case, as `JsonSerializerDefaults.Web` does, reads as that one; an enum's value that isn't one of its names exactly, such as `SUSPENDED` or `1` for `Suspended`, which `JsonStringEnumConverter` reads as it; a string that isn't a number where the schema has one; and text that isn't valid UTF-16. A schema can't say everything that its contract reads, though: System.Text.Json writes a `[Flags]` enum's as a plain string, while its contract reads the names in any case, and combined (`Read, Write`), which a rule on one has to allow for. A property that's null where its schema doesn't take null counts as absent, as a missing one does: `has()` says false. A value of `dyn`, without a schema, is read as CEL reads JSON: an object is a map, and a number an int when it has no fraction or exponent and an int holds it, or else a double.

## The environment

The Oagents CEL environment is cel-spec's language and standard functions, and:

- **Libraries:** strings (`lowerAscii()`, `split()`, `join()`, `format()`, …), math (`math.abs()`, `math.round()`, `math.greatest()`, …), optionals (`claim.?address.city.orValue('')`, `optional.of()`), bindings (`cel.bind(total, claim.lines.map(l, l.amount).sum(), total > 500.0)`) and two-variable comprehensions (`labels.all(k, v, v != '')`, `transformList()`, `transformMap()`), as cel-go has them.
- **Kubernetes' list functions,** which models reach for (spike S6), as Kubernetes declares and evaluates them:

  | Function | Gives |
  |---|---|
  | `list.isSorted()` | Whether the items are in order: ints, uints, doubles, bools, durations, timestamps, strings or bytes |
  | `list.sum()` | The items' sum: ints, uints, doubles or durations. Of an empty list, the zero of the type that the checker gave the list: `0.0` for `claim.lines.map(l, l.amount)` |
  | `list.min()`, `list.max()` | The least or greatest item; of an empty list, an error |
  | `list.indexOf(item)`, `list.lastIndexOf(item)` | The first or last position of the item, by CEL's equality, or -1. On a string they're the strings library's |

- **Comparisons across int, uint and double,** equality included: `claim.amount > 500` and `claim.amount == 750` compile when `amount` is a `number`. Cel-go and Kubernetes declare the ordering operators alone; CEL evaluates all of them, since its equality is heterogeneous. Arithmetic across the types stays an error, as the specification says: `claim.amount + 100` needs `100.0`.
- **`math.greatest()` and `math.least()` of a list,** such as `math.greatest(steps.drafts.map(d, d.revision))`, as cel-go has them: Celly's macros take a list literal or several arguments, and the Oagents environment, a variable too ([upstream](#upstream)).
- **No clock, randomness or identifiers,** as CEL has none: an expression gives the same answer for the same values, as a durable workflow needs when it replays its conditions. Time comes in a variable, such as `now`.

The encoders library (base64), the network library (`ip()`, `cidr()`), the protos library and `cel.block` aren't in the environment.

## Results

`Evaluate` gives an `ExpressionResult`, whose `Outcome` says whether the expression has a value:

| Outcome | When |
|---|---|
| `Value` | The expression has a value: `IsTrue` says whether it's the boolean true, and `ToJson()` gives it as JSON. |
| `Error` | The expression failed: it read a field that a value lacks, or a variable whose value doesn't match its schema, divided by zero, or called a function with arguments it doesn't take. `Error` says what, in the engine's words, such as `no such key: address`. CEL's `&&` and `\|\|` absorb an error when their other side decides: `true \|\| claim.address.city == 'Oslo'` is true. |
| `IterationBudgetExceeded` | The evaluation ran more iterations than its budget ([limits](#limits)). |
| `DeadlineExceeded` | The evaluation ran past its deadline. |

`IsTrue` is what a condition or a rule needs to pass. A failed evaluation isn't true, nor is a value of another type, so a rule fails closed: on an error, a policy denies.

`ToJson()` gives the value as JSON, as protobuf's JSON mapping writes CEL's types that JSON lacks: bytes in base64, a timestamp in RFC 3339, a duration in seconds (`1.5s`), a double that JSON can't hold as `NaN`, `Infinity` or `-Infinity`; and a map's keys as strings, an optional as its value or null, and a type as its name.

## Limits

One silo evaluates the policies, filters and conditions of every agent that it hosts, so evaluations are bounded, by `ExpressionLimits`, where they can loop:

- **An iteration budget,** `MaxIterations`, 100,000 by default: the iterations of all of the expression's comprehensions together (`all`, `exists`, `exists_one`, `map`, `filter` and the two-variable ones). Celly counts them exactly, so an expression that would run more, such as spike S6's comprehension bomb of 8 million iterations, fails with `IterationBudgetExceeded` after 100,000, in about 0.1 s.
- **A deadline,** `Timeout`, a second by default: a backstop, for iterations that each take long. The evaluation checks it as it reads its variables, on every 64th read, and once it has passed, every read is an error, which ends the evaluation's comprehensions one after the other: in `LimitsTests`, a bomb of 27 million iterations with a deadline of 50 ms stops within tens of milliseconds of it. Celly's own cancellation is checked on every 1,024th iteration, and ends only the innermost comprehension ([upstream](#upstream)), so the evaluator doesn't use it. An expression that runs on without reading its variables, such as one that only builds a string, runs to the end of its iteration budget.
- **No limits for an expression without a comprehension,** which has no iterations to count, and reads its variables only where it names them: its evaluation costs nothing for them.

Neither limit bounds one function's call, such as `replace()` of a long text, which can build a far longer one. Estimating an expression's cost before it runs, from its schemas' size bounds, and rejecting it as it's registered, follows with validation (P4-03).

## Conformance

Celly is pinned (1.2.1), and CI checks it, in the Oagents environment, against:

- **cel-spec's conformance suite,** at the commit that Celly reports conforming to (`CellyInfo.SpecCommit`, [`59505c1`](https://github.com/cel-expr/cel-spec/tree/59505c14f3187e6eb9684fbd3d07146f614c6148)), which a test checks. [`tests/Oagents.Expressions.Tests/Conformance`](../../tests/Oagents.Expressions.Tests/Conformance) vendors its 30 test files with [`vendor.sh`](../../tests/Oagents.Expressions.Tests/Conformance/vendor.sh), and runs each of its 2,456 tests in the environment that the evaluator builds, with the suite's protobuf messages for types instead of schemas. All 2,328 tests of the files for what the environment has pass; the 128 of the encoders, network, protos and `cel.block` files are skipped. Two use the time zone `US/Central`, a link that some Linux distributions keep in a package of its own, as Ubuntu does in `tzdata-legacy`: a host whose time zone database doesn't have it skips them. A test that the environment answered otherwise on purpose would be listed as a deviation, with why; none is. The list ratchets: a deviation that passes fails the test, so a change of Celly or of the environment that changes an answer shows.
- **Spike S6's corpus,** [`cases.yaml`](../../spikes/S6-Expressions/Corpus/cases.yaml): the 29 tasks from the marketing sample, the design plan's claims workflow and invoice agent, `AgentPolicy` rules and CloudEvents filters, whose CEL answers pass their 77 examples, `value.latest-revision` included, which Celly alone fails.

Cel.NET is the fallback ([ADR-0006](adr/0006-expression-language.md)): spike S6's `CorpusTests`, which run in CI too, keep checking that it passes the corpus.

To update Celly, pin the new version, and if its `CellyInfo.SpecCommit` changed, run `vendor.sh` with it: the suite's new tests then run, and any that the environment answers otherwise show.

## Upstream

Spike S6 found four issues in Celly ([UPSTREAM.md](../../spikes/S6-Expressions/UPSTREAM.md)), which P0-10 files, and P1-10 a fifth:

1. `math.greatest()` and `math.least()` of a list that isn't a literal fail as they're evaluated: the Oagents environment has the math library with cel-go's macros, which pass one argument as it is, and the functions take a number as well as a list, as cel-go's do.
2. Cancellation is checked on every 1,024th iteration, and doesn't stop the enclosing comprehensions: the evaluator checks its deadline itself, as it reads variables.
3. The cost estimate gives `string()` of a number no size bound, and
4. asks the host for the sizes of bound and iteration variables: both matter for cost estimates at registration (P4-03).
5. `AstTools.ReferencedVariables` misses a variable read with a leading dot where a comprehension or a binding gives its name a value of its own, as in `data.items.all(data, data.amount <= .data.cap)`, though the checker and the interpreter read the variable there, as CEL says: so `References` and `SelectedFields` resolve names themselves.

The Oagents environment drops its corrections as Celly fixes them, which the conformance suite and the corpus check.

## What's next

- **Validation at registration** (P4-03): cost estimates from schemas' size bounds, and hints for common mistakes, such as `100.0` for an int in double arithmetic, `==` for `=`, and `math.greatest(a, b)` for `max(a, b)`.
- **Workflow conditions and mappings** (P3-02, P4-05), and MAF's Power Fx translated to CEL as definitions are imported (P4-08).
