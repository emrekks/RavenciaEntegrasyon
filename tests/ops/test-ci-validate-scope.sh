#!/usr/bin/env bash
# Validate chooses its halves from the changed paths (20 Dec 2026, .github/scripts/validate-scope.sh): only web-side paths skip
# the backend checks, only C# paths skip the frontend checks; the API contract, the files one side's tests read from the other
# side, a mix and anything unknown run both. The decision is read against a base that passed Validate on a push, the plan
# step cannot fail the run, a main push still reuses only a green run of the very same sha, and the gate counts a job the plan
# left out as passed (test-ci-gate.sh). A test that starts reading the other side's files fails this test until its file is listed.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
# shellcheck source=.github/scripts/validate-scope.sh
source "$repository_root/.github/scripts/validate-scope.sh"
ci="$repository_root/.github/workflows/ci.yml"
echo "ci validate scope"

# <expected backend> <expected frontend> <name> <changed path>...
expect() {
  local backend="$1" frontend="$2" name="$3" decision
  shift 3
  decision="$(printf '%s\n' "$@" | validate_scope)"
  assert_eq "backend=$backend frontend=$frontend" "$(grep -E '^(backend|frontend)=' <<<"$decision" | tr '\n' ' ' | sed 's/ $//')" "$name"
}
web=src/MarketplaceHub.Web/src/features/orders/OrdersPage.tsx
cs=src/MarketplaceHub.Application/OrderService.cs
expect false true "a web source change skips the backend" "$web"
expect false true "a web stylesheet and a release note skip the backend" src/MarketplaceHub.Web/src/styles/app.css src/MarketplaceHub.Web/release-notes/2026-12-20-x.md
expect false true "a docs-only change skips the backend (doc-tests runs the guide)" docs/ISLEYIS-KILAVUZU.md
expect false true "an agent note skips the backend" .claude/skills/ship/SKILL.md
expect false true "a root markdown file skips the backend" README.md CLAUDE.md
expect false true "web, docs, .claude and root markdown together skip the backend" "$web" docs/CI-CD-DEPLOY.md .claude/scripts/x.sh AGENTS.md
expect true true "markdown under skills/ is a backend input (embedded resources)" skills/marketplace-docs.md
expect true true "markdown under tests/ is a backend input" tests/mutation/README.md
expect true true "markdown under src/ is a backend input" src/MarketplaceHub.Api/README.md
expect true false "a C# source change skips the frontend" "$cs"
expect true false "C# in every project, a migration and a C# test skip the frontend" \
  src/MarketplaceHub.Api/Program.cs src/MarketplaceHub.Domain/Order.cs src/MarketplaceHub.Worker/Worker.cs \
  src/MarketplaceHub.Infrastructure/Persistence/Migrations/20261220000000_X.cs tests/MarketplaceHub.Application.Tests/OrderServiceTests.cs
expect true true "the API contract runs both" tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json
expect true true "the generated API types run both" src/MarketplaceHub.Web/src/shared/api/generated/api-types.ts
expect true true "a C# change with its contract runs both" "$cs" tests/MarketplaceHub.Application.Tests/ApiContract/openapi.v1.json src/MarketplaceHub.Web/src/shared/api/generated/api-types.ts
expect true true "a C# test of the contract folder is a frontend input: both" tests/MarketplaceHub.Application.Tests/ApiContract/ApiContractShapeTests.cs
expect true true "a C# file the web tests read runs both" src/MarketplaceHub.Application/ProductRequiredFields.cs
expect true true "a web file a C# test reads runs both" src/MarketplaceHub.Web/src/features/catalog/publication-value-rule.cases.json
expect true true "a document a C# test reads runs both" docs/SAKLAMA-SURELERI.md
expect true true "a cargo price list a C# test reads runs both" docs/kargo-tarifeleri/n11-2026-10-24.tsv
expect true true "web and C# together run both" "$web" "$cs"
expect true true "a project file is not C#: both" src/MarketplaceHub.Api/MarketplaceHub.Api.csproj
expect true true "an appsettings file: both" src/MarketplaceHub.Api/appsettings.json
expect true true "a lock file of the API: both" src/MarketplaceHub.Api/packages.lock.json
expect true true "the workflow: both" .github/workflows/ci.yml
expect true true "the deploy plumbing: both" deploy/compose/compose.yaml
expect true true "a web change with a deploy file: both" "$web" deploy/scripts/fast-deploy.sh
expect true true "the solution file: both" MarketplaceHub.sln
expect true true "an unknown top-level file: both" Dockerfile
expect true true "no changed path: both" ""
for file in "${shared_files[@]}"; do
  if [[ -e "$repository_root/$file" ]]; then pass "shared file $file exists"; else fail "shared file $file is listed but missing"; fi
