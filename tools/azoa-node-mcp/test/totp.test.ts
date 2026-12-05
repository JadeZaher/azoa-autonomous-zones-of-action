import { describe, expect, it } from "vitest";
import { base32Decode, totp } from "../../azoa-node-cli/src/crypto/totp.js";
import { parseTotpSecret } from "../src/config.js";

// RFC 6238 Appendix B, SHA-1, 8 digits at step 30: independent vectors for the production generator.
const RFC_SECRET = Buffer.from("12345678901234567890", "ascii");
describe("TOTP generation", () => {
  it.each([[59, "94287082"], [1111111109, "07081804"], [1234567890, "89005924"], [2000000000, "69279037"]])("RFC 6238 vector T=%i", (time, expected) => {
    expect(totp(RFC_SECRET, time, 30, 8)).toBe(expected);
  });

  it("accepts a seed as bare base32, otpauth URI or JSON", () => {
    const seed = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ"; // RFC secret in base32
    expect(base32Decode(seed).toString("ascii")).toBe("12345678901234567890");
    for (const form of [seed.toLowerCase(), `otpauth://totp/AZOA:ai?secret=${seed}&issuer=AZOA`, JSON.stringify({ totpSecretBase32: seed })]) {
      expect(parseTotpSecret(form).toString("ascii")).toBe("12345678901234567890");
    }
  });
});
