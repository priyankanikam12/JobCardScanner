// web\src\lib\repairBillInvoicePrintHtml.ts   (NEW FILE)
import type { JobCardDetail, RepairBillDoc } from '../types'

// ============================================================================
// GST TAX INVOICE (Repair Bill invoice) - print layout.
//
// 2026-10-04 ("in print button which invoice is there that was repair bill invoice ... we need to
// print in that same format" - RepairBillInvoice-Format.pdf): replaces the old flat-table
// buildRepairBillInvoicePrintHtml with the DMS "GST TAX INVOICE" layout: dealer header ->
// Customer Details -> Vehicle Details -> items grid -> Amount In Words / Part Total / Labour Total
// / Invoice Total -> HSN Summary -> Remarks -> Customer Signature / Authorized Signatory.
//
// 2026-10-07 (Insurance): a bill that has an insurance company (picked in the Repair Bill page's Insurance section) prints an extra "Insurance Details" card right after
// Vehicle Details - company, policy no, valid till, zero depreciation, surveyor, remarks. A bill without insurance prints in exactly the normal format (no card at all).
//
// Pure data-in/HTML-out - no browser-only APIs - so the SAME function body runs on web
// (window.open + print) and on Android (expo-print's Print.printAsync({ html })).
// ============================================================================

/** Everything the invoice prints that is NOT on the RepairBillDoc itself. Every field is optional
 * and prints "-" (or is omitted, for the dealer header lines) when absent - nothing is invented. */
export interface TaxInvoiceContext {
  dealerName?: string | null
  dealerCode?: string | null
  dealerAddress?: string | null
  dealerPhone?: string | null
  dealerEmail?: string | null
  dealerGstin?: string | null
  customerName?: string | null
  customerPhone?: string | null
  customerAddress?: string | null
  customerState?: string | null
  customerCity?: string | null
  customerGstin?: string | null
  jobNo?: string | null
  chassisNo?: string | null
  registrationNo?: string | null
  motorNo?: string | null
  model?: string | null
  color?: string | null
  jobType?: string | null
  jobSource?: string | null
  technician?: string | null
  advisor?: string | null
  odometer?: number | null
  jobDate?: string | null
  customerContact?: string | null
  dealerState?: string | null
  dealerPan?: string | null
  /** 2026-12-01: the insurer's own details (from Ledger Master) - used for the Customer Details card when the bill has an insurance company. See lib/insurerBillTo.ts. */
  insurer?: { phone?: string | null; address?: string | null; state?: string | null; city?: string | null; gstin?: string | null } | null
}

