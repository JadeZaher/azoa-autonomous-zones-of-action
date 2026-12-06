import { expect, it, vi } from "vitest";
import { AzoaApiClient } from "../../src/api/client.js";
import { SdkErrorCode, userFacingMessage } from "../../src/core/errors.js";

it("sends nothing to a refused origin, reports CONFIGURATION_MISSING and notifies once per request", async () => {
  const fetchMock = vi.fn();
  vi.stubGlobal("fetch", fetchMock);
  const onConfigurationMissing = vi.fn();
  const client = new AzoaApiClient({ baseUrl: "https://site.example", refuseOrigin: "https://site.example", onConfigurationMissing });

  const result = await client.requestBare("POST", "/api/user/login", { email: "a@b.c", password: "x" });

  expect(fetchMock).not.toHaveBeenCalled();
  expect(onConfigurationMissing).toHaveBeenCalledTimes(1);
  expect(result.ok).toBe(false);
  if (result.ok) return;
  expect(result.error.code).toBe(SdkErrorCode.CONFIGURATION_MISSING);
  expect(userFacingMessage(result.error)).toBe("Can't reach AZOA right now");
});

it("calls any other origin as usual", async () => {
  const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, json: async () => ({ isError: false, result: {} }) });
  vi.stubGlobal("fetch", fetchMock);
  const client = new AzoaApiClient({ baseUrl: "https://api.example", refuseOrigin: "https://site.example" });

  expect((await client.request("GET", "/api/network")).ok).toBe(true);
  expect(fetchMock).toHaveBeenCalledWith("https://api.example/api/network", expect.anything());
});
