// web\src\lib\dealerRoleReportExport.ts
// Types + Excel/PDF export for the stage-wise Dealer Role Report (GET /api/dashboard/dealer-stage-report
// - see backend DealerStageReportController.cs for the exact definition of every stage/bucket).
//
// 2026-10-05: reworked from the older Submitted/Open/Closed/Cancelled layout to Created / Open /
// In Progress / Ready for Delivery / Invoiced / Closed / Other, and a second pair of exports added
// for the dealer-wise summary (the page's "all dealers" view). Self-contained on purpose: it talks to
// `xlsx` and `jspdf`/`jspdf-autotable` directly (all three are already in web/package.json).
// Dates are DD/MM/YYYY and times IST (2026-12-14: separator changed from . to / on request).
import * as XLSX from 'xlsx'
import jsPDF from 'jspdf'
import autoTable from 'jspdf-autotable'

// ---------------------------------------------------------------------------------------------
// types
// ---------------------------------------------------------------------------------------------
export interface StageCounts {
  created: number
  open: number
  inProgress: number
  readyForDelivery: number
  invoiced: number
  closed: number
  other: number
  /** Status neither Closed nor Cancelled - the dashboard's "Open Job Cards Count" rule (overlaps the buckets). */
  notClosed: number
}
export interface StagePerson extends StageCounts {
  userId: string | null
  name: string
  designation: string | null
  active: boolean
}
export interface StageRole extends StageCounts {
  role: string
  users: number
  people: StagePerson[]
}
export interface StageJobCard {
  id: string
  /** Creator's user id - null when the creator isn't recorded / isn't a user of this dealer. */
  createdById: string | null
  jobCardNumber: string
  createdAt: string
  /** JobCardStatus name, e.g. Open / InProgress / Closed. */
  status: string
  /** Current workflow stage label, e.g. "Ready for Delivery". */
  stage: string | null
  /** Open | InProgress | ReadyForDelivery | Invoiced | Other - see DealerStageReportController. */
  bucket: string
  closedAt: string | null
  createdBy: string
  role: string
  regNo: string | null
  /** 2026-10-07: the vehicle's chassis no. (Vehicle.Vin), shown before Reg No. */
  chassisNo: string | null
  customerName: string | null
  /** 2026-11-26: the job card's service location (name, with the code when known). */
  location?: string | null
}
export interface DealerStageReport {
  dealer: { id: string; name: string; code: string | null }
  generatedAt: string
  dateFrom: string | null
  dateTo: string | null
  /** 'created' (default) or 'closed' - which job-card date the period filters on. */
  dateBasis?: string
  totals: StageCounts & { users: number; activeUsers: number }
  roles: StageRole[]
  jobCards: StageJobCard[]
  jobCardsTruncated: boolean
}
/** Document counts on the all-dealers summary (not available per role / person): Material Transfer and Repair Bill documents. */
export interface DocCounts {
  materialTransfers: number
  repairBills: number
  /** 2026-12-14: Repair Bills with Status Billed (the "Repair Bill (Invoiced)" card). */
  repairBillsBilled: number
  /** 2026-12-14: Repair Bills with Status Proforma (the "Proforma" card). */
  repairBillsProforma: number
}
export interface DealerStageSummaryRow extends StageCounts, DocCounts {
  dealerId: string
  dealerName: string
  dealerCode: string | null
}
export interface DealerStageSummary {
  generatedAt: string
  dateFrom: string | null
  dateTo: string | null
  dateBasis?: string
  totals: StageCounts & DocCounts
  dealers: DealerStageSummaryRow[]
}

/** One Material Transfer / Repair Bill line (GET .../repair-bills and .../material-transfers). */
export interface DealerDocItem {
  code: string | null
  description: string | null
  itemType: string | null
  qty: number
  rate: number
  amount: number
}
/** One Material Transfer / Repair Bill document of a dealer. `type` = Bill Type (repair bill) or Transfer Type (material transfer). */
export interface DealerDocRow {
  id: string
  number: string
  /** Date-only, YYYY-MM-DD. */
  date: string
  status: string
  party: string | null
  regNo: string | null
  chassisNo: string | null
  location: string | null
  type: string | null
  jobNo: string | null
  itemCount: number
  totalAmount: number
  preparedBy: string | null
  items: DealerDocItem[]
}
export interface DealerDocList {
  dealer: { id: string; name: string; code: string | null }
  generatedAt: string
  dateFrom: string | null
  dateTo: string | null
  /** Exact number of documents in the period; `rows` is capped (see `truncated`). */
  total: number
  truncated: boolean
  rows: DealerDocRow[]
}

/** Column order/labels used everywhere (page, Excel, PDF). */
export const STAGE_COLUMNS: { key: keyof StageCounts; label: string }[] = [
  { key: 'created', label: 'Created' },
  { key: 'open', label: 'Open' },
  { key: 'inProgress', label: 'In Progress' },
  { key: 'readyForDelivery', label: 'Ready for Delivery' },
  { key: 'invoiced', label: 'Invoiced' },
  { key: 'closed', label: 'Closed' },
  { key: 'other', label: 'Other' },
  { key: 'notClosed', label: 'Not Closed' },
]

