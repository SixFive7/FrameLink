#Requires -Version 5.1
<#
.SYNOPSIS
    Starts the FrameLink Fleet Manager on this workstation as a WSL container (wslc).

.DESCRIPTION
    Walkthrough with what to check after every step: docs/15-local-fleet-manager.md

    This is the workstation's counterpart of framelink.stack.yml, not a variant of it. That file
    describes a deployment onto an existing estate (Traefik, Authelia, a certificate resolver, a
    firewall generator) and none of that exists on a workstation. wslc has no compose either, so
    what a stack file would declare is spelled out here as one wslc run.

    Running it again replaces the container: it stops the old one cleanly, removes it and starts a
    new one from the image you name. Going forward or back a version is that and nothing more.

    PLAIN HTTP, AND SAYING SO OUT LOUD
    There is no TLS here and no name. A frame reaches this Fleet Manager as
    http://<this PC's LAN address>:5199 and the operator password crosses the LAN in the clear on
    sign-in. That is acceptable for a workstation on a home network and nowhere else.

    THE DATABASE LIVES IN A VOLUME, NEVER IN A WINDOWS FOLDER
    A Windows folder reaches a Linux container over a file protocol that SQLite's locking does not
    survive. Measured under Docker Desktop: with a process on the Windows side holding BEGIN
    EXCLUSIVE, a write inside the container succeeded in 50 ms, and afterwards the two sides
    disagreed about the contents. Two writers, no mutual exclusion, no error, on the one file that
    holds every adopted frame's identity.

    THE DATA VOLUME IS NEVER CREATED HERE
    `wslc run -v name:/path` creates a volume that does not exist, silently and empty. A typing
    error or a new Windows profile would then start a Fleet Manager that has never met a frame,
    looking perfectly healthy. So this script refuses to start without the volume, and refuses a
    volume without a database unless -AllowEmptyData says that an empty fleet is meant.

    THE CARD IMAGES HAVE A VOLUME OF THEIR OWN, WHICH IS CREATED HERE
    The image generator holds three image-sized files at once, about 3 GB each. On the data volume
    that would be nine gigabytes of scratch beside the one thing that cannot be rebuilt. All of it
    can be downloaded or generated again, so losing that volume costs minutes.

    THE MEDIA PORTS ARE PUBLISHED ONE-TO-ONE
    The call server tells each frame this PC's address and the port it bound inside the container.
    Publish that port under another number and calls connect for nobody, with no error anywhere. So
    the numbers here are also handed to the call server, and both sides move together. Windows
    lends numbers above 49152 to any program, which is why docs/15 step 1 reserves 50000-50059.

    FRAMELINK_TRUSTED_PROXIES STAYS UNSET
    Every connection arrives from the container network's gateway, not from the frame, so the
    per-address limit on registrations is one budget for the whole house. Naming the gateway as a
    trusted proxy would not repair that: a frame sends no X-Forwarded-For, and every client on the
    LAN could then forge one. It is a known limit of running behind a port relay.

.PARAMETER Image
    The image to start, by its immutable tag, as build-image.sh prints it. Default: the variable
    FRAMELINK_IMAGE.

.PARAMETER RestartPolicy
    What happens when the container ends by itself or this PC restarts. 'no' leaves it stopped
    until this script runs again. 'always' lets wslc start it again. By its design that includes
    the first use of wslc after a Windows restart, which has not been tried here. wslc has no other
    values.

.PARAMETER Rehearsal
    Starts a second, separate Fleet Manager that only this PC can reach: on 127.0.0.1, with its own
    ports, name, network and volumes. It refuses the real data volume. Fill its volume first; see
    docs/15 step 6.

.PARAMETER AllowEmptyData
    Start on a volume that holds no database. For the very first start of a new fleet.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File deploy/fleet-manager/wslc-up.ps1

    With FRAMELINK_IMAGE and FRAMELINK_OPERATOR_PASSWORD set in the same window.
