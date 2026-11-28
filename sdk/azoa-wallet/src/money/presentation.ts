// Amount parsing/formatting, checkout state predicates, the redirect policy and the default copy map. See `src/money/AGENTS.md` §presentation.
import type { FiatSettlementState, TenantKycStatus } from "../api/client.js";
import type { AccountGateState, CheckoutView, MoneyRefusal, MoneyRefusalCode } from "./types.js";

/** The fields every checkout predicate reads; typed loosely because host transports deserialize JSON at runtime. */
export interface CheckoutState {
  status: string;
  settlementState: string;
}

const TERMINAL_CHECKOUT_STATUSES: readonly string[] = ["complete", "failed", "expired"];

/** The node will never reopen this intent (a same-key resend cannot charge again). Not "settled": its money may still be landing. */
export function isTerminalCheckout(intent: CheckoutState): boolean {
  return TERMINAL_CHECKOUT_STATUSES.includes(intent.status) || isSettledCheckout(intent);
}

/** The money outcome is final (funds applied; or provably unpaid and closed), so polling stops and only now may a saved key be forgotten. Unknown values are never final. */
export function isSettledCheckout(intent: CheckoutState): boolean {
  if (intent.settlementState === "funds_applied" || intent.settlementState === "payment_failed") return true;
  return intent.settlementState === "not_started" && (intent.status === "failed" || intent.status === "expired");
}

/** Paid and closed (`complete` + `payment_received`) but its funds have not landed: nothing more can be charged under its key, so the person may acknowledge it. */
export function isAwaitingFundsCheckout(intent: CheckoutState): boolean {
  return intent.status === "complete" && intent.settlementState === "payment_received";
}

/** The person still holds a page they can pay on. */
export function isOpenCheckout(intent: CheckoutState): boolean {
  return intent.status === "awaiting_payment" && intent.settlementState === "not_started";
}

/** A cash-out status that is on its way or paid (the node's `FiatPayoutStatuses`); anything else needs the person's attention. */
export function isCashOutOnTrack(view: { status: string }): boolean {
  return ["requested", "unitscollected", "bankpending", "paid"].includes(String(view.status).toLowerCase());
}

/** An HTTP refusal that is a definite answer for a request key (400/403/404/422); anything else may have been admitted. */
export function isDefiniteRefusal(status: number | undefined): boolean {
  return status === 400 || status === 403 || status === 404 || status === 422;
}

// ISO 4217 minor units (List One, 2025): every active code whose minor unit is not 2, then every code whose minor unit is 2.
const MINOR_DIGITS_NOT_TWO = new Map<string, number>([
  ...["BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF", "UGX", "UYI", "VND", "VUV", "XAF", "XOF", "XPF"].map(code => [code, 0] as const),
  ...["BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND"].map(code => [code, 3] as const),
  ...["CLF", "UYW"].map(code => [code, 4] as const),
]);
const MINOR_DIGITS_TWO = new Set(
  ("AED AFN ALL AMD ANG AOA ARS AUD AWG AZN BAM BBD BDT BGN BMD BND BOB BOV BRL BSD BTN BWP BYN BZD CAD CDF CHE CHF CHW CNY COP "
    + "COU CRC CUC CUP CVE CZK DKK DOP DZD EGP ERN ETB EUR FJD FKP GBP GEL GHS GIP GMD GTQ GYD HKD HNL HRK HTG HUF IDR ILS INR IRR "
    + "JMD KES KGS KHR KPW KYD KZT LAK LBP LKR LRD LSL MAD MDL MGA MKD MMK MNT MOP MRU MUR MVR MWK MXN MXV MYR MZN NAD NGN NIO NOK "
    + "NPR NZD PAB PEN PGK PHP PKR PLN QAR RON RSD RUB SAR SBD SCR SDG SEK SGD SHP SLE SLL SOS SRD SSP STN SVC SYP SZL THB TJS TMT "
    + "TOP TRY TTD TWD TZS UAH USD USN UYU UZS VED VES WST XCD XCG YER ZAR ZMW ZWG ZWL").split(" "),
);

