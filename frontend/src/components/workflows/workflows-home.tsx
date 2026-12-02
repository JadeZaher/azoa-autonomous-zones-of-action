'use client'

import { useCallback, useEffect, useState } from 'react'
import { Badge } from '@/components/ui/badge'
import { ErrorBanner } from '@/components/shared/error-banner'
import { LoadingSkeleton } from '@/components/shared/loading-skeleton'
import { azoa, isOk } from '@/lib/azoa'
import { plainStatus, readStoredRuns, type StoredRun } from './run-model'
import { parseCommunity, parseTemplates, type PublicAction, type WorkflowTemplate } from './template-model'
import { TemplateGallery } from './template-gallery'
import { TemplateRunner } from './template-runner'

interface WorkflowsHomeProps {
  userId: string
  onStartFromScratch: () => void
}

type View = { kind: 'gallery' } | { kind: 'template'; template: WorkflowTemplate; runId?: string }

/** The first thing on the workflows page: templates to run, and the runs you have already made. */
export function WorkflowsHome({ userId, onStartFromScratch }: WorkflowsHomeProps) {
  const [templates, setTemplates] = useState<WorkflowTemplate[] | null>(null)
  const [community, setCommunity] = useState<WorkflowTemplate[]>([])
  const [walletCount, setWalletCount] = useState(0)
  const [error, setError] = useState<string | null>(null)
  const [view, setView] = useState<View>({ kind: 'gallery' })
  const [runs, setRuns] = useState<StoredRun[]>([])
  const [statuses, setStatuses] = useState<Record<string, string>>({})

  const load = useCallback(async () => {
    setError(null)
    const [catalog, wallets] = await Promise.all([
      azoa.api.listPublicActions(),
      azoa.api.request<unknown[]>('GET', '/api/wallet'),
    ])
    if (isOk(catalog)) {
      setTemplates(parseTemplates(catalog.value as unknown as PublicAction[]))
      setCommunity(parseCommunity(catalog.value as unknown as PublicAction[]))
    } else setError(catalog.error.message)
    if (isOk(wallets) && Array.isArray(wallets.value)) setWalletCount(wallets.value.length)
  }, [])

  useEffect(() => { void Promise.resolve().then(load) }, [load])

  useEffect(() => {
    const stored = readStoredRuns(userId)
    void Promise.resolve().then(() => setRuns(stored))
    for (const item of stored.slice(0, 10)) {
      void azoa.workflow.getRunStatus(item.runId).then((result) => {
        if (isOk(result)) setStatuses((current) => ({ ...current, [item.runId]: result.value.status }))
      })
    }
  }, [userId, view.kind])

  if (error) return <ErrorBanner message={error} onRetry={() => void load()} />
  if (!templates) return <LoadingSkeleton />

  if (view.kind === 'template') {
    return (
      <TemplateRunner
        key={`${view.template.templateId}:${view.runId ?? 'new'}`}
        template={view.template}
        userId={userId}
        initialRunId={view.runId}
        onBack={() => setView({ kind: 'gallery' })}
      />
    )
  }

  return (
    <div className="flex flex-col gap-6">
      {templates.length === 0 ? (
        <p className="text-sm text-muted-foreground">No templates are available yet.</p>
      ) : (
        <TemplateGallery
          templates={templates}
          facts={{ walletCount }}
          onUse={(template) => setView({ kind: 'template', template })}
          onStartFromScratch={onStartFromScratch}
        />
      )}
      {community.length > 0 && (
        <section aria-label="Community" className="flex flex-col gap-2">
          <h3 className="text-sm font-semibold">Community</h3>
          <TemplateGallery
            label="Community workflows"
            templates={community}
            facts={{ walletCount }}
            onUse={(template) => setView({ kind: 'template', template })}
          />
        </section>
      )}
      <section aria-label="Your runs" className="flex flex-col gap-2">
        <h3 className="text-sm font-semibold">Your runs</h3>
        {runs.length === 0 ? (
          <p className="text-sm text-muted-foreground">Runs you start from a template appear here.</p>
        ) : (
          <ul className="divide-y rounded-lg border text-sm">
            {runs.map((item) => {
              const template = [...templates, ...community].find((candidate) => candidate.templateId === item.templateId)
              const status = statuses[item.runId]
              return (
                <li key={item.runId}>
                  <button
                    type="button"
                    disabled={!template}
                    onClick={() => template && setView({ kind: 'template', template, runId: item.runId })}
                    className="flex w-full items-center gap-3 px-3 py-2 text-left hover:bg-accent/50"
                  >
                    <span className="font-medium">{item.name}</span>
                    {status && <Badge variant="outline">{plainStatus(status).word}</Badge>}
                    <span className="ml-auto text-xs text-muted-foreground">{new Date(item.startedAt).toLocaleString()}</span>
                  </button>
                </li>
              )
            })}
          </ul>
        )}
      </section>
    </div>
  )
}
