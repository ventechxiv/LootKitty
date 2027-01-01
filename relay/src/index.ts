// LootKitty relay: Worker entry point and the Durable Object, one per session (docs/protocol.md).
import { DurableObject } from "cloudflare:workers";
import { Conn, Room, StatusRecord } from "./room";
import { newCode, normalizeCode } from "./rules";
import { DirectoryEntry, DirectoryStore, isHash, PartyDirectory } from "./directory";
import { SqlStore } from "./store";

export interface Env {
  ROOMS: DurableObjectNamespace<SessionRoom>;
  PARTIES: DurableObjectNamespace<PartyDirectoryObject>;
  /** Sessions created per address and minute. Optional, so the relay also runs without it. */
  CREATE_LIMIT?: RateLimit;
}

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

/** A malformed % sequence is just not a session code. */
const decoded = (s: string): string => {
  try {
    return decodeURIComponent(s);
  } catch {
    return "";
  }
};

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    const url = new URL(request.url);

    if (url.pathname === "/v1/sessions" && request.method === "POST") {
      // A brake on runaway clients: each new session costs part of the free plan's daily quota. The address is only the
      // counter's key; it is not stored.
      if (env.CREATE_LIMIT) {
        const { success } = await env.CREATE_LIMIT.limit({ key: request.headers.get("cf-connecting-ip") ?? "unknown" });
        if (!success) return json({ error: "Too many new sessions; try again in a minute" }, 429);
      }
      let name = "Map night";
      try {
        const body = (await request.json()) as { name?: unknown };
        if (typeof body.name === "string" && body.name.trim()) name = body.name.trim().slice(0, 64);
      } catch {
        // no body: default name
      }
      for (let attempt = 0; attempt < 5; attempt++) {
        const code = newCode((n) => crypto.getRandomValues(new Uint8Array(n)));
        const sessionId = crypto.randomUUID();
        const stub = env.ROOMS.get(env.ROOMS.idFromName(code));
        if (await stub.init(sessionId, name)) return json({ code, sessionId }, 201);
      }
      return json({ error: "Could not allocate a session code" }, 503);
    }

    const ws = url.pathname.match(/^\/v1\/sessions\/([^/]+)\/ws$/);
    if (ws) {
      if (request.headers.get("Upgrade") !== "websocket") return json({ error: "WebSocket upgrade required" }, 426);
      const code = normalizeCode(decoded(ws[1]));
      if (!code) return json({ error: "Not a session code" }, 404);
      return env.ROOMS.get(env.ROOMS.idFromName(code)).fetch(request);
    }

    const party = url.pathname.match(/^\/v1\/party\/([0-9a-f]{64})\/(register|unregister|lookup)$/);
    if (party && request.method === "POST") return partyRequest(env, party[1], party[2], request);

    if (url.pathname === "/" || url.pathname === "/v1/health") return json({ service: "lootkitty-relay", protocol: 1 });
    return json({ error: "Not found" }, 404);
  },
} satisfies ExportedHandler<Env>;

interface Attachment {
  memberId: string | null;
  /** Last travel status (Lost Kitty). Attachments are limited to 2 KiB; a status is under 300 bytes. */
  status?: StatusRecord | null;
}

