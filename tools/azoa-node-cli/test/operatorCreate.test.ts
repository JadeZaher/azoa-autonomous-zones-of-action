import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { runKeygen } from "../src/commands/keygen.js";
import { runLogin } from "../src/commands/login.js";
import { runOperatorCreate } from "../src/commands/operator.js";
import { EXIT_CODES } from "../src/errors.js";
import { readKeyFileMeta } from "../src/storage/keyFile.js";
import { upsertProfile } from "../src/storage/config.js";
import { FakeInputSource } from "./fixtures/fakeInput.js";
import { FakeNodeServer } from "./fixtures/fakeNodeServer.js";

describe("operator create (platform operator accounts over the admin enrollment)", () => {
  let home: string;
  let server: FakeNodeServer;
  let origin: string;

  beforeEach(async () => {
    home = mkdtempSync(join(tmpdir(), "azoa-cli-operator-"));
    process.env.AZOA_HOME = home;
    server = new FakeNodeServer({ audience: "" });
    origin = await server.listen();
    server.audience = origin;
  });

  afterEach(async () => {
    await server.close();
    delete process.env.AZOA_HOME;
    rmSync(home, { recursive: true, force: true });
  });

  it("creates a custody-operator account and returns its one-time enrollment token", async () => {
    const input = new FakeInputSource({ secrets: ["rootpass123456", "rootpass123456", "rootpass123456"] });
    await runKeygen({ name: "rootOp", kind: "root", passphrase: true, json: false }, input);
    server.rootPublicKeys.add(readKeyFileMeta("rootOp").publicKey);
    upsertProfile("rootOp", { node: origin, keyName: "rootOp", kind: "root" }, true);
    await runLogin({ profile: "rootOp", root: true, json: false }, input);

    const created = await runOperatorCreate({ username: "custody1", displayName: "Custody One", role: "custody-operator" }, { profile: "rootOp", json: true }, input);

    expect(created.enrollmentToken).toBeTruthy();
    expect(created.admin.username).toBe("custody1");
    expect([...server.admins.values()].find((admin) => admin.username === "custody1")?.roleIds).toEqual(["custody-operator"]);
  });

  it.each(["node-owner", "operations", "custody-operator,node-owner"])("refuses role %s before any network call", async (role) => {
    await expect(runOperatorCreate({ username: "ops", displayName: "Ops", role }, { profile: "missing", json: true }))
      .rejects.toMatchObject({ exitCode: EXIT_CODES.USAGE });
    expect(server.requestLog).toHaveLength(0);
  });
});
