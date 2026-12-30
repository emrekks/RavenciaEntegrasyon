import { locative } from '../../shared/job-outcome'
import { canonicalKey, matchingKey } from '../../shared/value-matching'
import { leftOutValueText } from './publish-issue-chips'
import { currentValueMapping } from './value-mapping-rule'

export type PublicationAttributeSelection = {
  attributeId: string
  name: string
  isRequired: boolean
  values: Array<{ id: string; label: string }>
  hasCustomValue: boolean
}

export type PublicationAttributeReference = {
  externalId: string
  name: string
  isActive: boolean
  isRequired?: boolean | null
  allowsCustomValue?: boolean | null
}

export type PublicationMappingReference = {
  localId: string
  externalId: string
  snapshotId: string
  status: string
}

export type PublicationValueReferenceSet = {
  snapshotId: string
  items: Array<{ externalId: string; name?: string; isActive: boolean }>
  mappings: PublicationMappingReference[]
}

// A missing value mapping the publish card can fix in place ("Şimdi eşle").
export type PublicationValueMappingFix = {
  externalAttributeId: string
  attributeName: string
  localValueId: string
  valueLabel: string
}

// `externalAttributeId` names the marketplace field the gap is about (the field the category fields window opens on);
// `localValueId` the panel value of a value gap.
// `state`: what is missing — no mapping at all, a mapping on an older list (or not verified), no value on the product, a
// panel value without a marketplace value, or a free value the field does not take; `panelAttribute`: the panel attribute
// the field would map from, when one is known; `fieldName`: the marketplace field, when the gap is named after the panel
// attribute (Materyal for Hepsiburada's Kumaş Tipi). 'conflict': two panel attributes are mapped to one field, which the
// marketplace's publication refuses (AttributeFieldConflict); one of them has to go.
export type PublicationAttributeIssue = {
  attribute: string;
  detail: string;
  fix?: PublicationValueMappingFix;
  externalAttributeId?: string;
  localValueId?: string;
  state?: 'unmapped' | 'stale' | 'no-value' | 'values' | 'custom' | 'conflict';
  panelAttribute?: string;
  fieldName?: string;
  // A 'no-value' or 'custom' gap: the panel attribute whose value the product lacks (or typed), by id and name.
  productAttribute?: { id: string; name: string }
  // A value of an optional field the publication leaves out instead of refusing the card (a warning, never a block).
  leftOut?: boolean
}

export type PublicationAttributeIssues = {
  requiredIssues: PublicationAttributeIssue[]
  optionalWarnings: PublicationAttributeIssue[]
  categoryScope?: string
  // The product's category has no current mapping on the store (none, or one to a category the store no longer lists):
  // the card offers "Kategori Eşle".
  categoryMapping?: 'missing' | 'stale'
  // The mapped category's name and path on the store, and the saved category of a mapping that no longer counts.
  categoryScopeName?: string
  categoryScopePath?: string
  savedCategoryId?: string
  // Fields with a value gap whose value list the panel does not hold yet (the reference read stores them field by field).
  missingValueLists?: string[]
  // The value lists it does hold of the fields with a value gap, by field: what tells one answer for two categories from two.
  valueLists?: Record<string, PublicationValueReferenceSet['items']>
}

// A send that adds variants to a card already on the store joins its live content and replaces its attribute list, so a value the
// first send would leave out blocks there only when the store may hold it (server PublicationLeftOutHistory, read through the
// publication status: AttributeHistory). Known: only a field among heldFieldIds may be held (basis READ: what Trendyol's approved
// list showed in the last seven days, plus the panel's sends since; basis SENDS: the fields the panel's sends carried). Not known
// (an imported card with no recent read, no send known yet): every one may be. The server refuses the same values, so the card and
// the send agree.
export const addsToListingText = 'Trendyol\'da kayıtlı olabilir ve yayındaki karta eklenen varyantlarla silinirdi; eşleyin.'
export type AttributeHistory = { known: boolean; heldFieldIds: readonly string[]; ownWebColors?: readonly string[] | null }

