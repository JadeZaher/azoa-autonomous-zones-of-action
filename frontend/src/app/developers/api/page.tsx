import { LegalSection } from '@/components/landing/legal'
import { DevDocsPage } from '../_components/docs-page'

const ROUTES: readonly { method: string; route: string; purpose: string }[] = [
  { method: 'POST', route: '/api/Action', purpose: 'Create a workflow (Draft)' },
  { method: 'POST', route: '/api/Action/{id}/validate', purpose: 'Run the publish checks without publishing' },
  { method: 'POST', route: '/api/Action/{id}/publish', purpose: 'Publish (Draft to Active)' },
  { method: 'POST', route: '/api/Action/{id}/unpublish', purpose: 'Back to Draft, when no run is going' },
  { method: 'GET', route: '/api/Action/{id}/preview', purpose: 'What a start will do, and the version hash' },
  { method: 'POST', route: '/api/Action/{id}/start-workflow', purpose: 'Start a run (Idempotency-Key header)' },
  { method: 'GET', route: '/api/Action/runs/{runId}', purpose: 'Read a run' },
  { method: 'GET', route: '/api/Action/runs/{runId}/execution-state', purpose: 'Read each step of a run' },
  { method: 'POST', route: '/api/Action/runs/{runId}/advance', purpose: 'Continue a run paused for you' },
  { method: 'POST', route: '/api/Action/runs/{runId}/signal', purpose: 'Send a signal to a waiting run' },
  { method: 'GET', route: '/api/Action/templates', purpose: 'List templates' },
  { method: 'PUT', route: '/api/Action/{id}/run-access', purpose: 'Open to everyone, or invite-only' },
]

export default function DevelopersApiPage() {
  return (
    <DevDocsPage
      path="/developers/api"
      eyebrow="API"
      title="The routes behind it all."
      lede="Every AZOA server serves its own interactive reference. These are the routes you will use most."
    >
      <LegalSection kicker="01 — FULL REFERENCE" title="Ask your server.">
        <p>
          Open <code>/swagger</code> on your AZOA server&apos;s API address for every route with its exact request and response. It always matches the version that server runs.
        </p>
        <p>
          Send your API key in the <code>X-Api-Key</code> header. Authoring and publishing need the <code>dapp:develop</code> scope; starting a run needs <code>action:execute</code>.
        </p>
      </LegalSection>

      <LegalSection kicker="02 — WORKFLOW ROUTES" title="Author, publish, run.">
        <table className="az-dev-table">
          <thead>
            <tr><th scope="col">Method</th><th scope="col">Route</th><th scope="col">Use</th></tr>
          </thead>
          <tbody>
            {ROUTES.map((entry) => (
              <tr key={`${entry.method} ${entry.route}`}>
                <td>{entry.method}</td>
                <td><code>{entry.route}</code></td>
                <td>{entry.purpose}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </LegalSection>
    </DevDocsPage>
  )
}
