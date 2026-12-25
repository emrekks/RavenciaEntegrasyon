// The questions Sorunlar asks before it closes a problem or removes a link (ProblemsView). Kept apart so that their texts are
// downloaded only when one is asked.
export const resolveQuestion = (subject: string) => ({
  title: 'Çözüldü Olarak İşaretlensin mi?',
  message: `${subject}: sorun kapanır ve işleri Görüldü olarak işaretlenir. Pazaryerine bir şey gönderilmez, iş yeniden denenmez. Aynı akış yeniden hata verirse sorun yeniden açılır.`,
  confirmLabel: 'Çözüldü İşaretle'
})

export const unlinkQuestion = (subject: string) => ({
  title: 'Eşleştirme Kaldırılsın mı?',
  message: `${subject}: eşleştirme kaldırılmış olarak işaretlenir ve denetim kaydına yazılır. Bu varyanta bu pazaryerinde stok ve fiyat gönderilmez. `
    + `PttAVM ve Shopify modeli tek ürün olarak alır: modelin başka bir varyantını yayınlarsan bu varyant da yeniden gidebilir. `
    + `Pazaryerine şimdi de bir şey gönderilmez; ürün, varyant ve kod kalır. Geri Al ile hemen, sonra da Ürünler'de ürünün platform menüsündeki Bağlantıyı Geri Al ile geri bağlayabilirsin.`,
  confirmLabel: 'Eşleştirmeyi Kaldır',
  destructive: true
})
