'use client'

import { useEffect, useRef, useState } from 'react'
import Link from 'next/link'
import { userFacingMessage, type SdkError } from 'azoa-sdk'
import { azoa, isOk } from '@/lib/azoa'
import { Button, buttonVariants } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'

/** `POST /api/devkit/pairings/lookup`: every string here comes from the tool that started the sign-in, so it is only ever rendered as text. */
interface PairingView {
  clientName: string
  permissions: string[]
  requestedFrom: string | null
  keyLifetimeDays: number
}

interface DecisionView {
  clientName: string
  outcome: string
}

type Step =
  | { name: 'code' }
  | { name: 'review'; code: string; pairing: PairingView }
  | { name: 'done'; outcome: 'approved' | 'denied'; clientName: string }

interface Problem {
  message: string
  /** Where the member can fix it, when there is a place. */
  link?: { href: string; label: string }
  /** The code can no longer be used, so go back to typing one. */
  restart?: boolean
}

const CODE_LENGTH = 8
const NOT_FOUND = 'DEVKIT_CODE_NOT_FOUND'
const TOO_MANY = 'DEVKIT_TOO_MANY_ATTEMPTS'
const UNAVAILABLE = 'DEVKIT_UNAVAILABLE'
const ACCESS_REQUIRED = 'DEVELOPER_ACCESS_REQUIRED'

/** Same rule as the server: upper-case, no spaces or hyphens. */
function normalizeCode(typed: string): string {
  return typed.replace(/[\s-]/g, '').toUpperCase()
}

function problemFrom(error: SdkError): Problem {
  switch (error.serverCode) {
    case NOT_FOUND:
      return { message: 'No waiting sign-in matches that code. It may have expired; start the sign-in again in your tool.', restart: true }
    case TOO_MANY:
      // The server's own sentence says when to try again.
      return { message: userFacingMessage(error), restart: true }
    case UNAVAILABLE:
      return { message: 'Coding tool sign-in is only available on the test network.' }
    case ACCESS_REQUIRED:
      return { message: 'Approving a coding tool needs developer access.', link: { href: '/developer-access', label: 'Request developer access' } }
    default:
      return { message: userFacingMessage(error) }
  }
}

function CodeStep({ onFound, onProblem }: { onFound: (code: string, pairing: PairingView) => void; onProblem: (problem: Problem | null) => void }) {
  const [typed, setTyped] = useState('')
  const [busy, setBusy] = useState(false)
  const code = normalizeCode(typed)

  const submit = async (event: React.FormEvent) => {
    event.preventDefault()
    if (busy) return
    setBusy(true)
    onProblem(null)
    const result = await azoa.api.request<PairingView>('POST', '/api/devkit/pairings/lookup', { code })
    if (isOk(result)) onFound(code, result.value)
    else onProblem(problemFrom(result.error))
    setBusy(false)
  }

  return (
    <form onSubmit={submit} className="space-y-4">
      <div className="space-y-1">
        <Label htmlFor="devkit-code">Code from your tool</Label>
        {/* Typed by the member, never read from the URL: a link must not be able to carry a code. */}
        <Input
          id="devkit-code"
          value={typed}
          onChange={(event) => setTyped(event.target.value)}
          maxLength={CODE_LENGTH + 4}
          autoComplete="off"
          autoCapitalize="characters"
          spellCheck={false}
          autoFocus
          className="h-12 max-w-xs text-center font-mono text-xl uppercase tracking-[0.3em]"
        />
      </div>
      <Button type="submit" className="min-h-11" disabled={busy || code.length !== CODE_LENGTH}>
        {busy ? 'Checking...' : 'Continue'}
      </Button>
    </form>
  )
}

