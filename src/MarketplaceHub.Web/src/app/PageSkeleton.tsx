import { BrandSymbol } from '../shared/components/BrandSymbol'
import { readStoredItem } from '../shared/local-storage'
import { lastPageLayout } from '../shared/boot'
import './page-skeleton.css'

export type PageSkeletonKind = 'orders' | 'list' | 'products' | 'dashboard' | 'reports' | 'plain'

// The page's blocks while its code or the sign-in check is still on the way: the same content area (`.content`, its padding)
// with grey blocks. The sizes are those the page showed last at this window width (shared/boot.ts rememberPageLayout, kept
// when the page is left), so the page takes their place without moving anything; without one, the heights the page's own
// header, cards, filters and list take at a desktop width (page-skeleton.css).
const blocks: Record<PageSkeletonKind, string[]> = {
  orders: ['head', 'orders-cards', 'filters', 'panel'],
  list: ['head', 'cards', 'filters', 'panel'],
  products: ['head', 'products-cards', 'filters', 'panel'],
  dashboard: ['head', 'cards-2', 'panel'],
  reports: ['head-tall', 'bar', 'tabs', 'panel'],
  plain: ['head', 'panel'],
}

/** The menu column's state the shell opens with (App.tsx Shell): the content area is narrower beside a pinned menu. */
export const sidebarPinnedSetting = () => readStoredItem('ravencia.sidebarPinned') !== 'false'

export function PageSkeleton({ kind }: { kind: PageSkeletonKind }) {
  const kept = lastPageLayout(window.location.pathname + window.location.search, sidebarPinnedSetting())
  const names = blocks[kind]
  // A kept layout places each block itself (its space above, its height), in one plain column of its own: the gaps of the
  // pages' content areas differ by page and screen (phone-spacing.css sets them !important).
  return <section className="content rv-page-skeleton" data-route-skeleton aria-busy="true" aria-label="Ekran hazırlanıyor">
    {kept
      ? <div className="rv-sk-kept">{kept.map(([space, height], index) => <div key={index} className={`rv-sk rv-sk-${names[index] ?? 'panel'}`} style={{ marginTop: space, height, minHeight: 0 }} aria-hidden="true" />)}</div>
      : names.map((block, index) => <div key={index} className={`rv-sk rv-sk-${block}`} aria-hidden="true" />)}
  </section>
}

/** The skeleton of the page an address opens (the main pages; any other gets a header and one block). */
export function skeletonKindFor(pathname: string): PageSkeletonKind {
  const path = pathname.replace(/\/+$/, '') || '/'
  if (path === '/orders') return 'orders'
  if (path === '/products') return 'products'
  if (path === '/returns' || path === '/invoices') return 'list'
  if (path === '/' || path === '/dashboard') return 'dashboard'
  return path === '/reports' ? 'reports' : 'plain'
}

// The workspace while the sign-in check answers on a load of a browser that holds a session (shared/boot.ts): the shell's
// own frame (the same classes: menu column at its pinned or narrow width, the top bar's height) with the brand in the menu
// and the page's skeleton, so the shell and the page fill it in place when the answer comes.
export function ShellSkeleton({ pathname }: { pathname: string }) {
  const pinned = sidebarPinnedSetting()
  return <div className={`app-shell stitch-shell ${pinned ? 'sidebar-pinned' : 'sidebar-collapsed'}`} data-shell-skeleton>
    <aside aria-hidden="true"><div className="sidebar-brand-row"><span className="sidebar-brand-home"><span className="stitch-brand-mark"><BrandSymbol /></span><span className="brand wordmark"><strong>Ravencia</strong></span></span></div></aside>
    <main><header className="rv-topbar" aria-hidden="true" /><PageSkeleton kind={skeletonKindFor(pathname)} /></main>
  </div>
}
