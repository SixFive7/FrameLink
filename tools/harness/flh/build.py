"""Workstation side of the build path - version2.md section 5.2.

Native AOT cannot build for Linux from Windows and building on the mule pollutes the target
that gets wiped repeatedly, so the binaries are produced inside a Linux container on the
workstation, run by WSL containers (``wslc``). The container is amd64, like the workstation,
and cross-compiles to linux/arm64. This module drives that container; ``build/build.sh`` is
what runs inside it, and ``build/Dockerfile`` describes the toolchain.

Two programs, one run
---------------------
One run makes the agent and the starter that a generated card carries to fetch it. Both land in
``build/out/<rid>/``, each with its version beside it, and ``deploy/fleet-manager/Dockerfile``
takes them from there into the Fleet Manager image. The harness itself installs only the agent;
the starter reaches a frame on its card and in no other way.

Why the harness calls wslc.exe directly rather than through a shell
-------------------------------------------------------------------
Git Bash mangles container-absolute paths (``/src/build/build.sh`` becomes a Windows path)
unless ``MSYS_NO_PATHCONV=1`` is set. That translation is done by the MSYS runtime when it
launches a native Windows process, so invoking ``wslc.exe`` from Python with an argument
list never goes near it. ``MSYS_NO_PATHCONV=1`` is set in the child environment anyway, as
insurance for anyone who later wraps this in a shell script.
"""

from __future__ import annotations

import json
import shutil
import subprocess
from pathlib import Path
from typing import Any

from . import progress, ui
from .config import (
    AGENT_PROJECT,
    BINARY_NAME,
    BUILD_IMAGE,
    BUILD_OUT,
    BUILD_SCRIPT_IN_CONTAINER,
    DOCKERFILE,
    NUGET_CACHE_VOLUME,
    PROGRESS_FILE,
    REPO_ROOT,
    RID,
    STARTER_NAME,
    HarnessError,
)

RELEASE_JSON = BUILD_OUT / "agent-release.json"
BINARY_PATH = BUILD_OUT / BINARY_NAME


def _wslc() -> str:
    exe = shutil.which("wslc")
    if not exe:
        raise HarnessError(
            "wslc is not on PATH.",
            exit_code=4,
            remedy="It comes with WSL: `wsl --update` installs it (version2.md section 5.4 item 3).",
        )
    return exe


def _child_env() -> dict[str, str]:
    import os

    env = dict(os.environ)
    env["MSYS_NO_PATHCONV"] = "1"
    return env


def _run(argv: list[str], *, timeout: float, what: str) -> subprocess.CompletedProcess[str]:
    try:
        return subprocess.run(  # noqa: S603 - argv is constructed here, never user text
            argv,
            capture_output=True,
            text=True,
            timeout=timeout,
            env=_child_env(),
            check=False,
        )
    except subprocess.TimeoutExpired as exc:
        raise HarnessError(f"{what} timed out after {timeout:.0f}s", exit_code=6) from exc


def require_wslc() -> str:
    """Fail early and clearly if WSL containers do not answer. Returns the version.

    ``wslc version`` answers without a session, so it says nothing about whether a container can
    run. Listing containers does need one, and starts it when this is the first use since Windows
    came up - which is why the wait is generous.
    """
    wslc = _wslc()
    probe = _run([wslc, "container", "ls", "--quiet"], timeout=240, what="wslc container ls")
    if probe.returncode != 0:
        raise HarnessError(
            f"wslc is installed and does not answer: {(probe.stderr or probe.stdout).strip()[:300]}",
            exit_code=4,
            remedy="`wslc container ls` in an ordinary, non-elevated window shows the same error.",
        )
    return _run([wslc, "version"], timeout=30, what="wslc version").stdout.strip()


def version_string(explicit: str | None = None) -> str:
    """Derive the version stamped into the binary and into ``agent-release.json``.

    ``AgentRelease.Version`` is what the whole fleet converges on, so it has to change
    whenever the code does. Git's short SHA does that for free; ``.dirty`` marks a build
    made from uncommitted changes, which must never be mistaken for a reproducible one. The
    progress file does not count: this harness rewrites it at every call and no program reads it.
    """
    if explicit:
        return explicit
    try:
        sha = subprocess.run(  # noqa: S603
            ["git", "-C", str(REPO_ROOT), "rev-parse", "--short=7", "HEAD"],
            capture_output=True, text=True, timeout=20, check=False,
        )
        dirty = subprocess.run(  # noqa: S603
            ["git", "-C", str(REPO_ROOT), "status", "--porcelain", "--", ".",
             f":(exclude){PROGRESS_FILE.relative_to(REPO_ROOT).as_posix()}"],
            capture_output=True, text=True, timeout=20, check=False,
        )
    except (OSError, subprocess.SubprocessError):
        return "0.0.0+unknown"
    if sha.returncode != 0 or not sha.stdout.strip():
        return "0.0.0+unknown"
    suffix = ".dirty" if dirty.stdout.strip() else ""
    return f"0.0.0+{sha.stdout.strip()}{suffix}"


