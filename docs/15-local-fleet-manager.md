# Software Build Guide 15 - The Fleet Manager on Your Workstation

Run the Fleet Manager on your own Windows PC as a container: the web console, the call server, the software every frame runs and the cards for new frames, all from one image with one name. This is the guide in daily use; [guide 14](14-fleet-manager-deployment.md) puts the same image on an always-on server and is deferred until a release has been cut. The container runs in WSL containers, a part of Windows that is driven with the command `wslc` and comes with WSL (`wsl --update` installs it); Docker is not needed. Every step runs on the workstation, in Git Bash, from the folder that holds this repository. Use an ordinary window: `wslc` keeps a separate set of containers and storage for windows opened with **Run as administrator**, so a Fleet Manager started there cannot be seen from anywhere else. Steps 1 and 2 are the only ones with a line that needs an administrator window, and they say which. In the commands, `10.20.30.200` is this workstation's address on the house network; where yours differs, set `FRAMELINK_LAN_IP` for the start script and use your own address in the rest. **About the captured output:** every EXPECTED OUTPUT block is real output from this workstation, taken with version 3.0.5 of `wslc`. Image digests, container ids, call server ids, sizes and times will differ on yours. Where something was not captured, LOOK FOR says so.

---

<a id="1-reserve-the-media-ports-windows-lends-out"></a>
<img src="https://img.shields.io/badge/STEP_01-Reserve_the_media_ports_Windows_lends_out-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 01 - Reserve the media ports Windows lends out"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

Video calls need sixty numbered network channels, and Windows treats those same sixty numbers as scratch space it can lend to any program that asks. A number that is lent out when the call server starts is a call that loses its sound or picture.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Tell Windows once, permanently, to stop lending those sixty numbers to anybody. It is a single command, it opens nothing, and it survives restarts.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

The UDP range `50000-50059` is published one-to-one: port *n* of this PC leads to port *n* in the container and to nothing else. The call server tells a frame this PC's address together with the port number it opened *inside* the container, so a frame that sends to port `50000` of this PC reaches it only while that same number leads there. Publish the range under other numbers and calls connect for nobody, with no error printed anywhere.

Windows hands out temporary ports from 49152 upwards, so the whole media range lies inside the pool that any program can be given a number from, and it keeps that number for as long as it likes. This was measured in August 2026, when the range was still two hundred wide and Docker ran the container: one attempt published 198 of 200, because a Windows service and Microsoft Teams each held one, and another attempt did not start at all. It was not measured again with `wslc`, and the reason for this step has not changed with it.

Sixty is plenty. The call server takes one port for each participant's connection, and a household is a handful of frames. To widen the range, widen both ends together: `numberofports` here, and `-MediaUdpEnd` of the start script in step 8, which passes the number on to the call server.

Line 1 shows the pool Windows lends from. Line 2 shows which ranges are already withheld from it. Line 3 adds the reservation if it is not there yet, so a second run changes nothing. Line 4 shows the result. `store=persistent` makes it survive a restart. **Line 3 needs a Git Bash window opened with Run as administrator; close that window afterwards.** Windows refuses to reserve a range while a program holds a port in it, which is why a restart of the PC is the reliable way out of a refusal: straight after it nothing has taken one yet.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
netsh int ipv4 show dynamicport udp
netsh int ipv4 show excludedportrange protocol=udp
netsh int ipv4 show excludedportrange protocol=udp | grep -qE '^ +50000 +50059' || netsh int ipv4 add excludedportrange protocol=udp startport=50000 numberofports=60 store=persistent
netsh int ipv4 show excludedportrange protocol=udp
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text

Protocol udp Dynamic Port Range
---------------------------------
Start Port      : 49152
Number of Ports : 16383


Protocol udp Port Exclusion Ranges

Start Port    End Port      
----------    --------      
     50000       50059     *
     56111       56210      
     60094       60193      
     60194       60293      

* - Administered port exclusions.


Protocol udp Port Exclusion Ranges

Start Port    End Port      
----------    --------      
     50000       50059     *
     56111       56210      
     60094       60193      
     60194       60293      

* - Administered port exclusions.

