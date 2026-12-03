'use client'

import Link from 'next/link'
import { useContext, useEffect, useState } from 'react'
import { AzoaContext } from '@/lib/azoa-context'
import { Check, Copy, ArrowRight, ShieldCheck, ReceiptText, Workflow } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button, buttonVariants } from '@/components/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card'
import { Separator } from '@/components/ui/separator'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { azoa, isOk } from '@/lib/azoa'
import { verdictFromSummary, type VerificationVerdict } from '@/lib/verification-verdict'
import { TestTag } from '@/components/shared/node-posture'
import { useChainInfo } from '@/lib/azoa-hooks'
import { ChainBadge } from '@/components/shared/chain-badge'
import { LoadingSkeleton } from '@/components/shared/loading-skeleton'

function readDappRole(user: unknown): string {
  if (user && typeof user === 'object' && 'dappRole' in user) {
    const role = (user as { dappRole?: unknown }).dappRole
    if (typeof role === 'string' && role.trim().length > 0) return role
  }
  return 'dapp:user'
}

interface NextStep {
  step: string
  title: string
  description: string
  icon: typeof ShieldCheck
  primaryHref: string
  primaryLabel: string
  secondaryHref?: string
  secondaryLabel?: string
  /** Shown only to tenant administrators. */
  organizationHref?: string
  organizationLabel?: string
}

const NEXT_STEPS: readonly NextStep[] = [
  {
    step: '1',
    title: 'Verify your identity',
    description: 'Confirm who you are to add money, withdraw and receive payouts.',
    icon: ShieldCheck,
    primaryHref: '/verify-identity',
    primaryLabel: 'Verify identity',
    organizationHref: '/business-verification',
    organizationLabel: 'Business verification',
  },
  {
    step: '2',
    title: 'Add money or send an invoice',
    description: 'Top up your balance, or create an invoice or payment link that someone else can pay.',
    icon: ReceiptText,
    primaryHref: '/funds',
    primaryLabel: 'Add funds',
    secondaryHref: '/documents',
    secondaryLabel: 'Invoices',
  },
  {
    step: '3',
    title: 'Build a workflow',
    description: 'Start from a ready-made template and run it.',
    icon: Workflow,
    primaryHref: '/actions',
    primaryLabel: 'Open workflows',
    secondaryHref: '/wallets',
    secondaryLabel: 'Wallets',
  },
]

function ChainInfoCard({ chain }: { chain: string }) {
  const { info, loading, error } = useChainInfo(chain)

  if (loading) return <LoadingSkeleton />

  return (
    <Card role="region" aria-label={`${chain} network status`}>
      <CardHeader className="pb-3">
        <CardTitle className="flex items-center gap-2 text-sm">
          <ChainBadge chain={chain} />
          <span className="capitalize">{chain}</span>
        </CardTitle>
      </CardHeader>
      <CardContent className="space-y-2 text-sm">
        {error ? (
          <p role="status" className="text-muted-foreground">
            Network details could not be loaded. Try again later.
          </p>
        ) : info ? (
          Object.entries(info).map(([key, value]) => (
            <div key={key} className="flex justify-between gap-4">
              <span className="text-muted-foreground">
                {key.replace(/([A-Z])/g, ' $1').trim().toLowerCase()}
              </span>
              <span className="font-mono text-xs text-right break-all max-w-[60%]">
                {String(value)}
              </span>
            </div>
          ))
        ) : (
          <p className="text-muted-foreground">No info available</p>
        )}
      </CardContent>
    </Card>
  )
}