// A colour without a Web Color match goes with the Web Color the store itself shows for it (server TrendyolOwnWebColors): no gap.
export function withoutOwnWebColors<T extends PublicationAttributeIssues | undefined>(issues: T, history?: AttributeHistory | null): T {
  const own = new Set((history?.ownWebColors ?? []).map(matchingKey))
  const goes = (issue: PublicationAttributeIssue) => Boolean(issue.fix) && isWebColorAttributeName(issue.attribute) && own.has(matchingKey(issue.fix!.valueLabel))
  return issues && own.size && issues.requiredIssues.some(goes) ? { ...issues, requiredIssues: issues.requiredIssues.filter(issue => !goes(issue)) } : issues
}
export const lacksWebColorMatch = (issues: PublicationAttributeIssues | undefined) => issues?.requiredIssues.some(issue => issue.fix && isWebColorAttributeName(issue.attribute)) === true

export function blockLeftOutWhenAdding<T extends PublicationAttributeIssues | undefined>(issues: T, addsToListing: boolean, history?: AttributeHistory | null): T {
  if (!issues || !addsToListing || !issues.optionalWarnings.some(issue => issue.leftOut)) return issues
  const mayHold = (issue: PublicationAttributeIssue) => Boolean(issue.leftOut) && (!history?.known || history.heldFieldIds.includes(issue.externalAttributeId ?? ''))
  if (!issues.optionalWarnings.some(mayHold)) return issues
  const blocked = issues.optionalWarnings.filter(mayHold)
    .map(issue => ({ ...issue, leftOut: undefined, detail: `${issue.detail.replace(` ${leftOutValueText}`, '')} ${addsToListingText}` }))
  return { ...issues, requiredIssues: [...issues.requiredIssues, ...blocked], optionalWarnings: issues.optionalWarnings.filter(issue => !mayHold(issue)) }
}

// Every distinct value mapping the card can offer to fix, required ones first.
export function fixableValueMappings(issues: PublicationAttributeIssues | undefined) {
  const seen = new Set<string>()
  const fixes: PublicationValueMappingFix[] = []
  for (const issue of [...(issues?.requiredIssues ?? []), ...(issues?.optionalWarnings ?? [])]) {
    if (!issue.fix) continue
    const key = `${issue.fix.externalAttributeId}:${issue.fix.localValueId}`
    if (seen.has(key)) continue
    seen.add(key)
    fixes.push(issue.fix)
  }
  return fixes
}

function isCustomPanelColorName(name: string) {
  const normalized = name
    .replace(/\[A-TDG\]/gi, '')
    .replace(/\[TDG\]/gi, '')
    .replace(/[\s_-]/g, '')
    .toLocaleUpperCase('tr-TR')
  return normalized === 'RENK' || normalized === 'COLOR' || normalized === 'COLOUR'
}

function isWebColorAttributeName(name: string) {
  return name.replace(/[\s_-]/g, '').toLocaleUpperCase('tr-TR') === 'WEBCOLOR'
    || name.replace(/[\s_-]/g, '').toLocaleUpperCase('tr-TR') === 'WEBCOLOUR'
    || name.replace(/[\s_-]/g, '').toLocaleUpperCase('tr-TR') === 'WEBRENK'
}

