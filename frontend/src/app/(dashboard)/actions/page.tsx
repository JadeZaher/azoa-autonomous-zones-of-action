'use client'

import { useState, useCallback, useEffect, useMemo, useRef } from 'react'
import { Check, ChevronRight, Copy } from 'lucide-react'
import { scheduleEffect } from '@/lib/async-effect'
import { Card, CardContent } from '@/components/ui/card'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Badge } from '@/components/ui/badge'
import { Checkbox } from '@/components/ui/checkbox'
import { Separator } from '@/components/ui/separator'
import { JsonViewer } from '@/components/shared/json-viewer'
import { ResultDisplay } from '@/components/shared/result-display'
import { ErrorBanner } from '@/components/shared/error-banner'
import { LoadingSkeleton } from '@/components/shared/loading-skeleton'
import { azoa, isOk } from '@/lib/azoa'
import { useAzoa } from '@/lib/azoa-auth'
import { DagFlow } from '@/components/action-builder/dag-flow'
import { ActionCanvas, type BuiltGraph, type NodeTemplateMeta } from '@/components/action-builder/action-canvas'
import { ACTION_PRESETS, type ActionPreset } from '@/components/action-builder/presets'
import { NodeTemplateCreator } from '@/components/action-builder/node-template-creator'
import { RunPanel } from '@/components/action-builder/run-panel'
import { WorkflowDesigner } from '@/components/action-builder/workflow-designer'
import { designerDraftPreset, type DesignerDraft } from '@/components/action-builder/workflow-designer-types'
import { OwnerAccessControls } from '@/components/action-access/owner-access-controls'
import { MarketplaceAccessAction } from '@/components/action-access/marketplace-access-action'
import { MyRequestsPanel } from '@/components/action-access/my-requests-panel'
import { RunAccessBadge } from '@/components/action-access/access-badge'
import type { ActionRunAccess, WorkflowRunResult } from 'azoa-sdk'
import { WorkflowsHome } from '@/components/workflows/workflows-home'
import { RulesPanel } from '@/components/workflows/rules-panel'
import { explainValidationMessage, splitServerMessages } from '@/components/workflows/rules'

const STARTER_PRESET_IDS = ['scrum-create-project', 'gated-branch', 'loan-tracker', 'linear-holon'] as const
const STARTER_PRESETS = STARTER_PRESET_IDS
  .map((id) => ACTION_PRESETS.find((preset) => preset.id === id))
  .filter((preset): preset is ActionPreset => preset !== undefined)

// ─── Types ───

interface ActionDefinition {
  id: string
  name: string
  description?: string
  status: string
  userId: string
  isPublic: boolean
  runAccess?: ActionRunAccess
  invitedUserIds?: string[]
  originUserId?: string
  nodes: Array<{ id: string; name: string; nodeType: string; state: string; executionOrder: number; isEntry: boolean; isTerminal: boolean; output?: string; error?: string }>
  edges: Array<{ id: string; sourceNodeId: string; targetNodeId: string; edgeType: string; condition?: string }>
  dependencies: unknown[]
  createdDate: string
  completedDate?: string
  metadata: Record<string, string>
}

interface ActionTemplate {
  id: string
  name: string
  description?: string
  version: string
  isPublic: boolean
  tags: string[]
}

// ─── Status colors ───

function statusBadge(status: string) {
  const colors: Record<string, string> = {
    Draft: 'bg-gray-100 text-gray-800 dark:bg-gray-800 dark:text-gray-200',
    Active: 'bg-blue-100 text-blue-800 dark:bg-blue-900/30 dark:text-blue-300',
    Completed: 'bg-green-100 text-green-800 dark:bg-green-900/30 dark:text-green-300',
    Failed: 'bg-red-100 text-red-800 dark:bg-red-900/30 dark:text-red-300',
    Archived: 'bg-yellow-100 text-yellow-800 dark:bg-yellow-900/30 dark:text-yellow-300',
  }
  return <Badge className={colors[status] ?? 'bg-muted text-muted-foreground'}>{status}</Badge>
}

/** Fetch node templates and normalize them into palette-meta shape. */
function useNodeTemplates() {
  const [templates, setTemplates] = useState<NodeTemplateMeta[]>([])
  const latest = useRef(0)

  useEffect(() => () => {
    latest.current++
  }, [])

  const reload = useCallback(async () => {
    const seq = ++latest.current
    const res = await azoa.api.request<Array<{ id: string; name: string; nodeType: string; description?: string; defaultConfig?: string }>>(
      'GET',
      '/api/action/node-templates',
    )
    if (seq !== latest.current) return
    if (isOk(res)) {
      setTemplates(
        res.value.map((t) => ({
          id: t.id,
          name: t.name,
          nodeType: t.nodeType,
          description: t.description,
          defaultConfig: t.defaultConfig,
        })),
      )
    }
  }, [])

  useEffect(() => scheduleEffect(reload), [reload])

  return { templates, reload }
}

// ─── My Actions ───

