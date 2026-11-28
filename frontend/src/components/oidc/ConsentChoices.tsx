'use client'

import { Checkbox } from '@/components/ui/checkbox'
import type { AuthorizeContext, AuthorizeRequestPublic } from './oidcApi'

/** What the site receives; the cross-site recognition checkbox exists only for non-first-party clients requesting `azoa`. */
export function ConsentChoices({ context, request, shareAzoaId, onShareChange, disabled }: {
  context: AuthorizeContext
  request: AuthorizeRequestPublic
  shareAzoaId: boolean
  onShareChange: (value: boolean) => void
  disabled: boolean
}) {
  return (
    <section aria-label="What this site receives" className="space-y-3 text-sm">
      <p>{request.clientName} will receive:</p>
      <ul className="list-disc space-y-1 pl-6">
        <li>A private ID that only this site sees. It cannot be matched with your IDs at other sites.</li>
        {context.emailOffered && context.emailProven && <li>Your email address, confirmed by AZOA.</li>}
        {context.azoaScopeOffered && request.firstParty && <li>Your AZOA ID, because this site is part of AZOA.</li>}
      </ul>
      {context.emailOffered && !context.emailProven && (
        <p className="text-muted-foreground">This site asked for your email. It is not shared because it is not confirmed yet.</p>
      )}
      {context.azoaScopeOffered && !request.firstParty && (
        <div className="flex items-start gap-3">
          <Checkbox id="share-azoa-id" checked={shareAzoaId} disabled={disabled} onCheckedChange={value => onShareChange(value === true)} />
          <label htmlFor="share-azoa-id" className="leading-5">Let this site recognise me across AZOA sites</label>
        </div>
      )}
    </section>
  )
}
