import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { matchAllowedGet } from "../src/allowlist.js";
import allowlistDocument from "../src/route-allowlist.json";
// @ts-expect-error plain .mjs helper shared with the generator
import { PERMISSIONS_SOURCE, ROUTE_MAP_SOURCE, parseRouteMap } from "../scripts/route-map.mjs";

describe("route allow-list", () => {
  it("matches the C# route-permission map (run `npm run generate:allowlist` after changing it)", () => {
    const fresh = parseRouteMap(readFileSync(ROUTE_MAP_SOURCE, "utf8"), readFileSync(PERMISSIONS_SOURCE, "utf8"));
    expect(allowlistDocument.entries).toEqual(fresh);
  });

  it("never offers /mcp (the member connector, not an operator surface) through the generic read tool", () => {
    expect(matchAllowedGet("mcp")).toBeNull();
    expect(matchAllowedGet("/mcp")).toBeNull();
  });
});