export default function OverviewPage() {
  const { userId, isAuthenticated, user } = useAzoaAuth()
  const member = useContext(AzoaContext)?.member
  const isTenantAdministrator = member?.status === 'ready' && member.isTenantAdministrator
  const [copiedId, setCopiedId] = useState(false)
  const [verdict, setVerdict] = useState<VerificationVerdict>({ verified: false, test: false })
  useEffect(() => {
    if (!userId) return
    let cancelled = false
    void azoa.api.getKycStatusSummary().then((result) => { if (!cancelled && isOk(result)) setVerdict(verdictFromSummary(result.value)) })
    return () => { cancelled = true }
  }, [userId])
  const dappRole = member?.status === 'ready' ? member.dappRole : readDappRole(user)

  const copyUserId = async () => {
    if (!userId || typeof navigator === 'undefined' || !navigator.clipboard) return
    await navigator.clipboard.writeText(userId)
    setCopiedId(true)
    setTimeout(() => setCopiedId(false), 1800)
  }

  return (
    <div className="space-y-6">
      <div>
        <h1 className="text-lg font-semibold tracking-tight">Overview</h1>
        <p className="text-sm text-muted-foreground">Your account is ready. Verify your identity first, then add money or build a workflow.</p>
      </div>

      <section aria-label="Next steps" className="space-y-3">
        <h2 className="text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
          Next steps
        </h2>
        <div className="grid gap-4 md:grid-cols-3">
          {NEXT_STEPS.map((item) => {
            const Icon = item.icon
            const done = item.step === '1' && verdict.verified
            const primary = item.step === (verdict.verified ? '2' : '1')
            return (
              <Card key={item.step} className="flex flex-col justify-between">
                <CardHeader className="pb-2">
                  <CardTitle className="flex items-center gap-2 text-sm">
                    <Icon className="h-4 w-4 text-primary" aria-hidden="true" />
                    <span>{item.step}. {done ? (verdict.test ? 'Verified (test)' : 'Identity verified') : item.title}</span>
                    {done && verdict.test && <TestTag />}
                  </CardTitle>
                </CardHeader>
                <CardContent className="space-y-4 text-sm">
                  <p className="text-xs text-muted-foreground">{done ? 'Done. You can now add and withdraw money.' : item.description}</p>
                  <div className="flex flex-wrap items-center gap-2">
                    {!done && <Link href={item.primaryHref} className={buttonVariants({ size: 'sm', variant: primary ? 'default' : 'outline' })}>
                      {item.primaryLabel}
                      <ArrowRight className="ml-1.5 h-3.5 w-3.5" aria-hidden="true" />
                    </Link>}
                    {item.secondaryHref && (
                      <Link href={item.secondaryHref} className={buttonVariants({ variant: 'ghost', size: 'sm' })}>
                        {item.secondaryLabel}
                      </Link>
                    )}
                    {item.organizationHref && isTenantAdministrator && (
                      <Link href={item.organizationHref} className={buttonVariants({ variant: 'ghost', size: 'sm' })}>
                        {item.organizationLabel}
                      </Link>
                    )}
                  </div>
                </CardContent>
              </Card>
            )
          })}
        </div>
        <p className="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
          <span>Building with a coding tool?</span>
          <Link href="/developer-access" className="underline underline-offset-4">Developer access</Link>
          <Link href="/devkit-pair" className="underline underline-offset-4">Sign in a coding tool</Link>
        </p>
      </section>

      <Card>
        <CardHeader className="pb-3">
          <CardTitle className="text-sm">Session</CardTitle>
        </CardHeader>
        <CardContent className="space-y-2 text-sm">
          <div className="flex items-center justify-between">
            <span className="text-muted-foreground">Status</span>
            <Badge variant={isAuthenticated ? 'default' : 'destructive'} className="text-[11px]">
              {isAuthenticated ? 'Authenticated' : 'Unauthenticated'}
            </Badge>
          </div>
          <Separator />
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span className="text-muted-foreground">User ID</span>
            <div className="flex items-center gap-2">
              <span className="font-mono text-xs">{userId ?? '—'}</span>
              {userId && (
                <Button
                  type="button"
                  size="sm"
                  variant="ghost"
                  className="h-7 px-2 text-xs"
                  aria-label="Copy user ID"
                  onClick={() => void copyUserId()}
                >
                  {copiedId ? <Check className="mr-1 h-3.5 w-3.5 text-primary" aria-hidden="true" /> : <Copy className="mr-1 h-3.5 w-3.5" aria-hidden="true" />}
                  {copiedId ? 'Copied' : 'Copy'}
                </Button>
              )}
            </div>
          </div>
          <Separator />
          <div className="flex flex-wrap items-center justify-between gap-2">
            <span className="text-muted-foreground">DApp Role</span>
            <div className="flex items-center gap-2">
              <Badge variant="outline" className="font-mono text-[11px]">{dappRole}</Badge>
              {dappRole === 'dapp:manager' && (
                <Link href="/admin/roles" className="text-xs underline underline-offset-4">
                  Role assignment
                </Link>
              )}
            </div>
          </div>
          {user && (
            <>
              <Separator />
              <div className="flex items-center justify-between">
                <span className="text-muted-foreground">Username</span>
                <span>{user.username}</span>
              </div>
              <div className="flex items-center justify-between">
                <span className="text-muted-foreground">Email</span>
                <span>{user.email}</span>
              </div>
            </>
          )}
        </CardContent>
      </Card>

      <div>
        <p className="mb-3 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">
          Network status
        </p>
        <div className="grid gap-4 md:grid-cols-2">
          <ChainInfoCard chain="algorand" />
          <ChainInfoCard chain="solana" />
        </div>
      </div>
    </div>
  )
}
