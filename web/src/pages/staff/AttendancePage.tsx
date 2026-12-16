/**
 * Attendance page - 2026-09-25 ("give attendance page for all dealer ... give only this page for
 * android and web ... only this page give now").
 *
 * STANDARD/ASSUMED design - read this before trusting it. I searched this whole session (including
 * the raw transcript) for the "morning scenario" you referenced and found nothing anywhere:
 * no attendance screenshot, field list, or spec was ever shared here, and there was no existing
 * Attendance backend/table/controller in anything you'd pasted before. You picked "Build a standard
 * version" when I asked, so this is my best reasonable design, NOT something built from your real
 * requirements - please correct anything that doesn't match what you actually need.
 *
 * 2026-09-28 ACCESS-CONTROL REWORK ("only that login supervisor or technitian attendance shown
 * his page ... for main dealer his under all location technitian supervisor all users attendance
 * ... if this user miss then this main dealer can adjust this ... dont give access for unders
 * users of dealer") - see AttendanceController.cs's own class doc comment for the full backend
 * side of this. Two very different views now live in this one component:
 *
 *   A) MANAGER VIEW (WorkshopManagerUp+ - "main dealer"): the original two-level flow, unchanged
 *      in shape, now with a Location column added to the roster (SECTION 118). Sees/adjusts every
 *      Technician/Supervisor's attendance across every location under their dealer.
 *   B) SELF VIEW (everyone else - "Supervisor"/any other logged-in staff): a small read-only table
 *      of just THEIR OWN last 14 days (GET /api/attendance/me) - no roster, no editing, no ability
 *      to see or touch anyone else's row.
 *
 * HOW THE SPLIT IS DECIDED, deliberately NOT via profile.role: I don't have StaffAuthContext.tsx in
 * this session, so I don't know the exact shape/naming of whatever role field lives on `profile` -
 * guessing a field name here risks silently showing the wrong view to everyone if I guess wrong.
 * Instead, this component tries the manager-only GET /api/attendance/dealers-summary call first;
 * if the BACKEND says 403 (Policies.WorkshopManagerUp denied it - see AttendanceController.cs),
 * it falls back to the self view. This makes the UI's split exactly as correct as the server-side
 * policy, with no separate/duplicated assumption about role names to keep in sync.
 *
 * NOT wired up (needs your input, not guessed): no route was added to your router (I don't have
 * that file) and no nav link was added to your sidebar - see README SECTION 98 for the one line to
 * add. No CSV export, no monthly view, no leave-approval workflow.
 *
 * 2026-10-05 DESIGNATION COLUMN ("in that web and android attendance page add Designation
 * column"): the manager roster table now shows a Designation column right after Name, ahead of
 * the existing Role column. FACT: Designation is its own field on the Users table (User.Designation,
 * the Supervisor / Captain / ViceCaptain / Technician display label set on the Employees page) -
 * it is NOT the same thing as `role`, which is the login role Designation gets mapped onto at save
 * time (e.g. a "Supervisor" designation saves with role WorkshopManager), so the two columns can
 * legitimately read differently and are both kept. The roster endpoint (GET /api/attendance) is
 * what has to send it: this page reads `designation` off each StaffRow and prints "-" when the
 * backend doesn't include it (or the user has none set) - it deliberately does NOT fall back to
 * `role`, because showing a role under a "Designation" heading would be wrong data. See the
 * delivery note for the one backend line (AttendanceController's roster projection) that supplies
 * it. The self view (My Attendance) is unchanged: it lists one person's own days, so a per-row
 * Designation column would just repeat the same value.
 */
