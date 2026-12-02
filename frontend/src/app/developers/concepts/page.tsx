import { LegalSection } from '@/components/landing/legal'
import { DevDocsPage } from '../_components/docs-page'

export default function DevelopersConceptsPage() {
  return (
    <DevDocsPage
      path="/developers/concepts"
      eyebrow="CONCEPTS"
      title="Five ideas, and what is left out."
      lede="A workflow is a list of steps that run one after another. Everything else follows from that."
    >
      <LegalSection kicker="01 — THE PARTS" title="Steps, connections, runs.">
        <ul>
          <li><strong>Step.</strong> One thing the workflow does: open a ledger, record a payment, read a balance, check a condition, write a record, or pause.</li>
          <li><strong>Connection.</strong> The line from a step to the next one. A step has one next step.</li>
          <li><strong>Entry and last steps.</strong> The first step is marked Entry; every last step is marked Terminal.</li>
          <li><strong>Publish.</strong> The server checks the whole workflow. Only a published workflow can be started.</li>
          <li><strong>Run.</strong> One start of a published workflow. It belongs to whoever started it and keeps going after a restart.</li>
        </ul>
      </LegalSection>

      <LegalSection kicker="02 — PASSING RESULTS" title="Steps read earlier steps by name.">
        <p>
          A step can use a result from an earlier step: the ledger a payment is recorded against comes from the step that opened it. You refer to it by the earlier step&apos;s name, which is why names must be unique. A step may only read a step that is certain to have run before it.
        </p>
      </LegalSection>

      <LegalSection kicker="03 — BRANCHING AND WAITING" title="One yes or no, and three kinds of pause.">
        <p>
          To choose between two outcomes, use a check step. When the check fails, its one recovery step runs instead of the next step. If a step fails and has no recovery step, every step after it is skipped.
        </p>
        <p>
          A pause can wait for you to press Continue, for an outside signal with a name you choose, or for a number of seconds.
        </p>
      </LegalSection>

      <LegalSection kicker="04 — SAFETY" title="Test network, preview, consent, retry.">
        <ul>
          <li>The hosted AZOA site is a test network. Nothing on it has real value and accounts may be reset.</li>
          <li>Before a start, read the preview of what the workflow will do and acknowledge it. Consent is tied to that exact published version.</li>
          <li>Send an idempotency key with every start and save it first. Retrying with the same key cannot start a second run.</li>
        </ul>
      </LegalSection>

      <LegalSection kicker="05 — LEFT OUT FOR NOW" title="What the engine does not do.">
        <ul>
          <li><strong>Inputs at run time.</strong> Amounts are fixed in the workflow. Make one workflow per amount.</li>
          <li><strong>Loops.</strong> Repeat a pair of steps by writing it out again.</li>
          <li><strong>Parallel branches.</strong> Put the steps in order.</li>
          <li><strong>A deadline that races a wait.</strong> A pause waits for one thing, so there is no refund on timeout.</li>
          <li><strong>Arithmetic.</strong> Work out percentages yourself and type the amounts.</li>
          <li><strong>Moving money between wallets.</strong> The ledger steps record facts; they do not transfer funds.</li>
        </ul>
      </LegalSection>
    </DevDocsPage>
  )
}
