// `<azoa-approve>`: live status of a step-up approval. Polls the HOST's status URL (its backend proxies the AZOA API); holds no AZOA credential.
export type ApprovalStatus = "pending" | "approved" | "rejected" | "expired" | "consumed";

export interface AzoaApprovalDecidedDetail {
  requestId: string;
  status: Exclude<ApprovalStatus, "pending">;
}

export interface AzoaApproveElement extends HTMLElement {
  /** Replace `fetch` (tests, or a host wrapper that adds its own headers). */
  fetchImpl: ((input: string, init?: RequestInit) => Promise<Response>) | null;
}

const STATUSES = new Set<string>(["pending", "approved", "rejected", "expired", "consumed"]);
const COPY: Record<ApprovalStatus, string> = {
  pending: "Approve on your AZOA device",
  approved: "Approved",
  rejected: "Declined on your AZOA device",
  expired: "The approval request expired",
  consumed: "Approved",
};
const DEFAULT_POLL_MS = 2000;
const MIN_POLL_MS = 500;

export function createApproveElementClass(): CustomElementConstructor {
  return class AzoaApprove extends HTMLElement implements AzoaApproveElement {
    static observedAttributes = ["request-id", "status-url"];
    fetchImpl: AzoaApproveElement["fetchImpl"] = null;
    private text: HTMLElement | null = null;
    private timer: ReturnType<typeof setTimeout> | null = null;
    private generation = 0;

    connectedCallback(): void {
      if (!this.text) {
        const root = this.shadowRoot ?? this.attachShadow({ mode: "open" });
        const text = document.createElement("div");
        text.setAttribute("role", "status");
        text.setAttribute("part", "status");
        text.textContent = COPY.pending;
        root.append(text);
        this.text = text;
      }
      this.restart();
    }

    disconnectedCallback(): void {
      this.stop();
    }

    attributeChangedCallback(): void {
      if (this.isConnected) this.restart();
    }

    private stop(): void {
      this.generation++;
      if (this.timer !== null) clearTimeout(this.timer);
      this.timer = null;
    }

    private restart(): void {
      this.stop();
      if (this.text) this.text.textContent = COPY.pending;
      const ticket = this.generation;
      void this.poll(ticket);
    }

    private pollIntervalMs(): number {
      const parsed = Number(this.getAttribute("poll-interval"));
      return Number.isFinite(parsed) && parsed > 0 ? Math.max(parsed, MIN_POLL_MS) : DEFAULT_POLL_MS;
    }

    private async poll(ticket: number): Promise<void> {
      const requestId = this.getAttribute("request-id");
      const template = this.getAttribute("status-url");
      if (!requestId || !template) return;
      const url = template.includes("{requestId}") ? template.replace("{requestId}", encodeURIComponent(requestId)) : template;
      let status: ApprovalStatus | null = null;
      try {
        const response = await (this.fetchImpl ?? ((input, init) => globalThis.fetch(input, init)))(url, { headers: { accept: "application/json" } });
        if (response.ok) {
          const body = (await response.json()) as { status?: unknown };
          if (typeof body.status === "string" && STATUSES.has(body.status)) status = body.status as ApprovalStatus;
        }
      } catch {
        // A failed read keeps polling; the last shown status stands.
      }
      // Element was stopped, reconfigured or removed while the read was in flight.
      if (ticket !== this.generation) return;
      if (status && status !== "pending") {
        if (this.text) this.text.textContent = COPY[status];
        this.dispatchEvent(
          new CustomEvent<AzoaApprovalDecidedDetail>("azoa-approval-decided", { detail: { requestId, status }, bubbles: true, composed: true }),
        );
        return;
      }
      this.timer = setTimeout(() => void this.poll(ticket), this.pollIntervalMs());
    }
  };
}
