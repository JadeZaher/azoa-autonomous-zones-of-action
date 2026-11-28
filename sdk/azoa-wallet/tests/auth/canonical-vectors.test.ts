import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { canonicalJson } from "../../src/auth/canonical-json.js";

/** The same file the C# StepUp tests read; emitted by the authenticator's real noble code (Vectors/emit-vectors.mts). */
const vectors = JSON.parse(
  readFileSync(resolve(__dirname, "../../../../tests/AZOA.WebAPI.IntegrationTests/StepUp/Vectors/approval-vectors.json"), "utf8"),
) as {
  canonicalJson: Array<{ name: string; input: unknown; canonical: string }>;
  rejected: Array<{ name: string; inputText: string }>;
  digests: Array<{ name: string; detail: unknown; canonical: string; digest: string }>;
};

const sha3Digest = (detail: unknown) => `sha3-256:${createHash("sha3-256").update(canonicalJson(detail), "utf8").digest("hex")}`;

describe("shared canonical-JSON vectors", () => {
  it.each(vectors.canonicalJson)("encodes $name byte-for-byte", ({ input, canonical }) => {
    expect(canonicalJson(input)).toBe(canonical);
  });

  it.each(vectors.rejected)("rejects $name", ({ inputText }) => {
    expect(() => canonicalJson(JSON.parse(inputText))).toThrow(TypeError);
  });

  it.each(vectors.digests)("derives the SHA3-256 digest of $name", ({ detail, canonical, digest }) => {
    expect(canonicalJson(detail)).toBe(canonical);
    expect(sha3Digest(detail)).toBe(digest);
  });
});
