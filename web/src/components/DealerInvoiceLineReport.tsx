// web\src\components\DealerInvoiceLineReport.tsx   (NEW FILE)
// 2026-12-11 (Open Point 9 - "Reports for Dealer Invoice - Line Item Wise", on /dashboard for every role): one row per invoice line.
// The server decides what the caller may see (GET /api/repair-bill-docs/line-items): CorporateAdmin / SystemAdmin = every dealer and location, everyone else = own dealer and Work Area locations.
import { useCallback, useEffect, useState, type CSSProperties } from 'react'
import { useNavigate } from 'react-router-dom'
import { staffApi } from '../api/client'
import { useStaffAuth } from '../auth/StaffAuthContext'
import { exportReportToExcel, type ReportColumn } from '../lib/exportReport'

interface LineRow {
  invoiceNo: string; invoiceDate: string; status: string; dealerCode?: string | null; dealerName?: string | null; location?: string | null; locationName?: string | null
  jobCardNo?: string | null; party?: string | null; regNo?: string | null; chassisNo?: string | null; billType?: string | null
  itemType: string; itemCode: string; description: string; hsn?: string | null; issueType?: string | null; qty: number; rate: number
  discountType?: string | null; discountValue: number; taxable: number; cgstPct: number; cgst: number; sgstPct: number; sgst: number
  igstPct: number; igst: number; lineTotal: number; invoiceTotal: number
}

const pad = (n: number) => String(n).padStart(2, '0')
const isoDay = (d: Date) => `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`
const ddmmyyyy = (iso: string) => { const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(iso ?? ''); return m ? `${m[3]}.${m[2]}.${m[1]}` : iso }
const inr0 = (n: number) => '₹' + n.toLocaleString('en-IN', { maximumFractionDigits: 0 })
const num0 = (n: number) => n.toLocaleString('en-IN')
/** Indian financial year start (1 April) of the year that contains today. */
const fyStart = (d: Date) => new Date(d.getMonth() >= 3 ? d.getFullYear() : d.getFullYear() - 1, 3, 1)
interface Summary { invoices: number; lines: number; taxable: number; tax: number; total: number; dealers?: { id: string; code: string; name: string }[] | null; locations: ({ code: string; name?: string | null } | string)[] }

const COLUMNS: ReportColumn<LineRow>[] = [
  { header: 'Invoice No', value: (r) => r.invoiceNo },
  { header: 'Invoice Date', value: (r) => ddmmyyyy(r.invoiceDate) },
  { header: 'Status', value: (r) => r.status },
  { header: 'Dealer Code', value: (r) => r.dealerCode ?? '' },
  { header: 'Dealer Name', value: (r) => r.dealerName ?? '' },
  { header: 'Location Code', value: (r) => r.location ?? '' },
  { header: 'Location Name', value: (r) => r.locationName ?? '' },
  { header: 'Job Card No', value: (r) => r.jobCardNo ?? '' },
  { header: 'Customer / Party', value: (r) => r.party ?? '' },
  { header: 'Reg No', value: (r) => r.regNo ?? '' },
  { header: 'Chassis No', value: (r) => r.chassisNo ?? '' },
  { header: 'Bill Type', value: (r) => r.billType ?? '' },
  { header: 'Item Type', value: (r) => r.itemType },
  { header: 'Item Code', value: (r) => r.itemCode },
  { header: 'Description', value: (r) => r.description },
  { header: 'HSN', value: (r) => r.hsn ?? '' },
  { header: 'Issue Type', value: (r) => r.issueType ?? '' },
  { header: 'Qty', value: (r) => r.qty },
  { header: 'Rate', value: (r) => r.rate },
  { header: 'Discount Type', value: (r) => r.discountType ?? '' },
  { header: 'Discount Value', value: (r) => r.discountValue },
  { header: 'Taxable Amount', value: (r) => r.taxable },
  { header: 'CGST %', value: (r) => r.cgstPct },
  { header: 'CGST Amt', value: (r) => r.cgst },
  { header: 'SGST %', value: (r) => r.sgstPct },
  { header: 'SGST Amt', value: (r) => r.sgst },
  { header: 'IGST %', value: (r) => r.igstPct },
  { header: 'IGST Amt', value: (r) => r.igst },
  { header: 'Line Total', value: (r) => r.lineTotal },
  { header: 'Invoice Total', value: (r) => r.invoiceTotal },
]

