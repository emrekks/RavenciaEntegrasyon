#!/usr/bin/env bash
# Prints a GitHub Actions ::warning annotation for every measurement-code family of ShadowCodeRegistryArchitectureTests whose
# ReviewBy date has passed. The test itself only fails after the grace period (7 days); the console output of a passing xunit test is
# not shown in CI, so this step is what makes the week of warning visible. It never fails (exit 0); the test is the hard stop.
#   bash .claude/scripts/shadow-registry-warn.sh [registry file] [today as YYYY-MM-DD]
set -Eeuo pipefail

here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
registry="${1:-$here/../../tests/MarketplaceHub.Application.Tests/ArchitectureTests/ShadowCodeRegistryArchitectureTests.cs}"
today="${2:-$(date -u +%Y-%m-%d)}"
grace_days=7
today_number=$(( $(date -u -d "$today" +%s) / 86400 ))

# A family starts with `new("<id>",` and its ReviewBy is the first `new DateOnly(y, m, d), "` after it.
id=""
warned=0
while IFS= read -r line; do
  if [[ "$line" =~ ^[[:space:]]+new\(\"([a-z0-9-]+)\", ]]; then
    id="${BASH_REMATCH[1]}"
  elif [[ -n "$id" && "$line" =~ new\ DateOnly\(([0-9]{4}),\ ([0-9]{1,2}),\ ([0-9]{1,2})\),\ \" ]]; then
    review="$(printf '%04d-%02d-%02d' "${BASH_REMATCH[1]}" "$((10#${BASH_REMATCH[2]}))" "$((10#${BASH_REMATCH[3]}))")"
    late=$(( today_number - $(date -u -d "$review" +%s) / 86400 ))
    if (( late > 0 )); then
      if (( late > grace_days )); then verdict="the tests fail now"; else verdict="the tests fail in $(( grace_days - late + 1 )) day(s)"; fi
      echo "::warning title=Shadow code review date passed::$id: review date $review passed $late day(s) ago; $verdict. Move to the next phase or push ReviewBy forward with a reason (ShadowCodeRegistryArchitectureTests, docs/ISLEYIS-KILAVUZU.md)."
      warned=$((warned + 1))
    fi
    id=""
  fi
done < "$registry"
echo "shadow-registry-warn: $warned family(ies) past their review date (today $today)."