import { useEffect, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { staffApi } from '../../api/client'
import { useStaffAuth } from '../../auth/StaffAuthContext'

type AttendanceStatus = 'Present' | 'Absent' | 'HalfDay' | 'OnLeave'

const STATUS_OPTIONS: [AttendanceStatus, string][] = [
  ['Present', 'Present'],
  ['Absent', 'Absent'],
  ['HalfDay', 'Half Day'],
  ['OnLeave', 'On Leave'],
]

interface DealerSummaryRow {
  dealerId: string
  dealerName: string
  totalStaff: number
  present: number
  absent: number
  halfDay: number
  onLeave: number
  notMarked: number
}

interface StaffRow {
  employeeId: string
  employeeName: string
  // 2026-10-05: User.Designation (Supervisor / Captain / ViceCaptain / Technician ...) - optional
  // because it only appears once AttendanceController's roster response includes it, and any user
  // with no designation set comes back null. See this file's own Designation doc comment above.
  designation?: string | null
  role: string
  location: string | null
  status: AttendanceStatus | null
  checkInTime: string | null
  checkOutTime: string | null
  remarks: string | null
  marked: boolean
}

interface MyAttendanceRow {
  date: string
  status: AttendanceStatus | null
  location: string | null
  checkInTime: string | null
  checkOutTime: string | null
  shift: string | null
  remarks: string | null
  // 2026-09-28 (SECTION 143, "after 9 hrs complete auto checkout ... that shown in page and
  // maintain") - see AttendanceController.Me's own doc comment: a DISPLAY-ONLY value computed
  // fresh by the backend on every call, not a stored/auto-written CheckOutTime. For today's still
  // open row it's the live elapsed hours since check-in (uncapped, per your confirmed answer); for
  // a past day with no checkout ever recorded it's null.
  hoursWorked: number | null
}

/** Formats AttendanceController.Me's `hoursWorked` (a plain decimal number of hours, e.g. 9.25)
 * as "9h 15m" - matches how WorklogCard elsewhere on this site already shows durations, so the
 * same "hours worked" concept reads the same way everywhere in the app. */
function formatHoursWorked(hours: number | null): string {
  if (hours == null) return '-'
  const totalMinutes = Math.round(hours * 60)
  const h = Math.floor(totalMinutes / 60)
  const m = totalMinutes % 60
  return h > 0 ? `${h}h ${m}m` : `${m}m`
}

/** 2026-10-02 (SECTION 187, "system time shown" / "in that check in and chekout and in jobcard
 * timer correct this") - DEFENSIVE: AttendanceController.CheckIn/CheckOut now write whole-second
 * TimeSpans going forward (see AttendanceController.cs SECTION 187), but any row saved before that
 * backend fix still has the old raw value sitting in the database exactly as it was written, e.g.
 * "17:57:19.1741354" (System.Text.Json's default TimeSpan serialization, full sub-second ticks) -
 * it does not get rewritten retroactively just because the backend changed. This strips any
 * residual fractional-seconds suffix so those already-stored rows also display cleanly, not just
 * newly-created ones. It also makes the value safe to feed into the manager Mark() view's HTML
 * <input type="time"> further down, which silently rejects/blanks anything beyond "HH:mm:ss".
 * Any value that doesn't match the expected "HH:mm:ss[...]" shape is returned as-is rather than
 * dropped, so an unexpected format is still visible instead of hidden. */
function formatTimeOfDay(raw: string | null | undefined): string {
  if (!raw) return ''
  const match = raw.match(/^(\d{1,2}):(\d{2}):(\d{2})/)
  if (!match) return raw
  return `${match[1].padStart(2, '0')}:${match[2]}:${match[3]}`
}

function todayIso(): string {
  // Local (browser) date, not UTC - avoids the classic "it's already tomorrow in UTC" off-by-one
  // for IST users after ~5:30pm UTC.
  const d = new Date()
  const y = d.getFullYear()
  const m = String(d.getMonth() + 1).padStart(2, '0')
  const day = String(d.getDate()).padStart(2, '0')
  return `${y}-${m}-${day}`
}

function isForbidden(err: unknown): boolean {
  const status = (err as { response?: { status?: number } })?.response?.status
  return status === 403
}

// 2026-09-29 (SECTION 159, "this attence ui also make attractive and small table make proper this
// much big dont show" - with a screenshot of the manager roster table): the row height was blown
// up mainly by the 4-button status picker (STATUS_OPTIONS.map(...) below) wrapping onto multiple
// lines inside a narrow column - replaced with a single compact <select> per row (see the roster
// table further down), plus tighter padding/font-size everywhere via this one scoped stylesheet,
// reused by all three tables on this page (dealer summary, staff roster, self view) so the whole
// page reads as one compact, consistent design rather than three different table styles.
const ATTENDANCE_STYLES = `
  .attn-head { display: flex; flex-wrap: wrap; align-items: flex-end; justify-content: space-between; gap: 14px; margin-bottom: 16px; }
  .attn-head h2 { margin: 0 0 2px; }
  .attn-datebox { width: 190px; }
  .attn-datebox label { margin-bottom: 4px; }
  .attn-tiles { display: grid; grid-template-columns: repeat(auto-fit, minmax(120px, 1fr)); gap: 10px; margin-bottom: 16px; }
  .attn-tile { text-align: left; background: #fff; border: 1px solid #e2e8f0; border-radius: 12px; padding: 12px 14px; cursor: pointer; transition: box-shadow .15s, transform .15s, border-color .15s; font-family: inherit; }
  .attn-tile:hover { box-shadow: 0 6px 16px rgba(15,23,42,.08); transform: translateY(-1px); }
  .attn-tile.active { border-color: #2563eb; box-shadow: 0 0 0 3px rgba(37,99,235,.18); }
  .attn-tile .n { display: block; font-size: 24px; font-weight: 800; line-height: 1.1; color: #0f172a; }
  .attn-tile .l { display: block; font-size: 11px; font-weight: 700; letter-spacing: .04em; text-transform: uppercase; color: #64748b; margin-top: 2px; }
  .attn-tile.t-present .n { color: #15803d; } .attn-tile.t-absent .n { color: #b91c1c; }
  .attn-tile.t-halfday .n { color: #b45309; } .attn-tile.t-onleave .n { color: #475569; } .attn-tile.t-none .n { color: #6366f1; }
  .attn-toolbar { display: flex; flex-wrap: wrap; gap: 10px; align-items: center; margin-bottom: 12px; }
  .attn-toolbar input[type="search"] { max-width: 340px; }
  .attn-count { margin-left: auto; font-size: 12.5px; color: #64748b; }
  .attn-table-wrap { overflow-x: auto; border: 1px solid #e2e8f0; border-radius: 14px; background: #fff; box-shadow: 0 1px 2px rgba(15,23,42,.05); }
  .attn-table { width: 100%; border-collapse: collapse; font-size: 13.5px; }
  .attn-table thead th { position: sticky; top: 0; text-align: left; padding: 11px 14px; background: #f8fafc; font-size: 11px; font-weight: 700; letter-spacing: .05em; text-transform: uppercase; color: #475569; border-bottom: 1px solid #e2e8f0; white-space: nowrap; }
  .attn-table td { padding: 10px 14px; border-bottom: 1px solid #eef2f7; vertical-align: middle; }
  .attn-table tbody tr:last-child td { border-bottom: none; }
  .attn-table tbody tr:hover td { background: #f5f8ff; }
  .attn-person { display: flex; align-items: center; gap: 10px; font-weight: 600; color: #0f172a; }
  .attn-avatar { flex: 0 0 auto; width: 34px; height: 34px; border-radius: 50%; display: inline-flex; align-items: center; justify-content: center; background: #eef2ff; color: #4338ca; font-size: 12px; font-weight: 800; border: 1px solid #e0e7ff; }
  .attn-pill { display: inline-block; padding: 2px 10px; border-radius: 999px; font-size: 12px; font-weight: 600; background: #f1f5f9; color: #475569; white-space: nowrap; }
  .attn-pill.role { background: #ecfeff; color: #0e7490; }
  .attn-pill.desig { background: #f3eefe; color: #6d28d9; }
  .attn-status-select { padding: 6px 28px 6px 12px; border-radius: 999px; border: 1px solid #cbd5e1; font-size: 13px; min-width: 128px; width: auto; background-color: #fff; color: #334155; font-weight: 600; cursor: pointer; }
  .attn-status-select.present { border-color: #86efac; background-color: #f0fdf4; color: #15803d; }
  .attn-status-select.absent { border-color: #fca5a5; background-color: #fef2f2; color: #b91c1c; }
  .attn-status-select.halfday { border-color: #fcd34d; background-color: #fffbeb; color: #b45309; }
  .attn-status-select.onleave { border-color: #cbd5e1; background-color: #f1f5f9; color: #475569; }
  .attn-time-input { width: 130px; padding: 6px 10px; font-size: 13px; border-radius: 10px; }
  .attn-loc-wrap { display: inline-flex; flex-wrap: wrap; align-items: center; gap: 4px; max-width: 280px; }
  .attn-loc-chip { display: inline-block; background: #e6f6ee; color: #0e7a4f; border-radius: 999px; padding: 2px 10px; font-size: 12px; font-weight: 700; white-space: nowrap; }
  .attn-loc-more { border: 1px solid #c7d2fe; background: #eef2ff; color: #4338ca; border-radius: 999px; padding: 2px 10px; font-size: 12px; font-weight: 700; cursor: pointer; white-space: nowrap; box-shadow: none; }
  .attn-loc-more:hover { background: #4338ca; color: #fff; }
  .attn-loc-backdrop { position: fixed; inset: 0; background: rgba(15,23,42,.5); z-index: 1000; display: flex; align-items: center; justify-content: center; padding: 16px; backdrop-filter: blur(2px); }
  .attn-loc-modal { width: min(560px, 100%); max-height: 84vh; display: flex; flex-direction: column; background: #fff; border-radius: 14px; overflow: hidden; box-shadow: 0 24px 60px rgba(15,23,42,.35); text-transform: none; }
  .attn-loc-modal-head { background: #6b72a5; color: #fff; padding: 14px 18px; font-weight: 700; font-size: 15px; }
  .attn-loc-modal-body { padding: 14px 18px 8px; display: flex; flex-direction: column; gap: 10px; min-height: 0; }
  .attn-loc-scroll { overflow: auto; max-height: 46vh; border: 1px solid #e2e8f0; border-radius: 10px; }
  .attn-loc-scroll table { width: 100%; border-collapse: collapse; font-size: 14px; }
  .attn-loc-scroll th { position: sticky; top: 0; background: #f8fafc; text-align: left; padding: 10px 14px; font-size: 11px; letter-spacing: .05em; text-transform: uppercase; color: #475569; }
  .attn-loc-scroll td { padding: 10px 14px; border-top: 1px solid #eef2f7; }
  .attn-loc-modal-foot { display: flex; align-items: center; justify-content: space-between; padding: 12px 18px; border-top: 1px solid #e2e8f0; }
  @media (max-width: 700px) {
    .attn-datebox { width: 100%; }
    .attn-time-input { width: 112px; }
  }
`

/** 2026-09-29 (SECTION 159) - DEFENSIVE, FLAGGED: your screenshot's Location column showed raw
 * text like ["CUS0288W1"] and ["CUS0288W1","CUS0288W7",...] instead of a plain location name. I
 * don't have confirmation the backend actually changed StaffRow.location's shape (still typed as
 * a single `string | null` above, unchanged from before) - what's most likely is this column is
 * now returning a JSON-encoded array (probably WorkLocationCodes) as a STRING rather than a single
 * location code as originally designed. Rather than guess at and rewrite the type to match, this
 * parses that shape defensively wherever it shows up and renders it as small chips instead of raw
 * JSON, without assuming it's the only possible shape - a plain single location string still
 * renders exactly as before. If this keeps happening, paste AttendanceController.cs's current
 * source (already staged once, but may have changed) and I'll fix the actual field name/type. */
function parseLocations(loc: string | null): string[] {
  if (!loc) return []
  const trimmed = loc.trim()
  if (trimmed.startsWith('[')) {
    try {
      const parsed = JSON.parse(trimmed)
      if (Array.isArray(parsed)) return parsed.map((c) => String(c).trim()).filter(Boolean)
    } catch {
      // Not valid JSON after all - fall through and split the raw text below.
    }
  }
  return trimmed.split(',').map((c) => c.trim()).filter(Boolean)
}

/** 2026-12-14 ("Location not comma separated like the +41 more screenshot, after clicking open a tab"): first 2 codes as chips, then a "+N more" pill that opens a searchable popup with every code. */
function LocationCell({ loc, owner }: { loc: string | null; owner?: string }) {
  const codes = parseLocations(loc)
  const [open, setOpen] = useState(false)
  const [q, setQ] = useState('')
  if (codes.length === 0) return <>-</>
  const SHOW = 2
  const shown = codes.slice(0, SHOW)
  const rest = codes.length - shown.length
  const filtered = codes.filter((c) => c.toLowerCase().includes(q.trim().toLowerCase()))
  return (
    <>
      <span className="attn-loc-wrap">
        {shown.map((c, i) => <span key={i} className="attn-loc-chip">{c}</span>)}
        {rest > 0 && (
          <button type="button" className="attn-loc-more" onClick={() => { setQ(''); setOpen(true) }} title="Show all locations">+{rest} more</button>
        )}
      </span>
      {open && createPortal(
        <div className="attn-loc-backdrop" onClick={() => setOpen(false)}>
          <div className="attn-loc-modal" role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()}>
            <div className="attn-loc-modal-head">{owner ? `${owner} - ` : ''}Locations ({codes.length})</div>
            <div className="attn-loc-modal-body">
              <input type="search" autoFocus placeholder="Search location code..." value={q} onChange={(e) => setQ(e.target.value)} />
              <div className="attn-loc-scroll">
                <table>
                  <thead><tr><th style={{ width: 70 }}>Sr No.</th><th>Location code</th></tr></thead>
                  <tbody>
                    {filtered.map((c, i) => <tr key={c + i}><td>{i + 1}</td><td><strong>{c}</strong></td></tr>)}
                    {filtered.length === 0 && <tr><td colSpan={2} className="muted">No match.</td></tr>}
                  </tbody>
                </table>
              </div>
            </div>
            <div className="attn-loc-modal-foot">
              <span className="muted">{filtered.length} of {codes.length} locations</span>
              <button type="button" className="btn btn-sm" onClick={() => setOpen(false)}>Close</button>
            </div>
          </div>
        </div>,
        document.body,
      )}
    </>
  )
}