```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

The row `50000       50059     *`, where the star means that somebody reserved it on purpose. It appears twice because lines 2 and 4 print the same table. **This capture was taken on a PC where the reservation was already in place, so line 3 printed nothing.** On a first run the row is missing from the first table, line 3 answers `Ok.`, and the row is in the second table. The other ranges belong to other software and will differ. `The requested operation requires elevation` means the window is not an administrator one. `The process cannot access the file because it is being used by another process` means a program holds one of the sixty right now: restart the PC and run line 3 first.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

The sixty numbers that sound and picture travel over now belong to FrameLink and to nothing else on this PC, permanently.

<a id="2-let-the-frames-through-the-windows-firewall"></a>
<img src="https://img.shields.io/badge/STEP_02-Let_the_frames_through_the_Windows_firewall-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 02 - Let the frames through the Windows firewall"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

Windows blocks programs on this PC from being reached by other devices until a rule allows it. The Fleet Manager looks perfectly healthy from this PC itself, and the frames simply never arrive.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Add two rules that open exactly the ports the frames need, and only on a network you have marked as private.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

The ports of a WSL container are opened on this PC by an ordinary Windows process, so the ordinary Windows Defender Firewall decides who may reach them. (The separate Hyper-V firewall, which governs a Linux machine that shares this PC's network, plays no part.) A connection from this PC to itself never passes the firewall, which is why every check on `127.0.0.1` succeeds whether or not these rules exist. Only another device can prove them, and step 8 does.

TCP `5199` is the console and the frames' own connection. TCP `7880` is the call server's front door and TCP `7881` its way in for a network that blocks UDP. UDP `50000-50059` is the sound and picture itself. The rules hold for the `Private` profile, so they close by themselves when this PC joins a network that is marked public.

Line 1 shows how Windows has marked the network this PC is on. Lines 2 and 3 add the rules when they are not there yet. Line 4 lists them. **Lines 2 and 3 need a Git Bash window opened with Run as administrator; close that window afterwards.**

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
powershell -NoProfile -Command "(Get-NetConnectionProfile).NetworkCategory"
powershell -NoProfile -Command "if (-not (Get-NetFirewallRule -Name 'FrameLink-TCP' -ErrorAction SilentlyContinue)) { New-NetFirewallRule -Name 'FrameLink-TCP' -DisplayName 'FrameLink Fleet Manager (TCP)' -Direction Inbound -Protocol TCP -LocalPort 5199,7880,7881 -Profile Private -Action Allow }"
powershell -NoProfile -Command "if (-not (Get-NetFirewallRule -Name 'FrameLink-UDP' -ErrorAction SilentlyContinue)) { New-NetFirewallRule -Name 'FrameLink-UDP' -DisplayName 'FrameLink calls (UDP)' -Direction Inbound -Protocol UDP -LocalPort 50000-50059 -Profile Private -Action Allow }"
powershell -NoProfile -Command "Get-NetFirewallRule -Name 'FrameLink-*' | Format-Table Name,Enabled,Profile,Action"
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
Private
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

`Private`. **That is the output of line 1 only. Lines 2 to 4 were not run and their output was not captured**, because this workstation already lets its own network in by another rule and changing its firewall was not part of the session. When you run them, line 4 has to list `FrameLink-TCP` and `FrameLink-UDP`, both enabled and both `Allow`. If line 1 says `Public`, the rules will not apply: open the properties of your network in the Windows settings and mark it as private. `Access is denied` on lines 2 and 3 means the window is not an administrator one.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

The frames' connection, the calls and nothing else have a way in to this PC. You have not proven it yet; that takes another device, in step 8.

<a id="3-build-the-frame-programs-and-the-fleet-manager-image"></a>
<img src="https://img.shields.io/badge/STEP_03-Build_the_frame_programs_and_the_Fleet_Manager_image-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 03 - Build the frame programs and the Fleet Manager image"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

The Fleet Manager and the programs that run on a frame are source code, and a container can only run a finished, packaged program.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Run two scripts. The first makes the two programs for the frames, the second packs them together with the server into one image, starts that image, and refuses to call it a success until it answers.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

`fl.py build` makes two programs for the small computer in a frame. **`fl-agent`** is the software that runs a frame. **`fl-starter`** is a small program that goes on a new card and does one thing: it fetches the agent from your Fleet Manager when the frame is first switched on (step 11). A container builds both, and the first run downloads the tools for that, which takes a few minutes.

`build-image.sh` compiles the server into one self-contained program and puts it on a small Debian with four extra packages. It copies the two frame programs into the image as they are at that moment. From then on that copy is fixed: building a newer agent changes nothing in an image that exists already. That makes one image name decide what the whole house runs, because a frame asks its Fleet Manager every hour which agent it should have and then **matches** the answer, newer or older. Without `fl-agent` in it the image is still a working Fleet Manager that offers no agent, and without `fl-starter` it cannot make a card. The script says `NONE` for whichever is missing. When a program is there and the small file with its version is not, it stops with `has no version file`, and running `fl.py build` again puts that right. It also stops when a program is there that was made from another commit than the one you are packing, or from changes that were not committed, because the whole house would move to that program. The message says which program it is and what to run. When there are changes that were not committed, commit them first.

The version is the commit the code was built from. `.dirty` behind it means there were changes that were not committed, so nobody can build exactly that again. The name of the image has a `-` where the version has a `+`, because an image name may not hold a `+`.

`context` is how much of this repository went into the build. A file named `.dockerignore` keeps the rest out, and a number that suddenly runs into gigabytes means it no longer does.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
python tools/harness/fl.py build
bash deploy/fleet-manager/build-image.sh
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
==> Building src/FrameLink.Agent and fl-starter for linux-arm64 in framelink-build:cross-amd64
    version 0.0.0+54f8d06
...
  OK  fl-agent  11,654,568 bytes  sha256 7575a1bbf4e9d1e93eb1017f509eaa8272d77e40db7eced38e916b008e87121b
  OK  fl-starter 1.0.0  6,752,600 bytes  sha256 1b5cde38f76b2563797c9212099d0553ceffd63370248fbe36fbf752eb10b6b5
[image] repo=<your folder>
[image] version=0.0.0+54f8d06  tag=framelink/fleet-manager:0.0.0-54f8d06
[image] rid=linux-x64
[image] frame program: linux-arm64 fl-agent 0.0.0+54f8d06
[image] frame program: linux-arm64 fl-starter 1.0.0
[image] wslc build ...
...
  [build] [image] context: 402 files, 25M
...
[image] smoke test: starting the image with no configuration (§3.2's unconfigured state)
[image] container eb318e93c03c on 127.0.0.1:57010
[image] unconfigured instance names its own variable, as §3.2 requires
[image] the web console is served
[image] the image carries fl-agent 0.0.0+54f8d06 for the frames
[image] the image carries fl-starter 1.0.0 for the frames
[image] image framelink/fleet-manager:0.0.0-54f8d06  177635860 bytes
[image] digest sha256:95ad70a69f8ae125b6bef8d4b08cb5e31bfc2188ca5bfbcd46c89146f93d2a0b
[image] done. Start it with FRAMELINK_IMAGE=framelink/fleet-manager:0.0.0-54f8d06
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

Two lines that start with `OK`, one for each program. Then, from the second script: `the web console is served`, and one `the image carries ...` line for each program, with the same versions as the two `OK` lines. The script asked the running image for all of that; it did not assume it. The `...` lines stand for a long list of build progress that matters only when something fails, and the folder on the `repo=` line is left out here. **Write down the name on the last line.** Step 6 needs it, and going back to an older version later is nothing more than naming an older one. If the script stops with `ERROR`, the text behind it says what was wrong, and nothing you had before has changed.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

You have one image that holds the server, the call server's settings and both frame programs. It has been proven to start on this PC, and its name will never mean anything else.

<a id="4-create-the-volume-that-must-outlive-everything"></a>
<img src="https://img.shields.io/badge/STEP_04-Create_the_volume_that_must_outlive_everything-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 04 - Create the volume that must outlive everything"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

Everything the Fleet Manager knows about your frames (which ones you adopted, what you named them, and the secret that lets them make calls) lives in one small file. If that file is ever lost, every frame in the house becomes a stranger the server has never met.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Create the storage for that file by hand, once, so that nothing else ever creates or replaces it.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

A *volume* is storage that belongs to no container: containers come and go, and it stays. `wslc` creates a volume by itself when a container asks for one that does not exist, silently and empty. That is a trap here, because one typing error would then start a Fleet Manager that looks healthy and has never heard of your frames. So the start script in step 8 refuses to start when this volume is missing, and refuses one without a database in it unless you tell it that you are starting a new fleet.

The volume holds the fleet database and the call server. In that database is each frame's public key, which is what adoption ties to a name. Lose it and every frame has to be adopted again by hand. Card images go into a second volume, `framelink-images`, which the scripts create by themselves, because everything in that one can be downloaded or made again.

`wslc volume create` answers with an error when the volume exists already, so the command asks first and a second run does nothing.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
wslc volume inspect framelink-data > /dev/null 2>&1 || wslc volume create framelink-data
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
framelink-data
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

One line with the name of the volume. On every later run the command prints nothing at all, which means the volume is already there. The first `wslc` command after Windows has started can take a quarter of a minute, because it starts the small virtual machine that the containers live in.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

The one piece of storage that has to survive every future mistake exists, apart from everything that is about to use it.

<a id="5-move-an-existing-fleet-database-into-the-volume"></a>
<img src="https://img.shields.io/badge/STEP_05-Move_an_existing_fleet_database_into_the_volume-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 05 - Move an existing fleet database into the volume"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

You may already have a Fleet Manager database in an ordinary Windows folder, with frames adopted into it. Letting the container use that folder directly looks like it works, and can quietly damage the file.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Copy the database into the volume once, with a script that checks that the copy is identical and never changes the folder it came from. For a new fleet, skip this step.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

**Why a copy and not a shared folder.** A Windows folder reaches a Linux container over a file protocol, and the locks that keep two programs from writing to one database at the same time do not survive the crossing. Measured in August 2026 with Docker: while a Windows program held the database locked, a write from the container succeeded in fifty milliseconds, and afterwards the two sides disagreed about what the file said. No error appeared anywhere. `wslc` shares Windows folders over such a protocol too, and the measurement was not repeated there.

**What the script does.** It sends the files into the volume, gives them to the user the Fleet Manager runs as (number `10001`), and compares a checksum of the copy with one of the original. A volume that already holds a database is left alone, because a second run is far more likely to be a repeat than a wish to put an older copy over a live fleet.

**When it refuses.** A file `framelink.db-wal` beside the database means that a Fleet Manager still has it open, or that one was killed instead of stopped. That file is a log with the newest changes, and `framelink.db` alone is then the fleet as it was some hours ago. If a Fleet Manager is running, stop it and the log disappears. If none is, repair a copy: put `framelink.db`, `framelink.db-wal` and `framelink.db-shm` together in an empty folder, open the copy there once with `python -c "import sqlite3; c=sqlite3.connect('framelink.db'); print(c.execute('PRAGMA integrity_check').fetchone()); c.execute('PRAGMA wal_checkpoint(TRUNCATE)'); c.close()"`, check that it said `ok` and that the two extra files are gone, and import from that folder.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
bash deploy/fleet-manager/import-database.sh ~/framelink-control-data
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
[import] source <your folder>
[import] volume framelink-import-proof
[import] volume framelink-import-proof exists
[import] source sha256 82ed379e8c9ac432733fb2e7a5e2f462cde5cf576cb0ed3f961d3754fcd6d0b7
[import] imported sha256 82ed379e8c9ac432733fb2e7a5e2f462cde5cf576cb0ed3f961d3754fcd6d0b7 — byte for byte identical
total 112
drwxr-xr-x 2 10001 10001   4096 Dec 26 04:00 .
drwxr-xr-x 1 root  root    4096 Dec 26 04:00 ..
-rw-r----- 1 10001 10001 106496 Dec 26 04:00 framelink.db
[import] done. The source directory was not modified.
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

The two long `sha256` values must be the same, and the line that says `byte for byte identical` is the point of the step. Below it stands one `framelink.db` that belongs to `10001 10001`. **This capture is of a test database going into a test volume, so yours says `framelink-data` where it says `framelink-import-proof`; the folder on the first line is left out.** On a second run the script prints the checksum of the database that is already there and `nothing to do`. If it says that the database is still open, read the last paragraph above.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

Your frames' identities, names and settings are in the volume, proven identical to the original, and the original is still where it was.

<a id="6-rehearse-on-a-copy-of-the-data"></a>
<img src="https://img.shields.io/badge/STEP_06-Rehearse_on_a_copy_of_the_data-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 06 - Rehearse on a copy of the data"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

You want to know that this image works with your data before the frames depend on it, and without a test changing anything they rely on.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Start a second Fleet Manager that only this PC can reach, on a copy of the data.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

`wslc-up.ps1 -Rehearsal` starts a separate Fleet Manager with a container name, network, ports and volumes of its own. It listens on `127.0.0.1`, the address by which a PC reaches only itself, so no frame can find it: the console on `5299`, the call server on `7890` and `7891`, and ten media ports from `42000`. It refuses to run on the real volume.

Line 1 removes an earlier rehearsal, if there is one. Line 2 makes the volume for the copy. Line 3 fills it, from a source it can only read; it stops if the source has a `framelink.db-wal`, because then a Fleet Manager is running on it and a copy would not be whole (step 9 shows how to stop it cleanly). Lines 4 and 5 ask for the password you will sign in to the console with, at least 24 characters, and keep it in this window only. The start script hands it to the container by name, so it is in no command, no list of processes and no file. Line 6 names the image from step 3; use your own.

For a new fleet there is nothing to copy: leave line 3 out and add `-AllowEmptyData` to the last line, here and once in step 8.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/fleet-manager/wslc-down.ps1 -Rehearsal
wslc volume inspect framelink-data-rehearsal > /dev/null 2>&1 || wslc volume create framelink-data-rehearsal
MSYS_NO_PATHCONV=1 wslc run --rm -v framelink-data:/from:ro -v framelink-data-rehearsal:/to debian:trixie-slim sh -c 'test -e /from/framelink.db && test ! -e /from/framelink.db-wal && rm -f /to/framelink.db* && cp -a /from/. /to/ && ls -l /to'
read -rsp 'operator password (24 characters or more): ' FRAMELINK_OPERATOR_PASSWORD
export FRAMELINK_OPERATOR_PASSWORD
export FRAMELINK_IMAGE=framelink/fleet-manager:0.0.0-54f8d06
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/fleet-manager/wslc-up.ps1 -Rehearsal
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
[down] there is no container framelink-rehearsal; nothing to do
total 960
-rw-r----- 1 10001 10001 978944 Sep 23 20:05 framelink.db
drwxr-xr-x 2 10001 10001   4096 Aug 16 18:43 livekit
[up] started framelink-rehearsal from framelink/fleet-manager:0.0.0-54f8d06, restart policy 'no'
[up] healthy
[up] http://127.0.0.1:5299 answers
[up] the web console is served
[up] the call server answers on http://127.0.0.1:7890/, with 10 media ports published
[up] agent offered to the frames: 0.0.0+54f8d06
[up] done. Console: http://127.0.0.1:5299/
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

`framelink.db` in the short list, then a series of `[up]` lines that ends in `done`. The script asked every one of those questions itself: a line that reads `the web console is served` means it fetched a file of the console and got it. The whole thing takes about three quarters of a minute. **The volume for the copy already existed when this was captured, so line 2 printed nothing; the first time, it prints the volume's name. The password question of line 4 was answered by a script, so its text is not in the block.** A line that starts with `[up] ERROR:` says what is missing and what to do about it, and then nothing was started.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

A complete Fleet Manager runs on a copy of your data, where no frame can reach it, and the real data has only been read.

<a id="7-prove-the-console-and-the-call-server"></a>
<img src="https://img.shields.io/badge/STEP_07-Prove_the_console_and_the_call_server-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 07 - Prove the console and the call server"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

A container that says it is healthy has only looked at itself. You want to have seen the console with your own frames in it, and to know that the call server really started.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Ask it from outside the container, then open the console in a browser and sign in.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

Line 1 is the question the container's own health check asks. Line 2 is what the browser asks before anybody has signed in: `"configured":true` means your password arrived. It shows neither the password nor any part of it. Line 3 asks the call server whether it listens.

Lines 4 and 5 read the log. The call server, LiveKit, is a program of its own that the Fleet Manager starts and watches over. The first time, the Fleet Manager downloads the one version it was built for, compares it with a checksum that is fixed in this repository, and refuses it when they differ. It keeps the program in the data volume, so a copy of the volume has it already and nothing is downloaded again.

In the last line, `rtc.portICERange` must be the media ports the script published. `nodeIP` is the address the call server gives to a frame for sound and picture. In a rehearsal that is the container's own address, which no frame can reach, and that is right for a rehearsal: it proves everything but a call. In step 8 it has to be this PC's address.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
curl -fsS -w '\n' http://127.0.0.1:5299/healthz
curl -fsS -w '\n' http://127.0.0.1:5299/api/status
curl -fsS -o /dev/null -w '%{http_code}\n' http://127.0.0.1:7890/
wslc logs framelink-rehearsal 2>&1 | grep -A1 LiveKitService
wslc logs framelink-rehearsal 2>&1 | grep -o 'starting LiveKit server.*'
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
ok
{"configured":true,"variable":"FRAMELINK_OPERATOR_PASSWORD"}
200
info: FrameLink.Control.LiveKit.LiveKitService[1810]
      LiveKit 1.13.5 started as pid 22, signalling on port 7890.
starting LiveKit server	{"portHttp": 7890, "nodeID": "ND_qwAbU7uXq5tU", "nodeIP": "172.21.0.2", "version": "1.13.5", "bindAddresses": ["0.0.0.0"], "rtc.portTCP": 7891, "rtc.portICERange": [42000, 42009]}
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

`ok`, then `"configured":true`, then `200`, then `LiveKit ... started`. Now open `http://127.0.0.1:5299` in a browser and sign in: your frames must be in the list, under the names you gave them. They are shown as out of contact, because they talk to another address. A frame that is not in the list means that the copy came from the wrong database. If the last line is missing, wait a few seconds and run lines 4 and 5 again. `refused: the download does not match` in the log means that the call server was not what it should be; the Fleet Manager then runs without calls, and that is on purpose.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

