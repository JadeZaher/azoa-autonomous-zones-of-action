// Single redaction point: every outbound protocol line, tool result and log line passes through scrub().
export const PLACEHOLDER = "[redacted]";

const secrets = new Set<string>();

/** Remember an exact secret (key material, TOTP seed/code, session token, passphrase) so it can never be emitted. */
export function registerSecret(value: unknown): void {
  if (typeof value === "string" && value.length >= 6) secrets.add(value);
}

export function scrub(text: string): string {
  let out = text;
  for (const secret of secrets) out = out.split(secret).join(PLACEHOLDER);
  return out;
}
