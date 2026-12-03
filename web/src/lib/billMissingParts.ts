// web\src\lib\billMissingParts.ts   (NEW FILE, web only)
// 2026-12-03 ("the material transfer has been completed in the system, however the Chassis and Handle T have not been added to the invoice"): the invoice is printed from the SAVED
// Repair Bill, but the Repair Bill page rebuilds its part rows from the job's Material Transfers every time it is opened - so a part transferred AFTER the bill was last saved shows on the
// edit screen yet is missing from the printed invoice until the bill is Updated. This asks the same question the edit screen answers: which parts did the job's Material Transfers issue
// that the saved bill carries less of (or none)? Best effort - if the lookup fails it returns an empty list and printing carries on as before.
import { staffApi } from '../api/client'
import type { MaterialTransferItemForJob, RepairBillDoc } from '../types'

export interface MissingBillPart {
  code: string
  description: string
  transferQty: number
  billQty: number
}

const key = (c: string) => c.trim().toUpperCase()

export async function partsMissingFromBill(bill: Pick<RepairBillDoc, 'jobCardId' | 'items'>): Promise<MissingBillPart[]> {
  if (!bill.jobCardId) return []
  try {
    const { data } = await staffApi.get<MaterialTransferItemForJob[]>(`/api/material-transfer-docs/for-job/${bill.jobCardId}`)
    const onBill = new Map<string, number>()
    for (const i of bill.items ?? []) {
      if (i.itemType !== 'Part') continue
      onBill.set(key(i.itemCode), (onBill.get(key(i.itemCode)) ?? 0) + (i.qty ?? 0))
    }
    const issued = new Map<string, { description: string; qty: number }>()
    for (const m of data) {
      if (m.itemType === 'Labour' || !m.itemCode) continue
      const k = key(m.itemCode)
      const g = issued.get(k)
      if (g) g.qty += m.qty
      else issued.set(k, { description: m.itemDescription, qty: m.qty })
    }
    const missing: MissingBillPart[] = []
    for (const [k, v] of issued) {
      const have = onBill.get(k) ?? 0
      if (have + 0.0001 < v.qty) missing.push({ code: k, description: v.description, transferQty: v.qty, billQty: have })
    }
    return missing
  } catch {
    return []
  }
}

/**
 * 2026-12-03: the ONE way to "Save as Invoice". The server refuses (409 MT_PARTS_MISSING) while the job's Material Transfer parts are not all on the bill; this shows the parts, and lets the
 * user either stop (and Update the bill) or give a written reason for leaving them off, which the server writes to the audit log. Resolves true when the bill became an Invoice.
 */
export async function saveBillAsInvoice(billId: string): Promise<boolean> {
  const put = (reason?: string) => staffApi.put(`/api/repair-bill-docs/${billId}/status`, JSON.stringify('Billed'), {
    headers: { 'Content-Type': 'application/json' },
    params: reason ? { removalReason: reason } : undefined,
  })
  try {
    await put()
    return true
  } catch (err: unknown) {
    const e = err as { response?: { status?: number; data?: { code?: string; message?: string; missing?: { code: string; description: string; transferQty: number; billQty: number }[] } } }
    if (e.response?.status === 409 && e.response.data?.code === 'MT_PARTS_MISSING') {
      const list = (e.response.data.missing ?? []).slice(0, 12).map((m) => `  - ${m.code} ${m.description} (transferred ${m.transferQty}, on bill ${m.billQty})`).join('\n')
      const reason = window.prompt(`CANNOT SAVE AS INVOICE YET.\n\nThese parts were issued on the job's Material Transfer but are NOT on this bill:\n\n${list}\n\nBest: Cancel, open the bill, click Update, then Save as Invoice.\nIf leaving them off is deliberate, type the reason (min 10 characters) - it is recorded with your name:`)
      if (reason === null) return false
      if (reason.trim().length < 10) { window.alert('A reason of at least 10 characters is required. The bill was NOT saved as an Invoice.'); return false }
      await put(reason.trim())
      return true
    }
    throw err
  }
}

/** SystemAdmin only: Billed -> Proforma so a wrong invoice can be corrected. The server enforces the reason and the block when payment was received. */
export async function reopenBill(billId: string, reason: string): Promise<void> {
  await staffApi.put(`/api/repair-bill-docs/${billId}/reopen`, { reason })
}
