#!/usr/bin/env bash
# Helper of BackupChainEndToEndTests (tests/MarketplaceHub.Application.Tests), installed there as "docker" ahead of PATH so
# the real deploy/backup/offsite-drill.sh runs without Docker. Only the plumbing is replaced: volumes are directories under
# $FAKE_VOLUMES and the copy into the drill volume is a cp. The decryption is NOT faked: the age run of the application
# image is the real age binary with the identity file the drill mounted, so a wrong key or a damaged copy fails as it does
# in production.
set -eu
case "$1" in
  ps) exit 0 ;;
  volume)
    case "$2" in
      inspect) [[ -d "$FAKE_VOLUMES/$3" ]] ;;
      create) mkdir -p "$FAKE_VOLUMES/$3" ;;
      rm) rm -rf -- "${FAKE_VOLUMES:?}/${4:-$3}" ;;
      *) exit 2 ;;
    esac ;;
  run)
    decrypt=false
    [[ "$*" != *"--entrypoint age"* ]] || decrypt=true
    source="" target="" identity=""
    while (($#)); do
      case "$1" in
        -v)
          case "$2" in
            *:/run/age-identity:ro) identity="${2%%:/run/age-identity:ro}" ;;
            *:/source:ro) source="${2%%:/source:ro}" ;;
            *:/backup) target="$FAKE_VOLUMES/${2%%:/backup}" ;;
          esac
          shift 2 ;;
        cp) cp -R "$source/${3#/source/}" "$target/"; exit 0 ;;
        *) shift ;;
      esac
    done
    if [[ "$decrypt" == true && -n "$identity" ]]; then
      exec age --decrypt --identity "$identity"
    fi
    exit 2 ;;
  *) exit 2 ;;
esac
