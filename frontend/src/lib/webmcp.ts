'use client'

import { azoaAuthorizedJson } from './notification-channels'

export interface WebMcpToolDescriptor {
  name: string
  description: string
  inputSchema: Record<string, unknown>
  execute: (args?: Record<string, unknown>) => Promise<unknown>
}

export interface BrowserModelContext {
  registerTool?: (tool: WebMcpToolDescriptor) => void
  unregisterTool?: (name: string) => void
}

type AzoaResultEnvelope<T> = {
  isError?: boolean
  message?: string | null
  result?: T
}

const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export const AZOA_WEBMCP_TOOL_NAMES = [
  'azoa_list_my_workflows',
  'azoa_list_my_runs',
  'azoa_get_notification_channels',
  'azoa_get_webhook_registration',
] as const

export function getBrowserModelContext(): BrowserModelContext | null {
  if (typeof navigator === 'undefined') return null
  const candidate = (navigator as Navigator & { modelContext?: BrowserModelContext }).modelContext
  return candidate && typeof candidate.registerTool === 'function' && typeof candidate.unregisterTool === 'function' ? candidate : null
}

export function isWebMcpSupported(): boolean {
  return getBrowserModelContext() !== null
}

function clampLimit(raw: unknown, fallback = 20): number {
  const parsed = typeof raw === 'number' ? raw : Number(raw)
  if (!Number.isFinite(parsed)) return fallback
  return Math.min(50, Math.max(1, Math.trunc(parsed)))
}

function unwrapAzoaResult<T>(payload: unknown): T {
  if (payload && typeof payload === 'object' && ('result' in payload || 'isError' in payload)) {
    const env = payload as AzoaResultEnvelope<T>
    if (env.isError) {
      throw new Error(env.message || 'AZOA request returned an error.')
    }
    return env.result as T
  }
  return payload as T
}

function projectWorkflowSummary(raw: Record<string, unknown>) {
  return {
    actionId: typeof raw.id === 'string' ? raw.id : null,
    status: raw.status ?? null,
    isPublic: Boolean(raw.isPublic),
    publishedVersionHash: typeof raw.publishedVersionHash === 'string' ? raw.publishedVersionHash : null,
    createdDate: raw.createdDate ?? null,
    untrusted_server_text: {
      name: typeof raw.name === 'string' ? raw.name : null,
      description: typeof raw.description === 'string' ? raw.description : null,
    },
  }
}

function projectRunSummary(raw: Record<string, unknown>) {
  const failReason = typeof raw.failReason === 'string' ? raw.failReason.slice(0, 500) : null
  return {
    runId: typeof raw.id === 'string' ? raw.id : null,
    workflowId: typeof raw.actionId === 'string' ? raw.actionId : null,
    status: raw.status ?? null,
    startedAt: raw.startedAt ?? null,
    endedAt: raw.endedAt ?? null,
    untrusted_server_text: failReason ? { failReason } : null,
  }
}

export type AuthorizedJsonFetcher = <T>(path: string) => Promise<T>