#>
[CmdletBinding()]
param(
    [string] $Image = $env:FRAMELINK_IMAGE,

    [ValidateSet('no', 'always')]
    [string] $RestartPolicy = 'no',

    [switch] $Rehearsal,
    [switch] $AllowEmptyData,

    # The address frames dial for calls, and the address the call server advertises for media. It
    # cannot be derived safely: a VPN or a second adapter would silently send every frame elsewhere.
    [string] $LanAddress = $(if ($env:FRAMELINK_LAN_IP) { $env:FRAMELINK_LAN_IP } else { '10.20.30.200' }),

    # Everything below has one value for the real thing and one for -Rehearsal. Name one to override.
    # 5199 is the port written into every adopted frame, which never looks for another one.
    [string] $BindAddress,
    [int]    $HttpPort,
    [int]    $SignalPort,
    [int]    $MediaTcpPort,
    [int]    $MediaUdpStart,
    [int]    $MediaUdpEnd,
    [string] $Name,
    [string] $Network,
    [string] $DataVolume,
    [string] $ImageVolume,

    [int]    $HealthTimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'
$RealDataVolume = 'framelink-data'

$defaults = @{
    BindAddress   = '0.0.0.0'
    HttpPort      = 5199
    SignalPort    = 7880
    MediaTcpPort  = 7881
    MediaUdpStart = 50000
    MediaUdpEnd   = 50059
    Name          = 'framelink-dev'
    Network       = 'framelink-dev'
    DataVolume    = $RealDataVolume
    ImageVolume   = 'framelink-images'
}
if ($Rehearsal) {
    $defaults = @{
        BindAddress   = '127.0.0.1'
        HttpPort      = 5299
        SignalPort    = 7890
        MediaTcpPort  = 7891
        MediaUdpStart = 42000
        MediaUdpEnd   = 42009
        Name          = 'framelink-rehearsal'
        Network       = 'framelink-rehearsal'
        DataVolume    = 'framelink-data-rehearsal'
        ImageVolume   = 'framelink-images-rehearsal'
    }
}
foreach ($key in $defaults.Keys) {
    if (-not $PSBoundParameters.ContainsKey($key)) { Set-Variable -Name $key -Value $defaults[$key] }
}

function Say([string] $Text) { Write-Output "[up] $Text" }
function Fail([string] $Text) { [Console]::Error.WriteLine("[up] ERROR: $Text"); exit 1 }

# Runs wslc and hands back its exit code and output. Windows PowerShell turns what a program writes
# on stderr into errors, and 'Stop' would end this script on the first harmless line of it. No param
# block here, on purpose: with one, PowerShell takes -t and -v for parameters of its own.
function Invoke-Wslc {
    $ErrorActionPreference = 'Continue'
    $lines = & wslc.exe @args 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($lines -join "`n") }
}

function Assert-Wslc {
    $what, $rest = $args
    $result = Invoke-Wslc @rest
    if ($result.Code -ne 0) { Fail "$what failed (exit $($result.Code)): $($result.Text)" }
    $result.Text
}

# Never print what this returns: Config.Env holds the operator password.
function Get-Container([string] $Id) {
    $result = Invoke-Wslc inspect --type container $Id
    if ($result.Code -ne 0) { return $null }
    @($result.Text | ConvertFrom-Json)[0]
}

function Get-Answer([string] $Url) {
    try { Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 5 } catch { $null }
}

# --- 1. Refusals that need no container ----------------------------------------------------------

# An elevated window gets a wslc session of its own, with its own containers and volumes. From
# there the real volume does not exist, and what you start is invisible to every other window.
$identity = [Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail 'This is a window with administrator rights, and wslc keeps separate containers and volumes there. Run this from an ordinary window.'
}
if (-not (Get-Command wslc.exe -ErrorAction SilentlyContinue)) { Fail "wslc is not on PATH. It comes with WSL: 'wsl --update' installs it." }
if (-not $Image) { Fail 'No image named. Set FRAMELINK_IMAGE, or pass -Image, with the tag build-image.sh printed.' }
if ($Image -like '*:latest') { Write-Warning "$Image moves with every build. Start the immutable tag, so that you can go back to it." }
if ($Rehearsal -and $DataVolume -eq $RealDataVolume) { Fail "A rehearsal never runs on $RealDataVolume. Copy it into another volume first; docs/15 step 6 has the command." }