done

# A test that reads the other side's tree. The C# tests that read the documents and every path they cite (the whole tree) run
# in doc-tests; every other reader's file is in shared_files. A new reader fails here: list its file in
# .github/scripts/validate-scope.sh shared_files (or, reading the whole tree, add the class to doc-tests), then add it below.
cs_readers="$(cd "$repository_root" && grep -rlE '"[^"]*MarketplaceHub\.Web[/"]|"docs[/"]|"\.claude[/"]' tests/MarketplaceHub.Application.Tests --include='*.cs' | sed 's#.*/##' | sort | tr '\n' ' ')"
assert_eq "BootReadAllowlistTests.cs DocReferenceTests.cs EnumNameInputTests.cs GuideBehaviourTests.cs GuideDocument.cs GuideStructureTests.cs HistoryRetentionPostgreSqlTests.cs InvoiceProblemNoticeTests.cs PublicationValueRuleAgreementPostgreSqlTests.cs ReportHeavyParcelTariffTests.cs RunbookReferenceTests.cs ShadowCodeRegistryArchitectureTests.cs " \
  "$cs_readers" "the C# tests that read web, docs or .claude files are the known ones"
web_readers="$(cd "$repository_root/src/MarketplaceHub.Web" && grep -rlE 'MarketplaceHub\.(Api|Application|Domain|Infrastructure|Worker)/|\.\./\.\./src/MarketplaceHub\.' src scripts tests --include='*.ts' --include='*.tsx' --include='*.mjs' --include='*.js' | sed 's#.*/##' | sort | tr '\n' ' ')"
# check-release-note.test.mjs and required-fields.ts only name a C# path (in a case and a comment); the other four read one.
assert_eq "check-release-note.test.mjs data-reset-inventory.test.ts hepsiburada-narrow-content.test.ts job-categories.test.ts job-outcome.test.ts required-fields.ts validate-editor.test.ts " \
  "$web_readers" "the web tests that read C# files are the known ones"
# The marker keys: a changed cross-read file changes the key of the side whose tests read it, so the marker of the unchanged inputs is
# never found for it. Run on the real files with a scratch index, so HEAD and the work tree stay as they are.
# <changes the backend key> <changes the frontend key> <path>
expect_keys() {
  local tree index
  index="$(mktemp -u)"
  tree="$(
    cd "$repository_root"
    export GIT_INDEX_FILE="$index"
    git read-tree HEAD
    git update-index --add --cacheinfo "100644,$(git hash-object -w --stdin <<<"changed for the marker key test"),$3"
    git write-tree
  )"
  rm -f -- "$index"
  assert_eq "backend=$1 frontend=$2" "$(
    cd "$repository_root"
    b=false f=false
    [[ "$(backend_inputs_hash HEAD)-$(backend_test_inputs_hash HEAD)" == "$(backend_inputs_hash "$tree")-$(backend_test_inputs_hash "$tree")" ]] || b=true
    [[ "$(frontend_inputs_hash HEAD)-$(frontend_test_inputs_hash HEAD)" == "$(frontend_inputs_hash "$tree")-$(frontend_test_inputs_hash "$tree")" ]] || f=true
    echo "backend=$b frontend=$f"
  )" "marker keys: a change to $3"
}
for file in "${shared_files[@]}"; do expect_keys true true "$file"; done
for file in "${backend_test_files[@]}"; do
  if [[ -e "$repository_root/$file" ]]; then pass "deployment file $file exists"; else fail "deployment file $file is listed but missing"; fi
