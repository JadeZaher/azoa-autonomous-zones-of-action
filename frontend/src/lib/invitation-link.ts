import { readInitialApiUrl } from './runtime-config'

/** Authenticator deep link; the app reads the token and the node to enrol against. */
export function authenticatorInviteLink(token: string): string {
  const node = readInitialApiUrl().replace(/\/$/, '')
  return `azoa-auth://invite?token=${encodeURIComponent(token)}&node=${encodeURIComponent(node)}`
}
