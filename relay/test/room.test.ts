import { beforeEach, describe, expect, it } from "vitest";
import { Conn, NAME_TAKEOVER_MS, HOST_GRACE_MS, IDLE_DELETE_MS, IDLE_RECHECK_MS, MAX_EVENTS, NUDGE_MIN_MS, Room, StatusRecord } from "../src/room";
import { MemoryStore } from "../src/store";

class FakeConn implements Conn {
  memberId: string | null = null;
  open = true;
  frames: any[] = [];
  constructor(private readonly world: World) {}
  status: StatusRecord | null = null;
  setMember(id: string) { this.memberId = id; }
  setStatus(s: StatusRecord) { this.status = s; }
  send(text: string) { if (this.open) this.frames.push(text === "pong" ? text : JSON.parse(text)); }
  close() { if (!this.open) return; this.open = false; this.world.room.onClose(this); }
  take(type?: string) { const f = this.frames.filter((x) => !type || x.type === type); this.frames = []; return f; }
}

class World {
  now = Date.UTC(2026, 11, 6, 20);
  store = new MemoryStore();
  conns: FakeConn[] = [];
  room!: Room;
  tokens = 0;
  constructor() { this.reload(); }
  /** A new Room over the same storage: what happens when the Durable Object wakes from hibernation. */
  reload() {
    this.room = new Room(this.store, {
      now: () => this.now,
      newToken: () => `token-${++this.tokens}`,
      hash: async (t) => `h(${t})`,
      connections: () => this.conns.filter((c) => c.open),
    });
  }
  async connect(name: string, opts: { token?: string | null; lastSeq?: number; world?: string } = {}) {
    const c = new FakeConn(this);
    this.conns.push(c);
    await this.room.onMessage(c, JSON.stringify({ v: 1, type: "hello", name, world: opts.world ?? "Lamia", token: opts.token ?? null, lastSeq: opts.lastSeq ?? 0 }));
    return c;
  }
  async command(c: FakeConn, op: string, args: object, commandId = crypto.randomUUID()) {
    await this.room.onMessage(c, JSON.stringify({ v: 1, type: "command", commandId, op, args }));
    return commandId;
  }
}

const snapshot = (participants: { name: string; world: string }[] = [{ name: "Nyxxie", world: "Lamia" }]) => ({
  sessionId: "5e551011-0000-4000-8000-000000000001", name: "Map night", startedUtc: "2026-12-06T19:00:00Z", state: "Preparing",
  mode: "ManualOrder", currentEntryId: null, destinationRevision: 0, participants,
  queue: [{ id: "AAAAAAAA-0000-4000-8000-000000000001", owner: "Astraea" }],
});

