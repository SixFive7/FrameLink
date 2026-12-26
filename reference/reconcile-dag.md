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

The catalog holds **95 resources** in 26 areas, joined by 97 dependency edges.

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
until the frame runs exactly the version its Fleet Manager serves, the other 94 are not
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

**Three views, because one picture of 95 nodes is a picture nobody opens twice.** §2 is the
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
  a_unit["unit<br/>13 resources"]
  a_journal["journal<br/>1 resource"]
  a_pkg["pkg<br/>15 resources"]
  a_system["system<br/>2 resources"]
  a_swap["swap<br/>2 resources"]
  a_user["user<br/>2 resources"]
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
  a_unit --> a_user
  a_user --> a_boot
  a_unit --> a_boot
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
5. `unit.userconfig.disabled`
6. `agent.keypair`
7. `journal.storage-persistent`
8. `unit.fl-agent.content`
9. `unit.fl-agent.enabled` — waits for #8 `unit.fl-agent.content`
10. `unit.fl-agent.running-matches-content` — waits for #8 `unit.fl-agent.content`, #9 `unit.fl-agent.enabled`
11. `agent.adoption`
12. `agent.device-name` — waits for #11 `agent.adoption`
13. `pkg.labwc`
14. `pkg.chromium`
15. `pkg.wireplumber`
16. `pkg.pipewire-alsa`
17. `pkg.wlr-randr`
18. `pkg.xdg-desktop-portal`
19. `pkg.xdg-desktop-portal-gtk`
20. `pkg.gstreamer1.0-tools`
21. `pkg.gstreamer1.0-plugins-base`
22. `pkg.gstreamer1.0-libcamera`
23. `pkg.gstreamer1.0-pipewire`
24. `pkg.libspa-0.2-libcamera.absent`
25. `pkg.dfu-util`
26. `pkg.grim`
27. `pkg.unattended-upgrades`
28. `system.timezone` — waits for #11 `agent.adoption`
29. `system.locale` — waits for #11 `agent.adoption`
30. `swap.zram-active`
31. `swap.no-file-backed` — waits for #30 `swap.zram-active`
32. `user.framelink.account` — waits for #5 `unit.userconfig.disabled`
33. `user.framelink.supplementary-groups` — waits for #32 `user.framelink.account`
34. `unit.getty-tty1.enabled`
35. `boot.autologin.getty-tty1` — waits for #32 `user.framelink.account`, #34 `unit.getty-tty1.enabled`
36. `mount.tmp.tmpfs`
37. `apt.auto-upgrades-enabled` — waits for #27 `pkg.unattended-upgrades`
38. `apt.unattended-upgrades.allowed-origins` — waits for #27 `pkg.unattended-upgrades`
39. `apt.daily-timers.enabled-and-active`
40. `identity.hostname` — waits for #11 `agent.adoption`
41. `audio.modprobe.snd-usb-audio-index`
42. `unit.cpu-performance.content`
43. `unit.cpu-performance.enabled` — waits for #42 `unit.cpu-performance.content`
44. `cpu.governor.performance` — waits for #43 `unit.cpu-performance.enabled`
45. `session.bash-profile-exec-labwc` — waits for #13 `pkg.labwc`, #35 `boot.autologin.getty-tty1`
46. `labwc.autostart.content` — waits for #13 `pkg.labwc`, #17 `pkg.wlr-randr`
47. `labwc.autostart.executable` — waits for #46 `labwc.autostart.content`
48. `labwc.rc-xml.touch-map` — waits for #13 `pkg.labwc`
49. `display.dsi2-transform` — waits for #45 `session.bash-profile-exec-labwc`, #46 `labwc.autostart.content`, #47 `labwc.autostart.executable`
50. `unit.xdg-desktop-portal.dropin-desktop` — waits for #18 `pkg.xdg-desktop-portal`, #35 `boot.autologin.getty-tty1`
51. `app.http.local-origin`
52. `unit.chromium-kiosk.content` — waits for #14 `pkg.chromium`, #35 `boot.autologin.getty-tty1`
53. `unit.chromium-kiosk.enabled` — waits for #52 `unit.chromium-kiosk.content`
54. `unit.chromium-kiosk.running-matches-content` — waits for #52 `unit.chromium-kiosk.content`, #53 `unit.chromium-kiosk.enabled`
55. `stage.page-rendered` — waits for #13 `pkg.labwc`, #14 `pkg.chromium`, #51 `app.http.local-origin`
56. `wireplumber.conf.camera-monitors-disabled` — waits for #15 `pkg.wireplumber`, #35 `boot.autologin.getty-tty1`
57. `unit.framelink-camera.content` — waits for #20 `pkg.gstreamer1.0-tools`, #21 `pkg.gstreamer1.0-plugins-base`, #22 `pkg.gstreamer1.0-libcamera`, #23 `pkg.gstreamer1.0-pipewire`, #35 `boot.autologin.getty-tty1`
58. `unit.framelink-camera.enabled` — waits for #57 `unit.framelink-camera.content`
59. `portal.permission-store.camera` — waits for #19 `pkg.xdg-desktop-portal-gtk`, #35 `boot.autologin.getty-tty1`
60. `portal.camera-interface-published` — waits for #19 `pkg.xdg-desktop-portal-gtk`, #50 `unit.xdg-desktop-portal.dropin-desktop`
61. `camera.pipewire-node.framelink-cam` — waits for #56 `wireplumber.conf.camera-monitors-disabled`, #58 `unit.framelink-camera.enabled`
62. `kiosk.binary.pinned-release`
63. `kiosk.offline-cache.dir` — waits for #62 `kiosk.binary.pinned-release`
64. `kiosk.config.immich-url` — waits for #11 `agent.adoption`, #62 `kiosk.binary.pinned-release`
65. `kiosk.config.immich-api-key` — waits for #11 `agent.adoption`, #62 `kiosk.binary.pinned-release`
66. `kiosk.config.albums` — waits for #11 `agent.adoption`, #62 `kiosk.binary.pinned-release`
67. `kiosk.config.offline-mode-enabled` — waits for #62 `kiosk.binary.pinned-release`
68. `kiosk.config.offline-asset-count` — waits for #67 `kiosk.config.offline-mode-enabled`
69. `kiosk.listen-address` — waits for #62 `kiosk.binary.pinned-release`
70. `kiosk.process.supervised` — waits for #64 `kiosk.config.immich-url`, #65 `kiosk.config.immich-api-key`, #69 `kiosk.listen-address`
71. `app.config.identity` — waits for #11 `agent.adoption`
72. `app.config.room` — waits for #11 `agent.adoption`
73. `app.config.livekit-url` — waits for #11 `agent.adoption`
74. `app.config.livekit-token` — waits for #71 `app.config.identity`, #72 `app.config.room`, #73 `app.config.livekit-url`
75. `app.config.immich-kiosk-url` — waits for #69 `kiosk.listen-address`
76. `tool.xvf-host.installed`
77. `firmware.xvf3800.image`
78. `firmware.xvf3800.recognised` — waits for #76 `tool.xvf-host.installed`
79. `firmware.xvf3800.authorised` — waits for #77 `firmware.xvf3800.image`, #78 `firmware.xvf3800.recognised`
80. `firmware.xvf3800.consent` — waits for #79 `firmware.xvf3800.authorised`
81. `firmware.xvf3800.written` — waits for #25 `pkg.dfu-util`, #80 `firmware.xvf3800.consent`
82. `firmware.xvf3800.verified` — waits for #81 `firmware.xvf3800.written`
83. `audio.xvf3800.gpo-x0d31-amp-enable` — waits for #76 `tool.xvf-host.installed`
84. `audio.mixer.pcm0-playback-switch` — waits for #41 `audio.modprobe.snd-usb-audio-index`
85. `audio.mixer.pcm1-playback-switch` — waits for #41 `audio.modprobe.snd-usb-audio-index`
86. `audio.wireplumber.playback-volume` — waits for #15 `pkg.wireplumber`, #35 `boot.autologin.getty-tty1`
87. `audio.mixer.pcm0-playback-volume` — waits for #41 `audio.modprobe.snd-usb-audio-index`, #84 `audio.mixer.pcm0-playback-switch`, #86 `audio.wireplumber.playback-volume`
88. `audio.mixer.pcm1-playback-volume` — waits for #41 `audio.modprobe.snd-usb-audio-index`, #85 `audio.mixer.pcm1-playback-switch`
89. `audio.mixer.headset-capture-volume` — waits for #41 `audio.modprobe.snd-usb-audio-index`
90. `audio.alsa.stored-state` — waits for #84 `audio.mixer.pcm0-playback-switch`, #85 `audio.mixer.pcm1-playback-switch`, #86 `audio.wireplumber.playback-volume`, #87 `audio.mixer.pcm0-playback-volume`, #88 `audio.mixer.pcm1-playback-volume`, #89 `audio.mixer.headset-capture-volume`
91. `gpio.button.line` — waits for #33 `user.framelink.supplementary-groups`
92. `boot.config.camera-auto-detect`
93. `boot.config.dtoverlay-vc4-kms-v3d-noaudio`
94. `boot.cmdline.wifi-regdom` — waits for #11 `agent.adoption`
95. `eeprom.config`

