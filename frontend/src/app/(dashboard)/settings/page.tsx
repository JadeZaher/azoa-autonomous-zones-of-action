'use client'

import { useState, useEffect } from 'react'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/components/ui/card'
import { Input } from '@/components/ui/input'
import { Button } from '@/components/ui/button'
import { Badge } from '@/components/ui/badge'
import { Separator } from '@/components/ui/separator'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { useAzoa } from '@/lib/azoa-context'
import { azoa } from '@/lib/azoa'
import { WebhookRegistrationPanel } from '@/components/webhooks/webhook-registration'
import { WebhookEventsPanel } from '@/components/webhooks/webhook-events'
import { ConsentGrantsPanel } from '@/components/consent/consent-grants'
import { NotificationChannelsPanel } from '@/components/settings/notification-channels-panel'
import { JsonViewer } from '@/components/shared/json-viewer'
import { scheduleEffect } from '@/lib/async-effect'
import { AZOA_WEBMCP_TOOL_NAMES, isWebMcpSupported } from '@/lib/webmcp'
import { useWebMcpEnabled } from '@/lib/webmcp-preference'
import { Label } from '@/components/ui/label'
import { Switch } from '@/components/ui/switch'

const PROVIDER_KEY = 'azoa_provider_name'

function maskToken(token: string | null): string {
  if (!token) return '—'
  if (token.length <= 16) return token
  return `${token.slice(0, 8)}…${token.slice(-8)}`
}

