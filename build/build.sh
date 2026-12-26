#!/usr/bin/env bash
#
# Container-side build of the two programs that run on a frame: the FrameLink Agent, and the
# starter that a card image carries to fetch it (version2.md section 3.9). Runs INSIDE the amd64
# container that build/Dockerfile describes and cross-compiles to linux/arm64 (section 5.2 -
# Native AOT cannot build for Linux from Windows, and building on the mule pollutes the target
# that gets wiped repeatedly).
#
# Invoked by tools/harness/fl.py build, which mounts the repository at /src and an output
# directory at /out:
#
#   wslc run --rm \
#     -v <repo>:/src -v <repo>/build/out:/out \
#     framelink-build:cross-amd64 bash /src/build/build.sh
#
# Inputs (all environment variables, all optional):
#   FL_PROJECT      the agent's project, relative to /src (default src/FrameLink.Agent)
#   FL_RID          runtime identifier                    (default linux-arm64)
#   FL_CONFIG       build configuration                   (default Release)
#   FL_VERSION      the agent's version                   (default 0.0.0-local)
#   FL_RELEASE_URL  url field for agent-release.json      (default /agent/binary/<rid>)
#
# The starter takes no version from here. It has a number of its own in its project file, raised
# by hand when it changes, because a card is only out of date when that number moves.
#
# Outputs in /out:
#   <rid>/fl-agent          the agent, in the layout AgentReleaseCatalog reads
#   <rid>/fl-agent.version  the version sidecar that catalog serves verbatim
#   <rid>/fl-starter        the starter, which the card image generator takes from the same place
#   <rid>/fl-starter.version
#   <rid>/fl-starter.built-from  FL_VERSION of the run that made it. Its own number says nothing
#                       about a commit, and build-image.sh has to know whether this one is old.
#   fl-agent            the agent again, where `fl.py deploy` takes it from
#   fl-agent.dbg        separated debug symbols, and fl-starter.dbg
#   agent-release.json  the FrameLink.Protocol AgentRelease shape (camelCase - see
#                       src/FrameLink.Protocol/ProtocolJson.cs), so the Fleet Manager's
#                       update feed can serve this build without re-deriving anything. The
#                       starter has none: no route serves it and no frame asks for it.
#   publish/<program>/  the raw publish directories, kept for inspection
#
# Exit codes are meaningful, because fl.py turns them into progress-file states:
#   0  success
#   3  a project directory does not exist
#   4  no .csproj found in a project directory
#   5  dotnet publish failed
#   6  publish succeeded but produced no ELF for the architecture that was asked for
#   7  an ELF does not report the version that goes with it
#   8  an ELF still carries debug symbols, so the strip step did not run
#   9  this container has no arm64 cross toolchain

set -euo pipefail

SRC=/src
OUT=/out

FL_PROJECT="${FL_PROJECT:-src/FrameLink.Agent}"
FL_RID="${FL_RID:-linux-arm64}"
FL_CONFIG="${FL_CONFIG:-Release}"
FL_VERSION="${FL_VERSION:-0.0.0-local}"
FL_RELEASE_URL="${FL_RELEASE_URL:-/agent/binary/${FL_RID}}"

say() { printf '[build] %s\n' "$*"; }
die() { printf '[build] ERROR: %s\n' "$1" >&2; exit "${2:-1}"; }

say "arch=$(uname -m) sdk=$(dotnet --version) rid=${FL_RID} config=${FL_CONFIG}"

# ---------------------------------------------------------------------------
# 1. The cross toolchain. Asked before the publish, because without it the compiler works for
#    a minute and the linker then names start files nobody has heard of.
# ---------------------------------------------------------------------------
if [ "${FL_RID}" = "linux-arm64" ] && [ ! -f /usr/aarch64-linux-gnu/lib/Scrt1.o ]; then
    die "this container has no arm64 C library to link against. Build the image from build/Dockerfile and run this script in it." 9
fi
say "clang=$(clang --version 2>/dev/null | head -1)"
command -v readelf >/dev/null 2>&1 || die "readelf is missing, so nothing below can be checked. It is in binutils, which the AOT publish needs too." 9

