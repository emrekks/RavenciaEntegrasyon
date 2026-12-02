import { useLayoutEffect, useRef, useState, type KeyboardEvent } from 'react'
import { RrLogo } from '../../../shared/ui/rr-components'
import { allPlatformsFilterGroup, productPlatformFilterGroups } from '../product-platform-filter'
import './product-platform-filter-pop.css'

const ALL_SCOPE = 'ALL'

// The scope (Tümü or one marketplace) a stored filter value belongs to; a plain platform name has no status part.
function scopeOf(value: string) {
  return value.includes(':') ? value.split(':')[0] : ''
}

function logoCode(label: string) {
  return label.toLocaleUpperCase('tr-TR').replace('İ', 'I')
}

// Arrow keys move the pick inside a radiogroup, Home and End jump to its ends.
function arrowKeys(event: KeyboardEvent<HTMLElement>) {
  if (!['ArrowRight', 'ArrowDown', 'ArrowLeft', 'ArrowUp', 'Home', 'End'].includes(event.key)) return
  const radios = Array.from(event.currentTarget.querySelectorAll<HTMLButtonElement>('[role="radio"]'))
  const index = radios.indexOf(document.activeElement as HTMLButtonElement)
  if (index < 0) return
  event.preventDefault()
  const forward = event.key === 'ArrowRight' || event.key === 'ArrowDown'
  const next = event.key === 'Home' ? 0 : event.key === 'End' ? radios.length - 1 : (index + (forward ? 1 : -1) + radios.length) % radios.length
  radios[next].focus()
}

// Platform Durumu column filter: one row of platform logos on top, one list of statuses under it. A status pick applies
// at once; "Tüm Durumlar" clears the filter. A platform alone has no filter value, so its pick only changes the scope.
export function ProductPlatformFilterPop({ value, extraPlatforms, onPick, close }: { value: string; extraPlatforms: string[]; onPick: (value: string) => void; close: () => void }) {
  const [scope, setScope] = useState(() => scopeOf(value) || (value ? '' : ALL_SCOPE))
  const list = useRef<HTMLDivElement>(null)
  const scopes = [{ code: ALL_SCOPE, label: 'Tümü', title: 'Tüm Pazaryerleri' }, ...productPlatformFilterGroups.map(group => ({ code: logoCode(group.label), label: group.label, title: group.label }))]
  const group = scope === ALL_SCOPE ? allPlatformsFilterGroup : productPlatformFilterGroups.find(item => logoCode(item.label) === scope)
  const legacyValue = Boolean(value) && !value.includes(':')
  const states = group?.options ?? []

  // A description that does not fit its row is hidden (the row keeps it as its title), never shown cut.
  useLayoutEffect(() => {
    list.current?.querySelectorAll<HTMLElement>('.rr-pfp-sub').forEach(node => {
      node.style.visibility = ''
      node.style.visibility = node.scrollWidth > node.clientWidth + 1 ? 'hidden' : ''
    })
  }, [scope])

  const pickStatus = (picked: string) => { onPick(picked); close() }

  return <div className="rr-pop rr-pfp" role="dialog" aria-label="Platform Durumu">
    <div className="rr-ph"><span>Platform Durumu</span>{value && <button type="button" className="rr-btn rr-link" onClick={() => { onPick(''); close() }}>Temizle</button>}</div>
    {/* eslint-disable-next-line jsx-a11y/interactive-supports-focus -- the checked radio inside is the tab stop; the group only routes arrow keys */}
    <div className="rr-pfp-scopes" role="radiogroup" aria-label="Platform" onKeyDown={arrowKeys}>
      {scopes.map(item => {
        const on = !legacyValue && scope === item.code
        return <button key={item.code} type="button" role="radio" aria-checked={on} aria-label={item.title} title={item.title} tabIndex={on || (legacyValue && item.code === ALL_SCOPE) ? 0 : -1} className={`rr-pfp-scope${on ? ' rr-on' : ''}${item.code === ALL_SCOPE ? ' rr-all' : ''}`} onClick={() => setScope(item.code)}>{item.code === ALL_SCOPE ? item.label : <RrLogo code={item.code} />}</button>
      })}
      {extraPlatforms.map(name => <button key={name} type="button" role="radio" aria-checked={value === name} title={name} tabIndex={-1} className={`rr-pfp-scope rr-all${value === name ? ' rr-on' : ''}`} onClick={() => pickStatus(name)}>{name}</button>)}
    </div>
    {group && <>
      <div className="rr-pfp-head">{scope === ALL_SCOPE ? 'Herhangi Bir Pazaryerinde' : group.label}</div>
      {/* eslint-disable-next-line jsx-a11y/interactive-supports-focus -- the checked radio inside is the tab stop; the group only routes arrow keys */}
      <div ref={list} className="rr-pfp-list" role="radiogroup" aria-label="Durum" onKeyDown={arrowKeys}>
        {[{ value: '', label: 'Tüm Durumlar', sub: scope === ALL_SCOPE ? 'Durum ayrımı olmadan göster' : 'Durum filtresi yok' }, ...states].map(option => {
          const on = option.value ? value === option.value : !legacyValue && (!value || scopeOf(value) !== scope)
          return <button key={option.value || 'all'} type="button" role="radio" aria-checked={on} title={`${option.label} · ${option.sub}`} tabIndex={on ? 0 : -1} className={`rr-pfp-opt${on ? ' rr-on' : ''}`} onClick={() => pickStatus(option.value)}><span className="rr-radio" aria-hidden="true" /><span className="rr-pfp-name">{option.label}</span><span className="rr-pfp-sub">{option.sub}</span></button>
        })}
      </div>
    </>}
  </div>
}
