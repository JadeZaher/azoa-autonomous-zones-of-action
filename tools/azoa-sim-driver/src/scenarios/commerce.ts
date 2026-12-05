import type { Scenario } from "./types.ts";
import { say } from "../nodetext.ts";
import { ensureMembers } from "./common.ts";
import { expectId, seg } from "../ids.ts";
import { StopRun } from "../run.ts";

// Gates: none beyond authentication (CommercialPrimitivesController is plain [Authorize], keyed on the caller's subject id).
// The tenant key is the issuer and the record OWNER; the service's pay/void act on records the caller owns, so the tenant marks
// them Paid itself (payerSubject is the child's id, recorded only). No chain funding.
// These routes take no Idempotency-Key, so every write leaves a pending marker BEFORE it is sent and a re-run reconciles by
// reading the list back (matching the title/sale id the driver sent) before it decides to send again.
export const commerce: Scenario = {
  name: "commerce",
  summary: "Invoice -> payment request -> ownership receipt (then mark paid) between the tenant and two members; list read-backs",
  principal: "tenant API key as issuer and owner; children are payer/holder subjects",
  credentials: ["tenant"],
  gates: { kyb: "none enforced on these routes", kyc: "none", stepUp: "none", funding: "none (off-chain records)", keyScope: "any valid key" },
  needsGenesis: false,
  routes: [
    "POST /api/commercial/invoices (Controllers/CommercialPrimitivesController.cs:122)", "POST /api/commercial/payment-requests (:174)",
    "POST /api/commercial/ownership-receipts/issue (:211)", "GET .../invoices|payment-requests|ownership-receipts (:113,:165,:201)",
    "POST .../invoices/{id}/pay, .../payment-requests/{id}/pay (:133,:185) owner marks paid",
  ],
  async run(run) {
    const [first, second] = await ensureMembers(run, 2);
    if (!first || !second) throw new StopRun("failed", say`commerce needs two members`);
    const price = run.checkAmount(100n);
    const invoiceTitle = run.name("invoice", 1);
    const requestTitle = run.name("payreq", 1);
    const saleId = run.name("sale", 1);
    const invoicePath = "/api/commercial/invoices";
    const requestPath = "/api/commercial/payment-requests";

    const invoice = await run.write({
      step: "invoice", method: "POST", path: invoicePath, amount: price,
      body: { title: invoiceTitle, payerSubject: first.userId, currencyCode: "USD", feeMinorUnits: 0, lineItems: [{ description: "zz-sim line", quantity: 1, unitPriceMinorUnits: 100 }], issueAsOpen: true },
      reconcile: { listPath: invoicePath, correlation: invoiceTitle, find: (rows) => rows.find((r) => r.title === invoiceTitle && Number(r.totalMinorUnits) === 100) },
      keep: (r) => ({ id: expectId("safe", r?.id, "invoice"), status: r?.status }),
      onRecorded: (kept) => run.ledger.addInvoice(String(kept.id), run.runId),
    });
    const request = await run.write({
      step: "payment-request", method: "POST", path: requestPath, amount: price,
      body: { title: requestTitle, payerSubject: second.userId, currencyCode: "USD", amountMinorUnits: 100, memo: "zz-sim" },
      reconcile: { listPath: requestPath, correlation: requestTitle, find: (rows) => rows.find((r) => r.title === requestTitle && Number(r.amountMinorUnits) === 100) },
      keep: (r) => ({ id: expectId("safe", r?.id, "payment request"), status: r?.status }),
    });
    const receipt = await run.write({
      step: "ownership-receipt", method: "POST", path: "/api/commercial/ownership-receipts/issue", amount: price,
      body: { allocationOrSaleId: saleId, holderSubject: first.userId, holderClass: "MEMBER", assetSymbol: "ZZSIM", unitsFormatted: "1", fiatMinorUnits: 100, currencyCode: "USD" },
      reconcile: { listPath: "/api/commercial/ownership-receipts", correlation: saleId, find: (rows) => rows.find((r) => r.allocationOrSaleId === saleId && Number(r.fiatMinorUnits) === 100) },
      keep: (r) => ({ id: expectId("safe", r?.receiptId, "receipt") }),
    });
    if (run.dryRun) {
      run.record("invoice-pay", "dry-run", "POST", "/api/commercial/invoices/{id}/pay");
      run.record("payment-request-pay", "dry-run", "POST", "/api/commercial/payment-requests/{id}/pay");
      return;
    }
    // Read-backs match what the driver SENT (title / sale id / payer), not two ids the node supplied.
    const invoices = await run.read("invoice-readback", invoicePath);
    const sentInvoice = invoices?.result?.find?.((row: any) => row.title === invoiceTitle);
    run.verify("invoice", Boolean(sentInvoice) && sentInvoice.payerSubject === first.userId && sentInvoice.id === invoice.id, say`created invoice not in list as sent`);
    const requests = await run.read("payment-request-readback", requestPath);
    run.verify("payment-request", Boolean(requests?.result?.find?.((row: any) => row.title === requestTitle && row.id === request.id)), say`created payment request not in list as sent`);
    const receipts = await run.read("receipt-readback", "/api/commercial/ownership-receipts");
    run.verify("ownership-receipt", Boolean(receipts?.result?.find?.((row: any) => row.allocationOrSaleId === saleId && row.receiptId === receipt.id)), say`issued receipt not in list as sent`);

    // pay marks the record Paid for the record's OWNER (FindOwnedInvoiceAsync keys on the caller), so the tenant key may call it.
    await run.write({
      step: "invoice-pay", method: "POST", path: `${invoicePath}/${seg(String(invoice.id))}/pay`, body: { paymentReference: run.name("pay", 1) },
      reconcile: { listPath: invoicePath, correlation: invoiceTitle, find: (rows) => rows.find((r) => r.title === invoiceTitle && Number(r.totalMinorUnits) === 100 && /paid/i.test(r.status)) },
      keep: (r) => ({ status: r?.status }),
    });
    await run.write({
      step: "payment-request-pay", method: "POST", path: `${requestPath}/${seg(String(request.id))}/pay`, body: { paymentReference: run.name("pay", 2) },
      reconcile: { listPath: requestPath, correlation: requestTitle, find: (rows) => rows.find((r) => r.title === requestTitle && Number(r.amountMinorUnits) === 100 && /paid/i.test(r.status)) },
      keep: (r) => ({ status: r?.status }),
    });
    const paidInvoices = await run.read("invoice-paid-readback", invoicePath);
    run.verify("invoice-pay", Boolean(paidInvoices?.result?.find?.((row: any) => row.title === invoiceTitle && /paid/i.test(row.status))), say`invoice is not Paid after pay`);
    const paidRequests = await run.read("payment-request-paid-readback", requestPath);
    run.verify("payment-request-pay", Boolean(paidRequests?.result?.find?.((row: any) => row.title === requestTitle && /paid/i.test(row.status))), say`payment request is not Paid after pay`);
  },
};
