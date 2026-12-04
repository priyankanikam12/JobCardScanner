// web\src\components\LocationManager.tsx  (NEW, 2026-12-04)
// "active deactive location functionality": lists a dealer's locations with an Activate / Deactivate button (PUT /api/dealer-locations/{code}/active). A deactivated location disappears from every
// Location dropdown, cannot be given to an employee and cannot receive stock; its stock history stays. The ERP sync keeps a hand-deactivated location off.
import { useState } from 'react'
import { staffApi } from '../api/client'
import '../pages/staff/PartUploadPage.css'

export interface ManagedLocation {
  locCode: string; locName: string; isActive: boolean
  manuallyDeactivated?: boolean; deactivatedReason?: string | null; deactivatedBy?: string | null
}

export function LocationManager({ locations, canManage, onChanged }: { locations: ManagedLocation[]; canManage: boolean; onChanged: () => void }) {
  const [busy, setBusy] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  const toggle = async (l: ManagedLocation) => {
    setError(null)
    const call = (isActive: boolean, reason: string | null, confirm: boolean) =>
      staffApi.put(`/api/dealer-locations/${encodeURIComponent(l.locCode)}/active`, { isActive, reason }, { params: confirm ? { confirm: true } : undefined })
    try {
      setBusy(l.locCode)
      if (l.isActive) {
        const reason = window.prompt(`Deactivate ${l.locName} (${l.locCode})?\nIt will disappear from all Location lists and cannot be given to employees or receive stock.\n\nReason (min 5 characters):`)
        if (reason === null) return
        if (reason.trim().length < 5) { setError('A reason of at least 5 characters is required.'); return }
        try { await call(false, reason.trim(), false) }
        catch (err: unknown) {
          const e = err as { response?: { status?: number; data?: { code?: string; message?: string } } }
          if (e.response?.status === 409 && e.response.data?.code === 'LOCATION_HAS_STOCK') {
            if (!window.confirm(`${e.response.data.message}\n\nDeactivate anyway?`)) return
            await call(false, reason.trim(), true)
          } else throw err
        }
      } else {
        if (!window.confirm(`Activate ${l.locName} (${l.locCode}) again?`)) return
        await call(true, null, false)
      }
      onChanged()
    } catch (err: unknown) {
      const e = err as { response?: { data?: { message?: string } } }
      setError(e.response?.data?.message ?? 'Could not change the location.')
    } finally { setBusy(null) }
  }

  return (
    <div className="card">
      <h3 style={{ marginTop: 0 }}>Locations <span className="muted" style={{ fontSize: 13, fontWeight: 400 }}>{locations.filter((l) => l.isActive).length} active · {locations.filter((l) => !l.isActive).length} inactive</span></h3>
      {error && <p className="error-text">{error}</p>}
      <div className="pu-loc-grid">
        {locations.map((l) => (
          <div key={l.locCode} className={`pu-loc${l.isActive ? '' : ' inactive'}`}>
            <div style={{ display: 'flex', justifyContent: 'space-between', gap: 8, alignItems: 'flex-start' }}>
              <div><div className="pu-loc-name">{l.locName}</div><div className="pu-loc-code">{l.locCode}</div></div>
              <span className={`pu-chip ${l.isActive ? 'on' : 'off'}`}>{l.isActive ? 'Active' : 'Inactive'}</span>
            </div>
            {!l.isActive && l.manuallyDeactivated && <div className="muted" style={{ fontSize: 12 }}>Deactivated{l.deactivatedBy ? ` by ${l.deactivatedBy}` : ''}{l.deactivatedReason ? ` - ${l.deactivatedReason}` : ''}</div>}
            {!l.isActive && !l.manuallyDeactivated && <span className="pu-chip erp" style={{ alignSelf: 'flex-start' }}>Inactive in ERP</span>}
            {canManage && (l.isActive || l.manuallyDeactivated) && (
              <button className={`btn btn-sm${l.isActive ? ' btn-danger' : ''}`} style={{ alignSelf: 'flex-start' }} disabled={busy === l.locCode} onClick={() => toggle(l)}>
                {busy === l.locCode ? 'Please wait…' : l.isActive ? 'Deactivate' : 'Activate'}
              </button>
            )}
          </div>
        ))}
        {locations.length === 0 && <p className="muted">No locations found.</p>}
      </div>
    </div>
  )
}
