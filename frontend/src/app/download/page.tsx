import Link from 'next/link'
import { LegalDocument, LegalSection } from '@/components/landing/legal'
import {
  AUTHENTICATOR_APK_NAME,
  AUTHENTICATOR_APK_URL,
  AUTHENTICATOR_RELEASE,
  FDROID_ADD_URL,
  FDROID_INTENT_URL,
  apkSizeLabel,
} from '@/content/authenticator-release'

const STYLES = `
.az-dl-code{margin:0 0 18px;padding:16px 18px;overflow-x:auto;background:#16120D;color:#F2EDE3;font-family:'IBM Plex Mono',monospace;font-size:14px;line-height:1.55;}
.az-dl-hash{font-family:'IBM Plex Mono',monospace;font-size:0.9em;overflow-wrap:anywhere;}
.az-dl-row{display:flex;flex-wrap:wrap;gap:12px;margin:0 0 18px;}
.az-arch-body .az-btn{white-space:normal;max-width:100%;height:auto;line-height:1.35;text-align:center;}
`

const VERIFY_COMMANDS = `sha256sum ${AUTHENTICATOR_APK_NAME}
apksigner verify --print-certs ${AUTHENTICATOR_APK_NAME}`

export default function DownloadPage() {
  const release = AUTHENTICATOR_RELEASE
  return (
    <LegalDocument
      eyebrow="ANDROID APP"
      title={release.name}
      lede="Approve sign-ins and payments with a key that never leaves your phone."
    >
      <style dangerouslySetInnerHTML={{ __html: STYLES }} />

      <LegalSection kicker="01 — GET IT" title="Download for Android.">
        <div className="az-dl-row">
          <a className="az-btn az-btn--dark az-btn--lg" href={AUTHENTICATOR_APK_URL}>DOWNLOAD THE APP ↓</a>
        </div>
        <p>
          Version {release.version}, {apkSizeLabel()}. Android only.
        </p>
        <p>
          Want updates to arrive on their own? Add the AZOA repository to the F-Droid app instead, then install {release.name} from it.
        </p>
        <div className="az-dl-row">
          <a className="az-btn az-btn--outline az-btn--md" href={FDROID_INTENT_URL}>ADD TO F-DROID</a>
        </div>
        <p>
          If that button doesn’t open F-Droid, add this address by hand in F-Droid’s repository settings:{' '}
          <span className="az-dl-hash">{FDROID_ADD_URL}</span>
        </p>
      </LegalSection>

      <LegalSection kicker="02 — INSTALL" title="Install it in a minute.">
        <ol>
          <li>On your Android phone, tap Download the app.</li>
          <li>Open the downloaded file. If Android asks, allow your browser to install apps from this source.</li>
          <li>Tap Install, then open {release.name}.</li>
          <li>If someone sent you an AZOA invite link, open it on the same phone. It opens in the app.</li>
        </ol>
        <p>
          Android may warn that the app doesn’t come from the Play Store. That is expected for an app installed this way.
        </p>
      </LegalSection>

      <LegalSection kicker="03 — CHECK" title="Make sure it’s ours.">
        <p>
          The file’s SHA-256 is <span className="az-dl-hash">{release.sha256}</span>.
        </p>
        <p>
          It is signed with the certificate whose SHA-256 is <span className="az-dl-hash">{release.signerSha256}</span>. Every update is signed with the same key, so a file with any other signer did not come from us.
        </p>
        <pre className="az-dl-code" tabIndex={0}>
          <code>{VERIFY_COMMANDS}</code>
        </pre>
      </LegalSection>

      <LegalSection kicker="04 — WHAT IT DOES" title="Your phone becomes the approval device.">
        <ul>
          <li>Codes: one-time sign-in codes for accounts you add by scanning a QR code.</li>
          <li>Approvals: read the exact request, then confirm with your fingerprint or face. Keys are made on the phone and kept in the Android Keystore.</li>
          <li>Wallet: see your AZOA wallet and sign transactions on the phone.</li>
          <li>Tap: approve at a nearby terminal over NFC or Bluetooth.</li>
        </ul>
        <p>
          Nothing is backed up to the cloud. If you lose the phone, recover access through your AZOA account, not through a copy of the keys.
        </p>
      </LegalSection>

      <LegalSection kicker="05 — IPHONE" title="Not on iPhone yet.">
        <p>
          The app is Android only for now. Questions go to the <Link href="/contact">operator</Link>.
        </p>
      </LegalSection>
    </LegalDocument>
  )
}
