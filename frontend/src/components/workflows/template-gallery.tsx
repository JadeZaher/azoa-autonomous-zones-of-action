'use client'

import Link from 'next/link'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { needLabel, unmetNeeds, type MemberFacts, type WorkflowTemplate } from './template-model'

interface TemplateGalleryProps {
  templates: WorkflowTemplate[]
  facts: MemberFacts
  onUse: (template: WorkflowTemplate) => void
  /** Omit to hide the "Start from scratch" button (the community list sits under the system templates). */
  onStartFromScratch?: () => void
  label?: string
}

/** What a new member sees first: ready-made workflows to run, and a way to build one from nothing. */
export function TemplateGallery({ templates, facts, onUse, onStartFromScratch, label = 'Workflow templates' }: TemplateGalleryProps) {
  return (
    <section aria-label={label} className="flex flex-col gap-3">
      <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
        {templates.map((template) => {
          const unmet = unmetNeeds(template, facts)
          const blocked = unmet.length > 0 || Boolean(template.unavailable)
          return (
            <article key={template.templateId} aria-label={template.name} className="flex flex-col gap-3 rounded-lg border bg-card p-4">
              <div className="flex items-start justify-between gap-2">
                <h3 className="text-sm font-semibold">{template.name}</h3>
                <Badge variant={template.community ? 'secondary' : 'outline'}>{template.community ? 'Community' : template.complexity}</Badge>
              </div>
              <p className="text-sm text-muted-foreground">{template.outcome}</p>
              {template.community && <p className="text-xs text-muted-foreground">Shared by a member and not reviewed by operators. By {template.community.author}</p>}
              <p className="text-xs text-muted-foreground">
                {template.nodes.length} steps
                {template.needs.length > 0 ? ` · Needs: ${template.needs.map(needLabel).join(', ')}` : ' · Needs nothing else'}
              </p>
              {template.unavailable && <p className="text-xs text-amber-700 dark:text-amber-300">{template.unavailable}</p>}
              {unmet.map((item) => (
                <p key={item.need} className="text-xs text-amber-700 dark:text-amber-300">
                  {item.sentence}{' '}
                  {item.fix && <Link href={item.fix.href} className="font-medium underline underline-offset-2">{item.fix.label}</Link>}
                </p>
              ))}
              <Button
                size="sm"
                className="mt-auto"
                disabled={blocked}
                aria-label={`${template.community ? 'Use workflow' : 'Use template'} ${template.name}`}
                onClick={() => onUse(template)}
              >
                {template.community ? 'Use workflow' : 'Use template'}
              </Button>
            </article>
          )
        })}
      </div>
      {onStartFromScratch && (
        <div>
          <Button variant="outline" onClick={onStartFromScratch}>Start from scratch</Button>
        </div>
      )}
    </section>
  )
}
