# Upstream issues for dotnet/orleans

Problems that spike S5 found in `Microsoft.Orleans.Durable` `…alpha.1` (dotnet/orleans `8ff8c03`), with Orleans `10.0.0-nightly.20261130.2`, running journaled grains on the JSON journal format in an in-process cluster. Each is drafted below, ready to file in P0-10 with those of S1 ([UPSTREAM.md](../S1-DurableTurn/UPSTREAM.md)), S2 ([UPSTREAM.md](../S2-Messaging/UPSTREAM.md)), S3 ([UPSTREAM.md](../S3-Streaming/UPSTREAM.md)) and S4 ([UPSTREAM.md](../S4-Kubernetes/UPSTREAM.md)). Each one names the test that reproduces it; [FINDINGS.md](FINDINGS.md) says how Oagents works around it until it's fixed.

---

## 1. JSON journal: without Durable Jobs, no grain can activate until the app adds metadata for Orleans' own types

*Already reported as dotnet/orleans#11499; P0-10 adds there, as a comment, why applications with Durable Jobs don't notice it.*

**Repro:** `JournalTests.JournalingWithoutDurableJobsActivatesNoGrainUntilTheAppAddsOrleansOwnTypes`.
- The silos call `AddJournaling()`, whose default format is JSON Lines.
- The application registers, with `JsonJournalOptions.AddTypeInfoResolver`, a source-generated context for every type its grains journal.
- The silos use no Durable Jobs: the grains are `DurableGrain`s with journaled values and lists, and no durable tasks or messaging.

**Result:** every journaled grain fails to activate:

```text
Failed to create an instance of grain type 'Spikes.Declarative.Registry.DefinitionRegistryGrain'. See InnerException for details.
---- JSON journaling requires System.Text.Json metadata for journaled payload type 'System.UInt32'. Add the type to a
     source-generated JsonSerializerContext using [JsonSerializable(typeof(...))] and register the context with ...
```

Once the application adds `uint`, the next activation asks for `System.DateTime`. Neither type appears in the application's state:
- `JournaledStateManager`'s constructor resolves codecs for its own state directory, an `IDurableDictionary<string, uint>`, and its retirement tracker, an `IDurableDictionary<string, DateTime>` (`JournaledStateManager.cs:64-65`).
- Their JSON metadata comes from `DurableJobsJsonContext`, which only `UseInMemoryDurableJobs` and `UseJournaledDurableJobs` register (`DurableJobsExtensions.cs:116`).

Applications that use Durable Tasks or durable messaging add Durable Jobs, so they never notice. An application that only journals state gets an error that names a type it doesn't journal.

**Expected:** the JSON journal format registers metadata for the state manager's own types, for example in a context that `AddJournaling()` or `UseJsonJournalFormat()` adds, so that an application's context covers only its own types.

---

## 2. JSON journal: entries escape every non-ASCII character, whatever encoder the options set

**Repro:** `JournalTests.TheJournalEscapesNonAsciiTextWhateverItsEncoder`.
- A turn journals a user message and the reply, both containing a post in German, French and Japanese: 89 characters, 118 bytes as UTF-8.
- The test measures the turn's journal bytes twice: with the default options, and with `JsonJournalOptions.SerializerOptions.Encoder` set to `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`.

**Result:** the turn journals 544 bytes either way. The post is written as 169 bytes, because every non-ASCII character becomes a `\uXXXX` escape of 6 bytes: 3 times the 2 bytes of 'é' in UTF-8, and twice the 3 bytes of a Japanese character. Characters that matter in HTML are escaped too, so an apostrophe takes 6 bytes.

`JsonCommandWriter` and `JsonDurableLogCommandCodec` write entries with `new Utf8JsonWriter(entry.Writer)` (`JsonCommandWriter.cs:11`, `JsonDurableLogCommandCodec.cs:28` and `:45`). A writer created without `JsonWriterOptions` escapes with the default encoder, and the serializer options' encoder applies only to writers that the serializer creates itself.

Agents journal conversations, model replies and tool results in whatever language their users speak, so their text can take two to three times the bytes it needs. Snapshots rewrite it every time they compact a journal.

**Expected:** create the writers with `JsonWriterOptions` whose `Encoder` is the configured one. A journal is never embedded in HTML, so a relaxed encoder could also be the default.
