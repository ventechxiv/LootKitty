# LootKitty sync protocol, version 1

The source of truth for the relay (`relay/`, TypeScript) and the client (`LootKitty.Core/Sync`, C#). Both test suites
run the vectors in `protocol/test-vectors.json` so the two sides cannot drift apart.

## Model: server-ordered event log

- The relay is the **authority on order and permission**. It accepts commands, checks who may send them, removes
  duplicates, stamps each accepted command with the next sequence number (`seq`) and the server time, stores it and
  broadcasts it to every member.
- Every client applies the **same events in the same order** with the same deterministic rules (`SessionOps`), so all
  clients end up with identical session state. A command the rules reject (e.g. an invalid state change) is rejected
  identically on every client.
- A client never changes shared state directly: it sends a command and applies it when the event comes back.
- Event ids that a client generates (map ids) are part of the command, so applying an event never invents ids.
- `destinationRevision` is part of the derived state, so a stale teleport button is detected the same way everywhere.

## Transport

- `POST /v1/sessions` with `{"name": "Map night"}` → `{"code": "K7QX2MPA", "sessionId": "<guid>"}`. About 20 per minute and
  address, then `429` (the address is only used as the counter's key).
- `GET /v1/sessions/{code}/ws` with WebSocket upgrade. Every frame is a single JSON object (UTF-8 text), except the
  keep-alive: the client sends the text `ping` and the relay answers `pong` without waking the room.
- Codes: 8 characters from `ABCDEFGHJKMNPQRSTUVWXYZ23456789`. The code is the access secret for the session.
  Clients ping every 30 s and reconnect when no frame at all arrived for 75 s.
- Limits: frames ≤ 16 KiB (`session.import` ≤ 64 KiB); ≤ 20 commands per 10 s per connection (`rate_limited`: the
  command was not refused; the client keeps it, paces itself to 18 per 11 s and sends it again); ≤ 8 players per
  session, counting players added by hand; rooms are deleted after 12 h without activity.

## Client → relay

`hello`, sent first on every connection:
```json
{ "v": 1, "type": "hello", "name": "Nyxxie", "world": "Lamia", "token": null, "lastSeq": 0 }
```
- `token` (from an earlier `welcome`) reconnects as the same member; an older socket of that member is closed. Without a
  valid token, a new member is created, unless a member with the same name and world exists: that member is taken over
  (with a new token) only if it has been disconnected for at least 60 s, otherwise `taken`. A player the host added by hand who joins
  with LootKitty becomes a member and no longer counts twice.
- `welcome.reset` is true when the token was not recognised, `lastSeq` is 0, or `lastSeq` is beyond the log (e.g. a
  room that was deleted and recreated).
- A connection belongs to one member: a second `hello` on it is `invalid`.
- Errors answering a `hello` (`not_found`, `full`, `taken`, `invalid`, `quota`) end the client's attempt; it does not retry.

`command`:
```json
{ "v": 1, "type": "command", "commandId": "<guid>", "op": "map.add", "args": { ... } }
```
`resync`, if a client sees a gap in `seq`; the relay answers with the missing `event` frames (duplicates are ignored by `seq`):
```json
{ "v": 1, "type": "resync", "lastSeq": 41 }
```

`status` and `nudge` (Lost Kitty, see "Travel status" below):
```json
{ "v": 1, "type": "status", "status": { "territory": 1191, "instance": 2, "distance": "Near", "flags": ["Teleporting"], "tracked": true, "stats": true } }
{ "v": 1, "type": "nudge", "to": "m2" }
```

## Relay → client

- `welcome`: `{ "type": "welcome", "memberId", "token", "hostId", "session": { "sessionId", "name", "createdUtc" }, "members": [Member], "reset": bool, "events": [Event] }`.
  `events` holds every event after the client's `lastSeq`. If `reset` is true, the client discards its copy and rebuilds from `events`, which then contains the full log.
  At most 128 KiB of events are in the `welcome`; the rest follow at once, in order, as normal `event` frames.
- `event`: `{ "type": "event", "seq": 42, "commandId": "<guid or null>", "actor": "<memberId or 'relay'>", "op": "...", "args": { ... }, "utc": "2026-12-06T21:00:00.000Z" }`
- `presence`: `{ "type": "presence", "hostId", "members": [Member] }`, where Member is `{ "memberId", "name", "world", "connected", "joinedUtc" }`. Presence is not stored and carries no `seq`.
- `status`: `{ "type": "status", "memberId", "status": Status, "utc" }`, another member's travel status. Not stored in the log, no `seq`.
- `nudge`: `{ "type": "nudge", "from": "<host memberId>", "utc" }`, sent only to the member the host reminded.
- `error`: `{ "type": "error", "commandId": "<guid or null>", "code": "forbidden|invalid|rate_limited|full|not_found|taken|too_large|quota", "message": "..." }`

## Operations

| op | Sent by | Args | Checked by relay |
|---|---|---|---|
| `session.import` | host | `{ "snapshot": SessionSnapshot }` | host only; once, before any other client op |
| `session.end` | host | `{}` | host only |
| `map.add` | anyone | `{ "id", "owner", "rankId", "mapType", "location": Location or null }` | owner must be the sender's name unless host; id unique |
| `map.remove` | owner / host | `{ "id" }` | known id; owner or host |
| `map.move` | host | `{ "id", "toIndex" }` | host only |
| `map.status` | owner / host | `{ "id", "status" }` | owner or host |
| `map.location` | owner / host | `{ "id", "location" }` | owner or host |
| `queue.mode` | host | `{ "mode" }` | host only |
| `queue.advance` | host | `{ "hostOverride": bool }` | host only |
| `state.set` | host | `{ "to", "force": bool, "reason" }` | host only |
| `participant.add` | host | `{ "name", "world" }` (player without LootKitty) | host only; name not blank and not in the session yet (`invalid`); room not full |
| `participant.remove` | host | `{ "key" }` | host only |
| `participant.move` | host | `{ "from", "to" }` | host only |
| `host.transfer` | host | `{ "memberId" }` | host only; target is a member. Stored and broadcast as `host.change` (with the commandId) |
| `member.join` | relay | `{ "memberId", "name", "world" }` | — |
| `member.leave` | relay / member | `{ "memberId" }` | a member may leave themselves |
| `host.change` | relay | `{ "memberId" }` | — |
| `decision.open` | host | `{ "id", "floor", "choices": [string], "mode", "seconds" }` | host only; 2–6 choices of ≤ 24 characters; known mode; floor 1–20; 0–300 s (0 = a door recorded without a vote) |
| `vote.cast` | anyone | `{ "id", "choice" }` | choice 0–5. Clients refuse it if the vote was cancelled, closed, or the event's `utc` is past the timer, so all agree |
| `decision.close` | host | `{ "id" }` | host only (closes voting early) |
| `decision.cancel` | host | `{ "id" }` | host only |
| `decision.outcome` | host | `{ "id", "actualChoice": int or null, "result": "Success|Failure", "selector": "Name@World" or null, "finalChamber" }` | host only; may be sent again to correct it. Luck counts only for `selector` |
| `lostkitty.incident` | host | `{ "key", "name", "kind": "WrongZone|WrongInstance|Reunion", "revision", "delaySeconds" }` | host only; known kind; revision ≥ 0; delay 0–86400 s. Clients record one per (key, revision, kind) |
| `loot.add` | player (own) or host | `{ "id", "player": "Name@World", "mapId" or null, "itemId", "name", "quantity", "hq", "trade": "Gil|Marketable|NotMarketable|Untradable", "inDungeon", "soldFor" or null, "source": "Detected|Manual", "removed", "utc" or null }` | GUID id; `player` is the sender unless the host sends it; item 1–10,000,000; name ≤ 64; quantity 1–999,999,999 (gil amount for `Gil`). Clients ignore a known id |
| `loot.update` | the record's player or host | `{ "id", "quantity", "soldFor" or null, "removed", "mapId" or null }` | shapes only; clients check who may correct it (the relay keeps no loot) |
| `expense.add` | player (own) or host | `{ "id", "player", "mapId" or null, "kind": "MapPurchase|Teleport|Other", "amount", "note", "source", "removed", "utc" or null }` | amount 0–999,999,999; note ≤ 80 |
| `expense.update` | the record's player or host | `{ "id", "amount", "note", "removed" }` | as above |

Host migration: if the host is disconnected for 60 s while another member is connected, the relay promotes the
connected member who joined earliest and emits `host.change`. If the host leaves (`member.leave`), the earliest-joined
remaining member is promoted at once.

Rules the relay applies to every command:
- A `commandId` already in the log is ignored (the client got the event through `welcome` or `resync`).
- After `session.end`, only `member.leave` is accepted (`invalid`).
- Before `session.import`, only `session.import` and `member.leave` are accepted (`invalid`).
- Map ids are never reused, even after `map.remove`. Clients derive the id of an auto-added map from
  session id, owner, map type and a count (starting at how many such maps the owner finished, skipping ids that are or
  were in the queue), so adding the same held map twice is one map and a removed map can be added again.
- At most 10,000 events per session (`quota`); after that only `session.end` and `member.leave` work. Start a new session.
- Client-side rules (allowed state changes, the 8-player cap, a map being run) are checked when applying, identically
  on every client: an event that fails there changes nothing anywhere.

Worked examples (event logs and the state every client derives): `apply` in `protocol/test-vectors.json`.

## Door Democracy

The relay only checks shapes and who may send what; the vote itself is worked out on each client from the log
(`Dungeon/DoorDecision.cs`, `Voting.Tally`): counts, who voted, time left from `openedUtc` + seconds (event times
come from the relay, so every client agrees), and the winner by mode. Majority and Anonymous: most votes, a tie has no
winner. RandomTieBreaker: a tie is decided by SHA-256 of `lootkitty-tie-v1|<decision id>`. MapOwnerDecides,
HostDecides, RotatingCaptain: the decider's vote (fixed when the vote opens; the captain passes to the next player in
party order), majority if they don't vote. Anonymous hides each player's choice on screen; the relay log still records
it. What actually happened is recorded separately (`decision.outcome`) and never changes the vote result.

## Travel status (Lost Kitty)

Each client reports where its player is, so the party panel can show who has arrived and who took a wrong turn.

- Status: `{ "territory": number|null, "instance": number|null, "distance": "Unknown|AtTreasure|Near|Far", "flags": [...], "tracked": bool, "stats": bool, "ranked": bool }`.
  Empty unless the player shares their zone. Flags: `Loading`, `Teleporting`, `Casting`, `InCombat`, `InCutscene`, `BoundByDuty`, `Occupied`, `InTreasureDungeon`.
- Privacy: `territory`/`instance` are null unless the player shares their zone; `distance` is a bucket (≤ 25 yalms,
  ≤ 150, farther) and only sent when the player shares position; never a position. `tracked: false`: the player opted
  out (shown as "location unknown", never lost). `stats: false`: no incidents are recorded for them. `ranked: false`: left out of awards and rankings on every screen.
- Clients send on change, at most every 5 s, plus every 60 s unchanged; the relay drops statuses that come faster than
  one per 2 s per connection. It passes on only the fields above (unknown flags and fields are removed; vectors:
  `status` in `protocol/test-vectors.json`) and keeps the latest one with the socket, so a member who connects later
  gets everyone's current status right after `welcome`. Statuses are never written to storage.
- `nudge`: host only (`forbidden`), to another active member (`invalid`), once per member per 60 s (`rate_limited`).
- The "lost" decision is made on each client (`LostKitty/LostKittyTracker.cs`): nobody is lost while loading,
  teleporting, casting, in combat, a cutscene or duty, still in a treasure dungeon, disconnected, with a status older than
  150 s, or within 180 s (wrong zone) / 120 s (wrong instance) of the destination changing or travel starting; and only
  while the session is Traveling or GatheringAtTreasure. The host records incidents with `lostkitty.incident`.

## Finding the party's session (no code)

All three are `POST` with a JSON body; `{partyKey}` is 64 lower-case hex characters.

- Party key = SHA-256 of `lootkitty-party-v1|<leader name>@<leader world>`; member hash = SHA-256 of
  `lootkitty-member-v1|<name>@<world>` (names as the game's party list shows them). The relay never sees names.
- `/v1/party/{partyKey}/register` `{ "code", "token", "roster": [memberHash, …] }`: only the current host of a live
  session (checked with its token). One entry per party; a different session can't replace a live entry (`409`) until
  it expires 15 minutes after the last refresh. The host refreshes every 5 minutes and when the roster or leader changes.
- `/v1/party/{partyKey}/lookup` `{ "member": memberHash }` → `{ "code" }` if there is a live entry and the hash is on
  its roster, else `404`. Clients ask every 20 s for 5 minutes after their party changed, then every minute until
  30 minutes, then every 3 minutes, and only while in a party without a session, and only after the player allowed
  multiplayer.
- `/v1/party/{partyKey}/unregister` `{ "code", "token" }`: the host; anyone once the session ended; anyone
  who was in it once it has no host (everybody left).
- A session that ended (`session.end`) accepts no more joins (`not_found`). A member reconnecting with their token still
  gets `welcome` with the events they missed, `session.end` included.

## Loot and profit

Each player's LootKitty records only its own player's loot, from that player's inventory changes at a treasure map,
so nothing is counted twice. Loot is sent only while the player has "Share my loot with the party" on; otherwise it
stays on that PC (`PrivateLoot`, `PrivateExpenses`, never part of the shared state) and is sent later, one record at a
time, if the player turns sharing on. Turned off, whatever wasn't sent yet stays on that PC. Market prices (Universalis) are looked up by each client and never sent; profit
is worked out on each client.

## Privacy

Sent: character name and world, session actions (maps, queue, votes), hashes of party members' names (directory), the travel status above (zone and instance
if zone sharing is on, a distance bucket if position sharing is on), and loot, gil and costs only if "Share my loot" is on. Never sent: chat, account data, other characters, movement history. Nothing is sent until the player accepts the one-time notice (or ticks "Allow
multiplayer sessions" in Settings). Name and world are not verified by the relay; the session
code is the access control.

Market prices are a separate, optional service: only with "Get market prices from Universalis" on, LootKitty asks
universalis.app for the item ids it needs, with the world or data center name. No character name is sent.
