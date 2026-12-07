// Permission rules of the relay (docs/protocol.md, "Operations"). Tested against ../protocol/test-vectors.json,
// the same vectors as the C# client tests.

export type ErrorCode = "forbidden" | "invalid" | "rate_limited" | "full" | "not_found" | "taken" | "too_large" | "quota";

export interface MemberInfo {
  memberId: string;
  name: string;
  world: string;
  joinedUtc: number;
  left: boolean;
}

export interface RoomView {
  hostId: string | null;
  imported: boolean;
  members: MemberInfo[];
  /** Every map id ever added (lower-case) → owner name. Ids are never reused. */
  mapOwners: Map<string, string>;
  /** "Name@World" of players added by hand (no LootKitty). */
  manualPlayers: string[];
}

export const MAX_PLAYERS = 8;

export const CLIENT_OPS = new Set([
  "session.import", "session.end", "map.add", "map.remove", "map.move", "map.status", "map.location", "queue.mode",
  "queue.advance", "state.set", "participant.add", "participant.remove", "participant.move", "host.transfer", "member.leave", "lostkitty.incident",
  "decision.open", "vote.cast", "decision.close", "decision.cancel", "decision.outcome",
]);

export const VOTING_MODES = ["Majority", "Anonymous", "MapOwnerDecides", "RandomTieBreaker", "HostDecides", "RotatingCaptain"];
export const DECISION_RESULTS = ["Success", "Failure"];

export const INCIDENT_KINDS = ["WrongZone", "WrongInstance", "Reunion"];

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export const activeMembers = (room: RoomView) => room.members.filter((m) => !m.left);
export const playerCount = (room: RoomView) => activeMembers(room).length + room.manualPlayers.length;

const str = (v: unknown): string | null => (typeof v === "string" ? v : null);

/** null if the relay accepts the command, else the error code. */
export function check(room: RoomView, actor: string, op: string, args: Record<string, unknown>): ErrorCode | null {
  const member = activeMembers(room).find((m) => m.memberId === actor);
  if (!member) return "forbidden";
  if (!CLIENT_OPS.has(op)) return op === "member.join" || op === "host.change" ? "forbidden" : "invalid";
  const host = actor === room.hostId;
  if (!room.imported && op !== "session.import" && op !== "member.leave") return "invalid";

  switch (op) {
    case "session.import":
      if (!host) return "forbidden";
      return room.imported || typeof args.snapshot !== "object" || args.snapshot === null ? "invalid" : null;
    case "map.add": {
      const id = str(args.id);
      const owner = str(args.owner);
      if (!id || !GUID.test(id) || owner === null || typeof args.rankId !== "number") return "invalid";
      if (room.mapOwners.has(id.toLowerCase())) return "invalid";
      return owner !== member.name && !host ? "forbidden" : null;
    }
    case "map.remove":
    case "map.status":
    case "map.location": {
      const id = str(args.id)?.toLowerCase();
      const owner = id === undefined ? undefined : room.mapOwners.get(id);
      if (owner === undefined) return "invalid";
      return owner !== member.name && !host ? "forbidden" : null;
    }
    case "map.move":
    case "queue.mode":
    case "queue.advance":
    case "state.set":
    case "participant.move":
    case "session.end":
      return host ? null : "forbidden";
    case "participant.add":
      if (!host) return "forbidden";
      if (!str(args.name)) return "invalid";
      return playerCount(room) >= MAX_PLAYERS ? "full" : null;
    case "participant.remove":
      if (!host) return "forbidden";
      return room.manualPlayers.includes(str(args.key) ?? "") ? null : "invalid";
    case "member.leave":
      return args.memberId === actor ? null : "forbidden";
    case "host.transfer":
      if (!host) return "forbidden";
      return activeMembers(room).some((m) => m.memberId === args.memberId) ? null : "invalid";
    case "decision.open": {
      if (!host) return "forbidden";
      const choices = args.choices;
      const ok = GUID.test(str(args.id) ?? "") && Number.isInteger(args.floor) && (args.floor as number) >= 1 && (args.floor as number) <= 20
        && Array.isArray(choices) && choices.length >= 2 && choices.length <= 6
        && choices.every((c) => typeof c === "string" && c.trim().length > 0 && c.length <= 24)
        && VOTING_MODES.includes(str(args.mode) ?? "")
        && Number.isInteger(args.seconds) && (args.seconds as number) >= 0 && (args.seconds as number) <= 300;
      return ok ? null : "invalid";
    }
    case "vote.cast":
      return GUID.test(str(args.id) ?? "") && Number.isInteger(args.choice) && (args.choice as number) >= 0 && (args.choice as number) < 6 ? null : "invalid";
    case "decision.close":
    case "decision.cancel":
      if (!host) return "forbidden";
      return GUID.test(str(args.id) ?? "") ? null : "invalid";
    case "decision.outcome": {
      if (!host) return "forbidden";
      const choice = args.actualChoice;
      const ok = GUID.test(str(args.id) ?? "") && DECISION_RESULTS.includes(str(args.result) ?? "")
        && (choice === null || choice === undefined || (Number.isInteger(choice) && (choice as number) >= 0 && (choice as number) < 6))
        && (args.selector === null || args.selector === undefined || (typeof args.selector === "string" && args.selector.length <= 80))
        && (args.finalChamber === undefined || typeof args.finalChamber === "boolean");
      return ok ? null : "invalid";
    }
    case "lostkitty.incident": {
      if (!host) return "forbidden";
      const key = str(args.key), name = str(args.name);
      const ok = key !== null && key.length > 0 && key.length <= 80 && name !== null && name.length <= 32
        && INCIDENT_KINDS.includes(str(args.kind) ?? "")
        && Number.isInteger(args.revision) && (args.revision as number) >= 0
        && typeof args.delaySeconds === "number" && args.delaySeconds >= 0 && args.delaySeconds <= 86_400;
      return ok ? null : "invalid";
    }
  }
  return "invalid";
}

