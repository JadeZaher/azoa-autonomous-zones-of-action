'use client'

import { useCallback, useEffect, useState } from 'react'
import { useParams } from 'next/navigation'
import { Button } from '@/components/ui/button'
import { ErrorNotice } from '@/components/oidc/AuthShell'
import { oidcApi, type MemberRunView } from '@/components/oidc/oidcApi'

/**
 * A step an AI assistant cannot do. Everything shown first is written by AZOA from the step's frozen input; names chosen by
 * the workflow's author are shown second and labelled. Approving sends the digest of exactly what this page showed.
 */
export default function MemberRunPage() {
  const { runId } = useParams<{ runId: string }>()
  const [run, setRun] = useState<MemberRunView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [done, setDone] = useState<string | null>(null)
  // One decision per visit: once approved or stopped, neither button can be pressed again.
  const decided = done !== null

  const load = useCallback(async () => {
    const result = await oidcApi.readMemberRun(runId)
    if (result.ok) { setRun(result.value); setError(null) } else setError(result.status === 404 ? 'This run was not found.' : result.message)
  }, [runId])

  useEffect(() => { void load() }, [load])

  async function act(action: () => Promise<{ ok: boolean; message?: string }>, message: string) {
    setBusy(true); setError(null)
    const result = await action()
    setBusy(false)
    if (result.ok) setDone(message); else setError(result.message ?? 'That did not work. Try again.')
    await load()
  }

  const step = run?.waitingForYou[0]
  return (
    <main className="mx-auto w-full max-w-xl space-y-6 p-4 sm:p-8">
      <h1 className="text-2xl font-bold tracking-tight">{!step ? 'Run' : step.approvable ? `Approve: ${step.title}` : "This step can't be approved here"}</h1>
      <ErrorNotice message={error} />
      {!run && !error && <p role="status">Loading…</p>}
      {run && !step && !done && <p>Nothing is waiting for you. Status: {run.status}.</p>}
      {done && <p role="status" className="font-semibold">{done}</p>}
      {run && step && (
        <section aria-label="What you are approving" className="space-y-4">
          {step.approvable ? (
          <dl className="space-y-2 border-y border-border py-3 text-sm">
            {step.facts.map(fact => (
              <div key={fact.label} className="grid grid-cols-[10rem_1fr] gap-2">
                <dt className="font-semibold">{fact.label}</dt>
                <dd className="break-all font-mono">{fact.value}</dd>
              </div>
            ))}
          </dl>
          ) : (
            <div className="space-y-2 border-y border-border py-3 text-sm">
              <p>{/[.!]$/.test(step.title) ? step.title : `${step.title}.`}</p>
              <p>To complete it, run this workflow yourself from AZOA.</p>
            </div>
          )}
          <p className="text-sm">
            Asked by {run.startedBy ? <span className="font-mono font-semibold">{run.startedBy.clientHost}</span> : 'an unknown app'}
            {' '}on {new Date(run.startedAt).toLocaleString()}.
          </p>
          <p className="text-xs text-muted-foreground">
            Named by the workflow&apos;s author: workflow “{run.authorWorkflowName}”, step “{step.authorStepName}”. These names are not checked by AZOA.
          </p>
          <div className={step.approvable ? 'grid grid-cols-2 gap-2' : 'grid gap-2'}>
            {step.approvable && (
              <Button className="h-11" disabled={busy || decided}
                onClick={() => void act(() => oidcApi.completeMemberStep(runId, step.executionId, step.digest), 'Approved. The run continues.')}>Approve</Button>
            )}
            <Button variant="destructive" className="h-11" disabled={busy || decided}
              onClick={() => void act(() => oidcApi.cancelMemberRun(runId), 'Stopped. Nothing was changed.')}>Stop the run</Button>
          </div>
        </section>
      )}
    </main>
  )
}
