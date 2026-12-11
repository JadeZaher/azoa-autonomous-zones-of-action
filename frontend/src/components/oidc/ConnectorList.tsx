'use client'

import { useCallback, useEffect, useState } from 'react'
import { scheduleEffect } from '@/lib/async-effect'
import { Button } from '@/components/ui/button'
import { ErrorNotice } from './AuthShell'
import { oidcApi, type ConnectorView, type PreauthorisationView } from './oidcApi'

const SCOPE_LABEL: Record<string, string> = {
  'mcp:read': 'Read',
  'dapp:develop': 'Publish workflows',
  'action:execute': 'Run on the test network',
  offline_access: 'Stays connected',
}

/** AI tools connected over MCP; Disconnect ends their access at once. */
export function ConnectorList() {
  const [connectors, setConnectors] = useState<ConnectorView[] | null>(null)
  const [preauthorised, setPreauthorised] = useState<PreauthorisationView[]>([])
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [unavailable, setUnavailable] = useState(false)

  // A failed list is a backend outage, not the member's doing: show a neutral state, never the raw error.
  const refresh = useCallback(async () => {
    const [result, standing] = await Promise.all([oidcApi.listConnectors(), oidcApi.listPreauthorisations()])
    if (standing.ok) setPreauthorised(standing.value)
    if (result.ok) { setConnectors(result.value); setUnavailable(false) } else setUnavailable(true)
  }, [])

  async function withdrawStep(preauthorisationId: string) {
    setBusy(preauthorisationId); setError(null)
    const result = await oidcApi.revokePreauthorisation(preauthorisationId)
    setBusy(null)
    if (result.ok) await refresh(); else setError(result.message)
  }

  useEffect(() => scheduleEffect(refresh), [refresh])

  async function withdraw(grantId: string, confirmationId: string) {
    setBusy(confirmationId); setError(null)
    const result = await oidcApi.revokeAlwaysAllowed(grantId, confirmationId)
    setBusy(null)
    if (result.ok) await refresh(); else setError(result.message)
  }

  async function disconnect(grantId: string) {
    setBusy(grantId); setError(null)
    const result = await oidcApi.disconnect(grantId)
    setBusy(null)
    if (result.ok) await refresh(); else setError(result.message)
  }

  return (
    <section aria-labelledby="connected-tools" className="space-y-2">
      <h2 id="connected-tools" className="text-lg font-semibold">Connected AI tools</h2>
      <ErrorNotice message={error} />
      {unavailable && !connectors && <p className="text-sm text-muted-foreground">Unavailable right now.</p>}
      {!connectors && !unavailable && <p role="status">Loading…</p>}
      {connectors?.length === 0 && <p className="text-sm text-muted-foreground">No AI tool is connected.</p>}
      {connectors && connectors.length > 0 && (
        <ul aria-label="Connected AI tools">
          {connectors.map(connector => (
            <li key={connector.grantId} className="flex items-start justify-between gap-4 border-b border-border py-4">
              <div className="space-y-1">
                <p className="break-all font-mono text-sm font-semibold">{connector.clientHost}</p>
                <p className="text-sm text-muted-foreground">Calls itself “{connector.clientName}” · {connector.scopes.map(scope => SCOPE_LABEL[scope] ?? scope).join(', ')}</p>
                {(connector.publishedWorkflows ?? []).map(workflow => (
                  <p key={workflow.workflowId} className="text-sm">Published “{workflow.name}” ({workflow.status}) · <a className="underline underline-offset-4" href="/actions">manage or unpublish</a></p>
                ))}
                {(connector.alwaysAllowed ?? []).map(allowed => (
                  <p key={allowed.confirmationId} className="flex items-center gap-2 text-sm">
                    <span>Always allowed: “{allowed.workflowName}” ({allowed.versionHash.slice(0, 8)}) until {new Date(allowed.expiresAt).toLocaleDateString()}</span>
                    <Button variant="link" className="h-auto p-0" disabled={busy === allowed.confirmationId}
                      onClick={() => void withdraw(connector.grantId, allowed.confirmationId)}>Withdraw</Button>
                  </p>
                ))}
                {preauthorised.filter(item => item.grantId === connector.grantId).map(item => (
                  <p key={item.id} className="flex items-center gap-2 text-sm">
                    <span>Without asking: “{item.title}” in “{item.workflowName}” ({item.versionHash.slice(0, 8)}), exactly as you approved it, until {new Date(item.expiresAt).toLocaleDateString()}</span>
                    <Button variant="link" className="h-auto p-0" disabled={busy === item.id}
                      aria-label={`Withdraw ${item.title} for ${item.workflowName}`} onClick={() => void withdrawStep(item.id)}>Withdraw</Button>
                  </p>
                ))}
              </div>
              <Button variant="outline" disabled={busy === connector.grantId} onClick={() => void disconnect(connector.grantId)}
                aria-label={`Disconnect ${connector.clientHost}`}>
                {busy === connector.grantId ? 'Disconnecting…' : 'Disconnect'}
              </Button>
            </li>
          ))}
        </ul>
      )}
    </section>
  )
}
