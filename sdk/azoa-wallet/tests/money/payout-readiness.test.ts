import { describe, expect, it } from "vitest";
import { toPayoutReadinessView } from "../../src/money/index.js";
import type { PayoutReadinessView } from "../../src/money/index.js";

describe("toPayoutReadinessView", () => {
  it("keeps only the four partner fields and requires literal true", () => {
    const wire = { available: true, accountOpened: true, readyToReceive: "true", statusMessage: "m", setupUrl: "https://x.test", detailsSubmitted: true } as unknown as PayoutReadinessView;
    const view = toPayoutReadinessView(wire);
    expect(view).toEqual({ available: true, accountOpened: true, readyToReceive: false, statusMessage: "m" });
    expect(Object.keys(view).sort()).toEqual(["accountOpened", "available", "readyToReceive", "statusMessage"]);
  });
});
