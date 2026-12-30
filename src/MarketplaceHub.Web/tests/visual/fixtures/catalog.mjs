// Catalog, integrations and job-queue data: the product list (/products), the product editor (/products/p1) with its
// categories, brands and category requirements, the per-connection cards of /integrations and the job list (/jobs).
// Everything is fixed: no clock or random input, so two captures receive byte-identical answers. Dates sit in the days
// before the frozen browser clock (2026-10-20 09:30 Istanbul). Pictures are static files of the built panel (public/).
// The connection list itself (/connections) belongs to the shell fixtures; answers here that depend on a connection
// read its platform from the id when they can and fall back to a neutral answer otherwise.

const img = {
  symbol: '/pack/brand/ravencia-symbol-light.svg',
  wordmark: '/pack/brand/ravencia-wordmark-light.webp',
  trendyol: '/platforms/trendyol.webp',
  hepsiburada: '/platforms/hepsiburada.webp',
  n11: '/platforms/n11.webp',
  pazarama: '/platforms/pazarama.webp',
  shopify: '/platforms/shopify.webp',
  pttavm: '/platforms/pttavm.webp',
  efaturam: '/platforms/trendyol-efaturam.webp'
}

// ---------------------------------------------------------------------------------------------------------------
// Catalog structure: categories, brands, attributes and the requirements of the trench-coat category.

const categories = [
  { id: 'cat-giyim', version: 1, name: 'Giyim', path: 'Giyim', depth: 0, isLeaf: false, isActive: true },
  { id: 'cat-kadin', version: 1, name: 'Kadın', path: 'Giyim > Kadın', depth: 1, isLeaf: false, isActive: true },
  { id: 'cat-trenckot', version: 3, name: 'Trençkot', path: 'Giyim > Kadın > Dış Giyim > Trençkot', depth: 3, isLeaf: true, isActive: true },
  { id: 'cat-jean', version: 2, name: 'Jean', path: 'Giyim > Kadın > Alt Giyim > Jean', depth: 3, isLeaf: true, isActive: true },
  { id: 'cat-erkek-gomlek', version: 2, name: 'Gömlek', path: 'Giyim > Erkek > Üst Giyim > Gömlek', depth: 3, isLeaf: true, isActive: true },
  { id: 'cat-erkek-kazak', version: 1, name: 'Kazak', path: 'Giyim > Erkek > Üst Giyim > Kazak', depth: 3, isLeaf: true, isActive: true },
  { id: 'cat-tisort', version: 1, name: 'Tişört', path: 'Giyim > Unisex > Tişört', depth: 2, isLeaf: true, isActive: true },
  { id: 'cat-cocuk-sweat', version: 1, name: 'Sweatshirt', path: 'Giyim > Çocuk > Sweatshirt', depth: 2, isLeaf: true, isActive: true },
  { id: 'cat-aksesuar', version: 1, name: 'Aksesuar', path: 'Aksesuar', depth: 0, isLeaf: false, isActive: true },
  { id: 'cat-kartvizit', version: 1, name: 'Kartvizitlik', path: 'Aksesuar > Cüzdan ve Kartlık > Kartvizitlik', depth: 2, isLeaf: true, isActive: true },
  { id: 'cat-canta', version: 1, name: 'Seyahat Çantası', path: 'Aksesuar > Çanta > Seyahat Çantası', depth: 2, isLeaf: true, isActive: true },
  { id: 'cat-eski', version: 4, name: 'Eski Sezon', path: 'Giyim > Eski Sezon', depth: 1, isLeaf: true, isActive: false }
]
const categoryPath = id => categories.find(item => item.id === id)?.path ?? null

const brands = [
  { id: 'br-ravencia', version: 2, name: 'Ravencia', isActive: true },
  { id: 'br-ravencia-kids', version: 1, name: 'Ravencia Kids', isActive: true },
  { id: 'br-atolye', version: 1, name: 'Atölye 34', isActive: true },
  { id: 'br-deriart', version: 1, name: 'DeriArt', isActive: true },
  { id: 'br-yolcu', version: 1, name: 'Yolcu', isActive: true },
  { id: 'br-eski', version: 3, name: 'Moda Evi (pasif)', isActive: false }
]

const values = (prefix, names) => names.map(value => ({ id: `${prefix}-${value.toLocaleLowerCase('tr-TR').replace(/[^a-z0-9ğüşıöç]+/g, '-')}`, value }))
const attrRenk = { id: 'attr-renk', version: 2, code: 'option-renk', name: 'Renk', dataType: 'ENUM', roles: ['OPTION'], values: values('renk', ['Siyah', 'Bej', 'Haki', 'Lacivert', 'Kahverengi']) }
const attrBeden = { id: 'attr-beden', version: 2, code: 'option-beden', name: 'Beden', dataType: 'ENUM', roles: ['OPTION'], values: values('beden', ['XS', 'S', 'M', 'L', 'XL']) }
const attrWebColor = { id: 'attr-web-color', version: 1, code: 'web-color', name: 'Web Color', dataType: 'ENUM', roles: ['ATTRIBUTE'], values: values('web', ['Siyah', 'Bej', 'Yeşil', 'Lacivert', 'Kahverengi']) }
const attrMateryal = { id: 'attr-materyal', version: 1, code: 'materyal', name: 'Materyal', dataType: 'ENUM', roles: ['ATTRIBUTE'], values: values('materyal', ['Gabardin', 'Pamuk', 'Polyester', 'Keten']) }
const attrKalip = { id: 'attr-kalip', version: 1, code: 'kalip', name: 'Kalıp', dataType: 'ENUM', roles: ['ATTRIBUTE'], values: values('kalip', ['Oversize', 'Regular', 'Slim Fit']) }
const attrBoy = { id: 'attr-boy', version: 1, code: 'boy', name: 'Boy', dataType: 'ENUM', roles: ['ATTRIBUTE'], values: values('boy', ['Uzun', 'Midi', 'Kısa']) }
const attrYaka = { id: 'attr-yaka', version: 1, code: 'yaka-tipi', name: 'Yaka Tipi', dataType: 'ENUM', roles: ['ATTRIBUTE'], values: values('yaka', ['Klasik Yaka', 'Kruvaze Yaka', 'Kapüşonlu']) }
const attrMensei = { id: 'attr-mensei', version: 1, code: 'mensei', name: 'Menşei', dataType: 'TEXT', roles: ['ATTRIBUTE'], values: [] }
const valueId = (attribute, value) => attribute.values.find(item => item.value === value)?.id ?? null

const trenchRequirements = [
  { attributeId: attrRenk.id, isRequired: true, allowsCustomValue: false, displayOrder: 1, role: 'OPTION', attribute: attrRenk },
  { attributeId: attrBeden.id, isRequired: true, allowsCustomValue: false, displayOrder: 2, role: 'OPTION', attribute: attrBeden },
  { attributeId: attrWebColor.id, isRequired: true, allowsCustomValue: false, displayOrder: 3, role: 'ATTRIBUTE', isWebColor: true, attribute: attrWebColor },
  { attributeId: attrMateryal.id, isRequired: true, allowsCustomValue: false, displayOrder: 4, role: 'ATTRIBUTE', attribute: attrMateryal },
  { attributeId: attrKalip.id, isRequired: false, allowsCustomValue: false, displayOrder: 5, role: 'ATTRIBUTE', attribute: attrKalip },
  { attributeId: attrBoy.id, isRequired: false, allowsCustomValue: false, displayOrder: 6, role: 'ATTRIBUTE', attribute: attrBoy },
  { attributeId: attrYaka.id, isRequired: false, allowsCustomValue: false, displayOrder: 7, role: 'ATTRIBUTE', attribute: attrYaka },
  { attributeId: attrMensei.id, isRequired: true, allowsCustomValue: true, displayOrder: 8, role: 'ATTRIBUTE', attribute: attrMensei }
]
// Other categories share the option axes and the material, so the editor of any product finds its options.
const genericRequirements = trenchRequirements.filter(item => [attrRenk.id, attrBeden.id, attrMateryal.id, attrMensei.id].includes(item.attributeId))

// ---------------------------------------------------------------------------------------------------------------
// Products. Products that share a model code form one row (one colour each) in the list.

const platformNames = { TRENDYOL: 'Trendyol', HEPSIBURADA: 'Hepsiburada', SHOPIFY: 'Shopify', N11: 'N11', PAZARAMA: 'Pazarama', PTTAVM: 'PttAVM' }
// The connection ids the variants' price rows point at (the shell fixture's /connections answers the list itself).
const connectionIds = { TRENDYOL: 'c-ty', HEPSIBURADA: 'c-hb', SHOPIFY: 'c-sh', N11: 'c-n11', PAZARAMA: 'c-pz' }

let offerSequence = 0
function variant(productId, index, { sku, barcode, modelCode, options = {}, onHand, listPrice, salePrice, costPrice, mediaUrls = [], platforms = [], weight = 0.8, desi = 2, status = 'ACTIVE' }) {
  offerSequence += 1
  const optionSignature = Object.entries(options).map(([name, value]) => `${name}:${value}`).join('_') || 'Tek Ürün'
  const attributes = Object.entries(options).map(([name, value], sortOrder) => {
    const attribute = name === 'Renk' ? attrRenk : name === 'Beden' ? attrBeden : null
    return attribute ? { attributeId: attribute.id, valueId: valueId(attribute, value), textValue: attribute && valueId(attribute, value) ? null : value, numberValue: null, booleanValue: null, sortOrder } : null
  }).filter(Boolean)
  return {
    id: `${productId}-v${index + 1}`, version: 3, sku, barcode, modelCode, optionSignature, status,
    weight, width: 35, height: 8, length: 45, desi, costPrice,
    defaultListPrice: listPrice, defaultSalePrice: salePrice,
    onHand, available: Math.max(0, onHand - (index === 0 && onHand > 2 ? 1 : 0)), inventoryVersion: 5 + index,
    offerId: platforms.length ? `offer-${String(offerSequence).padStart(3, '0')}` : null, listPrice, salePrice, currency: 'TRY', offerStatus: platforms.length ? 'ACTIVE' : null,
    priceVersion: 2, offerVersion: platforms.length ? 4 : null, vatRate: 10, vatInclusion: 'INCLUDED', roundingMode: 'HALF_EVEN', safetyStock: 1,
    mediaUrls, options, attributes,
    platformStatuses: platforms.map(([code, status]) => ({
      platform: platformNames[code], platformCode: code, isLinked: status !== 'UNLINKED', status,
      connectionId: connectionIds[code], offerId: `offer-${String(offerSequence).padStart(3, '0')}-${code.toLowerCase()}`,
      listPrice, salePrice: code === 'SHOPIFY' ? salePrice - 50 : salePrice, currency: 'TRY', vatRate: 10, vatInclusion: 'INCLUDED', roundingMode: 'HALF_EVEN', safetyStock: 1, offerVersion: 2
    }))
  }
}

