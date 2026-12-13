// Round-4 operator console allowlist: one narrow entry per page action. See `src/app/operator/AGENTS.md` §round-4-console.

type Method = 'GET' | 'PUT' | 'POST'
type Body = Record<string, unknown>

/** One allowlisted console action: console path → exact upstream API path and a rebuilt body. */
export interface ConsoleRoute {
  method: Method
  /** Anchored pattern over the console path (after `/api/operator/`). */
  pattern: RegExp
  /** Upstream `/api/...` path for a matched console path, or null when a capture is invalid. */
  upstream: (path: string, match: RegExpExecArray) => string
  /** Query normalizer; absent = no query allowed. Returns the canonical query string or null when invalid. */
  query?: (params: URLSearchParams) => string | null
  /** Body rebuilder for mutations; returns null on any invalid field. */
  body?: (body: Body) => Body | null
  /** Upstream answers a bare JSON body instead of an `AZOAResult` envelope. */
  bare?: boolean
  /** Upstream verb when it differs from the console verb (the console sends only GET/PUT/POST). */
  upstreamMethod?: 'PATCH'
  /** Forward the bounded upstream 4xx refusal text verbatim (operator-authored money actions whose refusals explain the fix). */
  forwardRefusal?: boolean
}

export interface ResolvedConsoleRoute {
  upstreamPath: string
  body?: Body
  bare: boolean
  upstreamMethod?: 'PATCH'
  forwardRefusal: boolean
}

const UUID = '[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}'
const HEX32 = '[0-9a-f]{32}'
const HEX64 = '[0-9a-f]{64}'
const NETWORK = '(Devnet|Testnet|Mainnet)'
/** `FiatPayout.RecordIdFor` (hex32) and `FiatReversal.RecordIdFor` (hex64). */
const PAYOUT_ID = HEX32
const REVERSAL_ID = HEX64

function text(body: Body, key: string, min: number, max: number): string | undefined {
  const value = body[key]
  if (typeof value !== 'string') return undefined
  const trimmed = value.trim()
  return trimmed.length >= min && trimmed.length <= max ? trimmed : undefined
}

function version(body: Body, key: string): number | undefined {
  const value = body[key]
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : undefined
}

function onlyKeys(body: Body, allowed: string[]): boolean {
  return Object.keys(body).every(key => allowed.includes(key))
}

/** Optional bounded text: absent stays absent, present must fit. Returns null when present but invalid. */
function optionalText(body: Body, key: string, max: number): string | undefined | null {
  if (body[key] === undefined) return undefined
  const value = body[key]
  if (typeof value !== 'string') return null
  const trimmed = value.trim()
  return trimmed.length <= max ? trimmed : null
}

/** System custodial wallet list filter: optional `status=active|archived`. */
function custodyStatusQuery(params: URLSearchParams): string | null {
  if ([...params.keys()].some(key => key !== 'status') || params.getAll('status').length > 1) return null
  const status = params.get('status')
  if (status === null) return ''
  return status === 'active' || status === 'archived' ? `status=${status}` : null
}

/** Node audit read: optional `category=all|custody` and a bounded `limit`. */
function nodeAuditQuery(params: URLSearchParams): string | null {
  if ([...params.keys()].some(key => key !== 'category' && key !== 'limit') || params.getAll('category').length > 1) return null
  const category = params.get('category')
  if (category !== null && category !== 'all' && category !== 'custody') return null
  const limit = limitQuery(100, 50)(new URLSearchParams(params.has('limit') ? { limit: params.get('limit')! } : {}))
  if (!limit) return null
  return category ? `category=${category}&${limit}` : limit
}

const emptyBody = (body: Body) => (Object.keys(body).length === 0 ? {} : null)

/** `?limit=` only, bounded to [1, max]; default when absent. */
function limitQuery(max: number, fallback = 50) {
  return (params: URLSearchParams) => {
    if ([...params.keys()].some(key => key !== 'limit') || params.getAll('limit').length > 1) return null
    const raw = params.get('limit') ?? String(fallback)
    if (!/^\d{1,3}$/.test(raw)) return null
    const limit = Number(raw)
    return limit >= 1 && limit <= max ? `limit=${limit}` : null
  }
}

