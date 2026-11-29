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
              That is the whole idea behind retrying a payment without paying twice, and it is useful whether or not you ever touch AZOA. If you look after shared money for a co-op, a fund or a small shop, the question to put to any payment system is not “does it retry?” but “what tells it that the second attempt is the first one again?” This note uses the receipt book as a comparison, says where the comparison fails, and then describes, with sources, what AZOA does about it today.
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
              A paper book cannot refuse a duplicate stub. Nothing stops you writing 0412 twice, or writing 0412 for 40 on Monday and 0412 for 60 on Friday. The book depends on your discipline and on someone reading it at month end. Software that uses a request key has to do the refusing itself: hand back the answer to the first request, or turn the second one down. The book also sits in your drawer, while the number in an app lives in a browser or on a server, and where it is kept decides what happens when you switch device.
            </p>

            <h2 className="az-arch-h2">Two honest ways to handle a repeat</h2>
            <p>
              Stripe’s API reference says that, for its version 1 API, Stripe saves the status code and body of the first request made with a given idempotency key and returns that saved response to retries. It also says Stripe compares the incoming parameters with those of the original request and returns an error if they differ.
            </p>
            <p>
              FedNow’s operating procedures take another route. Participants must use a unique message ID, and the service rejects a message that does not have one. A participant that is unsure of a message’s status after the payment timeout should first ask for its status. Only if the message is not found should it resend, with a new unique message ID.
            </p>
            <p>
              Neither rule is more correct. They are two answers to the same question: replay the first answer, or ask what happened before sending again. When you evaluate a system, find out which one it uses. Our <Link href="/workflows/settle-once">settle-once guide</Link> sets the two side by side.
            </p>

            <h2 className="az-arch-h2">What AZOA does today</h2>
            <p>
              Two places in AZOA’s code show the receipt book at work. Both have limits worth knowing.
            </p>
            <p>
              <strong>In the browser.</strong> The web app’s screen for topping up an organization’s payout balance creates a random key for each request and saves it in the browser’s local storage before the request is sent. The saved entry is kept per screen and per signed-in user, together with the amount. Press the button again for the same amount and the saved key is reused. Enter a different amount while an earlier attempt is unresolved and the screen does not quietly replace the key. It shows the unresolved request and asks you to resume or discard it.
            </p>
            <p>
              The key is forgotten only when the answer is definite: the payment reached a final state (complete, failed or expired), or the refusal was a 400, 403, 404 or 422. A dropped connection, a 401, a 409, a 429 or a server error keeps the key, because the request may have gone through. The limit is one the paper book shares: the key lives in one browser, so a different browser, or cleared storage, has no stub to look up.
            </p>
            <p>
              <strong>On the server.</strong> Starting a workflow run needs a caller-supplied key, not empty and at most 200 characters. AZOA derives the run’s identity from the action, the user, the acting organization and that key. Send the same start request again and you get the run that was already admitted. Reuse the key for a different request and it is refused as conflicting with the request already admitted.
            </p>
            <p>
              That is the whole scope of the promise: on one deployment, for a run admitted under one key. The steps inside a run have identities derived from the run, not keys you supply. And the key does not protect every other control in the app. Resuming a paused run from the run panel, for example, generates a fresh key on each click.
            </p>
            <p>
              Plainly: this is a demonstration. The hosted site runs simulated payloads, real-value routes are off, card payments and a bank route are designed rather than enabled, and self-registration is closed by configuration, so there is no account to open. The payout top-up depends on card payments, so today that code is something to read rather than something to click through.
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
