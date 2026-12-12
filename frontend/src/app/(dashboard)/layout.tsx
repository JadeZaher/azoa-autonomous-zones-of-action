'use client'

import { useEffect, useState } from 'react'
import { usePathname, useRouter } from 'next/navigation'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { azoa, isOk } from '@/lib/azoa'
import { emailProofDeferred } from '@/lib/email-proof-gate'
import { pageNavigation } from '@/lib/page-navigation'
import { hasBrowserApiOrigin, reloadForRuntimeConfig } from '@/lib/runtime-config'
import { registerAzoaWebMcpTools } from '@/lib/webmcp'
import { useWebMcpEnabled } from '@/lib/webmcp-preference'
import { scheduleEffect } from '@/lib/async-effect'
import { Sidebar } from '@/components/layout/sidebar'
import { Header } from '@/components/layout/header'

export default function DashboardLayout({
  children,
}: {
  children: React.ReactNode
}) {
  const { isAuthenticated, loading, userId } = useAzoaAuth()
  const router = useRouter()
  const pathname = usePathname()

  const [unreachable, setUnreachable] = useState(false)
  const [webMcpEnabled] = useWebMcpEnabled(userId)
  // The user whose email proof has resolved as not awaited; tools never register before that.
  const [emailProofClearedFor, setEmailProofClearedFor] = useState<string | null>(null)

  // Browser WebMCP tools are per-user opt-in (Settings), default off.
  useEffect(() => {
    if (loading || !isAuthenticated || !userId || !webMcpEnabled || emailProofClearedFor !== userId) return
    return registerAzoaWebMcpTools(userId)
  }, [loading, isAuthenticated, userId, webMcpEnabled, emailProofClearedFor])

  useEffect(() => {
    if (loading) return
    if (!isAuthenticated || !userId) return scheduleEffect(() => setEmailProofClearedFor(null))
    let cancelled = false
    void azoa.api.getKycStatusSummary().then((result) => {
      if (!cancelled && isOk(result) && !result.value.awaitingEmailProof) setEmailProofClearedFor(userId)
    })
    return () => { cancelled = true }
  }, [loading, isAuthenticated, userId])

  // A FULL navigation, so the sign-in page is served with its own runtime config instead of inheriting this document's.
  useEffect(() => {
    if (loading || isAuthenticated) return
    if (!hasBrowserApiOrigin()) {
      // No API origin, so "signed out" is unproven: reload this URL once for the config, else say AZOA is unreachable.
      if (!reloadForRuntimeConfig()) return scheduleEffect(() => setUnreachable(true))
      return
    }
    pageNavigation.replace(`/login?returnTo=${encodeURIComponent(`${pathname}${window.location.search}`)}`)
  }, [loading, isAuthenticated, pathname])

  // Account state, not the page they came from, decides: an email-bound invitee lands on /overview from register, OAuth or sign-in alike.
  useEffect(() => {
    if (loading || !isAuthenticated || pathname !== '/overview' || emailProofDeferred()) return
    let cancelled = false
    void azoa.api.getKycStatusSummary().then((result) => {
      if (!cancelled && isOk(result) && result.value.awaitingEmailProof) router.replace('/confirm-email')
    })
    return () => { cancelled = true }
  }, [loading, isAuthenticated, pathname, router])

  if (loading) {
    return (
      <div className="flex h-[calc(100dvh-var(--node-banner-height,0px))] items-center justify-center bg-background">
        <div className="h-5 w-5 animate-spin rounded-full border-2 border-primary border-t-transparent" />
      </div>
    )
  }

  if (!isAuthenticated) return unreachable ? <p role="alert" className="p-6">Can&apos;t reach AZOA right now</p> : null

  return (
    <div className="flex h-[calc(100dvh-var(--node-banner-height,0px))] overflow-hidden bg-background">
      <Sidebar />
      <div className="flex flex-1 flex-col overflow-hidden">
        <Header />
        <main tabIndex={0} className="flex-1 overflow-y-auto p-6 focus-visible:outline focus-visible:outline-2 focus-visible:outline-ring">{children}</main>
      </div>
    </div>
  )
}
