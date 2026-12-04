// web\src\components\StockTransferList.tsx  (NEW, 2026-12-04) - the stock transfers of the signed-in dealer (or the chosen dealer for head office), newest first; click a row for its parts.
import { useEffect, useState } from 'react'
import { staffApi } from '../api/client'
import { Pagination } from './Pagination'
import { RecordDetailModal } from './RecordDetailModal'
import { usePagination } from '../lib/usePagination'
import '../pages/staff/PartUploadPage.css'

interface TransferItem { partNo: string; description: string | null; qty: number; fromQtyBefore: number | null; fromQtyAfter: number | null; toQtyBefore: number | null; toQtyAfter: number | null }
interface TransferRow {
  id: string; transferNo: string; fromLocationCode: string; toLocationCode: string; transferDate: string; remarks: string | null
  totalLines: number; totalQty: number; createdBy: string | null; createdAt: string; items: TransferItem[]
}

const fmt = (v: number | null) => (v == null ? '—' : v.toLocaleString('en-IN', { maximumFractionDigits: 2 }))

export function StockTransferList({ reloadKey, dealerId, nameOf }: { reloadKey: number; dealerId?: string; nameOf: (code: string) => string }) {
  const [rows, setRows] = useState<TransferRow[]>([])
  const [available, setAvailable] = useState(true)
  const [loading, setLoading] = useState(false)
  const [viewing, setViewing] = useState<TransferRow | null>(null)
  const [asc, setAsc] = useState(false)
  const sorted = asc ? [...rows].reverse() : rows
  const { page, setPage, pageSize, setPageSize, pageCount, pageRows, total } = usePagination(sorted, 10)

  useEffect(() => {
    setLoading(true)
    staffApi.get<{ available: boolean; rows: TransferRow[] }>('/api/part-uploads/transfers', { params: { dealerId: dealerId || undefined } })
      .then(({ data }) => { setAvailable(data.available); setRows(data.rows ?? []) })
      .catch(() => { setRows([]) })
      .finally(() => setLoading(false))
  }, [reloadKey, dealerId])

  if (!available) return <div className="card"><p className="muted" style={{ margin: 0 }}>Stock transfer is not switched on yet - run the database script 2026-12-04_stock_transfer_and_location_lock.sql.</p></div>

  return (
    <div className="card" style={{ padding: 0 }}>
      <div style={{ padding: '12px 14px 4px' }}><h3 style={{ margin: 0 }}>Stock Transfers <span className="muted" style={{ fontSize: 13, fontWeight: 400 }}>{loading ? 'loading…' : `${total} transfer(s)`}</span></h3></div>
      <div style={{ overflowX: 'auto' }}>
        <table>
          <thead>
            <tr>
              <th className={`pu-sortable${true ? ' active' : ''}`} onClick={() => setAsc((v) => !v)}>Date<span className="pu-arrow">{asc ? '▲' : '▼'}</span></th>
              <th>Transfer No</th><th>From</th><th>To</th><th className="text-end">Parts</th><th className="text-end">Qty</th><th>By</th><th>Remarks</th>
            </tr>
          </thead>
          <tbody>
            {pageRows.map((t) => (
              <tr key={t.id} className="pu-row" style={{ cursor: 'pointer' }} onClick={() => setViewing(t)} title="Click to see the parts">
                <td>{new Date(t.transferDate).toLocaleDateString('en-IN')}</td>
                <td>{t.transferNo}</td>
                <td>{nameOf(t.fromLocationCode)}</td>
                <td>{nameOf(t.toLocationCode)}</td>
                <td className="text-end">{t.totalLines}</td>
                <td className="text-end">{fmt(t.totalQty)}</td>
                <td>{t.createdBy ?? '—'}</td>
                <td>{t.remarks ?? '—'}</td>
              </tr>
            ))}
            {rows.length === 0 && !loading && <tr><td colSpan={8} className="muted" style={{ textAlign: 'center', padding: 14 }}>No stock transfers yet.</td></tr>}
          </tbody>
        </table>
      </div>
      <Pagination page={page} pageCount={pageCount} total={total} onPageChange={setPage} pageSize={pageSize} onPageSizeChange={setPageSize} pageSizeOptions={[10, 25, 50]} numbered />
      {viewing && (
        <RecordDetailModal
          title={`Stock Transfer ${viewing.transferNo}`}
          subtitle={`${nameOf(viewing.fromLocationCode)} → ${nameOf(viewing.toLocationCode)}`}
          onClose={() => setViewing(null)}
          fields={[
            { label: 'Date', value: new Date(viewing.transferDate).toLocaleDateString('en-IN') },
            { label: 'From', value: nameOf(viewing.fromLocationCode) },
            { label: 'To', value: nameOf(viewing.toLocationCode) },
            { label: 'Parts', value: viewing.totalLines },
            { label: 'Total Qty', value: fmt(viewing.totalQty) },
            { label: 'Created By', value: viewing.createdBy },
            { label: 'Remarks', value: viewing.remarks },
          ]}
          itemsTitle="Parts transferred"
          itemColumns={['Part No', 'Description', 'Qty', 'From before', 'From after', 'To before', 'To after']}
          itemRows={viewing.items.map((i) => [i.partNo, i.description ?? '—', fmt(i.qty), fmt(i.fromQtyBefore), fmt(i.fromQtyAfter), fmt(i.toQtyBefore), fmt(i.toQtyAfter)])}
        />
      )}
    </div>
  )
}