/** Render a server validation error as the rule sentence it breaks, with the steps it names. */
function ValidationErrorList({ message }: { message: string }) {
  const explained = splitServerMessages(message).map(explainValidationMessage)
  return (
    <ul role="alert" className="space-y-1 rounded border border-red-200 bg-red-50 p-2 text-xs text-red-700 dark:bg-red-900/20 dark:text-red-400">
      {explained.map((item, i) => (
        <li key={i} className="flex gap-1">
          <span aria-hidden>✕</span>
          <span>
            {item.sentence}
            {item.steps.length > 0 && <> Steps: <strong>{item.steps.join(', ')}</strong>.</>}
            {item.ruleId && <details className="mt-0.5"><summary className="cursor-pointer">Server message</summary>{item.detail}</details>}
          </span>
        </li>
      ))}
    </ul>
  )
}

function ActionList() {
  const { userId } = useAzoa()
  const [actions, setActions] = useState<ActionDefinition[]>([])
  const [selected, setSelected] = useState<ActionDefinition | null>(null)
  const [loading, setLoading] = useState(false)
  const [listError, setListError] = useState<string | null>(null)
  const [actionError, setActionError] = useState<string | null>(null)
  const [actionResult, setActionResult] = useState<unknown>(null)
  const [actionLoading, setActionLoading] = useState(false)
  const [detailTab, setDetailTab] = useState<'dag' | 'runs' | 'actions' | 'raw'>('dag')
  const [copiedActionId, setCopiedActionId] = useState<string | null>(null)
  const latestActions = useRef(0)

  useEffect(() => () => {
    latestActions.current++
  }, [])

  const copyActionId = async (id: string) => {
    if (typeof navigator === 'undefined' || !navigator.clipboard) return
    await navigator.clipboard.writeText(id)
    setCopiedActionId(id)
    setTimeout(() => setCopiedActionId((curr) => (curr === id ? null : curr)), 1800)
  }

  const loadActions = useCallback(async () => {
    const seq = ++latestActions.current
    if (!userId) return
    setLoading(true)
    setListError(null)
    try {
      const result = await azoa.api.request<ActionDefinition[]>('GET', `/api/action/user/${userId}`)
      if (seq !== latestActions.current) return
      if (isOk(result)) setActions(result.value)
      else setListError(result.error.message)
    } catch (e) {
      if (seq !== latestActions.current) return
      setListError(e instanceof Error ? e.message : 'Unknown error')
    } finally {
      if (seq === latestActions.current) setLoading(false)
    }
  }, [userId])

  // Load on mount so a just-created action is listed without a manual reload (QA L8).
  // Deferred one microtask: a one-shot read against the API, not state derived during the effect (react-hooks/set-state-in-effect).
  useEffect(() => (userId ? scheduleEffect(loadActions) : undefined), [userId, loadActions])

  const loadAction = async (id: string) => {
    const result = await azoa.api.request<ActionDefinition>('GET', `/api/action/${id}`)
    if (isOk(result)) setSelected(result.value)
  }

  const runAction = async (label: string, fn: () => Promise<unknown>) => {
    setActionLoading(true)
    setActionResult(null)
    setActionError(null)
    try {
      const result = (await fn()) as { ok: boolean; value?: unknown; error?: { message: string; status?: number } }
      if (result.ok) {
        setActionResult(result.value)
        if (selected) await loadAction(selected.id)
        // Reload list to reflect status changes (e.g. publish flips Draft→Active).
        await loadActions()
      } else {
        setActionError(result.error ? authoringRefusal(result.error) : `${label} failed`)
      }
    } catch (e) {
      setActionError(e instanceof Error ? e.message : 'Unknown error')
    } finally {
      setActionLoading(false)
    }
  }

  const toggle = (q: ActionDefinition) => {
    if (selected?.id === q.id) {
      setSelected(null)
    } else {
      void loadAction(q.id)
    }
  }

  return (
    <div className="space-y-3">
      {/* Action row */}
      <div className="flex flex-wrap items-center gap-2">
        <Button onClick={loadActions} disabled={loading}>
          {loading ? 'Loading...' : 'Load my workflows'}
        </Button>
        <span className="text-sm text-muted-foreground">{actions.length} actions</span>
      </div>

      {listError ? <ErrorBanner message={listError} onRetry={loadActions} /> : null}
      {loading ? <LoadingSkeleton /> : null}

      {/* Full-width list with inline-expanding detail */}
      <div className="divide-y rounded-md border">
        {actions.map((q) => {
          const open = selected?.id === q.id
          return (
            <div key={q.id}>
              <button
                type="button"
                onClick={() => toggle(q)}
                className={`flex w-full items-center gap-3 px-3 py-2.5 text-left transition-colors hover:bg-accent/50 ${open ? 'bg-accent/40' : ''}`}
              >
                <ChevronRight className={`h-4 w-4 shrink-0 text-muted-foreground transition-transform ${open ? 'rotate-90' : ''}`} />
                <span className="flex-1 truncate text-sm font-medium">{q.name}</span>
                <span className="hidden text-xs text-muted-foreground sm:inline">
                  {q.nodes?.length ?? 0} nodes · {q.edges?.length ?? 0} edges
                </span>
                {q.runAccess === 'InviteOnly' && <RunAccessBadge runAccess={q.runAccess} />}
                {q.metadata?.publishApprovalStatus === 'PendingApproval' && <Badge variant="outline">Pending Operator Approval</Badge>}
                {q.metadata?.publishApprovalStatus === 'Rejected' && <Badge variant="destructive">Publish Rejected</Badge>}
                {q.metadata?.['mcp.published_via'] && <Badge variant="outline" title={`Published via ${q.metadata['mcp.published_via']} on ${new Date(q.metadata['mcp.published_at'] ?? '').toLocaleDateString()}`}>Published via {q.metadata['mcp.published_via']}</Badge>}
                {statusBadge(q.status)}
              </button>

              {open && selected && (
                <div className="border-t bg-background px-4 py-4">
                  <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
                    <span className="font-mono text-xs text-muted-foreground">ID: {selected.id}</span>
                    <Button
                      type="button"
                      size="sm"
                      variant="ghost"
                      className="h-7 px-2 text-xs"
                      onClick={() => void copyActionId(selected.id)}
                    >
                      {copiedActionId === selected.id
                        ? <Check className="mr-1 h-3.5 w-3.5 text-primary" aria-hidden="true" />
                        : <Copy className="mr-1 h-3.5 w-3.5" aria-hidden="true" />}
                      {copiedActionId === selected.id ? 'Copied' : 'Copy Action ID'}
                    </Button>
                  </div>
                  {selected.description && (
                    <p className="mb-3 text-sm text-muted-foreground">{selected.description}</p>
                  )}
                  <div className="flex flex-col gap-3">
                    {/* Detail tab switcher — plain buttons */}
                    <div className="flex gap-2 border-b pb-px">
                      {([
                        { id: 'dag', label: 'DAG View' },
                        { id: 'runs', label: 'Runs' },
                        { id: 'actions', label: 'Actions' },
                        { id: 'raw', label: 'Raw JSON' },
                      ] as const).map((t) => (
                        <button
                          key={t.id}
                          type="button"
                          onClick={() => setDetailTab(t.id)}
                          className={`-mb-px border-b-2 px-2.5 py-1.5 text-xs font-medium transition-colors ${
                            detailTab === t.id
                              ? 'border-primary text-foreground'
                              : 'border-transparent text-muted-foreground hover:text-foreground'
                          }`}
                        >
                          {t.label}
                        </button>
                      ))}
                    </div>

                    {detailTab === 'dag' && (
                      <DagFlow nodes={selected.nodes} edges={selected.edges} />
                    )}

                    {detailTab === 'runs' && (
                      <RunPanel action={selected} />
                    )}

                    {detailTab === 'actions' && (
                      <div className="flex flex-col gap-3">
                        {/* ─── Marketplace visibility ─── */}
                        <label className="flex items-center gap-2 text-sm">
                          <Checkbox
                            checked={selected.isPublic}
                            disabled={actionLoading}
                            onCheckedChange={(v) =>
                              runAction('Update visibility', () =>
                                azoa.api.request('PUT', `/api/action/${selected.id}`, { isPublic: !!v }),
                              )
                            }
                          />
                          Publish to marketplace (let other users start this action)
                        </label>
                        <Separator />
                        {/* ─── Run-access: Open ↔ InviteOnly + invites + approval queue ─── */}
                        <OwnerAccessControls
                          actionId={selected.id}
                          runAccess={selected.runAccess}
                          invitedUserIds={selected.invitedUserIds ?? []}
                          onChanged={() => loadAction(selected.id)}
                        />
                        <Separator />
                        {/* ─── Lifecycle actions (G1) ─── */}
                        <div className="flex flex-wrap gap-2">
                          {selected.status === 'Draft' && (
                            <Button
                              size="sm"
                              variant="default"
                              disabled={actionLoading}
                              onClick={() => runAction('Publish', () => azoa.api.request('POST', `/api/action/${selected.id}/publish`))}
                            >
                              Publish
                            </Button>
                          )}
                          {selected.status === 'Active' && (
                            <Button
                              size="sm"
                              variant="outline"
                              disabled={actionLoading}
                              onClick={() => runAction('Unpublish', () => azoa.api.request('POST', `/api/action/${selected.id}/unpublish`))}
                            >
                              Unpublish
                            </Button>
                          )}
                          <Button
                            size="sm"
                            variant="outline"
                            disabled={actionLoading}
                            onClick={() => runAction('Validate', () => azoa.api.request('POST', `/api/action/${selected.id}/validate`))}
                          >
                            Validate DAG
                          </Button>
                          <Button
                            size="sm"
                            variant="destructive"
                            disabled={actionLoading}
                            onClick={() => runAction('Delete', () => azoa.api.request('DELETE', `/api/action/${selected.id}`))}
                          >
                            Delete
                          </Button>
                        </div>
                        {selected.status === 'Draft' && (
                          <p className="text-xs text-muted-foreground">
                            {selected.metadata?.publishApprovalStatus === 'PendingApproval'
                              ? 'This workflow passed validation and is waiting for node operator publish approval before it becomes Active.'
                              : selected.metadata?.publishApprovalStatus === 'Rejected'
                                ? `Publish rejected by node operator${selected.metadata?.publishApprovalReason ? `: ${selected.metadata.publishApprovalReason}` : '.'} Edit or address feedback, then click Publish again.`
                                : <>This action is a <strong>Draft</strong> — publish it to enable execution.</>}
                          </p>
                        )}
                        {selected.status === 'Active' && (
                          <p className="text-xs text-muted-foreground">
                            This action is <strong>Active</strong> — unpublish it to edit nodes or edges. Start a durable run from the <strong>Runs</strong> tab.
                          </p>
                        )}
                        {/* Render server validation errors as a readable list (G1) */}
                        {actionError && <ValidationErrorList message={actionError} />}
                        {actionResult !== null && actionResult !== undefined && (
                          <div>
                            <Separator />
                            <ResultDisplay result={actionResult} />
                          </div>
                        )}
                      </div>
                    )}

                    {detailTab === 'raw' && <JsonViewer data={selected} />}
                  </div>
                </div>
              )}
            </div>
          )
        })}
        {actions.length === 0 && !loading && (
          <p className="px-3 py-6 text-center text-sm text-muted-foreground">
            No actions found. Build one in the Builder tab.
          </p>
        )}
      </div>
    </div>
  )
}

