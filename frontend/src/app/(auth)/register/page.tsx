'use client'

import { useEffect, useState } from 'react'
import Link from 'next/link'
import { OAuthProviderButtons } from '@/lib/oauth-buttons'
import { RegistrationForm } from '@/components/auth/registration-form'
import { azoa, isOk } from '@/lib/azoa'
import { scheduleEffect } from '@/lib/async-effect'
import type { RegistrationMode } from 'azoa-sdk'

function RegisterContent() {
  // The token arrives as `#invite=<token>` so it never reaches server logs.
  const [inviteToken, setInviteToken] = useState<string | undefined>(undefined)
  // Asked up front so a stranger never fills a form the node will refuse; null = unknown, which falls back to the form (a refusal is still handled below).
  const [mode, setMode] = useState<RegistrationMode | null>(null)
  const [policyChecked, setPolicyChecked] = useState(false)
  useEffect(() => {
    let active = true
    const cancel = scheduleEffect(() => {
      const value = new URLSearchParams(window.location.hash.replace(/^#/, '')).get('invite')
      if (value) setInviteToken(value)
      void azoa.api.getRegistrationPolicy().then((result) => {
        if (!active) return
        if (isOk(result)) setMode(result.value.mode)
        setPolicyChecked(true)
      })
    })
    return () => {
      active = false
      cancel()
    }
  }, [])
  const [invitationRequired, setInvitationRequired] = useState(false)

  if (!policyChecked) return <p role="status" className="text-sm text-muted-foreground">Checking registration…</p>

  if (mode === 'Closed') {
    return (
      <div className="space-y-4 text-center lg:text-left" role="alert">
        <h1 className="text-2xl font-bold tracking-tight">Registration is closed</h1>
        <p className="text-sm text-muted-foreground">This node is not accepting new accounts. An existing account can still sign in.</p>
        <Link href="/login" className="text-sm font-medium text-primary underline-offset-4 hover:underline">Sign in</Link>
      </div>
    )
  }

  if (invitationRequired || (mode === 'InviteOnly' && !inviteToken)) {
    return (
      <div className="space-y-4 text-center lg:text-left" role="alert">
        <h1 className="text-2xl font-bold tracking-tight">Registration is by invitation</h1>
        <p className="text-sm text-muted-foreground">Open the invite link you were sent, or ask the node operator for one.</p>
        <Link href="/login" className="text-sm font-medium text-primary underline-offset-4 hover:underline">Sign in</Link>
      </div>
    )
  }

  return (
    <div className="space-y-6">
      <div className="space-y-2 text-center lg:text-left">
        <h1 className="text-2xl font-bold tracking-tight">Create account</h1>
        <p className="text-sm text-muted-foreground">
          Get started with your AZOA identity
        </p>
      </div>

      <RegistrationForm
        inviteToken={inviteToken}
        onRefused={(code) => { if (code === 'INVITATION_REQUIRED') setInvitationRequired(true) }}
      />

      <OAuthProviderButtons returnTo="/overview" label="or sign up with" inviteToken={inviteToken} />

      <p className="text-center text-sm text-muted-foreground">
        Already have an account?{' '}
        <Link
          href="/login"
          className="font-medium text-primary underline-offset-4 hover:underline"
        >
          Sign in
        </Link>
      </p>
    </div>
  )
}

export default function RegisterPage() {
  return <RegisterContent />
}
