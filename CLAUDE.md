# LootKitty — working notes for Claude

Dalamud plugin: multiplayer treasure map companion. "Find treasure. Make gil. Blame the kitty." Started 2026-12-06.

## Read first
- `docs/feasibility.md`: verified game data/API findings, feasibility matrix, relay options, protocol, roadmap.
- `docs/PROGRESS.md`: phase status, in-game checks, known issues.

## Build
- .NET SDK 10, `Dalamud.NET.Sdk/15.0.0`. Assemblies from `%AppData%\XIVLauncher\addon\Hooks\dev`.
- `dotnet build LootKitty.slnx -c Debug` · `dotnet test LootKitty.slnx`
- Relay (`relay/`, TypeScript): `npm test` · `npm run dev` (http://127.0.0.1:8787) · deploy only by the owner (`docs/relay-deploy.md`). End-to-end test: `$env:LOOTKITTY_RELAY="http://127.0.0.1:8787"; dotnet test`.
- Dev-load `src/LootKitty.Plugin/bin/Debug/LootKitty.dll`.

## Hard rules
- Core never references Dalamud/ImGui/ClientStructs; only the Plugin project does.
- Never automate movement, combat, digging, door choice or loot rolls. Teleport and flags only from an explicit click, and only if the destination revision the button was drawn for is still current.
- Never invent sheets, struct fields, offsets or endpoints. Verify against the installed assemblies (reflection) and note the verification in a comment.
- Uncertain locations are `Candidate`, never shown as confirmed.
- All session changes go through `SessionEngine` (one state machine for every feature).
- Nothing leaves the PC without the player's consent setting (given once, through the one-time notice or Settings; then multiplayer in a party is automatic). Simulated data only in Development mode, always labelled.
- Not-built features say "Not built yet · Phase N"; no placeholder controls that pretend to work.
- Game-state reads on the framework thread only.
- Protocol changes: update `docs/protocol.md`, `protocol/test-vectors.json` and both sides (C# `Sync/`, `relay/src`) together.
- Session changes from UI/services go through `ISessionActions` (`SessionController.Actions`), never straight to the engine, so multiplayer works.
- Never handle the owner's Cloudflare credentials; they run `wrangler login` / `deploy` themselves.