---

## 4. Area detail

One diagram per area that waits on something, showing that area's own resources and
whatever they wait on. Nodes carry their position from §3. A **rounded** node belongs to
another area and is drawn here only because something in this one names it.

### `agent` — 4 resources, walked between #1 and #12

```mermaid
flowchart LR
  r1["1 · agent.version"]
  r6["6 · agent.keypair"]
  r11["11 · agent.adoption"]
  r12["12 · agent.device-name"]
  r11 --> r12
```

### `boot` — 6 resources, walked between #2 and #94

```mermaid
flowchart LR
  r2["2 · boot.config.dtoverlay-waveshare-panel"]
  r3["3 · boot.cmdline.fbcon-rotate"]
  r35["35 · boot.autologin.getty-tty1"]
  r92["92 · boot.config.camera-auto-detect"]
  r93["93 · boot.config.dtoverlay-vc4-kms-v3d-noaudio"]
  r94["94 · boot.cmdline.wifi-regdom"]
  r11(["11 · agent.adoption"])
  r32(["32 · user.framelink.account"])
  r34(["34 · unit.getty-tty1.enabled"])
  r2 --> r3
  r32 --> r35
  r34 --> r35
  r11 --> r94
```

### `stage` — 2 resources, walked between #4 and #55

```mermaid
flowchart LR
  r4["4 · stage.screen-owner"]
  r55["55 · stage.page-rendered"]
  r2(["2 · boot.config.dtoverlay-waveshare-panel"])
  r13(["13 · pkg.labwc"])
  r14(["14 · pkg.chromium"])
  r51(["51 · app.http.local-origin"])
  r2 --> r4
  r13 --> r55
  r14 --> r55
  r51 --> r55
```

