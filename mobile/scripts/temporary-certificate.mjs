// An Apple Distribution certificate and an App Store profile that live as long as one run (sign-for-app-store.sh):
//   node scripts/temporary-certificate.mjs create <folder> <bundle id>   key.pem, certificate.cer, profile.mobileprovision
//   node scripts/temporary-certificate.mjs revoke <folder>               revokes the one and deletes the other
// KEY_ID, ISSUER_ID and KEY_FILE name the App Store Connect API key. https://developer.apple.com/documentation/appstoreconnectapi/certificates
import { execFileSync } from 'node:child_process'
import { sign } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'

const [action, folder, bundle] = process.argv.slice(2)
const record = join(folder, 'made.json')

function token() {
  const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url')
  const now = Math.floor(Date.now() / 1000)
  const text = `${encode({ alg: 'ES256', kid: process.env.KEY_ID, typ: 'JWT' })}.${encode({ iss: process.env.ISSUER_ID, iat: now, exp: now + 600, aud: 'appstoreconnect-v1' })}`
  return `${text}.${sign('sha256', Buffer.from(text), { key: readFileSync(process.env.KEY_FILE), dsaEncoding: 'ieee-p1363' }).toString('base64url')}`
}

async function call(method, path, data) {
  const response = await fetch(`https://api.appstoreconnect.apple.com/v1/${path}`, {
    method,
    headers: { Authorization: `Bearer ${token()}`, 'Content-Type': 'application/json' },
    body: data && JSON.stringify({ data }),
  })
  const text = await response.text()
  if (!response.ok) {
    const errors = (() => { try { return JSON.parse(text).errors.map(error => `${error.code}: ${error.detail}`).join('; ') } catch { return '' } })()
    throw new Error(`App Store Connect answered ${response.status} to ${method} ${path.split(/[/?]/)[0]}. ${errors}`)
  }
  return text ? JSON.parse(text).data : undefined
}

if (action === 'create') {
  mkdirSync(folder, { recursive: true, mode: 0o700 })
  const key = join(folder, 'key.pem')
  const request = join(folder, 'request.csr')
  execFileSync('openssl', ['req', '-new', '-newkey', 'rsa:2048', '-nodes', '-keyout', key, '-out', request, '-subj', '/CN=Ravencia iOS'], { stdio: 'ignore' })
  const made = {}
  const certificate = await call('POST', 'certificates', { type: 'certificates', attributes: { certificateType: 'DISTRIBUTION', csrContent: readFileSync(request, 'utf8') } })
  // Written at once: the revoke has to find it even if the profile fails.
  made.certificates = certificate.id
  writeFileSync(record, JSON.stringify(made))
  writeFileSync(join(folder, 'certificate.cer'), Buffer.from(certificate.attributes.certificateContent, 'base64'))

  const identifier = (await call('GET', `bundleIds?filter[identifier]=${bundle}&limit=200`)).find(item => item.attributes.identifier === bundle)
  if (!identifier) throw new Error(`${bundle} is not registered.`)
  const profile = await call('POST', 'profiles', {
    type: 'profiles',
    attributes: { name: `Ravencia iOS ${process.env.GITHUB_RUN_ID ?? Date.now()}`, profileType: 'IOS_APP_STORE' },
    relationships: { bundleId: { data: { type: 'bundleIds', id: identifier.id } }, certificates: { data: [{ type: 'certificates', id: certificate.id }] } },
  })
  made.profiles = profile.id
  writeFileSync(record, JSON.stringify(made))
  writeFileSync(join(folder, 'profile.mobileprovision'), Buffer.from(profile.attributes.profileContent, 'base64'))
  console.log('Made a distribution certificate and an App Store profile for this run.')
} else if (action === 'revoke') {
  const made = existsSync(record) ? JSON.parse(readFileSync(record, 'utf8')) : {}
  for (const kind of ['profiles', 'certificates']) {
    if (!made[kind]) continue
    await call('DELETE', `${kind}/${made[kind]}`)
    console.log(`Removed the run's ${kind === 'profiles' ? 'profile' : 'certificate'}.`)
  }
} else {
  throw new Error('create or revoke?')
}
