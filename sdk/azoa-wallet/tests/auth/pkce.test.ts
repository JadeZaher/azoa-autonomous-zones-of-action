import { describe, expect, it } from "vitest";
import { challengeForVerifier, randomUrlSafe } from "../../src/auth/pkce.js";

describe("PKCE S256", () => {
  it("matches the RFC 7636 appendix B vector", async () => {
    const verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";

    expect(await challengeForVerifier(verifier)).toBe("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
  });

  it("creates url-safe verifiers inside the RFC length bounds, never repeating", () => {
    const verifiers = Array.from({ length: 20 }, () => randomUrlSafe(32));

    for (const verifier of verifiers) {
      expect(verifier).toMatch(/^[A-Za-z0-9_-]{43,128}$/);
    }
    expect(new Set(verifiers).size).toBe(verifiers.length);
  });
});
