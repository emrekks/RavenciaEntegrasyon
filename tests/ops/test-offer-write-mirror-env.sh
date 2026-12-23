#!/usr/bin/env bash
# The offer write model switches reach api, worker and migrate through compose's shared environment list (compose passes only
# the variables it names); production.env's values arrive through --env-file. The mirror is on by default since F3 (compose and
# code both default to true) and production.env can still switch it off with false.
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "offer write mirror env"

production="$(cat "$repository_root/deploy/compose/compose.production.yaml")"
# shellcheck disable=SC2016
assert_contains "$production" 'MarketplaceSync__OfferWriteModel__Mirror: "${MARKETPLACEHUB_OFFER_WRITE_MIRROR:-true}"' "mirror switch default on, production.env can switch it off"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.InTransaction.cs")" 'configuration.GetValue(MirrorKey, true)' "mirror on by default in the code"
# The lines sit inside the list api and worker merge (<<: *production_environment), before the api service starts.
list_end="$(grep -n '^  api:' "$repository_root/deploy/compose/compose.production.yaml" | head -n 1 | cut -d: -f1)"
line="$(grep -n 'MarketplaceSync__OfferWriteModel__Mirror' "$repository_root/deploy/compose/compose.production.yaml" | head -n 1 | cut -d: -f1)"
assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "the mirror line is in the shared environment list"
# F2-F3: the per-platform decision switch (OfferWriteModel.DecideFromKey) for all six platforms, default empty (the code's
# default, OfferWriteModel.ModelByDefault; LEGACY turns a platform back), in the same list.
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.Decision.cs")" '"MarketplaceSync:OfferWriteModel:DecideFrom"' "decision key matches the compose variables"
for platform in TRENDYOL HEPSIBURADA N11 PAZARAMA PTTAVM SHOPIFY; do
  # shellcheck disable=SC2016
  assert_contains "$production" "MarketplaceSync__OfferWriteModel__DecideFrom__${platform}: \"\${MARKETPLACEHUB_OFFER_WRITE_DECIDE_FROM_${platform}:-}\"" "$platform decision switch default empty (code default)"
  line="$(grep -n "MarketplaceSync__OfferWriteModel__DecideFrom__${platform}:" "$repository_root/deploy/compose/compose.production.yaml" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "$platform decision line is in the shared environment list"
done
# F2 slice 2: the per-platform acceptance switch (OfferWriteModel.AcceptKey), default empty (both reasons accepted since F4; NONE accepts none), in the same list.
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.Decision.cs")" '"MarketplaceSync:OfferWriteModel:Accept"' "acceptance key matches the compose variables"
for platform in TRENDYOL HEPSIBURADA N11 PAZARAMA PTTAVM SHOPIFY; do
  # shellcheck disable=SC2016
  assert_contains "$production" "MarketplaceSync__OfferWriteModel__Accept__${platform}: \"\${MARKETPLACEHUB_OFFER_WRITE_ACCEPT_${platform}:-}\"" "$platform acceptance switch default empty"
  line="$(grep -n "MarketplaceSync__OfferWriteModel__Accept__${platform}:" "$repository_root/deploy/compose/compose.production.yaml" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "$platform acceptance line is in the shared environment list"
done
# Review of 14 Dec 2026 (M2): VALUE_ALREADY_CONFIRMED never skips a stock send; the compose note and the code say so.
assert_contains "$production" "VALUE_ALREADY_CONFIRMED applies to the price lane only" "compose names the price-only reason"
assert_contains "$(cat "$repository_root/src/MarketplaceHub.Application/OfferWriteDecision.cs")" "laneName == PriceLane || reason == InFlightCarriesValue" "the stock lane accepts only IN_FLIGHT_CARRIES_VALUE"

finish "offer write mirror env"
