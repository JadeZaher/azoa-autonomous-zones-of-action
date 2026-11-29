// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { defineAzoaElements } from "../../src/auth/elements/index.js";
import type { AzoaSignInElement } from "../../src/auth/elements/index.js";
import { createAzoaOidcClient } from "../../src/auth/oidc-client.js";
import { CLIENT_ID, ISSUER, REDIRECT_URI, createFakeOp, createSigningKey } from "./jwt-fixtures.js";

beforeAll(() => {
  defineAzoaElements();
  defineAzoaElements();   // idempotent: a second call must not throw "already defined"
});

afterEach(() => {
  document.body.innerHTML = "";
  vi.useRealTimers();
});

function mount(html: string): HTMLElement {
  document.body.innerHTML = html;
  return document.body.firstElementChild as HTMLElement;
}

describe("<azoa-sign-in>", () => {
  it("renders one button and no credential fields in its shadow DOM", () => {
    const element = mount(`<azoa-sign-in issuer="https://issuer.azoa.test" client-id="c1" redirect-uri="https://rp.test/cb"></azoa-sign-in>`);

    expect(element.shadowRoot!.querySelectorAll("button")).toHaveLength(1);
    expect(element.shadowRoot!.querySelectorAll("input, textarea, [type=password]")).toHaveLength(0);
  });

  it("hands the URL to the host via a cancelable azoa-redirect event and does not navigate when prevented", async () => {
    const element = mount(`<azoa-sign-in issuer="https://issuer.azoa.test" client-id="c1" redirect-uri="https://rp.test/cb" auto-redirect></azoa-sign-in>`);
    const op = createFakeOp([await createSigningKey("k1")]);
    (element as AzoaSignInElement).client = createAzoaOidcClient({ issuer: ISSUER, clientId: CLIENT_ID, redirectUri: REDIRECT_URI, fetch: op.fetch });
    const seen: CustomEvent[] = [];
    element.addEventListener("azoa-redirect", (event) => {
      seen.push(event as CustomEvent);
      event.preventDefault();
    });

    element.shadowRoot!.querySelector("button")!.click();
    await vi.waitFor(() => expect(seen).toHaveLength(1));

    expect(seen[0]!.cancelable).toBe(true);
    expect(String(seen[0]!.detail.url)).toContain("/connect/authorize");
    expect(seen[0]!.defaultPrevented).toBe(true);
  });
});

describe("<azoa-approve>", () => {
  it("polls the host status-url and stops at a terminal status, announcing the decision", async () => {
    vi.useFakeTimers();
    const statuses = ["pending", "pending", "approved"];
    const fetchMock = vi.fn(async () => new Response(JSON.stringify({ requestId: "r1", status: statuses.shift() ?? "approved" })));
    vi.stubGlobal("fetch", fetchMock);
    const element = mount(`<azoa-approve request-id="r1" status-url="/api/azoa/approvals/r1" poll-interval="1000"></azoa-approve>`);
    const decided = vi.fn();
    element.addEventListener("azoa-approval-decided", (event) => decided((event as CustomEvent).detail));

    await vi.advanceTimersByTimeAsync(10_000);

    expect(decided).toHaveBeenCalledOnce();
    expect(decided.mock.calls[0]![0]).toMatchObject({ status: "approved" });
    const callsAtTerminal = fetchMock.mock.calls.length;
    await vi.advanceTimersByTimeAsync(10_000);
    expect(fetchMock.mock.calls.length).toBe(callsAtTerminal);
    vi.unstubAllGlobals();
  });
});
