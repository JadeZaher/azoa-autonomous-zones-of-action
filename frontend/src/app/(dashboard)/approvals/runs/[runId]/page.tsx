'use client'

import { useCallback, useEffect, useState } from 'react'
import Link from 'next/link'
import { useParams } from 'next/navigation'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import { ErrorNotice } from '@/components/oidc/AuthShell'
import { oidcApi, type MemberRunView, type MemberStopView } from '@/components/oidc/oidcApi'
import { useBackoffPolling, type PollOutcome } from '@/components/oidc/useBackoffPolling'
import { scheduleEffect } from '@/lib/async-effect'

/**
 * A step an AI assistant cannot do. Everything shown first is written by AZOA from the step's frozen input; names chosen by
 * the workflow's author are shown second and labelled. Approving sends the digest of exactly what this page showed; custody and
 * value-moving steps also need the AZOA Authenticator.
 */
const TERMINAL_RUN_STATUSES = ['Succeeded', 'Failed', 'Cancelled']

export default function MemberRunPage() {
  const { runId } = useParams<{ runId: string }>()
  const [run, setRun] = useState<MemberRunView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [done, setDone] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [alsoAllow, setAlsoAllow] = useState(false)
  const [ranSteps, setRanSteps] = useState<NonNullable<MemberStopView['steps']>>([])
  // One decision per visit: once approved or stopped, neither button can be pressed again.
  const decided = done !== null

  /** A 429 is the rate limit asking us to slow down, never an error to show: the caller waits and reads again. */
  const load = useCallback(async (): Promise<PollOutcome> => {
    const result = await oidcApi.readMemberRun(runId)
    if (result.ok) { setRun(result.value); setError(null); return { stop: TERMINAL_RUN_STATUSES.includes(result.value.status) } }
    if (result.status === 429) return { rateLimited: true, retryAfterSeconds: result.retryAfterSeconds }
    setError(result.status === 404 ? 'This run was not found.' : result.message)
    return { stop: result.status === 401 || result.status === 404 }
  }, [runId])

  useEffect(() => scheduleEffect(() => void load()), [load])

  const step = run?.waitingForYou[0]
  // A failed read clears the "waiting on your authenticator" state it could no longer vouch for.
  const waitingOnDevice = !error && step?.tier === 'device' && step.deviceApprovalStatus === 'pending'

  // While the authenticator is deciding, re-read so the page notices the approval (or rejection): 3 s backing off to 10 s, paused when hidden.
  useBackoffPolling(waitingOnDevice, load)

  async function act(action: () => Promise<{ ok: boolean; message?: string }>, message: string) {
    setBusy(true); setError(null)
    const result = await action()
    setBusy(false)
    if (result.ok) setDone(message); else setError(result.message ?? 'That did not work. Try again.')
    await load()
  }

  async function stop() {
    setBusy(true); setError(null)
    const result = await oidcApi.cancelMemberRun(runId)
    setBusy(false)
    if (result.ok) {
      setDone(result.value?.stepsAlreadyRan ? result.value.message ?? 'Stopped, but a step had already run.' : 'Stopped. No step ran.')
      setRanSteps(result.value?.steps ?? [])
    } else setError(result.message)
    await load()
  }

  async function askDevice() {
    if (!step) return
    setBusy(true); setError(null)
    const result = await oidcApi.requestDeviceApproval(runId, step.executionId, step.digest)
    setBusy(false)
    if (!result.ok) setError(result.message); else setNotice(result.value.message)
    await load()
  }

  const deviceApproved = step?.tier === 'device' && step.deviceApprovalStatus === 'approved'
  const canApprove = !!step && step.approvable && (step.tier === 'session' || deviceApproved)

  return (
    <main className="mx-auto w-full max-w-xl space-y-6 p-4 sm:p-8">
      <h1 className="text-2xl font-bold tracking-tight">{!step ? 'Run' : step.approvable ? `Approve: ${step.title}` : "This step can't be approved here"}</h1>
      <ErrorNotice message={error} />
      {!run && !error && <p role="status">Loading…</p>}
      {done && <p role="status" className="font-semibold">{done}</p>}
      {ranSteps.length > 0 && (
        <ul aria-label="Steps that had already run" className="list-disc pl-5 text-sm">
          {ranSteps.map(ran => <li key={ran.nodeId}>{ran.kind} “{ran.name}”</li>)}
        </ul>
      )}
      {run && !step && !done && <p>Nothing is waiting for you. Status: {run.status}.</p>}
      {run && step && (
        <section aria-label="What you are approving" className="space-y-4">
          <dl className="space-y-2 border-y border-border py-3 text-sm">
            {step.facts.map(fact => (
              <div key={fact.label} className="grid grid-cols-[10rem_1fr] gap-2">
                <dt className="font-semibold">{fact.label}</dt>
                <dd className={fact.freeText ? 'max-h-40 overflow-y-auto whitespace-pre-wrap break-words font-mono' : 'break-all font-mono'}>{fact.value}</dd>
              </div>
            ))}
          </dl>
          <p className="text-sm">
            Asked by {run.startedBy ? <span className="font-mono font-semibold">{run.startedBy.clientHost}</span> : 'an unknown app'}
            {' '}on {new Date(run.startedAt).toLocaleString()}. Waits until {new Date(step.expiresAt).toLocaleString()}.
          </p>
          <p className="text-xs text-muted-foreground">
            Named by the workflow&apos;s author: workflow “{run.authorWorkflowName}”, step “{step.authorStepName}”. These names are not checked by AZOA.
          </p>
          {!step.approvable && (
            <div role="alert" className="space-y-2 text-sm">
              <p>{/[.!]$/.test(step.title) ? step.title : `${step.title}.`}</p>
              {step.link && step.link.startsWith('/') && !step.link.startsWith('//')
                ? <p><Link href={step.link} className="underline underline-offset-4">Open the page to do it yourself</Link></p>
                : <p>To complete it, run this workflow yourself from AZOA.</p>}
            </div>
          )}
          {step.approvable && step.tier === 'device' && (
            <div className="space-y-2 text-sm">
              <p>This step changes who controls your funds or moves them, so it needs your AZOA Authenticator.</p>
              {notice && <p role="status">{notice}</p>}
              {waitingOnDevice && <p role="status">Waiting for your authenticator…</p>}
              {deviceApproved && <p role="status">Approved on your authenticator. Confirm below.</p>}
              {!waitingOnDevice && !deviceApproved && (
                <Button variant="outline" className="h-11 w-full" disabled={busy} onClick={() => void askDevice()}>Send to my authenticator</Button>
              )}
            </div>
          )}
          {step.approvable && step.canPreAuthorise && run.startedBy && (
            <div className="flex items-start gap-3 text-sm">
              <Checkbox id="also-allow" checked={alsoAllow} disabled={busy} onCheckedChange={value => setAlsoAllow(value === true)} />
              <label htmlFor="also-allow" className="leading-5">
                Don&apos;t ask again for this exact step with these exact values (this workflow version, this assistant, 30 days)
              </label>
            </div>
          )}
          <div className={step.approvable ? 'grid grid-cols-2 gap-2' : 'grid gap-2'}>
            {step.approvable && <Button className="h-11" disabled={busy || decided || !canApprove}
              onClick={() => void act(() => oidcApi.completeMemberStep(runId, step.executionId, step.digest, alsoAllow), 'Approved. The run continues.')}>Approve</Button>}
            <Button variant="destructive" className="h-11" disabled={busy || decided} onClick={() => void stop()}>Stop the run</Button>
          </div>
        </section>
      )}
    </main>
  )
}
