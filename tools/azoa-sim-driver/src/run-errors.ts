import type { NodeText, Say } from "./nodetext.ts";

export type StopKind =
  | "reserve_not_funded" | "capped" | "auth" | "rate_limited" | "posture"   // fatal: end the whole run
  | "gated" | "unavailable" | "needs_member_session" | "failed";            // end only the current scenario

const FATAL: ReadonlySet<StopKind> = new Set(["reserve_not_funded", "capped", "auth", "rate_limited", "posture"]);

export class StopRun extends Error {
  readonly kind: StopKind;
  /** Node-originated text, kept apart from the driver's own message. */
  readonly serverText: NodeText | undefined;
  constructor(kind: StopKind, message: Say, serverText?: NodeText) {
    super(message);
    this.kind = kind;
    this.serverText = serverText;
  }
  get fatal(): boolean { return FATAL.has(this.kind); }
}
