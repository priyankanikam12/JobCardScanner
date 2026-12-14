// web\src\pages\admin\MenuAccessPage.tsx
import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { staffApi } from '../../api/client'
import { NAV_ITEMS } from '../../components/StaffLayout'
import { Pagination } from '../../components/Pagination'
import { ActionAccessPanel } from '../../components/ActionAccessPanel'
import { SortTh, TableSearch, useTableView, type Column } from '../../components/TableControls'
import type { StaffRole } from '../../types'

/**
 * "Admin: Menu Access" (2026-09-29, SECTION 155 - "for sidebar menu acces provide page make foe
 * which role which menu wants to shown a every where"). Lets a CorporateAdmin/SystemAdmin change,
 * per sidebar item, which roles can see it - without a code deploy - by writing rows to the new
 * GET/PUT /api/menu-access (see backend/JobCardScanner.Api/Controllers/MenuAccessController.cs).
 *
 * Every row here is one entry from web/src/components/StaffLayout.tsx's own NAV_ITEMS - the exact
 * same list that drives the real sidebar, so this page can never drift out of sync with what pages
 * actually exist (a new page added to NAV_ITEMS automatically gets a row here too, no separate
 * list to maintain).
 *
 * ROLE LIST BELOW is every StaffRole name that has actually appeared in this codebase this
 * session (confirmed via NAV_ITEMS' own `roles` arrays and LabourMasterController.cs's doc
 * comment mentioning "ServiceAdvisor/Technician/PartsUser/Cashier"), PLUS Captain/ViceCaptain
 * added 2026-10-01 per explicit request (see that line's own doc comment just above ALL_ROLES for
 * the naming caveat and what's still needed to make these two real end-to-end) - I don't have your
 * real Models/User.cs or the StaffRole enum's full definition in this session, so if you have a
 * role that hasn't appeared anywhere I've seen, it won't show as a checkbox option here yet. Tell
 * me the missing name(s) and I'll add them - a one-line change.
 *
 * "Restrict to specific roles" toggle OFF (the default for any item that has no override saved
 * yet) means "everyone" - matching NAV_ITEMS' own convention of roles being left undefined.
 * Turning it ON reveals the checkboxes and starts from that item's CURRENT effective roles (the
 * saved override if one exists, otherwise the shipped code default) so you're editing from what's
 * actually in effect right now, not a blank slate.
 *
 * SECTION 170 (2026-09-30) "menu assign page fix which sidebar access provide oinly that shown in
 * sidebar other dont need to see only give 3 sidebar menu acess only in sidebar this 3 option" -
 * added the "Role Sidebar Mode" panel below the per-item table. The per-item table above is
 * unchanged and still works exactly as it always did (fail-open: unrestricted unless you say
 * otherwise). The NEW panel adds a per-ROLE toggle, backed by GET/PUT /api/menu-access/role-modes
 * (Models/RoleMenuMode.cs): turning "Only show checked items" ON for a role flips that role from
 * fail-open to an allow-list - it will then see ONLY the items you've explicitly checked for it in
 * the table above (including any item currently set to "everyone" - that no longer includes an
 * allow-listed role once its toggle is on), and any brand new page added later stays hidden from
 * that role until you explicitly check it too. This is the fix for "only give 3 sidebar menu
 * access" - turn the toggle on for the role, then go check exactly the 3 items you want visible to
 * it in the table above (toggling "Restrict to specific roles" on for each one if it isn't
 * already) - everything else is now hidden automatically, with no need to touch every other row.
 */

