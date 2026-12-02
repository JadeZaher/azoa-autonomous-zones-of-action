import Link from 'next/link'
import { LegalSection } from '@/components/landing/legal'
import { CodeBlock, DevDocsPage } from './_components/docs-page'

const SDK_SNIPPET = `import { AzoaClient, isOk } from "azoa-sdk"

const azoa = new AzoaClient({
  apiUrl: process.env.AZOA_API_URL!,
  apiKey: process.env.AZOA_API_KEY!,
})

// 1. Create the workflow from a template body (see Templates).
const created = await azoa.api.createAction(templateBody)
if (!isOk(created)) throw new Error(created.error.message)
const actionId = created.value.id

// 2. Check it, then publish it.
await azoa.api.validateActionDag(actionId)
await azoa.api.publishAction(actionId)

// 3. Preview what it will do, then start it with your consent.
const preview = await azoa.workflow.previewRun(actionId)
if (!isOk(preview)) throw new Error(preview.error.message)
const run = await azoa.workflow.startWorkflow(actionId, {
  idempotencyKey: "invoice-demo-1", // save this before you send it
  acknowledgeEconomicEffects: true,
  expectedPublishedHash: preview.value.publishedVersionHash,
})`

export default function DevelopersQuickstartPage() {
  return (
    <DevDocsPage
      path="/developers"
      eyebrow="DEVELOPERS"
      title="Your first workflow in five minutes."
      lede="Describe a money process as steps, check it, and run it on the test network. Nothing here has real value."
    >
      <LegalSection kicker="01 — IN THE BUILDER" title="Start from a template.">
        <ol>
          <li>Sign in to your AZOA site and open <strong>Actions</strong>.</li>
          <li>Pick <strong>Invoice and part payment</strong>. It opens an invoice, records a payment and reads what is still owed.</li>
          <li>Press <strong>Preview</strong>, read what it will do, then <strong>Start</strong>.</li>
          <li>Open the run and read each step&apos;s result.</li>
        </ol>
        <p>To change a template or build your own you need Developer access: request it on the <a href="/developer-access">Developer access</a> page.</p>
      </LegalSection>

      <LegalSection kicker="02 — FROM CODE" title="Use an API key and the SDK.">
        <ol>
          <li>On the <a href="/developer-access">Developer access</a> page create a key with the <code>dapp:develop</code> and <code>action:execute</code> scopes and a short lifetime. It is shown once.</li>
          <li>Put it in your own terminal: set <code>AZOA_API_KEY</code> and <code>AZOA_API_URL</code>. Never paste a key into a chat or commit it.</li>
          <li>Install the SDK with <code>npm install azoa-sdk</code> and run this.</li>
        </ol>
        <CodeBlock>{SDK_SNIPPET}</CodeBlock>
        <p>
          <code>templateBody</code> is a workflow body. Ready-made ones for every <Link href="/developers/templates">template</Link> are in <code>devkit/plugin/skills/azoa-template-walkthroughs/references/templates.md</code> in the repository. The idempotency key makes a lost response safe to retry: send the same key and nothing else changed, and you get the same run instead of a second one.
        </p>
      </LegalSection>
    </DevDocsPage>
  )
}
