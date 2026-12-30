// Back-office screens: Faturalar (/invoices), Ürün Soruları (/questions) and Sistem Ayarları (/settings). Fixed data
// around 15–20 October 2026 (Istanbul); the capture clock stands at 2026-10-20 09:30 (+03:00) = 06:30Z.
// Connection ids and store names are the shell's (fixtures/shell.mjs): c-ty, c-hb, c-sh, c-n11, c-pz, c-ef.
// Product images are same-origin files only; cargo names avoid carriers whose icon lives on an external CDN.

const productImage = '/pack/brand/ravencia-symbol-light.svg'
const productImageSmall = '/pack/brand/ravencia-symbol-compact-light.svg'

// ── Faturalar ────────────────────────────────────────────────────────────────────────────────────────────────────────

const connectionIds = { TRENDYOL: 'c-ty', HEPSIBURADA: 'c-hb', SHOPIFY: 'c-sh', N11: 'c-n11', PAZARAMA: 'c-pz' }
const platformNames = { TRENDYOL: 'Trendyol', HEPSIBURADA: 'Hepsiburada', SHOPIFY: 'Shopify', N11: 'n11', PAZARAMA: 'Pazarama' }
const address = (fullAddress, district, city) => JSON.stringify({ fullAddress, district, city, country: 'Türkiye' })

// The rows' explanation cards (the server's InvoiceReviewReasonTexts.Help, one form of each reason).
const reviewReasonHelps = {
  'delivery-failed': "Fatura kesildi ama pazaryerine iletilemedi. Neden: Pazaryeri faturayı göstermedi; iletim yeniden denenecek. Ne yapmalı: pazaryerinin satıcı panelinde faturaya bakın. Orada görüyorsanız Çözüldü Olarak İşaretle'yi seçin. Yeni fatura kesilmez.",
  'shopify-unconfirmed': "Shopify siparişi: panelden bu sipariş için fatura kesilmedi ve kayıtlı bir fatura bağlantımız yok; bu yüzden panel siparişin faturalanıp faturalanmadığını bilemiyor. Ne yapmalı: faturayı başka bir yerde kestiyseniz Çözüldü Olarak İşaretle'yi seçin; kesmediyseniz İşlemler menüsündeki Fatura Oluştur ile kesin.",
  'creation-refused': "Fatura oluşturulamadı, hiçbir fatura kesilmedi. Neden: Alıcı e-Fatura mükellefi; e-Arşiv kesilemez. Önizlemeyi yeniden açın; mükellef sorgusu faturayı e-Fatura olarak hazırlar. Ne yapmalı: nedenini düzeltin, ardından İşlemler menüsünden faturayı yeniden deneyin.",
  'retries-stopped': "Faturanın pazaryerine otomatik iletim denemeleri durdu. Son neden: Fatura kesildi; pazaryerine iletimi otomatik denemelerle doğrulanamadı ve denemeler durdu. Ne yapmalı: pazaryerinin satıcı panelinde faturaya bakın. Orada görüyorsanız Çözüldü Olarak İşaretle'yi seçin; yoksa nedenini giderin.",
  'result-unknown': "Fatura sonucu belirsiz; E-Faturam'da kesilip kesilmediği bilinmiyor. Neden: Sağlayıcıya gönderim sonucu alınamadı. Ne yapmalı: E-Faturam portalında faturayı arayın. Kesilmişse Çözüldü Olarak İşaretle'yi seçin; kesilmemişse yeniden gönderim yalnız sizin onayınızla açılır.",
  'review-required': "Fatura E-Faturam'da kesildi ve incelemenizi bekliyor. Neden: Pazaryerinde bu pakete ait bir fatura zaten görünüyor; üzerine yazılmadı. Pazaryeri panelinde kontrol edin. Ne yapmalı: faturayı ve nedenini kontrol edin; gerekeni yaptıysanız Çözüldü Olarak İşaretle'yi seçin. Yeni fatura kesilmez.",
  'adjustment-required': "Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade belgesi gerekli. Ne yapmalı: E-Faturam portalında faturayı iptal edin ya da iade belgesini düzenleyin, ardından Çözüldü Olarak İşaretle'yi seçin.",
  'fully-returned': "Siparişin bütün ürünleri fatura kesilmeden iade edildi; bu sipariş için satış faturası kesilmez. Ne yapmalı: başka bir şey gerekmez; gördüğünüzü belirtmek için Çözüldü Olarak İşaretle'yi seçin.",
  'return-document': "Fatura kesildikten sonra siparişin bazı ürünleri iade edildi; kesilen fatura geçerli kalır, iade edilen ürünler için ayrı bir iade belgesi gerekir. Ne yapmalı: iade belgesini E-Faturam portalında düzenleyin, ardından Çözüldü Olarak İşaretle'yi seçin.",
}

function workspaceItem(item) {
  const platformCode = item.platformCode
  const lines = item.lines ?? []
  return {
    orderId: `ord-${item.key}`,
    packageId: `pkg-${item.key}`,
    orderNumber: item.orderNumber,
    customerName: item.customerName,
    orderedAt: item.orderedAt,
    shipmentStatus: item.shipmentStatus,
    deliveredAt: item.deliveredAt ?? null,
    invoiceDueAt: item.invoiceDueAt ?? null,
    isDueSoon: item.isDueSoon ?? false,
    currency: 'TRY',
    amount: item.amount,
    productCount: lines.reduce((total, line) => total + line.quantity, 0),
    primaryImageUrl: lines[0]?.imageUrl ?? null,
    cargoProviderName: item.cargoProviderName ?? null,
    cargoTrackingNumber: item.cargoTrackingNumber ?? null,
    invoiceId: item.invoiceId ?? null,
    invoiceStatus: item.invoiceStatus,
    invoiceNumber: item.invoiceNumber ?? null,
    canCreateInvoice: item.canCreateInvoice ?? false,
    shipmentAddressJson: item.shipmentAddressJson ?? null,
    invoiceAddressJson: item.invoiceAddressJson ?? item.shipmentAddressJson ?? null,
    lines,
    invoiceErrorCode: item.invoiceErrorCode ?? null,
    invoiceDeliveryStatus: item.deliveryStatus ?? null,
    invoiceDeliveryReference: item.invoiceDeliveryReference ?? null,
    invoiceDocumentAvailable: item.invoiceDocumentAvailable ?? false,
    marketplaceInvoiceUrl: null,
    platformCode,
    platformDisplayName: platformNames[platformCode],
    invoiceCreationEnabled: item.invoiceCreationEnabled ?? platformCode !== 'TRENDYOL',
    marketplaceInvoiceReadErrorCode: item.marketplaceInvoiceReadErrorCode ?? null,
    marketplaceInvoiceReadErrorSummary: item.marketplaceInvoiceReadErrorSummary ?? null,
    environment: 'PRODUCTION',
    manualInvoiceDocumentId: item.manualInvoiceDocumentId ?? null,
    manualInvoiceDocumentType: item.manualInvoiceDocumentId ? 'PDF' : null,
    manualInvoiceDocumentUrl: null,
    manualInvoiceNumber: item.manualInvoiceNumber ?? null,
    manualInvoiceIssuedAt: item.manualInvoiceIssuedAt ?? null,
    manualInvoiceDeliveryStatus: item.manualInvoiceDeliveryStatus ?? null,
    manualInvoiceDeliveryErrorCode: null,
    fiscalStatus: item.fiscalStatus ?? (item.invoiceId ? 'ISSUED' : 'NONE'),
    platformInvoiceStatus: item.platformInvoiceStatus ?? 'NOT_INVOICED',
    deliveryStatus: item.deliveryStatus ?? null,
    currentPlatformInvoiceUrl: null,
    lastSuccessfulCheckAt: item.lastSuccessfulCheckAt ?? '2026-10-20T06:05:00Z',
    allowedActions: item.allowedActions ?? (platformCode === 'SHOPIFY' ? [] : ['CHECK_PLATFORM']),
    previousPlatformInvoiceReferences: item.previousPlatformInvoiceReferences ?? [],
    marketplaceConnectionId: connectionIds[platformCode],
    externalOrderId: item.orderNumber.replace(/\D/g, '') || item.orderNumber,
    externalPackageNumber: item.packageNumber ?? null,
    reviewReason: item.reviewReason ?? null,
    invoiceProblem: ['delivery-failed', 'retries-stopped', 'result-unknown', 'review-required', 'adjustment-required', 'creation-refused'].includes(item.reviewReason) ? item.reviewReason : null,
    reviewReasonHelp: item.reviewReason ? reviewReasonHelps[item.reviewReason] ?? null : null,
    reviewKey: item.reviewReason ? `${item.reviewReason}:${item.invoiceErrorCode ?? ''}` : null,
    reviewMark: item.reviewMark ? { packageId: `pkg-${item.key}`, reasonKey: `${item.reviewReason}:${item.invoiceErrorCode ?? ''}`, ...item.reviewMark } : null,
    noInvoiceDue: item.noInvoiceDue ?? null,
    returnChip: item.returnChip ?? null,
    movedToReturns: item.movedToReturns ?? false,
    // Bireysel / Kurumsal and "Fatura Alıcısı" (InvoiceRecipientSummaryView); rows without them show no tag, as on live.
    buyerType: item.recipient?.buyerType ?? null,
    recipient: item.recipient ?? null,
    tab: item.tab,
  }
}

const line = (sku, barcode, description, quantity, unitPrice, imageUrl = null, vatRate = 20, cancelledQuantity = 0) => ({ sku, barcode, description, quantity, unitPrice, vatRate, imageUrl, cancelledQuantity })