### `unit` — 13 resources, walked between #5 and #58

```mermaid
flowchart LR
  r5["5 · unit.userconfig.disabled"]
  r8["8 · unit.fl-agent.content"]
  r9["9 · unit.fl-agent.enabled"]
  r10["10 · unit.fl-agent.running-matches-content"]
  r34["34 · unit.getty-tty1.enabled"]
  r42["42 · unit.cpu-performance.content"]
  r43["43 · unit.cpu-performance.enabled"]
  r50["50 · unit.xdg-desktop-portal.dropin-desktop"]
  r52["52 · unit.chromium-kiosk.content"]
  r53["53 · unit.chromium-kiosk.enabled"]
  r54["54 · unit.chromium-kiosk.running-matches-content"]
  r57["57 · unit.framelink-camera.content"]
  r58["58 · unit.framelink-camera.enabled"]
  r14(["14 · pkg.chromium"])
  r18(["18 · pkg.xdg-desktop-portal"])
  r20(["20 · pkg.gstreamer1.0-tools"])
  r21(["21 · pkg.gstreamer1.0-plugins-base"])
  r22(["22 · pkg.gstreamer1.0-libcamera"])
  r23(["23 · pkg.gstreamer1.0-pipewire"])
  r35(["35 · boot.autologin.getty-tty1"])
  r8 --> r9
  r8 --> r10
  r9 --> r10
  r42 --> r43
  r18 --> r50
  r35 --> r50
  r14 --> r52
  r35 --> r52
  r52 --> r53
  r52 --> r54
  r53 --> r54
  r20 --> r57
  r21 --> r57
  r22 --> r57
  r23 --> r57
  r35 --> r57
  r57 --> r58
```

