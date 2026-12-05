'use client'

import { useState, FormEvent } from 'react'
import { useRouter } from 'next/navigation'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { PASSWORD_RULE, USERNAME_RULE, validateRegistration } from '@/lib/account-messages'
import { TestNetworkNote } from '@/components/shared/node-posture'
import { User, Mail, Lock, ArrowRight, Loader2 } from 'lucide-react'

/** Sign-up fields shared by `/register` and `/invite`. */
export function RegistrationForm({
  inviteToken,
  emailHint,
  onRefused,
}: {
  inviteToken?: string
  /** Masked address of an email-bound invite; the full address must still be typed. */
  emailHint?: string | null
  onRefused?: (code: string) => void
}) {
  const { register } = useAzoaAuth()
  const router = useRouter()
  const [username, setUsername] = useState('')
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [submitting, setSubmitting] = useState(false)

  async function handleSubmit(e: FormEvent) {
    e.preventDefault()
    setError(null)
    const problem = validateRegistration({ username, email, password })
    if (problem) {
      setError(problem)
      return
    }
    setSubmitting(true)
    const result = await register({ username, email, password, inviteToken })
    if (result.success) {
      // An email-bound invite withholds its role until the mailbox is proven.
      router.replace(emailHint ? '/confirm-email' : '/overview')
      return
    }
    if (result.code === 'INVITATION_REQUIRED' || (result.code === 'INVITATION_INVALID' && !emailHint)) onRefused?.(result.code)
    // An email-bound invite refuses a different address with INVITATION_INVALID; the link itself may still be good.
    const message = emailHint && result.code === 'INVITATION_INVALID'
      ? "That email doesn't match this invite."
      : result.error ?? 'We could not create your account. Try again.'
    setError(message)
    setSubmitting(false)
  }

  return (
    <form onSubmit={handleSubmit} noValidate className="space-y-5">
      {error && (
        <div role="alert" className="flex items-start gap-3 rounded-lg border border-destructive/30 bg-destructive/5 px-4 py-3 text-sm text-destructive">
          <span className="mt-0.5 shrink-0 select-none text-base">!</span>
          <p>{error}</p>
        </div>
      )}

      <div className="space-y-4">
        <div className="space-y-2">
          <Label htmlFor="username">Username</Label>
          <div className="relative">
            <User className="pointer-events-none absolute left-3.5 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground/50" />
            <Input
              id="username"
              type="text"
              placeholder="your-username"
              className="h-11 pl-10"
              value={username}
              onChange={(e) => setUsername(e.target.value)}
              required
              autoComplete="username"
              aria-describedby="username-rule"
            />
          </div>
          <p id="username-rule" className="text-xs text-muted-foreground">{USERNAME_RULE}</p>
        </div>

        <div className="space-y-2">
          <Label htmlFor="email">Email</Label>
          <div className="relative">
            <Mail className="pointer-events-none absolute left-3.5 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground/50" />
            <Input
              id="email"
              type="email"
              placeholder="you@example.com"
              className="h-11 pl-10"
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              required
              autoComplete="email"
              aria-describedby={emailHint ? 'email-hint' : undefined}
            />
          </div>
          {emailHint && <p id="email-hint" className="text-xs text-muted-foreground">This invite is for {emailHint}</p>}
        </div>

        <div className="space-y-2">
          <Label htmlFor="password">Password</Label>
          <div className="relative">
            <Lock className="pointer-events-none absolute left-3.5 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground/50" />
            <Input
              id="password"
              type="password"
              placeholder="Choose a password"
              className="h-11 pl-10"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              required
              autoComplete="new-password"
              aria-describedby="password-rule"
            />
          </div>
          <p id="password-rule" className="text-xs text-muted-foreground">{PASSWORD_RULE}</p>
        </div>
      </div>

      <Button
        type="submit"
        className="h-11 w-full text-sm font-semibold"
        disabled={submitting}
      >
        {submitting ? (
          <span className="flex items-center gap-2">
            <Loader2 className="h-4 w-4 animate-spin" />
            Creating account…
          </span>
        ) : (
          <span className="flex items-center gap-2">
            Create account
            <ArrowRight className="h-4 w-4" />
          </span>
        )}
      </Button>
      <TestNetworkNote />
    </form>
  )
}
