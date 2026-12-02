'use client'

import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { ErrorBanner } from '@/components/shared/error-banner'
import { TestTag } from '@/components/shared/node-posture'
import { azoa, isOk } from '@/lib/azoa'
import { DagFlow } from '@/components/action-builder/dag-flow'
import { buildRunView, isFinished, plainStatus, rememberRun, type ExecutionSnapshot } from './run-model'
import { ruleById } from './rules'
import type { WorkflowTemplate } from './template-model'

const POLL_MS = 3000
const MAX_BACKOFF_MS = 15000

interface Manifest {
  hash: string
  entries: Array<{ nodeId: string; nodeName: string; nodeType: string; amount?: string; destination?: string }>
  /** Value moves or the runner's account changes: the run needs the runner's agreement. */
  movesValue: boolean
  effects: string | null
}

interface TemplateRunnerProps {
  template: WorkflowTemplate
  userId: string
  /** Reopen a finished or running run instead of showing the review step. */
  initialRunId?: string
  onBack: () => void
}

const STATE_STYLE: Record<string, string> = {
  Pending: 'bg-muted text-muted-foreground',
  Running: 'bg-yellow-100 text-yellow-800 dark:bg-yellow-900/30 dark:text-yellow-300',
  Succeeded: 'bg-green-100 text-green-800 dark:bg-green-900/30 dark:text-green-300',
  Failed: 'bg-red-100 text-red-800 dark:bg-red-900/30 dark:text-red-300',
  Skipped: 'bg-muted text-muted-foreground',
}

