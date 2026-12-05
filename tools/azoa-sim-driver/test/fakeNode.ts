import { createServer, type IncomingMessage, type Server } from "node:http";
import { randomUUID } from "node:crypto";

export const API_KEY = "azk_live_FAKEKEY0123456789abcdef0123456789";

export interface FakeNode {
  url: string;
  requests: { method: string; path: string; idempotencyKey?: string; authenticated: boolean }[];
  writes(): number;
  /** posture and behaviour switches */
  posture: { mainnet: boolean; bridgingDisabled: boolean };
  allocationMode: "ok" | "unfunded" | "leak";
  close(): Promise<void>;
}

const readBody = async (req: IncomingMessage) => {
  let text = "";
  for await (const chunk of req) text += chunk;
  return text ? JSON.parse(text) : undefined;
};

/** HTTP-edge fake: enforces X-Api-Key and Idempotency-Key replay, keeps real rows so read-backs mean something. */
export async function startFakeNode(): Promise<FakeNode> {
  const accounts = new Map<string, any>();
  const byIdempotency = new Map<string, any>();
  const invoices: any[] = [];
  const paymentRequests: any[] = [];
  const receipts: any[] = [];
  const fake: FakeNode = {
    url: "", requests: [], posture: { mainnet: false, bridgingDisabled: true }, allocationMode: "ok",
    writes: () => fake.requests.filter((r) => r.method !== "GET" && !r.path.endsWith("previewOnly")).length,
    close: async () => { await new Promise((done) => server.close(done)); },
  };
  const reply = (res: any, status: number, body: unknown) => { res.writeHead(status, { "content-type": "application/json" }); res.end(JSON.stringify(body)); };
  const ok = (result: unknown) => ({ isError: false, message: "Success", result });

  const server: Server = createServer(async (req, res) => {
    const path = (req.url ?? "").split("?")[0] ?? "";
    const method = req.method ?? "GET";
    const body = await readBody(req);
    const authenticated = req.headers["x-api-key"] === API_KEY;
    const isPreview = body?.previewOnly === true;
    fake.requests.push({ method, path: isPreview ? `${path}#preview` : path, idempotencyKey: req.headers["idempotency-key"] as string | undefined, authenticated });
    const anonymous = path === "/health" || path === "/api/node-transparency/current";
    if (!anonymous && !authenticated) return reply(res, 401, { isError: true, message: "Unauthorized" });

    if (path === "/health") return reply(res, 200, { status: "Healthy", checks: [{ name: "real-value-configuration", status: fake.posture.bridgingDisabled ? "Healthy" : "Degraded", description: fake.posture.bridgingDisabled ? "Real-value bridging is disabled." : "Real-value bridging is ENABLED." }] });
    if (path === "/api/network") return reply(res, 200, ok({ defaultNetwork: fake.posture.mainnet ? "mainnet" : "testnet", blockchainMode: "live", networks: { mainnet: { algorand: { isEnabled: fake.posture.mainnet } }, testnet: { algorand: { isEnabled: true } } } }));
    if (path === "/api/fiat/checkout/capabilities") return reply(res, 200, ok({ available: false, missingConfigurationKeys: ["Fiat:Enabled"], unavailableReason: "not configured" }));
    if (path === "/api/tenant/custodial-accounts/capabilities") return reply(res, 200, ok({ custodyAvailable: true, walletProvisioningReady: true, walletChain: "Algorand", custodyMode: "Platform", kycReady: false, unavailableReason: "SELECTION_REQUIRED" }));
    if (path === "/api/tenant/business-verification") return reply(res, 200, ok({ status: "APPROVED", source: "operator-attested", attestedInTestPosture: true }));
    if (path === "/api/node-transparency/current") return reply(res, 200, ok({ treasuryDestinations: [] }));
    if (path === "/api/dex/capabilities") return reply(res, 200, ok([]));
    if (path.startsWith("/api/hold-commands/")) return reply(res, 200, ok([]));

    const account = /^\/api\/tenant\/custodial-accounts\/([^/]+)$/.exec(path);
    if (account) {
      const subject = account[1]!;
      if (method === "PUT") {
        const key = req.headers["idempotency-key"] as string | undefined;
        if (!key || key.length < 16) return reply(res, 400, { isError: true, message: "Idempotency-Key must be 16-200 characters" });
        const replay = byIdempotency.get(key);
        if (replay) return reply(res, 200, ok(replay));
        const row = { userId: randomUUID(), externalSubject: subject, walletId: randomUUID(), walletAddress: "FAKEADDR" + subject.length, walletReady: true };
        accounts.set(subject, row);
        byIdempotency.set(key, row);
        return reply(res, 200, ok(row));
      }
      const row = accounts.get(subject);
      return row ? reply(res, 200, ok(row)) : reply(res, 404, { isError: true, message: "not found" });
    }

    if (path === "/api/commercial/invoices" && method === "POST") { const row = { id: randomUUID(), status: "Open", ...body, payerSubject: body.payerSubject }; invoices.push(row); return reply(res, 200, ok(row)); }
    if (path === "/api/commercial/invoices") return reply(res, 200, ok(invoices));
    if (path === "/api/commercial/payment-requests" && method === "POST") { const row = { id: randomUUID(), status: "Open", ...body }; paymentRequests.push(row); return reply(res, 200, ok(row)); }
    if (path === "/api/commercial/payment-requests") return reply(res, 200, ok(paymentRequests));
    if (path === "/api/commercial/ownership-receipts/issue") { const row = { receiptId: randomUUID(), ...body }; receipts.push(row); return reply(res, 200, ok(row)); }
    if (path === "/api/commercial/ownership-receipts") return reply(res, 200, ok(receipts));

    if (path.startsWith("/api/allocation/")) {
      if (isPreview) return reply(res, 200, ok({ grossAmount: body.amount, operationId: "00000000-0000-0000-0000-000000000000" }));
      if (fake.allocationMode === "unfunded") return reply(res, 402, { isError: true, message: "Insufficient funds: reserve account below minimum balance" });
      if (fake.allocationMode === "leak") return reply(res, 500, { isError: true, message: `boom while handling key ${API_KEY} and Bearer eyJhbGciOiJIUzI1NiJ9.abcdefghij.klmnopqrst` });
      return reply(res, 200, ok({ operationId: randomUUID(), replayed: false, grossAmount: body.amount, netAmount: body.amount }));
    }
    if (path.startsWith("/api/blockchainoperation/")) return reply(res, 200, ok({ state: "Completed" }));
    reply(res, 404, { isError: true, message: `no route ${method} ${path}` });
  });
  await new Promise<void>((done) => server.listen(0, "127.0.0.1", done));
  fake.url = `http://127.0.0.1:${(server.address() as any).port}`;
  return fake;
}
