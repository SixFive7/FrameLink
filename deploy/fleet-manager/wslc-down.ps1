#Requires -Version 5.1
<#
.SYNOPSIS
    Stops the Fleet Manager that wslc-up.ps1 started, and removes its container.

.DESCRIPTION
    The container is disposable and is removed, because one that merely stands still comes back at
    the first use of wslc after a Windows restart when it was started with the restart policy
    'always'. The volumes hold the fleet and are never touched here, and neither is the network.

    To stop it for a moment, for a backup, use `wslc stop -t 30` and `wslc start` instead; see
    docs/15-local-fleet-manager.md step 9.

.PARAMETER Rehearsal
    Stop the rehearsal that `wslc-up.ps1 -Rehearsal` started, instead of the real one.
#>
[CmdletBinding()]
param(
    [switch] $Rehearsal,
    [string] $Name = $(if ($Rehearsal) { 'framelink-rehearsal' } else { 'framelink-dev' })
)

$ErrorActionPreference = 'Stop'

function Say([string] $Text) { Write-Output "[down] $Text" }
function Fail([string] $Text) { [Console]::Error.WriteLine("[down] ERROR: $Text"); exit 1 }

# See wslc-up.ps1 for why it looks like this.
function Invoke-Wslc {
    $ErrorActionPreference = 'Continue'
    $lines = & wslc.exe @args 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($lines -join "`n") }
}

$identity = [Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Fail 'This is a window with administrator rights, and wslc keeps separate containers there. Run this from an ordinary window.'
}

if ((Invoke-Wslc inspect --type container $Name).Code -ne 0) {
    Say "there is no container $Name; nothing to do"
    return
}

# Thirty seconds, so that the write-ahead log is folded back into framelink.db.
$stop = Invoke-Wslc stop -t 30 $Name
if ($stop.Code -ne 0) { Fail "Stopping $Name failed (exit $($stop.Code)): $($stop.Text)" }

$state = @((Invoke-Wslc inspect --type container $Name).Text | ConvertFrom-Json)[0].State
Say "stopped $Name, exit code $($state.ExitCode)"
if ($state.ExitCode -ne 0) {
    Write-Warning 'That was not a clean stop, so the volume may hold a framelink.db-wal beside the database. Both belong together: copy neither without the other.'
}

$remove = Invoke-Wslc rm $Name
if ($remove.Code -ne 0) { Fail "Removing $Name failed (exit $($remove.Code)): $($remove.Text)" }
Say "removed the container $Name; its volumes are untouched"
