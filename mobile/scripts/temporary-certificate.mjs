// An Apple Distribution certificate and an App Store profile that live as long as one run (sign-for-app-store.sh):
//   node scripts/temporary-certificate.mjs capability <folder> <bundle id>   prints on or off: Associated Domains of the App ID
//   node scripts/temporary-certificate.mjs create <folder> <bundle id>   key.pem, certificate.cer, profile.mobileprovision
//   node scripts/temporary-certificate.mjs issuer <folder>               intermediate.cer, the one that issued it: from present.pem, else
//                                                                        from Apple
//   node scripts/temporary-certificate.mjs revoke <folder>               revokes the certificate and deletes the profile
// KEY_ID, ISSUER_ID and KEY_FILE name the App Store Connect API key. https://developer.apple.com/documentation/appstoreconnectapi/certificates
import { execFileSync } from 'node:child_process'
import { X509Certificate, generateKeyPairSync, sign } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { safeLine } from './apple-log.mjs'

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

async function call(method, path, data, seconds = 60) {
  const response = await fetch(`https://api.appstoreconnect.apple.com/v1/${path}`, {
    method,
    headers: { Authorization: `Bearer ${token()}`, 'Content-Type': 'application/json' },
    body: data && JSON.stringify({ data }),
    signal: AbortSignal.timeout(seconds * 1000),
  })
  const text = await response.text()
  if (!response.ok) {
    const errors = (() => { try { return JSON.parse(text).errors.map(error => `${error.code}: ${error.detail}`).join('; ') } catch { return '' } })()
    throw Object.assign(new Error(`App Store Connect answered ${response.status} to ${method} ${path.split(/[/?]/)[0]}. ${safeLine(errors)}`), { status: response.status })
  }
  return text ? JSON.parse(text).data : undefined
}

// Certificates that sign for the App Store and have a key somewhere; Apple's cloud certificate is of another type.
const distribution = async seconds => (await call('GET', 'certificates?limit=200', undefined, seconds)).filter(item => ['DISTRIBUTION', 'IOS_DISTRIBUTION'].includes(item.attributes.certificateType))

async function appId() {
  const identifier = (await call('GET', `bundleIds?filter[identifier]=${bundle}&limit=200`)).find(item => item.attributes.identifier === bundle)
  if (!identifier) throw new Error(`${bundle} is not registered.`)
  return identifier.id
}

if (action === 'capability') {
  const capabilities = await call('GET', `bundleIds/${await appId()}/bundleIdCapabilities`)
  console.log(capabilities.some(item => item.attributes.capabilityType === 'ASSOCIATED_DOMAINS') ? 'on' : 'off')
} else if (action === 'create') {
  mkdirSync(folder, { recursive: true })
  if (existsSync(record)) throw new Error('This run already made a certificate.')
  const before = (await distribution()).map(item => item.id)
  console.log(`Distribution certificates in the account before: ${before.length}.`)
  const ids = before.join(', ')
  if (before.length >= limit) throw new Error(`The account has ${before.length} distribution certificates, the limit: ${ids}. Nothing was made or revoked; the owner revokes the ones no longer used (Certificates, IDs & Profiles > Certificates).`)
  if (before.length > 0) console.log(`::warning::Distribution certificates already in the account, perhaps left by an earlier run: ${ids}.`)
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

  const profile = await call('POST', 'profiles', {
    type: 'profiles',
    attributes: { name: `Ravencia iOS ${process.env.GITHUB_RUN_ID ?? Date.now()}-${process.env.GITHUB_RUN_ATTEMPT ?? 1}`, profileType: 'IOS_APP_STORE' },
    relationships: { bundleId: { data: { type: 'bundleIds', id: await appId() } }, certificates: { data: [{ type: 'certificates', id: certificate.id }] } },
  })
  made.profiles = profile.id
  made.name = profile.attributes.name
  writeFileSync(record, JSON.stringify(made))
  writeFileSync(join(folder, 'profile.mobileprovision'), Buffer.from(profile.attributes.profileContent, 'base64'))
  console.log(`Made certificate ${certificate.id} and an App Store profile for this run.`)
} else if (action === 'issuer') {
  const leaf = new X509Certificate(readFileSync(join(folder, 'certificate.cer')))
  const issued = certificate => leaf.checkIssued(certificate) && leaf.verify(certificate.publicKey) && new Date(certificate.validTo) > new Date()
  const present = readFileSync(join(folder, 'present.pem'), 'utf8').match(/-----BEGIN CERTIFICATE-----[^-]+-----END CERTIFICATE-----/g) ?? []
  let issuer = present.map(pem => new X509Certificate(pem)).find(issued)
  if (!issuer) {
    const response = await fetch('https://www.apple.com/certificateauthority/AppleWWDRCAG3.cer', { signal: AbortSignal.timeout(30_000) })
    if (!response.ok) throw new Error(`Apple answered ${response.status} for its intermediate certificate.`)
    issuer = new X509Certificate(Buffer.from(await response.arrayBuffer()))
    if (!issued(issuer)) throw new Error('The intermediate certificate from Apple did not issue the certificate of this run.')
  }
  writeFileSync(join(folder, 'intermediate.cer'), issuer.raw)
} else if (action === 'revoke') {
  const made = existsSync(record) ? JSON.parse(readFileSync(record, 'utf8')) : {}
  const byHand = text => {
    console.log(`::error::By hand: Certificates, IDs & Profiles > ${text}`)
    process.exitCode = 1
  }
  // Two tries of 20 seconds for each of the two: the workflow gives this step three minutes.
  async function remove(kind) {
    for (let attempt = 1; ; attempt++) {
      try {
        return await call('DELETE', `${kind}/${made[kind]}`, undefined, 20)
      } catch (error) {
        // Gone: an earlier try reached Apple although its answer did not come back.
        if (error.status === 404) return
        if (attempt === 2) throw error
        await new Promise(resolve => setTimeout(resolve, 3000))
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
    const extra = await distribution(20).then(all => all.filter(item => !made.before.includes(item.id)).map(item => item.id), () => ['unknown, the account could not be read'])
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
  throw new Error('capability, create, issuer or revoke?')
}
