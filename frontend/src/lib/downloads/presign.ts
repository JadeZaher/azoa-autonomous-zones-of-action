import { createHash, createHmac } from 'node:crypto'

export interface DownloadsStorageConfig {
  bucket: string
  endpoint: string
  region: string
  accessKeyId: string
  secretAccessKey: string
}

/** Reads the bucket settings Railway wires onto the service by reference; null when any is missing. */
export function readDownloadsStorageConfig(env: Record<string, string | undefined> = process.env): DownloadsStorageConfig | null {
  const bucket = env.DOWNLOADS_BUCKET
  const endpoint = env.DOWNLOADS_S3_ENDPOINT
  const accessKeyId = env.DOWNLOADS_S3_ACCESS_KEY_ID
  const secretAccessKey = env.DOWNLOADS_S3_SECRET_ACCESS_KEY
  if (!bucket || !endpoint || !accessKeyId || !secretAccessKey || !isHttpsUrl(endpoint)) return null
  return { bucket, endpoint, region: env.DOWNLOADS_S3_REGION || 'auto', accessKeyId, secretAccessKey }
}

const hmac = (key: Buffer | string, data: string) => createHmac('sha256', key).update(data).digest()
const sha256Hex = (data: string) => createHash('sha256').update(data).digest('hex')
// RFC 3986 unreserved set, as SigV4 requires (encodeURIComponent leaves !'()* alone).
const encode = (value: string) => encodeURIComponent(value).replace(/[!'()*]/g, (c) => `%${c.charCodeAt(0).toString(16).toUpperCase()}`)

/** AWS Signature V4 query-string presign of a GET on a virtual-host-style bucket URL. */
export function presignGetUrl(
  config: DownloadsStorageConfig,
  key: string,
  options: { expiresInSeconds: number; responseHeaders?: Record<string, string>; now?: Date },
): string {
  const endpoint = new URL(config.endpoint)
  const host = `${config.bucket}.${endpoint.host}`
  const canonicalUri = `/${key.split('/').map(encode).join('/')}`
  const stamp = (options.now ?? new Date()).toISOString().replace(/[-:]/g, '').replace(/\.\d{3}/, '')
  const day = stamp.slice(0, 8)
  const scope = `${day}/${config.region}/s3/aws4_request`

  const query: Record<string, string> = {
    'X-Amz-Algorithm': 'AWS4-HMAC-SHA256',
    'X-Amz-Credential': `${config.accessKeyId}/${scope}`,
    'X-Amz-Date': stamp,
    'X-Amz-Expires': String(options.expiresInSeconds),
    'X-Amz-SignedHeaders': 'host',
    ...options.responseHeaders,
  }
  const canonicalQuery = Object.keys(query)
    .sort()
    .map((name) => `${encode(name)}=${encode(query[name] as string)}`)
    .join('&')

  const canonicalRequest = ['GET', canonicalUri, canonicalQuery, `host:${host}\n`, 'host', 'UNSIGNED-PAYLOAD'].join('\n')
  const stringToSign = ['AWS4-HMAC-SHA256', stamp, scope, sha256Hex(canonicalRequest)].join('\n')
  const signingKey = hmac(hmac(hmac(hmac(`AWS4${config.secretAccessKey}`, day), config.region), 's3'), 'aws4_request')
  const signature = createHmac('sha256', signingKey).update(stringToSign).digest('hex')

  return `${endpoint.protocol}//${host}${canonicalUri}?${canonicalQuery}&X-Amz-Signature=${signature}`
}

/** True only for a parseable https URL, so a malformed or plain-http endpoint reads as unconfigured. */
function isHttpsUrl(value: string): boolean {
  try {
    return new URL(value).protocol === 'https:'
  } catch {
    return false
  }
}
