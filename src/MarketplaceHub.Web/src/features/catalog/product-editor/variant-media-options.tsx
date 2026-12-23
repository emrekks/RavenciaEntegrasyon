// The tiles of "Varyant Görsellerini Seç" / "Seçeneklere Görsel Ata". The model's size chart is not a choice: it goes
// last with every variant of every colour card on every marketplace, whatever a variant was assigned (the server's
// PublicationVariantMedia, owner 12.11.2026: "51bcy beden tablosu seçilmemiş neden?"). Its tile is therefore shown
// ticked and locked, with "Otomatik eklenir (sonda)", and no click or Görselleri Kaldır changes it.
import { useEffect, useState } from 'react'
import { UiIcon } from '../../../shared/components'
import { thumbnailImage } from '../../../shared/product-thumbnail'
import { isSizeChartRef } from './size-chart-order'

export type ProductMediaOption = { value: string; label: string; url?: string; file?: File }

export const SIZE_CHART_AUTOMATIC_NOTE = 'Otomatik eklenir (sonda)'
const SIZE_CHART_AUTOMATIC_HINT = 'Beden tablosu her varyantın görsellerine sonda otomatik eklenir; seçimi değiştirilemez.'

export function VariantImageIcon() {
  return <svg className="variant-media-icon" viewBox="0 0 24 24" focusable="false" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2" /><circle cx="8.5" cy="9" r="1.5" /><path d="m4 17 5-5 3 3 2-2 6 6" /></svg>
}

// A click on a tile: the chart never toggles; a list left with the chart alone is no assignment (the variant then goes
// with its card's gallery, the chart last), never "only the chart".
export function toggleVariantMediaRef(options: readonly ProductMediaOption[], selectedRefs: readonly string[], value: string, chartKey: string | null): string[] {
  if (isSizeChartRef(value, chartKey)) return [...selectedRefs]
  const next = selectedRefs.includes(value) ? selectedRefs.filter(ref => ref !== value) : [...selectedRefs, value]
  return withoutChartOnly(options.filter(item => next.includes(item.value)).map(item => item.value), chartKey)
}

export function withoutChartOnly(refs: readonly string[], chartKey: string | null): string[] {
  return refs.length && refs.every(ref => isSizeChartRef(ref, chartKey)) ? [] : [...refs]
}

// The row icon's count and hint: the outgoing list (the chart last, counted once) said as "N görsel + beden tablosu".
// An unassigned row of a gallery shared by several colours (sharedGallery given) shows 0 (its pictures are not its colour's
// alone; the list sent is unchanged), the hint naming the pictures it goes with: all the gallery's, or, when some are
// assigned to other colours (trimmed), those no other colour holds, N always being the outgoing list's pictures.
// The pictures a row goes with, the size chart left out: the N of the row's hint (the save's colour hint says the same N).
export function outgoingPictureCount(outgoing: { refs: readonly string[] } | undefined, chartKey: string | null): number {
  const refs = outgoing?.refs ?? []
  return refs.length - (refs.some(ref => isSizeChartRef(ref, chartKey)) ? 1 : 0)
}