function product({ id, version = 7, title, description, brandId, categoryId, status = 'ACTIVE', updatedAt, modelCode, primaryImageUrl, mediaUrls = [], variants, attributes = [], familyMediaItems, platformStatuses, listPrice, salePrice }) {
  const prices = variants.map(item => item.salePrice).filter(value => value != null)
  return {
    id, version, title, description, brandId, categoryId, status, updatedAt,
    defaultListPrice: listPrice, defaultSalePrice: salePrice,
    categoryPath: categoryPath(categoryId), variants, primaryImageUrl, mediaUrls,
    totalStock: variants.reduce((total, item) => total + item.onHand, 0),
    startingPrice: prices.length ? Math.min(...prices) : null,
    highestPrice: prices.length ? Math.max(...prices) : null,
    currency: 'TRY', modelCode, activePlatforms: [...new Set(platformStatuses.map(item => item.platformCode))],
    familyMediaUrls: familyMediaItems?.map(item => item.url) ?? [], familyMediaItems: familyMediaItems ?? [], familyOrderedMediaUrls: [], hasCustomMediaOrder: false,
    platformStatuses, attributes,
    options: variants.some(item => Object.keys(item.options).length)
      ? [...new Set(variants.flatMap(item => Object.keys(item.options)))].map(name => ({ id: `opt-${id}-${name.toLocaleLowerCase('tr-TR')}`, label: name, values: [...new Set(variants.map(item => item.options[name]).filter(Boolean))].map(value => ({ id: `opt-${id}-${value.toLocaleLowerCase('tr-TR')}`, label: value })) }))
      : []
  }
}
const platformRow = (code, status, matched, total) => ({ platform: platformNames[code], platformCode: code, status, matchedVariantCount: matched, variantCount: total })
const attribute = (attr, value, sortOrder) => ({ attributeId: attr.id, valueId: valueId(attr, value), textValue: null, numberValue: null, booleanValue: null, sortOrder })
const textAttribute = (attr, text, sortOrder) => ({ attributeId: attr.id, valueId: null, textValue: text, numberValue: null, booleanValue: null, sortOrder })

const trenchMedia = [img.symbol, img.wordmark, img.trendyol, img.hepsiburada, img.shopify]
const trenchPlatforms = [['TRENDYOL', 'LIVE'], ['HEPSIBURADA', 'LIVE'], ['SHOPIFY', 'LINKED']]
const p1Variants = [['S', 4], ['M', 9], ['L', 6], ['XL', 2]].map(([size, onHand], index) => variant('p1', index, {
  sku: `RVN-TRC-2401-SYH-${size}`, barcode: `86900124010${index + 1}`, modelCode: 'RVN-TRC-2401',
  options: { Renk: 'Siyah', Beden: size }, onHand, listPrice: 2899.9, salePrice: 2499.9, costPrice: 1180,
  mediaUrls: trenchMedia, platforms: trenchPlatforms, weight: 1.1, desi: 3
}))
const p1bVariants = [['S', 0], ['M', 3], ['L', 0]].map(([size, onHand], index) => variant('p1b', index, {
  sku: `RVN-TRC-2401-BEJ-${size}`, barcode: `86900124011${index + 1}`, modelCode: 'RVN-TRC-2401',
  options: { Renk: 'Bej', Beden: size }, onHand, listPrice: 2899.9, salePrice: 2599.9, costPrice: 1180,
  mediaUrls: [img.n11], platforms: [['TRENDYOL', 'LIVE'], ['HEPSIBURADA', 'APPROVAL_PENDING']], weight: 1.1, desi: 3
}))

const products = [
  product({
    id: 'p1', version: 12, title: 'Kadın Oversize Gabardin Trençkot - Siyah', modelCode: 'RVN-TRC-2401', brandId: 'br-ravencia', categoryId: 'cat-trenckot', updatedAt: '2026-10-19T16:42:00+03:00',
    description: '<p>Su itici <strong>gabardin</strong> kumaştan, kemerli ve kruvaze yakalı oversize trençkot.</p><ul><li>Astarlı, iki yan cepli</li><li>Model 1,76 m boyunda ve S beden giyiyor</li></ul>',
    primaryImageUrl: img.symbol, mediaUrls: trenchMedia, variants: p1Variants, listPrice: 2899.9, salePrice: 2499.9,
    attributes: [attribute(attrWebColor, 'Siyah', 0), attribute(attrMateryal, 'Gabardin', 1), attribute(attrKalip, 'Oversize', 2), attribute(attrBoy, 'Uzun', 3), attribute(attrYaka, 'Kruvaze Yaka', 4), textAttribute(attrMensei, 'Türkiye', 5)],
    familyMediaItems: [{ url: img.n11, mediaIds: ['m-p1b-1'], sourceProductTitles: ['Kadın Oversize Gabardin Trençkot - Bej'] }],
    platformStatuses: [platformRow('TRENDYOL', 'LIVE', 4, 4), platformRow('HEPSIBURADA', 'LIVE', 4, 4), platformRow('SHOPIFY', 'LINKED', 4, 4)]
  }),
  product({
    id: 'p1b', version: 8, title: 'Kadın Oversize Gabardin Trençkot - Bej', modelCode: 'RVN-TRC-2401', brandId: 'br-ravencia', categoryId: 'cat-trenckot', updatedAt: '2026-10-19T16:40:00+03:00',
    description: '<p>Bej renk seçeneği; aynı kalıp ve kumaş.</p>', primaryImageUrl: img.n11, mediaUrls: [img.n11], variants: p1bVariants, listPrice: 2899.9, salePrice: 2599.9,
    attributes: [attribute(attrWebColor, 'Bej', 0), attribute(attrMateryal, 'Gabardin', 1)],
    familyMediaItems: trenchMedia.map((url, index) => ({ url, mediaIds: [`m-p1-${index + 1}`], sourceProductTitles: ['Kadın Oversize Gabardin Trençkot - Siyah'] })),
    platformStatuses: [platformRow('TRENDYOL', 'LIVE', 3, 3), platformRow('HEPSIBURADA', 'APPROVAL_PENDING', 0, 3)]
  }),
  product({
    id: 'p2', version: 5, title: 'Erkek Slim Fit Keten Gömlek', modelCode: 'RVN-GML-1180', brandId: 'br-atolye', categoryId: 'cat-erkek-gomlek', updatedAt: '2026-10-18T11:05:00+03:00',
    description: '<p>%100 keten, nefes alan dokuma.</p>', primaryImageUrl: img.hepsiburada, mediaUrls: [img.hepsiburada, img.pttavm], listPrice: 1199, salePrice: 899,
    variants: [['S', 12], ['M', 18], ['L', 14], ['XL', 7]].map(([size, onHand], index) => variant('p2', index, { sku: `RVN-GML-1180-BYZ-${size}`, barcode: `86900111800${index + 1}`, modelCode: 'RVN-GML-1180', options: { Renk: 'Beyaz', Beden: size }, onHand, listPrice: 1199, salePrice: 899, costPrice: 410, mediaUrls: [img.hepsiburada], platforms: [['TRENDYOL', 'LIVE'], ['HEPSIBURADA', 'LIVE'], ['N11', 'LIVE'], ['PAZARAMA', 'LIVE']] })),
    attributes: [attribute(attrMateryal, 'Keten', 0)],
    platformStatuses: [platformRow('TRENDYOL', 'LIVE', 4, 4), platformRow('HEPSIBURADA', 'LIVE', 4, 4), platformRow('N11', 'LIVE', 4, 4), platformRow('PAZARAMA', 'LIVE', 4, 4)]
  }),
  product({
    id: 'p3', version: 9, title: 'Unisex Pamuklu Basic Tişört', modelCode: 'RVN-TSH-0042', brandId: 'br-ravencia', categoryId: 'cat-tisort', updatedAt: '2026-10-20T08:55:00+03:00',
    description: '<p>Yumuşak dokulu süprem pamuk.</p>', primaryImageUrl: img.trendyol, mediaUrls: [img.trendyol], listPrice: 449, salePrice: 349,
    variants: [['XS', 0], ['S', 1], ['M', 0], ['L', 3], ['XL', 0]].map(([size, onHand], index) => variant('p3', index, { sku: `RVN-TSH-0042-LCV-${size}`, barcode: `86900100420${index + 1}`, modelCode: 'RVN-TSH-0042', options: { Renk: 'Lacivert', Beden: size }, onHand, listPrice: 449, salePrice: 349, costPrice: 120, mediaUrls: [img.trendyol], platforms: [['TRENDYOL', 'LIVE'], ['N11', 'PARTIAL_LIVE']], weight: 0.25, desi: 1 })),
    attributes: [attribute(attrMateryal, 'Pamuk', 0)],
    platformStatuses: [platformRow('TRENDYOL', 'LIVE', 5, 5), platformRow('N11', 'PARTIAL_LIVE', 3, 5), { ...platformRow('PTTAVM', 'LINKED', 5, 5), onSaleVariantCount: 0, offSaleVariantCount: 5, offSaleStockZeroVariantCount: 0 }]
  }),
  product({
    id: 'p4', version: 2, title: 'Hakiki Deri Kartvizitlik', modelCode: 'DRA-KRT-0007', brandId: 'br-deriart', categoryId: 'cat-kartvizit', status: 'DRAFT', updatedAt: '2026-10-17T15:20:00+03:00',
    description: '<p>Bitkisel tabaklanmış dana derisi.</p>', primaryImageUrl: null, mediaUrls: [], listPrice: 690, salePrice: 590,
    variants: [variant('p4', 0, { sku: 'DRA-KRT-0007', barcode: '8690010000071', modelCode: 'DRA-KRT-0007', onHand: 25, listPrice: 690, salePrice: 590, costPrice: 210, weight: 0.1, desi: 1 })],
    platformStatuses: []
  }),
  product({
    id: 'p5', version: 6, title: 'Kadın Yüksek Bel Mom Jean', modelCode: 'RVN-JNS-0310', brandId: 'br-ravencia', categoryId: 'cat-jean', updatedAt: '2026-10-16T10:12:00+03:00',
    description: '<p>Taşlanmış denim, yüksek bel.</p>', primaryImageUrl: img.pazarama, mediaUrls: [img.pazarama], listPrice: 1299, salePrice: 1299,
    variants: [['36', 8], ['38', 11], ['40', 6], ['42', 2]].map(([size, onHand], index) => variant('p5', index, { sku: `RVN-JNS-0310-MAV-${size}`, barcode: `86900103100${index + 1}`, modelCode: 'RVN-JNS-0310', options: { Renk: 'Mavi', Beden: size }, onHand, listPrice: 1299, salePrice: 1299, costPrice: 530, mediaUrls: [img.pazarama], platforms: [['TRENDYOL', 'LIVE'], ['HEPSIBURADA', 'UPDATE_REJECTED'], ['PAZARAMA', 'LIVE']] })),
    attributes: [attribute(attrMateryal, 'Pamuk', 0)],
    platformStatuses: [platformRow('TRENDYOL', 'LIVE', 4, 4), platformRow('HEPSIBURADA', 'UPDATE_REJECTED', 4, 4), platformRow('PAZARAMA', 'LIVE', 4, 4)]
  }),
  product({
    id: 'p6', version: 4, title: 'Çocuk Kapüşonlu Sweatshirt', modelCode: 'RVK-SWT-0520', brandId: 'br-ravencia-kids', categoryId: 'cat-cocuk-sweat', status: 'ARCHIVED', updatedAt: '2026-10-15T09:00:00+03:00',
    description: '<p>İçi şardonlu, kapüşonlu.</p>', primaryImageUrl: img.pttavm, mediaUrls: [img.pttavm], listPrice: 599, salePrice: 479,
    variants: [['5-6 Yaş', 0], ['7-8 Yaş', 0], ['9-10 Yaş', 0]].map(([size, onHand], index) => variant('p6', index, { sku: `RVK-SWT-0520-GRI-${index + 1}`, barcode: `86900105200${index + 1}`, modelCode: 'RVK-SWT-0520', options: { Renk: 'Gri', Beden: size }, onHand, listPrice: 599, salePrice: 479, costPrice: 190, mediaUrls: [img.pttavm], platforms: [['TRENDYOL', 'ARCHIVED']] })),
    platformStatuses: [platformRow('TRENDYOL', 'ARCHIVED', 0, 3)]
  }),
  product({
    id: 'p7', version: 3, title: 'Su Geçirmez Seyahat Çantası 45 L', modelCode: 'YLC-CNT-0045', brandId: 'br-yolcu', categoryId: 'cat-canta', updatedAt: '2026-10-18T19:30:00+03:00',
    description: '<p>Kabin boyutuna uygun, su geçirmez.</p>', primaryImageUrl: img.shopify, mediaUrls: [img.shopify], listPrice: 1850, salePrice: 1649,
    variants: [variant('p7', 0, { sku: 'YLC-CNT-0045-HAK', barcode: '8690010000453', modelCode: 'YLC-CNT-0045', options: { Renk: 'Haki' }, onHand: 14, listPrice: 1850, salePrice: 1649, costPrice: 720, mediaUrls: [img.shopify], platforms: [['SHOPIFY', 'LIVE']], weight: 1.4, desi: 6 })],
    platformStatuses: [platformRow('SHOPIFY', 'LIVE', 1, 1)]
  }),
  product({
    id: 'p8', version: 7, title: 'Erkek Balıkçı Yaka Triko Kazak', modelCode: 'RVN-KZK-0777', brandId: 'br-atolye', categoryId: 'cat-erkek-kazak', updatedAt: '2026-10-19T21:15:00+03:00',
    description: '<p>Yün karışımlı, balıkçı yaka.</p>', primaryImageUrl: img.efaturam, mediaUrls: [img.efaturam], listPrice: 1499, salePrice: 1149,
    variants: [['M', 5], ['L', 0], ['XL', 4]].map(([size, onHand], index) => variant('p8', index, { sku: `RVN-KZK-0777-KHV-${size}`, barcode: `86900107770${index + 1}`, modelCode: 'RVN-KZK-0777', options: { Renk: 'Kahverengi', Beden: size }, onHand, listPrice: 1499, salePrice: 1149, costPrice: 520, mediaUrls: [img.efaturam], platforms: [['TRENDYOL', 'CREATE_REJECTED'], ['N11', 'QUEUED']] })),
    attributes: [attribute(attrMateryal, 'Polyester', 0)],
    platformStatuses: [platformRow('TRENDYOL', 'CREATE_REJECTED', 0, 3), { ...platformRow('N11', 'QUEUED', 0, 3), isChecking: true }]
  }),
  // Trendyol no longer finds its variants: the mark's menu offers Eşleştirmeyi Dene and Bağlantıyı Kopar.
  product({
    id: 'p9', version: 4, title: 'Kadın Yarım Kol Penye Bluz', modelCode: 'RVN-BLZ-0918', brandId: 'br-ravencia', categoryId: 'cat-tisort', updatedAt: '2026-10-14T13:20:00+03:00',
    description: '<p>Nefes alan penye kumaş.</p>', primaryImageUrl: img.n11, mediaUrls: [img.n11], listPrice: 699, salePrice: 549,
    variants: [['S', 6], ['M', 9], ['L', 4]].map(([size, onHand], index) => variant('p9', index, { sku: `RVN-BLZ-0918-EKR-${size}`, barcode: `86900109180${index + 1}`, modelCode: 'RVN-BLZ-0918', options: { Renk: 'Ekru', Beden: size }, onHand, listPrice: 699, salePrice: 549, costPrice: 230, mediaUrls: [img.n11], platforms: [['TRENDYOL', 'NOT_FOUND'], ['HEPSIBURADA', 'LIVE']], weight: 0.3, desi: 1 })),
    attributes: [attribute(attrMateryal, 'Pamuk', 0)],
    platformStatuses: [{ ...platformRow('TRENDYOL', 'NOT_FOUND', 0, 3), missingVariantCount: 3 }, platformRow('HEPSIBURADA', 'LIVE', 3, 3)]
  }),
  // The owner cut its Trendyol link: the mark's menu offers Bağlantıyı Geri Al, the bulk publish window says Bağlantısı Koparıldı.
  product({
    id: 'p10', version: 4, title: 'Kadın Fitilli Askılı Atlet', modelCode: 'RVN-ATL-0921', brandId: 'br-ravencia', categoryId: 'cat-tisort', updatedAt: '2026-10-14T13:10:00+03:00',
    description: '<p>Fitilli, esnek kumaş.</p>', primaryImageUrl: img.trendyol, mediaUrls: [img.trendyol], listPrice: 399, salePrice: 299,
    variants: [['S', 5], ['M', 7]].map(([size, onHand], index) => variant('p10', index, { sku: `RVN-ATL-0921-SYH-${size}`, barcode: `86900109210${index + 1}`, modelCode: 'RVN-ATL-0921', options: { Renk: 'Siyah', Beden: size }, onHand, listPrice: 399, salePrice: 299, costPrice: 120, mediaUrls: [img.trendyol], platforms: [['HEPSIBURADA', 'LIVE']], weight: 0.2, desi: 1 })),
    attributes: [attribute(attrMateryal, 'Pamuk', 0)],
    platformStatuses: [{ ...platformRow('TRENDYOL', 'UNLINKED', 0, 2), platform: 'Ravencia Moda Trendyol', unlinkedVariantCount: 2 }, platformRow('HEPSIBURADA', 'LIVE', 2, 2)]
  }),
  product({
    id: 'p10b', version: 4, title: 'Kadın Fitilli Askılı Atlet - Ekru', modelCode: 'RVN-ATL-0922', brandId: 'br-ravencia', categoryId: 'cat-tisort', updatedAt: '2026-10-14T13:10:00+03:00',
    description: '<p>Fitilli, esnek kumaş.</p>', primaryImageUrl: img.trendyol, mediaUrls: [img.trendyol], listPrice: 399, salePrice: 299,
    variants: [['S', 5], ['M', 7]].map(([size, onHand], index) => variant('p10b', index, { sku: `RVN-ATL-0922-EKR-${size}`, barcode: `86900109211${index + 1}`, modelCode: 'RVN-ATL-0922', options: { Renk: 'Ekru', Beden: size }, onHand, listPrice: 399, salePrice: 299, costPrice: 120, mediaUrls: [img.trendyol], platforms: [['HEPSIBURADA', 'LIVE']], weight: 0.2, desi: 1 })),
    attributes: [attribute(attrMateryal, 'Pamuk', 0)],
    platformStatuses: [{ ...platformRow('TRENDYOL', 'UNLINKED', 0, 2), platform: 'Ravencia Moda Trendyol', unlinkedVariantCount: 2 }, platformRow('HEPSIBURADA', 'LIVE', 2, 2)]
  })
]

