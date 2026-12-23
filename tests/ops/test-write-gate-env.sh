#!/usr/bin/env bash
# The write-gate switches (WriteGateDecision.SwitchKey, plan item 6 F2) reach api, worker and migrate through compose's shared
# environment list (compose passes only the variables it names); production.env's value arrives through --env-file. Each
# defaults to empty, which the code reads as "use the code default" (WriteGateBindingTests.AnEmptyOrUnreadableSwitch_IsTheCodeDefault).
set -Eeuo pipefail

tests_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
repository_root="$(cd -- "$tests_dir/../.." && pwd -P)"
# shellcheck source=tests/ops/assert.sh
source "$tests_dir/assert.sh"
echo "write gate env"

compose_file="$repository_root/deploy/compose/compose.production.yaml"
production="$(cat "$compose_file")"
decision="$(cat "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/WriteGateDecision.cs")"
assert_contains "$decision" '"MarketplaceSync:WriteGates:"' "code key prefix matches the compose variables"
assert_contains "$decision" ':UseWritePermission' "code key suffix matches the compose variables"
list_end="$(grep -n '^  api:' "$compose_file" | head -n 1 | cut -d: -f1)"
for pair in ChangeEnqueue:CHANGE_ENQUEUE AutomaticDispatch:AUTOMATIC_DISPATCH AutomaticSubmit:AUTOMATIC_SUBMIT CatchUpSchedule:CATCH_UP_SCHEDULE \
  FullReconcileStart:FULL_RECONCILE_START PriceChangeEnqueue:PRICE_CHANGE_ENQUEUE PanelSend:PANEL_SEND PanelSubmit:PANEL_SUBMIT \
  Publication:PUBLICATION InvoiceLink:INVOICE_LINK OrderAction:ORDER_ACTION FullReconcileSlot:FULL_RECONCILE_SLOT; do
  family="${pair%%:*}"
  variable="${pair##*:}"
  assert_contains "$decision" "${family}" "$family is a family in the code"
  # shellcheck disable=SC2016
  assert_contains "$production" "MarketplaceSync__WriteGates__${family}__UseWritePermission: \"\${MARKETPLACEHUB_WRITE_GATE_${variable}:-}\"" "$family switch default empty"
  line="$(grep -n "MarketplaceSync__WriteGates__${family}__UseWritePermission:" "$compose_file" | head -n 1 | cut -d: -f1)"
  assert_eq "yes" "$([ "$line" -lt "$list_end" ] && echo yes || echo no)" "$family line is in the shared environment list"
done
# Every family in the code has a line (a family added later must be passed through too).
families="$(sed -n '/^internal enum WriteGateFamily/,/^}/p' "$repository_root/src/MarketplaceHub.Infrastructure/Persistence/WriteGateDecision.cs" \
  | grep -v '^\s*//' | grep -oE '\b[A-Z][A-Za-z]+\b' | grep -vE '^(WriteGateFamily)$' | sort -u)"
for family in $families; do
  assert_contains "$production" "MarketplaceSync__WriteGates__${family}__UseWritePermission:" "$family has a compose line"
done

finish "write gate env"
