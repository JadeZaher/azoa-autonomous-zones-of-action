import type { NodeText, Say } from "./nodetext.ts";

export type StopKind =
  | "reserve_not_funded" | "capped" | "auth" | "rate_limited" | "posture"   // fatal: end the whole run
  | "gated" | "unavailable" | "needs_member_session" | "failed";            // end only the current scenario

const FATAL: ReadonlySet<StopKind> = new Set(["reserve_not_funded", "capped", "auth", "rate_limited", "posture"]);

export class StopRun extends Error {
  readonly kind: StopKind;
  /** Node-originated text, kept apart from the driver's own message. */
  readonly serverText: NodeText | undefined;
  /** HTTP status of the node's answer, when the stop came from one. */
  httpStatus: number | undefined;
  constructor(kind: StopKind, message: Say, serverText?: NodeText) {
    super(message);
    this.kind = kind;
    this.serverText = serverText;
    this.httpStatus = undefined;
  }
  /** The node clearly refused before doing anything: a 4xx, or a gate that stops before any request is sent. */
  get definiteRefusal(): boolean {
    if (["gated", "auth", "reserve_not_funded", "posture", "capped", "rate_limited"].includes(this.kind)) return true;
    return this.kind === "failed" && this.httpStatus !== undefined && this.httpStatus >= 400 && this.httpStatus < 500;
  }
  get fatal(): boolean { return FATAL.has(this.kind); }
}
