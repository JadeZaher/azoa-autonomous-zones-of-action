'use client'

import { useEffect, useState } from 'react'
import Link from 'next/link'
import { OAuthProviderButtons } from '@/lib/oauth-buttons'
import { RegistrationForm } from '@/components/auth/registration-form'

function RegisterContent() {
  // The token arrives as `#invite=<token>` so it never reaches server logs.
  const [inviteToken, setInviteToken] = useState<string | undefined>(undefined)
  useEffect(() => {
    const value = new URLSearchParams(window.location.hash.replace(/^#/, '')).get('invite')
    if (value) setInviteToken(value)
  }, [])
  const [invitationRequired, setInvitationRequired] = useState(false)

  if (invitationRequired) {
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
