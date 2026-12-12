#!/bin/sh
# Creates the share buckets and the 7-day expiry of telegram-media (#399). Like
# deploy/comms-seaweedfs/init-bucket.sh: no keys, and the shared network namespace reaches only the
# loopback master and filer. Every step is safe to repeat.
set -eu
listing=$(printf 's3.bucket.list\n' | weed shell -master=127.0.0.1:9333 -filer=127.0.0.1:8888)
for bucket in share telegram-media; do
  case "$listing" in
    *"  $bucket$(printf '\t')"*) ;;
    *) printf 's3.bucket.create -name=%s\n' "$bucket" | weed shell -master=127.0.0.1:9333 -filer=127.0.0.1:8888 ;;
  esac
done
printf 'fs.configure -locationPrefix=/buckets/telegram-media/ -ttl=7d -apply\n' | weed shell -master=127.0.0.1:9333 -filer=127.0.0.1:8888