done
expect_keys true false deploy/compose/compose.production.yaml
expect_keys true false deploy/backup/restore-drill.sh
expect_keys true false deploy/scripts/initialize-deployment.sh
expect_keys true false deploy/scripts/install-readonly-db-role.sh
expect_keys true false .github/live-checks/low-stock.sql
expect_keys false true "$web"
expect_keys true false "$cs"
expect_keys false false docs/ISLEYIS-KILAVUZU.md
expect_keys false false deploy/scripts/lib.sh
# The C# tests that read deploy/ outside doc-tests and the backup-chain job: a new one fails here until its file is in
# backend_test_files. The release decision stays apart: none of these files makes the app image.
deploy_readers="$(cd "$repository_root" && grep -rlE '"deploy[/"]' tests/MarketplaceHub.Application.Tests --include='*.cs' | sed 's#.*/##' | sort | tr '\n' ' ')"
assert_eq "BackupChainEndToEndTests.cs FileBackedSecretsTests.cs GuideBehaviourTests.cs HistoryRetentionPostgreSqlTests.cs ProductionLogLevelsShadowArchitectureTests.cs QueuePhase4ResilienceTests.cs ReadOnlyRoleSecretColumnsTests.cs RunbookReferenceTests.cs TenantTablesFilePostgreSqlTests.cs " \
  "$deploy_readers" "the C# tests that read deploy/ are the known ones"
query_readers="$(cd "$repository_root" && grep -rlE 'live-checks' tests/MarketplaceHub.Application.Tests --include='*.cs' | sed 's#.*/##' | sort | tr '\n' ' ')"
assert_eq "LowStockListViewsPostgreSqlTests.cs " "$query_readers" "the C# test that reads a live check query is the known one"
docs_job="$(awk '/^  doc-tests:/ { inside = 1 } inside && /^  [a-z-]+:$/ && !/doc-tests/ { exit } inside { print }' "$ci")"
for class in GuideStructureTests GuideBehaviourTests DocReferenceTests RunbookReferenceTests; do
  assert_contains "$docs_job" "FullyQualifiedName~.$class." "doc-tests runs $class (it reads the whole tree)"
done

# The plan: the decision, its base, and the rules it keeps.
plan="$(awk '/^  plan:/ { inside = 1 } inside && /^  [a-z-]+:$/ && !/plan:/ { exit } inside { print }' "$ci")"
assert_contains "$plan" "steps.backend-marker.outputs.cache-hit != 'true' && steps.scope.outputs.backend != 'false'" "the backend runs unless a marker or the paths say it passed"
assert_contains "$plan" "steps.frontend-marker.outputs.cache-hit != 'true' && steps.scope.outputs.frontend != 'false'" "the frontend runs unless a marker or the paths say it passed"
assert_contains "$plan" "(steps.backend-marker.outputs.cache-hit == 'true' || steps.scope.outputs.backend == 'false') && steps.docs-marker.outputs.cache-hit != 'true'" "doc-tests runs when the paths skip the backend"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'echo "backend=$backend-$backend_tests" >> "$GITHUB_OUTPUT"' "the backend marker key holds the files its tests read elsewhere"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'echo "frontend=$frontend-$frontend_tests" >> "$GITHUB_OUTPUT"' "the frontend marker key holds the files its tests read elsewhere"
assert_contains "$plan" "fetch-depth: 0" "the plan has the history for the merge base"
assert_contains "$plan" "continue-on-error: true" "the scope step cannot fail the plan (everything runs then)"
assert_contains "$plan" "if: steps.prior-run.outputs.validated != 'true'" "a commit that already passed needs no scope"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'head_sha=$base&status=success&event=push' "the base counts only with a green push run of that exact commit"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'base="$(git merge-base HEAD origin/main)"' "a codex branch is compared with its merge base on main"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'base="$BEFORE_SHA"' "a main push is compared with the previous main"
# shellcheck disable=SC2016 # the literal lines of ci.yml
assert_contains "$plan" 'prior-validate.sh "$GITHUB_SHA"' "a main push reuses only a green run of the very same sha (test-ci-prior-validate.sh)"
gate="$(awk '/^  gate:/ { inside = 1 } inside { print }' "$ci")"
assert_contains "$gate" "if: contains(needs.*.result, 'failure') || contains(needs.*.result, 'cancelled')" "the gate fails on a failed or cancelled job (a skipped one the plan asked for: test-ci-gate.sh)"
for job in backend-format backend-analyze backend-build backend image-app; do
  assert_contains "$(awk -v job="$job" '$0 ~ "^  " job ":$" { inside = 1; next } inside && /^  [a-z-]+:$/ { exit } inside { print }' "$ci")" \
    "if: needs.plan.outputs.backend_needed == 'true'" "$job follows backend_needed"
done
for job in frontend image-edge ui-layout; do
  assert_contains "$(awk -v job="$job" '$0 ~ "^  " job ":$" { inside = 1; next } inside && /^  [a-z-]+:$/ { exit } inside { print }' "$ci")" \
    "if: needs.plan.outputs.frontend_needed == 'true'" "$job follows frontend_needed"
done
# backend-postgres and ui-design follow them too, but not on a push of codex/<topic>: test-ci-prior-validate.sh.
# Mutation is its own workflow, started only by the paths of its C# classes: a web-side change never starts it.
mutation_paths="$(awk '/^    paths:/ { inside = 1; next } inside && /^      - / { print; next } inside { exit }' "$repository_root/.github/workflows/mutation.yml")"
assert_not_contains "$mutation_paths" "MarketplaceHub.Web" "no web path starts the mutation workflow"
assert_not_contains "$mutation_paths" "docs/" "no docs path starts the mutation workflow"
assert_not_contains "$mutation_paths" ".claude/" "no .claude path starts the mutation workflow"
finish "test-ci-validate-scope"