// Ürün etiketleri: the tenant's tags and the rows that carry them (the trench coat's two colours share their model's tags; its
// three tags show two chips and "+1").
const productTags = [
  { id: 'tag-penye', name: 'Penye Bluz', modelCount: 2, updatedAt: '2026-10-19T10:00:00+03:00' },
  { id: 'tag-yaz', name: 'Yazlık Koleksiyon 2027', modelCount: 2, updatedAt: '2026-10-19T10:00:00+03:00' },
  { id: 'tag-indirim', name: 'İndirim', modelCount: 1, updatedAt: '2026-10-19T10:00:00+03:00' },
  { id: 'tag-kis', name: 'Kış Sezonu', modelCount: 0, updatedAt: '2026-10-19T10:00:00+03:00' }
]
const tagOf = id => productTags.find(tag => tag.id === id)
const rowTags = { p1: ['tag-penye', 'tag-yaz', 'tag-indirim'], p1b: ['tag-penye', 'tag-yaz', 'tag-indirim'], p2: ['tag-yaz'], p3: ['tag-penye'] }
for (const item of products) item.tags = rowTags[item.id]?.map(id => ({ id, name: tagOf(id).name })) ?? null

// Low stock: at least half of a colour's variants are sold out (as the panel describes it).
const isLowStock = item => item.variants.filter(entry => entry.onHand <= 0).length * 2 >= item.variants.length && item.status !== 'ARCHIVED'

function productPage({ url }) {
  const params = url.searchParams
  const search = (params.get('search') ?? '').toLocaleLowerCase('tr-TR')
  const status = params.get('status') ?? ''
  const stock = params.get('stock') ?? ''
  const platform = (params.get('platform') ?? '').split(':')[0]
  const limit = Number(params.get('limit') ?? 20)
  const offset = Number(params.get('after') ?? 0)
  const tagIds = (params.get('tags') ?? '').split(',').filter(Boolean)
  const tagMatch = (item, id) => (item.tags ?? []).some(tag => tag.id === id)
  const tagged = item => !tagIds.length || (params.get('tagMatch') === 'all' ? tagIds.every(id => tagMatch(item, id)) : tagIds.some(id => tagMatch(item, id)))
  const matching = products.filter(item => tagged(item) &&
    (!search || [item.title, item.modelCode, ...item.variants.map(entry => entry.sku)].join(' ').toLocaleLowerCase('tr-TR').includes(search))
    && (!status || item.status === status)
    && (!platform || item.platformStatuses.some(row => row.platformCode === platform))
    && (stock !== 'LOW' || isLowStock(item))
    && (stock !== 'OUT' || item.totalStock === 0))
  const items = matching.slice(offset, offset + limit)
  const hasMore = offset + limit < matching.length
  return { items, totalCount: matching.length, hasMore, nextCursor: hasMore ? String(offset + limit) : null }
}

const productSummary = {
  totalCount: products.length,
  activeCount: products.filter(item => item.status === 'ACTIVE').length,
  outOfStockCount: products.filter(item => item.totalStock === 0).length,
  lowStockCount: products.filter(isLowStock).length,
  platforms: ['TRENDYOL', 'HEPSIBURADA', 'SHOPIFY', 'N11', 'PAZARAMA']
}

// ---------------------------------------------------------------------------------------------------------------
// Per-connection answers. The platform comes from the shell fixture's connection ids (c-ty, c-hb, c-sh, c-n11, c-pz,
// c-ef); an unknown id gets the neutral answer.

const shellConnectionPlatforms = { 'c-ty': 'TRENDYOL', 'c-hb': 'HEPSIBURADA', 'c-sh': 'SHOPIFY', 'c-n11': 'N11', 'c-pz': 'PAZARAMA', 'c-ef': 'TRENDYOL_EFATURAM' }
function platformOf(connectionId) {
  return shellConnectionPlatforms[decodeURIComponent(connectionId)] ?? 'UNKNOWN'
}

// The request body arrives as text (api-mock.mjs).
function publicationReadiness({ body }) {
  const { connectionIds = [], productIds } = JSON.parse(body ?? '{}')
  return { items: connectionIds.flatMap(connectionId => (productIds?.length ? productIds : [null]).map(productId => ({ productId, connectionId, state: 'READY', gaps: [] }))) }
}

function publicationStatus({ match }) {
  const [, productId, connectionId] = match
  const item = products.find(entry => entry.id === productId) ?? products[0]
  const platform = platformOf(connectionId)
  // Hepsiburada still waits for approval of the Bej colour; every other channel has the product live.
  const actualStatus = platform === 'HEPSIBURADA' && productId === 'p1b' ? 'APPROVAL_PENDING' : 'LIVE'
  return {
    productId: item.id, connectionId: decodeURIComponent(connectionId), profileId: `lp-${item.id}-${platform.toLowerCase()}`,
    desiredStatus: 'LIVE', actualStatus, lastRejectionCode: null,
    lastJobId: platform === 'TRENDYOL' ? 'job-pub-p1-trendyol' : null, lastJobStatus: platform === 'TRENDYOL' ? 'SUCCEEDED' : null,
    lines: item.variants.map(entry => ({ variantId: entry.id, sku: entry.sku, barcode: entry.barcode, desiredStatus: 'LIVE', actualStatus, rejectionCode: null }))
  }
}

