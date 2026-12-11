// Push-only Service Worker: intentionally does not attach a `fetch` listener
// so wallet, financial workflow, and operator API payloads are never cached.
function safeNotificationPath(value) {
  if (
    typeof value !== 'string' ||
    !value.startsWith('/') ||
    value.startsWith('//') ||
    value.includes('\\') ||
    /[\u0000-\u001f\u007f]/.test(value)
  ) {
    return '/overview'
  }
  try {
    const url = new URL(value.trim(), self.location.origin)
    if (
      url.origin !== self.location.origin ||
      !url.pathname.startsWith('/') ||
      url.pathname.startsWith('//') ||
      url.pathname.includes('\\')
    ) {
      return '/overview'
    }
    return url.pathname + url.search + url.hash
  } catch {
    return '/overview'
  }
}

self.addEventListener('install', (event) => {
  event.waitUntil(self.skipWaiting())
})

self.addEventListener('activate', (event) => {
  event.waitUntil(self.clients.claim())
})

function sanitizePushText(value, maxLength, fallback) {
  if (typeof value !== 'string') return fallback
  const cleaned = value.replace(/[\u0000-\u001f\u007f]/g, ' ').trim()
  if (!cleaned) return fallback
  return cleaned.length > maxLength ? `${cleaned.slice(0, maxLength - 1)}…` : cleaned
}

self.addEventListener('push', (event) => {
  let payload = {}
  try {
    payload = event.data ? event.data.json() : {}
  } catch {
    // Generic notification preview below avoids leaking malformed payloads.
  }
  const title = sanitizePushText(payload?.title, 80, 'AZOA update')
  const options = {
    body: sanitizePushText(payload?.body, 160, 'You have a new update in AZOA.'),
    icon: '/favicons/azoa-favicon-192.png',
    badge: '/favicons/azoa-favicon-48.png',
    data: { url: safeNotificationPath(payload?.url) },
  }
  event.waitUntil(self.registration.showNotification(title, options))
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  const destination = new URL(
    safeNotificationPath(event.notification.data?.url),
    self.location.origin,
  ).href

  event.waitUntil(
    self.clients
      .matchAll({ type: 'window', includeUncontrolled: true })
      .then(async (clients) => {
        for (const client of clients) {
          try {
            if (
              new URL(client.url).origin === self.location.origin &&
              'navigate' in client
            ) {
              const navigated = await client.navigate(destination)
              if (navigated && 'focus' in navigated) {
                return await navigated.focus()
              }
            }
          } catch {
            // Try the next open window or open a new window below.
          }
        }
        return self.clients.openWindow(destination)
      }),
  )
})
