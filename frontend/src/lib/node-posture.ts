/** What this node says about the value of what it holds; see AGENTS.md §Node posture. */

export type NodePosture = 'test' | 'real' | 'unknown'

interface NetworkConfigReading {
  defaultNetwork?: unknown
  blockchainMode?: unknown
}

/**
 * `real` only when the node both executes on-chain (`live`) and defaults to mainnet. Anything simulated or on
 * devnet/testnet is `test`; a missing or unrecognised answer is `unknown`, never `real`.
 */
export function classifyNodePosture(config: NetworkConfigReading | null | undefined): NodePosture {
  const mode = typeof config?.blockchainMode === 'string' ? config.blockchainMode.toLowerCase() : ''
  const network = typeof config?.defaultNetwork === 'string' ? config.defaultNetwork.toLowerCase() : ''
  if (mode === 'simulated' || network === 'devnet' || network === 'testnet') return 'test'
  if (mode === 'live' && network === 'mainnet') return 'real'
  return 'unknown'
}

const READ_TIMEOUT_MS = 2500
const REVALIDATE_SECONDS = 15

/**
 * Reads `GET /api/network` from the server so public pages (which carry no browser API origin) can show the
 * posture too. Any failure answers `unknown`.
 */
export async function readNodePosture(apiOrigin: string): Promise<NodePosture> {
  try {
    const response = await fetch(`${apiOrigin}/api/network`, {
      headers: { accept: 'application/json' },
      signal: AbortSignal.timeout(READ_TIMEOUT_MS),
      next: { revalidate: REVALIDATE_SECONDS },
    })
    if (!response.ok) return 'unknown'
    const body = (await response.json()) as { result?: NetworkConfigReading | null }
    return classifyNodePosture(body.result)
  } catch {
    return 'unknown'
  }
}