### `system` — 2 resources, walked between #28 and #29

```mermaid
flowchart LR
  r28["28 · system.timezone"]
  r29["29 · system.locale"]
  r11(["11 · agent.adoption"])
  r11 --> r28
  r11 --> r29
```

### `swap` — 2 resources, walked between #30 and #31

```mermaid
flowchart LR
  r30["30 · swap.zram-active"]
  r31["31 · swap.no-file-backed"]
  r30 --> r31
```

### `user` — 2 resources, walked between #32 and #33

```mermaid
flowchart LR
  r32["32 · user.framelink.account"]
  r33["33 · user.framelink.supplementary-groups"]
  r5(["5 · unit.userconfig.disabled"])
  r5 --> r32
  r32 --> r33
```

### `apt` — 3 resources, walked between #37 and #39

```mermaid
flowchart LR
  r37["37 · apt.auto-upgrades-enabled"]
  r38["38 · apt.unattended-upgrades.allowed-origins"]
  r39["39 · apt.daily-timers.enabled-and-active"]
  r27(["27 · pkg.unattended-upgrades"])
  r27 --> r37
  r27 --> r38
```

### `identity` — 1 resource, walked at #40

```mermaid
flowchart LR
  r40["40 · identity.hostname"]
  r11(["11 · agent.adoption"])
  r11 --> r40
```

### `audio` — 9 resources, walked between #41 and #90

```mermaid
flowchart LR
  r41["41 · audio.modprobe.snd-usb-audio-index"]
  r83["83 · audio.xvf3800.gpo-x0d31-amp-enable"]
  r84["84 · audio.mixer.pcm0-playback-switch"]
  r85["85 · audio.mixer.pcm1-playback-switch"]
  r86["86 · audio.wireplumber.playback-volume"]
  r87["87 · audio.mixer.pcm0-playback-volume"]
  r88["88 · audio.mixer.pcm1-playback-volume"]
  r89["89 · audio.mixer.headset-capture-volume"]
  r90["90 · audio.alsa.stored-state"]
  r15(["15 · pkg.wireplumber"])
  r35(["35 · boot.autologin.getty-tty1"])
  r76(["76 · tool.xvf-host.installed"])
  r76 --> r83
  r41 --> r84
  r41 --> r85
  r15 --> r86
  r35 --> r86
  r41 --> r87
  r84 --> r87
  r86 --> r87
  r41 --> r88
  r85 --> r88
  r41 --> r89
  r87 --> r90
  r88 --> r90
  r89 --> r90
  r84 --> r90
  r85 --> r90
  r86 --> r90
```

### `cpu` — 1 resource, walked at #44

```mermaid
flowchart LR
  r44["44 · cpu.governor.performance"]
  r43(["43 · unit.cpu-performance.enabled"])
  r43 --> r44
```

### `session` — 1 resource, walked at #45

