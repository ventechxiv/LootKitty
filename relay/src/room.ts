// One multiplayer session: orders commands into an event log, checks permissions, keeps members and the host.
// No Cloudflare APIs here, so it runs in plain unit tests; the Durable Object (do.ts) supplies storage and sockets.

import { activeMembers, addedKey, check, cleanStatus, ErrorCode, MAX_PLAYERS, MemberInfo, playerCount, RoomView, TravelStatus } from "./rules";

export const MAX_FRAME = 16 * 1024;
export const MAX_IMPORT_FRAME = 64 * 1024;
/** Events in one `welcome`, in bytes; the rest of the log follows as `event` frames. Plugin 0.5.0.0 refuses frames over 256 KiB. */
export const MAX_WELCOME_EVENTS = 128 * 1024;
export const MAX_EVENTS = 10_000;
export const HOST_GRACE_MS = 60_000;
/** Without their token, a player gets their place back by name only after this long offline (by then the host's role has moved on). */
export const NAME_TAKEOVER_MS = 60_000;
export const IDLE_DELETE_MS = 12 * 60 * 60 * 1000;
export const IDLE_RECHECK_MS = 60 * 60 * 1000;
export const RATE_WINDOW_MS = 10_000;
export const RATE_MAX = 20;
/** Travel status reports: at most one per this many ms per connection; extra ones are dropped (the next one replaces them anyway). */
export const STATUS_MIN_MS = 2_000;
/** The host may remind the same member at most once per this many ms. */
export const NUDGE_MIN_MS = 60_000;

/** Last travel status of a connection, kept with the socket (it survives hibernation, never written to storage). */
export interface StatusRecord {
  status: TravelStatus;
  utc: number;
}

export interface Member extends MemberInfo {
  tokenHash: string;
  disconnectedUtc: number | null;
}

export interface StoredEvent {
  seq: number;
  commandId: string | null;
  actor: string;
  op: string;
  args: unknown;
  utc: number;
}

export interface Meta {
  sessionId: string;
  name: string;
  createdUtc: number;
  hostId: string | null;
  imported: boolean;
  nextMember: number;
  lastActivity: number;
  /** Set by session.end: nobody can join any more. */
  ended?: boolean;
}

/** Persistence used by the room. The Durable Object implements it with SQLite; tests with memory. */
export interface Store {
  loadMeta(): Meta | null;
  saveMeta(meta: Meta): void;
  loadMembers(): Member[];
  saveMember(m: Member): void;
  loadMaps(): Map<string, string>;
  saveMap(id: string, owner: string): void;
  loadManual(): string[];
  saveManual(keys: string[]): void;
  lastSeq(): number;
  appendEvent(e: StoredEvent): void;
  eventsAfter(seq: number): StoredEvent[];
  /** True if an event in the log came from this command (resends are ignored). */
  hasCommand(id: string): boolean;
  deleteAll(): void;
}

/** A WebSocket as the room sees it. `memberId` survives hibernation (the DO keeps it in the socket attachment). */
export interface Conn {
  memberId: string | null;
  setMember(id: string): void;
  status: StatusRecord | null;
  setStatus(s: StatusRecord): void;
  send(text: string): void;
  close(code: number, reason: string): void;
}

export interface Env {
  now(): number;
  newToken(): string;
  hash(token: string): Promise<string>;
  connections(): Conn[];
}

const iso = (ms: number) => new Date(ms).toISOString();

export class Room implements RoomView {
  private meta: Meta | null;
  members: Member[];
  mapOwners: Map<string, string>;
  manualPlayers: string[];
  private readonly rate = new WeakMap<Conn, number[]>();
  /** The last activity known to be in storage (not the one in memory: with steady use that would never be saved). */
  private savedActivity: number;
  private readonly lastNudge = new Map<string, number>();

