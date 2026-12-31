#!/usr/bin/env bash
# Sourced by fast-deploy.sh (on the server), .claude/skills/ship/ship.sh (locally) and Validate's "Hash validated inputs"
# step (.github/workflows/ci.yml), so all three agree on which files feed the app image and the checks. Needs nothing
# but git (and sha256sum for the hashes).

# The one list of what the backend checks and the app image are built from (scan A-8): Validate hashes these paths to
# decide whether the backend jobs run, and web_only_change never counts a change under them as web-only. skills/ is in
# it because the build embeds skills/** as resources the tests read, deploy/scripts/alert-email (the alert e-mail's template and
# logo) and deploy/backup/tenant-tables.txt (whose table is whose) for the same reason. The web app under src/ is left out of the hash
# (it has its own list below); this file is in both, so a change to a list re-runs the checks it governs.
backend_input_paths=(src tests skills global.json Directory.Build.props Directory.Packages.props MarketplaceHub.sln .editorconfig .config
  .github/workflows/ci.yml .github/scripts Dockerfile .dockerignore deploy/scripts/release-scope.sh deploy/scripts/alert-email deploy/backup/tenant-tables.txt)
# The frontend checks compare the generated API types with the API's contract file, so a change to it re-runs them.
frontend_input_paths=(src/MarketplaceHub.Web tests/MarketplaceHub.Application.Tests/ApiContract .github/workflows/ci.yml .github/scripts deploy/caddy .dockerignore
  deploy/scripts/release-scope.sh)

# The hash of the backend inputs at <rev> (HEAD by default), the web app left out.
backend_inputs_hash() {
  git ls-tree -r "${1:-HEAD}" -- "${backend_input_paths[@]}" \
    | awk -F'\t' '$2 !~ /^src\/MarketplaceHub\.Web\//' | sha256sum | cut -d' ' -f1
}

frontend_inputs_hash() {
  git ls-tree -r "${1:-HEAD}" -- "${frontend_input_paths[@]}" | sha256sum | cut -d' ' -f1
}

# The hash the guide and document tests are keyed on (Validate's doc-tests job): the whole tree at <rev>. Those tests
# (GuideStructureTests, GuideBehaviourTests, DocReferenceTests) read docs/ and every file a document
# cites, anywhere in the repository (deploy/, .claude/, .github/, tests/ops, the web app), so no shorter list is safe.
# docs/ stays out of backend_input_paths on purpose: a docs-only change is still a web-only release.
doc_inputs_hash() {
  git rev-parse "${1:-HEAD}^{tree}"
}

# The files of the C# data repairs that release <rev>'s migrate command runs after the EF migrations, one per line; fails when the
# list cannot be read. DeployDataPathsArchitectureTests keeps the list equal to what the compiled command runs.
data_repair_files() {
  git show "$1:src/MarketplaceHub.Infrastructure/Persistence/DatabaseMigrator.paths.txt" 2>/dev/null | tr -d '\r' | grep -E '^src/'
}

# True when <file> is one of the backend inputs (the web app under src/ excepted).
backend_input_file() {
  local file="$1" path
  [[ "$file" == src/MarketplaceHub.Web/* ]] && return 1
  for path in "${backend_input_paths[@]}"; do
    [[ "$file" == "$path" || "$file" == "$path"/* ]] && return 0
  done
  return 1
}

# True when <from>..<to> changes files and every changed file (both sides of a rename) is outside the app image and
# the compose/deploy plumbing: the web app, the edge image's own files, agent notes, docs, and the iOS app with its
# workflow (no image holds them), and the live check's count queries with their workflow (GitHub alone reads them; a full
# release for one more query restarts the worker, and a long read starts over). A backend input is never web-only, whatever its name.
web_only_change() {
  local from="$1" to="$2" files file
  files="$(git diff --no-renames --name-only "$from" "$to" --)" || return 1
  [[ -n "$files" ]] || return 1
  while IFS= read -r file; do
    backend_input_file "$file" && return 1
    case "$file" in
      src/MarketplaceHub.Web/*|deploy/caddy/*|.claude/*|docs/*|mobile/*|.github/workflows/ios.yml|.github/live-checks/*|.github/workflows/live-check.yml) ;;
      */*) return 1 ;;
      *.md) ;;
      *) return 1 ;;
    esac
  done <<<"$files"
}
