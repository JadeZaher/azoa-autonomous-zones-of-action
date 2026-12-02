'use client'

import Link from 'next/link'
import { GITHUB, LandingHead, LandingNav, LandingFooter } from '@/components/landing/chrome'
import { HeroDag } from '@/components/landing/hero-dag'

// AZOA landing page — vision-first overview of what you can build with AZOA
// and why it exists. Shared chrome lives in components/landing/chrome.

const DOMAINS = [
  {
    title: 'Financial workflows',
    body: 'Payouts, escrows, grants, settlements. Processes that branch on conditions, wait for the real world, and never lose a step or spend one twice.',
    icon: (
      <svg viewBox="0 0 48 48" width="48" height="48" aria-hidden="true">
        <path d="M6 36 L20 20 L30 28 L42 10" fill="none" stroke="#16120D" strokeWidth="2" />
        <circle cx="42" cy="10" r="4" fill="#C8501E" />
      </svg>
    ),
  },
  {
    title: 'Circular economies',
    body: 'Materials, credits, and obligations that loop. Tracked from first issue to final return — so what goes around genuinely comes around.',
    icon: (
      <svg viewBox="0 0 48 48" width="48" height="48" aria-hidden="true">
        <circle cx="24" cy="24" r="16" fill="none" stroke="#16120D" strokeWidth="2" />
        <path d="M40 24 L44 19 M40 24 L35 20" fill="none" stroke="#C8501E" strokeWidth="2" />
      </svg>
    ),
  },
  {
    title: 'Operational processes',
    body: 'Approvals, procurement, logistics — the everyday choreography of an organization, made durable and auditable instead of ad-hoc.',
    icon: (
      <svg viewBox="0 0 48 48" width="48" height="48" aria-hidden="true">
        <rect x="6" y="20" width="10" height="10" fill="none" stroke="#16120D" strokeWidth="2" />
        <rect x="32" y="8" width="10" height="10" fill="none" stroke="#16120D" strokeWidth="2" />
        <rect x="32" y="32" width="10" height="10" fill="#C8501E" />
        <path d="M16 25 L32 13 M16 25 L32 37" stroke="#16120D" strokeWidth="2" />
      </svg>
    ),
  },
  {
    title: 'Grants and bounties',
    body: 'Applications, milestones, payouts — funding that releases only when the work is verified, and refunds when it is not.',
    icon: (
      <svg viewBox="0 0 48 48" width="48" height="48" aria-hidden="true">
        <path d="M24 6 L42 24 L24 42 L6 24 Z" fill="none" stroke="#16120D" strokeWidth="2" />
        <circle cx="24" cy="24" r="5" fill="#C8501E" />
      </svg>
    ),
  },
]

const PRIMITIVES = [
  {
    tag: 'IDENTITY',
    title: 'A user you actually own',
    body: 'Apps act for you only with consent you can see — and revoke — at any moment.',
  },
  {
    tag: 'ACTIONS',
    title: 'Durable graphs of action',
    body: 'They wait, resume, and reconcile against reality before acting. On one deployment, under one key, a retried step settles once, or not at all.',
  },
  {
    tag: 'HOLONS',
    title: 'Value as nested wholes',
    body: 'Credits, rights, units, things — anything that can be held, split, and moved.',
  },
  {
    tag: 'RAILS',
    title: 'Networks and fiat, one seam',
    body: "A step doesn't care where it settles. Digital networks are supported today; a bank or fiat route is designed behind the same door but not enabled.",
  },
  {
    tag: 'BUNDLES',
    title: 'Whole apps, generated',
    body: 'Action graph bundles scaffold new products on top of identity and actions. Nobody rebuilds the plumbing.',
  },
]

const TRUST = [
  { label: 'EXACTLY ONCE', body: 'On one deployment, a retried step under the same key settles once, or not at all.' },
  { label: 'FAIL CLOSED', body: "Anything that can't be verified is refused — not waved through." },
  { label: 'RECONCILE, NEVER GUESS', body: 'The engine re-checks the real world before every irreversible move.' },
  { label: 'ESCALATE TO A HUMAN', body: 'Genuinely ambiguous decisions are surfaced to an operator — never faked.' },
]