describe("room", () => {
  let w: World;
  beforeEach(() => {
    w = new World();
    w.room.init("5e551011-0000-4000-8000-000000000001", "Map night");
  });

  it("a member whose socket vanished without a close is seen as gone after a restart", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([]) });
    const zoey = await w.connect("Zoey");
    host.open = false; // no onClose
    w.reload();
    expect(w.room.members.find((m) => m.memberId === "m1")!.disconnectedUtc).toBe(w.now);
    expect(w.room.members.find((m) => m.memberId === "m2")!.disconnectedUtc).toBeNull();
    w.now += HOST_GRACE_MS;
    w.room.alarm();
    expect(w.room.hostId).toBe("m2");
    expect(zoey.open).toBe(true);
  });

  it("one socket can only become one member", async () => {
    const host = await w.connect("Nyxxie");
    host.take();
    const hello = (name: string) => JSON.stringify({ v: 1, type: "hello", name, world: "Lamia", token: null, lastSeq: 0 });
    await w.room.onMessage(host, hello("Ghost"));
    expect(host.take("error")[0]).toMatchObject({ code: "invalid" });
    const two = new FakeConn(w);
    w.conns.push(two);
    await Promise.all([w.room.onMessage(two, hello("Zoey")), w.room.onMessage(two, hello("Ghost"))]);
    expect(w.room.members.map((m) => m.name)).toEqual(["Nyxxie", "Zoey"]);
  });

  it("an ended session only accepts leaving", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    await w.command(host, "session.end", {});
    host.take();
    await w.command(host, "queue.mode", { mode: "RoundRobin" });
    expect(host.take("error")[0]).toMatchObject({ code: "invalid" });
    await w.command(host, "member.leave", { memberId: "m1" });
    expect(host.open).toBe(false);
  });

  it("adding the same player twice doesn't use up places", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([]) });
    for (let i = 0; i < 9; i++) await w.command(host, "participant.add", { name: "Moogle", world: "Lamia" });
    expect(w.room.manualPlayers).toEqual(["Moogle@Lamia"]);
  });

  it("a full log can still be left and ended", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([]) });
    const zoey = await w.connect("Zoey");
    for (let seq = w.store.lastSeq() + 1; seq <= MAX_EVENTS; seq++) w.store.events.push({ seq, commandId: null, actor: "m1", op: "queue.mode", args: {}, utc: w.now });
    host.take();
    await w.command(host, "queue.mode", { mode: "RoundRobin" });
    expect(host.take("error")[0]).toMatchObject({ code: "quota" });
    await w.command(zoey, "member.leave", { memberId: "m2" });
    expect(zoey.open).toBe(false);
    await w.command(host, "session.end", {});
    expect(w.room.ended).toBe(true);
  });

  it("steady use is saved, so a restart doesn't make the room look idle", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([]) });
    for (let i = 0; i < 30; i++) { w.now += 30 * 60_000; await w.command(host, "queue.mode", { mode: "RoundRobin" }); }
    host.open = false;
    w.reload();
    expect(w.room.alarm()).not.toBeNull();
    expect(w.room.exists).toBe(true);
  });

  it("unknown room answers not_found", async () => {
    const empty = new World();
    const c = await empty.connect("Nyxxie");
    expect(c.frames[0]).toMatchObject({ type: "error", code: "not_found" });
    expect(c.open).toBe(false);
  });

  it("first member becomes host; welcome carries the log", async () => {
    const host = await w.connect("Nyxxie");
    const [welcome] = host.take("welcome");
    expect(welcome).toMatchObject({ memberId: "m1", hostId: "m1", reset: true, token: "token-1" });
    expect(welcome.events.map((e: any) => e.op)).toEqual(["member.join", "host.change"]);
    expect(welcome.events[0].utc).toBe("2026-12-06T20:00:00.000Z");
  });

  it("orders commands, broadcasts to everyone, ignores resent command ids", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    host.take(); zoey.take();
    const id = await w.command(zoey, "map.add", { id: "bbbbbbbb-0000-4000-8000-000000000002", owner: "Zoey", rankId: 18, mapType: "x", location: null });
    await w.command(zoey, "map.add", { id: "bbbbbbbb-0000-4000-8000-000000000002", owner: "Zoey", rankId: 18, mapType: "x", location: null }, id);
    const a = host.take("event"), b = zoey.take("event");
    expect(a).toEqual(b);
    expect(a).toHaveLength(1);
    expect(a[0]).toMatchObject({ seq: 5, commandId: id, actor: "m2", op: "map.add" });
  });

  it("refuses commands before the host shared the session", async () => {
    const host = await w.connect("Nyxxie");
    host.take();
    await w.command(host, "queue.mode", { mode: "RoundRobin" });
    expect(host.take()[0]).toMatchObject({ type: "error", code: "invalid" });
  });

  it("import registers hand-added players and map owners", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([{ name: "Nyxxie", world: "Lamia" }, { name: "Astraea", world: "Lamia" }]) });
    expect(w.room.manualPlayers).toEqual(["Astraea@Lamia"]);
    expect(w.room.mapOwners.get("aaaaaaaa-0000-4000-8000-000000000001")).toBe("Astraea");
    // Astraea installs LootKitty and joins: no longer counted twice.
    await w.connect("Astraea");
    expect(w.room.manualPlayers).toEqual([]);
  });

  it("caps the room at 8 players including hand-added ones", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([{ name: "Nyxxie", world: "Lamia" }, { name: "Hand", world: "Added" }]) });
    for (let i = 0; i < 6; i++) await w.connect(`P${i}`);
    const ninth = await w.connect("Late");
    expect(ninth.take()[0]).toMatchObject({ type: "error", code: "full" });
  });

  it("reconnect with token gets only missed events; same name without token while connected is taken", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    const { token } = zoey.take("welcome")[0];
    expect((await w.connect("Zoey")).take()[0]).toMatchObject({ type: "error", code: "taken" });
    zoey.close();
    await w.command(host, "queue.mode", { mode: "RoundRobin" });
    const back = await w.connect("Zoey", { token, lastSeq: 4 });
    const [welcome] = back.take("welcome");
    expect(welcome).toMatchObject({ memberId: "m2", reset: false });
    expect(welcome.events.map((e: any) => e.seq)).toEqual([5]);
  });

  it("a dropped player's place can't be claimed by name within a minute, but can after it", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    await w.connect("Zoey");
    host.close();
    const early = await w.connect("Nyxxie");
    expect(early.frames[0]).toMatchObject({ type: "error", code: "taken" });
    expect(early.open).toBe(false);
    w.now += NAME_TAKEOVER_MS;
    w.room.alarm();
    const back = await w.connect("Nyxxie");
    expect(back.take("welcome")[0]).toMatchObject({ memberId: "m1", hostId: "m2" }); // the host's role moved on
  });

  it("simultaneous joins can't duplicate a player or exceed 8", async () => {
    await w.connect("Nyxxie");
    await Promise.all(["Zoey", "Zoey", ...Array.from({ length: 10 }, (_, i) => `P${i}`)].map((n) => w.connect(n)));
    const names = w.room.members.map((m) => m.name);
    expect(names.length).toBe(8);
    expect(new Set(names).size).toBe(8);
    expect(w.conns.filter((c) => c.open).length).toBe(8); // refused sockets are closed
  });

  it("a socket closed while joining leaves no ghost member", async () => {
    const joining = w.connect("Nyxxie");
    w.conns[0].close();
    await joining;
    expect(w.room.members).toEqual([]);
  });

  it("a socket that never joined doesn't keep the room awake or alive", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    host.close();
    w.conns.push(new FakeConn(w));
    w.now += HOST_GRACE_MS;
    expect(w.room.alarm()! - w.now).toBeGreaterThan(60_000);
    w.now += IDLE_DELETE_MS;
    expect(w.room.alarm()).toBeNull();
  });

  it("splits a long log: a bounded welcome, then the rest in order", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    for (let i = 0; i < 40; i++) {
      w.now += 11_000;
      await w.command(host, "state.set", { to: "Traveling", force: false, reason: "x".repeat(10_000) });
    }
    const late = await w.connect("Late");
    const [welcome, ...rest] = late.frames.filter((f) => f.type === "welcome" || f.type === "event");
    expect(JSON.stringify(welcome).length).toBeLessThan(200 * 1024);
    expect(rest.length).toBeGreaterThan(0);
    const seqs = [...welcome.events, ...rest].map((e: any) => e.seq);
    expect(seqs).toEqual(Array.from({ length: w.store.lastSeq() }, (_, i) => i + 1));
  });

  it("resync resends events after lastSeq", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    host.take();
    await w.room.onMessage(host, JSON.stringify({ v: 1, type: "resync", lastSeq: 1 }));
    expect(host.take("event").map((e) => e.seq)).toEqual([2, 3]);
  });

  it("migrates the host after 60 s offline, to the earliest connected member", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    w.now += 1000;
    const zoey = await w.connect("Zoey");
    w.now += 1000;
    await w.connect("Lily");
    host.close();
    w.now += HOST_GRACE_MS - 1;
    w.room.alarm();
    expect(w.room.hostId).toBe("m1");
    w.now += 1;
    w.room.alarm();
    expect(w.room.hostId).toBe("m2");
    expect(zoey.take("event").at(-1)).toMatchObject({ op: "host.change", args: { memberId: "m2" }, actor: "relay" });
  });

  it("host leaving hands over at once; leaver's socket closes", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    await w.command(host, "member.leave", { memberId: "m1" });
    expect(host.open).toBe(false);
    expect(w.room.hostId).toBe("m2");
    expect(zoey.take("event").map((e) => e.op)).toEqual(["member.leave", "host.change"]);
  });

  it("host transfer is an event everyone applies", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    await w.connect("Zoey");
    host.take();
    await w.command(host, "host.transfer", { memberId: "m2" });
    expect(host.take("event")[0]).toMatchObject({ op: "host.change", args: { memberId: "m2" }, actor: "m1" });
    expect(w.room.hostId).toBe("m2");
  });

  it("rate limits 20 commands per 10 s per connection", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    host.take();
    for (let i = 0; i < 25; i++) await w.command(host, "queue.mode", { mode: "RoundRobin" });
    expect(host.take("error").filter((e) => e.code === "rate_limited")).toHaveLength(6); // import + 19 more fit
    w.now += 10_001;
    await w.command(host, "queue.mode", { mode: "ManualOrder" });
    expect(host.take("error")).toHaveLength(0);
  });

  it("rejects oversized and malformed frames", async () => {
    const host = await w.connect("Nyxxie");
    host.take();
    await w.room.onMessage(host, "not json");
    await w.room.onMessage(host, JSON.stringify({ v: 1, type: "command", commandId: "x", op: "queue.mode", args: { pad: "x".repeat(17 * 1024) } }));
    await w.room.onMessage(host, JSON.stringify({ v: 2, type: "hello" }));
    expect(host.take().map((f) => f.code)).toEqual(["invalid", "too_large", "invalid"]);
  });

  it("survives hibernation: state comes back from storage", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    await w.connect("Zoey");
    w.reload();
    expect(w.room.hostId).toBe("m1");
    expect(w.room.imported).toBe(true);
    await w.connect("Lily");
    expect(w.room.members.map((m) => m.memberId)).toEqual(["m1", "m2", "m3"]);
  });

  it("a room everybody left doesn't wake every second (free-plan request budget)", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    host.close();
    zoey.close();
    w.now += HOST_GRACE_MS;
    let wakes = 0;
    for (let next = w.room.alarm(); next !== null && wakes < 1000; next = w.room.alarm()) {
      wakes++;
      expect(next - w.now).toBeGreaterThan(60_000);
      w.now = next;
    }
    expect(wakes).toBeLessThan(5); // straight to the idle clean-up, then deleted
    expect(w.store.meta).toBeNull();
  });

  it("after the grace, a member who comes back gets the host at the next wake", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    host.close();
    zoey.close();
    w.now += HOST_GRACE_MS * 5;
    w.room.alarm();
    const back = await w.connect("Zoey", { token: "token-2" });
    const next = w.room.nextAlarm()!;
    expect(next - w.now).toBeLessThanOrEqual(1000);
    w.now = next;
    w.room.alarm();
    expect(w.room.hostId).toBe("m2");
    expect(back.open).toBe(true);
  });

  it("idle but still connected: checks hourly, not every second", async () => {
    const host = await w.connect("Nyxxie");
    w.now += IDLE_DELETE_MS + 1;
    expect(w.room.alarm()! - w.now).toBeGreaterThanOrEqual(IDLE_RECHECK_MS);
    expect(host.open).toBe(true);
  });

  it("deletes the room after 12 h idle with nobody connected", async () => {
    const host = await w.connect("Nyxxie");
    host.close();
    w.now += IDLE_DELETE_MS;
    expect(w.room.alarm()).toBeNull();
    expect(w.store.meta).toBeNull();
  });
});