You have seen your own fleet in the new console, and the call server running beside it. What is left is to let the frames in.

<a id="8-take-over-the-address-the-frames-know"></a>
<img src="https://img.shields.io/badge/STEP_08-Take_over_the_address_the_frames_know-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 08 - Take over the address the frames know"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

A frame remembers one address for its Fleet Manager and never looks for another. Whatever answers there is the Fleet Manager, so the change has to happen at that address.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Make sure nothing else answers at the address, stop the rehearsal, and start the same image without the word rehearsal.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

Nothing has to be done to any frame. Each one keeps trying its remembered address, `http://10.20.30.200:5199` here, and connects within a minute of something answering there. Without `-Rehearsal` the start script uses the real volume, opens port `5199` and the call ports to the whole network, and tells the call server to give out this PC's own address. It stops when this PC does not have that address, when another program answers on `5199`, and when another container runs on the same volume.

Two things can change on a frame when it connects. It takes the agent that is inside this image, newer or older than the one it runs. And when its call settings are new to it, it restarts once to prove that they survive a restart. A frame that keeps restarting is a fault; one restart is not.

**After a restart of Windows** the Fleet Manager does not come back by itself: run lines 4 to 7 of step 6 again, without `-Rehearsal`. Adding `-RestartPolicy always` makes `wslc` start it again whenever it ends by itself. That should also bring it back at the first use of `wslc` after Windows has started, but nobody has tried that yet.

