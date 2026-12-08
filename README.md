> ⚠️ **`vNext` branch — under construction.** Oagents is being rebuilt as a distributed, event-sourced runtime for autonomous AI agents on Orleans and Kubernetes. It is not ready for use yet. The previous framework and samples live in [`legacy/`](legacy/) (and on `main`).

# Oagents

Oagents is a .NET framework for distributed, event-driven AI agents built on [Microsoft Orleans](https://github.com/dotnet/orleans): agents are durable virtual actors that react to events, journal everything they do, and run reliably at any scale on Kubernetes.

- **Design:** analysis, design plan, implementation backlog and architecture decision records in [`docs/vnext/`](docs/vnext/)
- **Tracking:** the [Oagents vNext project](https://github.com/orgs/microsoft/projects/2585)
- **Branching:** all vNext pull requests target the `vNext` branch

## Repository layout

| Path | Contents |
|---|---|
| `src/` | vNext libraries (`Oagents.*`) |
| `tests/` | Test projects, and the [chaos test](docs/vnext/chaos.md), which disrupts silos on kind while agents exchange events |
| `spikes/` | Phase 0 spikes: runnable evidence and findings behind the decisions |
| `samples/` | The canonical [marketing sample](samples/marketing), built up stage by stage until it runs on kind and AKS; and a [starter](samples/starter) that runs locally on Aspire with one command |
| `docs/vnext/` | Analysis, design plan, implementation backlog, [architecture decision records](docs/vnext/adr/README.md), the [Phase 0 review](docs/vnext/04-phase-0-review.md), the [performance baseline](docs/vnext/performance-baseline.md), and guides: [running locally with Aspire](docs/vnext/aspire.md), [stream topics](docs/vnext/streams.md), [schedules](docs/vnext/schedules.md), [expressions](docs/vnext/expressions.md), [policies and interceptors](docs/vnext/policies.md), [observability](docs/vnext/observability.md), [testing](docs/vnext/testing.md) and [the chaos test](docs/vnext/chaos.md) |
| `legacy/` | The pre-vNext framework and samples, kept for reference while the samples are ported; not built in CI |

## Building

Requires the .NET 11 SDK (pinned in [`global.json`](global.json)). Orleans, including the alpha `Microsoft.Orleans.Durable` package, comes from the Orleans nightly feed configured in [`NuGet.config`](NuGet.config); the exact build is pinned in [`Directory.Packages.props`](Directory.Packages.props).

```bash
dotnet build Oagents.slnx
dotnet test --solution Oagents.slnx
```

The starter's AppHost runs on the Aspire CLI's bundle: its build fetches it with `dnx` where the [Aspire CLI](https://get.aspire.dev) isn't installed. Tests that need services skip without them: the NATS tests run with `OAGENTS_NATS_URL`, the Prometheus test with `OAGENTS_PROMETHEUS_URL`, and the starter's AppHost test with `OAGENTS_ASPIRE=1` and Docker.

## Contributing

This project welcomes contributions and suggestions.  Most contributions require you to agree to a
Contributor License Agreement (CLA) declaring that you have the right to, and actually do, grant us
the rights to use your contribution. For details, visit <https://cla.opensource.microsoft.com>.

When you submit a pull request, a CLA bot will automatically determine whether you need to provide
a CLA and decorate the PR appropriately (e.g., status check, comment). Simply follow the instructions
provided by the bot. You will only need to do this once across all repos using our CLA.

This project has adopted the [Microsoft Open Source Code of Conduct](https://opensource.microsoft.com/codeofconduct/).
For more information see the [Code of Conduct FAQ](https://opensource.microsoft.com/codeofconduct/faq/) or
contact [opencode@microsoft.com](mailto:opencode@microsoft.com) with any additional questions or comments.

## Legal Notices

Microsoft and any contributors grant you a license to the Microsoft documentation and other content
in this repository under the [Creative Commons Attribution 4.0 International Public License](https://creativecommons.org/licenses/by/4.0/legalcode),
see the [LICENSE](LICENSE) file, and grant you a license to any code in the repository under the [MIT License](https://opensource.org/licenses/MIT), see the
[LICENSE-CODE](LICENSE-CODE) file.

Microsoft, Windows, Microsoft Azure and/or other Microsoft products and services referenced in the documentation
may be either trademarks or registered trademarks of Microsoft in the United States and/or other countries.
The licenses for this project do not grant you rights to use any Microsoft names, logos, or trademarks.
Microsoft's general trademark guidelines can be found at <http://go.microsoft.com/fwlink/?LinkID=254653>.

Privacy information can be found at <https://privacy.microsoft.com/en-us/>

Microsoft and any contributors reserve all other rights, whether under their respective copyrights, patents,
or trademarks, whether by implication, estoppel or otherwise.
