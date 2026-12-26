# Third-party notices

Not everything in this repository is ours. A few files were written by other people and are stored here as-is so the project builds and the guides render without reaching out to a CDN. Those files keep the licences their authors gave them — the [FrameLink License](LICENSE) does not apply to them and cannot, because they were never ours to relicense.

This file lists every such file, what it is, where it came from, and under which licence it is included. If you fork or redistribute FrameLink, these notices travel with it.

Versions below were verified against the files themselves and against the upstream package registry on **2026-08-15**. Where a version is embedded in the vendored file, the notice says where to find it, so a future reader can re-check rather than trust this page.

One entry is not about a file in this repository at all. FrameLink's Fleet Manager can *generate* a modified Raspberry Pi OS image, and that is a redistribution performed by whoever runs the Fleet Manager. It has [its own section](#raspberry-pi-os-and-images-generated-from-it) because getting that right matters even though no byte of it is stored here.

## Vendored JavaScript libraries

Both files live in `app/vendor/` and are pre-built, minified distributions taken from the publishers' own CDN releases. Neither has been modified.

### lit-all.min.js — Lit

| | |
|---|---|
| **Path** | `app/vendor/lit-all.min.js` |
| **Project** | [Lit](https://lit.dev/) ([lit/lit on GitHub](https://github.com/lit/lit)) |
| **Version** | The prebuilt `lit-all` bundle. Component versions are embedded in the file: `@lit/reactive-element` 2.1.2, `lit-html` 3.3.3, `lit-element` 4.2.2 — the set shipped by the `lit` 3.3.3 release. Search the file for `reactiveElementVersions`, `litHtmlVersions` and `litElementVersions` to read them back. |
| **Licence** | BSD-3-Clause |
| **Copyright** | Copyright 2017–2022 Google LLC |
| **Used by** | `app/frame-app.js`, `app/frame-grid.js`, `app/frame-tile.js` — the web components that make up the kiosk SPA. |

The bundle carries its own licence headers: 21 `SPDX-License-Identifier: BSD-3-Clause` markers and the accompanying Google LLC copyright lines are preserved verbatim inside the minified file. Do not strip them when copying the file around — the BSD-3-Clause retention clause is exactly what they satisfy.

### livekit-client.umd.js — LiveKit Client SDK for JavaScript

| | |
|---|---|
| **Path** | `app/vendor/livekit-client.umd.js` |
| **Project** | [LiveKit Client SDK for JavaScript](https://github.com/livekit/client-sdk-js) |
| **Version** | 2.19.2 — the version constant is embedded in the bundle (search for `"2.19.2"`). |
| **Licence** | Apache-2.0 |
| **Copyright** | Copyright LiveKit, Inc. |
| **Used by** | `app/index.html` (loaded as a plain script) and `app/livekit.js` — the WebRTC client that joins and leaves the call room. |
| **Obtained from** | The npm CDN, by the command recorded in [guide 8](docs/8-webrtc-validation.md) and reproduced below. |

```bash
curl -Lo livekit-client.umd.js "https://unpkg.com/livekit-client@2/dist/livekit-client.umd.js"
```

This is a UMD bundle, which means the SDK's own dependencies are compiled *into* the file rather than fetched separately. Those dependencies are therefore redistributed here too, under their own licences. The direct dependency set declared by `livekit-client` 2.19.2 is:

| Package | Licence |
|---|---|
| [@livekit/mutex](https://www.npmjs.com/package/@livekit/mutex) | Apache-2.0 |
| [@livekit/protocol](https://www.npmjs.com/package/@livekit/protocol) | Apache-2.0 |
| [events](https://www.npmjs.com/package/events) | MIT |
| [jose](https://www.npmjs.com/package/jose) | MIT |
| [loglevel](https://www.npmjs.com/package/loglevel) | MIT |
| [sdp-transform](https://www.npmjs.com/package/sdp-transform) | MIT |
| [tslib](https://www.npmjs.com/package/tslib) | 0BSD |
| [typed-emitter](https://www.npmjs.com/package/typed-emitter) | MIT |
| [webrtc-adapter](https://www.npmjs.com/package/webrtc-adapter) | BSD-3-Clause |

`@livekit/protocol` in turn carries [@bufbuild/protobuf](https://www.npmjs.com/package/@bufbuild/protobuf) (`Apache-2.0 AND BSD-3-Clause`), whose runtime is identifiable inside the bundle by its `@bufbuild/protobuf/enum-type` symbol. All of the above are permissive licences; none imposes a copyleft obligation on FrameLink.

## Reference images in the build guides

The build guides embed images stored under `docs/<guide-stem>/`. They are a mix of the project's own build photographs and third-party material reproduced for identification and instruction:

- **Manufacturer documentation and product imagery** in `docs/1-hardware-build-guide/` — for example `display-dsi-touch-a.jpg`, which is Waveshare's own wiring diagram for the [10.1-DSI-TOUCH-A display](https://www.waveshare.com/wiki/10.1-DSI-TOUCH-A). These remain the property of their respective manufacturers (Waveshare, Raspberry Pi Ltd, Seeed Studio, Adafruit) and are not relicensed here.
- **Raspberry Pi Imager screenshots** in `docs/2-sd-flash-first-boot/` — screen captures of [Raspberry Pi Imager](https://www.raspberrypi.com/software/) v2.0.7 walking through device, OS, storage and customisation selection. The Imager interface, the Raspberry Pi logo, and the OS names shown in it belong to Raspberry Pi Ltd.

Neither category is covered by the [FrameLink License](LICENSE). If you fork the project and republish the guides, satisfy yourself that your use of these images is permissible in your jurisdiction, or replace them with your own.

## Vendored firmware

One binary in this repository was written by somebody else and is redistributed here unmodified. It is the only such file that is also compiled into a shipped executable, so it has its own section rather than a row in a table.

| | |
|---|---|
| **What it is** | `respeaker_xvf3800_usb_dfu_firmware_v2.1.0.bin`, a DFU firmware image for the XMOS XVF3800 voice processor on the [reSpeaker XVF3800 USB 4-Mic Array](https://wiki.seeedstudio.com/respeaker_xvf3800_introduction/) |
| **Licence** | **None stated by Seeed.** The upstream repository carries no licence file at all, so default copyright applies. |
| **Upstream** | [respeaker/reSpeaker_XVF3800_USB_4MIC_ARRAY](https://github.com/respeaker/reSpeaker_XVF3800_USB_4MIC_ARRAY), path `xmos_firmwares/usb/respeaker_xvf3800_usb_dfu_firmware_v2.1.0.bin` |
| **Commit** | `183ef1ca6befd592da6c4c504259335f8bb3d097` |
| **sha256** | `60fee566253489709946a77b3fece58fbeb64ea1455279031ec84a87ca7b78d6` |
| **Length** | 933,888 bytes |
| **Retrieved** | 2026-08-24, and the digest re-derived from upstream rather than copied forward |
| **Where it lives** | `vendor/respeaker-xvf3800/`, and compiled into the agent as an embedded resource so a frame can update its microphone with no network at all |
| **Modified?** | No. The bytes here are the bytes that URL served. |

`vendor/respeaker-xvf3800/NOTICE.md` carries the full provenance record and the two commands that let anyone re-derive both facts this rests on.

**Why this one is redistributed when the control tool above is not.** They are different situations and the difference is worth stating plainly. The `xvf_host` tool appears to be built from XMOS source under terms that expressly forbid making it available on a standalone basis, so fetching it is the only lawful option and no byte of it is stored here. The firmware carries no such terms because it carries no terms at all. What drove the decision to store it was operational: upstream has already published one filename with two different binaries, there is no other source for this hardware, and a frame that cannot reach GitHub must still be able to complete the one operation on it that cannot be undone remotely.

## Software FrameLink uses but does not redistribute

The following are fetched from their own publishers at install or run time. No copy of them lives in this repository, so no notice obligation attaches to this project — they are listed only so it is clear what a running FrameLink unit is made of, and under what terms.

| Component | Licence | How it reaches the device |
|---|---|---|
| [Immich Kiosk](https://github.com/damongolding/immich-kiosk) | AGPL-3.0 | **v2:** the agent fetches the pinned release archive `immich-kiosk_Linux_arm64.tar.gz` from the publisher's own GitHub release, verifies it against the SHA-256 upstream publishes beside it, unpacks the single executable and supervises it as a child process — the pin lives in `src/FrameLink.Agent/Kiosk/KioskRelease.cs` and its review in `upstream-review.json`. **v1:** pulled as the published container image pinned in `deploy/immich-kiosk/compose.yaml`. Fetching from upstream rather than redistributing is deliberate in both: it keeps AGPL source-offer obligations with the publisher, off this project and off every self-hoster. |
| [LiveKit server](https://github.com/livekit/livekit) | Apache-2.0 | **v2:** the Fleet Manager fetches the pinned release archive for its own architecture (`livekit_<version>_linux_amd64.tar.gz` or the arm64 equivalent) from the publisher's own GitHub release, verifies it against the SHA-256 upstream publishes in `checksums.txt`, unpacks the single `livekit-server` executable and supervises it as a child process — the pin lives in `src/FrameLink.Control/LiveKit/LiveKitRelease.cs` and its review in `upstream-review.json`. **v1:** pulled as the published container image pinned in [guide 7](docs/7-livekit-server.md). Apache-2.0 would permit redistribution, unlike Immich Kiosk's AGPL-3.0 above; what rules it out here is size, since the two Linux binaries are 53.4 MB and 49.9 MB against a 1.35 MB agent. |
| [reSpeaker XVF3800 host control tool](https://github.com/respeaker/reSpeaker_XVF3800_USB_4MIC_ARRAY) (`xvf_host` and five sidecar files) | **None stated by Seeed** — the repository carries no licence file at all, so default copyright applies. The tool itself appears to be built from [XMOS `host_xvf_control`](https://github.com/xmos/host_xvf_control), which is published under the proprietary XCORE VOCALFUSION LICENCE. | **v2:** the agent fetches six files — `xvf_host`, `libcommand_map.so`, `libdevice_i2c.so`, `libdevice_usb.so`, `dfu_cmds.yaml`, `transport_config.yaml` — from `raw.githubusercontent.com` URLs carrying a full commit SHA, verifies each against a SHA-256 measured at review time, and installs them under `/var/lib/fl-agent`; the pin lives in `src/FrameLink.Agent/Resources/XvfHostRelease.cs` and its review in `upstream-review.json`. Upstream publishes no releases and no tags, so the commit SHA is what makes the URL content-addressed. **v1:** obtained by an unpinned `git clone --depth 1` of the whole repository in [guide 4](docs/4-audio-configuration.md). **Fetching rather than redistributing is not a preference here, it is the only lawful option**: Seeed grant nothing, and the XMOS terms forbid making the software available to a third party "on a standalone basis" while expressly permitting devices to be distributed with it installed. No byte of it is in this repository and none ever will be. FrameLink is **not** an XMOS Licensee and does not build from XMOS source — see Appendix A decision 63 of the build specification for why that matters. |
| labwc, Chromium, PipeWire, libcamera, Docker | Various — as distributed by Debian and Raspberry Pi Ltd | Installed from the distribution's own package repositories by the build guides. |
| Raspberry Pi OS Lite (Trixie / Debian 13) | Various — see the section below | The operating system every frame runs, installed from Raspberry Pi Ltd's own download server. **The FrameLink Fleet Manager can also generate a modified copy of it**, which is a redistribution and has its own section below. |

## Raspberry Pi OS, and images generated from it

FrameLink v2's Fleet Manager can take a stock Raspberry Pi OS image and write four files into it — the `fl-agent` binary, its systemd unit, the symlink that enables that unit, and a `framelink.conf` naming the Fleet Manager — producing a ready-to-flash image (see §3.9 of the build specification). This section exists because that is a **redistribution of Raspberry Pi OS**, and it is worth being precise about who performs it and on what terms.

| | |
|---|---|
| **Project** | [Raspberry Pi OS](https://www.raspberrypi.com/software/operating-systems/) Lite, 64-bit (Trixie / Debian 13), by Raspberry Pi Ltd |
| **Pinned release** | `2026-06-18-raspios-trixie-arm64-lite.img.xz`, published 2026-06-19 |
| **Obtained from** | [downloads.raspberrypi.com](https://downloads.raspberrypi.com/raspios_lite_arm64/images/raspios_lite_arm64-2026-06-19/) |
| **SHA-256 (published archive)** | `acff736ca7945e3b305f07cda4abdb870910e12634991da69783611756e381b3` — the value Raspberry Pi Ltd publishes in the `.sha256` sidecar beside the download |
| **SHA-256 (decompressed image)** | `e235fd24fc5f039c08daba7d3abc04aecc7313f979d16d2a3fdad29dd44c33a9`, 2,977,955,840 bytes — measured here, because no vendor publishes it, and it is what the generator verifies before touching the file |
| **Licence** | Not a single licence. Raspberry Pi OS is a Debian derivative: the great majority of it is GPL-2.0, GPL-3.0, LGPL, MIT, BSD and Apache-2.0, alongside a set of non-free Broadcom firmware and Raspberry Pi Ltd's own terms in `raspberrypi-sys-mods`. Every package carries its own licence text in `/usr/share/doc/<package>/copyright` inside the image itself. |
| **Redistribution** | Permitted. Raspberry Pi Ltd distributes these images for exactly this purpose, and the copyleft source obligations for the Debian-derived majority are discharged by Debian's and Raspberry Pi Ltd's own source archives, which remain the authoritative source for anything in a generated image. |

Three things follow, and all three matter more than the table:

- **No copy of Raspberry Pi OS lives in this repository, and none ever will.** The image is fetched by the operator, verified against the digests above, and used as an input. The [FrameLink License](LICENSE) applies to the four files FrameLink adds and to nothing else in a generated image.
- **The redistributor is each self-hoster, not this project.** FrameLink is self-hosted by design (§1.2 principle 1), so the program that produces a modified image runs on the operator's own server. If you hand a generated image to somebody else, you are the one distributing Raspberry Pi OS to them, on Raspberry Pi Ltd's terms and Debian's — not on FrameLink's.
- **The pin is the point.** The release, the URL and both digests are recorded in the source that uses them, so a generated image can always be traced back to an exact upstream artifact. An image built from "whatever the mirror served that day" could not be.

The `fl-starter` binary written into a generated image is FrameLink's own work and carries the [FrameLink License](LICENSE). It links only the base image's C library: `libc`, `libm` and its loader, `ld-linux-aarch64`.

## Corrections

If you believe something is listed incorrectly, or that a file in this repository is missing from this page, please say so: [jori@voipfabric.com](mailto:jori@voipfabric.com). Getting attribution right matters more than being right the first time.