**Two limits of this setup.** The connection is plain HTTP, so your password crosses the house network unprotected when you sign in from another device. And every frame reaches the container from one and the same address, that of the container's network, so the limit on how often a stranger may knock is shared by the whole house. Both are acceptable at home and nowhere else, and [guide 14](14-fleet-manager-deployment.md) is the setup without them.

**Going back.** If the Fleet Manager you ran before was a container, start its image again (step 9). If you started it by hand with `dotnet run`, stop this one with `wslc-down.ps1`, unpack a backup from step 9 into a new, empty folder, and point the old one at that folder. Do not point it at the folder you imported from: that one stopped where you left it, and every change since is only in the volume.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
curl -sS -m 3 http://127.0.0.1:5199/healthz
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/fleet-manager/wslc-down.ps1 -Rehearsal
powershell -NoProfile -ExecutionPolicy Bypass -File deploy/fleet-manager/wslc-up.ps1
wslc logs framelink-dev 2>&1 | grep -o 'nodeIP": "[^"]*"'
wslc logs framelink-dev 2>&1 | grep 'is online'
wslc volume ls
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
[up] started framelink-rehearsal from framelink/fleet-manager:0.0.0-54f8d06, restart policy 'no'
[up] healthy
[up] http://127.0.0.1:5299 answers
[up] the web console is served
[up] the call server answers on http://127.0.0.1:7890/, with 10 media ports published
[up] agent offered to the frames: 0.0.0+54f8d06
[up] done. Console: http://127.0.0.1:5299/
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

