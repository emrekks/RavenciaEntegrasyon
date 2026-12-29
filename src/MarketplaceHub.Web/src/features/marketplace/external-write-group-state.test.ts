import { describe, expect, it } from 'vitest'
import { externalWriteEvidenceState, externalWriteGroupState, externalWritePermitState } from './external-write-group-state'

describe('externalWriteGroupState', () => {
  it('explains missing Shopify permissions instead of asking for another successful connection test', () => {
    expect(externalWriteEvidenceState([
      { code: 'SHIPMENT_WRITE', verifiedForConnection: true, supportLevel: 'SUPPORTED', verifiedAt: '2026-10-09T10:00:00Z' },
      { code: 'RETURN_READ', verifiedForConnection: false, supportLevel: 'NOTSUPPORTED', verifiedAt: '2026-10-09T10:00:00Z', requiredScope: 'read_returns,read_marketplace_returns', evidenceNote: 'Shopify uygulamasında read_returns izni yok.' },
      { code: 'RETURN_WRITE', verifiedForConnection: false, supportLevel: 'NOTSUPPORTED', verifiedAt: '2026-10-09T10:00:00Z', requiredScope: 'write_returns,write_marketplace_returns' },
    ], 'Shopify')).toEqual({
      blocked: true,
      label: 'Shopify izni eksik',
      details: 'Shopify uygulamasında read_returns izni yok. write_returns,write_marketplace_returns',
    })
  })

  it('keeps automatic and manual groups independent', () => {
    const automatic = externalWriteGroupState([
      { enabled: true, requiresExternalWrites: true },
      { enabled: true, requiresExternalWrites: true },
    ], true, false)
    const manual = externalWriteGroupState([
      { enabled: false, requiresExternalWrites: true },
      { enabled: false, requiresExternalWrites: true },
    ], true, false)

    expect(automatic).toMatchObject({ enabled: true, disabled: false, label: 'Açık' })
    expect(manual).toMatchObject({ enabled: false, disabled: false, label: 'Kapalı' })
  })

  it('blocks enabling a group while the connection master is off', () => {
    expect(externalWriteGroupState([
      { enabled: false, requiresExternalWrites: true },
    ], false, false)).toMatchObject({ blocked: true, disabled: true, label: 'Dış yazma kapalı' })
  })

  it('keeps enabled groups switchable off when capability evidence is no longer available', () => {
    expect(externalWriteGroupState([
      { enabled: true, requiresExternalWrites: true },
    ], true, true)).toMatchObject({ enabled: false, disabled: false, label: 'Bağlantı testi gerekli' })
  })

  it('explains missing Shopify write scopes after a successful connection test', () => {
    expect(externalWriteGroupState([
      { enabled: false, requiresExternalWrites: true },
    ], true, true, false, 'Shopify izni eksik')).toMatchObject({ disabled: true, label: 'Shopify izni eksik' })
  })

  it('disables a group when none of its policies are available', () => {
    expect(externalWriteGroupState([], true, false)).toMatchObject({ disabled: true, label: 'Kapalı' })
  })

  it('lets a half open group be closed while opening is blocked, but not before the evidence is read', () => {
    const half = [{ enabled: true, requiresExternalWrites: true }, { enabled: false, requiresExternalWrites: true }]
    expect(externalWriteGroupState(half, false, false)).toMatchObject({ blocked: true, enabled: false, disabled: false, label: 'Kısmen açık' })
    expect(externalWriteGroupState(half, true, true)).toMatchObject({ blocked: true, disabled: false })
    expect(externalWriteGroupState(half, true, true, true)).toMatchObject({ disabled: true, label: 'Yetenekler kontrol ediliyor' })
  })

  it('says a workspace without the permit waits for it, whatever else is missing, and leaves the others as they are', () => {
    const ready = { blocked: false, label: '', details: '' }
    const waiting = externalWritePermitState([{ needsPermit: true }], { ...ready, blocked: true, label: 'Bağlantı testi gerekli' })
    expect(externalWriteGroupState([{ enabled: false }], true, waiting.blocked, false, waiting.label)).toMatchObject({ disabled: true, label: 'İzin Bekliyor' })
    expect(externalWritePermitState([{ needsPermit: false }, {}], ready)).toBe(ready)
  })
})
