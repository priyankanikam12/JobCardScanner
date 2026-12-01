// web\src\lib\insurerBillTo.ts   (NEW FILE, web only)
// 2026-12-01 ("tax invoice for an accidental vehicle is still in the name of Zomato instead of the insurance company"): when a bill carries an insurance company, the GST Tax Invoice
// must be raised in the INSURER's name. The bill stores only the company NAME, so this looks the insurer up in Ledger Master (type Insurance - the same list the Repair Bill page's
// Insurance picker uses) to get its address / state / city / GSTIN / phone for the Customer Details card. Best effort: if the ledger can't be found or loaded, the invoice is still
// printed in the insurer's name (taken from the bill) with the other lines shown as "-" - it never falls back to the vehicle owner's name.
import { staffApi } from '../api/client'
import type { TaxInvoiceContext } from './repairBillInvoicePrintHtml'

interface LedgerRow {
  ledgerName: string
  mobileNumber?: string | null
  address?: string | null
  address2?: string | null
  city?: string | null
  state?: string | null
  pin?: string | null
  gstno?: string | null
}

let insuranceTypeId: Promise<number | null> | null = null
const loadInsuranceTypeId = (): Promise<number | null> => {
  if (!insuranceTypeId) {
    insuranceTypeId = staffApi
      .get<{ id: number; customerType: string }[]>('/api/ledger-master/types')
      .then(({ data }) => data.find((t) => t.customerType.trim().toLowerCase() === 'insurance')?.id ?? null)
      .catch(() => { insuranceTypeId = null; return null })
  }
  return insuranceTypeId
}

const norm = (v: string | null | undefined) => (v ?? '').trim().replace(/\s+/g, ' ').toLowerCase()

/** Returns `ctx` with the insurer's details added when the bill is an insurance bill (otherwise `ctx` untouched). */
export async function withInsurerBillTo(bill: { insuranceCompanyName?: string | null }, ctx: TaxInvoiceContext): Promise<TaxInvoiceContext> {
  const name = (bill.insuranceCompanyName ?? '').trim()
  if (!name) return ctx
  try {
    const typeId = await loadInsuranceTypeId()
    if (typeId == null) return ctx
    const { data } = await staffApi.get<{ data: LedgerRow[] }>('/api/ledger-master', {
      params: { ledgerTypeId: typeId, pageIndex: 0, pageSize: 500, includeInactive: true },
    })
    const l = data.data.find((x) => norm(x.ledgerName) === norm(name))
    if (!l) return ctx
    const address = [l.address, l.address2, l.pin].map((p) => (p ?? '').trim()).filter(Boolean).join(', ')
    return { ...ctx, insurer: { phone: l.mobileNumber, address: address || null, state: l.state, city: l.city, gstin: l.gstno } }
  } catch {
    return ctx
  }
}
