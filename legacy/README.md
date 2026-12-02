# Legacy Oagents (pre-vNext)

This folder holds the original Oagents framework and samples, kept on the `vNext` branch for reference while the samples are ported to the new runtime: the marketing sample becomes the canonical end-to-end sample (epic PM in [`docs/vnext/03-implementation-plan.md`](../docs/vnext/03-implementation-plan.md)); the support-center and gh-flow samples are optional later ports (PX-05). The same code remains on `main`.

It is **archived**: it is not part of `Oagents.slnx` and is not built in CI. Its GitHub Actions workflows are kept, inactive, in [`.github/workflows/`](.github/workflows/).

| Path | Contents |
|---|---|
| `src/` | `Oagents.Core`, `Oagents.Orleans` and `Oagents.Dapr` libraries (Semantic Kernel 1.10, Orleans 8.1, `net8.0`) |
| `samples/` | [GitHub dev team](samples/gh-flow/README.md), [marketing team](samples/marketing/README.md), [support center](samples/support-center/README.md) and `WorkflowsApp` |
| `docs/FAQ.md` | Notes on running the samples (dev container, Qdrant, Cosmos DB emulator, Dev Tunnels) |

## Building in isolation

`Directory.Build.props`, `Directory.Packages.props` and `NuGet.config` in this folder shield the legacy projects from the repository-wide vNext build settings. With a .NET SDK that can target `net8.0` (out of support since November 2026) and access to nuget.org:

```bash
dotnet build legacy/OAgents.sln
```