export function DealerInvoiceLineReport() {
  const today = new Date()
  // 2026-12-11: default period = the current financial year, 1 April to today (change From / To to look at any other period of up to 1 year).
  const [from, setFrom] = useState(isoDay(fyStart(today)))
  const [to, setTo] = useState(isoDay(today))
  const [status, setStatus] = useState('Billed')
  const [location, setLocation] = useState('')
  const navigate = useNavigate()
  const { hasRole } = useStaffAuth()
  const isOrgWide = hasRole('CorporateAdmin', 'SystemAdmin')
  const [dealerId, setDealerId] = useState('')   // main location = dealer (head office only)
  // location code -> name from the dealer-locations list (already deployed), so the dropdown and the Excel show names whatever the summary call returns.
  const [locNames, setLocNames] = useState<Record<string, string>>({})
  useEffect(() => {
    staffApi.get<{ locCode: string; locName?: string | null }[]>('/api/dealer-locations', { params: { includeInactive: true } })
      .then(({ data }) => { const m: Record<string, string> = {}; for (const l of Array.isArray(data) ? data : []) if (l.locName && l.locName !== l.locCode) m[l.locCode.toUpperCase()] = l.locName; setLocNames(m) })
      .catch(() => { /* names are optional - the dropdown falls back to the code */ })
  }, [])
  const [summary, setSummary] = useState<Summary | null>(null)
  const [loading, setLoading] = useState(false)
  const [downloading, setDownloading] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const fail = (e: unknown) => {
    const r = (e as { response?: { status?: number; data?: { message?: string } } })?.response
    const hint = r?.status === 404 || r?.status === 405
      ? ' (HTTP ' + r.status + ' - the API does not have this report yet; deploy / restart the latest API build.)'
      : r?.status ? ' (HTTP ' + r.status + ')' : ' (the API could not be reached)'
    setError(r?.data?.message ?? 'Could not load the report.' + hint)
  }

  const load = useCallback(async () => {
    if (!from || !to) return
    setLoading(true); setError(null)
    try {
      const { data } = await staffApi.get<Summary>('/api/repair-bill-docs/line-items/summary', { params: { dateFrom: from, dateTo: to, status, locationCode: location || undefined, dealerId: dealerId || undefined } })
      setSummary(data)
    } catch (e) { setSummary(null); fail(e) } finally { setLoading(false) }
  }, [from, to, status, location, dealerId])
  useEffect(() => { void load() }, [load])

  const download = async () => {
    setDownloading(true); setError(null)
    try {
      const { data } = await staffApi.get<LineRow[]>('/api/repair-bill-docs/line-items', { params: { dateFrom: from, dateTo: to, status, locationCode: location || undefined, dealerId: dealerId || undefined } })
      if (!data.length) { setError('No invoice lines in this period.'); return }
      exportReportToExcel(`Dealer_Invoice_LineItems_${from}_to_${to}${dealerId ? '_' + (summary?.dealers?.find((d) => d.id === dealerId)?.code ?? 'dealer') : ''}${location ? '_' + location : ''}`, COLUMNS, data.map((r) => ({ ...r, locationName: r.locationName || nameFor(r.location ?? '') || null })))
    } catch (e) { fail(e) } finally { setDownloading(false) }
  }

  const tiles: { icon: string; label: string; value: string; tone: number; go: string; onClick: () => void }[] = [
    { icon: '🧾', label: 'Invoices', value: summary ? num0(summary.invoices) : '…', tone: 1, go: 'View invoices →', onClick: () => navigate('/repair-bill-list') },
    { icon: '📋', label: 'Invoice Lines', value: summary ? num0(summary.lines) : '…', tone: 2, go: 'Download Excel →', onClick: () => void download() },
    { icon: '💰', label: 'Taxable Amount', value: summary ? inr0(summary.taxable) : '…', tone: 3, go: 'Download Excel →', onClick: () => void download() },
    { icon: '🏷️', label: 'GST Amount', value: summary ? inr0(summary.tax) : '…', tone: 4, go: 'Download Excel →', onClick: () => void download() },
    { icon: '📈', label: 'Invoice Value', value: summary ? inr0(summary.total) : '…', tone: 5, go: 'Download Excel →', onClick: () => void download() },
  ]
  const locations = (summary?.locations ?? []).map((l) => (typeof l === 'string' ? { code: l, name: null } : l))
  const nameFor = (code: string, fromApi?: string | null) => locNames[code.toUpperCase()] ?? fromApi ?? ''

  return (
    <section>
      <div className="dsh-sec-head"><div><h3>Dealer Invoice - Line Item Wise</h3><p>Every part and labour line of your invoices, for the locations you have access to. Default period: this financial year, 1 April to today.</p></div></div>
      <div className="dsh-panel" style={{ marginBottom: 16 }}>
        <div className="dsh-rep-head">
          <div className="dsh-rep-bar">
            <label className="dsh-rep-field">From<input type="date" value={from} max={to} onChange={(e) => setFrom(e.target.value)} /></label>
            <label className="dsh-rep-field">To<input type="date" value={to} min={from} onChange={(e) => setTo(e.target.value)} /></label>
            <label className="dsh-rep-field">Invoice status
              <select value={status} onChange={(e) => setStatus(e.target.value)}>
                <option value="Billed">Billed (invoiced)</option><option value="Performa">Proforma</option><option value="All">All</option>
              </select>
            </label>
            {isOrgWide && (
              <label className="dsh-rep-field">Main location (dealer)
                <select value={dealerId} onChange={(e) => { setDealerId(e.target.value); setLocation('') }}>
                  <option value="">All dealers</option>
                  {(summary?.dealers ?? []).map((d) => <option key={d.id} value={d.id}>{d.name} ({d.code})</option>)}
                </select>
              </label>
            )}
            {(locations.length > 1 || location) && (
              <label className="dsh-rep-field">{isOrgWide ? 'Sub location' : 'Location'}
                <select value={location} onChange={(e) => setLocation(e.target.value)}>
                  <option value="">All locations</option>
                  {locations.map((l) => { const nm = nameFor(l.code, l.name); return <option key={l.code} value={l.code}>{nm ? `${nm} (${l.code})` : l.code}</option> })}
                </select>
              </label>
            )}
            <button type="button" className="dsh-rep-btn" onClick={() => void load()} disabled={loading}>{loading ? 'Loading…' : '↻ Refresh'}</button>
          </div>
          <button type="button" className="dsh-rep-btn primary" onClick={() => void download()} disabled={downloading || !summary || summary.lines === 0}>
            {downloading ? 'Preparing…' : '⬇ Download Excel'}
          </button>
        </div>
        {error && <div className="dsh-rep-error">{error}</div>}
        {summary && !error && summary.lines === 0 && <div className="dsh-rep-note">No invoice lines in this period.</div>}
      </div>
      <div className="dsh-kpis">
        {tiles.map((t, i) => (
          <div key={t.label} role="button" tabIndex={0} className={`dsh-kpi dsh-t${t.tone}`} style={{ ['--i' as string]: i, cursor: 'pointer' } as CSSProperties}
            onClick={t.onClick} onKeyDown={(e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); t.onClick() } }} title={t.go}>
            <div className="dsh-kpi-top"><span className="dsh-icon" aria-hidden="true">{t.icon}</span></div>
            <div className="dsh-kpi-value" style={{ fontSize: t.value.length > 11 ? 26 : undefined }}>{t.value}</div>
            <div className="dsh-kpi-label">{t.label}</div>
            <div className="dsh-kpi-go">{t.go}</div>
          </div>
        ))}
      </div>
    </section>
  )
}