const shopifyScopes = { ORDER_READ: 'read_orders', PRODUCT_READ: 'read_products', PRODUCT_WRITE: 'write_products', INVENTORY_WRITE: 'write_inventory', PUBLICATION_READ: 'read_publications', PUBLICATION_WRITE: 'write_publications', RETURN_READ: 'read_returns' }
const capabilityCodes = ['ORDER_READ', 'PRODUCT_READ', 'PRODUCT_WRITE', 'INVENTORY_WRITE', 'PUBLICATION_READ', 'PUBLICATION_WRITE', 'RETURN_READ', 'QUESTION_READ']
function capabilities({ match }) {
  const platform = platformOf(match[1])
  return capabilityCodes.map(code => ({
    code, supportLevel: platform === 'PAZARAMA' && code.startsWith('PUBLICATION') ? 'UNSUPPORTED' : 'SUPPORTED',
    environment: 'PRODUCTION', storeScope: 'STORE', apiVersion: platform === 'SHOPIFY' ? '2026-10' : 'V2',
    sourceUrl: null, requiredScope: platform === 'SHOPIFY' ? shopifyScopes[code] ?? null : null,
    evidenceNote: 'Bağlantı testinde doğrulandı.', verifiedAt: '2026-10-19T08:00:00+03:00', verifiedForConnection: !(platform === 'PAZARAMA' && code.startsWith('PUBLICATION'))
  }))
}

function instantNotifications({ match }) {
  const platform = platformOf(match[1])
  if (platform === 'TRENDYOL') return { state: 'ACTIVE', endpoint: 'https://panel.example.invalid/webhooks/trendyol/c-ty', registeredAt: '2026-10-02T10:00:00+03:00', lastReceivedAt: '2026-10-20T09:12:00+03:00', receivedLast24Hours: 148, message: null, setup: null }
  if (platform === 'SHOPIFY') return { state: 'QUIET', endpoint: 'https://panel.example.invalid/webhooks/shopify/c-sh', registeredAt: '2026-09-21T14:00:00+03:00', lastReceivedAt: '2026-10-19T22:40:00+03:00', receivedLast24Hours: 0, message: 'Son 24 saatte bildirim gelmedi.', setup: null }
  return { state: 'UNSUPPORTED', endpoint: null, registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: 'Bu platform anlık bildirim sunmuyor.', setup: null }
}

const syncPolicyTypes = [['ORDERS', 300, 'HEALTHY'], ['RETURNS', 900, 'HEALTHY'], ['QUESTIONS', 900, 'DEGRADED'], ['PRODUCTS', 3600, 'HEALTHY'], ['PRICE_STOCK_WRITE', 600, 'HEALTHY'], ['ORDER_RECONCILE_SHORT', 1800, 'HEALTHY'], ['STOCK_RECONCILE_SHORT', 3600, 'HEALTHY']]
function syncPolicies({ match }) {
  const connectionId = decodeURIComponent(match[1])
  return syncPolicyTypes.map(([resourceType, intervalSeconds, healthStatus], index) => ({
    id: `sp-${connectionId}-${resourceType.toLowerCase()}`, resourceType, intervalSeconds, overlapSeconds: 120, jitterSeconds: 15, enabled: resourceType !== 'PRICE_STOCK_WRITE', version: 3,
    lastSuccessAt: `2026-10-20T09:${String(10 + index * 3).padStart(2, '0')}:00+03:00`, lastModifiedWatermark: '2026-10-20T09:00:00+03:00',
    lastCursorAdvancedAt: '2026-10-20T09:05:00+03:00', cursorStagnantSince: null, cursorProgressStatus: 'ADVANCING', healthStatus, recoveryGapStatus: 'NONE', recoveryGapDays: null,
    lastAttemptAt: `2026-10-20T09:${String(10 + index * 3).padStart(2, '0')}:00+03:00`, lastDurationMs: 1800 + index * 420, consecutiveFailureCount: healthStatus === 'DEGRADED' ? 2 : 0,
    lastRequestCount: 4 + index, lastReceivedCount: 30 - index * 4, lastChangedCount: 6 - index, lastInsertedCount: 3, lastUpdatedCount: 3, lastSkippedCount: 0, lastFailedCount: healthStatus === 'DEGRADED' ? 1 : 0,
    lastRetryCount: 0, lastRateLimitCount: 0, connectionBacklogCount: 2, connectionOldestBacklogAt: '2026-10-20T09:20:00+03:00', connectionManualReviewCount: 1, connectionDeadJobCount24h: 0,
    requiresExternalWrites: resourceType === 'PRICE_STOCK_WRITE'
  }))
}

// Publication readiness: only asked for a channel where the product is not live. The category is mapped and verified,
// its attributes are known and need no further values, so the card shows no blocking issue.
const referenceSnapshot = 'snap-2026-10-19'
const categoryMapping = { externalId: '1180', snapshotId: referenceSnapshot, status: 'VERIFIED' }
// GET /mappings/categories?connectionId=: the connection's category links (the list the Eşleştirmeler screen reads).
const mappingOf = (localId, externalId, status = 'VERIFIED') => ({ id: `map-${localId}`, connectionId: 'c-ty', snapshotId: referenceSnapshot, localId, scopeExternalId: '', externalId, status, verifiedAt: '2026-10-18T11:05:00+03:00', version: 1, missingRequiredAttributeCount: 0, source: 'MANUAL' })
const referenceBrands = { snapshotId: referenceSnapshot, resourceType: 'BRANDS', fetchedAt: '2026-10-19T04:12:40+03:00', items: [
  { externalId: '8801', parentExternalId: null, name: 'Ravencia', path: 'Ravencia', depth: 0, isLeaf: true, isActive: true },
  { externalId: '8802', parentExternalId: null, name: 'Ravencia Basic', path: 'Ravencia Basic', depth: 0, isLeaf: true, isActive: true },
  { externalId: '8803', parentExternalId: null, name: 'Nova Jeans', path: 'Nova Jeans', depth: 0, isLeaf: true, isActive: true }] }
const brandMappingList = [{ id: 'bmap-1', connectionId: 'c-ty', snapshotId: referenceSnapshot, localId: 'br-ravencia', scopeExternalId: '', externalId: '8801', status: 'VERIFIED', verifiedAt: '2026-10-18T11:05:00+03:00', version: 1, missingRequiredAttributeCount: null, source: 'MANUAL' }]
const categoryMappingList = [mappingOf('cat-trenckot', '1180'), mappingOf('cat-erkek-gomlek', '601')]
const attributeList = () => { const items = [attrRenk, attrBeden, attrWebColor, attrMateryal, attrKalip, attrBoy, attrYaka, attrMensei].map(item => ({ unit: null, selectionMode: null, isActive: true, ...item })); return { items, totalCount: items.length, hasMore: false, nextCursor: null } }
const referenceCategories = { snapshotId: referenceSnapshot, resourceType: 'CATEGORIES', fetchedAt: '2026-10-19T04:12:40+03:00', items: [
  { externalId: '1180', parentExternalId: '1000', name: 'Trençkot', path: 'Giyim > Kadın > Dış Giyim > Trençkot', depth: 3, isActive: true, isLeaf: true },
  { externalId: '601', parentExternalId: '1001', name: 'Gömlek', path: 'Giyim > Erkek > Üst Giyim > Gömlek', depth: 3, isActive: true, isLeaf: true },
  { externalId: '383', parentExternalId: '1001', name: 'Kazak', path: 'Giyim > Erkek > Üst Giyim > Kazak', depth: 3, isActive: true, isLeaf: true }] }
const referenceAttributes = { snapshotId: referenceSnapshot, resourceType: 'ATTRIBUTES', fetchedAt: '2026-10-19T04:12:40+03:00', items: [{ externalId: '47', parentExternalId: null, name: 'Renk', path: 'Renk', depth: 0, isLeaf: true, isActive: true, isRequired: true, allowsCustomValue: false }, { externalId: '338', parentExternalId: null, name: 'Beden', path: 'Beden', depth: 0, isLeaf: true, isActive: true, isRequired: true, allowsCustomValue: false }, { externalId: '14', parentExternalId: null, name: 'Materyal', path: 'Materyal', depth: 0, isLeaf: true, isActive: true, isRequired: false, allowsCustomValue: false }, { externalId: '1192', parentExternalId: null, name: 'Menşei', path: 'Menşei', depth: 0, isLeaf: true, isActive: true, isRequired: true, allowsCustomValue: true }] }
const attributeDefaults = [{ externalAttributeId: '1192' }]

// ---------------------------------------------------------------------------------------------------------------
// Jobs. The 24-hour list holds the newest jobs; three older ones show up under "Son 7 Gün" and "Tüm Zamanlar".

function job({ id, connectionId = null, jobType, status, attemptCount = 1, maxAttempts = 5, createdAt, startedAt = createdAt, completedAt = null, marketplace, externalId = null, errorCode = null, errorSummary = null, batchCount = 1, progress = null, correlationId }) {
  const failed = ['BLOCKED', 'MANUAL_REVIEW', 'DEAD', 'RETRY_SCHEDULED'].includes(status)
  return {
    id, connectionId, jobType, status, attemptCount, maxAttempts, availableAt: createdAt, lastErrorCode: errorCode, lastErrorSummary: errorSummary,
    correlationId, createdAt, startedAt: status === 'PENDING' ? null : startedAt, completedAt, marketplace, externalId,
    firstFailedAt: failed ? startedAt : null, lastFailedAt: failed ? completedAt ?? startedAt : null, nextRetryAt: status === 'RETRY_SCHEDULED' ? '2026-10-20T09:45:00+03:00' : null,
    batchCount, progressCurrent: progress?.current ?? 0, progressTotal: progress?.total ?? null, progressPercent: progress ? Math.round(progress.current / progress.total * 100) : null,
    progressLabel: progress?.label ?? null, progressReceived: progress?.current ?? 0, progressProcessed: progress ? progress.current - (progress.failed ?? 0) : 0, progressSkipped: 0, progressFailed: progress?.failed ?? 0,
    lastAttemptStartedAt: status === 'PENDING' ? null : startedAt, heartbeatAt: status === 'LEASED' ? '2026-10-20T09:29:40+03:00' : null,
    waitingChecks: 0, attemptBudget: maxAttempts, waiting: false, resource: null
  }
}

