# LootKitty progress

Design, feasibility matrix, relay options and roadmap: [feasibility.md](feasibility.md).

## Phase 1 — Foundation (built 2026-12-06; in-game check passed)

Build: `dotnet build LootKitty.slnx -c Debug`: 0 warnings, 0 errors. Tests: `dotnet test LootKitty.slnx`: **51 passed**.

### Done
- Solution: `LootKitty.Core` (no Dalamud), `LootKitty.Plugin` (Dalamud.NET.Sdk 15.0.0), `LootKitty.Core.Tests` (xunit v3).
- Game-data investigation (reflection + Lumina against game 2026.11.25), results in feasibility.md §1.
- Treasure catalog from `TreasureHuntRank` + `TreasureSpot` → `Level`: every map type and every spot with exact map coordinates (29 ranks, Leather → Gargantuaskin). Degrades to manual entry if a game update breaks the sheets.
- World→map coordinate conversion, tested against Dalamud's own `MapUtil` output.
- Shared session state machine (12 states, rule table, host override recorded as override, full transition log).
- Session engine: queue (add / remove / reorder / status correction / advance with dungeon guard and host override), participants (max 8, manual players without the plugin), destination revisions (stale-button protection), event log with unique ids + per-origin sequence numbers + deduplication.
- Persistence: versioned JSON with atomic writes, migrations, corrupt files kept aside, newer-schema files left untouched. Active session survives plugin reload / game restart; ended sessions go to `history/`.
- Settings with privacy defaults off.
- Main window, 9 tabs, charcoal/gold/pink theme. Working now: Dashboard, Map Queue, Party (manual + "add everyone in my party"), Session History, Settings. Kitty Express, Door Democracy, Profit Tracker, Leaderboards show a labelled "Not built yet · Phase N" notice, no fake controls.
- Debug window (`/lk debug`): capability probe, session transitions and events, categorised log, treasure catalog browser.
- Commands: `/lootkitty`, `/lk`, `/lk express|lost|queue|vote|profit|ranks|recap|debug|probe`. `/lk flag` says Phase 2.

### In-game checks for Phase 1 (please run)
1. Dev-load `src/LootKitty.Plugin/bin/Debug/LootKitty.dll`. `/lk` opens the window; all 9 tabs draw.
2. Start a session, add two maps (Map Queue), press **Next map**, reload the plugin: the session, queue and state come back.
3. **End session** → Session History lists it.
4. `/lk probe` and report the Capability probe lines, especially:
   - **Deciphered map**: after deciphering a map, does the key item show up? (expected: "Br'aaxskin Treasure Map (key item 2003563…)")
   - **Map agent / markers**: open the deciphered map from Key Items, re-run. Which line carries the treasure location (a temp marker, an event marker, or nothing)?
   - **Coffer**: standing at a revealed coffer, does it match a spot within 5 yalms?
   - **Party**: in a party, do members' territories appear, including members on other worlds?
   - **Aetherytes**: count and gil cost present.

These answers decide how much of Phase 2 location detection is automatic.

