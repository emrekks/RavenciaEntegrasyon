// What the missing field window (MissingFieldDialog) can fill, for the screens that offer it: the publish cards' chips and
// "Eksikleri Gider" of the bulk publish window.
import { isOptionRequirement, type CategoryRequirement } from '../product-editor/publication-readiness'

export const missingProductFields = ['brandId', 'vatRate', 'desi', 'warrantyMonths', 'deliveryDays'] as const
export type MissingProductField = (typeof missingProductFields)[number]
export const isMissingProductField = (field: string): field is MissingProductField => (missingProductFields as readonly string[]).includes(field)

// A category attribute the window can fill: not an option (the variants' own) and one that takes a value at all.
export function isFillableRequirement(requirement: CategoryRequirement | undefined): requirement is CategoryRequirement {
  return Boolean(requirement && !isOptionRequirement(requirement) && (requirement.attribute.values.length > 0 || requirement.allowsCustomValue))
}

// The same on one product: Web Color has its own choice in the form, and an attribute its variants carry is given on them.
export function isFilledOnProduct(requirement: CategoryRequirement | undefined, webColorAttributeId: string | undefined, variantAttributeIds: readonly string[]): requirement is CategoryRequirement {
  return isFillableRequirement(requirement) && requirement.attributeId !== webColorAttributeId && !variantAttributeIds.includes(requirement.attributeId)
}