const jobs = [
  job({ id: 'job-01', connectionId: 'c-ty', jobType: 'TRENDYOL_ORDER_SYNC', status: 'LEASED', createdAt: '2026-10-20T09:28:00+03:00', startedAt: '2026-10-20T09:28:05+03:00', marketplace: 'Trendyol', correlationId: 'corr-7f3a91c2', progress: { current: 140, total: 220, label: 'Sipariş paketleri okunuyor' } }),
  job({ id: 'job-02', connectionId: 'c-hb', jobType: 'HEPSIBURADA_ORDER_SYNC', status: 'SUCCEEDED', createdAt: '2026-10-20T09:15:00+03:00', startedAt: '2026-10-20T09:15:02+03:00', completedAt: '2026-10-20T09:15:41+03:00', marketplace: 'Hepsiburada', correlationId: 'corr-1b88e0d4' }),
  job({ id: 'job-03', connectionId: 'c-ty', jobType: 'PRICE_INVENTORY_SYNC', status: 'RETRY_SCHEDULED', attemptCount: 2, createdAt: '2026-10-20T08:52:00+03:00', startedAt: '2026-10-20T09:22:00+03:00', completedAt: null, marketplace: 'Trendyol', externalId: 'RVN-TSH-0042-LCV-S', errorCode: 'RATE_LIMITED', errorSummary: 'Trendyol istek sınırı aşıldı; 15 dakika sonra yeniden denenecek.', correlationId: 'corr-c04d55aa' }),
  job({ id: 'job-04', connectionId: 'c-ty', jobType: 'PRODUCT_PUBLICATION', status: 'MANUAL_REVIEW', attemptCount: 1, createdAt: '2026-10-20T07:40:00+03:00', startedAt: '2026-10-20T07:40:04+03:00', completedAt: '2026-10-20T07:41:10+03:00', marketplace: 'Trendyol', externalId: 'RVN-KZK-0777', errorCode: 'CREATE_REJECTED', errorSummary: 'Kategori özelliği "Kumaş Tipi" zorunlu; ürün reddedildi.', correlationId: 'corr-90ab3e17', progress: { current: 3, total: 3, label: 'Varyantlar gönderildi', failed: 3 } }),
  job({ id: 'job-05', connectionId: 'c-ef', jobType: 'EFATURAM_INVOICE_CREATE', status: 'SUCCEEDED', createdAt: '2026-10-20T06:05:00+03:00', startedAt: '2026-10-20T06:05:03+03:00', completedAt: '2026-10-20T06:05:19+03:00', marketplace: 'Trendyol', externalId: 'RVN2026000418', correlationId: 'corr-44e2b6f0' }),
  job({ id: 'job-06', connectionId: 'c-n11', jobType: 'N11_ORDER_RECOVERY_SYNC', status: 'PENDING', attemptCount: 0, createdAt: '2026-10-20T09:29:00+03:00', marketplace: 'N11', correlationId: 'corr-5d17f9b8' }),
  job({ id: 'job-07', connectionId: 'c-pz', jobType: 'PAZARAMA_RETURN_SYNC', status: 'SUCCEEDED', createdAt: '2026-10-20T03:30:00+03:00', startedAt: '2026-10-20T03:30:01+03:00', completedAt: '2026-10-20T03:31:12+03:00', marketplace: 'Pazarama', correlationId: 'corr-e8c1023f' }),
  job({ id: 'job-08', connectionId: 'c-sh', jobType: 'SHOPIFY_PRODUCT_SYNC', status: 'SUCCEEDED', createdAt: '2026-10-19T23:10:00+03:00', startedAt: '2026-10-19T23:10:02+03:00', completedAt: '2026-10-19T23:14:47+03:00', marketplace: 'Shopify', correlationId: 'corr-2a6f7d90', progress: { current: 86, total: 86, label: 'Ürünler aktarıldı' } }),
  job({ id: 'job-09', connectionId: 'c-hb', jobType: 'HEPSIBURADA_SHIPMENT_ACTION', status: 'DEAD', attemptCount: 5, createdAt: '2026-10-19T18:20:00+03:00', startedAt: '2026-10-19T21:20:00+03:00', completedAt: '2026-10-19T21:20:09+03:00', marketplace: 'Hepsiburada', externalId: 'HB-4471029', errorCode: 'PACKAGE_ALREADY_SHIPPED', errorSummary: 'Paket Hepsiburada tarafında zaten kargoya verilmiş.', correlationId: 'corr-0fd3a6e5' }),
  job({ id: 'job-10', connectionId: 'c-ty', jobType: 'CATALOG_STRUCTURE_IMPORT', status: 'CANCELLED', attemptCount: 1, createdAt: '2026-10-19T14:45:00+03:00', startedAt: '2026-10-19T14:45:03+03:00', completedAt: '2026-10-19T14:47:30+03:00', marketplace: 'Trendyol', correlationId: 'corr-b7722c41' }),
  job({ id: 'job-11', connectionId: 'c-ty', jobType: 'TRENDYOL_REFERENCE_SYNC', status: 'SUCCEEDED', createdAt: '2026-10-18T04:00:00+03:00', startedAt: '2026-10-18T04:00:02+03:00', completedAt: '2026-10-18T04:12:40+03:00', marketplace: 'Trendyol', correlationId: 'corr-6c90e3a1' }),
  job({ id: 'job-12', connectionId: 'c-n11', jobType: 'N11_ORDER_SYNC', status: 'BLOCKED', attemptCount: 3, createdAt: '2026-10-17T12:00:00+03:00', startedAt: '2026-10-17T12:30:00+03:00', completedAt: '2026-10-17T12:30:04+03:00', marketplace: 'N11', errorCode: 'CREDENTIAL_REJECTED', errorSummary: 'N11 API anahtarı reddedildi; bağlantı bilgilerini yenileyin.', correlationId: 'corr-d1e55b02' }),
  job({ id: 'job-13', connectionId: 'c-sh', jobType: 'CONNECTION_TEST', status: 'SUCCEEDED', createdAt: '2026-10-15T10:00:00+03:00', startedAt: '2026-10-15T10:00:01+03:00', completedAt: '2026-10-15T10:00:03+03:00', marketplace: 'Shopify', correlationId: 'corr-83f0aa6d' }),
  job({ id: 'job-pub-p1-trendyol', connectionId: 'c-ty', jobType: 'PRODUCT_PUBLICATION', status: 'SUCCEEDED', createdAt: '2026-10-12T11:00:00+03:00', startedAt: '2026-10-12T11:00:02+03:00', completedAt: '2026-10-12T11:03:20+03:00', marketplace: 'Trendyol', externalId: 'RVN-TRC-2401', correlationId: 'corr-pub-2401', progress: { current: 4, total: 4, label: 'Varyantlar yayında' } })
]

// İş Takibi's model rows (groupBy=model): one send's colour cards of one model. A 7-colour, 21-variant Hepsiburada
// publish that went through, and a Trendyol update of a 4-colour model with one colour failed.
const modelGroupCards = new Map()
function modelSend({ key, connectionId, jobType, marketplace, correlationId, modelCode, title, start, colours, sizes, failed = [] }) {
  return colours.map((colour, index) => {
    const createdAt = new Date(Date.parse(start) + index * 1000).toISOString().replace('.000Z', 'Z')
    const dead = failed.includes(colour)
    const item = job({ id: `job-${modelCode.toLowerCase()}-${index + 1}`, connectionId, jobType, status: dead ? 'DEAD' : 'SUCCEEDED', attemptCount: dead ? 5 : 1, createdAt, startedAt: createdAt, completedAt: new Date(Date.parse(createdAt) + 42_000).toISOString(), marketplace, externalId: `${marketplace === 'Hepsiburada' ? 'hb' : 'ty'}-${(0x5c2a9e17 + index * 7919).toString(16)}-4f1d-9a2b-${modelCode.slice(-4)}`, errorCode: dead ? 'CREATE_REJECTED' : null, errorSummary: dead ? 'Görsel çözünürlüğü yetersiz; renk kartı reddedildi.' : null, correlationId })
    modelGroupCards.set(item.id, { key, modelCode, title, productId: `p-${modelCode}-${index + 1}`, optionSignature: `Renk: ${colour} | Beden: ${sizes[0]}`, variantCount: sizes.length })
    return item
  }).reverse()
}
jobs.splice(2, 0,
  ...modelSend({ key: 'c-hb|PRODUCT_CREATE|send-5c2a9e17|model:rvn:RVN-ELB-0901', connectionId: 'c-hb', jobType: 'PRODUCT_CREATE', marketplace: 'Hepsiburada', correlationId: 'send-5c2a9e17', modelCode: 'RVN-ELB-0901', title: 'Kruvaze Yaka Midi Elbise', start: '2026-10-20T06:10:00Z', colours: ['Siyah', 'Ekru', 'Lacivert', 'Bordo', 'Haki', 'Pudra', 'Antrasit'], sizes: ['S', 'M', 'L'] }),
  ...modelSend({ key: 'c-ty|PRODUCT_UPDATE|send-81d04b3e|model:rvn:RVN-GML-0450', connectionId: 'c-ty', jobType: 'PRODUCT_UPDATE', marketplace: 'Trendyol', correlationId: 'send-81d04b3e', modelCode: 'RVN-GML-0450', title: 'Oversize Keten Gömlek', start: '2026-10-20T06:05:00Z', colours: ['Beyaz', 'Bej', 'Mavi', 'Yeşil'], sizes: ['S', 'M', 'L', 'XL'], failed: ['Mavi'] }))

// The grouped page: a model's cards of one send as one row, the newest card's job carrying them oldest first.
function jobRows(items) {
  const rows = []
  const groups = new Map()
  for (const item of items) {
    const card = modelGroupCards.get(item.id)
    if (!card) { rows.push(item); continue }
    if (groups.has(card.key)) continue
    const members = jobs.filter(entry => modelGroupCards.get(entry.id)?.key === card.key).slice().reverse()
    const cards = members.map(member => { const meta = modelGroupCards.get(member.id); return { job: member, productId: meta.productId, title: meta.title, optionSignature: meta.optionSignature, variantCount: meta.variantCount } })
    const row = { ...members[members.length - 1], modelGroup: { key: card.key, modelCode: card.modelCode, title: card.title, cardCount: cards.length, variantCount: cards.reduce((total, entry) => total + entry.variantCount, 0), cards } }
    groups.set(card.key, row)
    rows.push(row)
  }
  return rows
}

// The job of the n11 invoice E-Faturam refused in the bulk run notice (fixtures/monitoring.mjs): found by its id only, as İşe Git looks it up; the lists do not hold it.
const refusedInvoiceJob = job({ id: '0190a1b2-0000-7000-8000-000000000016', connectionId: 'c-ef', jobType: 'INVOICE_SUBMIT', status: 'MANUAL_REVIEW', attemptCount: 1, createdAt: '2026-10-20T03:15:00+03:00', startedAt: '2026-10-20T03:15:04+03:00', completedAt: '2026-10-20T03:15:09+03:00', marketplace: 'Trendyol E-Faturam', errorCode: 'EFATURAM_REQUEST_REJECTED', errorSummary: 'E-Faturam fatura isteğini reddetti; hiçbir fatura kesilmedi.', correlationId: 'corr-5d20c7f1' })
function jobsMatching(url) {
  if (url.searchParams.get('search') === refusedInvoiceJob.id) return [refusedInvoiceJob]
  const query = url.searchParams
  let since = query.get('dateFrom') ?? query.get('since')
  // A clock far past the fixture's world (a preview in a live browser) would hide every job: no lower bound then.
  if (since && new Date(since).getTime() > Date.parse('2026-10-22T00:00:00+03:00')) since = null
  const statuses = (query.get('status') ?? '').split(',').filter(Boolean)
  const types = (query.get('jobTypes') ?? '').split(',').filter(Boolean)
  const platforms = (query.get('platforms') ?? query.get('platform') ?? '').split(',').filter(Boolean).map(value => value.toLocaleLowerCase('tr-TR'))
  const search = (query.get('search') ?? '').toLocaleLowerCase('tr-TR')
  return jobs.filter(item => (!since || new Date(item.createdAt).getTime() >= new Date(since).getTime())
    && (!statuses.length || statuses.includes(item.status))
    && (!types.length || types.includes(item.jobType))
    && (!platforms.length || platforms.includes(item.marketplace.toLocaleLowerCase('tr-TR')))
    && (!search || [item.id, item.externalId, item.correlationId, item.jobType, item.marketplace].some(value => value?.toLocaleLowerCase('tr-TR').includes(search))))
}

function jobCounts({ url }) {
  const counts = new Map()
  for (const item of jobsMatching(url)) {
    const key = `${item.status}|${item.jobType}`
    counts.set(key, (counts.get(key) ?? 0) + 1)
  }
  const rows = [...counts.entries()].map(([key, count]) => { const [status, jobType] = key.split('|'); return { status, jobType, count } })
  // The real panel has jobs in every one of the ten İşlem Takibi categories, with counts in the thousands: the strip must be
  // seen at its real width (it overflowed its row at 1262 px with the mock's eight categories, found on live 6 Dec 2026).
  // Only the counts are added, the job list stays as it is.
  if (!['search', 'status', 'jobTypes', 'platforms', 'platform'].some(name => url.searchParams.get(name))) rows.push({ status: 'SUCCEEDED', jobType: 'MARKETPLACE_QUESTION_SYNC', count: 4821 }, { status: 'SUCCEEDED', jobType: 'TRENDYOL_FINANCE_SYNC', count: 1290 }, { status: 'SUCCEEDED', jobType: 'TRENDYOL_REFERENCE_SYNC', count: 2406 }, { status: 'SUCCEEDED', jobType: 'TRENDYOL_ORDER_SYNC', count: 18532 }, { status: 'SUCCEEDED', jobType: 'TRENDYOL_CONNECTION_TEST', count: 312 })
  return rows
}