describe("room: ended sessions and host check", () => {
  it("refuses joins after session.end and reports the host token", async () => {
    const w = new World();
    w.room.init("5e551011-0000-4000-8000-000000000001", "Map night");
    const host = await w.connect("Nyxxie");
    const { token } = host.take("welcome")[0];
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    const zoeyToken = zoey.take("welcome")[0].token;
    expect(await w.room.isHost(token)).toBe(true);
    expect(await w.room.isHost(zoeyToken)).toBe(false);
    await w.command(host, "session.end", {});
    expect(w.room.ended).toBe(true);
    expect(await w.room.isHost(token)).toBe(false);
    const late = await w.connect("Lily");
    expect(late.take()[0]).toMatchObject({ type: "error", code: "not_found" });
  });

  it("a member who was offline when it ended gets what they missed", async () => {
    const w = new World();
    w.room.init("5e551011-0000-4000-8000-000000000001", "Map night");
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot([]) });
    const zoey = await w.connect("Zoey");
    const { token } = zoey.take("welcome")[0];
    const lastSeq = w.store.lastSeq();
    zoey.close();
    await w.command(host, "queue.mode", { mode: "RoundRobin" });
    await w.command(host, "session.end", {});
    const back = await w.connect("Zoey", { token, lastSeq });
    expect(back.take("welcome")[0].events.map((e: any) => e.op)).toEqual(["queue.mode", "session.end"]);
    w.now += NAME_TAKEOVER_MS * 2;
    back.close();
    expect((await w.connect("Zoey", { token: "wrong" })).take()[0]).toMatchObject({ type: "error", code: "not_found" });
  });

  it("lets the last player take the session out of the directory after leaving", async () => {
    const w = new World();
    w.room.init("5e551011-0000-4000-8000-000000000001", "Map night");
    const host = await w.connect("Nyxxie");
    const { token } = host.take("welcome")[0];
    await w.command(host, "session.import", { snapshot: snapshot([]) });
    const zoey = await w.connect("Zoey");
    await w.command(host, "member.leave", { memberId: "m1" });
    expect(await w.room.canUnregister(token)).toBe(false); // Zoey hosts it now
    await w.command(zoey, "member.leave", { memberId: "m2" });
    expect(await w.room.canUnregister(token)).toBe(true);
    expect(await w.room.canUnregister("someone else")).toBe(false);
  });
});