# ---------------------------------------------------------------------------
# One program, from its project directory to /out/<rid>/. Everything is checked on the publish
# output, so what lands in /out/<rid>/ has passed.
#
#   build_program <project directory> <binary name> [<version>]
#
# Without a version the project's own number is used, and nothing overrides it.
# ---------------------------------------------------------------------------
build_program() {
    local project="$1" name="$2" version="${3:-}"
    local project_dir="${SRC}/${project}" publish_dir="${OUT}/publish/${name}"
    local csproj elf="" candidate machine want_machine suffix sections section carried=""
    local -a version_args=()

    # --- 2. Locate the project. A wrong name or an incomplete checkout must fail with a
    #    diagnosis rather than a stack trace.
    if [ ! -d "${project_dir}" ]; then
        printf '[build] ERROR: project directory %s does not exist.\n' "${project}" >&2
        printf '[build] What /src/src currently holds:\n' >&2
        ls -1 "${SRC}/src" 2>/dev/null | sed 's/^/[build]   /' >&2 || printf '[build]   (no /src/src directory at all)\n' >&2
        exit 3
    fi
    csproj="$(find "${project_dir}" -maxdepth 1 -name '*.csproj' | sort | head -1)"
    [ -n "${csproj}" ] || die "no .csproj in ${project}" 4

    if [ -n "${version}" ]; then
        version_args=(-p:Version="${version%%+*}" -p:InformationalVersion="${version}")
    else
        version="$(dotnet msbuild "${csproj}" -getProperty:Version)"
        [ -n "${version}" ] || die "${csproj} names no Version" 7
    fi
    say "${name}: ${csproj#"${SRC}"/} version ${version}"

    # --- 3. Publish. PublishAot=true implies SelfContained and produces a single ELF.
    #    StripSymbols separates debug info so the deployed artifact stays small - the
    #    binary is what the Fleet Manager serves to every frame (section 2.8), so its byte
    #    count is a fleet-wide bandwidth decision, not a local preference.
    #
    #    --artifacts-path is load-bearing, not tidiness. /src is a bind mount of the
    #    developer's checkout, so without it the container writes its obj/ and bin/ into the
    #    same directories the Windows SDK uses. The two then fight over one
    #    project.assets.json: a Windows-side `dotnet restore` (no RID) overwrites the
    #    container's RID-specific restore, and the next container build fails with
    #    NETSDK1047 "Assets file doesn't have a target for 'net10.0/linux-arm64'". Observed
    #    for real on 2026-08-15 while another workstream was building the same project in
    #    Visual Studio. Redirecting every intermediate and per-project output under /out
    #    gives each toolchain its own tree; /out is build/out, which is gitignored, and
    #    keeping it there (rather than in the container's /tmp) preserves the incremental
    #    cache across runs: 29 s for a repeated build instead of 86 s.
    rm -rf "${publish_dir}"
    mkdir -p "${publish_dir}" "${ARTIFACTS_DIR}"

    dotnet publish "${csproj}" \
        --configuration "${FL_CONFIG}" \
        --runtime "${FL_RID}" \
        --output "${publish_dir}" \
        --artifacts-path "${ARTIFACTS_DIR}" \
        -p:PublishAot=true \
        -p:StripSymbols=true \
        -p:InvariantGlobalization=true \
        ${version_args[@]+"${version_args[@]}"} \
        || die "dotnet publish of ${name} failed" 5

    # --- 4. Identify the ELF. The publish output is named after the assembly, which need
    #    not match the name it gets here, so find the executable rather than assuming.
    for candidate in "${publish_dir}"/*; do
        [ -f "${candidate}" ] || continue
        case "${candidate}" in *.dbg|*.json|*.pdb|*.so) continue ;; esac
        if head -c 4 "${candidate}" | grep -q $'\x7fELF'; then
            elf="${candidate}"
            break
        fi
    done
    [ -n "${elf}" ] || die "publish produced no ELF in ${publish_dir} (contents: $(ls -1 "${publish_dir}" | tr '\n' ' '))" 6

    # Cross-compiling makes the wrong architecture possible: an ELF for this container runs here,
    # passes every check below and does not start on a single frame.
    case "${FL_RID}" in
        linux-arm64) want_machine="AArch64" ;;
        linux-x64)   want_machine="X86-64" ;;
        *)           want_machine="" ;;
    esac
    machine="$(readelf -h "${elf}" | sed -n 's/^ *Machine: *//p')"
    case "${machine}" in
        *"${want_machine}"*) say "${name}: machine=${machine}" ;;
        *) die "asked for ${FL_RID} and publish produced an ELF for ${machine}" 6 ;;
    esac

    # --- 5. The version the binary REPORTS must equal the version the feed ADVERTISES.
    #
    #    section 2.8's updater matches those two strings; it never compares them. So the moment
    #    they differ by even a suffix, every frame downloads the binary it is already
    #    running, swaps it, restarts, and repeats an hour later - fleet wide, forever,
    #    presenting only as "the frames restart every hour".
    #
    #    The SDK is what makes them differ: it appends '.$(SourceRevisionId)' to
    #    InformationalVersion even when the build sets that property explicitly, so
    #    0.0.0+a273b31 ships reporting 0.0.0+a273b31.<40-char-sha>.
    #    Directory.Build.props turns that off repo-wide with
    #    IncludeSourceRevisionInInformationalVersion=false, and this is the check that stops the
    #    property being dropped, narrowed or defeated in silence.
    #
    #    It looks at EVERY version string in the ELF, not only the entry assembly's, and that
    #    breadth is the point. The version is passed with -p:, which is a global property applying
    #    to every project in the graph, and Native AOT links them all into this one file - so a
    #    referenced project that still decorates its own version puts the decorated string right
    #    here, one refactor away from becoming the version the agent reports.
    #
    #    Grepping the binary rather than running it is deliberate: the ELF is arm64 and this
    #    container is amd64, so it cannot run here.
    if ! grep -q -a -F -- "${version}" "${elf}"; then
        printf '[build] ERROR: %s does not carry version %s at all.\n' "${name}" "${version}" >&2
        printf '[build] It would report 0.0.0-unknown or a number nobody gave it.\n' >&2
        exit 7
    fi

    # A fixed-string test rather than a regex built from the version, which contains '+' and '.'
    # and would otherwise need escaping that differs between sed implementations. The SDK appends
    # '.<sha>' when the version already contains '+', and '+<sha>' when it does not. Only the one
    # that applies is looked for: a plain 1.0.0 stands in every binary as the start of 1.0.0.0.
    case "${version}" in *+*) suffix='.' ;; *) suffix='+' ;; esac
    if grep -q -a -F -- "${version}${suffix}" "${elf}"; then
        printf '[build] ERROR: a decorated version string is present in %s.\n' "${name}" >&2
        printf '[build]   advertised: %s\n' "${version}" >&2
        printf '[build]   also found: %s%s...\n' "${version}" "${suffix}" >&2
        printf '[build] This is the hourly-restart bug. Check that Directory.Build.props still sets\n' >&2
        printf '[build] IncludeSourceRevisionInInformationalVersion=false for every project.\n' >&2
        exit 7
    fi
    say "${name}: version verified in ELF: ${version}"

    # --- 6. The binary that ships must actually be stripped.
    #
    #    -p:StripSymbols=true in section 3 is a *request*, and MSBuild's incremental logic
    #    can decide it has already been honoured when it has not. Measured 2026-08-23: an
    #    interrupted build left a week-old fl-agent.dbg in the artifacts tree, the next
    #    build treated the strip as up to date, and this script published a 26,911,736-byte
    #    ELF carrying 2.3 MB of .symtab, 10.0 MB of .strtab and 3.0 MB of .debug_* sections
    #    where a normal one is 10,662,576. Nothing failed and nothing warned - the run's
    #    output was line-for-line what a good build produces - while every frame in the
    #    fleet would have pulled two and a half times the bytes over section 2.8's hourly
    #    feed, from an artifact carrying the full symbol table of a private codebase.
    #
    #    Section names rather than a byte-count ceiling, deliberately. A size threshold is a
    #    guess that needs re-tuning every time the agent legitimately grows, and when it
    #    trips it cannot say what is wrong. Sections are exact: a stripped Native AOT ELF
    #    carries .shstrtab and a .gnu_debuglink naming the separated .dbg, and carries no
    #    .symtab and no .debug_* at all. That is a property of the strip having run, and it
    #    stays true whatever size the agent reaches.
    #
    #    .gnu_debuglink is reported rather than required. Its absence would mean the
    #    separation step added no link, which is worth seeing in the transcript; but it is
    #    not what proves the symbols are gone, so refusing a build over it would be refusing
    #    over the wrong fact.
    sections="$(readelf -S -W "${elf}")"
    carried=""
    for section in .symtab .strtab .debug_info .debug_line .debug_str .debug_abbrev; do
        if printf '%s' "${sections}" | grep -qE "[[:space:]]${section}[[:space:]]"; then
            carried="${carried} ${section}"
        fi
    done

    if [ -n "${carried}" ]; then
        {
            echo "[build] ERROR: the published ${name} still carries debug symbols:${carried}"
            echo "[build]   ${name} is $(stat -c %s "${elf}") bytes."
            echo "[build] StripSymbols was requested and MSBuild decided it was already satisfied."
            echo "[build] The known cause is a stale .dbg from an interrupted build, which makes the"
            echo "[build] strip target look up to date. Every .dbg under /out, oldest first:"
            find "${OUT}" -name '*.dbg' -printf '[build]   %TY-%Tm-%Td %TH:%TM %10s  %p\n' 2>/dev/null | sort
            echo "[build] Delete the stale ones and build again. fl.py build re-uses ${ARTIFACTS_DIR}"
            echo "[build] as an incremental cache on purpose, so a stale artifact survives until"
            echo "[build] something removes it."
        } >&2
        exit 8
    fi

    if printf '%s' "${sections}" | grep -qE '[[:space:]]\.gnu_debuglink[[:space:]]'; then
        say "${name}: symbols stripped: no .symtab, no .debug_*, .gnu_debuglink present"
    else
        say "${name}: symbols stripped: no .symtab, no .debug_*, but no .gnu_debuglink either"
    fi

    # --- 7. Put it where the Fleet Manager's catalog looks: <rid>/<name>, with the .version
    #    sidecar it reads the version from. Without both, a Fleet Manager pointed at build/out
    #    serves nothing for this build, and a program whose own version is not the one in that
    #    file it does not serve either (decision 105).
    install -d "${OUT}/${FL_RID}"
    install -m 0755 "${elf}" "${OUT}/${FL_RID}/${name}"
    printf '%s' "${version}" > "${OUT}/${FL_RID}/${name}.version"
    if [ -f "${elf}.dbg" ]; then
        install -m 0644 "${elf}.dbg" "${OUT}/${name}.dbg"
    fi

    say "${name}: $(stat -c %s "${elf}") bytes, and the shared libraries it needs on the frame:"
    readelf -d "${elf}" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/[build]   \1/p'
}

