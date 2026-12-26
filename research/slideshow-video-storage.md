# Slideshow Video Storage Research

## Decision

**None yet.** The options are at the end of this document; the operator chooses. Until then nothing in FrameLink turns slideshow videos on.

Everything marked *source* was read in the Immich Kiosk source at tags `v0.42.0` and `v0.48.1` on 2026-12-26. Everything marked *August* is desk research from August 2026 that has not been repeated. Nothing in this document was measured on a frame unless it says so.

## The Question

The frame has 2 GB of memory and one SD card. The operator wants videos in the slideshow without wearing the card out, with Immich Kiosk used the way it was designed. How should the frame store the videos Kiosk downloads?

Fixed by the operator:

- Videos play over the online route for now. Offline video is expected from upstream later.
- The SD card is the only storage. No external disk.
- Videos are not kept in memory; there is too little of it.
- No caching proxy in front of Immich. Kiosk would still write every video itself.
- No waiting on a pull request upstream, and no fork.

## How Kiosk Handles Videos

- Kiosk reads the whole video into memory, writes it to a file, serves that file, and deletes it 10 minutes after its last use. The next showing downloads and writes it again (*source*: `internal/video/video.go`, `MaxAge` in `main.go`).
- The folder is `os.TempDir()/immich-kiosk/videos`. There is no setting for it. Go's `os.TempDir()` follows `TMPDIR`, so that variable is the only lever.
- Kiosk removes the whole folder with `os.RemoveAll` when it shuts down. A layer that keeps deleted videos has to survive that too, not only the 10-minute clean-up.
- Videos are off by default. `KIOSK_SHOW_VIDEOS=true` or `show_videos=true` in the page address turns them on.
- Offline mode forces videos off (`internal/routes/routes_offline.go`, line 61 in `v0.42.0`). `v0.48.1`, released 2026-11-30, still does so.
- Still images are never written to disk on the online route. They pass through memory.
- `v0.42.0` requires Immich 3.0.3 or newer and `v0.48.1` requires 3.2.0. An older server makes Kiosk exit at start.

### On a v2 Frame

The agent runs Kiosk as a child process, so Kiosk sees the frame's own `/tmp`, which is a tmpfs of about 1 GB (`mount.tmp.tmpfs`). **Turning videos on without setting `TMPDIR` would put them in memory**, which the operator ruled out. The browser alone was measured at about 1.7 GB after hours of slideshow (August 2026), and the memory watchdog restarts it when available memory falls under 350 MB.

## Wear Estimate

Every video shown is written once in full, so what counts is all videos together:

`slides per day × share of videos × average size`

For a sample library of 2,449 items with 284 videos (11.6 %, average 37 MB, largest 303 MB) and 30-second slides:

| | Estimate |
|---|---|
| Videos shown per day | at most 334 |
| Written per day | at most 12.4 GB |
| Written per year | at most 4.5 TB |
| Written if each video is kept after its first download | 10.5 GB, once |

It is an upper bound because a video longer than its slide time lowers the number of slides. The sizes are of the original files; Kiosk fetches Immich's playback version, which can be smaller. An album with a larger share of videos raises the figure.

Endurance of 128 GB cards, derived from the hours of video recording that the makers state, because none of them publishes a total for bytes written (*August*):

| Card | Derived endurance | At 4.5 TB a year and four times write amplification |
|---|---|---|
| SanDisk High Endurance | ~117 TB | ~6 years |
| SanDisk MAX Endurance | ~702 TB | ~39 years |
| Samsung PRO Endurance | ~820 TB | ~45 years |
| Ordinary card | not published; field estimates run from a few TB to a few tens of TB | under 1 to about 2 years |

The four-times factor is an assumption on the safe side, not a measurement.

## Storage Layers That Were Ruled Out

The operator asked for storage where deleting a file and downloading the same file again costs no new write (*August*):

