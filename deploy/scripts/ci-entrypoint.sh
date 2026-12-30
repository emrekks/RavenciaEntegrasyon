#!/usr/bin/env bash
set -Eeuo pipefail

# Forced command for the GitHub Actions deploy key. It is installed root-owned at
# /usr/local/bin/ravencia-ci-deploy by install-ci-deploy.sh, so a repository pull
# can never change what the key is allowed to run. The only accepted input is the
# 40-character commit SHA that passed the Validate workflow, optionally followed
# by the word "redeploy" to rebuild a revision that is already live, or a failure alert
# (audit QA-003/OPS-008), which the Deploy workflow sends after its SSH connection worked:
#   alert <deploy-failed|verify-failed|test> <40-character commit SHA> <numeric run id>
# The alert carries no text from the runner: the subject and body are fixed templates
# below, filled with the kind, the SHA and the run's URL, and go out through the panel's
# alarm e-mail (send-alert.sh; Admin Paneli > Sunucu > Alarm E-postasi) to its recipients.
# One alert per kind and SHA (~/deploy-logs/alerts/<kind>-<sha>), so a rerun does not
# send it again. Output is fixed lines only: the Actions log is public, so recipients,
# mail settings and send-alert.sh's own output stay in ~/deploy-logs/alerts.log.
#
# State (written by fast-deploy.sh / rollback.sh, see deploy/scripts/lib.sh):
#   ~/deploy-logs/.last-success  full SHA of the last verified deploy
#   ~/deploy-logs/.hold          SHA that was rolled back; it and its ancestors are
#                                refused until a newer commit is deployed

# A dropped SSH session must not interrupt a deployment in the middle of a migration.
trap '' HUP

# The key logs in as the dedicated "deploy" user (install-ci-deploy.sh), whose only sudo
# right is to run this script as the repository owner; there the request arrives as $1.
request="${SSH_ORIGINAL_COMMAND:-${1:-}}"
usage="Usage: ssh <host> '<40-character commit SHA> [redeploy]' or 'alert <deploy-failed|verify-failed|test> <40-character commit SHA> <run id>'"
alert_kind=""
redeploy=false
if [[ "$request" == alert\ * ]]; then
  # Strict: a known kind, a lower-case 40-hex SHA, a run id of digits only, single spaces, nothing else.
  if (( ${#request} > 100 )) || [[ ! "$request" =~ ^alert\ (deploy-failed|verify-failed|test)\ ([0-9a-f]{40})\ ([1-9][0-9]{0,19})$ ]]; then
    echo "$usage" >&2
    exit 2
  fi
  alert_kind="${BASH_REMATCH[1]}"
  revision="${BASH_REMATCH[2]}"
  alert_run_id="${BASH_REMATCH[3]}"
else
  [[ "$request" =~ ^([0-9a-f]{40})(\ redeploy)?$ ]] || { echo "$usage" >&2; exit 2; }
  revision="${BASH_REMATCH[1]}"
  [[ -z "${BASH_REMATCH[2]}" ]] || redeploy=true
fi

ssh_user="${RAVENCIA_CI_DEPLOY_SSH_USER:-deploy}"
run_as="${RAVENCIA_CI_DEPLOY_RUN_AS:-ubuntu}"
if [[ "$(id -un)" == "$ssh_user" ]]; then
  exec sudo -n -u "$run_as" /usr/local/bin/ravencia-ci-deploy "$request"
fi
# After the sudo hop, HOME is the repository owner's own (the repository and deploy-logs live there).
if [[ -n "${SUDO_USER:-}" ]]; then
  HOME="$(getent passwd "$(id -un)" | cut -d: -f6)"
  export HOME
fi

repository_root="${RAVENCIA_REPOSITORY_ROOT:-$HOME/RavenciaEntegrasyon}"
log_dir="$HOME/deploy-logs"
mkdir -p -- "$log_dir"

# Sends one failure alert through the server's alarm channels and exits. It never waits for the deploy lock: the deploy
# that failed may still hold it.
send_failure_alert() {
  local run_url="https://github.com/emrekks/RavenciaEntegrasyon/actions/runs/$alert_run_id"
  local short="${revision:0:12}" summary detail message sender status=0 output
  local alert_dir="$log_dir/alerts" alert_log="$log_dir/alerts.log"
  mkdir -p -- "$alert_dir"
  exec 8>"$log_dir/.alert-lock"
  flock -w 60 8 || { echo "Another alert is still being sent." >&2; exit 75; }
  find "$alert_dir" -type f -mtime +30 -delete 2>/dev/null || true
  if [[ -e "$alert_dir/$alert_kind-$revision" ]]; then
    echo "Alert $alert_kind for $short was already sent; not sent again."
    exit 0
  fi
  case "$alert_kind" in
    deploy-failed)
      summary="Yayın BAŞARISIZ: $short"
      detail="Sunucudaki yayın (fast-deploy.sh), GitHub sunucuya bağlandıktan sonra hatayla bitti. Sunucuda ~/deploy-logs/ ve docs/RUNBOOK-GERI-ALMA.md'ye bakın." ;;
    verify-failed)
      summary="Yayın doğrulaması BAŞARISIZ: $short"
      detail="Sunucudaki yayın bitti ama GitHub'dan https://panel.ravencia.com/health/live denetimi geçmedi. Paneli ve docs/RUNBOOK-OLAY.md'yi kontrol edin." ;;
    test)
      summary="TEST: yayın alarmı denemesi ($short)"
      detail="Bu bir deneme e-postasıdır; hiçbir şey bozulmadı. Yayın hata alarmı sunucunun alarm e-postasıyla gönderilebiliyor." ;;
  esac
  message="$(printf '%s\n\n%s\n\nGitHub çalışması: %s\nCommit: %s\n' "$summary" "$detail" "$run_url" "$revision")"
  sender="${RAVENCIA_SEND_ALERT:-/usr/local/lib/ravencia/deploy/scripts/send-alert.sh}"
  [[ -x "$sender" ]] || sender="$repository_root/deploy/scripts/send-alert.sh"
  output="$("$sender" "$message" 2>&1)" || status=$?
  printf '%s %s %s run %s exit %s\n%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$alert_kind" "$revision" "$alert_run_id" \
    "$status" "$output" >> "$alert_log"
  if (( status == 0 )) && [[ "$output" == *"No alert channel is configured"* ]]; then
    echo "No alarm channel is configured on the server (Admin Paneli > Sunucu > Alarm E-postası); alert not sent." >&2
    exit 1
  fi
  if (( status != 0 )); then
    echo "Alert $alert_kind for $short could not be delivered; details in ~/deploy-logs/alerts.log on the server." >&2
    exit 1
  fi
  : > "$alert_dir/$alert_kind-$revision"
  echo "Alert $alert_kind for $short sent through the server's alarm channels."
  exit 0
}
[[ -z "$alert_kind" ]] || send_failure_alert
last_success_file="$log_dir/.last-success"
hold_file="$log_dir/.hold"