/** Saga dead-letter filter: repeated `status` from the three server-known values plus a bounded limit. */
function sagaQuery(params: URLSearchParams): string | null {
  if ([...params.keys()].some(key => key !== 'status' && key !== 'limit')) return null
  const statuses = params.getAll('status')
  if (statuses.some(status => !['DeadLettered', 'Parked', 'Cancelled'].includes(status)) || statuses.length > 3) return null
  const limit = limitQuery(500, 100)(new URLSearchParams(params.has('limit') ? { limit: params.get('limit')! } : {}))
  if (!limit) return null
  return [...statuses.map(status => `status=${status}`), limit].join('&')
}

function reasonBody(min: number) {
  return (body: Body) => {
    const reason = text(body, 'reason', min, 1000)
    return reason && onlyKeys(body, ['reason']) ? { reason } : null
  }
}

function feeEntry(value: unknown): Body | null | undefined {
  if (value === undefined || value === null) return undefined
  if (typeof value !== 'object' || Array.isArray(value)) return null
  const entry = value as Body
  if (!onlyKeys(entry, ['flatBaseUnits', 'bps'])) return null
  const flat = entry.flatBaseUnits
  const bps = entry.bps
  if (flat !== undefined && (typeof flat !== 'string' || !/^\d{1,20}$/.test(flat))) return null
  if (bps !== undefined && (typeof bps !== 'number' || !Number.isSafeInteger(bps) || bps < 0 || bps > 10_000)) return null
  return { ...(flat !== undefined ? { flatBaseUnits: flat } : {}), ...(bps !== undefined ? { bps } : {}) }
}

const FEE_KEYS = ['mint', 'transfer', 'swap', 'actionComplete', 'federationPublish']

/** Query helper for workflow publish approvals: optional status + bounded limit. */
function publishApprovalsQuery(params: URLSearchParams): string | null {
  if ([...params.keys()].some(key => key !== 'status' && key !== 'limit')) return null
  if (params.getAll('status').length > 1 || params.getAll('limit').length > 1) return null
  const status = params.get('status')
  if (status !== null && !['PendingApproval', 'Approved', 'Rejected'].includes(status)) return null
  const limit = limitQuery(100, 50)(new URLSearchParams(params.has('limit') ? { limit: params.get('limit')! } : {}))
  if (!limit) return null
  return status ? `status=${status}&${limit}` : limit
}

/** Invitation list filter: optional single `status` from the server-known values. */
function invitationQuery(params: URLSearchParams): string | null {
  if ([...params.keys()].some(key => key !== 'status') || params.getAll('status').length > 1) return null
  const status = params.get('status')
  if (status === null) return ''
  return ['pending', 'accepted', 'revoked', 'expired'].includes(status) ? `status=${status}` : null
}

/** Create-invite body: kind-specific fields only; the API stays the authority on roles and expiry. */
function invitationBody(body: Body): Body | null {
  if (!onlyKeys(body, ['kind', 'email', 'displayName', 'nodeAdminRole', 'verified', 'expiresInHours', 'note', 'sendEmail'])) return null
  if (body.kind !== 'dapp-builder' && body.kind !== 'node-admin') return null
  const rebuilt: Body = { kind: body.kind }
  if (body.email !== undefined) {
    const email = text(body, 'email', 3, 254)
    if (!email || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email)) return null
    rebuilt.email = email
  }
  if (body.sendEmail !== undefined) {
    if (typeof body.sendEmail !== 'boolean' || body.email === undefined) return null
    rebuilt.sendEmail = body.sendEmail
  }
  if (body.displayName !== undefined) {
    const displayName = text(body, 'displayName', 1, 80)
    if (!displayName) return null
    rebuilt.displayName = displayName
  }
  if (body.note !== undefined) {
    const note = text(body, 'note', 1, 500)
    if (!note) return null
    rebuilt.note = note
  }
  if (body.kind === 'node-admin') {
    const role = text(body, 'nodeAdminRole', 1, 64)
    if (!role || role === 'node-owner' || !/^[a-z0-9-]+$/.test(role) || (body.verified !== undefined && body.verified !== false)) return null
    rebuilt.nodeAdminRole = role
  } else {
    if (body.nodeAdminRole !== undefined) return null
    if (body.verified !== undefined) {
      if (typeof body.verified !== 'boolean') return null
      rebuilt.verified = body.verified
    }
  }
  if (body.expiresInHours !== undefined) {
    const hours = body.expiresInHours
    if (typeof hours !== 'number' || !Number.isSafeInteger(hours) || hours < 1 || hours > 720) return null
    rebuilt.expiresInHours = hours
  }
  return rebuilt
}