/** Digits between a minor and a major unit of `currencyCode` (ISO 4217), or null for a code this SDK does not know. */
export function currencyMinorDigits(currencyCode: string | null | undefined, explicitDecimals?: number): number | null {
  if (typeof currencyCode !== "string") return null;
  const code = currencyCode.trim().toUpperCase();
  if (explicitDecimals !== undefined) return /^[A-Z][A-Z0-9._-]{0,15}$/u.test(code) && Number.isInteger(explicitDecimals) && explicitDecimals >= 0 && explicitDecimals <= 18 ? explicitDecimals : null;
  return MINOR_DIGITS_NOT_TWO.get(code) ?? (MINOR_DIGITS_TWO.has(code) ? 2 : null);
}

/** Parses a decimal amount in major units (e.g. "12.50") into integer minor units of `currencyCode`; null when not exact or the currency is unknown. */
export function toMinorUnits(text: string, currencyCode: string | null | undefined): number | null {
  const digits = currencyMinorDigits(currencyCode);
  if (digits === null) return null;
  const match = /^(\d{1,9})(?:\.(\d+))?$/.exec(text.trim());
  const fraction = match?.[2] ?? "";
  if (!match || fraction.length > digits) return null;
  return Number(match[1]) * 10 ** digits + Number(fraction.padEnd(digits, "0") || "0");
}

/** Formats integer minor units for display (`1,234.50 USD`); null when the currency is unknown, never a guessed decimal point. */
export function formatMinorUnits(minorUnits: number, currencyCode: string | null | undefined, currencyDecimals?: number): string | null {
  const text = minorUnitsToText(Math.abs(minorUnits), currencyCode, true, currencyDecimals);
  return text === null ? null : `${minorUnits < 0 ? "-" : ""}${text} ${currencyCode!.trim().toUpperCase()}`;
}

/** Minor units as plain decimal text `toMinorUnits` parses back (`1234.50`); null when the currency is unknown. */
export function minorUnitsToText(minorUnits: number, currencyCode: string | null | undefined, grouped = false, currencyDecimals?: number): string | null {
  const digits = currencyMinorDigits(currencyCode, currencyDecimals);
  if (digits === null || !Number.isSafeInteger(minorUnits) || minorUnits < 0) return null;
  const scale = 10n ** BigInt(digits);
  const exact = BigInt(minorUnits);
  const whole = exact / scale;
  const fraction = digits > 0 ? `.${String(exact % scale).padStart(digits, "0")}` : "";
  return `${grouped ? whole.toLocaleString("en-US") : String(whole)}${fraction}`;
}

/** Parses a decimal unit quantity into a base-unit decimal string with exact BigInt math; null when not exact. */
export function toBaseUnits(text: string, decimals: number): string | null {
  if (!Number.isInteger(decimals) || decimals < 0 || decimals > 30) return null;
  const match = /^(\d{1,30})(?:\.(\d+))?$/.exec(text.trim());
  if (!match) return null;
  const fraction = match[2] ?? "";
  if (fraction.length > decimals) return null;
  return (BigInt(match[1]!) * 10n ** BigInt(decimals) + BigInt(fraction.padEnd(decimals, "0") || "0")).toString();
}

/** Formats a base-unit decimal string as whole units for display, without trailing fraction zeros. */
export function formatBaseUnits(baseUnits: string, decimals: number): string {
  if (!/^\d+$/.test(baseUnits)) return baseUnits;
  const value = BigInt(baseUnits);
  const scale = 10n ** BigInt(decimals);
  const fraction = (value % scale).toString().padStart(decimals, "0").replace(/0+$/, "");
  return `${(value / scale).toLocaleString()}${fraction ? `.${fraction}` : ""}`;
}

/** The hosted-page origins the AZOA node hands out: Stripe Checkout, Stripe Connect onboarding, the Identomat and Didit KYC flows. See `src/money/AGENTS.md` §presentation. */
export const DEFAULT_REDIRECT_ORIGINS: readonly string[] = Object.freeze([
  "https://checkout.stripe.com",
  "https://connect.stripe.com",
  "https://widget.identomat.com",
  "https://verify.didit.me",
]);

