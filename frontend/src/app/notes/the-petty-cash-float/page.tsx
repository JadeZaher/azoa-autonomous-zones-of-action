import Link from 'next/link'
import { LegalDocument } from '@/components/landing/legal'

const REPO = 'https://github.com/JadeZaher/azoa-autonomous-zones-of-action/blob/2a9b101d691d58d61f47f69677b057735254f5da'

const SOURCES = [
  { label: 'AZOA code: the 15-minute lifetime', href: `${REPO}/Managers/TenantManager.cs#L20-L21` },
  { label: 'AZOA code: working out which scopes the credential carries', href: `${REPO}/Managers/TenantManager.cs#L270-L335` },
  { label: 'AZOA code: the issuing endpoint and its switch', href: `${REPO}/Controllers/TenantController.cs#L213-L226` },
  { label: 'AZOA code: the checks run on every request that presents one', href: `${REPO}/Services/Consent/DelegatedChildCredentialGate.cs` },
  { label: 'AZOA code: the only endpoints that accept one today', href: `${REPO}/Controllers/DeploymentsController.cs` },
  { label: 'AZOA notes on delegated child credentials', href: `${REPO}/Services/Consent/AGENTS.md` },
  { label: 'AZOA default configuration, where the feature is switched off', href: `${REPO}/appsettings.json` },
]

export default function PettyCashFloatPage() {
  return (
    <LegalDocument
      eyebrow="NOTE · 29 NOVEMBER 2026"
      title="The petty-cash float: giving an app fifteen minutes of permission"
      lede="An app acting for a user should hold a small permission for one job, and it should expire. Here is what to ask of any system that offers that, and where AZOA stands today."
    >
      <section className="az-arch-section">
        <div className="az-arch-grid">
          <div className="az-kicker">ESSAY</div>
          <div className="az-arch-body">
            <p>
              Someone is covering your till for an hour. You could hand over the safe’s combination. You hand over a tin with forty dollars in it and a note saying what it is for. If something goes wrong, the most that can go wrong is forty dollars. That is a petty-cash float: small, for one purpose, and it ends when the shift does.
            </p>
            <p>
              If you build a product that calls another service on your users’ behalf, the question to put to that service is what your app holds while it works: the user’s whole account, or a float.
            </p>

            <h2 className="az-arch-h2">What the float gets right</h2>
            <p>
              A good float has four properties. It is small: you decide the amount before you hand it over. It is for a purpose: the tin is for the delivery driver’s change, not for the rent. It is short: it comes back at the end of the shift. And it is counted: someone can tell exactly what was in it and what is missing. Translate the first three to software and you get a credential with a narrow scope, a short life, and a ceiling set by someone other than the app. The fourth, counting, is a separate question to ask of any system: can you see what the credential did?
            </p>

            <h2 className="az-arch-h2">Where the comparison breaks</h2>
            <p>
              A float is money. A credential is a permission, and it holds no funds. That matters in three ways.
            </p>
            <ul>
              <li>
                A float’s size caps the loss. A short life caps only the time. Within its fifteen minutes an app can repeat whatever its scopes allow, as often as it likes. Spending caps for delegated credentials are a plan, not something AZOA enforces today.
              </li>
              <li>
                A float is handed back and counted. A credential is never counted back. It expires, and it can be cut off early.
              </li>
              <li>
                Cash cannot be in two tins at once. A credential can be copied by anything that can read it, which is why a short life and an early cut-off matter.
              </li>
            </ul>

            <h2 className="az-arch-h2">What AZOA does today</h2>
            <p>
              This feature is off in the default configuration and in production until its review sweep passes. A deployment with it off answers the issuing request with a 503. The rest of this section describes what the code does when it is switched on, and says nothing about any particular deployment’s setting.
            </p>
            <p>
              <strong>Issuing.</strong> An organization account (a tenant) that holds an API key with the provisioning scope can ask for a child credential for one of its users, through <code>POST /api/tenant/users/{'{id}'}/credential</code>. The credential lives for 15 minutes. Today the only endpoints that accept a child credential are the app-deployment endpoints: managing deployments, and signing contract deployments, contract calls and Solana-account actions.
            </p>
            <p>
              <strong>What it carries.</strong> The scopes on the credential are the overlap of four things: the scopes of the organization’s key, the scopes the user has actually granted to that organization, the scopes the request asked for, and the scopes that some endpoint is willing to accept from a delegated credential at all. The provisioning scope is never passed down, and a scope tied to a user’s role is included only while the user holds that role. If there is no live grant from the user, or the overlap is empty, issuing is refused as a 404 “no such user”. The credential’s scopes can never exceed what the user allowed and the organization holds. One trap: if the request names no scopes, you get the whole overlap, not nothing.
            </p>
            <p>
              <strong>Checked on every use.</strong> The fifteen minutes is a ceiling, not the only protection. Each request that presents a child credential is checked again. The deployment’s switch must still be on. The endpoint must accept delegated credentials and the credential must carry its scope. The issuing organization must still be active. The API key that issued it must still be active, unrevoked, unexpired and still carry that scope. The user must still be active, their current role must still grant any role-bound scope, and they must still have a live grant to that organization covering the scope. A demotion stops the credential on its next request. A refusal fails authentication with a 401. So when a user withdraws a grant, or the organization revokes or rotates the key, the credential stops working on its next request rather than at its natural expiry.
            </p>
            <p>
              <strong>A door, with a second lock.</strong> A scope on a child credential only opens the door to an endpoint. Signing actions on a deployment also need the matching signing scope on the credential and a live grant from the user for that scope, checked when the effect is recorded.
            </p>
            <p>
              <strong>Limits.</strong> There are no per-credential spending caps; delegation with caps is a plan. The hosted site runs simulated payloads, real-value routes are off, and self-registration is closed by configuration, so there is nothing for you to sign up for today. You can read the code and the guides.
            </p>

            <h2 className="az-arch-h2">Questions to ask any system</h2>
            <ul>
              <li>How long does a delegated credential live, and can I cut it off sooner?</li>
              <li>What does it carry, and who sets the ceiling: the app, the organization, or the user?</li>
              <li>Is the user’s consent checked only when the credential is issued, or on every use?</li>
              <li>If the user withdraws consent, or I revoke the key that issued it, when does it stop working?</li>
              <li>
                Does the limit cover time only, or also amount and count? If a vendor cannot answer this, assume the answer is “time only” and design your own limits around that.
              </li>
              <li>What does a refusal look like to my code, and can I see what the credential did?</li>
            </ul>

            <h2 className="az-arch-h2">Designing your own side of it</h2>
            <p>
              These are this note’s recommendations, not AZOA’s rules. Send an explicit scope list when you ask for a credential, because if you send none you get everything in the overlap. Ask for the narrowest scope the job needs. Treat a refusal in the middle of a job as the signal to stop and ask again: in AZOA a refused child credential fails authentication with a 401, and retrying in a loop will not change the user’s mind. Keep the credential in memory for the length of the job instead of storing it. And enforce amount and count limits yourself until the system you rely on offers them, so that a fifteen-minute permission cannot become fifteen minutes of unbounded activity.
            </p>

            <h2 className="az-arch-h2">Related reading</h2>
            <ul>
              <li>
                <Link href="/workflows/least-privilege">Least privilege</Link>
              </li>
              <li>
                <Link href="/workflows/consent-records">Consent records</Link>
              </li>
              <li>
                <Link href="/workflows/consent-withdrawal">Consent withdrawal</Link>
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
