// web\src\components\ActionAccessPanel.tsx
import { useEffect, useMemo, useState } from 'react'
import { staffApi } from '../api/client'
import { NAV_ITEMS } from './StaffLayout'
import { ACTIONS, loadActionRows, setActionRows, type ActionName, type ActionRow } from '../lib/actionAccess'

/**
 * 2026-12-14 - Action access (buttons), role first: choose a role, then one grid of the pages that role can open, with View / Edit / Delete / Print / Update tick boxes per page.
 * Ticked = allowed (all ticked = today's behaviour, nothing saved for that page). Unticked = that button is hidden in the web app and, for Edit / Update / Delete, refused by the API.
 * Only a page with at least one unticked action is saved as a row. System Admin is never restricted. Nothing is saved until "Save action access" is pressed.
 */
const ROLES = ['ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'Supervisor', 'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'Captain', 'ViceCaptain']
const ALL: ActionName[] = ACTIONS.map((a) => a.key)

type RuleMap = Record<string, Set<ActionName>>   // key = `${navKey}|${role}`; present only when something is unticked
const k = (nav: string, role: string) => `${nav}|${role}`

// which roles can open a page = the SAVED Menu Access setting (the same rule the sidebar uses): Role Sidebar Mode ON for a role -> only pages ticked for it; otherwise the page's saved role list, else the page's default roles.
type Overrides = Record<string, string[]>
type Modes = Record<string, boolean>
function roleHasPage(role: string, navKey: string, defaults: readonly string[] | undefined, overrides: Overrides, modes: Modes): boolean {
  const ov = overrides[navKey]
  if (modes[role]) return !!ov && ov.length > 0 && ov.includes(role)
  const list = ov !== undefined ? (ov.length > 0 ? ov : undefined) : defaults
  return list === undefined || list.includes(role)
}