```mermaid
flowchart LR
  r45["45 · session.bash-profile-exec-labwc"]
  r13(["13 · pkg.labwc"])
  r35(["35 · boot.autologin.getty-tty1"])
  r13 --> r45
  r35 --> r45
```

### `labwc` — 3 resources, walked between #46 and #48

```mermaid
flowchart LR
  r46["46 · labwc.autostart.content"]
  r47["47 · labwc.autostart.executable"]
  r48["48 · labwc.rc-xml.touch-map"]
  r13(["13 · pkg.labwc"])
  r17(["17 · pkg.wlr-randr"])
  r13 --> r46
  r17 --> r46
  r46 --> r47
  r13 --> r48
```

### `display` — 1 resource, walked at #49

```mermaid
flowchart LR
  r49["49 · display.dsi2-transform"]
  r45(["45 · session.bash-profile-exec-labwc"])
  r46(["46 · labwc.autostart.content"])
  r47(["47 · labwc.autostart.executable"])
  r46 --> r49
  r47 --> r49
  r45 --> r49
```

### `app` — 6 resources, walked between #51 and #75

```mermaid
flowchart LR
  r51["51 · app.http.local-origin"]
  r71["71 · app.config.identity"]
  r72["72 · app.config.room"]
  r73["73 · app.config.livekit-url"]
  r74["74 · app.config.livekit-token"]
  r75["75 · app.config.immich-kiosk-url"]
  r11(["11 · agent.adoption"])
  r69(["69 · kiosk.listen-address"])
  r11 --> r71
  r11 --> r72
  r11 --> r73
  r71 --> r74
  r72 --> r74
  r73 --> r74
  r69 --> r75
```

### `wireplumber` — 1 resource, walked at #56

```mermaid
flowchart LR
  r56["56 · wireplumber.conf.camera-monitors-disabled"]
  r15(["15 · pkg.wireplumber"])
  r35(["35 · boot.autologin.getty-tty1"])
  r15 --> r56
  r35 --> r56
```

### `portal` — 2 resources, walked between #59 and #60

```mermaid
flowchart LR
  r59["59 · portal.permission-store.camera"]
  r60["60 · portal.camera-interface-published"]
  r19(["19 · pkg.xdg-desktop-portal-gtk"])
  r35(["35 · boot.autologin.getty-tty1"])
  r50(["50 · unit.xdg-desktop-portal.dropin-desktop"])
  r19 --> r59
  r35 --> r59
  r50 --> r60
  r19 --> r60
```

### `camera` — 1 resource, walked at #61

```mermaid
flowchart LR
  r61["61 · camera.pipewire-node.framelink-cam"]
  r56(["56 · wireplumber.conf.camera-monitors-disabled"])
  r58(["58 · unit.framelink-camera.enabled"])
  r58 --> r61
  r56 --> r61
```

### `kiosk` — 9 resources, walked between #62 and #70

```mermaid
flowchart LR
  r62["62 · kiosk.binary.pinned-release"]
  r63["63 · kiosk.offline-cache.dir"]
  r64["64 · kiosk.config.immich-url"]
  r65["65 · kiosk.config.immich-api-key"]
  r66["66 · kiosk.config.albums"]
  r67["67 · kiosk.config.offline-mode-enabled"]
  r68["68 · kiosk.config.offline-asset-count"]
  r69["69 · kiosk.listen-address"]
  r70["70 · kiosk.process.supervised"]
  r11(["11 · agent.adoption"])
  r62 --> r63
  r62 --> r64
  r11 --> r64
  r62 --> r65
  r11 --> r65
  r62 --> r66
  r11 --> r66
  r62 --> r67
  r67 --> r68
  r62 --> r69
  r69 --> r70
  r64 --> r70
  r65 --> r70
```

### `firmware` — 6 resources, walked between #77 and #82

