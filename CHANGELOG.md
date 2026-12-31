# Changelog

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