ARTIFACTS_DIR="${OUT}/artifacts"

build_program "${FL_PROJECT}" fl-agent "${FL_VERSION}"
build_program src/FrameLink.Starter fl-starter
printf '%s' "${FL_VERSION}" > "${OUT}/${FL_RID}/fl-starter.built-from"

# ---------------------------------------------------------------------------
# 8. Emit the update-feed metadata for the agent. Shape is frozen by
#    src/FrameLink.Protocol/AgentRelease.cs; naming is camelCase, pinned in
#    ProtocolJson.cs. SizeBytes exists so a truncated download fails before
#    hashing, which is why both are emitted here rather than computed later.
# ---------------------------------------------------------------------------
install -m 0755 "${OUT}/${FL_RID}/fl-agent" "${OUT}/fl-agent"
SHA256="$(sha256sum "${OUT}/fl-agent" | cut -d' ' -f1)"
SIZE="$(stat -c %s "${OUT}/fl-agent")"

cat > "${OUT}/agent-release.json" << JSON
{
  "version": "${FL_VERSION}",
  "runtimeIdentifier": "${FL_RID}",
  "sha256": "${SHA256}",
  "sizeBytes": ${SIZE},
  "url": "${FL_RELEASE_URL}"
}
JSON

say "binary=fl-agent sizeBytes=${SIZE} sha256=${SHA256}"
say "done"
