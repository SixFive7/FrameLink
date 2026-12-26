# The reconcile DAG

<!--
  GENERATED FILE — do not edit by hand. Every node, edge, position and count below is
  read out of the catalog the agent actually runs.

  Regenerate:   dotnet run --project tools/FrameLink.Diagram -- write
  Check only:   dotnet run --project tools/FrameLink.Diagram -- check

  The suite re-renders this file on every run and fails if the committed copy differs,
  so a stale diagram is a red test rather than a picture people quietly stop trusting.
-->

§2.2's "explicit lightweight DAG", drawn from itself. `tools/FrameLink.Diagram` builds
the real catalog — the same `DeviceCatalog.Build` an agent builds at start-up — sorts it
through the same `ResourceGraph`, and renders this file from the result. Nothing here is
typed by hand, so nothing here can be out of date without a test going red.

The catalog holds **92 resources** in 26 areas, joined by 93 dependency edges.

Two hand-written companions sit beside this one and are not generated:
[every source of non-determinism, classified](reconcile-determinism.md), which says what can
and cannot make two runs differ; and [reconcile ordering and every bound in the
agent](reconcile-ordering-and-timeouts.md), which inventories every number the agent waits on.

---

## 1. How to read this

**An arrow means "has to be `InSync` first".** `A --> B` reads *A before B*: while A is
anything other than `InSync` this pass, B is recorded `Blocked(A)` and is neither observed
nor acted on, so it spends no attempt and takes no reboot. That is the only thing an edge
does, and it is the whole reason the graph exists — `Blocked(dependency)` is a derived
fact rather than a claim somebody maintained by hand.

**One arrow is never drawn, because every resource has it.** `agent.version` is the gate:
until the frame runs exactly the version its Fleet Manager serves, the other 91 are not
looked at and not acted on ([decision 95](../version2.md)). Where this page says that a
resource waits for nothing, it means nothing besides the gate. Only
`boot.config.dtoverlay-waveshare-panel` and `boot.cmdline.fbcon-rotate` may run
while the Fleet Manager gives no answer at all, because without them nobody could see the
frame waiting. When the versions are known to differ, those wait as well.

**The walk is one sequential `foreach` over the order in §3.** No parallelism, no
re-sorting, no arrival-order tie-break: the sort runs once at construction, ties break on
declaration index, and the result is a `List`. Same build, same hardware, same route
through the graph, every pass and every boot.

**The catalog file *is* the execution order, verbatim.** The topological sort returned
the declaration order unchanged — on this catalog it is an identity function with a
validator attached. `AgentResourceGraphTests` asserts exactly that, so the day an edge
reorders something this sentence changes and a test goes red on the same commit.

**Areas are the resource id's first dot-separated segment** — `pkg`, `audio`, `kiosk`,
`unit`. A mechanical rule rather than an editorial one, because an editorial one is a
second thing to maintain and would be the part of a generated document that still drifts.
It has one real cost, stated rather than hidden: the session and kiosk stack is one
subject spread across `session`, `labwc`, `unit`, `portal` and `camera`, because that is
how its ids are spelled.

**Three views, because one picture of 92 nodes is a picture nobody opens twice.** §2 is the
area map — small enough to take in at a glance, and where the gates are. §3 is the
numbered running order, which is the plainest statement of what happens when. §4 is one
small diagram per area that waits on something. §5 is the whole graph in one picture, and
it is dense; it is last because it is the least useful of the three, not the most.

---

## 2. The area map

Areas, and which areas they wait on. An edge label is how many resource-level
dependencies it stands for; self-edges are left out because an area waiting on itself is
not a fact about the shape. An area with no arrow at either end holds only resources that
wait for the gate alone and that nothing waits for.

