#!/usr/bin/env bash
#
# Moves an existing FrameLink fleet database into the named volume the workstation's Fleet Manager
# uses (version2.md §3.1, §3.3; docs/15-local-fleet-manager.md step 5). It runs from Git Bash and
# needs WSL containers, `wslc`.
#
# WHY THIS EXISTS AT ALL, RATHER THAN A BIND MOUNT
# ------------------------------------------------
# A Windows folder reaches a Linux container over a file protocol, and SQLite's file locking does
# not cross that boundary. Measured on this workstation, under Docker Desktop: with a process on
# the Windows side holding BEGIN EXCLUSIVE on the database file, a write issued inside the
# container returned 204 in 50 ms, and the two sides then disagreed about the contents — the
# container could read a fleet setting the host could not. That is two writers with no mutual
# exclusion and no error anywhere, against the one file that holds every adopted frame's identity
# binding (§3.3). The measurement was not repeated under wslc, which also mounts Windows folders
# over a file protocol. So the database lives on ext4 inside the virtual machine, and getting an
# existing one in there is this script.
#
# WHAT IT DOES NOT DO
# -------------------
# It never touches the source directory. Not a move, not a rename, not a lock — it opens the
# files for reading and nothing else, so the copy the operator started from is still there
# afterwards and rolling back to `dotnet run` is always possible.
#
# IDEMPOTENCY (§0 principle 1)
# ----------------------------
# Running it a second time is a no-op that says so. A volume that already holds framelink.db is
# left alone and the script exits 0 — because the second run is far more likely to be a repeat of
# a procedure than a request to overwrite a live fleet database with an older copy. FL_FORCE=1
# overwrites deliberately, and even then it takes a timestamped copy inside the volume first.
#
#   bash deploy/fleet-manager/import-database.sh ~/framelink-control-data
#   FL_VOLUME=framelink-data bash deploy/fleet-manager/import-database.sh <dir>
#   FL_FORCE=1 bash deploy/fleet-manager/import-database.sh <dir>
#
# Inputs:
#   $1 / FL_SOURCE   directory holding framelink.db          (required)
#   FL_VOLUME        the named volume                        (default framelink-data)
#   FL_IMAGE         throwaway image used for the copy       (default debian:trixie-slim)
#   FL_FORCE         overwrite an already-populated volume   (default 0)
#
# Exit codes:
#   0  imported, or already imported and left alone
#   4  wslc is not available, or the volume could not be made
#   5  the source directory has no framelink.db
#   6  the source database is still open by a running Fleet Manager
#   7  the copy does not match the source byte for byte

set -euo pipefail

# Git Bash rewrites any argument that looks like a POSIX absolute path into a Windows one before
# the process ever sees it, so `wslc ... ls /data` runs `ls 'C:/Program Files/Git/data'` and
# fails on a path nobody typed. Both variables are read only by the MSYS runtime and are ignored
# everywhere else, which is why they are set unconditionally rather than behind an OS test.
export MSYS_NO_PATHCONV=1
export MSYS2_ARG_CONV_EXCL='*'

FL_VOLUME="${FL_VOLUME:-framelink-data}"
FL_IMAGE="${FL_IMAGE:-debian:trixie-slim}"
FL_FORCE="${FL_FORCE:-0}"
SOURCE="${1:-${FL_SOURCE:-}}"

say() { printf '[import] %s\n' "$*"; }
die() { printf '[import] ERROR: %s\n' "$1" >&2; exit "${2:-1}"; }

command -v wslc >/dev/null 2>&1 || die "wslc is not on PATH. It comes with WSL: 'wsl --update' installs it." 4
wslc container ls >/dev/null 2>&1 \
    || die "wslc is installed and its session does not answer. 'wslc container ls' says why." 4

[ -n "${SOURCE}" ] || die "pass the directory holding framelink.db as the first argument" 5
[ -f "${SOURCE}/framelink.db" ] || die "${SOURCE}/framelink.db does not exist" 5

# A -wal beside the database means SQLite did not close cleanly, which on a live directory means
# the Fleet Manager still has it open. Copying a database and its write-ahead log while a writer
# is mid-transaction produces a set of files that do not agree with each other, and the symptom
# arrives days later as a fleet that has forgotten a frame. Stop the writer first.
if [ -f "${SOURCE}/framelink.db-wal" ] && [ "${FL_FORCE}" != "1" ]; then
    die "${SOURCE}/framelink.db-wal exists, so a Fleet Manager still has this database open. Stop it, wait for the -wal and -shm files to disappear, then run this again. FL_FORCE=1 copies anyway." 6
fi

say "source ${SOURCE}"
say "volume ${FL_VOLUME}"

# Asked first, because `wslc volume create` fails on a volume that is already there.
if ! wslc volume inspect "${FL_VOLUME}" >/dev/null 2>&1; then
    wslc volume create "${FL_VOLUME}" >/dev/null || die "the volume ${FL_VOLUME} could not be created" 4
fi
say "volume ${FL_VOLUME} exists"

EXISTING="$(wslc run --rm --volume "${FL_VOLUME}:/data" "${FL_IMAGE}" \
    sh -c 'if [ -f /data/framelink.db ]; then sha256sum /data/framelink.db | cut -d" " -f1; fi')"

if [ -n "${EXISTING}" ] && [ "${FL_FORCE}" != "1" ]; then
    say "the volume already holds framelink.db (sha256 ${EXISTING})"
    say "nothing to do. FL_FORCE=1 would replace it, keeping a timestamped copy first."
    exit 0
fi

SOURCE_SHA="$(sha256sum "${SOURCE}/framelink.db" | cut -d' ' -f1)"
say "source sha256 ${SOURCE_SHA}"

# The copy travels as a tar stream on stdin rather than through a bind mount. Two reasons, and
# the first is the whole point of this script: a bind mount is the mechanism whose locking does
# not work here, so not creating one at all is better than creating one carefully. The second is
# ordinary Windows friction — Git Bash rewrites a `-v C:\...:/data` argument into a path that does
# not exist, silently, and the container then writes into a directory nobody meant. wslc passes
# standard input through byte for byte, which the checksum below proves again every time.
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
tar -C "${SOURCE}" -cf - framelink.db \
    | wslc run --rm --interactive --volume "${FL_VOLUME}:/data" "${FL_IMAGE}" sh -c '
        set -eu
        if [ -f /data/framelink.db ]; then
            cp -p /data/framelink.db "/data/framelink.db.replaced-'"${STAMP}"'"
            echo "[import] kept the previous database as framelink.db.replaced-'"${STAMP}"'"
        fi
        tar -C /data -xf -
        chown -R 10001:10001 /data
        chmod 0640 /data/framelink.db
    '

# The image runs as uid 10001 and the volume was just written as root, so ownership is asserted
# above rather than hoped for. Verifying the bytes afterwards is what turns "the command did not
# fail" into "the database on the other side is the database that went in".
COPIED="$(wslc run --rm --volume "${FL_VOLUME}:/data" "${FL_IMAGE}" \
    sh -c 'sha256sum /data/framelink.db | cut -d" " -f1')"

[ "${COPIED}" = "${SOURCE_SHA}" ] || die "the copy in the volume is sha256 ${COPIED}, the source is ${SOURCE_SHA}" 7

say "imported sha256 ${COPIED} — byte for byte identical"
wslc run --rm --volume "${FL_VOLUME}:/data" "${FL_IMAGE}" ls -la /data
say "done. The source directory was not modified."
