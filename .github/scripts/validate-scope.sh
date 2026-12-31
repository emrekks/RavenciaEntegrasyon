#!/usr/bin/env bash
# Sourced by Validate's plan job (.github/workflows/ci.yml, step "Choose the jobs from the changed paths") and by
# tests/ops/test-ci-validate-scope.sh. Which half of Validate a change can affect, from the paths it changes against a commit
# that already passed Validate (20 Dec 2026):
#   - only web-side paths (src/MarketplaceHub.Web/, docs/, .claude/, *.md; never a backend input of release-scope.sh) leave the
#     backend checks nothing new: backend-format, backend-analyze, backend-build, backend, backend-postgres and image-app skip;
#   - only C# paths (src/MarketplaceHub.{Api,Application,Domain,Infrastructure,Worker}/**.cs, tests/**.cs; never a frontend
#     input) leave the frontend checks nothing new: frontend, image-edge, ui-layout and ui-design skip;
#   - the API contract (openapi.v1.json, api-types.ts) and the files one side's tests read from the other side's tree
#     (shared_files) run both; so does any other path, a mix of both sides, and an empty or unknown change.
# A skipped side's inputs are byte for byte those of the base, which passed Validate, so this never skips a check whose
# inputs changed: it only reaches the decision of the validated-* markers without waiting for a marker in the right cache.
# The guide and document tests, which read the whole tree, run in doc-tests whenever the backend jobs skip.
# shellcheck source=deploy/scripts/release-scope.sh
source "$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)/deploy/scripts/release-scope.sh"

# Read by both halves: the contract, and the files a test of one side reads from the other side's tree
# (tests/ops/test-ci-validate-scope.sh fails when a test starts reading across and its file is not listed here).
shared_files=(
  tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json
  src/MarketplaceHub.Web/src/shared/api/generated/api-types.ts
  # read by C# tests
  src/MarketplaceHub.Web/src/features/catalog/publication-value-rule.cases.json
  src/MarketplaceHub.Web/src/features/marketplace/returns/return-disposition-options.ts
  src/MarketplaceHub.Web/src/features/invoicing/invoice-review-copy.ts
  src/MarketplaceHub.Web/src/features/invoicing/invoice-failure-reasons.ts
  src/MarketplaceHub.Web/src/shared/boot-reads.ts
  docs/SAKLAMA-SURELERI.md
  docs/kargo-tarifeleri/n11-2026-10-24.tsv
  docs/kargo-tarifeleri/pazarama-2026-10-07.tsv
  docs/kargo-tarifeleri/pttavm-2026-03-27.tsv
  .claude/scripts/shadow-code-growth-gate.sh
  # read by web tests
  src/MarketplaceHub.Application/ProductRequiredFields.cs
  src/MarketplaceHub.Application/ProductBatchResultPolicy.cs
  src/MarketplaceHub.Application/RunningSendNoticeText.cs
  src/MarketplaceHub.Application/HepsiburadaNarrowContent.cs
  src/MarketplaceHub.Application/MarketplaceContracts.cs
  src/MarketplaceHub.Application/InvoicingContracts.cs
  src/MarketplaceHub.Application/PanelFactoryResetContracts.cs
  src/MarketplaceHub.Application/ProductMediaArchiveContracts.cs
  src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs
)

# The deployment files, and the live check query, that C# tests outside doc-tests read. Not backend inputs of release-scope.sh: that list also decides whether a
# release is web-only, and the app image is not built from them (tests/ops/test-ci-validate-scope.sh keeps the list complete).
backend_test_files=(
  deploy/compose
  deploy/backup/restore-drill.sh
  deploy/scripts/initialize-deployment.sh
  deploy/scripts/install-readonly-db-role.sh
  .github/live-checks/low-stock.sql
)

# The second half of the validated-* marker keys at <rev> (HEAD by default): the files a side's tests read outside its inputs in
# release-scope.sh. Without it a change to one of them alone finds the marker of the unchanged inputs and skips those tests.
backend_test_inputs_hash() {
  git ls-tree -r "${1:-HEAD}" -- "${shared_files[@]}" "${backend_test_files[@]}" | sha256sum | cut -d' ' -f1
}

frontend_test_inputs_hash() {
  git ls-tree -r "${1:-HEAD}" -- "${shared_files[@]}" | sha256sum | cut -d' ' -f1
}

# True when <file> is one of the frontend inputs of release-scope.sh.
frontend_input_file() {
  local file="$1" path
  for path in "${frontend_input_paths[@]}"; do
    [[ "$file" == "$path" || "$file" == "$path"/* ]] && return 0
  done
  return 1
}

# web | cs | shared | other
validate_scope_kind() {
  local file="$1" known
  for known in "${shared_files[@]}"; do [[ "$file" == "$known" ]] && { echo shared; return; }; done
  case "$file" in
    src/MarketplaceHub.Web/* | docs/* | .claude/* | *.md)
      backend_input_file "$file" || { echo web; return; } ;;
    src/MarketplaceHub.Api/*.cs | src/MarketplaceHub.Application/*.cs | src/MarketplaceHub.Domain/*.cs | \
      src/MarketplaceHub.Infrastructure/*.cs | src/MarketplaceHub.Worker/*.cs | tests/*.cs)
      frontend_input_file "$file" || { echo cs; return; } ;;
  esac
  echo other
}

# Reads the changed paths (one per line, both sides of a rename) on stdin; prints "backend=<true|false>" and
# "frontend=<true|false>" (the lines go to $GITHUB_OUTPUT as they are) and a "scope=<reason>" line.
validate_scope() {
  local file web=0 cs=0 both=0 count=0
  while IFS= read -r file; do
    [[ -n "$file" ]] || continue
    count=$((count + 1))
    case "$(validate_scope_kind "$file")" in
      web) web=1 ;;
      cs) cs=1 ;;
      *) both=1 ;;
    esac
  done
  if ((count == 0)); then
    printf 'backend=true\nfrontend=true\nscope=no changed path: everything runs\n'
  elif ((both == 1 || (web == 1 && cs == 1))); then
    printf 'backend=true\nfrontend=true\nscope=%s changed path(s) reach both halves: everything runs\n' "$count"
  elif ((web == 1)); then
    printf 'backend=false\nfrontend=true\nscope=%s web-side path(s) only: the backend checks skip\n' "$count"
  else
    printf 'backend=true\nfrontend=false\nscope=%s C# path(s) only: the frontend checks skip\n' "$count"
  fi
}