```mermaid
flowchart TD
  a_agent["agent<br/>4 resources"]
  a_boot["boot<br/>6 resources"]
  a_stage["stage<br/>2 resources"]
  a_journal["journal<br/>1 resource"]
  a_unit["unit<br/>11 resources"]
  a_pkg["pkg<br/>15 resources"]
  a_system["system<br/>2 resources"]
  a_swap["swap<br/>2 resources"]
  a_user["user<br/>1 resource"]
  a_mount["mount<br/>1 resource"]
  a_apt["apt<br/>3 resources"]
  a_identity["identity<br/>1 resource"]
  a_audio["audio<br/>9 resources"]
  a_cpu["cpu<br/>1 resource"]
  a_session["session<br/>1 resource"]
  a_labwc["labwc<br/>3 resources"]
  a_display["display<br/>1 resource"]
  a_app["app<br/>6 resources"]
  a_wireplumber["wireplumber<br/>1 resource"]
  a_portal["portal<br/>2 resources"]
  a_camera["camera<br/>1 resource"]
  a_kiosk["kiosk<br/>9 resources"]
  a_tool["tool<br/>1 resource"]
  a_firmware["firmware<br/>6 resources"]
  a_gpio["gpio<br/>1 resource"]
  a_eeprom["eeprom<br/>1 resource"]
  a_boot --> a_stage
  a_agent -->|2| a_system
  a_pkg -->|2| a_apt
  a_agent --> a_identity
  a_unit --> a_cpu
  a_pkg --> a_session
  a_boot --> a_session
  a_pkg -->|3| a_labwc
  a_labwc -->|2| a_display
  a_session --> a_display
  a_pkg -->|6| a_unit
  a_boot -->|3| a_unit
  a_pkg -->|2| a_stage
  a_app --> a_stage
  a_pkg --> a_wireplumber
  a_boot --> a_wireplumber
  a_pkg -->|2| a_portal
  a_boot --> a_portal
  a_unit --> a_portal
  a_unit --> a_camera
  a_wireplumber --> a_camera
  a_agent -->|3| a_kiosk
  a_agent -->|3| a_app
  a_kiosk --> a_app
  a_tool --> a_firmware
  a_pkg --> a_firmware
  a_tool --> a_audio
  a_pkg --> a_audio
  a_boot --> a_audio
  a_user --> a_gpio
  a_agent --> a_boot
```

---

## 3. The execution order

Every resource, in the order one pass visits it. A pass changes at most one of them and
then reboots and verifies, so this is the order a bare frame converges in rather than a
list of things that happen at once. Dependencies are shown by position, sorted ascending,
which makes the property worth checking by eye visible: **every number after "waits for"
is smaller than the one it sits beside.**

