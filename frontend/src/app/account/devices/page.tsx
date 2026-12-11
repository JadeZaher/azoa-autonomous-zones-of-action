'use client'

import { useCallback, useEffect, useState } from 'react'
import { useRouter } from 'next/navigation'
import Link from 'next/link'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { AuthShell, ErrorNotice } from '@/components/oidc/AuthShell'
import { DeviceList } from '@/components/oidc/DeviceList'
import { EnrolDevicePanel } from '@/components/oidc/EnrolDevicePanel'
import { oidcApi, type DeviceEventView, type DeviceView } from '@/components/oidc/oidcApi'
import { scheduleEffect } from '@/lib/async-effect'

export default function DevicesPage() {
  const { isAuthenticated, loading } = useAzoaAuth()
  const router = useRouter()
  const [devices, setDevices] = useState<DeviceView[] | null>(null)
  const [events, setEvents] = useState<DeviceEventView[]>([])
  const [error, setError] = useState<string | null>(null)

  const refresh = useCallback(async () => {
    const [result, activity] = await Promise.all([oidcApi.listDevices(), oidcApi.listDeviceEvents()])
    if (result.ok) { setDevices(result.value); setError(null) } else setError(result.message)
    if (activity.ok) setEvents(activity.value)
  }, [])

  useEffect(() => {
    if (loading) return
    if (!isAuthenticated) { router.replace('/login?returnTo=/account/devices'); return }
    return scheduleEffect(() => void refresh())
  }, [loading, isAuthenticated, router, refresh])

  return (
    <AuthShell title="Approval devices" wide>
      <ErrorNotice message={error} />
      {!devices && !error && <p role="status">Loading…</p>}
      {devices && <DeviceList devices={devices} events={events} onChanged={() => void refresh()} />}
      {devices && <EnrolDevicePanel hasDevice={devices.some(device => device.state === 'active')} onEnrolled={() => void refresh()} />}
      <p className="text-sm"><Link href="/account" className="underline underline-offset-4">Back to your sites</Link></p>
    </AuthShell>
  )
}
