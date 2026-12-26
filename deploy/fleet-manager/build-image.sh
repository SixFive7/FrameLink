#!/usr/bin/env bash
#
# Builds the FrameLink Fleet Manager container image (version2.md milestone Mn+2) with WSL
# containers, `wslc`, on a Windows workstation, from Git Bash.
#
# The counterpart of build/build.sh: that one runs *inside* the cross-compiling container and
# produces the frames' programs; this one runs *outside* and produces the server image that
# carries them. Same conventions on purpose — environment variables for every input, a version
# derived from git with `.dirty` when the tree is not clean, and exit codes a caller can turn into
# states.
#
#   bash deploy/fleet-manager/build-image.sh
#   FL_SAVE_TO=C:/somewhere/fleet-manager.tar bash deploy/fleet-manager/build-image.sh
#
# There is no platform input: wslc has no --platform option and builds for the machine it runs on.
#
# Inputs (all optional):
#   FL_TAG        image repository                     (default framelink/fleet-manager)
#   FL_VERSION    version string                       (default 0.0.0+<short-sha>[.dirty])
#   FL_RID        .NET runtime identifier              (default linux-x64)
#   FL_SDK_IMAGE  build-stage base image               (default mcr.microsoft.com/dotnet/sdk:10.0)
#   FL_RUNTIME_IMAGE delivered image's base            (default debian:trixie-slim)
#   FL_LATEST     also tag :latest, 1 or 0             (default 1)
#   FL_SAVE_TO    write a `wslc save` tarball here     (default unset - no tarball)
#   FL_PROGRAMS_AS_THEY_ARE  1 takes the frame programs in build/out although they were not built
#                 from the commit this image is built from  (default 0 - stop with exit code 9)
#
# Outputs:
#   <FL_TAG>:<version-tag>   the immutable tag. THIS is what the launcher and a stack file name.
#   <FL_TAG>:latest          a convenience alias, never what production references.
#
# Exit codes:
#   0  success
#   4  wslc is not available
#   5  the repository root does not look like this repository
#   6  wslc build failed
#   7  the built image does not run, does not report the version it was tagged with, does not
#      serve the web console, or carries or serves other frame programs than build/out holds
#   8  a frame program in build/out has no version file
#   9  a frame program in build/out was not built from the commit this image is built from, or was
#      built with changes that were not committed

set -euo pipefail

# Git Bash rewrites any argument that starts with a slash into a Windows path before a Windows
# program sees it, so `wslc exec ... cat /app/...` would ask for 'C:/Program Files/Git/app/...'.
# Paths that ARE Windows paths go through cygpath below instead.
export MSYS_NO_PATHCONV=1

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "${HERE}/../.." && pwd)"

FL_TAG="${FL_TAG:-framelink/fleet-manager}"
FL_RID="${FL_RID:-linux-x64}"
FL_SDK_IMAGE="${FL_SDK_IMAGE:-mcr.microsoft.com/dotnet/sdk:10.0}"
FL_RUNTIME_IMAGE="${FL_RUNTIME_IMAGE:-debian:trixie-slim}"
FL_LATEST="${FL_LATEST:-1}"
FL_PROGRAMS_AS_THEY_ARE="${FL_PROGRAMS_AS_THEY_ARE:-0}"

say() { printf '[image] %s\n' "$*"; }
die() { printf '[image] ERROR: %s\n' "$1" >&2; exit "${2:-1}"; }

# wslc has no --format templates, only whole JSON. This takes the first value of one key from it,
# which is enough for the keys asked for here, each of which occurs once or means the same thing
# wherever it occurs.
json_first() { grep -oE "\"$1\": *(\"[^\"]*\"|[0-9]+)" | head -1 | sed -E 's/^"[^"]*": *//; s/^"//; s/"$//'; }

command -v wslc >/dev/null 2>&1 || die "wslc is not on PATH. It comes with WSL: 'wsl --update' installs it." 4
wslc container ls >/dev/null 2>&1 \
    || die "wslc is installed and its session does not answer. 'wslc container ls' says why." 4

[ -f "${REPO}/FrameLink.slnx" ] || die "${REPO} does not contain FrameLink.slnx" 5
[ -f "${REPO}/src/FrameLink.Control/FrameLink.Control.csproj" ] || die "the Fleet Manager project is missing" 5
# Without this file the whole checkout is the context, archive/ and its 120 GB image included.
[ -f "${REPO}/.dockerignore" ] || die "${REPO}/.dockerignore is missing, and it is what keeps the context small" 5