const invEsc = (v: unknown): string =>
  String(v ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')

/** Escaped text, or "-" when blank. */
const invTxt = (v: unknown): string => {
  const s = v === null || v === undefined ? '' : String(v).trim()
  return s ? invEsc(s) : '-'
}

const invNum = (v: unknown): number => {
  const n = Number(v)
  return Number.isFinite(n) ? n : 0
}

/** 2-decimals with Indian digit grouping (12,34,567.89) - hand-rolled rather than
 * toLocaleString('en-IN') so output is identical on every JS engine (browser, Hermes). */
const invMoney = (v: unknown): string => {
  const x = invNum(v)
  const [intPart, dec] = Math.abs(x).toFixed(2).split('.')
  const grouped = intPart.length > 3
    ? intPart.slice(0, -3).replace(/\B(?=(\d{2})+(?!\d))/g, ',') + ',' + intPart.slice(-3)
    : intPart
  return (x < 0 ? '-' : '') + grouped + '.' + dec
}

const invPct = (v: unknown): string => `${Number(invNum(v).toFixed(2))}%`

/** 2026-10-13 ("discount shows 11.99% / 12.01% instead of 12%"): a Percentage discount that was saved with rounding noise (the net rate was rounded to 2 decimals before it was worked back
 * into a percentage) is PRINTED as the clean whole / half / quarter percent next to it - but only when that clean percentage reproduces this line's own Taxable amount within 2 paise, so a
 * real odd discount, or a line whose taxable is 0 (U/W, FSC, FOC), prints exactly as stored. Display only: no stored amount changes. */
const invDiscountPctShown = (rate: unknown, qty: unknown, taxable: unknown, stored: unknown): number => {
  const v = invNum(stored)
  const gross = invNum(qty) * invNum(rate)
  const tx = invNum(taxable)
  if (tx > 0 && gross > 0) {
    for (const step of [1, 0.5, 0.25]) {
      const c = Math.round(v / step) * step
      if (c !== v && Math.abs(c - v) <= 0.06 && Math.abs(gross * (1 - c / 100) - tx) <= 0.02) return c
    }
  }
  return v
}

const invDate = (v?: string | null): string => {
  if (!v) return '-'
  const d = new Date(v)
  if (Number.isNaN(d.getTime())) return '-'
  const p = (n: number) => String(n).padStart(2, '0')
  return `${p(d.getDate())}/${p(d.getMonth() + 1)}/${d.getFullYear()}`
}

const INV_ONES = ['', 'One', 'Two', 'Three', 'Four', 'Five', 'Six', 'Seven', 'Eight', 'Nine', 'Ten', 'Eleven', 'Twelve',
  'Thirteen', 'Fourteen', 'Fifteen', 'Sixteen', 'Seventeen', 'Eighteen', 'Nineteen']
const INV_TENS = ['', '', 'Twenty', 'Thirty', 'Forty', 'Fifty', 'Sixty', 'Seventy', 'Eighty', 'Ninety']
const invBelow100 = (n: number): string => (n < 20 ? INV_ONES[n] : INV_TENS[Math.floor(n / 10)] + (n % 10 ? ' ' + INV_ONES[n % 10] : ''))
const invBelow1000 = (n: number): string => {
  const h = Math.floor(n / 100)
  const r = n % 100
  return [h ? INV_ONES[h] + ' Hundred' : '', r ? invBelow100(r) : ''].filter(Boolean).join(' ')
}

/** Indian-system amount in words, e.g. 67990 -> "Sixty Seven Thousand Nine Hundred Ninety Rupees Only". */
export function invoiceAmountInWords(amount: number): string {
  const total = Math.round(Math.abs(invNum(amount)) * 100)
  const rupees = Math.floor(total / 100)
  const paise = total % 100
  if (rupees === 0 && paise === 0) return 'Zero Rupees Only'
  const crore = Math.floor(rupees / 10000000)
  const lakh = Math.floor((rupees % 10000000) / 100000)
  const thousand = Math.floor((rupees % 100000) / 1000)
  const rest = rupees % 1000
  const rupeeText = rupees
    ? [crore ? invBelow1000(crore) + ' Crore' : '', lakh ? invBelow100(lakh) + ' Lakh' : '',
        thousand ? invBelow100(thousand) + ' Thousand' : '', rest ? invBelow1000(rest) : ''].filter(Boolean).join(' ') + ' Rupees'
    : ''
  const paiseText = paise ? invBelow100(paise) + ' Paise' : ''
  return [rupeeText, paiseText].filter(Boolean).join(' and ') + ' Only'
}

export function buildRepairBillTaxInvoicePrintHtml(bill: RepairBillDoc, ctx: TaxInvoiceContext = {}): string {
  const items = bill.items ?? []

  // ---- which tax columns to show: IGST for an inter-state bill, CGST+SGST for intra-state ----
  const hasIgst = items.some((i) => invNum(i.igstAmount) > 0 || invNum(i.igstPct) > 0)
  const hasCgst = items.some((i) => invNum(i.cgstAmount) > 0 || invNum(i.cgstPct) > 0 || invNum(i.sgstAmount) > 0 || invNum(i.sgstPct) > 0)
  const showIgst = hasIgst
  const showCgstSgst = hasCgst || !hasIgst
  const taxColCount = (showCgstSgst ? 2 : 0) + (showIgst ? 1 : 0)
  const colCount = 10 + taxColCount   // Sr, Description, HSN, Rate, Disc, Disc Val, Qty, Issue, Taxable, [tax...], Net

  const taxCell = (amt: unknown, pct: unknown) => `<td class="r">${invMoney(amt)}<div class="pct">@${invPct(pct)}</div></td>`

  // 2026-12-10 (Open Point 13): Parts and Labour printed as separate sections, each with its own sub total (reference DMS layout).
  let sr = 0
  const section = (title: string, type: 'Part' | 'Labour'): { html: string; total: number } => {
    const list = items.filter((i) => (type === 'Part' ? i.itemType !== 'Labour' : i.itemType === 'Labour'))
    if (!list.length) return { html: '', total: 0 }
    const body = list.map((it) => {
      sr += 1
      const issue = (it.issueType ?? '').trim()
      const discPct = !it.discountType || it.discountType === 'None' || !invNum(it.discountValue)
        ? '-'
        : it.discountType === 'Percentage' ? invPct(invDiscountPctShown(it.rate, it.qty, it.taxableAmount, it.discountValue)) : '-'
      const gross = invNum(it.qty) * invNum(it.rate)
      const discVal = it.discountType === 'Amount' ? invNum(it.discountValue) : Math.max(0, gross - invNum(it.taxableAmount))
      const showDiscVal = invNum(it.discountValue) > 0 && it.discountType && it.discountType !== 'None'
      return `
      <tr>
        <td class="c">${sr}</td>
        <td>${invTxt(it.itemCode)} - ${invTxt(it.itemDescription)}</td>
        <td>${invTxt(it.hsnCode)}</td>
        <td class="r">${invMoney(it.rate)}</td>
        <td class="r">${discPct}</td>
        <td class="r">${showDiscVal ? invMoney(discVal) : '0.00'}</td>
        <td class="c">${invNum(it.qty)}</td>
        <td class="c">${issue ? invEsc(issue) : 'Paid'}</td>
        <td class="r">${invMoney(it.taxableAmount)}</td>
        ${showCgstSgst ? taxCell(it.sgstAmount, it.sgstPct) + taxCell(it.cgstAmount, it.cgstPct) : ''}
        ${showIgst ? taxCell(it.igstAmount, it.igstPct) : ''}
        <td class="r b">${invMoney(it.totalAmount)}</td>
      </tr>`
    }).join('')
    const total = list.reduce((t, i) => t + invNum(i.totalAmount), 0)
    return {
      total,
      html: `<tr class="sec"><td colspan="${colCount}">${title}</td></tr>${body}
      <tr class="sub"><td colspan="${colCount - 1}" class="r">Sub Total of ${title}</td><td class="r">${invMoney(total)}</td></tr>`,
    }
  }
  const parts = section('Parts', 'Part')
  const labour = section('Labour', 'Labour')

  // ---- totals ----
  const subTotal = parts.total + labour.total
  const invoiceTotal = invNum(bill.totalAmount)
  const rounded = invoiceTotal - subTotal
  const received = invNum(bill.amountReceived)

  // ---- tax summaries ----
  type HsnRow = { hsn: string; taxable: number; cgstPct: number; cgst: number; sgstPct: number; sgst: number; igstPct: number; igst: number }
  const hsnMap = new Map<string, HsnRow>()
  const gstMap = new Map<string, HsnRow>()
  const addTo = (m: Map<string, HsnRow>, key: string, hsn: string, it: (typeof items)[number]) => {
    const row = m.get(key) ?? { hsn, taxable: 0, cgstPct: invNum(it.cgstPct), cgst: 0, sgstPct: invNum(it.sgstPct), sgst: 0, igstPct: invNum(it.igstPct), igst: 0 }
    row.taxable += invNum(it.taxableAmount); row.cgst += invNum(it.cgstAmount); row.sgst += invNum(it.sgstAmount); row.igst += invNum(it.igstAmount)
    m.set(key, row)
  }
  for (const it of items) {
    const hsn = (it.hsnCode ?? '').trim() || '-'
    addTo(hsnMap, `${hsn}|${invNum(it.cgstPct)}|${invNum(it.sgstPct)}|${invNum(it.igstPct)}`, hsn, it)
    addTo(gstMap, `${invNum(it.cgstPct)}|${invNum(it.sgstPct)}|${invNum(it.igstPct)}`, '', it)
  }
  const taxRows = (m: Map<string, HsnRow>, withHsn: boolean) => {
    const rows = Array.from(m.values())
    const body = rows.map((h) => `
      <tr>${withHsn ? `<td>${invEsc(h.hsn)}</td>` : `<td>${invPct(h.igstPct || h.cgstPct + h.sgstPct)}</td>`}
        <td class="r">${invMoney(h.taxable)}</td>
        <td class="r">${invPct(h.sgstPct)}</td><td class="r">${invMoney(h.sgst)}</td>
        <td class="r">${invPct(h.cgstPct)}</td><td class="r">${invMoney(h.cgst)}</td>
        <td class="r">${invPct(h.igstPct)}</td><td class="r">${invMoney(h.igst)}</td>
        <td class="r">${invMoney(h.taxable + h.sgst + h.cgst + h.igst)}</td>
      </tr>`).join('')
    const t = rows.reduce((a, h) => ({ tx: a.tx + h.taxable, sg: a.sg + h.sgst, cg: a.cg + h.cgst, ig: a.ig + h.igst }), { tx: 0, sg: 0, cg: 0, ig: 0 })
    return `<table class="hsn">
    <thead><tr><th>${withHsn ? 'HSN Code' : 'GST %'}</th><th class="r">Taxable Value</th><th class="r">SGST %</th><th class="r">SGST Amt</th><th class="r">CGST %</th><th class="r">CGST Amt</th><th class="r">IGST %</th><th class="r">IGST Amt</th><th class="r">Total</th></tr></thead>
    <tbody>${body || '<tr><td colspan="9" class="c">-</td></tr>'}</tbody>
    <tfoot><tr><td>Total</td><td class="r">${invMoney(t.tx)}</td><td></td><td class="r">${invMoney(t.sg)}</td><td></td><td class="r">${invMoney(t.cg)}</td><td></td><td class="r">${invMoney(t.ig)}</td><td class="r">${invMoney(t.tx + t.sg + t.cg + t.ig)}</td></tr></tfoot>
  </table>`
  }

  // ---- dealer header (work location details come from the job card API's invoiceHeader) ----
  const dealerLines = [
    ctx.dealerAddress && invEsc(ctx.dealerAddress),
    ctx.dealerPhone && `Phone No. : ${invEsc(ctx.dealerPhone)}`,
    ctx.dealerEmail && `Email : ${invEsc(ctx.dealerEmail)}`,
    `GSTIN NO:- ${ctx.dealerGstin ? invEsc(ctx.dealerGstin) : '-'}`,
    ctx.dealerPan && `PAN NO:- ${invEsc(ctx.dealerPan)}`,
  ].filter(Boolean) as string[]
  const dealerName = String(ctx.dealerName ?? '').trim()

  const insurerName = String(bill.insuranceCompanyName ?? '').trim()
  const insurer = ctx.insurer ?? null
  const customerName = insurerName || (ctx.customerName ?? bill.partyName)
  const cPhone = insurerName ? insurer?.phone : ctx.customerPhone
  const cAddr = insurerName ? insurer?.address : ctx.customerAddress
  const cCity = insurerName ? insurer?.city : ctx.customerCity
  const cState = insurerName ? insurer?.state : ctx.customerState
  const cGstin = insurerName ? insurer?.gstin : ctx.customerGstin
  const chassis = ctx.chassisNo ?? bill.chassisNo
  const regNo = ctx.registrationNo ?? bill.regNo
  const jobNo = ctx.jobNo ?? bill.jobCardNumber
  const placeOfSupply = cState || ctx.dealerState || '-'

  const insuranceRows = insurerName ? `
      <tr><td class="k">Insured (Owner)</td><td>${invTxt(ctx.customerName)}${String(ctx.customerPhone ?? '').trim() ? ` (${invEsc(String(ctx.customerPhone).trim())})` : ''}</td></tr>
      <tr><td class="k">Policy No</td><td>${invTxt(bill.policyNo)}</td></tr>
      <tr><td class="k">Surveyor</td><td>${invTxt(bill.surveyorName)} ${bill.surveyorContactNumber ? '(' + invEsc(bill.surveyorContactNumber) + ')' : ''}</td></tr>` : ''
  const insuranceRight = insurerName ? `
      <tr><td class="k">Policy Valid Till</td><td>${invDate(bill.insuranceValidTill)}</td></tr>
      <tr><td class="k">Zero Depreciation</td><td>${bill.zeroDepreciation ? 'Yes' : 'No'}</td></tr>` : ''

  return `<!doctype html><html><head><meta charset="utf-8" /><title>Invoice ${invEsc(bill.billNumber)}</title>
<style>
  *,*::before,*::after { box-sizing: border-box; }
  body { font-family: Arial, Helvetica, sans-serif; color: #111; font-size: 11px; margin: 0; padding: 14px 18px; }
  .hdr { text-align: center; border: 1px solid #333; padding: 8px 10px; }
  .co { font-size: 18px; font-weight: 700; margin-bottom: 3px; }
  .line { font-size: 11px; line-height: 1.5; }
  .title { text-align: center; font-size: 15px; font-weight: 700; margin: 8px 0; border: 1px solid #333; padding: 4px; background: #f2f2f2; }
  .two { display: table; width: 100%; table-layout: fixed; border-collapse: collapse; }
  .two > div { display: table-cell; width: 50%; border: 1px solid #333; vertical-align: top; }
  table { width: 100%; border-collapse: collapse; }
  .kv td { padding: 2.5px 5px; vertical-align: top; font-size: 11px; }
  .kv td.k { font-weight: 700; width: 38%; white-space: nowrap; }
  .kv td.nw { white-space: nowrap; }
  .grid { margin-top: 8px; }
  .grid th { background: #f2f2f2; font-weight: 700; font-size: 10px; padding: 5px 4px; border: 1px solid #333; text-align: left; }
  .grid td { padding: 4px; border: 1px solid #999; font-size: 10px; vertical-align: top; }
  .grid tr { page-break-inside: avoid; }
  .grid tr.sec td { background: #e8e8e8; font-weight: 700; font-size: 11px; }
  .grid tr.sub td { font-weight: 700; background: #fafafa; }
  .r { text-align: right; } .c { text-align: center; } .b { font-weight: 700; }
  .pct { font-size: 8px; color: #666; }
  .tot { width: 46%; margin-left: auto; margin-top: 6px; }
  .tot td { padding: 3px 5px; border: 1px solid #999; font-size: 11px; } .tot td.v { text-align: right; width: 38%; }
  .tot tr.grand td { font-weight: 700; font-size: 12px; background: #f2f2f2; }
  .words { margin: 8px 0 2px; font-size: 11px; }
  .h2 { font-size: 11px; font-weight: 700; margin: 10px 0 3px; break-after: avoid; page-break-after: avoid; }
  .hsn th { background: #f2f2f2; font-size: 9.5px; padding: 4px; border: 1px solid #333; text-align: left; }
  .hsn td { padding: 3px 4px; border: 1px solid #999; font-size: 9.5px; }
  .hsn tfoot td { font-weight: 700; background: #fafafa; }
  .hsnwrap { break-inside: avoid; page-break-inside: avoid; }
  .remarks { margin-top: 8px; font-size: 11px; min-height: 22px; }
  .terms { margin-top: 6px; font-size: 9.5px; color: #333; }
  .forco { text-align: right; margin-top: 12px; font-weight: 700; font-size: 11px; }
  .sigs { margin-top: 34px; width: 100%; } .sigs td { width: 50%; text-align: center; font-size: 11px; }
  .sigline { border-top: 1px solid #333; width: 62%; margin: 0 auto 4px; }
  .thanks { text-align: center; margin-top: 14px; font-weight: 700; font-size: 11px; }
  @page { size: A4; margin: 8mm; }
  @media print { body { padding: 0; } .hsnwrap, .sigs { break-inside: avoid; page-break-inside: avoid; } }
</style></head>
<body>
  <div class="hdr">
    ${dealerName ? `<div class="co">${invEsc(dealerName)}</div>` : ''}
    ${dealerLines.map((l) => `<div class="line">${l}</div>`).join('')}
  </div>
  <div class="title">GST Tax Invoice</div>

  <div class="two">
    <div><table class="kv">
      <tr><td class="k">Customer Name</td><td>${invTxt(customerName)}</td></tr>
      <tr><td class="k">Contact Person</td><td>${invTxt(insurerName ? ctx.customerName : ctx.customerContact ?? ctx.customerName)}</td></tr>
      <tr><td class="k">Contact No.</td><td>${invTxt(cPhone)}</td></tr>
      <tr><td class="k">Address</td><td>${invTxt(cAddr)}</td></tr>
      <tr><td class="k">City</td><td>${invTxt(cCity)}</td></tr>
      <tr><td class="k">State</td><td>${invTxt(cState)}</td></tr>
      <tr><td class="k">GSTIN</td><td>${invTxt(cGstin)}</td></tr>
      <tr><td class="k">Technician</td><td>${invTxt(ctx.technician)}</td></tr>
      <tr><td class="k">Advisor</td><td>${invTxt(ctx.advisor)}</td></tr>${insuranceRows}
    </table></div>
    <div><table class="kv">
      <tr><td class="k">Invoice Number</td><td class="nw">${invTxt(bill.billNumber)}</td></tr>
      <tr><td class="k">Invoice Date</td><td>${invDate(bill.billDate)}</td></tr>
      <tr><td class="k">Chassis Number</td><td>${invTxt(chassis)}</td></tr>
      <tr><td class="k">Registration Number</td><td>${invTxt(regNo)}</td></tr>
      <tr><td class="k">Motor No.</td><td>${invTxt(ctx.motorNo)}</td></tr>
      <tr><td class="k">Vehicle Info</td><td>${invTxt(ctx.model)}</td></tr>
      <tr><td class="k">Color</td><td>${invTxt(ctx.color)}</td></tr>
      <tr><td class="k">Job Card Number</td><td>${invTxt(jobNo)}</td></tr>
      <tr><td class="k">Job Card Date</td><td>${invDate(ctx.jobDate)}</td></tr>
      <tr><td class="k">Type of Service</td><td>${invTxt(ctx.jobType)}</td></tr>
      <tr><td class="k">ODO Reading</td><td>${ctx.odometer != null && Number(ctx.odometer) > 0 ? invEsc(String(ctx.odometer)) + ' km' : '-'}</td></tr>
      <tr><td class="k">Job Source</td><td>${invTxt(ctx.jobSource)}</td></tr>
      <tr><td class="k">Place of Supply</td><td>${invTxt(placeOfSupply)}</td></tr>${insuranceRight}
    </table></div>
  </div>

  <table class="grid">
    <thead><tr>
      <th class="c">Sr No</th><th>Part - Description</th><th>HSN Code</th><th class="r">Rate</th><th class="r">Disc.</th><th class="r">Disc. Val.</th><th class="c">Qty</th><th class="c">UOM / Issue Type</th><th class="r">Taxable Amnt</th>
      ${showCgstSgst ? '<th class="r">SGST</th><th class="r">CGST</th>' : ''}${showIgst ? '<th class="r">IGST</th>' : ''}
      <th class="r">Net Amount</th>
    </tr></thead>
    <tbody>${parts.html}${labour.html}${!parts.html && !labour.html ? `<tr><td colspan="${colCount}" class="c">No items on this invoice</td></tr>` : ''}</tbody>
  </table>

  <table class="tot">
    <tr><td>Sub Total</td><td class="v">${invMoney(subTotal)}</td></tr>
    ${Math.abs(rounded) > 0.004 ? `<tr><td>(Rounded off)</td><td class="v">${invMoney(rounded)}</td></tr>` : ''}
    <tr class="grand"><td>Invoice Total</td><td class="v">${invMoney(invoiceTotal)}</td></tr>
    ${received > 0 ? `<tr><td>Amount Received</td><td class="v">${invMoney(received)}</td></tr><tr><td>Balance</td><td class="v">${invMoney(invoiceTotal - received)}</td></tr>` : ''}
  </table>

  <div class="words"><b>Amount in words :</b> ${invEsc(invoiceAmountInWords(invoiceTotal))}</div>

  <div class="hsnwrap">
    <div class="h2">Tax Summary HSN Wise</div>${taxRows(hsnMap, true)}
    <div class="h2">Tax Summary GST Wise</div>${taxRows(gstMap, false)}
  </div>

  <div class="remarks"><b>Remarks :</b> ${bill.remarks ? invEsc(bill.remarks) : ''}</div>
  <div class="terms"><b>Terms &amp; Conditions :</b> 1. Goods once sold will not be taken back. 2. Warranty as per manufacturer's policy only. 3. Subject to local jurisdiction.</div>
  <div class="forco">For : ${invEsc(dealerName || '-')}</div>
  <table class="sigs"><tr>
    <td><div class="sigline"></div>Customer Signature</td>
    <td><div class="sigline"></div>Authorized Signatory</td>
  </tr></table>
  <div class="thanks">THANKS VISIT AGAIN</div>
</body></html>`
}

/** Maps a job card (JobCardDetail) onto the invoice's non-bill fields - shared by web and Android so
 * both print identical data. Properties the app's TS types may not declare yet (dealer
 * address/phone/email/GSTIN, vehicle motor no., customer state/GSTIN) are read through a loose cast:
 * they print as soon as the API returns them under those camelCase names, and show "-"/are omitted
 * until then - nothing is guessed or hard-coded. */
export function taxInvoiceContextFromJobCard(jc: JobCardDetail): TaxInvoiceContext {
  const dealer = ((jc as unknown as { invoiceHeader?: unknown }).invoiceHeader ?? jc.dealer) as { name?: string | null; code?: string | null; address?: string | null; phone?: string | null; email?: string | null; gstin?: string | null } | null | undefined
  const customer = jc.customer as unknown as { state?: string | null; gstin?: string | null } | null | undefined
  const vehicle = jc.vehicle as unknown as { motorNo?: string | null } | null | undefined
  const model = [jc.vehicle?.model, jc.vehicle?.variant].filter(Boolean).join(' ').trim()
  return {
    dealerName: dealer?.name,
    dealerCode: dealer?.code,
    dealerAddress: dealer?.address,
    dealerPhone: dealer?.phone,
    dealerEmail: dealer?.email,
    dealerGstin: dealer?.gstin,
    customerName: jc.customer?.name,
    customerPhone: jc.customer?.mobile,
    customerAddress: jc.customer?.address,
    customerState: customer?.state,
    customerCity: jc.customer?.city,
    customerGstin: customer?.gstin,
    jobNo: jc.baplJobNo != null ? String(jc.baplJobNo) : jc.jobCardNumber,
    chassisNo: jc.vehicle?.vin,
    registrationNo: jc.vehicle?.regNo,
    motorNo: vehicle?.motorNo,
    model: model || null,
    color: jc.vehicle?.color,
    jobType: jc.baplJobType,
    jobSource: jc.baplJobSourceName,
    technician: jc.assignedTechnicianName || jc.baplTechnicianName,
    advisor: jc.serviceAdvisor?.name,
    odometer: jc.odometerAtCheckIn || jc.vehicle?.odometer || null,
    jobDate: (jc as unknown as { createdAt?: string }).createdAt,
    customerContact: jc.customer?.name,
  }
}