// ---------------------------------------------------------------------------------------------
// formatting helpers (also used by the page itself)
// ---------------------------------------------------------------------------------------------
const pad = (n: number) => String(n).padStart(2, '0')

/** Backend timestamps are UTC but serialize without a "Z" - treat a zone-less value as UTC. */
const parseUtc = (iso: string): Date => new Date(/[zZ]|[+-]\d{2}:?\d{2}$/.test(iso) ? iso : `${iso}Z`)
/** IST is a fixed UTC+05:30 (no DST) - shifted by hand so it never depends on Intl timeZone support. */
const IST_OFFSET_MS = 330 * 60 * 1000
const istDate = (iso: string) => new Date(parseUtc(iso).getTime() + IST_OFFSET_MS)

/** DD/MM/YYYY HH:MM (IST). */
export function fmtDateTime(iso?: string | null): string {
  if (!iso) return '-'
  const d = istDate(iso)
  if (Number.isNaN(d.getTime())) return '-'
  return `${pad(d.getUTCDate())}/${pad(d.getUTCMonth() + 1)}/${d.getUTCFullYear()} ${pad(d.getUTCHours())}:${pad(d.getUTCMinutes())}`
}

/** "2026-10-05" (a date-only value from the API) -> DD/MM/YYYY, no timezone shifting. */
export const fmtDateOnly = (v: string | null): string => {
  if (!v) return ''
  const [y, m, d] = v.split('-')
  return d && m && y ? `${d}/${m}/${y}` : v
}

export function periodLabel(r: { dateFrom: string | null; dateTo: string | null; dateBasis?: string }): string {
  const by = r.dateBasis === 'closed' ? ' (by closed date)' : ''
  if (!r.dateFrom && !r.dateTo) return `All time${by}`
  if (r.dateFrom && r.dateFrom === r.dateTo) return `${fmtDateOnly(r.dateFrom)}${by}`
  return `${r.dateFrom ? fmtDateOnly(r.dateFrom) : 'Start'} to ${r.dateTo ? fmtDateOnly(r.dateTo) : 'Today'}${by}`
}

const safeFile = (s: string) => s.replace(/[^A-Za-z0-9_-]+/g, '_').replace(/^_+|_+$/g, '')
const stamp = (generatedAt: string): string => {
  const d = istDate(generatedAt)
  return `${d.getUTCFullYear()}${pad(d.getUTCMonth() + 1)}${pad(d.getUTCDate())}`
}

// ---------------------------------------------------------------------------------------------
// shared row builders
// ---------------------------------------------------------------------------------------------
const countsRow = (c: StageCounts): number[] => STAGE_COLUMNS.map((s) => c[s.key])
const STAGE_LABELS = STAGE_COLUMNS.map((s) => s.label)

const ROLE_HEAD = ['Role', 'Staff', ...STAGE_LABELS]
const roleRows = (r: DealerStageReport): (string | number)[][] => r.roles.map((x) => [x.role, x.users, ...countsRow(x)])
const roleTotalRow = (r: DealerStageReport): (string | number)[] => ['TOTAL', r.totals.users, ...countsRow(r.totals)]

const PERSON_HEAD = ['Role', 'Name', 'Designation', 'Login', ...STAGE_LABELS]
const personRows = (r: DealerStageReport): (string | number)[][] =>
  r.roles.flatMap((role) =>
    role.people.map((p) => [role.role, p.name, p.designation ?? '-', p.active ? 'Active' : 'Inactive', ...countsRow(p)]),
  )

const JOB_HEAD = ['Sr', 'Job Card No', 'Created (IST)', 'Stage', 'Status', 'Closed (IST)', 'Created By', 'Role', 'Chassis No', 'Reg No', 'Customer', 'Service Location']
const jobRows = (r: DealerStageReport, limit?: number): (string | number)[][] =>
  (limit ? r.jobCards.slice(0, limit) : r.jobCards).map((j, i) => [
    i + 1, j.jobCardNumber, fmtDateTime(j.createdAt), j.stage ?? '-', j.status, fmtDateTime(j.closedAt),
    j.createdBy, j.role, j.chassisNo ?? '-', j.regNo ?? '-', j.customerName ?? '-', j.location ?? '-',
  ])

// 2026-12-14: the dealer-wise summary no longer has the job-card "Invoiced" and "Closed" columns - Invoiced is now the Repair Bill (Invoiced) = Billed repair bills count, and the old "Repair Bills" column is Proforma.
const SUMMARY_STAGE_COLUMNS = STAGE_COLUMNS.filter((c) => c.key !== 'invoiced' && c.key !== 'closed')
const summaryCounts = (c: StageCounts & DocCounts): number[] => [
  ...SUMMARY_STAGE_COLUMNS.map((s) => c[s.key]), c.materialTransfers, c.repairBillsBilled ?? 0, c.repairBillsProforma ?? 0,
]
const SUMMARY_HEAD = ['Dealer', 'Code', ...SUMMARY_STAGE_COLUMNS.map((s) => s.label), 'Material Transfers', 'Repair Bill (Invoiced)', 'Proforma']
const summaryRows = (s: DealerStageSummary): (string | number)[][] => s.dealers.map((d) => [d.dealerName, d.dealerCode ?? '-', ...summaryCounts(d)])
const summaryTotalRow = (s: DealerStageSummary): (string | number)[] => ['TOTAL', '', ...summaryCounts(s.totals)]