### Probe results, 2026-12-06 (Il Mheg, Zonureskin map, same-world party)
- Plugin loads; catalog 28 map types, 1005 spots, 0 problems.
- **Deciphered map: confirmed.** Key item 2002664 → Zonureskin (rank 18) detected in Key Items.
- **Coffer → spot: confirmed.** Coffer at world -430.0, -45.0 matched Zonureskin spot 26 (12.9, 20.6) within 5 yalms. The same spot is also used by the Ostensibly Special rank, so the held key item has to decide between them.
- **Party zones: confirmed** for same-world members. Cross-world is still untested.
- **Aetherytes: 110 listed with gil cost**, but the list includes housing entries (e.g. "Estate Hall (Private)"). Phase 2 must filter those out.
- **Conditions:** `BoundByDuty=True` at the overworld treasure coffer. It can't be used on its own to mean "inside a dungeon". It may help detect treasure combat.
- **Map flag** at world -413.4, -55.8 (icon 60561), about 20 yalms from the coffer. Not yet known whether the player or the game placed it.
- **Second run (Leather map, opened from Key Items, no flag placed):** opening the map switched `AgentMap.SelectedTerritoryId` from 816 to 138 (Western La Noscea, the map's zone). None of the 47 map markers lie on any of the 3 Leather spots in that zone, so `AgentMap` gives the **zone** but not the spot. The red X exists only in the treasure-map window.
- **Flag slot is stale:** `FlagMarkerCount` stayed 1 with no flag visible. It must not be read as "a flag is set".
- **Bug fixed:** Leather showed as "rank 0". Rank 0 is an empty duplicate row sharing the key item, so the catalog now prefers the rank that has spots (test added).
- **Next probe:** dumps the treasure-map window's node layout to find where the X is drawn, and lists the candidate spots in the selected zone.
- **Third run (TreasureMap window open, Limsa):** the window's addon name is `TreasureMap` (240×216, 17 nodes). Node 2 is a 32×32 image at 103,88, almost certainly the X, and it sits at the window centre, so the X's position does not encode the spot. Image nodes 11/12/14/15 (190×160 and 224×200) hold the map picture. Next probe dumps their texture file and U/V crop to see whether the crop identifies the spot. The zone selection (138) persisted, and candidates listed correctly: #21 (34.3,28.1), #22 (24.7,23.6), #23 (30.5,27.0).
- **Fourth run: exact spot SOLVED before travel.** The `TreasureMap` window's map image (node 14) loads the zone map texture `ui/map/s1f4/00/s1f400_m.tex` (2048×2048) cropped at U/V 1088,1050, 190×160, and the X sits exactly at the crop centre. Crop centre 1183,1130 → world 159,106 = Leather spot #22 (world 160,106). `TreasureMapWindowResolver` (Core) does this: texture path → `Map.Id` (unique among all 46 treasure maps, checked in game data) → world position → nearest spot. Within 6 y it is Confirmed; up to 25 y it is a Candidate; beyond that, no guess. The probe now prints a "Spot from map" line. Tested against the real reading. Second map confirmed in game: Ophiotauroskin (rank 24), Elpis `n5f1/00` (size factor 95), matched spot 7 at 0.9 y → Confirmed.
- **Player note:** clicking the mini map opens the big in-game map of the zone, but the game places **no flag**. LootKitty's "Place flag" button fills that gap.
- **Earlier open question:** whether opening the deciphered map exposes the spot *before* travelling. Only the last run was visible, so the earlier runs were lost. The probe now appends every run to `probe-log.txt` and has a Copy button.

### Phase 1 in-game check: passed 2026-12-06
User confirmed: all 9 tabs draw; the session survived a plugin reload; ending it moved it to history (file checked: `history/20261206-213554_….json`, state SessionCompleted, players and map present).

## Phase 2 (part 1) — automatic map entry (built 2026-12-06; in-game check passed)
Requested by the user: the queue should fill itself when people open their own maps.
- `MapDetectionService` checks about once a second while a session is active:
  - Holding a deciphered map → it is added to the queue under your name, with the spot unknown.
  - Opening it from Key Items → the spot is read from the `TreasureMap` window and filled in.
- Rules (`MapAutoFill`, 12 tests):
  - Idempotent: repeated checks change nothing.
  - A spot confirmed from the game replaces a hand-picked one. A "likely" spot never overwrites anything or adds a duplicate.
  - A map you removed or skipped is not added back while you still hold it. Exception: after a plugin reload, a removed map may be added back once.
  - A finished map with the same spot is not queued again.
  - Other players' entries are never touched.
- Party members' maps fill in automatically only with multiplayer sync (Phase 3). Until then they are added by hand ("Add a map by hand"). (Done in Phase 3.)
- Settings: "Add my deciphered map to the queue automatically" and "Show LootKitty notices in my chat log" (local only), both on by default.
- Tests: 73 passing.

## Phase 2 — rest of map management (built 2026-12-06; in-game check PASSED 2026-12-06)
User confirmed every check in the list below works in game, including automatic map entry, teleport, auto-flag, the in-zone flag button, combat greying, queue modes and drag-and-drop, and typed coordinates.
Build: 0 warnings, 0 errors. Tests: **98 passed**.

### Done
- **Aetheryte positions from game data** (verified): `Aetheryte.Level` doesn't resolve, so positions come from `MapMarker` rows (DataType 3, DataKey = aetheryte id, row = `Map.MapMarkerRange`). 107 of 108 found; the missing one is an empty row. Zones without an aetheryte use `TerritoryType.Aetheryte` (Hinterlands → Idyllshire, the only treasure zone affected).
- **AetheryteResolver**: nearest *unlocked* aetheryte in the treasure's zone by straight-line map distance. It says when a closer one is locked, falls back to the nearest locked one with a warning, and remembers a per-zone override. The unlocked list and listed gil cost come from the player's teleport list, with housing entries filtered out.
- **TravelAdvisor**: already in the zone → Place flag is the main button and "Teleport anyway" is secondary. Teleport is disabled, with a stated reason, during combat, loading, cutscenes, duties or treasure events, while casting, while the party is still inside the current map, or when the aetheryte is locked.
- **Teleport** (`Telepo.Teleport`), **Place flag** (`AgentMap.SetFlagMapMarker`), **Open map** (`AgentMap.OpenMapByMapId`), **Copy coordinates**. Each happens only on a click.
  - The Teleport button carries the destination revision it was drawn for and refuses if the destination changed.
  - Auto-flag after teleport: only once the destination zone has loaded, and only if the destination is unchanged (setting, on by default).
  - `/lk flag` flags the current destination.
- **Kitty Express tab** (full) and **Dashboard block** (compact): map owner, type, zone, coordinates with confidence, aetheryte with distance and listed cost, queue position, alternatives with "Use this" / "Teleport", and party arrival ("kitties in zone x/y, near the treasure n (approx.)"). Arrival comes from the game's own party list, so it works for members without LootKitty.
- **Notices** (local chat only, rate-limited, playful or neutral): next stop, waiting for a location, already in the zone, end of queue, arrived and flag placed. They are not shown while loading, in a cutscene, in a duty, or while the party is still in the current map; they appear once the player is free.
- **Queue modes**: Manual order, Round robin, Random (deterministic, so every client will pick the same map), Zone optimized, Owner priority. Party order can be changed on the Party tab.
- **Drag-and-drop** reordering by the row number. The current map's number is gold, the next pick's pink.
- **Typed coordinates** in "Add a map by hand", e.g. from a chat map link. Coordinates within 1.0 of a known spot snap to it; otherwise the typed point is kept with its world position.

### In-game checks for Phase 2 (please run)
1. With your own map auto-added and opened (spot confirmed), Kitty Express shows the zone, coordinates and an aetheryte with distance and gil cost.
2. From another zone, **Teleport** goes to that aetheryte. After loading, the flag appears on the map.
3. Already in the zone: the main button is **Place treasure flag**, and it places the flag.
4. **Open map** and **Copy coordinates** work.
5. In combat, Teleport is greyed out with "Can't teleport in combat."
6. Queue: drag a row by its number; switch modes and watch the pink "next pick" change.
7. Add a map by typed coordinates, near a real spot and far from one.
8. **Open question:** is `BoundByDuty` still set after the coffer is opened and looted in the overworld? If yes, Teleport stays greyed out until it clears. Report what you see.

### Known issues / limitations
- Aetheryte choice uses straight-line map distance. The game has no terrain or path data, so the per-zone override covers bad picks.
- Gil cost is the *listed* price. The actual amount paid (tickets, discounts) is recorded in Phase 6.
- "Near the treasure" uses party positions the client already has (same zone). Synced, labelled positions come in Phase 4.
- Other players' maps fill in automatically only after Phase 3. (Done in Phase 3.)
- Queue order changes use Up/Dn buttons; drag-and-drop and queue modes are Phase 2.
- Session state changes are manual until detection lands (Phases 2–5).
- Persistence is JSON, not SQLite (reason in feasibility.md §5).

### Decisions
- No image matching: the game data has every spot, so location = choose among the zone's spots (or auto-detect if the probe confirms a source).
- Core never references Dalamud; game reads stay on the framework thread.
- Simulated sessions only in Development mode, labelled `[SIMULATED SESSION]`, never counted in lifetime stats.

## Phase 3 — multiplayer sync (built 2026-12-06; relay deployed 2026-12-06 at https://lootkitty-relay.lootkitty.workers.dev; in-game check pending)

### Done
- Protocol v1: `docs/protocol.md`; shared test vectors `protocol/test-vectors.json` (permissions, session codes, event logs → state), run by both the C# and the TypeScript tests.
- Core `Sync/`: `SessionOps` applies relay events deterministically (time from the event, ids from the command); `SyncSession` (hello/welcome, strict `seq` order, gap buffering + `resync`, duplicate events ignored, unconfirmed commands resent after reconnect, full reset rebuild); `SyncConnection` (WebSocket, reconnect 1 s → 30 s backoff, ping every 30 s, network on a background task, session work pumped on the framework thread); `RelayApi` (create session, codes, URLs).
- `ISessionActions`: local sessions apply at once, multiplayer sessions send commands. UI, map detection and Kitty Express go through it, so every change is the same in both modes. Host-only and owner-only actions are refused locally with a reason (and again by the relay).
- Auto-fill in multiplayer: each player's own LootKitty adds their map; map ids are derived from session, owner and map type, so a map added twice before the relay answers is one map.
- Engine: members (`Participant.MemberId`), host from `host.change`, `Import` of the host's local session (queue, order, mode, state, hand-added players), `SessionData.Sync` (code, token, last seq) saved with the session.
- Relay `relay/` (TypeScript, Cloudflare Worker + SQLite Durable Object, one per session code): `rules.ts` (permissions), `room.ts` (ordering, members, tokens stored hashed, host migration after 60 s, host leave hands over at once, 20 commands / 10 s, 16 KiB frames (64 KiB import), 10,000 events, idle rooms deleted after 12 h), `store.ts` (SQLite / memory), `index.ts` (Worker + Durable Object with hibernation and runtime ping/pong). Few storage writes per change (free-plan row limits).
- Plugin: Dashboard → Multiplayer: consent button, create (shares the running local session) or join by code, code + copy, online/offline status, unsent count, players with online dots, make host, leave (host: "Leave, keep it going"), end for everyone. Settings: relay address. Party tab marks LootKitty members and who is offline; members can't be removed by hand (they leave themselves). Restored multiplayer sessions reconnect after login.
- Tests: C# 150 (8 simulated clients via an in-memory relay: reordering + duplicated frames over 5 seeds, lost connection with a command in flight, offline changes, catch-up without reset, plugin reload, relay reset, host migration, refused non-host commands, leave, 9th player, same name twice; shared vectors; and an end-to-end test with 8 real WebSocket clients against `wrangler dev`, run when `LOOTKITTY_RELAY` is set). Relay: 52 vitest tests (vectors, ordering, dedup, import, 8-player cap, reconnect, resync, migration, transfer, rate limit, size limits, hibernation reload, idle deletion).

### To do by the owner
- Done 2026-12-06: relay deployed with the owner's Cloudflare account; address built in (`RelayDefaults.Url`). Redeploy after relay changes: `docs/relay-deploy.md`.

### In-game checks for Phase 3 (please run)
Solo, with `npm run dev` in `relay/` and Settings → Relay address `http://127.0.0.1:8787`:
1. Start a local session, add a map. Dashboard → Multiplayer → Allow, then "Share this session". A code appears, status online, "You are the host", the queue is unchanged.
2. Decipher / open a map: it is added once (Map Queue), as before.
3. Reload the plugin: the session comes back, reconnects (online) and you are still the only player and host.
4. End for everyone: it appears in Session History.
With the deployed relay and a friend:
5. They join with the code: both see the same queue and players; their map is added by their LootKitty and shows up for you.
6. They try to reorder the queue: refused with "Only the host can…". You press Next map: both see the same current map; Kitty Express works for both.
7. Make them host, then "Leave, keep it going": the session continues for them.

### Known limitations
- (Superseded 2026-12-06 by automatic party sessions below; the code still works for players outside the party.)
- The relay trusts the name and world a client sends; the session code is the access control.
- Sharing a local session carries its queue, order, mode, state and players, not its state-change history.
- Switching characters while in a multiplayer session is not handled; leave first.
- Rate limit and quota errors show as a message; there is no usage counter in the plugin (use the Cloudflare dashboard).

## Phase 3b — automatic party sessions (built 2026-12-06; relay redeployed 2026-12-06, end-to-end test passed against it; in-game check pending)

Owner's request: in a party, starting a session should just be multiplayer, with no code and no repeated consent.

### Done
- One-time notice (first time LootKitty would use the relay): what is sent, "OK, play together" / "Not now". After OK, consent is on for good (Settings can turn it off). New setting "Use multiplayer automatically in a party" (on by default).
- Start session in a party: joins the party's running session if there is one, otherwise starts a session and shares it (you're host).
- Party members without a session find the party's session and join it automatically: lookups every 20 s for 5 min after the party changes, then every minute until 30 min, then every 3 min.
- Relay party directory (`relay/src/directory.ts`, Durable Object `PartyDirectoryObject`, migration v2): key = hash of the leader's name and world, roster = hashes of the members; only the host can register (token checked by the session room), only roster members get the code, entries expire 15 min after the last refresh. Ended sessions refuse new joins.
- Tests: relay 57 (directory: roster check, conflicts, expiry, unregister; ended rooms); C# 153 including the end-to-end directory check against `wrangler dev`.