const ON_RAMP_PARTITION = 'on-ramp'
const CHAIN_SEGMENT = '[A-Za-z][A-Za-z0-9]{0,31}'
const ASSET_SEGMENT = '[A-Za-z0-9_-]{1,64}'
const PRICE_UPSTREAM = '/api/operator/fiat/price-schedule'

/** Base-unit budget for the on-ramp partition only: `{ partitions: { 'on-ramp': '<digits>' } }`. */
function onRampPartitionBody(body: Body): Body | null {
  if (!onlyKeys(body, ['partitions'])) return null
  const partitions = body.partitions
  if (typeof partitions !== 'object' || partitions === null || Array.isArray(partitions)) return null
  const entries = Object.entries(partitions as Body)
  const budget = entries[0]?.[1]
  if (entries.length !== 1 || entries[0][0] !== ON_RAMP_PARTITION || typeof budget !== 'string' || !/^(0|[1-9]\d{0,19})$/.test(budget)) return null
  return { partitions: { [ON_RAMP_PARTITION]: budget } }
}

/** Node price registration; rate is an exact positive decimal string, USD only, retire carries no rate change. */
function priceRegisterBody(body: Body): Body | null {
  if (!onlyKeys(body, ['chainType', 'assetId', 'currencyCode', 'unitsPerMinorUnit', 'source', 'note', 'expectedCurrentVersion', 'retire'])) return null
  const chainType = text(body, 'chainType', 1, 32)
  const assetId = text(body, 'assetId', 1, 64)
  const source = text(body, 'source', 1, 128)
  const rate = text(body, 'unitsPerMinorUnit', 1, 40)
  const note = optionalText(body, 'note', 400)
  if (!chainType || !new RegExp(`^${CHAIN_SEGMENT}$`).test(chainType) || !assetId || !new RegExp(`^${ASSET_SEGMENT}$`).test(assetId)
    || body.currencyCode !== 'USD' || !source || !rate || !/^\d{1,13}(\.\d{1,18})?$/.test(rate) || !/[1-9]/.test(rate) || rate.replace('.', '').length > 28 || note === null) return null
  const expected = body.expectedCurrentVersion
  if (expected !== undefined && expected !== null && version(body, 'expectedCurrentVersion') === undefined) return null
  if (body.retire !== undefined && typeof body.retire !== 'boolean') return null
  return { chainType, assetId, currencyCode: 'USD', unitsPerMinorUnit: rate, source, ...(note ? { note } : {}),
    ...(typeof expected === 'number' ? { expectedCurrentVersion: expected } : {}), ...(body.retire === true ? { retire: true } : {}) }
}

