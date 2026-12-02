# Spike S5: declarative agents from YAML, in a registry of immutable versions, with sessions pinned to theirs

- **Item:** P0-07 (#133). **Informs:** design plan §4.1 (Identity), §7 (Declarative), §8 (Cross-language), §10 (Observability) and §16 (Risks); ADR-0007; P1-01, P1-02, P4-01 to P4-04, P4-06 to P4-08, P5-08, PM-05 and P0-10.
- **Built on:** Orleans `10.0.0-nightly.20261130.2` and `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`); YamlDotNet 18.1.0; JsonSchema.Net 9.7.0; System.Text.Json's `JsonSchemaExporter` (.NET 11); `Microsoft.Extensions.AI.Abstractions` 11.0.1.
- **Verdict:**
  - **Agents can be registered without a redeploy.** The silos start knowing no agent type. A YAML definition registered while they run is validated, stored as an immutable version, and run by one generic grain whose key is `{type}/{key}`, such as `translator/campaign-1`.
  - **Sessions stay on their version.**
    - A session pins a copy of the version it starts on, in the same journal write as its first turn.
    - After v2 is registered, the session keeps running v1 through a deactivation and a crash of its silo, while new sessions run v2.
    - A rollback gives new sessions v1 again and leaves running sessions alone.
    - Both acceptance criteria pass.
  - **A pinned session never asks the registry again.** Only a new session looks up the active version, once. A reactivated session recovers its definition from its own journal, so the registry can be down, or have moved on, without affecting it. Pinning costs about 1 KB of journal per session, once.
  - **The registry isn't a hot spot.** One definition's registry grain served about 200,000 lookups/s from inside the cluster. New sessions can therefore read the rollout directly, with no cache, so a rollout or rollback reaches the next new session at once. `[ReadOnly]` lookups were no faster than exclusive ones, because a lookup awaits nothing.
  - **Versions are content-addressed.**
    - A version's digest is the SHA-256 of its canonical JSON (RFC 8785). Registering the same content again adds no version, however it's formatted, and even when an operator and the API race.
    - A semantic-version label names at most one content.
    - A canary gives a fixed share of session keys the new version, and migrating a session moves it to the active version with its history.
  - **Definitions are checked against a JSON Schema generated from the C# model, and errors say how to fix them:** `translator.yaml:6:32: metadata.labels["app.kubernetes.io/version"]: expected a string, but found a number; unquoted, YAML reads 1.10 as a number, so quote it: "1.10".` Validation takes about 0.2 ms.
  - **YAML needs rules of its own.**
    - Plain scalars are typed by YAML 1.2's core schema, which YAML 1.1 parsers don't follow: `no` is a string here, and `false` to PyYAML's `safe_load`, which MAF's Python declarative package uses.
    - Anchors, aliases, merge keys, tags other than YAML's own, duplicate keys and a second document are rejected, and size and depth are bounded: definitions come from coding agents too.
  - **Every declarative agent shares one grain type**, because Orleans maps grain types to classes when silos start. Orleans' metrics, labeled by grain type, can't tell declarative agent types apart, so Oagents' own metrics carry the agent type and the revision.
  - **Two upstream issues** are [drafted](UPSTREAM.md), both about Orleans' JSON journal: it can't activate grains without Durable Jobs unless the application covers Orleans' own types, and it escapes all non-ASCII text whatever encoder is configured.

## What was built

| Folder | Contents |
|---|---|
| [`Definitions/`](Definitions/) | The `Agent` kind of `oagents.io/v1alpha1`, reduced to what the spike needs:<br>• [`AgentResource`](Definitions/AgentResource.cs): the C# model. Its metadata has the shape of Kubernetes' `ObjectMeta`, so a custom resource and an API registration look the same;<br>• [`DefinitionSchemas`](Definitions/DefinitionSchemas.cs): the JSON Schema, generated from the model;<br>• [`YamlDefinitionReader`](Definitions/YamlDefinitionReader.cs): YAML to JSON with each node's position, by YAML 1.2's core schema, refusing what definitions don't need;<br>• [`DefinitionValidator`](Definitions/DefinitionValidator.cs): YAML, then the schema, then references to the tools and models that the runtime provides, with errors at a line and column;<br>• [`JsonCanonicalizer`](Definitions/JsonCanonicalizer.cs): RFC 8785, for digests;<br>• [`RuntimeCatalog`](Definitions/RuntimeCatalog.cs): the tools and models a definition may name |
| [`Registry/`](Registry/) | • [`DefinitionRegistryGrain`](Registry/DefinitionRegistryGrain.cs): one journaled grain per definition, keyed `agent/{name}`, with its versions and its rollout: register, activate (and roll back), canary, and look up the version for a session key;<br>• `DefinitionsGrain`: the registration API that a gateway, a CLI, an MCP server or the operator would call |
| [`Agents/`](Agents/) | • [`DeclarativeAgentGrain`](Agents/DeclarativeAgentGrain.cs): runs any agent type; pins its version with its first turn; migrates on request;<br>• [`AgentFactory`](Agents/AgentFactory.cs): builds an agent from a definition once per digest on each silo;<br>• [`AgentKey`](Agents/Contracts.cs): the `{type}/{key}` grain key |
| [`Hosting/`](Hosting/) | Two or three in-process silos that share one journal store; a scripted model whose replies show the instructions, model, temperature and tools it was given; metrics by agent type and revision |
| [`examples/`](examples/) | Versions 1 and 2 of the marketing sample's translator, the agent that PM-05 adds while the sample runs |
| [`schemas/`](schemas/) | The published schema, which a test keeps equal to the generated one |
| [`Tests/`](Tests/) | 53 behavior tests and 4 opt-in benchmarks |