### To do by the owner
- Done 2026-12-06: relay redeployed with the party directory.

### In-game checks (with a party member who has the same build)
1. Solo first: start a session out of a party: plain local session, no notice.
2. In the party, you press Start session: the notice appears once; OK. The Dashboard shows a multiplayer session with you as host and "Session shared with the party".
3. Your party member (no session running) gets the notice ("…party is running a LootKitty session. Join it?"); after OK they are in your session within about 20 s; their map appears in your queue.
4. Both reload the plugin: both reconnect to the same session, no notice again.
5. End for everyone, then start again: the party member joins the new session by themselves.

### Fixed after testing (2026-12-06)
- A map already held when a session was started in a party wasn't added: it went into the short-lived local session, the shared session was copied before that, and detection thought it had already handled it (same session id). Now the shared copy is taken when the relay answers, and detection resets per session object.

### Known limitations
- Cross-world parties: the Dalamud party list is empty for them (confirmed 2026-12-06); fixed by reading the cross-realm party (see "Fixed: cross-world parties" below).
- If two players in the party press Start at the same moment, two sessions can exist; the second can't register for the party (its Dashboard says so).
- A player who leaves a party session (or says "Not now") is not pulled back into that same session automatically.

## Phase 4 — Lost Kitty (built 2026-12-06; relay redeployed 2026-12-06; in-game check pending)

