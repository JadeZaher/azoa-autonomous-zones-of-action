import { say } from "./nodetext.ts";
import { StopRun } from "./run-errors.ts";
import { ours } from "./nodetext.ts";

const GUID = /^[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}$/;
// Rejects dot-only segments (`.`, `..`) so an id can never walk a path.
const SAFE_ID = /^(?!\.+$)[A-Za-z0-9._-]{1,128}$/;
const ASSET_ID = /^[0-9]{1,20}$/;

export const isGuid = (value: unknown): value is string => typeof value === "string" && GUID.test(value);

/** Validates an id received from the node before it is stored or placed in a path. */
export function expectId(kind: "guid" | "safe" | "asset", value: unknown, what: string): string {
  const ok = kind === "guid" ? isGuid(value) : kind === "asset" ? typeof value === "string" && ASSET_ID.test(value) : typeof value === "string" && SAFE_ID.test(value);
  if (!ok) throw new StopRun("failed", say`${ours(what)}: the node returned an id with an unexpected shape; step refused`);
  return value as string;
}

export const seg = (value: string): string => encodeURIComponent(value);
