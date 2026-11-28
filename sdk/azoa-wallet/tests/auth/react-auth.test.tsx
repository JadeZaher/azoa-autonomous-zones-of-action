// @vitest-environment jsdom
import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { AzoaAuthProvider, useAzoaAuth } from "../../src/auth/react/index.js";

afterEach(() => {
  cleanup();
});

function Identity() {
  const auth = useAzoaAuth();
  return <p data-testid="who">{auth.claims ? `${auth.claims.iss}|${auth.claims.sub}` : "signed-out"}</p>;
}

const baseProps = { issuer: "https://issuer.azoa.test", clientId: "c1", redirectUri: "https://rp.test/cb" };

describe("AzoaAuthProvider", () => {
  it("starts signed out", () => {
    render(<AzoaAuthProvider {...baseProps}><Identity /></AzoaAuthProvider>);

    expect(screen.getByTestId("who").textContent).toBe("signed-out");
  });

  it("resets to signed out when the host swaps to a different subject, so one person's identity is never shown for another", () => {
    const { rerender } = render(
      <AzoaAuthProvider {...baseProps} subject="ada" initialClaims={{ iss: baseProps.issuer, sub: "ada-sub" }}><Identity /></AzoaAuthProvider>,
    );
    expect(screen.getByTestId("who").textContent).toBe("https://issuer.azoa.test|ada-sub");

    rerender(<AzoaAuthProvider {...baseProps} subject="grace"><Identity /></AzoaAuthProvider>);

    expect(screen.getByTestId("who").textContent).toBe("signed-out");
  });
});
