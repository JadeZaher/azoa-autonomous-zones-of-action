'use client'

import { useCallback, useEffect, useState } from 'react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { OperatorError, StatusPill, formatOperatorDate } from '@/components/operator/operator-ui'
import { operatorRequest, OperatorRequestError } from '@/lib/operator-client'
import { scheduleEffect } from '@/lib/async-effect'
import type { OperatorAttestationView } from '@/lib/operator-contracts'

type AttestationKind = 'kyc' | 'kyb'

/** Testing-only operator attestation of one user's KYC or one tenant's KYB; see Services/OperatorAttestation/AGENTS.md. */
export function VerificationAttestationPanel({ kind, subjectId, label }: { kind: AttestationKind; subjectId: string; label: string }) {
  const base = kind === 'kyc' ? `users/${subjectId}/kyc-attestation` : `tenants/${subjectId}/kyb-attestation`
  const [current, setCurrent] = useState<OperatorAttestationView | null>(null)
  const [reason, setReason] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const load = useCallback(async () => {
    setError(null)
    try {
      setCurrent(await operatorRequest<OperatorAttestationView>(base))
    } catch (failure) {
      if (failure instanceof OperatorRequestError && failure.status === 404) setCurrent(null)
      else setError(failure instanceof Error ? failure.message : 'The attestation could not be loaded.')
    }
  }, [base])

  useEffect(() => scheduleEffect(() => void load()), [load])

  async function submit(path: string) {
    setBusy(true)
    setError(null)
    try {
      setCurrent(await operatorRequest<OperatorAttestationView>(path, { method: 'POST', body: { reason: reason.trim() } }))
      setReason('')
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : 'The attestation could not be saved.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <section className="space-y-3 border border-amber-700 bg-amber-50 p-4 text-sm text-amber-950 dark:bg-amber-950/30 dark:text-amber-100" aria-label={`${label} attestation`}>
      <div className="flex items-center justify-between gap-3">
        <h3 className="font-medium">{label}</h3>
        <StatusPill tone="attention">Testing only</StatusPill>
      </div>
      {current ? (
        <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
          <dt>State</dt><dd>{current.state}{current.honoured ? '' : ` (not honoured: ${current.notHonouredReason})`}</dd>
          <dt>Source</dt><dd>{current.source}</dd>
          <dt>Expires</dt><dd>{formatOperatorDate(current.expiresAt)}</dd>
          <dt>By</dt><dd>{current.attestedBy}</dd>
        </dl>
      ) : <p>No attestation.</p>}
      <div className="space-y-2">
        <Label htmlFor={`attest-reason-${kind}-${subjectId}`}>Reason</Label>
        <Input id={`attest-reason-${kind}-${subjectId}`} value={reason} onChange={(event) => setReason(event.target.value)} maxLength={500} className="rounded-none bg-background" />
      </div>
      {error && <OperatorError message={error} />}
      <div className="flex gap-2">
        <Button className="min-h-11 rounded-none" disabled={busy || !reason.trim()} onClick={() => void submit(base)}>Attest</Button>
        <Button variant="outline" className="min-h-11 rounded-none" disabled={busy || !reason.trim() || !current || current.state !== 'attested'} onClick={() => void submit(`${base}/withdraw`)}>Withdraw</Button>
      </div>
    </section>
  )
}
