'use client'

import type { AuthorizeContext, AuthorizeRequestPublic } from './oidcApi'

/** Who is asking: the host the tool's metadata came from leads; the name is the tool's own claim. */
export function ConnectorHeader({ request }: { request: AuthorizeRequestPublic }) {
  return (
    <section aria-label="Requesting tool" className="space-y-1 border-y border-border py-3">
      <p className="break-all font-mono text-lg font-semibold">{request.clientDomain}</p>
      <p className="text-sm text-muted-foreground">Calls itself “{request.clientName}”</p>
    </section>
  )
}

/** The permissions an AI tool asks for, one plain sentence each; running workflows is opt-in and unticked. */
export function ConnectorScopes({ request, context, grantExecute, onExecuteChange, disabled }: {
  request: AuthorizeRequestPublic
  context: AuthorizeContext
  grantExecute: boolean
  onExecuteChange: (value: boolean) => void
  disabled: boolean
}) {
  const offers = context.connectorScopes ?? []
  const included = offers.filter(offer => !offer.optional && offer.available)
  const optional = offers.filter(offer => offer.optional)
  const unavailable = offers.filter(offer => !offer.optional && !offer.available)

  return (
    <section aria-label="What this tool can do" className="space-y-3 text-sm">
      <p>It will act as you on {request.connector?.resourceName ?? 'AZOA'} and can:</p>
      <ul className="list-disc space-y-1 pl-6">
        {included.map(offer => <li key={offer.scope}>{offer.description}</li>)}
      </ul>
      {optional.map(offer => (
        <div key={offer.scope} className="flex items-start gap-3">
          {/* A native input: the design-system checkbox adds a second, aria-hidden input beside the accessible one. */}
          <input type="checkbox" id={`scope-${offer.scope}`} className="mt-0.5 size-4 shrink-0 accent-primary" checked={grantExecute && offer.available}
            disabled={disabled || !offer.available} onChange={event => onExecuteChange(event.target.checked)} />
          <label htmlFor={`scope-${offer.scope}`} className="leading-5">
            {offer.description}
            {!offer.available && offer.unavailableReason && <span className="block text-muted-foreground">{offer.unavailableReason}</span>}
          </label>
        </div>
      ))}
      {unavailable.map(offer => (
        <p key={offer.scope} className="text-muted-foreground">Not included: {offer.description} {offer.unavailableReason}</p>
      ))}
      <p className="text-muted-foreground">You can disconnect it at any time from your account page.</p>
    </section>
  )
}