describe("lost kitty", () => {
  let w: World;
  const send = (c: FakeConn, frame: object) => w.room.onMessage(c, JSON.stringify({ v: 1, ...frame }));
  beforeEach(async () => {
    w = new World();
    w.room.init("5e551011-0000-4000-8000-000000000001", "Map night");
  });

  it("passes on cleaned travel statuses to the others and to late joiners", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    host.take(); zoey.take();
    await send(zoey, { type: "status", status: { territory: 1191, instance: 2, distance: "Near", flags: ["Teleporting", "Hacking"], position: [1, 2, 3] } });
    const [frame] = host.take("status");
    expect(frame).toMatchObject({ memberId: "m2", status: { territory: 1191, instance: 2, distance: "Near", flags: ["Teleporting"], tracked: true, stats: true, ranked: true } });
    expect(frame.status.position).toBeUndefined();
    expect(zoey.take("status")).toEqual([]); // not echoed

    // Too soon: dropped. After 2 s: passed on.
    await send(zoey, { type: "status", status: { territory: 129, instance: 0, flags: [] } });
    expect(host.take("status")).toEqual([]);
    w.now += 2_000;
    await send(zoey, { type: "status", status: { territory: 129, instance: 0, flags: [] } });
    expect(host.take("status")[0].status.territory).toBe(129);

    const lily = await w.connect("Lily");
    const statuses = lily.take("status");
    expect(statuses).toHaveLength(1);
    expect(statuses[0]).toMatchObject({ memberId: "m2", status: { territory: 129 } });
  });

  it("refuses malformed statuses", async () => {
    const host = await w.connect("Nyxxie");
    host.take();
    await send(host, { type: "status", status: { territory: -1 } });
    expect(host.take("error")[0]).toMatchObject({ code: "invalid" });
    await send(host, { type: "status", status: "here" });
    expect(host.take("error")[0]).toMatchObject({ code: "invalid" });
  });

  it("only the host nudges, one member at a time, once a minute", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    const lily = await w.connect("Lily");
    host.take(); zoey.take(); lily.take();

    await send(zoey, { type: "nudge", to: "m3" });
    expect(zoey.take("error")[0]).toMatchObject({ code: "forbidden" });
    await send(host, { type: "nudge", to: "m2" });
    expect(zoey.take("nudge")[0]).toMatchObject({ from: "m1" });
    expect(lily.take("nudge")).toEqual([]);
    await send(host, { type: "nudge", to: "m2" });
    expect(host.take("error")[0]).toMatchObject({ code: "rate_limited" });
    await send(host, { type: "nudge", to: "m3" });
    expect(lily.take("nudge")).toHaveLength(1);
    w.now += NUDGE_MIN_MS;
    await send(host, { type: "nudge", to: "m2" });
    expect(zoey.take("nudge")).toHaveLength(1);
    await send(host, { type: "nudge", to: "m9" });
    expect(host.take("error")[0]).toMatchObject({ code: "invalid" });
  });

  it("logs incidents from the host only", async () => {
    const host = await w.connect("Nyxxie");
    await w.command(host, "session.import", { snapshot: snapshot() });
    const zoey = await w.connect("Zoey");
    host.take(); zoey.take();
    const incident = { key: "Zoey@Lamia", name: "Zoey", kind: "WrongZone", revision: 3, delaySeconds: 200 };
    await w.command(zoey, "lostkitty.incident", incident);
    expect(zoey.take("error")[0]).toMatchObject({ code: "forbidden" });
    await w.command(host, "lostkitty.incident", incident);
    expect(zoey.take("event")[0]).toMatchObject({ op: "lostkitty.incident", args: incident });
  });
});