### Done
- Core `LostKitty/LostKittyTracker.cs`: per-player travel status (Ready, Preparing to travel, Teleporting, Loading, In the right zone, On the way, At the treasure, Wrong zone, Wrong instance, Still inside a dungeon, Busy, Disconnected, Location unknown, No recent update) with the colour scale (green/blue/yellow/orange/red/gray, always with a label).
- Conservative rules: lost only while the session is Traveling or Gathering at treasure; grace 180 s (wrong zone) / 120 s (wrong instance) counted from the destination change or the start of travel, and restarted after loading, teleporting, casting, combat, cutscenes, duties, crafting/gathering/events, a previous treasure dungeon, a disconnect or a status older than 150 s. Wrong instance needs at least two players reporting an instance (majority, ties go to the host).
- Arrival counter: "Kitties at the treasure X/N · in <zone> Y/N" (at the treasure = within 25 yalms; needs distance sharing or the game's own position in your zone).
- Protocol: `status` (relayed, never stored, latest per member kept with the socket so late joiners get it; ≤ 1 per 2 s), `nudge` (host → one member, once a minute), logged op `lostkitty.incident` (host only, one per player/destination/kind). Privacy: zone/instance only with "Share my zone", a distance bucket only with "Share my distance", never a position.
- Plugin `LostKittyService`: reads the player (territory, instance, conditions, Teleport/Return cast found by name in the Action sheet), reports on change (≥ 5 s) plus every 60 s, uses the game's party list for players without LootKitty, records incidents (host) unless the player turned statistics off, local chat notice when you're lost and when the host reminds you.
- Party / Lost Kitty tab: travel table, Remind button (host, lost players with LootKitty), help box for a lost player (where to go + the Kitty Express teleport/flag/open map buttons, each a click), "Lost Kitty of the Night". Dashboard warning when you're lost. Kitty Express shows the new arrival counter.
- Tests: relay 68 (status cleaning, rate limit, late joiners, nudge rules, incident permissions); C# 193 (tracker rules, deferrals, grace, instance, reunions, stats, status sync, reporter timing, shared vectors).

### To do by the owner
- Done 2026-12-06: relay redeployed; the 8-client end-to-end test (now with status, reminder and incident) passed against it.

### In-game checks (two players with this build, in a party, Lost Kitty on)
1. Start a map: both see each other as "Preparing to travel", then "In the right zone"/"On the way" after teleporting. Teleporting and loading show as such, never as lost.
2. One player stays in another zone for more than 3 minutes: red "Wrong zone" with a timer on both screens; that player gets one chat notice and the help box on the Party tab. Host clicks Remind: the player gets the reminder in chat.
3. That player travels over: "Lost kitty reunited" (playful messages), and "Lost Kitty of the Night" appears.
4. Both in the zone but different instances (an instanced zone): orange "Wrong instance", red after 2 minutes. (Needs 3 players to have a majority, or the host's instance wins a 1–1 tie.)
5. Turn off "Share my zone": the other player sees you as "Location unknown", never lost. Turn on "Share my distance": "At the treasure" works for you on their screen.
6. Debug window, Capability: "Travel actions (Teleport/Return): …" lists the action ids found.

### Known limitations
- Instance comes only from LootKitty reports; players without LootKitty can't be in the "wrong instance", and their busy states aren't known (they get the plain grace period).
- A teleport is recognised by the cast (Teleport/Return by English name in the Action sheet); other ways of travel (Aethernet, mounts, NPCs) count as loading/moving and get the normal grace period.

## Phase 5 — Door Democracy, Lucky/Unlucky Kitty (built 2026-12-06; relay redeploy and in-game check pending)

### Done
- Game data verified 2026-12-06 with a read-only Lumina dump of the installed game: treasure dungeons = `ContentFinderCondition` rows of ContentType 9 "Treasure Hunt" (10 dungeons, Aquapolis to Vault Oneiron); `LogMessage` 3770 portal appeared, 6997 "[player] places a hand on the gate", 6974 "gate [left/right/middle] will not open", 6975/6976 "gate … begins to glow", 6998 "gate to the [2nd…final] chamber opens". Dalamud `IChatGui.LogMessage` gives the row id and the source player, so detection works in every client language and the door opener is credited.
- Core `Dungeon/`: decision points with 2–6 choices, six voting modes (majority, anonymous, map owner decides, random tie breaker, host decides, rotating door captain), synchronised timer, change your vote until it closes, vote result and actual door recorded separately, luck only for the door opener (or unattributed). `LuckStats`: successes/failures, rate, streaks, final chambers, portals from owned maps; awards Lucky/Unlucky Kitty, Door Whisperer/Disaster, Portal Magnet/Repellent with minimum samples (3 doors / 3 maps), neutral titles when teasing titles are off, players who left themselves out of rankings are skipped on every screen (`ranked` in the status).
- Protocol: `decision.open`, `vote.cast`, `decision.close`, `decision.cancel`, `decision.outcome` (logged); shared vectors; relay shape checks.
- Plugin: `DungeonService` (host records portal → Portal decision, entering a treasure dungeon → Inside dungeon, door outcomes with opener; votes and results announced in your own chat log), Door Democracy tab (vote buttons with counts, %, who voted, timer, winner, host's outcome form, door history, luck table and awards), Dashboard shows the top awards and an open vote. Settings: automatic dungeon recording, vote notices, default mode and timer.
- Tests: C# 215 + end-to-end with 8 clients (now with Lost Kitty and a door vote) against the new relay locally; relay 85.

### To do by the owner
- Redeploy the relay (`npx.cmd wrangler deploy` in `relay/`): door votes need it.

### In-game checks
1. Inside a treasure dungeon, host starts a vote; everyone sees it with the timer, votes, changes a vote; the result shows when the timer ends.
2. Someone opens a door: the outcome is recorded by itself, with the opener's name. `/lk debug` → Dungeon shows the raw messages (please send a copy: the gate number's parameter index is not verified yet).
3. A portal appears after the coffer: the map shows "Portal opened" and the state goes to Portal decision; entering it goes to Inside dungeon.
4. Try each voting mode once; turn off teasing titles and check the awards' neutral names.

### In-game results (2026-12-07, owner, solo)
- Check 3, first half passed: a portal appeared after the coffer and LootKitty recorded it correctly. The portal wasn't entered (solo test), so "entering it goes to Inside dungeon" and the door checks (1, 2) are still open for a party night.

### Known limitations
- Shifting dungeons (Altars, Oubliettes, Gymnasion) use a roulette, not gates: only the vote and manual outcome apply there.
- Players without LootKitty can't vote (the host can record their door by hand).
- Other titles from the spec (Treasure Goblin, Gil Gremlin, Gambler Supreme…) need loot and gil tracking: Phase 6. (Treasure Goblin and Gil Gremlin done in Phase 6.)

## Fixed: cross-world parties (2026-12-06, reported by the owner)
- Symptom: a friend from another world in the party saw nothing; the host's session stayed 1/8. Cause: in a cross-world party Dalamud's `IPartyList` is empty, so the session was never registered for the party and the friend never looked it up.
- Fix: `PartySessionService` reads the party from FFXIVClientStructs `InfoProxyCrossRealm` when `IPartyList` is empty (fields checked by reflection on the installed assembly). "Add everyone in my party" uses the same list. Needs an in-game check with the cross-world friend.
- Still cross-world: Lost Kitty can't read the zone of party members without LootKitty (players with LootKitty report their own).

## Phase 6 — Economy, leaderboards, recap (built 2026-12-07; relay redeploy and in-game check pending)

### Done
- Verified first:
  - Dalamud `IGameInventory` (reflection on the installed Dalamud.dll): `InventoryChanged` gives each frame's added/removed/changed items (`BaseItemId`, `Quantity`, `IsHq`, old state); moves, splits and merges are separate events.
  - Game data (Lumina): `Item` 1 = Gil, `IsUntradable`, `ItemSearchCategory` (0 = not on the market board); `TreasureHuntRank.ItemName` = the timeworn map item; `World.DataCenter`.
  - Universalis: live responses for several items (`items`, `minPriceNQ/HQ` with 0 for none, `recentHistory` with `pricePerUnit`, `quantity`, `hq`, `timestamp` in s, `lastUploadTime` in ms), up to 100 ids per request, world or data center names. Rate limit from docs.universalis.app: 25 req/s, 8 connections.
- Core `Economy/`:
  - Loot and cost records: detected or manual, removable, corrections, recorded sales.
  - `LootDetector`: only items that arrive in the player's own inventory at a treasure map count: near the spot, inside its dungeon, or in a treasure state, plus 3 minutes for loot rolls. Purchases (items in, gil out) and vendor sales (items out, gil in) are ignored. A teleport's cost is the gil that left within 60 s of a Kitty Express teleport, up to the listed fee (tickets and discounts included).
  - `PriceBook`: lowest listing, recent median or average, manual prices (always win), world or data center. HQ falls back to NQ (said so). Cached 30 min, failed items retried after 5 min, at most 100 ids per request.
  - `ProfitCalculator`: direct gil, sales, estimated value, map, teleport and other costs. Realized and estimated are separate. Per player, map, map type and dungeon; per map and per hour (sessions of 10 min or more). Unpriced and not valued items are counted, never treated as zero.
  - `Leaderboards`: 14 categories, periods (current session, today, week, month, all time), map type and player filters, sample sizes, rates need 3 maps or doors, ties share a rank. Unranked players never appear; simulated sessions only on the current-session board.
  - `EconomyAwards`: Treasure Goblin, Gil Gremlin.
  - `Recap`: a Discord text with event-based jokes that can be turned off.
- Sync:
  - Ops `loot.add`, `loot.update`, `expense.add`, `expense.update`. A player records their own; the host records for anyone; every client checks who may correct, the same way.
  - Each player's LootKitty records only its own inventory, so nothing is counted twice.
  - With "Share my loot" off, records stay on the PC (`PrivateLoot`, `PrivateExpenses`, never shared state, kept through a relay reset). They are published one at a time when sharing is turned on, and also when a local session becomes multiplayer.
  - Relay shape checks; shared vectors.
- Plugin:
  - `EconomyService`: inventory events, treasure context, Kitty Express teleport costs, publishing, and Universalis (one request at a time, at least 3 s apart, User-Agent `LootKitty/version`, only with the setting on).
  - Profit Tracker tab: options, summary, tables, loot list with edit (quantity, sale, own price) and remove, costs and map prices, add loot by hand with item search, copy recap.
  - Leaderboards tab.
  - Session History: recap per session with a copy button.
  - Dashboard: estimated profit and money awards.
  - Settings: Loot and profit section, "Jokes in the recap".
  - `/lk recap` opens the running session's recap.
- Dashboard door vote (owner's request): the open vote is shown about three times larger, with large vote buttons, and the result stays for a minute.
- Tests: C# 235 (including the 8-client end-to-end with loot, against the relay locally), relay 104.

### To do by the owner
- Redeploy the relay (`npx.cmd wrangler deploy` in `relay/`): sharing loot needs it.

### In-game results (2026-12-07, owner)
- Coffer loot recorded by itself: 3,430 gil and 4 kinds of items (HQ seen), tied to the Ophiotauroskin map. So gil changes do arrive as inventory events.
- Kitty Express teleport and the Dashboard door vote work.

### In-game checks
1. Open a coffer: `/lk debug` → Loot shows an "Inventory:" line, and the Profit Tracker lists the gil and items you received. Please send the Loot lines: whether gil changes come through as inventory events is not verified yet.
2. Buy something from a vendor near the coffer: it is not recorded ("looks like a purchase").
3. Teleport with Kitty Express: a Teleport cost appears with the gil you actually paid (debug → Profit).
4. Turn on Universalis: values appear with their basis; try each pricing method and world/data center.
5. Two players, one with "Share my loot" off: the other doesn't see that player's loot. Turn it on: the loot appears for both.
6. End the session: Session History → Recap → Copy; paste into Discord.

### Known limitations
- Loot counts at a treasure map: within 40 yalms of the spot (once its location is known), inside the dungeon, in a treasure state, or within 3 minutes after. Anything else you receive there (a trade, mail) would count too; remove it with one click.
- Teleport costs are recorded only for Kitty Express teleports.
- Leaderboards come from this PC's history. A private group board on the relay is not built (optional in the plan). The dungeon filter is covered by map type, which decides the dungeon.
- Values of past loot use today's prices.
- Not built yet: Gambler Supreme, Professional Floor Inspector, Certified Bad Influence, RNG's Favorite Kitty (no recorded data for them yet).

## Phase 7 — Overlay, notices, reliability, privacy (built 2026-12-07; released as 0.5.0.0 for testing; in-game check pending)

### Done
- Compact overlay (`OverlayWindow`, `/lk overlay`, header button, Settings → Overlay). What it shows comes from the shared session (`Core/Overlay/OverlayModes`):
  - Travel: Kitty Express in compact form (destination, teleport, flag, arrivals).
  - Treasure: the current map, its status, doors opened, session progress, this map's loot.
  - Vote: the dashboard vote panel at 1.6× (votes right on the overlay); the result stays a minute, and the panel stays until the door is recorded.
  - After a map: its rewards and tonight's estimated profit, then travel. Three minutes after the map is marked done (also while still inside the dungeon).
  - Movable, resizable, Lock button, opacity. Hidden in cutscenes and other duties (treasure content never counts as another duty), optionally in combat and without a session. It never opens anything by itself; closing it is remembered.
- Notices: every chat notice goes through one `Notifier` (Core `NoticeQueue`): local chat only, one line every 2 s at most, repeats dropped per key, a backlog of 4 at most (oldest dropped). Host reminders show even with notices off.
  - New: arrivals ("The treasure train is waiting for the remaining kitties (2/4 at the treasure)", then "All 4 kitties are at the treasure" only if someone waited), once per destination. Loot summary per map, 20 s after the map is marked done. Both can be turned off.
- Reliability: every game-event handler (framework update, zone change, chat log, inventory) runs through `Guard`, so an exception is logged (at most once a minute per handler, with a count) and the next event tries again. Universalis failures back off from 6 s up to 5 min, longer if Universalis sends Retry-After.
- Performance: the profit report is cached for 1 s (overlay, dashboard and Profit Tracker share it); item search caches the last query; progress bars are skipped with Reduced animation.
- Privacy: Settings → Privacy says what is shared right now, with "Stop sharing everything" (multiplayer, zone, distance, loot, Universalis off; the session continues on this PC) and "Delete session history" (two clicks; the running session is kept).
- Packaging: manifest `Changelog`, description and commands updated (version not bumped yet).
- Tests: C# 241 (+7: overlay modes through a night, notice queue, arrival notices, loot summary text, price retries, history deletion). No protocol change; relay unchanged.

### In-game checks
1. `/lk overlay`: move it, resize it, Lock, change opacity in Settings. Close it with the X and reload: it stays closed.
2. Map night: the overlay shows Kitty Express while travelling, the treasure at the coffer, the vote when a door vote opens (vote from it), and the rewards after the map is marked done.
3. Cutscene or another duty (a roulette): the overlay hides. Treasure dungeon: it stays.
4. Two players: the first one at the treasure sees "waiting for the remaining kitties", then "All 2 kitties are at the treasure" when the other arrives.
5. About 20 s after marking a map done: "Loot recorded: … from …".
6. Settings → Privacy: the summary matches your settings; Stop sharing everything turns them all off; Delete session history empties the History tab.

### Known limitations
- No icon yet (the manifest has no IconUrl).
- The overlay is one window; it doesn't split into separate travel/vote widgets.
- Multiplayer testing with 8 real players hasn't happened; the 8-client end-to-end test covers the relay.

## Fixed: relay used up the free plan (2026-12-07)
- Redeployed 2026-12-07 (loot ops live). Right after, creating sessions failed with 500: the relay log said "Exceeded allowed volume of requests in Durable Objects free tier" (100,000 a day, resets 00:00 UTC).
- Cause: in a room everybody had left, the host-migration alarm found nobody to hand over to and rescheduled itself every second until the 12 h idle clean-up (about 43,000 alarms per abandoned room). A room idle for 12 h with someone still connected did the same.
- Fix (relay/src/room.ts nextAlarm): host migration is only scheduled while someone is connected to take over; idle-but-connected rooms check hourly. 3 new relay tests (107 pass); typecheck clean; deployed 2026-12-07. Leftover rooms fix themselves at their next alarm.
- Multiplayer works again once the daily allowance resets (00:00 UTC). Then rerun the end-to-end test against the live relay.

- Done 2026-12-31: end-to-end test passed against the live relay.

## Audit fixes A1–A4 (released as 0.5.1.0 for testing 2026-12-31, see docs/AUDIT.md)
Long sessions can be joined, stop sharing continues locally, no lost changes after a reconnect, dead connections are replaced.

## Audit fixes A5–A9 and A11–A16 (released as 0.5.2.0 for testing 2026-12-31, see docs/AUDIT.md)
Start rejoins the party's session, characters keep their own session, dungeon entry and exit are recorded, relay joins are stricter, "What's new" window.

In-game checks:
1. Two players: one leaves the session, then presses Start. They are back in the same session (same code).
2. Join a session, switch character: it's set aside. Switch back: it reconnects.
3. Host: Next map, then enter the treasure dungeon without setting a state. The Dashboard says inside; after leaving, Next map works.
4. `/lk changelog` lists every version.

## Repeated audit, A17–A22 (released as 0.5.3.0 for testing 2027-01-01; see docs/AUDIT.md)

325 C# tests (with the eight-client run against a local relay) and 124 relay tests pass. Nothing checked in game yet. The
relay changed too (a member who was offline at the end gets the missed events, among others) and needs a redeploy; new and
old clients work with both versions.

In-game checks:
1. Log in with a session still running: nothing from the bags appears under Profit.
2. At a retainer while the party fights, or after the dungeon: nothing is added as loot. Treasure loot still is.
3. Dig up a map, decipher the next one of the same type before Next map: both are in the queue.
4. End the session after the last map without Next map: the tick box is there and the recap counts the map.
5. Log in on an alt with the main's session open: the alt's loot and maps stay out of it.
6. A roulette with a session running: nobody from the duty joins it.
7. Host at the title screen for over a minute: someone else becomes host; logging in again reconnects.
8. Map Queue tab: a queued map without a spot can be given one.

## Pending
- In-game check of the fixes: stop sharing mid-session, then add a map and end the session; pull the network cable for two minutes and see it reconnect.
