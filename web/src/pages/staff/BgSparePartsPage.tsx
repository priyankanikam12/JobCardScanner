// web\src\pages\staff\BgSparePartsPage.tsx
import { useEffect, useMemo, useState } from 'react'
import { staffApi } from '../../api/client'
import { useStaffAuth } from '../../auth/StaffAuthContext'
import type { PartUpload } from '../../types'
import { SortTh, TablePager, TableSearch, useTableView, type Column } from '../../components/TableControls'
import './BillPages.css'
import './PartUploadPage.css'
import './BgSparePartsPage.css'

/**
 * "BG Spare Parts" page - BG inward against uploaded stock (Part Upload).
 * Inward form is one row; BG inward ADDS the qty to Bal Qty; one invoice can carry many parts.
 * 2026-12-17: Dealer / Location / + Add on one line; sortable Grid + List tables; the action icon opens the part's
 * inward history in its own "Inward History" tab next to the "Stock" tab.
 * 2026-12-18: the Part No. search also offers parts that are only in the Item Master (C_ItemMaster / internal items) and have no stock row for the
 * chosen Dealer + Location yet. Picking one shows its master details; saving creates that Dealer + Location stock row (starting at 0) and adds the inward qty.
 */

interface Dealer { id: string; name: string }
interface LocationRow { locCode: string; locName: string }
interface BgHistoryRow {
  id: string
  bgInvoiceNo?: string | null
  bgInvoiceDate?: string | null   // YYYY-MM-DD
  partNo?: string | null
  inwardedAt?: string | null
  proofFileName?: string | null
  proofUrl?: string | null
  changedAt: string
  changeType: string
  previousBalQty: number | null
  newBalQty: number | null
  changedBy: string | null
  reference: string | null
}
interface InwardLine { partNo: string; description: string | null; qty: number; balQty: number; billPrice: number; isNew: boolean }
/** One Part No. suggestion: "stock" = already in this Dealer + Location's stock, "master" = only in the Item Master. */
interface PartOption {
  partNo: string; description?: string | null; source: 'stock' | 'master'
  hsnCode?: string | null; itemType?: string | null; balQty?: number | null; dlrPrice?: number | null
  sgst?: number | null; cgst?: number | null; igst?: number | null
}

