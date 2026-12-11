'use client'

import { useCallback, useEffect, useRef, useState } from 'react'
import { Bell, BellOff, CheckCircle2, Mail, Send, Trash2 } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/components/ui/card'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Label } from '@/components/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select'
import { Separator } from '@/components/ui/separator'
import { Switch } from '@/components/ui/switch'
import { scheduleEffect } from '@/lib/async-effect'
import {
  deletePushSubscription,
  fetchNotificationChannels,
  registerPushSubscription,
  sendTestPushNotification,
  unsubscribePushSubscription,
  updateNotificationPreferences,
  type NotificationChannelsState,
  type PushSubscriptionSummaryDto,
} from '@/lib/notification-channels'
import {
  getExistingPushSubscription,
  isWebPushSupported,
  registerPushServiceWorker,
  urlBase64ToUint8Array,
} from '@/lib/web-push'

const HOURS_UTC = Array.from({ length: 24 }, (_, hour) => ({
  value: String(hour),
  label: `${String(hour).padStart(2, '0')}:00 UTC`,
}))

function toBase64Url(buffer: ArrayBuffer | null): string {
  if (!buffer) return ''
  const bytes = new Uint8Array(buffer)
  let binary = ''
  for (let i = 0; i < bytes.length; i += 1) {
    binary += String.fromCharCode(bytes[i])
  }
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '')
}

export function NotificationChannelsPanel({ userId }: { userId: string }) {
  return <NotificationChannelsEditor key={userId} />
}

