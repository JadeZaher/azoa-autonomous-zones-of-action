import { redirect } from 'next/navigation'

/** Old connector link; the run's approvals live under Action required. */
export default async function MovedToApprovals({ params }: { params: Promise<{ runId: string }> }) {
  const { runId } = await params
  redirect(`/approvals/runs/${encodeURIComponent(runId)}`)
}
