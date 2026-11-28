// Canonical JSON for step-up details (RFC 8785 key order, safe integers only). Byte-identical to the authenticator protocol's
// `canonicalJson` and the node's `StepUpCanonicalJson`; shared vectors: tests/AZOA.WebAPI.IntegrationTests/StepUp/Vectors.
// A relying party re-derives the digest it was returned with `sha3-256(utf8(canonicalJson(detail)))` before executing.

/** Canonical text of `value`; throws a TypeError for floats, unsafe integers and unsupported kinds. */
export function canonicalJson(value: unknown): string {
  if (value === null || typeof value === "boolean" || typeof value === "string") return JSON.stringify(value);
  if (typeof value === "number") {
    if (!Number.isSafeInteger(value)) throw new TypeError("canonical JSON accepts only safe integers");
    return String(value);
  }
  if (Array.isArray(value)) return `[${value.map(canonicalJson).join(",")}]`;
  if (typeof value === "object") {
    const entries = Object.entries(value as Record<string, unknown>)
      .filter(([, entry]) => entry !== undefined)
      .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0));
    return `{${entries.map(([key, entry]) => `${JSON.stringify(key)}:${canonicalJson(entry)}`).join(",")}}`;
  }
  throw new TypeError(`canonical JSON cannot encode a ${typeof value}`);
}