```mermaid
flowchart LR
  r77["77 · firmware.xvf3800.image"]
  r78["78 · firmware.xvf3800.recognised"]
  r79["79 · firmware.xvf3800.authorised"]
  r80["80 · firmware.xvf3800.consent"]
  r81["81 · firmware.xvf3800.written"]
  r82["82 · firmware.xvf3800.verified"]
  r25(["25 · pkg.dfu-util"])
  r76(["76 · tool.xvf-host.installed"])
  r76 --> r78
  r77 --> r79
  r78 --> r79
  r79 --> r80
  r80 --> r81
  r25 --> r81
  r81 --> r82
```

### `gpio` — 1 resource, walked at #91

```mermaid
flowchart LR
  r91["91 · gpio.button.line"]
  r33(["33 · user.framelink.supplementary-groups"])
  r33 --> r91
```

**No diagram for 5 areas:** `journal`, `pkg`, `mount`, `tool`, `eeprom`. Nothing in them declares a
dependency, so there is no picture to draw — every resource in them is reached at its
position in §3 as soon as the gate is open.

---

## 5. The whole graph in one picture

**This one is dense, and that is the honest description of it.** 84 of the catalog's
95 resources touch an edge besides the gate's; 10 are listed underneath rather than drawn, because a
node with no arrows is a row in §3 and not a shape. Boxes group by area. Use §2 and §4
first — this is here for the times somebody needs the whole thing at once.

