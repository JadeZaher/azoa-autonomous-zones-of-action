// Registers the custom elements once; safe to call repeatedly and a no-op without a DOM (SSR).
import { createApproveElementClass } from "./azoa-approve.js";
import { createSignInElementClass } from "./azoa-sign-in.js";

export type { AzoaRedirectDetail, AzoaSignInElement } from "./azoa-sign-in.js";
export type { ApprovalStatus, AzoaApprovalDecidedDetail, AzoaApproveElement } from "./azoa-approve.js";

export function defineAzoaElements(): void {
  if (typeof customElements === "undefined" || typeof HTMLElement === "undefined") return;
  if (!customElements.get("azoa-sign-in")) customElements.define("azoa-sign-in", createSignInElementClass());
  if (!customElements.get("azoa-approve")) customElements.define("azoa-approve", createApproveElementClass());
}
