import Link from 'next/link'
import { LegalDocument } from '@/components/landing/legal'

const REPO = 'https://github.com/JadeZaher/azoa-autonomous-zones-of-action/blob/2a9b101d691d58d61f47f69677b057735254f5da'

const SOURCES = [
  { label: 'Stripe API reference, “Idempotent requests”', href: 'https://docs.stripe.com/api/idempotent_requests' },
  {
    label: 'FedNow Service Operating Procedures, Version 3.2, June 2025, “Duplicate Messages”',
    href: 'https://www.frbservices.org/wp-content/uploads/062425-fednow-service-operating-procedures.pdf',
  },
  { label: 'AZOA code: the saved request key in the browser', href: `${REPO}/frontend/src/lib/persisted-request-key.ts` },
  { label: 'AZOA code: the payout top-up screen that uses it', href: `${REPO}/frontend/src/app/(dashboard)/payout-balance/page.tsx` },
  { label: 'AZOA code: the top-up endpoint and its request key', href: `${REPO}/Services/Fiat/OffRamp/TenantPayoutBalanceController.cs` },
  { label: 'AZOA code: admitting a workflow run under a key', href: `${REPO}/Managers/ActionManager.cs#L1728-L1741` },
  { label: 'AZOA code: the run panel and its start key', href: `${REPO}/frontend/src/components/action-builder/run-panel.tsx` },
]

