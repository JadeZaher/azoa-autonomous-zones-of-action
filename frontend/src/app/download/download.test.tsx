import { readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import {
  AUTHENTICATOR_APK_URL,
  AUTHENTICATOR_RELEASE,
  FDROID_INTENT_URL,
  apkSizeLabel,
} from '@/content/authenticator-release'
import { isPublicDocument, publicDocument, sitemapDocuments } from '@/content/public-documents'
import DownloadPage from './page'

vi.mock('@/lib/azoa-auth', () => ({
  useAzoaAuth: () => ({ isAuthenticated: false, loading: false, user: null, userId: null }),
}))

const frontendRoot = join(dirname(fileURLToPath(import.meta.url)), '../../..')

describe('/download', () => {
  it('offers the release APK from the AZOA F-Droid repository', () => {
    render(<DownloadPage />)
    expect(screen.getByRole('heading', { level: 1, name: 'AZOA Authenticator' })).toBeTruthy()
    const download = screen.getByRole('link', { name: 'DOWNLOAD THE APP ↓' })
    expect(download.getAttribute('href')).toBe(AUTHENTICATOR_APK_URL)
    expect(AUTHENTICATOR_APK_URL).toBe('https://fdroid.azoa.ardanova.com/repo/app.azoa.authenticator_1.apk')
    expect(screen.getByRole('link', { name: 'ADD TO F-DROID' }).getAttribute('href')).toBe(FDROID_INTENT_URL)
    expect(FDROID_INTENT_URL.startsWith('fdroidrepos://fdroid.azoa.ardanova.com/repo?fingerprint=')).toBe(true)
    expect(screen.getByText(AUTHENTICATOR_RELEASE.sha256)).toBeTruthy()
    expect(screen.getByText(new RegExp(`Version ${AUTHENTICATOR_RELEASE.version}, ${apkSizeLabel()}`))).toBeTruthy()
  })

  it('keeps the advertised signer equal to the App Links file', () => {
    const assetlinks = JSON.parse(readFileSync(join(frontendRoot, 'public/.well-known/assetlinks.json'), 'utf8'))
    const target = assetlinks[0].target
    expect(target.package_name).toBe(AUTHENTICATOR_RELEASE.packageName)
    expect(target.sha256_cert_fingerprints).toContain(AUTHENTICATOR_RELEASE.signerSha256)
  })

  it('is an indexed public page in the sitemap', () => {
    expect(isPublicDocument('/download')).toBe(true)
    expect(publicDocument('/download')?.index).toBe(true)
    expect(sitemapDocuments().some((document) => document.path === '/download')).toBe(true)
  })
})
