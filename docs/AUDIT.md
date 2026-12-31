# LootKitty audit log

## 2026-12-31: A5–A9 and A11–A16 fixed (released as 0.5.2.0 for testing, not tested in game)

| # | Fix |
|---|---|
| A5 | Start joins the party's session even if the player left it before, unless that session is known to be over. If the lookup fails twice, the session starts on this PC only and says so, instead of making a second shared one. |
| A6 | Registration is tried at once when the session or party changes, otherwise a minute after a failure (`PartyRegistration`). The host is told once when the party already has another session. |
| A7 | A multiplayer session belongs to the character that joined it. With another character logged in it is set aside (`parked/`) and comes back when its own character logs in. This also stops two clients on different characters replacing each other. |
| A8 | Entering a treasure dungeon counts from any travel or treasure state. When the host leaves the dungeon the state becomes "recording rewards", so Next map works. |
| A9 | The retry delay resets only after a `welcome`. A full log ends joining with a message. "Stop joining" was added for a session whose host never shares it. |
| A11 | Relay: only sockets that joined count as connected; refused ones are closed. |
| A12 | Relay: all waiting in `hello` happens before the checks, so simultaneous joins can't duplicate a player or exceed 8. |
| A13 | Relay: a place can be claimed by name only after 60 s offline. About 20 new sessions a minute per address (Cloudflare rate limit binding). |
| A14 | Unexpected errors are logged and the connection is tried again. |
| A15 | Dashboard hint reworded. |
| A16 | `CHANGELOG.md` shipped in the plugin, "What's new" window after an update, `/lk changelog`. |

Relay deployed 2026-12-31 (A11–A13 and the A1 split log). The eight-client test passed against it afterwards.

Found while rereading the A7 fix, and fixed: an old set-aside copy could have replaced a finished session's history file; a
restored session could connect for a moment as the wrong character; a set-aside session stayed hidden behind a local one.

Evidence: 268 C# tests, including the eight-client test against the new relay on this PC; 112 relay tests; typecheck and Release
build clean. New-session limit on the local relay: 20 of 30 accepted, then 429. A deploy dry run accepts the limit.
Connection probes on the new relay: 30 of 30 offline records arrived, a 367-event late join, stop sharing and a dead link all fine. The twin
probe still shows two connections replacing each other: it uses one character twice, below the plugin code that has the A7 check.
The plugin-side parts of A5, A7 and A8 (Start, character switch, zone change) have no automated test; only the Core parts do.

Still possible:
- Names aren't verified. Someone with the code can claim a place that has been offline for a minute, and someone who knows a leader's name could register a session for that party.
- Two game clients on the same settings folder still share one saved-session file, so after a restart only one of them reconnects by itself.
- The new-session limit is approximate and per Cloudflare location. The free plan accepted it at deploy; that it refuses extra sessions was seen on the local relay only.

## 2026-12-31: A1–A4 fixed (released as 0.5.1.0 for testing; relay deployed later that day, not tested in game)

| # | Fix |
|---|---|
| A1 | The client accepts frames up to 16 MB, which works with the relay as deployed. The relay now puts at most 128 KiB of events in the `welcome` and sends the rest as `event` frames; once deployed, 0.5.0.0 clients can join long sessions too. Relay events are saved to disk together, at most once a second (this also covers A10). |
| A2 | Turning multiplayer off (button or setting) leaves the relay session and turns this PC's copy into a local session, including changes still waiting to be sent. If the player was host, the next player takes over. To rejoin: end the local session and use the code. A saved session found with multiplayer off is converted the same way. |
| A3 | Commands are paced to 18 per 11 s, and a `rate_limited` command is kept and sent again. Also fixed: a host reconnecting before the first share was confirmed sent an empty session ahead of the real one. |
| A4 | Pings go out every 30 s whatever else is sent. No frame for 75 s, or a failed send, makes a new connection. |

Evidence: 253 C# tests (11 new, plus the eight-client test against the new relay locally), 108 relay tests (1 new), typecheck and plugin
build clean. The audit probe against both the new and the previous relay version: 30 of 30 offline records arrived; a late join with a 2 MB log worked;
stop sharing continued locally and the other player became host; a silent link was replaced.
A first run of all checks at once timed out on the new local relay (it was starting up; connections took 45 s); each passed when run on its own.
A5–A9 and A11–A16 are still open.

## 2026-12-31: full audit of 0.5.0.0 before a five-player test

