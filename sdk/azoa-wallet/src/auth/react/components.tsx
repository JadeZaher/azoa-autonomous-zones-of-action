// `<SignInButton>` and `<ApproveRequest>`: no inputs, no credential or token entry; they render a button/status and hand URLs to the host.
import { useEffect, useRef, useState } from "react";
import type { AzoaPrompt } from "../oidc-client.js";
import { useAzoaAuth } from "./context.js";
import type { AuthMessages, AuthSlots } from "./context.js";

export interface SignInButtonProps {
  prompt?: AzoaPrompt | readonly AzoaPrompt[];
  /** Overrides the provider's `signIn` copy. */
  label?: string;
  className?: string;
}

export function SignInButton({ prompt, label, className }: SignInButtonProps) {
  const { signIn, busy, messages, slots } = useAzoaAuth();
  const { Button } = slots;
  return (
    <Button variant="primary" className={className} disabled={busy} onClick={() => void signIn(prompt === undefined ? undefined : { prompt })}>
      {busy ? messages.working : (label ?? messages.signIn)}
    </Button>
  );
}

type ApprovalStatus = "pending" | "approved" | "rejected" | "expired" | "consumed";
const STATUSES = new Set<string>(["pending", "approved", "rejected", "expired", "consumed"]);

export interface ApproveRequestProps {
  requestId: string;
  /** The host backend's status route (it proxies `GET api/stepup/approvals/{id}`); `{requestId}` is substituted. */
  statusUrl: string;
  pollIntervalMs?: number;
  /** Fired once at a terminal status. */
  onDecided?: (status: Exclude<ApprovalStatus, "pending">) => void;
  fetch?: (input: string, init?: RequestInit) => Promise<Response>;
  className?: string;
}

function copyFor(status: ApprovalStatus | null, messages: AuthMessages): string {
  switch (status) {
    case "approved":
    case "consumed":
      return messages.approveApproved;
    case "rejected":
      return messages.approveRejected;
    case "expired":
      return messages.approveExpired;
    case null:
      return messages.approveUnavailable;
    default:
      return messages.approvePending;
  }
}

function toneFor(status: ApprovalStatus | null): AlertTone {
  if (status === "approved" || status === "consumed") return "success";
  if (status === "rejected" || status === "expired") return "warning";
  return "info";
}

type AlertTone = "info" | "success" | "warning" | "error";

export function ApproveRequest({ requestId, statusUrl, pollIntervalMs = 2000, onDecided, fetch: fetchOverride, className }: ApproveRequestProps) {
  const { messages, slots, identity } = useAzoaAuth();
  const { Alert }: Pick<AuthSlots, "Alert"> = slots;
  const [status, setStatus] = useState<ApprovalStatus | null>(null);
  const onDecidedRef = useRef(onDecided);
  onDecidedRef.current = onDecided;

  useEffect(() => {
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    setStatus("pending");
    const url = statusUrl.includes("{requestId}") ? statusUrl.replace("{requestId}", encodeURIComponent(requestId)) : statusUrl;
    const poll = async (): Promise<void> => {
      let next: ApprovalStatus | null = null;
      try {
        const response = await (fetchOverride ?? ((input, init) => globalThis.fetch(input, init)))(url, { headers: { accept: "application/json" } });
        if (response.ok) {
          const body = (await response.json()) as { status?: unknown };
          if (typeof body.status === "string" && STATUSES.has(body.status)) next = body.status as ApprovalStatus;
        }
      } catch {
        // Keep polling; a failed read is shown as "checking".
      }
      if (cancelled) return;
      setStatus(next);
      if (next && next !== "pending") {
        try {
          onDecidedRef.current?.(next);
        } catch (error) {
          console.error("azoa-sdk/auth/react: host callback threw", error);
        }
        return;
      }
      timer = setTimeout(() => void poll(), Math.max(pollIntervalMs, 500));
    };
    void poll();
    return () => {
      cancelled = true;
      if (timer !== undefined) clearTimeout(timer);
    };
    // `identity` restarts the poll for a new person; `fetchOverride` is deliberately not a dependency (inline functions would restart it every render).
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [requestId, statusUrl, pollIntervalMs, identity]);

  return (
    <Alert tone={toneFor(status)} className={className}>
      {copyFor(status, messages)}
    </Alert>
  );
}