  constructor(private readonly store: Store, private readonly env: Env) {
    this.meta = store.loadMeta();
    this.savedActivity = this.meta?.lastActivity ?? 0;
    this.members = store.loadMembers();
    this.mapOwners = store.loadMaps();
    this.manualPlayers = store.loadManual();
    // A socket can vanish without a close event (e.g. the relay was redeployed). Without a time of leaving, its member
    // would stay host and keep their place forever.
    for (const m of this.members) {
      if (m.left || m.disconnectedUtc !== null || this.isConnected(m.memberId)) continue;
      m.disconnectedUtc = env.now();
      store.saveMember(m);
    }
  }

  get exists() { return this.meta !== null; }
  get hostId() { return this.meta?.hostId ?? null; }
  get imported() { return this.meta?.imported ?? false; }
  get sessionId() { return this.meta?.sessionId ?? null; }
  get ended() { return this.meta?.ended ?? false; }

  /** True if `token` belongs to the current host of a live session (party directory registration). */
  async isHost(token: string): Promise<boolean> {
    if (!this.meta || this.meta.ended || !this.meta.hostId) return false;
    const hash = await this.env.hash(token);
    return this.members.some((m) => !m.left && m.memberId === this.meta!.hostId && m.tokenHash === hash);
  }

  /**
   * The host may take the session out of the party directory; so may anyone once it is over, and whoever was in it once
   * nobody hosts it any more (the last player leaves first and takes it out of the directory after that).
   */
  async canUnregister(token: string): Promise<boolean> {
    if (!this.meta || this.meta.ended) return true;
    if (this.meta.hostId) return this.isHost(token);
    const hash = await this.env.hash(token);
    return this.members.some((m) => m.tokenHash === hash);
  }

  /** Creates the room. False if it already exists (code collision: pick another code). */
  init(sessionId: string, name: string): boolean {
    if (this.meta) return false;
    const now = this.env.now();
    this.meta = { sessionId, name: name.slice(0, 64) || "Map night", createdUtc: now, hostId: null, imported: false, nextMember: 1, lastActivity: now };
    this.store.saveMeta(this.meta);
    return true;
  }

  async onMessage(conn: Conn, text: string): Promise<void> {
    if (!this.meta) {
      this.error(conn, null, "not_found", "No such session");
      conn.close(4404, "not found");
      return;
    }
    const size = new TextEncoder().encode(text).length;
    if (size > MAX_IMPORT_FRAME) return this.error(conn, null, "too_large", "Message too large");
    let msg: Record<string, unknown>;
    try {
      const parsed = JSON.parse(text);
      if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) throw new Error("not an object");
      msg = parsed;
    } catch {
      return this.error(conn, null, "invalid", "Not JSON");
    }
    if (msg.v !== 1) return this.error(conn, null, "invalid", "Unsupported protocol version");