/** Authoring is open to every signed-in member; a 403 here means the session ended or the action is not theirs. */
function authoringRefusal(error: { message: string; status?: number }): string {
  if (error.status === 403)
    return 'You can change only your own workflows. Sign in again if this keeps happening.'
  return error.message
}

// ─── Action Builder (visual) ───

function ActionBuilder({ onCreated }: { onCreated: () => void }) {
  const { userId } = useAzoa()
  const { templates, reload } = useNodeTemplates()
  const [aiDraft, setAiDraft] = useState<DesignerDraft | null>(null)
  const [starterPreset, setStarterPreset] = useState<ActionPreset | undefined>(undefined)
  const [draftRevision, setDraftRevision] = useState(0)
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const [isPublic, setIsPublic] = useState(false)
  const [result, setResult] = useState<unknown>(null)
  const [error, setError] = useState<string | null>(null)
  const [submitting, setSubmitting] = useState(false)
  const importedPreset = useMemo(
    () => (aiDraft ? designerDraftPreset(aiDraft) : starterPreset),
    [aiDraft, starterPreset],
  )
  const importDraft = (draft: DesignerDraft) => {
    setName(draft.name)
    setDescription(draft.description ?? '')
    setIsPublic(false)
    setStarterPreset(undefined)
    setAiDraft(draft)
    setDraftRevision(value => value + 1)
    setResult(null)
    setError(null)
  }
  const applyStarterPreset = (preset: ActionPreset) => {
    setName(preset.name)
    setDescription(preset.description)
    setIsPublic(false)
    setAiDraft(null)
    setStarterPreset(preset)
    setDraftRevision(value => value + 1)
    setResult(null)
    setError(null)
  }
  const handleSubmit = useCallback(
    async (graph: BuiltGraph) => {
      if (!name.trim()) {
        setError('Action name is required')
        return
      }
      setSubmitting(true)
      setError(null)
      setResult(null)
      try {
        const res = await azoa.api.request('POST', '/api/action', {
          name: name.trim(),
          description: description.trim() || undefined,
          nodes: graph.nodes,
          edges: graph.edges,
          isPublic,
        })
        if (isOk(res)) {
          setResult(res.value)
          onCreated()
        } else {
          setError(authoringRefusal(res.error))
        }
      } catch (e) {
        setError(e instanceof Error ? e.message : 'Request failed')
      } finally {
        setSubmitting(false)
      }
    },
    [name, description, isPublic, onCreated],
  )

  return (
    <div className="flex flex-col gap-4 rounded-lg border bg-card p-4">
      <div className="flex items-center justify-between">
        <h3 className="text-sm font-semibold">Visual Action Builder</h3>
        <Button size="sm" variant="ghost" onClick={reload}>
          Refresh palette
        </Button>
      </div>

      <section aria-label="Starter workflow blueprints" className="space-y-2">
        <p className="text-xs font-medium text-muted-foreground">1-click starter blueprints (auto-fills name &amp; valid graph)</p>
        <div className="flex flex-wrap gap-2">
          {STARTER_PRESETS.map((preset) => (
            <Button
              key={preset.id}
              type="button"
              size="sm"
              variant={starterPreset?.id === preset.id ? 'default' : 'outline'}
              onClick={() => applyStarterPreset(preset)}
            >
              {preset.name}
            </Button>
          ))}
        </div>
      </section>

      <div className="flex flex-col gap-4 sm:flex-row">
        <div className="flex flex-1 flex-col gap-1.5">
          <Label>Action Name</Label>
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="My Action" />
        </div>
        <div className="flex flex-1 flex-col gap-1.5">
          <Label>Description</Label>
          <Input value={description} onChange={(e) => setDescription(e.target.value)} placeholder="Optional" />
        </div>
      </div>

      <label className="flex items-center gap-2 text-sm">
        <Checkbox checked={isPublic} onCheckedChange={(v) => setIsPublic(!!v)} />
        Share with the community (other members can run this once it is published)
      </label>

      <WorkflowDesigner key={userId ?? 'anonymous'} onImport={importDraft} />
      <ActionCanvas key={`${userId}:${draftRevision}`} initialPreset={importedPreset} nodeTemplates={templates} onSubmit={handleSubmit} submitting={submitting} submitLabel="Create Action" />

      {error ? <ValidationErrorList message={error} /> : null}
      {result !== null && result !== undefined && <ResultDisplay result={result} />}
    </div>
  )
}