// 2026-10-01 ("Captain / Technician / Vice Captain ... this role also add"): added Captain and
// ViceCaptain below, alongside the existing Technician. NAMING - Interpretation/Assumption, not
// confirmed: your screenshot showed "Vice Captain" with a space (as Designation-dropdown display
// text), but every other role in this codebase is a single PascalCase word with no space
// (ServiceAdvisor, WorkshopManager, DealerAdmin, ...) - I used 'ViceCaptain' to match that
// convention. If the real backend enum value is spelled differently (e.g. "Vice_Captain" or
// "VC"), tell me the exact string and I'll fix it here.
//
// FLAGGED - this change alone is NOT enough to make Captain/Vice Captain real, working login
// roles: ALL_ROLES here only controls which checkboxes show up on THIS admin page. Two things I
// still don't have from you, both requested earlier and still open: (1) the StaffRole TypeScript
// type this file imports from '../../types' - if that type doesn't already include 'Captain' and
// 'ViceCaptain' as valid string values, this file will fail to type-check/build as-is; (2) the
// backend StaffRole enum + Auth/Policies.cs, which is what actually lets a user log in AS Captain/
// Vice Captain and has real permission checks run for them anywhere else in the app (every
// role-gated button/page in this codebase checks against that backend enum, not this array).
// Please send both files so I can wire this all the way through instead of just this one page.
const ALL_ROLES: StaffRole[] = [
  'ServiceAdvisor', 'Technician', 'PartsUser', 'Cashier', 'Supervisor',
  'WorkshopManager', 'DealerAdmin', 'CorporateAdmin', 'SystemAdmin',
  'Captain', 'ViceCaptain',
]

// SECTION 179 (2026-09-30) "after i tick on menu that role that will show in sidebar untick then
// remove from sidebar only for dealer" - confirmed via AskUserQuestion at the time: "Role Sidebar
// Mode panel shows only DealerAdmin." Narrowed this panel to DealerAdmin only.
//
// SECTION 182 (2026-10-01) "DealerAdmin role menu working but other role not working why" -
// confirmed via AskUserQuestion: reopened to every role. The SECTION 179 narrowing was the direct
// cause - only DealerAdmin had a toggle here to switch into strict "only show checked items" mode
// at all, so no other role could ever be put into that mode through this page, no matter what was
// checked for it in the per-item table above. Back to ALL_ROLES so every role gets the toggle
// again - the per-item table above was never touched by SECTION 179 and still restricts any page
// to any role exactly as before either way. save() already round-trips every role's
// onlyShowChecked value regardless of what this panel shows, so this change is purely which
// toggles are visible/editable here - no saved data for any role is reset by this.
const ROLE_SIDEBAR_MODE_ROLES: StaffRole[] = ALL_ROLES

// SECTION 173 (2026-09-30) - "Save failed." on dms.bgauss.com with no further detail. This page's
// save()/load() catches used to show that one fixed string (or a similarly generic "Could not
// load...") regardless of the real cause, discarding the actual HTTP status and this app's own
// `{ message }` error body - the exact same blind spot already hit and fixed this session on
// PartUploadScreen.tsx/AttendanceScreen.tsx (mobile). Appended in parentheses now, so the banner
// itself says why (a 403 from the CorporateAdmin/SystemAdmin role check in
// MenuAccessController.Put vs. a 500 from a database error vs. a genuine network drop all read
// differently) instead of needing a DevTools round-trip to find out.
function describeError(err: unknown, fallback: string): string {
  const e = err as { response?: { status?: number; data?: { message?: string } } }
  const detail = e?.response?.data?.message
  const status = e?.response?.status
  if (detail) return `${fallback} (${detail})`
  if (status) return `${fallback} (HTTP ${status})`
  return `${fallback} (no response reached the server - check your connection)`
}

// 2026-10-02 ("UI make proper now looking messay" -> "Alerts/banners placement or style"): one
// shared look for every banner on this page (error/Save success/Apply confirmation), all rendered
// in the SAME spot (just under the intro paragraph) instead of error+savedMessage sitting at the
// top while appliedMessage was buried inside the Quick Setup card - so there's one place to look
// for page-level feedback, no matter which action triggered it.
const BANNER_STYLES: Record<'error' | 'success' | 'info', { background: string; color: string; icon: string }> = {
  error: { background: '#fef2f2', color: '#991b1b', icon: '⚠️' },
  success: { background: '#ecfdf3', color: '#065f46', icon: '✅' },
  info: { background: '#eff6ff', color: '#1d4ed8', icon: 'ℹ️' },
}
function Banner({ kind, children }: { kind: 'error' | 'success' | 'info'; children: ReactNode }) {
  const s = BANNER_STYLES[kind]
  return (
    <p
      style={{
        margin: '0 0 12px', padding: '10px 12px', borderRadius: 8,
        background: s.background, color: s.color, fontSize: 13,
        display: 'flex', alignItems: 'flex-start', gap: 8,
      }}
    >
      <span aria-hidden="true">{s.icon}</span>
      <span>{children}</span>
    </p>
  )
}

