// web\src\pages\staff\RepairBillListPage.tsx
import { useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { staffApi } from '../../api/client'
import { useStaffAuth } from '../../auth/StaffAuthContext'
import type { BaplDmsWorkshop, CombinedRepairBillRow, JobCardDetail, RepairBillDoc } from '../../types'
import { Pagination } from '../../components/Pagination'
import { usePagination } from '../../lib/usePagination'
import { RecordDetailModal } from '../../components/RecordDetailModal'
import { withInsurerBillTo } from '../../lib/insurerBillTo'
import { partsMissingFromBill, saveBillAsInvoice, reopenBill } from '../../lib/billMissingParts'
import { buildRepairBillTaxInvoicePrintHtml, taxInvoiceContextFromJobCard, type TaxInvoiceContext } from '../../lib/repairBillInvoicePrintHtml'
import { useActionAccess } from '../../lib/actionAccess'
import './BillPages.css'

/**
 * "Repair Bill List" page (2026-09-23, "Source SR.No Bill No Date Party Name Reg No Chassis No
 * Location Bill Type Job No Bill Amount Status Prepared by Modified by this main in 1 page not on
 * same only which are save in jobcard db that in grid button and which material transfer that
 * jobcard"): split out of RepairBillCreatePage.tsx, which used to render this same table directly
 * below its own create/edit form on one page (`/repair-bill-new`) - confirmed via AskUserQuestion
 * ("Android + Web: both get a separate list screen/page"). This is now its own page/route
 * (`/repair-bill-list`), and per the second confirmed answer ("JobCardScanner rows only") it shows
 * ONLY this dealer's own bills saved in JobCardScanner's own database - the read-only DMSBAPLDATA-
 * synced rows RepairBillCreatePage.tsx's own list used to blend in (tagged by a Source badge) are
 * no longer shown here at all. Calls GET /api/repair-bill-docs/combined with the new `ownOnly=true`
 * param (RepairBillDocsController.Combined's own doc comment) so the backend doesn't even bother
 * querying DMSBAPLDATA for a list that would just discard it - Source is still shown as its own
 * column (every row reads "JobCardScanner") only because you explicitly listed it in your own
 * column spec, even though it's now constant.
 *
 * Column set, action column, filters (Date From/To/Service Location/Bill No/Job No/Chassis No),
 * pagination, and the read-only detail popup (for a Billed/Cancelled row) are a direct port of
 * RepairBillCreatePage.tsx's own list section - see that file's history for the column set's own
 * "according /repair-bill-list do in our repair bill" provenance. The "Filter DMSBAPLDATA rows by
 * Party Name" filter is DROPPED here (it only ever narrowed the DMSBAPLDATA half, which this page
 * no longer fetches at all).
 *
 * The grid Edit button (and row click, for a still-Performa row) now NAVIGATES to
 * `/repair-bill-new?editId={id}` instead of calling startEditBill() in place - see
 * RepairBillCreatePage.tsx's own top-of-file doc comment for how that page reads `editId` off the
 * URL on mount and reopens the same edit flow it always had. A Billed/Cancelled row still opens
 * the read-only RecordDetailModal popup right here, same as before (nothing left to edit there).
 *
 * 2026-10-03 ("Date From default select start date of month and Date To default today date ...
 * and below search data" + "in pagination 10 default select"): Date From/Date To now default to
 * this calendar month's 1st and today respectively (see todayIso()/startOfMonthIso() below) -
 * computed from the BROWSER's own local date/time, same as AttendancePage.tsx's own todayIso(),
 * deliberately NOT UTC (new Date().toISOString() would shift the date by the browser's UTC offset
 * and could silently land on the wrong calendar day near midnight IST). Because these are now the
 * INITIAL state values rather than '', the existing mount-time loadCombined() effect below picks
 * them up automatically on first load - no separate change needed there. The Date From/To, Service
 * Location, Bill No, Job No and Chassis No filters and the Search button were already present and
 * wired into loadCombined()'s params before this change; if they still don't appear to filter
 * anything in your running app, check that this file (not a stale copy) is actually the one
 * deployed/built - the filter wiring itself has not changed here, just these two defaults.
 *
 * Pagination's default page size is NOT hardcoded inside the shared usePagination hook here -
 * ASSUMPTION, flagged: I don't have usePagination.ts's own source in this pass to confirm or
 * safely change its internal default without risking RepairBillPage.tsx/MaterialTransferPage.tsx/
 * VehicleSalePage.tsx's own (unrequested) page-size default, which also call usePagination().
 * Instead, a one-time mount effect below calls setPageSize(10) for JUST this page, which the hook
 * already exposes for exactly this purpose (the Pagination component's own page-size dropdown
 * calls the same setter). If usePagination's own built-in default is already 10, this is a no-op.
 *
 * 2026-10-04 (Print Invoice): a 🖨 button on every BILLED row (and a "Print Invoice" button in the
 * Billed detail popup) prints that bill in the DMS "GST TAX INVOICE" layout - the same document
 * JobCardDetailPage's Print -> Invoice produces (lib/repairBillInvoicePrintHtml.ts). Deliberately
 * Billed-only: a Performa bill isn't an invoice yet, and printing it under a "GST TAX INVOICE"
 * heading would be wrong. The grid's combined-list row (CombinedRepairBillRow) isn't guaranteed to
 * carry every column the invoice needs (per-line CGST/SGST/IGST amounts, discount type, job card
 * id), so printInvoice() below re-fetches the full RepairBillDoc by id (GET
 * /api/repair-bill-docs/{id} - the same call RepairBillCreatePage's edit flow uses), then - when
 * that bill is linked to a job card - the job card too (customer address/state, vehicle, job
 * type/source, technician) via the shared taxInvoiceContextFromJobCard. If the job card can't be
 * loaded (older unlinked bill, or no access) the invoice still prints, with those fields "-" and
 * the dealer name taken from the signed-in profile. The print window is opened synchronously in the
 * click (before any await) so the browser popup blocker allows it.
 */
function toLocalIso(d: Date): string {
  const y = d.getFullYear()
  const m = String(d.getMonth() + 1).padStart(2, '0')
  const day = String(d.getDate()).padStart(2, '0')
  return `${y}-${m}-${day}`
}
function todayIso(): string {
  return toLocalIso(new Date())
}
function startOfMonthIso(): string {
  const d = new Date()
  return toLocalIso(new Date(d.getFullYear(), d.getMonth(), 1))
}

export function RepairBillListPage() {
  const { profile, hasRole } = useStaffAuth()
  const { can } = useActionAccess('repair-bill-new')   // 2026-12-14: Menu Access -> Action access
  const canDelete = hasRole('SystemAdmin') || hasRole('CorporateAdmin')   // 2026-12-14: System Admin and Corporate Admin only
  const navigate = useNavigate()

  const [workshops, setWorkshops] = useState<BaplDmsWorkshop[]>([])
  useEffect(() => {
    if (!profile?.dealerId) return
    staffApi.get<BaplDmsWorkshop[]>('/api/bapl-dms/workshops', { params: { dealerId: profile.dealerId } })
      .then(({ data }) => {
        const scoped = profile?.workLocationCodes?.length ? data.filter((w) => profile.workLocationCodes.includes(w.locCode)) : data
        setWorkshops(scoped)
      })
      .catch(() => setWorkshops([]))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [profile?.dealerId, profile?.workLocationCodes])

  // 2026-10-03: default Date From/To to this month's 1st / today - see this file's top-of-file
  // doc comment for why local-date math is used instead of toISOString().
  const [listDateFrom, setListDateFrom] = useState(startOfMonthIso())
  const [listDateTo, setListDateTo] = useState(todayIso())
  const [listLocation, setListLocation] = useState('')
  const [listBillNo, setListBillNo] = useState('')
  const [listJobNo, setListJobNo] = useState('')
  const [listChassisNo, setListChassisNo] = useState('')
  const [rows, setRows] = useState<CombinedRepairBillRow[]>([])
  const [loadError, setLoadError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)

  // 2026-10-05: takes the two dates as arguments (defaulting to the current state) so the new "All
  // dates" button can reload with empty dates immediately - reading state right after setState would
  // still see the old dates. Every call site below therefore calls it as loadCombined() with NO
  // arguments (never `onClick={loadCombined}`, which would pass the click event as the first argument).
  const loadCombined = (fromVal: string = listDateFrom, toVal: string = listDateTo) => {
    setLoading(true)
    staffApi
      .get<{ rows: CombinedRepairBillRow[]; dmsBaplDataError: string | null }>('/api/repair-bill-docs/combined', {
        params: {
          ownOnly: true,
          billNo: listBillNo || undefined,
          jobNo: listJobNo || undefined,
          chassisNo: listChassisNo || undefined,
          locationCode: listLocation || undefined,
          dateFrom: fromVal || undefined,
          dateTo: toVal || undefined,
        },
      })
      // ownOnly=true already means every row back is source: 'JobCardScanner' - the .filter is a
      // defensive belt-and-braces in case that ever isn't true (e.g. a future backend change),
      // rather than trusting the query param silently.
      .then((r) => { setRows(r.data.rows.filter((row) => row.source === 'JobCardScanner')); setLoadError(null) })
      .catch((err: { response?: { status?: number; data?: { message?: string } } }) => {
        setRows([])
        // 2026-10-05: say WHY - a 403 (this login's role isn't allowed to read repair bills) looked
        // exactly like "no bills" before. The status code is the first thing to check when a bill
        // that exists in the database isn't showing.
        const status = err?.response?.status
        setLoadError(
          status === 403 ? 'Your login is not allowed to view Repair Bills (HTTP 403) - ask an admin to allow your role.'
          : `Could not load the repair bill list${status ? ` (HTTP ${status})` : ''}${err?.response?.data?.message ? ` - ${err.response.data.message}` : ''}.`,
        )
      })
      .finally(() => setLoading(false))
  }
  useEffect(() => { loadCombined() }, []) // eslint-disable-line react-hooks/exhaustive-deps

  // 2026-12-22 ("when I delete a Repair Bill the job card must open by itself - no need to reopen it manually"): the bill's job card is read BEFORE the delete (afterwards the bill is gone),
  // and once the delete has succeeded the job card page opens. A bill with no job card (or one whose job card could not be read) stays on this list and refreshes it, as before.
  const deleteBill = async (id: string) => {
    if (!window.confirm('Delete this repair bill? This cannot be undone.')) return
    let jobCardId: string | null = null
    try {
      const { data: bill } = await staffApi.get<RepairBillDoc>(`/api/repair-bill-docs/${id}`)
      jobCardId = bill.jobCardId ?? null
    } catch { /* best effort - the delete below still goes ahead and the list simply refreshes */ }
    const deleted = await staffApi.delete(`/api/repair-bill-docs/${id}`)
      .then(() => true)
      .catch((err) => { alert(err?.response?.data?.message ?? 'Could not delete the repair bill.'); return false })
    if (!deleted) return
    if (jobCardId) navigate(`/jobcards/${jobCardId}`)
    else loadCombined()
  }

  // Same PUT .../status Billed transition as RepairBillCreatePage.tsx's own saveAsInvoice/
  // finalizeEditingBillAsInvoice - see either's doc comment for why the body must be a JSON string.
  const [convertingId, setConvertingId] = useState<string | null>(null)
  const saveAsInvoice = (bill: CombinedRepairBillRow) => {
    if (!window.confirm(`Save Bill ${bill.billNumber} as Invoice? This finalizes it - line items can no longer be changed afterwards.`)) return
    setConvertingId(bill.id)
    saveBillAsInvoice(bill.id)
      .then((done) => {
        if (!done) return
        setViewingBill((v) => (v && v.id === bill.id ? { ...v, status: 'Billed' } : v))
        loadCombined()
      })
      .catch((err) => alert(err?.response?.data?.message ?? 'Could not save this bill as an Invoice.'))
      .finally(() => setConvertingId(null))
  }

  // 2026-12-03: SystemAdmin-only "Reopen to Proforma" for a wrong invoice (reason mandatory, audit-logged, blocked server-side once payment is received).
  const reopen = (bill: CombinedRepairBillRow) => {
    const reason = window.prompt(`Reopen invoice ${bill.billNumber} to Proforma so it can be corrected?\nIf it was already sent to the customer / insurer, cancel and raise a credit note instead.\n\nType the reason (min 10 characters):`)
    if (reason === null) return
    if (reason.trim().length < 10) { alert('A reason of at least 10 characters is required.'); return }
    reopenBill(bill.id, reason.trim())
      .then(() => { setViewingBill(null); loadCombined() })
      .catch((err) => alert(err?.response?.data?.message ?? 'Could not reopen this invoice.'))
  }

  // 2026-10-04 (Print Invoice) - see this file's top-of-file doc comment. Billed bills only.
  const [printingId, setPrintingId] = useState<string | null>(null)
  const printInvoice = async (row: CombinedRepairBillRow) => {
    // Must be opened synchronously inside the click handler, before any await, or the browser's
    // popup blocker refuses it (same reasoning as JobCardDetailPage's PrintMenu).
    const win = window.open('', '_blank', 'width=900,height=650')
    if (!win) { alert('Please allow popups to print the invoice.'); return }
    win.document.write('<p style="font-family:sans-serif;padding:20px;color:#555;">Loading invoice…</p>')
    setPrintingId(row.id)
    try {
      const { data: bill } = await staffApi.get<RepairBillDoc>(`/api/repair-bill-docs/${row.id}`)
      // 2026-12-03: warn BEFORE printing an invoice that is missing parts the job's Material Transfers issued (see lib/billMissingParts.ts).
      const missing = await partsMissingFromBill(bill)
      // Fallback context (no linked job card, or it can't be loaded): dealer name from the signed-in
      // profile, everything else comes from the bill itself inside the builder.
      let ctx: TaxInvoiceContext = { dealerName: profile?.dealerName }
      if (bill.jobCardId) {
        try {
          const { data: jc } = await staffApi.get<JobCardDetail>(`/api/jobcards/${bill.jobCardId}`)
          const fromJob = taxInvoiceContextFromJobCard(jc)
          ctx = { ...fromJob, dealerName: fromJob.dealerName ?? profile?.dealerName }
        } catch {
          /* best-effort - the invoice still prints without the job card's customer/vehicle extras */
        }
      }
      ctx = await withInsurerBillTo(bill, ctx)   // 2026-12-01: insurance claim -> invoice in the insurer's name
      win.document.open()
      let html = buildRepairBillTaxInvoicePrintHtml(bill, ctx)
      if (missing.length > 0) {
        // Shown inside the invoice window itself (a window.confirm on this page would sit hidden behind the popup and look like "Loading invoice..." forever). Screen only, never printed.
        const esc = (t: string) => t.replace(/&/g, '&amp;').replace(/</g, '&lt;')
        const rows = missing.slice(0, 12).map((m) => `<li>${esc(m.code)} - ${esc(m.description)} (transferred ${m.transferQty}, on this bill ${m.billQty})</li>`).join('')
        const advice = bill.status === 'Performa'
          ? 'Open the bill with the Edit button, click Update so these parts are saved, then print again.'
          : `This bill is already ${esc(bill.status)} and cannot be edited - these parts were issued after it was invoiced.`
        const banner = `<div style="font-family:sans-serif;background:#fff3cd;border:2px solid #d39e00;color:#533f03;padding:10px 14px;margin:8px;font-size:13px"><style>@media print{.mt-warn{display:none}}</style><b>Warning: ${missing.length} part(s) from this job's Material Transfer are NOT on this saved bill:</b><ul style="margin:6px 0 6px 18px">${rows}</ul>${advice} Automatic printing is skipped; press Ctrl+P to print anyway.</div>`
        html = html.replace(/<body[^>]*>/i, (m) => m + banner.replace('<div ', '<div class="mt-warn" '))
      }
      win.document.write(html)
      win.document.close()
      win.focus()
      if (missing.length > 0) return   // the warning is on screen in the invoice window - do not auto-print a bill that is missing parts
      // 2026-11-29 ("invoice download not working"): onload set AFTER document.close() can miss the load event, so the print dialog never opened. Print from the opener after a short delay instead.
    window.setTimeout(() => { try { win.focus(); win.print() } catch { /* window was closed */ } }, 600)
    } catch (err: unknown) {
      win.close()
      const er = err as { response?: { status?: number; data?: { message?: string } }; message?: string }
      alert(er?.response?.data?.message ?? `Could not load this invoice for printing${er?.response?.status ? ` (HTTP ${er.response.status})` : ''}${er?.message ? ` - ${er.message}` : ''}.`)
    } finally {
      setPrintingId(null)
    }
  }

  const { page, setPage, pageSize, setPageSize, pageCount, pageRows, total } = usePagination(rows)
  // 2026-10-03 ("pagination 10 default select"): see this file's top-of-file doc comment - a
  // scoped, one-time default for THIS page only, not a change to usePagination's own internal
  // default (which RepairBillPage.tsx/MaterialTransferPage.tsx/VehicleSalePage.tsx also rely on).
  useEffect(() => { setPageSize(10) }, []) // eslint-disable-line react-hooks/exhaustive-deps

  const [viewingBill, setViewingBill] = useState<CombinedRepairBillRow | null>(null)
  const fmtBillCell = (v: unknown) => (v == null || v === '' ? '—' : typeof v === 'number' ? v.toLocaleString('en-IN', { maximumFractionDigits: 2 }) : String(v))
  const billItemColumns = ['Item Type', 'Item Code', 'Description', 'HSN', 'Issue Type', 'Qty', 'Rate', 'Discount', 'CGST %', 'SGST %', 'IGST %', 'Taxable Amt', 'Total Amt']
  const billItemRows = (viewingBill?.items ?? []).map((it) => [
    fmtBillCell(it.itemType), fmtBillCell(it.itemCode), fmtBillCell(it.itemDescription), fmtBillCell(it.hsnCode), fmtBillCell(it.issueType), fmtBillCell(it.qty), fmtBillCell(it.rate),
    fmtBillCell(it.discountValue), fmtBillCell(it.cgstPct), fmtBillCell(it.sgstPct), fmtBillCell(it.igstPct), fmtBillCell(it.taxableAmount), fmtBillCell(it.totalAmount),
  ])

  return (
    <div className="jcx">
      <h2>Repair Bill List</h2>
      {/* <p className="muted">
        Every repair bill saved in JobCardScanner's own database - click a still-Performa bill (or
        its ✎ button) to open and edit it, or a Billed/Cancelled one to view its full details.
        Billed bills can be printed as a GST Tax Invoice with the 🖨 button.
      </p> */}

      <div className="card">
        <div className="form-row">
          <div className="field">
            <label>Date From</label>
            <input type="date" value={listDateFrom} onChange={(e) => setListDateFrom(e.target.value)} />
          </div>
          <div className="field">
            <label>Date To</label>
            <input type="date" value={listDateTo} onChange={(e) => setListDateTo(e.target.value)} />
          </div>
          <div className="field">
            <label>Service Location</label>
            {workshops.length > 0 ? (
              <select value={listLocation} onChange={(e) => setListLocation(e.target.value)}>
                <option value="">All locations</option>
                {workshops.map((w) => (
                  <option key={w.locCode} value={w.locCode}>{w.locCode} — {w.locName}</option>
                ))}
              </select>
            ) : (
              <input value={listLocation} onChange={(e) => setListLocation(e.target.value)} placeholder="Workshop location" />
            )}
          </div>
          <div className="field">
            <label>Bill No.</label>
            <input value={listBillNo} onChange={(e) => setListBillNo(e.target.value)} onKeyDown={(e) => e.key === 'Enter' && loadCombined()} placeholder="Enter Bill No." />
          </div>
          <div className="field">
            <label>Job No.</label>
            <input value={listJobNo} onChange={(e) => setListJobNo(e.target.value)} onKeyDown={(e) => e.key === 'Enter' && loadCombined()} placeholder="Enter Job No." />
          </div>
          <div className="field">
            <label>Chassis No.</label>
            <input value={listChassisNo} onChange={(e) => setListChassisNo(e.target.value)} onKeyDown={(e) => e.key === 'Enter' && loadCombined()} placeholder="Enter Chassis No." />
          </div>
        </div>
        <div style={{ display: 'flex', gap: 8 }}>
          <button className="btn btn-primary btn-sm" onClick={() => loadCombined()} disabled={loading}>{loading ? 'Loading…' : 'Search'}</button>
          {/* 2026-10-05: the list opens on THIS MONTH only (2026-10-03 default), so a bill dated in an
             earlier month - e.g. one billed on 28.09.2026 - is simply outside the range and looks
             missing. One click searches every date. */}
          <button className="btn btn-sm" disabled={loading} onClick={() => { setListDateFrom(''); setListDateTo(''); loadCombined('', '') }}>All dates</button>
          {can('edit') && <button className="btn btn-sm" onClick={() => navigate('/repair-bill-new')}>+ New Repair Bill</button>}
        </div>
        {loadError && <p className="muted" style={{ color: '#b91c1c' }}>{loadError}</p>}
      </div>

      <div className="card" style={{ padding: 0 }}>
        <table>
          <thead>
            <tr>
              <th>Source</th>
              <th>SR.No</th>
              <th>Bill No</th>
              <th>Date</th>
              <th>Party Name</th>
              <th>Reg No</th>
              <th>Chassis No</th>
              <th>Location</th>
              <th>Bill Type</th>
              <th>Job No</th>
              <th className="text-end">Bill Amount</th>
              <th>Status</th>
              <th>Prepared by</th>
              <th>Modified by</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {pageRows.map((r, i) => (
              <tr
                key={r.id}
                onClick={() => { if (!can('view')) return; if (r.status === 'Performa') { if (can('edit')) navigate(`/repair-bill-new?editId=${r.id}`); else setViewingBill(r) } else setViewingBill(r) }}
                style={{ cursor: 'pointer' }}
                title={r.status === 'Performa' ? 'Click to open and edit this Proforma bill' : 'Click to view full details'}
              >
                <td><span className="badge badge-success">{r.source}</span></td>
                <td>{((page - 1) * pageSize) + i + 1}</td>
                <td>{r.billNumber}</td>
                <td>{r.sortDate ? new Date(r.sortDate).toLocaleDateString('en-IN') : '—'}</td>
                <td>{r.partyName ?? '—'}</td>
                <td>{r.regNo ?? '—'}</td>
                <td>{r.chassisNo ?? '—'}</td>
                <td>{r.location ?? '—'}</td>
                <td>{r.billType ?? '—'}</td>
                <td>{r.jobNo ?? '—'}</td>
                <td className="text-end">₹{r.totalAmount.toFixed(2)}</td>
                <td>{r.status ?? '—'}</td>
                <td>{r.preparedBy ?? '—'}</td>
                <td>{r.modifiedBy ?? '—'}</td>
                <td onClick={(e) => e.stopPropagation()}>
                  <div style={{ display: 'flex', gap: 4 }}>
                    {r.status === 'Performa' && can('edit') && (
                      <button className="btn btn-icon" onClick={() => navigate(`/repair-bill-new?editId=${r.id}`)} title="Edit this Proforma bill">✎</button>
                    )}
                    {r.status === 'Billed' && can('print') && (
                      <button
                        className="btn btn-icon"
                        disabled={printingId === r.id}
                        onClick={() => printInvoice(r)}
                        title="Print GST Tax Invoice"
                      >
                        {printingId === r.id ? '…' : '🖨'}
                      </button>
                    )}
                    {canDelete && can('update') && r.status === 'Billed' && (
                      <button className="btn btn-icon" onClick={() => reopen(r)} title="Reopen to Proforma (SystemAdmin only, reason required)">↺</button>
                    )}
                    {canDelete && can('delete') && (
                      <button className="btn btn-icon btn-danger" onClick={() => deleteBill(r.id)} title="Delete (SystemAdmin / CorporateAdmin only)">✕</button>
                    )}
                  </div>
                </td>
              </tr>
            ))}
            {rows.length === 0 && !loading && (
              <tr><td colSpan={15} className="muted" style={{ textAlign: 'center', padding: 16 }}>
                {listDateFrom || listDateTo
                  ? `No repair bills dated ${listDateFrom || 'any date'} to ${listDateTo || 'any date'} - bills outside this range are hidden. Click "All dates" to search every date.`
                  : 'No repair bills yet.'}
              </td></tr>
            )}
          </tbody>
        </table>
        <Pagination page={page} pageCount={pageCount} total={total} onPageChange={setPage} pageSize={pageSize} onPageSizeChange={setPageSize} />
      </div>

      {viewingBill && (
        <RecordDetailModal
          title={`Bill ${viewingBill.billNumber}`}
          subtitle={`${viewingBill.source}${viewingBill.location ? ` · ${viewingBill.location}` : ''}`}
          onClose={() => setViewingBill(null)}
          fields={[
            { label: 'Source', value: viewingBill.source },
            { label: 'Bill No', value: viewingBill.billNumber },
            { label: 'Date', value: viewingBill.sortDate ? new Date(viewingBill.sortDate).toLocaleDateString('en-IN') : null },
            { label: 'Party Name', value: viewingBill.partyName },
            { label: 'Reg No', value: viewingBill.regNo },
            { label: 'Chassis No', value: viewingBill.chassisNo },
            { label: 'Location', value: viewingBill.location },
            { label: 'Bill Type', value: viewingBill.billType },
            { label: 'Job No', value: viewingBill.jobNo },
            { label: 'Status', value: viewingBill.status },
            { label: 'Item Count', value: viewingBill.itemCount },
            { label: 'Total Amount', value: `₹${viewingBill.totalAmount.toFixed(2)}` },
            { label: 'Prepared By', value: viewingBill.preparedBy },
            { label: 'Modified By', value: viewingBill.modifiedBy },
          ]}
          itemsTitle="Items"
          itemColumns={billItemColumns}
          itemRows={billItemRows}
          actions={
            viewingBill.status === 'Performa' && can('update') ? (
              <button
                className="btn btn-primary btn-sm"
                disabled={convertingId === viewingBill.id}
                onClick={() => saveAsInvoice(viewingBill)}
              >
                {convertingId === viewingBill.id ? 'Saving…' : 'Save as Invoice'}
              </button>
            ) : viewingBill.status === 'Billed' && can('print') ? (
              <button
                className="btn btn-primary btn-sm"
                disabled={printingId === viewingBill.id}
                onClick={() => printInvoice(viewingBill)}
              >
                {printingId === viewingBill.id ? 'Loading…' : '🖨 Print Invoice'}
              </button>
            ) : undefined
          }
        />
      )}
    </div>
  )
}