**The real start was not captured when this guide was written, so the block shows the `[up]` lines of the rehearsal of step 6 instead.** Expect the same lines with these differences: the name `framelink-dev`, the port `5199`, a second `answers` line for `http://10.20.30.200:5199`, the call server on `http://10.20.30.200:7880/`, and 60 media ports in place of 10.

Line 1 must **fail**, with a message that it could not connect to port 5199. If it says `ok`, another Fleet Manager is still running: stop that one first. Line 4 must say `nodeIP": "10.20.30.200"`, this PC's own address. Line 5 prints a line for each frame that has connected, and it is the one that decides whether this worked: run it again until every frame is there, which should take about a minute. Line 6 shows that `framelink-data` is where it was.

Then take a telephone that is on the house Wi-Fi and open `http://10.20.30.200:5199/healthz`. It must say `ok`. If it does so on this PC and not on the telephone, the firewall rules of step 2 are missing. Open the console, check that every frame is listed under its own name and that none waits for adoption, and make one call from a frame. That call is the only proof that sound and picture get through.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

The Fleet Manager your frames talk to is this container, at the address they already knew, with every frame under its own name.

<a id="9-back-up-the-database-and-roll-back"></a>
<img src="https://img.shields.io/badge/STEP_09-Back_up_the_database_and_roll_back-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 09 - Back up the database and roll back"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