interface RowState {
  key: string
  to: string
  label: string
  icon: string
  /** null = "everyone" (toggle off); a Set (possibly empty while mid-edit) = restricted to these
   * roles (toggle on). */
  restrictedTo: Set<StaffRole> | null
}

// 2026-10-23 ("this menu access ui also fix"): the per-item table now has a search box, an All / Restricted / Everyone switch, sortable headers and 10 rows per page (shared table controls,
// components/TableControls.tsx); the buttons sit in flex rows instead of stretching; the Save button lives in a bar that stays at the bottom of the screen and says when there are unsaved changes.
// While you edit a row the table does NOT re-order or re-filter itself (the row you are ticking would jump away) - it only re-orders when you change the search, the sort or the switch.
const PAGE_SIZES = [10, 25, 50]
type AccessFilter = 'all' | 'restricted' | 'everyone'

/** What "unsaved" means: the access of every page and the mode of every role, in a form that is the same whenever the data is the same. */
function signatureOf(rows: RowState[], modes: Record<StaffRole, boolean>): string {
  return JSON.stringify([
    rows.map((r) => [r.key, r.restrictedTo ? Array.from(r.restrictedTo).sort() : null]),
    ALL_ROLES.map((role) => !!modes[role]),
  ])
}

export function MenuAccessPage() {
  const [rows, setRows] = useState<RowState[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)
  // 2026-10-02 ("after click Apply to table below alert shown applied then after save also alert
  // message"): "Apply to table below" previously gave no feedback at all - you only knew it ran by
  // noticing the checkboxes below change. Separate from savedMessage (the Save button's own banner,
  // unchanged) - Apply doesn't talk to the server at all (see applyQuickSetup's own doc comment),
  // so it gets its own, differently-worded confirmation rather than reusing Save's wording.
  const [appliedMessage, setAppliedMessage] = useState<string | null>(null)
  // SECTION 170 - per-role allow-list mode, see class doc comment above.
  const [roleModes, setRoleModes] = useState<Record<StaffRole, boolean>>({} as Record<StaffRole, boolean>)
  const [accessFilter, setAccessFilter] = useState<AccessFilter>('all')
  // the data as last loaded / saved: everything that differs from it is "unsaved"
  const [baseline, setBaseline] = useState<string | null>(null)

  const load = () => {
    setLoading(true)
    setError(null)
    // both lists are requested together and shown together (the second one fails OPEN: if it cannot be read, every role simply stays in today's behaviour)
    Promise.allSettled([
      staffApi.get<{ navKey: string; roles: string[] }[]>('/api/menu-access'),
      staffApi.get<{ role: string; onlyShowChecked: boolean }[]>('/api/menu-access/role-modes'),
    ]).then(([itemsResult, modesResult]) => {
      let nextRows: RowState[] = []
      if (itemsResult.status === 'fulfilled') {
        const overrideMap: Record<string, string[]> = {}
        itemsResult.value.data.forEach((r) => { overrideMap[r.navKey] = r.roles })
        nextRows = NAV_ITEMS.map((item) => {
          // If an override row exists for this item, it wins (even an empty one, meaning an
          // admin explicitly set it back to "everyone") - otherwise fall back to the item's own
          // shipped default `roles`, exactly like StaffLayout.tsx's own effectiveRoles() does.
          const override = overrideMap[item.key]
          const effective = override !== undefined ? override : item.roles
          return {
            key: item.key,
            to: item.to,
            label: item.label,
            icon: item.icon,
            restrictedTo: effective && effective.length > 0 ? new Set(effective as StaffRole[]) : null,
          }
        })
      } else {
        setError(describeError(itemsResult.reason, 'Could not load menu access settings.'))
      }
      const nextModes = {} as Record<StaffRole, boolean>
      if (modesResult.status === 'fulfilled') modesResult.value.data.forEach((r) => { nextModes[r.role as StaffRole] = r.onlyShowChecked })
      setRows(nextRows)
      setRoleModes(nextModes)
      setBaseline(signatureOf(nextRows, nextModes))
      setLoading(false)
    })
  }

  useEffect(load, [])

  const signature = useMemo(() => signatureOf(rows, roleModes), [rows, roleModes])
  const dirty = !loading && baseline !== null && signature !== baseline

  const toggleRoleMode = (role: StaffRole) => {
    setRoleModes((prev) => ({ ...prev, [role]: !prev[role] }))
  }

  const toggleRestricted = (key: string) => {
    setRows((prev) =>
      prev.map((r) => {
        if (r.key !== key) return r
        if (r.restrictedTo !== null) return { ...r, restrictedTo: null } // turning OFF -> everyone
        // Turning ON with nothing selected yet would hide the item from EVERYONE, which is very
        // likely not what was intended - start with every role checked instead, so the admin
        // actively unchecks the ones they want to exclude rather than starting from a blank grid.
        return { ...r, restrictedTo: new Set(ALL_ROLES) }
      }),
    )
  }

  const toggleRole = (key: string, role: StaffRole) => {
    setRows((prev) =>
      prev.map((r) => {
        if (r.key !== key || r.restrictedTo === null) return r
        const next = new Set(r.restrictedTo)
        if (next.has(role)) next.delete(role)
        else next.add(role)
        return { ...r, restrictedTo: next }
      }),
    )
  }

  // SECTION 175 (2026-09-30) - "i want just role mapping like my role is DealerAdmin for this role
  // i want to show only 2 sidebar menu DashBoard and Jobcard ... direct all role menu remove". The
  // two panels below already do this, but as 3+ separate actions spread across 17 rows plus a
  // second panel (check a role's box on every item you want it to see, THEN separately flip that
  // role's Role Sidebar Mode toggle) - easy to half-finish, which is exactly how a SystemAdmin
  // login ended up in allow-list mode with NOTHING checked, hiding its own sidebar (see
  // StaffLayout.tsx's SECTION 174 fix for that fallout). This panel does the same end result in one
  // step: pick a role, check only the pages it should see, Apply. It only edits the SAME
  // `rows`/`roleModes` state the two panels below already use and already save - nothing new is
  // sent to the backend, and the per-item table below updates immediately so you can review or
  // fine-tune by hand before clicking the existing Save button at the bottom.
  const [quickRole, setQuickRole] = useState<StaffRole>('DealerAdmin')
  // 2026-12-14: three tabs - Quick setup by role / Pages and roles (+ Role Sidebar Mode) / Action access (buttons)
  const [tab, setTab] = useState<'quick' | 'pages' | 'actions'>('quick')
  const [quickChecked, setQuickChecked] = useState<Set<string>>(new Set())

  // Re-seed the quick-setup checklist from the role's CURRENT effective access whenever you switch
  // the target role (or the underlying data finishes loading) - so opening this panel always starts
  // from what that role can actually see right now, not a blank or stale list. Deliberately NOT
  // re-run on every `rows`/`roleModes` change (e.g. a manual edit in the table below) - that would
  // fight whatever you're actively checking/unchecking here.
  useEffect(() => {
    if (loading) return
    const next = new Set<string>()
    rows.forEach((r) => {
      // Mirrors StaffLayout.tsx's isVisibleForCurrentRole exactly: allow-list mode (roleModes[role])
      // hides anything without an EXPLICIT restricted entry naming this role, even an item that's
      // still "everyone" (restrictedTo === null) under the normal fail-open rule.
      const visible = roleModes[quickRole]
        ? r.restrictedTo !== null && r.restrictedTo.has(quickRole)
        : r.restrictedTo === null || r.restrictedTo.has(quickRole)
      if (visible) next.add(r.key)
    })
    setQuickChecked(next)
    // Clear the previous role's "Applied to the table below for X" confirmation - it names a
    // specific role, so it should not linger once you've switched to a different one.
    setAppliedMessage(null)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [quickRole, loading])

  const toggleQuickChecked = (key: string) => {
    setQuickChecked((prev) => {
      const next = new Set(prev)
      if (next.has(key)) next.delete(key)
      else next.add(key)
      return next
    })
  }

  const applyQuickSetup = () => {
    setRows((prev) =>
      prev.map((r) => {
        // Start from the item's CURRENT restricted set, or - if it's still "everyone" - every role,
        // so applying this for DealerAdmin never silently changes what any OTHER role can see; only
        // quickRole's membership in this item's allowed set is touched.
        const base = r.restrictedTo !== null ? new Set(r.restrictedTo) : new Set(ALL_ROLES)
        if (quickChecked.has(r.key)) base.add(quickRole)
        else base.delete(quickRole)
        return { ...r, restrictedTo: base }
      }),
    )
    // "direct all role menu remove" - the durable version of "only these, nothing else, ever" (see
    // SECTION 170's own doc comment): also switches this role into Role Sidebar Mode's allow-list,
    // so a brand new page added later stays hidden from it too instead of showing up by default.
    setRoleModes((prev) => ({ ...prev, [quickRole]: true }))
    // 2026-10-02: confirms the apply actually ran, and is explicit that nothing is saved to the
    // server yet - Apply only fills in the table/toggle below, same as the panel's own intro text
    // already said; Save (further down) is the step that actually commits it.
    setAppliedMessage(`Applied to the table below for ${quickRole}. Review it, then click Save at the bottom to commit it.`)
  }

  const save = async () => {
    setSaving(true)
    setAppliedMessage(null)
    setError(null)
    const body = rows.map((r) => ({
      navKey: r.key,
      roles: r.restrictedTo ? Array.from(r.restrictedTo) : [],
    }))
    // SECTION 170 - role modes save as their own bulk PUT, right alongside the item overrides
    // above, so one Save button covers both panels.
    const roleModeBody = ALL_ROLES.map((role) => ({ role, onlyShowChecked: !!roleModes[role] }))
    // SECTION 173 - each PUT is now try/caught with its own label, so a failure says WHICH of the
    // two saves it hit (they run sequentially - if the first one fails, the second never runs, so
    // "at the per-item table" vs "at the Role Sidebar Mode panel" is unambiguous either way).
    try {
      await staffApi.put('/api/menu-access', body)
    } catch (err: unknown) {
      setError(describeError(err, 'Save failed at the per-item table'))
      setSaving(false)
      return
    }
    try {
      await staffApi.put('/api/menu-access/role-modes', roleModeBody)
      // 2026-09-30 (SECTION 164, "give alert menu assigned sucessfully for web and mobile"):
      // reworded per your ask, and now genuinely true for both - web's sidebar re-syncs on its own
      // next navigation (see StaffLayout.tsx's own SECTION 164 fix - no full reload needed anymore,
      // just clicking any link), and the mobile Dashboard's tiles now read these same overrides too
      // (see mobile/src/screens/DashboardScreen.tsx's own SECTION 164 doc comment) - next time that
      // screen opens/refreshes.
      // 2026-10-23 ("after save an alert screen shown 'Menu access assigned successfully.', after click OK it is gone"): the confirmation is now a pop-up alert (one OK button) instead of a green
      // banner that stays on the page. Web picks the new access up on the next click anywhere in the app; the mobile Dashboard the next time that screen opens.
      setBaseline(signatureOf(rows, roleModes))
      setSaving(false)
      window.alert('Menu access assigned successfully.')
    } catch (err: unknown) {
      setError(describeError(err, 'Save failed at Role Sidebar Mode (the per-item table above was saved OK)'))
    } finally {
      setSaving(false)
    }
  }

  // ---- the per-item table: search on every column (including the allowed role names), sort, 10 per page ----
  const accessColumns: Column<RowState>[] = [
    { key: 'page', label: 'Page', value: (r) => r.label },
    { key: 'route', label: 'Route', value: (r) => r.to },
    { key: 'access', label: 'Access', value: (r) => (r.restrictedTo === null ? 'Everyone' : 'Restricted') },
    { key: 'roles', label: 'Allowed roles', value: (r) => (r.restrictedTo === null ? ALL_ROLES.length + 1 : r.restrictedTo.size), search: false },
    { key: 'roleNames', label: 'Role names', value: (r) => (r.restrictedTo === null ? 'all roles' : Array.from(r.restrictedTo).join(' ')) },
  ]
  const view = useTableView(rows, accessColumns, {
    pageSize: 10,
    version: accessFilter,
    prefilter: (r) => accessFilter === 'all' || (accessFilter === 'restricted') === (r.restrictedTo !== null),
    frozen: { getKey: (r) => r.key },
  })

  return (
    <div>
      <h2>Admin: Menu Access</h2>
      {/* <p className="muted" style={{ marginTop: -4 }}>Choose which roles see which pages. Nothing changes for anyone until you click Save.</p> */}

      {loading && <p className="muted">Loading…</p>}
      {/* 2026-10-02: all three banners (error/Save success/Apply confirmation) now render in this
         one spot, in the same Banner style - previously error+savedMessage sat here while
         appliedMessage was a different-looking banner buried inside the Quick Setup card below.
         Only one of these three is ever showing at once in practice (each action clears the other
         two - see save()/applyQuickSetup() above), so stacking them here costs nothing. */}
      {error && <Banner kind="error">{error}</Banner>}
      {appliedMessage && <Banner kind="info">{appliedMessage}</Banner>}

      {!loading && (
        <div role="tablist" style={{ display: 'flex', gap: 4, borderBottom: '2px solid #e5e7eb', marginBottom: 16, flexWrap: 'wrap' }}>
          {([['quick', 'Quick setup by role'], ['pages', 'Pages and roles'], ['actions', 'Action access (buttons)']] as const).map(([key, label]) => (
            <button
              key={key}
              type="button"
              role="tab"
              aria-selected={tab === key}
              onClick={() => setTab(key)}
              style={{ padding: '10px 18px', border: 'none', background: 'transparent', cursor: 'pointer', fontSize: 15, fontWeight: tab === key ? 700 : 500, color: tab === key ? '#2563eb' : '#475569', borderBottom: tab === key ? '3px solid #2563eb' : '3px solid transparent', marginBottom: -2 }}
            >
              {label}
            </button>
          ))}
        </div>
      )}

      {!loading && tab === 'quick' && (
        <div className="card" style={{ marginBottom: 16 }}>
          <h3 style={{ marginTop: 0 }}>Quick setup by role</h3>
          {/* <p className="muted" style={{ marginTop: -4 }}>
            Pick a role, tick only the pages it should see, then Apply. That fills in the table and the Role Sidebar Mode below for you; review it, then Save.
          </p> */}
          <div className="tc-toolbar">
            <label className="ma-field">
              Role
              <select value={quickRole} onChange={(e) => setQuickRole(e.target.value as StaffRole)} aria-label="Role">
                {ALL_ROLES.map((role) => (
                  <option key={role} value={role}>{role}</option>
                ))}
              </select>
            </label>
            <span className="tc-chip"><b>{quickChecked.size}</b> of {rows.length} pages ticked</span>
            <div className="ma-btnrow tc-spacer">
              <button type="button" className="btn" onClick={() => setQuickChecked(new Set(rows.map((r) => r.key)))}>Select all</button>
              <button type="button" className="btn" onClick={() => setQuickChecked(new Set())}>Clear all</button>
              <button type="button" className="btn btn-primary" onClick={() => { applyQuickSetup(); setTab('pages') }}>Apply and review in Pages and roles</button>
            </div>
          </div>
          {/* 2026-10-02 ("Quick Setup panel is cluttered"): the checkbox wall sits in its own shaded box with a CSS grid, so items line up in even columns. */}
          <div className="ma-checkgrid" aria-label={`Pages visible to ${quickRole}`}>
            {rows.map((r) => (
              <label key={r.key}>
                <input type="checkbox" checked={quickChecked.has(r.key)} onChange={() => toggleQuickChecked(r.key)} />
                <span>{r.icon}</span> {r.label}
              </label>
            ))}
          </div>
        </div>
      )}

      {!loading && tab === 'pages' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Pages and roles</h3>
          <div className="tc-toolbar">
            <TableSearch value={view.query} onChange={view.setQuery} placeholder="Search a page, route or role, e.g. repair or DealerAdmin" ariaLabel="Search pages" />
            <div className="tc-seg" role="group" aria-label="Show pages">
              {([['all', 'All'], ['restricted', 'Restricted'], ['everyone', 'Everyone']] as const).map(([key, label]) => (
                <button key={key} type="button" className={`tc-seg-btn${accessFilter === key ? ' active' : ''}`} onClick={() => setAccessFilter(key)}>{label}</button>
              ))}
            </div>
            <span className="tc-count">{view.total === view.allTotal ? `${view.allTotal} pages` : `${view.total} of ${view.allTotal} pages`}</span>
          </div>
          <div className="tc-tablewrap">
            <table>
              <thead>
                <tr>
                  <SortTh label="Page" sortKey="page" sort={view.sort} onSort={view.toggleSort} />
                  <SortTh label="Route" sortKey="route" sort={view.sort} onSort={view.toggleSort} />
                  <SortTh label="Restrict to specific roles" sortKey="access" sort={view.sort} onSort={view.toggleSort} />
                  <SortTh label="Allowed roles" sortKey="roles" sort={view.sort} onSort={view.toggleSort} />
                </tr>
              </thead>
              <tbody>
                {view.pageRows.map((r) => (
                  <tr key={r.key}>
                    <td>
                      <span style={{ marginRight: 6 }}>{r.icon}</span>
                      {r.label}
                    </td>
                    <td className="muted">{r.to}</td>
                    <td>
                      <label className="ma-access">
                        <input type="checkbox" checked={r.restrictedTo !== null} onChange={() => toggleRestricted(r.key)} />
                        {r.restrictedTo !== null ? 'Restricted' : 'Everyone'}
                      </label>
                    </td>
                    <td>
                      {r.restrictedTo === null ? (
                        <span className="muted">— all roles —</span>
                      ) : (
                        <div className="ma-pills">
                          {ALL_ROLES.map((role) => {
                            const on = r.restrictedTo!.has(role)
                            return (
                              <label key={role} className={`ma-pill${on ? ' on' : ''}`}>
                                <input type="checkbox" checked={on} onChange={() => toggleRole(r.key, role)} />
                                {role}
                              </label>
                            )
                          })}
                        </div>
                      )}
                    </td>
                  </tr>
                ))}
                {view.pageRows.length === 0 && (
                  <tr><td colSpan={4} className="muted">No page matches{view.query ? ` "${view.query}"` : ''}{accessFilter !== 'all' ? ` among the ${accessFilter} pages` : ''}.</td></tr>
                )}
              </tbody>
            </table>
          </div>
          <div className="tc-pager">
            <Pagination page={view.page} pageCount={view.pageCount} total={view.total} onPageChange={view.setPage} pageSize={view.pageSize} onPageSizeChange={view.setPageSize} pageSizeOptions={PAGE_SIZES} />
          </div>
        </div>
      )}

      {/* SECTION 170 (2026-09-30) "only give 3 sidebar menu acess only in sidebar this 3 option" -
         see this page's own class doc comment for the full explanation. SECTION 182 (2026-10-01) -
         reopened to every role, see ROLE_SIDEBAR_MODE_ROLES' own doc comment above. */}
      {!loading && tab === 'pages' && (
        <div className="card" style={{ marginTop: 16 }}>
          <h3 style={{ marginTop: 0 }}>Role Sidebar Mode</h3>
          {/* <p className="muted" style={{ marginTop: -4 }}>
            Off: the role sees every page unless you restricted it away. On: the role sees ONLY the pages above where it is ticked; any new page added later stays hidden until you tick it.
          </p> */}
          <div className="ma-modes">
            {ROLE_SIDEBAR_MODE_ROLES.map((role) => (
              <label key={role} className={`ma-mode${roleModes[role] ? ' on' : ''}`}>
                <span>
                  <strong>{role}</strong>
                  <small>{roleModes[role] ? 'only the ticked pages' : 'everyone by default'}</small>
                </span>
                <input type="checkbox" checked={!!roleModes[role]} onChange={() => toggleRoleMode(role)} aria-label={`${role} only checked items`} />
              </label>
            ))}
          </div>
        </div>
      )}

      {/* 2026-12-14: Action access - View / Edit / Delete / Print / Update per role and page (own Save button; saved separately from the sidebar settings above) */}
      {!loading && tab === 'actions' && <ActionAccessPanel />}

      {tab !== 'actions' && <div className="ma-savebar">
        {dirty && <span className="tc-chip tc-chip-warn">Unsaved changes</span>}
        <button type="button" className="btn btn-primary" disabled={saving || loading} onClick={save}>
          {saving ? 'Saving…' : 'Save'}
        </button>
      </div>}
    </div>
  )
}