// ─── Action Templates ───

function ActionTemplates() {
  const { templates: nodeTemplates } = useNodeTemplates()
  const [templates, setTemplates] = useState<ActionTemplate[]>([])
  const [selected, setSelected] = useState<unknown>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [mode, setMode] = useState<'list' | 'create'>('list')
  const latest = useRef(0)

  useEffect(() => () => {
    latest.current++
  }, [])

  const load = useCallback(async () => {
    const seq = ++latest.current
    setLoading(true)
    setError(null)
    try {
      const result = await azoa.api.request<ActionTemplate[]>('GET', '/api/action/templates')
      if (seq !== latest.current) return
      if (isOk(result)) setTemplates(result.value)
      else setError(result.error.message)
    } catch (e) {
      if (seq !== latest.current) return
      setError(e instanceof Error ? e.message : 'Failed to load action templates.')
    } finally {
      if (seq === latest.current) setLoading(false)
    }
  }, [])

  useEffect(() => scheduleEffect(load), [load])

  const loadDetail = async (id: string) => {
    const result = await azoa.api.request('GET', `/api/action/templates/${id}`)
    if (isOk(result)) setSelected(result.value)
  }

  return (
    <div className="space-y-3">
      <div className="flex items-center gap-2">
        <Button size="sm" variant={mode === 'list' ? 'default' : 'outline'} onClick={() => setMode('list')}>
          Browse
        </Button>
        <Button size="sm" variant={mode === 'create' ? 'default' : 'outline'} onClick={() => setMode('create')}>
          Create Template
        </Button>
      </div>

      {mode === 'create' ? (
        <ActionTemplateCreator nodeTemplates={nodeTemplates} onCreated={() => { setMode('list'); load() }} />
      ) : (
        <div className="space-y-3">
          <Button onClick={load} size="sm" variant="outline" disabled={loading}>
            {loading ? 'Loading...' : 'Reload'}
          </Button>
          {error ? <ErrorBanner message={error} onRetry={load} /> : null}
          {loading && templates.length === 0 ? (
            <LoadingSkeleton />
          ) : templates.length > 0 ? (
            <div className="space-y-2">
              {templates.map((t) => (
                <Card key={t.id} className="cursor-pointer hover:border-primary" onClick={() => loadDetail(t.id)}>
                  <CardContent className="p-3">
                    <div className="flex items-center justify-between">
                      <span className="text-sm font-medium">{t.name}</span>
                      <div className="flex gap-1">
                        <Badge variant="outline" className="text-[10px]">v{t.version}</Badge>
                        {t.isPublic && (
                          <Badge className="bg-green-100 text-xs text-green-800 dark:bg-green-900/30 dark:text-green-300">Public</Badge>
                        )}
                      </div>
                    </div>
                    {t.tags.length > 0 && (
                      <div className="mt-1 flex gap-1">
                        {t.tags.map((tag) => (
                          <Badge key={tag} variant="outline" className="text-[10px]">{tag}</Badge>
                        ))}
                      </div>
                    )}
                  </CardContent>
                </Card>
              ))}
            </div>
          ) : (
            !loading && !error && <p className="text-sm text-muted-foreground">No templates yet. Create one.</p>
          )}
          {selected !== null && selected !== undefined && (
            <div className="mt-3">
              <Separator />
              <p className="my-2 text-xs text-muted-foreground">Template Detail:</p>
              <JsonViewer data={selected} />
            </div>
          )}
        </div>
      )}
    </div>
  )
}

