# LootKitty: feasibility, architecture and roadmap

Written 2026-12-06, before any feature code. Everything marked **Verified** was checked against:

- Game data: `ffxivgame.ver` 2026.11.25.0000.0000, read with Lumina from the local sqpack.
- Installed Dalamud dev hooks (`%AppData%\XIVLauncher\addon\Hooks\dev`): Dalamud, FFXIVClientStructs, Lumina, Lumina.Excel, by reflection.
- `Dalamud.NET.Sdk/15.0.0`, .NET SDK 10.0.404 (same toolchain as Wardrobe and Cosmic Medal Tracker).

"In-game check" means the API exists, but whether it returns what we need has to be confirmed in a live client. The Phase 1 debug window (`/lk debug`, Capability probe tab) exists for exactly those checks.

## 1. What the game and Dalamud give us

### 1.1 Static game data (works anywhere, offline)

| Need | Source | Status |
|---|---|---|
| Map types | `TreasureHuntRank`: `ItemName` (timeworn item), `KeyItemName` (deciphered key item, `EventItem`), `MaxPartySize` (1 or 8), `InstanceMap` (non-zero when the map can open a portal dungeon) | **Verified**: 29 ranks, Leather (rank 1) to Gargantuaskin (rank 30) |
| Every possible treasure location | `TreasureSpot` (subrow sheet: row = rank, subrow = spot) → `Location` → `Level` (`X/Y/Z`, `Territory`, `Map`) | **Verified**: e.g. Br'aaxskin rank 28 = 40 spots over Shaaloani, Heritage Found, Urqopacha, Kozama'uka, Yak T'el; Gargantuaskin rank 30 = 8 spots in Living Memory |
| World → map coordinates | `Map.SizeFactor`, `Map.OffsetX/Y`; formula matches `Dalamud.Utility.MapUtil` | **Verified** (unit tests use values produced by Dalamud's own `MapUtil`) |
| Aetherytes | `Aetheryte` (`IsAetheryte`, `Territory`, `Map`, `PlaceName`, `Level`) + `MapMarker` for the map position | Sheet verified; position source checked in Phase 2 |
| Zone names | `TerritoryType` → `PlaceName` | **Verified** |

Consequence: **no image matching and no external location database are needed.** The game ships the complete list of spots. Treasure location identification becomes "which of the ~8 spots in this zone is it", with exact coordinates.

### 1.2 Live client state

| Need | Source | Status |
|---|---|---|
| Which deciphered map a player holds | `InventoryType.KeyItems` contains the rank's `KeyItemName` event item | Enum verified; in-game check that the item appears after deciphering |
| Exact spot of a deciphered map | **Verified in game 2026-12-06**: the `TreasureMap` window (opened from Key Items) draws the zone map texture `ui/map/<Map.Id>/..._m.tex` cropped around the treasure; crop centre → world position → nearest `TreasureSpot`. `AgentMap` markers do **not** carry it (checked). Confirmation at arrival: the `Treasure` coffer object matched to the nearest spot (verified) | Auto when the owner opens their map once; fallback: pick from the zone's candidates |
| Map flag | `AgentMap.SetFlagMapMarker(territoryId, mapId, Vector3/x,y, iconId)`, `AgentMap.OpenMap(...)`, `IGameGui.OpenMapWithMapLink(territory, map, Vector3)` | **Verified** signatures |
| Teleport | `Telepo.Instance()->Teleport(aetheryteId, subIndex)` | **Verified** signature; must run on the framework thread after an explicit click |
| Unlocked aetherytes + cost | `IAetheryteList` (`AetheryteId`, `TerritoryId`, `GilCost`, `SubIndex`) / `Telepo.UpdateAetheryteList()` | **Verified**; the list only contains unlocked destinations, so "unlocked" = "present in list" |
| Teleport fee actually paid | Gil delta around the teleport (`InventoryManager` gil) | In-game check; displayed cost is labelled "listed" (tickets/discounts) |
| Party members, zones | `IPartyList` → `IPartyMember.Territory`, `World`, `Name`, `ContentId`, `Position` | **Verified**; `Territory` should work for members **without** LootKitty. Cross-world behaviour is an in-game check |
| Instance number | `IClientState.Instance` (self only) | **Verified**; for others only via LootKitty sync |
| Loading / combat / cutscene / duty | `ICondition` (`BetweenAreas`, `BetweenAreas51`, `InCombat`, `OccupiedInCutSceneEvent`, `WatchingCutscene`, `BoundByDuty`) | **Verified** flags |
| Zone changes | `IClientState.TerritoryChanged`, `InstanceChanged`, `ZoneInit` | **Verified** |
| Coffer state | `Treasure.State`, `Treasure.LootableItemIds` | Verified fields; semantics are an in-game check |
| Portal / dungeon doors / loot | Chat log messages (`IChatGui`) and `ContentFinderCondition`/duty events | In-game check; text depends on client language |

### 1.3 Needs external infrastructure

| Need | Why |
|---|---|
| Party synchronization (queue, votes, travel status, stats) | Clients cannot talk to each other directly. Needs a relay server. |
| Market prices | Universalis public API (`https://universalis.app/api/v2/...`), free, rate-limited; no key needed |
| Private group leaderboards | Same relay server, optional |

## 2. Feature feasibility matrix

Legend: **Auto** = works from verified data; **Auto?** = depends on an in-game check, with a manual fallback built regardless; **Manual** = the player records it, LootKitty does the bookkeeping; **Relay** = needs the relay server.

| Feature | Feasibility | Notes / fallback |
|---|---|---|
| Treasure map location finder | Auto (verified) | Owner opens the map once; coffer confirms on arrival; manual pick as fallback. Never shows a guess as confirmed |
| Map type detection | Auto? | Key item in inventory after deciphering. Fallback: choose type from list |
| Intelligent aetheryte finder | Auto | Nearest unlocked aetheryte in the same territory by map distance; manual override; aethernet shards excluded |
| Teleport button | Auto | `Telepo.Teleport` after click, blocked in combat/duty/loading. If it ever fails, fall back to opening the teleport window |
| Map flag / open map | Auto | |
| Kitty Express | Auto locally, Relay for shared destination | Local mode works for one player (own queue) |
| Lost Kitty | Partly Auto without relay | Party zone from `IPartyMember.Territory` works even for players without the plugin. Instance, distance to treasure and "busy" states need the relay |
| Shared map queue | Relay | Local queue works without it |
| Door Democracy | Relay for voting; Manual for door outcome | No verified structure exposes "door choice" events. Outcome comes from chat messages (Auto?) with manual correction |
| Lucky / Unlucky Kitty | Manual attribution of door selector | Client does not tell us who opened a door. Unattributed by default |
| Leaderboards | Local Auto; group board Relay | No public/global board |
| Profit tracker | Auto? (loot via chat/inventory), Universalis Auto | Manual correction always available |
| Session history / recap | Auto | |
| Compact overlay | Auto | |

Nothing in the request is impossible, but several things are **less automatic than the request hopes**:

1. **Door selector attribution** cannot be read from the client. Manual attribution, or "unattributed".
2. **Exact spot detection** may need the player to open their map once, or pick from candidates.
3. **Other players' instance and distance** need those players to run LootKitty and be connected to the relay.
4. **Portal / door / loot outcomes** come from chat messages, which are language-specific. English first; other languages fall back to manual buttons.

## 3. Relay server: options and costs

**Decision (2026-12-06, user): Cloudflare Workers + Durable Objects on the Workers Free plan.** LootKitty will be published and every party should sync for free with no setup. One Durable Object per session (room isolation); WebSocket Hibernation API so idle rooms cost nothing. Free plan: 100,000 requests/day and 13,000 GB-s/day, SQLite-backed objects only, hard stop until 00:00 UTC when exceeded (sources: developers.cloudflare.com/durable-objects/platform/pricing and the limits page). Incoming WebSocket messages count as requests; whether they are billed 20:1 is unconfirmed in the official docs, so the relay keeps message counts low (keep-alive pings are answered by the runtime without waking the room; storage writes are kept to about one row per change). Usage is watched in the Cloudflare dashboard rather than a counter in the relay. Over quota: creating a session fails with a clear message, and open sessions show "offline, reconnecting" (changes wait and are sent after the reset). Upgrade path: Workers Paid, US$5/month. The owner creates the Cloudflare account and deploys with their own login; Claude never handles credentials. Rejected for a public plugin: own PC (availability, home IP), Azure free (20 connections total), Oracle Always Free (2026 reductions and terminations reported), sleeping free hosts (cold starts).

Options considered before the decision:

Requirements: ≤8 clients per session, a few messages per second at peak, server-authoritative state, reconnection.

| Option | How | Approx. cost (check current pricing) | Notes |
|---|---|---|---|
| A. ASP.NET Core + SignalR on a small VPS (Hetzner, OVH, DigitalOcean) | One container, Caddy for TLS | ~€4–6 / month | Same language as the plugin, shared message DTOs. Recommended |
| B. ASP.NET Core on Azure App Service + Azure SignalR free tier | Managed | Free tier: 20 concurrent connections, 20k messages/day; B1 plan ~US$13/month | Free tier is enough for a couple of friend groups |
| C. Cloudflare Workers + Durable Objects (WebSockets) | TypeScript | US$5/month plan | Cheapest at scale, different language, DTOs duplicated |
| D. Self-host on the user's PC | Port forwarding or a tunnel | Free | Down whenever the PC is off; exposes home IP unless tunnelled |

Security plan, whichever is chosen: TLS only; session code (8+ chars, random) plus a per-participant token issued on join; host-only operations checked server-side; per-connection rate limits; message size caps; versioned DTOs with validation; only session data is sent (character name + world, territory id, instance, travel status, opted-in position relative to the treasure, queue, votes, opted-in loot). No chat, no account data. Sessions expire after 12 h idle; the server keeps no history beyond active sessions unless the group enables a private leaderboard.

Dalamud plugin-repository note: the official repo reviews network-sending plugins closely. LootKitty is distributed via the user's own custom repo (like Wardrobe), with consent required before any data is sent.

## 4. Proposed network protocol (Phase 3)

- Transport: plain WebSockets (wss) to the Cloudflare Worker; one Durable Object per session code. Client uses .NET `ClientWebSocket` (no extra dependency). JSON messages with `"v": 1` protocol version.
- Client → server **commands**, each with `commandId` (GUID, for deduplication) and `baseRevision`.
- Server → client **events**, each with a per-session monotonically increasing `seq`. Clients apply events in `seq` order, drop duplicates (`seq <= lastApplied`), and request a snapshot on a gap.
- `destinationRevision` on every Kitty Express destination; the teleport button carries the revision it was drawn with and refuses if it changed.
- Snapshot on join/reconnect: full session state + `seq`. Recovery after a game restart uses the stored session id + participant token.
- Host migration: server promotes the longest-connected participant when the host is gone for 60 s, or on host hand-off.

The Phase 1 core already uses the same ideas locally (`EventLedger`, `DestinationRevision`), so local and synced modes share one state machine.

## 5. Project structure

```
LootKitty/
  LootKitty.slnx
  src/LootKitty.Core/        pure .NET: session state machine, queue, events, catalog models, coordinates, persistence, settings
  src/LootKitty.Plugin/      Dalamud: windows, Lumina adapters, game readers, teleport/flag actions, commands
  relay/                     (Phase 3) Cloudflare Worker + Durable Object, TypeScript, deployed with wrangler
  protocol/                  (Phase 3) JSON Schema for every message + shared test vectors run by both the C# and TypeScript tests
  tests/LootKitty.Core.Tests/
  docs/
```

Core never references Dalamud, ImGui or ClientStructs, so all logic is unit-testable and the relay can reuse it.

Persistence decision (Phase 1): versioned JSON files with atomic writes and schema migrations (`settings.json`, `current-session.json`, `history/*.json`). SQLite was considered; Dalamud bundles `SQLite-net`, but depending on a host-provided assembly is fragile across Dalamud updates, and bundling `e_sqlite3` adds native binaries. JSON is enough for hundreds of sessions. Revisit in Phase 6 if leaderboards over "all time" get slow.

## 6. Roadmap with acceptance criteria

| Phase | Done when |
|---|---|
| 1 Foundation | Plugin loads; `/lootkitty` and `/lk` open the window with all 9 tabs; settings persist; local session start/end; state machine rejects invalid transitions and logs every transition; current session survives a plugin reload; treasure catalog loads from game data; debug window shows transitions, events and the capability probe; tests pass |
| 2 Map management | Deciphered map detected or picked manually; spot shown with map coordinates; nearest unlocked aetheryte with listed cost; Teleport / Open map / Flag buttons work in game; local queue with modes; local Kitty Express |
| 3 Multiplayer | Relay deployed; create/join/leave with code; 8 simulated clients converge on the same state with duplicated, delayed and out-of-order messages; reconnect restores state; host migration |
| 4 Lost Kitty | Travel status per member with verified/stale/unknown labels; grace periods; no false "lost" during loading, combat, cutscene, dungeon or stale data (tests) |
| 5 Dungeon | Door Democracy voting (all modes), outcome tracking, Lucky/Unlucky with minimum samples |
| 6 Economy | Loot records, Universalis prices with cache and rate limit, profit maths (tests), leaderboards, recap export |
| 7 Polish | Overlay, notifications with rate limits, privacy screen, packaging, docs |

## 7. Dependencies and licences

| Dependency | Licence | Use |
|---|---|---|
| Dalamud / Dalamud.NET.Sdk | AGPL-3.0 | Plugin host |
| FFXIVClientStructs | MIT | Game structs (via Dalamud) |
| Lumina / Lumina.Excel | MIT | Game data |
| Dalamud.Bindings.ImGui (Dear ImGui) | MIT | UI |
| xunit.v3 | Apache-2.0 | Tests |
| Cloudflare Workers runtime + wrangler CLI (Phase 3) | wrangler: MIT OR Apache-2.0; service under Cloudflare terms | Relay hosting and deploy |
| Universalis API (Phase 6) | Public API, no key; respect rate limits and attribute the source | Prices |

No game assets are redistributed; LootKitty only reads the player's own installed game data.
