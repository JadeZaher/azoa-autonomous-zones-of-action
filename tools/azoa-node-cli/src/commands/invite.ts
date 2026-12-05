import { httpClientFor, requireSession, resolveProfile, type ResolvedProfile } from "../context.js";
import { AzoaCliError } from "../errors.js";
import { STEP_UP_HEADER, STEP_UP_HEADER_VALUE } from "../http/types.js";
import { createRealInputSource, type InputSource } from "../io/input.js";
import { emit } from "../io/output.js";
import type { CommonOptions } from "./admins.js";
import { runLogin } from "./login.js";

interface InvitationDto {
  id: string;
  kind: string;
  email: string | null;
  displayName: string | null;
  nodeAdminRole: string | null;
  verified: boolean;
  status: string;
  createdAt: string;
  expiresAt: string;
  createdBy: string;
  acceptedAt?: string | null;
  acceptedByUserId?: string | null;
  token?: string;
  inviteUrl?: string;
}

export interface InviteCreateArgs {
  kind: "dapp-builder" | "node-admin";
  email?: string;
  displayName?: string;
  nodeAdminRole?: string;
  verified?: boolean;
  expiresInHours?: number;
  note?: string;
}

/** `/api/operator/invitations` answers bare JSON (no AZOAResult envelope), so this uses `raw` and maps errors itself. */
async function bare<T>(resolved: ResolvedProfile, method: string, path: string, body: unknown, input: InputSource, retried = false): Promise<T> {
  const response = await httpClientFor(resolved).raw(method, path, body);
  if (response.status === 403 && response.headers.get(STEP_UP_HEADER) === STEP_UP_HEADER_VALUE && !retried) {
    await runLogin({ profile: resolved.name, json: false, quiet: true }, input);
    return bare<T>(resolveProfile(resolved.name), method, path, body, input, true);
  }
  const payload = response.result as unknown as { code?: string; message?: string } | null;
  if (response.status >= 400) {
    throw AzoaCliError.fromServerCode(payload?.code ?? "AUTH_FAILED", payload?.message ?? `HTTP ${response.status} calling ${method} ${path}`);
  }
  return payload as T;
}

export async function runInviteCreate(args: InviteCreateArgs, options: CommonOptions, input: InputSource = createRealInputSource()): Promise<InvitationDto> {
  const resolved = resolveProfile(options.profile);
  requireSession(resolved);
  const data = await bare<InvitationDto>(resolved, "POST", "/api/operator/invitations", args, input);
  emit(options.json, `Created ${data.kind} invitation ${data.id} (expires ${data.expiresAt}).\nShown once — deliver out of band:\n${data.inviteUrl}`, data);
  return data;
}

export async function runInviteList(status: string | undefined, options: CommonOptions, input: InputSource = createRealInputSource()): Promise<InvitationDto[]> {
  const resolved = resolveProfile(options.profile);
  requireSession(resolved);
  const query = status ? `?status=${encodeURIComponent(status)}` : "";
  const { items } = await bare<{ items: InvitationDto[] }>(resolved, "GET", `/api/operator/invitations${query}`, undefined, input);
  emit(options.json, items.map((i) => `${i.id}\t${i.kind}\t${i.status}\t${i.email ?? "-"}\t${i.nodeAdminRole ?? "-"}\texpires ${i.expiresAt}`).join("\n") || "(no invitations)", items);
  return items;
}

export async function runInviteRevoke(id: string, options: CommonOptions, input: InputSource = createRealInputSource()): Promise<void> {
  const resolved = resolveProfile(options.profile);
  requireSession(resolved);
  const data = await bare<{ id: string; status: string }>(resolved, "POST", `/api/operator/invitations/${encodeURIComponent(id)}/revoke`, undefined, input);
  emit(options.json, `Invitation ${data.id} is ${data.status}.`, data);
}
