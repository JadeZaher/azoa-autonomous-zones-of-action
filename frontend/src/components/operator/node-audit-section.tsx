'use client'

// Read-only view of the hash-chained node-admin audit (custody actions live here). See `src/app/operator/AGENTS.md` §node-audit.
import { useState } from 'react'
import { StatusPill, OperatorError, OperatorLoading, formatOperatorDate } from '@/components/operator/operator-ui'
import { Label } from '@/components/ui/label'
import { useOperatorResource } from '@/lib/use-operator-resource'
import type { NodeAuditPage, NodeAuditVerification } from '@/lib/operator-contracts'

export function NodeAuditSection() {
  const [category, setCategory] = useState<'all' | 'custody'>('custody')
  const page = useOperatorResource<NodeAuditPage>(`node-audit?category=${category}&limit=50`, 'The node audit could not be read.')
  const chain = useOperatorResource<NodeAuditVerification>('node-audit/verify', 'The audit chain could not be checked.')
  const rows = page.data?.rows ?? []

  return (
    <section aria-labelledby="node-audit-heading" className="space-y-4">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <h2 id="node-audit-heading" className="text-lg font-semibold">Node audit</h2>
        <div className="flex flex-wrap items-center gap-3">
          {chain.data && (
            <StatusPill tone={chain.data.ok ? 'ready' : 'attention'}>
              {chain.data.ok ? `Chain verified through #${chain.data.verifiedThroughSeq}` : `Chain broken at #${chain.data.firstBrokenSeq ?? chain.data.verifiedThroughSeq}`}
            </StatusPill>
          )}
          {chain.error && <StatusPill tone="attention">Chain not checked</StatusPill>}
          <div>
            <Label htmlFor="node-audit-category" className="sr-only">Show</Label>
            <select id="node-audit-category" value={category} onChange={event => setCategory(event.target.value as 'all' | 'custody')}
              className="min-h-11 rounded-none border border-input bg-background px-3 text-sm">
              <option value="custody">Custody actions</option>
              <option value="all">All actions</option>
            </select>
          </div>
        </div>
      </div>
      {page.error && <OperatorError message={page.error} onRetry={() => void page.reload()} />}
      {page.loading && !page.data ? <OperatorLoading label="Reading the node audit" /> : rows.length === 0 ? (
        !page.error && <p className="text-sm text-muted-foreground">No {category === 'custody' ? 'custody actions' : 'actions'} recorded recently.</p>
      ) : (
        <div className="overflow-x-auto border border-border">
          <table className="w-full text-left text-sm">
            <caption className="sr-only">Node-admin audit, newest first</caption>
            <thead className="border-b border-border text-xs uppercase text-muted-foreground">
              <tr>{['Time', 'Actor', 'Action', 'Target', 'Outcome'].map(heading => <th key={heading} scope="col" className="px-3 py-2 font-medium">{heading}</th>)}</tr>
            </thead>
            <tbody>
              {rows.map(row => (
                <tr key={row.seq} className="border-b border-border last:border-0">
                  <td className="px-3 py-2">{formatOperatorDate(row.at)}</td>
                  <td className="break-all px-3 py-2 font-mono text-xs">{row.actor}</td>
                  <td className="px-3 py-2 font-mono text-xs">{row.action}</td>
                  <td className="break-all px-3 py-2 font-mono text-xs">{row.target}</td>
                  <td className="px-3 py-2">{row.outcome}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  )
}