const jobOrder = { orderId: 'o-1042', orderNumber: '10400000004', externalOrderId: '10400000004', status: 'SHIPPED', currency: 'TRY', netAmount: 2499.9, orderedAt: '2026-10-19T13:12:00+03:00', externalPackageId: 'PKG-3381920', cargoProvider: 'Trendyol Express', cargoTrackingNumber: '7280012345671', customerName: 'Elif Demir', lineCount: 2 }
function jobDetail({ match }) {
  const item = [...jobs, refusedInvoiceJob].find(entry => entry.id === decodeURIComponent(match[1]))
  if (!item) return undefined
  const attempts = Array.from({ length: item.attemptCount }, (_, index) => {
    const last = index === item.attemptCount - 1
    const succeeded = last && item.status === 'SUCCEEDED'
    return { attemptNumber: index + 1, startedAt: item.startedAt ?? item.createdAt, completedAt: last ? item.completedAt : item.startedAt, succeeded, errorCode: succeeded || (last && item.status === 'LEASED') ? null : item.lastErrorCode, errorSummary: succeeded || (last && item.status === 'LEASED') ? null : item.lastErrorSummary }
  })
  const orderJob = /ORDER|SHIPMENT/.test(item.jobType)
  return {
    job: item, attempts,
    order: item.jobType.includes('SHIPMENT') ? jobOrder : null,
    change: null,
    relatedOrders: orderJob && !item.jobType.includes('SHIPMENT') ? [jobOrder, { ...jobOrder, orderId: 'o-1043', orderNumber: '10400000005', externalOrderId: '10400000005', status: 'CREATED', netAmount: 899, customerName: 'Mert Kaya', lineCount: 1, cargoTrackingNumber: null }] : [],
    scan: orderJob ? { mode: 'INCREMENTAL', label: 'Artımlı tarama', detail: 'Son başarılı taramadan bu yana değişen siparişler okunur.', window: '20.10.2026 09:13 – 09:28', plannedIntervalSeconds: 300, plannedIntervalLabel: '5 dakika', previousScheduledAt: '2026-10-20T09:23:00+03:00', actualIntervalLabel: '5 dakika' } : null,
    failureReasons: item.status === 'MANUAL_REVIEW' ? [{ key: 'MISSING_ATTRIBUTE', title: 'Zorunlu özellik eksik', description: 'Trendyol bu kategoride "Kumaş Tipi" özelliğini zorunlu tutuyor.', technicalDetail: 'CREATE_REJECTED: attributeId=1192 missing', affectedRecords: 3, sampleProductIds: ['p8'] }] : null,
    invoice: item === refusedInvoiceJob ? { invoiceId: 'inv-run-fixture-2-6', orderNumber: '221000006', status: 'REJECTED', invoiceType: 'E_ARCHIVE', currency: 'TRY', payableTotal: 1259.9, invoiceNumber: null, externalPackageId: null } : item.jobType.includes('INVOICE') ? { invoiceId: 'inv-418', orderNumber: '10400000004', status: 'ISSUED', invoiceType: 'E_ARCHIVE', currency: 'TRY', payableTotal: 2499.9, invoiceNumber: 'RVN2026000418', externalPackageId: 'PKG-3381920' } : null
  }
}

// Queue phase 1A: the lanes that ran each type (a recovery read in Arka Plan, the same read started by hand in its lane).
const ranIn = (...lanes) => lanes.map(([lane, attempts, borrowed = 0]) => ({ lane, attempts, borrowed }))
const jobMetrics = [
  { jobType: 'TRENDYOL_ORDER_SYNC', attempts: 288, failed: 3, averageWaitSeconds: 4.2, p95WaitSeconds: 18, averageDurationSeconds: 21, p95DurationSeconds: 64, queued: 0, running: 1, lanes: ranIn(['HOT', 288]) },
  { jobType: 'HEPSIBURADA_ORDER_SYNC', attempts: 96, failed: 0, averageWaitSeconds: 2.1, p95WaitSeconds: 7, averageDurationSeconds: 38, p95DurationSeconds: 71, queued: 0, running: 0, lanes: ranIn(['HEPSIBURADA_ORDERS', 90, 4]) },
  { jobType: 'PRICE_INVENTORY_SYNC', attempts: 412, failed: 57, averageWaitSeconds: 35, p95WaitSeconds: 240, averageDurationSeconds: 3.4, p95DurationSeconds: 9, queued: 6, running: 0, lanes: ranIn(['HOT', 380], ['USER', 32]) },
  { jobType: 'PRODUCT_PUBLICATION', attempts: 12, failed: 2, averageWaitSeconds: 0.6, p95WaitSeconds: 2, averageDurationSeconds: 66, p95DurationSeconds: 190, queued: 0, running: 0, lanes: [] },
  { jobType: 'N11_ORDER_RECOVERY_SYNC', attempts: 4, failed: 0, averageWaitSeconds: null, p95WaitSeconds: null, averageDurationSeconds: 5400, p95DurationSeconds: 7800, queued: 1, running: 0, lanes: ranIn(['BACKGROUND', 3], ['HOT', 1]) }
]
// Invented figures (queue phase 0 adds each lane's recorded wait causes, every quota bucket and the order block).
const laneWait = (targetSeconds, waitCauses = null) => ({ targetSeconds, recentP95WaitSeconds: null, oldestWaitSeconds: null, waitStatus: 'OK', alertSince: null, borrowed: 0, waitCauses })
// The Hata window of İş Türüne Göre Kuyruk (invented values): the clicked type's failed attempts, as many as its Hata
// number, in two reasons and one without a sentence; one page of 20, newest first, every outcome shown. Every other one is another firm's:
// named, and without the job's id.
const failureReasons = [
  { errorCode: 'TRENDYOL_NETWORK_ERROR', reason: 'Trendyol bağlantısı geçici olarak kurulamadı.', transient: true },
  { errorCode: 'TRENDYOL_REQUEST_REJECTED', reason: 'Trendyol isteği reddetti: fiyat liste fiyatından yüksek olamaz.', transient: false },
  { errorCode: 'TRENDYOL_BATCH_REJECTED', reason: null, transient: false }
]
const failureStatuses = ['SUCCEEDED', 'RETRY_SCHEDULED', 'DEAD', 'SUCCEEDED', 'LEASED']
function jobFailures(url) {
  const jobType = url.searchParams.get('jobType') ?? ''
  const page = Number(url.searchParams.get('page') ?? 1)
  const pageSize = Number(url.searchParams.get('pageSize') ?? 20)
  const total = jobMetrics.find(row => row.jobType === jobType)?.failed ?? 0
  const end = Date.parse('2026-10-20T06:20:00Z')
  const attempts = Array.from({ length: total }, (_, index) => {
    const cause = failureReasons[index % 4 === 3 ? 1 : index === 1 ? 2 : 0]
    const own = index % 2 === 0
    return { jobId: own ? `job-fail-${index + 1}` : null, attemptId: `attempt-fail-${index + 1}`, attemptedAt: new Date(end - index * 7 * 60_000).toISOString(), attemptNumber: 1 + (index % 3), storeName: own ? 'Ravencia Moda' : 'Ada Moda Trendyol', firmName: own ? 'Ravencia Moda' : 'Ada Moda', platformCode: 'TRENDYOL', ...cause, jobStatus: failureStatuses[index % failureStatuses.length] }
  })
  const groups = failureReasons.map(cause => {
    const rows = attempts.filter(row => row.errorCode === cause.errorCode)
    return rows.length ? { ...cause, count: rows.length, firstSeen: rows.at(-1).attemptedAt, lastSeen: rows[0].attemptedAt } : null
  }).filter(Boolean).sort((a, b) => b.count - a.count)
  return { jobType, totalCount: total, groupCount: groups.length, groups, items: attempts.slice((page - 1) * pageSize, page * pageSize), page, pageSize }
}
// The earlier flexible lanes (the rollback model); the shipped default since 28 Nov 2026 is the dispatcher (dispatcherLaneMetrics).
export const flexibleLaneMetrics = [
  { lane: 'USER', attempts: 64, averageWaitSeconds: 0.8, p95WaitSeconds: 3, queued: 0, running: 0, slots: 2, ...laneWait(5) },
  { lane: 'INITIAL', attempts: 4, averageWaitSeconds: 12, p95WaitSeconds: 40, queued: 1, running: 0, slots: 3, ...laneWait(600) },
  { lane: 'HOT', attempts: 610, averageWaitSeconds: 3.1, p95WaitSeconds: 14, queued: 0, running: 1, slots: 3, ...laneWait(30, { attempts: 610, waitSeconds: 1891, lockSeconds: 1220, backoffSeconds: 0, quotaHoldSeconds: 0, slotSeconds: 12, unknownSeconds: 659 }) },
  { lane: 'BACKGROUND', attempts: 230, averageWaitSeconds: 48, p95WaitSeconds: 310, queued: 6, running: 0, slots: 2, ...laneWait(300, { attempts: 230, waitSeconds: 11040, lockSeconds: 7600, backoffSeconds: 120, quotaHoldSeconds: 2400, slotSeconds: 300, unknownSeconds: 620 }), waitStatus: 'OVER_TARGET', waitFirmName: 'Ada Moda' }
].map(lane => ({ ...lane, reserved: null, share: null, platforms: lane.lane === 'HOT' ? [{ platformCode: 'TRENDYOL', queued: 0, running: 1 }] : lane.lane === 'BACKGROUND' ? [{ platformCode: 'HEPSIBURADA', queued: 4, running: 0 }, { platformCode: 'N11', queued: 2, running: 0 }] : [], model: 'flexible' }))
// Queue phase 2: the same tab when the worker runs the dispatcher (Worker:LaneModel=dispatcher): the eight work-type lanes
// with their reserved slots, minimums and shares (invented values).
const dispatcherLane = (lane, reserved, share, values, platforms = []) =>
  ({ lane, slots: reserved + share, reserved, share, platforms, model: 'dispatcher', queued: platforms.reduce((sum, row) => sum + row.queued, 0), running: platforms.reduce((sum, row) => sum + row.running, 0), ...values })
