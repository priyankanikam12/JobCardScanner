// web\src\components\StockTransferPanel.tsx  (NEW, 2026-12-04)
// "in /part-upload add stock transfer from 1 location to another - DealerAdmin, only within the locations they have; Date default today".
// Moves parts between two locations of the SAME dealer (POST /api/part-uploads/transfers - see PartStockTransferController). The server re-checks everything (dealer, Work Area, active
// destination, stock available); this panel only makes the right choices easy: the From list may include an inactive location (stock can be moved OUT of a closing location), the To list never does.
import { useEffect, useState } from 'react'
import { staffApi } from '../api/client'
import type { PartUpload } from '../types'
import '../pages/staff/PartUploadPage.css'

export interface TransferLocation { locCode: string; locName: string; isActive: boolean }
interface Line { partNo: string; description: string | null; balQty: number; qty: string }

const todayLocal = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}` }
const fmt = (v: number) => v.toLocaleString('en-IN', { maximumFractionDigits: 2 })

interface Props {
  locations: TransferLocation[]          // every location this login may use (active and inactive)
  initialFrom?: string
  initialPart?: PartUpload | null
  onClose: () => void
  dealerId?: string                      // CorporateAdmin / SystemAdmin: the dealer whose stock is moved
  onDone: () => void                     // reload the stock grid + transfer list
}

export function StockTransferPanel({ locations, initialFrom, initialPart, onClose, onDone, dealerId }: Props) {
  const fromOptions = locations
  const toOptions = locations.filter((l) => l.isActive)
  const [from, setFrom] = useState(initialFrom ?? '')
  const [to, setTo] = useState('')
  const [date, setDate] = useState(todayLocal())
  const [remarks, setRemarks] = useState('')
  const [lines, setLines] = useState<Line[]>(() => initialPart && (initialPart.balQty ?? 0) > 0
    ? [{ partNo: initialPart.partNo, description: initialPart.description, balQty: initialPart.balQty ?? 0, qty: '1' }] : [])
  const [term, setTerm] = useState('')
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [done, setDone] = useState<string | null>(null)

  // 2026-12-05 ("all stock shown from location"): load ALL stock of the From location (parts with balance > 0); the box below only filters that list.
  const [stock, setStock] = useState<PartUpload[]>([])
  const [loadingStock, setLoadingStock] = useState(false)
  useEffect(() => {
    if (!from) { setStock([]); return }
    let alive = true
    setLoadingStock(true)
    staffApi.get<PartUpload[]>('/api/part-uploads', { params: { locationCode: from, dealerId: dealerId || undefined } })
      .then(({ data }) => { if (alive) setStock((Array.isArray(data) ? data : []).filter((r) => (r.balQty ?? 0) > 0)) })
      .catch(() => { if (alive) setStock([]) })
      .finally(() => { if (alive) setLoadingStock(false) })
    return () => { alive = false }
  }, [from, dealerId])
  const shown = stock.filter((r) => { const t = term.trim().toLowerCase(); return !t || r.partNo.toLowerCase().includes(t) || (r.description ?? '').toLowerCase().includes(t) })
  const [pg, setPg] = useState(0)
  const PAGE = 50
  useEffect(() => { setPg(0) }, [term, from])
  const pageCount = Math.max(1, Math.ceil(shown.length / PAGE))
  const pageRows = shown.slice(pg * PAGE, pg * PAGE + PAGE)
  const isAdded = (partNo: string) => lines.some((l) => l.partNo.toLowerCase() === partNo.toLowerCase())
  const lineOf = (p: PartUpload): Line => ({ partNo: p.partNo, description: p.description, balQty: p.balQty ?? 0, qty: String(p.balQty ?? 0) })
  // 2026-12-05 ("add all checkbox to select everything in 1 click"): the checkbox adds a part with its full available qty (edit the qty below); the header checkbox selects / clears EVERY part matching the filter, not just this page.
  const allSelected = shown.length > 0 && shown.every((r) => isAdded(r.partNo))
  const toggleOne = (r: PartUpload) => setLines((prev) => isAdded(r.partNo) ? prev.filter((l) => l.partNo.toLowerCase() !== r.partNo.toLowerCase()) : [...prev, lineOf(r)])
  const toggleAll = () => setLines((prev) => {
    if (allSelected) { const drop = new Set(shown.map((r) => r.partNo.toLowerCase())); return prev.filter((l) => !drop.has(l.partNo.toLowerCase())) }
    const have = new Set(prev.map((l) => l.partNo.toLowerCase()))
    return [...prev, ...shown.filter((r) => !have.has(r.partNo.toLowerCase())).map(lineOf)]
  })

  const addLine = (p: PartUpload) => {
    setLines((prev) => prev.some((l) => l.partNo.toLowerCase() === p.partNo.toLowerCase())
      ? prev : [...prev, { partNo: p.partNo, description: p.description, balQty: p.balQty ?? 0, qty: '1' }])
  }
  const changeFrom = (v: string) => { setFrom(v); setLines([]); setTerm(''); if (v === to) setTo('') }
  const lineBad = (l: Line) => { const q = Number(l.qty); return !(q > 0) || q > l.balQty + 0.0001 }
  const canSave = !!from && !!to && from !== to && !!date && lines.length > 0 && lines.every((l) => !lineBad(l)) && !saving
  const totalQty = lines.reduce((s, l) => s + (Number(l.qty) || 0), 0)

  const save = () => {
    setSaving(true); setError(null)
    staffApi.post<{ transferNo: string; totalLines: number; totalQty: number }>('/api/part-uploads/transfers', {
      dealerId: dealerId || undefined, fromLocationCode: from, toLocationCode: to, transferDate: date, remarks: remarks.trim() || null,
      lines: lines.map((l) => ({ partNo: l.partNo, qty: Number(l.qty) })),
    })
      .then(({ data }) => { setDone(`Transfer ${data.transferNo} saved - ${data.totalLines} part(s), ${fmt(data.totalQty)} qty moved.`); setLines([]); onDone() })
      .catch((err) => setError(err?.response?.data?.message ?? 'Transfer failed - nothing was moved.'))
      .finally(() => setSaving(false))
  }

  const nameOf = (code: string) => locations.find((l) => l.locCode === code)?.locName ?? code

  return (
    <div className="card pu-panel">
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <h3 style={{ margin: 0 }}>⇄ Stock Transfer <span className="muted" style={{ fontSize: 13, fontWeight: 400 }}>between your locations</span></h3>
        <button className="btn btn-sm" onClick={onClose}>Close</button>
      </div>
      <div className="form-row" style={{ marginTop: 10 }}>
        <div className="field">
          <label>From location *</label>
          <select value={from} onChange={(e) => changeFrom(e.target.value)} disabled={saving}>
            <option value="">— select —</option>
            {fromOptions.map((l) => <option key={l.locCode} value={l.locCode}>{l.locName} ({l.locCode}){l.isActive ? '' : ' - inactive'}</option>)}
          </select>
        </div>
        <div className="field">
          <label>To location * <span className="muted" style={{ fontWeight: 400 }}>(active only)</span></label>
          <select value={to} onChange={(e) => setTo(e.target.value)} disabled={saving || !from}>
            <option value="">— select —</option>
            {toOptions.filter((l) => l.locCode !== from).map((l) => <option key={l.locCode} value={l.locCode}>{l.locName} ({l.locCode})</option>)}
          </select>
        </div>
        <div className="field">
          <label>Date *</label>
          <input type="date" value={date} max={todayLocal()} onChange={(e) => setDate(e.target.value)} disabled={saving} />
        </div>
        <div className="field" style={{ flex: 2 }}>
          <label>Remarks</label>
          <input value={remarks} maxLength={300} onChange={(e) => setRemarks(e.target.value)} placeholder="Optional" disabled={saving} />
        </div>
      </div>

      <div className="field" style={{ marginTop: 6 }}>
        <label>Stock at {from ? nameOf(from) : 'the From location'} <span className="muted" style={{ fontWeight: 400 }}>{from ? `(${stock.length} part(s) with stock)` : ''}</span></label>
        <input value={term} onChange={(e) => setTerm(e.target.value)} disabled={!from || saving}
          placeholder={from ? 'Filter by Part No or description' : 'Select the From location first'} />
        {from && (
          <div style={{ marginTop: 6, border: '1px solid #e3e8ef', borderRadius: 10, overflow: 'hidden' }}>
            <table>
              <thead><tr>
                <th style={{ width: 40 }}><input type="checkbox" checked={allSelected} onChange={toggleAll} disabled={saving || shown.length === 0} title={allSelected ? 'Clear all' : `Select all ${shown.length} part(s)`} /></th>
                <th>Part No</th><th>Description</th><th className="text-end">Available</th>
              </tr></thead>
              <tbody>
                {loadingStock && <tr><td colSpan={4} className="muted" style={{ textAlign: 'center' }}>Loading stock…</td></tr>}
                {!loadingStock && shown.length === 0 && <tr><td colSpan={4} className="muted" style={{ textAlign: 'center' }}>No stock found at this location.</td></tr>}
                {pageRows.map((r) => (
                  <tr key={r.id} onClick={() => !saving && toggleOne(r)} style={{ cursor: 'pointer', background: isAdded(r.partNo) ? '#eef6ff' : undefined }}>
                    <td><input type="checkbox" checked={isAdded(r.partNo)} onChange={() => toggleOne(r)} onClick={(e) => e.stopPropagation()} disabled={saving} /></td>
                    <td>{r.partNo}</td><td>{r.description ?? '—'}</td><td className="text-end">{fmt(r.balQty ?? 0)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, padding: '8px 12px', background: '#f8fafc', flexWrap: 'wrap' }}>
              <span className="muted">{shown.length} part(s) · {lines.length} selected</span>
              <span style={{ display: 'flex', gap: 6, alignItems: 'center' }}>
                <button type="button" className="btn btn-sm" disabled={pg === 0} onClick={() => setPg(pg - 1)}>‹ Prev</button>
                <span className="muted">Page {pg + 1} / {pageCount}</span>
                <button type="button" className="btn btn-sm" disabled={pg + 1 >= pageCount} onClick={() => setPg(pg + 1)}>Next ›</button>
              </span>
            </div>
          </div>
        )}
      </div>

      <div style={{ overflowX: 'auto', marginTop: 8 }}>
        <table>
          <thead><tr><th>#</th><th>Part No</th><th>Description</th><th className="text-end">Available</th><th className="text-end">Transfer Qty</th><th></th></tr></thead>
          <tbody>
            {lines.map((l, i) => (
              <tr key={l.partNo}>
                <td>{i + 1}</td>
                <td>{l.partNo}</td>
                <td>{l.description ?? '—'}</td>
                <td className="text-end">{fmt(l.balQty)}</td>
                <td className="text-end">
                  <input type="number" min={0} step="0.01" className={`pu-qty${lineBad(l) ? ' bad' : ''}`} value={l.qty}
                    onChange={(e) => setLines((prev) => prev.map((x) => x.partNo === l.partNo ? { ...x, qty: e.target.value } : x))} disabled={saving} />
                </td>
                <td><button className="btn btn-sm btn-danger" onClick={() => setLines((prev) => prev.filter((x) => x.partNo !== l.partNo))} disabled={saving}>✕</button></td>
              </tr>
            ))}
            {lines.length === 0 && <tr><td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 14 }}>No parts added yet.</td></tr>}
          </tbody>
        </table>
      </div>

      {error && <p className="error-text">{error}</p>}
      {done && <p className="pu-ok" style={{ margin: '10px 0 0' }}>{done}</p>}
      <div style={{ display: 'flex', alignItems: 'center', gap: 12, marginTop: 12, flexWrap: 'wrap' }}>
        <button className="btn btn-primary" onClick={save} disabled={!canSave}>{saving ? 'Transferring…' : 'Transfer stock'}</button>
        <span className="muted">{lines.length} part(s) · {fmt(totalQty)} qty{from && to ? ` · ${nameOf(from)} → ${nameOf(to)}` : ''}</span>
      </div>
    </div>
  )
}
