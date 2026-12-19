// web\src\pages\staff\PartUploadPage.tsx
import { useEffect, useMemo, useRef, useState, type CSSProperties } from 'react'
import { staffApi } from '../../api/client'
import { useStaffAuth } from '../../auth/StaffAuthContext'
import type { PartUpload, PartUploadImportResult } from '../../types'
import { ReportDownloadButtons } from '../../components/ReportDownloadButtons'
import { Pagination } from '../../components/Pagination'
import { RecordDetailModal } from '../../components/RecordDetailModal'
import { exportReportToExcel, exportReportToPdf, type ReportColumn } from '../../lib/exportReport'
import { usePagination } from '../../lib/usePagination'
import { StockTransferPanel, type TransferLocation } from '../../components/StockTransferPanel'
import { StockTransferList } from '../../components/StockTransferList'
import { LocationManager, type ManagedLocation } from '../../components/LocationManager'
import { useActionAccess } from '../../lib/actionAccess'
import './BillPages.css'
import './PartUploadPage.css'

// 2026-12-03 stock history - GET /api/part-uploads/{id}/history (see PartUploadController.History)
interface PartStockHistoryRow {
  id: string
  changedAt: string
  changeType: string
  previousBalQty: number | null
  newBalQty: number | null
  changedBy: string | null
  reference: string | null
}
interface PartStockHistoryData { available: boolean; currentBalQty: number | null; rows: PartStockHistoryRow[] }

/**
 * "Part Upload" sidebar tab (2026-09-21: "new tab add Part Upload using this excel create table
 * and functionality to upload using this excel file for upload" - referring to the attached
 * "Stock Summary Detail Report from 01-04-2026 to 21-09-2026 of MAGNEMITE MOTO LLP-DELHI...xlsx").
 * Same import shape as LabourMasterPage.tsx (upload -> upsert by key, re-import updates rather than
 * duplicates), saved into JobCardScannerDb ("that all from save in JobCardScannerDb ... all flow
 * with JobCardScannerDb"), scoped to the signed-in user's own dealer - see
 * Controllers/PartUploadController.cs and Models/PartUploads.cs for the full reasoning.
 *
 * FACT worth surfacing here, not just in code comments: this spreadsheet is a STOCK report
 * (opening/purchase/sale/closing quantities for a date range) - it has Part No/Description/HSN-SAC
 * Code/Group Name/Item Type/BillPrice and several period quantity columns, but NO GST/CGST/SGST/
 * IGST rate column. Uploading it here does not supply the per-part GST% that Material Transfer/
 * Repair Bill would need to auto-fetch tax on item select - that remains a separate, still-open
 * gap (see MaterialTransferCreatePage.tsx's doc comment).
 *
 * 2026-09-21 correction ("before that 4 feild need to select Date, Location (which access have
 * this dealer that show in dropdown and that locate that date then Upload file* otherwise dont
 * take the file need to select this feild then upload according"): Location and Date are now
 * REQUIRED, picked BEFORE the file input is even enabled - Location is a dropdown scoped to the
 * signed-in user's own accessible workshop locations, same pattern as RepairBillCreatePage.tsx/
 * MaterialTransferCreatePage.tsx's own Location field (GET /api/bapl-dms/workshops?dealerId=...
 * filtered by profile.workLocationCodes). BalQty/BalAmnt reflect stock as of the most recently
 * uploaded report for this dealer+location - re-uploading a newer report for the SAME location
 * updates those figures in place per Part No; a different location's report is kept as its own
 * set of rows (real stock genuinely differs by location).
 *
 * Also added this round: a Location column and an Edit button (PUT /api/part-uploads/{id}) on the
 * results grid, mirroring LabourMasterPage.tsx's own edit-card pattern.
 *
 * 2026-10-03 ("in part upload also add date filter"): new Date From/Date To filter on the results
 * grid (filterDateFrom/filterDateTo below), wired into the new dateFrom/dateTo params
 * PartUploadController.Get()/PartUploadService.GetAsync now accept - filters on each row's Report
 * Date. This grid had NO date filter at all before this (the only Date field on the page was the
 * required upload-form Date above, a separate concept from a results filter). Both default to
 * empty/unset (no filter) rather than a date range, unlike RepairBillListPage.tsx/
 * MaterialTransferListPage.tsx's own "this month" default - not asked for here, and this grid's
 * rows are "current stock as of last upload" rather than a dated transaction log, so a default
 * range could easily hide rows the user expects to see by default. Tell me if you'd rather this
 * default to the same "1st of month to today" range and I'll match it.
 *
 * Also separately reported this round, from a screenshot of this page: the file input showing
 * disabled with "No file chosen" and Date empty while a Location was already picked. That is this
 * page's EXISTING, intentional "before that 4 feild need to select Date, Location ... otherwise
 * dont take the file" rule working as designed (canUpload below requires BOTH Date and Location) -
 * not a bug, since Date was the field still blank in that screenshot. The red "Could not load
 * uploaded part data." error shown alongside it is a different, separate problem: that message
 * only ever appears when the GET /api/part-uploads call itself throws (see `load()` below) -
 * zero rows on their own would show the plain "No uploaded parts yet" empty-state text instead.
 * I could not reproduce or pin down a code-level cause for that from static review of
 * PartUploadController.cs/PartUploadService.GetAsync alone (nothing there obviously throws for a
 * location that has data) - ASSUMPTION GAP, flagged rather than guessed: please check the
 * browser's Network tab for that failed GET /api/part-uploads request (its status code and
 * response body) or the backend's own console/log output at the same moment, and share that - I'll
 * fix the real cause once I can see it rather than patch something I can't confirm is the problem.
 *
 * 2026-10-12 ("Your login isn't linked to a dealer - Part Upload is scoped per dealer ... show this
 * on systemadmin, corporate admin ... all dealer"): CorporateAdmin / SystemAdmin have no dealer, so
 * this page used to show that error for them. They now see EVERY dealer's stock (GET /api/part-uploads
 * answers org-wide for them - see PartUploadController.Get) with a Dealer filter to narrow to one
 * dealer; the filter's Location list then follows the chosen dealer. The Upload card and the Edit /
 * Delete buttons are for dealer logins only (an upload belongs to a dealer, and an org-wide login
 * has none) - head office gets a note in their place and a read-only grid.
 *
 * 2026-11-25 ("in that page also all location bind which have location for login dealerAdmin role"):
 * the Location dropdowns (upload form + results filter) now read the dealer's W-series locations from
 * GET /api/dealer-locations first - the locations synced from the ERP into JobCardScannerDb (see
 * Services/DealerLocationSyncService.cs), so a location newly added in the ERP is offered here by
 * itself - and fall back to the old GET /api/bapl-dms/workshops list only when that answers nothing
 * (sync not run yet / endpoint not deployed yet). The existing rule is unchanged: a login whose
 * profile.workLocationCodes is non-empty (e.g. a Dealer Admin with a Work Area) sees only those
 * locations; an empty list sees all of the dealer's locations. The upload-form Location is still
 * pre-selected to the first accessible location for a dealer login.
 */