const DEFINITION_NOTES = [
  'Created = job cards created in the period. Open / In Progress / Ready for Delivery / Other split them (with the job cards that were invoiced) with no overlap.',
  'Open = work not started · In Progress = technician timer started · Ready for Delivery / Invoiced = current workflow stage · Other = cancelled, pending or closed without an invoice.',
  'Repair Bill (Invoiced) = Repair Bills with Bill Status Billed; Proforma = Repair Bills with Bill Status Proforma (deleted and cancelled bills excluded) - dated by the bill date, not the job card.',
  'Material Transfers = documents dated in the period (any status) - dated by the document, not the job card.',
  'Not Closed = every job card that is neither Closed nor Cancelled (the dashboard\'s Open Job Cards Count) - it overlaps the buckets and is not part of the split.',
]

function addSheet(wb: XLSX.WorkBook, name: string, aoa: (string | number)[][], widths: number[]) {
  const ws = XLSX.utils.aoa_to_sheet(aoa)
  ws['!cols'] = widths.map((wch) => ({ wch }))
  XLSX.utils.book_append_sheet(wb, ws, name)
}

// ---------------------------------------------------------------------------------------------
// Excel - per-dealer report: Summary, By Role, By Person, Job Cards
// ---------------------------------------------------------------------------------------------
export function exportDealerRoleReportExcel(r: DealerStageReport): void {
  const wb = XLSX.utils.book_new()
  addSheet(wb, 'Summary', [
    ['Dealer Role Report'],
    [],
    ['Dealer', r.dealer.name],
    ['Dealer Code', r.dealer.code ?? '-'],
    ['Period', periodLabel(r)],
    ['Generated (IST)', fmtDateTime(r.generatedAt)],
    [],
    ['Metric', 'Count'],
    ...STAGE_COLUMNS.map((s) => [s.label, r.totals[s.key]] as (string | number)[]),
    ['Staff (all)', r.totals.users],
    ['Staff (active login)', r.totals.activeUsers],
    [],
    ['Notes'],
    ...DEFINITION_NOTES.map((n) => [n]),
    ...(r.jobCardsTruncated ? [[`The Job Cards sheet is limited to the latest ${r.jobCards.length} rows; every count above is exact.`]] : []),
  ], [34, 40])
  addSheet(wb, 'By Role', [ROLE_HEAD, ...roleRows(r), roleTotalRow(r)], [46, 8, 10, 8, 12, 18, 10, 8, 8])
  addSheet(wb, 'By Person', [PERSON_HEAD, ...personRows(r)], [24, 26, 16, 10, 10, 8, 12, 18, 10, 8, 8])
  addSheet(wb, 'Job Cards', [JOB_HEAD, ...jobRows(r)], [6, 24, 18, 22, 16, 18, 24, 18, 22, 16, 28, 30])
  XLSX.writeFile(wb, `DealerRoleReport_${safeFile(r.dealer.name) || 'Dealer'}_${stamp(r.generatedAt)}.xlsx`)
}

// ---------------------------------------------------------------------------------------------
// Excel - dealer-wise summary (the page's "all dealers" view)
// ---------------------------------------------------------------------------------------------
export function exportDealerSummaryExcel(s: DealerStageSummary): void {
  const wb = XLSX.utils.book_new()
  addSheet(wb, 'Dealer Summary', [
    ['Dealer-wise Job Card Summary'],
    ['Period', periodLabel(s)],
    ['Generated (IST)', fmtDateTime(s.generatedAt)],
    [],
    SUMMARY_HEAD,
    ...summaryRows(s),
    summaryTotalRow(s),
    [],
    ['Notes'],
    ...DEFINITION_NOTES.map((n) => [n]),
  ], [46, 12, 10, 8, 12, 18, 10, 8, 8, 11, 18, 13])
  XLSX.writeFile(wb, `DealerSummary_${stamp(s.generatedAt)}.xlsx`)
}

// ---------------------------------------------------------------------------------------------
// PDF helpers
// ---------------------------------------------------------------------------------------------
const PDF_JOB_ROW_CAP = 1000
const BRAND: [number, number, number] = [26, 79, 139]

/** Right-aligns the numeric columns in header, body AND footer (columnStyles alone only aligns body). */
const alignRight = (from: number) => ({
  didParseCell: (d: { column: { index: number }; cell: { styles: { halign?: string } } }) => {
    if (d.column.index >= from) d.cell.styles.halign = 'right'
  },
})

function pdfHeader(doc: jsPDF, title: string, lines: string[], generatedAt: string): void {
  const pageW = doc.internal.pageSize.getWidth()
  doc.setFont('helvetica', 'bold').setFontSize(16).setTextColor(...BRAND).text(title, 14, 16)
  doc.setFont('helvetica', 'normal').setFontSize(10).setTextColor(60)
  lines.forEach((l, i) => doc.text(l, 14, 23 + i * 6))
  doc.text(`Generated: ${fmtDateTime(generatedAt)} IST`, pageW - 14, 23, { align: 'right' })
}

