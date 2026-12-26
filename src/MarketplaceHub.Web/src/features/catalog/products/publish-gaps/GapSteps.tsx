import { useState, type ReactNode } from 'react'
import { UiIcon } from '../../../../shared/components'
import { locative } from '../../../../shared/job-outcome'
import { CategoryStepBody } from './CategoryStep'
import { BlockedBody, FieldBody } from './OtherSteps'
import { StepCard, type GapStore, type ModelPictures } from './GapParts'
import { ImageBody, ProductFieldBody, fieldNeed, productStepText, type EditProduct } from './ProductSteps'
import { ValueStepBody, valueStepWhere, type CategoryPaths } from './ValueStep'
import { count } from './gap-texts'
import { productsView, type CategoryStep, type GapStep, type ShownStep } from './gap-steps'
import type { ConnectionGap, FailedCheck, FieldMappingGap, MappedCategory, ProductFieldGap, PublishGaps, VariantImageGap } from './gap-types'
import type { GapWork } from './use-gap-choices'

type Props = {
  view: string
  steps: readonly ShownStep[]
  // The store the steps are of; none under "Ürün Bilgileri".
  store: GapStore | undefined
  stores: readonly GapStore[]
  gaps: PublishGaps
  work: GapWork
  canSave: boolean
  busy: boolean
  pictures: ModelPictures
  imageRead: { key: string; error?: string } | null
  onMapField: (gap: FieldMappingGap) => void
  onFill: (gap: ProductFieldGap) => void
  onAssign: (gap: VariantImageGap) => void
  onEdit: EditProduct
  onMapBrand: (gap: ConnectionGap) => void
  onRetryStore: (connectionId: string) => void
  onRetryCheck: (check: FailedCheck) => void
}

// The chosen view's steps, numbered, as an accordion. The category step stays open (it shows where every category stands) with the
// step to do now; a save ticks its step once the check after it is back, and the next one opens. A head opens or closes its step.
export function GapSteps(props: Props) {
  const { steps, store, gaps } = props
  const [expanded, setExpanded] = useState<ReadonlySet<string> | null>(null)
  const current = (steps.find(step => step.state === 'open' || step.state === 'reading') ?? steps.find(step => step.state !== 'done'))?.key
  const category = steps.find(step => step.kind === 'category')?.key
  // What stands before everything else (a store's connection, a check that failed) is open as well.
  const blocked = steps.find(step => step.kind === 'blocked' && step.state !== 'done')?.key
  const defaults = new Set([category, current, blocked].filter((key): key is string => Boolean(key)))
  const shown = expanded ?? defaults
  const toggle = (key: string) => setExpanded(() => { const next = new Set(shown); if (next.has(key)) next.delete(key); else next.add(key); return next })
  // A step saved whole goes back to the plain order: the category step and the step to do now are open, so the step that comes next (a
  // category's values, read again right after) opens by itself.
  const saved = (all: boolean) => { if (all) setExpanded(null) }
  const categoryStep = steps.find(step => step.live?.kind === 'category')?.live as CategoryStep | undefined
  const paths: CategoryPaths = group => {
    const ids = new Set(group.flatMap(gap => gap.categoryIds))
    const found = new Map<string, MappedCategory>()
    for (const cell of categoryStep?.cells ?? []) if (ids.has(cell.gap.categoryId) && cell.gap.current) found.set(cell.gap.current.externalId, cell.gap.current)
    return [...found.values()]
  }
  const waiting = store ? gaps.waiting.filter(item => item.connectionId === store.id) : []
  return <div className="pg-steps">
    {steps.map((step, index) => <StepItem key={step.key} {...props} step={step} number={index + 1} open={shown.has(step.key)} current={step.key === current} paths={paths}
      onToggle={() => toggle(step.key)} onSaved={saved}>
      {step.kind === 'category' && waiting.map(item => <p key={item.key} className="pg-waiting" role="status">
        <UiIcon name="loader" size={14} />{store?.name} {item.categoryName} kategorisinin özellikleri alınıyor… Renk, beden gibi eksikler varsa ayrı adım olarak eklenecek.
      </p>)}
    </StepItem>)}
  </div>
}