```mermaid
flowchart TD
  subgraph a_agent["agent"]
    r11["11 · agent.adoption"]
    r12["12 · agent.device-name"]
  end
  subgraph a_boot["boot"]
    r2["2 · boot.config.dtoverlay-waveshare-panel"]
    r3["3 · boot.cmdline.fbcon-rotate"]
    r35["35 · boot.autologin.getty-tty1"]
    r94["94 · boot.cmdline.wifi-regdom"]
  end
  subgraph a_stage["stage"]
    r4["4 · stage.screen-owner"]
    r55["55 · stage.page-rendered"]
  end
  subgraph a_unit["unit"]
    r5["5 · unit.userconfig.disabled"]
    r8["8 · unit.fl-agent.content"]
    r9["9 · unit.fl-agent.enabled"]
    r10["10 · unit.fl-agent.running-matches-content"]
    r34["34 · unit.getty-tty1.enabled"]
    r42["42 · unit.cpu-performance.content"]
    r43["43 · unit.cpu-performance.enabled"]
    r50["50 · unit.xdg-desktop-portal.dropin-desktop"]
    r52["52 · unit.chromium-kiosk.content"]
    r53["53 · unit.chromium-kiosk.enabled"]
    r54["54 · unit.chromium-kiosk.running-matches-content"]
    r57["57 · unit.framelink-camera.content"]
    r58["58 · unit.framelink-camera.enabled"]
  end
  subgraph a_pkg["pkg"]
    r13["13 · pkg.labwc"]
    r14["14 · pkg.chromium"]
    r15["15 · pkg.wireplumber"]
    r17["17 · pkg.wlr-randr"]
    r18["18 · pkg.xdg-desktop-portal"]
    r19["19 · pkg.xdg-desktop-portal-gtk"]
    r20["20 · pkg.gstreamer1.0-tools"]
    r21["21 · pkg.gstreamer1.0-plugins-base"]
    r22["22 · pkg.gstreamer1.0-libcamera"]
    r23["23 · pkg.gstreamer1.0-pipewire"]
    r25["25 · pkg.dfu-util"]
    r27["27 · pkg.unattended-upgrades"]
  end
  subgraph a_system["system"]
    r28["28 · system.timezone"]
    r29["29 · system.locale"]
  end
  subgraph a_swap["swap"]
    r30["30 · swap.zram-active"]
    r31["31 · swap.no-file-backed"]
  end
  subgraph a_user["user"]
    r32["32 · user.framelink.account"]
    r33["33 · user.framelink.supplementary-groups"]
  end
  subgraph a_apt["apt"]
    r37["37 · apt.auto-upgrades-enabled"]
    r38["38 · apt.unattended-upgrades.allowed-origins"]
  end
  subgraph a_identity["identity"]
    r40["40 · identity.hostname"]
  end
  subgraph a_audio["audio"]
    r41["41 · audio.modprobe.snd-usb-audio-index"]
    r83["83 · audio.xvf3800.gpo-x0d31-amp-enable"]
    r84["84 · audio.mixer.pcm0-playback-switch"]
    r85["85 · audio.mixer.pcm1-playback-switch"]
    r86["86 · audio.wireplumber.playback-volume"]
    r87["87 · audio.mixer.pcm0-playback-volume"]
    r88["88 · audio.mixer.pcm1-playback-volume"]
    r89["89 · audio.mixer.headset-capture-volume"]
    r90["90 · audio.alsa.stored-state"]
  end
  subgraph a_cpu["cpu"]
    r44["44 · cpu.governor.performance"]
  end
  subgraph a_session["session"]
    r45["45 · session.bash-profile-exec-labwc"]
  end
  subgraph a_labwc["labwc"]
    r46["46 · labwc.autostart.content"]
    r47["47 · labwc.autostart.executable"]
    r48["48 · labwc.rc-xml.touch-map"]
  end
  subgraph a_display["display"]
    r49["49 · display.dsi2-transform"]
  end
  subgraph a_app["app"]
    r51["51 · app.http.local-origin"]
    r71["71 · app.config.identity"]
    r72["72 · app.config.room"]
    r73["73 · app.config.livekit-url"]
    r74["74 · app.config.livekit-token"]
    r75["75 · app.config.immich-kiosk-url"]
  end
  subgraph a_wireplumber["wireplumber"]
    r56["56 · wireplumber.conf.camera-monitors-disabled"]
  end
  subgraph a_portal["portal"]
    r59["59 · portal.permission-store.camera"]
    r60["60 · portal.camera-interface-published"]
  end
  subgraph a_camera["camera"]
    r61["61 · camera.pipewire-node.framelink-cam"]
  end
  subgraph a_kiosk["kiosk"]
    r62["62 · kiosk.binary.pinned-release"]
    r63["63 · kiosk.offline-cache.dir"]
    r64["64 · kiosk.config.immich-url"]
    r65["65 · kiosk.config.immich-api-key"]
    r66["66 · kiosk.config.albums"]
    r67["67 · kiosk.config.offline-mode-enabled"]
    r68["68 · kiosk.config.offline-asset-count"]
    r69["69 · kiosk.listen-address"]
    r70["70 · kiosk.process.supervised"]
  end
  subgraph a_tool["tool"]
    r76["76 · tool.xvf-host.installed"]
  end
  subgraph a_firmware["firmware"]
    r77["77 · firmware.xvf3800.image"]
    r78["78 · firmware.xvf3800.recognised"]
    r79["79 · firmware.xvf3800.authorised"]
    r80["80 · firmware.xvf3800.consent"]
    r81["81 · firmware.xvf3800.written"]
    r82["82 · firmware.xvf3800.verified"]
  end
  subgraph a_gpio["gpio"]
    r91["91 · gpio.button.line"]
  end
  r2 --> r3
  r2 --> r4
  r8 --> r9
  r8 --> r10
  r9 --> r10
  r11 --> r12
  r11 --> r28
  r11 --> r29
  r30 --> r31
  r5 --> r32
  r32 --> r33
  r32 --> r35
  r34 --> r35
  r27 --> r37
  r27 --> r38
  r11 --> r40
  r42 --> r43
  r43 --> r44
  r13 --> r45
  r35 --> r45
  r13 --> r46
  r17 --> r46
  r46 --> r47
  r13 --> r48
  r46 --> r49
  r47 --> r49
  r45 --> r49
  r18 --> r50
  r35 --> r50
  r14 --> r52
  r35 --> r52
  r52 --> r53
  r52 --> r54
  r53 --> r54
  r13 --> r55
  r14 --> r55
  r51 --> r55
  r15 --> r56
  r35 --> r56
  r20 --> r57
  r21 --> r57
  r22 --> r57
  r23 --> r57
  r35 --> r57
  r57 --> r58
  r19 --> r59
  r35 --> r59
  r50 --> r60
  r19 --> r60
  r58 --> r61
  r56 --> r61
  r62 --> r63
  r62 --> r64
  r11 --> r64
  r62 --> r65
  r11 --> r65
  r62 --> r66
  r11 --> r66
  r62 --> r67
  r67 --> r68
  r62 --> r69
  r69 --> r70
  r64 --> r70
  r65 --> r70
  r11 --> r71
  r11 --> r72
  r11 --> r73
  r71 --> r74
  r72 --> r74
  r73 --> r74
  r69 --> r75
  r76 --> r78
  r77 --> r79
  r78 --> r79
  r79 --> r80
  r80 --> r81
  r25 --> r81
  r81 --> r82
  r76 --> r83
  r41 --> r84
  r41 --> r85
  r15 --> r86
  r35 --> r86
  r41 --> r87
  r84 --> r87
  r86 --> r87
  r41 --> r88
  r85 --> r88
  r41 --> r89
  r87 --> r90
  r88 --> r90
  r89 --> r90
  r84 --> r90
  r85 --> r90
  r86 --> r90
  r33 --> r91
  r11 --> r94
```

