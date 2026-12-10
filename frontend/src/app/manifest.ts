import type { MetadataRoute } from 'next'

export default function manifest(): MetadataRoute.Manifest {
  return {
    name: 'AZOA — Autonomous Zones of Action',
    short_name: 'AZOA',
    description:
      'Open-source engine for financial workflows, circular economies, operational processes, and grants.',
    start_url: '/overview',
    scope: '/',
    display: 'standalone',
    background_color: '#171513',
    theme_color: '#171513',
    icons: [
      {
        src: '/favicons/azoa-favicon-192.png',
        sizes: '192x192',
        type: 'image/png',
        purpose: 'any',
      },
      {
        src: '/brand/azoa-logo.svg',
        sizes: 'any',
        type: 'image/svg+xml',
        purpose: 'maskable',
      },
    ],
  }
}