/** Where a hosted page (payment, verification, payout setup) may send the person. */
export interface RedirectPolicy {
  /** Exact origins admitted on top of `DEFAULT_REDIRECT_ORIGINS` (a Stripe custom domain, a Veriff or hosted-KYC origin, your own pages). */
  allowedOrigins?: readonly string[];
  /** Development only: also admit `http:` on loopback (`localhost`, `127.0.0.1`, `[::1]`). */
  allowLoopbackHttp?: boolean;
}

const LOOPBACK_HOSTS: readonly string[] = ["localhost", "127.0.0.1", "[::1]"];

/** The parsed, normalized URL when `policy` admits it, else null; only listed provider origins pass, so an answer can never send a person elsewhere. */
export function safeRedirectUrl(url: string | null | undefined, policy: RedirectPolicy = {}): string | null {
  if (typeof url !== "string" || url === "") return null;
  let parsed: URL;
  try {
    parsed = new URL(url);
  } catch {
    return null;
  }
  // `https://trusted@elsewhere` reads as the trusted host to a person and goes to `elsewhere`.
  if (parsed.username || parsed.password) return null;
  const devLoopback = policy.allowLoopbackHttp === true && parsed.protocol === "http:" && LOOPBACK_HOSTS.includes(parsed.hostname);
  if (devLoopback) return parsed.href;
  if (parsed.protocol !== "https:") return null;
  const admitted = [...DEFAULT_REDIRECT_ORIGINS, ...(policy.allowedOrigins ?? [])];
  return admitted.some(origin => originOf(origin) === parsed.origin) ? parsed.href : null;
}

function originOf(candidate: string): string | null {
  try {
    return new URL(candidate).origin;
  } catch {
    return null;
  }
}

/** Every sentence the money UI shows; hosts override any part through `messages`. */
export interface MoneyMessages {
  settlement: Record<FiatSettlementState, string>;
  refusal: Partial<Record<MoneyRefusalCode, string>>;
  gate: Record<AccountGateState | "loading", string> & { reviewDue: (date: string) => string };
  kycStatus: Record<TenantKycStatus, string>;
  kycStatusLabel: Record<TenantKycStatus, string>;
  kyc: { title: string; start: string; continue: string; finishSetup: string; checkAgain: string; openVerification: string; simulation: string; copyLink?: string; copied?: string };
  consent: { title: string; active: string; revoked: string; revoke: string; confirmRevoke: string; keep: string; confirmPrompt: string };
  account: { title: string; identityLabel: string; walletLabel: string; walletReady: string; walletPending: string; addressLabel: string };
  addFunds: {
    title: string; description: string; amountLabel: string; submit: string; unavailable: string;
    invalidAmount: string; outOfRange: (minimum: string, maximum: string) => string; resumedFinished: string;
  };
  checkout: {
    title: string; loading: string; expired: string; confirming: string; clearing: string; cannotConfirm: string; openPaymentPage: string; check: string;
    paid: (amount: string) => string; expires: (date: string) => string;
    /** Acknowledges a paid payment whose funds have not landed (`isAwaitingFundsCheckout`), freeing the form. */
    acknowledge: string;
    /** After acknowledging: received, funds not landed yet. `amount` is null when the currency is unknown. */
    acknowledged: (amount: string | null) => string;
  };
  pending: {
    notConfirmed: (summary: string) => string;
    /** `amount` is null when the currency is unknown, so no amount is guessed. */
    summary: Record<PendingKind, (amount: string | null) => string>;
    detail: Record<PendingKind, string>;
    resume: Record<PendingKind, string>;
    discard: string;
    discarded: string;
    /** Checkout discard: the node voided the key, so nothing can be paid under it. */
    voided: string;
    /** Checkout discard: the node says a payment was or may be made under the key, so it was kept and is shown. */
    revealed: string;
    /** Checkout discard: the node could not decide (provider unreadable, busy), so the key was kept. */
    discardUnconfirmed: string;
    /** Checkout resume: the node proved no payment page was ever created under the key (`INTENT_EXPIRED` on a `starting` claim). */
    neverStarted: string;
    /** The saved request was resolved or discarded in another window before this one resent it; nothing was sent. */
    superseded: string;
    /** Another window saved a different request in its place before this one resent it; nothing was sent. */
    replaced: string;
    /** Re-asks about a request the server holds for review (same key, so it cannot charge twice). */
    checkAgain: string;
  };
  cashOut: {
    title: string; amountLabel: string; submit: string; cashableLabel: string; onHoldLabel: string; availableFromLabel: string;
    outOfRange: (minimum: string, maximum: string) => string; historyTitle: string; historyEmpty: string; notReady: string;
  };
  destination: {
    title: string; start: string; continue: string; openSetupPage: string; outstanding: (count: number) => string;
    accountHolderOnly: string; accountHolderAction: string;
  };
  sale: {
    title: string; quantityLabel: string; availableLabel: string; getQuote: string; submit: string;
    quoteSummary: (quantity: string, proceeds: string) => string; quoteExpires: (date: string) => string; invalidQuantity: (available: string) => string;
  };
  balance: { title: string; availableLabel: string; onHoldLabel: string; availableFrom: (date: string) => string };
  common: { refresh: string; retryAfter: (seconds: number) => string; genericRefusal: string; unknownCurrency: string; amountUnavailable: string };
}

