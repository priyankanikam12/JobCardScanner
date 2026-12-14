// web\src\components\RequireMenuPage.tsx
import type { ReactNode } from 'react'
import { Navigate } from 'react-router-dom'
import { useStaffAuth } from '../auth/StaffAuthContext'
import { NAV_ITEMS, useMenuAccess } from './StaffLayout'

/**
 * 2026-12-14 ("why caredesk page not open after having access?"): RequireRole checks a FIXED role list written in App.tsx, so a page granted to another role on
 * Admin: Menu Access showed in that role's sidebar but the route then bounced them back to the Dashboard. This guard uses the SAME rule as the sidebar
 * (useMenuAccess().isVisibleForCurrentRole): the page opens when Menu Access (or the page's shipped default roles) lets this user see it.
 * Waits until the Menu Access settings have loaded, so a granted user is not redirected before the grant arrives.
 * Used only where wired in App.tsx (Care Desk first). The server still enforces its own policy on every API call.
 */
export function RequireMenuPage({ navKey, children }: { navKey: string; children: ReactNode }) {
  const { profile } = useStaffAuth()
  const { isVisibleForCurrentRole, loaded } = useMenuAccess()
  if (!profile || !loaded) return null
  const item = NAV_ITEMS.find((n) => n.key === navKey)
  if (!item || !isVisibleForCurrentRole(item)) return <Navigate to="/dashboard" replace />
  return <>{children}</>
}
