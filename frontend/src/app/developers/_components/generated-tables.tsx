import rulesData from '../_generated/rules.json'
import templatesData from '../_generated/templates.json'
import promptsData from '../_generated/prompts.json'

// Renders the generated data under _generated/ (see devkit/AGENTS.md §single-source); nothing here is hand-listed.

export type Rule = {
  kind: string
  id: string
  title: string
  sentence: string
  sample?: string
  fix: string | null
  taughtBy: string[]
}

export type Template = {
  id: string
  name: string
  outcome: string
  complexity: string
  situation: string
  financialEvents: string[]
  adapt: string[]
  limits: string | null
  steps: { name: string; label: string; nodeType: string; does: string; waitsFor: string | null; isEntry: boolean; isTerminal: boolean }[]
}

export type Prompt = { id: string; title: string; text: string }

export const RULES: Rule[] = rulesData.rules as Rule[]
export const TEMPLATES: Template[] = templatesData.templates as Template[]
export const PROMPTS: Prompt[] = promptsData.prompts

const templateName = (id: string) => TEMPLATES.find((template) => template.id === id)?.name ?? id

/** One block per rule of a kind: sentence, the server's message for publish rules, and the fix. */
export function RulesList({ kind, rules = RULES }: { kind: 'publish' | 'run'; rules?: Rule[] }) {
  return (
    <div>
      {rules.filter((rule) => rule.kind === kind).map((rule) => (
        <div className="az-dev-rule" key={rule.id} id={rule.id}>
          <h3>{rule.title}</h3>
          <p>{rule.sentence}</p>
          {rule.sample ? <p>The server says: <code>{rule.sample}</code></p> : null}
          {rule.fix ? <p><strong>Fix:</strong> {rule.fix}</p> : null}
          {rule.taughtBy.length ? <p>Worked in: {rule.taughtBy.map(templateName).join(', ')}.</p> : null}
        </div>
      ))}
    </div>
  )
}

/** One walkthrough per template: what it models, its steps in order, how to adapt it. */
export function TemplateWalkthroughs({ templates = TEMPLATES }: { templates?: Template[] }) {
  return (
    <div>
      {templates.map((template) => (
        <article className="az-dev-template" key={template.id} id={template.id}>
          <h3>
            {template.name}
            <span className="az-dev-level">{template.complexity}</span>
          </h3>
          <p>{template.outcome}</p>
          <p><strong>Example:</strong> {template.situation}</p>
          <p><strong>Steps</strong></p>
          <ol>
            {template.steps.map((step) => (
              <li key={step.name}>
                <strong>{step.label}.</strong> {step.does}
                {step.waitsFor ? ` Waits for: ${step.waitsFor}` : ''}
              </li>
            ))}
          </ol>
          <p><strong>You will see:</strong> {template.financialEvents.join('; ')}.</p>
          <p><strong>Make it yours:</strong> {template.adapt.join(' ')}</p>
          {template.limits ? <p><strong>Limit:</strong> {template.limits}</p> : null}
        </article>
      ))}
    </div>
  )
}

export function PromptList({ prompts = PROMPTS }: { prompts?: Prompt[] }) {
  return (
    <div>
      {prompts.map((prompt) => (
        <div className="az-dev-rule" key={prompt.id}>
          <h3>{prompt.title}</h3>
          <pre className="az-dev-code" tabIndex={0}><code>{prompt.text}</code></pre>
        </div>
      ))}
    </div>
  )
}