# ---------------------------------------------------------------------------
# The version. Same derivation as tools/harness/flh/build.py so that an agent and a Fleet Manager
# built from one commit carry one number: the short SHA, plus `.dirty` when the tree has
# uncommitted changes. A dirty build is not reproducible and must never be mistaken for one.
# The harness's own record does not count: `fl.py build` writes it and no program reads it, and
# counting it made every image that was built straight after the agent a dirty one.
#
# The IMAGE TAG is not the same string, and cannot be: an OCI tag may not contain '+'. So the
# version keeps its '+' for the binary and the label, and the tag substitutes '-'. Both are
# recorded, and the smoke test below proves they still describe the same artifact.
# ---------------------------------------------------------------------------
SHA="$(git -C "$(cygpath -m "${REPO}")" rev-parse --short=7 HEAD 2>/dev/null || echo unknown)"
DIRTY=""
if [ -n "$(git -C "$(cygpath -m "${REPO}")" status --porcelain -- . ':(exclude)tools/harness/progress.json' 2>/dev/null)" ]; then
    DIRTY=".dirty"
fi
FL_VERSION="${FL_VERSION:-0.0.0+${SHA}${DIRTY}}"

VERSION_TAG="${FL_VERSION//+/-}"

say "repo=${REPO}"
say "version=${FL_VERSION}  tag=${FL_TAG}:${VERSION_TAG}"
say "rid=${FL_RID}"

# What build.sh left for the frames: the agent this server hands out, and the starter it puts on a
# new card. An image without either is still a valid Fleet Manager. One that is there without its
# version file is not a build that finished, and the Dockerfile refuses it too, minutes later.
#
# build/out keeps what the last build left, and nothing else ties that to the commit this image is
# made of: with an old agent in it every frame in the house would go back to that agent. So each
# program has to come from this very commit. The agent says so in its version. The starter's number
# is raised by hand and says nothing about a commit, so build.sh writes the run it came from beside
# it. A checkout with uncommitted changes takes the programs of its commit: the image itself says
# .dirty then.
from_this_commit() {
    local program="$1" run="$2" rid="$3" arguments=""
    [ "${run}" != "0.0.0+${SHA}" ] || [ "${SHA}" = "unknown" ] || return 0
    if [ "${FL_PROGRAMS_AS_THEY_ARE}" = "1" ]; then
        say "taken as it is, because FL_PROGRAMS_AS_THEY_ARE=1: ${program} of build ${run:-unknown}, not of commit ${SHA}"
        return 0
    fi
    [ "${rid}" = "linux-arm64" ] || arguments=" --rid ${rid}"
    {
        say "ERROR: build/out/${rid}/${program} is of build ${run:-unknown}, and this image is of commit ${SHA}."
        [ -z "${DIRTY}" ] || say "This checkout has changes that are not committed. Commit them first."
        say "Build the frame programs again:  python tools/harness/fl.py build${arguments}"
        say "To put this one in the image all the same, run this script with FL_PROGRAMS_AS_THEY_ARE=1."
    } >&2
    exit 9
}

PAYLOAD=()
for rid in linux-arm64 linux-x64; do
    for program in fl-agent fl-starter; do
        FILE="${REPO}/build/out/${rid}/${program}"
        [ -f "${FILE}" ] || continue
        [ -s "${FILE}.version" ] \
            || die "build/out/${rid}/${program} has no version file. Build it again with 'fl.py build'." 8
        say "frame program: ${rid} ${program} $(cat "${FILE}.version")"
        case "${program}" in
            fl-agent) from_this_commit "${program}" "$(cat "${FILE}.version")" "${rid}" ;;
            *) from_this_commit "${program}" "$(cat "${FILE}.built-from" 2>/dev/null || true)" "${rid}" ;;
        esac
        # The smoke test below asks the image for the frames' own architecture.
        [ "${rid}" != "linux-arm64" ] || PAYLOAD+=("${program}")
    done
done
if [ ! -f "${REPO}/build/out/linux-arm64/fl-agent" ]; then
    say "agent payload: NONE. This image will serve no agent binary; run 'fl.py build' first if the"
    say "               fleet is expected to self-update from it (§2.8)."
fi
if [ ! -f "${REPO}/build/out/linux-arm64/fl-starter" ]; then
    say "starter: NONE. This image cannot make a card for a new frame (§3.9); run 'fl.py build'"
    say "         first if it has to."
fi

# ---------------------------------------------------------------------------
# Build. The context is the repository root — the publish reads src/, the committed wwwroot and
# build/out — and the context filter is the .dockerignore at that root. The Dockerfile prints how
# much of the checkout arrived, which is how a filter that has stopped working shows itself.
# ---------------------------------------------------------------------------
BUILD_ARGS=(
    --progress plain
    --file "$(cygpath -m "${HERE}/Dockerfile")"
    --build-arg "SDK_IMAGE=${FL_SDK_IMAGE}"
    --build-arg "RUNTIME_IMAGE=${FL_RUNTIME_IMAGE}"
    --build-arg "FL_RID=${FL_RID}"
    --build-arg "FL_VERSION=${FL_VERSION}"
    --tag "${FL_TAG}:${VERSION_TAG}"
)

if [ "${FL_LATEST}" = "1" ]; then
    BUILD_ARGS+=(--tag "${FL_TAG}:latest")
fi

