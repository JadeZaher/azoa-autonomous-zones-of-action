import { LegalSection } from '@/components/landing/legal'
import { DevDocsPage } from '../_components/docs-page'
import { TEMPLATES, TemplateWalkthroughs } from '../_components/generated-tables'

export default function DevelopersTemplatesPage() {
  return (
    <DevDocsPage
      path="/developers/templates"
      eyebrow="TEMPLATES"
      title="Start from one that already works."
      lede={`${TEMPLATES.length} built-in workflows. Each passes every publish check, so copy the closest one and change the amounts and names.`}
    >
      <LegalSection kicker="01 — WALKTHROUGHS" title="Step by step.">
        <p>Amounts are in cents. Run any of them from Actions on the test network, or take its exact body from the repository&apos;s <code>devkit</code> folder.</p>
        <TemplateWalkthroughs />
      </LegalSection>
    </DevDocsPage>
  )
}
