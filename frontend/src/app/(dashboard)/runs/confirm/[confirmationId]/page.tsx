import { redirect } from 'next/navigation'

/** Old connector link; start confirmations live under Action required. */
export default async function MovedToApprovals({ params }: { params: Promise<{ confirmationId: string }> }) {
  const { confirmationId } = await params
  redirect(`/approvals/start/${encodeURIComponent(confirmationId)}`)
}
