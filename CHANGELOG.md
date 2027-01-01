# Changelog

## 0.5.3.0 — testing build (2027-01-01)

- **Your loot is safe:** leaving and rejoining a session, losing the connection or switching characters no longer loses loot
  and costs recorded on your PC (A17).
- **Logging in is not loot:** logging in during a session could record everything in your bags, and all your gil, as treasure
  loot. That can't happen any more (A17).
- **Only treasure counts as loot:** things from retainers, mail, crafting or trades no longer end up in a map's loot because
  the party was still fighting, or because the game closed inside a dungeon (A17).
- **Your next map shows up:** deciphering your next map before the host pressed Next map left it out of the queue (A17).
- **The last map counts:** ending the session now asks whether the map you were on is done, so it shows up in the recap and
  rankings without pressing Next map first (A17).
- **Host logged out?** A host sitting at the title screen no longer blocks the party: someone else takes over after a minute (A17).
- **Alts stay separate:** a session left open on your main no longer records what your alt does (A17).
- **Fill in a missing spot:** on the Map Queue tab the host can set the spot of a map that is already queued (A17).
- **Random order keeps its word:** Next map now goes to the map shown as up next (A17).
- **Duty Finder stays private:** strangers in a duty are no longer treated as your treasure party (A18).
- **You stay out when you leave:** LootKitty doesn't pull you back into a session you left. Pressing Start still does (A18).
- **Asks first, once:** nothing is sent before you allow multiplayer, and "Not now" is remembered (A18).
- **Maps:** a map you removed can be added again, and a portal marked by mistake can be taken back (A19).
- **Door votes:** an old vote no longer swallows the next map's first door, results aren't announced again after a reload, and
  the overlay doesn't go blank after a vote (A19).
- **Playing on without the server:** maps, portals and doors recorded while it can't be reached are kept and counted, also if
  you leave before it is back (A17).
- **Vote timers** are right even if your PC's clock is off (A20).
- **History and leaderboards:** players who left still count, "Leave me out of rankings" covers past sessions, prices load
  without a running session, and the Refresh button works (A22).
- **Teleport costs** are recorded even with loot recording off (A22).

## 0.5.2.0 — testing build (2026-12-31)

- **Start always means your party's session:** if you left or dropped out, pressing Start takes you back into it instead of
  making a second one. If LootKitty can't check for your party's session, it starts one on your PC only and says so (A5).
- **Another session in your party?** LootKitty now tells you, and stops asking the server about it every second (A6).
- **Switching characters:** a party session stays with the character that joined it. It's set aside when you log in as
  someone else and comes back when you return (A7).
- **Treasure dungeons are recorded by themselves:** entering one while the party was still marked as traveling now counts,
  and leaving it lets you move on to the next map (A8).
- **Joining:** you can stop joining while waiting for the host, and a full session log is explained instead of joining
  forever (A9).
- **Your place is safer:** nobody can take over a dropped player's place by name within the first minute (A13).
- **What's new:** this window opens once after an update. See every version with `/lk changelog` (A16).

## 0.5.1.0 — testing build (2026-12-31)

- **Long sessions can be joined**, however long they have been running (A1).
- **Stop sharing everything** leaves the party session and really does continue your session on this PC. If you were host,
  the next player takes over. To rejoin, end that session and use the code (A2).
- **Nothing gets lost after a disconnect:** changes made while disconnected all arrive when you reconnect. A big batch
  takes a few seconds (A3).
- **Dead connections are noticed** within about 75 seconds and made again (A4).
- **Fixed:** a host losing the connection just as a session started could lose the map queue.

## 0.5.0.0 — testing build (2026-12-07)

- **Compact overlay** (`/lk overlay`): travel, the treasure, the door vote or a map's rewards, whichever matters right now.
- **Chat notices** go through one quiet queue: arrivals, loot per map, votes.
- **Privacy:** a summary of what is shared, Stop sharing everything and Delete session history.
- Market prices wait longer when Universalis is busy.

## 0.4.0.0 — testing build (2026-12-07)

- **Profit Tracker, leaderboards and a recap** to paste into Discord.

## 0.3.0.0 — testing build (2026-12-06)

- **Door Democracy:** vote on treasure dungeon doors, with Lucky and Unlucky Kitty awards.
- **Cross-world parties** can join each other's session.

## 0.2.0.0 — testing build (2026-12-06)

- **Lost Kitty:** who is at the treasure, who is on the way and who took a wrong turn.
- **Fixed:** the map you hold is added to party sessions.

## 0.1.0.0 — testing build (2026-12-06)

- First test version: the shared map queue, Kitty Express and party sessions.