## Results

| Acceptance criterion | Result | Evidence |
|---|---|---|
| Register v1, start a session, register v2: the old session stays on v1, a new session runs v2 | ✅ | `ASessionKeepsItsVersionWhenANewOneIsRegisteredAndNewSessionsGetTheNewOne`: the replies show v1's instructions, temperature and tool, then v2's. `PinsAndTheRegistrySurviveDeactivationAndSiloCrashes`: the session stays on v1 after a deactivation, and after the crash of its silo and of the registry's; neither time does it ask the registry |
| Rollback to v1 works | ✅ | `RollingBackGivesNewSessionsTheEarlierVersionAndLeavesRunningSessionsAlone`: after the rollback, a new session runs v1, and the sessions on v1 and v2 keep theirs. Registering v2's content again rolls forward to revision 2 without adding a version |
| *Scope:* a minimal `Agent` YAML run by a generic grain, with the agent type and key in the grain key | ✅ | Two agent types run on one grain type (`EveryAgentTypeRunsOnOneGrainTypeAndMetricsTellThemApart`) |
| *Scope:* a registry of immutable versions; running sessions pinned; new sessions get the active version | ✅ | The tests above, and idempotent and concurrent registration, version labels, canaries and migration |

## Measurements

Two in-process silos with an in-memory journal, and a scripted model that answers at once; macOS on Apple Silicon, 10 cores, .NET 11. The benchmarks ran twice; each cell shows run 1, then run 2.

**Validating a definition:** translator v2, 584 bytes of YAML and 476 bytes of canonical JSON; the mean of 5,000 runs on one thread. Each stage was measured on its own, then the whole pipeline; on their own, the stages add up to more than the whole.

| Stage | Mean µs |
|---|--:|
| Read the YAML | 112.2, 112.1 |
| Evaluate the JSON Schema | 105.0, 112.9 |
| Deserialize | 10.4, 11.5 |
| Canonicalize and digest | 36.7, 40.5 |
| **All, with the reference checks** | **212.9, 212.0** |

**Registering a definition:** 500 registrations one after another through the registration API. The API validates, then the definition's registry validates again and journals.

| Registration | p50 ms | p95 ms | p99 ms | max ms |
|---|--:|--:|--:|--:|
| New content | 0.26, 0.29 | 0.40, 0.44 | 2.73, 1.89 | 8.69, 5.22 |
| Content already registered | 0.26, 0.29 | 0.29, 0.33 | 0.91, 0.96 | 1.06, 1.06 |

**Sessions of one agent type:** 2,000 sessions of translator v2, 64 turns in flight.

| Turn | Turns/s | p50 ms | p99 ms | Registry lookups | Journal appends per turn | Journal bytes per turn |
|---|--:|--:|--:|--:|--:|--:|
| First: activate, look up the version, pin it, run the turn | 12,040, 12,274 | 3.27, 3.00 | 16.16, 16.57 | 2,000 | 1.00 | 1,288 |
| Second, on the active session | 42,096, 42,047 | 0.22, 0.22 | 4.00, 4.94 | 0 | 1.00 | 281 |
| Third, after a deactivation: recover from the journal | 15,671, 14,888 | 2.28, 2.21 | 13.22, 16.57 | 0 | | |

- **Activation costs more than the lookup.** A reactivated session, which recovers from its journal and asks the registry nothing, took 2.2–2.3 ms at p50; a first turn, which also looks up and pins its version, took 3.0–3.3 ms.
- **A pin is about 1 KB, once.** The first turn journals 1,288 bytes, against 281 for later turns, and the pinned value accounts for 940 bytes of the difference. The pinned definition is 476 bytes of canonical JSON, but it's journaled as a JSON string, so its quotes are escaped, and so are its apostrophes (upstream issue 2).

