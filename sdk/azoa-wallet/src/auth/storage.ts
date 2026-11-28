// Transient sign-in state keyed by `state`; one-shot (`takePending` deletes). Web-Storage shaped so `sessionStorage` fits directly.
export type AuthStorage = Pick<Storage, "getItem" | "setItem" | "removeItem">;

export class MemoryAuthStorage implements AuthStorage {
  private readonly entries = new Map<string, string>();
  getItem(key: string): string | null {
    return this.entries.get(key) ?? null;
  }
  setItem(key: string, value: string): void {
    this.entries.set(key, value);
  }
  removeItem(key: string): void {
    this.entries.delete(key);
  }
}

/** `sessionStorage` when present (survives the redirect round trip in one tab), else memory. */
export function defaultAuthStorage(): AuthStorage {
  try {
    const session = (globalThis as { sessionStorage?: Storage }).sessionStorage;
    if (session) return session;
  } catch {
    // Access can throw in sandboxed frames; fall through to memory.
  }
  return new MemoryAuthStorage();
}

export interface PendingSignIn {
  verifier: string;
  nonce: string;
  redirectUri: string;
  createdAt: number;
}

const PENDING_PREFIX = "azoa.oidc.pending.";
const PENDING_MAX_AGE_MS = 10 * 60 * 1000;

export function savePending(storage: AuthStorage, state: string, pending: PendingSignIn): void {
  storage.setItem(PENDING_PREFIX + state, JSON.stringify(pending));
}

/** Reads and deletes in one step so a callback URL is handled once. Expired or malformed entries read as absent. */
export function takePending(storage: AuthStorage, state: string, now: number): PendingSignIn | null {
  const key = PENDING_PREFIX + state;
  const raw = storage.getItem(key);
  storage.removeItem(key);
  if (!raw) return null;
  try {
    const parsed = JSON.parse(raw) as Partial<PendingSignIn>;
    if (
      typeof parsed.verifier !== "string" ||
      typeof parsed.nonce !== "string" ||
      typeof parsed.redirectUri !== "string" ||
      typeof parsed.createdAt !== "number"
    ) {
      return null;
    }
    if (now - parsed.createdAt > PENDING_MAX_AGE_MS) return null;
    return { verifier: parsed.verifier, nonce: parsed.nonce, redirectUri: parsed.redirectUri, createdAt: parsed.createdAt };
  } catch {
    return null;
  }
}
