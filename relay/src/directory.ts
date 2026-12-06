// Party directory: lets party members find the session their party is running, without typing a code.
// One entry per party key (a hash of the party leader's name and world, computed by clients; the relay never sees names).
// The session's host registers it with the party's roster (hashes of "Name@World"); only someone on the roster gets the
// code back. Entries expire unless the host refreshes them.

export const ENTRY_TTL_MS = 15 * 60 * 1000;
export const MAX_ROSTER = 8;
const HEX64 = /^[0-9a-f]{64}$/;

export interface DirectoryEntry {
  code: string;
  roster: string[];
  expiresUtc: number;
}

export interface DirectoryStore {
  load(): DirectoryEntry | null;
  save(e: DirectoryEntry | null): void;
}

export const isHash = (s: unknown): s is string => typeof s === "string" && HEX64.test(s);

export type RegisterResult = "ok" | "invalid" | "conflict";

export class PartyDirectory {
  constructor(private readonly store: DirectoryStore, private readonly now: () => number) {}

  /** The caller has already been checked to be the host of `code`. */
  register(code: string, roster: unknown): RegisterResult {
    if (!Array.isArray(roster) || roster.length === 0 || roster.length > MAX_ROSTER || !roster.every(isHash)) return "invalid";
    const current = this.store.load();
    const now = this.now();
    // Another live session of the same party keeps the entry until it expires or is removed.
    if (current && current.code !== code && current.expiresUtc > now) return "conflict";
    this.store.save({ code, roster: [...new Set(roster as string[])], expiresUtc: now + ENTRY_TTL_MS });
    return "ok";
  }

  /** Removes the entry if it points at `code` (session ended or host left the party). */
  unregister(code: string): void {
    const current = this.store.load();
    if (current?.code === code) this.store.save(null);
  }

  /** The party's session code, if there is a live one and `member` is on its roster. */
  lookup(member: unknown): string | null {
    if (!isHash(member)) return null;
    const current = this.store.load();
    if (!current) return null;
    if (current.expiresUtc <= this.now()) {
      this.store.save(null);
      return null;
    }
    return current.roster.includes(member) ? current.code : null;
  }
}

export class MemoryDirectoryStore implements DirectoryStore {
  entry: DirectoryEntry | null = null;
  load() { return this.entry ? { ...this.entry, roster: [...this.entry.roster] } : null; }
  save(e: DirectoryEntry | null) { this.entry = e ? { ...e, roster: [...e.roster] } : null; }
}