- **ZFS deduplication** frees a block the moment its last reference is gone and has no grace period, so the second download is a full write. See [OpenZFS deduplication is good now and you shouldn't use it](https://despairlabs.com/blog/posts/2024-10-27-openzfs-dedup-is-good-dont-use-it/).
- **VDO** does what was asked when the file system above it is mounted without `discard`. It needs at least about 460 MB of memory and about 4.5 GB of card space, and the Raspberry Pi kernel for the Pi 5 (`rpi-6.12.y`) is built without `CONFIG_DM_VDO`. See the [VDO design document](https://docs.kernel.org/admin-guide/device-mapper/vdo-design.html).
- **Deduplication after the fact** (Windows Data Deduplication, `duperemove`, `jdupes`) writes the file in full first and removes the duplicate later, so it saves space and no writes. See [Understanding Data Deduplication](https://learn.microsoft.com/en-us/windows-server/storage/data-deduplication/understand).
- **Deduplicating FUSE file systems** (SDFS, lessfs, ddumbfs) have had no release since 2017 or earlier, and SDFS needs about 3 GB of memory.
- **f2fs or btrfs in a file on the card** gains nothing: f2fs loses its alignment with the flash, and video does not compress.

## A Keep-Layer of Our Own

No existing tool delays a delete and reuses the file when it comes back. A small FUSE program could, built on libfuse's [passthrough_hp example](https://github.com/libfuse/libfuse/blob/master/example/passthrough_hp.cc). Estimated at 300 to 600 lines (*August*). It mounts on Kiosk's video folder and does four things:

1. **Delete:** move the file into a hidden folder on the same file system instead of removing it, and note when it may really go.
2. **Create:** when a file with the same name comes back, return the kept file instead of an empty one. Kiosk names a video after its Immich asset id, so the name identifies the video.
3. **Write:** compare each block with what the kept file already holds and skip it when equal. Fall back to a real write from the first difference on.
4. **Clean up:** remove kept files when their time is up or the folder passes its size limit.

Points that need care: a lock per file, so clean-up cannot take a file that is being reused; ignoring the truncate that comes with creating a file; and the `os.RemoveAll` at shutdown, which must land as deletes in the keep-layer and not remove the mount itself.

## Options

| | What the frame gets | Change | Price or risk |
|---|---|---|---|
| **a** | Videos, with the real wear measured in a day | `TMPDIR` for the Kiosk child points at a folder on the card, videos on, online route | At most about 4.5 TB a year by the estimate above |
| **b** | Each video written once | Option a plus the keep-layer | Custom code to build and maintain, and some memory |
| **d** | Stored photos keep working when Immich is down | None; check each Kiosk release for offline video | No videos until upstream adds them |

There is no option c; it was keeping videos in memory, which the operator had already ruled out.

**Advice:** a first. Option b builds on the same folder, so it can follow if the measurement is too high. Option b is closest to the storage the operator asked for.

### What Options a and b Touch

- `src/FrameLink.Agent/Kiosk/KioskProcess.cs`: `Environment` gains `TMPDIR` and `KIOSK_SHOW_VIDEOS`. The folder has to be on the card and exist before Kiosk starts.
- `src/FrameLink.Agent/Resources/AppResources.cs`: `SlideshowBase` contains `use_offline_mode=true`, which forces videos off, so it has to go while videos are on.
- `reference/resource-catalog.md`: new entries beside `kiosk.config.offline-mode-enabled`.

**The price of the online route:** without `use_offline_mode=true` the frame shows no stored photos when Immich is unreachable. The operator accepted that for now.

### Proof

1. Read the card's write counter in `/proc/diskstats` before and after 24 hours of slideshow with videos on, and compare it with 24 hours without.
2. Watch available memory over the same day; it has to stay above 350 MB.
3. For option b: play the same video twice, more than 10 minutes apart. The second showing has to write almost nothing.

## Beside the Question: the Stored Photos Never Change

With `use_offline_mode=true` and offline mode enabled, the page asks Kiosk for stored items at every slide, also while Immich is reachable (*source*: `internal/templates/views/views_home.templ`). The store is filled only when it is empty or expired, and expiry is off unless `KIOSK_OFFLINE_MODE_EXPIRATION_HOURS` is set.

The agent sets `use_offline_mode=true`, enables offline mode and does not set an expiry. By the source, **such a frame keeps showing the first 200 items it downloaded: new photos never appear, and a change of album has no effect until the store is emptied.** This was read in the code and has not been checked on a frame.

Setting the expiry to 24 hours, for example, makes Kiosk empty the store and download a fresh selection once a day while Immich is reachable. When Immich is down it keeps the old set.

## Not Checked

- The model and endurance of the SD card in the development frame.
- Which albums the frames show and their share of videos.
- The version of the Immich server.
- How well a Pi 5 plays these videos in Chromium.
