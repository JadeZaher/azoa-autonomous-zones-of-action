import { http, HttpResponse, type HttpHandler } from 'msw'
import { apiUrl, azoaOk } from '../api'

/** `NetworkController` GET `/api/network`: the posture the banner reads; `'unavailable'` models a node that does not answer. */
export interface NetworkApi {
  handlers: HttpHandler[]
}

export type NetworkAnswer = { blockchainMode?: string; defaultNetwork: string } | 'unavailable'

export function networkApi(answer: NetworkAnswer): NetworkApi {
  return {
    handlers: [
      http.get(apiUrl('/api/network'), () =>
        answer === 'unavailable'
          ? new HttpResponse(null, { status: 503 })
          : HttpResponse.json(azoaOk({ ...answer, networks: {} }, 'Network configuration.'))),
    ],
  }
}

/** What `POST /api/user/register` answers; each shape is one the live node produced. */
export type RegistrationAnswer =
  | { kind: 'created' }
  | { kind: 'closed' }
  | { kind: 'duplicate' }
  | { kind: 'validation'; errors: Record<string, string[]> }
  | { kind: 'server-error' }
  | { kind: 'unreachable' }

export interface RegistrationApi {
  handlers: HttpHandler[]
  /** Bodies the node received, in order. */
  readonly registered: ReadonlyArray<{ username: string; email: string }>
  readonly userId: string
}

const NEW_MEMBER_ID = 'b2222222-2222-4222-8222-222222222222'

/**
 * `UserController` POST `/api/user/register` then `/api/user/login` (the SDK registers, then signs in) and the
 * profile/wallet reads the provider makes afterwards.
 */
export function registrationApi(answer: RegistrationAnswer): RegistrationApi {
  const registered: Array<{ username: string; email: string }> = []
  const token = unsignedToken(NEW_MEMBER_ID)
  const handlers = [
    // The register page asks the node's mode first; the 403 answers below still cover a node that changes its mind mid-form.
    http.get(apiUrl('/api/registration/policy'), () => HttpResponse.json({ mode: 'Open' })),
    http.post(apiUrl('/api/user/register'), async ({ request }) => {
      const body = (await request.json()) as { username: string; email: string }
      registered.push({ username: body.username, email: body.email })
      switch (answer.kind) {
        case 'created':
          return HttpResponse.json(azoaOk({ id: NEW_MEMBER_ID, username: body.username, email: body.email, isActive: true }))
        case 'closed':
          return HttpResponse.json(
            { isError: true, message: 'Public self-registration is disabled on this node. Accounts are provisioned by the operator.', result: null, code: 'SELF_REGISTRATION_DISABLED' },
            { status: 403 },
          )
        case 'duplicate':
          return HttpResponse.json(
            { isError: true, message: 'This account could not be created. The email or username may already be in use.', result: null, code: null },
            { status: 400 },
          )
        case 'validation':
          return HttpResponse.json({ title: 'One or more validation errors occurred.', status: 400, errors: answer.errors }, { status: 400 })
        case 'server-error':
          return new HttpResponse(null, { status: 500 })
        case 'unreachable':
          return HttpResponse.error()
      }
    }),
    http.post(apiUrl('/api/user/login'), () => HttpResponse.json(azoaOk(token))),
    http.get(apiUrl('/api/user/:id'), () =>
      HttpResponse.json(azoaOk({ id: NEW_MEMBER_ID, username: 'new-member', email: 'new-member@example.invalid', isActive: true }))),
    http.get(apiUrl('/api/apikey'), () => HttpResponse.json(azoaOk([]))),
    http.get(apiUrl('/api/wallet'), () => HttpResponse.json(azoaOk([]))),
    // `OAuthController` provider discovery: a node with no provider credentials answers an empty list.
    http.get(apiUrl('/auth/oauth/providers'), () => HttpResponse.json(azoaOk([]))),
  ]
  return { handlers, registered, userId: NEW_MEMBER_ID }
}

/** JWT-shaped (header.payload.signature) so the SDK can read `sub`; never verified by a fake API. */
function unsignedToken(userId: string): string {
  const encode = (value: object) =>
    btoa(JSON.stringify(value)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_')
  return `${encode({ alg: 'none', typ: 'JWT' })}.${encode({ sub: userId, token_use: 'login' })}.slice`
}
