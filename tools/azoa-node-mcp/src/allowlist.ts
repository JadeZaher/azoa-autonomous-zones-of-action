import { SEGMENT_CHARACTERS } from "./input.js";
import allowlistDocument from "./route-allowlist.json";

export interface AllowedRoute {
  template: string;
  permission: string | null;
  /** The node demands a recent login even for this GET. */
  recent: boolean;
}

interface Entry extends AllowedRoute {
  method: string;
}

// GET entries only: the generic tool is read-only by construction.
const getRoutes: AllowedRoute[] = (allowlistDocument.entries as Entry[])
  .filter((entry) => entry.method === "GET")
  .map(({ template, permission, recent }) => ({ template, permission, recent }));

/** Reads that can return secrets, and /mcp (the member-facing connector), are never offered through the generic tool. */
const DENIED_PATTERNS: RegExp[] = [/webhook-registration/i, /^\/?mcp$/i];

const PLACEHOLDER_VALUE = new RegExp(`^[${SEGMENT_CHARACTERS}]+$`);

/** Splits a request path into segments, refusing anything that could escape a template (encoding, dot segments, empties). */
function safeSegments(path: string): string[] | null {
  if (!path.startsWith("/api/") || /[?#%\\]/.test(path) || path.includes("//") || path.endsWith("/")) return null;
  const segments = path.slice(1).split("/");
  return segments.some((segment) => segment === "." || segment === "..") ? null : segments;
}

function matches(template: string, segments: string[]): boolean {
  const parts = template.split("/");
  if (parts.length !== segments.length) return false;
  return parts.every((part, index) => {
    const segment = segments[index]!;
    return part.startsWith("{") ? PLACEHOLDER_VALUE.test(segment) && segment !== "." && segment !== ".." : part === segment.toLowerCase();
  });
}

/** The GET entry a path is allowed under, or null: deny by default. */
export function matchAllowedGet(path: string): AllowedRoute | null {
  const segments = safeSegments(path);
  if (!segments || DENIED_PATTERNS.some((pattern) => pattern.test(path))) return null;
  return getRoutes.find((route) => matches(route.template, segments)) ?? null;
}

export function allowedGetTemplates(): string[] {
  return getRoutes.map((route) => route.template);
}
