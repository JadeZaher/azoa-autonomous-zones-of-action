'use client'

import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { oidcApi, type DeviceEventView, type DeviceView } from './oidcApi'

const EVENT_WORDS: Record<DeviceEventView['event'], string> = { added: 'Added', removal_requested: 'Removal requested', removed: 'Removed' }
const NOTIFICATION_WORDS: Record<NonNullable<DeviceEventView['notification']>, string> = { sent: 'email sent', failed: 'email failed', skipped: 'no email sent' }

/** Own devices with Remove (72 h notice, cancellable), when each can approve, and the activity log of added / removed devices. */
export function DeviceList({ devices, events = [], onChanged }: { devices: DeviceView[]; events?: DeviceEventView[]; onChanged: () => void }) {
  const [busyId, setBusyId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  async function act(device: DeviceView, cancel: boolean) {
    setBusyId(device.deviceId); setError(null)
    const result = cancel ? await oidcApi.cancelDeviceRemoval(device.deviceId) : await oidcApi.requestDeviceRemoval(device.deviceId)
    setBusyId(null)
    if (result.ok) onChanged(); else setError(result.message)
  }

  const visible = devices.filter(device => device.state !== 'removed')
  const activity = events.length > 0 && (
        <section aria-label="Device activity" className="space-y-1 pt-2">
          <h2 className="text-sm font-semibold">Activity</h2>
          <ul className="text-sm">
            {events.map((entry, index) => (
              <li key={`${entry.deviceId}-${entry.event}-${index}`} className="flex justify-between gap-4 border-b border-border py-1">
                <span>{`${EVENT_WORDS[entry.event]}: ${entry.deviceLabel}${entry.notification ? ` (${NOTIFICATION_WORDS[entry.notification]})` : ''}`}</span>
                <span className="text-muted-foreground">{new Date(entry.occurredAt).toLocaleString()}</span>
              </li>
            ))}
          </ul>
        </section>
  )
  if (visible.length === 0) return <div className="space-y-2"><p>No approval devices yet.</p>{activity}</div>
  return (
    <div className="space-y-2">
      {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
      <ul aria-label="Approval devices">
        {visible.map(device => (
          <li key={device.deviceId} className="flex items-start justify-between gap-4 border-b border-border py-3">
            <div className="space-y-1">
              <p className="font-semibold">{device.label}</p>
              <p className="text-sm text-muted-foreground">
                {`Added ${new Date(device.enrolledAt).toLocaleString()}`}
              </p>
              {device.canApproveFrom && <p className="text-sm text-muted-foreground">{`Can approve from ${new Date(device.canApproveFrom).toLocaleString()}`}</p>}
              {device.state === 'removal_pending' && device.removalEffectiveAt && (
                <p className="text-sm text-muted-foreground">{`Removal effective ${new Date(device.removalEffectiveAt).toLocaleString()}`}</p>
              )}
            </div>
            {device.state === 'removal_pending'
              ? <Button variant="outline" disabled={busyId === device.deviceId} onClick={() => void act(device, true)}>Cancel removal</Button>
              : <Button variant="outline" disabled={busyId === device.deviceId} aria-label={`Remove ${device.label}`} onClick={() => void act(device, false)}>Remove</Button>}
          </li>
        ))}
      </ul>
      <p className="text-xs text-muted-foreground">A removed device keeps working for 72 hours. You will be notified, and you can cancel before then.</p>
      {activity}
    </div>
  )
}