export function ActionAccessPanel() {
  // sidebar pages + routes in App.tsx that are not in the sidebar (their buttons are gated by the same five actions)
  const pages = useMemo(() => {
    const fromNav = NAV_ITEMS.map((n) => ({ key: n.key, label: n.label, roles: n.roles as readonly string[] | undefined }))
    const have = new Set(fromNav.map((p) => p.key))
    const mgr = ['WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin'] as const
    const extras = [
      { key: 'oem-models', label: 'OEM Model Master', roles: mgr },
      { key: 'oem-model-warranties', label: 'OEM Model Warranty', roles: mgr },
      { key: 'battery-warranty-schemes', label: 'Battery Warranty Schemes', roles: mgr },
      { key: 'dealer-role-report', label: 'Dealer Role Report', roles: undefined },
    ]
    return [...fromNav, ...extras.filter((e) => !have.has(e.key))]
  }, [])
  const [role, setRole] = useState('DealerAdmin')
  const [search, setSearch] = useState('')
  const [overrides, setOverrides] = useState<Overrides>({})
  const [modes, setModes] = useState<Modes>({})
  const [rules, setRules] = useState<RuleMap>({})
  const [dirty, setDirty] = useState(false)
  const [saving, setSaving] = useState(false)
  const [msg, setMsg] = useState<{ kind: 'ok' | 'err'; text: string } | null>(null)

  useEffect(() => {
    void staffApi.get<{ navKey: string; roles: string[] }[]>('/api/menu-access').then((res) => {
      const o: Overrides = {}
      res.data.forEach((r) => { o[r.navKey] = r.roles })
      setOverrides(o)
    }).catch(() => undefined)
    void staffApi.get<{ role: string; onlyShowChecked: boolean }[]>('/api/menu-access/role-modes').then((res) => {
      const m: Modes = {}
      res.data.forEach((r) => { m[r.role] = r.onlyShowChecked })
      setModes(m)
    }).catch(() => undefined)
    void loadActionRows(true).then((rows) => {
      const m: RuleMap = {}
      rows.forEach((r) => { m[k(r.navKey, r.role)] = new Set(r.actions.filter((a): a is ActionName => (ALL as string[]).includes(a))) })
      setRules(m)
    })
  }, [])

  const shown = useMemo(
    () => pages.filter((p) => roleHasPage(role, p.key, p.roles, overrides, modes) && p.label.toLowerCase().includes(search.trim().toLowerCase())),
    [pages, role, overrides, modes, search],
  )
  const current = (nav: string): Set<ActionName> => rules[k(nav, role)] ?? new Set(ALL)

  const apply = (fn: (m: RuleMap) => void) => {
    setRules((prev) => {
      const next: RuleMap = {}
      Object.entries(prev).forEach(([key, v]) => { next[key] = new Set(v) })
      fn(next)
      return next
    })
    setDirty(true)
    setMsg(null)
  }
  const setCell = (m: RuleMap, nav: string, a: ActionName, on: boolean) => {
    const s = new Set(m[k(nav, role)] ?? ALL)
    if (on) s.add(a); else s.delete(a)
    if (s.size === ALL.length) delete m[k(nav, role)]; else m[k(nav, role)] = s
  }
  const toggleCell = (nav: string, a: ActionName) => apply((m) => setCell(m, nav, a, !current(nav).has(a)))
  const toggleRow = (nav: string) => apply((m) => {
    const all = current(nav).size === ALL.length
    if (all) m[k(nav, role)] = new Set<ActionName>(); else delete m[k(nav, role)]
  })
  const toggleColumn = (a: ActionName) => apply((m) => {
    const on = !shown.every((p) => current(p.key).has(a))
    shown.forEach((p) => setCell(m, p.key, a, on))
  })
  const resetRole = () => apply((m) => { pages.forEach((p) => delete m[k(p.key, role)]) })

  const save = async () => {
    setSaving(true); setMsg(null)
    const body: ActionRow[] = Object.entries(rules).map(([key, set]) => {
      const [navKey, r] = key.split('|')
      return { navKey, role: r, actions: Array.from(set) }
    })
    try {
      await staffApi.put('/api/menu-access/actions', body)
      setActionRows(body)
      setDirty(false)
      setMsg({ kind: 'ok', text: `Saved. ${body.length} page setting(s) have something unticked; every other page keeps today's behaviour.` })
    } catch (err) {
      const e = err as { response?: { status?: number; data?: { message?: string } } }
      setMsg({ kind: 'err', text: `Save failed (${e?.response?.data?.message ?? 'HTTP ' + (e?.response?.status ?? 'no response')})` })
    } finally { setSaving(false) }
  }

  const restrictedForRole = pages.filter((p) => rules[k(p.key, role)]).length
  const cell: React.CSSProperties = { textAlign: 'center', width: 90 }
  const box: React.CSSProperties = { width: 18, height: 18, cursor: 'pointer' }

  return (
    <div className="card">
      <h3 style={{ marginTop: 0 }}>Action access (buttons)</h3>
      <p className="muted" style={{ marginTop: -4, fontSize: 13 }}>
        Choose a role. The grid lists the pages that role can open (as saved in <strong>Pages and roles</strong>). <strong>Ticked = allowed</strong>; untick what the role must not do.
        Edit / Update / Delete are also refused by the server; View and Print are applied in the web app. System Admin always has full access.
      </p>
      {msg && (
        <p style={{ margin: '0 0 12px', padding: '10px 12px', borderRadius: 8, fontSize: 13, background: msg.kind === 'ok' ? '#ecfdf3' : '#fef2f2', color: msg.kind === 'ok' ? '#065f46' : '#991b1b' }}>{msg.text}</p>
      )}

      <div style={{ display: 'flex', gap: 12, alignItems: 'flex-end', flexWrap: 'wrap', padding: 14, border: '1px solid var(--border, #e5e7eb)', borderRadius: 10, marginBottom: 14 }}>
        <label style={{ display: 'flex', flexDirection: 'column', gap: 4, minWidth: 240 }}>
          <span className="muted" style={{ fontSize: 13 }}>Select Role</span>
          <select value={role} onChange={(e) => setRole(e.target.value)} style={{ padding: '8px 10px', fontSize: 15 }}>
            {ROLES.map((r) => <option key={r} value={r}>{r}</option>)}
          </select>
        </label>
        <label style={{ display: 'flex', flexDirection: 'column', gap: 4, minWidth: 220 }}>
          <span className="muted" style={{ fontSize: 13 }}>Find page</span>
          <input value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Type a page name" style={{ padding: '8px 10px', fontSize: 15 }} />
        </label>
        <span className="tc-chip"><b>{shown.length}</b> page(s) · <b>{restrictedForRole}</b> restricted for {role}</span>
        <button type="button" className="btn" onClick={resetRole} disabled={restrictedForRole === 0} title="Tick everything again for this role on every page">Reset {role}</button>
      </div>

      <div style={{ maxHeight: '58vh', overflow: 'auto', border: '1px solid var(--border, #e5e7eb)', borderRadius: 10 }}>
        <table className="table" style={{ margin: 0, width: '100%' }}>
          <thead style={{ position: 'sticky', top: 0, background: '#f1f5f9', zIndex: 1 }}>
            <tr>
              <th>Role</th>
              <th>Page Name</th>
              <th style={cell} title="Tick or untick the whole row">All</th>
              {ACTIONS.map((a) => (
                <th key={a.key} style={cell} title={a.hint}>
                  <label style={{ display: 'inline-flex', gap: 6, alignItems: 'center', cursor: 'pointer' }}>
                    <input type="checkbox" style={box} disabled={shown.length === 0} checked={shown.length > 0 && shown.every((p) => current(p.key).has(a.key))} onChange={() => toggleColumn(a.key)} aria-label={`${a.label} for every page`} />
                    {a.label}
                  </label>
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {shown.length === 0 && (
              <tr><td colSpan={ACTIONS.length + 3} className="muted">No page found for {role}. Give the role pages in "Pages and roles" first (and Save there).</td></tr>
            )}
            {shown.map((p) => {
              const set = current(p.key)
              return (
                <tr key={p.key} style={{ background: rules[k(p.key, role)] ? 'rgba(245, 158, 11, 0.08)' : undefined }}>
                  <td className="muted" style={{ fontSize: 13 }}>{role}</td>
                  <td>{p.label}</td>
                  <td style={cell}><input type="checkbox" style={box} checked={set.size === ALL.length} onChange={() => toggleRow(p.key)} aria-label={`${p.label} all actions`} /></td>
                  {ACTIONS.map((a) => (
                    <td key={a.key} style={cell}>
                      <input type="checkbox" style={box} checked={set.has(a.key)} onChange={() => toggleCell(p.key, a.key)} aria-label={`${p.label} ${a.label}`} />
                    </td>
                  ))}
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>

      <div style={{ display: 'flex', gap: 8, alignItems: 'center', marginTop: 12 }}>
        {dirty && <span className="tc-chip tc-chip-warn">Unsaved changes</span>}
        <button type="button" className="btn btn-primary" disabled={saving || !dirty} onClick={save}>{saving ? 'Saving…' : 'Save action access'}</button>
      </div>
    </div>
  )
}