# The deployment child inherits this descriptor, so the lock outlives the SSH session.
exec 9>"$log_dir/.lock"
flock -w 3600 9 || { echo "Another deployment is still running." >&2; exit 75; }

cd "$repository_root"
# The explicit refspec updates origin/main even where the clone's fetch configuration would not.
git fetch --quiet origin +refs/heads/main:refs/remotes/origin/main
git cat-file -e "$revision^{commit}" 2>/dev/null || { echo "Revision $revision is not on origin/main." >&2; exit 1; }
# Being in the object store is not enough: a commit pushed to another branch, or dropped from main by a force-push, is
# still there. Only a revision that main currently contains is deployed.
git merge-base --is-ancestor "$revision" refs/remotes/origin/main || { echo "Revision $revision is not on origin/main." >&2; exit 1; }

is_ancestor_or_equal() { git merge-base --is-ancestor "$1" "$2" 2>/dev/null; }

hold=""
[[ ! -s "$hold_file" ]] || hold="$(head -c 40 -- "$hold_file")"
if [[ -n "$hold" ]] && is_ancestor_or_equal "$revision" "$hold"; then
  # "::warning::" is shown as an annotation on the GitHub Actions run.
  echo "::warning::Revision $revision is held after a rollback of $hold; push a newer commit (or remove $hold_file) to deploy again."
  exit 0
fi

last_success=""
[[ ! -s "$last_success_file" ]] || last_success="$(head -c 40 -- "$last_success_file")"
if [[ "$redeploy" == false && -n "$last_success" ]] && is_ancestor_or_equal "$revision" "$last_success"; then
  echo "Revision $revision is already live: the last verified deploy ($last_success) contains it."
  exit 0
fi