/** Action Template creator — same visual canvas, posts to /api/action/templates. */
function ActionTemplateCreator({ nodeTemplates, onCreated }: { nodeTemplates: NodeTemplateMeta[]; onCreated: () => void }) {
  const [name, setName] = useState('')
  const [description, setDescription] = useState('')
  const [version, setVersion] = useState('1.0.0')
  const [tags, setTags] = useState('')
  const [isPublic, setIsPublic] = useState(false)
  const [result, setResult] = useState<unknown>(null)
  const [error, setError] = useState<string | null>(null)
  const [submitting, setSubmitting] = useState(false)

  const handleSubmit = useCallback(
    async (graph: BuiltGraph) => {
      if (!name.trim()) {
        setError('Template name is required')
        return
      }
      setSubmitting(true)
      setError(null)
      setResult(null)
      try {
        const res = await azoa.api.request('POST', '/api/action/templates', {
          name: name.trim(),
          description: description.trim() || undefined,
          nodes: graph.nodes,
          edges: graph.edges,
          version: version.trim() || '1.0.0',
          isPublic,
          tags: tags.split(',').map((t) => t.trim()).filter(Boolean),
        })
        if (isOk(res)) {
          setResult(res.value)
          onCreated()
        } else {
          setError(authoringRefusal(res.error))
        }
      } catch (e) {
        setError(e instanceof Error ? e.message : 'Request failed')
      } finally {
        setSubmitting(false)
      }
    },
    [name, description, version, tags, isPublic, onCreated],
  )

  return (
    <div className="space-y-3">
      <div className="grid gap-3 sm:grid-cols-2">
        <div className="space-y-1.5">
          <Label>Template Name</Label>
          <Input value={name} onChange={(e) => setName(e.target.value)} placeholder="Onboarding Flow" />
        </div>
        <div className="space-y-1.5">
          <Label>Description</Label>
          <Input value={description} onChange={(e) => setDescription(e.target.value)} placeholder="Optional" />
        </div>
      </div>
      <div className="grid gap-3 sm:grid-cols-3">
        <div className="space-y-1.5">
          <Label>Version</Label>
          <Input value={version} onChange={(e) => setVersion(e.target.value)} placeholder="1.0.0" />
        </div>
        <div className="space-y-1.5 sm:col-span-2">
          <Label>Tags (comma-separated)</Label>
          <Input value={tags} onChange={(e) => setTags(e.target.value)} placeholder="onboarding, demo" />
        </div>
      </div>
      <label className="flex items-center gap-2 text-sm">
        <Checkbox checked={isPublic} onCheckedChange={(v) => setIsPublic(!!v)} />
        Public (shareable with other users)
      </label>

      <ActionCanvas nodeTemplates={nodeTemplates} onSubmit={handleSubmit} submitting={submitting} submitLabel="Create Template" />

      {error ? <ErrorBanner message={error} /> : null}
      {result !== null && result !== undefined && <ResultDisplay result={result} />}
    </div>
  )
}

