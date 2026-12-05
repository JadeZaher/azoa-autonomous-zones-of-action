'use client'

import { useCallback, useEffect, useState } from 'react'
import { Button } from '@/components/ui/button'
import { ErrorNotice } from './AuthShell'
import { oidcApi, type ConnectorView } from './oidcApi'

const SCOPE_LABEL: Record<string, string> = {
  'mcp:read': 'Read',
  'dapp:develop': 'Publish workflows',
  'action:execute': 'Run on the test network',
  offline_access: 'Stays connected',
}

/** AI tools connected over MCP; Disconnect ends their access at once. */
export function ConnectorList() {
  const [connectors, setConnectors] = useState<ConnectorView[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState<string | null>(null)

  const refresh = useCallback(async () => {
    const result = await oidcApi.listConnectors()
    if (result.ok) { setConnectors(result.value); setError(null) } else setError(result.message)
  }, [])

  useEffect(() => { void refresh() }, [refresh])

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
      {!connectors && !error && <p role="status">Loading…</p>}
      {connectors?.length === 0 && <p className="text-sm text-muted-foreground">No AI tool is connected.</p>}
      {connectors && connectors.length > 0 && (
        <ul aria-label="Connected AI tools">
          {connectors.map(connector => (
            <li key={connector.grantId} className="flex items-start justify-between gap-4 border-b border-border py-4">
              <div className="space-y-1">
                <p className="break-all font-mono text-sm font-semibold">{connector.clientHost}</p>
                <p className="text-sm text-muted-foreground">{connector.clientName} · {connector.scopes.map(scope => SCOPE_LABEL[scope] ?? scope).join(', ')}</p>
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