function pdfTiles(doc: jsPDF, tiles: [string, number | string][], y: number): void {
  const pageW = doc.internal.pageSize.getWidth()
  const gap = 4
  const w = (pageW - 28 - gap * (tiles.length - 1)) / tiles.length
  tiles.forEach(([label, value], i) => {
    const x = 14 + i * (w + gap)
    doc.setDrawColor(210).setFillColor(247, 249, 252).roundedRect(x, y, w, 16, 1.5, 1.5, 'FD')
    doc.setFont('helvetica', 'bold').setFontSize(13).setTextColor(...BRAND).text(String(value), x + w / 2, y + 8, { align: 'center' })
    doc.setFont('helvetica', 'normal').setFontSize(7.5).setTextColor(100).text(label, x + w / 2, y + 13.5, { align: 'center' })
  })
}

function pdfPageNumbers(doc: jsPDF): void {
  const pageW = doc.internal.pageSize.getWidth()
  const pages = doc.getNumberOfPages()
  for (let i = 1; i <= pages; i++) {
    doc.setPage(i)
    doc.setFont('helvetica', 'normal').setFontSize(8).setTextColor(130)
    doc.text(`Page ${i} of ${pages}`, pageW - 14, doc.internal.pageSize.getHeight() - 7, { align: 'right' })
  }
}

const lastY = (doc: jsPDF, fallback: number) => (doc as unknown as { lastAutoTable?: { finalY: number } }).lastAutoTable?.finalY ?? fallback
const tableBase = { styles: { fontSize: 8.5, cellPadding: 1.8 }, headStyles: { fillColor: BRAND, textColor: 255, fontSize: 8.5 }, margin: { left: 14, right: 14 } }

// ---------------------------------------------------------------------------------------------
// PDF - per-dealer report (A4 landscape): tiles, By Role (with totals), By Person, Job Cards (capped)
// ---------------------------------------------------------------------------------------------
export function exportDealerRoleReportPdf(r: DealerStageReport): void {
  const doc = new jsPDF({ orientation: 'landscape', unit: 'mm', format: 'a4' })
  pdfHeader(doc, 'Dealer Role Report', [
    `${r.dealer.name}${r.dealer.code ? `  (${r.dealer.code})` : ''}`,
    `Period: ${periodLabel(r)}   ·   Staff: ${r.totals.activeUsers} active / ${r.totals.users} total`,
  ], r.generatedAt)
  pdfTiles(doc, STAGE_COLUMNS.map((s) => [s.label, r.totals[s.key]] as [string, number]), 35)

  doc.setFont('helvetica', 'bold').setFontSize(11).setTextColor(40).text('Job cards by role', 14, 59)
  autoTable(doc, {
    ...tableBase, startY: 62, head: [ROLE_HEAD], body: roleRows(r).map((row) => row.map(String)),
    foot: [roleTotalRow(r).map(String)], footStyles: { fillColor: [232, 238, 247], textColor: 30, fontStyle: 'bold' },
    ...alignRight(1),
  })

  let y = lastY(doc, 62) + 10
  if (y > 170) { doc.addPage(); y = 16 }
  doc.setFont('helvetica', 'bold').setFontSize(11).setTextColor(40).text('Job cards by person', 14, y)
  autoTable(doc, { ...tableBase, startY: y + 3, head: [PERSON_HEAD], body: personRows(r).map((row) => row.map(String)), ...alignRight(4) })

  doc.addPage()
  const shown = Math.min(r.jobCards.length, PDF_JOB_ROW_CAP)
  doc.setFont('helvetica', 'bold').setFontSize(11).setTextColor(40).text('Job card details', 14, 16)
  if (r.jobCards.length > shown || r.jobCardsTruncated) {
    doc.setFont('helvetica', 'normal').setFontSize(8).setTextColor(120)
      .text(`Showing the latest ${shown} job cards - the Excel download has the full list. All counts above are exact.`, 14, 21)
  }
  autoTable(doc, { ...tableBase, startY: 24, head: [JOB_HEAD], body: jobRows(r, PDF_JOB_ROW_CAP).map((row) => row.map(String)), ...alignRight(99) })

  pdfPageNumbers(doc)
  doc.save(`DealerRoleReport_${safeFile(r.dealer.name) || 'Dealer'}_${stamp(r.generatedAt)}.pdf`)
}

