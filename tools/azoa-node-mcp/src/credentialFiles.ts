import { spawnSync } from "node:child_process";
import { lstatSync } from "node:fs";
import { parseIcaclsAces } from "../../azoa-node-cli/src/storage/permissions.js";

export class CredentialFileError extends Error {}

const warned = new Set<string>();
const BROAD_WINDOWS_PRINCIPALS = /^(everyone|\*s-1-1-0|builtin[\\/]users|authenticated users|nt authority[\\/]authenticated users)$/i;

function warnOnce(path: string, message: string): void {
  if (warned.has(path)) return;
  warned.add(path);
  process.stderr.write(`azoa-node-mcp: warning: ${message}\n`);
}

/** Refuses symlinks and non-files; warns (once, on stderr) when other users could read the file. Never reads contents. */
export function checkCredentialFile(path: string, label: string): void {
  let stats;
  try {
    stats = lstatSync(path);
  } catch {
    throw new CredentialFileError(`The ${label} does not exist: ${path}`);
  }
  if (stats.isSymbolicLink()) throw new CredentialFileError(`The ${label} is a symbolic link; refusing to follow it: ${path}`);
  if (!stats.isFile()) throw new CredentialFileError(`The ${label} is not a regular file: ${path}`);
  if (process.platform === "win32") return warnOnBroadWindowsAcl(path, label);
  if ((stats.mode & 0o077) !== 0) warnOnce(path, `the ${label} is readable by other users (mode ${(stats.mode & 0o777).toString(8)}): ${path}`);
}

// Windows has no mode bits; ACLs decide. Best effort: if icacls cannot be run or parsed, skip silently (documented in README).
function warnOnBroadWindowsAcl(path: string, label: string): void {
  try {
    const result = spawnSync("icacls", [path], { encoding: "utf8", timeout: 5_000 });
    if (result.status !== 0) return;
    if (parseIcaclsAces(result.stdout, path).some((ace) => BROAD_WINDOWS_PRINCIPALS.test(ace.principal))) {
      warnOnce(path, `the ${label} grants access to a broad group (Everyone/Users): ${path}`);
    }
  } catch {
    // Unparseable icacls output: skip.
  }
}
