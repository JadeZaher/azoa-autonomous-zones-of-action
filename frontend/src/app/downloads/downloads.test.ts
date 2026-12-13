import { afterEach, describe, expect, it, vi } from 'vitest'
import { TESTER_DOWNLOADS } from '@/content/tester-downloads'
import { presignGetUrl } from '@/lib/downloads/presign'
import { GET } from './[id]/route'

const call = (id: string) => GET(new Request(`https://azoa.test/downloads/${encodeURIComponent(id)}`), { params: Promise.resolve({ id }) })

function configureBucket() {
  vi.stubEnv('DOWNLOADS_BUCKET', 'test-bucket')
  vi.stubEnv('DOWNLOADS_S3_ENDPOINT', 'https://storage.test')
  vi.stubEnv('DOWNLOADS_S3_REGION', 'auto')
  vi.stubEnv('DOWNLOADS_S3_ACCESS_KEY_ID', 'test-access-key')
  vi.stubEnv('DOWNLOADS_S3_SECRET_ACCESS_KEY', 'test-secret-key')
}

afterEach(() => vi.unstubAllEnvs())

describe('tester downloads route', () => {
  it('redirects every manifest entry to a short-lived signed URL for exactly its own object key', async () => {
    configureBucket()
    expect(TESTER_DOWNLOADS.length).toBeGreaterThan(0)
    for (const download of TESTER_DOWNLOADS) {
      const response = await call(download.id)
      expect(response.status).toBe(302)
      expect(response.headers.get('cache-control')).toBe('no-store')
      const location = new URL(response.headers.get('location') as string)
      expect(location.host).toBe('test-bucket.storage.test')
      expect(location.pathname).toBe(`/${download.key}`)
      expect(Number(location.searchParams.get('X-Amz-Expires'))).toBeLessThanOrEqual(300)
      expect(location.searchParams.get('X-Amz-Signature')).toMatch(/^[0-9a-f]{64}$/)
      expect(location.searchParams.get('response-content-disposition')).toContain(download.fileName)
    }
  })

  it('answers 404 for anything that is not a manifest id, including raw keys and traversal', async () => {
    configureBucket()
    const first = TESTER_DOWNLOADS[0]!
    for (const id of [first.key, '../../etc/passwd', '..%2F..%2Fsecret', 'constructor', '__proto__', '', `${first.id}/`, first.id.toUpperCase()]) {
      const response = await call(id)
      expect(response.status, id).toBe(404)
      expect(response.headers.get('location')).toBeNull()
    }
  })

  it('answers 503, not a broken redirect, when the bucket variables are not set', async () => {
    const response = await call(TESTER_DOWNLOADS[0]!.id)
    expect(response.status).toBe(503)
    expect(response.headers.get('location')).toBeNull()
  })
})

describe('presignGetUrl', () => {
  it('matches the AWS documented SigV4 query-string example', () => {
    const url = presignGetUrl(
      {
        bucket: 'examplebucket',
        endpoint: 'https://s3.amazonaws.com',
        region: 'us-east-1',
        accessKeyId: 'AKIAIOSFODNN7EXAMPLE',
        secretAccessKey: 'wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY',
      },
      'test.txt',
      { expiresInSeconds: 86400, now: new Date('2013-05-24T00:00:00Z') },
    )
    expect(new URL(url).searchParams.get('X-Amz-Signature')).toBe('aeeed9bbccd4d02ee5c0109b86d86835f995330da4c265957d157751f604d404')
  })
})
