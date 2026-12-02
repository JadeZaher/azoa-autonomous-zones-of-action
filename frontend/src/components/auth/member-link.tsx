'use client'

import { useEffect, useRef, useState, type FormEvent } from 'react'
import type { MemberHandoffDescriptor } from 'azoa-sdk'
import { azoa } from '@/lib/azoa'
import { subjectOfToken } from '@/lib/member-handoff'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'

type Step = 'sign-in' | 'review' | 'approved' | 'declined'

/** Hosted link branch of the member handoff: sign in with an existing account, review the terms, approve or decline. */
export function MemberLink({ descriptor, requestId, claimToken, scopeLabels, isSafeReturn, onBack }: {
  descriptor: MemberHandoffDescriptor
  requestId: string
  claimToken: string
  scopeLabels: Record<string, string>
  isSafeReturn: (url: string) => boolean
  onBack: () => void
}) {
  const heading = useRef<HTMLHeadingElement>(null)
  const [step, setStep] = useState<Step>('sign-in')
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [linkCode, setLinkCode] = useState('')

  useEffect(() => { heading.current?.focus() }, [step])

  async function signIn(event: FormEvent) {
    event.preventDefault()
    if (busy) return
    setBusy(true); setError(null)
    try {
      const result = await azoa.api.signInForMemberLink(requestId, claimToken, email.trim(), password)
      setPassword('')
      if (!result.ok) { setError(explain(result.error.serverCode)); return }
      const userId = subjectOfToken(result.value.token)
      if (!userId) { setError(explain(undefined)); return }
      await azoa.session.acceptAuthenticationToken(result.value.token, userId)
      setStep('review')
    } catch { setError('The answer did not arrive. Check your connection and try again.') }
    finally { setBusy(false) }
  }

  async function decide(approve: boolean) {
    if (busy) return
    setBusy(true); setError(null)
    try {
      const result = approve ? await azoa.api.approveMemberLink(requestId, claimToken) : await azoa.api.declineMemberLink(requestId, claimToken)
      if (!result.ok) {
        if (result.error.serverCode === 'REAUTH_REQUIRED') { setStep('sign-in'); setError(explain('REAUTH_REQUIRED')); return }
        setError(explain(result.error.serverCode)); return
      }
      if (approve) setLinkCode((result.value as unknown as { linkCode: string }).linkCode)
      setStep(approve ? 'approved' : 'declined')
    } catch { setError('The answer did not arrive. Try again.') }
    finally { setBusy(false) }
  }

  return <section className="space-y-6" aria-labelledby="member-link-heading">
    <h1 id="member-link-heading" ref={heading} tabIndex={-1} className="text-3xl font-bold outline-none">
      {step === 'approved' ? 'One more step' : step === 'declined' ? 'Invitation closed' : 'Use your existing account'}
    </h1>
    {error && <p role="alert">{error}</p>}
    {step === 'sign-in' && <form onSubmit={signIn} className="space-y-4">
      <p>Sign in with the account you already have. {descriptor.tenantName} will not see your password.</p>
      <Label htmlFor="link-email">Email</Label>
      <Input id="link-email" type="email" autoComplete="username" value={email} maxLength={254} onChange={event => setEmail(event.target.value)} required />
      <Label htmlFor="link-password">Password</Label>
      <Input id="link-password" type="password" autoComplete="current-password" value={password} maxLength={128} onChange={event => setPassword(event.target.value)} required />
      <div className="flex flex-wrap gap-3">
        <Button disabled={busy} type="submit">{busy ? 'Checking…' : 'Sign in'}</Button>
        <Button type="button" variant="outline" disabled={busy} onClick={onBack}>Create a new account instead</Button>
      </div>
    </form>}
    {step === 'review' && <>
      <p>Link your AZOA account to a {descriptor.tenantName} member account.</p>
      {descriptor.memberLabel && <p>{descriptor.tenantName} calls this member &ldquo;{descriptor.memberLabel}&rdquo;. That name comes from {descriptor.tenantName}, not from AZOA.</p>}
      <p>Once you finish on {descriptor.tenantName}, they will be able to move funds and sign for this account, including its existing wallets, with these permissions until {new Date(descriptor.grantExpiresAt).toLocaleDateString()}.</p>
      <ul className="list-disc pl-6">{descriptor.scopes.map(scope => <li key={scope}>{scopeLabels[scope] ?? scope}</li>)}</ul>
      <p>If you do not recognise this member, decline. You can withdraw permission later. Declining closes this invitation and changes nothing else.</p>
      <div className="flex flex-wrap gap-3">
        <Button disabled={busy} onClick={() => void decide(true)}>{busy ? 'Linking…' : 'Approve and link'}</Button>
        <Button variant="outline" disabled={busy} onClick={() => void decide(false)}>Decline</Button>
      </div>
    </>}
    {step === 'approved' && <>
      <p role="status">Approved. Return to {descriptor.tenantName} in this same browser to finish linking. The link starts only when you do; it expires in ten minutes.</p>
      {isSafeReturn(descriptor.returnUrl) && <a className="block underline" href={returnWithCode(descriptor.returnUrl, linkCode)} rel="noreferrer">Return to platform</a>}
    </>}
    {step === 'declined' && <p role="status">You declined. Your account is unchanged and no permission was given. Ask the platform for a fresh invitation if you change your mind.</p>}
  </section>
}

const REASONS: Record<string, string> = {
  INVALID_CREDENTIALS: 'The email or password is not right.',
  HANDOFF_ATTEMPTS_EXCEEDED: 'Too many sign-in attempts for this invitation. Ask your platform for a fresh link.',
  REAUTH_REQUIRED: 'For your safety, enter your password again to continue.',
  OPERATOR_NOT_LINKABLE: 'This account cannot be linked as a member.',
  ACCOUNT_NOT_LINKABLE: 'This account cannot be linked.',
  ACCOUNT_ALREADY_LINKED: 'This account is already linked to another member of this platform.',
  SUBJECT_ALREADY_LINKED: 'This member is already linked to an account.',
  CUSTODIAL_STATE_PRESENT: 'Your platform already holds funds or activity for this member, so an existing account cannot replace it.',
  HANDOFF_EXPIRED: 'This invitation expired. Ask your platform for a fresh link.',
  HANDOFF_NOT_PENDING: 'This invitation was already used or closed. Ask your platform for a fresh link.',
  NOT_FOUND: 'This invitation is invalid or expired. Ask your platform for a fresh link.',
}

function explain(code: string | undefined) {
  return (code && REASONS[code]) ?? 'This could not be completed. Try again, or ask your platform for a fresh link.'
}

function returnWithCode(url: string, code: string) {
  return url + (url.includes('?') ? '&' : '?') + 'link_code=' + encodeURIComponent(code)
}
