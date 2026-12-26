# FrameLink frame-program build image - an amd64 container that produces linux/arm64 programs.
#
# WHY THIS FILE EXISTS
# --------------------
# Native AOT cannot build for Linux from Windows, so the agent is compiled in a Linux container on
# the workstation. That container is amd64, like the workstation, and carries an arm64
# cross-compiler. Until 2026-12-26 it was an arm64 container that ran under QEMU emulation in
# Docker Desktop. WSL containers, `wslc`, have no --platform option, and a build that needs no
# emulator also has none to lose.
#
# The cross-built agent is the same program. Measured 2026-12-26 on commit 4efec9f, against the
# emulated build of the same agent: 11,521,808 bytes both, the same three shared libraries (libc,
# libm, ld-linux-aarch64), and a clean build in 86 s with a filled package cache.
#
# The base is Microsoft's own Native AOT image, which already holds clang, zlib and the rest of the
# ordinary toolchain. What it lacks for this job is listed below. .NET picks the target from
# --runtime linux-arm64 and passes it to clang by itself; nothing here selects an architecture.
#
# `fl.py build` builds this image on demand, once, and runs build/build.sh inside it with the
# checkout mounted at /src and build/out at /out. The context is this directory, and nothing in it
# is copied.
#
# section 7.1 "everything floats, the build freezes it": the base tag is the floating `10.0`
# band, never a pinned patch. Override with --build-arg SDK_IMAGE=... if a specific SDK
# is ever needed for a bisect.

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0-noble-aot
FROM ${SDK_IMAGE}

# gcc-aarch64-linux-gnu      - the arm64 libgcc and start files clang links against.
# binutils-aarch64-linux-gnu - objcopy for arm64, which splits the debug symbols out of the ELF.
# libc6-dev-arm64-cross      - the arm64 C library to link against. It is only a recommendation of
#                              the first package, so --no-install-recommends leaves it out and the
#                              link then fails with "cannot find Scrt1.o" and "cannot find -ldl".
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        gcc-aarch64-linux-gnu \
        binutils-aarch64-linux-gnu \
        libc6-dev-arm64-cross \
    && rm -rf /var/lib/apt/lists/*

# Governing principle section 1.2.1 is "no phone-home". A build container that reports usage to
# Microsoft on every run would be the project violating its own first principle in its own
# toolchain. Same reasoning as TESTINGPLATFORM_TELEMETRY_OPTOUT on the test runner.
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

WORKDIR /src
