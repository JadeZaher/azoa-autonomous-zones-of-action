'use client'

import { useEffect, useState, type FormEvent } from 'react'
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

export default function OidcLoginPage() {
  const state = useOidcRequest()
  const { login, isAuthenticated, loading } = useAzoaAuth()
  const router = useRouter()
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [submitting, setSubmitting] = useState(false)
  const [firstTime, setFirstTime] = useState(false)

  const ready = state.phase === 'ready' ? state : null
  const prompt = ready?.request.prompt ?? []
  const forceFresh = prompt.includes('login')
  const reusable = Boolean(ready) && !loading && isAuthenticated && !forceFresh

  useEffect(() => {
    if (!ready || loading) return
    if (prompt.includes('create')) router.replace(requestHref('/oidc/create', ready.requestId))
    else if (reusable) router.replace(requestHref('/oidc/consent', ready.requestId))
  }, [ready, loading, reusable, prompt, router])

  useEffect(() => {
    if (!ready || loading || !isAuthenticated) return
    let live = true
    void oidcApi.readContext(ready.requestId).then(result => { if (live && result.ok) setFirstTime(!result.value.membershipExists) })
    return () => { live = false }
  }, [ready, loading, isAuthenticated])

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (!ready || submitting) return
    setError(null); setSubmitting(true)
    const result = await login(email, password)
    setSubmitting(false)
    if (result.success) { setPassword(''); router.replace(requestHref('/oidc/consent', ready.requestId)) }
    else setError(result.error ?? 'Invalid email or password')
  }

  if (state.phase === 'loading' || loading) return <AuthShell title="Sign in"><p role="status">Loading…</p></AuthShell>
  if (state.phase !== 'ready') return <AuthShell title="Sign in"><p role="alert">This sign-in request is missing or expired. Return to the site and start again.</p></AuthShell>

  return (
    <AuthShell title="Sign in">
      <ClientHeader request={state.request} firstTime={firstTime} />
      <form onSubmit={submit} className="space-y-4">
        <ErrorNotice message={error} />
        <div className="space-y-2">
          <Label htmlFor="oidc-email">Email</Label>
          <Input id="oidc-email" type="email" autoComplete="email" className="h-11" value={email} onChange={event => setEmail(event.target.value)} required disabled={submitting} />
        </div>
        <div className="space-y-2">
          <Label htmlFor="oidc-password">Password</Label>
          <Input id="oidc-password" type="password" autoComplete="current-password" className="h-11" value={password} onChange={event => setPassword(event.target.value)} required disabled={submitting} />
        </div>
        <Button type="submit" className="h-11 w-full" disabled={submitting}>{submitting ? 'Signing in…' : 'Sign in'}</Button>
      </form>
      <p className="text-center text-sm">
        New to AZOA?{' '}
        <Link href={requestHref('/oidc/create', state.requestId)} className="font-medium text-primary underline-offset-4 hover:underline">Create an account</Link>
      </p>
      <p className="text-xs text-muted-foreground">{ACCOUNT_STATEMENT}</p>
    </AuthShell>
  )
}
