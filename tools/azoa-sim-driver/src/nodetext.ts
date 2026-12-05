import { clean } from "./untrusted.ts";

/**
 * A string that came from a node response. Only the HTTP layer constructs it (`wrapNodeStrings`); every way of turning
 * it into text (template literal, String(), JSON) yields the cleaned, capped <untrusted_server_text> form, so it cannot be
 * rendered raw. Logic uses the unwrapped `result`; rendering uses the wrapped `texts`.
 */
export class NodeText {
  readonly #value: string;
  constructor(value: string) { this.#value = clean(value); }
  toString(): string { return `<untrusted_server_text>${this.#value}</untrusted_server_text>`; }
  toJSON(): string { return this.toString(); }
}

declare const safeBrand: unique symbol;
/** A string that passed validation (expectId / ident); the only dynamic text `ours` accepts besides literals and Say. */
export type Safe = string & { readonly [safeBrand]: true };
type Literal<T extends string> = string extends T ? never : T;

/** Driver-authored text for `say`: a string literal, a validated id, or an already-built Say. Never a free string. */
export class Ours {
  readonly value: string;
  constructor(value: string) { this.value = value; }
}
export function ours<T extends string>(value: Literal<T> | Safe | Say): Ours { return new Ours(value); }

/** Validates a driver-side identifier (step, scenario, run id, ledger id) before it may be rendered. */
export function ident(value: string): Safe {
  if (!/^[A-Za-z0-9._:/-]{1,128}$/.test(value)) throw new Error("identifier has an unexpected shape");
  return value as Safe;
}

/** Message built by the `say` tag: static driver text plus NodeText / Ours / numbers only. */
export type Say = string & { readonly __say: true };
type Part = NodeText | Ours | number | boolean | bigint;

export function say(strings: TemplateStringsArray, ...values: Part[]): Say {
  let out = strings[0] ?? "";
  values.forEach((value, index) => {
    if (typeof value === "string") throw new TypeError("say`` refuses a raw string: wrap node data as NodeText (from the response) or driver text with ours()");
    out += (value instanceof Ours ? value.value : String(value)) + (strings[index + 1] ?? "");
  });
  return out as Say;
}

const WITHHELD = new Set(["key", "token", "password", "secret", "apikey", "privatekey"]);

/** Deep-copies a JSON value turning every string leaf into NodeText; credential-shaped fields are withheld. */
export function wrapNodeStrings(value: unknown, depth = 0): unknown {
  if (typeof value === "string") return new NodeText(value);
  if (depth > 8 || value === null || typeof value !== "object") return value;
  if (Array.isArray(value)) return value.slice(0, 200).map((item) => wrapNodeStrings(item, depth + 1));
  const out: Record<string, unknown> = Object.create(null);
  for (const [name, item] of Object.entries(value)) if (name !== "__proto__" && name !== "constructor" && name !== "prototype") out[name] = WITHHELD.has(name.toLowerCase()) ? new NodeText("[withheld]") : wrapNodeStrings(item, depth + 1);
  return out;
}

/** Navigate a wrapped tree; anything missing or non-string renders as empty untrusted text. */
export function textAt(texts: unknown, ...path: (string | number)[]): NodeText {
  let current: any = texts;
  for (const step of path) current = current?.[step];
  return current instanceof NodeText ? current : current === undefined || current === null ? new NodeText("") : new NodeText(JSON.stringify(wrapPlain(current)));
}
const wrapPlain = (v: unknown): unknown => (v instanceof NodeText ? String(v) : v);