**Lookups in one registry:** 8 stateless worker grains in the cluster each made 25,000 lookups of one agent type, 32 at a time. Each mode ran twice in each run, alternating.

| Lookup | Lookups/s | p50 ms | p99 ms |
|---|--:|--:|--:|
| `[ReadOnly]`: lookups interleave | 187,347–196,462 | 1.05–1.20 | 2.86–3.30 |
| Exclusive: one lookup at a time | 208,664–290,198 | 0.53–0.98 | 2.45–3.04 |

A lookup returns a version from memory without awaiting anything, so interleaving can't overlap any waiting, and tracking it costs a little.

## How it works

- **The format.** `apiVersion: oagents.io/v1alpha1`, `kind: Agent`, `metadata: {name, labels}`, and a `spec` with a description, instructions, a model (`ref` and options) and tools (`function: {ref}`).
  - A definition names tools and models that the runtime provides, and never loads code.
  - The agent type is the name, a DNS subdomain of at most 63 characters, so it can name a custom resource and fit a label value.
  - A semantic version goes in the label `app.kubernetes.io/version`: Kubernetes recommends that label, and drops any field of a custom resource's metadata that `ObjectMeta` doesn't define.
- **Validation** runs in three steps, and the registry repeats them, as defense in depth.
  1. YAML is read into JSON, recording where each node starts.
  2. The JSON is evaluated against the published schema.
  3. References are checked against the runtime's catalog, with a suggestion when one is a typo away.

  Each error names its line, column and property, and most say what to write instead. The same errors would serve the CLI and the MCP server's `validate_definition`.
- **The schema** is generated from the C# records by `JsonSchemaExporter`. It derives types, required properties, nullability and closed objects (`additionalProperties: false`) from the serializer's contract. A short transform adds what it leaves out: descriptions, patterns, ranges, lengths and constants, from the usual attributes.
- **Content identity.**
  - A valid definition is serialized from the model, canonicalized by RFC 8785 and digested with SHA-256. A CLI or a tool in another language can therefore compute the same digest.
  - Comments, key order, quoting and flow or block style don't change the digest, nor does writing `0.2` as `0.20`. Whitespace inside text does, and should: `|-` drops the instructions' final newline.
- **The registry** is one grain per definition, keyed `agent/{name}`, which journals an append-only list of versions and a rollout.
  - Registering content that's already stored returns its revision; if asked to activate, it points the rollout at it again.
  - A label already used by other content is rejected.
  - A rollback points the rollout at an earlier revision. A canary gives a revision to the session keys whose bucket, the first 4 bytes of their SHA-256 modulo 100, is below the percentage, the same on every silo.
- **The agent grain** reads its type and key from its grain key.
  - A session's first turn looks up its version, calls the model, then stages the pin and the turn, which commit in one journal write. A first turn that fails pins nothing, so a session starts on the version that's active when its first turn succeeds.
  - Later turns, and later activations, use the pinned copy.
  - Each silo builds the agent once per digest: instructions, chat options and the catalog's tools.
  - Migrating looks up the version for the session's key again, and pins it.

## Problems found, and how they're handled

| # | Problem | Handling | Status |
|---|---|---|---|
| 1 | With the JSON journal and no Durable Jobs, no grain can activate: the state manager journals its own state directory (`string` → `uint`) and retirement tracker (`string` → `DateTime`), whose metadata only Durable Jobs registers | The spike's JSON context adds `string`, `uint` and `DateTime` | **Worked around;** upstream issue 1 |
| 2 | The JSON journal escapes every non-ASCII character as `\uXXXX`, whatever encoder its options set: a multilingual post took 169 bytes instead of 118, and a pinned definition 940 bytes for 476 | None yet; text in other languages takes up to 3 times its UTF-8 size | **Open;** upstream issue 2 |
| 3 | Every declarative agent shares one grain type, so Orleans' metrics labeled by grain type can't tell agent types apart | Oagents' metrics carry the agent type and the revision | **Design:** §4.1, §10, P5-08 |
| 4 | YAML parsers disagree: YAML 1.1 parsers, PyYAML's `safe_load` among them, read `no`, `yes` and `on` as booleans; YAML 1.2 reads them as strings. The same file can mean different things in different languages | The reader follows YAML 1.2's core schema; schema errors suggest quoting; the canonical JSON is the exchange format | **Design:** §7.1, §8, P4-01, P4-08 |
| 5 | YAML can expand exponentially (aliases), repeat keys, and name types to build (tags); Kubernetes' API server once fell to such an alias bomb (CVE-2019-11253) | Anchors, aliases, merge keys, non-core tags, duplicate keys and second documents are rejected; size and depth are bounded | **Handled;** P4-03, §11 |
| 6 | `JsonSchemaExporter` exports no descriptions, patterns, ranges, lengths or constants | A transform maps attributes to keywords; a test keeps the published schema current | **Handled;** P4-01 |
| 7 | §4.1's type names (`[a-z0-9][a-z0-9.-]*`) admit names that Kubernetes rejects, such as `a-` or `a..b` | DNS subdomains of at most 63 characters | **Design:** §4.1, P1-01 |
| 8 | A version field elsewhere in `metadata` wouldn't survive a custom resource | The `app.kubernetes.io/version` label | **Design:** §7.1, P4-01 |
| 9 | A pinned session never upgrades: right for a conversation, wrong for an entity agent that lives for years | Migration moves one session; P4-02 decides how pins apply to entity agents, and how to migrate many sessions, which the registry can't enumerate | **Design:** P4-02 |

