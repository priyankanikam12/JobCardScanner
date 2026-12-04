import { useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'

/**
 * 2026-12-04 ("add in navbar common search of page ... shortcuts like dmsconnectpro.com"): topbar page search + keyboard palette.
 *  - F2 (or Ctrl+K, or clicking the box) opens it; Esc closes it.
 *  - Type part of a sidebar page name -> list filters; Up/Down moves; Enter (or click) opens the highlighted page.
 *  - With the box empty, keys 1-9 open the 1st-9th page of the list (the numbers are shown beside each page).
 * It lists exactly the pages the signed-in user sees in the sidebar (the caller passes the already role/Menu-Access-filtered items), so it can never open a page the user cannot see.
 */
export interface QuickPage { to: string; label: string; icon: string }

export function QuickSearch({ pages }: { pages: QuickPage[] }) {
  const navigate = useNavigate()
  const [open, setOpen] = useState(false)
  const [q, setQ] = useState('')
  const [idx, setIdx] = useState(0)
  const inputRef = useRef<HTMLInputElement>(null)

  const results = useMemo(() => {
    const t = q.trim().toLowerCase()
    if (!t) return pages
    const starts = pages.filter((p) => p.label.toLowerCase().startsWith(t))
    const rest = pages.filter((p) => !p.label.toLowerCase().startsWith(t) && p.label.toLowerCase().includes(t))
    return [...starts, ...rest]
  }, [pages, q])

  const close = () => { setOpen(false); setQ(''); setIdx(0) }
  const go = (p?: QuickPage) => { if (!p) return; close(); navigate(p.to) }

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'F2' || ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k')) {
        e.preventDefault(); setOpen(true); return
      }
      if (e.key === 'Escape' && open) { e.preventDefault(); close() }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [open])

  useEffect(() => { if (open) setTimeout(() => inputRef.current?.focus(), 0) }, [open])
  useEffect(() => { setIdx(0) }, [q])

  const onInputKey = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); setIdx((i) => Math.min(i + 1, results.length - 1)) }
    else if (e.key === 'ArrowUp') { e.preventDefault(); setIdx((i) => Math.max(i - 1, 0)) }
    else if (e.key === 'Enter') { e.preventDefault(); go(results[idx]) }
    else if (!q && /^[1-9]$/.test(e.key)) { e.preventDefault(); go(results[Number(e.key) - 1]) }
  }

  return (
    <>
      <button type="button" className="btn btn-sm" onClick={(e) => { e.stopPropagation(); setOpen(true) }}
        title="Search pages (F2)" aria-label="Search pages"
        style={{ marginLeft: 12, display: 'inline-flex', alignItems: 'center', gap: 8, minWidth: 190, justifyContent: 'space-between' }}>
        <span>🔍 Search pages…</span>
        <kbd style={{ fontSize: 11, padding: '0 5px', border: '1px solid #bbb', borderRadius: 4 }}>F2</kbd>
      </button>
      {open && (
        <div role="dialog" aria-modal="true" aria-label="Search pages" onClick={close}
          style={{ position: 'fixed', inset: 0, background: 'rgba(0,0,0,.4)', zIndex: 2000, display: 'flex', justifyContent: 'center', alignItems: 'flex-start', paddingTop: '12vh' }}>
          <div onClick={(e) => e.stopPropagation()}
            style={{ width: 'min(560px, 92vw)', background: '#fff', color: '#222', borderRadius: 12, boxShadow: '0 20px 50px rgba(0,0,0,.35)', overflow: 'hidden' }}>
            <input ref={inputRef} value={q} onChange={(e) => setQ(e.target.value)} onKeyDown={onInputKey}
              placeholder="Type a page name, press Enter…  (↑ ↓ to move, 1–9 to jump, Esc to close)"
              style={{ width: '100%', boxSizing: 'border-box', padding: '14px 16px', fontSize: 16, border: 0, borderBottom: '1px solid #e3e3e3', outline: 'none' }} />
            <div style={{ maxHeight: '55vh', overflowY: 'auto' }}>
              {results.length === 0 && <div style={{ padding: 16, color: '#777' }}>No page matches “{q}”.</div>}
              {results.map((p, i) => (
                <div key={p.to} onClick={() => go(p)} onMouseEnter={() => setIdx(i)}
                  style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '10px 16px', cursor: 'pointer', background: i === idx ? '#eef4ff' : 'transparent' }}>
                  <span style={{ width: 22, textAlign: 'center' }}>{p.icon}</span>
                  <span style={{ flex: 1 }}>{p.label}</span>
                  {i < 9 && <kbd style={{ fontSize: 11, padding: '0 6px', border: '1px solid #ccc', borderRadius: 4, color: '#666' }}>{i + 1}</kbd>}
                </div>
              ))}
            </div>
          </div>
        </div>
      )}
    </>
  )
}
