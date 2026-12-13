import { NextResponse } from 'next/server'
import { TESTER_DOWNLOADS } from '@/content/tester-downloads'
import { presignGetUrl, readDownloadsStorageConfig } from '@/lib/downloads/presign'

export const dynamic = 'force-dynamic'

const LINK_LIFETIME_SECONDS = 300
const headers = { 'Cache-Control': 'no-store', 'Referrer-Policy': 'no-referrer', 'X-Robots-Tag': 'noindex' }

/** The path segment is only a lookup into the manifest; the object key always comes from the manifest, never the request. */
export async function GET(_request: Request, context: { params: Promise<{ id: string }> }) {
  const { id } = await context.params
  const download = TESTER_DOWNLOADS.find((entry) => entry.id === id)
  if (!download) return NextResponse.json({ error: 'not_found' }, { status: 404, headers })

  const config = readDownloadsStorageConfig()
  if (!config) return NextResponse.json({ error: 'downloads_unavailable' }, { status: 503, headers })

  const url = presignGetUrl(config, download.key, {
    expiresInSeconds: LINK_LIFETIME_SECONDS,
    responseHeaders: {
      'response-content-disposition': `attachment; filename="${download.fileName}"`,
      'response-content-type': download.contentType,
    },
  })
  return new NextResponse(null, { status: 302, headers: { ...headers, Location: url } })
}
