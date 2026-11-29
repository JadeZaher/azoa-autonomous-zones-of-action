// @vitest-environment jsdom
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import type { AzoaOidcClient, AzoaSession } from "../../src/auth/oidc-client.js";
import { AzoaAuthProvider, useAzoaAuth } from "../../src/auth/react/index.js";

afterEach(() => {
  cleanup();
});

function Identity() {
  const auth = useAzoaAuth();
  return <p data-testid="who">{auth.session ? `${auth.session.claims.iss}|${auth.session.claims.sub}` : "signed-out"}</p>;
}

/** Only the session accessor matters here; every other call would be a protocol round trip. */
function clientWith(session: AzoaSession | null): AzoaOidcClient {
  return { getSession: () => session } as unknown as AzoaOidcClient;
}

const ada: AzoaSession = { claims: { iss: "https://issuer.azoa.test", sub: "ada-sub" }, accessToken: "t", expiresAt: Date.now() + 60_000 };

describe("AzoaAuthProvider", () => {
  it("starts signed out", () => {
    render(<AzoaAuthProvider client={clientWith(null)}><Identity /></AzoaAuthProvider>);

    expect(screen.getByTestId("who").textContent).toBe("signed-out");
  });

  it("resets to signed out when the host swaps to a different subject, so one persons identity is never shown for another", () => {
    const client = clientWith(ada);
    const { rerender } = render(<AzoaAuthProvider client={client} subject="ada"><Identity /></AzoaAuthProvider>);
    expect(screen.getByTestId("who").textContent).toBe("https://issuer.azoa.test|ada-sub");

    rerender(<AzoaAuthProvider client={client} subject="grace"><Identity /></AzoaAuthProvider>);

    expect(screen.getByTestId("who").textContent).toBe("signed-out");
  });
});
