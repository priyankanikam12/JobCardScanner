// web\src\components\StockTransferPanel.tsx  (NEW, 2026-12-04)
// "in /part-upload add stock transfer from 1 location to another - DealerAdmin, only within the locations they have; Date default today".
// Moves parts between two locations of the SAME dealer (POST /api/part-uploads/transfers - see PartStockTransferController). The server re-checks everything (dealer, Work Area, active
// destination, stock available); this panel only makes the right choices easy: the From list may include an inactive location (stock can be moved OUT of a closing location), the To list never does.
import { useEffect, useRef, useState } from 'react'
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
  onDone: () => void                     // reload the stock grid + transfer list
}

export function StockTransferPanel({ locations, initialFrom, initialPart, onClose, onDone }: Props) {
  const fromOptions = locations
  const toOptions = locations.filter((l) => l.isActive)
  const [from, setFrom] = useState(initialFrom ?? '')
  const [to, setTo] = useState('')
  const [date, setDate] = useState(todayLocal())
  const [remarks, setRemarks] = useState('')
  const [lines, setLines] = useState<Line[]>(() => initialPart && (initialPart.balQty ?? 0) > 0
    ? [{ partNo: initialPart.partNo, description: initialPart.description, balQty: initialPart.balQty ?? 0, qty: '1' }] : [])
  const [term, setTerm] = useState('')
  const [results, setResults] = useState<PartUpload[]>([])
  const [searching, setSearching] = useState(false)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [done, setDone] = useState<string | null>(null)
  const timer = useRef<number | undefined>(undefined)

  // search the SOURCE location's stock (only parts that have stock)
  useEffect(() => {
    window.clearTimeout(timer.current)
    if (!from || term.trim().length < 2) { setResults([]); return }
    timer.current = window.setTimeout(() => {
      setSearching(true)
      staffApi.get<PartUpload[]>('/api/part-uploads', { params: { locationCode: from, search: term.trim() } })
        .then(({ data }) => setResults((Array.isArray(data) ? data : []).filter((r) => (r.balQty ?? 0) > 0).slice(0, 25)))
        .catch(() => setResults([]))
        .finally(() => setSearching(false))
    }, 300)
    return () => window.clearTimeout(timer.current)
  }, [term, from])

  const addLine = (p: PartUpload) => {
    setTerm(''); setResults([])
    setLines((prev) => prev.some((l) => l.partNo.toLowerCase() === p.partNo.toLowerCase())
      ? prev : [...prev, { partNo: p.partNo, description: p.description, balQty: p.balQty ?? 0, qty: '1' }])
  }
  const changeFrom = (v: string) => { setFrom(v); setLines([]); setResults([]); if (v === to) setTo('') }
  const lineBad = (l: Line) => { const q = Number(l.qty); return !(q > 0) || q > l.balQty + 0.0001 }
  const canSave = !!from && !!to && from !== to && !!date && lines.length > 0 && lines.every((l) => !lineBad(l)) && !saving
  const totalQty = lines.reduce((s, l) => s + (Number(l.qty) || 0), 0)

  const save = () => {
    setSaving(true); setError(null)
    staffApi.post<{ transferNo: string; totalLines: number; totalQty: number }>('/api/part-uploads/transfers', {
      fromLocationCode: from, toLocationCode: to, transferDate: date, remarks: remarks.trim() || null,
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

      <div className="field pu-picker" style={{ marginTop: 6 }}>
        <label>Add part from {from ? nameOf(from) : 'the From location'}</label>
        <input value={term} onChange={(e) => setTerm(e.target.value)} disabled={!from || saving}
          placeholder={from ? 'Type Part No or description (min 2 letters) - only parts with stock are listed' : 'Select the From location first'} />
        {(results.length > 0 || searching) && (
          <div className="pu-results">
            {searching && <div className="pu-result muted">Searching…</div>}
            {results.map((r) => (
              <div key={r.id} className="pu-result" onClick={() => addLine(r)}>
                <span><strong>{r.partNo}</strong> <span className="muted">{r.description ?? ''}</span></span>
                <span>Bal {fmt(r.balQty ?? 0)}</span>
              </div>
            ))}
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