export class SessionRoom extends DurableObject<Env> {
  private readonly room: Room;
  private readonly conns = new WeakMap<WebSocket, Conn>();
  private scheduledAlarm: number | null | undefined;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    // Keep-alive answered by the runtime without waking the object (hibernation).
    ctx.setWebSocketAutoResponse(new WebSocketRequestResponsePair("ping", "pong"));
    this.room = new Room(new SqlStore(ctx.storage.sql), {
      now: () => Date.now(),
      newToken: () => [...crypto.getRandomValues(new Uint8Array(24))].map((b) => b.toString(16).padStart(2, "0")).join(""),
      hash: async (token) =>
        [...new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(token)))].map((b) => b.toString(16).padStart(2, "0")).join(""),
      connections: () => ctx.getWebSockets().filter((w) => w.readyState === WebSocket.OPEN).map((w) => this.conn(w)),
    });
  }

  /** RPC: the token is the current host's (party directory registration). */
  async isHost(token: string): Promise<boolean> {
    return this.room.isHost(token);
  }

  /** RPC: the token may remove the party entry. */
  async canUnregister(token: string): Promise<boolean> {
    return this.room.canUnregister(token);
  }

  /** RPC from the Worker: creates the room. False if the code is already in use. */
  async init(sessionId: string, name: string): Promise<boolean> {
    const ok = this.room.init(sessionId, name);
    if (ok) await this.schedule();
    return ok;
  }

  async fetch(request: Request): Promise<Response> {
    if (request.headers.get("Upgrade") !== "websocket") return new Response("WebSocket upgrade required", { status: 426 });
    const pair = new WebSocketPair();
    const [client, server] = Object.values(pair);
    this.ctx.acceptWebSocket(server);
    server.serializeAttachment({ memberId: null } satisfies Attachment);
    return new Response(null, { status: 101, webSocket: client });
  }

  async webSocketMessage(ws: WebSocket, message: string | ArrayBuffer): Promise<void> {
    const conn = this.conn(ws);
    if (typeof message !== "string") {
      conn.send(JSON.stringify({ type: "error", commandId: null, code: "invalid", message: "Text frames only" }));
      return;
    }
    await this.room.onMessage(conn, message);
    await this.schedule();
  }

  async webSocketClose(ws: WebSocket, code: number, reason: string): Promise<void> {
    this.room.onClose(this.conn(ws));
    try {
      ws.close(1000, "closing");
    } catch {
      // already closed
    }
    await this.schedule();
  }

  async webSocketError(ws: WebSocket): Promise<void> {
    this.room.onClose(this.conn(ws));
    await this.schedule();
  }

  async alarm(): Promise<void> {
    this.scheduledAlarm = null;
    const next = this.room.alarm();
    if (next === null) {
      await this.ctx.storage.deleteAll();
      return;
    }
    await this.schedule();
  }

  /** Sets the alarm only when it has to move earlier (each alarm write counts against the free plan). */
  private async schedule(): Promise<void> {
    const next = this.room.nextAlarm();
    if (next === null) return;
    if (this.scheduledAlarm === undefined) this.scheduledAlarm = await this.ctx.storage.getAlarm();
    if (this.scheduledAlarm !== null && this.scheduledAlarm <= next) return;
    await this.ctx.storage.setAlarm(next);
    this.scheduledAlarm = next;
  }

  private conn(ws: WebSocket): Conn {
    let c = this.conns.get(ws);
    if (!c) {
      const attachment = () => (ws.deserializeAttachment() as Attachment | null) ?? { memberId: null };
      c = {
        get memberId() {
          return attachment().memberId ?? null;
        },
        setMember: (id) => ws.serializeAttachment({ ...attachment(), memberId: id } satisfies Attachment),
        get status() {
          return attachment().status ?? null;
        },
        setStatus: (s) => ws.serializeAttachment({ ...attachment(), status: s } satisfies Attachment),
        send: (text) => {
          try {
            ws.send(text);
          } catch {
            // socket gone; its close handler cleans up
          }
        },
        close: (code, reason) => {
          try {
            ws.close(code, reason);
          } catch {
            // already closed
          }
        },
      };
      this.conns.set(ws, c);
    }
    return c;
  }
}

async function readJson(request: Request): Promise<Record<string, unknown> | null> {
  try {
    const body = await request.json();
    return typeof body === "object" && body !== null && !Array.isArray(body) ? (body as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

/** Party directory (docs/protocol.md, "Finding the party's session"). */
async function partyRequest(env: Env, key: string, action: string, request: Request): Promise<Response> {
  const body = await readJson(request);
  if (!body) return json({ error: "JSON body required" }, 400);
  const directory = env.PARTIES.get(env.PARTIES.idFromName(key));

  if (action === "lookup") {
    if (!isHash(body.member)) return json({ error: "member hash required" }, 400);
    const code = await directory.lookup(body.member);
    return code ? json({ code }) : json({ error: "No session for this party" }, 404);
  }

  const code = typeof body.code === "string" ? normalizeCode(body.code) : null;
  const token = typeof body.token === "string" ? body.token : null;
  if (!code || !token) return json({ error: "code and token required" }, 400);
  const room = env.ROOMS.get(env.ROOMS.idFromName(code));

  if (action === "unregister") {
    if (!(await room.canUnregister(token))) return json({ error: "Not the host" }, 403);
    await directory.unregister(code);
    return json({ ok: true });
  }

  if (!(await room.isHost(token))) return json({ error: "Not the host of a live session" }, 403);
  const result = await directory.register(code, body.roster);
  return result === "ok" ? json({ ok: true }) : json({ error: result }, result === "conflict" ? 409 : 400);
}

/** One per party key. Holds at most one entry. */
export class PartyDirectoryObject extends DurableObject<Env> {
  private readonly directory: PartyDirectory;

  constructor(ctx: DurableObjectState, env: Env) {
    super(ctx, env);
    const sql = ctx.storage.sql;
    sql.exec(`CREATE TABLE IF NOT EXISTS entry (id INTEGER PRIMARY KEY CHECK (id = 1), json TEXT NOT NULL)`);
    const store: DirectoryStore = {
      load: () => {
        const row = sql.exec<{ json: string }>(`SELECT json FROM entry WHERE id = 1`).toArray()[0];
        return row ? (JSON.parse(row.json) as DirectoryEntry) : null;
      },
      save: (e) => {
        if (e) sql.exec(`INSERT INTO entry (id, json) VALUES (1, ?) ON CONFLICT (id) DO UPDATE SET json = excluded.json`, JSON.stringify(e));
        else sql.exec(`DELETE FROM entry`);
      },
    };
    this.directory = new PartyDirectory(store, () => Date.now());
  }

  async register(code: string, roster: unknown) {
    const result = this.directory.register(code, roster);
    if (result === "ok") await this.ctx.storage.setAlarm(Date.now() + 16 * 60 * 1000);
    return result;
  }

  async unregister(code: string) {
    this.directory.unregister(code);
  }

  async lookup(member: string) {
    return this.directory.lookup(member);
  }

  /** Expired entries are removed so the object holds no data. */
  async alarm() {
    this.directory.lookup("0".repeat(64));
  }
}
