'use client'

import { azoa } from './azoa'

export interface NotificationPreferencesDto {
  emailEnabled: boolean
  webPushEnabled: boolean
  securityAlertsEmail: boolean
  workflowUpdatesPush: boolean
  quietHoursStartUtc: number | null
  quietHoursEndUtc: number | null
  updatedAt: string
}

export interface PushSubscriptionSummaryDto {
  id: string
  endpointHost: string
  endpointPreview: string
  userAgent: string | null
  createdAt: string
  lastSuccessAt: string | null
  failureCount: number
}

export interface NotificationChannelsState {
  emailConfigured: boolean
  emailProvider: string
  webPushConfigured: boolean
  vapidPublicKey: string | null
  preferences: NotificationPreferencesDto
  pushSubscriptions: PushSubscriptionSummaryDto[]
}

export interface UpdateNotificationPreferencesPayload {
  emailEnabled?: boolean
  webPushEnabled?: boolean
  securityAlertsEmail?: boolean
  workflowUpdatesPush?: boolean
  quietHoursStartUtc?: number | null
  quietHoursEndUtc?: number | null
  clearQuietHours?: boolean
}

export interface NotificationFanoutResult {
  attempted: number
  sent: number
  pruned: number
  skippedDisabledOrQuiet: boolean
}

function getBearerToken(): string | null {
  if (typeof window === 'undefined') return null
  return window.localStorage.getItem('azoa_token') ?? window.localStorage.getItem('token')
}

export async function azoaAuthorizedJson<T>(path: string, init: RequestInit = {}): Promise<T> {
  const token = getBearerToken()
  if (!token) {
    throw new Error('Sign in required before managing notification channels.')
  }
  const baseUrl = azoa.getApiUrl().replace(/\/+$/, '')
  const headers = new Headers(init.headers)
  headers.set('Accept', 'application/json')
  headers.set('Authorization', `Bearer ${token}`)
  if (init.body && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json')
  }

  const response = await fetch(`${baseUrl}${path}`, {
    ...init,
    headers,
  })
  const text = await response.text()
  let parsed: Record<string, unknown> | null = null
  if (text) {
    try {
      parsed = JSON.parse(text) as Record<string, unknown>
    } catch {
      parsed = null
    }
  }
  if (!response.ok) {
    const serverMessage =
      (parsed && typeof parsed.error === 'string' && parsed.error) ||
      (parsed && typeof parsed.message === 'string' && parsed.message) ||
      `Request failed (HTTP ${response.status})`
    throw new Error(serverMessage)
  }
  return (parsed ?? {}) as T
}

export function fetchNotificationChannels(): Promise<NotificationChannelsState> {
  return azoaAuthorizedJson<NotificationChannelsState>('/api/notification-channels')
}

export function updateNotificationPreferences(
  payload: UpdateNotificationPreferencesPayload,
): Promise<{ preferences: NotificationPreferencesDto }> {
  return azoaAuthorizedJson<{ preferences: NotificationPreferencesDto }>(
    '/api/notification-channels/preferences',
    {
      method: 'PATCH',
      body: JSON.stringify(payload),
    },
  )
}

export function registerPushSubscription(payload: {
  endpoint: string
  p256dh: string
  auth: string
}): Promise<{ subscription: PushSubscriptionSummaryDto }> {
  return azoaAuthorizedJson<{ subscription: PushSubscriptionSummaryDto }>(
    '/api/notification-channels/push-subscriptions',
    {
      method: 'POST',
      body: JSON.stringify(payload),
    },
  )
}

export function deletePushSubscription(subscriptionId: string): Promise<{ deleted: boolean; id: string }> {
  return azoaAuthorizedJson<{ deleted: boolean; id: string }>(
    `/api/notification-channels/push-subscriptions/${encodeURIComponent(subscriptionId)}`,
    { method: 'DELETE' },
  )
}

export function unsubscribePushSubscription(endpoint: string): Promise<{ deleted: boolean; id: string }> {
  return azoaAuthorizedJson<{ deleted: boolean; id: string }>(
    '/api/notification-channels/push-subscriptions/unsubscribe',
    {
      method: 'POST',
      body: JSON.stringify({ endpoint }),
    },
  )
}

export function sendTestPushNotification(): Promise<NotificationFanoutResult> {
  return azoaAuthorizedJson<NotificationFanoutResult>(
    '/api/notification-channels/push-subscriptions/test',
    { method: 'POST', body: JSON.stringify({}) },
  )
}