$local = $BindAddress -like '127.*'
if (-not $local) {
    $addresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | ForEach-Object { $_.IPAddress })
    if ($addresses -notcontains $LanAddress) {
        Fail "This PC does not have the address $LanAddress; it has $($addresses -join ', '). Pass -LanAddress, or set FRAMELINK_LAN_IP, to the one the frames can reach."
    }
    $reserved = & netsh.exe int ipv4 show excludedportrange protocol=udp | Where-Object {
        $_ -match '^\s+(\d+)\s+(\d+)' -and [int] $Matches[1] -le $MediaUdpStart -and [int] $Matches[2] -ge $MediaUdpEnd
    }
    if (-not $reserved) {
        Write-Warning "Windows may lend UDP $MediaUdpStart-$MediaUdpEnd to other programs, and then a call loses its sound or this start fails. docs/15 step 1 reserves them."
    }
}
$publicUrl = "ws://$(if ($local) { $BindAddress } else { $LanAddress }):$SignalPort"

# --- 2. The operator password --------------------------------------------------------------------
# It travels as a bare `-e NAME`, which makes wslc read it from this process's environment. It is
# never an argument, so it is in no process list, and nothing here prints it.
$asked = $false
if (-not $env:FRAMELINK_OPERATOR_PASSWORD) {
    if ([Console]::IsInputRedirected) { Fail 'FRAMELINK_OPERATOR_PASSWORD is not set in this window.' }
    $secure = Read-Host -AsSecureString 'operator password (24 characters or more)'
    $env:FRAMELINK_OPERATOR_PASSWORD = (New-Object Net.NetworkCredential('', $secure)).Password
    $asked = $true
}

try {
    if ($env:FRAMELINK_OPERATOR_PASSWORD.Length -lt 24) { Fail 'The operator password is shorter than 24 characters, and the Fleet Manager refuses such a one.' }

    # --- 3. Image, volumes, network --------------------------------------------------------------
    # The first wslc command after a Windows restart starts its virtual machine and can take a while.
    $deadline = (Get-Date).AddSeconds(240)
    while (($probe = Invoke-Wslc container ls -q).Code -ne 0) {
        if ((Get-Date) -gt $deadline) { Fail "wslc does not answer: $($probe.Text)" }
        Start-Sleep -Seconds 5
    }

    if ((Invoke-Wslc image inspect $Image).Code -ne 0) { Fail "The image $Image is not here. 'wslc image ls' lists what is; build-image.sh makes one." }
    if ((Invoke-Wslc volume inspect $DataVolume).Code -ne 0) {
        Fail "The volume $DataVolume does not exist, and this script does not create it: it would be empty, and every adopted frame a stranger. Restore a backup into it (docs/15 step 9), or create it on purpose (docs/15 step 4)."
    }
    if (-not $AllowEmptyData) {
        $check = Invoke-Wslc run --rm --network none --entrypoint /bin/sh -v "${DataVolume}:/data:ro" $Image -c 'test -s /data/framelink.db'
        if ($check.Code -ne 0) { Fail "The volume $DataVolume holds no framelink.db. -AllowEmptyData starts an empty fleet on purpose. $($check.Text)" }
    }

    # Two servers on one database is the mistake a volume makes easy.
    foreach ($id in ($probe.Text -split "`n" | Where-Object { $_.Trim() })) {
        $other = Get-Container $id.Trim()
        if ($other -and $other.Name.TrimStart('/') -ne $Name -and @($other.Mounts | ForEach-Object { $_.Name }) -contains $DataVolume) {
            Fail "The container $($other.Name.TrimStart('/')) is running on the volume $DataVolume. Stop it first."
        }
    }

    if ((Invoke-Wslc volume inspect $ImageVolume).Code -ne 0) { [void] (Assert-Wslc "Creating the volume $ImageVolume" volume create $ImageVolume) }
    if ((Invoke-Wslc network inspect $Network).Code -ne 0) { [void] (Assert-Wslc "Creating the network $Network" network create $Network) }

    # --- 4. Replace the old container ------------------------------------------------------------
    # A clean stop folds the write-ahead log back into framelink.db. That is why this waits thirty
    # seconds for it and never removes a container that still runs.
    $old = Get-Container $Name
    if ($old) {
        [void] (Assert-Wslc "Stopping $Name" stop -t 30 $Name)
        $old = Get-Container $Name
        Say "replacing $Name, which ran $($old.Config.Image) and ended with exit code $($old.State.ExitCode)"
        [void] (Assert-Wslc "Removing $Name" rm $Name)
    }
    if (Get-Answer "http://127.0.0.1:$HttpPort/healthz") {
        Fail "Another program already answers on port $HttpPort, a Fleet Manager started by hand perhaps. Stop it first."
    }

    # --- 5. Start --------------------------------------------------------------------------------
    $arguments = @(
        'run', '--detach', '--name', $Name, '--hostname', $Name, '--network', $Network,
        '--restart', $RestartPolicy, '--stop-timeout', '30', '--cap-drop', 'ALL',
        '--label', 'framelink.started-by=wslc-up.ps1',
        # Images built before 2026-12-26 start in their data directory and then find no web console.
        '--workdir', '/app',
        '--volume', "${DataVolume}:/var/lib/fl-control",
        '--volume', "${ImageVolume}:/var/lib/fl-images",
        '--env', 'FRAMELINK_OPERATOR_PASSWORD',
        '--env', 'FRAMELINK_DATA_DIR=/var/lib/fl-control',
        '--env', 'FRAMELINK_IMAGE_DIR=/var/lib/fl-images',
        '--env', "FRAMELINK_LIVEKIT_PUBLIC_URL=$publicUrl",
        '--env', "FRAMELINK_LIVEKIT_PORT=$SignalPort",
        '--env', "FRAMELINK_LIVEKIT_TCP_PORT=$MediaTcpPort",
        '--env', "FRAMELINK_LIVEKIT_UDP_START=$MediaUdpStart",
        '--env', "FRAMELINK_LIVEKIT_UDP_END=$MediaUdpEnd",
        '--publish', "${BindAddress}:${HttpPort}:8080/tcp",
        '--publish', "${BindAddress}:${SignalPort}:${SignalPort}/tcp",
        '--publish', "${BindAddress}:${MediaTcpPort}:${MediaTcpPort}/tcp",
        '--publish', "${BindAddress}:${MediaUdpStart}-${MediaUdpEnd}:${MediaUdpStart}-${MediaUdpEnd}/udp"
    )
    # A webhook address is a credential, so it travels by name too, and only when there is one.
    if ($env:FRAMELINK_ALERT_WEBHOOK) { $arguments += @('--env', 'FRAMELINK_ALERT_WEBHOOK') }
    [void] (Assert-Wslc "Starting $Name" @arguments $Image)
    Say "started $Name from $Image, restart policy '$RestartPolicy'"
}
finally {
    if ($asked) { Remove-Item Env:FRAMELINK_OPERATOR_PASSWORD -ErrorAction SilentlyContinue }
}

