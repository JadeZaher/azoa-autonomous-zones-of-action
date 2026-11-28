import type { AuthorizeRequestPublic } from './oidcApi'

/** Names the site asking for sign-in: verified name and domain only. */
export function ClientHeader({ request, firstTime }: { request: AuthorizeRequestPublic; firstTime?: boolean }) {
  return (
    <section aria-label="Requesting site" className="space-y-1 border-y border-border py-3">
      <p className="text-base font-semibold">{request.clientName}</p>
      <p className="font-mono text-xs text-muted-foreground">{request.clientDomain}</p>
      {firstTime && <p className="text-sm">This is your first time with this site.</p>}
    </section>
  )
}

export const ACCOUNT_STATEMENT =
  'This is your AZOA account. AZOA runs it and can freeze it for legal reasons; you will be told when that happens. Sites can only end their own membership.'
