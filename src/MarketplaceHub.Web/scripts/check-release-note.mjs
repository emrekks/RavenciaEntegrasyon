// Release note check (Validate, frontend job; npm run check:release-note): a codex/* branch that changes what the owner sees in the web
// panel (a non-test .ts, .tsx or .css file under src/MarketplaceHub.Web/src/) adds a release-notes/*.md file, which the
// "Sürüm Notları" window shows (see release-notes/README.md).
//   - The branch is compared with its merge base with origin/main, so what main brought into it does not count.
//   - Escape for internal refactors and changes nobody sees: a line "Release note: none" in a commit message. It frees that commit's
//     changes and no others. A commit that was pushed without the line is freed by a later one that names it:
//     "Release note: none <sha> [<sha> ...]".
//   - What counts is what is left of a commit (`openCommits`): a change its own branch took back (the file is again as main has it, or as
//     it was before the change) needs nothing. A change is followed through a rename, also one that main made, and through merges.
//     A merge counts only when it changed a file itself that no side had changed.
//   - A ship train (codex/train-*) is one merge of several branches and is read the same way, so one branch's escape does not free
//     another's change. A note is not matched to a branch: in the train's own check one branch's note also passes another's change
//     without one. That gap is caught by each branch's own Validate, which a train does not wait for (.github/ship/train.sh).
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
 * The commits whose change to a file is still in it at a commit and that no line frees (header: "what is left of a commit").
 * A state is the file's name and content, so a rename is a change too; only a chain of ordinary commits is searched for an
 * earlier equal state: across a merge the same old content can undo what main changed.
 * @param {{ base: string, commits: Commit[], blob: (sha: string, path: string) => string | null,
 *   mainOf: (sha: string) => string, oldName: (parent: string, commit: Commit, path: string) => string | null }} history
 *   commits: base..HEAD; mainOf: where main and a commit meet; oldName: a file's name in a parent that does not have it
 * @typedef {{ sha: string, parents: string[], message: string }} Commit
 * @returns {(sha: string, path: string) => Set<string>}
 */
export function openCommits({ commits, blob, mainOf, oldName }) {
  const own = new Map(commits.map(commit => [commit.sha, commit]))
  const freed = freedCommits(commits)
  const known = new Map()
  const clean = (sha, path) => !own.has(sha) || blob(sha, path) === blob(mainOf(sha), path)
  const nameIn = (parent, commit, path) => (blob(parent, path) === null && blob(commit.sha, path) !== null ? oldName(parent, commit, path) ?? path : path)
  const itself = commit => (freed.has(commit.sha) ? [] : [commit.sha])

  function ofMerge(commit, path) {
    const sides = commit.parents.map(sha => ({ sha, path: nameIn(sha, commit, path) }))
    if (sides.every(side => clean(side.sha, side.path))) return itself(commit)
    const same = sides.filter(side => side.path === path && blob(side.sha, path) === blob(commit.sha, path))
    return (same.length ? same : sides).flatMap(side => [...open(side.sha, side.path)])
  }
  function ofOrdinary(commit, path) {
    let equal = null
    for (let at = commit, name = path; at?.parents.length === 1;) {
      const parent = at.parents[0]
      name = nameIn(parent, at, name)
      if (name === path && blob(parent, name) === blob(commit.sha, path)) equal = parent
      at = own.get(parent)
    }
    if (equal) return open(equal, path)
    return [...(commit.parents.length ? open(commit.parents[0], nameIn(commit.parents[0], commit, path)) : []), ...itself(commit)]
  }
  function open(sha, path) {
    const key = `${sha} ${path}`
    if (!known.has(key)) known.set(key, new Set(clean(sha, path) ? [] : own.get(sha).parents.length > 1 ? ofMerge(own.get(sha), path) : ofOrdinary(own.get(sha), path)))
    return known.get(key)
  }
  return open
}

/**
 * @param {{ head: string, changed: { status: string, path: string }[] } & Parameters<typeof openCommits>[0]} branch
 *   changed: the net changes between the merge base and head
 * @returns {{ ok: boolean, reason: string, files: string[], commits: string[] }} files: the visible ones that need the note; commits: why
 */