1. `agent.version` (the gate: everything below waits for it)
2. `boot.config.dtoverlay-waveshare-panel` (also runs while the gate has no answer)
3. `boot.cmdline.fbcon-rotate` (also runs while the gate has no answer) — waits for #2 `boot.config.dtoverlay-waveshare-panel`
4. `stage.screen-owner` — waits for #2 `boot.config.dtoverlay-waveshare-panel`
5. `agent.keypair`
6. `journal.storage-persistent`
7. `unit.fl-agent.content`
8. `unit.fl-agent.enabled` — waits for #7 `unit.fl-agent.content`
9. `unit.fl-agent.running-matches-content` — waits for #7 `unit.fl-agent.content`, #8 `unit.fl-agent.enabled`
10. `agent.adoption`
11. `agent.device-name` — waits for #10 `agent.adoption`
12. `pkg.labwc`
13. `pkg.chromium`
14. `pkg.wireplumber`
15. `pkg.pipewire-alsa`
16. `pkg.wlr-randr`
17. `pkg.xdg-desktop-portal`
18. `pkg.xdg-desktop-portal-gtk`
19. `pkg.gstreamer1.0-tools`
20. `pkg.gstreamer1.0-plugins-base`
21. `pkg.gstreamer1.0-libcamera`
22. `pkg.gstreamer1.0-pipewire`
23. `pkg.libspa-0.2-libcamera.absent`
24. `pkg.dfu-util`
25. `pkg.grim`
26. `pkg.unattended-upgrades`
27. `system.timezone` — waits for #10 `agent.adoption`
28. `system.locale` — waits for #10 `agent.adoption`
29. `swap.zram-active`
30. `swap.no-file-backed` — waits for #29 `swap.zram-active`
31. `user.framelink.supplementary-groups`
32. `boot.autologin.getty-tty1`
33. `mount.tmp.tmpfs`
34. `apt.auto-upgrades-enabled` — waits for #26 `pkg.unattended-upgrades`
35. `apt.unattended-upgrades.allowed-origins` — waits for #26 `pkg.unattended-upgrades`
36. `apt.daily-timers.enabled-and-active`
37. `identity.hostname` — waits for #10 `agent.adoption`
38. `audio.modprobe.snd-usb-audio-index`
39. `unit.cpu-performance.content`
40. `unit.cpu-performance.enabled` — waits for #39 `unit.cpu-performance.content`
41. `cpu.governor.performance` — waits for #40 `unit.cpu-performance.enabled`
42. `session.bash-profile-exec-labwc` — waits for #12 `pkg.labwc`, #32 `boot.autologin.getty-tty1`
43. `labwc.autostart.content` — waits for #12 `pkg.labwc`, #16 `pkg.wlr-randr`
44. `labwc.autostart.executable` — waits for #43 `labwc.autostart.content`
45. `labwc.rc-xml.touch-map` — waits for #12 `pkg.labwc`
46. `display.dsi2-transform` — waits for #42 `session.bash-profile-exec-labwc`, #43 `labwc.autostart.content`, #44 `labwc.autostart.executable`
47. `unit.xdg-desktop-portal.dropin-desktop` — waits for #17 `pkg.xdg-desktop-portal`, #32 `boot.autologin.getty-tty1`
48. `app.http.local-origin`
49. `unit.chromium-kiosk.content` — waits for #13 `pkg.chromium`, #32 `boot.autologin.getty-tty1`
50. `unit.chromium-kiosk.enabled` — waits for #49 `unit.chromium-kiosk.content`
51. `unit.chromium-kiosk.running-matches-content` — waits for #49 `unit.chromium-kiosk.content`, #50 `unit.chromium-kiosk.enabled`
52. `stage.page-rendered` — waits for #12 `pkg.labwc`, #13 `pkg.chromium`, #48 `app.http.local-origin`
53. `wireplumber.conf.camera-monitors-disabled` — waits for #14 `pkg.wireplumber`, #32 `boot.autologin.getty-tty1`
54. `unit.framelink-camera.content` — waits for #19 `pkg.gstreamer1.0-tools`, #20 `pkg.gstreamer1.0-plugins-base`, #21 `pkg.gstreamer1.0-libcamera`, #22 `pkg.gstreamer1.0-pipewire`, #32 `boot.autologin.getty-tty1`
55. `unit.framelink-camera.enabled` — waits for #54 `unit.framelink-camera.content`
56. `portal.permission-store.camera` — waits for #18 `pkg.xdg-desktop-portal-gtk`, #32 `boot.autologin.getty-tty1`
57. `portal.camera-interface-published` — waits for #18 `pkg.xdg-desktop-portal-gtk`, #47 `unit.xdg-desktop-portal.dropin-desktop`
58. `camera.pipewire-node.framelink-cam` — waits for #53 `wireplumber.conf.camera-monitors-disabled`, #55 `unit.framelink-camera.enabled`
59. `kiosk.binary.pinned-release`
60. `kiosk.offline-cache.dir` — waits for #59 `kiosk.binary.pinned-release`
61. `kiosk.config.immich-url` — waits for #10 `agent.adoption`, #59 `kiosk.binary.pinned-release`
62. `kiosk.config.immich-api-key` — waits for #10 `agent.adoption`, #59 `kiosk.binary.pinned-release`
63. `kiosk.config.albums` — waits for #10 `agent.adoption`, #59 `kiosk.binary.pinned-release`
64. `kiosk.config.offline-mode-enabled` — waits for #59 `kiosk.binary.pinned-release`
65. `kiosk.config.offline-asset-count` — waits for #64 `kiosk.config.offline-mode-enabled`
66. `kiosk.listen-address` — waits for #59 `kiosk.binary.pinned-release`
67. `kiosk.process.supervised` — waits for #61 `kiosk.config.immich-url`, #62 `kiosk.config.immich-api-key`, #66 `kiosk.listen-address`
68. `app.config.identity` — waits for #10 `agent.adoption`
69. `app.config.room` — waits for #10 `agent.adoption`
70. `app.config.livekit-url` — waits for #10 `agent.adoption`
71. `app.config.livekit-token` — waits for #68 `app.config.identity`, #69 `app.config.room`, #70 `app.config.livekit-url`
72. `app.config.immich-kiosk-url` — waits for #66 `kiosk.listen-address`
73. `tool.xvf-host.installed`
74. `firmware.xvf3800.image`
75. `firmware.xvf3800.recognised` — waits for #73 `tool.xvf-host.installed`
76. `firmware.xvf3800.authorised` — waits for #74 `firmware.xvf3800.image`, #75 `firmware.xvf3800.recognised`
77. `firmware.xvf3800.consent` — waits for #76 `firmware.xvf3800.authorised`
78. `firmware.xvf3800.written` — waits for #24 `pkg.dfu-util`, #77 `firmware.xvf3800.consent`
79. `firmware.xvf3800.verified` — waits for #78 `firmware.xvf3800.written`
80. `audio.xvf3800.gpo-x0d31-amp-enable` — waits for #73 `tool.xvf-host.installed`
81. `audio.mixer.pcm0-playback-switch` — waits for #38 `audio.modprobe.snd-usb-audio-index`
82. `audio.mixer.pcm1-playback-switch` — waits for #38 `audio.modprobe.snd-usb-audio-index`
83. `audio.wireplumber.playback-volume` — waits for #14 `pkg.wireplumber`, #32 `boot.autologin.getty-tty1`
84. `audio.mixer.pcm0-playback-volume` — waits for #38 `audio.modprobe.snd-usb-audio-index`, #81 `audio.mixer.pcm0-playback-switch`, #83 `audio.wireplumber.playback-volume`
85. `audio.mixer.pcm1-playback-volume` — waits for #38 `audio.modprobe.snd-usb-audio-index`, #82 `audio.mixer.pcm1-playback-switch`
86. `audio.mixer.headset-capture-volume` — waits for #38 `audio.modprobe.snd-usb-audio-index`
87. `audio.alsa.stored-state` — waits for #81 `audio.mixer.pcm0-playback-switch`, #82 `audio.mixer.pcm1-playback-switch`, #83 `audio.wireplumber.playback-volume`, #84 `audio.mixer.pcm0-playback-volume`, #85 `audio.mixer.pcm1-playback-volume`, #86 `audio.mixer.headset-capture-volume`
88. `gpio.button.line` — waits for #31 `user.framelink.supplementary-groups`
89. `boot.config.camera-auto-detect`
90. `boot.config.dtoverlay-vc4-kms-v3d-noaudio`
91. `boot.cmdline.wifi-regdom` — waits for #10 `agent.adoption`
92. `eeprom.config`