// ---------------------------------------------------------------------------------------------
// PDF - dealer-wise summary
// ---------------------------------------------------------------------------------------------
export function exportDealerSummaryPdf(s: DealerStageSummary): void {
  const doc = new jsPDF({ orientation: 'landscape', unit: 'mm', format: 'a4' })
  pdfHeader(doc, 'Dealer-wise Job Card Summary', [`Period: ${periodLabel(s)}`], s.generatedAt)
  pdfTiles(doc, [...SUMMARY_STAGE_COLUMNS.map((c) => [c.label, s.totals[c.key]] as [string, number]), ['Material Transfers', s.totals.materialTransfers], ['Repair Bill (Invoiced)', s.totals.repairBillsBilled ?? 0], ['Proforma', s.totals.repairBillsProforma ?? 0]], 30)
  autoTable(doc, {
    ...tableBase, startY: 54, head: [SUMMARY_HEAD], body: summaryRows(s).map((row) => row.map(String)),
    foot: [summaryTotalRow(s).map(String)], footStyles: { fillColor: [232, 238, 247], textColor: 30, fontStyle: 'bold' },
    ...alignRight(2),
  })
  const y = lastY(doc, 54) + 8
  doc.setFont('helvetica', 'normal').setFontSize(8).setTextColor(110)
  DEFINITION_NOTES.forEach((n, i) => doc.text(n, 14, y + i * 5))
  pdfPageNumbers(doc)
  doc.save(`DealerSummary_${stamp(s.generatedAt)}.pdf`)
}
// ---------------------------------------------------------------------------------------------
// 2026-11-30 - job-card detail download for the all-dealers view (GET /api/dashboard/dealer-stage-report/job-cards):
// "click Job Cards Created, then Download Excel / PDF -> every job card with dealer and work location".
// ---------------------------------------------------------------------------------------------
export interface JobCardListRow {
  id: string
  jobCardNumber: string
  dealerName: string
  dealerCode: string | null
  locationCode: string | null
  locationName: string | null
  createdAt: string
  closedAt: string | null
  status: string
  stage: string | null
  bucket: string
  createdBy: string
  role: string
  designation: string | null
  customerName: string | null
  customerMobile: string | null
  model: string | null
  regNo: string | null
  chassisNo: string | null
  /** 2026-12-01: the job card's Repair Bill (Billed one, else the latest) - null when it has none yet. Amounts include tax. */
  billNumber: string | null
  billStatus: string | null
  partsAmount: number | null
  labourAmount: number | null
  totalAmount: number | null
  parts: string | null
  labour: string | null
}
export interface JobCardList {
  generatedAt: string
  dateFrom: string | null
  dateTo: string | null
  dateBasis: string
  stage: string
  total: number
  truncated: boolean
  rows: JobCardListRow[]
}

const LIST_HEAD = ['Sr', 'Dealer', 'Dealer Code', 'Work Location', 'Location Code', 'Job Card No', 'Created (IST)', 'Stage', 'Status', 'Closed (IST)', 'Created By', 'Role', 'Designation', 'Customer', 'Mobile', 'Model', 'Chassis No', 'Reg No', 'Repair Bill No', 'Bill Status', 'Parts Amount', 'Labour Amount', 'Total Amount', 'Parts Added', 'Labour Added']
const listRows = (l: JobCardList, limit?: number): (string | number)[][] =>
  (limit ? l.rows.slice(0, limit) : l.rows).map((j, i) => [
    i + 1, j.dealerName, j.dealerCode ?? '-', j.locationName ?? '-', j.locationCode ?? '-', j.jobCardNumber, fmtDateTime(j.createdAt), j.stage ?? '-', j.status,
    fmtDateTime(j.closedAt), j.createdBy, j.role, j.designation ?? '-', j.customerName ?? '-', j.customerMobile ?? '-', j.model ?? '-', j.chassisNo ?? '-', j.regNo ?? '-',
    j.billNumber ?? '', j.billStatus ?? '', j.partsAmount ?? '', j.labourAmount ?? '', j.totalAmount ?? '', j.parts ?? '', j.labour ?? '',
  ])

/** Excel: "Job Cards" sheet (one row per job card, dealer + work location first) plus the dealer-wise counts when the summary is at hand. */
export function exportJobCardListExcel(l: JobCardList, stageLabel: string, summary?: DealerStageSummary | null): void {
  const wb = XLSX.utils.book_new()
  addSheet(wb, 'Job Cards', [
    [`${stageLabel} - job cards`],
    ['Period', periodLabel(l)],
    ['Generated (IST)', fmtDateTime(l.generatedAt)],
    ['Total job cards', l.total],
    ...(l.truncated ? [[`Limited to the latest ${l.rows.length} rows; the total above is exact.`]] : []),
    [],
    LIST_HEAD,
    ...listRows(l),
  ], [6, 40, 12, 40, 14, 24, 18, 22, 14, 18, 24, 18, 18, 28, 14, 30, 22, 16, 26, 12, 14, 14, 14, 70, 60])
  if (summary) {
    addSheet(wb, 'Dealer Summary', [SUMMARY_HEAD, ...summaryRows(summary), summaryTotalRow(summary)], [46, 12, 10, 8, 12, 18, 10, 8, 8, 11, 18, 13])
  }
  XLSX.writeFile(wb, `JobCards_${safeFile(stageLabel) || 'Report'}_${stamp(l.generatedAt)}.xlsx`)
}

