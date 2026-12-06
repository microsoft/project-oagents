# Marketing front end

The legacy marketing sample's [Next.js](https://nextjs.org) front end, kept working on Oagents vNext until stage 6 brings an AG-UI front end. The sample's AppHost runs it, with `aspire run` from `samples/marketing`.

It connects to the API's SignalR hub, `/articlehub`, at `NEXT_PUBLIC_BACKEND_URI`, which the AppHost sets:

- `ConnectToAgent(userId)` joins the page's session, a new id for each page load.
- `ProcessMessage({ userId, message, agent })` submits the message as a campaign's brief.
- `ReceiveMessage({ userId, message, agent })` brings what the agents do: the writer's articles (`Chat`), the auditor's findings and approvals (`Auditor`), the image (`GraphicDesigner`) and the social media post (`CommunityManager`).

To run it on its own, such as while working on it, against the API that `aspire run` starts at `http://localhost:5300`:

```bash
npm install
npm run dev
```

In development, the API lets in pages from any local origin, such as `http://localhost:3000`, where `npm run dev` serves this one.

Changes from the legacy front end:

- It runs Next.js directly, rather than through Refine's CLI, whose `-p` means its platform rather than the port that Aspire gives; so Refine's devtools are gone too.
- The API's address, at its launch profile's port.
- A placeholder for the deterministic mode's image, `placeholder:campaign-image`, until stage 2 brings an image model.
- The page connects to the hub once, though React runs effects twice in development.
- Packages that nothing used are removed, the others updated within their ranges, and Refine's and Next.js' telemetry is off.

Next.js 14 has advisories that only a major upgrade fixes, about self-hosted production servers: the sample runs the development server, locally, and stage 6's front end replaces this one.