---

## 4. Area detail

One diagram per area that waits on something, showing that area's own resources and
whatever they wait on. Nodes carry their position from §3. A **rounded** node belongs to
another area and is drawn here only because something in this one names it.

### `agent` — 4 resources, walked between #1 and #11

```mermaid
flowchart LR
  r1["1 · agent.version"]
  r5["5 · agent.keypair"]
  r10["10 · agent.adoption"]
  r11["11 · agent.device-name"]
  r10 --> r11
```

### `boot` — 6 resources, walked between #2 and #91

```mermaid
flowchart LR
  r2["2 · boot.config.dtoverlay-waveshare-panel"]
  r3["3 · boot.cmdline.fbcon-rotate"]
  r32["32 · boot.autologin.getty-tty1"]
  r89["89 · boot.config.camera-auto-detect"]
  r90["90 · boot.config.dtoverlay-vc4-kms-v3d-noaudio"]
  r91["91 · boot.cmdline.wifi-regdom"]
  r10(["10 · agent.adoption"])
  r2 --> r3
  r10 --> r91
```

### `stage` — 2 resources, walked between #4 and #52

```mermaid
flowchart LR
  r4["4 · stage.screen-owner"]
  r52["52 · stage.page-rendered"]
  r2(["2 · boot.config.dtoverlay-waveshare-panel"])
  r12(["12 · pkg.labwc"])
  r13(["13 · pkg.chromium"])
  r48(["48 · app.http.local-origin"])
  r2 --> r4
  r12 --> r52
  r13 --> r52
  r48 --> r52
```

### `unit` — 11 resources, walked between #7 and #55

```mermaid
flowchart LR
  r7["7 · unit.fl-agent.content"]
  r8["8 · unit.fl-agent.enabled"]
  r9["9 · unit.fl-agent.running-matches-content"]
  r39["39 · unit.cpu-performance.content"]
  r40["40 · unit.cpu-performance.enabled"]
  r47["47 · unit.xdg-desktop-portal.dropin-desktop"]
  r49["49 · unit.chromium-kiosk.content"]
  r50["50 · unit.chromium-kiosk.enabled"]
  r51["51 · unit.chromium-kiosk.running-matches-content"]
  r54["54 · unit.framelink-camera.content"]
  r55["55 · unit.framelink-camera.enabled"]
  r13(["13 · pkg.chromium"])
  r17(["17 · pkg.xdg-desktop-portal"])
  r19(["19 · pkg.gstreamer1.0-tools"])
  r20(["20 · pkg.gstreamer1.0-plugins-base"])
  r21(["21 · pkg.gstreamer1.0-libcamera"])
  r22(["22 · pkg.gstreamer1.0-pipewire"])
  r32(["32 · boot.autologin.getty-tty1"])
  r7 --> r8
  r7 --> r9
  r8 --> r9
  r39 --> r40
  r17 --> r47
  r32 --> r47
  r13 --> r49
  r32 --> r49
  r49 --> r50
  r49 --> r51
  r50 --> r51
  r19 --> r54
  r20 --> r54
  r21 --> r54
  r22 --> r54
  r32 --> r54
  r54 --> r55
```

