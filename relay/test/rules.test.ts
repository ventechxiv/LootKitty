import { describe, expect, it } from "vitest";
import vectors from "../../protocol/test-vectors.json";
import { check, cleanStatus, MemberInfo, newCode, normalizeCode, RoomView } from "../src/rules";

describe("shared vectors: permissions", () => {
  const room = vectors.permissions.room;
  const view = (): RoomView => ({
    hostId: room.host,
    imported: room.imported,
    members: Object.entries(room.members).map(([memberId, m]): MemberInfo => ({ memberId, name: m.name, world: m.world, joinedUtc: 0, left: false })),
    mapOwners: new Map(Object.entries(room.mapOwners)),
    manualPlayers: [...room.manualPlayers],
  });
  for (const c of vectors.permissions.cases) {
    it(c.name, () => {
      expect(check(view(), c.actor, c.op, c.args as Record<string, unknown>) ?? "ok").toBe(c.expect);
    });
  }
});

describe("shared vectors: codes", () => {
  for (const c of vectors.codes.normalize) {
    it(`normalizes ${JSON.stringify(c.input)}`, () => expect(normalizeCode(c.input)).toBe(c.expect));
  }
  it("generates valid codes", () => {
    let i = 0;
    const random = (n: number) => Uint8Array.from({ length: n }, () => (i++ * 37) % 256);
    for (let k = 0; k < 50; k++) expect(normalizeCode(newCode(random))).not.toBeNull();
  });
});

describe("shared vectors: status", () => {
  for (const c of vectors.status) {
    it(c.name, () => expect(cleanStatus(c.input)).toEqual(c.expect));
  }
});

describe("door democracy shapes", () => {
  const room: RoomView = {
    hostId: "m1", imported: true, manualPlayers: [], mapOwners: new Map(),
    members: [{ memberId: "m1", name: "Nyxxie", world: "Lamia", joinedUtc: 0, left: false }],
  };
  const open = { id: "33333333-3333-3333-3333-333333333333", floor: 1, choices: ["Left", "Right"], mode: "Majority", seconds: 30 };
  it.each([
    ["one choice", { ...open, choices: ["Left"] }],
    ["seven choices", { ...open, choices: ["a", "b", "c", "d", "e", "f", "g"] }],
    ["blank choice", { ...open, choices: ["Left", " "] }],
    ["long choice", { ...open, choices: ["Left", "x".repeat(25)] }],
    ["unknown mode", { ...open, mode: "Dictator" }],
    ["timer too long", { ...open, seconds: 301 }],
    ["chamber 0", { ...open, floor: 0 }],
    ["not a guid", { ...open, id: "door" }],
  ])("refuses decision.open with %s", (_, args) => expect(check(room, "m1", "decision.open", args)).toBe("invalid"));
  it("accepts a door recorded without a vote (timer 0) and an unattributed outcome", () => {
    expect(check(room, "m1", "decision.open", { ...open, seconds: 0, choices: ["Left", "Right", "Middle"] })).toBeNull();
    expect(check(room, "m1", "decision.outcome", { id: open.id, actualChoice: null, result: "Failure", selector: null, finalChamber: false })).toBeNull();
    expect(check(room, "m1", "decision.outcome", { id: open.id, actualChoice: 0, result: "Pending" })).toBe("invalid");
  });
});

describe("loot and cost shapes", () => {
  const room: RoomView = {
    hostId: "m1", imported: true, manualPlayers: [], mapOwners: new Map(),
    members: [
      { memberId: "m1", name: "Nyxxie", world: "Lamia", joinedUtc: 0, left: false },
      { memberId: "m2", name: "Zoey", world: "Lamia", joinedUtc: 0, left: false },
    ],
  };
  const loot = {
    id: "44444444-4444-4444-4444-444444444444", player: "Zoey@Lamia", mapId: null, itemId: 1, name: "Gil", quantity: 12000, hq: false,
    trade: "Gil", inDungeon: false, soldFor: null, source: "Detected", removed: false, utc: "2026-12-07T20:00:00.0000000+00:00",
  };
  const cost = { id: "55555555-5555-5555-5555-555555555555", player: "Zoey@Lamia", mapId: null, kind: "MapPurchase", amount: 0, note: "", source: "Manual", removed: false };
  it.each([
    ["no quantity", { ...loot, quantity: 0 }],
    ["fractional quantity", { ...loot, quantity: 1.5 }],
    ["huge quantity", { ...loot, quantity: 1_000_000_000 }],
    ["unknown trade", { ...loot, trade: "Stolen" }],
    ["item 0", { ...loot, itemId: 0 }],
    ["long name", { ...loot, name: "x".repeat(65) }],
    ["negative sale", { ...loot, soldFor: -1 }],
    ["bad map id", { ...loot, mapId: "map" }],
    ["unknown source", { ...loot, source: "Rumour" }],
    ["no player", { ...loot, player: "" }],
  ])("refuses loot.add with %s", (_, args) => expect(check(room, "m2", "loot.add", args)).toBe("invalid"));
  it.each([
    ["negative amount", { ...cost, amount: -5 }],
    ["unknown kind", { ...cost, kind: "Bribe" }],
    ["long note", { ...cost, note: "x".repeat(81) }],
  ])("refuses expense.add with %s", (_, args) => expect(check(room, "m2", "expense.add", args)).toBe("invalid"));
  it("accepts own records, free maps, corrections; refuses others' records", () => {
    expect(check(room, "m2", "loot.add", loot)).toBeNull();
    expect(check(room, "m2", "expense.add", cost)).toBeNull();
    expect(check(room, "m2", "loot.add", { ...loot, player: "Nyxxie@Lamia" })).toBe("forbidden");
    expect(check(room, "m1", "loot.add", { ...loot, player: "Somebody@Lamia" })).toBeNull();
    expect(check(room, "m2", "loot.update", { id: loot.id, quantity: 2, soldFor: 1000, removed: true, mapId: null })).toBeNull();
    expect(check(room, "m2", "loot.update", { id: loot.id, quantity: 0 })).toBe("invalid");
    expect(check(room, "m2", "expense.update", { id: cost.id, amount: 100, note: "paid", removed: false })).toBeNull();
  });
});