const todayStr = () => {
  const d = new Date()
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`
}

/** "2026-12-17" -> "17/12/2026" (no Date object, so no time-zone shift) */
const fmtDate = (s?: string | null) => {
  const m = /^(\d{4})-(\d{2})-(\d{2})/.exec(s ?? '')
  return m ? `${m[3]}/${m[2]}/${m[1]}` : '—'
}

/** Eye icon used by the action button. */
const OpenIcon = () => (
  <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    <path d="M1 12s4-7 11-7 11 7 11 7-4 7-11 7S1 12 1 12z" />
    <circle cx="12" cy="12" r="3" />
  </svg>
)

export function BgSparePartsPage() {
  const { profile } = useStaffAuth()
  const orgWide = profile?.role === 'CorporateAdmin' || profile?.role === 'SystemAdmin'
  const [dealers, setDealers] = useState<Dealer[]>([])
  const [dealerId, setDealerId] = useState(profile?.dealerId ?? '')
  const [locations, setLocations] = useState<LocationRow[]>([])
  const [locationCode, setLocationCode] = useState('')
  const [rows, setRows] = useState<PartUpload[]>([])
  const [showInward, setShowInward] = useState(false)
  const [invoiceNo, setInvoiceNo] = useState('')
  const [invoiceDate, setInvoiceDate] = useState(todayStr())
  const [partNo, setPartNo] = useState('')
  const [qty, setQty] = useState('')
  const [lines, setLines] = useState<InwardLine[]>([])
  const [selected, setSelected] = useState<PartUpload | null>(null)
  const [masterSel, setMasterSel] = useState<PartOption | null>(null)   // chosen part that has no stock row here yet
  const [options, setOptions] = useState<PartOption[]>([])
  const [gridMode, setGridMode] = useState<'grid' | 'list'>('grid')
  const [activeTab, setActiveTab] = useState<'stock' | 'history'>('stock')
  const [historyPart, setHistoryPart] = useState<PartUpload | null>(null)
  const [history, setHistory] = useState<BgHistoryRow[]>([])
  const [historyLoading, setHistoryLoading] = useState(false)
  const [message, setMessage] = useState('')
  const [saving, setSaving] = useState(false)
  const [tableSearch, setTableSearch] = useState('')
  const [proof, setProof] = useState<File | null>(null)
  const [proofKey, setProofKey] = useState(0)
  const [pickerOpen, setPickerOpen] = useState(false)
  const [partNoFilter, setPartNoFilter] = useState('')

  useEffect(() => {
    if (!orgWide && profile?.dealerId) setDealerId(profile.dealerId)
  }, [orgWide, profile?.dealerId])

  useEffect(() => {
    if (orgWide) staffApi.get<Dealer[]>('/api/dealers').then(r => setDealers(r.data))
  }, [orgWide])

  useEffect(() => {
    if (!dealerId) { setLocations([]); setLocationCode(''); return }
    staffApi.get<LocationRow[]>('/api/dealer-locations', { params: { dealerId } })
      .then(r => setLocations(r.data))
      .catch(() => setLocations([]))
  }, [dealerId])

  const loadRows = async () => {
    if (!dealerId || !locationCode) return
    const r = await staffApi.get<PartUpload[]>('/api/part-uploads', { params: { dealerId: orgWide ? dealerId : undefined, locationCode } })
    setRows(r.data)
  }

  useEffect(() => {
    setSelected(null); setMasterSel(null); setOptions([]); setPartNo(''); setQty(''); setLines([])
    setHistory([]); setHistoryPart(null); setActiveTab('stock')
    loadRows().catch(() => setRows([]))
  }, [dealerId, locationCode]) // eslint-disable-line react-hooks/exhaustive-deps

  const pickOption = (o: PartOption) => {
    setPartNo(o.partNo)
    setPickerOpen(false)
    if (o.source === 'stock') {
      setSelected(rows.find(r => r.partNo.trim().toLowerCase() === o.partNo.trim().toLowerCase()) ?? null)
      setMasterSel(null)
    } else {
      setMasterSel(o)
      setSelected(null)
    }
  }

  // Part No. suggestions: this Dealer + Location's stock first, then Item Master parts that have no stock row here yet.
  useEffect(() => {
    const term = partNo.trim()
    if (!showInward || !dealerId || !locationCode || !term || selected || masterSel) { setOptions([]); return }
    let cancelled = false
    const t = setTimeout(() => {
      staffApi.get<PartOption[]>('/api/part-uploads/bg-part-search', { params: { q: term, locationCode, dealerId: orgWide ? dealerId : undefined } })
        .then(r => {
          if (cancelled) return
          setOptions(r.data)
          // typed an exact Part No.: pick it automatically
          const exact = r.data.find(o => o.partNo.trim().toLowerCase() === term.toLowerCase())
          if (exact) pickOption(exact)
        })
        .catch(() => { if (!cancelled) setOptions([]) })
    }, 250)
    return () => { cancelled = true; clearTimeout(t) }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [partNo, showInward, dealerId, locationCode, selected, masterSel])

  const columns = useMemo<Column<PartUpload>[]>(() => [
    { key: 'partNo', label: 'Part No', value: r => r.partNo },
    { key: 'description', label: 'Description', value: r => r.description, search: false },
    { key: 'locationCode', label: 'Location', value: r => r.locationCode, search: false },
    { key: 'reportDate', label: 'Report Date', value: r => r.reportDate, search: false },
    { key: 'openBal', label: 'Open Bal', value: r => r.openBal, search: false },
    { key: 'purchase', label: 'Purchase', value: r => r.purchase, search: false },
    { key: 'receipt', label: 'Receipt', value: r => r.receipt, search: false },
    { key: 'pPurChln', label: 'PPur Chln', value: r => r.pPurChln, search: false },
    { key: 'total', label: 'Total', value: r => r.total, search: false },
    { key: 'sale', label: 'Sale', value: r => r.sale, search: false },
    { key: 'brIss', label: 'Br Iss', value: r => r.brIss, search: false },
    { key: 'mtrlIss', label: 'Mtrl Iss', value: r => r.mtrlIss, search: false },
    { key: 'stAdj', label: 'St Adj', value: r => r.stAdj, search: false },
    { key: 'partsChln', label: 'Parts Chln', value: r => r.partsChln, search: false },
    { key: 'purReturn', label: 'Pur Return', value: r => r.purReturn, search: false },
    { key: 'saleReturn', label: 'Sale Return', value: r => r.saleReturn, search: false },
    { key: 'saleChln', label: 'Sale Chln', value: r => r.saleChln, search: false },
    { key: 'balQty', label: 'Bal Qty', value: r => r.balQty, search: false },
    { key: 'billPrice', label: 'Unit Amount', value: r => r.billPrice, search: false },
    { key: 'balAmnt', label: 'Bal Amount', value: r => r.balAmnt, search: false },
    { key: 'qtyReqd', label: 'Qty Reqd', value: r => r.qtyReqd, search: false },
    { key: 'minOrder', label: 'Min Order', value: r => r.minOrder, search: false },
    { key: 'hsnSacCode', label: 'HSN/SAC', value: r => r.hsnSacCode, search: false },
    { key: 'groupName', label: 'Group', value: r => r.groupName, search: false },
    { key: 'itemType', label: 'Item Type', value: r => r.itemType, search: false },
    { key: 'mtTransferQty', label: 'MT Transfer Qty', value: r => r.mtTransferQty, search: false },
    { key: 'sourceFileName', label: 'Source File', value: r => r.sourceFileName, search: false },
  ], [])

  const tableView = useTableView(rows, columns, {
    pageSize: 10,
    query: tableSearch,
    prefilter: r => !partNoFilter || r.partNo === partNoFilter,
  })
  const partNumbers = useMemo(() => [...new Set(rows.map(r => r.partNo).filter(Boolean))].sort((a, b) => a.localeCompare(b)), [rows])
  const colLabel = (key: string) => columns.find(c => c.key === key)?.label ?? key

  const parsedQty = Number(qty)
  const unitAmount = selected ? (selected.billPrice ?? 0) : (masterSel?.dlrPrice ?? 0)
  const currentBal = selected ? (selected.balQty ?? 0) : 0   // a part new to this location starts at 0
  const hasPart = !!selected || !!masterSel
  // BG inward ADDS to the stock.
  const projectedBal = hasPart ? currentBal + (Number.isFinite(parsedQty) ? parsedQty : 0) : 0
  const projectedAmount = projectedBal * unitAmount

  const resetAll = () => {
    setInvoiceNo('')
    setInvoiceDate(todayStr())
    setPartNo('')
    setQty('')
    setLines([])
    setSelected(null)
    setMasterSel(null)
    setOptions([])
    setProof(null)
    setProofKey(k => k + 1)
    setPickerOpen(false)
  }

  /** Validates the Part No. / Qty boxes; returns the line, or null after showing why not. */
  const buildCurrentLine = (existing: InwardLine[]): InwardLine | null => {
    const pn = selected?.partNo ?? masterSel?.partNo
    if (!pn) { setMessage('Select a Part No. from the list.'); return null }
    if (!qty || !(parsedQty > 0)) { setMessage('Qty must be greater than zero.'); return null }
    if (existing.some(l => l.partNo.toLowerCase() === pn.toLowerCase())) {
      setMessage(`${pn} is already in the list.`); return null
    }
    return selected
      ? { partNo: selected.partNo, description: selected.description ?? null, qty: parsedQty, balQty: selected.balQty ?? 0, billPrice: selected.billPrice ?? 0, isNew: false }
      : { partNo: pn, description: masterSel?.description ?? null, qty: parsedQty, balQty: 0, billPrice: masterSel?.dlrPrice ?? 0, isNew: true }
  }

  const addLine = () => {
    setMessage('')
    const line = buildCurrentLine(lines)
    if (!line) return
    setLines(l => [...l, line])
    setPartNo(''); setQty(''); setSelected(null); setMasterSel(null); setOptions([]); setPickerOpen(false)
  }

  const removeLine = (p: string) => setLines(l => l.filter(x => x.partNo !== p))

  const submitInward = async () => {
    setMessage('')
    if (!invoiceNo.trim()) { setMessage('BG Invoice No. is required.'); return }
    if (!invoiceDate) { setMessage('Invoice Date is required.'); return }

    // A part typed but not yet "+ Add"-ed is included automatically.
    let toSave = lines
    if (partNo.trim() || qty) {
      const line = buildCurrentLine(lines)
      if (!line) return
      toSave = [...lines, line]
    }
    if (toSave.length === 0) { setMessage('Add at least one part.'); return }

    setSaving(true)
    try {
      const form = new FormData()
      form.append('LocationCode', locationCode)
      form.append('BgInvoiceNo', invoiceNo.trim())
      form.append('InvoiceDate', invoiceDate)
      form.append('Lines', JSON.stringify(toSave.map(l => ({ partNo: l.partNo, qty: l.qty }))))
      if (orgWide) form.append('DealerId', dealerId)
      if (proof) form.append('Proof', proof)
      await staffApi.post('/api/part-uploads/bg-inward', form)
      const created = toSave.filter(l => l.isNew).length
      setMessage(`BG inward recorded for ${toSave.length} part${toSave.length > 1 ? 's' : ''}${created > 0 ? ` (${created} newly added to this location's stock)` : ''}.`)
      setShowInward(false)
      resetAll()
      await loadRows()
    } catch (e: any) {
      setMessage(e?.response?.data?.message ?? 'Could not record BG inward.')
    } finally {
      setSaving(false)
    }
  }

  /** Opens the "Inward History" tab for this part. */
  const openHistory = async (row: PartUpload) => {
    setHistoryPart(row)
    setActiveTab('history')
    setHistoryLoading(true)
    setHistory([])
    try {
      const r = await staffApi.get<{ rows: BgHistoryRow[] }>(`/api/part-uploads/${row.id}/history`)
      setHistory(r.data.rows.filter(x => x.bgInvoiceNo || x.changeType === 'BG Spare Parts inward'))
    } catch {
      setMessage('Could not load the inward history.')
    } finally {
      setHistoryLoading(false)
    }
  }

  const closeHistory = () => { setActiveTab('stock'); setHistoryPart(null); setHistory([]) }

  const ready = !!dealerId && !!locationCode
  const isOk = message.startsWith('BG inward recorded')

  const ActionBtn = ({ r }: { r: PartUpload }) => (
    <button className="bgsp-icon-btn" onClick={() => openHistory(r)} title="Open inward history" aria-label={`Open inward history for ${r.partNo}`}>
      <OpenIcon />
    </button>
  )

  return (
    <div className="jcx">
      <div className="bgsp-topbar">
        <h2>BG Spare Parts</h2>
        <button className="btn" onClick={() => setGridMode(v => v === 'grid' ? 'list' : 'grid')} title="Switch between full table and short table">
          {gridMode === 'grid' ? '☰ List view' : '▦ Grid view'}
        </button>
      </div>

      <div className="card">
        <div className="bgsp-selrow">
          <div className="field">
            <label>Dealer</label>
            {orgWide ? (
              <select value={dealerId} onChange={e => setDealerId(e.target.value)}>
                <option value="">Select Dealer</option>
                {dealers.map(d => <option key={d.id} value={d.id}>{d.name}</option>)}
              </select>
            ) : (
              <input value={profile?.dealerName ?? ''} disabled />
            )}
          </div>
          <div className="field">
            <label>Location</label>
            <select value={locationCode} onChange={e => setLocationCode(e.target.value)} disabled={!dealerId}>
              <option value="">Select Location</option>
              {locations.map(l => <option key={l.locCode} value={l.locCode}>{l.locName} ({l.locCode})</option>)}
            </select>
          </div>
          <div className="field">
            <button className="btn btn-primary" disabled={!ready} onClick={() => { setShowInward(v => !v); setMessage('') }}>
              {showInward ? '✕ Close' : '+ Add'}
            </button>
          </div>
        </div>
        {message && <p className="muted" style={{ color: isOk ? '#15803d' : '#b91c1c' }}>{message}</p>}
      </div>

      {showInward && ready && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Part Inward</h3>

          <div className="bgsp-inward-row">
            <div className="field">
              <label>BG Invoice No. *</label>
              <input value={invoiceNo} onChange={e => setInvoiceNo(e.target.value)} maxLength={60} />
            </div>
            <div className="field">
              <label>Invoice Date *</label>
              <input type="date" value={invoiceDate} max={todayStr()} onChange={e => setInvoiceDate(e.target.value)} />
            </div>
            <div className="field">
              <label>Part No. *</label>
              <div className="bgsp-part-picker">
                <input
                  value={partNo}
                  autoComplete="off"
                  placeholder="Type to search Part No."
                  onFocus={() => setPickerOpen(true)}
                  onChange={e => {
                    const value = e.target.value
                    setPartNo(value)
                    setSelected(null)       // typing again clears the pick; the list below offers the matches
                    setMasterSel(null)
                    setPickerOpen(true)
                  }}
                />
                {pickerOpen && partNo && !selected && !masterSel && options.length > 0 && (
                  <div className="bgsp-part-results">
                    {options.map(o => (
                      <button type="button" key={`${o.source}-${o.partNo}`} onClick={() => pickOption(o)}>
                        <strong>{o.partNo}</strong>
                        <span>{o.description}</span>
                        <em className={`bgsp-src ${o.source}`}>{o.source === 'stock' ? `In stock · ${o.balQty ?? 0}` : 'Item Master · new here'}</em>
                      </button>
                    ))}
                  </div>
                )}
              </div>
            </div>
            <div className="field">
              <label>Qty *</label>
              <input type="number" min="0" value={qty} onChange={e => setQty(e.target.value)} />
            </div>
            <div className="field">
              <label>Invoice Inward Proof (PDF)</label>
              <input key={proofKey} type="file" accept="application/pdf,.pdf" onChange={e => setProof(e.target.files?.[0] ?? null)} />
            </div>
            <div className="field">
              <button className="btn" onClick={addLine} disabled={saving}>+ Add</button>
            </div>
          </div>

          {masterSel && (
            <div className="bgsp-part-details">
              <div className="bgsp-part-details-head"><strong>{masterSel.partNo}</strong><span>{masterSel.description}</span><em className="bgsp-src master">Item Master · new here</em></div>
              <p className="bgsp-new-note">This part is in the Item Master but has no stock yet for this Dealer and Location. Saving creates its stock record here, starting at 0, and adds the inward Qty.</p>
              <div className="bgsp-detail-grid">
                <div><span>Part No</span><strong>{masterSel.partNo}</strong></div>
                <div><span>Description</span><strong>{masterSel.description ?? '-'}</strong></div>
                <div><span>Location</span><strong>{locationCode}</strong></div>
                <div><span>HSN/SAC Code</span><strong>{masterSel.hsnCode ?? '-'}</strong></div>
                <div><span>Item Type</span><strong>{masterSel.itemType ?? '-'}</strong></div>
                <div><span>Dealer Price (Unit Amount)</span><strong>{masterSel.dlrPrice ?? 0}</strong></div>
                <div><span>SGST %</span><strong>{masterSel.sgst ?? 0}</strong></div>
                <div><span>CGST %</span><strong>{masterSel.cgst ?? 0}</strong></div>
                <div><span>IGST %</span><strong>{masterSel.igst ?? 0}</strong></div>
              </div>
              <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap', padding: '0 16px 16px', fontSize: 13 }}>
                <div><strong>Existing Bal Qty:</strong> 0</div>
                <div><strong>Unit Amount:</strong> {unitAmount}</div>
                <div><strong>Bal Qty after inward:</strong> {projectedBal}</div>
                <div><strong>Bal Amount after inward:</strong> {projectedAmount}</div>
              </div>
            </div>
          )}

          {selected && (
            <div className="bgsp-part-details">
              <div className="bgsp-part-details-head"><strong>{selected.partNo}</strong><span>{selected.description}</span></div>
              <div className="bgsp-detail-grid">
                <div><span>Part No</span><strong>{selected.partNo}</strong></div>
                <div><span>Description</span><strong>{selected.description ?? '-'}</strong></div>
                <div><span>Location</span><strong>{selected.locationCode}</strong></div>
                <div><span>Report Date</span><strong>{selected.reportDate}</strong></div>
                <div><span>HSN/SAC Code</span><strong>{selected.hsnSacCode ?? '-'}</strong></div>
                <div><span>Group</span><strong>{selected.groupName ?? '-'}</strong></div>
                <div><span>Item Type</span><strong>{selected.itemType ?? '-'}</strong></div>
                <div><span>Bal Qty</span><strong>{selected.balQty ?? 0}</strong></div>
                <div><span>Bal Amount</span><strong>{selected.balAmnt ?? 0}</strong></div>
                <div><span>Bill Price</span><strong>{selected.billPrice ?? 0}</strong></div>
                <div><span>Qty Reqd</span><strong>{selected.qtyReqd ?? 0}</strong></div>
                <div><span>Min Order</span><strong>{selected.minOrder ?? 0}</strong></div>
                <div><span>Open Bal</span><strong>{selected.openBal ?? 0}</strong></div>
                <div><span>Purchase</span><strong>{selected.purchase ?? 0}</strong></div>
                <div><span>Receipt</span><strong>{selected.receipt ?? 0}</strong></div>
                <div><span>PPurChln</span><strong>{selected.pPurChln ?? 0}</strong></div>
                <div><span>Total</span><strong>{selected.total ?? 0}</strong></div>
                <div><span>Sale</span><strong>{selected.sale ?? 0}</strong></div>
                <div><span>BrIss</span><strong>{selected.brIss ?? 0}</strong></div>
                <div><span>MtrlIss</span><strong>{selected.mtrlIss ?? 0}</strong></div>
                <div><span>StAdj</span><strong>{selected.stAdj ?? 0}</strong></div>
                <div><span>PartsChln</span><strong>{selected.partsChln ?? 0}</strong></div>
                <div><span>PurReturn</span><strong>{selected.purReturn ?? 0}</strong></div>
                <div><span>SaleReturn</span><strong>{selected.saleReturn ?? 0}</strong></div>
                <div><span>SaleChln</span><strong>{selected.saleChln ?? 0}</strong></div>
                <div><span>MT Transfer Qty</span><strong>{selected.mtTransferQty ?? 0}</strong></div>
                <div><span>Source File</span><strong>{selected.sourceFileName ?? '-'}</strong></div>
              </div>
              <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap', padding: '0 16px 16px', fontSize: 13 }}>
                <div><strong>Existing Bal Qty:</strong> {selected.balQty ?? 0}</div>
                <div><strong>Unit Amount:</strong> {unitAmount}</div>
                <div><strong>Bal Qty after inward:</strong> {projectedBal}</div>
                <div><strong>Bal Amount after inward:</strong> {projectedAmount}</div>
              </div>
            </div>
          )}

          {lines.length > 0 && (
            <div style={{ margin: '12px 0', border: '1px solid #e5e7eb', borderRadius: 10, overflow: 'hidden' }}>
              <div style={{ fontWeight: 600, padding: '10px 12px', background: '#f8fafc' }}>Added parts ({lines.length})</div>
              <table>
                <thead>
                  <tr>
                    <th>Part No</th>
                    <th>Description</th>
                    <th className="text-end">Current Bal</th>
                    <th className="text-end">Inward Qty</th>
                    <th className="text-end">Bal after inward</th>
                    <th></th>
                  </tr>
                </thead>
                <tbody>
                  {lines.map(l => (
                    <tr key={l.partNo}>
                      <td>{l.partNo}{l.isNew && <em className="bgsp-src master" style={{ marginLeft: 8 }}>New here</em>}</td>
                      <td>{l.description ?? '—'}</td>
                      <td className="text-end">{l.balQty}</td>
                      <td className="text-end">+{l.qty}</td>
                      <td className="text-end">{l.balQty + l.qty}</td>
                      <td><button className="btn btn-sm" onClick={() => removeLine(l.partNo)}>Remove</button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}

          <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
            <button className="btn btn-primary" onClick={submitInward} disabled={saving}>{saving ? 'Saving…' : 'Save'}</button>
            <button className="btn" onClick={resetAll} disabled={saving}>Reset</button>
          </div>
        </div>
      )}

      {/* Tabs: Stock / Inward History (opens from the action icon) */}
      <div className="bgsp-tabs" role="tablist">
        <button role="tab" aria-selected={activeTab === 'stock'} className={`bgsp-tab${activeTab === 'stock' ? ' active' : ''}`} onClick={() => setActiveTab('stock')}>
          Stock <span className="bgsp-tab-count">{tableView.total}</span>
        </button>
        {historyPart && (
          <button role="tab" aria-selected={activeTab === 'history'} className={`bgsp-tab${activeTab === 'history' ? ' active' : ''}`} onClick={() => setActiveTab('history')}>
            Inward History · {historyPart.partNo}
            <span className="bgsp-tab-close" role="button" aria-label="Close tab" onClick={e => { e.stopPropagation(); closeHistory() }}>✕</span>
          </button>
        )}
      </div>

      {activeTab === 'stock' && (
        <div className="card">
          <div className="bgsp-card-head">
            <h3 style={{ margin: 0 }}>Existing BG Spare Parts</h3>
            <span className="tc-count">{tableView.total} records</span>
          </div>
          <div className="tc-toolbar">
            <TableSearch value={tableSearch} onChange={setTableSearch} placeholder="Search Part No." ariaLabel="Search Part No." />
            <label className="tc-field">Part No.
              <select value={partNoFilter} onChange={e => setPartNoFilter(e.target.value)}>
                <option value="">All Part Nos</option>
                {partNumbers.map(p => <option key={p} value={p}>{p}</option>)}
              </select>
            </label>
          </div>

          {!ready && <p className="muted">Select a Dealer and Location to see the stock.</p>}

          {ready && gridMode === 'grid' && (
            <div className="tc-tablewrap">
              <table className="bgsp-table-fancy" style={{ minWidth: 1800 }}>
                <thead><tr>
                  {columns.map(c => <SortTh key={c.key} label={c.label} sortKey={c.key} sort={tableView.sort} onSort={tableView.toggleSort} />)}
                  <th className="text-center">Action</th>
                </tr></thead>
                <tbody>
                  {tableView.pageRows.map(r => (
                    <tr key={r.id}>
                      <td>{r.partNo}</td><td>{r.description}</td><td>{r.locationCode}</td><td>{r.reportDate}</td><td>{r.openBal}</td><td>{r.purchase}</td><td>{r.receipt}</td><td>{r.pPurChln}</td><td>{r.total}</td><td>{r.sale}</td><td>{r.brIss}</td><td>{r.mtrlIss}</td><td>{r.stAdj}</td><td>{r.partsChln}</td><td>{r.purReturn}</td><td>{r.saleReturn}</td><td>{r.saleChln}</td><td>{r.balQty}</td><td>{r.billPrice}</td><td>{r.balAmnt}</td><td>{r.qtyReqd}</td><td>{r.minOrder}</td><td>{r.hsnSacCode}</td><td>{r.groupName}</td><td>{r.itemType}</td><td>{r.mtTransferQty}</td><td>{r.sourceFileName}</td>
                      <td className="text-center"><ActionBtn r={r} /></td>
                    </tr>
                  ))}
                  {tableView.pageRows.length === 0 && (
                    <tr><td colSpan={columns.length + 1} className="muted" style={{ textAlign: 'center', padding: 16 }}>No parts found.</td></tr>
                  )}
                </tbody>
              </table>
            </div>
          )}

          {ready && gridMode === 'list' && (
            <div className="tc-tablewrap">
              <table className="bgsp-table-fancy">
                <thead>
                  <tr>
                    {['partNo', 'description', 'balQty', 'balAmnt', 'mtTransferQty'].map(k => (
                      <SortTh key={k} label={colLabel(k)} sortKey={k} sort={tableView.sort} onSort={tableView.toggleSort} />
                    ))}
                    <th className="text-center">Action</th>
                  </tr>
                </thead>
                <tbody>
                  {tableView.pageRows.map(r => (
                    <tr key={r.id}>
                      <td>{r.partNo}</td>
                      <td>{r.description ?? '—'}</td>
                      <td className="text-end">{r.balQty ?? 0}</td>
                      <td className="text-end">{r.balAmnt ?? 0}</td>
                      <td className="text-end">{r.mtTransferQty ?? 0}</td>
                      <td className="text-center"><ActionBtn r={r} /></td>
                    </tr>
                  ))}
                  {tableView.pageRows.length === 0 && (
                    <tr><td colSpan={6} className="muted" style={{ textAlign: 'center', padding: 16 }}>No parts found.</td></tr>
                  )}
                </tbody>
              </table>
            </div>
          )}

          {ready && <TablePager view={tableView} />}
        </div>
      )}

      {activeTab === 'history' && historyPart && (
        <div className="card">
          <div className="bgsp-card-head">
            <div>
              <h3 style={{ margin: 0 }}>Inward History</h3>
              <p className="muted" style={{ margin: '4px 0 0' }}>{historyPart.partNo} — {historyPart.description ?? ''}</p>
            </div>
            <button className="btn btn-sm" onClick={closeHistory}>✕ Close</button>
          </div>

          <div className="bgsp-hist-summary">
            <div><span>Location</span><strong>{historyPart.locationCode}</strong></div>
            <div><span>Bal Qty now</span><strong>{historyPart.balQty ?? 0}</strong></div>
            <div><span>Bal Amount</span><strong>{historyPart.balAmnt ?? 0}</strong></div>
            <div><span>Unit Amount</span><strong>{historyPart.billPrice ?? 0}</strong></div>
          </div>

          <div className="tc-tablewrap">
            <table className="bgsp-table-fancy">
              <thead>
                <tr>
                  <th>BG Invoice No.</th>
                  <th>Invoice Date</th>
                  <th>Inward Date/Time</th>
                  <th>Part No.</th>
                  <th className="text-end">Previous Qty</th>
                  <th className="text-end">New Qty</th>
                  <th className="text-end">Change</th>
                  <th>Changed By</th>
                  <th>Invoice Proof</th>
                </tr>
              </thead>
              <tbody>
                {historyLoading && <tr><td colSpan={9} className="muted" style={{ textAlign: 'center', padding: 16 }}>Loading…</td></tr>}
                {!historyLoading && history.length === 0 && (
                  <tr><td colSpan={9} className="muted" style={{ textAlign: 'center', padding: 16 }}>No BG inward recorded for this part yet.</td></tr>
                )}
                {history.map(h => {
                  const diff = (h.newBalQty ?? 0) - (h.previousBalQty ?? 0)
                  return (
                    <tr key={h.id}>
                      <td>{h.bgInvoiceNo ?? '—'}</td>
                      <td>{fmtDate(h.bgInvoiceDate)}</td>
                      <td>{h.inwardedAt ? new Date(h.inwardedAt).toLocaleString('en-IN') : '—'}</td>
                      <td>{h.partNo ?? ''}</td>
                      <td className="text-end">{h.previousBalQty ?? '—'}</td>
                      <td className="text-end">{h.newBalQty ?? '—'}</td>
                      <td className="text-end" style={{ color: diff >= 0 ? '#15803d' : '#b91c1c', fontWeight: 600 }}>{diff > 0 ? `+${diff}` : diff}</td>
                      <td>{h.changedBy ?? '—'}</td>
                      <td>{h.proofUrl ? <a href={h.proofUrl} target="_blank" rel="noreferrer">{h.proofFileName ?? 'View PDF'}</a> : '-'}</td>
                    </tr>
                  )
                })}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </div>
  )
}