// Emits approval-vectors.json from the REAL authenticator protocol code (canonicalJson, sha3-256 digest, noble ES256 + ML-DSA-65).
// Run from the authenticator checkout so its node_modules resolve:
//   cd <azoa-authenticator> && npx tsx <this file> [outputPath]
// The C# integration tests (StepUp) and the SDK tests (sdk/azoa-wallet/tests/auth) both read the emitted file.
import { writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const authenticator = process.env.AZOA_AUTHENTICATOR_DIR ?? process.cwd();
const protocol: any = await import(pathToFileURL(resolve(authenticator, 'packages/protocol/src/index.ts')).href);
const suites: any = await import(pathToFileURL(resolve(authenticator, 'packages/suites/src/classical.ts')).href);
const { canonicalJson, digestActionDetail, signingPayload, toBase64Url, verifyApproval, SuiteRegistry } = protocol;

const output = resolve(process.argv[2] ?? resolve(dirname(fileURLToPath(import.meta.url)), 'approval-vectors.json'));

const canonicalCases: Array<{ name: string; input: unknown }> = [
  { name: 'keys sorted by UTF-16 code unit, not insertion order', input: { b: 1, a: 2, B: 3, aa: 4, '': 5 } },
  { name: 'astral key sorts by surrogate code units, before U+FF5E', input: { '～': 1, '\u{1F600}': 2, z: 3 } },
  { name: 'nested objects and arrays keep array order', input: { z: [3, { y: 1, x: 2 }, 1], a: null } },
  { name: 'big amounts travel as decimal strings', input: { amountMinor: '90071992547409930000', currency: 'USD', net: 9007199254740991 } },
  { name: 'negative and zero safe integers', input: { a: -9007199254740991, b: 0, c: -1 } },
  { name: 'control characters escape lowercase, slash and non-ASCII verbatim', input: { s: 'a"b\\c\n\r\t\b\f\u0001\u001f/ü€' } },
  { name: 'null kept, booleans', input: { n: null, t: true, f: false } },
  {
    name: 'payout detail shape (identity-tenancy 13.1)',
    input: {
      tenant: 'f00dfeed', environment: 'live', batchId: 'b-9#1/3', policyVersion: 4,
      lines: [{ lineId: 'l1', payee: 'p1', destination: 'acct_1', net: 12000, currency: 'USD' }],
    },
  },
];

const rejectedInputs = [
  { name: 'float', inputText: '{"a":1.5}' },
  { name: 'unsafe integer 2^53', inputText: '{"a":9007199254740992}' },
  { name: 'unsafe integer 2^53+1', inputText: '{"a":9007199254740993}' },
  { name: 'unsafe negative integer', inputText: '{"a":-9007199254740992}' },
];
for (const rejected of rejectedInputs) {
  let threw = false;
  try { canonicalJson(JSON.parse(rejected.inputText)); } catch { threw = true; }
  if (!threw) throw new Error(`reference canonicalJson accepted ${rejected.name}`);
}

const digestDetails = [
  { name: 'payout batch', detail: canonicalCases[7].input as Record<string, unknown> },
  { name: 'hold start', detail: { tenant: 'f00dfeed', resourceType: 'hold', resourceId: 'h-1', amountMinor: '250000', currency: 'USDC' } },
];

// --- enveloped, device-signed requests ---
const registry = new SuiteRegistry('production').register(suites.es256).register(suites.mlDsa65);
const es = suites.es256.keygen();
const ml = suites.mlDsa65.keygen();
const enrolled = [
  { alg: 'ES256', keyId: 'es256-1', publicKey: es.publicKey },
  { alg: 'ML-DSA-65', keyId: 'mldsa-1', publicKey: ml.publicKey },
];
const policy = { requiredAlgorithms: ['ES256', 'ML-DSA-65'] };
const now = 1_800_000_000;

function request(detail: Record<string, unknown>, expiresAt = now + 120) {
  return {
    context: 'AZOA-APPROVE-v1', requestId: 'r-1', issuer: 'https://issuer.azoa.test', subject: 'u-1', deviceId: 'd-1',
    action: { kind: 'payout.release', summary: 'Release payout', detail, digest: digestActionDetail(detail) },
    issuedAt: now, expiresAt,
  };
}
function sign(req: any) {
  const payload = signingPayload(req);
  return [
    { alg: 'ES256', keyId: 'es256-1', sig: toBase64Url(suites.es256.sign(payload, es.secretKey)) },
    { alg: 'ML-DSA-65', keyId: 'mldsa-1', sig: toBase64Url(suites.mlDsa65.sign(payload, ml.secretKey)) },
  ];
}
function envelopeCase(name: string, req: any, signatures: any[]) {
  const result = verifyApproval({ envelope: { request: req, signatures }, enrolledKeys: enrolled, registry, policy, nowSeconds: now });
  return {
    name,
    requestCanonical: canonicalJson(req),
    signatures,
    nowSeconds: now,
    valid: result.ok,
    expectedCode: result.ok ? null : result.reason,
  };
}

const detailA = { tenant: 'tenant-a', batchId: 'b-1', lines: [{ lineId: 'l1', net: 5000, currency: 'USD' }] };
const detailB = { ...detailA, tenant: 'tenant-b' };
const signedA = request(detailA);
const signaturesA = sign(signedA);
// Tenant swapped after signing: digest left stale.
const swappedStaleDigest = { ...signedA, action: { ...signedA.action, detail: detailB } };
// Tenant swapped and digest recomputed, but the signatures are the old ones.
const swappedFreshDigest = request(detailB);

const envelopes = [
  envelopeCase('valid hybrid approval', signedA, signaturesA),
  envelopeCase('expired', request(detailA, now - 1), sign(request(detailA, now - 1))),
  envelopeCase('ES256 only is missing the ML-DSA-65 signature', signedA, signaturesA.slice(0, 1)),
  envelopeCase('tenant swapped, digest stale', swappedStaleDigest, signaturesA),
  envelopeCase('tenant swapped, digest recomputed, old signatures', swappedFreshDigest, signaturesA),
  envelopeCase('signature over another request', signedA, sign(request({ ...detailA, batchId: 'b-2' }))),
];

const vectors = {
  generatedBy: 'azoa-authenticator packages/protocol + packages/suites (noble); see emit-vectors.mts',
  canonicalJson: canonicalCases.map(({ name, input }) => ({ name, input, canonical: canonicalJson(input) })),
  rejected: rejectedInputs,
  digests: digestDetails.map(({ name, detail }) => ({ name, detail, canonical: canonicalJson(detail), digest: digestActionDetail(detail) })),
  enrolledKeys: enrolled.map((key) => ({ alg: key.alg, keyId: key.keyId, publicKey: toBase64Url(key.publicKey) })),
  requiredAlgorithms: policy.requiredAlgorithms,
  envelopes,
};
writeFileSync(output, `${JSON.stringify(vectors, null, 2)}\n`);
console.log(`wrote ${output}: ${envelopes.map((e) => `${e.name}=${e.valid ? 'ok' : e.expectedCode}`).join('; ')}`);
