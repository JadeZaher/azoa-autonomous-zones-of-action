'use client'

import type { ReactNode } from 'react'
import { useContext } from 'react'
import { AzoaContext } from '@/lib/azoa-context'

/** Pages for tenant administrators: anyone else gets one sentence and no request is made. */
export function OrganizationAdminGate({ children }: { children: ReactNode }) {
  const member = useContext(AzoaContext)?.member
  if (!member || member.status === 'loading') return <p role="status" className="text-sm text-muted-foreground">Loading…</p>
  if (!member.isTenantAdministrator) return <p className="text-sm">This page is for organization administrators.</p>
  return <>{children}</>
}