def ensure_image(*, rebuild: bool = False) -> None:
    """Build the toolchain image if it is not already in the image store.

    Idempotent by construction: a build with an unchanged Dockerfile is a cache hit. The first
    run pulls the base image and pays one apt-get install; every later run is free.
    """
    wslc = _wslc()
    if not rebuild:
        exists = _run([wslc, "image", "inspect", BUILD_IMAGE], timeout=60, what="image inspect")
        if exists.returncode == 0:
            ui.info(f"build image {BUILD_IMAGE} present")
            return

    ui.step(f"Building {BUILD_IMAGE} (the first run installs the arm64 cross toolchain)")
    argv = [
        wslc, "build",
        "--progress", "plain",
        "-t", BUILD_IMAGE,
        "-f", str(DOCKERFILE),
    ]
    if rebuild:
        argv += ["--no-cache", "--pull"]
    result = _run([*argv, str(DOCKERFILE.parent)], timeout=1800, what="wslc build")
    if result.returncode != 0:
        ui.block("wslc build", (result.stdout + result.stderr)[-4000:])
        raise HarnessError(f"wslc build failed (exit {result.returncode})", exit_code=6)
    ui.ok(f"{BUILD_IMAGE} ready")


def _publish(
    *, project: str, rid: str, configuration: str, version: str
) -> subprocess.CompletedProcess[str]:
    """Run build.sh in the toolchain container."""
    argv = [
        _wslc(), "run", "--rm",
        "-v", f"{REPO_ROOT.as_posix()}:/src",
        "-v", f"{BUILD_OUT.as_posix()}:/out",
        "-v", f"{NUGET_CACHE_VOLUME}:/root/.nuget/packages",
        "-e", f"FL_PROJECT={project}",
        "-e", f"FL_RID={rid}",
        "-e", f"FL_CONFIG={configuration}",
        "-e", f"FL_VERSION={version}",
        BUILD_IMAGE,
        "bash", BUILD_SCRIPT_IN_CONTAINER,
    ]
    ui.step(f"Building {project} and {STARTER_NAME} for {rid} in {BUILD_IMAGE}")
    ui.info(f"version {version}")
    return _run(argv, timeout=3600, what="wslc run (build)")


