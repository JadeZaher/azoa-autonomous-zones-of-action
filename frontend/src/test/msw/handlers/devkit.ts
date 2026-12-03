import { http, HttpResponse, type HttpHandler } from 'msw'
import { apiUrl, azoaError, azoaOk } from '../api'
import { requireBearer } from './auth'

export interface DevKitPairingApiOptions {
  /** The one waiting pairing: its normalised code and what the tool called itself. */
  code: string
  clientName: string
  permissions?: string[]
  requestedFrom?: string | null
  /** Member lacks developer access: approve is refused with DEVELOPER_ACCESS_REQUIRED. */
  withoutDeveloperAccess?: boolean
  /** Days the minted key lives, as the server reports it. */
  keyLifetimeDays?: number
  /** Every lookup is refused as over the wrong-code ceiling. */
  lockedOut?: boolean
}

export interface DevKitPairingApi {
  handlers: HttpHandler[]
  /** Codes the server received on lookup, as the page sent them (in the POST body). */
  readonly lookups: string[]
  readonly decisions: Array<{ action: 'approve' | 'deny'; code: string }>
}

/** A fake of `DevKitController` lookup / approve / deny: matches the normalised code only, answers the real error codes. */
export function devKitPairingApi(options: DevKitPairingApiOptions): DevKitPairingApi {
  const lookups: string[] = []
  const decisions: DevKitPairingApi['decisions'] = []
  const notFound = () => HttpResponse.json(azoaError('No waiting sign-in matches that code.', 'DEVKIT_CODE_NOT_FOUND'), { status: 404 })
  const tooMany = () => HttpResponse.json(azoaError('Too many wrong codes. Try again in a few minutes.', 'DEVKIT_TOO_MANY_ATTEMPTS'), { status: 429 })

  const handlers = [
    // The page reads the member's access up front to gate Approve.
    http.get(apiUrl('/api/developer-access'), ({ request }) =>
      requireBearer(request) ?? HttpResponse.json(azoaOk({ canCreateKeys: !options.withoutDeveloperAccess, request: null }, 'OK'))),
    http.post(apiUrl('/api/devkit/pairings/lookup'), async ({ request }) => {
      const denied = requireBearer(request)
      if (denied) return denied
      const { code = '' } = (await request.json()) as { code?: string }
      lookups.push(code)
      if (options.lockedOut) return tooMany()
      if (code !== options.code) return notFound()
      return HttpResponse.json(azoaOk({
        clientName: options.clientName,
        permissions: options.permissions ?? ['Create, edit and publish workflows as you', 'Run workflows in test mode as you'],
        requestedFrom: options.requestedFrom ?? '203.0.113.x',
        expiresAt: '2026-12-02T12:10:00Z',
        keyLifetimeDays: options.keyLifetimeDays ?? 14,
      }))
    }),
    ...(['approve', 'deny'] as const).map(action =>
      http.post(apiUrl(`/api/devkit/pairings/${action}`), async ({ request }) => {
        const denied = requireBearer(request)
        if (denied) return denied
        const { code } = (await request.json()) as { code: string }
        if (action === 'approve' && options.withoutDeveloperAccess) {
          return HttpResponse.json(azoaError('Signing in a developer tool needs developer access.', 'DEVELOPER_ACCESS_REQUIRED'), { status: 403 })
        }
        if (code !== options.code) return notFound()
        decisions.push({ action, code })
        return HttpResponse.json(azoaOk({ clientName: options.clientName, outcome: action === 'approve' ? 'approved' : 'denied' }))
      })),
  ]
  return { handlers, lookups, decisions }
}