export default function NumberYourReceiptsPage() {
  return (
    <LegalDocument
      eyebrow="NOTE · 29 NOVEMBER 2026"
      title="Number your receipts: retrying a payment without paying twice"
      lede="A frozen screen after you press Pay does not say whether the payment happened. The safe second click is one the receiving side can recognise as the same request, the way a numbered receipt makes a duplicate visible."
    >
      <section className="az-arch-section">
        <div className="az-arch-grid">
          <div className="az-kicker">ESSAY</div>
          <div className="az-arch-body">
            <p>
              Imagine a receipt book with a printed number on every stub. You write stub 0412 for a member’s annual dues, and a minute later you cannot remember whether you finished it. You do not write a fresh receipt. You look for 0412. If it is there, the dues are recorded and you stop. If it is not, you write it. The number turns “did I already do this?” into a question with an answer.
            </p>
            <p>
              This applies to any payment system, AZOA or not. If you look after shared money for a co-op, a fund or a small shop, the question to put to a system is not “does it retry?” but “what tells it that the second attempt is the first one again?”
            </p>

            <h2 className="az-arch-h2">What the numbered book gets right</h2>
            <p>
              Three habits make the book work. The number exists before the money moves: the stub arrives already numbered, and you do not invent the number afterwards. The same number means the same event, so looking up 0412 is a check, not a new act. And a changed amount under an old number is visible: if 0412 says 40 and someone now wants it to say 60, everyone can see they are editing a record rather than making a new one.
            </p>
            <p>
              A system that retries without a number has none of those habits. It cannot tell a nervous second click from two members who each, legitimately, pay the same 40.
            </p>

            <h2 className="az-arch-h2">Where the comparison breaks</h2>
            <p>
              A paper book cannot refuse a duplicate stub. Nothing stops you writing 0412 twice, or writing 0412 for 40 on Monday and 0412 for 60 on Friday. The book depends on your discipline and on someone reading it at month end. Software that uses a request key has to do the refusing itself: hand back the answer to the first request, or turn the second one down. Which details count as “the same request” is a design choice, and it differs from system to system. The book also sits in your drawer, while the number in an app lives in a browser or on a server, and where it is kept decides what happens when you switch device.
            </p>

            <h2 className="az-arch-h2">Two valid ways to handle a repeat</h2>
            <p>
              Stripe’s API reference says that, for its version 1 API, Stripe saves the status code and body of the first request made with a given idempotency key and returns that saved response to retries. It saves a result only once execution of the endpoint begins, so a request that fails validation can be retried. It also says Stripe compares the incoming parameters with those of the original request and returns an error if they differ. Its version 2 API behaves differently: retries do not repeat successful operations, and Stripe retries failed or partly failed work to completion where it can.
            </p>
            <p>
              FedNow’s operating procedures take another route. Participants must use a unique message ID, and the service rejects a message that does not have one. A participant that is unsure of a message’s status after the payment timeout should first ask for its status. If no message is found and the participant wants to resend, it should use a new unique message ID.
            </p>
            <p>
              Both are valid designs; they differ in what the sender must do next. When you evaluate a system, find out which one it uses. Our <Link href="/workflows/settle-once">settle-once guide</Link> sets the two side by side.
            </p>

            <h2 className="az-arch-h2">What AZOA does today</h2>
            <p>
              The web app’s screen for topping up an organization’s payout balance saves the payment’s number in your browser before it sends anything. Press the button again for the same amount and the saved number is reused, so the second press resumes the first payment instead of starting another. If you type a different amount while an earlier attempt is still unresolved, the screen stops and asks whether to resume the old one or drop it. The number is forgotten when the answer is final or when you choose to discard it, and the screen warns that a payment page you already completed still counts.
            </p>
            <p>
              Two limits. The number lives in one browser, so a different browser, or cleared storage, has no stub to look up. And this screen depends on card payments, which are designed but not enabled on the hosted site. The hosted site runs simulated payloads, real-value routes are off, a bank route is designed rather than enabled, and self-registration is closed by configuration, so there is no account to open. Today this is something to read, not something to click through.
            </p>

            <h3>For developers</h3>
            <p>
              <strong>Top-up screen, browser side.</strong> The key is a random UUID saved in local storage under the screen and the signed-in user, with the amount. It is cleared on a final state (a checkout intent that is complete, failed or expired, or settlement reported as funds applied or payment failed), on a 400, 403, 404 or 422, on a “payments not configured” refusal, or when you discard it. A dropped connection, a 401, a 409, a 429 or a server error keeps it, because the request may have gone through.
            </p>
            <p>
              <strong>Top-up, server side.</strong> The endpoint takes a request key of 1 to 128 characters, and the same key resumes the same top-up. The key is combined with the tenant’s identity to form the admission key for the checkout. A finished or expired checkout answers with a typed 409.
            </p>
            <p>
              <strong>Workflow start, a separate path.</strong> Starting a workflow run needs a caller-supplied key, not empty and at most 200 characters. AZOA derives the run’s identity from the action, the user, the acting organization and the key, so changing any of those starts a different run. Send the same start request again and you get the run that was already admitted. Reuse the key with a different economic acknowledgement or a different published version of the workflow and it is refused as conflicting. A different action, user or organization simply starts a different run. A workflow start carries no amount.
            </p>
            <p>
              The scope of the protection is on one deployment, for a run admitted under one key. Steps inside a run have identities derived from the run, not keys you supply. And the key does not protect every other control in the app: resuming a paused run from the run panel, for example, generates a fresh key on each click. The top-up and workflow-start paths do not share a key store or a rule.
            </p>

            <h2 className="az-arch-h2">Questions to ask any system</h2>
            <ul>
              <li>Who makes the number, you or the system, and is it saved before the request leaves?</li>
              <li>What does a repeat get back: the first answer, or a refusal?</li>
              <li>What happens when the same number arrives with a different amount?</li>
              <li>What counts as a final answer, after which the number can be dropped?</li>
              <li>Where is the number kept, and what happens on another device?</li>
              <li>Does the protection cover each step, or only the admission of the whole job?</li>
            </ul>
            <p>
              Bring those to a vendor, to your committee, or to your own bookkeeping routine. The answers matter more than the product name.
            </p>

            <h2 className="az-arch-h2">Related reading</h2>
            <ul>
              <li>
                <Link href="/workflows/idempotent-requests">Safe retries across networks</Link>
              </li>
              <li>
                <Link href="/workflows/settle-once">Settle once</Link>
              </li>
              <li>
                <Link href="/notes/settle-once-or-not-at-all">A retried step should settle once, or not at all</Link>
              </li>
              <li>
                <Link href="/workflows">All guides</Link>
              </li>
            </ul>
            <h2 className="az-arch-h2">Sources</h2>
            <ul>
              {SOURCES.map((source) => (
                <li key={source.href}>
                  <a href={source.href}>{source.label}</a>
                </li>
              ))}
            </ul>
          </div>
        </div>
      </section>
    </LegalDocument>
  )
}
