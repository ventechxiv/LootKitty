# LootKitty

*Find treasure. Make gil. Blame the kitty.*

A Dalamud plugin for treasure map nights with your party. **Testing build (0.5.3.0)**: expect rough edges, and please
report what you find.

## Install (testers)

1. In game: `/xlsettings` → **Experimental** → **Custom Plugin Repositories**, add
   `https://raw.githubusercontent.com/ventechxiv/DalamudPlugins/main/repo.json`, tick **Enabled**, **Save and Close**.
2. `/xlplugins` → **All Plugins** → search **LootKitty** → **Install**.
3. `/lk` opens the window.

If you loaded a test zip as a dev plugin before, remove it first (`/xlsettings` → Experimental → Dev Plugin Locations).

## What works

- **Map queue that fills itself.** Decipher a map and it's added; open it from Key Items once and the exact spot is read
  from the map window. Queue modes: manual order, round robin, random, zone optimised, owner priority.
- **Kitty Express.** The nearest unlocked aetheryte to the treasure, a one-click teleport (only when you click), and the
  map flag once you arrive.
- **Party sessions.** In a party, start a session: party members with LootKitty join it automatically and their maps
  appear in the shared queue. The host orders the queue and moves the party on. A session code works for anyone outside
  the party.
- **Lost Kitty.** Who is at the treasure, who is on the way and who took a wrong turn (wrong zone or instance), with
  generous grace periods so nobody is "lost" while loading, teleporting or fighting. The host can send a reminder; a
  lost kitty gets the Kitty Express buttons to catch up. Lost Kitty of the Night.
- **Door Democracy.** Vote on treasure dungeon doors with a shared timer and six voting modes; you still open the door
  yourself. Doors, portals and who opened what are recorded (from the game's own messages where possible), with Lucky
  and Unlucky Kitty awards. Just for fun: nobody can change the odds.
- **Profit Tracker.** Items and gil that arrive in your inventory at a treasure map are recorded by themselves
  (never items you only saw in the loot list; purchases and vendor sales are ignored), plus what Kitty Express teleports
  actually cost you. Add map prices, sales and corrections by hand. Optional market prices from Universalis (lowest
  listing, recent median or average, your world or data center, or your own prices). Realized gil and estimates are
  always shown apart. Profit per player, map, map type and dungeon, per map and per hour. Treasure Goblin and Gil Gremlin.
- **Leaderboards.** Current session, today, this week, this month or all time, by map type or player: maps, portals,
  doors, streaks, final chambers, gil, loot value, profit, best drop, Lost Kitty. Rates show their sample size. Only the
  sessions on your PC; no public board.
- **Recap.** A map-night summary ready to paste into Discord, from the Profit Tracker or any session in history.
- Session history, what's new in each version (`/lk changelog`), debug window (`/lk debug`).
- **Compact overlay** (`/lk overlay`). One small window that shows what matters right now: where to go and the
  teleport button, the treasure, the door vote (vote right there), or the rewards of the map you just finished. Lockable,
  see-through, hides in cutscenes and other duties.
- **Chat notices** in your own chat log only: next stop, arrivals, door votes, loot per map. Never more than one every
  two seconds; each kind can be turned off.

Settings → Privacy shows what is shared right now, with one button to stop sharing everything and one to delete your
session history.

LootKitty never moves, fights, digs, opens doors or rolls loot for you.

## What gets sent (multiplayer)

Nothing until you accept the one-time notice (Settings can turn it off again). Then, in a party without a session, only
hashed names, to ask whether your party has one. While you're in a session:
your character name and world, what you do in the session (maps, queue, state, votes), the name and world of players you add by hand as host, hashed names of your party so only
they can find the session, and for Lost Kitty your zone, instance and whether you're loading/teleporting/busy (can be
turned off) plus, only if you turn it on, a rough distance to the treasure (at it, near, far). Never chat, account data,
your other characters, your position or where you walk. Your loot, gil and costs are sent only if you turn on "Share my
loot with the party". Market prices: only with "Get market prices from Universalis" on, item ids and your world or data
center name go to universalis.app (no character name). The relay is a small
Cloudflare Worker (`relay/`); the protocol is in `docs/protocol.md`.

## Testing checklist

See `docs/PROGRESS.md` ("In-game checks"). Most useful right now:
1. In a party, one player starts a session; the others should join by themselves within about 20 seconds.
2. Everyone's deciphered map should show up in everyone's queue.
3. Cross-world parties: the automatic join should now work (fixed after a report); please confirm.
4. Lost Kitty: one player waits in another zone for 3+ minutes; both should see "Wrong zone", and reaching the zone
   shows "Lost kitty reunited".
5. Profit Tracker: open a coffer and check that the gil and items you received appear (and nothing you didn't get).
   Teleport with Kitty Express and check the teleport cost matches what you paid.

Report problems with what you did, what you expected, and what happened; `/lk debug` → Copy helps.

## Build

.NET 10 SDK, `Dalamud.NET.Sdk/15.0.0`.
- `dotnet build LootKitty.slnx` · `dotnet test LootKitty.slnx`
- Relay: `cd relay; npm install; npm test`. Deploying: `docs/relay-deploy.md`.
- A Release build produces `src/LootKitty.Plugin/bin/Release/LootKitty/latest.zip`.

## Licence

[MIT](LICENSE).
