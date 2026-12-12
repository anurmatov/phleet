#!/bin/sh
# The core share store on a fresh install (#399): deploy/comms-seaweedfs/start.sh with the share
# buckets, S3 on 9000 (reached as fleet-minio:9000), and anonymous object reads.
set -eu
access=${MINIO_ACCESS_KEY:-}
secret=${MINIO_SECRET_KEY:-}
signing=${WEED_JWT_FILER_SIGNING_KEY:-}
# Validate before creating an identity or opening any listener. Restricted alphabets also make
# the JSON below safe without an escaping tool in this image.
case "$access" in
  ''|*[!A-Za-z0-9+/=_-]*) printf '%s\n' 'start.sh: MINIO_ACCESS_KEY invalid credential' >&2; exit 1 ;;
esac
if [ "${#access}" -lt 8 ] || [ "${#access}" -gt 128 ]; then
  printf '%s\n' 'start.sh: MINIO_ACCESS_KEY length must be 8..128' >&2; exit 1
fi
case "$secret" in
  ''|*[!A-Za-z0-9+/=_-]*) printf '%s\n' 'start.sh: MINIO_SECRET_KEY invalid credential' >&2; exit 1 ;;
esac
if [ "${#secret}" -lt 8 ] || [ "${#secret}" -gt 128 ]; then
  printf '%s\n' 'start.sh: MINIO_SECRET_KEY length must be 8..128' >&2; exit 1
fi
case "$signing" in
  ''|*[!A-Za-z0-9]*) printf '%s\n' 'start.sh: WEED_JWT_FILER_SIGNING_KEY invalid signing key' >&2; exit 1 ;;
esac
if [ "${#signing}" -lt 32 ] || [ "${#signing}" -gt 128 ]; then
  printf '%s\n' 'start.sh: WEED_JWT_FILER_SIGNING_KEY length must be 32..128' >&2; exit 1
fi
umask 077
identity=/tmp/fleet-share-identity.json
# The keys read, write and list both buckets. Without a signature only an object GET is allowed:
# no anonymous upload, delete or listing.
printf '{"identities":[{"name":"fleet_share","credentials":[{"accessKey":"%s","secretKey":"%s"}],"actions":["Read:share","Write:share","List:share","Read:telegram-media","Write:telegram-media","List:telegram-media"]},{"name":"anonymous","actions":["Read:share","Read:telegram-media"]}]}\n' "$access" "$secret" > "$identity"
# Each bucket is its own collection and expiring objects need volumes of their own, so the volume
# count follows free disk (-volume.max=0) at 1 GiB per volume instead of a fixed 8 at 30 GB.
exec weed server -dir=/data -ip=127.0.0.1 -ip.bind=127.0.0.1 -volume.max=0 -master.volumeSizeLimitMB=1024 -s3 -s3.ip.bind=0.0.0.0 -s3.port=9000 -s3.port.grpc=19000 -s3.port.https=0 -s3.port.iceberg=0 -s3.port.lance=0 -s3.iam=false -s3.iam.config="$identity" -metricsPort=0 -debug=false -sftp=false -webdav=false -iam=false -mq.broker=false -mq.agent=false