There is no backup button in FrameLink, the one file that matters is inside a volume you cannot open from Explorer, and sooner or later a new version will behave worse than the one before it.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Stop the server for a few seconds, copy the volume into one small file, and start it again. Going back to an older version is separate and simpler: name the older image and run the start script again.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

**Stopping first is what makes the copy whole.** While it runs, the database is spread over three files that belong together. A clean stop folds them back into one, and `-t 30` gives it the time to do that. The frames do not mind: they keep showing photos and connect again by themselves.

The call server and any card images are left out of the backup because both can be made again. What remains is about a tenth of a megabyte. `MSYS_NO_PATHCONV=1` stops Git Bash from changing `/data` into a Windows path. The file goes to your own folder and not into this repository, because it holds the secret that calls are signed with. Keep it somewhere that is not this disk.

**To put a backup back**, stop the Fleet Manager as in line 1, run `MSYS_NO_PATHCONV=1 wslc run --rm -i -v framelink-data:/data debian:trixie-slim tar xzf - -C /data < ~/framelink-data.tar.gz`, and start it again as in line 4. Into a new volume, for example on another PC, it is the same command after step 4.

**To go back a version**, set `FRAMELINK_IMAGE` to the older name and run the start script again. It stops the running container cleanly, replaces it and says which image it replaced. No data has to be put back, because the database only ever gains tables and columns, so an older version finds everything it knows about. An older image brings its older agent, and every frame moves to that within the hour. That is meant: one name moves the server and the frames together. `wslc image ls` lists the images you still have.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
wslc stop -t 30 framelink-dev
MSYS_NO_PATHCONV=1 wslc run --rm -v framelink-data:/data:ro debian:trixie-slim tar czf - -C /data --exclude=images --exclude=livekit . > ~/framelink-data.tar.gz
MSYS_NO_PATHCONV=1 wslc run --rm -i debian:trixie-slim tar tzvf - < ~/framelink-data.tar.gz
wslc start framelink-dev
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
framelink-rehearsal
drwxr-xr-x 10001/10001       0 2026-12-26 04:37 ./
-rw-r----- 10001/10001  978944 2026-12-26 04:37 ./framelink.db
framelink-rehearsal
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

