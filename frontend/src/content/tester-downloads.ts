/**
 * Tester builds offered at /downloads. The only objects the download route will ever sign: ids and keys are fixed here,
 * never taken from a request. Each release adds entries together with its upload to the azoa-downloads bucket.
 * See src/app/AGENTS.md "Tester downloads".
 */
export interface TesterDownload {
  id: string
  name: string
  version: string
  label: string
  key: string
  fileName: string
  contentType: string
  sizeBytes: number
  sha256: string
}

export const TESTER_RELEASE_NOTE = 'Pre-release builds for testers. Not for production use.'

const AUTHENTICATOR_TAG = 'v0.1.0-beta.1'
const NODE_TOOLS_TAG = 'node-tools-v0.1.0-beta.1'

export const TESTER_DOWNLOADS: readonly TesterDownload[] = [
  {
    id: 'authenticator-android',
    name: 'AZOA Authenticator for Android',
    version: '0.1.0-beta.1',
    label: 'Tester build',
    key: `releases/${AUTHENTICATOR_TAG}/azoa-authenticator-0.1.0-beta.1.apk`,
    fileName: 'azoa-authenticator-0.1.0-beta.1.apk',
    contentType: 'application/vnd.android.package-archive',
    sizeBytes: 56793968,
    sha256: '80f2b6609aaa669c4706b88e8efe0ae026240c28814d86d0219c4ee7ed8cd4c9',
  },
  {
    id: 'azoa-node-cli',
    name: 'azoa-node CLI',
    version: '0.1.0-beta.1',
    label: 'Tester build',
    key: `releases/${NODE_TOOLS_TAG}/azoa-node-cli-0.1.0-beta.1.zip`,
    fileName: 'azoa-node-cli-0.1.0-beta.1.zip',
    contentType: 'application/zip',
    sizeBytes: 522240,
    sha256: '16df390152d6e44f6f2d0e61414f0e64535b65cbbfee634e03c7594ef5080850',
  },
  {
    id: 'azoa-node-mcp',
    name: 'azoa-node MCP server',
    version: '0.1.0-beta.1',
    label: 'Tester build',
    key: `releases/${NODE_TOOLS_TAG}/azoa-node-mcp-0.1.0-beta.1.zip`,
    fileName: 'azoa-node-mcp-0.1.0-beta.1.zip',
    contentType: 'application/zip',
    sizeBytes: 122880,
    sha256: '5eb4516710c0b7df203a34c28a7aaf71405ba1d03f2d5a781680ad92a79d1ec0',
  },
  {
    id: 'checksums-authenticator',
    name: 'SHA256SUMS.txt (Authenticator)',
    version: '0.1.0-beta.1',
    label: 'Checksums',
    key: `releases/${AUTHENTICATOR_TAG}/SHA256SUMS.txt`,
    fileName: 'SHA256SUMS-authenticator.txt',
    contentType: 'text/plain',
    sizeBytes: 102,
    sha256: '5df7d99083c831d7ed5a94250a958aaccd75ce138b393d05c886062f8015fd5f',
  },
  {
    id: 'checksums-node-tools',
    name: 'SHA256SUMS.txt (node tools)',
    version: '0.1.0-beta.1',
    label: 'Checksums',
    key: `releases/${NODE_TOOLS_TAG}/SHA256SUMS.txt`,
    fileName: 'SHA256SUMS-node-tools.txt',
    contentType: 'text/plain',
    sizeBytes: 194,
    sha256: '15509f1662557e85dbda7b305fcf271a868cb2242510df67ef9526f68b6e091c',
  },
]

export const formatMegabytes = (bytes: number) => (bytes < 1_000_000 ? `${Math.max(1, Math.round(bytes / 1000))} KB` : `${(bytes / 1_000_000).toFixed(1)} MB`)
