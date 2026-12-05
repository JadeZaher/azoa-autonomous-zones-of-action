'use client'

import { useEffect } from 'react'
import { usePathname, useRouter } from 'next/navigation'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { azoa, isOk } from '@/lib/azoa'
import { emailProofDeferred } from '@/lib/email-proof-gate'
import { Sidebar } from '@/components/layout/sidebar'
import { Header } from '@/components/layout/header'

export default function DashboardLayout({
  children,
}: {
  children: React.ReactNode
}) {
  const { isAuthenticated, loading } = useAzoaAuth()
  const router = useRouter()
  const pathname = usePathname()

  useEffect(() => {
    if (!loading && !isAuthenticated) {
      router.replace(`/login?returnTo=${encodeURIComponent(pathname)}`)
    }
  }, [loading, isAuthenticated, router, pathname])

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

  if (!isAuthenticated) return null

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