export const CONSOLE_ROUTES: ConsoleRoute[] = [
  // On-ramp setup: the on-ramp reserve budget (platform unit, `RecentNodeOperatorSession`) and the node-wide price schedule.
  { method: 'GET', pattern: /^onramp\/partitions$/, upstream: () => '/api/admin/platform-token/partitions', forwardRefusal: true },
  { method: 'POST', pattern: /^onramp\/partitions$/, upstream: () => '/api/admin/platform-token/partitions', body: onRampPartitionBody, forwardRefusal: true },
  { method: 'GET', pattern: /^onramp\/checkout-capabilities$/, upstream: () => `/api/operator/fiat/checkout-capabilities`, forwardRefusal: true },
  { method: 'POST', pattern: /^onramp\/price-schedule$/, upstream: () => PRICE_UPSTREAM, body: priceRegisterBody, forwardRefusal: true },
  {
    method: 'GET', pattern: new RegExp(`^onramp/price-schedule/(${CHAIN_SEGMENT})/(${ASSET_SEGMENT})$`),
    upstream: (_path, match) => `${PRICE_UPSTREAM}/${match[1]}/${match[2]}`, forwardRefusal: true,
  },
  {
    method: 'GET', pattern: new RegExp(`^onramp/price-schedule/(${CHAIN_SEGMENT})/(${ASSET_SEGMENT})/versions$`),
    upstream: (_path, match) => `${PRICE_UPSTREAM}/${match[1]}/${match[2]}/versions`, query: limitQuery(100, 20), forwardRefusal: true,
  },
  // System custodial wallets (holding and managing only; no signing route exists).
  { method: 'GET', pattern: /^custody\/status$/, upstream: () => '/api/operator/custody/status' },
  { method: 'GET', pattern: /^custody\/wallets$/, upstream: () => '/api/operator/custody/wallets', query: custodyStatusQuery },
  {
    method: 'POST', pattern: /^custody\/wallets$/, upstream: () => '/api/operator/custody/wallets',
    body: body => {
      const chain = text(body, 'chain', 1, 32)
      const label = text(body, 'label', 1, 80)
      const purpose = optionalText(body, 'purpose', 280)
      if (!chain || !/^[A-Za-z]+$/.test(chain) || !label || purpose === null || !onlyKeys(body, ['chain', 'label', 'purpose'])) return null
      return purpose ? { chain, label, purpose } : { chain, label }
    },
  },
  {
    // The console has no PATCH verb; the BFF maps this POST onto the upstream PATCH.
    method: 'POST', pattern: new RegExp(`^custody/wallets/(${UUID})/relabel$`, 'i'), upstreamMethod: 'PATCH',
    upstream: (_path, match) => `/api/operator/custody/wallets/${match[1].toLowerCase()}`,
    body: body => {
      const label = optionalText(body, 'label', 80)
      const purpose = optionalText(body, 'purpose', 280)
      if (label === null || label === '' || purpose === null || (label === undefined && purpose === undefined)
        || !onlyKeys(body, ['label', 'purpose'])) return null
      return { ...(label !== undefined ? { label } : {}), ...(purpose !== undefined ? { purpose } : {}) }
    },
  },
  {
    method: 'POST', pattern: new RegExp(`^custody/wallets/(${UUID})/archive$`, 'i'),
    upstream: (_path, match) => `/api/operator/custody/wallets/${match[1].toLowerCase()}/archive`, body: emptyBody,
  },
  {
    method: 'POST', pattern: new RegExp(`^custody/wallets/(${UUID})/transfer-custodian$`, 'i'),
    upstream: (_path, match) => `/api/operator/custody/wallets/${match[1].toLowerCase()}/transfer-custodian`,
    body: body => {
      const toAdminId = text(body, 'toAdminId', 36, 36)
      return toAdminId && new RegExp(`^${UUID}$`, 'i').test(toAdminId) && onlyKeys(body, ['toAdminId'])
        ? { toAdminId: toAdminId.toLowerCase() } : null
    },
  },
  // Hash-chained node-admin audit, read-only (permission `audit.read`); rows carry no detail or hashes.
  { method: 'GET', pattern: /^node-audit$/, upstream: () => '/api/operator/node-audit', query: nodeAuditQuery },
  { method: 'GET', pattern: /^node-audit\/verify$/, upstream: () => '/api/operator/node-audit/verify' },
  // Platform invitations (permission `invites.manage`); the API answers bare bodies. Token appears only in the create answer.
  { method: 'GET', pattern: /^invitations$/, upstream: () => '/api/operator/invitations', query: invitationQuery, bare: true },
  { method: 'POST', pattern: /^invitations$/, upstream: () => '/api/operator/invitations', body: invitationBody, bare: true },
  {
    method: 'POST', pattern: /^invitations\/([A-Za-z0-9-]{8,64})\/revoke$/,
    upstream: (_path, match) => `/api/operator/invitations/${match[1]}/revoke`, body: emptyBody, bare: true,
  },
  { method: 'GET', pattern: /^member-handoff-deliveries$/, upstream: () => '/api/operator/member-handoff-deliveries' },
  { method: 'GET', pattern: new RegExp(`^member-handoff-deliveries/(${UUID})$`), upstream: (_path, match) => `/api/operator/member-handoff-deliveries/${match[1]}` },
  // D-3 stuck client-signed operations.
  { method: 'GET', pattern: /^blockchain-operations\/stuck$/, upstream: () => '/api/operator/blockchain-operations/stuck', query: limitQuery(200) },
  {
    method: 'POST', pattern: new RegExp(`^blockchain-operations/(${UUID})/resolve$`, 'i'),
    upstream: (_path, match) => `/api/operator/blockchain-operations/${match[1].toLowerCase()}/resolve`,
    body: body => {
      const reason = text(body, 'reason', 10, 1000)
      const transactionId = body.transactionId === undefined ? undefined : text(body, 'transactionId', 1, 128)
      if (!reason || !onlyKeys(body, ['reason', 'transactionId'])) return null
      if (body.transactionId !== undefined && (!transactionId || !/^[A-Za-z0-9_-]+$/.test(transactionId))) return null
      return transactionId ? { reason, transactionId } : { reason }
    },
  },
  // Deployment operator exit (F-H12).
  { method: 'GET', pattern: /^deployments$/, upstream: () => '/api/operator/deployments', query: limitQuery(100) },
  {
    method: 'POST', pattern: new RegExp(`^deployments/(${HEX32})/resolve$`),
    upstream: (_path, match) => `/api/operator/deployments/${match[1]}/resolve`,
    body: body => {
      const expectedVersion = version(body, 'expectedVersion')
      const action = body.action
      const reason = body.reason === undefined ? undefined : text(body, 'reason', 10, 1000)
      if (expectedVersion === undefined || (action !== 'Reobserve' && action !== 'CloseUnresolvable')
        || typeof body.acknowledgeNoFurtherEffect !== 'boolean' || (body.reason !== undefined && !reason)
        || !onlyKeys(body, ['expectedVersion', 'action', 'reason', 'acknowledgeNoFurtherEffect'])) return null
      if (action === 'CloseUnresolvable' && (body.acknowledgeNoFurtherEffect !== true || !reason)) return null
      return { expectedVersion, action, acknowledgeNoFurtherEffect: body.acknowledgeNoFurtherEffect, ...(reason ? { reason } : {}) }
    },
  },
  // Retired exchange rows (Operator policy, outside /api/operator).
  { method: 'GET', pattern: /^exchange\/retired-rows$/, upstream: () => '/api/exchange/operator/retired-rows', query: limitQuery(100) },
  {
    method: 'POST', pattern: new RegExp(`^exchange/retired-rows/(${UUID})/resolve$`, 'i'),
    upstream: (_path, match) => `/api/exchange/operator/retired-rows/${match[1].toLowerCase()}/resolve`,
    body: body => {
      const reason = text(body, 'reason', 10, 1000)
      return reason && (body.outcome === 'Confirmed' || body.outcome === 'Failed') && onlyKeys(body, ['outcome', 'reason'])
        ? { outcome: body.outcome, reason } : null
    },
  },
  // Wallet identity migration conflicts.
  // GET answers a bare `WalletAuthIdentityMigrationService.View`; the clear answers `AZOAResult<bool>`.
  { method: 'GET', pattern: /^wallet-identities$/, upstream: () => '/api/operator/wallet-identities', bare: true },
  {
    method: 'POST', pattern: /^wallet-identities\/clear-conflicting-binding$/, upstream: () => '/api/operator/wallet-identities/clear-conflicting-binding',
    body: body => {
      const v = version(body, 'version')
      const userId = text(body, 'userId', 1, 64)
      const expectedIdentity = text(body, 'expectedIdentity', 1, 256)
      const reason = text(body, 'reason', 10, 1000)
      return v !== undefined && userId && expectedIdentity && reason && onlyKeys(body, ['version', 'userId', 'expectedIdentity', 'reason'])
        ? { version: v, userId, expectedIdentity, reason } : null
    },
  },
  // DEX settle-review.
  {
    method: 'POST', pattern: new RegExp(`^dex/operations/(${HEX64})/settle-review$`),
    upstream: (_path, match) => `/api/operator/dex/operations/${match[1]}/settle-review`,
    body: body => {
      const expectedVersion = version(body, 'expectedVersion')
      const reason = text(body, 'reason', 10, 1000)
      return expectedVersion !== undefined && reason && onlyKeys(body, ['expectedVersion', 'reason']) ? { expectedVersion, reason } : null
    },
  },
  // WTT inspection, recovery actions, stage-key keyring.
  { method: 'GET', pattern: new RegExp(`^wtt/operations/(${HEX64})$`), upstream: (_path, match) => `/api/operator/wtt/operations/${match[1]}` },
  {
    method: 'POST', pattern: new RegExp(`^wtt/operations/(${HEX64})/(reconcile|refetch-proof|resume-proof)$`),
    upstream: (_path, match) => `/api/operator/wtt/operations/${match[1]}/${match[2]}`, body: emptyBody,
  },
  { method: 'GET', pattern: /^wtt\/stage-keys\/readiness$/, upstream: () => '/api/operator/wtt/stage-keys/readiness' },
  { method: 'POST', pattern: /^wtt\/stage-keys\/rewrap$/, upstream: () => '/api/operator/wtt/stage-keys/rewrap', body: emptyBody },
  // Ethereum prepared-transaction recovery (platform signer).
  // GET answers a bare `IReadOnlyList<EthereumPreparationView>`; activate/recover answer `AZOAResult`.
  { method: 'GET', pattern: new RegExp(`^ethereum/recovery/${NETWORK}$`), upstream: (_path, match) => `/api/operator/ethereum/recovery/${match[1]}`, bare: true },
  {
    method: 'POST', pattern: new RegExp(`^ethereum/recovery/${NETWORK}/activate$`),
    upstream: (_path, match) => `/api/operator/ethereum/recovery/${match[1]}/activate`,
    body: body => {
      const sender = text(body, 'sender', 42, 42)
      return sender && /^0x[0-9a-fA-F]{40}$/.test(sender) && onlyKeys(body, ['sender']) ? { sender } : null
    },
  },
  {
    method: 'POST', pattern: new RegExp(`^ethereum/recovery/${NETWORK}/([A-Za-z0-9_-]{1,128})$`),
    upstream: (_path, match) => `/api/operator/ethereum/recovery/${match[1]}/${match[2]}`,
    body: body => {
      const reason = text(body, 'reason', 10, 1000)
      const fee = text(body, 'maximumFeePerGas', 1, 30)
      return reason && fee && /^\d+$/.test(fee) && typeof body.cancel === 'boolean' && onlyKeys(body, ['cancel', 'maximumFeePerGas', 'reason'])
        ? { cancel: body.cancel, maximumFeePerGas: fee, reason } : null
    },
  },
  // Generic saga dead letters (action-workflow steps are refused upstream and go through action recovery).
  { method: 'GET', pattern: /^sagas\/dead-letters$/, upstream: () => '/api/admin/sagas/dead-letters', query: sagaQuery, bare: true },
  { method: 'POST', pattern: new RegExp(`^sagas/(${UUID})/requeue$`, 'i'), upstream: (_path, match) => `/api/admin/sagas/${match[1].toLowerCase()}/requeue`, body: emptyBody, bare: true },
  {
    method: 'POST', pattern: new RegExp(`^sagas/(${UUID})/cancel$`, 'i'),
    upstream: (_path, match) => `/api/admin/sagas/${match[1].toLowerCase()}/cancel`, body: reasonBody(10), bare: true,
  },
  // Node fee control (NodeGovern scope on the operator token).
  { method: 'GET', pattern: /^node-governance\/fee-schedule$/, upstream: () => '/api/node-governance/fee-schedule' },
  {
    method: 'PUT', pattern: /^node-governance\/fee-schedule$/, upstream: () => '/api/node-governance/fee-schedule',
    body: body => {
      if (!onlyKeys(body, ['expectedVersion', 'swapFlatDenomination', ...FEE_KEYS])) return null
      const expectedVersion = version(body, 'expectedVersion')
      if (expectedVersion === undefined) return null
      const rebuilt: Body = { expectedVersion }
      for (const key of FEE_KEYS) {
        const entry = feeEntry(body[key])
        if (entry === null) return null
        if (entry) rebuilt[key] = entry
      }
      if (body.swapFlatDenomination !== undefined) {
        if (body.swapFlatDenomination !== 'input-base-units-v1') return null
        rebuilt.swapFlatDenomination = body.swapFlatDenomination
      }
      return rebuilt
    },
  },
  { method: 'GET', pattern: /^node-governance\/fee-audit$/, upstream: () => '/api/node-governance/fee-audit', query: limitQuery(100) },
  // Money boards moved from `/admin/*` (QA M1): Operator policy routes the user Bearer can never reach.
  { method: 'GET', pattern: /^admin\/fiat-payouts$/, upstream: () => '/api/admin/fiat-payouts', query: limitQuery(500, 100) },
  {
    method: 'POST', pattern: new RegExp(`^admin/fiat-payouts/(${PAYOUT_ID})/(advance|restart)$`),
    upstream: (_path, match) => `/api/admin/fiat-payouts/${match[1]}/${match[2]}`, body: emptyBody,
  },
  {
    method: 'POST', pattern: new RegExp(`^admin/fiat-payouts/(${PAYOUT_ID})/(return|park|recover)$`),
    upstream: (_path, match) => `/api/admin/fiat-payouts/${match[1]}/${match[2]}`, body: reasonBody(1),
  },
  {
    method: 'POST', pattern: new RegExp(`^admin/fiat-payouts/(${PAYOUT_ID})/resolve$`),
    upstream: (_path, match) => `/api/admin/fiat-payouts/${match[1]}/resolve`,
    body: body => {
      const reason = text(body, 'reason', 1, 512)
      return reason && (body.resolution === 'record-paid' || body.resolution === 'return-units') && onlyKeys(body, ['resolution', 'reason'])
        ? { resolution: body.resolution, reason } : null
    },
  },
  {
    method: 'POST', pattern: new RegExp(`^admin/fiat-payouts/accounts/(${UUID})/setup/resolve$`, 'i'),
    upstream: (_path, match) => `/api/admin/fiat-payouts/accounts/${match[1].toLowerCase()}/setup/resolve`, body: reasonBody(1),
  },
  { method: 'GET', pattern: /^admin\/fiat-reversals$/, upstream: () => '/api/admin/fiat-reversals', query: limitQuery(500, 100) },
  {
    method: 'POST', pattern: new RegExp(`^admin/fiat-reversals/(${REVERSAL_ID})/(recover|settle|restart)$`),
    upstream: (_path, match) => `/api/admin/fiat-reversals/${match[1]}/${match[2]}`, body: emptyBody,
  },
  {
    method: 'POST', pattern: new RegExp(`^admin/fiat-reversals/(${REVERSAL_ID})/(resolve|clear-flag)$`),
    upstream: (_path, match) => `/api/admin/fiat-reversals/${match[1]}/${match[2]}`, body: reasonBody(1),
  },
  // Parked-run re-probe (Operator policy on ActionController); observes settlement truth, never re-sends.
  { method: 'POST', pattern: /^action\/runs\/reconcile-sweep$/, upstream: () => '/api/action/runs/reconcile-sweep', body: emptyBody },
  // Workflow publish approval policy and queue (Operator-gated publish governance).
  { method: 'GET', pattern: /^action-recovery\/publish-policy$/, upstream: () => '/api/operator/action-recovery/publish-policy' },
  {
    method: 'PUT', pattern: /^action-recovery\/publish-policy$/, upstream: () => '/api/operator/action-recovery/publish-policy',
    body: body => (typeof body.requireOperatorApprovalForPublish === 'boolean' && onlyKeys(body, ['requireOperatorApprovalForPublish'])
      ? { requireOperatorApprovalForPublish: body.requireOperatorApprovalForPublish } : null),
  },
  { method: 'GET', pattern: /^action-recovery\/publish-approvals$/, upstream: () => '/api/operator/action-recovery/publish-approvals', query: publishApprovalsQuery },
  {
    method: 'POST', pattern: new RegExp(`^action-recovery/publish-approvals/(${UUID})/decision$`, 'i'),
    upstream: (_path, match) => `/api/operator/action-recovery/publish-approvals/${match[1].toLowerCase()}/decision`,
    body: body => {
      if (typeof body.approve !== 'boolean' || !onlyKeys(body, ['approve', 'reason'])) return null
      const reason = body.reason === undefined || body.reason === '' ? undefined : text(body, 'reason', 1, 1000)
      if (body.reason !== undefined && body.reason !== '' && !reason) return null
      if (!body.approve && !reason) return null
      return reason ? { approve: body.approve, reason } : { approve: body.approve }
    },
  },
]

/** Resolves a console request against the round-4 allowlist; null when no entry admits it exactly. */
export function resolveConsoleRoute(path: string, method: Method, params: URLSearchParams, body: Body | null): ResolvedConsoleRoute | 'invalid-body' | null {
  for (const route of CONSOLE_ROUTES) {
    if (route.method !== method) continue
    const match = route.pattern.exec(path)
    if (!match) continue
    let query = ''
    if (route.query) {
      const normalized = route.query(params)
      if (normalized === null) return null
      query = normalized ? `?${normalized}` : ''
    } else if ([...params.keys()].length > 0) {
      return null
    }
    const upstreamPath = route.upstream(path, match) + query
    if (method === 'GET') return { upstreamPath, bare: route.bare === true, forwardRefusal: route.forwardRefusal === true }
    const rebuilt = body && route.body ? route.body(body) : null
    if (!rebuilt) return 'invalid-body'
    return { upstreamPath, body: rebuilt, bare: route.bare === true, forwardRefusal: route.forwardRefusal === true, ...(route.upstreamMethod ? { upstreamMethod: route.upstreamMethod } : {}) }
  }
  return null
}