### `system` — 2 resources, walked between #27 and #28

```mermaid
flowchart LR
  r27["27 · system.timezone"]
  r28["28 · system.locale"]
  r10(["10 · agent.adoption"])
  r10 --> r27
  r10 --> r28
```

### `swap` — 2 resources, walked between #29 and #30

```mermaid
flowchart LR
  r29["29 · swap.zram-active"]
  r30["30 · swap.no-file-backed"]
  r29 --> r30
```

### `apt` — 3 resources, walked between #34 and #36

```mermaid
flowchart LR
  r34["34 · apt.auto-upgrades-enabled"]
  r35["35 · apt.unattended-upgrades.allowed-origins"]
  r36["36 · apt.daily-timers.enabled-and-active"]
  r26(["26 · pkg.unattended-upgrades"])
  r26 --> r34
  r26 --> r35
```

### `identity` — 1 resource, walked at #37

```mermaid
flowchart LR
  r37["37 · identity.hostname"]
  r10(["10 · agent.adoption"])
  r10 --> r37
```

### `audio` — 9 resources, walked between #38 and #87

```mermaid
flowchart LR
  r38["38 · audio.modprobe.snd-usb-audio-index"]
  r80["80 · audio.xvf3800.gpo-x0d31-amp-enable"]
  r81["81 · audio.mixer.pcm0-playback-switch"]
  r82["82 · audio.mixer.pcm1-playback-switch"]
  r83["83 · audio.wireplumber.playback-volume"]
  r84["84 · audio.mixer.pcm0-playback-volume"]
  r85["85 · audio.mixer.pcm1-playback-volume"]
  r86["86 · audio.mixer.headset-capture-volume"]
  r87["87 · audio.alsa.stored-state"]
  r14(["14 · pkg.wireplumber"])
  r32(["32 · boot.autologin.getty-tty1"])
  r73(["73 · tool.xvf-host.installed"])
  r73 --> r80
  r38 --> r81
  r38 --> r82
  r14 --> r83
  r32 --> r83
  r38 --> r84
  r81 --> r84
  r83 --> r84
  r38 --> r85
  r82 --> r85
  r38 --> r86
  r84 --> r87
  r85 --> r87
  r86 --> r87
  r81 --> r87
  r82 --> r87
  r83 --> r87
```

### `cpu` — 1 resource, walked at #41

```mermaid
flowchart LR
  r41["41 · cpu.governor.performance"]
  r40(["40 · unit.cpu-performance.enabled"])
  r40 --> r41
```

### `session` — 1 resource, walked at #42

```mermaid
flowchart LR
  r42["42 · session.bash-profile-exec-labwc"]
  r12(["12 · pkg.labwc"])
  r32(["32 · boot.autologin.getty-tty1"])
  r12 --> r42
  r32 --> r42
```

### `labwc` — 3 resources, walked between #43 and #45

```mermaid
flowchart LR
  r43["43 · labwc.autostart.content"]
  r44["44 · labwc.autostart.executable"]
  r45["45 · labwc.rc-xml.touch-map"]
  r12(["12 · pkg.labwc"])
  r16(["16 · pkg.wlr-randr"])
  r12 --> r43
  r16 --> r43
  r43 --> r44
  r12 --> r45
```

### `display` — 1 resource, walked at #46

```mermaid
flowchart LR
  r46["46 · display.dsi2-transform"]
  r42(["42 · session.bash-profile-exec-labwc"])
  r43(["43 · labwc.autostart.content"])
  r44(["44 · labwc.autostart.executable"])
  r43 --> r46
  r44 --> r46
  r42 --> r46
```

### `app` — 6 resources, walked between #48 and #72

```mermaid
flowchart LR
  r48["48 · app.http.local-origin"]
  r68["68 · app.config.identity"]
  r69["69 · app.config.room"]
  r70["70 · app.config.livekit-url"]
  r71["71 · app.config.livekit-token"]
  r72["72 · app.config.immich-kiosk-url"]
  r10(["10 · agent.adoption"])
  r66(["66 · kiosk.listen-address"])
  r10 --> r68
  r10 --> r69
  r10 --> r70
  r68 --> r71
  r69 --> r71
  r70 --> r71
  r66 --> r72
```

### `wireplumber` — 1 resource, walked at #53

```mermaid
flowchart LR
  r53["53 · wireplumber.conf.camera-monitors-disabled"]
  r14(["14 · pkg.wireplumber"])
  r32(["32 · boot.autologin.getty-tty1"])
  r14 --> r53
  r32 --> r53
```

