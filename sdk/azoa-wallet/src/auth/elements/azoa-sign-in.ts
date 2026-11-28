// `<azoa-sign-in>`: one button in shadow DOM. Collects no credentials; hands the authorize URL to the host. See `src/auth/AGENTS.md` §elements.
import { createAzoaOidcClient } from "../oidc-client.js";
import type { AzoaOidcClient, AzoaPrompt } from "../oidc-client.js";

export interface AzoaRedirectDetail {
  url: string;
}

export interface AzoaSignInElement extends HTMLElement {
  /** Replace the client (tests, or sharing one client with the callback page). */
  client: AzoaOidcClient | null;
}

const PROMPTS = new Set<string>(["login", "create", "consent"]);

export function createSignInElementClass(): CustomElementConstructor {
  return class AzoaSignIn extends HTMLElement implements AzoaSignInElement {
    static observedAttributes = ["label"];
    client: AzoaOidcClient | null = null;
    private button: HTMLButtonElement | null = null;

    connectedCallback(): void {
      if (this.button) return;
      const root = this.shadowRoot ?? this.attachShadow({ mode: "open" });
      const button = document.createElement("button");
      button.type = "button";
      button.setAttribute("part", "button");
      button.textContent = this.getAttribute("label") ?? "Sign in with AZOA";
      button.addEventListener("click", () => void this.start());
      root.append(button);
      this.button = button;
    }

    attributeChangedCallback(name: string, _old: string | null, value: string | null): void {
      if (name === "label" && this.button) this.button.textContent = value ?? "Sign in with AZOA";
    }

    private resolveClient(): AzoaOidcClient {
      if (this.client) return this.client;
      const issuer = this.getAttribute("issuer");
      const clientId = this.getAttribute("client-id");
      const redirectUri = this.getAttribute("redirect-uri");
      if (!issuer || !clientId || !redirectUri) throw new Error("azoa-sign-in needs issuer, client-id and redirect-uri attributes.");
      const scope = this.getAttribute("scope");
      this.client = createAzoaOidcClient({ issuer, clientId, redirectUri, ...(scope ? { scope } : {}) });
      return this.client;
    }

    private async start(): Promise<void> {
      const button = this.button;
      if (!button || button.disabled) return;
      button.disabled = true;
      try {
        const prompt = (this.getAttribute("prompt") ?? "").split(/\s+/).filter((token): token is AzoaPrompt => PROMPTS.has(token));
        const url = await this.resolveClient().startSignIn(prompt.length > 0 ? { prompt } : {});
        const event = new CustomEvent<AzoaRedirectDetail>("azoa-redirect", { detail: { url }, bubbles: true, composed: true, cancelable: true });
        const proceed = this.dispatchEvent(event);
        if (proceed && this.hasAttribute("auto-redirect")) globalThis.location.assign(url);
      } catch (error) {
        this.dispatchEvent(new CustomEvent("azoa-error", { detail: { error }, bubbles: true, composed: true }));
      } finally {
        button.disabled = false;
      }
    }
  };
}
