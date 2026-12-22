// An Apple Distribution certificate and an App Store profile that live as long as one run (sign-for-app-store.sh):
//   node scripts/temporary-certificate.mjs create <folder> <bundle id>   key.pem, certificate.cer, profile.mobileprovision
//   node scripts/temporary-certificate.mjs revoke <folder>               revokes the one and deletes the other
// KEY_ID, ISSUER_ID and KEY_FILE name the App Store Connect API key. https://developer.apple.com/documentation/appstoreconnectapi/certificates
import { execFileSync } from 'node:child_process'
import { generateKeyPairSync, sign } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'

// Apple refuses a further one with 409 when its own count is lower.
const limit = 3
const [action, folder, bundle] = process.argv.slice(2)
const record = join(folder, 'made.json')
// The key and what is made with it are for this user only.
process.umask(0o077)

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
    signal: AbortSignal.timeout(60_000),
  })
  const text = await response.text()
  if (!response.ok) {
    const errors = (() => { try { return JSON.parse(text).errors.map(error => `${error.code}: ${error.detail}`).join('; ') } catch { return '' } })()
    throw new Error(`App Store Connect answered ${response.status} to ${method} ${path.split(/[/?]/)[0]}. ${errors}`)
  }
  return text ? JSON.parse(text).data : undefined
}

// Certificates that sign for the App Store and have a key somewhere; Apple's cloud certificate is of another type.
const distribution = async () => (await call('GET', 'certificates?limit=200')).filter(item => ['DISTRIBUTION', 'IOS_DISTRIBUTION'].includes(item.attributes.certificateType))

if (action === 'create') {
  mkdirSync(folder, { recursive: true })
  if (existsSync(record)) throw new Error('This run already made a certificate.')
  const before = (await distribution()).map(item => item.id)
  console.log(`Distribution certificates in the account before: ${before.length}.`)
  if (before.length >= limit) throw new Error(`The account has ${before.length} distribution certificates, Apple's limit. Nothing was made or revoked; the owner has to revoke one that is no longer used.`)
  const key = join(folder, 'key.pem')
  const request = join(folder, 'request.csr')
  // PKCS#1, the form `security import` reads without being told.
  writeFileSync(key, generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey.export({ type: 'pkcs1', format: 'pem' }))
  execFileSync('openssl', ['req', '-new', '-key', key, '-out', request, '-subj', '/CN=Ravencia iOS'], { stdio: 'ignore' })
  // Written before the request: an answer that never arrives may still have made one.
  const made = { before }
  writeFileSync(record, JSON.stringify(made))
  const certificate = await call('POST', 'certificates', { type: 'certificates', attributes: { certificateType: 'DISTRIBUTION', csrContent: readFileSync(request, 'utf8') } })
  // Written at once: the revoke has to find it even if the profile fails.
  made.certificates = certificate.id
  made.created = new Date().toISOString()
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
  made.name = profile.attributes.name
  writeFileSync(record, JSON.stringify(made))
  writeFileSync(join(folder, 'profile.mobileprovision'), Buffer.from(profile.attributes.profileContent, 'base64'))
  console.log(`Made certificate ${certificate.id} and an App Store profile for this run.`)
} else if (action === 'revoke') {
  const made = existsSync(record) ? JSON.parse(readFileSync(record, 'utf8')) : {}
  const byHand = text => {
    console.log(`::error::By hand: Certificates, IDs & Profiles > ${text}`)
    process.exitCode = 1
  }
  async function remove(kind) {
    for (let attempt = 1; ; attempt++) {
      try {
        return await call('DELETE', `${kind}/${made[kind]}`)
      } catch (error) {
        if (attempt === 3) throw error
        await new Promise(resolve => setTimeout(resolve, 5000))
      }
    }
  }
  if (made.certificates) {
    try {
      await remove('certificates')
      console.log(`Certificate ${made.certificates}: revoked.`)
    } catch (error) {
      console.log(`Certificate ${made.certificates}: revoke failed. ${error.message}`)
      byHand(`Certificates > revoke the Distribution certificate created at ${made.created} (UTC), id ${made.certificates}.`)
    }
  } else if (made.before) {
    // The request to make one failed: is there one all the same?
    const extra = await distribution().then(all => all.filter(item => !made.before.includes(item.id)).map(item => item.id), () => ['unknown, the account could not be read'])
    if (extra.length > 0) byHand(`Certificates > check for a Distribution certificate made by this run, id ${extra.join(', ')}.`)
    else console.log('No certificate was made.')
  } else {
    console.log('No certificate was made.')
  }
  if (made.profiles) {
    try {
      await remove('profiles')
      console.log('Profile: deleted.')
    } catch (error) {
      console.log(`Profile: delete failed. ${error.message}`)
      byHand(`Profiles > delete "${made.name}".`)
    }
  }
} else {
  throw new Error('create or revoke?')
}