### `portal` — 2 resources, walked between #56 and #57

```mermaid
flowchart LR
  r56["56 · portal.permission-store.camera"]
  r57["57 · portal.camera-interface-published"]
  r18(["18 · pkg.xdg-desktop-portal-gtk"])
  r32(["32 · boot.autologin.getty-tty1"])
  r47(["47 · unit.xdg-desktop-portal.dropin-desktop"])
  r18 --> r56
  r32 --> r56
  r47 --> r57
  r18 --> r57
```

### `camera` — 1 resource, walked at #58

```mermaid
flowchart LR
  r58["58 · camera.pipewire-node.framelink-cam"]
  r53(["53 · wireplumber.conf.camera-monitors-disabled"])
  r55(["55 · unit.framelink-camera.enabled"])
  r55 --> r58
  r53 --> r58
```

### `kiosk` — 9 resources, walked between #59 and #67

```mermaid
flowchart LR
  r59["59 · kiosk.binary.pinned-release"]
  r60["60 · kiosk.offline-cache.dir"]
  r61["61 · kiosk.config.immich-url"]
  r62["62 · kiosk.config.immich-api-key"]
  r63["63 · kiosk.config.albums"]
  r64["64 · kiosk.config.offline-mode-enabled"]
  r65["65 · kiosk.config.offline-asset-count"]
  r66["66 · kiosk.listen-address"]
  r67["67 · kiosk.process.supervised"]
  r10(["10 · agent.adoption"])
  r59 --> r60
  r59 --> r61
  r10 --> r61
  r59 --> r62
  r10 --> r62
  r59 --> r63
  r10 --> r63
  r59 --> r64
  r64 --> r65
  r59 --> r66
  r66 --> r67
  r61 --> r67
  r62 --> r67
```

### `firmware` — 6 resources, walked between #74 and #79

```mermaid
flowchart LR
  r74["74 · firmware.xvf3800.image"]
  r75["75 · firmware.xvf3800.recognised"]
  r76["76 · firmware.xvf3800.authorised"]
  r77["77 · firmware.xvf3800.consent"]
  r78["78 · firmware.xvf3800.written"]
  r79["79 · firmware.xvf3800.verified"]
  r24(["24 · pkg.dfu-util"])
  r73(["73 · tool.xvf-host.installed"])
  r73 --> r75
  r74 --> r76
  r75 --> r76
  r76 --> r77
  r77 --> r78
  r24 --> r78
  r78 --> r79
```

### `gpio` — 1 resource, walked at #88

```mermaid
flowchart LR
  r88["88 · gpio.button.line"]
  r31(["31 · user.framelink.supplementary-groups"])
  r31 --> r88
```

**No diagram for 6 areas:** `journal`, `pkg`, `user`, `mount`, `tool`, `eeprom`. Nothing in them declares a
dependency, so there is no picture to draw — every resource in them is reached at its
position in §3 as soon as the gate is open.

---

## 5. The whole graph in one picture

**This one is dense, and that is the honest description of it.** 81 of the catalog's
92 resources touch an edge besides the gate's; 10 are listed underneath rather than drawn, because a
node with no arrows is a row in §3 and not a shape. Boxes group by area. Use §2 and §4
first — this is here for the times somebody needs the whole thing at once.