// ─── Node Templates ───

function NodeTemplates() {
  const [nodeTemplates, setNodeTemplates] = useState<Array<{ id: string; name: string; nodeType: string; version: string; description?: string; isPublic?: boolean; tags?: string[] }>>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [mode, setMode] = useState<'list' | 'create'>('list')
  const latest = useRef(0)

  useEffect(() => () => {
    latest.current++
  }, [])

  const load = useCallback(async () => {
    const seq = ++latest.current
    setLoading(true)
    setError(null)
    try {
      const result = await azoa.api.request<typeof nodeTemplates>('GET', '/api/action/node-templates')
      if (seq !== latest.current) return
      if (isOk(result)) setNodeTemplates(result.value)
      else setError(result.error.message)
    } catch (e) {
      if (seq !== latest.current) return
      setError(e instanceof Error ? e.message : 'Failed to load node templates.')
    } finally {
      if (seq === latest.current) setLoading(false)
    }
  }, [])

  useEffect(() => scheduleEffect(load), [load])

  return (
    <div className="space-y-3">
      <div className="flex items-center gap-2">
        <Button size="sm" variant={mode === 'list' ? 'default' : 'outline'} onClick={() => setMode('list')}>
          Browse
        </Button>
        <Button size="sm" variant={mode === 'create' ? 'default' : 'outline'} onClick={() => setMode('create')}>
          Create Node Template
        </Button>
      </div>

      {mode === 'create' ? (
        <NodeTemplateCreator onCreated={() => { setMode('list'); load() }} />
      ) : (
        <div className="space-y-3">
          <Button onClick={load} size="sm" variant="outline" disabled={loading}>
            {loading ? 'Loading...' : 'Reload'}
          </Button>
          {error ? <ErrorBanner message={error} onRetry={load} /> : null}
          {loading && nodeTemplates.length === 0 ? (
            <LoadingSkeleton />
          ) : nodeTemplates.length > 0 ? (
            <div className="space-y-1">
              {nodeTemplates.map((nt) => (
                <div key={nt.id} className="flex items-center justify-between rounded border p-2 text-sm">
                  <div>
                    <span className="font-medium">{nt.name}</span>
                    {nt.description && <span className="ml-2 text-xs text-muted-foreground">{nt.description}</span>}
                  </div>
                  <div className="flex gap-1">
                    <Badge variant="outline" className="text-[10px]">{nt.nodeType}</Badge>
                    <Badge variant="outline" className="text-[10px]">v{nt.version}</Badge>
                    {nt.isPublic && (
                      <Badge className="bg-green-100 text-[10px] text-green-800 dark:bg-green-900/30 dark:text-green-300">Public</Badge>
                    )}
                  </div>
                </div>
              ))}
            </div>
          ) : (
            !loading && !error && <p className="text-sm text-muted-foreground">No node templates yet. Create one to seed the builder palette.</p>
          )}
        </div>
      )}
    </div>
  )
}

// ─── Start a Public Action (non-owner) ───

