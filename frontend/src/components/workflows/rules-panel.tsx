'use client'

import { useState } from 'react'
import { WORKFLOW_RULES } from './rules'

/** Always-reachable reference of the rules the server enforces; the text comes from workflow-rules.json, which a test ties to the validators. */
export function RulesPanel() {
  const [open, setOpen] = useState(false)
  const checked = WORKFLOW_RULES.filter((rule) => rule.kind === 'publish')
  const guaranteed = WORKFLOW_RULES.filter((rule) => rule.kind === 'run')

  return (
    <div className="flex flex-col gap-2">
      <button
        type="button"
        aria-expanded={open}
        aria-controls="workflow-rules"
        onClick={() => setOpen((value) => !value)}
        className="self-start rounded-md border px-3 py-1.5 text-sm font-medium transition-colors hover:bg-accent"
      >
        {open ? 'Hide rules for building workflows' : 'Rules for building workflows'}
      </button>
      {open && (
        <section id="workflow-rules" aria-label="Rules for building workflows" className="grid gap-4 rounded-lg border bg-card p-4 text-sm md:grid-cols-2">
          <div>
            <h3 className="mb-1 font-semibold">Checked before a workflow can be published</h3>
            <p className="mb-2 text-xs text-muted-foreground">If one is broken, the builder names the step and shows this sentence.</p>
            <ul className="space-y-2">
              {checked.map((rule) => (
                <li key={rule.id}><span className="font-medium">{rule.title}.</span> {rule.sentence}</li>
              ))}
            </ul>
          </div>
          <div>
            <h3 className="mb-1 font-semibold">Guaranteed while it runs</h3>
            <p className="mb-2 text-xs text-muted-foreground">Amounts are whole cents, so 12000 is 120.00.</p>
            <ul className="space-y-2">
              {guaranteed.map((rule) => (
                <li key={rule.id}><span className="font-medium">{rule.title}.</span> {rule.sentence}</li>
              ))}
            </ul>
          </div>
        </section>
      )}
    </div>
  )
}