/** Pins the header row to the top of a `maxHeight` + `overflowY: auto` table wrapper - see the
 * grid's own comment below for why. `var(--surface)` (not transparent) so scrolled-under body
 * rows don't show through the sticky header. */
const stickyTh: CSSProperties = { position: 'sticky', top: 0, background: 'var(--surface)', zIndex: 1 }

interface DealerOption { id: string; name: string }
type DealerRow = { id: string; name?: string; active?: boolean; isActive?: boolean }
/** One workshop location - answered by GET /api/dealer-locations (synced from the ERP) or, as a fallback, GET /api/bapl-dms/workshops. */
interface WorkshopOption { locCode: string; locName: string }

export function PartUploadPage() {
  const { profile, hasRole } = useStaffAuth()
  const { can } = useActionAccess('part-upload')   // 2026-12-14: Menu Access -> Action access (View / Edit / Delete / Print / Update)
  // 2026-10-12: a head-office login (CorporateAdmin / SystemAdmin) has no dealer of its own. `!!profile` keeps this false while the profile is still loading, so a dealer login never
  // flashes the head-office view.
  const isOrgWide = !!profile && !profile.dealerId

  // ---------------- Dealer filter - head-office logins only ----------------
  const [dealerOptions, setDealerOptions] = useState<DealerOption[]>([])
  const [filterDealerId, setFilterDealerId] = useState('')
  useEffect(() => {
    if (!isOrgWide) return
    staffApi.get<DealerRow[]>('/api/dealers')
      .then(({ data }) => setDealerOptions(
        (Array.isArray(data) ? data : [])
          .filter((d) => d.active !== false && d.isActive !== false)
          .map((d) => ({ id: d.id, name: d.name ?? d.id }))
          .sort((a, b) => a.name.localeCompare(b.name)),
      ))
      .catch(() => setDealerOptions([]))
  }, [isOrgWide])

  // ---------------- Location dropdown - scoped to the signed-in user's own accessible workshops ----------------
  // (a head-office login has none of its own, so its Location filter follows the dealer chosen in the Dealer filter above)
  const [workshops, setWorkshops] = useState<WorkshopOption[]>([])
  // 2026-12-19 ("in Stock Report Excel/PDF, after the Location Code also add the Location Name"): code -> name for EVERY location the signed-in user may see (GET /api/dealer-locations without a dealerId -
  // a head-office login gets all dealers, a dealer login its own). The dropdown list above only holds the ONE selected dealer's locations, so with "All dealers" chosen it could not name most rows.
  const [allLocNames, setAllLocNames] = useState<Record<string, string>>({})
  useEffect(() => {
    staffApi.get<WorkshopOption[]>('/api/dealer-locations', { params: { includeInactive: true } })
      .then((res) => {
        const map: Record<string, string> = {}
        if (Array.isArray(res.data)) res.data.forEach((w) => { if (w.locCode && w.locName) map[w.locCode] = w.locName })
        setAllLocNames(map)
      })
      .catch(() => setAllLocNames({})) // names then come from the selected dealer's list only
  }, [])
  const [locVersion, setLocVersion] = useState(0) // bumped after a location is switched on/off so every list re-reads
  const workshopDealerId = profile?.dealerId || filterDealerId
  useEffect(() => {
    if (!workshopDealerId) { setWorkshops([]); return }
    // 2026-11-25: ERP-synced locations first (GET /api/dealer-locations), old DMS list as the fallback - see this file's top-of-file doc comment.
    const loadList = async (): Promise<WorkshopOption[]> => {
      try {
        const synced = await staffApi.get<WorkshopOption[]>('/api/dealer-locations', { params: { dealerId: workshopDealerId } })
        if (Array.isArray(synced.data) && synced.data.length > 0) return synced.data
      } catch {
        // table / endpoint not available yet - fall back to the DMS list below
      }
      const dms = await staffApi.get<WorkshopOption[]>('/api/bapl-dms/workshops', { params: { dealerId: workshopDealerId } })
      return dms.data
    }
    loadList()
      .then((data) => {
        const scoped = profile?.workLocationCodes?.length ? data.filter((w) => profile.workLocationCodes.includes(w.locCode)) : data
        setWorkshops(scoped)
        if (profile?.dealerId && scoped.length > 0) setUploadLocation((prev) => prev || scoped[0].locCode)
      })
      .catch(() => setWorkshops([]))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workshopDealerId, profile?.workLocationCodes, locVersion])

  // ---------------- 2026-12-04: every location of the dealer incl. inactive ones (Locations card, Stock Transfer From list) ----------------
  const [allLocations, setAllLocations] = useState<ManagedLocation[]>([])
  useEffect(() => {
    if (!workshopDealerId) { setAllLocations([]); return }
    staffApi.get<ManagedLocation[]>('/api/dealer-locations', { params: { dealerId: workshopDealerId, includeInactive: true } })
      .then(({ data }) => {
        const list = Array.isArray(data) ? data : []
        setAllLocations(profile?.workLocationCodes?.length ? list.filter((l) => profile.workLocationCodes.includes(l.locCode)) : list)
      })
      .catch(() => setAllLocations([]))
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workshopDealerId, locVersion, profile?.workLocationCodes])
  const canTransfer = hasRole('DealerAdmin', 'CorporateAdmin', 'SystemAdmin') && can('update')   // 2026-12-11: head office too (picks the dealer first)
  const transferReady = !isOrgWide || !!filterDealerId
  const canManageLocations = hasRole('DealerAdmin', 'CorporateAdmin', 'SystemAdmin')
  const [showTransfer, setShowTransfer] = useState(false)
  const [showUpload, setShowUpload] = useState(false)
  const [transferInit, setTransferInit] = useState<{ from?: string; part?: PartUpload | null }>({})
  const [transferVersion, setTransferVersion] = useState(0)
  const [showLocations, setShowLocations] = useState(false)

  const [rows, setRows] = useState<PartUpload[]>([])
  const [search, setSearch] = useState('')
  const [filterLocation, setFilterLocation] = useState('')
  // 2026-10-03 ("in part upload also add date filter"): see this file's top-of-file doc comment -
  // net new, this grid had no date filter before.
  const [filterDateFrom, setFilterDateFrom] = useState('')
  const [filterDateTo, setFilterDateTo] = useState('')
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)

  // ---------------- Upload form: Date + Location are required before the file input unlocks ----------------
  const [uploadLocation, setUploadLocation] = useState('')
  // 2026-12-04 ("Date * was default today"): the upload date starts as today (local date) - still editable.
  const [uploadDate, setUploadDate] = useState(() => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}` })
  const [importing, setImporting] = useState(false)
  const [importResult, setImportResult] = useState<PartUploadImportResult | null>(null)
  const [importError, setImportError] = useState<string | null>(null)
  const fileInputRef = useRef<HTMLInputElement>(null)
  // 2026-12-03: a head-office login (CorporateAdmin / SystemAdmin) must also pick the Dealer the report is for.
  const canUpload = !!uploadLocation && !!uploadDate && (!isOrgWide || !!filterDealerId)

  const load = () => {
    setLoading(true)
    setError(null)
    staffApi
      .get<PartUpload[]>('/api/part-uploads', {
        params: {
          search: search || undefined,
          locationCode: filterLocation || undefined,
          dateFrom: filterDateFrom || undefined,
          dateTo: filterDateTo || undefined,
          // only a head-office login's dealer filter is honoured by the server; a dealer login always reads its own dealer
          dealerId: isOrgWide ? filterDealerId || undefined : undefined,
        },
      })
      .then((res) => setRows(res.data))
      .catch((err) => setError(err?.response?.data?.message ?? 'Could not load uploaded part data.'))
      .finally(() => setLoading(false))
  }

  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { load() }, [filterLocation, filterDealerId, isOrgWide])

  // 2026-12-04 sorting: click a column header to sort (click again to reverse). Sorting is on the loaded rows, before paging.
  type SortKey = 'partNo' | 'description' | 'hsnSacCode' | 'groupName' | 'itemType' | 'balQty' | 'mtTransferQty' | 'balAmnt' | 'billPrice' | 'location'
  const [sortKey, setSortKey] = useState<SortKey | null>(null)
  const [sortAsc, setSortAsc] = useState(true)
  const sortedRows = useMemo(() => {
    if (!sortKey) return rows
    const val = (r: PartUpload): string | number => {
      if (sortKey === 'location') return (workshops.find((w) => w.locCode === r.locationCode)?.locName ?? r.locationCode).toLowerCase()
      const v = r[sortKey] as string | number | null
      return typeof v === 'string' ? v.toLowerCase() : v ?? -Infinity
    }
    const out = [...rows].sort((a, b) => {
      const x = val(a), y = val(b)
      const c = typeof x === 'number' && typeof y === 'number' ? x - y : String(x).localeCompare(String(y), undefined, { numeric: true })
      return sortAsc ? c : -c
    })
    return out
  }, [rows, sortKey, sortAsc, workshops])
  const sortBy = (k: SortKey) => { if (sortKey === k) setSortAsc((v) => !v); else { setSortKey(k); setSortAsc(true) } }
  const th = (k: SortKey, label: string, cls = '', title?: string) => (
    <th className={`pu-sortable${cls ? ` ${cls}` : ''}${sortKey === k ? ' active' : ''}`} style={stickyTh} title={title ?? 'Click to sort'} onClick={() => sortBy(k)}>
      {label}<span className="pu-arrow">{sortKey === k ? (sortAsc ? '▲' : '▼') : '↕'}</span>
    </th>
  )
  const { page, setPage, pageSize, setPageSize, pageCount, pageRows, total } = usePagination(sortedRows, 25)
  // KPI tiles - over the rows the filters currently return
  const kpi = useMemo(() => ({
    parts: rows.length,
    qty: rows.reduce((s, r) => s + (r.balQty ?? 0), 0),
    value: rows.reduce((s, r) => s + (r.balAmnt ?? 0), 0),
    zero: rows.filter((r) => (r.balQty ?? 0) <= 0).length,
    locations: new Set(rows.map((r) => r.locationCode)).size,
  }), [rows])

  // 2026-12-05: choosing a file no longer uploads at once - the user first picks "update whole stock" or "only add new parts".
  const [pendingFile, setPendingFile] = useState<File | null>(null)
  const [preview, setPreview] = useState<PartUploadImportResult | null>(null)
  const [previewing, setPreviewing] = useState(false)
  const checkFile = (file: File) => {
    if (!canUpload) { setImportError('Select Date and Location before uploading.'); return }
    setPendingFile(file); setPreview(null); setImportError(null); setImportResult(null); setPreviewing(true)
    const form = new FormData()
    form.append('File', file); form.append('LocationCode', uploadLocation); form.append('ReportDate', uploadDate); form.append('Mode', 'preview')
    if (isOrgWide) form.append('DealerId', filterDealerId)
    staffApi.post<PartUploadImportResult>('/api/part-uploads/import', form, { headers: { 'Content-Type': 'multipart/form-data' } })
      .then((res) => setPreview(res.data))
      .catch((err) => { setPendingFile(null); setImportError(err?.response?.data?.message ?? 'Could not read the file - check it and try again.') })
      .finally(() => setPreviewing(false))
  }
  const handleImport = (file: File, mode: 'all' | 'newOnly' | 'add' = 'all') => {
    if (!canUpload) {
      setImportError('Select Date and Location before uploading.')
      return
    }
    setImportError(null)
    setImportResult(null)
    setImporting(true)
    const form = new FormData()
    form.append('File', file)
    form.append('LocationCode', uploadLocation)
    form.append('ReportDate', uploadDate)
    form.append('Mode', mode)
    if (isOrgWide) form.append('DealerId', filterDealerId)
    staffApi
      .post<PartUploadImportResult>('/api/part-uploads/import', form, { headers: { 'Content-Type': 'multipart/form-data' } })
      .then((res) => {
        setImportResult(res.data)
        load()
      })
      .catch((err) => setImportError(err?.response?.data?.message ?? 'Import failed - check the file and try again.'))
      .finally(() => setImporting(false))
  }

  const deleteRow = (row: PartUpload) => {
    if (!window.confirm(`Delete uploaded part "${row.partNo}"? This cannot be undone.`)) return
    staffApi.delete(`/api/part-uploads/${row.id}`).then(load).catch((err) => alert(err?.response?.data?.message ?? 'Delete failed.'))
  }

  // ---------------- Detail view (2026-09-21 "all upload data ... clickable on any record we
  // click this all details can openable") - shows every field the row has, including the ones
  // this grid has no room for (Open Bal/Purchase/Receipt/PPurChln/Total/Sale/BrIss/MtrlIss/StAdj/
  // PartsChln/PurReturn/SaleReturn/SaleChln/Qty Reqd/Min Order/Source File/Uploaded By/Uploaded
  // At/Updated At/Report Date). Read-only - Edit stays a separate action. ----------------
  const [viewing, setViewing] = useState<PartUpload | null>(null)

  // ---------------- Edit card ----------------
  const [editing, setEditing] = useState<PartUpload | null>(null)
  // 2026-12-12 ("when I edit / add stock, Bal Amount must follow automatically"): unit amount of the row as it was when Edit opened = Bal Amount / Bal Qty, or the Bill Price when the row had no amount yet.
  // Changing Bal Qty re-prices Bal Amount = new qty x unit amount. Typing in Bal Amount yourself switches the automatic calculation off for that edit.
  const editUnit = useRef<number | null>(null)
  const amntTyped = useRef(false)
  const editId = editing?.id
  useEffect(() => {
    if (!editing) return
    const q = editing.balQty ?? 0, a = editing.balAmnt ?? 0
    editUnit.current = q > 0 && a > 0 ? a / q : (editing.billPrice ?? 0) > 0 ? (editing.billPrice as number) : null
    amntTyped.current = false
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [editId])
  // 2026-12-03 ("keep a history: on which day the stock was updated, how much was left before and now"): the History button on each row opens every recorded change of that part's Bal Qty.
  const [historyFor, setHistoryFor] = useState<PartUpload | null>(null)
  const [historyData, setHistoryData] = useState<PartStockHistoryData | null>(null)
  const [historyLoading, setHistoryLoading] = useState(false)
  const [historyError, setHistoryError] = useState<string | null>(null)
  const openHistory = (r: PartUpload) => {
    setHistoryFor(r); setHistoryData(null); setHistoryError(null); setHistoryLoading(true)
    staffApi.get<PartStockHistoryData>(`/api/part-uploads/${r.id}/history`)
      .then(({ data }) => setHistoryData(data))
      .catch((err) => setHistoryError(err?.response?.data?.message ?? 'Could not load the history.'))
      .finally(() => setHistoryLoading(false))
  }
  const [savingEdit, setSavingEdit] = useState(false)
  const saveEdit = () => {
    if (!editing) return
    setSavingEdit(true)
    staffApi
      .put<PartUpload>(`/api/part-uploads/${editing.id}`, {
        description: editing.description,
        balQty: editing.balQty,
        balAmnt: editing.balAmnt,
        billPrice: editing.billPrice,
        qtyReqd: editing.qtyReqd,
        minOrder: editing.minOrder,
        hsnSacCode: editing.hsnSacCode,
        groupName: editing.groupName,
        itemType: editing.itemType,
      })
      .then(() => { setEditing(null); load() })
      .catch((err) => alert(err?.response?.data?.message ?? 'Save failed.'))
      .finally(() => setSavingEdit(false))
  }

  const fmtNum = (v: number | null) => (v == null ? '—' : v.toLocaleString('en-IN', { maximumFractionDigits: 2 }))
  const fmtDate = (d: string | null) => (d ? new Date(d).toLocaleDateString('en-IN') : '—')
  const locName = (code: string) => workshops.find((w) => w.locCode === code)?.locName ?? code

  const columns: ReportColumn<PartUpload>[] = [
    { header: 'Part No', value: (r) => r.partNo },
    { header: 'Description', value: (r) => r.description ?? '' },
    { header: 'HSN/SAC Code', value: (r) => r.hsnSacCode ?? '' },
    { header: 'Group', value: (r) => r.groupName ?? '' },
    { header: 'Item Type', value: (r) => r.itemType ?? '' },
    { header: 'Bal Qty', value: (r) => r.balQty ?? '' },
    { header: 'MT Transfer Qty', value: (r) => r.mtTransferQty ?? '' },
    { header: 'Bal Amount', value: (r) => r.balAmnt ?? '' },
    { header: 'Bill Price', value: (r) => r.billPrice ?? '' },
    // 2026-12-19: Excel / PDF now carry the Location Code (e.g. CUS0213W1) and, right after it, the Location Name (blank when no name is known for that code).
    { header: 'Location Code', value: (r) => r.locationCode },
    { header: 'Location Name', value: (r) => workshops.find((w) => w.locCode === r.locationCode)?.locName ?? allLocNames[r.locationCode] ?? '' },
    { header: 'Report Date', value: (r) => fmtDate(r.reportDate) },
    { header: 'Uploaded At', value: (r) => fmtDate(r.uploadedAt) },
  ]

  const sub = showTransfer || showUpload || showLocations
  const backToReport = () => { setShowTransfer(false); setShowUpload(false); setShowLocations(false); window.scrollTo({ top: 0 }) }

  return (
    <div className="jcx">
      {/* 2026-10-03 ("This 2 button shift here") - Download Excel/Download PDF moved up next to
          the page heading (top-right), out of the filter row below, per the user's annotated
          screenshot. */}
      {/* 2026-12-05 ("after clicking Stock Transfer / Upload Excel only that data and page should show"): each button now opens its own page view (the stock report is hidden until Back). */}
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', gap: 8 }}>
        <h2 style={{ margin: 0 }}>{showTransfer ? 'Stock Transfer' : showUpload ? 'Upload Excel' : showLocations ? 'Manage locations' : 'Stock Report'}</h2>
        {sub ? (
          <button type="button" className="btn btn-sm" onClick={backToReport}>← Back to Stock Report</button>
        ) : (
        <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
        {canTransfer && <button type="button" className="btn btn-primary btn-sm" disabled={!transferReady} title={transferReady ? undefined : 'Select a dealer first'} onClick={() => { setTransferInit({}); setShowTransfer(true) }}>⇄ Stock Transfer</button>}
        {workshopDealerId && canManageLocations && can('edit') && <button type="button" className="btn btn-sm" onClick={() => setShowLocations(true)}>📍 Manage locations</button>}
        {can('update') && <button type="button" className="btn btn-sm" onClick={() => setShowUpload(true)}>⬆ Upload Excel</button>}
        {can('print') && <ReportDownloadButtons
          disabled={rows.length === 0}
          onExcel={() => exportReportToExcel('Part_Upload', columns, rows)}
          onPdf={() => exportReportToPdf('Part Upload', 'Part_Upload', columns, rows)}
        />}
        </div>
        )}
      </div>

      {/* 2026-12-04 KPI tiles over the current filter result */}
      {!sub && (
      <div className="pu-tiles">
        <div className="pu-tile"><div className="pu-tile-label">Parts</div><div className="pu-tile-value">{fmtNum(kpi.parts)}</div><div className="pu-tile-sub">in this view</div></div>
        <div className="pu-tile good"><div className="pu-tile-label">Total Bal Qty</div><div className="pu-tile-value">{fmtNum(kpi.qty)}</div><div className="pu-tile-sub">units on hand</div></div>
        <div className="pu-tile info"><div className="pu-tile-label">Stock value</div><div className="pu-tile-value">₹{fmtNum(kpi.value)}</div><div className="pu-tile-sub">Bal Amount total</div></div>
        <div className="pu-tile warn"><div className="pu-tile-label">Out of stock</div><div className="pu-tile-value">{fmtNum(kpi.zero)}</div><div className="pu-tile-sub">parts with zero balance</div></div>
        <div className="pu-tile"><div className="pu-tile-label">Locations</div><div className="pu-tile-value">{fmtNum(kpi.locations)}</div><div className="pu-tile-sub">with stock in view</div></div>
      </div>
      )}

      {showTransfer && canTransfer && (
        <div className="pu-subpage">
          <StockTransferPanel
            key={`${transferInit.from ?? ''}-${transferInit.part?.id ?? ''}`}
            locations={allLocations.map<TransferLocation>((l) => ({ locCode: l.locCode, locName: l.locName, isActive: l.isActive }))}
            initialFrom={transferInit.from}
            initialPart={transferInit.part}
            dealerId={isOrgWide ? filterDealerId : undefined}
            onClose={backToReport}
            onDone={() => { load(); setTransferVersion((v) => v + 1) }}
          />
          <StockTransferList reloadKey={transferVersion} dealerId={isOrgWide ? filterDealerId : undefined} nameOf={(c) => allLocations.find((l) => l.locCode === c)?.locName ?? locName(c)} />
        </div>
      )}
      {showLocations && workshopDealerId && canManageLocations && (
        <div className="pu-subpage">
          <LocationManager locations={allLocations} canManage onChanged={() => setLocVersion((v) => v + 1)} />
        </div>
      )}
      {/* <p className="muted">
        Upload a Stock Summary Detail Report (.xlsx) to build a searchable parts stock table here -
        saved into JobCardScanner's own database, scoped to your dealer. Re-uploading a newer report
        for the same Location updates each part's stock figures in place by Part No rather than
        adding duplicates.
      </p> */}

      {showUpload && (
        <div className="pu-subpage card">
      {/* 2026-10-12: head office (CorporateAdmin / SystemAdmin) reads every dealer's stock here; uploading belongs to a dealer login, so the Upload card is replaced by this note. */}
      {isOrgWide && (
        <div className="pu-modal-section">
          <p className="muted" style={{ margin: 0 }}>
            Showing the uploaded stock of <strong>{filterDealerId ? dealerOptions.find((d) => d.id === filterDealerId)?.name ?? 'the selected dealer' : 'every dealer'}</strong>.
            Pick a dealer below to narrow it down. To upload a stock report, pick the Dealer, Location and Date in the Upload card; editing and deleting rows is still done from the dealer's own login.
          </p>
        </div>
      )}

      <div className="pu-modal-section">
        <div className="form-row">
          {isOrgWide && (
            <div className="field">
              <label>Dealer *</label>
              <select value={filterDealerId} onChange={(e) => { setFilterDealerId(e.target.value); setFilterLocation(''); setUploadLocation('') }} disabled={importing}>
                <option value="">— select dealer —</option>
                {dealerOptions.map((d) => (
                  <option key={d.id} value={d.id}>{d.name}</option>
                ))}
              </select>
            </div>
          )}
          <div className="field">
            <label>Date *</label>
            <input type="date" value={uploadDate} onChange={(e) => setUploadDate(e.target.value)} disabled={importing} />
          </div>
          <div className="field">
            <label>Location *</label>
            {workshops.length > 0 || isOrgWide ? (
              <select value={uploadLocation} onChange={(e) => setUploadLocation(e.target.value)} disabled={importing || (isOrgWide && !filterDealerId)}>
                <option value="">— select —</option>
                {workshops.map((w) => (
                  <option key={w.locCode} value={w.locCode}>{w.locName} ({w.locCode})</option>
                ))}
              </select>
            ) : (
              <input value={uploadLocation} onChange={(e) => setUploadLocation(e.target.value)} placeholder="Workshop location code" disabled={importing} />
            )}
          </div>
          <div className="field">
            <label>Upload Excel *</label>
            <input
              ref={fileInputRef}
              type="file"
              accept=".xlsx,.xls"
              onChange={(e) => {
                const file = e.target.files?.[0]
                if (file) checkFile(file)
                e.target.value = ''
              }}
              disabled={importing || !canUpload}
              title={!canUpload ? `Select ${isOrgWide ? 'Dealer, ' : ''}Date and Location first` : undefined}
            />
          </div>
        </div>
        {!canUpload && <p className="muted" style={{ marginTop: 4 }}>Select {isOrgWide ? 'Dealer, ' : ''}Date and Location above to enable the file upload.</p>}
        {previewing && <p className="muted">Checking the file…</p>}
        {pendingFile && preview && !importing && (
          <div style={{ margin: '12px 0', padding: 14, border: '1px solid #bae6fd', borderRadius: 12, background: '#f0f9ff' }}>
            <div style={{ fontWeight: 600, marginBottom: 4 }}>File: {pendingFile.name}</div>
            <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', margin: '6px 0 12px' }}>
              <span className="pu-chip erp">{preview.totalDataRows} rows in file</span>
              <span className="pu-chip ok">{preview.inserted} new part(s)</span>
              <span className="pu-chip low">{preview.updated} existing with changed figures</span>
              <span className="pu-chip erp">{preview.unchanged} existing, no change</span>
            </div>
            <div className="muted" style={{ marginBottom: 10 }}>What do you want to do with this file?</div>
            <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap' }}>
              <button type="button" className="btn btn-primary" onClick={() => {
                if (!window.confirm('The Bal Qty and Bal Amnt in this file will be ADDED to the stock already here (e.g. 10 + 10 = 20). Uploading the same file twice doubles the stock. Continue?')) return
                const f = pendingFile; setPendingFile(null); handleImport(f, 'add')
              }}>
                Add to existing stock<br /><small style={{ fontWeight: 400 }}>Bal Qty and Bal Amnt are added to the previous stock (10 + 10 = 20); new parts are created</small>
              </button>
              <button type="button" className="btn" onClick={() => { const f = pendingFile; setPendingFile(null); handleImport(f, 'all') }}>
                Update whole stock<br /><small style={{ fontWeight: 400 }}>existing parts are REPLACED by the file's quantities, new parts are added</small>
              </button>
              <button type="button" className="btn" onClick={() => { const f = pendingFile; setPendingFile(null); handleImport(f, 'newOnly') }} disabled={preview.inserted === 0} title={preview.inserted === 0 ? 'This file has no new parts' : undefined}>
                Add only {preview.inserted} new part(s)<br /><small style={{ fontWeight: 400 }}>parts already in stock stay unchanged</small>
              </button>
              <button type="button" className="btn btn-sm" onClick={() => { setPendingFile(null); setPreview(null) }}>Cancel</button>
            </div>
          </div>
        )}
        {importing && <p className="muted">Importing…</p>}
        {importError && <p className="error-text">{importError}</p>}
        {importResult && (
          <p className="jcs-info-text" style={{ margin: 0, padding: '10px 12px', borderRadius: 8, background: '#ecfdf3', color: '#065f46', fontSize: 13 }}>
            Imported {importResult.totalDataRows} row{importResult.totalDataRows === 1 ? '' : 's'}:{' '}
            {importResult.inserted} new, {importResult.updated} updated, {importResult.unchanged} unchanged
            {importResult.totalDataRows - importResult.inserted - importResult.updated - importResult.unchanged - (importResult.skippedExisting ?? 0) > 0
              ? `, ${importResult.totalDataRows - importResult.inserted - importResult.updated - importResult.unchanged - (importResult.skippedExisting ?? 0)} repeated Part_No row(s) merged into one (Bal Qty added together)`
              : ' (no duplicate part numbers in the file)'}
            {(importResult.skippedExisting ?? 0) > 0 ? `, ${importResult.skippedExisting} existing part(s) left unchanged (new-parts-only)` : ''}
            {importResult.skippedBlank > 0 ? `, ${importResult.skippedBlank} blank row(s) skipped` : ''}.
            {importResult.warnings.length > 0 && (
              <> {importResult.warnings.map((w, i) => <span key={i}> {w}</span>)}</>
            )}
          </p>
        )}
      </div>

        </div>
      )}

      {!sub && (<>
      {/* ---------------- Edit card ---------------- */}
      {editing && (
        <div className="card">
          <h3>Edit Part - {editing.partNo}</h3>
          <div className="form-row">
            <div className="field"><label>Description</label><input value={editing.description ?? ''} onChange={(e) => setEditing({ ...editing, description: e.target.value })} /></div>
            <div className="field"><label>HSN/SAC Code</label><input value={editing.hsnSacCode ?? ''} onChange={(e) => setEditing({ ...editing, hsnSacCode: e.target.value })} /></div>
            <div className="field"><label>Group</label><input value={editing.groupName ?? ''} onChange={(e) => setEditing({ ...editing, groupName: e.target.value })} /></div>
            <div className="field"><label>Item Type</label><input value={editing.itemType ?? ''} onChange={(e) => setEditing({ ...editing, itemType: e.target.value })} /></div>
            <div className="field"><label>Bal Qty</label><input type="number" step="0.01" value={editing.balQty ?? ''} onChange={(e) => {
              const q = e.target.value === '' ? null : Number(e.target.value)
              const unit = editUnit.current ?? ((editing.billPrice ?? 0) > 0 ? (editing.billPrice as number) : null)
              setEditing({ ...editing, balQty: q, balAmnt: !amntTyped.current && unit !== null && q !== null ? Math.round(q * unit * 100) / 100 : editing.balAmnt })
            }} /></div>
            <div className="field"><label>Bal Amount <small style={{ fontWeight: 400 }}>(auto = Bal Qty x unit amount)</small></label><input type="number" step="0.01" value={editing.balAmnt ?? ''} onChange={(e) => { amntTyped.current = true; setEditing({ ...editing, balAmnt: e.target.value === '' ? null : Number(e.target.value) }) }} /></div>
            <div className="field"><label>Bill Price</label><input type="number" step="0.01" value={editing.billPrice ?? ''} onChange={(e) => setEditing({ ...editing, billPrice: e.target.value === '' ? null : Number(e.target.value) })} /></div>
            <div className="field"><label>Qty Reqd</label><input type="number" step="0.01" value={editing.qtyReqd ?? ''} onChange={(e) => setEditing({ ...editing, qtyReqd: e.target.value === '' ? null : Number(e.target.value) })} /></div>
            <div className="field"><label>Min Order</label><input type="number" step="0.01" value={editing.minOrder ?? ''} onChange={(e) => setEditing({ ...editing, minOrder: e.target.value === '' ? null : Number(e.target.value) })} /></div>
          </div>
          <button className="btn btn-primary btn-sm" onClick={saveEdit} disabled={savingEdit}>{savingEdit ? 'Saving…' : 'Save'}</button>{' '}
          <button className="btn btn-sm" onClick={() => setEditing(null)}>Cancel</button>
        </div>
      )}

      <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap', marginBottom: 12 }}>
        {/* 2026-10-12: head-office logins pick which dealer's stock to look at ("All dealers" = every dealer). Changing it clears the Location filter, since locations belong to a dealer. */}
        {isOrgWide && (
          <select
            value={filterDealerId}
            onChange={(e) => { setFilterDealerId(e.target.value); setFilterLocation(''); setUploadLocation('') }}
            style={{ maxWidth: 280 }}
            title="Dealer"
          >
            <option value="">All dealers ({dealerOptions.length})</option>
            {dealerOptions.map((d) => (
              <option key={d.id} value={d.id}>{d.name}</option>
            ))}
          </select>
        )}
        {workshops.length > 0 && (
          <select value={filterLocation} onChange={(e) => setFilterLocation(e.target.value)} style={{ maxWidth: 220 }}>
            <option value="">All locations</option>
            {workshops.map((w) => (
              <option key={w.locCode} value={w.locCode}>{w.locName} ({w.locCode})</option>
            ))}
          </select>
        )}
        {/* 2026-10-03 ("in part upload also add date filter") - filters on Report Date, applied
            only when Search is clicked/Enter is pressed (same pattern as the free-text search box
            right below), not on every keystroke/change - avoids a request per date-picker click. */}
        <input
          type="date"
          value={filterDateFrom}
          onChange={(e) => setFilterDateFrom(e.target.value)}
          onKeyDown={(e) => e.key === 'Enter' && load()}
          title="Report Date from"
          style={{ maxWidth: 160 }}
        />
        <input
          type="date"
          value={filterDateTo}
          onChange={(e) => setFilterDateTo(e.target.value)}
          onKeyDown={(e) => e.key === 'Enter' && load()}
          title="Report Date to"
          style={{ maxWidth: 160 }}
        />
        <input
          type="text"
          placeholder="Search Part No / Description / HSN…"
          value={search}
          onChange={(e) => setSearch(e.target.value)}
          onKeyDown={(e) => e.key === 'Enter' && load()}
          style={{ maxWidth: 260 }}
        />
        <button type="button" className="btn btn-sm" onClick={load} disabled={loading}>{loading ? 'Loading…' : '↻ Search'}</button>
      </div>
      {error && <p className="error-text">{error}</p>}

      {/* 2026-09-21 ("header wants to show fixed only data needs to scrolle"): a fixed max-height
          + overflowY on this wrapper turns the grid into its own scroll region, and `stickyTh`
          (position: sticky, top: 0) keeps the header row pinned to the top of THAT region while
          the body scrolls under it - a plain `overflowX: auto` alone (the old wrapper) never
          scrolled vertically at all, so the header had nothing to stick against. */}
      <div className="card" style={{ padding: 0 }}>
        <div style={{ overflowX: 'auto', overflowY: 'auto', maxHeight: 520 }}>
          <table>
            <thead>
              <tr>
                {th('partNo', 'Part No')}
                {th('description', 'Description')}
                {th('hsnSacCode', 'HSN/SAC Code')}
                {th('groupName', 'Group')}
                {th('itemType', 'Item Type')}
                {th('balQty', 'Bal Qty', 'text-end')}
                {th('mtTransferQty', 'MT Transfer Qty', 'text-end', 'Quantity of this part already issued out via Material Transfer - click to sort')}
                {th('balAmnt', 'Bal Amount', 'text-end')}
                {th('billPrice', 'Bill Price', 'text-end')}
                {th('location', 'Location')}
                <th style={stickyTh}></th>
              </tr>
            </thead>
            <tbody>
              {pageRows.map((r) => (
                <tr key={r.id} className="pu-row" onClick={() => setViewing(r)} style={{ cursor: 'pointer' }} title="Click to view full details">
                  <td>{r.partNo}</td>
                  <td>{r.description ?? '—'}</td>
                  <td>{r.hsnSacCode ?? '—'}</td>
                  <td>{r.groupName ?? '—'}</td>
                  <td>{r.itemType ?? '—'}</td>
                  <td className="text-end"><span className={`pu-chip ${(r.balQty ?? 0) <= 0 ? 'zero' : (r.balQty ?? 0) <= (r.minOrder ?? 0) ? 'low' : 'ok'}`} title={(r.balQty ?? 0) <= 0 ? 'Out of stock' : (r.balQty ?? 0) <= (r.minOrder ?? 0) ? 'At or below Min Order' : 'In stock'}>{fmtNum(r.balQty)}</span></td>
                  <td className="text-end">{fmtNum(r.mtTransferQty)}</td>
                  <td className="text-end">₹{fmtNum(r.balAmnt)}</td>
                  <td className="text-end">₹{fmtNum(r.billPrice)}</td>
                  <td>{locName(r.locationCode)}</td>
                  <td onClick={(e) => e.stopPropagation()}>
                    {can('view') && <button className="btn btn-sm" onClick={() => openHistory(r)} title="Date, previous and new stock of this part">History</button>}{' '}
                    {canTransfer && transferReady && (r.balQty ?? 0) > 0 && (
                      <><button className="btn btn-sm" onClick={() => { setTransferInit({ from: r.locationCode, part: r }); setShowTransfer(true); }} title="Move this part to another of your locations">Transfer</button>{' '}</>
                    )}
                    {can('edit') && <button className="btn btn-sm" onClick={() => setEditing(r)}>Edit</button>}{' '}
                    {can('delete') && <button className="btn btn-sm btn-danger" onClick={() => deleteRow(r)}>Delete</button>}
                  </td>
                </tr>
              ))}
              {rows.length === 0 && !loading && !error && (
                <tr><td colSpan={11} className="muted" style={{ textAlign: 'center', padding: 16 }}>
                  {isOrgWide
                    ? 'No uploaded stock found for this selection.'
                    : 'No uploaded parts yet - upload a Stock Summary Detail Report above to get started.'}
                </td></tr>
              )}
            </tbody>
          </table>
        </div>
        <Pagination page={page} pageCount={pageCount} total={total} onPageChange={setPage} pageSize={pageSize} onPageSizeChange={setPageSize} numbered />
      </div>

      {workshopDealerId && (
        <StockTransferList reloadKey={transferVersion} dealerId={isOrgWide ? filterDealerId : undefined} nameOf={(c) => allLocations.find((l) => l.locCode === c)?.locName ?? locName(c)} />
      )}

      {historyFor && (
        <RecordDetailModal
          title={`Stock history - ${historyFor.partNo}`}
          subtitle={locName(historyFor.locationCode)}
          onClose={() => setHistoryFor(null)}
          fields={[
            { label: 'Part No', value: historyFor.partNo },
            { label: 'Location', value: locName(historyFor.locationCode) },
            { label: 'Bal Qty now', value: fmtNum(historyData?.currentBalQty ?? historyFor.balQty) },
          ]}
          itemsTitle="Stock changes (newest first)"
          itemColumns={['Date & time (IST)', 'What happened', 'Previous qty', 'New qty', 'Change', 'By', 'Reference']}
          itemRows={historyData && historyData.available && historyData.rows.length > 0
            ? historyData.rows.map((h) => {
                const diff = (h.newBalQty ?? 0) - (h.previousBalQty ?? 0)
                return [
                  new Date(h.changedAt).toLocaleString('en-IN', { timeZone: 'Asia/Kolkata', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }),
                  h.changeType,
                  fmtNum(h.previousBalQty),
                  fmtNum(h.newBalQty),
                  <span key={h.id} style={{ fontWeight: 600, color: diff < 0 ? '#b91c1c' : '#15803d' }}>{diff > 0 ? '+' : ''}{fmtNum(diff)}</span>,
                  h.changedBy ?? '—',
                  h.reference ?? '—',
                ]
              })
            : [[
                historyLoading ? 'Loading…'
                  : historyError ?? (historyData && !historyData.available
                    ? 'History is not switched on yet - the database script (2026-12-03_part_upload_history.sql) has not been run.'
                    : 'No stock change recorded yet - history starts from the day this feature went live.'),
                '', '', '', '', '', '',
              ]]}
        />
      )}

      {viewing && (
        <RecordDetailModal
          title={`Part ${viewing.partNo}`}
          subtitle={viewing.description ?? undefined}
          onClose={() => setViewing(null)}
          fields={[
            { label: 'Part No', value: viewing.partNo },
            { label: 'Description', value: viewing.description },
            { label: 'Location', value: locName(viewing.locationCode) },
            { label: 'Report Date', value: fmtDate(viewing.reportDate) },
            { label: 'HSN/SAC Code', value: viewing.hsnSacCode },
            { label: 'Group', value: viewing.groupName },
            { label: 'Item Type', value: viewing.itemType },
            { label: 'Bal Qty', value: fmtNum(viewing.balQty) },
            { label: 'MT Transfer Qty', value: fmtNum(viewing.mtTransferQty) },
            { label: 'Bal Amount', value: `₹${fmtNum(viewing.balAmnt)}` },
            { label: 'Bill Price', value: `₹${fmtNum(viewing.billPrice)}` },
            { label: 'Qty Reqd', value: fmtNum(viewing.qtyReqd) },
            { label: 'Min Order', value: fmtNum(viewing.minOrder) },
            { label: 'Open Bal', value: fmtNum(viewing.openBal) },
            { label: 'Purchase', value: fmtNum(viewing.purchase) },
            { label: 'Receipt', value: fmtNum(viewing.receipt) },
            { label: 'PPurChln', value: fmtNum(viewing.pPurChln) },
            { label: 'Total', value: fmtNum(viewing.total) },
            { label: 'Sale', value: fmtNum(viewing.sale) },
            { label: 'BrIss', value: fmtNum(viewing.brIss) },
            { label: 'MtrlIss', value: fmtNum(viewing.mtrlIss) },
            { label: 'StAdj', value: fmtNum(viewing.stAdj) },
            { label: 'PartsChln', value: fmtNum(viewing.partsChln) },
            { label: 'PurReturn', value: fmtNum(viewing.purReturn) },
            { label: 'SaleReturn', value: fmtNum(viewing.saleReturn) },
            { label: 'SaleChln', value: fmtNum(viewing.saleChln) },
            { label: 'Source File', value: viewing.sourceFileName },
            { label: 'Uploaded By', value: viewing.uploadedBy },
            { label: 'Uploaded At', value: fmtDate(viewing.uploadedAt) },
            { label: 'Updated At', value: fmtDate(viewing.updatedAt) },
          ]}
        />
      )}
      </>)}
    </div>
  )
}
