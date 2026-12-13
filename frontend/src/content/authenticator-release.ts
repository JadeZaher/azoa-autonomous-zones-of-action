/**
 * The AZOA Authenticator build that /download offers. Copy these values from the release you uploaded to the
 * self-hosted F-Droid repository (azoa-authenticator `docs/release/FDROID.md`): bump them together, never one alone.
 * `sha256` is the APK file's digest (as in that repo's `index-v1.json`); `signerSha256` is the release signing
 * certificate and must stay equal to `public/.well-known/assetlinks.json`, or invite links stop opening the app.
 */
export const AUTHENTICATOR_RELEASE = {
  name: 'AZOA Authenticator',
  packageName: 'app.azoa.authenticator',
  version: '0.1.0',
  versionCode: 1,
  sizeBytes: 56_770_680,
  sha256: 'a87caeec2e62b2e8747a9dd2155ee3df139473b025f5a8baebbc105e86c2952e',
  signerSha256: 'B5:EB:6D:D3:EA:CA:3C:29:21:08:69:19:96:7B:31:03:E6:E6:BA:26:BD:6A:65:A8:CF:8E:15:B5:10:90:E9:80',
} as const

export const FDROID_REPO = {
  url: 'https://fdroid.azoa.ardanova.com/repo',
  fingerprint: 'AC:FC:6E:93:00:85:27:AE:26:DF:2E:30:22:A7:A0:06:47:43:E6:66:2B:C3:E9:17:42:CA:C7:31:EF:1E:40:9A',
} as const

export const AUTHENTICATOR_APK_NAME = `${AUTHENTICATOR_RELEASE.packageName}_${AUTHENTICATOR_RELEASE.versionCode}.apk`
export const AUTHENTICATOR_APK_URL = `${FDROID_REPO.url}/${AUTHENTICATOR_APK_NAME}`
export const FDROID_ADD_URL = `${FDROID_REPO.url}?fingerprint=${FDROID_REPO.fingerprint}`
/** Opens the F-Droid client's "add repository" screen directly when F-Droid is installed. */
export const FDROID_INTENT_URL = `fdroidrepos://${FDROID_REPO.url.replace(/^https:\/\//, '')}?fingerprint=${FDROID_REPO.fingerprint}`

export function apkSizeLabel(bytes: number = AUTHENTICATOR_RELEASE.sizeBytes): string {
  return `${Math.round(bytes / 1_000_000)} MB`
}