    switch (msg.type) {
      case "hello":
        return this.hello(conn, msg);
      case "resync":
        if (!conn.memberId) return this.error(conn, null, "invalid", "Say hello first");
        for (const e of this.store.eventsAfter(Number(msg.lastSeq) || 0)) conn.send(this.eventFrame(e));
        return;
      case "status":
        return this.status(conn, msg);
      case "nudge":
        return this.nudge(conn, msg);
      case "command":
        if (size > MAX_FRAME && msg.op !== "session.import") return this.error(conn, str(msg.commandId), "too_large", "Message too large");
        return this.command(conn, msg);
      default:
        return this.error(conn, null, "invalid", "Unknown message type");
    }
  }

  onClose(conn: Conn): void {
    const m = conn.memberId ? this.members.find((x) => x.memberId === conn.memberId) : undefined;
    if (!m || m.left) return;
    // Another socket of the same member (a reconnect) may still be open.
    if (this.isConnected(m.memberId, conn)) return;
    m.disconnectedUtc = this.env.now();
    this.store.saveMember(m);
    this.presence(conn);
  }

  /** Host migration and idle cleanup. Returns when to run again (ms), or null when the room was deleted. */
  alarm(): number | null {
    if (!this.meta) return null;
    const now = this.env.now();
    if (now - this.meta.lastActivity >= IDLE_DELETE_MS && !this.anyoneConnected()) {
      this.store.deleteAll();
      this.meta = null;
      return null;
    }
    const host = this.members.find((m) => m.memberId === this.meta!.hostId);
    if (host && !host.left && !this.isConnected(host.memberId) && host.disconnectedUtc !== null && now - host.disconnectedUtc >= HOST_GRACE_MS) {
      this.pickHost(true, null);
    }
    return this.nextAlarm();
  }

  /**
   * When the room needs waking: host migration once the host's grace ends (only while someone is connected to take
   * over: a room everybody left has nobody to hand it to), else the idle clean-up. Every alarm counts against the
   * free plan's daily Durable Object requests, so this never returns a time that would just repeat every second.
   */
  nextAlarm(): number | null {
    if (!this.meta) return null;
    const now = this.env.now();
    const connected = this.anyoneConnected();
    let next = this.meta.lastActivity + IDLE_DELETE_MS;
    // Idle time is up but someone is still connected: look again in an hour, not every second.
    if (next <= now && connected) next = now + IDLE_RECHECK_MS;
    const host = this.members.find((m) => m.memberId === this.meta!.hostId);
    if (host && host.disconnectedUtc !== null && !this.isConnected(host.memberId)) {
      const graceEnds = host.disconnectedUtc + HOST_GRACE_MS;
      if (graceEnds > now || connected) next = Math.min(next, graceEnds);
    }
    return Math.max(next, now + 1000);
  }

  // ---- hello -------------------------------------------------------------------------------------------------------

  private async hello(conn: Conn, msg: Record<string, unknown>): Promise<void> {
    if (conn.memberId) return this.error(conn, null, "invalid", "Already said hello");
    const name = str(msg.name)?.trim() ?? "";
    const world = str(msg.world)?.trim() ?? "";
    if (!name || name.length > 32 || world.length > 32) return this.error(conn, null, "invalid", "Name required (32 characters at most)");
    const token = str(msg.token);
    const lastSeq = typeof msg.lastSeq === "number" ? msg.lastSeq : 0;
    // Everything that waits comes first: from here to the welcome nothing else can run in between, so two people joining
    // at the same moment can't both take the last place or the same name.
    const hash = token ? await this.env.hash(token) : null;
    const freshToken = this.env.newToken();
    const freshHash = await this.env.hash(freshToken);
    if (!this.env.connections().includes(conn) || conn.memberId) return; // gone, or a second hello got in first, while waiting
    // A member who was offline when it ended still gets what they missed, the end included.
    const missedTheEnd = hash !== null && activeMembers(this).some((m) => (m as Member).tokenHash === hash);
    if (!this.meta || (this.meta.ended && !missedTheEnd)) {
      this.error(conn, null, "not_found", "That session has ended");
      conn.close(4404, "ended");
      return;
    }
    const now = this.env.now();
    const newEvents: StoredEvent[] = [];

    let member: Member | undefined;
    if (hash) {
      member = activeMembers(this).find((m) => (m as Member).tokenHash === hash) as Member | undefined;
    }
    const known = member !== undefined;
    let newToken: string | null = null;

    if (!member) {
      const same = activeMembers(this).find((m) => m.name === name && m.world === world) as Member | undefined;
      if (same) {
        if (this.isConnected(same.memberId)) return this.refuse(conn, "taken", "That character is already connected to this session");
        if (same.disconnectedUtc !== null && now - same.disconnectedUtc < NAME_TAKEOVER_MS)
          return this.refuse(conn, "taken", "That character dropped out less than a minute ago; try again in a minute");
        member = same;
        newToken = freshToken;
        member.tokenHash = freshHash;
      }
    }
    if (!member) {
      const key = `${name}@${world}`;
      const wasManual = this.manualPlayers.includes(key);
      if (!wasManual && playerCount(this) >= MAX_PLAYERS) return this.refuse(conn, "full", "Session is full");
      if (this.store.lastSeq() + 2 > MAX_EVENTS) return this.error(conn, null, "quota", "Session log is full; start a new session");
      newToken = freshToken;
      member = {
        memberId: `m${this.meta!.nextMember++}`, name, world, joinedUtc: now, left: false,
        tokenHash: freshHash, disconnectedUtc: null,
      };
      this.members.push(member);
      if (wasManual) {
        this.manualPlayers = this.manualPlayers.filter((k) => k !== key);
        this.store.saveManual(this.manualPlayers);
      }
      newEvents.push(this.append(null, "relay", "member.join", { memberId: member.memberId, name, world }));
      if (!this.meta!.hostId) {
        this.meta!.hostId = member.memberId;
        newEvents.push(this.append(null, "relay", "host.change", { memberId: member.memberId }));
      }
      this.store.saveMeta(this.meta!);
    }
    if (newToken === null) {
      // Known token: keep it.
      newToken = token!;
    }

    // Close an older socket of the same member (reconnect before the old one timed out).
    for (const c of this.env.connections()) if (c !== conn && c.memberId === member.memberId) c.close(4000, "replaced");
    conn.setMember(member.memberId);
    member.disconnectedUtc = null;
    this.store.saveMember(member);
    this.touch(now);

    const last = this.store.lastSeq();
    const reset = !known || lastSeq <= 0 || lastSeq > last;
    const events = this.store.eventsAfter(reset ? 0 : lastSeq);
    let first = 0;
    for (let bytes = 0; first < events.length; first++) {
      bytes += new TextEncoder().encode(this.eventFrame(events[first])).length + 1;
      if (bytes > MAX_WELCOME_EVENTS && first > 0) break;
    }
    conn.send(JSON.stringify({
      type: "welcome",
      memberId: member.memberId,
      token: newToken,
      hostId: this.meta!.hostId,
      session: { sessionId: this.meta!.sessionId, name: this.meta!.name, createdUtc: iso(this.meta!.createdUtc) },
      members: this.membersJson(),
      reset,
      events: events.slice(0, first).map((e) => this.eventObject(e)),
    }));
    for (const e of events.slice(first)) conn.send(this.eventFrame(e));
    for (const e of newEvents) this.broadcast(e, conn);
    this.presence();
    // Where everyone else is right now (statuses are not in the log).
    for (const c of this.env.connections()) {
      if (c !== conn && c.memberId && c.memberId !== member.memberId && c.status) conn.send(this.statusFrame(c.memberId, c.status));
    }
  }

  // ---- Lost Kitty: travel status and reminders (not logged) --------------------------------------------------------

  private status(conn: Conn, msg: Record<string, unknown>): void {
    if (!conn.memberId) return this.error(conn, null, "invalid", "Say hello first");
    const status = cleanStatus(msg.status);
    if (!status) return this.error(conn, null, "invalid", "Malformed status");
    const now = this.env.now();
    if (conn.status && now - conn.status.utc < STATUS_MIN_MS) return;
    const record = { status, utc: now };
    conn.setStatus(record);
    const text = this.statusFrame(conn.memberId, record);
    for (const c of this.env.connections()) if (c !== conn && c.memberId && c.memberId !== conn.memberId) c.send(text);
  }

  private nudge(conn: Conn, msg: Record<string, unknown>): void {
    const actor = conn.memberId;
    if (!actor) return this.error(conn, null, "invalid", "Say hello first");
    if (actor !== this.meta!.hostId) return this.error(conn, null, "forbidden", "Only the host can send reminders");
    const to = str(msg.to);
    if (!to || to === actor || !activeMembers(this).some((m) => m.memberId === to)) return this.error(conn, null, "invalid", "Not a member");
    const now = this.env.now();
    if (now - (this.lastNudge.get(to) ?? -Infinity) < NUDGE_MIN_MS) return this.error(conn, null, "rate_limited", "Reminded recently; wait a minute");
    this.lastNudge.set(to, now);
    const text = JSON.stringify({ type: "nudge", from: actor, utc: iso(now) });
    for (const c of this.env.connections()) if (c.memberId === to) c.send(text);
  }

  private statusFrame(memberId: string, r: StatusRecord): string {
    return JSON.stringify({ type: "status", memberId, status: r.status, utc: iso(r.utc) });
  }

  // ---- commands ----------------------------------------------------------------------------------------------------

  private command(conn: Conn, msg: Record<string, unknown>): void {
    const actor = conn.memberId;
    const commandId = str(msg.commandId);
    if (!actor) return this.error(conn, commandId, "invalid", "Say hello first");
    if (!commandId || commandId.length > 64) return this.error(conn, null, "invalid", "commandId required");
    if (this.store.hasCommand(commandId)) return; // a resend of a command already in the log: the client has it via welcome/events
    if (!this.allow(conn)) return this.error(conn, commandId, "rate_limited", "Too many commands; slow down");
    const op = str(msg.op) ?? "";
    const args = (typeof msg.args === "object" && msg.args !== null && !Array.isArray(msg.args) ? msg.args : {}) as Record<string, unknown>;
    const code = check(this, actor, op, args);
    if (code) return this.error(conn, commandId, code, `${op} refused: ${code}`);
    // A full log can still be ended and left.
    if (op !== "session.end" && op !== "member.leave" && this.store.lastSeq() + 2 > MAX_EVENTS) return this.error(conn, commandId, "quota", "Session log is full; start a new session");

    this.touch(this.env.now());
    switch (op) {
      case "session.import": {
        const snapshot = args.snapshot as Record<string, unknown>;
        for (const e of arr(snapshot.queue)) {
          const id = str(e.id)?.toLowerCase();
          if (id) this.saveMap(id, str(e.owner) ?? "");
        }
        for (const p of arr(snapshot.participants)) {
          const key = `${str(p.name) ?? ""}@${str(p.world) ?? ""}`;
          if (!activeMembers(this).some((m) => `${m.name}@${m.world}` === key) && !this.manualPlayers.includes(key)) this.manualPlayers.push(key);
        }
        this.manualPlayers = this.manualPlayers.slice(0, Math.max(0, MAX_PLAYERS - activeMembers(this).length));
        this.store.saveManual(this.manualPlayers);
        this.meta!.imported = true;
        this.store.saveMeta(this.meta!);
        break;
      }
      case "map.add":
        this.saveMap(str(args.id)!.toLowerCase(), str(args.owner)!);
        break;
      case "participant.add":
        this.manualPlayers.push(addedKey(args));
        this.store.saveManual(this.manualPlayers);
        break;
      case "participant.remove":
        this.manualPlayers = this.manualPlayers.filter((k) => k !== args.key);
        this.store.saveManual(this.manualPlayers);
        break;
      case "session.end":
        this.meta!.ended = true;
        this.store.saveMeta(this.meta!);
        break;
      case "host.transfer":
        this.meta!.hostId = str(args.memberId);
        this.store.saveMeta(this.meta!);
        this.broadcast(this.append(commandId, actor, "host.change", { memberId: args.memberId }));
        this.presence();
        return;
    }
    this.broadcast(this.append(commandId, actor, op, args));

    if (op === "member.leave") {
      const m = this.members.find((x) => x.memberId === actor)!;
      m.left = true;
      this.store.saveMember(m);
      if (this.meta!.hostId === actor) this.pickHost(false, commandId);
      for (const c of this.env.connections()) if (c.memberId === actor) c.close(1000, "left");
      this.presence();
    }
  }

  private allow(conn: Conn): boolean {
    const now = this.env.now();
    const times = (this.rate.get(conn) ?? []).filter((t) => now - t < RATE_WINDOW_MS);
    if (times.length >= RATE_MAX) {
      this.rate.set(conn, times);
      return false;
    }
    times.push(now);
    this.rate.set(conn, times);
    return true;
  }

  // ---- helpers -----------------------------------------------------------------------------------------------------

  private pickHost(requireConnected: boolean, commandId: string | null): void {
    const next = activeMembers(this)
      .filter((m) => m.memberId !== this.meta!.hostId && (!requireConnected || this.isConnected(m.memberId)))
      .sort((a, b) => a.joinedUtc - b.joinedUtc || (a.memberId < b.memberId ? -1 : 1))[0];
    if (!next) {
      if (!requireConnected) {
        this.meta!.hostId = null;
        this.store.saveMeta(this.meta!);
      }
      return;
    }
    this.meta!.hostId = next.memberId;
    this.store.saveMeta(this.meta!);
    this.broadcast(this.append(commandId, "relay", "host.change", { memberId: next.memberId }));
    this.presence();
  }

  /** Sockets that never became a member don't count: they can't take over the session or keep it alive. */
  private anyoneConnected(): boolean {
    return this.env.connections().some((c) => c.memberId !== null);
  }

  /** Answers a hello that can't be accepted. The client gives up on these, so the socket has no further use. */
  private refuse(conn: Conn, code: ErrorCode, message: string): void {
    this.error(conn, null, code, message);
    conn.close(4403, code);
  }

  private isConnected(memberId: string, except?: Conn): boolean {
    return this.env.connections().some((c) => c !== except && c.memberId === memberId);
  }

  private saveMap(id: string, owner: string): void {
    this.mapOwners.set(id, owner);
    this.store.saveMap(id, owner);
  }

  /** Activity is saved at most hourly: it only matters for deleting rooms idle for 12 h, and each write counts against the free plan. */
  private touch(now: number): void {
    this.meta!.lastActivity = now;
    if (now - this.savedActivity <= 60 * 60 * 1000) return;
    this.savedActivity = now;
    this.store.saveMeta(this.meta!);
  }

  private append(commandId: string | null, actor: string, op: string, args: unknown): StoredEvent {
    const e: StoredEvent = { seq: this.store.lastSeq() + 1, commandId, actor, op, args, utc: this.env.now() };
    this.store.appendEvent(e);
    return e;
  }

  private eventObject(e: StoredEvent) {
    return { type: "event", seq: e.seq, commandId: e.commandId, actor: e.actor, op: e.op, args: e.args, utc: iso(e.utc) };
  }

  private eventFrame(e: StoredEvent): string {
    return JSON.stringify(this.eventObject(e));
  }

  private broadcast(e: StoredEvent, except?: Conn): void {
    const text = this.eventFrame(e);
    for (const c of this.env.connections()) if (c !== except && c.memberId) c.send(text);
  }

  private membersJson() {
    return activeMembers(this).map((m) => ({
      memberId: m.memberId, name: m.name, world: m.world, connected: this.isConnected(m.memberId), joinedUtc: iso(m.joinedUtc),
    }));
  }

  private presence(except?: Conn): void {
    const text = JSON.stringify({ type: "presence", hostId: this.meta?.hostId ?? null, members: this.membersJson() });
    for (const c of this.env.connections()) if (c !== except && c.memberId) c.send(text);
  }

  private error(conn: Conn, commandId: string | null, code: ErrorCode, message: string): void {
    conn.send(JSON.stringify({ type: "error", commandId, code, message }));
  }
}

const str = (v: unknown): string | null => (typeof v === "string" ? v : null);
const arr = (v: unknown): Record<string, unknown>[] =>
  Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === "object" && x !== null) : [];