**Not drawn — 10 resources with no edge besides the gate's.** They wait for `agent.version` alone
and nothing waits for them, so their position in §3 is the whole of what there is to say:

- #6 `agent.keypair`
- #7 `journal.storage-persistent`
- #16 `pkg.pipewire-alsa`
- #24 `pkg.libspa-0.2-libcamera.absent`
- #26 `pkg.grim`
- #36 `mount.tmp.tmpfs`
- #39 `apt.daily-timers.enabled-and-active`
- #92 `boot.config.camera-auto-detect`
- #93 `boot.config.dtoverlay-vc4-kms-v3d-noaudio`
- #95 `eeprom.config`

---

## 6. What the shape says

| | |
|---|---|
| Resources in the catalog | **95** |
| Dependency edges, the gate's not counted | **97** |
| Resources that declare at least one dependency | **60** |
| Resources something else waits on, the gate not counted | **55** |
| Resources that wait for the gate alone and that nothing waits for | **10** |
| Areas | **26** |
| Longest chain, in resources | **6** |

**Behind the gate the graph is wide, not deep.** The longest chain in it is 6 resources long:

#5 `unit.userconfig.disabled` → #32 `user.framelink.account` → #35 `boot.autologin.getty-tty1` → #52 `unit.chromium-kiosk.content` → #53 `unit.chromium-kiosk.enabled` → #54 `unit.chromium-kiosk.running-matches-content`

So no resource in this catalog is more than 5 hops from something that gates nothing.
Depth is not what the DAG is for here; refusing to attempt doomed work is.

**What most things wait on.** *Waiting on it directly* counts the resources that name it
in `dependsOn`; *blocked behind it* counts everything that can never be attempted while it
is not `InSync`, which is the number that matters when one has escalated and the frame has
stopped acting. The first row is the gate, which nobody has to name.

| Position | Resource | Waiting on it directly | Blocked behind it |
|---|---|---|---|
| 1 | `agent.version` | 94 | 94 |
| 5 | `unit.userconfig.disabled` | 1 | 19 |
| 32 | `user.framelink.account` | 2 | 18 |
| 34 | `unit.getty-tty1.enabled` | 1 | 16 |
| 35 | `boot.autologin.getty-tty1` | 7 | 15 |
| 11 | `agent.adoption` | 11 | 13 |
| 62 | `kiosk.binary.pinned-release` | 6 | 9 |
| 13 | `pkg.labwc` | 4 | 6 |
| 41 | `audio.modprobe.snd-usb-audio-index` | 5 | 6 |
| 76 | `tool.xvf-host.installed` | 2 | 6 |