/** One template opened: read it, review what it will do, run it, see what happened. */
export function TemplateRunner({ template, userId, initialRunId, onBack }: TemplateRunnerProps) {
  const [manifest, setManifest] = useState<Manifest | null>(null)
  const [consented, setConsented] = useState(false)
  const [runId, setRunId] = useState<string | null>(initialRunId ?? null)
  const [snapshot, setSnapshot] = useState<ExecutionSnapshot | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const startKey = useRef<string | null>(null)
  const alive = useRef(true)
  useEffect(() => { alive.current = true; return () => { alive.current = false } }, [])

  useEffect(() => {
    if (runId || manifest) return
    void azoa.workflow.previewRun(template.actionId).then((result) => {
      if (!alive.current) return
      if (isOk(result) && result.value.publishedVersionHash) {
        setManifest({
          hash: result.value.publishedVersionHash,
          entries: result.value.entries,
          movesValue: result.value.hasEconomicNodes || Boolean(result.value.hasAccountEffects),
          effects: result.value.hasAccountEffects ? result.value.accountEffectsSummary ?? null : null,
        })
      } else setError(isOk(result) ? 'This template is not published yet.' : result.error.message)
    })
  }, [template.actionId, runId, manifest])

  /** One read of the run; 'limited' (HTTP 429) is not shown to the member, the poller just slows down. */
  const refresh = useCallback(async (id: string): Promise<'live' | 'finished' | 'limited' | 'failed'> => {
    const result = await azoa.workflow.getExecutionState(id)
    if (!alive.current) return 'finished'
    if (isOk(result)) {
      setSnapshot({ status: result.value.status, nodeExecutions: result.value.nodeExecutions as ExecutionSnapshot['nodeExecutions'] })
      return isFinished(result.value.status) ? 'finished' : 'live'
    }
    if ((result.error as { status?: number }).status === 429) return 'limited'
    setError(result.error.message)
    return 'failed'
  }, [])

  useEffect(() => {
    if (!runId) return
    let stopped = false
    let delay = POLL_MS
    let timer: ReturnType<typeof setTimeout>
    const tick = async () => {
      const outcome = await refresh(runId)
      if (stopped || outcome === 'finished') return
      delay = outcome === 'limited' ? Math.min(delay * 2, MAX_BACKOFF_MS) : POLL_MS
      timer = setTimeout(() => void tick(), delay)
    }
    timer = setTimeout(() => void tick(), 0)
    return () => { stopped = true; clearTimeout(timer) }
  }, [runId, refresh])

  const run = async () => {
    if (!manifest || busy) return
    setBusy(true)
    setError(null)
    startKey.current ??= crypto.randomUUID()
    const result = await azoa.workflow.startWorkflow(template.actionId, {
      idempotencyKey: startKey.current,
      acknowledgeEconomicEffects: consented,
      expectedPublishedHash: manifest.hash,
    })
    if (!alive.current) return
    setBusy(false)
    if (isOk(result)) {
      startKey.current = null
      rememberRun(userId, { runId: result.value.id, templateId: template.templateId, name: template.name, startedAt: result.value.startedAt })
      setSnapshot(null)
      setRunId(result.value.id)
    } else if ((result.error as { serverCode?: string }).serverCode === 'WORKFLOW_CHANGED') {
      // The author published a different graph after this review: drop the review and fetch the new one.
      startKey.current = null
      setConsented(false)
      setManifest(null)
      setError(result.error.message)
    } else setError(result.error.message)
  }

  const control = async (action: () => Promise<{ ok: boolean; error?: { message: string } }>) => {
    setBusy(true)
    setError(null)
    const result = await action()
    if (!alive.current) return
    setBusy(false)
    if (!result.ok) setError(result.error?.message ?? 'That did not work.')
    else if (runId) await refresh(runId)
  }

  const view = useMemo(() => (snapshot ? buildRunView(template, snapshot) : null), [template, snapshot])
  const status = snapshot ? plainStatus(snapshot.status) : null
  const graphNodes = useMemo(
    () => template.nodes.map((node) => ({
      ...node,
      name: template.steps[node.name]?.label ?? node.name,
      state: view?.steps.find((step) => step.nodeId === node.id)?.state,
    })),
    [template, view],
  )

  return (
    <article aria-label={template.name} className="flex flex-col gap-5">
      <div className="flex flex-col gap-1">
        <button type="button" onClick={onBack} className="self-start text-sm text-muted-foreground underline underline-offset-2">All templates</button>
        <div className="flex flex-wrap items-center gap-2">
          <h3 className="text-base font-semibold">{template.name}</h3>
          <Badge variant="outline">{template.complexity}</Badge>
        </div>
        <p className="text-sm text-muted-foreground">{template.outcome}</p>
      </div>

      <section aria-label="How this works" className="grid gap-4 rounded-lg border bg-card p-4 text-sm md:grid-cols-3">
        <div>
          <h4 className="mb-1 font-semibold">The situation</h4>
          <p>{template.situation}</p>
        </div>
        <div>
          <h4 className="mb-1 font-semibold">What gets recorded</h4>
          <ul className="list-disc space-y-0.5 pl-4">{template.events.map((event) => <li key={event}>{event}</li>)}</ul>
        </div>
        <div>
          <h4 className="mb-1 font-semibold">To adapt it</h4>
          <ul className="list-disc space-y-0.5 pl-4">{template.adapt.map((item) => <li key={item}>{item}</li>)}</ul>
          {template.limits && <p className="mt-2 text-xs text-muted-foreground">Limits: {template.limits}</p>}
        </div>
      </section>

      <section aria-label="Steps" className="flex flex-col gap-3">
        <DagFlow nodes={graphNodes} edges={template.edges} />
        <ol className="divide-y rounded-lg border text-sm">
          {template.nodes.map((node, index) => {
            const guide = template.steps[node.name]
            const live = view?.steps.find((step) => step.nodeId === node.id)
            return (
              <li key={node.id} className="flex flex-col gap-0.5 px-3 py-2">
                <div className="flex items-center gap-2">
                  <span className="text-xs text-muted-foreground">{index + 1}</span>
                  <span className="font-medium">{guide?.label ?? node.name}</span>
                  {live && <Badge className={STATE_STYLE[live.state]}>{live.state}</Badge>}
                </div>
                {guide && (
                  <p className="text-xs text-muted-foreground">
                    {guide.does} Uses: {guide.reads} Produces: {guide.makes}
                    {guide.waitsFor && <> Waits for: {guide.waitsFor}</>}
                  </p>
                )}
              </li>
            )
          })}
        </ol>
        {template.rules.length > 0 && (
          <p className="text-xs text-muted-foreground">
            Rules shown here: {template.rules.map((id) => ruleById(id)?.title).filter(Boolean).join(' · ')}
          </p>
        )}
      </section>

      {error && <ErrorBanner message={error} />}

      {!runId && (
        <section aria-label="Review and run" className="flex flex-col gap-3 rounded-lg border p-4 text-sm">
          <h4 className="font-semibold">Review, then run</h4>
          <p className="text-xs text-muted-foreground">Checked when it was published. Starting it runs every step above, with test data.</p>
          {manifest ? (
            manifest.movesValue ? (
              <>
                <ul className="list-disc pl-4">
                  {manifest.entries.map((entry) => (
                    <li key={entry.nodeId}>{entry.nodeName}{entry.amount ? `: ${entry.amount}` : ''}{entry.destination ? ` to ${entry.destination}` : ''}</li>
                  ))}
                </ul>
                {manifest.effects && <p>This workflow {manifest.effects} in your account.</p>}
                <label className="flex items-center gap-2">
                  <input type="checkbox" checked={consented} onChange={(event) => setConsented(event.target.checked)} />
                  {manifest.entries.length > 0 ? 'I agree to the value movements and changes listed above.' : 'I agree to the changes listed above.'}
                </label>
              </>
            ) : (
              <p>It moves no value. Ledger entries and records only. <TestTag /></p>
            )
          ) : (
            !error && <p className="text-muted-foreground">Checking the template…</p>
          )}
          <div>
            <Button disabled={!manifest || busy || (manifest.movesValue && !consented)} onClick={() => void run()}>
              {busy ? 'Starting…' : 'Run this template'}
            </Button>
          </div>
        </section>
      )}

      {runId && (
        <section aria-label="Run result" className="flex flex-col gap-3 rounded-lg border p-4 text-sm">
          <div className="flex flex-wrap items-center gap-2">
            <h4 className="font-semibold">Result</h4>
            {status && <Badge variant="outline" role="status">{status.word}</Badge>}
            <span className="text-xs text-muted-foreground">{status?.hint}</span>
          </div>

          {view?.control?.kind === 'continue' && (
            <div>
              <Button disabled={busy} onClick={() => void control(() => azoa.workflow.advance(runId, (view.control as { fromNodeId: string }).fromNodeId, { idempotencyKey: crypto.randomUUID() }))}>
                Continue
              </Button>
              <span className="ml-2 text-xs text-muted-foreground">Paused after: {view.control.label}</span>
            </div>
          )}
          {view?.control?.kind === 'signal' && (
            <div>
              <Button disabled={busy} onClick={() => void control(() => azoa.workflow.signal(runId, (view.control as { gateId: string }).gateId, null, { idempotencyKey: crypto.randomUUID() }))}>
                {view.control.label}
              </Button>
            </div>
          )}

          {view && view.events.length > 0 && (
            <div>
              <h5 className="mb-1 font-medium">What was recorded</h5>
              <ul className="space-y-1">
                {view.events.map((event) => (
                  <li key={event.stepName} className="flex flex-wrap items-center gap-2">
                    <TestTag />
                    <span>{event.text}</span>
                    {event.amount && <span className="font-mono">{event.amount}</span>}
                    {(event.from || event.to) && <span className="text-xs text-muted-foreground">{event.from ?? '—'} to {event.to ?? '—'}</span>}
                    {event.outstanding && <span className="text-xs text-muted-foreground">Still owed: {event.outstanding}</span>}
                  </li>
                ))}
              </ul>
            </div>
          )}

          {view?.failures.map((failure) => (
            <div key={failure.stepLabel} role="alert" className="rounded-md border border-amber-500/40 bg-amber-50 p-2 dark:bg-amber-900/20">
              <p className="font-medium">{failure.stepLabel} did not pass</p>
              <p>{failure.reason}</p>
              <p className="text-xs">{failure.recovery}</p>
            </div>
          ))}

          {snapshot && isFinished(snapshot.status) && (
            <div className="flex gap-2">
              <Button variant="outline" onClick={() => { setRunId(null); setSnapshot(null); setConsented(false); setError(null) }}>Run again</Button>
            </div>
          )}
        </section>
      )}
    </article>
  )
}