# --- 6. Prove it ---------------------------------------------------------------------------------
$deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
while ($true) {
    $container = Get-Container $Name
    if (-not $container -or $container.State.Status -ne 'running') {
        Fail "$Name stopped by itself, exit code $($container.State.ExitCode). 'wslc logs $Name' says why."
    }
    if ($container.State.Health.Status -eq 'healthy') { break }
    if ((Get-Date) -gt $deadline) { Fail "$Name runs and is not healthy after $HealthTimeoutSeconds seconds. 'wslc logs $Name' says why." }
    Start-Sleep -Seconds 2
}
Say 'healthy'

$bases = @("http://127.0.0.1:$HttpPort")
if (-not $local) { $bases += "http://${LanAddress}:$HttpPort" }
foreach ($base in $bases) {
    if ((Get-Answer "$base/healthz").StatusCode -ne 200) { Fail "$base/healthz does not answer, while the container itself is healthy." }
    Say "$base answers"
}
if ((Get-Answer "$($bases[0])/favicon.svg").StatusCode -ne 200) { Fail 'The server runs and does not serve its web console.' }
Say 'the web console is served'

$callServer = "http://$(if ($local) { $BindAddress } else { $LanAddress }):$SignalPort/"
$deadline = (Get-Date).AddSeconds(60)
while ((Get-Answer $callServer).StatusCode -ne 200) {
    if ((Get-Date) -gt $deadline) { Fail "The call server does not answer on $callServer. 'wslc logs $Name' says why." }
    Start-Sleep -Seconds 2
}
$media = @($container.Ports.PSObject.Properties | Where-Object { $_.Name -like '*/udp' -and $_.Value }).Count
Say "the call server answers on $callServer, with $media media ports published"

$agent = Get-Answer "$($bases[0])/agent/release/linux-arm64"
if ($agent) { Say "agent offered to the frames: $(($agent.Content | ConvertFrom-Json).version)" }
else { Write-Warning 'This image carries no agent, so the frames keep the one they have.' }
Say "done. Console: $($bases[-1])/"