export const CODE_ALPHABET = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

/** Upper-cases, drops spaces and dashes; null if it can't be a session code. */
export function normalizeCode(input: string): string | null {
  const code = input.replace(/[\s-]/g, "").toUpperCase();
  return code.length === 8 && [...code].every((c) => CODE_ALPHABET.includes(c)) ? code : null;
}

export function newCode(random: (n: number) => Uint8Array): string {
  let code = "";
  while (code.length < 8) {
    for (const b of random(16)) {
      // 248 = 8 * 31: reject the tail so every character is equally likely.
      if (b < 248 && code.length < 8) code += CODE_ALPHABET[b % CODE_ALPHABET.length];
    }
  }
  return code;
}

// ---- Travel status (Lost Kitty): not logged, latest per member only -------------------------------------------------

export const STATUS_FLAGS = ["Loading", "Teleporting", "Casting", "InCombat", "InCutscene", "BoundByDuty", "Occupied", "InTreasureDungeon"];
export const DISTANCES = ["Unknown", "AtTreasure", "Near", "Far"];

export interface TravelStatus {
  territory: number | null;
  instance: number | null;
  distance: string;
  flags: string[];
  tracked: boolean;
  stats: boolean;
  ranked: boolean;
}

/** The status as the relay passes it on: only known fields and values, so nothing else can ride along. Null if malformed. */
export function cleanStatus(v: unknown): TravelStatus | null {
  if (typeof v !== "object" || v === null || Array.isArray(v)) return null;
  const s = v as Record<string, unknown>;
  const int = (x: unknown, max: number) => (x === null || x === undefined ? null : Number.isInteger(x) && (x as number) >= 0 && (x as number) <= max ? (x as number) : undefined);
  const territory = int(s.territory, 65_535);
  const instance = int(s.instance, 9);
  if (territory === undefined || instance === undefined) return null;
  const distance = typeof s.distance === "string" && DISTANCES.includes(s.distance) ? s.distance : "Unknown";
  const flags = Array.isArray(s.flags) ? STATUS_FLAGS.filter((f) => (s.flags as unknown[]).includes(f)) : [];
  return { territory, instance, distance, flags, tracked: s.tracked !== false, stats: s.stats !== false, ranked: s.ranked !== false };
}
