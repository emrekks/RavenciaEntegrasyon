import { Suspense } from 'react'
import { lazyPage } from '../../shared/lazy-page'
import { useNavigate } from 'react-router'

// Ürünler › Pazaryeriyle Karşılaştır: the comparison start window for the chosen products' models. A small entry the
// products list loads on demand; the window (and its styles) loads behind it, so the list carries none of it.
const StartComparisonDialog = lazyPage(() => import('./MarketplaceComparison').then(module => ({ default: module.StartComparisonDialog })))

export default function ProductComparisonEntry({ productIds, onClose }: { productIds: string[]; onClose: () => void }) {
  const navigate = useNavigate()
  return <Suspense fallback={null}>
    <StartComparisonDialog productIds={productIds} onClose={onClose} onStarted={() => { onClose(); navigate('/jobs?sekme=pazaryeri-karsilastirma') }} />
  </Suspense>
}
