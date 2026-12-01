import { describe, expect, it } from 'vitest'
import { formatPackageLabel, isVirtualPackage } from './package-label'

describe('formatPackageLabel', () => {
  it('hides the virtual order: key: it is the order number already shown', () => {
    expect(formatPackageLabel('order:PTTEM-UTEST0001-181026')).toBeNull()
    expect(formatPackageLabel('order:739518832')).toBeNull()
    expect(isVirtualPackage('order:739518832')).toBe(true)
  })

  it('shows a real package number as it is', () => {
    expect(formatPackageLabel('3270000001')).toBe('3270000001')
    expect(formatPackageLabel('reorder:12')).toBe('reorder:12')
    expect(isVirtualPackage('reorder:12')).toBe(false)
  })

  it('has no label for missing or blank values', () => {
    expect(formatPackageLabel(null)).toBeNull()
    expect(formatPackageLabel(undefined)).toBeNull()
    expect(formatPackageLabel('  ')).toBeNull()
  })
})
