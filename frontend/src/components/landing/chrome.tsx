'use client'

import Link from 'next/link'
import { useState } from 'react'
import { BrandMark } from '@/components/brand-mark'
import { useAzoaAuth } from '@/lib/azoa-auth'
import { SISTER_SITES } from '@/components/landing/sisters'

// Shared public styles and navigation; see AGENTS.md.

export const GITHUB = 'https://github.com/JadeZaher/azoa-autonomous-zones-of-action'

export const LANDING_STYLES = `
.azoa-landing{font-family:'Space Grotesk',sans-serif;color:#16120D;background:#F2EDE3;min-height:100vh;overflow-x:hidden;}
.azoa-landing *{box-sizing:border-box;}
.azoa-landing section,.azoa-landing header,.azoa-landing footer,.azoa-landing nav,.azoa-landing .az-ticker{width:100%;max-width:100%;}
.azoa-landing a{text-decoration:none;}
.azoa-landing ::selection{background:#A63D15;color:#F2EDE3;}
.azoa-landing .mono{font-family:'IBM Plex Mono',monospace;}

.az-nav{position:fixed;top:0;left:0;right:0;z-index:20;display:flex;align-items:center;justify-content:space-between;padding:0 32px;height:60px;border-bottom:1px solid #16120D;background:#F2EDE3;}
.az-brand{display:flex;align-items:center;gap:10px;font-weight:700;font-size:18px;letter-spacing:0.08em;}
.az-brand img{display:block;width:28px;height:28px;}
.az-nav-right{display:flex;align-items:center;gap:28px;font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.06em;}
.az-link{transition:color .15s;}
.az-link:hover{color:#A63D15;}
.az-link--active{color:#A63D15;}

.az-burger{display:none;flex-direction:column;justify-content:center;gap:5px;width:38px;height:32px;padding:0 8px;background:transparent;border:1px solid #16120D;cursor:pointer;}
.az-burger span{display:block;width:100%;height:1.5px;background:#16120D;transition:transform .2s,opacity .2s;}
.az-burger[aria-expanded="true"] span:nth-child(1){transform:translateY(6.5px) rotate(45deg);}
.az-burger[aria-expanded="true"] span:nth-child(2){opacity:0;}
.az-burger[aria-expanded="true"] span:nth-child(3){transform:translateY(-6.5px) rotate(-45deg);}
.az-mobile-menu{display:none;position:fixed;top:60px;left:0;right:0;z-index:19;background:#F2EDE3;border-bottom:1px solid #16120D;flex-direction:column;font-family:'IBM Plex Mono',monospace;}
.az-mobile-link{padding:18px 18px;border-top:1px solid #d6ccba;font-size:14px;letter-spacing:0.08em;color:#16120D;transition:background .15s,color .15s;}
.az-mobile-link:first-child{border-top:none;}
.az-mobile-link:hover,.az-mobile-link:active{background:#e9e2d3;color:#A63D15;}
.az-mobile-link--cta{background:#16120D;color:#F2EDE3;}
.az-mobile-link--cta:hover,.az-mobile-link--cta:active{background:#A63D15;color:#F2EDE3;}

.az-btn{display:inline-flex;align-items:center;font-family:'IBM Plex Mono',monospace;letter-spacing:0.08em;transition:background .15s,color .15s,border-color .15s;cursor:pointer;white-space:nowrap;text-decoration:none;}
.az-btn--sm{font-size:13px;padding:8px 16px;}
.az-btn--md{font-size:13px;padding:14px 24px;}
.az-btn--lg{font-size:14px;padding:16px 32px;}
.az-btn--dark{border:1px solid #16120D;background:#16120D;color:#F2EDE3;}
.az-btn--dark:hover{background:#A63D15;border-color:#A63D15;color:#F2EDE3;}
.az-btn--outline{border:1px solid #16120D;color:#16120D;background:transparent;}
.az-btn--outline:hover{background:#16120D;color:#F2EDE3;}
.az-btn--outline-inv{border:1px solid #F2EDE3;color:#F2EDE3;background:transparent;}
.az-btn--outline-inv:hover{background:#F2EDE3;color:#16120D;}

.az-hero{position:relative;height:100vh;min-height:680px;overflow:hidden;}
.az-hero-fade{position:absolute;inset:0;background:linear-gradient(to top,rgba(242,237,227,0.92) 0%,rgba(242,237,227,0.25) 45%,rgba(242,237,227,0) 70%);pointer-events:none;}
.az-hero-content{position:absolute;left:32px;right:32px;bottom:56px;pointer-events:none;}
.az-eyebrow{font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.18em;color:#A63D15;margin-bottom:20px;}
.az-h1{margin:0;font-size:clamp(56px,8.5vw,140px);line-height:0.94;font-weight:700;letter-spacing:-0.03em;text-transform:uppercase;max-width:1200px;}
.az-hero-row{display:flex;flex-wrap:wrap;align-items:flex-end;justify-content:space-between;gap:24px;margin-top:32px;}
.az-hero-lede{margin:0;font-size:clamp(17px,1.5vw,21px);line-height:1.45;max-width:560px;color:#3d362c;text-wrap:pretty;}
.az-hero-lede a{pointer-events:auto;color:#A63D15;text-decoration:underline;text-underline-offset:3px;}
.az-hero-lede a:hover{color:#16120D;}
.az-hero-cta{display:flex;gap:12px;pointer-events:auto;flex-wrap:wrap;}
.az-hero-badge{position:absolute;top:76px;right:32px;font-family:'IBM Plex Mono',monospace;font-size:12px;letter-spacing:0.1em;color:#6f665a;display:flex;align-items:center;gap:8px;}
.az-dot{width:8px;height:8px;border-radius:50%;background:#A63D15;display:inline-block;}

.az-ticker{border-top:1px solid #16120D;border-bottom:1px solid #16120D;padding:14px 32px;font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.14em;color:#6f665a;display:flex;justify-content:space-between;flex-wrap:wrap;gap:12px;}

.az-wrap{max-width:1400px;margin:0 auto;}
.az-shead{display:grid;grid-template-columns:minmax(180px,1fr) 3fr;gap:32px;}
.az-kicker{font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.14em;color:#A63D15;}
.az-h2{margin:0;font-size:clamp(36px,4.5vw,68px);line-height:1.02;font-weight:700;letter-spacing:-0.025em;text-transform:uppercase;}

#domains{padding:110px 32px 0;}
.az-domains{max-width:1400px;margin:48px auto 0;border-top:1px solid #16120D;}
.az-domain{display:grid;grid-template-columns:64px minmax(220px,1fr) 2fr;gap:32px;align-items:center;padding:36px 0;border-bottom:1px solid #d6ccba;}
.az-domain:last-child{border-bottom:1px solid #16120D;}
.az-domain h3{margin:0;font-size:clamp(24px,2.4vw,34px);font-weight:700;letter-spacing:-0.02em;}
.az-domain p{margin:0;font-size:17px;line-height:1.55;color:#3d362c;text-wrap:pretty;}
.az-domains-note{max-width:1400px;margin:0 auto;padding:56px 0 110px;}
.az-domains-note p{margin:0;font-size:clamp(22px,2.6vw,36px);line-height:1.3;font-weight:500;letter-spacing:-0.015em;max-width:1000px;text-wrap:pretty;}
.az-accent{color:#A63D15;}
a.az-accent{text-decoration:underline;text-underline-offset:3px;}

.az-dark{border-top:1px solid #16120D;background:#16120D;color:#F2EDE3;padding:110px 32px;}
.az-dark .az-kicker{color:#E08A5B;}
.az-prim-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(240px,1fr));gap:1px;background:#3d362c;border:1px solid #3d362c;margin-top:64px;}
.az-prim{background:#16120D;padding:32px 24px;display:flex;flex-direction:column;gap:14px;min-height:220px;}
.az-prim-tag{font-family:'IBM Plex Mono',monospace;font-size:12px;color:#E08A5B;letter-spacing:0.12em;}
.az-prim-title{font-size:22px;font-weight:700;letter-spacing:-0.01em;}
.az-prim p{margin:0;font-size:15px;line-height:1.55;color:#b7ad9c;text-wrap:pretty;}
.az-prim-foot{margin-top:40px;display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:16px;}
.az-prim-foot p{margin:0;font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.08em;color:#b7ad9c;}

.az-trust{padding:110px 32px;border-bottom:1px solid #16120D;}
.az-trust-grid{max-width:1400px;margin:0 auto;display:grid;grid-template-columns:minmax(180px,1fr) 3fr;gap:32px;}
.az-trust h2{margin:0 0 40px;font-size:clamp(36px,4.5vw,68px);line-height:1.02;font-weight:700;letter-spacing:-0.025em;text-transform:uppercase;}
.az-trust-items{display:grid;grid-template-columns:repeat(auto-fit,minmax(280px,1fr));gap:40px 56px;max-width:1000px;}
.az-trust-item{display:flex;flex-direction:column;gap:10px;}
.az-trust-item .lbl{font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.1em;color:#A63D15;}
.az-trust-item p{margin:0;font-size:16px;line-height:1.55;color:#3d362c;text-wrap:pretty;}

#next{padding:110px 32px;}
.az-next-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:24px;margin-top:56px;}
.az-next-card{border:1px solid #16120D;padding:48px 36px;display:flex;flex-direction:column;gap:18px;min-height:300px;transition:background .15s,color .15s,border-color .15s;}
.az-next-card--outline:hover{background:#e9e2d3;}
.az-next-card--dark{background:#16120D;color:#F2EDE3;}
.az-next-card--dark:hover{background:#A63D15;border-color:#A63D15;color:#F2EDE3;}
.az-next-tag{font-family:'IBM Plex Mono',monospace;font-size:12px;letter-spacing:0.14em;color:#A63D15;}
.az-next-card--dark .az-next-tag{color:#E08A5B;}
.az-next-card--dark:hover .az-next-tag{color:#F2EDE3;}
.az-next-title{font-size:clamp(32px,3.4vw,52px);font-weight:700;letter-spacing:-0.02em;text-transform:uppercase;line-height:1;}
.az-next-card p{margin:0;font-size:17px;line-height:1.55;color:#3d362c;max-width:480px;text-wrap:pretty;}
.az-next-card--dark p{color:#F2EDE3;opacity:0.8;}
.az-next-card--dark:hover p{opacity:1;}
.az-next-more{margin-top:auto;font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.08em;}

.az-cta{border-top:1px solid #16120D;padding:130px 32px;text-align:center;}
.az-cta--plain{border-top:none;}
.az-cta-kicker{font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.16em;color:#A63D15;margin-bottom:24px;}
.az-cta h2{margin:0 auto;font-size:clamp(44px,6.5vw,104px);line-height:0.98;font-weight:700;letter-spacing:-0.03em;text-transform:uppercase;max-width:1100px;}
.az-cta p{margin:28px auto 0;font-size:18px;line-height:1.5;color:#3d362c;max-width:520px;text-wrap:pretty;}
.az-cta-row{display:flex;justify-content:center;gap:12px;margin-top:40px;flex-wrap:wrap;}

.az-footer{border-top:1px solid #16120D;padding:24px 32px;display:flex;flex-direction:column;align-items:stretch;gap:16px;font-family:'IBM Plex Mono',monospace;font-size:12px;letter-spacing:0.08em;color:#6f665a;}
.az-footer-bar{display:flex;justify-content:space-between;flex-wrap:wrap;gap:16px;}
.az-footer-links{display:flex;gap:28px;flex-wrap:wrap;}
.az-flink{color:#6f665a;transition:color .15s;}
.az-flink:hover{color:#A63D15;}
.az-sisters{display:flex;flex-direction:column;gap:8px;width:100%;padding-top:14px;border-top:1px solid #d6ccba;}
.az-sisters-title{letter-spacing:0.12em;color:#A63D15;}
.az-sisters-links{display:flex;flex-direction:column;gap:4px;line-height:1.45;}
.az-footer-notice{padding-top:14px;border-top:1px solid #d6ccba;font-size:11px;line-height:1.6;letter-spacing:0.04em;color:#3d362c;}

/* Funnel gate */
.az-gate{margin-top:44px;border:1px solid #16120D;background:#e9e2d3;padding:32px;display:flex;flex-direction:column;gap:12px;}
.az-gate-title{margin:0;font-size:clamp(22px,2.4vw,30px);line-height:1.12;font-weight:700;letter-spacing:-0.015em;color:#16120D;}
.az-gate p.az-gate-body{margin:0;font-size:16px;line-height:1.55;color:#3d362c;max-width:680px;text-wrap:pretty;}
.az-gate-actions{display:flex;flex-wrap:wrap;gap:12px;margin-top:6px;}
.az-gate a.az-btn--dark{color:#F2EDE3;}
.az-gate a.az-btn--dark:hover{color:#F2EDE3;}
.az-gate a.az-btn--outline{color:#16120D;}
.az-gate a.az-btn--outline:hover{color:#F2EDE3;}

/* Federation route */
.az-fed-header{padding:180px 32px 90px;border-bottom:1px solid #16120D;}
.az-fed-lede{margin:32px 0 0;font-size:clamp(17px,1.5vw,21px);line-height:1.5;max-width:640px;color:#3d362c;text-wrap:pretty;}
.az-fed-header p a:not(.az-btn){color:#A63D15;text-decoration:underline;text-underline-offset:3px;}
.az-fed-header p a:not(.az-btn):hover{color:#16120D;}
.az-fed-section{padding:100px 32px;border-bottom:1px solid #16120D;}
.az-fed-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(280px,1fr));gap:1px;background:#16120D;border:1px solid #16120D;}
.az-fed-cell{background:#F2EDE3;padding:48px 36px;display:flex;flex-direction:column;gap:16px;}
.az-fed-cell h3{margin:0;font-size:clamp(28px,3vw,44px);font-weight:700;letter-spacing:-0.02em;text-transform:uppercase;}
.az-fed-cell p{margin:0;font-size:16px;line-height:1.6;color:#3d362c;text-wrap:pretty;}
.az-fed-note{margin:56px auto 0;font-size:clamp(22px,2.6vw,36px);line-height:1.3;font-weight:500;letter-spacing:-0.015em;max-width:1000px;text-wrap:pretty;}

.az-ardanova{background:#16120D;color:#F2EDE3;padding:140px 32px;border-bottom:1px solid #16120D;}
.az-ardanova-eyebrow{font-family:'IBM Plex Mono',monospace;font-size:13px;letter-spacing:0.18em;color:#E08A5B;margin-bottom:24px;}
.az-ardanova-title{margin:0;font-size:clamp(56px,9vw,150px);line-height:0.92;font-weight:700;letter-spacing:-0.03em;text-transform:uppercase;}
.az-ardanova-lede{margin:36px 0 0;font-size:clamp(22px,2.6vw,36px);line-height:1.3;font-weight:500;letter-spacing:-0.015em;max-width:900px;text-wrap:pretty;}
.az-ardanova-items{display:grid;grid-template-columns:repeat(auto-fit,minmax(280px,1fr));gap:40px 56px;margin-top:64px;max-width:1100px;}
.az-ardanova-item{display:flex;flex-direction:column;gap:10px;border-top:1px solid #3d362c;padding-top:20px;}
.az-ardanova-item .lbl{font-family:'IBM Plex Mono',monospace;font-size:12px;letter-spacing:0.12em;color:#E08A5B;}
.az-ardanova-item p{margin:0;font-size:16px;line-height:1.6;color:#b7ad9c;text-wrap:pretty;}
.az-ardanova-item a{color:#E08A5B;text-decoration:underline;text-underline-offset:3px;}
.az-ardanova-item a:hover{color:#F2EDE3;}

/* Architecture route */
.az-arch-section{padding:100px 32px;border-bottom:1px solid #16120D;}
.az-arch-grid{max-width:1400px;margin:0 auto;display:grid;grid-template-columns:minmax(180px,1fr) 3fr;gap:32px;}
.az-arch-body{max-width:840px;min-width:0;}
.az-arch-h2{margin:0 0 24px;font-size:clamp(30px,3.6vw,52px);line-height:1.02;font-weight:700;letter-spacing:-0.02em;text-transform:uppercase;}
.az-arch-body p{margin:0 0 18px;font-size:17px;line-height:1.6;color:#3d362c;text-wrap:pretty;}
.az-arch-body p:last-child{margin-bottom:0;}
.az-arch-body ul,.az-arch-body ol{margin:0 0 18px;padding-left:1.2em;}
.az-arch-body li{margin:0 0 8px;font-size:17px;line-height:1.6;color:#3d362c;text-wrap:pretty;}
.az-arch-body a:not(.az-btn){color:#A63D15;text-decoration:underline;text-underline-offset:3px;}
.az-arch-body a:not(.az-btn):hover{color:#16120D;}
.az-arch-section--dark{background:#16120D;color:#F2EDE3;border-bottom:none;}
.az-arch-section--dark .az-kicker{color:#E08A5B;}
.az-arch-section--dark .az-arch-body p,.az-arch-section--dark .az-arch-body li{color:#b7ad9c;}
.az-arch-section--dark .az-arch-body a:not(.az-btn){color:#E08A5B;}
.az-arch-section--dark .az-arch-body a:not(.az-btn):hover{color:#F2EDE3;}
.az-arch-diagram{width:100%;max-width:720px;margin-top:40px;display:block;}
.az-arch-diagram--mobile{display:none;}

/* Tablet — collapse the two-column heads/rows before things get cramped. */
@media(max-width:900px){
  .az-shead,.az-trust-grid,.az-arch-grid{grid-template-columns:1fr;gap:20px;}
  #domains,.az-dark,.az-trust,#next,.az-cta,.az-fed-section,.az-arch-section{padding-top:80px;padding-bottom:80px;}
  .az-fed-header{padding-top:140px;}
}

/* Mobile-first — single column everywhere, tighter type + padding, hamburger nav. */
@media(max-width:720px){
  .az-nav{padding:0 18px;}
  .az-hide-sm{display:none;}
  .az-nav-right{gap:12px;}
  .az-burger{display:inline-flex;}
  .az-mobile-menu{display:flex;}

  .az-hero{min-height:560px;}
  .az-hero-content{left:18px;right:18px;bottom:32px;}
  .az-hero-badge{right:18px;top:72px;}
  .az-hero-row{flex-direction:column;align-items:flex-start;gap:20px;}
  .az-h1{font-size:clamp(40px,11vw,140px);}
  .az-h2{font-size:clamp(30px,8vw,68px);}

  #domains{padding:56px 18px 0;}
  .az-dark,.az-trust,#next,.az-fed-section,.az-arch-section{padding:56px 18px;}
  .az-cta{padding:72px 18px;}
  .az-fed-header{padding:108px 18px 48px;}
  .az-ardanova{padding:72px 18px;}
  .az-ticker{padding:12px 18px;font-size:11px;letter-spacing:0.06em;}

  .az-domain{grid-template-columns:1fr;gap:12px;padding:28px 0;}
  .az-domains-note{padding:40px 0 56px;}
  .az-domains-note p,.az-fed-note,.az-ardanova-lede{font-size:clamp(20px,6vw,36px);}
  .az-prim-grid,.az-next-grid,.az-fed-grid,.az-ardanova-items,.az-trust-items{grid-template-columns:1fr;}
  .az-ardanova-items,.az-trust-items{gap:28px;margin-top:40px;}
  .az-prim-foot{flex-direction:column;align-items:flex-start;}
  .az-fed-cell{padding:32px 22px;}
  .az-fed-cell h3{font-size:clamp(26px,7vw,44px);}
  .az-arch-h2{font-size:clamp(26px,7vw,52px);}
  .az-arch-grid{grid-template-columns:1fr;}
  .az-arch-diagram--desktop{display:none;}
  .az-arch-diagram--mobile{display:block;width:100%;max-width:300px;height:auto;margin:36px auto 8px;}

  .az-cta h2{font-size:clamp(34px,9vw,104px);}
  .az-ardanova-title{font-size:clamp(46px,14vw,150px);}
  .az-cta-row{flex-direction:column;align-items:center;}
  .az-cta-row .az-btn{justify-content:center;width:100%;max-width:320px;}
  .az-footer{flex-direction:column;gap:12px;}
  .az-gate{padding:24px 20px;margin-top:32px;}
}
`

