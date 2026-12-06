import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import OidcConsentPage from '@/app/oidc/consent/page'
import AccountPage from '@/app/account/page'
import { apiUrl } from '../msw/api'
import { renderSliceWithAuth } from './render-slice'

// jsdom has no PointerEvent; the base-ui checkbox reads it on click. The browser project runs the real one.
if (!('PointerEvent' in globalThis)) Object.assign(globalThis, { PointerEvent: MouseEvent })

// One router object for the whole run, as Next gives: the pages list it in effect dependencies.
const router = vi.hoisted(() => ({ replace: () => {}, push: () => {}, refresh: () => {}, back: () => {}, prefetch: () => {} }))
vi.mock('next/navigation', () => ({
  useRouter: () => router,
  usePathname: () => '/oidc/consent',
  useSearchParams: () => new URLSearchParams(),
}))

/** Shapes from Models/Oidc/OidcDtos.cs (PublicAuthorizeRequest + ConnectorRequestView, AuthorizeContextResponse + McpScopeOffer). */
function connectorAuthorizeApi(options: { executeAvailable: boolean }) {
  const completed: unknown[] = []
  const handlers = [
    http.get(apiUrl('/connect/authorize/r1'), () => HttpResponse.json({
      clientName: 'Example Agent', clientDomain: 'agent.example.test', firstParty: false, prompt: [], canCreateAccount: false,
      connector: { resource: 'https://api.azoa.test/mcp', resourceName: 'AZOA MCP' },
    })),
    http.get(apiUrl('/connect/authorize/r1/context'), () => HttpResponse.json({
      membershipExists: true, consentRequired: true, azoaScopeOffered: false, emailOffered: false, emailProven: false, tenantName: 'Example Agent',
      connectorScopes: [
        { scope: 'mcp:read', description: 'Read your AZOA profile and workflows, and the runs it starts.', optional: false, available: true, unavailableReason: null },
        { scope: 'dapp:develop', description: 'Create and publish workflows as you (needs developer access).', optional: false, available: false, unavailableReason: 'You do not have developer access.' },
        { scope: 'action:execute', description: 'Run workflows for you on this test node. Anything that changes your wallets, votes, loans or data, or that signs a payment, waits for you to approve it in AZOA.', optional: true,
          available: options.executeAvailable, unavailableReason: options.executeAvailable ? null : 'This node is not a test network.' },
      ],
    })),
    http.post(apiUrl('/connect/authorize/r1/complete'), async ({ request }) => {
      completed.push(await request.json())
      return HttpResponse.json({ redirectUri: 'about:blank' })
    }),
  ]
  return { handlers, completed }
}

describe('an AI tool asking to connect over MCP', () => {
  it('leads with the tool host, lists each permission in a sentence and leaves running unticked', async () => {
    window.history.replaceState({}, '', '/oidc/consent?request=r1')
    const api = connectorAuthorizeApi({ executeAvailable: true })
    const { user } = await renderSliceWithAuth(<OidcConsentPage />, { apis: [api] })

    expect(await screen.findByRole('heading', { name: 'Connect this tool to AZOA?' })).toBeInTheDocument()
    expect(screen.getByText('agent.example.test')).toBeInTheDocument()
    expect(await screen.findByText('Read your AZOA profile and workflows, and the runs it starts.')).toBeInTheDocument()
    expect(screen.getByText(/Not included: Create and publish workflows/)).toBeInTheDocument()
    const execute = screen.getByRole('checkbox', { name: /Run workflows for you/ })
    expect(execute).not.toBeChecked()

    await user.click(execute)
    await user.click(screen.getByRole('button', { name: 'Connect' }))
    await waitFor(() => expect(api.completed).toEqual([{ consent: true, shareAzoaId: null, grantExecute: true }]))
  })

  it('cannot grant running when the node is not a test network', async () => {
    window.history.replaceState({}, '', '/oidc/consent?request=r1')
    const api = connectorAuthorizeApi({ executeAvailable: false })
    const { user } = await renderSliceWithAuth(<OidcConsentPage />, { apis: [api] })

    const execute = await screen.findByRole('checkbox', { name: /Run workflows for you/ })
    expect(execute).toBeDisabled()
    expect(screen.getByText('This node is not a test network.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Connect' }))
    await waitFor(() => expect(api.completed).toEqual([{ consent: true, shareAzoaId: null, grantExecute: false }]))
  })
})

describe('/account connected AI tools', () => {
  it('lists a connected tool by host and disconnects it', async () => {
    let connectors = [{
      grantId: 'g1', clientName: 'Claude', clientHost: 'claude.ai', scopes: ['mcp:read', 'offline_access'],
      connectedAt: '2026-12-01T00:00:00Z', lastUsedAt: null, expiresAt: '2026-12-31T00:00:00Z',
    }]
    const deleted: string[] = []
    const api = {
      handlers: [
        http.get(apiUrl('/connect/account/memberships'), () => HttpResponse.json([])),
        http.get(apiUrl('/connect/account/connectors'), () => HttpResponse.json(connectors)),
        http.get(apiUrl('/api/approvals/preauthorisations'), () => HttpResponse.json([])),
        http.delete(apiUrl('/connect/account/connectors/:grantId'), ({ params }) => {
          deleted.push(String(params.grantId))
          connectors = []
          return new HttpResponse(null, { status: 204 })
        }),
      ],
    }
    const { user } = await renderSliceWithAuth(<AccountPage />, { apis: [api] })

    expect(await screen.findByText('claude.ai')).toBeInTheDocument()
    expect(screen.getByText('Calls itself “Claude” · Read, Stays connected')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Disconnect claude.ai' }))

    expect(await screen.findByText('No AI tool is connected.')).toBeInTheDocument()
    expect(deleted).toEqual(['g1'])
  })
})

describe('a relying-party sign-in after the connect/* read fix', () => {
  it('reads the bare request and context and sends the member consent', async () => {
    window.history.replaceState({}, '', '/oidc/consent?request=rp1')
    const completed: unknown[] = []
    const api = { handlers: [
      http.get(apiUrl('/connect/authorize/rp1'), () => HttpResponse.json({
        clientName: 'Example Shop', clientDomain: 'shop.example.test', firstParty: false, prompt: [], canCreateAccount: false })),
      http.get(apiUrl('/connect/authorize/rp1/context'), () => HttpResponse.json({
        membershipExists: false, consentRequired: true, azoaScopeOffered: false, emailOffered: false, emailProven: false, tenantName: 'Example Shop' })),
      http.post(apiUrl('/connect/authorize/rp1/complete'), async ({ request }) => {
        completed.push(await request.json())
        return HttpResponse.json({ redirectUri: 'about:blank' })
      }),
    ] }
    const { user } = await renderSliceWithAuth(<OidcConsentPage />, { apis: [api] })

    expect(await screen.findByRole('heading', { name: 'Continue to this site?' })).toBeInTheDocument()
    expect(await screen.findByText('Example Shop')).toBeInTheDocument()
    await user.click(await screen.findByRole('button', { name: 'Continue' }))
    await waitFor(() => expect(completed).toEqual([{ consent: true, shareAzoaId: false, grantExecute: false }]))
  })
})