function NotificationChannelsEditor() {
  const mounted = useRef(true)
  const [state, setState] = useState<NotificationChannelsState | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)
  const [browserSubscribed, setBrowserSubscribed] = useState(false)
  const [browserPermission, setBrowserPermission] = useState<NotificationPermission | 'unsupported'>('default')
  const [quietEnabled, setQuietEnabled] = useState(false)
  const [quietStart, setQuietStart] = useState('22')
  const [quietEnd, setQuietEnd] = useState('7')
  const [confirmDelete, setConfirmDelete] = useState<PushSubscriptionSummaryDto | null>(null)

  const syncBrowserState = useCallback(async () => {
    if (!isWebPushSupported()) {
      if (mounted.current) {
        setBrowserPermission('unsupported')
        setBrowserSubscribed(false)
      }
      return
    }
    try {
      const existing = await getExistingPushSubscription()
      if (mounted.current) {
        setBrowserPermission(window.Notification.permission)
        setBrowserSubscribed(Boolean(existing))
      }
    } catch {
      if (mounted.current) {
        setBrowserPermission(window.Notification.permission)
        setBrowserSubscribed(false)
      }
    }
  }, [])

  const load = useCallback(async () => {
    setError(null)
    try {
      const next = await fetchNotificationChannels()
      if (!mounted.current) return
      setState(next)
      const hasQuiet = next.preferences.quietHoursStartUtc !== null && next.preferences.quietHoursEndUtc !== null
      setQuietEnabled(hasQuiet)
      if (hasQuiet) {
        setQuietStart(String(next.preferences.quietHoursStartUtc))
        setQuietEnd(String(next.preferences.quietHoursEndUtc))
      }
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not load notification channels.')
      }
    } finally {
      if (mounted.current) setLoading(false)
    }
    await syncBrowserState()
  }, [syncBrowserState])

  useEffect(() => {
    mounted.current = true
    const cancel = scheduleEffect(load)
    return () => {
      cancel()
      mounted.current = false
    }
  }, [load])

  const handleTogglePref = async (
    field: 'emailEnabled' | 'webPushEnabled' | 'securityAlertsEmail' | 'workflowUpdatesPush',
    checked: boolean,
  ) => {
    if (!state) return
    setBusy(true)
    setError(null)
    setStatusMessage(null)
    try {
      const res = await updateNotificationPreferences({ [field]: checked })
      if (!mounted.current) return
      setState({ ...state, preferences: res.preferences })
      setStatusMessage('Notification preferences updated.')
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not update preference.')
      }
    } finally {
      if (mounted.current) setBusy(false)
    }
  }

  const handleSaveQuietHours = async () => {
    if (!state) return
    setError(null)
    setStatusMessage(null)
    if (quietEnabled && quietStart === quietEnd) {
      setError('Quiet hours start and end cannot be the same UTC hour.')
      return
    }
    setBusy(true)
    try {
      const res = await updateNotificationPreferences(
        quietEnabled
          ? { quietHoursStartUtc: Number(quietStart), quietHoursEndUtc: Number(quietEnd) }
          : { clearQuietHours: true },
      )
      if (!mounted.current) return
      setState({ ...state, preferences: res.preferences })
      setStatusMessage(quietEnabled ? 'Quiet hours saved.' : 'Quiet hours cleared.')
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not update quiet hours.')
      }
    } finally {
      if (mounted.current) setBusy(false)
    }
  }

  const handleEnableBrowserPush = async () => {
    setError(null)
    setStatusMessage(null)
    if (!isWebPushSupported()) {
      setError('This browser does not support Web Push notifications.')
      return
    }
    const vapidPublicKey =
      state?.vapidPublicKey ?? process.env.NEXT_PUBLIC_VAPID_PUBLIC_KEY?.trim() ?? null
    if (!vapidPublicKey) {
      setError('Web Push VAPID key is not configured on this node yet.')
      return
    }

    setBusy(true)
    try {
      const permission = await window.Notification.requestPermission()
      if (!mounted.current) return
      setBrowserPermission(permission)
      if (permission !== 'granted') {
        setError('Notification permission was not granted by this browser.')
        return
      }

      const registration = await registerPushServiceWorker()
      if (!registration) {
        setError('Could not register push service worker (/sw.js).')
        return
      }

      const subscription =
        (await registration.pushManager.getSubscription()) ??
        (await registration.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: urlBase64ToUint8Array(vapidPublicKey),
        }))

      const p256dh = toBase64Url(subscription.getKey('p256dh'))
      const auth = toBase64Url(subscription.getKey('auth'))
      if (!p256dh || !auth) {
        setError('Browser did not return Web Push encryption keys.')
        return
      }

      await registerPushSubscription({ endpoint: subscription.endpoint, p256dh, auth })
      if (!mounted.current) return
      setBrowserSubscribed(true)
      setStatusMessage('Browser Web Push enabled for this device.')
      await load()
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not enable Web Push.')
      }
    } finally {
      if (mounted.current) setBusy(false)
    }
  }

  const handleDisableThisBrowser = async () => {
    setBusy(true)
    setError(null)
    setStatusMessage(null)
    try {
      const existing = await getExistingPushSubscription()
      if (existing) {
        await unsubscribePushSubscription(existing.endpoint)
        await existing.unsubscribe()
      }
      if (!mounted.current) return
      setBrowserSubscribed(false)
      setStatusMessage('Push subscription removed from this browser.')
      await load()
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not unsubscribe this browser.')
      }
    } finally {
      if (mounted.current) setBusy(false)
    }
  }

  const handleSendTestPush = async () => {
    setBusy(true)
    setError(null)
    setStatusMessage(null)
    try {
      const res = await sendTestPushNotification()
      if (!mounted.current) return
      if (res.attempted === 0) {
        setStatusMessage('No registered push devices found yet. Enable Web Push on a device first.')
      } else {
        setStatusMessage(
          `Test push sent to ${res.sent} of ${res.attempted} device(s)${res.pruned > 0 ? ` (${res.pruned} expired pruned)` : ''}.`,
        )
      }
      await load()
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not send test push notification.')
      }
    } finally {
      if (mounted.current) setBusy(false)
    }
  }

  const handleDeleteDevice = async (subscriptionId: string) => {
    setBusy(true)
    setError(null)
    setStatusMessage(null)
    try {
      await deletePushSubscription(subscriptionId)
      if (!mounted.current) return
      setStatusMessage('Push device removed.')
      await load()
    } catch (err) {
      if (mounted.current) {
        setError(err instanceof Error ? err.message : 'Could not remove device.')
      }
    } finally {
      if (mounted.current) setBusy(false)
    }
  }

  const pushReady = Boolean(state?.webPushConfigured || process.env.NEXT_PUBLIC_VAPID_PUBLIC_KEY)

  return (
    <Card>
      <CardHeader className="pb-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div>
            <CardTitle className="flex items-center gap-2 text-sm">
              <Bell className="h-4 w-4" aria-hidden="true" />
              Notification channels
            </CardTitle>
            <CardDescription>Email and browser Web Push delivery preferences</CardDescription>
          </div>
          <div className="flex flex-wrap items-center gap-1.5">
            <Badge variant={state?.emailConfigured ? 'default' : 'secondary'} className="text-[10px]">
              <Mail className="mr-1 h-3 w-3" aria-hidden="true" />
              {state?.emailConfigured ? `Email: ${state.emailProvider}` : 'Email offline'}
            </Badge>
            <Badge variant={pushReady ? 'default' : 'secondary'} className="text-[10px]">
              {pushReady ? 'Push ready' : 'Push unconfigured'}
            </Badge>
          </div>
        </div>
      </CardHeader>

      <CardContent className="space-y-4 text-sm">
        {error && (
          <div role="alert" className="rounded-md border border-destructive/50 bg-destructive/10 px-3 py-2 text-xs text-destructive">
            {error}
          </div>
        )}

        {statusMessage && (
          <div role="status" className="flex items-center gap-2 rounded-md border border-border bg-muted/50 px-3 py-2 text-xs">
            <CheckCircle2 className="h-3.5 w-3.5 shrink-0 text-primary" aria-hidden="true" />
            <span>{statusMessage}</span>
          </div>
        )}

        {loading && !state ? (
          <p className="text-xs text-muted-foreground">Loading notification preferences…</p>
        ) : state ? (
          <>
            <div className="space-y-1">
              <div className="flex min-h-11 items-center justify-between gap-4 py-1">
                <div>
                  <Label htmlFor="azoa-pref-email" className="font-medium text-xs cursor-pointer">
                    Email notifications
                  </Label>
                  <div className="text-[11px] text-muted-foreground">Account handoffs, recovery, and platform notices</div>
                </div>
                <Switch
                  id="azoa-pref-email"
                  checked={state.preferences.emailEnabled}
                  disabled={busy}
                  onCheckedChange={(checked) => void handleTogglePref('emailEnabled', checked)}
                />
              </div>

              <div className="flex min-h-11 items-center justify-between gap-4 py-1">
                <div>
                  <Label htmlFor="azoa-pref-security-email" className="font-medium text-xs cursor-pointer">
                    Security alerts by email
                  </Label>
                  <div className="text-[11px] text-muted-foreground">Step-up device changes and signing notices</div>
                </div>
                <Switch
                  id="azoa-pref-security-email"
                  checked={state.preferences.securityAlertsEmail}
                  disabled={busy}
                  onCheckedChange={(checked) => void handleTogglePref('securityAlertsEmail', checked)}
                />
              </div>

              <div className="flex min-h-11 items-center justify-between gap-4 py-1">
                <div>
                  <Label htmlFor="azoa-pref-web-push" className="font-medium text-xs cursor-pointer">
                    Browser Web Push
                  </Label>
                  <div className="text-[11px] text-muted-foreground">Deliver instant security and workflow updates to subscribed browsers</div>
                </div>
                <Switch
                  id="azoa-pref-web-push"
                  checked={state.preferences.webPushEnabled}
                  disabled={busy}
                  onCheckedChange={(checked) => void handleTogglePref('webPushEnabled', checked)}
                />
              </div>

              <div className="flex min-h-11 items-center justify-between gap-4 py-1">
                <div>
                  <Label htmlFor="azoa-pref-workflow-push" className="font-medium text-xs cursor-pointer">
                    Workflow updates via Web Push
                  </Label>
                  <div className="text-[11px] text-muted-foreground">Approvals waiting and workflow completions outside quiet hours</div>
                </div>
                <Switch
                  id="azoa-pref-workflow-push"
                  checked={state.preferences.workflowUpdatesPush}
                  disabled={busy || !state.preferences.webPushEnabled}
                  onCheckedChange={(checked) => void handleTogglePref('workflowUpdatesPush', checked)}
                />
              </div>
            </div>

            <Separator />

            <div className="space-y-3">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div>
                  <p className="text-xs font-medium">This browser</p>
                  <p className="text-[11px] text-muted-foreground">
                    {browserPermission === 'unsupported'
                      ? 'Web Push is not supported in this browser.'
                      : browserPermission === 'denied'
                        ? 'Notifications are blocked in browser site settings.'
                        : browserSubscribed
                          ? 'Subscribed for push delivery.'
                          : 'Not subscribed on this browser yet.'}
                  </p>
                </div>
                <div className="flex flex-wrap gap-2">
                  {browserSubscribed ? (
                    <Button
                      type="button"
                      variant="outline"
                      size="sm"
                      className="min-h-11"
                      disabled={busy}
                      onClick={() => void handleDisableThisBrowser()}
                    >
                      <BellOff className="mr-1.5 h-3.5 w-3.5" aria-hidden="true" />
                      Unsubscribe browser
                    </Button>
                  ) : (
                    <Button
                      type="button"
                      size="sm"
                      className="min-h-11"
                      disabled={busy || !pushReady || browserPermission === 'unsupported' || browserPermission === 'denied'}
                      onClick={() => void handleEnableBrowserPush()}
                    >
                      <Bell className="mr-1.5 h-3.5 w-3.5" aria-hidden="true" />
                      Enable Web Push
                    </Button>
                  )}
                  <Button
                    type="button"
                    variant="outline"
                    size="sm"
                    className="min-h-11"
                    disabled={busy || !state.webPushConfigured || state.pushSubscriptions.length === 0}
                    onClick={() => void handleSendTestPush()}
                  >
                    <Send className="mr-1.5 h-3.5 w-3.5" aria-hidden="true" />
                    Send test push
                  </Button>
                </div>
              </div>
            </div>

            <Separator />

            <div className="space-y-3">
              <div className="flex min-h-11 items-center justify-between gap-4">
                <div>
                  <Label htmlFor="azoa-quiet-hours" className="text-xs font-medium cursor-pointer">
                    Quiet hours (UTC)
                  </Label>
                  <p className="text-[11px] text-muted-foreground">Suppresses workflow push alerts during your sleep window</p>
                </div>
                <Switch
                  id="azoa-quiet-hours"
                  checked={quietEnabled}
                  disabled={busy}
                  onCheckedChange={setQuietEnabled}
                />
              </div>

              {quietEnabled && (
                <div className="grid gap-3 sm:grid-cols-2">
                  <div className="space-y-1">
                    <Label htmlFor="azoa-quiet-start" className="text-xs">Start (UTC)</Label>
                    <Select value={quietStart} onValueChange={setQuietStart} disabled={busy}>
                      <SelectTrigger id="azoa-quiet-start" className="min-h-11">
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        {HOURS_UTC.map((h) => (
                          <SelectItem key={h.value} value={h.value}>
                            {h.label}
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                  </div>
                  <div className="space-y-1">
                    <Label htmlFor="azoa-quiet-end" className="text-xs">End (UTC)</Label>
                    <Select value={quietEnd} onValueChange={setQuietEnd} disabled={busy}>
                      <SelectTrigger id="azoa-quiet-end" className="min-h-11">
                        <SelectValue />
                      </SelectTrigger>
                      <SelectContent>
                        {HOURS_UTC.map((h) => (
                          <SelectItem key={h.value} value={h.value}>
                            {h.label}
                          </SelectItem>
                        ))}
                      </SelectContent>
                    </Select>
                  </div>
                </div>
              )}

              <Button
                type="button"
                variant="secondary"
                size="sm"
                className="min-h-11"
                disabled={busy}
                onClick={() => void handleSaveQuietHours()}
              >
                Save quiet hours
              </Button>
            </div>

            <Separator />

            <div className="space-y-2">
              <p className="text-xs font-medium">Registered push devices ({state.pushSubscriptions.length})</p>
              {state.pushSubscriptions.length === 0 ? (
                <p className="text-xs text-muted-foreground">No browser push subscriptions saved yet.</p>
              ) : (
                <ul className="space-y-2">
                  {state.pushSubscriptions.map((sub) => (
                    <li
                      key={sub.id}
                      className="flex items-center justify-between gap-3 rounded-md border border-border px-3 py-2"
                    >
                      <div className="min-w-0 space-y-0.5">
                        <p className="truncate font-mono text-xs">{sub.endpointPreview}</p>
                        <p className="truncate text-[11px] text-muted-foreground">
                          {sub.userAgent ? sub.userAgent : sub.endpointHost}
                          {sub.lastSuccessAt
                            ? ` · last sent ${new Date(sub.lastSuccessAt).toLocaleString()}`
                            : ' · awaiting first delivery'}
                        </p>
                      </div>
                      <Button
                        type="button"
                        variant="ghost"
                        size="sm"
                        className="min-h-11 min-w-11 shrink-0 text-destructive"
                        aria-label={`Remove push device ${sub.endpointHost}`}
                        disabled={busy}
                        onClick={() => setConfirmDelete(sub)}
                      >
                        <Trash2 className="h-4 w-4" aria-hidden="true" />
                      </Button>
                    </li>
                  ))}
                </ul>
              )}
            </div>
          </>
        ) : null}
      </CardContent>

      <Dialog open={confirmDelete !== null} onOpenChange={(open) => { if (!open) setConfirmDelete(null) }}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>Remove push device?</DialogTitle>
            <DialogDescription>
              Stop sending Web Push notifications to {confirmDelete?.endpointPreview ?? 'this browser'}.
            </DialogDescription>
          </DialogHeader>
          <DialogFooter>
            <Button type="button" variant="outline" className="min-h-11" onClick={() => setConfirmDelete(null)}>
              Cancel
            </Button>
            <Button
              type="button"
              variant="destructive"
              className="min-h-11"
              onClick={() => {
                if (!confirmDelete) return
                const id = confirmDelete.id
                setConfirmDelete(null)
                void handleDeleteDevice(id)
              }}
            >
              Remove device
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </Card>
  )
}