export function LandingHead() {
  return (
    <>
      <style dangerouslySetInnerHTML={{ __html: LANDING_STYLES }} />
      <link rel="preconnect" href="https://fonts.googleapis.com" />
      {/* eslint-disable-next-line @next/next/no-page-custom-font */}
      <link
        href="https://fonts.googleapis.com/css2?family=Space+Grotesk:wght@400;500;700&family=IBM+Plex+Mono:wght@400;500&display=swap"
        rel="stylesheet"
      />
    </>
  )
}

export function LandingNav({ active }: { active?: 'architecture' | 'federation' | 'workflows' | 'developers' }) {
  const { isAuthenticated, loading } = useAzoaAuth()
  const [open, setOpen] = useState(false)
  const entered = !loading && isAuthenticated
  const enterHref = entered ? '/overview' : '/login'
  const enterLabel = entered ? 'DASHBOARD →' : 'SIGN IN'
  const close = () => setOpen(false)

  return (
    <>
      <nav className="az-nav">
        <Link href="/" className="az-brand" onClick={close}><BrandMark /><span>AZOA</span></Link>
        <div className="az-nav-right">
          <Link href="/architecture" className={`az-link az-hide-sm${active === 'architecture' ? ' az-link--active' : ''}`}>ARCHITECTURE</Link>
          <Link href="/workflows" className={`az-link az-hide-sm${active === 'workflows' ? ' az-link--active' : ''}`}>WORKFLOWS</Link>
          <Link href="/developers" className={`az-link az-hide-sm${active === 'developers' ? ' az-link--active' : ''}`}>DEVELOPERS</Link>
          <Link href="/federation" className={`az-link az-hide-sm${active === 'federation' ? ' az-link--active' : ''}`}>FEDERATION</Link>
          <Link href="/federation#ardanova" className="az-link az-hide-sm">ARDANOVA</Link>
          {/* Full-page navigation: public HTML carries no API origin, so the app route must load fresh (see lib/AGENTS.md §Runtime API origins). */}
          <a href={enterHref} className="az-btn az-btn--outline az-btn--sm az-hide-sm">{enterLabel}</a>
          {entered ? null : <a href="/register" className="az-btn az-btn--dark az-btn--sm az-hide-sm">SIGN UP</a>}
          <a href={GITHUB} target="_blank" rel="noopener noreferrer" className="az-link az-hide-sm">GITHUB ↗</a>
          <button
            type="button"
            className="az-burger"
            aria-label="Menu"
            aria-expanded={open}
            onClick={() => setOpen((v) => !v)}
          >
            <span /><span /><span />
          </button>
        </div>
      </nav>
      {open && (
        <div className="az-mobile-menu">
          <Link href="/architecture" className="az-mobile-link" onClick={close}>ARCHITECTURE</Link>
          <Link href="/workflows" className="az-mobile-link" onClick={close}>WORKFLOWS</Link>
          <Link href="/developers" className="az-mobile-link" onClick={close}>DEVELOPERS</Link>
          <Link href="/federation" className="az-mobile-link" onClick={close}>FEDERATION</Link>
          <Link href="/federation#ardanova" className="az-mobile-link" onClick={close}>ARDANOVA</Link>
          {entered ? null : <a href="/register" className="az-mobile-link az-mobile-link--cta">SIGN UP</a>}
          <a href={enterHref} className="az-mobile-link">{enterLabel}</a>
          <a href={GITHUB} target="_blank" rel="noopener noreferrer" className="az-mobile-link" onClick={close}>GITHUB ↗</a>
        </div>
      )}
    </>
  )
}