/**
 * Marketplace browse + start. Fetches the public action catalog on mount
 * (`azoa.api.listPublicActions()` → GET /api/action/public) and renders it as a
 * selectable card grid; clicking a card loads it into the start flow. A manual
 * id-paste remains as a fallback. Mirrors the backend's `LoadStartableActionAsync`
 * marketplace rule: owner-or-(public && Active).
 */
function StartPublicAction() {
  const { userId } = useAzoa()
  const [actionId, setActionId] = useState('')
  const [action, setAction] = useState<ActionDefinition | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [starting, setStarting] = useState(false)
  const [startError, setStartError] = useState<string | null>(null)
  const [startResult, setStartResult] = useState<WorkflowRunResult | null>(null)

  const [catalog, setCatalog] = useState<ActionDefinition[]>([])
  const [catalogLoading, setCatalogLoading] = useState(true)
  const [catalogError, setCatalogError] = useState<string | null>(null)
  const latestCatalog = useRef(0)

  useEffect(() => () => {
    latestCatalog.current++
  }, [])

  const loadCatalog = useCallback(async () => {
    const seq = ++latestCatalog.current
    setCatalogLoading(true)
    setCatalogError(null)
    const result = await azoa.api.listPublicActions()
    if (seq !== latestCatalog.current) return
    if (isOk(result)) setCatalog(result.value as unknown as ActionDefinition[])
    else setCatalogError(result.error.message)
    setCatalogLoading(false)
  }, [])

  useEffect(() => scheduleEffect(loadCatalog), [loadCatalog])

  const handleLoad = async () => {
    if (!actionId.trim()) return
    setLoading(true)
    setLoadError(null)
    setAction(null)
    setStartResult(null)
    setStartError(null)
    const result = await azoa.api.request<ActionDefinition>('GET', `/api/action/${actionId.trim()}`)
    if (isOk(result)) setAction(result.value)
    else setLoadError(result.error.message)
    setLoading(false)
  }

  /** Select an action from the browse grid — loads it straight into the start flow. */
  const handleSelect = (q: ActionDefinition) => {
    setActionId(q.id)
    setAction(q)
    setLoadError(null)
    setStartResult(null)
    setStartError(null)
  }

  const handleStart = async () => {
    if (!action) return
    setStarting(true)
    setStartError(null)
    setStartResult(null)
    const result = await azoa.api.request<WorkflowRunResult>('POST', `/api/action/${action.id}/execute`)
    if (isOk(result)) setStartResult(result.value)
    else setStartError(result.error.message)
    setStarting(false)
  }

  useEffect(() => {
    if (!startResult || ['Succeeded', 'Failed', 'Cancelled', 'Forked'].includes(startResult.status)) return
    let active = true
    const timer = setTimeout(async () => {
      const result = await azoa.api.request<WorkflowRunResult>('GET', `/api/action/runs/${startResult.id}`)
      if (!active) return
      if (isOk(result)) { setStartResult(result.value); setStartError(null) }
      else setStartError(result.error.message)
    }, 2500)
    return () => { active = false; clearTimeout(timer) }
  }, [startResult])

  const isOwner = action != null && action.userId === userId

  return (
    <div className="flex flex-col gap-4 rounded-lg border bg-card p-4">
      <div>
        <h3 className="text-sm font-semibold">Public Action Marketplace</h3>
        <p className="text-sm text-muted-foreground">
          Browse actions published to the marketplace and start one under your own user.
        </p>
      </div>

      {/* Browse grid */}
      {catalogLoading ? (
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {Array.from({ length: 3 }).map((_, i) => (
            <Card key={i} className="animate-pulse">
              <CardContent className="h-24 pt-6" />
            </Card>
          ))}
        </div>
      ) : catalogError ? (
        <ErrorBanner message={catalogError} onRetry={loadCatalog} />
      ) : catalog.length === 0 ? (
        <p className="text-sm text-muted-foreground">No public actions published yet.</p>
      ) : (
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {catalog.map((q) => (
            <button
              key={q.id}
              type="button"
              onClick={() => handleSelect(q)}
              className={`flex flex-col gap-2 rounded-md border p-3 text-left transition-colors hover:border-primary/60 hover:bg-accent ${
                action?.id === q.id ? 'border-primary bg-accent' : ''
              }`}
            >
              <div className="flex items-start justify-between gap-2">
                <p className="text-sm font-medium">{q.name}</p>
                <div className="flex shrink-0 items-center gap-1">
                  <RunAccessBadge runAccess={q.runAccess} />
                  {statusBadge(q.status)}
                </div>
              </div>
              {q.description && (
                <p className="line-clamp-2 text-xs text-muted-foreground">{q.description}</p>
              )}
              {q.originUserId && (
                <p className="text-[10px] text-muted-foreground">
                  by <code className="font-mono">{q.originUserId.slice(0, 8)}…</code>
                </p>
              )}
            </button>
          ))}
        </div>
      )}

      <Separator />

      {/* Manual id-paste fallback */}
      <div className="flex flex-col gap-1.5 sm:max-w-md">
        <Label htmlFor="public-action-id">Or paste an Action ID</Label>
        <div className="flex gap-2">
          <Input
            id="public-action-id"
            value={actionId}
            onChange={(e) => setActionId(e.target.value)}
            placeholder="e.g. 3fa85f64-5717-4562-b3fc-2c963f66afa6"
          />
          <Button onClick={handleLoad} disabled={loading || !actionId.trim()}>
            {loading ? 'Loading...' : 'Load'}
          </Button>
        </div>
      </div>

      {loadError && <ErrorBanner message={loadError} onRetry={handleLoad} />}

      {action && (
        <div className="flex flex-col gap-3 rounded-md border p-3">
          <div className="flex items-center justify-between">
            <div>
              <p className="text-sm font-medium">{action.name}</p>
              {action.description && <p className="text-xs text-muted-foreground">{action.description}</p>}
            </div>
            {statusBadge(action.status)}
          </div>

          {isOwner ? (
            <p className="text-xs text-muted-foreground">
              You own this action — start it from the <strong>My workflows</strong> tab instead.
            </p>
          ) : action.isPublic && action.status === 'Active' ? (
            <MarketplaceAccessAction
              action={action}
              userId={userId}
              renderRunAction={() => (
                <Button size="sm" disabled={starting} onClick={handleStart}>
                  {starting ? 'Starting...' : 'Start this action'}
                </Button>
              )}
            />
          ) : (
            <p className="text-xs text-muted-foreground">
              This action isn&apos;t published for execution yet.
            </p>
          )}

          {startError && <p className="text-sm text-destructive">{startError}</p>}
          {startResult !== null && startResult !== undefined && (
            <div>
              <Separator />
              <p className="py-2 text-sm">Run {startResult.id}: {startResult.status}. Your run continues in the background until it reaches a final outcome.</p>
              <Button variant="outline" onClick={async () => {
                const result = await azoa.api.request<WorkflowRunResult>('GET', `/api/action/runs/${startResult.id}`)
                if (isOk(result)) { setStartResult(result.value); setStartError(null) }
                else setStartError(result.error.message)
              }}>Refresh run</Button>
              <ResultDisplay result={startResult} />
            </div>
          )}
        </div>
      )}
    </div>
  )
}

