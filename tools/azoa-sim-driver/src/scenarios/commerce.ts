import type { Scenario } from "./types.ts";
import { ensureMembers } from "./common.ts";
import { StopRun } from "../run.ts";

// Gates: none beyond authentication (CommercialPrimitivesController is plain [Authorize], keyed on the caller's subject id).
// The tenant key is the issuer/requester; children are the payer / holder subjects. PAY steps need the payer's own session
// (invoice/payment-request pay finds the record by the caller), so they are skipped as "needs member session". No chain funding.
// These routes take no Idempotency-Key: the ledger (run id + step) is what prevents a repeat on re-run.
export const commerce: Scenario = {
  name: "commerce",
  summary: "Invoice -> payment request -> ownership receipt between the tenant and two members; list read-backs",
  principal: "tenant API key as issuer; children are subjects only",
  gates: { kyb: "none enforced on these routes", kyc: "none", stepUp: "none", funding: "none (off-chain records)", keyScope: "any valid key" },
  needsGenesis: false,
  routes: [
    "POST /api/commercial/invoices (Controllers/CommercialPrimitivesController.cs:122)", "POST /api/commercial/payment-requests (:174)",
    "POST /api/commercial/ownership-receipts/issue (:211)", "GET .../invoices|payment-requests|ownership-receipts (:113,:165,:201)",
    "POST .../invoices/{id}/pay, .../payment-requests/{id}/pay (:133,:185) skipped: needs payer session",
  ],
  async run(run) {
    const [first, second] = await ensureMembers(run, 2);
    if (!first || !second) throw new StopRun("failed", "commerce needs two members");
    const invoice = await run.write({
      step: "invoice", method: "POST", path: "/api/commercial/invoices",
      body: { title: run.name("invoice", 1), payerSubject: first.userId, currencyCode: "USD", feeMinorUnits: 0, lineItems: [{ description: "zz-sim line", quantity: 1, unitPriceMinorUnits: 100 }], issueAsOpen: true },
      keep: (r) => ({ id: r?.id, status: r?.status }),
    });
    const request = await run.write({
      step: "payment-request", method: "POST", path: "/api/commercial/payment-requests",
      body: { title: run.name("payreq", 1), payerSubject: second.userId, currencyCode: "USD", amountMinorUnits: 100, memo: "zz-sim" },
      keep: (r) => ({ id: r?.id, status: r?.status }),
    });
    const receipt = await run.write({
      step: "ownership-receipt", method: "POST", path: "/api/commercial/ownership-receipts/issue",
      body: { allocationOrSaleId: run.name("sale", 1), holderSubject: first.userId, holderClass: "MEMBER", assetSymbol: "ZZSIM", unitsFormatted: "1", fiatMinorUnits: 100, currencyCode: "USD" },
      keep: (r) => ({ id: r?.receiptId }),
    });
    if (typeof invoice.id === "string") { run.ledger.state.invoices.push({ id: invoice.id, runId: run.runId }); run.ledger.save(); }
    if (run.dryRun) return;
    const invoices = await run.read("invoice-readback", "/api/commercial/invoices");
    run.verify("invoice", Array.isArray(invoices?.result) && invoices.result.some((row: any) => row.id === invoice.id && row.payerSubject === first.userId), "created invoice not in list");
    const requests = await run.read("payment-request-readback", "/api/commercial/payment-requests");
    run.verify("payment-request", Array.isArray(requests?.result) && requests.result.some((row: any) => row.id === request.id), "created payment request not in list");
    const receipts = await run.read("receipt-readback", "/api/commercial/ownership-receipts");
    run.verify("ownership-receipt", Array.isArray(receipts?.result) && receipts.result.some((row: any) => row.receiptId === receipt.id), "issued receipt not in list");
    run.skip("invoice-pay", "payer principal required: the child has no tenant-obtainable session for commercial routes");
    run.skip("payment-request-pay", "payer principal required");
  },
};
