import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { NotificationChannelsPanel } from './notification-channels-panel'

if (!('PointerEvent' in globalThis)) {
  ;(globalThis as Record<string, unknown>).PointerEvent = MouseEvent
}

vi.mock('@/lib/azoa', () => ({
  azoa: {
    getApiUrl: () => 'https://api.example.test',
  },
}))

describe('NotificationChannelsPanel', () => {
  const originalFetch = globalThis.fetch

  afterEach(() => {
    cleanup()
    window.localStorage.clear()
    globalThis.fetch = originalFetch
  })

  it('loads channel preferences, toggles email opt-in, saves quiet hours, and removes a push device via dialog confirmation', async () => {
    window.localStorage.setItem('azoa_token', 'test-jwt-token')

    let currentState = {
      emailConfigured: true,
      emailProvider: 'resend',
      webPushConfigured: true,
      vapidPublicKey: 'BFakePublicKeyValueForComponentTesting123456789012345678901234567890123456789012345',
      preferences: {
        emailEnabled: true,
        webPushEnabled: true,
        securityAlertsEmail: true,
        workflowUpdatesPush: true,
        quietHoursStartUtc: null as number | null,
        quietHoursEndUtc: null as number | null,
        updatedAt: '2026-12-11T15:00:00Z',
      },
      pushSubscriptions: [
        {
          id: 'sub-1',
          endpointHost: 'fcm.googleapis.com',
          endpointPreview: 'https://fcm.googleapis.com/…abc123',
          userAgent: 'Chrome/132',
          createdAt: '2026-12-11T14:00:00Z',
          lastSuccessAt: null,
          failureCount: 0,
        },
      ],
    }

    globalThis.fetch = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      const method = (init?.method ?? 'GET').toUpperCase()

      if (url === 'https://api.example.test/api/notification-channels' && method === 'GET') {
        return new Response(JSON.stringify(currentState), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }

      if (url === 'https://api.example.test/api/notification-channels/preferences' && method === 'PATCH') {
        const patch = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
        currentState = {
          ...currentState,
          preferences: {
            ...currentState.preferences,
            ...patch,
          },
        }
        return new Response(JSON.stringify({ preferences: currentState.preferences }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }

      if (url === 'https://api.example.test/api/notification-channels/push-subscriptions/sub-1' && method === 'DELETE') {
        currentState = {
          ...currentState,
          pushSubscriptions: [],
        }
        return new Response(JSON.stringify({ deleted: true, id: 'sub-1' }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        })
      }

      return new Response(JSON.stringify({ error: 'Not found' }), { status: 404 })
    }) as typeof fetch

    render(<NotificationChannelsPanel userId="user-1" />)

    await screen.findByText('https://fcm.googleapis.com/…abc123')
    expect(screen.getByText('Email: resend')).toBeInTheDocument()

    const emailSwitch = screen.getByRole('switch', { name: 'Email notifications' })
    await userEvent.click(emailSwitch)
    await screen.findByText('Notification preferences updated.')

    const quietSwitch = screen.getByRole('switch', { name: 'Quiet hours (UTC)' })
    await userEvent.click(quietSwitch)
    await userEvent.click(screen.getByRole('button', { name: 'Save quiet hours' }))
    await screen.findByText('Quiet hours saved.')
    expect(currentState.preferences.quietHoursStartUtc).toBe(22)
    expect(currentState.preferences.quietHoursEndUtc).toBe(7)

    await userEvent.click(screen.getByRole('button', { name: 'Remove push device fcm.googleapis.com' }))
    await screen.findByText('Remove push device?')
    await userEvent.click(screen.getByRole('button', { name: 'Remove device' }))

    await waitFor(() => {
      expect(screen.queryByText('https://fcm.googleapis.com/…abc123')).toBeNull()
    })
  })
})
