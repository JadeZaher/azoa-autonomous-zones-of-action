import { OrganizationAdminGate } from '@/components/shared/organization-admin-gate'

/** Tenant administration: see components/shared/organization-admin-gate.tsx. */
export default function Layout({ children }: { children: React.ReactNode }) {
  return <OrganizationAdminGate>{children}</OrganizationAdminGate>
}