export default function SettingsPage() {
  const { userId, isAuthenticated, user, logout } = useAzoaAuth()
  const { logoutEverywhere } = useAzoa()
  const [logoutEverywhereError, setLogoutEverywhereError] = useState<string | null>(null)
  const [token, setToken] = useState<string | null>(null)
  const [providerName, setProviderName] = useState('')
  const [saved, setSaved] = useState(false)
  const [webMcpSupported, setWebMcpSupported] = useState(false)
  const [webMcpEnabled, setWebMcpEnabled] = useWebMcpEnabled(userId)
  const webMcpActive = webMcpSupported && webMcpEnabled
  const [mcpCopied, setMcpCopied] = useState<string | null>(null)
  const [mcpCopyError, setMcpCopyError] = useState<string | null>(null)

  useEffect(() => {
    return scheduleEffect(() => {
      setWebMcpSupported(isWebMcpSupported())
      if (typeof window !== 'undefined') {
        setToken(localStorage.getItem('azoa_token') ?? localStorage.getItem('token'))
        setProviderName(localStorage.getItem(PROVIDER_KEY) ?? '')
      }
    })
  }, [])

  const handleSaveProvider = () => {
    if (typeof window !== 'undefined') localStorage.setItem(PROVIDER_KEY, providerName)
    setSaved(true)
    setTimeout(() => setSaved(false), 2000)
  }

  const handleClearSession = async () => { await azoa.auth.logout(); await logout() }

  const handleLogoutEverywhere = async () => {
    setLogoutEverywhereError(null)
    const result = await logoutEverywhere()
    if (!result.success) setLogoutEverywhereError(result.error ?? 'Failed to log out of all devices')
  }

  const handleCopyMcpUrl = async (url: string) => {
    setMcpCopyError(null)
    setMcpCopied(null)
    if (!navigator.clipboard?.writeText) {
      setMcpCopyError('Clipboard unavailable; select and copy the MCP URL manually.')
      return
    }
    try {
      await navigator.clipboard.writeText(url)
      setMcpCopied('MCP URL copied')
    } catch {
      setMcpCopyError('Browser denied clipboard access; copy the URL manually.')
    }
  }

  const chainNames = azoa.wallet.chains
  const sessionState = { userId, isAuthenticated, user, tokenMasked: maskToken(token) }
  const apiBaseUrl = azoa.getApiUrl()
  const userRole = user && 'dappRole' in user ? (user as { dappRole?: unknown }).dappRole : undefined
  const showOperatorDebug =
    process.env.NEXT_PUBLIC_AZOA_OPERATOR_CONSOLE === 'true' || userRole === 'dapp:manager'
  const rpcUrls: Record<string, string> = {
    algorand: process.env.NEXT_PUBLIC_ALGO_RPC ?? 'https://testnet-api.algonode.cloud',
    solana: process.env.NEXT_PUBLIC_SOL_RPC ?? 'https://api.devnet.solana.com',
  }

  return (
    <div className="space-y-6">
      <div>
        <h1 className="text-lg font-semibold tracking-tight">Settings</h1>
        <p className="text-sm text-muted-foreground">
          {showOperatorDebug ? 'Session, SDK config, and debug tools' : 'Session status and active authorizations'}
        </p>
      </div>

      <Card>
        <CardHeader className="pb-3"><CardTitle className="text-sm">Session</CardTitle></CardHeader>
        <CardContent className="space-y-2 text-sm">
          <div className="flex justify-between"><span className="text-muted-foreground">Auth</span><Badge variant={isAuthenticated ? 'default' : 'secondary'} className="text-[10px]">{isAuthenticated ? 'Active' : 'None'}</Badge></div>
          <Separator />
          <div className="flex justify-between"><span className="text-muted-foreground">User ID</span><span className="font-mono text-xs">{userId ?? '—'}</span></div>
          <Separator />
          <div className="flex justify-between items-center"><span className="text-muted-foreground">Token</span><span className="font-mono text-[11px] max-w-[55%] break-all text-right">{maskToken(token)}</span></div>
        </CardContent>
      </Card>

      {isAuthenticated && userId && <NotificationChannelsPanel userId={userId} />}
      {isAuthenticated && userId && <WebhookRegistrationPanel userId={userId} />}
      {isAuthenticated && userId && <ConsentGrantsPanel userId={userId} />}
      {isAuthenticated && userId && <WebhookEventsPanel userId={userId} />}
      {isAuthenticated && userId && <WebhookEventsPanel userId={userId} family="consent" />}

      {isAuthenticated && (
        <Card>
          <CardHeader className="pb-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div>
                <CardTitle className="text-sm">AI Agents (MCP &amp; Browser WebMCP)</CardTitle>
                <CardDescription>Connect external MCP clients via OAuth or inspect live sessions in compatible browsers</CardDescription>
              </div>
              <Badge variant={webMcpActive ? 'default' : 'secondary'} className="text-[10px]">
                {webMcpActive ? 'WebMCP active' : webMcpSupported ? 'WebMCP off' : 'WebMCP unavailable'}
              </Badge>
            </div>
          </CardHeader>
          <CardContent className="space-y-3 text-sm">
            <div className="space-y-1.5">
              <p className="text-xs font-medium">Streamable HTTP MCP endpoint</p>
              <div className="flex items-center gap-2">
                <code className="flex-1 rounded-md border border-border bg-muted/50 px-3 py-2 font-mono text-xs break-all">
                  {`${apiBaseUrl.replace(/\/+$/, '')}/mcp`}
                </code>
                <Button
                  type="button"
                  variant="outline"
                  size="sm"
                  className="min-h-11"
                  onClick={() => void handleCopyMcpUrl(`${apiBaseUrl.replace(/\/+$/, '')}/mcp`)}
                >
                  Copy
                </Button>
              </div>
              {mcpCopied && <p role="status" className="text-xs text-muted-foreground">{mcpCopied}</p>}
              {mcpCopyError && <p role="alert" className="text-xs text-destructive">{mcpCopyError}</p>}
            </div>
            <Separator />
            <div className="flex min-h-11 items-center justify-between gap-4">
              <Label htmlFor="azoa-webmcp-enabled" className="cursor-pointer text-xs font-medium">Enable Browser WebMCP tools</Label>
              <Switch id="azoa-webmcp-enabled" checked={webMcpEnabled} disabled={!webMcpSupported} onCheckedChange={setWebMcpEnabled} />
            </div>
            <div className="space-y-1.5">
              <p className="text-xs font-medium">Read-only Browser WebMCP tools</p>
              <ul className="flex flex-wrap gap-2">
                {AZOA_WEBMCP_TOOL_NAMES.map((toolName) => (
                  <li key={toolName}>
                    <code className="inline-block rounded border border-border bg-muted/50 px-2 py-1 text-xs">
                      {toolName}
                    </code>
                  </li>
                ))}
              </ul>
            </div>
          </CardContent>
        </Card>
      )}

      {showOperatorDebug && (
        <>
          <Card>
            <CardHeader className="pb-3"><CardTitle className="text-sm">SDK Configuration</CardTitle><CardDescription>Registered chains and API endpoint</CardDescription></CardHeader>
            <CardContent className="space-y-2 text-sm">
              <div className="flex justify-between"><span className="text-muted-foreground">API URL</span><span className="font-mono text-xs">{apiBaseUrl}</span></div>
              <Separator />
              <div className="flex justify-between items-center"><span className="text-muted-foreground">Chains</span>
                <div className="flex gap-1">{chainNames.length > 0 ? chainNames.map(c => <Badge key={c} variant="outline" className="text-[10px] capitalize">{c}</Badge>) : <span className="text-xs text-muted-foreground">none</span>}</div>
              </div>
            </CardContent>
          </Card>

          <Card>
            <CardHeader className="pb-3"><CardTitle className="text-sm">Network</CardTitle><CardDescription>RPC endpoints</CardDescription></CardHeader>
            <CardContent className="space-y-2 text-sm">
              {Object.entries(rpcUrls).map(([chain, url], i) => (
                <div key={chain}>{i > 0 && <Separator className="my-2" />}
                  <div className="flex justify-between gap-4"><span className="text-muted-foreground capitalize">{chain}</span><span className="font-mono text-xs max-w-[65%] text-right break-all">{url}</span></div>
                </div>
              ))}
            </CardContent>
          </Card>

          <Card>
            <CardHeader className="pb-3"><CardTitle className="text-sm">Provider Override</CardTitle><CardDescription>Set a provider name for AZOA requests. Informational only.</CardDescription></CardHeader>
            <CardContent className="space-y-3">
              <div className="flex gap-2">
                <Input value={providerName} onChange={e => setProviderName(e.target.value)} placeholder="e.g. MongoAZOA" className="max-w-xs" />
                <Button onClick={handleSaveProvider} variant="secondary" size="sm">{saved ? 'Saved' : 'Save'}</Button>
              </div>
            </CardContent>
          </Card>
        </>
      )}

      <Separator />

      <Card className="border-destructive/30">
        <CardHeader className="pb-3"><CardTitle className="text-sm text-destructive">Danger</CardTitle></CardHeader>
        <CardContent className="space-y-3">
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="destructive" size="sm" onClick={handleClearSession}>Clear session</Button>
            <Button variant="destructive" size="sm" onClick={handleLogoutEverywhere}>Log out of all devices</Button>
          </div>
          <p className="text-xs text-muted-foreground">
            &quot;Log out of all devices&quot; invalidates every active session token for this account, everywhere it&apos;s signed in.
          </p>
          {logoutEverywhereError && <p className="text-sm text-destructive">{logoutEverywhereError}</p>}
        </CardContent>
      </Card>

      {showOperatorDebug && (
        <Card>
          <CardHeader className="pb-3"><CardTitle className="text-sm">Raw Session</CardTitle></CardHeader>
          <CardContent><div className="rounded-md bg-muted/50 p-3 text-xs font-mono"><JsonViewer data={sessionState} /></div></CardContent>
        </Card>
      )}
    </div>
  )
}
