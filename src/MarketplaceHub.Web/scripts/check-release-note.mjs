// Release note check (Validate, frontend job; npm run check:release-note): a codex/* branch that changes what the owner sees in the web
// panel (a non-test .ts, .tsx or .css file under src/MarketplaceHub.Web/src/) adds a release-notes/*.md file, which the
// "Sürüm Notları" window shows (see release-notes/README.md).
//   - The branch is compared with its merge base with origin/main, so what main brought into it does not count.
//   - Escape for internal refactors and changes nobody sees: a line "Release note: none" in a commit message. It frees the files that
//     commit changes and no others: a visible file another commit of the branch changes too still needs the note. A commit that was
//     pushed without the line is freed by a later one that names it: "Release note: none <sha> [<sha> ...]".
//   - A ship train (codex/train-*) is one merge of several branches: its commits are read the same way, so one branch's escape does
//     not free another's change. Merge commits only repeat what their parents changed; a visible file that differs from the base and
//     that no ordinary commit touched was changed by a merge itself and needs the note unless that merge carries the line.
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
const escapeLine = /^[ \t]*Release note:[ \t]*none((?:[ \t]+[0-9a-f]{7,40})*)[ \t]*$/gim

const sourceFile = /\.(?:tsx?|css)$/
const notOwnerVisible = /\.d\.ts$|\.(?:test|spec)\.[cm]?[jt]sx?$|(?:^|\/)(?:test|tests|__tests__)\/|\/generated\//

/** Whether a changed path can change what the owner sees: a source file of the web, not a test, a declaration or generated code. */
export const changesWhatOwnerSees = path => path.startsWith(webSource) && sourceFile.test(path) && !notOwnerVisible.test(path)

/** A path that is a note file of the branch (README.md is not one). */
export const isNoteFile = path => path.startsWith(noteFolder) && path.endsWith('.md') && !path.slice(noteFolder.length).includes('/') && path !== `${noteFolder}README.md`

/**
 * The commits the branch's "Release note: none" lines free: a line without a sha frees its own commit, one with shas those commits.
 * @param {{ sha: string, message: string }[]} commits
 * @returns {Set<string>} full shas
 */
export function freedCommits(commits) {
  const freed = new Set()
  for (const { sha, message } of commits) for (const [, named] of message.matchAll(escapeLine)) {
    const names = named.trim().toLowerCase().split(/\s+/).filter(Boolean)
    if (!names.length) freed.add(sha)
    for (const name of names) for (const other of commits) if (other.sha.startsWith(name)) freed.add(other.sha)
  }
  return freed
}

/**
 * @param {{ changed: { status: string, path: string }[], commits: { sha: string, merge?: boolean, message: string, files: string[] }[] }} branch
 *   the changes since the merge base, and the commits since then; `files` of a merge: those that differ from every parent
 * @returns {{ ok: boolean, reason: string, files: string[] }} files: the visible ones that need the note
 */
export function judgeBranch({ changed, commits }) {
  const visible = changed.filter(entry => changesWhatOwnerSees(entry.path)).map(entry => entry.path)
  if (!visible.length) return { ok: true, reason: 'no change the owner sees in the web source', files: [] }
  if (changed.some(entry => entry.status.startsWith('A') && isNoteFile(entry.path))) return { ok: true, reason: 'the branch adds a release note', files: visible }
  const freed = freedCommits(commits)
  const files = visible.filter(path => {
    const touching = commits.filter(commit => commit.files.includes(path))
    const ordinary = touching.filter(commit => !commit.merge)
    const judged = ordinary.length ? ordinary : touching
    return !judged.length || judged.some(commit => !freed.has(commit.sha))
  })
  if (!files.length) return { ok: true, reason: 'every commit that changes what the owner sees says "Release note: none"', files }
  return { ok: false, reason: 'no release note', files }
}

/** `git log --format=%x01%H%x02%P%x02%B%x03 --name-only` as commits. */
export function parseLog(text) {
  return text.split('\x01').slice(1).map(entry => {
    const [head, names = ''] = entry.split('\x03')
    const [sha, parents, message] = head.split('\x02')
    return { sha, merge: parents.trim().includes(' '), message, files: names.split('\n').filter(Boolean) }
  })
}

const git = (...args) => execFileSync('git', args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] }).trim()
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
  // --cc: a merge lists only the files that differ from every parent, which it changed itself.
  const commits = parseLog(git('-c', 'core.quotepath=off', 'log', '--cc', '--name-only', '--no-renames', '--format=%x01%H%x02%P%x02%B%x03', `${base}..HEAD`))
  const verdict = judgeBranch({ changed, commits })
  if (verdict.ok) { console.log(`check-release-note: ok (${verdict.reason}).`); return }
  console.error(`check-release-note: ${branch} changes what the owner sees but adds no release note for:\n` +
    `${verdict.files.slice(0, 10).map(file => `  ${file}`).join('\n')}${verdict.files.length > 10 ? `\n  ... and ${verdict.files.length - 10} more` : ''}\n`
    + `Add ${noteFolder}yyyy-mm-dd-konu.md (Kategori, Tür, Başlık, one to three short Turkish lines, Ayrıntı; see ${noteFolder}README.md), or, for an internal refactor or a change nobody sees,\n`
    + 'put the line "Release note: none" in the message of every commit that changes these files. For a commit already pushed, a later\n'
    + 'commit names it: "Release note: none <sha>".')
  process.exit(1)
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main()