/** Which kind of saved request a pending notice describes. */
export type PendingKind = "checkout" | "cashOut" | "sale";

/** Section-wise partial override of {@link MoneyMessages}. */
export type MoneyMessagesOverride = { [Section in keyof MoneyMessages]?: Partial<MoneyMessages[Section]> };

/** The SDK's default copy (English). */
export const defaultMoneyMessages: MoneyMessages = {
  settlement: {
    not_started: "Waiting for your payment.",
    payment_received: "Your payment cleared. The funds are being added to your account.",
    funds_applied: "The funds are in your account.",
    payment_failed: "The payment did not go through. Nothing was added.",
  },
  refusal: {
    setup_required: "Finish verifying your identity. Check any saved request separately.",
    consent_revoked: "This app no longer has payment permission. A saved request still needs its outcome checked.",
    account_holder_required: "Only you can set up where your money is paid out, signed in to your AZOA account directly. This app cannot do it for you.",
    kyb_required: "New payments are paused while this app renews its business verification. Check any saved request separately.",
    payments_not_configured: "Payments are not configured here. Earlier requests still need their outcomes checked.",
    rail_busy: "The payment service is busy. Keep the saved request and check again shortly.",
    unconfirmed: "The answer did not arrive, so it is not known whether this went through. Resuming it cannot charge or pay twice.",
    needs_review: "This payment needs a manual check before it can continue — we'll follow up.",
    unauthenticated: "Your session expired. Sign in again.",
  },
  gate: {
    loading: "Checking your account…",
    ready: "Your account is ready for payments.",
    setup: "Finish setting up your account to add or cash out money.",
    review: "Your identity is verified and an additional compliance check is under review. Nothing more is needed from you; payments open once it is resolved.",
    revoked: "New payment instructions are paused until this app has your permission. Earlier requests are checked separately.",
    unavailable: "Payments are not available for your account right now.",
    reviewDue: date => `Expected by ${date}.`,
  },
  kycStatus: {
    Unknown: "Before you can add or cash out money, verify your identity. It takes a few minutes.",
    Pending: "Your verification has started. Continue where you left off.",
    PendingVendorCredentials: "Identity verification is queued while provider credentials finish activating. Keep this page open or return shortly to open your hosted check.",
    Approved: "Your identity is verified.",
    Rejected: "Your verification was not approved. You can try again.",
    UnderReview: "Your identity is verified and an additional compliance check is under review. Nothing more is needed from you.",
  },
  kycStatusLabel: {
    Unknown: "Not started",
    Pending: "In progress",
    PendingVendorCredentials: "Queued (provider setup)",
    Approved: "Verified",
    Rejected: "Not approved",
    UnderReview: "Under review",
  },
  kyc: {
    title: "Verify your identity",
    start: "Verify your identity",
    continue: "Continue verification",
    finishSetup: "Finish setting up your account",
    checkAgain: "I finished — check again",
    openVerification: "Open the verification page",
    copyLink: "Copy verification link",
    copied: "Verification link copied",
    simulation: "This node simulates verification for development.",
  },
  consent: {
    title: "Payment permission",
    active: "This app may manage payments for your account.",
    revoked: "New payment instructions are paused until permission is granted again. Earlier requests may still complete.",
    revoke: "Withdraw permission",
    confirmRevoke: "Yes, withdraw permission",
    keep: "Keep it",
    confirmPrompt: "Withdrawing blocks new payment instructions. Requests already admitted may still complete.",
  },
  account: { title: "Your account", identityLabel: "Identity", walletLabel: "Wallet", walletReady: "Ready", walletPending: "Being set up", addressLabel: "Address" },
  addFunds: {
    title: "Add funds",
    description: "Pay by card. Your balance changes only after the payment provider confirms the money arrived.",
    amountLabel: "Amount",
    submit: "Continue to payment",
    unavailable: "Payments are not available right now.",
    invalidAmount: "Enter an amount like 25 or 25.50.",
    outOfRange: (minimum, maximum) => `Enter an amount between ${minimum} and ${maximum}.`,
    resumedFinished: "This matched your earlier payment, which has already finished. Nothing new was charged.",
  },
  checkout: {
    title: "Payment",
    loading: "Reading the payment…",
    expired: "The payment page expired. Nothing was charged.",
    confirming: "Your payment page is finished. Confirming the payment with the provider…",
    clearing: "Your payment is still clearing. The funds are added once it clears; nothing more is needed from you.",
    cannotConfirm: "We can't confirm where this payment stands right now. We'll keep checking, and nothing new will be charged.",
    openPaymentPage: "Continue to the payment page",
    check: "Check payment",
    paid: amount => `Paid: ${amount}`,
    expires: date => `The payment page works until ${date}.`,
    acknowledge: "Got it",
    acknowledged: amount =>
      `Your payment${amount ? ` of ${amount}` : ""} was received. The funds are still being added to your balance — if they don't appear soon, contact support.`,
  },
  pending: {
    notConfirmed: summary => `${summary} has not been confirmed yet.`,
    summary: {
      checkout: amount => (amount ? `A payment of ${amount}` : "A payment"),
      cashOut: amount => (amount ? `A cash-out of ${amount}` : "A cash-out"),
      sale: amount => (amount ? `A sale for ${amount}` : "A sale"),
    },
    detail: {
      checkout: "Resuming reopens that same payment instead of starting a second one. Discarding cancels it with the payment service first; if it may already have been paid, it is kept and shown to you instead.",
      cashOut: "Resuming checks the same cash-out. Cancellation asks the service to void an unused key or reveal the cash-out already admitted.",
      sale: "Resuming checks the same quoted sale. Cancellation asks the host to void an unused key or reveal the sale already admitted.",
    },
    resume: { checkout: "Resume that payment", cashOut: "Resume that cash-out", sale: "Resume that sale" },
    discard: "Check or cancel request",
    discarded: "The unconfirmed request was discarded. Enter an amount to start a new one.",
    voided: "That payment was cancelled with the payment service, so nothing can be paid under it. Enter an amount to start a new one.",
    revealed: "That payment may already have gone through, so it was kept instead of discarded. Nothing new will be charged; its status is below.",
    discardUnconfirmed: "That payment could not be checked with the payment service right now, so it was kept. Nothing new was started; try discarding it again shortly.",
    neverStarted: "That payment never started. Nothing was charged. Enter an amount to start a new one.",
    superseded: "That request was resolved or discarded in another window, so nothing was sent from here.",
    replaced: "Another window replaced that request with a new one, so nothing was sent from here.",
    checkAgain: "Check again",
  },
  cashOut: {
    title: "Cash out",
    amountLabel: "Amount",
    submit: "Cash out",
    cashableLabel: "Cashable now",
    onHoldLabel: "Still on hold",
    availableFromLabel: "Held part frees up",
    outOfRange: (minimum, maximum) => `Enter an amount between ${minimum} and ${maximum}.`,
    historyTitle: "History",
    historyEmpty: "No cash-outs yet.",
    notReady: "Set up your payout account before cashing out.",
  },
  destination: {
    title: "Payout account",
    start: "Set up payout account",
    continue: "Continue setup",
    openSetupPage: "Open the setup page",
    outstanding: count => `${count} item(s) still needed by the provider.`,
    accountHolderOnly: "Only you can set up where your money is paid out, signed in to your AZOA account directly. This app cannot do it for you.",
    accountHolderAction: "Set it up in AZOA",
  },
  sale: {
    title: "Sell units",
    quantityLabel: "Quantity",
    availableLabel: "Available to sell",
    getQuote: "Get a price",
    submit: "Sell",
    quoteSummary: (quantity, proceeds) => `Sell ${quantity} for ${proceeds}.`,
    quoteExpires: date => `This price holds until ${date}.`,
    invalidQuantity: available => `Enter a quantity up to ${available}.`,
  },
  balance: {
    title: "Balance",
    availableLabel: "Available",
    onHoldLabel: "On hold",
    availableFrom: date => `Held funds free up on ${date}.`,
  },
  common: {
    refresh: "Refresh",
    retryAfter: seconds => `Try again in ${seconds} seconds.`,
    genericRefusal: "This call could not continue. Check any saved request before starting another.",
    unknownCurrency: "Amounts in this currency cannot be entered here, so nothing was sent.",
    amountUnavailable: "—",
  },
};