export const dispatcherLaneMetrics = [
  dispatcherLane('KULLANICI', 2, 0, { attempts: 64, averageWaitSeconds: 0.4, p95WaitSeconds: 1.2, ...laneWait(5) }),
  dispatcherLane('WEBHOOK', 1, 0, { attempts: 150, averageWaitSeconds: 0.1, p95WaitSeconds: 0.4, ...laneWait(5) }, [{ platformCode: 'TRENDYOL', queued: 0, running: 1 }]),
  dispatcherLane('YAZMA', 1, 1, { attempts: 90, averageWaitSeconds: 0.3, p95WaitSeconds: 2.1, ...laneWait(60) }),
  dispatcherLane('ACIL', 0, 0, { attempts: 30, averageWaitSeconds: 0.2, p95WaitSeconds: 0.8, ...laneWait(60) }),
  dispatcherLane('SIPARIS_OKUMA', 3, 0, { attempts: 1240, averageWaitSeconds: 0.2, p95WaitSeconds: 0.9, ...laneWait(60), borrowed: 1 }, [{ platformCode: 'TRENDYOL', queued: 0, running: 2 }, { platformCode: 'HEPSIBURADA', queued: 1, running: 1 }, { platformCode: 'N11', queued: 0, running: 1 }]),
  dispatcherLane('DURUM_TARAMASI', 2, 0, { attempts: 1120, averageWaitSeconds: 0.3, p95WaitSeconds: 1.4, ...laneWait(300) }, [{ platformCode: 'HEPSIBURADA', queued: 0, running: 1 }]),
  dispatcherLane('IADE', 0, 2, { attempts: 310, averageWaitSeconds: 0.5, p95WaitSeconds: 4, ...laneWait(300) }),
  dispatcherLane('TOPLU', 0, 2, { attempts: 300, averageWaitSeconds: 12, p95WaitSeconds: 95, ...laneWait(600) }),
  dispatcherLane('KATALOG', 0, 2, { attempts: 12, averageWaitSeconds: 18, p95WaitSeconds: 60, ...laneWait(60) }, [{ platformCode: 'TRENDYOL', queued: 0, running: 1 }, { platformCode: 'PAZARAMA', queued: 2, running: 0 }]),
  dispatcherLane('ARKA_PLAN', 0, 2, { attempts: 640, averageWaitSeconds: 9, p95WaitSeconds: 120, ...laneWait(600, { attempts: 640, waitSeconds: 5760, lockSeconds: 3100, backoffSeconds: 0, quotaHoldSeconds: 1800, slotSeconds: 400, unknownSeconds: 460 }), waitStatus: 'OVER_TARGET', waitFirmName: 'Ada Moda' }, [{ platformCode: 'HEPSIBURADA', queued: 3, running: 1 }, { platformCode: '', queued: 1, running: 0 }]),
  dispatcherLane('ILK_CEKIM', 0, 2, { attempts: 0, averageWaitSeconds: null, p95WaitSeconds: null, ...laneWait(120) })
]
const bucket = (platformCode, storeName, code, label, limitPerMinute, lastHourRequests, peakMinuteRequests, shared = false, baseLimit = false, firmName = shared ? null : 'Ravencia Moda') =>
  ({ platformCode, storeName, firmName, bucket: code, label, limitPerMinute, lastHourRequests, peakMinuteRequests, averagePerMinute: Math.round(lastHourRequests / 6) / 10, shared, baseLimit })
const quotaUsage = [
  bucket('TRENDYOL', 'Örnek Trendyol', 'TRENDYOL:ORDERS_FG', 'Sipariş Okuma · Ön Plan', 12, 310, 8, false, true),
  bucket('TRENDYOL', 'Örnek Trendyol', 'TRENDYOL:ORDERS_BG', 'Sipariş Okuma · Arka Plan', 18, 420, 17, false, true),
  bucket('TRENDYOL', 'Örnek Trendyol', 'TRENDYOL:FINANCE', 'Finans', 100, 160, 64),
  bucket('TRENDYOL', 'Örnek Trendyol', 'TRENDYOL:GLOBAL:ORDER:CLAIMS', 'Genel Limit · order:claims', 300, 95, 12),
  bucket('TRENDYOL', 'Ada Moda Trendyol', 'TRENDYOL:ORDERS_FG', 'Sipariş Okuma · Ön Plan', 12, 240, 6, false, true, 'Ada Moda'),
  bucket('HEPSIBURADA', 'Örnek Hepsiburada', 'HEPSIBURADA:OMS', 'Sipariş (OMS)', 600, 820, 41),
  bucket('HEPSIBURADA', 'Örnek Hepsiburada', 'HEPSIBURADA:LISTING', 'Listeleme · Fiyat ve Stok', 100, 0, 0),
  bucket('HEPSIBURADA', 'Örnek Hepsiburada', 'HEPSIBURADA:CATALOG', "Katalog · Sunucu IP'si Ortak", 180, 40, 22, true),
  bucket('N11', 'Örnek N11', 'N11:ORDERS', 'Sipariş', 600, 380, 11),
  bucket('PAZARAMA', 'Örnek Pazarama', 'PAZARAMA:READS', 'Okuma', 30, 260, 26),
  bucket('PAZARAMA', 'Örnek Pazarama', 'PAZARAMA:SOMETHING', 'something', null, 12, 3),
  bucket('PTTAVM', 'Örnek PTT AVM', 'PTTAVM:ORDERS', 'Sipariş', 30, 190, 4)
]
const orderLatency = [
  { platformCode: 'TRENDYOL', source: 'ALL', orders: 31, p50Seconds: 29, p95Seconds: 84 },
  { platformCode: 'TRENDYOL', source: 'WEBHOOK', orders: 28, p50Seconds: 28, p95Seconds: 80, noticeP50Seconds: 27.4, noticeP95Seconds: 79, processingP50Seconds: 0.4, processingP95Seconds: 1.2, targetSeconds: 5, status: 'OK' },
  { platformCode: 'TRENDYOL', source: 'POLLING', orders: 3, p50Seconds: 140, p95Seconds: 230, targetSeconds: 180, status: 'WARN' },
  { platformCode: 'HEPSIBURADA', source: 'ALL', orders: 4, p50Seconds: 3, p95Seconds: 150 },
  { platformCode: 'HEPSIBURADA', source: 'WEBHOOK', orders: 3, p50Seconds: 2.5, p95Seconds: 4, noticeP50Seconds: 1.8, noticeP95Seconds: 3.1, processingP50Seconds: 0.7, processingP95Seconds: 8, targetSeconds: 5, status: 'WARN' },
  { platformCode: 'N11', source: 'ALL', orders: 1, p50Seconds: 420, p95Seconds: 420 },
  { platformCode: 'N11', source: 'POLLING', orders: 1, p50Seconds: 420, p95Seconds: 420, targetSeconds: 180, status: 'BAD' },
  { platformCode: 'PAZARAMA', source: 'ALL', orders: 0 },
  { platformCode: 'PTTAVM', source: 'ALL', orders: 0 }
]


