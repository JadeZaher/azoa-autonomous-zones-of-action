'use client'

import { useState } from 'react'
import { Button } from '@/components/ui/button'
import { oidcApi, type DeviceView } from './oidcApi'

/** Own devices with Remove (72 h notice, cancellable). */
export function DeviceList({ devices, onChanged }: { devices: DeviceView[]; onChanged: () => void }) {
  const [busyId, setBusyId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  async function act(device: DeviceView, cancel: boolean) {
    setBusyId(device.deviceId); setError(null)
    const result = cancel ? await oidcApi.cancelDeviceRemoval(device.deviceId) : await oidcApi.requestDeviceRemoval(device.deviceId)
    setBusyId(null)
    if (result.ok) onChanged(); else setError(result.message)
  }

  const visible = devices.filter(device => device.state !== 'removed')
  if (visible.length === 0) return <p>No approval devices yet.</p>
  return (
    <div className="space-y-2">
      {error && <p role="alert" className="text-sm text-destructive">{error}</p>}
      <ul aria-label="Approval devices">
        {visible.map(device => (
          <li key={device.deviceId} className="flex items-start justify-between gap-4 border-b border-border py-3">
            <div className="space-y-1">
              <p className="font-semibold">{device.label}</p>
              <p className="text-sm text-muted-foreground">
                {device.state === 'removal_pending' && device.removalEffectiveAt
                  ? `Removal takes effect ${new Date(device.removalEffectiveAt).toLocaleString()}`
                  : `Added ${new Date(device.enrolledAt).toLocaleDateString()}`}
              </p>
            </div>
            {device.state === 'removal_pending'
              ? <Button variant="outline" disabled={busyId === device.deviceId} onClick={() => void act(device, true)}>Cancel removal</Button>
              : <Button variant="outline" disabled={busyId === device.deviceId} aria-label={`Remove ${device.label}`} onClick={() => void act(device, false)}>Remove</Button>}
          </li>
        ))}
      </ul>
      <p className="text-xs text-muted-foreground">A removed device keeps working for 72 hours. You will be notified, and you can cancel before then.</p>
    </div>
  )
}