```mermaid
flowchart TD
  subgraph a_agent["agent"]
    r10["10 · agent.adoption"]
    r11["11 · agent.device-name"]
  end
  subgraph a_boot["boot"]
    r2["2 · boot.config.dtoverlay-waveshare-panel"]
    r3["3 · boot.cmdline.fbcon-rotate"]
    r32["32 · boot.autologin.getty-tty1"]
    r91["91 · boot.cmdline.wifi-regdom"]
  end
  subgraph a_stage["stage"]
    r4["4 · stage.screen-owner"]
    r52["52 · stage.page-rendered"]
  end
  subgraph a_unit["unit"]
    r7["7 · unit.fl-agent.content"]
    r8["8 · unit.fl-agent.enabled"]
    r9["9 · unit.fl-agent.running-matches-content"]
    r39["39 · unit.cpu-performance.content"]
    r40["40 · unit.cpu-performance.enabled"]
    r47["47 · unit.xdg-desktop-portal.dropin-desktop"]
    r49["49 · unit.chromium-kiosk.content"]
    r50["50 · unit.chromium-kiosk.enabled"]
    r51["51 · unit.chromium-kiosk.running-matches-content"]
    r54["54 · unit.framelink-camera.content"]
    r55["55 · unit.framelink-camera.enabled"]
  end
  subgraph a_pkg["pkg"]
    r12["12 · pkg.labwc"]
    r13["13 · pkg.chromium"]
    r14["14 · pkg.wireplumber"]
    r16["16 · pkg.wlr-randr"]
    r17["17 · pkg.xdg-desktop-portal"]
    r18["18 · pkg.xdg-desktop-portal-gtk"]
    r19["19 · pkg.gstreamer1.0-tools"]
    r20["20 · pkg.gstreamer1.0-plugins-base"]
    r21["21 · pkg.gstreamer1.0-libcamera"]
    r22["22 · pkg.gstreamer1.0-pipewire"]
    r24["24 · pkg.dfu-util"]
    r26["26 · pkg.unattended-upgrades"]
  end
  subgraph a_system["system"]
    r27["27 · system.timezone"]
    r28["28 · system.locale"]
  end
  subgraph a_swap["swap"]
    r29["29 · swap.zram-active"]
    r30["30 · swap.no-file-backed"]
  end
  subgraph a_user["user"]
    r31["31 · user.framelink.supplementary-groups"]
  end
  subgraph a_apt["apt"]
    r34["34 · apt.auto-upgrades-enabled"]
    r35["35 · apt.unattended-upgrades.allowed-origins"]
  end
  subgraph a_identity["identity"]
    r37["37 · identity.hostname"]
  end
  subgraph a_audio["audio"]
    r38["38 · audio.modprobe.snd-usb-audio-index"]
    r80["80 · audio.xvf3800.gpo-x0d31-amp-enable"]
    r81["81 · audio.mixer.pcm0-playback-switch"]
    r82["82 · audio.mixer.pcm1-playback-switch"]
    r83["83 · audio.wireplumber.playback-volume"]
    r84["84 · audio.mixer.pcm0-playback-volume"]
    r85["85 · audio.mixer.pcm1-playback-volume"]
    r86["86 · audio.mixer.headset-capture-volume"]
    r87["87 · audio.alsa.stored-state"]
  end
  subgraph a_cpu["cpu"]
    r41["41 · cpu.governor.performance"]
  end
  subgraph a_session["session"]
    r42["42 · session.bash-profile-exec-labwc"]
  end
  subgraph a_labwc["labwc"]
    r43["43 · labwc.autostart.content"]
    r44["44 · labwc.autostart.executable"]
    r45["45 · labwc.rc-xml.touch-map"]
  end
  subgraph a_display["display"]
    r46["46 · display.dsi2-transform"]
  end
  subgraph a_app["app"]
    r48["48 · app.http.local-origin"]
    r68["68 · app.config.identity"]
    r69["69 · app.config.room"]
    r70["70 · app.config.livekit-url"]
    r71["71 · app.config.livekit-token"]
    r72["72 · app.config.immich-kiosk-url"]
  end
  subgraph a_wireplumber["wireplumber"]
    r53["53 · wireplumber.conf.camera-monitors-disabled"]
  end
  subgraph a_portal["portal"]
    r56["56 · portal.permission-store.camera"]
    r57["57 · portal.camera-interface-published"]
  end
  subgraph a_camera["camera"]
    r58["58 · camera.pipewire-node.framelink-cam"]
  end
  subgraph a_kiosk["kiosk"]
    r59["59 · kiosk.binary.pinned-release"]
    r60["60 · kiosk.offline-cache.dir"]
    r61["61 · kiosk.config.immich-url"]
    r62["62 · kiosk.config.immich-api-key"]
    r63["63 · kiosk.config.albums"]
    r64["64 · kiosk.config.offline-mode-enabled"]
    r65["65 · kiosk.config.offline-asset-count"]
    r66["66 · kiosk.listen-address"]
    r67["67 · kiosk.process.supervised"]
  end
  subgraph a_tool["tool"]
    r73["73 · tool.xvf-host.installed"]
  end
  subgraph a_firmware["firmware"]
    r74["74 · firmware.xvf3800.image"]
    r75["75 · firmware.xvf3800.recognised"]
    r76["76 · firmware.xvf3800.authorised"]
    r77["77 · firmware.xvf3800.consent"]
    r78["78 · firmware.xvf3800.written"]
    r79["79 · firmware.xvf3800.verified"]
  end
  subgraph a_gpio["gpio"]
    r88["88 · gpio.button.line"]
  end
  r2 --> r3
  r2 --> r4
  r7 --> r8
  r7 --> r9
  r8 --> r9
  r10 --> r11
  r10 --> r27
  r10 --> r28
  r29 --> r30
  r26 --> r34
  r26 --> r35
  r10 --> r37
  r39 --> r40
  r40 --> r41
  r12 --> r42
  r32 --> r42
  r12 --> r43
  r16 --> r43
  r43 --> r44
  r12 --> r45
  r43 --> r46
  r44 --> r46
  r42 --> r46
  r17 --> r47
  r32 --> r47
  r13 --> r49
  r32 --> r49
  r49 --> r50
  r49 --> r51
  r50 --> r51
  r12 --> r52
  r13 --> r52
  r48 --> r52
  r14 --> r53
  r32 --> r53
  r19 --> r54
  r20 --> r54
  r21 --> r54
  r22 --> r54
  r32 --> r54
  r54 --> r55
  r18 --> r56
  r32 --> r56
  r47 --> r57
  r18 --> r57
  r55 --> r58
  r53 --> r58
  r59 --> r60
  r59 --> r61
  r10 --> r61
  r59 --> r62
  r10 --> r62
  r59 --> r63
  r10 --> r63
  r59 --> r64
  r64 --> r65
  r59 --> r66
  r66 --> r67
  r61 --> r67
  r62 --> r67
  r10 --> r68
  r10 --> r69
  r10 --> r70
  r68 --> r71
  r69 --> r71
  r70 --> r71
  r66 --> r72
  r73 --> r75
  r74 --> r76
  r75 --> r76
  r76 --> r77
  r77 --> r78
  r24 --> r78
  r78 --> r79
  r73 --> r80
  r38 --> r81
  r38 --> r82
  r14 --> r83
  r32 --> r83
  r38 --> r84
  r81 --> r84
  r83 --> r84
  r38 --> r85
  r82 --> r85
  r38 --> r86
  r84 --> r87
  r85 --> r87
  r86 --> r87
  r81 --> r87
  r82 --> r87
  r83 --> r87
  r31 --> r88
  r10 --> r91
```

