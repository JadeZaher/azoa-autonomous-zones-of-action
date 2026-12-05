// Defence in depth, NOT the primary control: the primary control is that no code path emits secrets at all.
// Registered here: session tokens, key material (several encodings), the TOTP seed and the passphrase. TOTP codes are
// deliberately never registered: they expire in 30 s, never appear in responses, and would blank unrelated 6-digit numbers.
export const PLACEHOLDER = "[redacted]";

const secrets = new Set<string>();

/** Remember an exact secret (key material, TOTP seed, session token, passphrase) so it can never be emitted. */
export function registerSecret(value: unknown): void {
  if (typeof value === "string" && value.length >= 6) secrets.add(value);
}

export function scrub(text: string): string {
  let out = text;
  for (const secret of secrets) out = out.split(secret).join(PLACEHOLDER);
  return out;
}