// The three kinds of invoice recipient (owner, 18 Dec 2026): a person on an e-Arşiv (the consumer identity), a company with a VKN
// that the e-Fatura lookup found registered, and a company without a tax number (the invoice stops).
const recipients = {
  person: { buyerType: { kind: 'Individual', reason: 'Bilgi yok, bireysel sayıldı' }, partyKind: 'PERSON', firstName: 'Zeynep', surname: 'Kaya', companyTitle: null, identityKind: 'CONSUMER',
    identityNumber: '11111111111', taxOffice: null, addressLine: 'Bağdat Cad. No:214 D:6 Suadiye', district: 'Kadıköy', city: 'İstanbul', postalCode: '34740', countryCode: 'TR', invoiceType: 'EARSIVFATURA',
    taxpayerStatus: 'NOT_REQUIRED', taxpayerTitle: null, stopCode: null },
  company: { buyerType: { kind: 'Corporate', reason: 'Vergi numarası var' }, partyKind: 'COMPANY', firstName: null, surname: null, companyTitle: 'Demir Tekstil Sanayi ve Ticaret Ltd. Şti.', identityKind: 'VKN',
    identityNumber: '9876543217', taxOffice: 'Çankaya', addressLine: 'Kızılay Mah. Atatürk Blv. No:91/4', district: 'Çankaya', city: 'Ankara', postalCode: '06420', countryCode: 'TR', invoiceType: 'TEMELFATURA',
    taxpayerStatus: 'REGISTERED', taxpayerTitle: 'DEMİR TEKSTİL SANAYİ VE TİCARET LİMİTED ŞİRKETİ', stopCode: null },
  missing: { buyerType: { kind: 'CorporateTaxIdMissing', reason: 'Şirket adı var, vergi numarası yok — fatura kesilirken sorulacak' }, partyKind: 'COMPANY', firstName: null, surname: null,
    companyTitle: 'Arslan Tasarım', identityKind: null, identityNumber: null, taxOffice: null, addressLine: 'Nilüfer Köyü Sk. No:7 Görükle', district: 'Nilüfer', city: 'Bursa', postalCode: null, countryCode: 'TR',
    invoiceType: null, taxpayerStatus: null, taxpayerTitle: null, stopCode: 'EFATURAM_CORPORATE_TAX_ID_REQUIRED' },
}

