import type { Member, Meta, StoredEvent, Store } from "./room";

/** In-memory store, for tests. */
export class MemoryStore implements Store {
  meta: Meta | null = null;
  members = new Map<string, Member>();
  maps = new Map<string, string>();
  manual: string[] = [];
  events: StoredEvent[] = [];

  loadMeta() { return this.meta ? { ...this.meta } : null; }
  saveMeta(meta: Meta) { this.meta = { ...meta }; }
  loadMembers() { return [...this.members.values()].map((m) => ({ ...m })); }
  saveMember(m: Member) { this.members.set(m.memberId, { ...m }); }
  loadMaps() { return new Map(this.maps); }
  saveMap(id: string, owner: string) { this.maps.set(id, owner); }
  loadManual() { return [...this.manual]; }
  saveManual(keys: string[]) { this.manual = [...keys]; }
  lastSeq() { return this.events.length; }
  appendEvent(e: StoredEvent) { this.events.push(JSON.parse(JSON.stringify(e))); }
  eventsAfter(seq: number) { return this.events.filter((e) => e.seq > seq); }
  hasCommand(id: string) { return this.events.some((e) => e.commandId === id); }
  deleteAll() { this.meta = null; this.members.clear(); this.maps.clear(); this.manual = []; this.events = []; }
}

/** SQLite store of a Durable Object (ctx.storage.sql). */
export class SqlStore implements Store {
  constructor(private readonly sql: SqlStorage) {
    sql.exec(`CREATE TABLE IF NOT EXISTS meta (id INTEGER PRIMARY KEY CHECK (id = 1), json TEXT NOT NULL)`);
    sql.exec(`CREATE TABLE IF NOT EXISTS members (member_id TEXT PRIMARY KEY, json TEXT NOT NULL)`);
    sql.exec(`CREATE TABLE IF NOT EXISTS maps (id TEXT PRIMARY KEY, owner TEXT NOT NULL)`);
    sql.exec(`CREATE TABLE IF NOT EXISTS manual (id INTEGER PRIMARY KEY CHECK (id = 1), json TEXT NOT NULL)`);
    sql.exec(`CREATE TABLE IF NOT EXISTS events (seq INTEGER PRIMARY KEY, command_id TEXT, actor TEXT NOT NULL, op TEXT NOT NULL, args TEXT NOT NULL, utc INTEGER NOT NULL)`);
    sql.exec(`CREATE INDEX IF NOT EXISTS events_command ON events (command_id)`);
  }

  loadMeta(): Meta | null {
    const row = this.sql.exec<{ json: string }>(`SELECT json FROM meta WHERE id = 1`).toArray()[0];
    return row ? (JSON.parse(row.json) as Meta) : null;
  }
  saveMeta(meta: Meta) {
    this.sql.exec(`INSERT INTO meta (id, json) VALUES (1, ?) ON CONFLICT (id) DO UPDATE SET json = excluded.json`, JSON.stringify(meta));
  }
  loadMembers(): Member[] {
    return this.sql.exec<{ json: string }>(`SELECT json FROM members`).toArray().map((r) => JSON.parse(r.json) as Member);
  }
  saveMember(m: Member) {
    this.sql.exec(`INSERT INTO members (member_id, json) VALUES (?, ?) ON CONFLICT (member_id) DO UPDATE SET json = excluded.json`, m.memberId, JSON.stringify(m));
  }
  loadMaps() {
    return new Map(this.sql.exec<{ id: string; owner: string }>(`SELECT id, owner FROM maps`).toArray().map((r) => [r.id, r.owner] as [string, string]));
  }
  saveMap(id: string, owner: string) {
    this.sql.exec(`INSERT OR REPLACE INTO maps (id, owner) VALUES (?, ?)`, id, owner);
  }
  loadManual(): string[] {
    const row = this.sql.exec<{ json: string }>(`SELECT json FROM manual WHERE id = 1`).toArray()[0];
    return row ? (JSON.parse(row.json) as string[]) : [];
  }
  saveManual(keys: string[]) {
    this.sql.exec(`INSERT INTO manual (id, json) VALUES (1, ?) ON CONFLICT (id) DO UPDATE SET json = excluded.json`, JSON.stringify(keys));
  }
  lastSeq(): number {
    return this.sql.exec<{ s: number | null }>(`SELECT MAX(seq) AS s FROM events`).one().s ?? 0;
  }
  appendEvent(e: StoredEvent) {
    this.sql.exec(`INSERT INTO events (seq, command_id, actor, op, args, utc) VALUES (?, ?, ?, ?, ?, ?)`, e.seq, e.commandId, e.actor, e.op, JSON.stringify(e.args), e.utc);
  }
  eventsAfter(seq: number): StoredEvent[] {
    return this.sql
      .exec<{ seq: number; command_id: string | null; actor: string; op: string; args: string; utc: number }>(`SELECT * FROM events WHERE seq > ? ORDER BY seq`, seq)
      .toArray()
      .map((r) => ({ seq: r.seq, commandId: r.command_id, actor: r.actor, op: r.op, args: JSON.parse(r.args), utc: r.utc }));
  }
  hasCommand(id: string): boolean {
    return this.sql.exec(`SELECT 1 FROM events WHERE command_id = ? LIMIT 1`, id).toArray().length > 0;
  }
  deleteAll() {
    for (const t of ["meta", "members", "maps", "manual", "events"]) this.sql.exec(`DELETE FROM ${t}`);
  }
}