## Recommendations

The design plan (v0.11) and the backlog (v0.8) take these up.

- **Design plan §4.1:** agent type names are DNS subdomains of at most 63 characters. Declarative agents run on one grain type, keyed `{type}/{key}`. A name can't be both code-defined and declarative, so registration rejects names that code uses. Metrics carry the agent type.
- **§7.1:**
  - `metadata` takes only what Kubernetes' `ObjectMeta` lets a resource set (name and labels here; how `namespace` maps is still open), and the version label is `app.kubernetes.io/version`.
  - YAML follows the 1.2 core schema.
  - A definition's identity is the SHA-256 of its RFC 8785 form.
- **§7.2:**
  - The lifecycle as validated: validate, publish an immutable revision (equal content adds none), roll out (activate, roll back, canary, migrate), and pin a copy at the first committed turn.
  - New sessions read the registry directly; pinned sessions never do.
  - Subscriptions route by agent type, but behavior follows each session's version: a session pinned to v1 can receive an event that only v2 subscribes to, and must ignore it.
- **P1-01** (identity): the type name rule and the `{type}/{key}` mapping, with `AgentKey`'s tests.
- **P1-02** (agent base grain and state): register the JSON metadata of the state manager's own types (upstream issue 1), and budget journal size for escaped non-ASCII text until upstream issue 2 is fixed.
- **P4-01** (resource models and schemas):
  - Generate the schemas with `JsonSchemaExporter` and the attribute transform.
  - Keep the published schemas current with a test.
  - Report errors with positions, as `DefinitionValidator` does.
  - Validate the examples in CI.
- **P4-02** (registry):
  - Start from [`Registry/`](Registry/).
  - Decide how pins apply to entity agents, and how "all + migration" finds the sessions to migrate.
  - Record each version's origin (API or custom resource), as ADR-0007 requires.
  - Keep every version, for rollbacks; pins don't need them, because sessions hold copies.
- **P4-03** (validation and admission): start from `DefinitionValidator`, then add:
  - policy admission (D12, spike S6);
  - a check that the silos provide every tool and model a rollout needs: during a rolling update, silos with different catalogs run side by side;
  - the check against code-defined type names.
- **P4-04** (generic grain): start from `DeclarativeAgentGrain` and `AgentFactory`, with the real `ChatAgent` (P2-02). Journal the pinned definition as a JSON object rather than a string, so its quotes aren't escaped.
- **P4-06 and P4-07** (CLI, MCP server): return the validator's errors as they are, and compute digests offline, so `diff` and `validate` don't need a cluster.
- **P4-08** (MAF import): MAF's Python package reads YAML 1.1; convert from it with care, and quote ambiguous scalars on export.
- **P5-08** (observability): metrics and dashboards per agent type and revision, so a rollout can be watched (§7.2, step 8).
- **PM-05** (declarative sample): the translator here is the agent the sample adds at runtime.
- **P0-10:** file the two upstream issues, and add these measurements to the baseline.

**Limits of this spike:**
- In-process silos and an in-memory journal: a real store adds its write latency to registrations and first turns.
- The model is scripted, and the agent runs one model call per turn, without the turn engine of P2-02.
- The format covers instructions, model options and function tools; not MCP tools, other agents as tools, subscriptions, outputs, memory or budgets.
- No policy admission, evaluation gate or approval (P4-03), no operator (P5-02), and no "all + migration" rollout.
- Lookup throughput was measured with two silos in one process, so many calls didn't cross a network.

## Running it

```bash
dotnet test --project spikes/S5-Declarative --output Detailed
OAGENTS_S5_BENCH=1 OAGENTS_S5_OUT=results.md dotnet test --project spikes/S5-Declarative --filter-class Spikes.Declarative.Tests.Benchmarks
OAGENTS_S5_WRITE_SCHEMA=1 dotnet test --project spikes/S5-Declarative --filter-method "*ThePublishedSchemaIsUpToDate"   # after changing the model
```