/** Merges a host override over the defaults, section by section. */
export function mergeMoneyMessages(override?: MoneyMessagesOverride): MoneyMessages {
  if (!override) return defaultMoneyMessages;
  const merged = { ...defaultMoneyMessages } as Record<keyof MoneyMessages, unknown>;
  for (const section of Object.keys(override) as (keyof MoneyMessages)[]) {
    merged[section] = { ...defaultMoneyMessages[section], ...override[section] };
  }
  return merged as MoneyMessages;
}

/** The sentence for a refusal: the copy map's sentence for its code, else what the transport said. */
export function describeRefusal(refusal: MoneyRefusal, messages: MoneyMessages = defaultMoneyMessages): string {
  const sentence = messages.refusal[refusal.code]?.trim() || refusal.message.trim() || messages.common.genericRefusal;
  return refusal.retryAfterSeconds ? `${sentence} ${messages.common.retryAfter(refusal.retryAfterSeconds)}` : sentence;
}

/** The person-facing sentence for where a checkout stands. Only `funds_applied` says the balance moved; only an open page says "waiting". */
export function describeSettlement(view: Pick<CheckoutView, "status" | "settlementState">, messages: MoneyMessages = defaultMoneyMessages): string {
  const status: string = view.status;
  const settlement: string = view.settlementState;
  if (status === "expired" && (settlement === "not_started" || settlement === "payment_failed")) return messages.checkout.expired;
  if (settlement === "funds_applied" || settlement === "payment_received" || settlement === "payment_failed") {
    return messages.settlement[settlement as FiatSettlementState];
  }
  if (settlement === "not_started") {
    if (status === "failed") return messages.settlement.payment_failed;
    if (status === "awaiting_payment" || status === "starting") return messages.settlement.not_started;
    // AwaitingOutcome / Resuming: the person finished paying with a method that clears later (e.g. ACH).
    if (status === "processing") return messages.checkout.clearing;
  }
  // `complete` with nothing cleared yet (or a value this SDK does not know): never "waiting for your payment".
  return messages.checkout.confirming;
}
