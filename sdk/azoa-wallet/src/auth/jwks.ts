// JWKS cache: ES256 (P-256) public keys only; one refetch per verification when a `kid` is unknown.
import { AzoaAuthError } from "./errors.js";

export type FetchLike = (input: string, init?: RequestInit) => Promise<Response>;

interface EcPublicJwk {
  kty: "EC";
  crv: "P-256";
  x: string;
  y: string;
  kid: string;
}

function isEs256PublicJwk(value: unknown): value is EcPublicJwk {
  if (typeof value !== "object" || value === null) return false;
  const key = value as Record<string, unknown>;
  return (
    key.kty === "EC" &&
    key.crv === "P-256" &&
    typeof key.x === "string" &&
    typeof key.y === "string" &&
    typeof key.kid === "string" &&
    (key.alg === undefined || key.alg === "ES256") &&
    key.d === undefined
  );
}

export class JwksResolver {
  private keys = new Map<string, CryptoKey>();

  constructor(
    private readonly jwksUri: string,
    private readonly fetchImpl: FetchLike,
  ) {}

  /** Resolves a verification key, fetching the set when `kid` is not cached (once per call). */
  async resolve(kid: string): Promise<CryptoKey> {
    const cached = this.keys.get(kid);
    if (cached) return cached;
    await this.refresh();
    const key = this.keys.get(kid);
    if (!key) throw new AzoaAuthError("invalid_token", "Signing key not found in JWKS.");
    return key;
  }

  async refresh(): Promise<void> {
    const response = await this.fetchImpl(this.jwksUri, { headers: { accept: "application/json" } });
    if (!response.ok) throw new AzoaAuthError("invalid_token", `JWKS request failed (${response.status}).`);
    const body = (await response.json()) as { keys?: unknown };
    const next = new Map<string, CryptoKey>();
    for (const candidate of Array.isArray(body.keys) ? body.keys : []) {
      if (!isEs256PublicJwk(candidate)) continue;
      const imported = await globalThis.crypto.subtle.importKey(
        "jwk",
        { kty: candidate.kty, crv: candidate.crv, x: candidate.x, y: candidate.y },
        { name: "ECDSA", namedCurve: "P-256" },
        false,
        ["verify"],
      );
      next.set(candidate.kid, imported);
    }
    this.keys = next;
  }
}
