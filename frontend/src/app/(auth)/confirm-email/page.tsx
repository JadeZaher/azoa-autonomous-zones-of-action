'use client'

import { useRef, useState, useEffect, FormEvent } from 'react'
import { useRouter } from 'next/navigation'
import Link from 'next/link'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { oidcApi } from '@/components/oidc/oidcApi'
import { deferEmailProof } from '@/lib/email-proof-gate'
import { useAzoaAuth } from '@/lib/azoa-auth'

/** Mailbox proof for a new account; confirming releases an email-bound invite's withheld role and verification. */
export default function ConfirmEmailPage() {
  const router = useRouter()
  const { isAuthenticated, loading } = useAzoaAuth()
  const [code, setCode] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [sent, setSent] = useState(false)
  const started = useRef(false)

  async function sendCode() {
    setError(null)
    const result = await oidcApi.startEmailProof()
    if (result.ok) setSent(true)
    else setError(result.message)
  }

  useEffect(() => {
    // Signed out, the proof call would only answer 401: wait for the session check, then send nothing.
    if (loading || !isAuthenticated || started.current) return
    started.current = true
    void sendCode()
  }, [loading, isAuthenticated])

  async function confirm(event: FormEvent) {
    event.preventDefault()
    if (busy) return
    setError(null)
    setBusy(true)
    const result = await oidcApi.confirmEmailProof(code.trim())
    setBusy(false)
    if (result.ok) router.replace('/overview')
    else setError(result.message)
  }

  if (loading) return <p role="status" className="text-sm text-muted-foreground">Checking your session…</p>

  if (!isAuthenticated) {
    return (
      <div className="space-y-4">
        <h1 className="text-2xl font-bold tracking-tight">Sign in to confirm your email</h1>
        <Link href="/login?next=/confirm-email" className="text-sm font-medium text-primary underline-offset-4 hover:underline">Sign in</Link>
      </div>
    )
  }

  return (
    <div className="space-y-6">
      <h1 className="text-2xl font-bold tracking-tight">Confirm your email</h1>
      {error && <p role="alert" className="rounded-lg border border-destructive/30 bg-destructive/5 px-4 py-3 text-sm text-destructive">{error}</p>}
      <form onSubmit={confirm} className="space-y-4">
        <div className="space-y-2">
          <Label htmlFor="email-code">Code from your email</Label>
          <Input id="email-code" inputMode="numeric" autoComplete="one-time-code" className="h-11" value={code} onChange={(e) => setCode(e.target.value)} required disabled={busy} />
        </div>
        <Button type="submit" className="h-11 w-full" disabled={busy || !code.trim()}>{busy ? 'Checking…' : 'Confirm'}</Button>
      </form>
      <div className="flex justify-between text-sm">
        <button type="button" className="underline underline-offset-4" onClick={() => void sendCode()}>{sent ? 'Send a new code' : 'Send code'}</button>
        <Link href="/overview" onClick={deferEmailProof} className="underline underline-offset-4">Do this later</Link>
      </div>
    </div>
  )
}