export function variantMediaHint(outgoing: { refs: readonly string[]; assigned: boolean } | undefined, chartKey: string | null, sharedGallery?: { trimmed: boolean }): { count: number; hint: string } {
  const refs = outgoing?.refs ?? []
  const withChart = refs.some(ref => isSizeChartRef(ref, chartKey))
  const pictures = outgoingPictureCount(outgoing, chartKey)
  const said = withChart ? `${pictures} görsel + beden tablosu` : `${pictures} görsel`
  if (!outgoing?.assigned && sharedGallery && (pictures > 0 || sharedGallery.trimmed)) {
    // The panel holds a send that takes pictures until this row has one of its own colour (blockedByVariantPictures), so nothing here "goes".
    const chartNote = withChart ? '; beden tablosu sonda, otomatik' : ''
    const waits = 'görsel isteyen gönderimler atamanızı bekler'
    const goes = pictures === 0 ? `görselsiz kalır, galeridekilerin hepsi başka renklere atanmış${withChart ? ' (yalnız beden tablosu var)' : ''}; ${waits}`
      : sharedGallery.trimmed ? `görselsiz sayılır (başka renge atanmamış ${pictures} görsel var${chartNote}), ${waits}`
        : `görselsiz sayılır (galerideki ${pictures === 1 ? '' : `${pictures} `}görsel ortak${chartNote}), ${waits}`
    return { count: 0, hint: `Bu varyanta görsel atanmadı: ${goes}. Renge göre ayırmak için Seçeneklere Görsel Ata.` }
  }
  const hint = outgoing?.assigned ? `Bu varyanta atanan ${said} ile gider (beden tablosu sonda, otomatik)`
    : refs.length ? `Atama yok: kartın galerisinden ${said} ile gider (diğer renklere atananlar hariç${withChart ? '; beden tablosu sonda, otomatik' : ''})`
      : 'Atama yok, gidecek görsel yok'
  return { count: refs.length, hint }
}

// The window's frames are about 117 px wide on a desktop and 148 px on a phone: a small copy (thumbnailImage) is asked for, never the original (1200 x 1800, over 1 MB each).
export const MEDIA_OPTION_FRAME_WIDTH = 148
export const MEDIA_OPTION_SIZES = '(max-width: 760px) 148px, 117px'

export function MediaOptionThumb({ option, selected, automatic = false, onClick }: { option: ProductMediaOption; selected: boolean; automatic?: boolean; onClick: () => void }) {
  const [src, setSrc] = useState(option.url ?? '')
  // 0: the small copy (own photos and Trendyol's CDN), 1: the original, then the icon. A picked file keeps its object URL.
  const [stage, setStage] = useState(0)
  useEffect(() => {
    if (!option.file) return
    const objectUrl = URL.createObjectURL(option.file)
    setSrc(objectUrl)
    setStage(0)
    return () => URL.revokeObjectURL(objectUrl)
  }, [option.file])
  useEffect(() => { if (!option.file) { setSrc(option.url ?? ''); setStage(0) } }, [option.file, option.url])
  const small = src && !option.file ? thumbnailImage(src, MEDIA_OPTION_FRAME_WIDTH) : null
  const sources = [...new Set(small ? [small.src, src] : src ? [src] : [])]
  const shown = sources[stage] ?? null
  const srcSet = small && shown === small.src ? small.srcSet : undefined
  const ticked = automatic || selected
  const label = automatic ? `${option.label}, Beden Tablosu` : option.label
  return <button type="button" className={`variant-media-option ${ticked ? 'selected' : ''}${automatic ? ' is-automatic' : ''}`}
    aria-label={automatic ? `${label}: ${SIZE_CHART_AUTOMATIC_NOTE}` : `${option.label}${selected ? ' seçimini kaldır' : ''}`}
    aria-pressed={ticked} aria-disabled={automatic || undefined} title={automatic ? SIZE_CHART_AUTOMATIC_HINT : undefined}
    onClick={automatic ? undefined : onClick}>
    <span className="variant-media-option-image">{shown
      ? <img key={shown} src={shown} srcSet={srcSet} sizes={srcSet ? MEDIA_OPTION_SIZES : undefined} alt="" loading="lazy" decoding="async" onError={() => setStage(value => value + 1)} />
      : <VariantImageIcon />}
      {automatic && <span className="variant-media-option-note" title={SIZE_CHART_AUTOMATIC_NOTE}>Otomatik</span>}</span>
    <span className="variant-media-option-label" title={label}>{automatic ? 'Beden Tablosu' : label}</span>
    <i aria-hidden="true">{ticked ? <UiIcon name="check" /> : null}</i>
  </button>
}
