// Release note check (Validate, frontend job; npm run check:release-note): a codex/* branch that changes what the owner sees in the web
// panel (a non-test .ts, .tsx or .css file under src/MarketplaceHub.Web/src/) adds a release-notes/*.md file, the short lines the
// "Yeni Sürüm Hazır" card lists (see release-notes/README.md). Without one the card comes up with nothing new in most releases.
//   - The branch is compared with its merge base with origin/main, so what main brought into it does not count.
//   - Escape for internal refactors and changes nobody sees: a line "Release note: none" in one of the branch's commit messages.
//   - On main (and any branch not named codex/*), or when no merge base can be found, this part passes.
// Only the web's source is looked at; the server's owner-facing texts (notices, job texts) are not (they have no single place to read).
// First, on every branch and on main, every note file must follow the rules of release-notes/README.md (name, one to three lines,
// at most 90 characters a line, no middle dot; from 26 Dec 2026 on also Kategori, Tür, Başlık and Ayrıntı: release-notes.mjs
// `releaseNoteProblems`). The build only reads the notes, so this
// step is the one that fails on a broken note.
import { execFileSync } from 'node:child_process'
import { pathToFileURL } from 'node:url'
import { readReleaseNoteFiles, releaseNoteProblems } from './release-notes.mjs'

export const webSource = 'src/MarketplaceHub.Web/src/'
export const noteFolder = 'src/MarketplaceHub.Web/release-notes/'
export const escapeLine = /^[ \t]*Release note:[ \t]*none[ \t]*$/im

const sourceFile = /\.(?:tsx?|css)$/
const notOwnerVisible = /\.d\.ts$|\.(?:test|spec)\.[cm]?[jt]sx?$|(?:^|\/)(?:test|tests|__tests__)\/|\/generated\//

/** Whether a changed path can change what the owner sees: a source file of the web, not a test, a declaration or generated code. */
export const changesWhatOwnerSees = path => path.startsWith(webSource) && sourceFile.test(path) && !notOwnerVisible.test(path)

/** A path that is a note file of the branch (README.md is not one). */
export const isNoteFile = path => path.startsWith(noteFolder) && path.endsWith('.md') && !path.slice(noteFolder.length).includes('/') && path !== `${noteFolder}README.md`

/**
 * @param {{ changed: { status: string, path: string }[], messages: string[] }} branch the changes since the merge base and the commit messages
 * @returns {{ ok: boolean, reason: string, files: string[] }}
 */
export function judgeBranch({ changed, messages }) {
  const files = changed.filter(entry => changesWhatOwnerSees(entry.path)).map(entry => entry.path)
  if (!files.length) return { ok: true, reason: 'no change the owner sees in the web source', files }
  if (changed.some(entry => entry.status.startsWith('A') && isNoteFile(entry.path))) return { ok: true, reason: 'the branch adds a release note', files }
  if (messages.some(message => escapeLine.test(message))) return { ok: true, reason: 'a commit says "Release note: none"', files }
  return { ok: false, reason: 'no release note', files }
}

const git = (...args) => execFileSync('git', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
const tryGit = (...args) => { try { return git(...args) } catch { return null } }

function mergeBase() {
  const find = () => tryGit('merge-base', 'origin/main', 'HEAD')
  let base = find()
  if (base) return base
  // A shallow or single-branch checkout: fetch what is missing once, then look again.
  const shallow = tryGit('rev-parse', '--is-shallow-repository') === 'true'
  tryGit('fetch', '--no-tags', ...(shallow ? ['--unshallow'] : []), 'origin', '+main:refs/remotes/origin/main')
  base = find()
  return base
}

function main() {
  const problems = releaseNoteProblems(readReleaseNoteFiles())
  if (problems.length) {
    console.error(`check-release-note: a note breaks the rules of ${noteFolder}README.md:\n${problems.map(problem => `  ${problem}`).join('\n')}`)
    process.exit(1)
  }
  const branch = process.env.GITHUB_HEAD_REF || process.env.GITHUB_REF_NAME || tryGit('rev-parse', '--abbrev-ref', 'HEAD') || ''
  if (!branch.startsWith('codex/')) { console.log(`check-release-note: "${branch}" is not a codex/* branch, nothing to check.`); return }
  const base = mergeBase()
  if (!base) { console.log('check-release-note: no merge base with origin/main, nothing to check.'); return }
  const changed = git('-c', 'core.quotepath=off', 'diff', '--name-status', '--no-renames', base, 'HEAD')
    .split('\n').filter(Boolean).map(line => { const [status, ...rest] = line.split('\t'); return { status, path: rest.join('\t') } })
  const messages = git('log', '--format=%B%x00', `${base}..HEAD`).split('\0').map(message => message.trim()).filter(Boolean)
  const verdict = judgeBranch({ changed, messages })
  if (verdict.ok) { console.log(`check-release-note: ok (${verdict.reason}).`); return }
  console.error(`check-release-note: ${branch} changes what the owner sees but adds no release note:\n` +
    `${verdict.files.slice(0, 10).map(file => `  ${file}`).join('\n')}${verdict.files.length > 10 ? `\n  ... and ${verdict.files.length - 10} more` : ''}\n`
    + `Add ${noteFolder}yyyy-mm-dd-konu.md (Kategori, Tür, Başlık, one to three short Turkish lines, Ayrıntı; see ${noteFolder}README.md), or, for an internal refactor or a change nobody sees,\n`
    + 'put the line "Release note: none" in one of the branch\'s commit messages.')
  process.exit(1)
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main()