export function classifyPublicationAttributeIssues(input: {
  selectedAttributes: PublicationAttributeSelection[]
  remoteAttributes: PublicationAttributeReference[]
  attributeSnapshotId: string
  attributeMappings: PublicationMappingReference[]
  platformName?: string
  valueReferencesByAttribute: Record<string, PublicationValueReferenceSet>
  // Marketplace attributes the connection fills with a default when the product has no value.
  defaultedAttributeIds?: readonly string[]
  // The marketplace sends a value with no mapped marketplace value as its own text where the field takes free text (N11).
  sendsUnmappedValuesAsFreeText?: boolean
  // A panel attribute mapped to several fields of the category fills every one of them, each through its own value mapping
  // (Hepsiburada, N11, Pazarama; owner, 17 Dec 2026). Trendyol sends one field per attribute (plus Web Color).
  sendsEveryMappedField?: boolean
  // The publication leaves out a value of an optional field it has no current value for instead of refusing the card (Trendyol):
  // a yellow warning that the value is not sent, never a block.
  leavesOutUnmappedOptionalValues?: boolean
}): PublicationAttributeIssues {
  const requiredIssues: PublicationAttributeIssue[] = []
  const optionalWarnings: PublicationAttributeIssue[] = []
  const platformName = input.platformName?.trim() || 'Trendyol'
  const addIssue = (required: boolean, issue: PublicationAttributeIssue) => {
    const target = required ? requiredIssues : optionalWarnings
    if (!target.some(item => item.attribute === issue.attribute && item.detail === issue.detail)) target.push(issue)
  }
  const remoteById = new Map(input.remoteAttributes.filter(item => item.isActive).map(item => [item.externalId, item]))
  const currentAttributeMappings = input.attributeMappings.filter(mapping =>
    mapping.status === 'VERIFIED' && mapping.snapshotId === input.attributeSnapshotId && remoteById.has(mapping.externalId)
  )
  const mappedExternalIds = new Set(currentAttributeMappings.map(mapping => mapping.externalId))
  // Unmapped marketplace fields by their name read through the synonym list (Kumaş Tipi ≈ Materyal).
  const unmappedRemoteByKey = new Map([...remoteById.values()].filter(remote => !mappedExternalIds.has(remote.externalId)).map(remote => [canonicalKey(remote.name), remote]))

  // Two panel attributes on one field: the publication refuses it whichever product it is, so it is a gap of every card of
  // the category. Panel attributes the product does not use are not named here; the window shows them.
  for (const [externalId, localIds] of conflictingFields(currentAttributeMappings)) {
    const remote = remoteById.get(externalId)!
    const known = localIds.flatMap(localId => input.selectedAttributes.find(selected => selected.attributeId === localId)?.name ?? [])
    const names = known.length === localIds.length ? known.join(', ') : [...known, 'başka bir panel özelliği'].join(', ')
    addIssue(true, {
      attribute: remote.name,
      detail: `${platformName} kategorisinde “${remote.name}” alanına ${localIds.length === 2 ? 'iki' : localIds.length} panel özelliği eşli (${names}). Birini kaldırın.`,
      externalAttributeId: externalId,
      state: 'conflict',
      fieldName: remote.name
    })
  }

  const defaulted = new Set(input.defaultedAttributeIds ?? [])
  for (const remote of remoteById.values()) {
    if (!remote.isRequired) continue
    if (defaulted.has(remote.externalId)) continue
    if (!mappedExternalIds.has(remote.externalId)) {
      // A mapping made on an older field list (or not verified) is named as such; otherwise the panel attribute of the
      // same name (read through the synonyms) is offered as the one it would map from.
      const outdated = input.attributeMappings.find(mapping => mapping.externalId === remote.externalId)
      const panelAttribute = outdated
        ? input.selectedAttributes.find(selected => selected.attributeId === outdated.localId)?.name
        : input.selectedAttributes.find(selected => canonicalKey(selected.name) === canonicalKey(remote.name))?.name
      addIssue(true, outdated
        ? { attribute: remote.name, detail: `${platformName} eşlemesi eski alan listesine göre ya da doğrulanmamış; yeniden doğrulanmalı.`, externalAttributeId: remote.externalId, state: 'stale', panelAttribute }
        : { attribute: remote.name, detail: `Zorunlu ${platformName} özelliği için güncel ve doğrulanmış eşleme yok.`, externalAttributeId: remote.externalId, state: 'unmapped', panelAttribute })
      continue
    }

    const mappedLocalIds = new Set(currentAttributeMappings
      .filter(mapping => mapping.externalId === remote.externalId)
      .map(mapping => mapping.localId))
    const hasSelectedValue = input.selectedAttributes.some(selected =>
      mappedLocalIds.has(selected.attributeId) && (selected.values.length > 0 || selected.hasCustomValue)
    )
    if (!hasSelectedValue) {
      const source = input.selectedAttributes.find(selected => mappedLocalIds.has(selected.attributeId))
      addIssue(true, {
        attribute: remote.name,
        detail: `Zorunlu ${platformName} özelliği için ürün veya varyant değeri seçilmemiş ya da girilmemiş.`,
        externalAttributeId: remote.externalId,
        state: 'no-value',
        ...(source ? { productAttribute: { id: source.attributeId, name: source.name } } : {})
      })
    }
  }

  for (const selected of input.selectedAttributes) {
    if (!selected.values.length && !selected.hasCustomValue) continue
    const mappings = currentAttributeMappings
      .filter(mapping => mapping.localId === selected.attributeId)
      .sort((left, right) => {
        const leftWebColor = isWebColorAttributeName(remoteById.get(left.externalId)?.name ?? '') ? 1 : 0
        const rightWebColor = isWebColorAttributeName(remoteById.get(right.externalId)?.name ?? '') ? 1 : 0
        const leftCustomColor = isCustomPanelColorName(remoteById.get(left.externalId)?.name ?? '') ? 0 : 1
        const rightCustomColor = isCustomPanelColorName(remoteById.get(right.externalId)?.name ?? '') ? 0 : 1
        return leftWebColor - rightWebColor || leftCustomColor - rightCustomColor || left.externalId.localeCompare(right.externalId)
      })
    const mapping = mappings[0]
    const remote = mapping ? remoteById.get(mapping.externalId) : undefined
    if (!mapping || !remote) {
      // An unmapped panel attribute is not sent. Worth a word only when the category has a same-named field still unmapped
      // (a mapping forgotten); one the category does not list at all (Cep on Hepsiburada Bluz) is simply not its business.
      const counterpart = unmappedRemoteByKey.get(canonicalKey(selected.name))
      if (counterpart)
        addIssue(
          false,
          {
            attribute: selected.name,
            detail: `${platformName} kategorisindeki “${counterpart.name}” alanı eşlenmemiş; eşlenmezse bu değer gönderilmez.`,
            externalAttributeId: counterpart.externalId,
            state: 'unmapped',
            panelAttribute: selected.name,
            fieldName: counterpart.name
          }
        )
      continue
    }

    // The same panel attribute can also feed Web Color: every selected value needs its own Web Color value mapping.
    for (const webColorMapping of mappings.filter(candidate => candidate !== mapping && isWebColorAttributeName(remoteById.get(candidate.externalId)?.name ?? ''))) {
      const webColorRemote = remoteById.get(webColorMapping.externalId)
      const webColorReferences = input.valueReferencesByAttribute[webColorMapping.externalId]
      for (const value of selected.values) {
        const activeWebColor = webColorReferences && currentValueMapping(webColorReferences.mappings, value.id, webColorReferences.snapshotId, externalId => webColorReferences.items.some(item => item.externalId === externalId && item.isActive))
        if (activeWebColor) continue
        const stale = webColorReferences?.mappings.some(candidate => candidate.localId === value.id) === true
        // The publication refuses the card for it whatever the field's own flag says (see checkFieldValues).
        addIssue(true, {
          attribute: webColorRemote?.name ?? 'Web Color',
          detail: unmappedValueText(value.label, platformName, stale, ''),
          fix: { externalAttributeId: webColorMapping.externalId, attributeName: webColorRemote?.name ?? 'Web Color', localValueId: value.id, valueLabel: value.label },
          externalAttributeId: webColorMapping.externalId,
          localValueId: value.id,
          state: stale ? 'stale' : 'values'
        })
      }
    }

    // The fields the value goes to: the first one, and on a marketplace that fills every mapped field the others too (Kalıp →
    // "Kalıp" and "Kesim Kalıbı"), each checked against its own value mapping. Web Color was checked above.
    const fields = input.sendsEveryMappedField
      ? mappings.filter(candidate => candidate === mapping || !isWebColorAttributeName(remoteById.get(candidate.externalId)?.name ?? ''))
      : [mapping]
    const several = fields.length > 1
    for (const field of fields) checkFieldValues(selected, remoteById.get(field.externalId)!, several)
  }

  return { requiredIssues, optionalWarnings }

  // One field's checks for a panel attribute's values: a free value the field does not take, and a value without a current
  // value mapping. With several fields the gap names the field, since the attribute alone would not say which one lacks it.
  // Both block whether the field is required or not where the publication refuses the card for a value it cannot send
  // (PublicationValueRefusal on the server; owner, 18 Dec 2026: "kırmızı hata yoktu ama gönderemedi"). Where it leaves an
  // optional field's unmapped value out instead (leavesOutUnmappedOptionalValues: Trendyol; owner, 19 Dec 2026: "pazaryerinde
  // zorunlu değilse sarı olmalı"), that value is a yellow warning saying it is not sent. A field the product leaves empty says
  // nothing here: nothing of it is sent, and a required one is named above.
  function checkFieldValues(selected: PublicationAttributeSelection, remote: PublicationAttributeReference, several: boolean) {
    const fieldNote = several ? ` (${remote.name} alanı)` : ''
    if (selected.hasCustomValue && remote.allowsCustomValue !== true) {
      addIssue(true, {
        attribute: selected.name,
        detail: `${platformName} bu özellik için serbest değeri kabul etmiyor${fieldNote}.`,
        externalAttributeId: remote.externalId,
        state: 'custom',
        productAttribute: { id: selected.attributeId, name: selected.name }
      })
    }

    if (isCustomPanelColorName(remote.name)) return
    if (input.sendsUnmappedValuesAsFreeText && remote.allowsCustomValue === true) return
    const references = input.valueReferencesByAttribute[remote.externalId]
    const leftOut = input.leavesOutUnmappedOptionalValues === true && remote.isRequired !== true
    for (const value of selected.values) {
      const activeReference = references && currentValueMapping(references.mappings, value.id, references.snapshotId, externalId => references.items.some(item => item.externalId === externalId && item.isActive))
      if (!activeReference) {
        const stale = references?.mappings.some(candidate => candidate.localId === value.id) === true
        addIssue(!leftOut, {
          attribute: selected.name,
          detail: `${unmappedValueText(value.label, platformName, stale, fieldNote)}${leftOut ? ` ${leftOutValueText}` : ''}`,
          ...(leftOut ? { leftOut: true } : {}),
          fix: { externalAttributeId: remote.externalId, attributeName: remote.name, localValueId: value.id, valueLabel: value.label },
          externalAttributeId: remote.externalId,
          localValueId: value.id,
          state: stale ? 'stale' : 'values'
        })
      }
    }
  }
}

// A value the store cannot take, as the owner reads it beside the attribute's chip: "“Yıkamalı” değeri Trendyol’da eşlenmemiş.",
// or that its mapping is on an older list.
function unmappedValueText(label: string, platformName: string, stale: boolean, fieldNote: string) {
  const value = `“${label || 'Seçili değer'}”`
  return stale
    ? `${value} değerinin ${platformName} eşlemesi güncel listede yok${fieldNote}; yeniden eşleyin.`
    : `${value} değeri ${locative(platformName)} eşlenmemiş${fieldNote}.`
}

// The fields two or more panel attributes are mapped to, each with those attributes (by id), in field order.
export function conflictingFields(mappings: readonly PublicationMappingReference[]): Array<[string, string[]]> {
  const byField = new Map<string, string[]>()
  for (const mapping of mappings) {
    const locals = byField.get(mapping.externalId) ?? []
    if (!locals.includes(mapping.localId)) locals.push(mapping.localId)
    byField.set(mapping.externalId, locals)
  }
  return [...byField.entries()].filter(([, locals]) => locals.length > 1).sort(([left], [right]) => left.localeCompare(right))
}
