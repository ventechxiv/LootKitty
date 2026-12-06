import { describe, expect, it } from "vitest";
import { ENTRY_TTL_MS, MemoryDirectoryStore, PartyDirectory } from "../src/directory";

const h = (c: string) => c.repeat(64);

describe("party directory", () => {
  const setup = () => {
    let now = 1_000_000;
    const store = new MemoryDirectoryStore();
    const dir = new PartyDirectory(store, () => now);
    return { dir, store, tick: (ms: number) => (now += ms) };
  };

  it("returns the code only to someone on the roster", () => {
    const { dir } = setup();
    expect(dir.register("K7QX2MPA", [h("a"), h("b")])).toBe("ok");
    expect(dir.lookup(h("a"))).toBe("K7QX2MPA");
    expect(dir.lookup(h("c"))).toBeNull();
    expect(dir.lookup("not a hash")).toBeNull();
  });

  it("a second session of the same party can't take over a live entry", () => {
    const { dir, tick } = setup();
    dir.register("K7QX2MPA", [h("a")]);
    expect(dir.register("ZZZZ2222", [h("a")])).toBe("conflict");
    expect(dir.register("K7QX2MPA", [h("a"), h("b")])).toBe("ok"); // refresh with a new roster
    tick(ENTRY_TTL_MS + 1);
    expect(dir.lookup(h("a"))).toBeNull();
    expect(dir.register("ZZZZ2222", [h("a")])).toBe("ok");
  });

  it("unregister only removes its own code", () => {
    const { dir } = setup();
    dir.register("K7QX2MPA", [h("a")]);
    dir.unregister("ZZZZ2222");
    expect(dir.lookup(h("a"))).toBe("K7QX2MPA");
    dir.unregister("K7QX2MPA");
    expect(dir.lookup(h("a"))).toBeNull();
  });

  it("rejects bad rosters", () => {
    const { dir } = setup();
    expect(dir.register("K7QX2MPA", [])).toBe("invalid");
    expect(dir.register("K7QX2MPA", ["x"])).toBe("invalid");
    expect(dir.register("K7QX2MPA", Array.from({ length: 9 }, (_, i) => h(String(i))))).toBe("invalid");
  });
});