**Not drawn — 10 resources with no edge besides the gate's.** They wait for `agent.version` alone
and nothing waits for them, so their position in §3 is the whole of what there is to say:

- #5 `agent.keypair`
- #6 `journal.storage-persistent`
- #15 `pkg.pipewire-alsa`
- #23 `pkg.libspa-0.2-libcamera.absent`
- #25 `pkg.grim`
- #33 `mount.tmp.tmpfs`
- #36 `apt.daily-timers.enabled-and-active`
- #89 `boot.config.camera-auto-detect`
- #90 `boot.config.dtoverlay-vc4-kms-v3d-noaudio`
- #92 `eeprom.config`

---

## 6. What the shape says

| | |
|---|---|
| Resources in the catalog | **92** |
| Dependency edges, the gate's not counted | **93** |
| Resources that declare at least one dependency | **57** |
| Resources something else waits on, the gate not counted | **52** |
| Resources that wait for the gate alone and that nothing waits for | **10** |
| Areas | **26** |
| Longest chain, in resources | **6** |

**Behind the gate the graph is wide, not deep.** The longest chain in it is 6 resources long:

#73 `tool.xvf-host.installed` → #75 `firmware.xvf3800.recognised` → #76 `firmware.xvf3800.authorised` → #77 `firmware.xvf3800.consent` → #78 `firmware.xvf3800.written` → #79 `firmware.xvf3800.verified`

So no resource in this catalog is more than 5 hops from something that gates nothing.
Depth is not what the DAG is for here; refusing to attempt doomed work is.

**What most things wait on.** *Waiting on it directly* counts the resources that name it
in `dependsOn`; *blocked behind it* counts everything that can never be attempted while it
is not `InSync`, which is the number that matters when one has escalated and the frame has
stopped acting. The first row is the gate, which nobody has to name.

| Position | Resource | Waiting on it directly | Blocked behind it |
|---|---|---|---|
| 1 | `agent.version` | 91 | 91 |
| 32 | `boot.autologin.getty-tty1` | 7 | 15 |
| 10 | `agent.adoption` | 11 | 13 |
| 59 | `kiosk.binary.pinned-release` | 6 | 9 |
| 12 | `pkg.labwc` | 4 | 6 |
| 38 | `audio.modprobe.snd-usb-audio-index` | 5 | 6 |
| 73 | `tool.xvf-host.installed` | 2 | 6 |
| 14 | `pkg.wireplumber` | 2 | 5 |
| 13 | `pkg.chromium` | 2 | 4 |
| 74 | `firmware.xvf3800.image` | 1 | 4 |

