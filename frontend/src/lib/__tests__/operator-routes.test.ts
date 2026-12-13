import { describe, expect, it } from 'vitest'
import { resolveConsoleRoute } from '../operator-routes'

const uuid = '0f0e0d0c-0b0a-4908-8706-050403020100'
const hex32 = 'ab'.repeat(16)
const hex64 = 'cd'.repeat(32)
const q = (query = '') => new URLSearchParams(query)

describe('round-4 operator allowlist admits only the narrow action each page needs', () => {
  it('maps the console relabel POST onto the upstream PATCH', () => {
    expect(resolveConsoleRoute(`custody/wallets/${uuid}/relabel`, 'POST', q(), { label: 'Fee float', purpose: '' }))
      .toEqual({ upstreamPath: `/api/operator/custody/wallets/${uuid}`, body: { label: 'Fee float', purpose: '' }, bare: false, forwardRefusal: false, upstreamMethod: 'PATCH' })
  })

  it.each([
    ['stuck ops, clamped limit', 'blockchain-operations/stuck', 'GET', '?limit=200', null, '/api/operator/blockchain-operations/stuck?limit=200'],
    ['retired rows map outside /api/operator', 'exchange/retired-rows', 'GET', '', null, '/api/exchange/operator/retired-rows?limit=50'],
    ['saga filter keeps repeated statuses', 'sagas/dead-letters', 'GET', '?status=Parked&status=DeadLettered', null, '/api/admin/sagas/dead-letters?status=Parked&status=DeadLettered&limit=100'],
    ['wtt action', `wtt/operations/${hex64}/resume-proof`, 'POST', '', {}, `/api/operator/wtt/operations/${hex64}/resume-proof`],
    ['deployment close', `deployments/${hex32}/resolve`, 'POST', '', { expectedVersion: 3, action: 'CloseUnresolvable', reason: 'checked the explorer', acknowledgeNoFurtherEffect: true }, `/api/operator/deployments/${hex32}/resolve`],
    ['fee schedule', 'node-governance/fee-schedule', 'PUT', '', { expectedVersion: 2, mint: { flatBaseUnits: '1000', bps: 5 } }, '/api/node-governance/fee-schedule'],
    ['cash-out board (M1)', 'admin/fiat-payouts', 'GET', '?limit=100', null, '/api/admin/fiat-payouts?limit=100'],
    ['cash-out resolve (M1)', `admin/fiat-payouts/${hex32}/resolve`, 'POST', '', { resolution: 'record-paid', reason: 'bank statement shows it' }, `/api/admin/fiat-payouts/${hex32}/resolve`],
    ['cash-out advance (M1)', `admin/fiat-payouts/${hex32}/advance`, 'POST', '', {}, `/api/admin/fiat-payouts/${hex32}/advance`],
    ['payout setup resolve (M1)', `admin/fiat-payouts/accounts/${uuid}/setup/resolve`, 'POST', '', { reason: 'stripe holds it' }, `/api/admin/fiat-payouts/accounts/${uuid}/setup/resolve`],
    ['reversal board (M1)', 'admin/fiat-reversals', 'GET', '', null, '/api/admin/fiat-reversals?limit=100'],
    ['reversal clear-flag (M1)', `admin/fiat-reversals/${hex64}/clear-flag`, 'POST', '', { reason: 'Lifted from the operator board.' }, `/api/admin/fiat-reversals/${hex64}/clear-flag`],
    ['parked-run sweep (M1)', 'action/runs/reconcile-sweep', 'POST', '', {}, '/api/action/runs/reconcile-sweep'],
    ['publish approval policy read', 'action-recovery/publish-policy', 'GET', '', null, '/api/operator/action-recovery/publish-policy'],
    ['publish approval policy write', 'action-recovery/publish-policy', 'PUT', '', { requireOperatorApprovalForPublish: true }, '/api/operator/action-recovery/publish-policy'],
    ['publish approvals queue read', 'action-recovery/publish-approvals', 'GET', '?status=PendingApproval', null, '/api/operator/action-recovery/publish-approvals?status=PendingApproval&limit=50'],
    ['publish approval decision', `action-recovery/publish-approvals/${uuid}/decision`, 'POST', '', { approve: true, reason: 'Reviewed DAG' }, `/api/operator/action-recovery/publish-approvals/${uuid}/decision`],
    ['custody wallets filtered', 'custody/wallets', 'GET', '?status=archived', null, '/api/operator/custody/wallets?status=archived'],
    ['custody wallet create', 'custody/wallets', 'POST', '', { chain: 'Algorand', label: 'Fee float' }, '/api/operator/custody/wallets'],
    ['custody custodian transfer', `custody/wallets/${uuid}/transfer-custodian`, 'POST', '', { toAdminId: uuid }, `/api/operator/custody/wallets/${uuid}/transfer-custodian`],
    ['node audit, custody only', 'node-audit', 'GET', '?category=custody&limit=20', null, '/api/operator/node-audit?category=custody&limit=20'],
    ['node audit chain check', 'node-audit/verify', 'GET', '', null, '/api/operator/node-audit/verify'],
  ] as const)('%s', (_name, path, method, query, body, upstream) => {
    const resolved = resolveConsoleRoute(path, method, q(query), body ? { ...body } : null)
    expect(resolved).not.toBeNull()
    expect(resolved).not.toBe('invalid-body')
    if (resolved && resolved !== 'invalid-body') expect(resolved.upstreamPath).toBe(upstream)
  })

  it.each([
    ['node audit unknown category', 'node-audit', 'GET', '?category=kyc'],
    ['node audit is read-only', 'node-audit', 'POST', ''],
    ['limit above the page bound', 'blockchain-operations/stuck', 'GET', '?limit=201'],
    ['unknown query key', 'wallet-identities', 'GET', '?userId=x'],
    ['traversal in an id', `wtt/operations/../${hex64}`, 'GET', ''],
    ['uppercase swap id', `dex/operations/${hex64.toUpperCase()}/settle-review`, 'POST', ''],
    ['unknown saga status', 'sagas/dead-letters', 'GET', '?status=Completed'],
    ['method not allowlisted', 'deployments', 'POST', ''],
    ['payout id that is not the ledger hex32', 'admin/fiat-payouts/not-an-id/advance', 'POST', ''],
    ['reversal board above the page bound', 'admin/fiat-reversals', 'GET', '?limit=501'],
    ['unknown publish-approvals status', 'action-recovery/publish-approvals', 'GET', '?status=Draft'],
    ['unknown custody wallet status', 'custody/wallets', 'GET', '?status=deleted'],
  ] as const)('refuses %s', (_name, path, method, query) => {
    expect(resolveConsoleRoute(path, method, q(query), {})).toBeNull()
  })

  it.each([
    ['extra field on a resolution', `blockchain-operations/${uuid}/resolve`, { reason: 'checked the chain state', status: 'Confirmed' }],
    ['close without acknowledgement', `deployments/${hex32}/resolve`, { expectedVersion: 1, action: 'CloseUnresolvable', reason: 'checked the explorer', acknowledgeNoFurtherEffect: false }],
    ['retired row outcome outside the enum', `exchange/retired-rows/${uuid}/resolve`, { outcome: 'Paid', reason: 'credited by hand' }],
    ['fee bps over 100%', 'node-governance/fee-schedule', { expectedVersion: 1, swap: { bps: 10_001 } }],
    ['payout resolution outside the enum', `admin/fiat-payouts/${'ab'.repeat(16)}/resolve`, { resolution: 'refund', reason: 'x' }],
    ['reversal recover with a body', `admin/fiat-reversals/${'cd'.repeat(32)}/recover`, { reason: 'unexpected' }],
    ['ethereum sender not an address', 'ethereum/recovery/Devnet/activate', { sender: '0x123' }],
    ['reject publish approval without reason', `action-recovery/publish-approvals/${uuid}/decision`, { approve: false }],
    ['custody create with key material', 'custody/wallets', { chain: 'Algorand', label: 'x', privateKey: 'nope' }],
    ['custody relabel with an empty label', `custody/wallets/${uuid}/relabel`, { label: ' ' }],
  ] as const)('rejects a body with %s', (_name, path, body) => {
    const method = path.startsWith('node-governance') ? 'PUT' : 'POST'
    expect(resolveConsoleRoute(path, method, q(), { ...body })).toBe('invalid-body')
  })
})
