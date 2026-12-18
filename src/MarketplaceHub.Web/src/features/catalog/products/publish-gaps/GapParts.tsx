import { Fragment, useId, type ReactNode } from 'react'
import { UiIcon } from '../../../../shared/components'
import { PlatformSquareMark } from '../../../../shared/platform-square-mark'
import { RrThumb } from '../../../../shared/ui/rr-components'
import type { LightboxImage } from '../../shared'
import { count, pathParts } from './gap-texts'
import type { GapModel, MappedCategory } from './gap-types'
import type { StepState } from './gap-steps'

// A store as the tab names it: its platform, or the store's own name where two stores share one.
export type GapStore = { id: string; platformCode: string; name: string }

export function StoreName({ store }: { store: GapStore | undefined }) {
  return store ? <span className="pg-store"><PlatformSquareMark code={store.platformCode} name={store.name} size="sm" />{store.name}</span> : <span className="pg-store">Panel</span>
}

// What a save refused, or why a kept mapping asks again: one line under its row.
export function GapNote({ store, tone, children }: { store?: string; tone: 'error' | 'info'; children: ReactNode }) {
  return <p className={`pg-note is-${tone}`} role={tone === 'error' ? 'alert' : undefined}>{store && <b>{store}: </b>}{children}</p>
}

// A model's picture as the product list has it (the family gallery's first); a press opens it large, in the list's own preview.
export type ModelPictures = { of: (model: GapModel) => string | null; title: (model: GapModel) => string; open: (image: LightboxImage) => void }

// A link to the picture (a new tab with the middle button), which opens the preview when pressed. Not a <button>: inside the window
// the shell's plain-button rule (design-system.css, unlayered) would pad it into a 36 px control.
export function ModelThumb({ model, pictures }: { model: GapModel; pictures: ModelPictures }) {
  const url = pictures.of(model)
  const title = pictures.title(model)
  const alt = `${model.code} ${title}`.trim()
  if (!url) return <span className="pg-thumb"><RrThumb src={null} frame={28} alt={alt} /></span>
  return <a className="pg-thumb" href={url} target="_blank" rel="noreferrer" aria-label={`${alt} görselini büyüt`} title="Görseli büyüt"
    onClick={event => { event.preventDefault(); pictures.open({ url, title: title || model.code, modelCode: model.code }) }}><RrThumb src={url} frame={28} alt={alt} /></a>
}

// The first models of a row, side by side.
export function ModelThumbs({ models, pictures, shown = 3 }: { models: readonly GapModel[]; pictures: ModelPictures; shown?: number }) {
  return <span className="pg-thumbs">
    {models.slice(0, shown).map(model => <ModelThumb key={model.key} model={model} pictures={pictures} />)}
    {models.length > shown && <span className="pg-thumbs-more">+{count(models.length - shown)}</span>}
  </span>
}

// "Bebek Giyim › Kız Bebek › Gömlek & Bluz": a store's category by its whole path.
export function CategoryPath({ category }: { category: MappedCategory }) {
  const parts = pathParts(category)
  return <span className="pg-path" title={parts.join(' › ')}>{parts.map((part, index) => <Fragment key={index}>{index > 0 && <i aria-hidden="true">›</i>}<span>{part}</span></Fragment>)}</span>
}

// A numbered step: its head opens and closes it; a done step has a tick, a locked one a lock and no body.
export function StepCard({ number, title, subtitle, state, unsaved, open, current, onToggle, children }: {
  number: number
  title: string
  subtitle?: ReactNode
  state: StepState
  unsaved: boolean
  open: boolean
  current: boolean
  onToggle: () => void
  children: ReactNode
}) {
  const id = useId()
  const locked = state === 'locked'
  const shown = open && !locked
  const mark = state === 'done' ? <UiIcon name="check" size={14} /> : locked ? <UiIcon name="lock" size={14} /> : count(number)
  return <section className={`pg-step is-${state}${current ? ' is-current' : ''}${shown ? ' is-expanded' : ''}`} aria-labelledby={`${id}-title`}>
    {/* The line inside carries the head's spacing: the shell's plain-button rule sets the button's own padding. */}
    <button type="button" className="pg-step-head" aria-expanded={locked ? undefined : shown} aria-controls={shown ? `${id}-body` : undefined} disabled={locked} onClick={onToggle}>
      <span className="pg-step-line">
        <span className="pg-step-num" aria-hidden="true">{mark}</span>
        <span className="sr-only">{`${count(number)}. adım${state === 'done' ? ', tamam' : state === 'locked' ? ', kilitli' : ''}: `}</span>
        <span className="pg-step-title"><b id={`${id}-title`}>{title}</b>{subtitle && <small>{subtitle}</small>}</span>
        {unsaved && <span className="pg-tag is-warning">Kaydedilmedi</span>}
        {state === 'reading' && <span className="pg-tag"><UiIcon name="loader" size={14} />Okunuyor</span>}
        {!locked && <UiIcon name="chevronDown" size={16} className="pg-step-chevron" />}
      </span>
    </button>
    {shown && <div className="pg-step-body" id={`${id}-body`}>{children}</div>}
  </section>
}

// A step's own save: what it does in a line, Vazgeç while something is chosen, and Kaydet.
export function StepSave({ hint, chosen, busy, saving, canSave, onDiscard, onSave }: {
  hint: ReactNode
  chosen: number
  busy: boolean
  saving: boolean
  canSave: boolean
  onDiscard: () => void
  onSave: () => void
}) {
  return <div className="pg-step-save">
    <small>{hint}</small>
    {canSave && <span className="pg-actions">
      {chosen > 0 && <button type="button" className="pg-button" disabled={busy} onClick={onDiscard}>Vazgeç</button>}
      <button type="button" className="pg-button is-primary" disabled={busy || !chosen} aria-busy={saving || undefined} onClick={onSave}>{saving ? 'Kaydediliyor…' : 'Kaydet'}</button>
    </span>}
  </div>
}