function StepItem({ step, number, open, current, paths, onToggle, onSaved, children, ...props }: Props & {
  step: ShownStep
  number: number
  open: boolean
  current: boolean
  paths: CategoryPaths
  onToggle: () => void
  onSaved: (all: boolean) => void
  children?: ReactNode
}) {
  const { live } = step
  return <>
    <StepCard number={number} title={step.title} subtitle={live ? subtitle(live, step, props, paths) : 'Tamamlandı'} state={step.state} unsaved={step.unsaved} open={open} current={current} onToggle={onToggle}>
      {live ? <StepBody live={live} step={step} paths={paths} onSaved={onSaved} {...props} /> : <p className="pg-step-done">Bu adımda eksik kalmadı.</p>}
    </StepCard>
    {children}
  </>
}

function subtitle(live: GapStep, step: ShownStep, { store, stores, work }: Props, paths: CategoryPaths): ReactNode {
  const name = store?.name ?? ''
  switch (live.kind) {
    case 'category': {
      const lacking = live.cells.filter(cell => cell.lacking)
      if (lacking.length === 1) return `${lacking[0].row.name} için ${name} kategorisini seçin`
      if (lacking.length) return `${count(lacking.length)} panel kategorisi için ${name} kategorisini seçin`
      if (live.cells.some(cell => work.changing.has(cell.gap.key))) return 'Yeni kategoriyi seçip kaydedin'
      return `Ürünleriniz ${locative(name)} şu kategorilerde duruyor`
    }
    case 'value': return step.state === 'locked' ? `Kategoriyi kaydedince açılır; ${live.name} değerleri seçtiğiniz kategoriye göre listelenir.` : valueStepWhere(live, paths)
    case 'product': return store ? productStepText(live.gaps) : fieldNeed(live.gaps[0], stores) || productStepText(live.gaps)
    case 'field': return `${count(live.gaps.length)} zorunlu alan eşlenmemiş`
    case 'images': return `${count(live.gaps.length)} modelde varyant görseli eksik`
    case 'blocked': return live.connections[0]?.title ?? `${count(live.checks.length)} kontrol yapılamadı`
  }
}

function StepBody({ live, step, paths, onSaved, view, store, stores, work, canSave, busy, pictures, imageRead, onMapField, onFill, onAssign, onEdit, onMapBrand, onRetryStore, onRetryCheck }: Props & {
  live: GapStep
  step: ShownStep
  paths: CategoryPaths
  onSaved: (all: boolean) => void
}) {
  switch (live.kind) {
    case 'category': return store ? <CategoryStepBody step={live} store={store} work={work} canSave={canSave} busy={busy} pictures={pictures} onSaved={onSaved} /> : null
    case 'value':
      if (step.state === 'reading') return <p className="pg-waiting" role="status"><UiIcon name="loader" size={14} />{store?.name} yeniden okunuyor; değerler birazdan burada listelenir.</p>
      return store ? <ValueStepBody step={live} store={store} work={work} canSave={canSave} busy={busy} paths={paths} onSaved={onSaved} /> : null
    case 'product': return <ProductFieldBody gaps={live.gaps} stores={stores} titled={view !== productsView && live.gaps.length > 1} work={work} busy={busy} pictures={pictures} onFill={onFill} onEdit={onEdit} />
    case 'field': return <FieldBody gaps={live.gaps} canSave={canSave} busy={busy} onMapField={onMapField} />
    case 'images': return <ImageBody gaps={live.gaps} work={work} busy={busy} canAssign={canSave} read={imageRead} pictures={pictures} onAssign={onAssign} onEdit={onEdit} />
    case 'blocked': return <BlockedBody connections={live.connections} checks={live.checks} busy={busy} canSave={canSave} onMapBrand={onMapBrand} onRetryStore={onRetryStore} onRetryCheck={onRetryCheck} />
  }
}