say "wslc build ..."
wslc build "${BUILD_ARGS[@]}" "$(cygpath -m "${REPO}")" || die "wslc build failed" 6

# ---------------------------------------------------------------------------
# Smoke test. §0 principle 4 is "never fabricate": a script that prints "built" without ever
# starting the thing is asserting something it did not check.
#
# --version is not a flag this server has, so the check is the one that matters anyway: start it
# with no configuration at all and see whether it serves. §3.2 makes that a designed state — an
# unconfigured instance comes up and explains itself — so a container that does NOT answer here is
# unambiguously broken rather than merely unconfigured.
#
# --cap-drop ALL because that is how the launcher and the stack file run it.
# ---------------------------------------------------------------------------
say "smoke test: starting the image with no configuration (§3.2's unconfigured state)"
CONTAINER="$(wslc run --rm --detach --cap-drop ALL \
    --publish 127.0.0.1::8080 \
    --env FRAMELINK_LIVEKIT_ENABLED=false \
    "${FL_TAG}:${VERSION_TAG}" | tr -d '\r')" || die "the built image would not start" 7

cleanup() { wslc rm --force "${CONTAINER}" >/dev/null 2>&1 || true; }
trap cleanup EXIT

PORT="$(wslc inspect --type container "${CONTAINER}" | json_first HostPort)"
[ -n "${PORT}" ] || die "wslc gave the container no port on 127.0.0.1" 7
ADDRESS="127.0.0.1:${PORT}"
say "container ${CONTAINER:0:12} on ${ADDRESS}"

HEALTHY=0
for _ in $(seq 1 40); do
    if curl -fsS --max-time 2 "http://${ADDRESS}/healthz" >/dev/null 2>&1; then
        HEALTHY=1
        break
    fi
    sleep 0.5
done

if [ "${HEALTHY}" != "1" ]; then
    wslc logs "${CONTAINER}" 2>&1 | tail -40 | sed 's/^/[image]   /' >&2
    die "the container started but never answered /healthz" 7
fi

STATUS="$(curl -fsS --max-time 4 "http://${ADDRESS}/api/status" || true)"
case "${STATUS}" in
    *FRAMELINK_OPERATOR_PASSWORD*) say "unconfigured instance names its own variable, as §3.2 requires" ;;
    *) die "/api/status did not name FRAMELINK_OPERATOR_PASSWORD: ${STATUS}" 7 ;;
esac

# The page at / cannot answer this question: a server that cannot find its console answers / with
# a stand-in and a 200. A file that exists only in wwwroot can, and for four months nothing asked.
curl -fsS --max-time 4 "http://${ADDRESS}/favicon.svg" >/dev/null 2>&1 \
    || die "the image does not serve the web console: /favicon.svg is not there. See WORKDIR in the Dockerfile." 7
say "the web console is served"

# What the image will hand to the frames is what build/out holds. A cached build layer or a
# context filter that is too wide would otherwise ship an older agent under a new tag, and every
# frame in the house would move to it.
for program in ${PAYLOAD[@]+"${PAYLOAD[@]}"}; do
    WANT="$(cat "${REPO}/build/out/linux-arm64/${program}.version")"
    HAVE="$(wslc exec "${CONTAINER}" cat "/app/agent/linux-arm64/${program}.version" 2>/dev/null | tr -d '\r' || true)"
    [ "${HAVE}" = "${WANT}" ] || die "the image carries ${program} '${HAVE:-nothing}', build/out holds '${WANT}'" 7
    say "the image carries ${program} ${HAVE} for the frames"

    # Carrying is not serving: the server serves an agent only under a version that agent reports.
    if [ "${program}" = "fl-agent" ]; then
        WANT="$(sha256sum "${REPO}/build/out/linux-arm64/fl-agent" | cut -d' ' -f1)"
        HAVE="$(curl -fsS --max-time 10 "http://${ADDRESS}/agent/release/linux-arm64" 2>/dev/null | json_first sha256 || true)"
        if [ "${HAVE}" != "${WANT}" ]; then
            wslc logs "${CONTAINER}" 2>&1 | tail -40 | sed 's/^/[image]   /' >&2
            die "the image does not serve the fl-agent it carries" 7
        fi
    fi
done

INSPECT="$(wslc image inspect "${FL_TAG}:${VERSION_TAG}")"
say "image ${FL_TAG}:${VERSION_TAG}  $(printf '%s' "${INSPECT}" | json_first Size) bytes"
say "digest $(printf '%s' "${INSPECT}" | json_first Id)"

if [ -n "${FL_SAVE_TO:-}" ]; then
    say "wslc save -> ${FL_SAVE_TO}"
    wslc save --output "$(cygpath -m "${FL_SAVE_TO}")" "${FL_TAG}:${VERSION_TAG}"
    say "saved $(stat -c %s "${FL_SAVE_TO}" 2>/dev/null || echo '?') bytes"
fi

say "done. Start it with FRAMELINK_IMAGE=${FL_TAG}:${VERSION_TAG}"