if [[ "$(git rev-parse HEAD)" != "$revision" ]]; then
  if is_ancestor_or_equal "$revision" HEAD; then
    if [[ -z "$last_success" ]]; then
      # No record yet (first run after this script was installed): keep the old rule.
      echo "Revision $revision is already contained in the checked-out history (no .last-success record yet)."
      exit 0
    fi
    echo "Revision $revision is older than the checked-out $(git rev-parse --short=12 HEAD), whose deploy did not finish verified (last verified: ${last_success:0:12})." >&2
    echo "Fix forward with a new commit, or restore service with deploy/scripts/rollback.sh (docs/RUNBOOK-GERI-ALMA.md)." >&2
    exit 1
  fi
  git merge --ff-only "$revision"
fi

# The Actions log is public, the log file on this server is not: what PostgreSQL and Npgsql quote from a row (the migration
# rehearsal restores live data; a failing row is named in DETAIL, CONTEXT, STATEMENT and in quotes after some errors) is
# masked in the copy that is streamed. A quoted value can hold line breaks (an address, a statement), so after a masked value
# every line is masked too until one starts like a log line known here (log_line): an unknown line is hidden, never shown.
# The full text stays in $log_file.
mask_row_data() {
  local note='[masked; see the log file on the server]' log_line
  # GitHub commands; pg_restore; PostgreSQL's message fields and its server log; .NET's log, stack trace and Npgsql's
  # exception fields; the deploy scripts' own lines.
  log_line='::(warning|error|notice|group|endgroup)|pg_restore: |(ERROR|FATAL|PANIC|WARNING|NOTICE|LOG|HINT|DETAIL|CONTEXT|STATEMENT|QUERY|LOCATION): '
  log_line+='|[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9:.]{8,} [A-Z]+ \[[0-9]+\] |(trce|dbug|info|warn|fail|crit): [A-Za-z]|   at [A-Za-z_][^ ]*\(|   --- End of|Npgsql\.|System\.| ---> |  Exception data:'
  log_line+='|    (Severity|InvariantSeverity|SqlState|MessageText|Detail|Hint|Position|InternalPosition|InternalQuery|Where|SchemaName|TableName|ColumnName|DataTypeName|ConstraintName|File|Line|Routine): '
  log_line+='|Restore drill[: ]|Migration (rehearsal|container)|Migrations changed|Database migration|migrate state: |prova: |Release |Deploy |Automatic |Rolling back|Rollback |Fast deploy|Backup |See docs'
  # The hold space is the state: "m" while the lines of a masked value go on.
  sed -u -E \
    -e "/^($log_line)/{x;s/.*//;x;t known" -e '}' \
    -e "x;/^m/{x;s/.*/$note/;b" -e '};x' \
    -e ':known' \
    -e "s/(DETAIL|CONTEXT|STATEMENT|QUERY):( .*)?\$/\\1: $note/;t mark" \
    -e "s/^([[:space:]]*(Detail|Where|InternalQuery|Internal Query)):( .*)?\$/\\1: $note/;t mark" \
    -e 's/((ERROR|FATAL|MessageText|[0-9A-Z]{5}): +[^"]*: )".*/\1"[masked]"/;t mark' \
    -e 's/((ERROR|FATAL|MessageText|[0-9A-Z]{5}): +value )".*"/\1"[masked]"/;t mark' \
    -e b -e ':mark' -e 'x;s/.*/m/;x'
}

log_file="$log_dir/deploy-$(date -u +%Y%m%dT%H%M%SZ)-${revision:0:12}.log"
# The file is there before its reader: a deploy that ended before tail first saw the file was streamed as nothing.
: >"$log_file"
DEPLOY_REVISION="$revision" bash deploy/scripts/fast-deploy.sh >"$log_file" 2>&1 &
deploy_pid=$!
tail --lines=+1 --follow=name --retry --pid="$deploy_pid" -- "$log_file" | mask_row_data &
# The filter's pid: it ends after tail has ended and everything was passed on.
tail_pid=$!

status=0
wait "$deploy_pid" || status=$?
wait "$tail_pid" || true

if (( status == 0 )); then
  # fast-deploy.sh records .last-success itself; a verified newer release lifts a rollback hold.
  if [[ -n "$hold" ]] && ! is_ancestor_or_equal "$revision" "$hold"; then
    rm -f -- "$hold_file"
    echo "Rollback hold on ${hold:0:12} lifted by the verified deploy of ${revision:0:12}."
  fi
fi

find "$log_dir" -name 'deploy-*.log' -mtime +30 -delete
echo "Deployment of $revision finished with exit code $status; log: $log_file"
exit "$status"