export function LandingFooter() {
  return (
    <footer className="az-footer">
      <div className="az-footer-bar">
        <span>AZOA — AUTONOMOUS ZONES OF ACTION</span>
        <div className="az-footer-links">
          <Link href="/" className="az-flink">HOME</Link>
          <Link href="/workflows" className="az-flink">WORKFLOWS</Link>
          <Link href="/blog" className="az-flink">BLOG</Link>
          <Link href="/notes" className="az-flink">NOTES</Link>
          <Link href="/federation" className="az-flink">FEDERATION</Link>
          <Link href="/contact" className="az-flink">CONTACT</Link>
          <Link href="/downloads" className="az-flink">DOWNLOADS</Link>
          <Link href="/terms" className="az-flink">TERMS</Link>
          <Link href="/privacy" className="az-flink">PRIVACY</Link>
          <Link href="/feed.xml" className="az-flink">FEED</Link>
          <a href={GITHUB} target="_blank" rel="noopener noreferrer" className="az-flink">GITHUB ↗</a>
        </div>
      </div>
      <div className="az-sisters">
        <span className="az-sisters-title">An Escherbridge project</span>
        <div className="az-sisters-links">
          {SISTER_SITES.map((site) => (
            <a key={site.href} href={site.href} className="az-flink">{site.label}</a>
          ))}
        </div>
      </div>
      <div className="az-footer-notice">
        Hosted demo runs simulated payloads · Real-value bridging and fiat settlement are disabled · Self-host Apache-2.0 source for production workloads · Architecture and workflow notes are engineering guidance, not legal advice.
      </div>
    </footer>
  )
}