function ReviewStep({
  code,
  pairing,
  canApprove,
  onDone,
  onProblem,
}: {
  code: string
  pairing: PairingView
  /** False when the member lacks developer access: the server would refuse, so say so before the click. */
  canApprove: boolean
  onDone: (outcome: 'approved' | 'denied', clientName: string) => void
  onProblem: (problem: Problem | null) => void
}) {
  const [deciding, setDeciding] = useState<'approve' | 'deny' | null>(null)
  const heading = useRef<HTMLHeadingElement>(null)
  useEffect(() => heading.current?.focus(), [])

  const decide = async (action: 'approve' | 'deny') => {
    setDeciding(action)
    onProblem(null)
    const result = await azoa.api.request<DecisionView>('POST', `/api/devkit/pairings/${action}`, { code })
    if (isOk(result)) onDone(action === 'approve' ? 'approved' : 'denied', result.value.clientName)
    else onProblem(problemFrom(result.error))
    setDeciding(null)
  }

  return (
    <div className="space-y-4">
      <h2 ref={heading} tabIndex={-1} className="break-words text-base font-semibold outline-none">
        {pairing.clientName} wants to sign in as you
      </h2>
      <div className="space-y-1">
        <p className="text-sm font-medium">It will be able to</p>
        <ul className="list-disc space-y-0.5 pl-5 text-sm text-muted-foreground">
          {pairing.permissions.map((permission) => <li key={permission} className="break-words">{permission}</li>)}
        </ul>
      </div>
      <dl className="grid gap-x-6 gap-y-1 text-sm sm:grid-cols-[auto_1fr]">
        <dt className="text-muted-foreground">Tool name</dt>
        <dd className="break-words">{pairing.clientName} <span className="text-xs text-muted-foreground">(chosen by the tool, not verified)</span></dd>
        {pairing.requestedFrom && (
          <>
            <dt className="text-muted-foreground">Requested from</dt>
            <dd className="break-words">{pairing.requestedFrom} <span className="text-xs text-muted-foreground">(as reported to the server, not verified)</span></dd>
          </>
        )}
        <dt className="text-muted-foreground">Key lifetime</dt>
        <dd>{pairing.keyLifetimeDays} days, test network only</dd>
      </dl>
      <p className="text-sm font-medium">Approve only if you just started this sign-in yourself.</p>
      <div className="flex flex-wrap gap-2">
        <Button className="min-h-11" onClick={() => void decide('approve')} disabled={deciding !== null || !canApprove}>
          {deciding === 'approve' ? 'Approving...' : 'Approve'}
        </Button>
        <Button variant="outline" className="min-h-11" onClick={() => void decide('deny')} disabled={deciding !== null}>
          {deciding === 'deny' ? 'Denying...' : 'Deny'}
        </Button>
      </div>
    </div>
  )
}

function DoneStep({ outcome, clientName }: { outcome: 'approved' | 'denied'; clientName: string }) {
  return (
    <div role="status" className="space-y-3">
      {outcome === 'approved' ? (
        <>
          <p className="break-words text-sm"><strong className="font-semibold">{clientName}</strong> is approved. Return to your tool.</p>
          <Link href="/api-keys" className={buttonVariants({ variant: 'outline' })}>Manage or revoke its key</Link>
        </>
      ) : (
        <p className="break-words text-sm">You denied <strong className="font-semibold">{clientName}</strong>. Nothing was signed in.</p>
      )}
    </div>
  )
}

/** Approve or deny a coding tool's sign-in request, using the code the member types from the tool. */
export default function DevKitPairPage() {
  const [step, setStep] = useState<Step>({ name: 'code' })
  const [problem, setProblem] = useState<Problem | null>(null)
  // null until known; a failed read leaves approval enabled and the server stays the authority.
  const [hasAccess, setHasAccess] = useState<boolean | null>(null)
  useEffect(() => {
    void azoa.api.request<{ canCreateKeys: boolean }>('GET', '/api/developer-access').then((result) => {
      if (isOk(result)) setHasAccess(result.value.canCreateKeys)
    })
  }, [])

  const reportProblem = (next: Problem | null) => {
    setProblem(next)
    if (next?.restart) setStep({ name: 'code' })
  }

  return (
    <div className="space-y-6">
      <h1 className="text-lg font-semibold tracking-tight">Approve a coding tool</h1>
      <Card className="max-w-xl">
        <CardHeader>
          <CardTitle className="text-sm">{step.name === 'done' ? 'Done' : step.name === 'review' ? 'Review the request' : 'Enter the code'}</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          {hasAccess === false && step.name !== 'done' && (
            <div role="status" className="space-y-2 text-sm">
              <p>You need developer access to approve a coding tool. You can still deny a sign-in you did not start.</p>
              <Link href="/developer-access" className={buttonVariants({ variant: 'outline', size: 'sm' })}>Request developer access</Link>
            </div>
          )}
          {step.name === 'code' && (
            <CodeStep onFound={(code, pairing) => setStep({ name: 'review', code, pairing })} onProblem={reportProblem} />
          )}
          {step.name === 'review' && (
            <ReviewStep
              code={step.code}
              pairing={step.pairing}
              canApprove={hasAccess !== false}
              onDone={(outcome, clientName) => { setProblem(null); setStep({ name: 'done', outcome, clientName }) }}
              onProblem={reportProblem}
            />
          )}
          {step.name === 'done' && <DoneStep outcome={step.outcome} clientName={step.clientName} />}
          {problem && (
            <div role="alert" className="space-y-2 text-sm text-destructive">
              <p>{problem.message}</p>
              {problem.link && <Link href={problem.link.href} className={buttonVariants({ variant: 'outline', size: 'sm' })}>{problem.link.label}</Link>}
            </div>
          )}
        </CardContent>
      </Card>
    </div>
  )
}
