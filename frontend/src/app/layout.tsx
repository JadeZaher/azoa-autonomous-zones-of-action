import type { Metadata, Viewport } from 'next'
import { headers } from 'next/headers'
import localFont from 'next/font/local'
import { NetworkProvider } from '@/lib/network-context'
import { DebugProvider } from '@/lib/debug-context'
import { AzoaProvider } from '@/lib/azoa-context'
import { TooltipProvider } from '@/components/ui/tooltip'
import {
  absoluteUrl,
  injectsRuntimeApi,
  jsonLdGraph,
  publicDocument,
  requestPath,
  SHARE_IMAGE_META,
  SITE,
} from '@/content/public-documents'
import { resolveInternalApiUrl, resolveServerApiUrl } from '@/lib/runtime-config'
import { readNodePosture, type NodePosture } from '@/lib/node-posture'
import { NodePostureProvider } from '@/components/shared/node-posture'
import './globals.css'

// Self-hosted latin subsets: `next build` makes no network call (see frontend/src/app/fonts/AGENTS.md).
const spaceGrotesk = localFont({
  src: './fonts/space-grotesk-latin-variable.woff2',
  weight: '300 700',
  display: 'swap',
  variable: '--font-sans',
})
const plexMono = localFont({
  src: [
    { path: './fonts/ibm-plex-mono-latin-400.woff2', weight: '400', style: 'normal' },
    { path: './fonts/ibm-plex-mono-latin-500.woff2', weight: '500', style: 'normal' },
  ],
  display: 'swap',
  adjustFontFallback: false,
  variable: '--font-mono',
})

const FEED_INDEXES = new Set(['/', '/blog', '/notes', '/news', '/workflows'])

export async function generateMetadata(): Promise<Metadata> {
  const path = requestPath((await headers()).get('x-azoa-path'))
  const page = path ? publicDocument(path) : undefined
  const title = page?.title ?? (path ? 'AZOA' : 'AZOA — Autonomous Zones of Action')
  const description = page?.description ?? (path
    ? 'This AZOA route is not a public page.'
    : 'Open-source engine for financial workflows, circular economies, operational processes, and grants — built from shared, trustworthy primitives.')
  return {
    metadataBase: new URL(SITE),
    title,
    description,
    authors: [{ name: 'Escherbridge' }],
    publisher: 'Escherbridge',
    robots: page ? { index: page.index, follow: true } : path ? { index: false, follow: false } : undefined,
    alternates: page
      ? {
          canonical: absoluteUrl(page.path),
          ...(FEED_INDEXES.has(page.path) ? { types: { 'application/rss+xml': `${SITE}/feed.xml` } } : {}),
        }
      : undefined,
    icons: {
      icon: [
        { url: '/favicons/azoa-favicon-32.png', sizes: '32x32', type: 'image/png' },
        { url: '/favicons/azoa-favicon-48.png', sizes: '48x48', type: 'image/png' },
      ],
      apple: [{ url: '/favicons/azoa-favicon-180.png', sizes: '180x180', type: 'image/png' }],
    },
    appleWebApp: {
      capable: true,
      statusBarStyle: 'black-translucent',
      title: 'AZOA',
    },
    openGraph: {
      url: page ? absoluteUrl(page.path) : undefined,
      title: page ? title : undefined,
      description: page ? description : undefined,
      type: page?.kind === 'article' ? 'article' : 'website',
      publishedTime: page?.publishedAt,
      modifiedTime: page?.modifiedAt,
      images: [SHARE_IMAGE_META],
    },
    twitter: {
      card: 'summary_large_image',
      title: page ? title : undefined,
      description: page ? description : undefined,
      images: [SHARE_IMAGE_META],
    },
  }
}

/** The node's own answer (GET /api/network); an unconfigured or unreachable API reads as `unknown`. */
async function currentNodePosture(): Promise<NodePosture> {
  try {
    return await readNodePosture(resolveInternalApiUrl())
  } catch {
    return 'unknown'
  }
}

export const viewport: Viewport = {
  width: 'device-width',
  initialScale: 1,
  themeColor: '#171513',
}

// Force per-request rendering so resolveServerApiUrl() reads the live
// process.env.API_URL at request time. Without this Next.js statically
// pre-renders the layout at build time (when API_URL is unset), baking the
// localhost fallback into window.__RUNTIME_CONFIG__ — the runtime-config seam
// only works if the layout is dynamic. See src/lib/runtime-config.ts.
export const dynamic = 'force-dynamic'

// Server Component: re-reads process.env on every request, so this is the
// seam that makes the API URL runtime-resolvable (see lib/runtime-config.ts).
export default async function RootLayout({
  children,
}: {
  children: React.ReactNode
}) {
  const path = requestPath((await headers()).get('x-azoa-path'))
  const posture = await currentNodePosture()
  const jsonLd = JSON.stringify(jsonLdGraph(path))
    .replace(/</g, '\\u003c')
    .replace(/\u2028/g, '\\u2028')
    .replace(/\u2029/g, '\\u2029')
  const runtimeConfig = injectsRuntimeApi(path) ? { apiUrl: resolveServerApiUrl() } : null
  // Escape script-breaking chars so an env-sourced value can't close the tag.
  const serializedConfig = runtimeConfig
    ? JSON.stringify(runtimeConfig).replace(/</g, '\\u003c').replace(/\u2028/g, '\\u2028').replace(/\u2029/g, '\\u2029')
    : null
  return (
    <html lang="en" className="dark">
      <body className={`${spaceGrotesk.variable} ${plexMono.variable} font-sans antialiased`}>
        <script type="application/ld+json" dangerouslySetInnerHTML={{ __html: jsonLd }} />
        {/* Injected at request time — NOT a build-time constant. Omitted on public pages. */}
        {serializedConfig ? (
          <script
            id="__RUNTIME_CONFIG__"
            dangerouslySetInnerHTML={{
              __html: `window.__RUNTIME_CONFIG__=${serializedConfig};`,
            }}
          />
        ) : null}
        <NetworkProvider>
          <DebugProvider>
            <AzoaProvider>
              <TooltipProvider>
                <NodePostureProvider posture={posture}>{children}</NodePostureProvider>
              </TooltipProvider>
            </AzoaProvider>
          </DebugProvider>
        </NetworkProvider>
      </body>
    </html>
  )
}
