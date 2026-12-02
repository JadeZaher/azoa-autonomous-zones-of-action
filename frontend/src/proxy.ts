import { NextResponse } from 'next/server'
import type { NextRequest } from 'next/server'
import { canonicalRedirectUrl } from '@/lib/canonical-origin'

export function proxy(request: NextRequest) {
  const forwardedHost = request.headers.get('x-forwarded-host')?.split(',')[0]?.trim()
  const canonical = canonicalRedirectUrl(
    {
      pathname: request.nextUrl.pathname,
      search: request.nextUrl.search,
      host: forwardedHost || request.headers.get('host'),
    },
    process.env.PUBLIC_ORIGIN,
  )
  if (canonical) return NextResponse.redirect(canonical, 308)

  const headers = new Headers(request.headers)
  headers.set('x-azoa-path', request.nextUrl.pathname)
  return NextResponse.next({ request: { headers } })
}

export const config = {
  matcher: ['/((?!_next/static|_next/image|favicon.ico|brand/|favicons/|og/).*)'],
}
