// The credential fields of Trendyol, Hepsiburada and Shopify, the same in the Yeni Bağlantı window and in Mağaza ve Kimlik. What the
// software itself is to a marketplace (its name to Trendyol, its integrator user at Hepsiburada) is shown and never typed: the server
// writes it (IntegratorIdentity).
import { useState, type InputHTMLAttributes, type ReactNode } from 'react'
import { FieldLabel } from '../../../shared/components'
import { PanelSelect } from '../../../shared/PanelSelect'
import { hepsiburadaIntegratorUsername } from './connection-credential-help'

type FieldsProps = { idPrefix: string; hasCredential?: boolean; /** The marketplace refused these keys. */ invalid?: boolean }
const savedMask = '••••••••••••'

function Field({ label, helpId, help, ...input }: { label: string; helpId: string; help: string } & InputHTMLAttributes<HTMLInputElement>) {
  return <label><FieldLabel text={label} helpId={helpId} help={help} /><input {...input} aria-describedby={helpId} /></label>
}

/** Where the seller finds or sets up what the form asks for, under its fields. */
function ConnectionSteps({ title, steps, note }: { title: string; steps: ReactNode[]; note?: ReactNode }) {
  return <div className="connection-steps">
    <strong>{title}</strong>
    <ol>{steps.map((step, index) => <li key={index}>{step}</li>)}</ol>
    {note ? <p>{note}</p> : null}
  </div>
}

export function TrendyolIdentityField({ sellerId }: { sellerId: string }) {
  const seller = sellerId.trim()
  return <Field label="User-Agent Kimliği" helpId="im-help-user-agent" readOnly value={seller ? `${seller} - Ravencia` : ''} placeholder="Mağaza kimliğiyle dolar"
    help="Mağaza kimliğinden kendiliğinden oluşur. Trendyol istekleri bu kimlikle sayar; Ravencia yazılımın adıdır." />
}

export function HepsiburadaCredentialFields({ idPrefix, hasCredential = false, invalid }: FieldsProps) {
  return <>
    <Field label="Hepsiburada Entegratör Kullanıcı Adı" helpId={`${idPrefix}-hb-user`} readOnly value={hepsiburadaIntegratorUsername}
      help="Panelin Hepsiburada’daki entegratör kullanıcısıdır, her mağazada aynıdır ve değiştirilmez." />
    <Field label="Hepsiburada Servis Anahtarı" helpId={`${idPrefix}-hb-key`} name="hepsiburadaServiceKey" aria-invalid={invalid || undefined} type="password" autoComplete="new-password" required
      placeholder={hasCredential ? savedMask : undefined}
      help="Hepsiburada bu anahtarı entegratörü eklediğinizde üretir. Şifreli saklanır, tekrar gösterilmez." />
    <ConnectionSteps title="Hepsiburada Satıcı Panelinde" steps={[
      'Hesabım › Bilgilerim › Entegrasyon › Entegratör Bilgileri ekranını açın.',
      <>Entegratör Ekle’ye basıp <b>{hepsiburadaIntegratorUsername}</b> kullanıcısını yetkilendirin.</>,
      'Mağaza ID’yi ve bu entegratör için üretilen servis anahtarını buraya yazın.'
    ]} note="Yetkinin işlemesi 2 saat kadar sürebilir. Hepsiburada o arada bilgileri kabul etmezse bir şey yapmanız gerekmez; panel kendisi yeniden dener." />
  </>
}

type ShopifyWay = 'client' | 'token'
const shopifyWays: Array<{ value: ShopifyWay; label: string }> = [
  { value: 'client', label: 'Client ID ve Client Secret' },
  { value: 'token', label: 'Uygulama Tokenı (Eski Uygulamalar)' }
]
const shopifyScopes = 'read_products, read_inventory, read_orders, read_customers, read_locations; yazma için write_products, write_inventory, '
  + 'fatura linki için write_orders, '
  + 'read/write_publications, read/write_returns ve fulfillment izinleri. Mağaza kullanıcısında fulfill_and_ship_orders yetkisi de olmalı.'

export function ShopifyCredentialFields({ idPrefix, hasCredential = false, invalid }: FieldsProps) {
  // Shopify gives no lasting token to a new app; a connection already saved here may still run on one, so its form opens on it.
  const [way, setWay] = useState<ShopifyWay>(hasCredential ? 'token' : 'client')
  const wayId = `${idPrefix}-shopify-way`
  return <>
    <label htmlFor={wayId}>Bağlantı Yolu<PanelSelect id={wayId} ariaLabel="Bağlantı Yolu" value={way} onChange={setWay} options={shopifyWays} /></label>
    {way === 'token'
      ? <Field key="token" label="Shopify Uygulama Tokenı" helpId={`${idPrefix}-shopify-token`} name="shopifyAccessToken" aria-invalid={invalid || undefined} type="password" autoComplete="off" required
        placeholder={hasCredential ? savedMask : 'shpat_…'}
        help={`Gerekli izinler: ${shopifyScopes} İzin ekledikten sonra mağazayı yeniden yetkilendirip yeni tokenı kaydedin. Şifreli saklanır, tekrar gösterilmez.`} />
      : <>
        <Field key="id" label="Shopify Client ID" helpId={`${idPrefix}-shopify-id`} name="shopifyClientId" aria-invalid={invalid || undefined} autoComplete="off" spellCheck={false} required
          help="Dev Dashboard’da uygulamanın Settings ekranında yazar. Şifreli saklanır." />
        <Field key="secret" label="Shopify Client Secret" helpId={`${idPrefix}-shopify-secret`} name="shopifyClientSecret" aria-invalid={invalid || undefined} type="password" autoComplete="off" required
          help="Client ID ile aynı ekrandadır. Şifreli saklanır, tekrar gösterilmez." />
        <ConnectionSteps title="Shopify Dev Dashboard’da" steps={[
          'Uygulamayı mağazanızla aynı Shopify organizasyonunda açın; başka organizasyondaki uygulamaya Shopify izin vermez.',
          `Şu izinleri verin: ${shopifyScopes}`,
          '60 günden eski siparişler için read_all_orders iznini ve müşteri verisi erişimini Shopify’dan ayrıca isteyin.',
          'Uygulamayı mağazaya yükleyin, Client ID ve Client Secret değerlerini buraya yazın.'
        ]} />
      </>}
  </>
}