Scope: sync client, relay, session engine, travel, dungeon, loot and the main UI paths. Not reviewed line by line:
the leaderboard, profit and overlay panels, and the pricing/recap maths (covered by unit tests only).
No code was changed. Nothing here was tested in game.

**Reproduced** = production client code (`SyncSession`, `SyncConnection`, `WebSocketTransport`) run by a probe against the
relay on this PC (`wrangler dev`) or a fake dead link. **Read** = found by reading; not run.

### High

| # | Finding | Evidence |
|---|---|---|
| A1 | **Long sessions can't be joined.** A new joiner (or a player whose saved session was lost) gets the whole event log in one frame, but the client refuses frames over 256 KB and then reconnects forever. Players already in with their saved session catch up normally. | Reproduced with loot-heavy events: joined at 388 events (178 KB) and 516 (237 KB); failed at 694 and 946. |
| A2 | **"Stop sharing everything" freezes the session.** Also when multiplayer consent is turned off in Settings. The connection stops but the session stays a relay session, so every change is queued and none shows; End and Leave never finish and a new session can't start. The button's text ("Your session continues on this PC only") is wrong. Turning multiplayer back on reconnects and sends the queue. | Reproduced: loot reported OK but 0 shown; End left the session in Preparing with 2 commands pending. |
| A3 | **Changes are lost after a reconnect.** Everything pending is resent at once, the relay accepts 20 commands per 10 s, and a `rate_limited` command is dropped instead of retried. | Reproduced: 30 loot records made offline, 20 arrived, 0 pending. |
| A4 | **A dead connection still shows as online.** Pings go out but a missing `pong` is ignored, and a failed send doesn't trigger a reconnect. Lasts until the operating system reports the socket closed. | Reproduced with a fake link: online after 100 s of silence, and still online with no reconnect after a ping failed to send. |

### Medium

| # | Finding | Evidence |
|---|---|---|
| A5 | **Leaving and pressing Start makes a second party session.** `StartShared` skips a code already in `handledCodes`, so it creates a new session instead of rejoining. A failed lookup does the same. Rejoining needs the code. | Read |
| A6 | **Failed party registration retries about every second** instead of every minute: `UpdateRegistration` only honours the delay when `registered` is set. Follows from A5 (the relay answers "conflict"). Uses up to about 7,200 of the 100,000 daily Durable Object requests per hour per client. | Read |
| A7 | **Two game clients with the same saved session fight over it**: each replaces the other. Also, switching character mid-session keeps acting as the first character. | Reproduced: 8 + 8 connections in 15 s; the second client was treated as the first character. |
| A8 | **Dungeon entry isn't recorded unless someone sets the state by hand.** After "next map" the state is Traveling, and nothing moves it to Gathering or Combat automatically. Portal and dungeon-entry detection only change the state from those. Portal status, door votes, door results and loot still work. | Read (all `SetState` callers) |
| A9 | Backoff resets on connect rather than on `welcome`, so connect-then-drop repeats about every second. | Reproduced as part of A1 (10 connects in 12 s) |
| A10 | Each incoming travel status rewrites the whole session file on the game thread; may cause small hitches with a full party. | Read, not measured |

### Low

| # | Finding | Evidence |
|---|---|---|
| A11 | Relay: a socket that never became a member counts as "connected", so with an absent host the alarm can still repeat every second; refused sockets aren't closed by the relay. | Read |
| A12 | Relay: `hello` awaits hashing between its checks and adding the member, so simultaneous joins could duplicate a member or exceed 8. | Read |
| A13 | Someone with the code can take over a disconnected player's place by using their name. There is no limit on creating sessions. | Read |
| A14 | `SyncConnection.RunAsync` has no catch-all: an unexpected exception ends reconnecting silently. | Read |
| A15 | The Dashboard still says "Automatic detection arrives with Phases 2–5". | Read |
| A16 | No in-game "What's new" window or `CHANGELOG.md`, which the repo's CLAUDE.md requires of every plugin. | Read |

### Checked and fine

- Live relay, 2026-12-31: 242 C# tests passed, including eight clients sharing maps, votes and loot.
- Teleport and flag act only on a click (plus the optional flag after a clicked teleport) and refuse a stale destination.
- Travel status never contains a position, and is sent only with consent.

### Until this is fixed

- One person starts; everyone else waits to be joined automatically.
- If someone drops out, rejoin with the code instead of pressing Start.
- Don't press "Stop sharing everything" mid-session. If it happened, turn multiplayer back on in Settings.
- Start a fresh session after a long run, before the log gets big (about 550 loot-heavy events).
