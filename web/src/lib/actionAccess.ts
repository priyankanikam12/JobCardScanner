// web\src\lib\actionAccess.ts
import { useEffect, useState } from 'react'
import { staffApi } from '../api/client'
import { useStaffAuth } from '../auth/StaffAuthContext'

/**
 * 2026-12-14 - "Action access" (Admin: Menu Access): per sidebar page and role, which of View / Edit / Delete / Print / Update are allowed.
 * NO saved row for a page + role = today's behaviour (every button the page already showed to that role). System Admin always has everything.
 * Pages call  const { can } = useActionAccess('repair-bill-new')  and wrap each existing button:  {can('delete') && <button ...>}.
 * The API enforces Edit / Update / Delete for writes too (Services/ActionAccessFilter.cs); View and Print are applied here in the web app.
 *
 * Meaning of the five actions (the same on every page):
 *   view   = open / see a record's details and lists          edit   = add a new record or change a record's fields
 *   delete = remove / cancel a record                         print  = print / PDF / download Excel of a record or list
 *   update = status and workflow steps (Confirm, Save as Invoice, stage change, stock transfer, Import / Sync)
 */
export type ActionName = 'view' | 'edit' | 'delete' | 'print' | 'update'

export const ACTIONS: { key: ActionName; label: string; hint: string }[] = [
  { key: 'view', label: 'View', hint: 'Open / see details' },
  { key: 'edit', label: 'Edit', hint: 'Add or change a record' },
  { key: 'delete', label: 'Delete', hint: 'Remove / cancel' },
  { key: 'print', label: 'Print', hint: 'Print, PDF, Excel download' },
  { key: 'update', label: 'Update', hint: 'Status, workflow, import, transfer' },
]

export interface ActionRow { navKey: string; role: string; actions: string[] }

let cache: ActionRow[] = []
let loadedAt = 0
let inflight: Promise<ActionRow[]> | null = null
const listeners = new Set<(rows: ActionRow[]) => void>()

function publish(rows: ActionRow[]) {
  cache = rows
  loadedAt = Date.now()
  listeners.forEach((l) => l(rows))
}

/** Reads the saved rows (shared by every page; at most one request per minute). A failed read keeps what is cached = nothing hidden. */
export function loadActionRows(force = false): Promise<ActionRow[]> {
  if (!force && loadedAt > 0 && Date.now() - loadedAt < 60_000) return Promise.resolve(cache)
  if (inflight) return inflight
  inflight = staffApi
    .get<ActionRow[]>('/api/menu-access/actions')
    .then((res) => { publish(Array.isArray(res.data) ? res.data : []); return cache })
    .catch(() => cache)
    .finally(() => { inflight = null })
  return inflight
}

/** Called by the Menu Access page right after a successful Save so every open page sees the new rules at once. */
export function setActionRows(rows: ActionRow[]) { publish(rows) }

export function useActionAccess(navKey: string) {
  const { profile } = useStaffAuth()
  const [rows, setRows] = useState<ActionRow[]>(cache)
  useEffect(() => {
    let alive = true
    const l = (r: ActionRow[]) => { if (alive) setRows(r) }
    listeners.add(l)
    void loadActionRows().then((r) => { if (alive) setRows(r) })
    return () => { alive = false; listeners.delete(l) }
  }, [])

  const can = (action: ActionName): boolean => {
    if (!profile || !profile.role) return true
    if (profile.role === 'SystemAdmin') return true
    const identities: string[] = [profile.role]
    if (profile.designation === 'Captain' || profile.designation === 'ViceCaptain') identities.push(profile.designation)
    const mine = rows.filter((r) => r.navKey === navKey && identities.includes(r.role))
    if (mine.length === 0) return true
    return mine.some((r) => r.actions.includes(action))
  }
  return { can }
}