const invoiceRows = [
  workspaceItem({ tab: 'UNINVOICED', key: 'ty-10400000012', recipient: recipients.person, platformCode: 'TRENDYOL', orderNumber: '10400000012', packageNumber: '3280000003', customerName: 'Zeynep Kaya', orderedAt: '2026-10-13T07:15:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-15T11:20:00Z', invoiceDueAt: '2026-10-20T20:59:00Z', isDueSoon: true, amount: 1249.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000005', invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, invoiceCreationEnabled: false, shipmentAddressJson: address('Bağdat Cad. No:214 D:6 Suadiye', 'Kadıköy', 'İstanbul'), lines: [line('RV-KZK-001-S', '8690000000017', 'Yün Karışımlı Kazak · Lacivert · S', 1, 749.9, productImage), line('RV-ATK-014', '8690000000024', 'Örme Atkı · Gri', 1, 500, null), line('RV-ELD-003', '8690000000277', 'Deri Eldiven · Siyah', 0, 320, null, 20, 1)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'hb-4570000002', recipient: recipients.company, platformCode: 'HEPSIBURADA', orderNumber: '4570000002', packageNumber: 'HB4570000002', customerName: 'Mehmet Demir', orderedAt: '2026-10-17T13:05:00Z', shipmentStatus: 'SHIPPED', invoiceDueAt: '2026-10-24T20:59:00Z', amount: 389.5, cargoProviderName: 'Sendeo', cargoTrackingNumber: 'SND2026101700451', invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, shipmentAddressJson: address('Kızılay Mah. Atatürk Blv. No:91/4', 'Çankaya', 'Ankara'), lines: [line('RV-TSH-210-M', '8690000000031', 'Basic Tişört · Beyaz · M', 2, 194.75, productImageSmall)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'n11-221000002', platformCode: 'N11', orderNumber: '221000002', customerName: 'Elif Şahin', orderedAt: '2026-10-16T18:30:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-18T10:12:00Z', invoiceDueAt: '2026-10-23T20:59:00Z', amount: 2140, cargoProviderName: 'UPS Kargo', cargoTrackingNumber: '1Z84A7F20412', invoiceId: 'inv-n11-2207', invoiceNumber: 'RVN2026000000412', invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', invoiceErrorCode: 'REMOTE_INVOICE_NOT_PRESENT', deliveryStatus: 'RETRYABLE_FAILURE', invoiceDocumentAvailable: true, reviewReason: 'delivery-failed', shipmentAddressJson: address('Alsancak Mah. Kıbrıs Şehitleri Cad. No:38', 'Konak', 'İzmir'), lines: [line('RV-MNT-330-L', '8690000000048', 'Kaşe Mont · Camel · L', 1, 2140, productImage)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'shp-rv1048', recipient: recipients.missing, platformCode: 'SHOPIFY', orderNumber: 'RV-1048', customerName: 'Selin Arslan', orderedAt: '2026-10-18T09:50:00Z', shipmentStatus: 'READY_TO_SHIP', invoiceDueAt: '2026-10-25T20:59:00Z', amount: 1675, cargoProviderName: 'Kargoist', cargoTrackingNumber: 'KGI-0048-2611', invoiceStatus: 'FATURA_INCELENECEK', fiscalStatus: 'NONE', reviewReason: 'shopify-unconfirmed', shipmentAddressJson: address('Nilüfer Köyü Sk. No:7 Görükle', 'Nilüfer', 'Bursa'), lines: [line('RV-ELB-077-38', '8690000000055', 'Keten Elbise · Haki · 38', 1, 1150, productImage), line('RV-KMR-008', '8690000000062', 'Deri Kemer · Kahverengi', 1, 525, null)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'pzr-PZ20261014', platformCode: 'PAZARAMA', orderNumber: 'PZ202610140931', customerName: 'Burak Yıldız', orderedAt: '2026-10-14T10:10:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-16T14:40:00Z', invoiceDueAt: '2026-10-21T20:59:00Z', amount: 459.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000006', invoiceId: 'inv-pzr-0931', invoiceNumber: 'RVN2026000000398', invoiceStatus: 'FATURA_ISLENIYOR', deliveryStatus: 'SUBMITTED', shipmentAddressJson: address('Cumhuriyet Mah. İnönü Cad. No:12', 'Tepebaşı', 'Eskişehir'), lines: [line('RV-PNT-115-32', '8690000000079', 'Chino Pantolon · Bej · 32', 1, 459.9, productImageSmall)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'hb-4570000001', platformCode: 'HEPSIBURADA', orderNumber: '4570000001', packageNumber: 'HB4570000001', customerName: 'Ayşe Çelik', orderedAt: '2026-10-12T16:45:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-14T09:05:00Z', invoiceDueAt: '2026-10-21T08:00:00Z', isDueSoon: true, amount: 899, cargoProviderName: 'Sendeo', cargoTrackingNumber: 'SND2026101200317', invoiceId: 'inv-hb-3310', invoiceStatus: 'FATURA_BELIRSIZ', invoiceErrorCode: 'INVOICE_SUBMISSION_OUTCOME_UNKNOWN', deliveryStatus: 'UNKNOWN', reviewReason: 'result-unknown', reviewMark: { note: 'E-Faturam portalında kesildiği görüldü.', markedByName: 'Ravencia Sahibi', markedAt: '2026-10-20T07:30:00Z' }, shipmentAddressJson: address('Fevzi Çakmak Mah. Gazi Cad. No:55', 'Karatay', 'Konya'), lines: [line('RV-GML-402-L', '8690000000086', 'Oxford Gömlek · Mavi · L', 2, 449.5, productImage)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'ty-10400000013', platformCode: 'TRENDYOL', orderNumber: '10400000013', packageNumber: '3290000001', customerName: 'Can Öztürk', orderedAt: '2026-10-19T19:20:00Z', shipmentStatus: 'CREATED', amount: 329.99, invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, invoiceCreationEnabled: false, shipmentAddressJson: address('Yenişehir Mah. Kıbrıs Cad. No:3', 'Akdeniz', 'Mersin'), lines: [line('RV-BRT-019', '8690000000093', 'Triko Bere · Siyah', 1, 329.99, null)] }),
  workspaceItem({ tab: 'UNINVOICED', key: 'n11-221000001', platformCode: 'N11', orderNumber: '221000001', customerName: 'Deniz Aydın', orderedAt: '2026-10-15T12:00:00Z', shipmentStatus: 'CANCELLED', amount: 1320, cargoProviderName: 'UPS Kargo', cargoTrackingNumber: '1Z84A7F19877', invoiceId: 'inv-n11-2188', invoiceStatus: 'FATURA_REDDEDILDI', invoiceErrorCode: 'EINVOICE_RECIPIENT_REQUIRES_EFATURA', reviewReason: 'creation-refused', marketplaceInvoiceReadErrorCode: 'REMOTE_PACKAGE_NOT_FOUND', marketplaceInvoiceReadErrorSummary: 'n11 paketi bulamadı (404).', shipmentAddressJson: address('Atakum Mah. Atatürk Blv. No:240', 'Atakum', 'Samsun'), lines: [line('RV-YLK-020-M', '8690000000109', 'Şişme Yelek · Antrasit · M', 1, 1320, productImageSmall)] }),
  workspaceItem({ tab: 'INVOICED', key: 'shp-rv1039', platformCode: 'SHOPIFY', orderNumber: 'RV-1039', customerName: 'Merve Koç', orderedAt: '2026-10-11T08:25:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-13T15:10:00Z', amount: 2380, cargoProviderName: 'Kargoist', cargoTrackingNumber: 'KGI-0039-2588', invoiceId: 'inv-shp-1039', invoiceStatus: 'FATURA_YUKLENDI', invoiceDocumentAvailable: true, manualInvoiceDocumentId: 'mdoc-1039', manualInvoiceNumber: 'RVA2026000000371', manualInvoiceIssuedAt: '2026-10-13T16:00:00Z', manualInvoiceDeliveryStatus: 'CONFIRMED', shipmentAddressJson: address('Konyaaltı Cad. No:112 D:9', 'Muratpaşa', 'Antalya'), lines: [line('RV-TRC-501-M', '8690000000116', 'Trençkot · Bej · M', 1, 2380, productImage)] }),
  workspaceItem({ tab: 'INVOICED', key: 'ty-10400000010', platformCode: 'TRENDYOL', orderNumber: '10400000010', packageNumber: '3280000002', customerName: 'Hakan Polat', orderedAt: '2026-10-10T11:40:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-12T13:30:00Z', amount: 679.8, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000004', invoiceId: 'inv-ty-7764', invoiceNumber: 'RVN2026000000355', invoiceStatus: 'FATURA_KONTROLDE', platformInvoiceStatus: 'INVOICED', deliveryStatus: 'CONFIRMED', invoiceDocumentAvailable: true, shipmentAddressJson: address('Merkez Mah. Cumhuriyet Cad. No:18', 'Odunpazarı', 'Eskişehir'), lines: [line('RV-SWT-090-L', '8690000000123', 'Kapüşonlu Sweatshirt · Bordo · L', 2, 339.9, productImageSmall)] }),
  workspaceItem({ tab: 'INVOICED', key: 'hb-4560000001', platformCode: 'HEPSIBURADA', orderNumber: '4560000001', packageNumber: 'HB4560000001', customerName: 'Gizem Er', orderedAt: '2026-10-09T09:15:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-11T12:45:00Z', amount: 1099, cargoProviderName: 'Sendeo', cargoTrackingNumber: 'SND2026100900128', invoiceId: 'inv-hb-4412', invoiceNumber: 'RVN2026000000349', invoiceStatus: 'FATURA_KESILDI', platformInvoiceStatus: 'INVOICED', deliveryStatus: 'CONFIRMED', invoiceDeliveryReference: 'HB-INV-88412', invoiceDocumentAvailable: true, shipmentAddressJson: address('Yıldırım Mah. Ulubatlı Hasan Blv. No:7', 'Osmangazi', 'Bursa'), lines: [line('RV-CKT-220-40', '8690000000130', 'Deri Ceket · Siyah · 40', 1, 1099, productImage)] }),
  workspaceItem({ tab: 'INVOICED', key: 'pzr-PZ20261008', platformCode: 'PAZARAMA', orderNumber: 'PZ202610080514', customerName: 'Oğuz Kurt', orderedAt: '2026-10-08T17:55:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-10T10:30:00Z', amount: 249.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000003', invoiceId: 'inv-pzr-0514', invoiceNumber: 'RVN2026000000341', invoiceStatus: 'FATURA_KESILDI', platformInvoiceStatus: 'INVOICED', deliveryStatus: 'CONFIRMED', invoiceDocumentAvailable: true, shipmentAddressJson: address('Selçuklu Mah. Mevlana Cad. No:44', 'Selçuklu', 'Konya'), lines: [line('RV-COR-003', '8690000000147', 'Pamuklu Çorap · 3’lü Paket', 1, 249.9, null)] }),
  // One row of each remaining İncelenecekler reason (the tab's screenshot shows every reason line).
  workspaceItem({ tab: 'INVOICED', key: 'ty-10400000021', platformCode: 'TRENDYOL', orderNumber: '10400000021', packageNumber: '3280000021', customerName: 'Kerem Aksoy', orderedAt: '2026-10-09T08:10:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-11T10:00:00Z', amount: 559.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000021', invoiceId: 'inv-ty-0021', invoiceNumber: 'RVN2026000000321', invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', invoiceErrorCode: 'INVOICE_DELIVERY_RECOVERY_EXHAUSTED', invoiceDocumentAvailable: true, reviewReason: 'retries-stopped', lines: [line('RV-SAL-011', '8690000000211', 'Şal · Bej', 1, 559.9, null)] }),
  workspaceItem({ tab: 'INVOICED', key: 'hb-4560000022', platformCode: 'HEPSIBURADA', orderNumber: '4560000022', packageNumber: 'HB4560000022', customerName: 'Nazlı Tan', orderedAt: '2026-10-08T12:20:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-10T09:30:00Z', amount: 749, cargoProviderName: 'Sendeo', cargoTrackingNumber: 'SND2026100800222', invoiceId: 'inv-hb-0022', invoiceNumber: 'RVN2026000000322', invoiceStatus: 'MANUAL_REVIEW', invoiceErrorCode: 'PLATFORM_INVOICE_ALREADY_PRESENT', invoiceDocumentAvailable: true, reviewReason: 'review-required', lines: [line('RV-HIR-004', '8690000000228', 'Hırka · Gri', 1, 749, null)] }),
  workspaceItem({ tab: 'INVOICED', key: 'ty-10400000023', platformCode: 'TRENDYOL', orderNumber: '10400000023', packageNumber: '3280000023', customerName: 'Sena Yurt', orderedAt: '2026-10-07T15:00:00Z', shipmentStatus: 'CANCELLED', amount: 399, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000023', invoiceId: 'inv-ty-0023', invoiceNumber: 'RVN2026000000323', invoiceStatus: 'FATURA_DUZELTME_GEREKLI', invoiceErrorCode: 'INVOICE_ADJUSTMENT_REQUIRED', invoiceDocumentAvailable: true, reviewReason: 'adjustment-required', lines: [line('RV-BOT-002', '8690000000235', 'Bot · Siyah · 38', 1, 399, null)] }),
  // "İptal ve İade" (owner, 1 Dec 2026): every unit returned / cancelled and no invoice; never in İncelenecekler.
  workspaceItem({ tab: 'UNINVOICED', key: 'n11-221000024', platformCode: 'N11', orderNumber: '221000024', customerName: 'Tolga Er', orderedAt: '2026-10-06T11:00:00Z', shipmentStatus: 'RETURNED', amount: 289, cargoProviderName: 'UPS Kargo', cargoTrackingNumber: '1Z84A7F20024', invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, noInvoiceDue: 'RETURNED', returnChip: 'TAM_IPTAL', lines: [line('RV-KEP-009', '8690000000242', 'Kep · Lacivert', 1, 289, null)] }),
  workspaceItem({ tab: 'CANCELLED', key: 'ty-10400000026', platformCode: 'TRENDYOL', orderNumber: '10400000026', packageNumber: '3280000026', customerName: 'Mert Uçar', orderedAt: '2026-10-05T16:30:00Z', shipmentStatus: 'CANCELLED', amount: 649.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000026', invoiceStatus: 'IPTAL_EDILDI', noInvoiceDue: 'CANCELLED', lines: [line('RV-PNC-012-M', '8690000000266', 'Polar Ceket · Haki · M', 0, 649.9, null, 20, 1)] }),
  // İadeler: an invoiced order with returns ("Kısmi İade") and one moved there by hand ("Tam İptal").
  workspaceItem({ tab: 'RETURNS', key: 'hb-4560000031', platformCode: 'HEPSIBURADA', orderNumber: '4560000031', packageNumber: 'HB4560000031', customerName: 'Arda Kılıç', orderedAt: '2026-10-04T10:20:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-06T12:00:00Z', amount: 1180, cargoProviderName: 'Sendeo', cargoTrackingNumber: 'SND2026100400311', invoiceId: 'inv-hb-0031', invoiceNumber: 'RVN2026000000331', invoiceStatus: 'FATURA_KESILDI', platformInvoiceStatus: 'INVOICED', deliveryStatus: 'CONFIRMED', invoiceDocumentAvailable: true, returnChip: 'KISMI_IADE', lines: [line('RV-SRT-044-L', '8690000000284', 'Spor Tişört · Lacivert · L', 2, 590, null)] }),
  workspaceItem({ tab: 'RETURNS', key: 'ty-10400000032', platformCode: 'TRENDYOL', orderNumber: '10400000032', packageNumber: '3280000032', customerName: 'Lale Yıldız', orderedAt: '2026-10-03T09:00:00Z', shipmentStatus: 'RETURNED', amount: 459.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000032', invoiceStatus: 'FATURA_BEKLIYOR', canCreateInvoice: true, noInvoiceDue: 'RETURNED', returnChip: 'TAM_IPTAL', movedToReturns: true, lines: [line('RV-PNT-115-32', '8690000000079', 'Chino Pantolon · Bej · 32', 1, 459.9, null)] }),
  workspaceItem({ tab: 'INVOICED', key: 'pzr-PZ20261005', platformCode: 'PAZARAMA', orderNumber: 'PZ202610050712', customerName: 'İpek Gül', orderedAt: '2026-10-05T09:40:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-07T13:00:00Z', amount: 980, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000025', invoiceId: 'inv-pzr-0712', invoiceNumber: 'RVN2026000000325', invoiceStatus: 'FATURA_KESILDI', platformInvoiceStatus: 'INVOICED', deliveryStatus: 'CONFIRMED', invoiceDocumentAvailable: true, reviewReason: 'return-document', lines: [line('RV-ETK-071-38', '8690000000259', 'Etek · Bordo · 38', 2, 490, null)] }),
  workspaceItem({ tab: 'INVOICED', key: 'ty-10400000008', platformCode: 'TRENDYOL', orderNumber: '10400000008', packageNumber: '3280000001', customerName: 'Ece Yalçın', orderedAt: '2026-10-07T14:20:00Z', shipmentStatus: 'RETURNED', amount: 549.9, cargoProviderName: 'MNG Kargo', cargoTrackingNumber: '7330000000002', invoiceStatus: 'FATURA_IPTAL', invoiceCreationEnabled: false, shipmentAddressJson: address('Çarşı Mah. Uzun Sk. No:21', 'Ortahisar', 'Trabzon'), lines: [line('RV-ETK-061-38', '8690000000154', 'Pileli Etek · Siyah · 38', 1, 549.9, null)] }),
]

// The İncelenecekler card and its REVIEW tab (InvoiceReviewPolicy): rows with a review reason no mark has settled; the
// tab's "Çözüldü Olarak İşaretlenenler" filter shows the marked ones.
const isReview = row => row.tab !== 'HIDDEN' && Boolean(row.reviewReason) && !row.reviewMark

// "Fatura Oluşturma Önizlemesi" (POST /invoice-workspace/preview) as the server writes it: the lines and totals of the
// E-Faturam request (VAT inside the sale price, worked out here only to stand in for the server), the recipient, the dates.
const kurus = value => Math.round(value * 100) / 100
function invoicePreview({ body }) {
  const request = JSON.parse(body ?? '{}')
  return (request.items ?? []).map(target => {
    const row = invoiceRows.find(item => item.orderId === target.orderId) ?? invoiceRows[0]
    const recipient = row.recipient ?? recipients.person
    // A corporate buyer without a usable tax number never gets a draft: in a bulk preview it is a blocked row with the reason.
    if (recipient.stopCode === 'EFATURAM_CORPORATE_TAX_ID_REQUIRED') return {
      orderId: row.orderId, packageId: row.packageId, providerConnectionId: 'c-ef', orderNumber: row.orderNumber, platformCode: row.platformCode, platformName: platformNames[row.platformCode], environment: '',
      customerType: '', customerName: '', taxIdentityNumber: '', invoiceAddressJson: '{}', invoiceType: '', currency: 'TRY', taxExclusiveTotal: 0, discountTotal: 0, taxTotal: 0, payableTotal: 0, lines: [],
      canConfirm: false, blockedReason: 'Kurumsal müşteri için geçerli 10 haneli vergi numarası veya 11 haneli T.C. kimlik numarası eksik ya da kontrol hanesi hatalı.', previewDigest: '',
      existingInvoiceId: null, existingInvoiceStatus: null, nextAction: null, includeInternetSalesInfo: false, returnedLines: [],
    }
    const invoiceType = recipient.invoiceType ?? 'EARSIVFATURA'
    const lines = row.lines.filter(item => item.quantity > 0).map(item => {
      const total = kurus(item.unitPrice * item.quantity)
      const vatAmount = kurus(total * item.vatRate / (100 + item.vatRate))
      const taxableAmount = kurus(total - vatAmount)
      return { description: item.description, sku: item.sku, quantity: item.quantity, unit: 'ADET', vatRate: item.vatRate, unitPrice: item.unitPrice, discountAmount: 0, vatAmount, total,
        invoiceUnitPrice: Math.round(taxableAmount / item.quantity * 1_000_000) / 1_000_000, lineExtensionAmount: taxableAmount, taxableAmount }
    })
    const sum = key => kurus(lines.reduce((total, item) => total + item[key], 0))
    const rates = [...new Set(lines.map(item => item.vatRate))]
    const eArchive = invoiceType === 'EARSIVFATURA'
    const internetSale = eArchive && request.includeInternetSalesInfo
      ? { purchaseUrl: `https://www.${row.platformCode === 'HEPSIBURADA' ? 'hepsiburada' : 'trendyol'}.com`, paymentAgentName: platformNames[row.platformCode], paymentMeans: 'MEDIATOR', paymentDate: row.orderedAt }
      : null
    return {
      orderId: row.orderId, packageId: row.packageId, providerConnectionId: 'c-ef', orderNumber: row.orderNumber, platformCode: row.platformCode, platformName: platformNames[row.platformCode], environment: 'PRODUCTION',
      customerType: recipient.partyKind === 'PERSON' ? 'Bireysel' : 'Kurumsal', customerName: row.customerName, taxIdentityNumber: recipient.identityNumber ?? '—', invoiceAddressJson: row.invoiceAddressJson ?? '{}',
      invoiceType, currency: 'TRY', taxExclusiveTotal: sum('taxableAmount'), discountTotal: 0, taxTotal: sum('vatAmount'), payableTotal: sum('total'), lines,
      canConfirm: !recipient.stopCode, blockedReason: recipient.stopCode ? 'Kurumsal müşteri için geçerli 10 haneli vergi numarası veya 11 haneli T.C. kimlik numarası eksik ya da kontrol hanesi hatalı.' : null,
      previewDigest: `digest-${row.orderId}`, existingInvoiceId: null, existingInvoiceStatus: null, nextAction: recipient.stopCode ? 'REVIEW' : 'CREATE_AND_SUBMIT', includeInternetSalesInfo: Boolean(internetSale),
      targetPackageNumbers: row.externalPackageNumber ? [row.externalPackageNumber] : [], deliveryCarrierName: eArchive ? row.cargoProviderName : null, deliverySentAt: eArchive ? row.orderedAt : null,
      deliveryPackageNumber: eArchive ? row.externalPackageNumber : null, taxpayerStatus: recipient.taxpayerStatus === 'NOT_REQUIRED' ? null : recipient.taxpayerStatus, taxpayerTitle: recipient.taxpayerTitle,
      targetAlias: invoiceType === 'TEMELFATURA' ? 'urn:mail:defaultpk@demirtekstil.example' : null, internetSalesInfoBlockedReason: null, returnedLines: [],
      recipient, internetSale, orderDate: row.orderedAt.slice(0, 10), issueDate: '2026-10-20', invoiceTypeCode: 'SATIS', providerName: 'Ravencia E-Faturam',
      totals: { lineExtensionAmount: sum('lineExtensionAmount'), allowanceTotalAmount: 0, taxExclusiveAmount: sum('taxableAmount'),
        taxes: rates.map(rate => ({ vatRate: rate, taxableAmount: kurus(lines.filter(item => item.vatRate === rate).reduce((total, item) => total + item.taxableAmount, 0)), vatAmount: kurus(lines.filter(item => item.vatRate === rate).reduce((total, item) => total + item.vatAmount, 0)) })),
        taxTotal: sum('vatAmount'), taxInclusiveAmount: sum('total'), payableAmount: sum('total'), amountInWords: `YALNIZ: ${sum('total').toLocaleString('tr-TR', { minimumFractionDigits: 2 })} TÜRK LİRASI` },
    }
  })
}
const isReviewListed = (row, filter) => row.tab !== 'HIDDEN' && Boolean(row.reviewReason) && (filter === 'REVIEW_MARKED' ? Boolean(row.reviewMark) : filter?.startsWith('REVIEW:') ? !row.reviewMark && row.reviewReason === filter.slice(7) : !row.reviewMark)
const tabCounts = {
  uninvoicedCount: invoiceRows.filter(row => row.tab === 'UNINVOICED').length,
  invoicedCount: invoiceRows.filter(row => row.tab === 'INVOICED').length,
  dueSoonCount: invoiceRows.filter(row => row.isDueSoon && row.tab !== 'HIDDEN').length,
  reviewCount: invoiceRows.filter(isReview).length,
  cancelledCount: invoiceRows.filter(row => row.tab === 'CANCELLED').length,
  returnsCount: invoiceRows.filter(row => row.tab === 'RETURNS').length,
  hiddenCount: 0,
  totalPackageCount: invoiceRows.length,
}

function invoiceWorkspacePage({ url }) {
  const tab = url.searchParams.get('tab') ?? 'UNINVOICED'
  const pageSize = Number(url.searchParams.get('pageSize') ?? 20)
  const platforms = url.searchParams.get('platformCodes')?.split(',') ?? null
  const search = url.searchParams.get('search')?.toLocaleLowerCase('tr-TR') ?? ''
  const statusFilter = url.searchParams.get('invoiceStatus')
  const items = invoiceRows
    .filter(row => tab === 'ALL' ? row.tab !== 'CANCELLED' : tab === 'UNINVOICED' ? row.tab === 'UNINVOICED' :tab === 'DUE_SOON' ? row.isDueSoon && row.tab !== 'HIDDEN' : tab === 'REVIEW' ? isReviewListed(row, statusFilter) : row.tab === tab)
    .filter(row => !platforms || platforms.includes(row.platformCode))
    .filter(row => !search || `${row.orderNumber} ${row.customerName} ${row.invoiceNumber ?? ''} ${row.cargoTrackingNumber ?? ''}`.toLocaleLowerCase('tr-TR').includes(search))
    .map(({ tab: _tab, ...row }) => row)
  return {
    items: items.slice(0, pageSize),
    totalCount: items.length,
    pageNumber: 1,
    pageSize,
    totalPages: Math.max(1, Math.ceil(items.length / pageSize)),
    ...tabCounts,
    hasPendingMarketplaceInvoices: true,
    shipmentStatuses: ['CREATED', 'READY_TO_SHIP', 'SHIPPED', 'DELIVERED', 'CANCELLED', 'RETURNED'],
    cargoProviders: ['Kargoist', 'MNG Kargo', 'Sendeo', 'UPS Kargo'],
    invoiceStatuses: tab === 'CANCELLED' ? ['IPTAL_EDILDI'] : tab === 'REVIEW' ?[...new Set(invoiceRows.filter(isReview).map(row => `REVIEW:${row.reviewReason}`)), 'REVIEW_MARKED'] : ['FATURA_BEKLIYOR', 'FATURA_ISLENIYOR', 'FATURA_BELIRSIZ', 'FATURA_PLATFORMA_AKTARILMADI', 'FATURA_REDDEDILDI', 'FATURA_KESILDI', 'FATURA_YUKLENDI', 'FATURA_IPTAL'],
  }
}

const invoiceStatusByWorkspace = { FATURA_BEKLIYOR: 'DRAFT', FATURA_ISLENIYOR: 'SUBMITTED', FATURA_BELIRSIZ: 'UNKNOWN_RESULT', FATURA_PLATFORMA_AKTARILMADI: 'MARKETPLACE_FAILED', FATURA_REDDEDILDI: 'REJECTED', FATURA_KESILDI: 'COMPLETED', FATURA_KONTROLDE: 'COMPLETED', FATURA_YUKLENDI: 'COMPLETED' }

// "Eski Faturayı Kullan" (OldInvoiceComparisonView): the old invoice found at E-Faturam beside the new draft. Its number was lost with
// the answer that carried it (the window asks for it); the buyer moved and the total changed since. Texts as the server writes them.
const trMoney = value => `${value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })} TL`
function oldInvoiceComparison({ match }) {
  const row = invoiceRows.find(item => item.orderId === match[1]) ?? invoiceRows[0]
  return {
    oldInvoiceId: `inv-old-${row.orderId}`, newInvoiceId: row.invoiceId ?? `inv-new-${row.orderId}`, oldInvoiceNumber: null, oldIssuedAt: '2026-10-19T08:40:00Z', issueDateCertain: true,
    oldReceiver: row.customerName, oldTotal: trMoney(row.amount + 50), deliveryHold: null,
    differences: [
      { label: 'Adres', old: 'Örnek Mah. Deneme Sk. No:1 D:2, Kadıköy, İstanbul, 34700, TR', new: 'Örnek Mah. Deneme Cad. No:12 D:5, Nilüfer, Bursa, 16110, TR' },
      { label: 'E-posta', old: null, new: 'alici@example.com' },
      { label: 'Fatura Tutarı', old: trMoney(row.amount + 50), new: trMoney(row.amount) },
    ],
  }
}

// The invoice record behind a workspace row (GET /invoices/:id): the Shopify status window and the detail page read it.
function invoiceDetail({ match }) {
  const id = match[1]
  const row = invoiceRows.find(item => item.invoiceId === id) ?? invoiceRows[3]
  const lines = (row.lines ?? []).map((item, index) => {
    const lineTotal = Math.round(item.quantity * item.unitPrice * 100) / 100
    const taxExclusive = Math.round((lineTotal / 1.2) * 100) / 100
    return { id: `${id}-line-${index + 1}`, lineSequence: index + 1, description: item.description, sku: item.sku, unit: 'ADET', quantity: item.quantity, unitPrice: item.unitPrice, discountAmount: 0, vatRate: item.vatRate, vatAmount: Math.round((lineTotal - taxExclusive) * 100) / 100, lineTotal }
  })
  const taxExclusiveTotal = Math.round((row.amount / 1.2) * 100) / 100
  const status = invoiceStatusByWorkspace[row.invoiceStatus] ?? 'DRAFT'
  const issued = status !== 'DRAFT'
  return {
    id,
    orderNumber: row.orderNumber,
    invoiceType: 'EARSIVFATURA',
    status,
    currency: 'TRY',
    payableTotal: row.amount,
    invoiceNumber: row.invoiceNumber,
    dueAt: row.invoiceDueAt,
    createdAt: '2026-10-18T10:05:00Z',
    version: 3,
    orderId: row.orderId,
    packageId: row.packageId,
    providerConnectionId: row.platformCode === 'SHOPIFY' ? 'c-sh' : 'c-ef',
    sequencePurpose: 'SALE',
    ettnUuid: issued ? '3f6c2a1e-8b4d-4c9a-9e21-5d7b0a4c1f08' : null,
    taxExclusiveTotal,
    discountTotal: 0,
    taxTotal: Math.round((row.amount - taxExclusiveTotal) * 100) / 100,
    note: '',
    issuedAt: issued ? '2026-10-18T10:07:00Z' : null,
    lastErrorCode: row.invoiceErrorCode,
    lines,
    documents: row.invoiceDocumentAvailable ? [{ id: `${id}-doc-1`, documentType: 'PDF', sha256: '9b2f61d8c0a4e7f35a1c88d2e4b07f6a3d915c2e8f4b7a06c1d3e5f7a9b2c4d6', createdAt: '2026-10-18T10:08:00Z' }] : [],
    attempts: issued ? [{ attemptNumber: 1, outcome: 'SUCCESS', errorCode: null, startedAt: '2026-10-18T10:06:00Z', completedAt: '2026-10-18T10:07:00Z' }] : [],
    deliveries: row.deliveryStatus ? [{ id: `${id}-delivery-1`, deliveryType: 'LINK', status: row.deliveryStatus, externalReference: row.invoiceDeliveryReference, errorCode: row.invoiceErrorCode, createdAt: '2026-10-18T10:09:00Z' }] : [],
    allowedActions: status === 'DRAFT' ? ['VALIDATE'] : ['RECONCILE'],
    requiresSensitiveConfirmation: false,
  }
}

// ── Ürün Soruları ───────────────────────────────────────────────────────────────────────────────────────────────────

const stores = {
  TRENDYOL: { connectionId: 'c-ty', storeName: 'Ravencia Moda Trendyol' },
  HEPSIBURADA: { connectionId: 'c-hb', storeName: 'Ravencia Moda Hepsiburada' },
  N11: { connectionId: 'c-n11', storeName: 'Ravencia Moda n11' },
  PAZARAMA: { connectionId: 'c-pz', storeName: 'Ravencia Moda Pazarama' },
}

function question(item) {
  return {
    id: `q-${item.key}`,
    ...stores[item.platformCode],
    platformCode: item.platformCode,
    externalQuestionId: item.externalQuestionId,
    kind: item.kind ?? 'PRODUCT',
    status: item.status,
    questionText: item.questionText,
    productName: item.productName ?? null,
    productImageUrl: item.productImageUrl ?? productImage,
    productSku: item.productSku ?? null,
    productBarcode: item.productBarcode ?? null,
    productModelCode: item.productModelCode ?? null,
    productUrl: null,
    customerName: item.customerName ?? null,
    externalOrderNumber: item.externalOrderNumber ?? null,
    conversations: item.conversations ?? [],
    createdAt: item.createdAt,
    expiresAt: item.expiresAt ?? null,
    lastRemoteModifiedAt: item.lastRemoteModifiedAt ?? item.createdAt,
    lastSyncedAt: '2026-10-20T06:25:00Z',
    version: item.version ?? 1,
  }
}

const seller = (text, createdAt, rejectionReason = null) => ({ author: 'SELLER', text, createdAt, rejectionReason })
const customer = (author, text, createdAt) => ({ author, text, createdAt })

const questions = [
  question({ key: 'ty-88130001', platformCode: 'TRENDYOL', externalQuestionId: '88130001', status: 'WAITING_FOR_ANSWER', customerName: 'Gülsüm A.', productName: 'Kadın Yeşil Büyük Beden Çizgi Desenli Hakim Yaka Tesettür Tunik Gömlek', productSku: 'RV-TNK-501', productBarcode: '8690000000501', questionText: 'Merhaba, tuniği 3. görseldeki gibi dar paça pantolonla giymeyi düşünüyorum. Kumaşı terletir mi, ütü gerektirir mi, yıkamada boyası solar mı ve boyu kalçayı tam kapatır mı? Ayrıca https://www.example.com/beden-tablosu/kadin/buyuk-beden/tunik/yesil-cizgili adresindeki ölçüler güncel mi?', createdAt: '2026-10-20T06:05:00Z', expiresAt: '2026-10-22T06:05:00Z' }),
  question({ key: 'ty-88120451', platformCode: 'TRENDYOL', externalQuestionId: '88120451', status: 'WAITING_FOR_ANSWER', customerName: 'Gamze T.', productName: 'Yün Karışımlı Kazak · Lacivert', productSku: 'RV-KZK-001', productBarcode: '8690000000017', productModelCode: 'KZK-001', questionText: 'Merhaba, 1.68 boyunda ve 60 kilogramım. S beden bana bol gelir mi, kalıbı dar mı?', createdAt: '2026-10-20T05:48:00Z', expiresAt: '2026-10-22T05:48:00Z' }),
  question({ key: 'hb-5502917', platformCode: 'HEPSIBURADA', externalQuestionId: '5502917', status: 'WAITING_FOR_ANSWER', customerName: 'Murat K.', productName: 'Oxford Gömlek · Mavi', productSku: 'RV-GML-402', productBarcode: '8690000000086', questionText: 'Gömleğin kumaşı %100 pamuk mu? Ütü gerektiriyor mu?', createdAt: '2026-10-20T04:10:00Z', expiresAt: '2026-10-20T15:10:00Z' }),
  question({ key: 'n11-77310482', platformCode: 'N11', externalQuestionId: '77310482', status: 'WAITING_FOR_ANSWER', customerName: 'Sena A.', productName: 'Kaşe Mont · Camel', productSku: 'RV-MNT-330', productBarcode: '8690000000048', questionText: 'Bu montun astarı var mı? Kış için yeterince sıcak tutar mı?', createdAt: '2026-10-19T17:32:00Z', expiresAt: '2026-10-21T17:32:00Z' }),
  question({ key: 'pzr-PQ90314', platformCode: 'PAZARAMA', externalQuestionId: 'PQ90314', status: 'WAITING_FOR_ANSWER', customerName: 'Kerem B.', productName: 'Chino Pantolon · Bej', productSku: 'RV-PNT-115', productBarcode: '8690000000079', questionText: 'Paça boyu kaç santim? Kısaltma hizmetiniz var mı?', createdAt: '2026-10-19T12:05:00Z', expiresAt: '2026-10-22T12:05:00Z' }),
  question({ key: 'ty-88117302', platformCode: 'TRENDYOL', externalQuestionId: '88117302', status: 'WAITING_FOR_ANSWER', customerName: 'Büşra Y.', productName: 'Keten Elbise · Haki', productSku: 'RV-ELB-077', productBarcode: '8690000000055', productModelCode: 'ELB-077', questionText: 'Elbisenin boyu diz altında mı kalıyor? 38 beden için boy ölçüsünü paylaşabilir misiniz?', createdAt: '2026-10-19T08:20:00Z', expiresAt: '2026-10-21T08:20:00Z' }),
  question({ key: 'hb-5502844', platformCode: 'HEPSIBURADA', externalQuestionId: '5502844', status: 'WAITING_FOR_ANSWER', customerName: 'Yusuf D.', productName: 'Deri Ceket · Siyah', productSku: 'RV-CKT-220', productBarcode: '8690000000130', questionText: 'Gerçek deri mi yoksa suni deri mi? Sertifikası var mı?', conversations: [customer('Yusuf D.', 'Ayrıca 42 beden tekrar stoğa girecek mi?', '2026-10-18T16:02:00Z')], createdAt: '2026-10-18T15:55:00Z', expiresAt: '2026-10-20T03:55:00Z' }),
  question({ key: 'n11-77309915', platformCode: 'N11', externalQuestionId: '77309915', status: 'ANSWER_SUBMITTED', customerName: 'Ceren Ö.', productName: 'Şişme Yelek · Antrasit', productSku: 'RV-YLK-020', productBarcode: '8690000000109', questionText: 'Yıkamada çekme yapar mı? Makinede yıkanabilir mi?', conversations: [seller('Merhaba, 30 derecede hassas programda yıkanabilir; çekme yapmaz.', '2026-10-20T06:15:00Z')], createdAt: '2026-10-18T09:40:00Z', lastRemoteModifiedAt: '2026-10-20T06:15:00Z' }),
  question({ key: 'ty-88101177', platformCode: 'TRENDYOL', externalQuestionId: '88101177', status: 'ANSWERED', customerName: 'Pınar S.', productName: 'Basic Tişört · Beyaz', productSku: 'RV-TSH-210', productBarcode: '8690000000031', questionText: 'Tişört içini gösterir mi?', conversations: [seller('Merhaba, 180 gr/m² penye kumaştır; içini göstermez. İyi alışverişler dileriz.', '2026-10-17T10:14:00Z')], createdAt: '2026-10-17T09:02:00Z', lastRemoteModifiedAt: '2026-10-17T10:14:00Z' }),
  question({ key: 'pzr-PQ90288', platformCode: 'PAZARAMA', externalQuestionId: 'PQ90288', status: 'WAITING_FOR_APPROVE', customerName: 'İlker N.', productName: 'Kapüşonlu Sweatshirt · Bordo', productSku: 'RV-SWT-090', productBarcode: '8690000000123', questionText: 'Kapüşonun içi şardonlu mu?', conversations: [seller('Merhaba, kapüşon dahil iç yüzey şardonludur.', '2026-10-18T13:30:00Z')], createdAt: '2026-10-18T11:15:00Z', lastRemoteModifiedAt: '2026-10-18T13:30:00Z' }),
  question({ key: 'n11-77301230', platformCode: 'N11', externalQuestionId: '77301230', status: 'EXPIRED', customerName: 'Tolga E.', productName: 'Triko Bere · Siyah', productSku: 'RV-BRT-019', productBarcode: '8690000000093', questionText: 'Bere çift katlı mı?', createdAt: '2026-10-12T20:45:00Z', lastRemoteModifiedAt: '2026-10-15T20:45:00Z' }),
  question({ key: 'ty-88095510', platformCode: 'TRENDYOL', externalQuestionId: '88095510', status: 'REJECTED', customerName: 'Nazlı G.', productName: 'Pileli Etek · Siyah', productSku: 'RV-ETK-061', productBarcode: '8690000000154', questionText: 'Bu etek astarlı mı?', conversations: [seller('Astarlıdır, detaylar için bizi Instagram’dan takip edin.', '2026-10-16T08:10:00Z', 'Cevapta platform dışı yönlendirme bulunuyor.')], createdAt: '2026-10-16T07:30:00Z', lastRemoteModifiedAt: '2026-10-16T09:00:00Z' }),
  question({ key: 'hb-o-5503102', kind: 'ORDER', platformCode: 'HEPSIBURADA', externalQuestionId: '5503102', status: 'WAITING_FOR_ANSWER', customerName: 'Mehmet Demir', externalOrderNumber: '4570000002', questionText: 'Siparişim kargoya verildi görünüyor ama takip numarası çalışmıyor. Ne zaman teslim edilir?', createdAt: '2026-10-19T20:12:00Z', expiresAt: '2026-10-20T20:12:00Z' }),
  question({ key: 'pzr-o-PQ90320', kind: 'ORDER', platformCode: 'PAZARAMA', externalQuestionId: 'PQ90320', status: 'ANSWERED', customerName: 'Burak Yıldız', externalOrderNumber: 'PZ202610140931', productName: 'Chino Pantolon · Bej', productSku: 'RV-PNT-115', questionText: 'Faturamı e-posta ile gönderebilir misiniz?', conversations: [seller('Merhaba, faturanız sipariş detayınıza yüklendi; e-posta adresinize de gönderildi.', '2026-10-19T11:02:00Z')], createdAt: '2026-10-19T09:44:00Z', lastRemoteModifiedAt: '2026-10-19T11:02:00Z' }),
  question({ key: 'hb-o-5502770', kind: 'ORDER', platformCode: 'HEPSIBURADA', externalQuestionId: '5502770', status: 'ANSWERED', customerName: 'Gizem Er', externalOrderNumber: '4560000001', questionText: 'Ürünü değiştirmek istiyorum, nasıl iade kodu alabilirim?', conversations: [seller('Merhaba, Hepsiburada uygulamasında Siparişlerim > İade Talebi adımından kod oluşturabilirsiniz.', '2026-10-15T12:20:00Z')], createdAt: '2026-10-15T10:05:00Z', lastRemoteModifiedAt: '2026-10-15T12:20:00Z' }),
]

const questionStatusGroups = {
  WAITING: ['WAITING_FOR_ANSWER'],
  ANSWERED: ['ANSWERED'],
  EXPIRED: ['EXPIRED', 'UNANSWERED', 'AUTOCLOSED'],
  OTHER: ['ANSWER_SUBMITTED', 'WAITING_FOR_APPROVE', 'REJECTED', 'REPORTED'],
}

function questionPage({ url }) {
  const params = url.searchParams
  const kind = params.get('kind') ?? 'PRODUCT'
  const status = params.get('status') ?? 'WAITING'
  const platform = params.get('platform')
  const connectionId = params.get('connectionId')
  const search = params.get('search')?.toLocaleLowerCase('tr-TR') ?? ''
  const limit = Number(params.get('limit') ?? 50)
  const page = Number(params.get('page') ?? 1)
  const sort = params.get('sort') ?? 'NEWEST'
  const matching = questions
    .filter(item => kind === 'ALL' || item.kind === kind)
    .filter(item => status === 'ALL' || questionStatusGroups[status]?.includes(item.status))
    .filter(item => !platform || item.platformCode === platform)
    .filter(item => !connectionId || item.connectionId === connectionId)
    .filter(item => !search || `${item.questionText} ${item.productName ?? ''} ${item.productSku ?? ''} ${item.externalOrderNumber ?? ''}`.toLocaleLowerCase('tr-TR').includes(search))
    .sort((left, right) => sort === 'OLDEST' ? left.createdAt.localeCompare(right.createdAt) : sort === 'UPDATED' ? right.lastRemoteModifiedAt.localeCompare(left.lastRemoteModifiedAt) : right.createdAt.localeCompare(left.createdAt))
  return { items: matching.slice((page - 1) * limit, page * limit), page, limit, totalCount: matching.length }
}

const questionSyncStates = [
  { connectionId: 'c-ty', platformCode: 'TRENDYOL', storeName: 'Ravencia Moda Trendyol', historyImported: true, historyStartedAt: '2026-09-01T07:00:00Z', progressStatus: 'COMPLETED', importedCount: 1284, productQuestionCount: 1284, orderQuestionCount: 0, lastRunStartedAt: '2026-10-20T06:20:00Z', lastSuccessAt: '2026-10-20T06:21:00Z', lastError: null },
  { connectionId: 'c-hb', platformCode: 'HEPSIBURADA', storeName: 'Ravencia Moda Hepsiburada', historyImported: true, historyStartedAt: '2026-09-01T07:00:00Z', progressStatus: 'COMPLETED', importedCount: 642, productQuestionCount: 518, orderQuestionCount: 124, lastRunStartedAt: '2026-10-20T06:18:00Z', lastSuccessAt: '2026-10-20T06:19:00Z', lastError: null },
  { connectionId: 'c-n11', platformCode: 'N11', storeName: 'Ravencia Moda n11', historyImported: false, historyStartedAt: '2026-10-18T08:00:00Z', progressStatus: 'INITIAL', importedCount: 213, productQuestionCount: 213, orderQuestionCount: 0, lastRunStartedAt: '2026-10-20T06:10:00Z', lastSuccessAt: '2026-10-20T06:12:00Z', lastError: null },
  { connectionId: 'c-pz', platformCode: 'PAZARAMA', storeName: 'Ravencia Moda Pazarama', historyImported: false, historyStartedAt: '2026-10-15T09:00:00Z', progressStatus: 'FAILED', importedCount: 57, productQuestionCount: 49, orderQuestionCount: 8, lastRunStartedAt: '2026-10-20T06:00:00Z', lastSuccessAt: null, lastError: 'Pazarama yetkilendirmesi reddedildi (401).' },
]

const questionTemplates = [
  { id: 'tpl-beden', title: 'Beden tablosu', text: 'Merhaba, ürün sayfasındaki beden tablosunu inceleyebilirsiniz. Kalıplarımız standart ölçülerdedir; arada kalırsanız bir büyük bedeni öneririz.', version: 2, updatedAt: '2026-10-02T09:15:00Z' },
  { id: 'tpl-kargo', title: 'Kargo süresi', text: 'Merhaba, siparişleriniz 1–2 iş günü içinde kargoya teslim edilir. Takip numarası kargolandığında iletilir.', version: 1, updatedAt: '2026-09-21T13:40:00Z' },
  { id: 'tpl-iade', title: 'İade koşulları', text: 'Merhaba, ürünü teslim aldıktan sonra 14 gün içinde etiketi sökülmemiş şekilde iade edebilirsiniz.', version: 3, updatedAt: '2026-10-11T07:05:00Z' },
  { id: 'tpl-yikama', title: 'Yıkama talimatı', text: 'Merhaba, 30 derecede tersten yıkamanızı ve kurutma makinesi kullanmamanızı öneririz.', version: 1, updatedAt: '2026-08-30T10:00:00Z' },
]

// ── Sistem Ayarları ─────────────────────────────────────────────────────────────────────────────────────────────────

const darkPalette = { bg: '#101014', sidebar: '#17171c', surface: '#17171c', surfaceRaised: '#1d1d23', surfaceSoft: '#22222a', border: '#2a2a32', borderStrong: '#383842', ink: '#ececf0', muted: '#a3a3b0', subtle: '#8a8a99', primary: '#8b5cf6', primaryHover: '#7c3aed', primarySoft: '#272139', accent: '#46b98f', accentSoft: '#1e2e2c', warning: '#e2aa4b', warningSoft: '#332c23', danger: '#e4636f', dangerSoft: '#342228', info: '#83b4ff' }
const lightPalette = { bg: '#e1e4eb', sidebar: '#eaedf2', surface: '#eaedf2', surfaceRaised: '#f0f2f6', surfaceSoft: '#dfe3ea', border: '#c9d0dc', borderStrong: '#a4aec0', ink: '#2f3a4f', muted: '#525e77', subtle: '#59657d', primary: '#5b44d2', primaryHover: '#4b36bb', primarySoft: '#e0dcf6', accent: '#0f7864', accentSoft: '#d3e8df', warning: '#8a560d', warningSoft: '#efe1c0', danger: '#a2344f', dangerSoft: '#efd5dc', info: '#2f5aa8' }
const grafitPalette = { bg: '#101014', sidebar: '#18181f', surface: '#18181f', surfaceRaised: '#202028', surfaceSoft: '#272730', border: '#303039', borderStrong: '#41414d', ink: '#f4f4f7', muted: '#aaaab9', subtle: '#8d8d9d', primary: '#8b5cf6', primaryHover: '#7c3aed', primarySoft: '#302443', accent: '#4adea0', accentSoft: '#1c332c', warning: '#f6c16b', warningSoft: '#382f22', danger: '#fb858b', dangerSoft: '#3c252b', info: '#83b4ff' }
const midnightPalette = { bg: '#0d1117', sidebar: '#131a24', surface: '#131a24', surfaceRaised: '#1a2330', surfaceSoft: '#202b3a', border: '#283447', borderStrong: '#36445a', ink: '#e6edf6', muted: '#9aa8bc', subtle: '#8592a6', primary: '#4f8cff', primaryHover: '#3b78eb', primarySoft: '#1b2a45', accent: '#3fbf9a', accentSoft: '#173029', warning: '#e0a845', warningSoft: '#33291a', danger: '#e5636e', dangerSoft: '#352027', info: '#7cb6ff' }

// Same colours as the panel's defaults (so every other screen looks as it would unsaved) plus one saved theme.
// Exported (with the label settings below) so an earlier fixture that answers the same path can reuse it.
export const appearanceSettings = {
  settings: {
    fontFamily: 'inter',
    fontSize: 'md',
    themeMode: 'dark',
    colors: { dark: darkPalette, light: lightPalette },
    colorThemes: [
      { id: 'default-dark', name: 'Ravencia — Sade', palette: darkPalette, builtIn: true },
      { id: 'ravencia-grafit', name: 'Ravencia — Grafit', palette: grafitPalette, builtIn: true },
      { id: 'custom-gece-mavisi', name: 'Gece Mavisi', palette: midnightPalette, builtIn: false },
    ],
  },
  version: 4,
}

const block = (id, kind, title, fields, align, position, extra = {}) => ({ id, kind, title, fields, align, text: '', fontSize: 14, rotation: 0, position, ...extra })

// Saved label layout: six blocks on A4 (one a custom store note), a rotated side note on the sticker.
export const shippingLabelSettings = {
  settings: {
    senderName: 'Ravencia Tekstil Ltd. Şti.',
    senderAddress: 'Atatürk Mah. 403. Cad. No:24/2 Ataşehir / İstanbul',
    defaultFormat: 'a4',
    showA4Button: true,
    showStickerButton: true,
    a4LabelsPerPage: 2,
    stickerWidthMm: 100,
    stickerHeightMm: 150,
    showCustomerPhone: true,
    sectionGapMm: 3,
    layout: {
      a4: [
        block('trackingBarcode', 'trackingBarcode', 'Takip barkodu', ['trackingNumber'], 'center', { x: 8, y: 4, width: 84, height: 17 }),
        block('address', 'address', 'Teslimat adresi', ['customerName', 'address'], 'left', { x: 8, y: 24, width: 54, height: 24 }, { fontSize: 16 }),
        block('orderInfo', 'orderInfo', 'Paket / sipariş bilgileri', ['packageNumber', 'orderNumber', 'customerEmail'], 'left', { x: 64, y: 24, width: 28, height: 24 }, { fontSize: 12 }),
        block('packageBarcode', 'packageBarcode', 'Paket barkodu', ['packageNumber'], 'center', { x: 8, y: 52, width: 84, height: 14 }),
        block('sender', 'sender', 'Gönderici ve kargo bilgileri', ['cargoProvider', 'senderName', 'senderAddress'], 'left', { x: 8, y: 70, width: 84, height: 13 }, { fontSize: 12 }),
        block('custom-store-note', 'custom', 'Mağaza notu', [], 'center', { x: 8, y: 86, width: 84, height: 9 }, { text: 'Bizi tercih ettiğiniz için teşekkürler! İade için: example.invalid/iade', fontSize: 11 }),
      ],
      sticker: [
        block('trackingBarcode', 'trackingBarcode', 'Takip barkodu', ['trackingNumber'], 'center', { x: 6, y: 4, width: 88, height: 20 }),
        block('address', 'address', 'Teslimat adresi', ['customerName', 'address'], 'left', { x: 6, y: 27, width: 70, height: 30 }, { fontSize: 15 }),
        block('custom-fragile', 'custom', 'Dikkat', [], 'center', { x: 72, y: 34, width: 30, height: 12 }, { text: 'KIRILACAK EŞYA', fontSize: 12, rotation: 90 }),
        block('orderInfo', 'orderInfo', 'Paket / sipariş bilgileri', ['packageNumber', 'orderNumber'], 'left', { x: 6, y: 60, width: 88, height: 14 }, { fontSize: 12 }),
        block('sender', 'sender', 'Gönderici ve kargo bilgileri', ['cargoProvider', 'senderName'], 'left', { x: 6, y: 78, width: 88, height: 16 }, { fontSize: 11 }),
      ],
    },
  },
  version: 7,
}

const securitySessions = [
  { id: 'ses-01', state: 'ACTIVE', current: true, issuedAt: '2026-10-20T05:58:00Z', lastSeenAt: '2026-10-20T06:29:00Z', expiresAt: '2026-10-20T14:29:00Z' },
  { id: 'ses-02', state: 'ACTIVE', current: false, issuedAt: '2026-10-19T14:12:00Z', lastSeenAt: '2026-10-20T05:41:00Z', expiresAt: '2026-10-20T13:41:00Z' },
  { id: 'ses-03', state: 'ACTIVE', current: false, issuedAt: '2026-10-18T07:30:00Z', lastSeenAt: '2026-10-19T18:05:00Z', expiresAt: '2026-10-20T10:05:00Z' },
  { id: 'ses-04', state: 'REVOKED', current: false, issuedAt: '2026-10-16T08:02:00Z', lastSeenAt: '2026-10-16T17:44:00Z', expiresAt: '2026-10-17T01:44:00Z' },
  { id: 'ses-05', state: 'REVOKED', current: false, issuedAt: '2026-10-15T09:20:00Z', lastSeenAt: '2026-10-15T12:03:00Z', expiresAt: '2026-10-15T20:03:00Z' },
]


// ---------------------------------------------------------------------------------------- settings (the tabs after Güvenlik)

const alertEmail = { senderAddress: 'uyari@ravencia.example', recipients: ['ayse@example.invalid', 'depo@example.invalid'], appPasswordSaved: true, updatedAt: '2026-10-12T09:30:00Z', version: 3 }
const tenantUsers = {
  currentUserId: 'u1', currentRole: 'OWNER',
  items: [
    { id: 'u1', displayName: 'Ayşe Yılmaz', email: 'ayse@example.invalid', role: 'OWNER', active: true, lockedOut: false, mfaEnabled: true, passwordChangePending: false, lastLoginAt: '2026-10-20T05:58:00Z', createdAt: '2026-01-05T08:00:00Z', openSessions: 3, self: true },
    { id: 'u2', displayName: 'Mehmet Kara', email: 'depo@example.invalid', role: 'OPERATIONS', active: true, lockedOut: false, mfaEnabled: false, passwordChangePending: false, lastLoginAt: '2026-10-19T14:10:00Z', createdAt: '2026-03-14T10:20:00Z', openSessions: 1, self: false },
    { id: 'u3', displayName: 'Zeynep Aksoy', email: 'muhasebe@example.invalid', role: 'ADMIN', active: false, lockedOut: false, mfaEnabled: true, passwordChangePending: false, lastLoginAt: '2026-09-02T09:00:00Z', createdAt: '2026-04-01T11:00:00Z', openSessions: 0, self: false },
  ],
  invitations: [{ id: 'inv-u1', displayName: 'Burak Şen', email: 'burak@ravencia.example', role: 'OPERATIONS', invitedAt: '2026-10-18T10:00:00Z', expiresAt: '2026-10-25T10:00:00Z', expired: false, code: 'K7MP-3XQA' }],
}
const resetGroup = (key, label, description, section, count, requires = []) => ({ key, label, description, section, requires, count })
const factoryReset = {
  groups: [
    resetGroup('orders', 'Siparişler', 'Siparişler, paketler ve sipariş satırları.', 'Satış ve Faturalar', 1240),
    resetGroup('invoices', 'Faturalar', 'Fatura kayıtları ve belgeleri.', 'Satış ve Faturalar', 986, ['orders']),
    resetGroup('products', 'Ürünler', 'Ürünler, varyantlar ve görseller.', 'Katalog', 212),
    resetGroup('categories', 'Kategoriler', 'Panel kategorileri ve markalar.', 'Katalog', 41),
    resetGroup('offers', 'Pazaryeri Teklifleri', 'Pazaryeri bağlantıları ve fiyat kayıtları.', 'Pazaryeri Kayıtları', 1460),
    resetGroup('jobs', 'İşler ve Loglar', 'Arka plan işleri, loglar ve bildirimler.', 'Sistem Kayıtları', 18420),
  ],
  total: 22359, steps: ['Veriler yedeklenir', 'Seçilen kayıtlar silinir', 'Sayımlar yenilenir'], kept: ['Kullanıcılar ve oturumlar', 'Pazaryeri anahtarları', 'Sistem ayarları'],
  confirmationWord: 'TAMAMEN SIFIRLA', partialConfirmationWord: 'SIFIRLA', job: null,
}
const offsiteBackup = {
  enabled: true, ageRecipient: null, folderMode: 'NAME', folderValue: 'Ravencia Yedek', keepDays: 14, keepMonths: 6, clientId: null, clientSecretSaved: false, redirectUri: 'https://panel.ravencia.example/settings/google-drive-callback',
  scopes: 'https://www.googleapis.com/auth/drive.file', connected: false, account: null, connectedAt: null, authorizationInvalid: false, authorizationError: null, folderId: null, lastAttemptAt: null, lastSuccessAt: null,
  lastSet: null, lastSize: null, lastError: null, lastErrorAt: null, consecutiveFailures: 0, requestedAt: null, runningSince: null, nextRunAt: null, remoteCopies: null, updatedAt: null, version: 1,
}
const aiSettings = {
  apiKeySaved: true, defaultModel: 'claude-sonnet-4-5', updatedAt: '2026-10-10T12:00:00Z', version: 2,
  skills: [
    { key: 'product-copy', title: 'Ürün Açıklaması', description: 'Ürün başlığı ve açıklamasını pazaryeri kurallarına göre yazar.', bundleHash: 'a1b2c3', uploaded: { skillId: 'skill_01', version: '1', uploadedAt: '2026-10-10T12:00:00Z', bundleHash: 'a1b2c3', source: 'PANEL', fileName: null, name: 'Ürün Açıklaması' }, upToDate: true },
    { key: 'size-chart', title: 'Beden Tablosu', description: 'Ürün ölçülerinden beden tablosu görseli hazırlar.', bundleHash: 'd4e5f6', uploaded: null, upToDate: false },
  ],
}
const aiUsage = { items: [{ id: 'ai-1', createdAt: '2026-10-19T10:12:00Z', feature: 'product-copy', featureLabel: 'Ürün Açıklaması', userName: 'Ayşe Yılmaz', subjectLabel: 'Kadın Kemerli Trençkot', model: 'claude-sonnet-4-5', inputTokens: 1420, outputTokens: 380, costUsd: 0.0099, status: 'OK', error: null, durationMs: 4200 }] }

export const backOffice = [
  // Faturalar
  ['^/invoice-workspace/page$', invoiceWorkspacePage],
  ['^/invoices/([^/]+)$', invoiceDetail],
  ['^/invoice-workspace/orders/([^/]+)/old-invoice$', oldInvoiceComparison],
  ['POST /invoice-workspace/preview', invoicePreview],
  ['PUT /invoice-workspace/manual-status', ({ body }) => ({ updatedCount: JSON.parse(body ?? '{}').packageIds?.length ?? 1 })],
  // Ürün Soruları
  ['GET /questions', questionPage],
  ['GET /questions/sync-state', questionSyncStates],
  ['POST /questions/sync', { jobs: ['job-question-sync-01', 'job-question-sync-02'], queuedConnections: 4 }],
  ['GET /question-templates', questionTemplates],
  ['^/questions/([^/]+)/customer-history$', ({ match }) => match[1] === 'q-ty-88130001' ? [question({ key: 'ty-88090002', platformCode: 'TRENDYOL', externalQuestionId: '88090002', status: 'ANSWERED', customerName: 'Gülsüm A.', productName: 'Kadın Yeşil Büyük Beden Çizgi Desenli Hakim Yaka Tesettür Tunik Gömlek', questionText: 'Merhaba, bu modelin beden tablosu var mı?', conversations: [seller('Merhaba 3. görselde beden tablosu mevcuttur efendim', '2026-10-14T14:19:00Z')], createdAt: '2026-10-14T14:05:00Z' })] : []],
  ['^/questions/(q-[^/]+)$', ({ match }) => questions.find(item => item.id === match[1]) ?? questions[0]],
  // Sistem Ayarları
  ['GET /settings/appearance', appearanceSettings],
  ['GET /settings/shipping-label', shippingLabelSettings],
  // The account's label templates (one list for every device of the account).
  ['GET /settings/shipping-label-templates', { settings: { templates: [
    { id: 'template-a4', name: 'A4 Depo', savedAt: '2026-10-18T09:00:00Z', settings: shippingLabelSettings.settings },
    { id: 'template-sticker', name: 'Sticker 100x150', savedAt: '2026-10-19T09:00:00Z', settings: { ...shippingLabelSettings.settings, defaultFormat: 'sticker' } },
  ] }, version: 2 }],
  ['GET /auth/security-status', { totpState: 'ENABLED', recoveryCodesRemaining: 7, mfaRequired: false }],
  // Sahip ve Yöneticiler İçin Zorunlu (Ayarlar › Güvenlik › Authenticator): off, as on a fresh workspace.
  ['GET /settings/security-policy', { requireMfaForElevatedRoles: false, enforcedByServer: false, version: 0 }],
  ['GET /auth/sessions', securitySessions],
  ['GET /settings/package', { packageName: 'Orta', stores: { used: 3, limit: 4 }, products: { used: 5240, limit: 8000 }, users: { used: 3, limit: 3 }, storageBytes: { used: 4.2 * 1024 ** 3, limit: 10 * 1024 ** 3 } }],
  ['GET /settings/alert-email', alertEmail],
  // Telefon Bildirimleri: the owner's view with the sending key stored and the default kinds (PushSettingsView).
  ['GET /notifications/push', { configured: true, deviceCount: 1, kinds: [
    { kind: 'NEW_ORDERS', label: 'Yeni Siparişler', enabled: true },
    { kind: 'CANCELLED_ORDERS', label: 'İptal Edilen Siparişler', enabled: true },
    { kind: 'JOB_ERRORS', label: 'İşlem Hataları', enabled: true },
    { kind: 'INVOICE_ERRORS', label: 'Fatura Hataları', enabled: true },
    { kind: 'ORDER_QUARANTINE', label: 'Okunamayan Siparişler', enabled: false },
    { kind: 'PLATFORM_ALERTS', label: 'Firma ve Sunucu Uyarıları', enabled: true },
  ] }],
  ['GET /settings/users', tenantUsers],
  ['GET /settings/factory-reset', factoryReset],
  ['GET /settings/offsite-backup', offsiteBackup],
  ['GET /settings/ai/usage', aiUsage],
  ['GET /settings/ai', aiSettings],
]

export { FIXTURE_SENTINEL } from './sentinel.mjs'
