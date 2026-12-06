'use client'

import { useEffect, useRef } from 'react'

/** First wait between reads, and the longest wait the backoff grows to (tests shorten both). */
export const pollTiming = { startMs: 3000, capMs: 10000 }

/** What one poll tells the loop: `rateLimited` with the server's `Retry-After` makes the next wait at least that long. */
export interface PollOutcome { rateLimited?: boolean; retryAfterSeconds?: number }

/**
 * Re-reads while `enabled`: 3 s growing by half each time to a 10 s cap, no reads while the tab is hidden (one immediate read and a
 * reset when it is shown again), and a rate-limited answer waits at least its `Retry-After` instead of becoming an error.
 */
export function useBackoffPolling(enabled: boolean, poll: () => Promise<PollOutcome | void>) {
  const latestPoll = useRef(poll)
  latestPoll.current = poll

  useEffect(() => {
    if (!enabled) return
    let timer: ReturnType<typeof setTimeout> | undefined
    let delay = pollTiming.startMs
    let stopped = false

    const schedule = (milliseconds: number) => { clearTimeout(timer); timer = setTimeout(() => void tick(), milliseconds) }
    const tick = async () => {
      if (stopped || document.hidden) return
      const outcome = await latestPoll.current()
      if (stopped) return
      const wait = outcome?.rateLimited ? Math.max((outcome.retryAfterSeconds ?? 0) * 1000, delay) : delay
      delay = Math.min(pollTiming.capMs, Math.round(delay * 1.5))
      schedule(wait)
    }
    const onVisibility = () => {
      if (document.hidden) { clearTimeout(timer); return }
      delay = pollTiming.startMs
      schedule(0)
    }

    document.addEventListener('visibilitychange', onVisibility)
    schedule(delay)
    return () => { stopped = true; clearTimeout(timer); document.removeEventListener('visibilitychange', onVisibility) }
  }, [enabled])
}
