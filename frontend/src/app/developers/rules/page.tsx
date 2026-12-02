import { LegalSection } from '@/components/landing/legal'
import { DevDocsPage } from '../_components/docs-page'
import { RULES, RulesList } from '../_components/generated-tables'

const publishCount = RULES.filter((rule) => rule.kind === 'publish').length
const runCount = RULES.length - publishCount

export default function DevelopersRulesPage() {
  return (
    <DevDocsPage
      path="/developers/rules"
      eyebrow="RULES"
      title="What the server checks."
      lede={`${publishCount} rules are checked when you publish and ${runCount} describe how a run behaves. This page is generated from the server's own rules.`}
    >
      <LegalSection kicker="01 — PUBLISH" title="Before it can run.">
        <p>A workflow that breaks one of these cannot be published. Match the server&apos;s message to find the rule.</p>
        <RulesList kind="publish" />
      </LegalSection>
      <LegalSection kicker="02 — RUN" title="While it runs.">
        <p>These are not publish errors. They explain what a run does.</p>
        <RulesList kind="run" />
      </LegalSection>
    </DevDocsPage>
  )
}