Exactly one `framelink.db` in the list, that belongs to `10001/10001`, between two lines with the name of the container. **The block was captured on the rehearsal of step 6, so it says `framelink-rehearsal` where yours says `framelink-dev`.** A `framelink.db-wal` or `framelink.db-shm` in the list means that the server had not finished stopping: throw that copy away and start again from line 1. The times are in UTC.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

You hold a small, whole copy of every frame's identity, name and settings, and you can move the server and the frames together, forwards and back, by naming an image.

<a id="10-read-which-agent-the-fleet-is-being-served"></a>
<img src="https://img.shields.io/badge/STEP_10-Read_which_agent_the_fleet_is_being_served-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 10 - Read which agent the fleet is being served"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

The version in the name of the container is the server's. The frames run a different program with a version of its own, handed to them by that same container.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Ask the running container which server it is, which frame programs it holds, and what it answers when a frame asks.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

Line 1 reads the version that was stamped on the image. Line 2 lists the two frame programs inside it, each with a small file that holds its version. Line 3 is the question a frame asks, at the address a frame uses, so an answer also shows that this PC's own address works. It needs no password, on purpose: a frame that is too old to sign in must still be able to repair itself. `\u002B` in the answer is how a plus sign is written there.

That answer is what every frame in the house will be running within the hour, whether or not anybody meant it to. It is also why installing an agent on a frame by hand does not last: the frame goes back to the served one, measured at six seconds. The starter is in the list and not in the answer, because no frame ever asks for it. It leaves this container only on a card.

The versions of the server and the agent are the same when both were built from the same commit, as in step 3, and may differ when they were not. The starter counts by itself, and its number changes only when the starter does.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
wslc inspect --type container framelink-dev | grep -m1 org.opencontainers.image.version
MSYS_NO_PATHCONV=1 wslc exec framelink-dev ls -l /app/agent/linux-arm64
curl -fsS -w '\n' http://10.20.30.200:5199/agent/release/linux-arm64
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
        "org.opencontainers.image.version": "0.0.0+54f8d06"
total 17988
-rwxr-xr-x 1 root root 11654568 Dec 26 04:31 fl-agent
-rw-r--r-- 1 root root       13 Dec 26 04:31 fl-agent.version
-rwxr-xr-x 1 root root  6752600 Dec 26 04:31 fl-starter
-rw-r--r-- 1 root root        5 Dec 26 04:31 fl-starter.version
{"version":"0.0.0\u002B54f8d06","runtimeIdentifier":"linux-arm64","sha256":"7575a1bbf4e9d1e93eb1017f509eaa8272d77e40db7eced38e916b008e87121b","sizeBytes":11654568,"url":"/agent/binary/linux-arm64"}
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

In the last line a `version`, and a `sizeBytes` that is the size of `fl-agent` in the list above it. **The block was captured on the rehearsal of step 6, so with `framelink-rehearsal` in lines 1 and 2 and `http://127.0.0.1:5299` in line 3; the answers do not show the difference.** `error: 404` on line 3 means that this image holds no agent: the frames keep the one they have, and step 3 builds an image that does have one. `Failed to connect` on line 3 while lines 1 and 2 answer means that the port is not open on that address.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

You can see which software your frames will be running shortly, which the name of the container does not tell you.

<a id="11-make-a-card-for-a-new-frame"></a>
<img src="https://img.shields.io/badge/STEP_11-Make_a_card_for_a_new_frame-555555?style=for-the-badge&labelColor=228b22" height="50" alt="Step 11 - Make a card for a new frame"/>