def build(
    *,
    project: str = AGENT_PROJECT,
    rid: str = RID,
    configuration: str = "Release",
    version: str | None = None,
    rebuild_image: bool = False,
) -> dict[str, Any]:
    """Produce the Native AOT agent with its update-feed metadata, and the starter.

    ``project`` and ``version`` are the agent's. Returns the ``AgentRelease``-shaped dict that
    was written to ``build/out/agent-release.json``.
    """
    ui.info(require_wslc())

    project_dir = REPO_ROOT / project
    if not project_dir.is_dir():
        # A missing project gets a diagnosis and a distinct exit code rather than a container
        # round trip that would fail a minute later with the same news. This used to read
        # "the agent project is written by another workstream" - true when the harness landed
        # and false ever since, which is the wrong sentence to hand somebody whose checkout is
        # genuinely incomplete.
        listing = sorted(p.name for p in (REPO_ROOT / "src").glob("*")) if (REPO_ROOT / "src").is_dir() else []
        progress.mark(
            "build-path",
            "blocked",
            detail=f"{project} does not exist; src/ holds {listing or 'nothing'}",
        )
        raise HarnessError(
            f"Project {project} does not exist in this checkout.",
            exit_code=3,
            remedy=(
                f"src/ currently holds: {', '.join(listing) or '(nothing)'}\n"
                "src/FrameLink.Agent is tracked, so an absent one means an incomplete checkout "
                "rather than unwritten code. Point elsewhere with --project if that is deliberate."
            ),
        )

    ensure_image(rebuild=rebuild_image)

    BUILD_OUT.mkdir(parents=True, exist_ok=True)
    # Clear stale metadata first: a failed build must not leave the previous run's
    # agent-release.json sitting there looking current.
    RELEASE_JSON.unlink(missing_ok=True)

    result = _publish(
        project=project,
        rid=rid,
        configuration=configuration,
        version=version_string(version),
    )

    if result.stdout:
        ui.block("build.sh", result.stdout[-8000:])
    if result.returncode != 0:
        if result.stderr:
            ui.block("build.sh stderr", result.stderr[-4000:])
        detail = f"build.sh exited {result.returncode}"
        # A compiler error in the project under construction is not a fault in the build
        # path - the container ran, restored and invoked the compiler, which is the whole
        # of what this capability claims. Recording it as `failed` would send the next
        # session debugging the harness when the news is "the agent does not compile yet",
        # so those cases are `blocked` and carry the compiler's own first error line.
        first_error = next(
            (ln.strip() for ln in result.stdout.splitlines() if ": error " in ln), ""
        )
        if result.returncode in (3, 4, 5):
            progress.mark(
                "build-path",
                "blocked",
                detail=f"{detail} - project-side, not harness-side: {first_error or 'see build output'}",
            )
        else:
            progress.mark("build-path", "failed", detail=detail)
        raise HarnessError(
            detail,
            exit_code=6,
            remedy={
                3: "The project directory is missing inside the container - check the /src mount.",
                4: "No .csproj in the project directory.",
                5: "dotnet publish failed. The compiler output above is the diagnosis, and it is "
                   "a fault in the project being built, not in the build path.",
                6: "Publish produced no ELF for the frame's architecture. PublishAot may have "
                   "silently fallen back.",
                7: "An ELF does not report the version that goes with it. build.sh's output "
                   "names the program and which string it found; the usual cause is "
                   "IncludeSourceRevisionInInformationalVersion having been dropped.",
                8: "A published ELF still carries its symbol and debug sections, so the "
                   "strip did not run. build.sh lists every .dbg under build/out with its "
                   "timestamp - delete the stale one and build again.",
                9: "The container has no arm64 cross toolchain. Run `fl.py build --rebuild-image`.",
            }.get(result.returncode),
        )

    if not RELEASE_JSON.is_file() or not BINARY_PATH.is_file():
        progress.mark("build-path", "failed", detail="build.sh reported success but produced no artifact")
        raise HarnessError(
            f"build.sh exited 0 but {BINARY_PATH.name} / {RELEASE_JSON.name} are missing from build/out.",
            exit_code=6,
        )

    release: dict[str, Any] = json.loads(RELEASE_JSON.read_text(encoding="utf-8"))

    # Verify the container's hash against a local recomputation. The Fleet Manager serves
    # exactly these two numbers (AgentRelease.Sha256 / SizeBytes) and an agent refuses a
    # binary that does not match, so a wrong value here would break every frame's update.
    local_sha, local_size = hash_file(BINARY_PATH)
    if local_sha != release.get("sha256") or local_size != release.get("sizeBytes"):
        progress.mark("build-path", "failed", detail="agent-release.json disagrees with the binary on disk")
        raise HarnessError(
            "agent-release.json does not describe the binary next to it "
            f"(json {release.get('sha256')}/{release.get('sizeBytes')}B vs file {local_sha}/{local_size}B).",
            exit_code=6,
        )

    ui.ok(f"{BINARY_NAME}  {local_size:,} bytes  sha256 {local_sha}")

    # The starter has no metadata file to agree with, because no frame asks for it: a Fleet
    # Manager reads it from beside the agent when it makes a card. So the check is that both
    # halves of what it reads are there.
    starter_path = BUILD_OUT / rid / STARTER_NAME
    starter_version_path = BUILD_OUT / rid / f"{STARTER_NAME}.version"
    if not starter_path.is_file() or not starter_version_path.is_file():
        progress.mark("build-path", "failed", detail=f"build.sh reported success but produced no {STARTER_NAME}")
        raise HarnessError(
            f"build.sh exited 0 but {STARTER_NAME} or its version is missing from build/out/{rid}. "
            "A Fleet Manager built from this could make no card image.",
            exit_code=6,
        )
    starter_sha, starter_size = hash_file(starter_path)
    starter_version = starter_version_path.read_text(encoding="utf-8").strip()
    ui.ok(f"{STARTER_NAME} {starter_version}  {starter_size:,} bytes  sha256 {starter_sha}")

    artifact = {
        "path": str(BINARY_PATH.relative_to(REPO_ROOT)).replace("\\", "/"),
        "version": release["version"],
        "runtimeIdentifier": release["runtimeIdentifier"],
        "sha256": local_sha,
        "sizeBytes": local_size,
        "image": BUILD_IMAGE,
        "builtUtc": progress.utcnow(),
    }
    progress.set_artifact("agentBinary", artifact)
    progress.set_artifact(
        "starterBinary",
        {
            "path": str(starter_path.relative_to(REPO_ROOT)).replace("\\", "/"),
            "version": starter_version,
            "runtimeIdentifier": rid,
            "sha256": starter_sha,
            "sizeBytes": starter_size,
            "image": BUILD_IMAGE,
            "builtUtc": artifact["builtUtc"],
        },
    )
    progress.bump("builds")
    progress.prove(
        "build-path",
        by="fl.py build",
        detail=(
            f"{release['version']} {release['runtimeIdentifier']} {local_size} bytes and "
            f"{STARTER_NAME} {starter_version} {starter_size} bytes in {BUILD_IMAGE}"
        ),
    )
    return release


def hash_file(path: Path) -> tuple[str, int]:
    """Lowercase hex SHA-256 and byte size - the two fields the update feed serves."""
    import hashlib

    digest = hashlib.sha256()
    size = 0
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(chunk)
            size += len(chunk)
    return digest.hexdigest(), size


def current_release() -> dict[str, Any] | None:
    """The last built release metadata, or None if nothing has been built."""
    if not RELEASE_JSON.is_file() or not BINARY_PATH.is_file():
        return None
    try:
        return json.loads(RELEASE_JSON.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return None
