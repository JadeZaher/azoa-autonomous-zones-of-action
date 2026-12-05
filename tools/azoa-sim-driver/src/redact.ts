const JWT = /eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*/g;
const BEARER = /Bearer\s+[A-Za-z0-9._~+/=-]{12,}/gi;
const HEADER = /(x-api-key|authorization)"?\s*[:=]\s*"?[^\s",}]+/gi;

/** Removes the configured secrets (any length) and anything shaped like a token from text bound for output or logs. */
export function scrub(text: string, secrets: readonly string[]): string {
  let out = text;
  for (const secret of secrets) if (secret.length > 0) out = out.split(secret).join("[redacted]");
  return out.replace(JWT, "[jwt]").replace(BEARER, "Bearer [redacted]").replace(HEADER, "$1:[redacted]");
}