![PROBLEM](https://img.shields.io/badge/🤔-PROBLEM-e05d44?style=flat-square)

A new frame needs a memory card with an operating system on it that already knows where your Fleet Manager is, and preparing one by hand is a guide of its own.

![APPROACH](https://img.shields.io/badge/💡-APPROACH-fbbf24?style=flat-square)

Download the operating system once, let the Fleet Manager turn it into a ready-made card image, and write that image to a card like any other.

![TECHNICAL EXPLANATION](https://img.shields.io/badge/🧠-TECHNICAL_EXPLANATION-8a2be2?style=flat-square)

**What is on the card.** The image is Raspberry Pi OS with three additions: the small program `fl-starter`, the setting that starts it when the frame is switched on, and a file `framelink.conf` with the address of your Fleet Manager. The agent is not on it. The starter fetches the agent from your Fleet Manager at the first start, so a card that has been in a drawer for a year still gives a frame of today, and the new frame needs this Fleet Manager to be running at that moment. After that the frame starts without it. The starter stays on the frame and looks once a minute whether the agent has failed for good; if it has, it puts the one your Fleet Manager serves by then in its place, when that is a different one.

**What is not on the card.** No password, no key and no Wi-Fi name. A frame makes its own key at its first start and then waits in the console until you press **Adopt**, so a lost card gives nobody anything. Because there is no Wi-Fi name on it, the frame needs a network cable at its first start. One image serves for any number of frames.

Line 1 downloads the operating system into the volume for card images, about half a gigabyte. The version is fixed in this repository together with its checksum. The script checks the download, unpacks it, checks the result, and does nothing when the right file is already there. The Fleet Manager itself checks it again and refuses any other file.

Line 2 signs in with the password from this window, asks for an image, waits for it and saves it as `framelink-card.img` in your own folder; the web console has no page for this yet. The Fleet Manager works on a copy, never on the download, and checks the file system before it hands the image out. `FL_CONTROL_URL` sets another address for the frame, which is a name or number with a port if it needs one and nothing after that, `FL_SAVE_TO` another file and `FL_SERVER` another Fleet Manager.

Then write the file to a card of 4 GB or more with Raspberry Pi Imager: choose **Use custom** as the operating system and answer no when it offers to change settings.

![RUN THESE COMMANDS OVER SSH](https://img.shields.io/badge/👤-RUN_THESE_COMMANDS_OVER_SSH-1e40af?style=flat-square)

```bash
bash deploy/fleet-manager/fetch-base-image.sh
bash deploy/fleet-manager/make-card-image.sh
```

![EXPECTED OUTPUT](https://img.shields.io/badge/🍓-EXPECTED_OUTPUT-0d9488?style=flat-square)

```text
[base] volume framelink-images
[base] image  2026-06-18-raspios-trixie-arm64-lite.img
[base] downloading https://downloads.raspberrypi.com/raspios_lite_arm64/images/raspios_lite_arm64-2026-06-19/2026-06-18-raspios-trixie-arm64-lite.img.xz
2026-06-18-raspios-trixie-arm64-lite.img.xz: OK
2026-06-18-raspios-trixie-arm64-lite.img.partial: OK
total 2057968
-rw-r--r-- 1 10001 10001 2977955840 Dec 26 04:28 2026-06-18-raspios-trixie-arm64-lite.img
[base] done. The Fleet Manager can generate card images from it.
[card] signed in at http://127.0.0.1:5299
[card] making an image for a frame that dials http://10.20.30.200:5199/
[card]   Verify the pinned base image
[card]   Take a working copy of the base image
[card]   Check the filesystem before offering the image
[card]   Publish the checked image
[card] made, with starter 1.0.0
[card] saving to <your folder>/framelink-card.img
[card] saved 2977955840 bytes, sha256 eaee70388b23b6360526573acf8be3c277e1eb00b1f8f21792e09e63c17ffffb
[card] done. Write it to a card of 4 GB or more with Raspberry Pi Imager, as a custom image.
```

![LOOK FOR](https://img.shields.io/badge/🔎-LOOK_FOR-ea580c?style=flat-square)

Twice `OK` behind a file name, which are the two checks of the download, and at the end `saved` with a size and a checksum. On this PC each of the two lines took about a minute. On a second run line 1 says `it is already there` and line 2 makes the image again. **Line 2 was captured against the rehearsal of step 6, with `FL_SERVER=http://127.0.0.1:5299`, and that address is the only trace of it; the folder is left out.** The finished image was opened and read back afterwards: the starter, its start setting and the address were on it, and nothing of the agent. **It was not written to a card, and no frame has been started from it.** `holds no linux-arm64 starter program` in an error means that the image of step 3 was made without `fl-starter`; `refuses the password` means that this window holds another password than the Fleet Manager was started with.

![ACHIEVED](https://img.shields.io/badge/🏆-ACHIEVED-228b22?style=flat-square)

You have one file that turns any card into a new frame. When such a frame is first switched on, with a network cable, it fetches its software and appears in the console, waiting for you to adopt it.

---

<br>

![CHECKPOINT](https://img.shields.io/badge/🚩-CHECKPOINT-228b22?style=for-the-badge)

`wslc container ls` shows `framelink-dev` as `Up ... (healthy)`, from the image name you wrote down in step 3. From another device in the house, `http://10.20.30.200:5199` opens the console, and every frame you had is in it under its own name and in contact, with nothing done to the frames themselves. `curl -fsS http://10.20.30.200:5199/agent/release/linux-arm64` answers with the version of the agent that the whole house runs within the hour. You hold a backup of `framelink-data` outside this PC, and a card image for the next frame.