function formatLocation(loc: string | null, owner?: string): ReactNode {
  return <LocationCell loc={loc} owner={owner} />
}

// 2026-09-28 ("also in attendance Could not load the staff list for this dealer. Try again." -
// reported with no screenshot/console log this time): every catch below used to show a fixed
// generic string regardless of the real cause, same blind-spot already hit (and fixed) twice
// elsewhere this session for the job-card 500 and the VehicleSaleOverride error - the real HTTP
// status and this app's own `{ message: ... }` body (every controller in this codebase returns
// one on a 4xx/5xx) were being discarded. Now appended in parentheses so the NEXT time this fires,
// the on-screen text itself says why (e.g. a 401 vs 404 vs 500 vs a genuine network drop each look
// completely different) instead of needing another screenshot round-trip to find out.
function describeError(err: unknown, fallback: string): string {
  const e = err as { response?: { status?: number; data?: { message?: string } } }
  const detail = e?.response?.data?.message
  const status = e?.response?.status
  if (detail) return `${fallback} (${detail})`
  if (status) return `${fallback} (HTTP ${status})`
  return `${fallback} (no response reached the server - check your connection)`
}

export function AttendancePage() {
  const { profile } = useStaffAuth()
  const isOrgWide = !profile?.dealerId

  const [date, setDate] = useState(todayIso())

  // null = still figuring out which view this login gets; true/false once the dealers-summary
  // call above has actually resolved (see this file's own doc comment on why this is decided by
  // the server's response, not a guessed profile.role field).
  const [isManager, setIsManager] = useState<boolean | null>(null)

  const [dealers, setDealers] = useState<DealerSummaryRow[]>([])
  const [dealersLoading, setDealersLoading] = useState(false)
  const [dealersError, setDealersError] = useState<string | null>(null)

  const [selectedDealerId, setSelectedDealerId] = useState<string | null>(profile?.dealerId || null)
  const [selectedDealerName, setSelectedDealerName] = useState<string>('')
  const [staff, setStaff] = useState<StaffRow[]>([])
  const [staffLoading, setStaffLoading] = useState(false)
  const [staffError, setStaffError] = useState<string | null>(null)
  const [savingId, setSavingId] = useState<string | null>(null)
  const [staffSearch, setStaffSearch] = useState('')            // 2026-12-14: roster search
  const [statusFilter, setStatusFilter] = useState<string>('')   // 2026-12-14: '' = all, else Present/Absent/HalfDay/OnLeave/None

  const [myRows, setMyRows] = useState<MyAttendanceRow[]>([])
  const [myLoading, setMyLoading] = useState(false)
  const [myError, setMyError] = useState<string | null>(null)

  // ---------------- Step 1: all-dealers summary (manager view) - also doubles as the access probe ----------------
  useEffect(() => {
    setDealersLoading(true)
    setDealersError(null)
    staffApi
      .get<{ date: string; dealers: DealerSummaryRow[] }>('/api/attendance/dealers-summary', { params: { date } })
      .then(({ data }) => {
        setIsManager(true)
        setDealers(data.dealers)
        // Dealer-scoped user: only one row ever comes back - auto-select it so they land
        // straight on their roster instead of an extra click on a table with one row.
        if (!isOrgWide && data.dealers.length === 1 && !selectedDealerId) {
          setSelectedDealerId(data.dealers[0].dealerId)
          setSelectedDealerName(data.dealers[0].dealerName)
        }
      })
      .catch((err) => {
        if (isForbidden(err)) {
          // Not a manager login - this is expected for a Supervisor/other non-WorkshopManagerUp+
          // role, not an error. Fall through to the self view below.
          setIsManager(false)
          return
        }
        setIsManager(true) // assume manager view so the real error actually surfaces, rather than silently hiding it behind the self view
        setDealersError(describeError(err, 'Could not load the dealer summary. Try again.'))
      })
      .finally(() => setDealersLoading(false))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [date])

  // ---------------- Step 2: selected dealer's roster (manager view) ----------------
  useEffect(() => {
    if (!isManager || !selectedDealerId) return
    setStaffLoading(true)
    setStaffError(null)
    staffApi
      .get<{ date: string; items: StaffRow[] }>('/api/attendance', { params: { date, dealerId: selectedDealerId } })
      .then(({ data }) => setStaff(data.items))
      .catch((err) => setStaffError(describeError(err, 'Could not load the staff list for this dealer. Try again.')))
      .finally(() => setStaffLoading(false))
  }, [date, selectedDealerId, isManager])

  // ---------------- Self view: just my own last 14 days ----------------
  useEffect(() => {
    if (isManager !== false) return
    setMyLoading(true)
    setMyError(null)
    staffApi
      .get<{ fromDate: string; toDate: string; items: MyAttendanceRow[] }>('/api/attendance/me', { params: { date } })
      .then(({ data }) => setMyRows(data.items))
      .catch((err) => setMyError(describeError(err, 'Could not load your attendance. Try again.')))
      .finally(() => setMyLoading(false))
  }, [date, isManager])

  const openDealer = (row: DealerSummaryRow) => {
    setSelectedDealerId(row.dealerId)
    setSelectedDealerName(row.dealerName)
  }

  const backToAllDealers = () => {
    setSelectedDealerId(null)
    setSelectedDealerName('')
    setStaff([])
  }

  const markStatus = async (row: StaffRow, status: AttendanceStatus) => {
    setSavingId(row.employeeId)
    // Keep any check-in/out time already entered when just switching status; clear both if the
    // new status is Absent/OnLeave (they're hidden for those anyway).
    const keepTimes = status === 'Present' || status === 'HalfDay'
    try {
      const { data } = await staffApi.post('/api/attendance/mark', {
        employeeId: row.employeeId,
        date,
        status,
        checkInTime: keepTimes ? row.checkInTime || null : null,
        checkOutTime: keepTimes ? row.checkOutTime || null : null,
        remarks: row.remarks || null,
      })
      setStaff((prev) =>
        prev.map((s) =>
          s.employeeId === row.employeeId
            ? { ...s, status: data.status, checkInTime: data.checkInTime, checkOutTime: data.checkOutTime, marked: true }
            : s,
        ),
      )
      // Refresh the all-dealers counts in the background so they stay correct if the user goes back.
      staffApi
        .get<{ date: string; dealers: DealerSummaryRow[] }>('/api/attendance/dealers-summary', { params: { date } })
        .then(({ data: d }) => setDealers(d.dealers))
        .catch(() => {})
    } catch {
      setStaffError(`Could not save attendance for ${row.employeeName}. Try again.`)
    } finally {
      setSavingId(null)
    }
  }

  const updateTime = (employeeId: string, field: 'checkInTime' | 'checkOutTime', value: string) => {
    setStaff((prev) => prev.map((s) => (s.employeeId === employeeId ? { ...s, [field]: value || null } : s)))
  }

  const saveTimes = (row: StaffRow) => {
    if (row.status === 'Present' || row.status === 'HalfDay') markStatus(row, row.status)
  }

  // ---------------- Self view render (Supervisor / any other non-manager login) ----------------
  if (isManager === false) {
    return (
      <div className="card jcx">
        <style>{ATTENDANCE_STYLES}</style>
        <h2>My Attendance</h2>
        {/* <p className="muted">
          Your own attendance only - if a day looks wrong, ask your dealer's Workshop Manager to correct it; you
          can't edit this yourself here.
        </p> */}

        <div className="form-row" style={{ marginBottom: 16 }}>
          <div className="field">
            <label>Up to date</label>
            <input type="date" value={date} max={todayIso()} onChange={(e) => setDate(e.target.value)} />
          </div>
        </div>

        {myLoading && <p className="muted">Loading...</p>}
        {myError && <p className="error-text">{myError}</p>}
        {!myLoading && !myError && myRows.length === 0 && <p className="muted">No attendance recorded in this range yet.</p>}
        {!myLoading && myRows.length > 0 && (
          <div className="attn-table-wrap">
            <table className="attn-table">
              <thead>
                <tr>
                  <th>Date</th>
                  <th>Status</th>
                  <th>Location</th>
                  <th>Check-in</th>
                  <th>Check-out</th>
                  <th>Shift</th>
                  <th>Hours</th>
                </tr>
              </thead>
              <tbody>
                {myRows.map((r) => (
                  <tr key={r.date}>
                    <td>{r.date.slice(0, 10)}</td>
                    <td>{r.status ?? <span className="muted">Not marked</span>}</td>
                    <td className="muted">{formatLocation(r.location)}</td>
                    <td>{formatTimeOfDay(r.checkInTime) || '-'}</td>
                    <td>{formatTimeOfDay(r.checkOutTime) || '-'}</td>
                    <td className="muted">{r.shift ?? '-'}</td>
                    {/* 2026-09-28 (SECTION 143): still-open (no checkout yet) rows show this as a
                       live-ish figure - it reflects hours worked as of the last time this page
                       fetched /api/attendance/me, not a per-second ticking clock (see this file's
                       hoursWorked doc comment above for why it's computed this way). */}
                    <td className="muted">{formatHoursWorked(r.hoursWorked)}{r.checkInTime && !r.checkOutTime && r.date.slice(0, 10) === todayIso() ? ' (ongoing)' : ''}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
    )
  }

  // ---------------- Manager view render (unchanged flow, still loading if isManager is null) ----------------
  return (
    <div className="card jcx">
      <style>{ATTENDANCE_STYLES}</style>
      <div className="attn-head">
        <div>
          <h2>Attendance</h2>
          <p className="muted" style={{ margin: 0 }}>
            {selectedDealerId ? `Marking attendance for ${selectedDealerName || 'this dealer'}.` : 'Select a dealer to mark or review attendance.'}
          </p>
        </div>
        <div className="field attn-datebox" style={{ marginBottom: 0 }}>
          <label>Date</label>
          <input type="date" value={date} max={todayIso()} onChange={(e) => setDate(e.target.value)} />
        </div>
      </div>

      {!selectedDealerId && (
        <>
          {dealersLoading && <p className="muted">Loading dealers...</p>}
          {dealersError && <p className="error-text">{dealersError}</p>}
          {!dealersLoading && !dealersError && dealers.length === 0 && (
            <p className="muted">No dealers found for your account.</p>
          )}
          {!dealersLoading && dealers.length > 0 && (
            <div className="attn-table-wrap">
              <table className="attn-table">
                <thead>
                  <tr>
                    <th>Dealer</th>
                    <th>Total Staff</th>
                    <th>Present</th>
                    <th>Absent</th>
                    <th>Half Day</th>
                    <th>On Leave</th>
                    <th>Not Marked</th>
                    <th></th>
                  </tr>
                </thead>
                <tbody>
                  {dealers.map((d) => (
                    <tr key={d.dealerId}>
                      <td>{d.dealerName}</td>
                      <td>{d.totalStaff}</td>
                      <td>{d.present}</td>
                      <td>{d.absent}</td>
                      <td>{d.halfDay}</td>
                      <td>{d.onLeave}</td>
                      <td>{d.notMarked}</td>
                      <td>
                        <button className="btn btn-sm btn-primary" onClick={() => openDealer(d)}>
                          Open
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </>
      )}

      {selectedDealerId && (
        <>
          {isOrgWide && (
            <button className="btn btn-sm" style={{ marginBottom: 12 }} onClick={backToAllDealers}>
              &larr; All Dealers
            </button>
          )}
          {staffLoading && <p className="muted">Loading staff...</p>}
          {staffError && <p className="error-text">{staffError}</p>}
          {!staffLoading && !staffError && staff.length === 0 && (
            <p className="muted">No active staff found for this dealer.</p>
          )}
          {!staffLoading && staff.length > 0 && (() => {
            const tally = { Present: 0, Absent: 0, HalfDay: 0, OnLeave: 0, None: 0 }
            staff.forEach((s) => { if (s.status && s.status in tally) tally[s.status as keyof typeof tally]++; else tally.None++ })
            const tiles: [string, string, number, string][] = [
              ['', 'Total staff', staff.length, ''],
              ['Present', 'Present', tally.Present, 't-present'],
              ['Absent', 'Absent', tally.Absent, 't-absent'],
              ['HalfDay', 'Half day', tally.HalfDay, 't-halfday'],
              ['OnLeave', 'On leave', tally.OnLeave, 't-onleave'],
              ['None', 'Not marked', tally.None, 't-none'],
            ]
            const qq = staffSearch.trim().toLowerCase()
            const visibleStaff = staff.filter((s) => {
              const st = s.status && s.status in tally ? s.status : 'None'
              if (statusFilter && st !== statusFilter) return false
              if (!qq) return true
              return `${s.employeeName} ${s.designation ?? ''} ${s.role ?? ''} ${s.location ?? ''}`.toLowerCase().includes(qq)
            })
            const initials = (n: string) => n.replace(/^(mr|mrs|ms|dr)\.?\s+/i, '').split(/\s+/).filter(Boolean).slice(0, 2).map((w) => w[0]?.toUpperCase()).join('') || '?'
            return (
            <>
            <div className="attn-tiles">
              {tiles.map(([key, label, n, cls]) => (
                <button key={label} type="button" className={`attn-tile ${cls}${statusFilter === key ? ' active' : ''}`} onClick={() => setStatusFilter(statusFilter === key ? '' : key)}>
                  <span className="n">{n}</span><span className="l">{label}</span>
                </button>
              ))}
            </div>
            <div className="attn-toolbar">
              <input type="search" placeholder="Search name, designation, role or location..." value={staffSearch} onChange={(e) => setStaffSearch(e.target.value)} />
              {(statusFilter || staffSearch) && <button type="button" className="btn btn-sm" onClick={() => { setStatusFilter(''); setStaffSearch('') }}>Clear</button>}
              <span className="attn-count">{visibleStaff.length} of {staff.length} staff</span>
            </div>
            <div className="attn-table-wrap">
              <table className="attn-table">
                <thead>
                  <tr>
                    <th>Name</th>
                    <th>Designation</th>
                    <th>Role</th>
                    <th>Location</th>
                    <th>Status</th>
                    <th>Check-in</th>
                    <th>Check-out</th>
                  </tr>
                </thead>
                <tbody>
                  {visibleStaff.map((s) => (
                    <tr key={s.employeeId}>
                      <td><div className="attn-person"><span className="attn-avatar">{initials(s.employeeName)}</span>{s.employeeName}</div></td>
                      {/* 2026-10-05: Designation column - see this file's own Designation doc
                         comment. "-" (not the role) when the roster response has none. */}
                      <td>{s.designation && s.designation.trim() ? <span className="attn-pill desig">{s.designation}</span> : <span className="muted">-</span>}</td>
                      <td><span className="attn-pill role">{s.role}</span></td>
                      <td>{formatLocation(s.location, s.employeeName)}</td>
                      {/* 2026-09-29 (SECTION 159, "make attractive and small table ... this much
                         big dont show"): the 4 separate wrapping status buttons this used to be
                         were the main cause of the oversized rows in your screenshot - once the
                         column got narrow, they wrapped onto 2-3 lines and every row in the whole
                         table grew to match the tallest one. Replaced with one compact <select> -
                         same markStatus() call as before, just triggered onChange instead of
                         onClick, and color-coded via the attn-status-select.<status> CSS classes
                         above so the current status is still obvious at a glance. */}
                      <td>
                        <select
                          className={`attn-status-select${s.status ? ` ${s.status.toLowerCase()}` : ''}`}
                          value={s.status ?? ''}
                          disabled={savingId === s.employeeId}
                          onChange={(e) => markStatus(s, e.target.value as AttendanceStatus)}
                        >
                          <option value="" disabled>Not marked</option>
                          {STATUS_OPTIONS.map(([value, label]) => (
                            <option key={value} value={value}>{label}</option>
                          ))}
                        </select>
                      </td>
                      <td>
                        {(s.status === 'Present' || s.status === 'HalfDay') && (
                          <input
                            type="time"
                            className="attn-time-input"
                            value={formatTimeOfDay(s.checkInTime)}
                            onChange={(e) => updateTime(s.employeeId, 'checkInTime', e.target.value)}
                            onBlur={() => saveTimes(s)}
                          />
                        )}
                      </td>
                      <td>
                        {(s.status === 'Present' || s.status === 'HalfDay') && (
                          <input
                            type="time"
                            className="attn-time-input"
                            value={formatTimeOfDay(s.checkOutTime)}
                            onChange={(e) => updateTime(s.employeeId, 'checkOutTime', e.target.value)}
                            onBlur={() => saveTimes(s)}
                          />
                        )}
                      </td>
                    </tr>
                  ))}
                  {visibleStaff.length === 0 && (
                    <tr><td colSpan={7} className="muted" style={{ textAlign: 'center', padding: 24 }}>No staff match this filter.</td></tr>
                  )}
                </tbody>
              </table>
            </div>
            </>
            )
          })()}
        </>
      )}
    </div>
  )
}
