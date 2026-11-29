'use client'

import { useState, type FormEvent } from 'react'
import { useRouter } from 'next/navigation'
import Link from 'next/link'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { AuthShell, ErrorNotice } from '@/components/oidc/AuthShell'
import { ACCOUNT_STATEMENT, ClientHeader } from '@/components/oidc/ClientHeader'
import { oidcApi } from '@/components/oidc/oidcApi'
import { requestHref, useOidcRequest } from '@/components/oidc/useOidcRequest'

type Step = 'account' | 'email-code'

export default function OidcCreatePage() {
  const state = useOidcRequest()
  const { login } = useAzoaAuth()
  const router = useRouter()
  const [step, setStep] = useState<Step>('account')
  const [username, setUsername] = useState('')
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [code, setCode] = useState('')
  const [codeSent, setCodeSent] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  if (state.phase === 'loading') return <AuthShell title="Create account"><p role="status">Loading…</p></AuthShell>
  if (state.phase !== 'ready') return <AuthShell title="Create account"><p role="alert">This sign-in request is missing or expired. Return to the site and start again.</p></AuthShell>
  const { requestId, request } = state
  if (!request.canCreateAccount) {
    return (
      <AuthShell title="Create account">
        <p role="alert">This site does not offer account creation here.</p>
        <p className="text-center text-sm">
          <Link href={requestHref('/oidc/login', requestId)} className="font-medium text-primary underline-offset-4 hover:underline">Sign in</Link>
        </p>
      </AuthShell>
    )
  }
  const continueHref = requestHref('/oidc/consent', requestId)

  async function createAccount(event: FormEvent) {
    event.preventDefault()
    if (busy) return
    setError(null); setBusy(true)
    const created = await oidcApi.signUp(requestId, { username, email, password })
    if (!created.ok) { setBusy(false); setError(created.message); return }
    const session = await login(email, password)
    setBusy(false)
    if (!session.success) { setError(session.error ?? 'Account created. Sign in to continue.'); return }
    setPassword('')
    setStep('email-code')
  }

  async function sendCode() {
    if (busy) return
    setError(null); setBusy(true)
    const result = await oidcApi.startEmailProof()
    setBusy(false)
    if (result.ok) setCodeSent(true); else setError(result.message)
  }

  async function confirmCode(event: FormEvent) {
    event.preventDefault()
    if (busy) return
    setError(null); setBusy(true)
    const result = await oidcApi.confirmEmailProof(code.trim())
    setBusy(false)
    if (result.ok) router.replace(continueHref); else setError(result.message)
  }

  if (step === 'email-code') {
    return (
      <AuthShell title="Confirm your email">
        <ClientHeader request={request} />
        <ErrorNotice message={error} />
        {!codeSent
          ? <Button className="h-11 w-full" disabled={busy} onClick={() => void sendCode()}>{busy ? 'Sending…' : 'Send code'}</Button>
          : <form onSubmit={confirmCode} className="space-y-4">
              <div className="space-y-2">
                <Label htmlFor="oidc-email-code">Code from your email</Label>
                <Input id="oidc-email-code" inputMode="numeric" autoComplete="one-time-code" className="h-11" value={code} onChange={event => setCode(event.target.value)} required disabled={busy} />
              </div>
              <Button type="submit" className="h-11 w-full" disabled={busy || !code.trim()}>{busy ? 'Checking…' : 'Confirm and continue'}</Button>
            </form>}
        <p className="text-center text-sm">
          <Link href={continueHref} className="underline underline-offset-4">Continue without sharing email</Link>
        </p>
      </AuthShell>
    )
  }

  return (
    <AuthShell title="Create account">
      <ClientHeader request={request} firstTime />
      <form onSubmit={createAccount} className="space-y-4">
        <ErrorNotice message={error} />
        <div className="space-y-2">
          <Label htmlFor="oidc-username">Username</Label>
          <Input id="oidc-username" autoComplete="username" className="h-11" value={username} onChange={event => setUsername(event.target.value)} required disabled={busy} />
        </div>
        <div className="space-y-2">
          <Label htmlFor="oidc-new-email">Email</Label>
          <Input id="oidc-new-email" type="email" autoComplete="email" className="h-11" value={email} onChange={event => setEmail(event.target.value)} required disabled={busy} />
        </div>
        <div className="space-y-2">
          <Label htmlFor="oidc-new-password">Password</Label>
          <Input id="oidc-new-password" type="password" autoComplete="new-password" className="h-11" value={password} onChange={event => setPassword(event.target.value)} required minLength={8} pattern="^(?=.*[a-z])(?=.*[A-Z])(?=.*\d).{8,}$" title="At least 8 characters with uppercase, lowercase and a digit" disabled={busy} />
        </div>
        <Button type="submit" className="h-11 w-full" disabled={busy}>{busy ? 'Creating account…' : 'Create account'}</Button>
      </form>
      <p className="text-center text-sm">
        Already have an account?{' '}
        <Link href={requestHref('/oidc/login', requestId)} className="font-medium text-primary underline-offset-4 hover:underline">Sign in</Link>
      </p>
      <p className="text-xs text-muted-foreground">{ACCOUNT_STATEMENT}</p>
    </AuthShell>
  )
}
