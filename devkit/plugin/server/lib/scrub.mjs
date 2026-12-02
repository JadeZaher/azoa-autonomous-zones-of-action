// Single redaction point: every tool result, error and CLI line passes through scrub() (see mcp-server/AGENTS.md section scrubbing).
const KEY_SHAPE = /azoa_[0-9a-f]{64}/gi
export const PLACEHOLDER = '[redacted]'

const secrets = new Set()

/** Remember an exact secret (verifier, stored key) so it is redacted even if its shape is unexpected. */
export function registerSecret(value) {
  if (typeof value === 'string' && value.length >= 8) secrets.add(value)
}

/** @param {unknown} text @returns {string} */
export function scrub(text) {
  let out = String(text)
  for (const secret of secrets) out = out.split(secret).join(PLACEHOLDER)
  return out.replace(KEY_SHAPE, PLACEHOLDER)
}