// Ürünler › Stok ve Fiyatı Yeniden Gönder (StockResendDialog): one model on Trendyol and n11 (open) and Hepsiburada (closed), per
// kind (STOCK, PRICE, STOCK_AND_PRICE): the marketplace's last known value (a read, a confirmed send, or never read) against what
// goes. On "Fiyat" Trendyol takes the price alone and n11 takes it with the panel stock. Made-up codes; nothing is sent.
const readAt = '2026-12-06T21:23:00Z'
const resendRow = (sku, quantity, price, known, extra = {}) => ({
  variantId: `rv-${sku}`, sku, modelCode: 'RVN-TRC-2401', available: quantity ?? 0, quantity, lastSentQuantity: null, lastSentAt: null, state: 'SEND', reason: null,
  salePrice: price, listPrice: price == null ? null : price + 400, lastSentSalePrice: null, lastSentListPrice: null, cardStatus: null, priceNote: null,
  marketQuantity: known.quantity ?? null, marketQuantityAt: known.quantity == null ? null : readAt, marketQuantitySource: known.quantity == null ? null : 'READ',
  marketSalePrice: known.price ?? null, marketPriceAt: known.price == null ? null : readAt, marketPriceSource: known.price == null ? null : 'SEND', ...extra
})
const stockResendPreview = ({ body }) => {
  const kind = JSON.parse(body || '{}').kind ?? 'STOCK'
  const price = kind !== 'STOCK'
  // S: 3 → 4 and its price rises; M: never read; L: the same stock, and on n11 a price that drops by more than half.
  const rows = withStock => [
    resendRow('RVN-TRC-2401-S', withStock ? 4 : null, price ? 2499.9 : null, { quantity: 3, price: 2299.9 }),
    resendRow('RVN-TRC-2401-M', withStock ? 0 : null, price ? 2499.9 : null, {}),
    resendRow('RVN-TRC-2401-L', withStock ? 9 : null, price ? 2499.9 : null, { quantity: 9, price: 2499.9 }),
    resendRow('RVN-TRC-2401-XL', null, null, {}, { state: 'NOT_SENT', reason: 'Gönderilmez: ilan bu mağazada canlı değil, kod pazaryerinde reddedilmiş ya da stok pazaryeri deposunda.' })
  ]
  const note = kind === 'STOCK_AND_PRICE' ? 'Stokla birlikte geçerli fiyat da gönderilir (Özel Fiyat varsa o, yoksa panel fiyatı). Trendyol\'un reddettiği fiyat yeniden gönderilmez, yalnız stok gider; fiyatı olmayan varyantın yalnız stoğu gider.'
    : kind === 'PRICE' ? 'Geçerli fiyat gönderilir (Özel Fiyat varsa o, yoksa panel fiyatı). Trendyol\'un reddettiği fiyat yeniden gönderilmez; fiyatı olmayan varyant gönderilmez.' : 'Fiyatlar değişmez; yalnız stok gönderilir.'
  const n11Rows = rows(true).map(row => row.sku.endsWith('-L') && price ? { ...row, marketSalePrice: 5999.9 } : row)
  return {
    modelCount: 1, cardCount: 1, variantCount: 4, maxModels: 50, kind, includePrice: price, requiresRideAlongAcknowledgement: false,
    warning: kind === 'PRICE' ? 'Paneldeki geçerli fiyat pazaryerine yazılır; fiyatı stokla birlikte alan mağazaya paneldeki stok da yazılır, panelde 0 olan varyant orada 0 olur.' : 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.',
    priceNote: note,
    connections: [
      { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', eligible: true, skipReason: null, priceNote: kind === 'PRICE' ? 'Yalnız fiyat gönderilir; bu mağazadaki stok değişmez.' : null, sendCount: 3, priceCount: price ? 3 : 0,
        variants: rows(kind !== 'PRICE'), rideAlong: [], writesStock: kind !== 'PRICE', writesPrice: price },
      { connectionId: 'c3', platformCode: 'N11', displayName: 'n11 Mağaza', eligible: true, skipReason: null, priceNote: kind === 'PRICE' ? 'N11 fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.' : null, sendCount: 3, priceCount: price ? 3 : 0,
        variants: n11Rows, rideAlong: [], writesStock: true, writesPrice: price },
      { connectionId: 'c2', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada Mağaza', eligible: false, skipReason: 'Otomatik fiyat-stok yazması kapalı; atlandı.', priceNote: null, sendCount: 0, priceCount: 0, variants: [], rideAlong: null, writesStock: true, writesPrice: price }
    ]
  }
}

// Satışa Aç / Kapat on one marketplace (POST /products/sale-status/preview, SaleStatusPreview): one model (a mark's menu) or the
// selection. PttAVM moves the model's other colour cards too; Pazarama does not say whether a product is on sale.
const saleDirection = values => ({ models: 0, cards: 0, variants: 0, extraCards: 0, waitingModels: 0, alreadyModels: 0, blockedModels: 0, blockedReason: null, ...values })
const saleStatusPreview = ({ body }) => {
  const count = JSON.parse(body || '{}').productIds?.length ?? 1
  const one = count === 1
  return {
    modelCount: count, cardCount: count,
    connections: [
      { connectionId: 'c-ptt', platformCode: 'PTTAVM', displayName: 'PttAVM', ready: true, notReadyReason: null, wholeFamily: true, pausesPriceStock: false, reportsSaleState: true, notLinkedModels: one ? 0 : 1, closesByArchive: false, withoutCodeVariants: 0, closesAsDraft: false, stockBeforeOpening: false, codeLabel: 'ürün numarası',
        open: saleDirection({ models: 1, cards: 1, variants: 20, extraCards: 3 }), close: saleDirection(one ? { alreadyModels: 1 } : { models: 1, cards: 1, variants: 20, extraCards: 3 }) },
      { connectionId: 'c-pz', platformCode: 'PAZARAMA', displayName: 'Pazarama', ready: true, notReadyReason: null, wholeFamily: false, pausesPriceStock: true, reportsSaleState: false, notLinkedModels: one ? 1 : 0, closesByArchive: false, withoutCodeVariants: 0, closesAsDraft: false, stockBeforeOpening: false, codeLabel: 'barkodu',
        open: saleDirection({ models: one ? 0 : 2, cards: one ? 0 : 2, variants: one ? 0 : 9 }), close: saleDirection({ models: one ? 0 : 2, cards: one ? 0 : 2, variants: one ? 0 : 9 }) }
    ]
  }
}

// Toplu Düzenleme's Kaydet (POST /variants/bulk-writes, VariantBulkWriteView): every write of every row answered as saved, at its next version.
const saved = (id, version) => ({ id, status: 200, code: null, message: null, version: (version ?? 0) + 1 })
function bulkWrites({ body }) {
  const rows = JSON.parse(body ?? '{}').rows ?? []
  return {
    rows: rows.map(row => ({
      variantId: row.variantId, panelPrice: row.panelPrice ? saved(row.variantId, row.panelPrice.expectedVersion) : null,
      stock: row.stock ? saved(row.variantId, 1) : null, offers: (row.offers ?? []).map(offer => saved(offer.offerId, offer.expectedVersion))
    }))
  }
}

// Ürün Bilgilerini Güncelle over many cards: every card asked is ready (POST /products/update-readiness), and every job of a bulk send
// is queued (POST /products/bulk-update-jobs, ProductBulkUpdateView).
const updateReadiness = ({ body }) => ({ items: (JSON.parse(body ?? '{}').productIds ?? []).map(productId => ({ productId, status: products.find(item => item.id === productId)?.status ?? 'ACTIVE', gaps: [] })) })
const bulkUpdateJobs = ({ body }) => ({ items: (JSON.parse(body ?? '{}').items ?? []).map((_, index) => ({ status: 202, code: null, message: null, jobId: `job-bulk-update-${index}`, skippedVariants: [], leftOutValues: null })) })

export const catalog = [
  ['POST /products/update-readiness', updateReadiness],
  ['POST /products/bulk-update-jobs', bulkUpdateJobs],
  ['POST /products/stock-resend/preview', stockResendPreview],
  ['POST /products/sale-status/preview', saleStatusPreview],
  ['POST /variants/bulk-writes', bulkWrites],
  // Products
  ['GET /products', productPage],
  ['GET /products/summary', productSummary],
  // Eight models (p1 and p1b are one): three carry a tag, five none (Etiketsiz).
  ['GET /catalog/product-tags', { items: productTags, untaggedModelCount: 5 }],
  ['^/catalog/product-tags/([^/]+)/merge$', ({ match, body }) => ({ tag: tagOf(JSON.parse(body ?? '{}').intoTagId) ?? productTags[0], mergedTagId: decodeURIComponent(match[1]), addedModelCount: 0 })],
  ['^/products/([^/]+)/publication-status/([^/]+)$', publicationStatus],
  ['^/products/([^/]+)/listing-profiles/([^/]+)$', ({ match }) => ({ id: `lp-${match[1]}-${match[2]}`, version: 2 })],
  ['^/products/([^/]+)$', ({ match }) => products.find(item => item.id === decodeURIComponent(match[1])) ?? products[0]],
  ['GET /catalog/attributes', attributeList],
  ['GET /mappings/categories', categoryMappingList],
  ['GET /mappings/brands', brandMappingList],
  ['GET /reference-data/brands/summary', { ...referenceBrands, itemCount: referenceBrands.items.length }],
  ['GET /reference-data/shrinks', []],
  // A brand read refused for shrinking (Kuyruk Faz 1B): the card shows it with the owner's "Küçülmeyi Onayla".
  ['GET /reference-data/brands/shrink', { connectionId: 'conn-trendyol', currentCount: 818545, lastSeenAt: '2026-11-27T14:01:00+03:00', summary: 'Marka listesi 818.545 kayıttan 600.112 kayda düştü (%27 eksik). Okuma güvenilir sayılmadı: hiçbir marka silinmedi, paneldeki liste korunuyor. Küçülme pazaryerinde gerçekse Eşleştirmeler › Marka Eşleme\'de «Küçülmeyi Onayla» ile sonraki okumanın bir kez uygulamasına izin verin (48 saat geçerli); değilse bir şey yapmanız gerekmez, sonraki planlı okuma yeniden dener.', approvedAt: null, approvalExpiresAt: null }],
  ['GET /reference-data/brands/unmapped', [{ externalId: '8803', name: 'Nova Jeans', occurrences: 14, lastSeenAt: '2026-10-19T22:15:00+03:00' }]],
  ['GET /reference-data/brands/lookup', ({ url }) => { const items = referenceBrands.items.filter(item => (url.searchParams.get('ids') ?? '').split(',').includes(item.externalId)); return { ...referenceBrands, itemCount: items.length, items } }],
  ['GET /catalog/categories', { items: categories, totalCount: categories.length, hasMore: false, nextCursor: null }],
  ['GET /catalog/brands', { items: brands, totalCount: brands.length, hasMore: false, nextCursor: null }],
  ['^/catalog/brands/([^/]+)$', ({ match }) => brands.find(brand => brand.id === match[1]) ?? null],
  // The bulk publish window's read of its whole selection.
  ['POST /products/views', ({ body }) => ({ items: JSON.parse(body ?? '{}').productIds.map(id => products.find(item => item.id === id)).filter(Boolean), siblings: [] })],
  // What the send itself would answer: every asked card can go to every asked store.
  ['POST /products/publication-readiness', publicationReadiness],
  ['^/catalog/categories/([^/]+)/attribute-requirements$', ({ match }) => match[1] === 'cat-trenckot' ? trenchRequirements : genericRequirements],

  // Publication readiness (only reached for a channel where the product is not live)
  ['^/mappings/categories/([^/]+)$', categoryMapping],
  ['GET /reference-data/categories', referenceCategories],
  ['^/reference-data/categories/([^/]+)/attributes$', referenceAttributes],
  ['^/reference-data/categories/([^/]+)/attributes/([^/]+)/values$', { snapshotId: referenceSnapshot, items: [] }],
  ['GET /mappings/attributes', []],
  ['GET /mappings/attribute-values', []],

  // Per-connection details used by the product editor and the integration cards
  ['^/connections/([^/]+)/capabilities$', capabilities],
  ['^/connections/([^/]+)/attribute-defaults$', attributeDefaults],
  ['^/connections/([^/]+)/instant-notifications$', instantNotifications],
  ['^/connections/([^/]+)/sync-policies$', syncPolicies],
  // Sipariş Masrafları of the Shopify shop (OrderCostsPanel).
  ['^/connections/([^/]+)/cost-figures$', { commissionRate: 18, cargo: null, serviceFee: null, serviceFeeRate: null, paysReturnCargo: null, panel: { commissionRate: null, cargo: 98.34, cargoLearned: true, serviceFee: 13.19, serviceFeeRate: 1.5 }, version: 2 }],
  ['^/connections/cost-figures$', { items: [] }],
  ['^/connections/([^/]+)/order-costs$', { cargo: 95, cardPercent: 3.5, cardFixed: 0.25, platformPercent: 2, paysReturnCargo: false, saved: true, version: 3 }],
  // The write diagnosis (ARC-012): what the live connections said on 8 Dec 2026; nothing here is a hold the screen warns about.
  ['^/connections/([^/]+)/write-permission$', ({ url }) => ({
    connectionId: url.pathname.split('/').at(-2), platformCode: 'TRENDYOL', evaluatedAt: '2026-10-20T06:30:00Z',
    note: 'Satırlar bağlantı düzeyindeki kapıları gösterir. Ürün ve sipariş bazındaki koşullar (etkin teklif, eşleşme, geçerli fiyat, hazır fatura belgesi, paketin durumu) gönderim anında ayrıca denetlenir.',
    lines: [
      { key: 'price-stock-change', label: 'Fiyat ve Stok · Anlık Gönderim', state: 'CHECKED_AT_SEND', reasons: [], sendTimeChecks: [{ code: 'ORDER_READ_FRESHNESS', message: 'Değişiklikten sonra başlayan sipariş okuması bitene kadar (en çok 10 dk) beklenir; araya düşen sipariş önce stoktan düşülür.' }], delaySeconds: 0 },
      { key: 'price-stock-catch-up', label: 'Fiyat ve Stok · Bekleyen Gönderim Taraması', state: 'CHECKED_AT_SEND', reasons: [], sendTimeChecks: [{ code: 'PUSH_IN_FLIGHT', message: 'Bağlantının önceki otomatik gönderimi sürüyorsa tarama bir sonraki tura kalır.' }], delaySeconds: 0 },
      { key: 'price-stock-hourly', label: 'Fiyat ve Stok · Saatlik Kontrol', state: 'CLOSED', reasons: [{ code: 'HOURLY_CYCLE_SHADOW', message: 'Saatlik tur Gölge yönteminde: yalnız ölçer, pazaryerine göndermez.' }, { code: 'FULL_RECONCILE_RUN_PAUSED', message: 'Durdurulmuş Kontrol Var: duraklatılmış stok ve fiyat kontrolü Devam Et ya da İptal ile kapanmadan yeni tur başlamaz.' }], sendTimeChecks: [], delaySeconds: 0 },
      { key: 'price-stock-nightly', label: 'Fiyat ve Stok · Gece Kontrolü', state: 'CHECKED_AT_SEND', reasons: [], sendTimeChecks: [{ code: 'RUN_IN_PROGRESS', message: 'Bağlantının başka bir kontrol turu sürüyorsa bu tur atlanır.' }], delaySeconds: 0 },
      { key: 'price-stock-manual', label: 'Fiyat ve Stok · Platformlarda Güncelle', state: 'OPEN', reasons: [], sendTimeChecks: [], delaySeconds: 0 },
      { key: 'publication', label: 'Ürün Yayını', state: 'OPEN', reasons: [], sendTimeChecks: [], delaySeconds: 0 },
      { key: 'invoice-link', label: 'Fatura Linki', state: 'OPEN', reasons: [], sendTimeChecks: [], delaySeconds: 0 },
      { key: 'shipment', label: 'Kargo İşlemleri', state: 'OPEN', reasons: [], sendTimeChecks: [], delaySeconds: 0 },
      { key: 'return', label: 'İade Kararları', state: 'OPEN', reasons: [], sendTimeChecks: [], delaySeconds: 0 }
    ]
  })],
  ['^/connections/([^/]+)/n11-shipment-templates$', ['Standart Kargo', 'Ücretsiz Kargo 500 TL Üzeri']],

  // Jobs
  ['GET /jobs', ({ url }) => jobsMatching(url)],
  ['GET /jobs/page', ({ url }) => { const matching = jobsMatching(url); const items = url.searchParams.get('groupBy') === 'model' ? jobRows(matching) : matching; return { items, nextCursor: null, hasMore: false, totalCount: items.length, supportedFilters: null } }],
  ['GET /jobs/counts', jobCounts],
  ['GET /platform/queue/types', jobMetrics],
  ['GET /platform/queue/types/failures', ({ url }) => jobFailures(url)],
  ['GET /platform/queue/lanes', dispatcherLaneMetrics],
  ['GET /platform/queue/states', jobCounts],
  ['GET /platform/queue/quota', quotaUsage],
  ['GET /platform/queue/order-latency', orderLatency],
  ['^/jobs/([^/]+)$', jobDetail],
  // İşlem Takibi › Loglar: no price/stock line has been sent yet (automatic writes are off).
  ['GET /price-stock-send-log', { items: [], nextCursor: null, hasMore: false }],
]

export { FIXTURE_SENTINEL } from './sentinel.mjs'
