'use client'

import { useCallback, useEffect, useState } from 'react'
import { useRouter } from 'next/navigation'
import Link from 'next/link'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { AuthShell, ErrorNotice } from '@/components/oidc/AuthShell'
import { MembershipRow } from '@/components/oidc/MembershipRow'
import { ConnectorList } from '@/components/oidc/ConnectorList'
import { oidcApi, type MembershipView } from '@/components/oidc/oidcApi'
import { scheduleEffect } from '@/lib/async-effect'

export default function AccountPage() {
  const { isAuthenticated, loading } = useAzoaAuth()
  const router = useRouter()
  const [memberships, setMemberships] = useState<MembershipView[] | null>(null)
  const [error, setError] = useState<string | null>(null)

  const refresh = useCallback(async () => {
    const result = await oidcApi.listMemberships()
    if (result.ok) { setMemberships(result.value); setError(null) } else setError(result.message)
  }, [])

  useEffect(() => {
    if (loading) return
    if (!isAuthenticated) { router.replace('/login?returnTo=/account'); return }
    return scheduleEffect(() => void refresh())
  }, [loading, isAuthenticated, router, refresh])

  return (
    <AuthShell title="Sites you use with AZOA" wide>
      <ErrorNotice message={error} />
      {!memberships && !error && <p role="status">Loading…</p>}
      {memberships?.length === 0 && <p>You have not signed in to any site with AZOA yet.</p>}
      {memberships && memberships.length > 0 && (
        <ul aria-label="Sites">
          {memberships.map(membership => <MembershipRow key={membership.tenantId} membership={membership} onChanged={() => void refresh()} />)}
        </ul>
      )}
      {isAuthenticated && <ConnectorList />}
      <p className="text-sm"><Link href="/account/devices" className="underline underline-offset-4">Approval devices</Link></p>
    </AuthShell>
  )
}
