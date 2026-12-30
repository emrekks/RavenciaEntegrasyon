import { useState, type FormEvent, type ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { ApiRequestError, hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { LoadingState } from '../../shared/components'
import { jobStatusLabel } from '../../shared/job-status-labels'
import { notPersonalField } from '../../shared/not-personal-field'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { openFirmPanel } from '../../shared/support-leave'
import { RrModal } from '../../shared/ui/rr-modal'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import type { OneTimePassword } from '../settings/sections/OneTimePasswordModal'
import { formatSettingsDate, ReauthFields, SettingsCallout, SettingsError, SettingsGlyph, SettingsIcon } from '../settings/settings-ui'
import { reauthBody } from '../settings/user-management'
import { NewTenantWindow } from './NewTenantWindow'
import { PackagePart, TenantPackageWindow } from './TenantPackage'
import { errorLabel, eventLabel, isClosed, tenantState, type TenantDetail, type TenantOwner, type TenantRow } from './platform-tenants'

type Step = { kind: 'enter' } | { kind: 'rename' } | { kind: 'close' } | { kind: 'reopen' } | { kind: 'delete' } | { kind: 'keep' } | { kind: 'password' | 'mfa'; owner: TenantOwner }

const stepCopy: Record<Step['kind'], { title: string; confirm: string; danger?: boolean; warning: ReactNode }> = {
  enter: {
    title: 'Paneline Gir', confirm: 'Paneline Gir',
    warning: <><b>Firmanın her sayfasını görürsünüz, müşterileri ve faturaları da; hiçbir şeyi değiştiremezsiniz.</b> En çok 1 saat sürer, 15 dakika işlem yapılmazsa kendiliğinden biter.
      Firmaya adınız ve yazdığınız neden bildirim olarak gider.</>
  },
  rename: {
    title: 'Adını Değiştir', confirm: 'Adı Kaydet',
    warning: 'Firma kendi panelinde, davetlerde ve uyarı e-postalarında bu adla görünür. Kısa adı değişmez. Markası yazılmamış ürünleri Shopify’a satıcı olarak bu adla gider.'
  },
  close: {
    title: 'Çalışma Alanını Kapat', confirm: 'Çalışma Alanını Kapat', danger: true,
    warning: <><b>Kimse giremez ve bütün işleri durur.</b> Stok eşitlemesi de durduğu için pazaryerinde olmayan ürün satılabilir. Kayıtları silinmez; dilediğiniz an yeniden açabilirsiniz.</>
  },
  reopen: {
    title: 'Çalışma Alanını Aktif Et', confirm: 'Aktif Et',
    warning: 'Önce mağazaların bağlantısı denenir ve siparişleri okunur; bitene kadar stok, fiyat ve ürün gönderilmez. Kapanışta bekleyen gönderimleri sahibi kendisi yeniden gönderir.'
  },
  delete: {
    title: 'Kalıcı Olarak Sil', confirm: 'Kalıcı Olarak Sil', danger: true,
    warning: <><b>Bütün kayıtları, fatura PDF’leri, ürün resimleri ve kullanıcıları silinir; panelden geri alınamaz.</b> Kapanıştan sonraki ilk yedek doğrulanınca başlar, o ana kadar vazgeçebilirsiniz.
      Pazaryerlerine verilen fatura bağlantıları ve resim adresleri açılmaz olur. Yedeklerdeki kopyaları bir yıl kadar kalır. Silmeden önce verisini indirip firmaya verin.</>
  },
  keep: {
    title: 'Silmekten Vazgeç', confirm: 'Silmekten Vazgeç',
    warning: 'Çalışma alanı kapalı kalır ve kayıtları durur; sonra yeniden açabilir ya da silebilirsiniz.'
  },
  password: {
    title: 'Sahip Parolasını Sıfırla', confirm: 'Parolayı Sıfırla', danger: true,
    warning: <><b>Bu parolayla onun yerine giriş yapılabilir.</b> Mevcut parolası geçersiz olur, bütün oturumları kapanır ve ilk girişte parolasını değiştirir. Başka bir firmada da çalışıyorsa
      oradaki girişi de bu parolayla olur. Çalışma alanının sahip ve yöneticilerine bildirim gider.</>
  },
  mfa: {
    title: 'İki Adımlı Doğrulamayı Sıfırla', confirm: 'Doğrulamayı Sıfırla', danger: true,
    warning: <><b>Hesaba yeni doğrulayıcı kurulana kadar yalnız parolayla girilir.</b> Bunu isteyenin sahibin kendisi olduğundan emin olun. Eski doğrulayıcısı ve kurtarma kodları geçersiz olur,
      bütün oturumları kapanır. Başka bir firmada da çalışıyorsa oradaki girişi de böyle olur. Çalışma alanının sahip ve yöneticilerine bildirim gider.</>
  }
}

const stepDone: Record<Exclude<Step['kind'], 'password' | 'mfa' | 'rename' | 'enter'>, string> = {
  close: 'kapatıldı.', reopen: 'açıldı; mağazalarının siparişleri okunuyor.', delete: 'silinmeyi bekliyor; sonraki yedekten sonra silinir.', keep: 'silinmeyecek; çalışma alanı kapalı.'
}

// canDelete: Platform:TenantDeletionEnabled; canEnter: the installation lets its administrator look at a firm's panel.
type Props = { row: TenantRow; canDelete: boolean; canEnter: boolean; onClose: () => void; onDone: (notice: SettingsNoticeState) => void; onPassword: (password: OneTimePassword) => void }

/** Yönet: how one workspace runs, and what the administrator can do to it. */
export function TenantWindow({ row, canDelete, canEnter, onClose, onDone, onPassword }: Props) {
  const client = useQueryClient()
  const query = useQuery({ queryKey: queryKeys.platformTenant(row.id), queryFn: ({ signal }) => hubApi<TenantDetail>(`/platform/tenants/${row.id}`, { signal }), retry: false })
  const [step, setStep] = useState<Step | null>(null)
  const [naming, setNaming] = useState(false)
  const [packaging, setPackaging] = useState(false)
  const [reason, setReason] = useState('')
  const [name, setName] = useState('')
  const [password, setPassword] = useState('')
  const [factor, setFactor] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const detail = query.data
  const state = tenantState(row)
  const copy = step ? stepCopy[step.kind] : null

  const sameName = name.trim() === row.displayName.trim()
  const blocked = step?.kind === 'delete' && !sameName ? 'Firma adını göründüğü gibi yazın.' : step?.kind === 'rename' && (sameName || !name.trim()) ? 'Yeni adı yazın.' : undefined

  function choose(next: Step | null) { setStep(next); setReason(''); setName(next?.kind === 'rename' ? row.displayName : ''); setPassword(''); setFactor(''); setError('') }

  async function submit(event: FormEvent) {
    event.preventDefault()
    if (!step) return
    setBusy(true); setError('')
    const body = JSON.stringify({ ...(step.kind === 'delete' ? { name: name.trim() } : step.kind === 'rename' ? { displayName: name.trim() } : {}), reason: reason.trim(), ...reauthBody(password, factor) })
    try {
      if (step.kind === 'enter') {
        await hubApi(`/platform/tenants/${row.id}/support-session`, { method: 'POST', body })
        openFirmPanel()
        return
      }
      if (step.kind === 'password') {
        const given = await hubApi<ApiAnswer<'postPlatformTenantsByIdOwnersByUserIdPasswordReset'>>(`/platform/tenants/${row.id}/owners/${step.owner.userId}/password-reset`, { method: 'POST', body })
        onPassword({ title: 'Sahip Parolası Sıfırlandı', email: step.owner.email, password: given.temporaryPassword })
      } else if (step.kind === 'mfa') {
        await hubApi(`/platform/tenants/${row.id}/owners/${step.owner.userId}/mfa-reset`, { method: 'POST', body })
        onDone({ kind: 'success', message: `${step.owner.displayName} için iki adımlı doğrulama sıfırlandı; parolasıyla girip yeni doğrulayıcı kurabilir.` })
      } else if (step.kind === 'rename') {
        await hubApi(`/platform/tenants/${row.id}/name`, { method: 'PUT', headers: { 'If-Match': `"v${row.version}"` }, body })
        onDone({ kind: 'success', message: `${row.displayName} firmasının adı ${name.trim()} oldu.` })
        // His own workspace's name stands in the top bar.
        if (row.own) await client.invalidateQueries({ queryKey: queryKeys.me() })
      } else {
        const path = step.kind === 'delete' ? 'deletion' : step.kind === 'keep' ? 'deletion/cancel' : step.kind
        await hubApi(`/platform/tenants/${row.id}/${path}`, { method: 'POST', body })
        onDone({ kind: 'success', message: `${row.displayName} ${stepDone[step.kind]}` })
      }
      await client.invalidateQueries({ queryKey: queryKeys.platformTenants() })
      await client.invalidateQueries({ queryKey: queryKeys.platformTenant(row.id) })
      choose(null)
    } catch (failure) {
      // The server may have used the code up, and a code works once: the next try needs a fresh one.
      setFactor('')
      setError(failure instanceof Error ? failure.message : 'İşlem tamamlanamadı.')
      // Changed by somebody else meanwhile: the window shows it as it is now, and the next try is written over that.
      if (failure instanceof ApiRequestError && failure.status === 412) await Promise.all([client.invalidateQueries({ queryKey: queryKeys.platformTenants() }), client.invalidateQueries({ queryKey: queryKeys.platformTenant(row.id) })])
    } finally { setBusy(false) }
  }

  if (packaging && detail?.package) return <TenantPackageWindow detail={detail} given={detail.package} onClose={() => setPackaging(false)} onDone={onDone} />
  if (naming) return <NewTenantWindow tenant={row} onClose={() => { setNaming(false); void query.refetch() }} onDone={onDone} onPassword={onPassword} />
  return <RrModal title={row.displayName} desc={row.code} size="lg" locked={busy} container={document.querySelector('main')} layerClass="ss-page pt-layer" onClose={onClose}
    foot={step ? <>
      <span className="rr-note" />
      <button type="button" className="ss-btn" disabled={busy} onClick={() => choose(null)}><SettingsIcon name="back" />Geri</button>
      <button type="submit" form="pt-step" className={`ss-btn${copy?.danger ? ' is-danger is-solid' : ' is-primary'}`} disabled={busy || Boolean(blocked)}
        title={blocked}>{busy ? 'İşlem Yapılıyor…' : copy?.confirm}</button>
    </> : <>
      {row.state === 'CLOSED' ? <>
        <button type="button" className="ss-btn is-primary" onClick={() => choose({ kind: 'reopen' })}>Aktif Et</button>
        {canDelete && <button type="button" className="ss-btn is-danger" onClick={() => choose({ kind: 'delete' })}>Kalıcı Olarak Sil</button>}
      </> : row.state === 'DELETION_WAITS' ? <button type="button" className="ss-btn is-primary" onClick={() => choose({ kind: 'keep' })}>Silmekten Vazgeç</button>
        : !row.own && !isClosed(row.state) && <button type="button" className="ss-btn is-danger" onClick={() => choose({ kind: 'close' })}>Çalışma Alanını Kapat</button>}
      <span className="rr-note" />
      <button type="button" className="ss-btn" onClick={onClose}>Tamam</button>
    </>}>
    {step && copy ? <form id="pt-step" className="ss-stack pt-form" onSubmit={event => void submit(event)}>
      <h3 className="ss-users-step">{copy.title}{'owner' in step ? `: ${step.owner.displayName}` : null}</h3>
      <SettingsCallout tone="warn">{copy.warning}</SettingsCallout>
      {step.kind === 'delete' && <label className="ss-fld"><small>Onay için firma adını yazın: <b>{row.displayName}</b></small>
        <input {...notPersonalField} className="ss-in" required value={name} onChange={event => setName(event.target.value)} data-autofocus /></label>}
      {step.kind === 'rename' && <label className="ss-fld"><small>Yeni Ad</small>
        <input {...notPersonalField} className="ss-in" required maxLength={160} value={name} onChange={event => setName(event.target.value)} data-autofocus /></label>}
      <label className="ss-fld"><small>Neden</small>
        <input {...notPersonalField} className="ss-in" required maxLength={512} value={reason} onChange={event => setReason(event.target.value)} data-autofocus={(step.kind !== 'delete' && step.kind !== 'rename') || undefined} /></label>
      <ReauthFields password={password} onPassword={setPassword} factor={factor} onFactor={setFactor} mfa />
      <SettingsError>{error}</SettingsError>
    </form> : <>
      <div className="pt-state"><span className={`ss-tag${state.tone}`}><SettingsGlyph state={state.glyph} />{state.label}</span>
        {!['DELETION_WAITS', 'DELETING', 'DELETED'].includes(row.state) && <button type="button" className="ss-btn is-xs" onClick={() => choose({ kind: 'rename' })}>Adını Değiştir</button>}
        {canEnter && !row.own && !isClosed(row.state) && <button type="button" className="ss-btn is-xs is-primary" onClick={() => choose({ kind: 'enter' })}>Paneline Gir</button>}
        {state.hint && <span className="ss-faint">{state.hint}</span>}{row.closedAt && <span className="ss-faint">Kapanış: {formatSettingsDate(row.closedAt)}</span>}</div>
      {query.isPending ? <LoadingState>Ayrıntı yükleniyor…</LoadingState> : !detail ? <SettingsCallout tone="danger" role="alert">Ayrıntı alınamadı.</SettingsCallout>
        : <TenantDetailView detail={detail} own={row.own} onReset={(kind, owner) => choose({ kind, owner })} onName={() => setNaming(true)} onPackage={() => setPackaging(true)} />}
    </>}
  </RrModal>
}

function Part({ title, empty, children }: { title: string; empty?: string | false; children?: ReactNode }) {
  return <section className="pt-part"><h3>{title}</h3>{empty ? <span className="ss-faint">{empty}</span> : <div className="pt-rows">{children}</div>}</section>
}

const ownerNote = (owner: TenantOwner) => owner.lockedOut ? 'Kilitli' : owner.passwordChangePending ? 'Parola Bekliyor'
  : `Son Giriş: ${owner.lastLoginAt ? formatSettingsDate(owner.lastLoginAt) : 'Hiç Girmedi'}`

const storeProblem = (store: TenantDetail['stores'][number]) =>
  [store.orderReadStalled && 'Sipariş okuması durdu', store.errorCode && (errorLabel(store.errorCode)?.toLocaleLowerCase('tr-TR') ?? store.errorCode)].filter(Boolean).join(', ')

// The code stands under its plain name, for whoever looks it up.
const errorNote = (entry: TenantDetail['errors'][number]) =>
  [errorLabel(entry.code) && entry.code !== 'OTHER' && entry.code, entry.lastAt && `son: ${formatSettingsDate(entry.lastAt)}`].filter(Boolean).join(', ')

function TenantDetailView({ detail, own, onReset, onName, onPackage }: { detail: TenantDetail; own: boolean; onReset: (kind: 'password' | 'mfa', owner: TenantOwner) => void; onName: () => void; onPackage: () => void }) {
  const history = <Part title="İşlem Geçmişi" empty={detail.history.length === 0 && 'Admin Paneli’nden henüz işlem yapılmadı.'}>
    {detail.history.map(entry => <div key={`${entry.action}-${entry.at}`}>
      <SettingsGlyph state="done" /><span><span className="pt-name">{eventLabel(entry.action)}</span>{entry.reason && <span className="pt-sub">{entry.reason}</span>}</span>
      <span className="pt-side">{[entry.actorName ?? 'Sunucu', formatSettingsDate(entry.at)].join(', ')}</span></div>)}
  </Part>
  // Being deleted: what is left is going, and at the end only the history is.
  if (['DELETING', 'DELETED'].includes(detail.tenant.state)) return <div className="pt-parts">{history}</div>
  return <div className="pt-parts">
    {isClosed(detail.tenant.state) && <Part title="Firmanın Verisi"><div>
      <SettingsIcon name="save" /><span><span className="pt-name">Tek Dosyada İndir</span><span className="pt-sub">Ürün, sipariş ve fatura listeleri (Excel) ile fatura PDF’leri. Müşteri adları içerir.</span></span>
      <a className="ss-btn is-xs" href={`/api/v1/platform/tenants/${detail.tenant.id}/export`} download>İndir</a>
    </div></Part>}
    <Part title="Sahip">
      {detail.owners.map(owner => <div key={owner.userId} className="pt-person">
        <SettingsGlyph state={owner.lockedOut ? 'bad' : owner.passwordChangePending ? 'pending' : 'done'} />
        <span><span className="pt-name">{owner.displayName}</span><span className="pt-sub">{owner.email}</span></span>
        <span className="pt-side"><span>{ownerNote(owner)}</span>
          {!own && <button type="button" className="ss-btn is-xs" onClick={() => onReset('password', owner)}>Parolasını Sıfırla</button>}
          {!own && owner.mfaEnabled && <button type="button" className="ss-btn is-xs" onClick={() => onReset('mfa', owner)}>İki Adımlı Doğrulamayı Sıfırla</button>}</span>
      </div>)}
      {detail.invitedOwners.map(owner => <div key={owner.email}>
        <SettingsGlyph state="pending" /><span><span className="pt-name">{owner.displayName}</span><span className="pt-sub">{owner.email}</span></span>
        <span className="pt-side">Davet Bekliyor, son gün {formatSettingsDate(owner.expiresAt)}{owner.code && <span className="pt-sub">Davet Kodu: <b className="pt-code">{owner.code}</b></span>}</span>
      </div>)}
      {detail.owners.length === 0 && <div>
        <SettingsGlyph state="none" /><span>Bu çalışma alanının etkin sahibi yok.</span>
        {!isClosed(detail.tenant.state) && <button type="button" className="ss-btn is-xs" onClick={onName}>Sahip Ata</button>}
      </div>}
    </Part>
    {detail.package && <PackagePart given={detail.package} onEdit={onPackage} />}
    <Part title="Mağazalar" empty={detail.stores.length === 0 && 'Henüz mağaza bağlanmadı.'}>
      {detail.stores.map(store => <div key={`${store.platformCode}-${store.displayName}`} className="pt-store">
        <PlatformSquareMark code={store.platformCode} size="sm" />
        <span><span className="pt-name">{store.displayName}</span>{storeProblem(store) && <span className="pt-sub is-bad">{storeProblem(store)}</span>}</span>
        <span className="pt-side">{store.lastOrderReadAt ? `Sipariş Okuması: ${formatSettingsDate(store.lastOrderReadAt)}` : 'Sipariş Hiç Okunmadı'}</span>
      </div>)}
    </Part>
    <Part title="İş Kuyruğu" empty={detail.queue.length === 0 && 'Bekleyen iş yok.'}>
      {detail.queue.map(entry => <div key={entry.status} className="pt-count"><SettingsGlyph state={entry.status === 'DEAD' || entry.status === 'BLOCKED' ? 'bad' : 'pending'} />
        <span>{jobStatusLabel(entry.status)}</span><span className="pt-side">{entry.count.toLocaleString('tr-TR')}</span></div>)}
    </Part>
    <Part title="Son 7 Günün Hataları" empty={detail.errors.length === 0 && 'Hatayla biten iş yok.'}>
      {detail.errors.map(entry => <div key={entry.code}>
        <SettingsGlyph state="bad" /><span><span className="pt-name">{errorLabel(entry.code) ?? entry.code}</span><span className="pt-sub">{errorNote(entry)}</span></span>
        <span className="pt-side">{entry.count.toLocaleString('tr-TR')} kez</span></div>)}
    </Part>
    {history}
  </div>
}
