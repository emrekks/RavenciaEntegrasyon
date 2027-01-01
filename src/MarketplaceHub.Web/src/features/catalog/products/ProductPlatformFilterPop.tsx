import { useState, type KeyboardEvent } from 'react'
import { RrAnchor, RrIcon, RrLogo } from '../../../shared/ui/rr-components'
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

// Arrow keys move the pick inside a radiogroup.
function arrowKeys(event: KeyboardEvent<HTMLElement>) {
  const step = { ArrowRight: 1, ArrowDown: 1, ArrowLeft: -1, ArrowUp: -1 }[event.key]
  if (!step) return
  const radios = [...event.currentTarget.querySelectorAll<HTMLButtonElement>('[role="radio"]')]
  const index = radios.indexOf(document.activeElement as HTMLButtonElement)
  event.preventDefault()
  radios[(index + step + radios.length) % radios.length].focus()
}

// Platform Durumu column filter: one row of platform logos on top, one list of statuses under it. A status pick applies
// at once; "Tüm Durumlar" clears the filter. A platform alone has no filter value, so its pick only changes the scope.
export function ProductPlatformFilterPop({ value, platforms, onPick, close }: { value: string; platforms: string[]; onPick: (value: string) => void; close: () => void }) {
  const [scope, setScope] = useState(() => scopeOf(value) || ALL_SCOPE)
  const scopes = [{ code: ALL_SCOPE, title: 'Tüm Pazaryerleri' }, ...productPlatformFilterGroups.map(group => ({ code: logoCode(group.label), title: group.label }))]
  const group = scope === ALL_SCOPE ? allPlatformsFilterGroup : productPlatformFilterGroups.find(item => logoCode(item.label) === scope)


  // The summary names stores, not codes: a name of a known platform in any letter case is no extra chip, and the same name counts once.
  const known = new Set(scopes.map(item => item.code)), seen = new Set<string>()
  const extras = platforms.filter(name => { const key = logoCode(name.trim()); if (!key || known.has(key) || seen.has(key)) return false; seen.add(key); return true })
  const pickStatus =(picked: string) => { onPick(picked); close() }

  return <div className="rr-pop rr-pfp" role="dialog" aria-label="Platform Durumu">
    <div className="rr-ph"><span>Platform Durumu</span>{value && <button type="button" className="rr-btn rr-link" onClick={() => pickStatus('')}>Temizle</button>}</div>
    {/* eslint-disable-next-line jsx-a11y/interactive-supports-focus -- the radios inside are the tab stops; the group only routes arrow keys */}
    <div className="rr-pfp-scopes" role="radiogroup" aria-label="Platform" onKeyDown={arrowKeys}>
      {scopes.map(item => {
        const on = scope === item.code
        return <button key={
          item.code
        }
          type="button"
          role="radio"
          aria-checked={
          on
        }
          title={
          item.title
        }
          className={
          `rr-pfp-scope${on ? ' rr-on' : ''}`
        }
          onClick={
          () => setScope(item.code)
        }>
          {item.code === ALL_SCOPE ? 'Tümü' : <RrLogo code={item.code} />}
        </button>
      })}
      {extras.map(name => <button key={name} type="button" role="radio" aria-checked={value === name} title={name} className={`rr-pfp-scope${value === name ? ' rr-on' : ''}`} onClick={() => pickStatus(name)}>{name}</button>)}
    </div>
    {group && <>
      <div className="rr-pfp-head">{scope === ALL_SCOPE ? 'Herhangi Bir Pazaryerinde' : group.label}</div>
      {/* eslint-disable-next-line jsx-a11y/interactive-supports-focus -- the radios inside are the tab stops; the group only routes arrow keys */}
      <div className="rr-pfp-list" role="radiogroup" aria-label="Durum" onKeyDown={arrowKeys}>
        {[{ value: '', label: 'Tüm Durumlar', sub: 'Filtresiz' }, ...(group?.options ?? [])].map(option => {
          const on = option.value ? value === option.value : !value || scopeOf(value) !== scope
          return <button key={
            option.label
          }
            type="button"
            role="radio"
            aria-checked={
            on
          }
            title={
            option.sub
          }
            className={
            `rr-pfp-opt${on ? ' rr-on' : ''}`
          }
            onClick={
            () => pickStatus(option.value)
          }>
            <span className="rr-radio" aria-hidden="true" />
            <span className="rr-pfp-name">{option.label}</span>
            <span className="rr-pfp-sub">{option.sub}</span>
          </button>
        })}
      </div>
    </>}
  </div>
}

// What the Platform field says: "Trendyol: Aktif", "Tüm Platformlar: Hatalı", a store name, or Tümü.
function platformLabel(value: string) {
  if (!value) return 'Tümü'
  const group = [allPlatformsFilterGroup, ...productPlatformFilterGroups].find(item => item.options.some(option => option.value === value))
  const option = group?.options.find(item => item.value === value)
  return group && option ? `${group.label}: ${option.label}` : value
}

// The same menu as a field: the phone's Filtre sheet (no table head there) and the Toplu İşlemler panel.
export function ProductPlatformField({ value, platforms, onPick, className = '' }: { value: string; platforms: string[]; onPick: (value: string) => void; className?: string }) {
  return <div className={`rr-fld ${className}`}><small>Platform</small>
    <RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="dialog" aria-expanded={open} onClick={toggle}>
      <span>{platformLabel(value)}</span><RrIcon name="chev" /></button>}>
      {close => <ProductPlatformFilterPop value={value} platforms={platforms} onPick={onPick} close={close} />}
    </RrAnchor>
  </div>
}
