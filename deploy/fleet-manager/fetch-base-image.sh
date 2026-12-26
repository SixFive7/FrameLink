#!/usr/bin/env bash
#
# Puts the Raspberry Pi OS image that card images are made from into the volume the Fleet Manager
# keeps card images in (version2.md §3.9; docs/15-local-fleet-manager.md step 11). It runs from
# Git Bash and needs WSL containers, `wslc`.
#
# The Fleet Manager does not download this itself. It names the file it misses, checks what it is
# given against a pinned checksum, and refuses anything else. This script reads that same pin from
# the source, so the two cannot disagree, and does the download in a throwaway container, because
# the Fleet Manager's own image has no xz.
#
# Running it a second time checks the file that is there and changes nothing.
#
#   bash deploy/fleet-manager/fetch-base-image.sh
#   FL_VOLUME=framelink-images-rehearsal bash deploy/fleet-manager/fetch-base-image.sh
#
# Inputs:
#   FL_VOLUME   the named volume                    (default framelink-images)
#   FL_IMAGE    throwaway image used for the job    (default debian:trixie-slim)
#
# Exit codes:
#   0  the pinned image is in the volume
#   4  wslc is not available, or the volume could not be made
#   5  the pin could not be read from the source
#   6  the download failed, or a checksum did not match

set -euo pipefail

# See import-database.sh: Git Bash would rewrite the paths meant for the container.
export MSYS_NO_PATHCONV=1

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PIN="${REPO}/src/FrameLink.Control/Imaging/BaseImagePin.cs"
FL_VOLUME="${FL_VOLUME:-framelink-images}"
FL_IMAGE="${FL_IMAGE:-debian:trixie-slim}"

say() { printf '[base] %s\n' "$*"; }
die() { printf '[base] ERROR: %s\n' "$1" >&2; exit "${2:-1}"; }

command -v wslc >/dev/null 2>&1 || die "wslc is not on PATH. It comes with WSL: 'wsl --update' installs it." 4
wslc container ls >/dev/null 2>&1 \
    || die "wslc is installed and its session does not answer. 'wslc container ls' says why." 4

pinned() { sed -n "s/^ *$1 = \"\([^\"]*\)\",\$/\1/p" "${PIN}" | head -1; }
IMAGE_FILE="$(pinned ImageFileName)"
IMAGE_SHA="$(pinned ImageSha256)"
ARCHIVE_FILE="$(pinned ArchiveFileName)"
ARCHIVE_SHA="$(pinned ArchiveSha256)"
ARCHIVE_URL="$(tr -d '\n' < "${PIN}" | sed -nE 's/.*ArchiveUrl = new Uri\( *"([^"]*)" *\+ *"([^"]*)"\).*/\1\2/p')"
for value in "${IMAGE_FILE}" "${IMAGE_SHA}" "${ARCHIVE_FILE}" "${ARCHIVE_SHA}" "${ARCHIVE_URL}"; do
    [ -n "${value}" ] || die "the pin in ${PIN} has another shape than this script reads" 5
done

say "volume ${FL_VOLUME}"
say "image  ${IMAGE_FILE}"
if ! wslc volume inspect "${FL_VOLUME}" >/dev/null 2>&1; then
    wslc volume create "${FL_VOLUME}" >/dev/null || die "the volume ${FL_VOLUME} could not be created" 4
fi

# The archive is checked before it is unpacked and the image after it, and only a checked image
# gets its final name. 10001 is the user the Fleet Manager runs as; it writes its own files beside
# this one.
wslc run --rm --volume "${FL_VOLUME}:/images" \
    --env "IMAGE_FILE=${IMAGE_FILE}" --env "IMAGE_SHA=${IMAGE_SHA}" \
    --env "ARCHIVE_FILE=${ARCHIVE_FILE}" --env "ARCHIVE_SHA=${ARCHIVE_SHA}" --env "ARCHIVE_URL=${ARCHIVE_URL}" \
    "${FL_IMAGE}" bash -euo pipefail -c '
        cd /images
        if [ -f "${IMAGE_FILE}" ] && echo "${IMAGE_SHA}  ${IMAGE_FILE}" | sha256sum --check --status; then
            echo "[base] it is already there, and it is the pinned one. Nothing to do."
            exit 0
        fi
        apt-get update -qq >/dev/null
        apt-get install -y -qq --no-install-recommends ca-certificates curl xz-utils >/dev/null 2>&1
        echo "[base] downloading ${ARCHIVE_URL}"
        curl -fsSL --retry 3 -o "${ARCHIVE_FILE}" "${ARCHIVE_URL}"
        echo "${ARCHIVE_SHA}  ${ARCHIVE_FILE}" | sha256sum --check
        xz --decompress --stdout "${ARCHIVE_FILE}" > "${IMAGE_FILE}.partial"
        echo "${IMAGE_SHA}  ${IMAGE_FILE}.partial" | sha256sum --check
        mv "${IMAGE_FILE}.partial" "${IMAGE_FILE}"
        rm "${ARCHIVE_FILE}"
        chown 10001:10001 /images "${IMAGE_FILE}"
        chmod 0750 /images
        ls -ln /images
    ' || die "the image is not in the volume. A checksum that does not match means the file is not the one that was reviewed." 6

say "done. The Fleet Manager can generate card images from it."
