'use client'

import { useEffect, useState, type FormEvent } from 'react'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { oidcApi, type EnrolmentTokenView } from './oidcApi'

const POLL_MS = 3000
type Stage = 'idle' | 'reauth' | 'waiting' | 'token' | 'refused'

/** Add device: a fresh-login check, then a one-time token; a second device waits for the first one's approval. */
export function EnrolDevicePanel({ hasDevice, onEnrolled }: { hasDevice: boolean; onEnrolled: () => void }) {
  const { user, login } = useAzoaAuth()
  const [stage, setStage] = useState<Stage>('idle')
  const [pending, setPending] = useState<EnrolmentTokenView | null>(null)
  const [token, setToken] = useState<string | null>(null)
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function start() {
    setBusy(true); setError(null)
    const result = await oidcApi.createEnrolmentToken()
    setBusy(false)
    if (!result.ok) {
      if (result.code === 'FRESH_LOGIN_REQUIRED' || result.status === 403) setStage('reauth')
      else setError(result.message)
      return
    }
    setPending(result.value)
    if (result.value.token) { setToken(result.value.token); setStage('token') }
    else setStage('waiting')
  }

  async function reauthenticate(event: FormEvent) {
    event.preventDefault()
    if (!user || busy) return
    setBusy(true); setError(null)
    const result = await login(user.email, password)
    setBusy(false)
    setPassword('')
    if (!result.success) { setError(result.error ?? 'Sign-in failed'); return }
    setStage('idle')
    await start()
  }

  const approvalId = stage === 'waiting' ? pending?.approvalId : undefined
  useEffect(() => {
    if (!approvalId) return
    let live = true
    const timer = window.setInterval(() => {
      void oidcApi.readEnrolment(approvalId).then(result => {
        if (!live || !result.ok) return
        if (result.value.status === 'approved' && result.value.token) { setToken(result.value.token); setStage('token') }
        else if (result.value.status === 'rejected' || result.value.status === 'expired') setStage('refused')
      })
    }, POLL_MS)
    return () => { live = false; window.clearInterval(timer) }
  }, [approvalId])

  return (
    <section aria-label="Add device" className="space-y-3">
      {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
      {stage === 'idle' && <Button disabled={busy} onClick={() => void start()}>{busy ? 'Preparing…' : 'Add device'}</Button>}
      {stage === 'reauth' && (
        <form onSubmit={reauthenticate} className="space-y-3">
          <p className="text-sm">Confirm it is you. Enter your password again.</p>
          <Label htmlFor="enrol-password">Password</Label>
          <Input id="enrol-password" type="password" autoComplete="current-password" value={password} onChange={event => setPassword(event.target.value)} required disabled={busy} />
          <Button type="submit" disabled={busy || !user}>{busy ? 'Checking…' : 'Confirm'}</Button>
        </form>
      )}
      {stage === 'waiting' && (
        <div role="status" className="space-y-1 text-sm">
          <p>Approve the new device on a device you already have.</p>
          {pending?.fingerprint && <p>Check that it shows <span className="font-mono">{pending.fingerprint}</span>.</p>}
        </div>
      )}
      {stage === 'token' && token && (
        <div className="space-y-2 text-sm">
          <p>Enter this one-time code in your AZOA app. It works once and expires soon.</p>
          <p className="break-all rounded border border-border p-3 font-mono" aria-label="One-time enrolment code">{token}</p>
          <Button variant="outline" onClick={() => { setToken(null); setPending(null); setStage('idle'); onEnrolled() }}>Done</Button>
        </div>
      )}
      {stage === 'refused' && (
        <div role="alert" className="space-y-2 text-sm">
          <p>The approval was declined or expired.</p>
          <Button variant="outline" onClick={() => { setPending(null); setStage('idle') }}>Try again</Button>
        </div>
      )}
      {stage === 'idle' && hasDevice && <p className="text-xs text-muted-foreground">Another device must approve the new one.</p>}
    </section>
  )
}