export function buildAzoaWebMcpTools(
  userId: string,
  fetcher: AuthorizedJsonFetcher = azoaAuthorizedJson,
): WebMcpToolDescriptor[] {
  return [
    {
      name: 'azoa_list_my_workflows',
      description: 'List workflow definitions owned by the signed-in AZOA member (read-only).',
      inputSchema: {
        type: 'object',
        properties: {
          limit: { type: 'integer', minimum: 1, maximum: 50 },
        },
      },
      execute: async (args = {}) => {
        const limit = clampLimit(args.limit, 20)
        const envelope = await fetcher<unknown>(`/api/action/user/${encodeURIComponent(userId)}`)
        const rows = unwrapAzoaResult<Array<Record<string, unknown>> | null>(envelope)
        const list = Array.isArray(rows) ? rows.slice(0, limit).map(projectWorkflowSummary) : []
        return { count: list.length, workflows: list }
      },
    },
    {
      name: 'azoa_list_my_runs',
      description: 'List recent runs for an AZOA workflow (or across your top workflows when actionId is omitted).',
      inputSchema: {
        type: 'object',
        properties: {
          actionId: { type: 'string', description: 'Optional workflow UUID filter.' },
          limit: { type: 'integer', minimum: 1, maximum: 50 },
        },
      },
      execute: async (args = {}) => {
        const limit = clampLimit(args.limit, 20)
        if (args.actionId !== undefined && args.actionId !== null && args.actionId !== '') {
          if (typeof args.actionId !== 'string' || !UUID_RE.test(args.actionId.trim())) {
            throw new Error('actionId must be a valid workflow UUID.')
          }
          const validActionId = args.actionId.trim()
          const envelope = await fetcher<unknown>(
            `/api/action/${encodeURIComponent(validActionId)}/runs`,
          )
          const runs = unwrapAzoaResult<Array<Record<string, unknown>> | null>(envelope)
          const list = (Array.isArray(runs) ? runs : [])
            .filter((r) => r.actingTenantId === null || r.actingTenantId === undefined)
            .slice(0, limit)
            .map(projectRunSummary)
          return { count: list.length, runs: list }
        }

        const workflowsEnvelope = await fetcher<unknown>(`/api/action/user/${encodeURIComponent(userId)}`)
        const workflows = unwrapAzoaResult<Array<{ id?: string }> | null>(workflowsEnvelope)
        const ids = (Array.isArray(workflows) ? workflows : [])
          .map((w) => (typeof w?.id === 'string' && UUID_RE.test(w.id.trim()) ? w.id.trim() : null))
          .filter((id): id is string => Boolean(id))
          .slice(0, 5)
        const envelopes = await Promise.all(
          ids.map((id) => fetcher<unknown>(`/api/action/${encodeURIComponent(id)}/runs`)),
        )
        const merged = envelopes
          .flatMap((env) => {
            const rows = unwrapAzoaResult<Array<Record<string, unknown>> | null>(env)
            return Array.isArray(rows) ? rows : []
          })
          .filter((r) => r.actingTenantId === null || r.actingTenantId === undefined)
          .slice(0, limit)
          .map(projectRunSummary)
        return { count: merged.length, runs: merged }
      },
    },
    {
      name: 'azoa_get_notification_channels',
      description: 'Read email/Web Push channel availability, preferences, and masked device list.',
      inputSchema: { type: 'object', properties: {} },
      execute: () => fetcher<Record<string, unknown>>('/api/notification-channels'),
    },
    {
      name: 'azoa_get_webhook_registration',
      description: 'Inspect your tenant outbound webhook destination metadata (secrets omitted).',
      inputSchema: { type: 'object', properties: {} },
      execute: async () => {
        const envelope = await fetcher<unknown>('/api/tenant/webhook-registration')
        return unwrapAzoaResult<Record<string, unknown> | null>(envelope)
      },
    },
  ]
}

export function registerAzoaWebMcpTools(
  userId: string,
  modelContext: BrowserModelContext | null = getBrowserModelContext(),
  fetcher: AuthorizedJsonFetcher = azoaAuthorizedJson,
): () => void {
  if (!userId || !modelContext || typeof modelContext.registerTool !== 'function') {
    return () => {}
  }

  const tools = buildAzoaWebMcpTools(userId, fetcher)
  const registered: string[] = []
  for (const tool of tools) {
    try {
      modelContext.registerTool(tool)
      registered.push(tool.name)
    } catch {
      // Ignore strict/partial browser WebMCP registration failures.
    }
  }

  return () => {
    if (typeof modelContext.unregisterTool !== 'function') return
    for (const name of registered) {
      try {
        modelContext.unregisterTool(name)
      } catch {
        // Ignore teardown errors when the browser has already cleared context.
      }
    }
  }
}
