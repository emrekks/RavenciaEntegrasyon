#!/usr/bin/env bash
# Helper of BackupChainEndToEndTests: stands in for deploy/backup/restore-drill.sh (which boots a whole stack in Docker) at
# the one step this test is about: the database dump of the downloaded, decrypted set is restored into an empty database
# with the command of docs/RUNBOOK-FELAKET.md ("pg_restore --exit-on-error --no-owner --dbname=..."). Called by
# offsite-drill.sh as: <set> <app image> <secrets root> <drill volume>. The PG* variables and CHAIN_RESTORE_DB name the
# target; FAKE_VOLUMES is the stub docker's volume directory.
set -Eeuo pipefail
set_name="$1"
volume="$4"
dump="$FAKE_VOLUMES/$volume/$set_name/database.dump"
test -s "$dump" || { echo "No database.dump in the drill volume for $set_name." >&2; exit 1; }
pg_restore --exit-on-error --no-owner --dbname="$CHAIN_RESTORE_DB" "$dump"
echo "Restored $set_name into $CHAIN_RESTORE_DB."
