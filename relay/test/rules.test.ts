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