/** PDF (A4 landscape): the same rows, capped like the other PDFs - the Excel has the full list. */
export function exportJobCardListPdf(l: JobCardList, stageLabel: string): void {
  const doc = new jsPDF({ orientation: 'landscape', unit: 'mm', format: 'a4' })
  pdfHeader(doc, `${stageLabel} - job cards`, [`Period: ${periodLabel(l)}   ·   Total: ${l.total}`], l.generatedAt)
  const shown = Math.min(l.rows.length, PDF_JOB_ROW_CAP)
  if (l.rows.length > shown || l.truncated) {
    doc.setFont('helvetica', 'normal').setFontSize(8).setTextColor(120)
      .text(`Showing the latest ${shown} job cards - the Excel download has the full list.`, 14, 35)
  }
  // Customer mobile, model, the parts / labour lists and the bill split are left out of the PDF to keep it readable (only Total Amount is kept); they are in the Excel.
  const keep = [0, 1, 3, 5, 6, 7, 8, 10, 12, 13, 16, 17, 22]
  autoTable(doc, {
    ...tableBase, startY: 38, styles: { fontSize: 7, cellPadding: 1.4 },
    head: [keep.map((i) => LIST_HEAD[i])],
    body: listRows(l, PDF_JOB_ROW_CAP).map((row) => keep.map((i) => (i === 22 && typeof row[i] === 'number' ? (row[i] as number).toFixed(2) : String(row[i])))),
  })
  pdfPageNumbers(doc)
  doc.save(`JobCards_${safeFile(stageLabel) || 'Report'}_${stamp(l.generatedAt)}.pdf`)
}

// ---------------------------------------------------------------------------------------------
// 2026-12-03 - item-line detail of the Material Transfers / Repair Bills cards (GET /api/dashboard/dealer-stage-report/doc-lines):
// "download the whole report in detail - JC, item, labour, qty, MRP, rate, all columns" so it can be shared with the other DMS.
// ---------------------------------------------------------------------------------------------
export interface DocLine {
  docId: string
  docType: string
  dealerName: string
  dealerCode: string | null
  location: string | null
  docNumber: string
  docDate: string
  docStatus: string
  docSubType: string | null
  partyName: string | null
  jobCardNo: string | null
  /** 2026-12-16: the job card's created time (UTC from the API; shown in IST). */
  jobCardCreatedAt?: string | null
  regNo: string | null
  chassisNo: string | null
  model: string | null
  lineNo: number
  itemType: string
  itemCode: string
  itemDescription: string
  hsn: string | null
  issueType: string | null
  qty: number
  mrp: number | null
  rate: number
  discountType: string | null
  discountValue: number | null
  taxable: number | null
  cgstPct: number | null
  sgstPct: number | null
  igstPct: number | null
  cgstAmt: number | null
  sgstAmt: number | null
  igstAmt: number | null
  lineTotal: number
  docTotal: number
  billDiscount: number | null
  createdBy: string | null
  createdAt: string
  technician: string | null
  serialNo: string | null
  insuranceCompany: string | null
  remarks: string | null
}
export interface DocLineList {
  generatedAt: string
  kind: 'materialTransfers' | 'repairBills'
  dateFrom: string | null
  dateTo: string | null
  totalDocs: number
  shownDocs: number
  totalLines: number
  truncated: boolean
  lines: DocLine[]
}

const n2 = (v: number | null | undefined): number | string => (v === null || v === undefined ? '' : Math.round(v * 100) / 100)
const dashed = (v: string | null | undefined): string => (v && v.trim() ? v : '-')

const DOC_HEAD_MT = ['Sr', 'Dealer', 'Dealer Code', 'Work Location', 'Transfer No', 'Date', 'Type', 'Status', 'Party', 'Job Card No', 'Job Card Created (IST)', 'Reg No', 'Chassis No', 'Model', 'Line', 'Item Type',
  'Item Code', 'Description', 'HSN', 'Issue Type', 'Qty', 'MRP', 'Rate', 'Amount', 'Serial No', 'Technician', 'Transfer Total', 'Created By', 'Created (IST)', 'Remarks']
const DOC_HEAD_RB = ['Sr', 'Dealer', 'Dealer Code', 'Work Location', 'Bill No', 'Date', 'Bill Type', 'Status', 'Party', 'Job Card No', 'Job Card Created (IST)', 'Reg No', 'Chassis No', 'Model', 'Line', 'Item Type',
  'Item Code', 'Description', 'HSN', 'Issue Type', 'Qty', 'Rate', 'Discount Type', 'Discount', 'Taxable', 'CGST %', 'SGST %', 'IGST %', 'CGST Amt', 'SGST Amt', 'IGST Amt', 'Line Total',
  'Bill Discount', 'Bill Total', 'Insurance Company', 'Created By', 'Created (IST)', 'Remarks']
const DOC_WIDTHS_MT = [6, 38, 12, 40, 22, 12, 10, 12, 30, 24, 18, 14, 22, 26, 6, 9, 16, 40, 12, 12, 8, 10, 10, 12, 16, 20, 14, 22, 18, 30]
const DOC_WIDTHS_RB = [6, 38, 12, 40, 24, 12, 14, 12, 30, 24, 18, 14, 22, 26, 6, 9, 16, 40, 12, 12, 8, 10, 12, 10, 11, 8, 8, 8, 11, 11, 11, 12, 12, 12, 30, 22, 18, 30]

