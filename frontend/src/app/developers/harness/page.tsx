import { LegalSection } from '@/components/landing/legal'
import { CodeBlock, DevDocsPage } from '../_components/docs-page'
import { PromptList } from '../_components/generated-tables'

const DEVKIT_FOLDER = 'https://github.com/JadeZaher/azoa-autonomous-zones-of-action/tree/main/devkit'

export default function DevelopersHarnessPage() {
  return (
    <DevDocsPage
      path="/developers/harness"
      eyebrow="HARNESS"
      title="Build a workflow by prompt."
      lede="Install the AZOA plugin in your coding harness, then describe the process you want. The plugin teaches your agent the steps, the rules and the limits."
    >
      <LegalSection kicker="01 — INSTALL" title="Add the plugin.">
        <p>In Claude Code:</p>
        <CodeBlock>{`/plugin marketplace add JadeZaher/azoa-autonomous-zones-of-action\n/plugin install azoa@azoa`}</CodeBlock>
        <p>
          Any other harness: point it at <a href={DEVKIT_FOLDER} target="_blank" rel="noopener noreferrer">the <code>devkit</code> folder</a> and have it read <code>AGENTS.md</code>; the skills are plain markdown.
        </p>
      </LegalSection>

      <LegalSection kicker="02 — SIGN IN" title="Keys stay in your terminal.">
        <ol>
          <li>Run <code>/azoa:login</code>. It tells you what to run in your own terminal and shows an 8-character code. Type that code on the <a href="/devkit-pair">Approve a coding tool</a> page, check the request, and approve it only if you just started it. The key lasts 14 days, works on the test network only, and you can revoke it on the <a href="/api-keys">API Keys</a> page.</li>
          <li>Run <code>/azoa:whoami</code> to see who is signed in and when the key expires.</li>
          <li>Run <code>/azoa:logout</code> when you are done.</li>
        </ol>
        <p>
          The sign-in tools arrive with the AZOA MCP server, which is not released yet. Until then, create a key on the <a href="/developer-access">Developer access</a> page, keep it in your own terminal, and use the SDK as in the <a href="/developers">quickstart</a>. Never paste a key into a chat. If one slips out, revoke it on that page.
        </p>
      </LegalSection>

      <LegalSection kicker="03 — PROMPTS" title="Paste one and go.">
        <p>Each prompt names the skill your agent should load. Replace the parts in angle brackets.</p>
        <PromptList />
      </LegalSection>
    </DevDocsPage>
  )
}
