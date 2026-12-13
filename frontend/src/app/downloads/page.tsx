import { LegalDocument, LegalSection } from '@/components/landing/legal'
import { TESTER_DOWNLOADS, TESTER_RELEASE_NOTE, formatMegabytes } from '@/content/tester-downloads'

const STYLES = `
.az-dl-list{list-style:none;margin:0;padding:0;border-top:1px solid #16120D;}
.az-dl-item{display:grid;grid-template-columns:minmax(0,1fr) auto;gap:6px 24px;align-items:center;padding:18px 0;border-bottom:1px solid #16120D;}
.az-dl-name{margin:0;font-weight:600;}
.az-dl-meta{margin:0;font-size:0.9em;}
.az-dl-hash{font-family:'IBM Plex Mono',monospace;font-size:0.85em;overflow-wrap:anywhere;}
@media (max-width:640px){.az-dl-item{grid-template-columns:1fr;}}
`

export default function DownloadsPage() {
  return (
    <LegalDocument eyebrow="TESTER BUILDS" title="Downloads" lede={TESTER_RELEASE_NOTE}>
      <style dangerouslySetInnerHTML={{ __html: STYLES }} />
      <LegalSection kicker="01 — FILES" title="Tester builds.">
        <ul className="az-dl-list">
          {TESTER_DOWNLOADS.map((download) => (
            <li key={download.id} className="az-dl-item">
              <div>
                <p className="az-dl-name">{download.name}</p>
                <p className="az-dl-meta">
                  {download.version} · {formatMegabytes(download.sizeBytes)} · {download.label}
                </p>
                <p className="az-dl-meta">
                  SHA-256 <span className="az-dl-hash">{download.sha256}</span>
                </p>
              </div>
              <a className="az-btn az-btn--dark az-btn--md" href={`/downloads/${download.id}`} download>
                DOWNLOAD ↓
              </a>
            </li>
          ))}
        </ul>
        <p>
          Check a file with <span className="az-dl-hash">sha256sum &lt;file&gt;</span> against the value above, or against SHA256SUMS.txt.
        </p>
      </LegalSection>
    </LegalDocument>
  )
}