const docLineRows = (l: DocLineList, limit?: number): (string | number)[][] =>
  (limit ? l.lines.slice(0, limit) : l.lines).map((x, i) => l.kind === 'repairBills'
    ? [i + 1, x.dealerName, dashed(x.dealerCode), dashed(x.location), x.docNumber, fmtDateOnly(x.docDate), dashed(x.docSubType), x.docStatus, dashed(x.partyName), dashed(x.jobCardNo), x.jobCardCreatedAt ? fmtDateTime(x.jobCardCreatedAt) : '-', dashed(x.regNo),
      dashed(x.chassisNo), dashed(x.model), x.lineNo, x.itemType, x.itemCode, x.itemDescription, dashed(x.hsn), dashed(x.issueType), n2(x.qty), n2(x.rate), dashed(x.discountType), n2(x.discountValue),
      n2(x.taxable), n2(x.cgstPct), n2(x.sgstPct), n2(x.igstPct), n2(x.cgstAmt), n2(x.sgstAmt), n2(x.igstAmt), n2(x.lineTotal), n2(x.billDiscount), n2(x.docTotal), dashed(x.insuranceCompany),
      dashed(x.createdBy), fmtDateTime(x.createdAt), dashed(x.remarks)]
    : [i + 1, x.dealerName, dashed(x.dealerCode), dashed(x.location), x.docNumber, fmtDateOnly(x.docDate), dashed(x.docSubType), x.docStatus, dashed(x.partyName), dashed(x.jobCardNo), x.jobCardCreatedAt ? fmtDateTime(x.jobCardCreatedAt) : '-', dashed(x.regNo),
      dashed(x.chassisNo), dashed(x.model), x.lineNo, x.itemType, x.itemCode, x.itemDescription, dashed(x.hsn), dashed(x.issueType), n2(x.qty), n2(x.mrp), n2(x.rate), n2(x.lineTotal),
      dashed(x.serialNo), dashed(x.technician), n2(x.docTotal), dashed(x.createdBy), fmtDateTime(x.createdAt), dashed(x.remarks)])

/** One row per document (the line rows folded back together). */
function docSummaryRows(l: DocLineList): (string | number)[][] {
  const order: string[] = []
  const byDoc = new Map<string, { first: DocLine; lines: number; partQty: number; labourLines: number }>()
  for (const x of l.lines) {
    let g = byDoc.get(x.docId)
    if (!g) { g = { first: x, lines: 0, partQty: 0, labourLines: 0 }; byDoc.set(x.docId, g); order.push(x.docId) }
    if (x.lineNo > 0) {
      g.lines += 1
      if (x.itemType === 'Part') g.partQty += x.qty
      if (x.itemType === 'Labour') g.labourLines += 1
    }
  }
  return order.map((id, i) => {
    const g = byDoc.get(id)!
    const x = g.first
    return [i + 1, x.dealerName, dashed(x.location), x.docNumber, fmtDateOnly(x.docDate), dashed(x.docSubType), x.docStatus, dashed(x.partyName), dashed(x.jobCardNo), dashed(x.regNo), dashed(x.chassisNo),
      g.lines, n2(g.partQty), g.labourLines, n2(x.docTotal), dashed(x.createdBy)]
  })
}
const DOC_SUMMARY_HEAD = ['Sr', 'Dealer', 'Work Location', 'Document No', 'Date', 'Type', 'Status', 'Party', 'Job Card No', 'Reg No', 'Chassis No', 'Item Lines', 'Parts Qty', 'Labour Lines', 'Total', 'Created By']

/** Material Transfer: net part quantity issued per dealer + location + part (Issue minus Return, cancelled transfers left out) - what stock must be reduced by in the other DMS. */
function mtPartSummaryRows(l: DocLineList): (string | number)[][] {
  const m = new Map<string, { x: DocLine; issue: number; ret: number; docs: Set<string>; last: string }>()
  for (const x of l.lines) {
    if (x.lineNo === 0 || x.itemType !== 'Part' || x.docStatus === 'Cancelled') continue
    const key = `${x.dealerName}|${x.location ?? ''}|${x.itemCode}`
    let g = m.get(key)
    if (!g) { g = { x, issue: 0, ret: 0, docs: new Set(), last: x.docDate }; m.set(key, g) }
    if (x.docSubType === 'Return') g.ret += x.qty; else g.issue += x.qty
    g.docs.add(x.docId)
    if (x.docDate > g.last) g.last = x.docDate
  }
  return [...m.values()]
    .sort((a, b) => a.x.dealerName.localeCompare(b.x.dealerName) || (a.x.location ?? '').localeCompare(b.x.location ?? '') || a.x.itemCode.localeCompare(b.x.itemCode))
    .map((g, i) => [i + 1, g.x.dealerName, dashed(g.x.location), g.x.itemCode, g.x.itemDescription, dashed(g.x.hsn), n2(g.issue), n2(g.ret), n2(g.issue - g.ret), g.docs.size, fmtDateOnly(g.last)])
}
const MT_PART_SUMMARY_HEAD = ['Sr', 'Dealer', 'Work Location', 'Item Code', 'Description', 'HSN', 'Issued Qty', 'Returned Qty', 'Net Qty Used', 'No. of Transfers', 'Last Transfer Date']

