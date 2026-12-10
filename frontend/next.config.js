const path = require('path')

/** @type {import('next').NextConfig} */
const nextConfig = {
  reactStrictMode: true,
  turbopack: {
    // Repo root, not `frontend/`. `azoa-sdk` is a path dependency symlinked to
    // the sibling `sdk/azoa-wallet`, and Turbopack cannot resolve a link that
    // escapes its root — pinning the root to __dirname makes every `azoa-sdk`
    // import fail to resolve at build time (tsc and vitest resolve it fine, so
    // the failure only appears in `next build`).
    root: path.join(__dirname, '..'),
    resolveAlias: {
      react: { browser: './frontend/node_modules/react' },
      'react-dom': { browser: './frontend/node_modules/react-dom' },
    },
  },
  // NOTE: no NEXT_PUBLIC_API_URL here on purpose — that bakes the API URL at
  // `next build` time, which is the bug this file fixes. The API URL is
  // resolved at request time instead (see src/lib/runtime-config.ts).
  images: {
    remotePatterns:
      process.env.NODE_ENV === 'production'
        ? []
        : [
            {
              protocol: 'http',
              hostname: 'localhost',
            },
          ],
  },
  // Transpile the published SDK package for Next.js bundling
  transpilePackages: ['azoa-sdk'],
  async redirects() {
    return [
      { source: '/workflows/action-graphs', destination: '/workflows', permanent: true },
      { source: '/workflows/grants-and-bounties', destination: '/workflows', permanent: true },
      { source: '/rss.xml', destination: '/feed.xml', permanent: true },
    ]
  },
  async headers() {
    return [
      {
        // Android App Links file: must be application/json and unredirected on the canonical host.
        source: '/.well-known/assetlinks.json',
        headers: [{ key: 'Content-Type', value: 'application/json' }],
      },
      {
        source: '/sw.js',
        headers: [
          { key: 'Content-Type', value: 'application/javascript; charset=utf-8' },
          { key: 'Cache-Control', value: 'no-cache, no-store, must-revalidate' },
          { key: 'Service-Worker-Allowed', value: '/' },
        ],
      },
      {
        source: '/(.*)',
        headers: [
          { key: 'X-Content-Type-Options', value: 'nosniff' },
          { key: 'X-Frame-Options', value: 'DENY' },
          // No other Content-Security-Policy is set in this app; keep any future one in this block rather than adding a second header.
          { key: 'Content-Security-Policy', value: "frame-ancestors 'none'" },
          { key: 'Referrer-Policy', value: 'strict-origin-when-cross-origin' },
          {
            key: 'Permissions-Policy',
            value: 'camera=(), microphone=(), geolocation=(), payment=(), usb=()',
          },
          ...(process.env.NODE_ENV === 'production'
            ? [{ key: 'Strict-Transport-Security', value: 'max-age=31536000; includeSubDomains' }]
            : []),
        ],
      },
    ]
  },
}

module.exports = nextConfig