export function judgeBranch(branch) {
  const visible = branch.changed.filter(entry => changesWhatOwnerSees(entry.path)).map(entry => entry.path)
  const verdict = (ok, reason, files = [], commits = []) => ({ ok, reason, files, commits })
  if (!visible.length) return verdict(true, 'no change the owner sees in the web source')
  if (branch.changed.some(entry => entry.status.startsWith('A') && isNoteFile(entry.path))) return verdict(true, 'the branch adds a release note', visible)
  const open = openCommits(branch)
  const files = visible.filter(path => open(branch.head, path).size)
  if (!files.length) return verdict(true, 'every change the owner sees comes from a commit that says "Release note: none"')
  return verdict(false, 'no release note', files, [...new Set(files.flatMap(path => [...open(branch.head, path)]))])
}

const gitIn = cwd => (...args) => execFileSync('git', ['-c', 'core.quotepath=off', ...args], { cwd, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] }).trim()
const git = gitIn(process.cwd())
const orNull = read => (...args) => { try { return read(...args) } catch { return null } }
const tryGit = orNull(git)
const rows = text => text.split('\n').filter(Boolean)
const remember = (key, read) => { const known = new Map(); return (...args) => { const at = key(...args); if (!known.has(at)) known.set(at, read(...args)); return known.get(at) } }

/** What judgeBranch reads, from the repository of a folder. */
export function readBranch(base, head = 'HEAD', cwd = process.cwd()) {
  const git = gitIn(cwd)
  const pair = (a, b) => `${a} ${b}`
  const tree = remember(sha => sha, sha => new Map(rows(git('ls-tree', '-r', '--full-tree', sha, '--', webSource)).map(row => { const [entry, path] = row.split('\t'); return [path, entry.split(' ')[2]] })))
  const meet = remember(pair, orNull((a, b) => git('merge-base', a, b)))
  // new name -> old name
  const renames = remember(pair, (from, to) => new Map(rows(git('diff', '--name-status', '--find-renames', '--diff-filter=R', from, to)).map(row => row.split('\t').slice(1).reverse())))
  return {
    head: git('rev-parse', head),
    changed: rows(git('diff', '--name-status', '--no-renames', base, head)).map(row => { const [status, path] = row.split('\t'); return { status, path } }),
    commits: git('log', '--format=%H%x02%P%x02%B%x03', `${base}..${head}`).split('\x03').map(entry => entry.trim()).filter(Boolean)
      .map(entry => { const [sha, parents, message = ''] = entry.split('\x02'); return { sha, parents: parents.split(' ').filter(Boolean), message } }),
    blob: (sha, path) => tree(sha).get(path) ?? null,
    mainOf: sha => meet(base, sha) ?? base,
    // As the merge saw it: another parent renamed the file since the two met. Else what the commit itself renamed (or a moved folder).
    oldName: (parent, commit, path) => {
      for (const other of commit.parents) {
        const met = other === parent ? null : meet(parent, other)
        const old = met && renames(met, other).get(path)
        if (old) return old
      }
      return renames(parent, commit.sha).get(path) ?? null
    },
  }
}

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
  const verdict = judgeBranch(readBranch(base))
  if (verdict.ok) { console.log(`check-release-note: ok (${verdict.reason}).`); return }
  console.error(`check-release-note: ${branch} changes what the owner sees but adds no release note for:\n` +
    `${verdict.files.slice(0, 10).map(file => `  ${file}`).join('\n')}${verdict.files.length > 10 ? `\n  ... and ${verdict.files.length - 10} more` : ''}\n`
    + `Add ${noteFolder}yyyy-mm-dd-konu.md (Kategori, Tür, Başlık, one to three short Turkish lines, Ayrıntı; see ${noteFolder}README.md), or, for an internal refactor or a change nobody sees,\n`
    + 'put the line "Release note: none" in the message of each of these commits. For a commit already pushed, a later\n'
    + 'commit names it: "Release note: none <sha>".')
  process.exit(1)
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) main()