// ─── Main Page ───

export default function ActionsPage() {
  const { userId } = useAzoa()
  const [refreshKey, setRefreshKey] = useState(0)
  const [tab, setTab] = useState('templates-home')

  const [createdNotice, setCreatedNotice] = useState<string | null>(null)

  const onActionCreated = () => {
    setRefreshKey((k) => k + 1)
    setCreatedNotice('Action created as a private draft. Validate and publish it from the list below.')
    setTab('actions')
  }

  const tabs = [
    { id: 'templates-home', label: 'Templates' },
    { id: 'actions', label: 'My workflows' },
    { id: 'create', label: 'Builder' },
    { id: 'start-public', label: 'Shared workflows' },
    { id: 'my-requests', label: 'My Requests' },
    { id: 'templates', label: 'Saved blueprints' },
    { id: 'node-templates', label: 'Step presets' },
  ] as const

  return (
    <div className="flex flex-col gap-6">
      {/* Top bar — header stack */}
      <div className="flex flex-col gap-1">
        <h2 className="text-lg font-semibold tracking-tight">Workflows</h2>
        <p className="text-sm text-muted-foreground">
          Run a ready-made workflow, or build your own: a fixed order of steps that record payments, wait for approvals and issue records. A holon is a record you own that can hold other records. Workflows are also called actions.
        </p>
      </div>
      <RulesPanel />

      {/* Tab switcher — plain buttons, no primitive */}
      <div className="flex flex-wrap gap-2 border-b pb-px">
        {tabs.map((t) => (
          <button
            key={t.id}
            type="button"
            onClick={() => setTab(t.id)}
            className={`-mb-px border-b-2 px-3 py-2 text-sm font-medium transition-colors ${
              tab === t.id
                ? 'border-primary text-foreground'
                : 'border-transparent text-muted-foreground hover:text-foreground'
            }`}
          >
            {t.label}
          </button>
        ))}
      </div>

      {/* Panel — only the active one renders */}
      <div>
        {tab === 'templates-home' && userId && <WorkflowsHome userId={userId} onStartFromScratch={() => setTab('create')} />}
        {tab === 'actions' && createdNotice && <p role="status" className="text-sm">{createdNotice}</p>}
        {tab === 'actions' && <ActionList key={`${userId ?? 'anonymous'}:${refreshKey}`} />}
        {tab === 'create' && <ActionBuilder key={userId ?? 'anonymous'} onCreated={onActionCreated} />}
        {tab === 'start-public' && <StartPublicAction key={userId ?? 'anonymous'} />}
        {tab === 'my-requests' && <MyRequestsPanel />}
        {tab === 'templates' && <ActionTemplates key={userId ?? 'anonymous'} />}
        {tab === 'node-templates' && <NodeTemplates key={userId ?? 'anonymous'} />}
      </div>
    </div>
  )
}
