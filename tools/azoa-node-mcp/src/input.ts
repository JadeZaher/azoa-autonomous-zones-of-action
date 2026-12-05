// Argument validation helpers shared by the tools. Every refusal is local: no HTTP call has happened yet.
/** One character class for ids and for allow-list placeholder segments, so an accepted id always matches its route. */
export const SEGMENT_CHARACTERS = "A-Za-z0-9._~:-";
export const ID_PATTERN = new RegExp(`^[${SEGMENT_CHARACTERS}]{1,200}$`);
/** Roles an invitation may name; node-owner is deliberately absent. */
export const INVITABLE_ADMIN_ROLES = ["governance", "operations", "compliance", "auditor", "custody-operator"] as const;
export const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** A refusal made locally, before any HTTP call. */
export class ToolRefusal extends Error {}

export type Args = Record<string, unknown>;

export function exactKeys(args: Args, allowed: string[]): void {
  const unknown = Object.keys(args).filter((key) => !allowed.includes(key));
  if (unknown.length > 0) throw new ToolRefusal(`Unknown argument(s): ${unknown.join(", ")}.`);
}

export function text(args: Args, name: string, options: { required?: boolean; max?: number } = {}): string | undefined {
  const value = args[name];
  if (value === undefined || value === null) {
    if (options.required) throw new ToolRefusal(`${name} is required.`);
    return undefined;
  }
  if (typeof value !== "string" || (options.required && value.trim() === "")) throw new ToolRefusal(`${name} must be a non-empty string.`);
  if (value.length > (options.max ?? 512)) throw new ToolRefusal(`${name} is too long.`);
  return value;
}

export function identifier(args: Args, name: string, required = true): string | undefined {
  const value = text(args, name, { required });
  if (value !== undefined && (!ID_PATTERN.test(value) || value === "." || value === "..")) throw new ToolRefusal(`${name} has characters an id never contains.`);
  return value;
}

export function uuid(args: Args, name: string): string {
  const value = text(args, name, { required: true })!;
  if (!UUID_PATTERN.test(value)) throw new ToolRefusal(`${name} must be a UUID.`);
  return value;
}

export function oneOf<T extends string>(args: Args, name: string, choices: readonly T[], required = true): T | undefined {
  const value = text(args, name, { required });
  if (value !== undefined && !choices.includes(value as T)) throw new ToolRefusal(`${name} must be one of: ${choices.join(", ")}.`);
  return value as T | undefined;
}

export function integer(args: Args, name: string, min: number, max: number): number | undefined {
  const value = args[name];
  if (value === undefined) return undefined;
  if (typeof value !== "number" || !Number.isInteger(value) || value < min || value > max) throw new ToolRefusal(`${name} must be an integer ${min}..${max}.`);
  return value;
}

/** Every write tool carries a non-empty reason. */
export function reasonOf(args: Args): string {
  return text(args, "reason", { required: true, max: 512 })!;
}

/** Query objects of scalar values only; keys are plain identifiers. */
export function queryString(query: unknown): string {
  if (query === undefined) return "";
  if (typeof query !== "object" || query === null || Array.isArray(query)) throw new ToolRefusal("query must be an object of string/number/boolean values.");
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query)) {
    if (!/^[A-Za-z0-9_.-]{1,64}$/.test(key)) throw new ToolRefusal("query keys must be plain identifiers.");
    if (typeof value !== "string" && typeof value !== "number" && typeof value !== "boolean") throw new ToolRefusal("query values must be strings, numbers or booleans.");
    params.set(key, String(value));
  }
  const rendered = params.toString();
  return rendered ? `?${rendered}` : "";
}

/** Strict confirmation gate for consequential writes: nothing is sent unless the caller said yes explicitly. */
export function requireConfirm(args: Args, what: string): void {
  if (args.confirm !== true) throw new ToolRefusal(`Not done: ${what} needs confirm: true. Ask the owner first, then repeat with confirm: true.`);
}

export function pickFields(source: unknown, keys: string[]): Record<string, unknown> {
  const from = (source && typeof source === "object" ? source : {}) as Record<string, unknown>;
  return Object.fromEntries(keys.filter((key) => key in from).map((key) => [key, from[key]]));
}