/** Repair Bill: item-wise totals of the INVOICED (Billed) bills per dealer + location + item. */
function rbItemSummaryRows(l: DocLineList): (string | number)[][] {
  const m = new Map<string, { x: DocLine; qty: number; taxable: number; total: number; docs: Set<string> }>()
  for (const x of l.lines) {
    if (x.lineNo === 0 || x.docStatus !== 'Billed') continue
    const key = `${x.dealerName}|${x.location ?? ''}|${x.itemType}|${x.itemCode}`
    let g = m.get(key)
    if (!g) { g = { x, qty: 0, taxable: 0, total: 0, docs: new Set() }; m.set(key, g) }
    g.qty += x.qty; g.taxable += x.taxable ?? 0; g.total += x.lineTotal; g.docs.add(x.docId)
  }
  return [...m.values()]
    .sort((a, b) => a.x.dealerName.localeCompare(b.x.dealerName) || (a.x.location ?? '').localeCompare(b.x.location ?? '') || a.x.itemType.localeCompare(b.x.itemType) || a.x.itemCode.localeCompare(b.x.itemCode))
    .map((g, i) => [i + 1, g.x.dealerName, dashed(g.x.location), g.x.itemType, g.x.itemCode, g.x.itemDescription, dashed(g.x.hsn), n2(g.qty), n2(g.taxable), n2(g.total), g.docs.size])
}
const RB_ITEM_SUMMARY_HEAD = ['Sr', 'Dealer', 'Work Location', 'Item Type', 'Item Code', 'Description', 'HSN', 'Qty', 'Taxable', 'Total', 'No. of Invoices']

/** Excel: ONE sheet, "Line Items" (one row per part / labour line, with the Job Card No and its created date). */
export function exportDocLinesExcel(l: DocLineList, label: string): void {
  const isRb = l.kind === 'repairBills'
  const wb = XLSX.utils.book_new()
  addSheet(wb, 'Line Items', [
    [`${label} - item lines`],
    ['Period', periodLabel(l)],
    ['Generated (IST)', fmtDateTime(l.generatedAt)],
    ['Documents', `${l.shownDocs} of ${l.totalDocs}`],
    ['Item lines', l.totalLines],
    ...(l.truncated ? [['Limited to the latest documents; the numbers above show how many were included.']] : []),
    isRb ? ['Amounts include tax, as on the invoice (Line Total = taxable + CGST + SGST / IGST).'] : ['Material Transfer amounts are excluding GST - the Material Transfer does not store tax.'],
    [],
    isRb ? DOC_HEAD_RB : DOC_HEAD_MT,
    ...docLineRows(l),
  ], isRb ? DOC_WIDTHS_RB : DOC_WIDTHS_MT)
  // 2026-12-16 ("unwanted worksheet not add in excel, only main excel file is ok"): the extra Documents / Summary sheets are no longer written - only the main Line Items sheet.
  XLSX.writeFile(wb, `${safeFile(label) || 'Report'}_ItemLines_${stamp(l.generatedAt)}.xlsx`)
}

/** PDF (A4 landscape): a readable subset of the same rows, capped like the other PDFs - the Excel has everything. */
export function exportDocLinesPdf(l: DocLineList, label: string): void {
  const doc = new jsPDF({ orientation: 'landscape', unit: 'mm', format: 'a4' })
  pdfHeader(doc, `${label} - item lines`, [`Period: ${periodLabel(l)}   ·   Documents: ${l.shownDocs} of ${l.totalDocs}   ·   Item lines: ${l.totalLines}`], l.generatedAt)
  const shown = Math.min(l.lines.length, PDF_JOB_ROW_CAP)
  if (l.lines.length > shown) {
    doc.setFont('helvetica', 'normal').setFontSize(8).setTextColor(120)
      .text(`Showing the latest ${shown} item lines - the Excel download has the full list.`, 14, 35)
  }
  const isRb = l.kind === 'repairBills'
  const head = isRb ? DOC_HEAD_RB : DOC_HEAD_MT
  // Dealer, Work Location, Doc No, Date, Status, Job Card No, Job Card Created, Item Code, Description, Qty, Rate, Line total
  const keep = isRb ? [1, 3, 4, 5, 7, 9, 10, 16, 17, 20, 21, 31] : [1, 3, 4, 5, 7, 9, 10, 16, 17, 20, 22, 23]
  autoTable(doc, {
    ...tableBase, startY: 38, styles: { fontSize: 7, cellPadding: 1.4 },
    head: [keep.map((i) => head[i])],
    body: docLineRows(l, PDF_JOB_ROW_CAP).map((row) => keep.map((i) => String(row[i]))),
  })
  pdfPageNumbers(doc)
  doc.save(`${safeFile(label) || 'Report'}_ItemLines_${stamp(l.generatedAt)}.pdf`)
}
