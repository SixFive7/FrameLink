#!/usr/bin/env bash
#
# Asks a running Fleet Manager for a card image for a new frame (version2.md §3.9;
# docs/15-local-fleet-manager.md step 11), waits for it, and saves it as a file that any card
# writer accepts. The web console has no page for this yet, so this calls the console's own API.
#
# It writes no card and touches no disk but the file it names. The image holds Raspberry Pi OS, a
# small starter that fetches the agent from this Fleet Manager at the frame's first start, and
# this server's address. It holds no secret: a frame makes its own key, and waits in the console
# until somebody adopts it.
#
#   bash deploy/fleet-manager/make-card-image.sh
#
# Inputs:
#   FRAMELINK_OPERATOR_PASSWORD   to sign in with; never an argument, never printed   (required)
#   FL_SERVER       the Fleet Manager to ask           (default http://127.0.0.1:5199)
#   FL_CONTROL_URL  the address the new frame will dial, written into the image, without a path
#                                                      (default http://10.20.30.200:5199/)
#   FL_SAVE_TO      the file to save                   (default ~/framelink-card.img)
#
# Exit codes:
#   0  the image is saved, and its checksum is the one the Fleet Manager gave
#   2  no password in this window
#   5  the Fleet Manager does not answer, or refuses the password
#   6  the image was not made; the reason is printed
#   7  the saved file is not the image that was made

set -euo pipefail

FL_SERVER="${FL_SERVER:-http://127.0.0.1:5199}"
FL_CONTROL_URL="${FL_CONTROL_URL:-http://10.20.30.200:5199/}"
FL_SAVE_TO="${FL_SAVE_TO:-${HOME}/framelink-card.img}"

say() { printf '[card] %s\n' "$*"; }
die() { printf '[card] ERROR: %s\n' "$1" >&2; exit "${2:-1}"; }
# The first value of one key in the server's compact JSON.
json_first() { grep -oE "\"$1\":(\"([^\"\\]|\\\\.)*\"|[0-9]+)" | head -1 | sed -E 's/^"[^"]*"://; s/^"//; s/"$//'; }

[ -n "${FRAMELINK_OPERATOR_PASSWORD:-}" ] || die "FRAMELINK_OPERATOR_PASSWORD is not set in this window" 2

# The session is a login, so it lives in a temporary file that goes away with this script.
SESSION="$(mktemp)"
trap 'rm -f "${SESSION}"' EXIT

# The password goes in on standard input, so it is in no process list. The two characters JSON
# gives a meaning to are escaped.
printf '{"password":"%s"}' "$(printf '%s' "${FRAMELINK_OPERATOR_PASSWORD}" | sed 's/[\\"]/\\&/g')" \
    | curl -fsS --max-time 20 --output /dev/null --cookie-jar "${SESSION}" \
        --header 'Content-Type: application/json' --data-binary @- "${FL_SERVER}/api/session" \
    || die "${FL_SERVER} does not answer, or refuses the password" 5
say "signed in at ${FL_SERVER}"

STARTED="$(curl -sS --max-time 20 --cookie "${SESSION}" --header 'Content-Type: application/json' \
    --data "{\"controlUrl\":\"${FL_CONTROL_URL}\"}" "${FL_SERVER}/api/image")"
case "${STARTED}" in
    *'"state":'*) say "making an image for a frame that dials ${FL_CONTROL_URL}" ;;
    *) die "$(printf '%s' "${STARTED}" | json_first detail)" 6 ;;
esac

STEP=""
while :; do
    STATUS="$(curl -fsS --max-time 20 --cookie "${SESSION}" "${FL_SERVER}/api/image")" \
        || die "the Fleet Manager stopped answering while it made the image" 6
    NOW="$(printf '%s' "${STATUS}" | json_first step)"
    [ "${NOW}" = "${STEP}" ] || say "  ${NOW}"
    STEP="${NOW}"
    [ "$(printf '%s' "${STATUS}" | json_first state)" = "Running" ] || break
    sleep 1
done
[ "$(printf '%s' "${STATUS}" | json_first state)" = "Succeeded" ] || die "$(printf '%s' "${STATUS}" | json_first problem)" 6

# Everything about the finished image follows this key; the base image has fields of the same name.
ARTIFACT="${STATUS#*\"artifact\":}"
WANT="$(printf '%s' "${ARTIFACT}" | json_first sha256)"
say "made, with starter $(printf '%s' "${ARTIFACT}" | json_first starterVersion)"

say "saving to ${FL_SAVE_TO}"
curl -fsS --cookie "${SESSION}" --output "${FL_SAVE_TO}.partial" "${FL_SERVER}/api/image/artifact" \
    || die "the download broke off; run this again" 7
HAVE="$(sha256sum "${FL_SAVE_TO}.partial" | cut -d' ' -f1)"
[ "${HAVE}" = "${WANT}" ] || die "the saved file has checksum ${HAVE}, and the image ${WANT}" 7
mv "${FL_SAVE_TO}.partial" "${FL_SAVE_TO}"
say "saved $(stat -c %s "${FL_SAVE_TO}") bytes, sha256 ${HAVE}"
say "done. Write it to a card of 4 GB or more with Raspberry Pi Imager, as a custom image."