export default function Home() {
  return (
    <div className="azoa-landing">
      <LandingHead />
      <LandingNav />

      <header className="az-hero">
        <HeroDag ink="#16120D" accent="#C8501E" speed={1} density={1} />
        <div className="az-hero-fade" />
        <div className="az-hero-content">
          <div className="az-eyebrow">AUTONOMOUS ZONES OF ACTION</div>
          <h1 className="az-h1">
            One engine.{" "}
            <br />
            Every kind of&nbsp;economy.
          </h1>
          <div className="az-hero-row">
            <p className="az-hero-lede">
              AZOA models financial workflows, circular economies, operational processes, and grant programs as living graphs of action. Built from the same primitives. Interoperable by default.
            </p>
            <div className="az-hero-cta">
              <a href="/register" className="az-btn az-btn--dark az-btn--md">
                SIGN UP →
              </a>
              <a href="#domains" className="az-btn az-btn--outline az-btn--md">
                HOW IT WORKS ↓
              </a>
            </div>
          </div>
        </div>
        <div className="az-hero-badge">
          <span className="az-dot" />
          ILLUSTRATION — AN ACTION GRAPH
        </div>
      </header>

      <div className="az-ticker">
        <span>FINANCE</span>
        <span>/</span>
        <span>CIRCULARITY</span>
        <span>/</span>
        <span>OPERATIONS</span>
        <span>/</span>
        <span>GRANTS</span>
      </div>

      <section id="domains">
        <div className="az-shead az-wrap">
          <div className="az-kicker">01 — DOMAINS</div>
          <h2 className="az-h2">
            Four economies.{" "}
            <br />
            One grammar.
          </h2>
        </div>
        <div className="az-domains">
          {DOMAINS.map((d) => (
            <div className="az-domain" key={d.title}>
              {d.icon}
              <h3>{d.title}</h3>
              <p>{d.body}</p>
            </div>
          ))}
        </div>
        <div className="az-domains-note">
          <p>
            Each of these is a graph of steps over the same primitives. Which means{' '}
            <span className="az-accent">a verified milestone can pay a supplier</span>. A circular credit can settle a payroll. Built in the{' '}
            <a href="https://primusneo.com" className="az-accent">PrimusNeo</a>{' '}
            lab, anything can talk to anything.
          </p>
        </div>
      </section>

      <section id="primitives" className="az-dark">
        <div className="az-wrap">
          <div className="az-shead">
            <div className="az-kicker">02 — PRIMITIVES</div>
            <h2 className="az-h2">
              The five moves{" "}
              <br />
              underneath it all.
            </h2>
          </div>
          <div className="az-prim-grid">
            {PRIMITIVES.map((p) => (
              <div className="az-prim" key={p.tag}>
                <div className="az-prim-tag">{p.tag}</div>
                <div className="az-prim-title">{p.title}</div>
                <p>{p.body}</p>
              </div>
            ))}
          </div>
          <div className="az-prim-foot">
            <p>MULTI-NETWORK · MULTI-ACCOUNT · FIAT-PLANNED · SELF-HOSTED</p>
            <Link href="/architecture" className="az-btn az-btn--outline-inv az-btn--md">
              FULL ARCHITECTURE →
            </Link>
          </div>
        </div>
      </section>

      <section className="az-trust">
        <div className="az-trust-grid">
          <div className="az-kicker">03 — TRUST</div>
          <div>
            <h2>
              Honest by{" "}
              <br />
              construction.
            </h2>
            <div className="az-trust-items">
              {TRUST.map((t) => (
                <div className="az-trust-item" key={t.label}>
                  <div className="lbl">{t.label}</div>
                  <p>{t.body}</p>
                </div>
              ))}
            </div>
          </div>
        </div>
      </section>

      <section id="next">
        <div className="az-wrap">
          <div className="az-shead">
            <div className="az-kicker">04 — NEXT</div>
            <h2 className="az-h2">What&apos;s coming.</h2>
          </div>
          <div className="az-next-grid">
            <Link href="/federation" className="az-next-card az-next-card--outline">
              <div className="az-next-tag">ON ITS WAY</div>
              <div className="az-next-title">Federation</div>
              <p>
                Zones that govern themselves — and still talk to each other. Distributed governance means freedom, privacy, and agency.
              </p>
              <div className="az-next-more">READ THE VISION →</div>
            </Link>
            <a
              href="https://ardanova.com"
              target="_blank"
              rel="noopener noreferrer"
              className="az-next-card az-next-card--dark"
            >
              <div className="az-next-tag">FIRST PILOT — SIMULATED ECONOMY</div>
              <div className="az-next-title">ArdaNova</div>
              <p>
                The new creator economy. A fair deal for the digital age — the first application being built on AZOA. Its economy is simulated today.
              </p>
              <div className="az-next-more">MEET THE PILOT ↗</div>
            </a>
          </div>
        </div>
      </section>

      <section className="az-cta">
        <div className="az-cta-kicker">APACHE-2.0 · OPEN SOURCE</div>
        <h2>
          Run it. Audit it.{" "}
          <br />
          Own it.
        </h2>
        <p>AZOA is meant to be self-hosted and extended. The engine is yours, end to end.</p>
        <div className="az-cta-row">
          <a href={GITHUB} target="_blank" rel="noopener noreferrer" className="az-btn az-btn--dark az-btn--lg">
            VIEW ON GITHUB ↗
          </a>
          <a href="/register" className="az-btn az-btn--outline az-btn--lg">
            SIGN UP →
          </a>
          <a href="/login" className="az-btn az-btn--outline az-btn--lg">
            SIGN IN
          </a>
        </div>
      </section>

      <LandingFooter />
    </div>
  )
}
