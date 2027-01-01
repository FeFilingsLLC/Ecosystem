<#
.SYNOPSIS
    Bring an EXISTING Ecosystem installation up to this release - the Windows twin of scripts/update.sh.

.DESCRIPTION
    Same three verbs and the same order of work as update.sh:

        .\update.ps1 -Check      what would change; touches nothing          (default)
        .\update.ps1 -Import     load only the changed images, replace only the config files this release
                                 owns, recreate only the services that changed
        .\update.ps1 -Rollback   undo the last -Import

    Run it AS THE USER WHO RUNS DOCKER. With Docker Desktop that is simply the logged-in user; do not run it
    elevated. Run it from the installation directory (the one holding docker-compose.yml) or pass -Install.

    ! WHAT IS NEVER TOUCHED, in any mode: state\ secrets\ kb\ config\ repos\ tls\ console\ .env - tokens,
    API keys, corpus, agent and routine records, the console's connection list, and the certificate belong
    to the box, not to the release.

    ! WHAT THIS RELEASE OWNS and will replace (each backed up beside itself as .bak-<timestamp>):
    docker-compose.yml, nginx\, scripts\.

.PARAMETER Check
    Report what would change. This is the default when no verb is given.

.PARAMETER Import
    Apply the release.

.PARAMETER Rollback
    Undo the last import, using the images tagged :rollback and the .bak-<timestamp> config copies.

.PARAMETER Install
    The installation directory. Defaults to the current directory.

.PARAMETER Force
    Reserved for parity with update.sh --force. It does not skip the checksum verification of an archive: a
    damaged archive is damaged whether or not the operator is in a hurry.

.EXAMPLE
    .\update.ps1 -Check -Install C:\Ecosystem

.EXAMPLE
    .\update.ps1 -Import
#>
[CmdletBinding(DefaultParameterSetName = 'Check')]
param(
    [Parameter(ParameterSetName = 'Check')]    [switch] $Check,
    [Parameter(ParameterSetName = 'Import')]   [switch] $Import,
    [Parameter(ParameterSetName = 'Rollback')] [switch] $Rollback,

    [string] $Install = '',
    [switch] $Force
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------- what this script assumes
# ! `docker compose` is a CLI PLUGIN that Docker Desktop installs for the user. Running this elevated is the
# usual way it "disappears"; the failure then reads "unknown shorthand flag: 'd' in -d", which says nothing
# about the real problem. Find the form that works and name it in the error when none does.
function Die($text)  { Write-Host "update: $text" -ForegroundColor Red; exit 1 }
function Note($text) { Write-Host "  $text" }
function Step($text) { Write-Host "== $text" -ForegroundColor Cyan }

$Here = $PSScriptRoot

$Mode = switch ($PSCmdlet.ParameterSetName) {
    'Import'   { 'import' }
    'Rollback' { 'rollback' }
    default    { 'check' }
}

if (-not $Install) { $Install = (Get-Location).Path }

# ! Get-Item's FullName, not Resolve-Path's .Path: a string handed to Resolve-Path comes back wrapped, and
# reading .Path off the wrong shape yields $null - which fails later, at the first Join-Path, with "Path is an
# empty string" and no mention of the real cause. (That is exactly how this broke the first time.)
if (-not (Test-Path -LiteralPath $Install -PathType Container)) {
    Die "cannot enter the installation directory [$Install]; pass -Install <dir>"
}

$Install = (Get-Item -LiteralPath $Install).FullName

if (-not (Test-Path (Join-Path $Install 'docker-compose.yml'))) {
    Die "$Install has no docker-compose.yml - pass -Install <dir>"
}

# ! EVERY COMPOSE COMMAND RUNS FROM THE INSTALLATION, not from wherever the operator happened to be. compose
# resolves the project by the working directory, so a script that reads the right files but runs in the wrong
# folder drives a different stack - or none - and reports health for it.
Set-Location -LiteralPath $Install

# ---------------------------------------------------------------- the release's own facts
$ReleaseEnv = Join-Path $Here 'release.env'
if (-not (Test-Path $ReleaseEnv)) { Die 'release.env is missing; this is not a release archive' }

# KEY=VALUE, values optionally quoted. ! The quotes are stripped, not kept: release.env is written by a shell
# script, so SERVICES comes through as SERVICES="a b c" and the bare value is what every later step wants.
function Read-EnvFile([string] $path) {
    $values = @{}

    foreach ($line in Get-Content -LiteralPath $path) {
        $trimmed = $line.Trim()
        if ($trimmed -eq '' -or $trimmed.StartsWith('#')) { continue }

        $split = $trimmed.IndexOf('=')
        if ($split -lt 1) { continue }

        $key = $trimmed.Substring(0, $split).Trim()
        $value = $trimmed.Substring($split + 1).Trim()

        if ($value.Length -ge 2 -and
            (($value.StartsWith('"') -and $value.EndsWith('"')) -or
             ($value.StartsWith("'") -and $value.EndsWith("'")))) {
            $value = $value.Substring(1, $value.Length - 2)
        }

        $values[$key] = $value
    }

    return $values
}

$Release = Read-EnvFile $ReleaseEnv
if (-not $Release['RELEASE'])  { Die 'release.env has no RELEASE' }
if (-not $Release['SERVICES']) { Die 'release.env has no SERVICES' }

$BUNDLE_REGISTRY = $Release['BUNDLE_REGISTRY']
$BUNDLE_TAG      = $Release['BUNDLE_TAG']
$Services        = $Release['SERVICES'] -split '\s+' | Where-Object { $_ }

# ! What docker compose in $Install will actually resolve. A fresh bundle's .env sets the image locator
# to the version it was installed from (TAG=0.1.2, not the release's :prod) and this script never edits
# .env. Retag the loaded images to this locator as well, or compose finds the old image under the old
# tag, sees no change, and leaves the old containers running while reporting success.
$InstallEnv = @{}
$InstallEnvFile = Join-Path $Install '.env'
if (Test-Path -LiteralPath $InstallEnvFile) { $InstallEnv = Read-EnvFile $InstallEnvFile }

$InstallRegistry = 'ghcr.io/fefilingsllc'
if ($InstallEnv['REGISTRY']) { $InstallRegistry = $InstallEnv['REGISTRY'] }
if ($env:REGISTRY)           { $InstallRegistry = $env:REGISTRY }

$InstallTag = 'latest'
if ($InstallEnv['TAG']) { $InstallTag = $InstallEnv['TAG'] }
if ($env:TAG)           { $InstallTag = $env:TAG }

function Get-InstallImage([string] $service) { "$InstallRegistry/ecosystem-$service`:$InstallTag" }

$Compose = $null
# ! 'Continue' for the length of the probe, restored straight after: `*> $null` redirects stderr, and under
# this script's 'Stop' preference Windows PowerShell 5.1 raises a terminating NativeCommandError for any
# line a native command writes there - so a working `docker compose` that printed a warning would be
# skipped as if it did not exist. Same defect as Invoke-Compose; see the note there.
$previousErrorAction = $ErrorActionPreference
$ErrorActionPreference = 'Continue'
foreach ($candidate in @(@('docker', 'compose'), @('docker-compose'))) {
    try { & $candidate[0] @($candidate[1..($candidate.Length - 1)]) version *> $null }
    catch { continue }
    if ($LASTEXITCODE -eq 0) { $Compose = $candidate; break }
}
$ErrorActionPreference = $previousErrorAction
if (-not $Compose) {
    Die "no working 'docker compose' (tried 'docker compose' and 'docker-compose'). Run this as the user who owns the Docker daemon - elevation is NOT needed, and the compose plugin is normally installed for the user."
}

function Invoke-Compose {
    param([string[]] $Arguments, [switch] $AllowFailure)

    # ! The script's $ErrorActionPreference is 'Stop' (top of file), and on Windows PowerShell 5.1 a NATIVE
    # command that writes to stderr raises a TERMINATING NativeCommandError as soon as its stderr is
    # redirected - which 2>&1 on the next line does. `docker compose up` writes its progress there
    # ("Container ecosystem-seed  Recreate"), so the import aborted on the very lines that said it was
    # working. 'Continue' for the length of this one call: the assignment is LOCAL to this function (it
    # does not leak to the caller), the lines still land in $output - that is what 2>&1 is for - and
    # success is still decided by $LASTEXITCODE below, never by how the command printed. PowerShell 7
    # assumes UTF-8 and never had this defect; 5.1 is the one Windows ships.
    $ErrorActionPreference = 'Continue'

    $output = & $Compose[0] @($Compose[1..($Compose.Length - 1)]) @Arguments 2>&1
    $code = $LASTEXITCODE

    if ($code -ne 0 -and -not $AllowFailure) {
        Die "compose failed: $($Arguments -join ' ')`n$($output -join "`n")"
    }

    return @{ Output = $output; Code = $code }
}

$ConfigFiles = @('docker-compose.yml', 'nginx', 'scripts')

# ---------------------------------------------------------------- native calls that must not throw
# ! See the note in Invoke-Compose: on Windows PowerShell 5.1 a REDIRECTED stderr from a native command
# becomes an error record, and this script's 'Stop' preference makes that terminating. Every docker call
# below is redirected in some way, so each one runs under a local 'Continue' - and decides by exit code.
function Invoke-DockerQuiet {
    # A docker call whose output and stderr are thrown away: the exit code is the whole answer.
    param([string[]] $Arguments)

    $ErrorActionPreference = 'Continue'

    & docker @Arguments *> $null

    return $LASTEXITCODE
}

# ---------------------------------------------------------------- the two IDs that matter
function Get-ContainerId([string] $service) {
    # The container this installation runs for a compose SERVICE, if any.
    $ErrorActionPreference = 'Continue'

    $id = docker ps -a `
            --filter "label=com.docker.compose.service=$service" `
            --filter "label=com.docker.compose.project.working_dir=$Install" `
            --format '{{.ID}}' 2>$null | Select-Object -First 1

    return ($id | Out-String).Trim()
}

function Get-CurrentId([string] $service) {
    # ! What the container is RUNNING, not what the tag happens to point at. A rebuilt image on the same host
    # moves the tag without recreating anything, and comparing tags then reports "unchanged" for the one thing
    # that actually needs recreating. The container's image ID is the honest answer.
    $ErrorActionPreference = 'Continue'

    $container = Get-ContainerId $service

    if ($container) {
        $image = docker inspect -f '{{.Image}}' $container 2>$null
        return ($image | Out-String).Trim()
    }

    # No container yet (a service this install never started): the tag compose would use is the best answer.
    $image = docker image inspect -f '{{.Id}}' (Get-InstallImage $service) 2>$null
    return ($image | Out-String).Trim()
}

function Get-ReleasedId([string] $service) { $Release["IMAGE_ID_$service"] }

# ---------------------------------------------------------------- comparison helpers
function Get-TreeHash([string] $path) {
    # A stable fingerprint of a file or directory: relative path + content hash, sorted. Used instead of
    # `diff -rq` because Windows has no diff, and "identical" must mean identical contents, not timestamps.
    $root = (Resolve-Path -LiteralPath $path).Path
    # ! [T]::new() rather than New-Object with a bare generic name: 5.1 parses the unquoted brackets as an
    # index expression and fails at the point where the list is first used.
    $lines = [System.Collections.Generic.List[string]]::new()

    if (Test-Path -LiteralPath $root -PathType Leaf) {
        $lines.Add("$([System.IO.Path]::GetFileName($root)) $((Get-FileHash -LiteralPath $root -Algorithm SHA256).Hash)")
        return ($lines -join "`n")
    }

    Get-ChildItem -LiteralPath $root -Recurse -File | Sort-Object FullName | ForEach-Object {
        $relative = $_.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
        $lines.Add("$relative $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)")
    }

    return ($lines -join "`n")
}

function Test-SameTree([string] $left, [string] $right) {
    if (-not (Test-Path -LiteralPath $left) -or -not (Test-Path -LiteralPath $right)) { return $false }
    return (Get-TreeHash $left) -eq (Get-TreeHash $right)
}

function Copy-Tree([string] $source, [string] $destination) {
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        Copy-Item -LiteralPath $source -Destination $destination -Force
    }
    else {
        Copy-Item -LiteralPath $source -Destination $destination -Recurse -Force
    }
}

function Get-Stamp { (Get-Date).ToString('yyyyMMdd-HHmmss') }

# ---------------------------------------------------------------- health
function Wait-Healthy([int] $limit = 180) {
    # ! The STATUS LINE, not State+Health. A crash-looping container reports "running" between restarts and no
    # health at all, so a check built on those two fields calls a dead service fine - and the rollback this
    # exists to trigger never fires. A container is healthy when its status begins "Up" and says neither
    # Restarting nor (health: starting) nor (unhealthy). The seed is a one-shot job that exits by design.
    $elapsed = 0

    while ($elapsed -lt $limit) {
        $bad = @()

        $lines = (Invoke-Compose -Arguments @('ps', '-a', '--format', '{{.Name}}|{{.Status}}') -AllowFailure).Output

        foreach ($line in $lines) {
            if ($line -notmatch '\|') { continue }

            $parts = $line -split '\|', 2
            $name = $parts[0]
            $status = $parts[1]

            if ($name -match 'seed') { continue }

            if ($status -notmatch '^Up ' -or $status -match 'Restarting|unhealthy|health: starting') {
                $bad += "$name $status"
            }
        }

        if ($bad.Count -eq 0) { return $true }

        Start-Sleep -Seconds 5
        $elapsed += 5
    }

    Write-Host ($bad -join "`n") -ForegroundColor Red
    return $false
}

# ---------------------------------------------------------------- check
function Invoke-Check {
    Write-Host "release $($Release['RELEASE'])  ($Here)"
    Write-Host "install $Install"
    Write-Host "images  $InstallRegistry/ecosystem-*`:$InstallTag"
    Write-Host ''

    '{0,-12} {1,-14} {2,-14} {3}' -f 'SERVICE', 'RUNNING', 'RELEASE', 'ACTION' | Write-Host
    $changed = @()

    foreach ($service in $Services) {
        $running = Get-CurrentId $service
        $released = Get-ReleasedId $service

        if (-not $released) {
            $action = 'no image in this release'
        }
        elseif (-not $running) {
            $action = 'NOT INSTALLED - import would add it'
            $changed += $service
        }
        elseif ($running -eq $released) {
            $action = 'unchanged'
        }
        else {
            $action = 'import + recreate'
            $changed += $service
        }

        $shownRunning = if ($running.Length -gt 12) { $running.Substring(7, 12) } else { $running }
        $shownRelease = if ($released.Length -gt 12) { $released.Substring(7, 12) } else { $released }

        '{0,-12} {1,-14} {2,-14} {3}' -f $service, $shownRunning, $shownRelease, $action | Write-Host
    }

    Write-Host ''
    Write-Host 'config files this release owns:'

    foreach ($entry in $ConfigFiles) {
        $from = Join-Path (Join-Path $Here 'config') $entry
        if (-not (Test-Path -LiteralPath $from)) { continue }

        $to = Join-Path $Install $entry

        if ((Test-Path -LiteralPath $to) -and (Test-SameTree $from $to)) {
            Note "$entry - identical, left alone"
        }
        else {
            Note "$entry - WOULD BE REPLACED (backed up as .bak-<timestamp>)"
            $changed += $entry
        }
    }

    Write-Host ''

    if ($changed.Count -eq 0) {
        Write-Host "nothing to do: this installation is already at $($Release['RELEASE'])."
    }
    else {
        Write-Host "would change: $($changed -join ' ')"
        Write-Host 'states, secrets, corpus and .env are NOT part of this and are never touched.'
        Write-Host 'run: .\update.ps1 -Import'
    }
}

# ---------------------------------------------------------------- import
function Copy-ConfigFile([string] $entry) {
    $from = Join-Path (Join-Path $Here 'config') $entry
    $to = Join-Path $Install $entry

    if (Test-Path -LiteralPath $to) {
        if (Test-SameTree $from $to) { Note "$entry unchanged"; return $false }

        $stamp = Get-Stamp
        $backup = "$to.bak-$stamp"

        Copy-Tree $to $backup
        if ($LASTEXITCODE -ne 0 -and -not (Test-Path -LiteralPath $backup)) { Die "cannot back up $entry" }

        Note "$entry backed up to $entry.bak-$stamp"
        Remove-Item -LiteralPath $to -Recurse -Force
    }

    Copy-Tree $from $to
    if (-not (Test-Path -LiteralPath $to)) { Die "cannot install $entry" }

    Note "$entry installed"
    return $true
}

function Test-Checksums {
    $sums = Join-Path $Here 'SHA256SUMS'

    if (-not (Test-Path -LiteralPath $sums)) {
        Write-Host '!! no SHA256SUMS in the archive - continuing, but nothing has verified these files' -ForegroundColor Yellow
        return
    }

    $bad = @()

    foreach ($line in Get-Content -LiteralPath $sums) {
        if ($line -notmatch '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$') { continue }

        $expected = $Matches[1].ToLowerInvariant()
        $relative = $Matches[2].TrimStart('.', '\', '/')
        $file = Join-Path $Here $relative

        if (-not (Test-Path -LiteralPath $file)) { $bad += "$relative (missing)"; continue }

        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $expected) { $bad += $relative }
    }

    if ($bad.Count -gt 0) { Die "SHA256SUMS does not match ($($bad -join ', ')); the archive is damaged" }

    Note 'checksums ok'
}

function Invoke-Import {
    Step 'verifying the archive'
    Test-Checksums

    Step 'comparing'
    $toLoad     = @()
    $toRecreate = @()

    foreach ($service in $Services) {
        $running  = Get-CurrentId $service
        $released = Get-ReleasedId $service

        if (-not $released) { Note "$service`: no image in this release, skipped"; continue }
        if ($running -eq $released) { Note "$service`: unchanged"; continue }

        if (-not (Test-Path -LiteralPath (Join-Path $Here "images/$service.tar.gz"))) {
            Die "$service is listed but images/$service.tar.gz is missing"
        }

        $toLoad += $service
        $toRecreate += $service
    }

    if ($toRecreate.Count -eq 0 -and -not (Test-Path -LiteralPath (Join-Path $Here 'config/docker-compose.yml'))) {
        Write-Host "nothing to import: already at $($Release['RELEASE'])."
        return
    }

    $stamp = Get-Stamp
    $configChanged = @()

    Remove-Item -LiteralPath (Join-Path $Install '.last-update.config') -ErrorAction SilentlyContinue

    Step 'remembering what to fall back to (tag :rollback, record .last-update)'
    $previous = 'unknown'
    if (Test-Path -LiteralPath (Join-Path $Install '.release')) {
        $previous = (Get-Content -LiteralPath (Join-Path $Install '.release') -First 1).Trim()
    }

    @(
        "RELEASE_PREVIOUS=$previous",
        "STAMP=$stamp",
        "INSTALL_REGISTRY=$InstallRegistry",
        "INSTALL_TAG=$InstallTag",
        "SERVICES_RECREATED='$($toRecreate -join ' ')'",
        "SERVICES_LOADED='$($toLoad -join ' ')'"
    ) | Set-Content -LiteralPath (Join-Path $Install '.last-update')

    # Save what is running, by image ID: the old image need not be tagged at any particular name.
    foreach ($service in $toLoad) {
        $running = Get-CurrentId $service

        if ($running) {
            if ((Invoke-DockerQuiet -Arguments @('tag', $running, "$BUNDLE_REGISTRY/ecosystem-$service`:rollback")) -ne 0) { Die "cannot tag $service" }
        }
        else {
            Invoke-DockerQuiet -Arguments @('image', 'rm', "$BUNDLE_REGISTRY/ecosystem-$service`:rollback") | Out-Null
        }
    }

    Step "loading images: $($toLoad -join ' ')"
    foreach ($service in $toLoad) {
        if ((Invoke-DockerQuiet -Arguments @('load', '-i', (Join-Path $Here "images/$service.tar.gz"))) -ne 0) { Die "cannot load $service" }

        # The archive carries its images under the RELEASE tag; retag to both the release tag and the
        # locator this installation's .env resolves, so compose actually recreates from the new image.
        $releasedTag = "$BUNDLE_REGISTRY/ecosystem-$service`:$($Release['RELEASE'])"

        if ((Invoke-DockerQuiet -Arguments @('image', 'inspect', $releasedTag)) -ne 0) { Die "loaded $service but $releasedTag is missing" }

        $prodTag = "$BUNDLE_REGISTRY/ecosystem-$service`:$BUNDLE_TAG"
        if ((Invoke-DockerQuiet -Arguments @('tag', $releasedTag, $prodTag)) -ne 0) { Die "cannot retag $service" }

        $locator = Get-InstallImage $service
        if ($locator -ne $prodTag) {
            if ((Invoke-DockerQuiet -Arguments @('tag', $releasedTag, $locator)) -ne 0) { Die "cannot retag $service for the installation" }
        }

        Note "$service loaded"
    }

    Step 'config files'
    foreach ($entry in $ConfigFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $Here "config/$entry"))) { continue }

        if (Copy-ConfigFile $entry) {
            $configChanged += $entry
            Add-Content -LiteralPath (Join-Path $Install '.last-update.config') -Value $entry
        }
    }

    Step "recreating: $($toRecreate -join ' ')"
    if ($toRecreate.Count -gt 0) {
        Invoke-Compose -Arguments (@('up', '-d', '--no-deps') + $toRecreate) | Out-Null
    }

    # ! ALWAYS recreate the gate, not only when a config file changed. nginx resolves an upstream hostname ONCE,
    # at startup, so recreating a service behind it leaves nginx dialling the old IP - and the console answers 502
    # with every container reporting healthy. (`nginx`, not `gate`: gate is the container name; asking compose for
    # `gate` fails with "no such service".)
    Note 'recreating the gate so it resolves the new addresses'
    $gate = Invoke-Compose -Arguments @('up', '-d', '--no-deps', '--force-recreate', 'nginx') -AllowFailure
    if ($gate.Code -ne 0) { Note 'gate recreate failed; check docker compose ps' }

    Step 'waiting for health'
    if (Wait-Healthy 180) {
        Set-Content -LiteralPath (Join-Path $Install '.release') -Value $Release['RELEASE']
        Write-Host ''
        Write-Host "imported $($Release['RELEASE'])"
        (Invoke-Compose -Arguments @('ps', '--format', '{{.Name}} {{.Status}}') -AllowFailure).Output | Write-Host
        return
    }

    Write-Host ''
    Write-Host '!! a service did not become healthy - rolling back' -ForegroundColor Red
    Invoke-Rollback 'import failed'
    exit 1
}

# ---------------------------------------------------------------- rollback
function Invoke-Rollback([string] $reason = 'requested') {
    $record = Join-Path $Install '.last-update'
    if (-not (Test-Path -LiteralPath $record)) { Die 'there is no .last-update record here; nothing to roll back to' }

    Step "rolling back ($reason)"

    $state = Read-EnvFile $record
    $restored = @()

    $rollbackRegistry = $InstallRegistry
    $rollbackTag = $InstallTag
    if ($state['INSTALL_REGISTRY']) { $rollbackRegistry = $state['INSTALL_REGISTRY'] }
    if ($state['INSTALL_TAG'])      { $rollbackTag = $state['INSTALL_TAG'] }

    foreach ($service in (($state['SERVICES_LOADED']) -split '\s+' | Where-Object { $_ })) {
        $rollbackImage = "$BUNDLE_REGISTRY/ecosystem-$service`:rollback"

        if ((Invoke-DockerQuiet -Arguments @('image', 'inspect', $rollbackImage)) -eq 0) {
            $locator = "$rollbackRegistry/ecosystem-$service`:$rollbackTag"
            $prodTag = "$BUNDLE_REGISTRY/ecosystem-$service`:$BUNDLE_TAG"

            if ((Invoke-DockerQuiet -Arguments @('tag', $rollbackImage, $locator)) -ne 0) { Die "cannot restore $service" }

            if ($prodTag -ne $locator) {
                if ((Invoke-DockerQuiet -Arguments @('tag', $rollbackImage, $prodTag)) -ne 0) { Die "cannot restore $service" }
            }

            $restored += $service
            Note "$service restored to the previous image"
        }
    }

    $configRecord = Join-Path $Install '.last-update.config'
    if (Test-Path -LiteralPath $configRecord) {
        foreach ($entry in (Get-Content -LiteralPath $configRecord)) {
            if (-not $entry.Trim()) { continue }

            # The most recent backup of this entry. ! Sort by the timestamp IN THE NAME, not by write time:
            # a restore just rewrote them, so write time is the moment of the restore, not of the backup.
            $backup = Get-ChildItem -LiteralPath $Install -Filter "$entry.bak-*" -ErrorAction SilentlyContinue |
                      Sort-Object Name |
                      Select-Object -Last 1

            if ($backup) {
                $target = Join-Path $Install $entry
                if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
                Copy-Tree $backup.FullName $target
                if (-not (Test-Path -LiteralPath $target)) { Die "cannot restore $entry" }

                Note "$entry restored from $($backup.Name)"
            }
        }
    }

    if ($restored.Count -gt 0) {
        Invoke-Compose -Arguments (@('up', '-d', '--no-deps', '--force-recreate') + $restored) | Out-Null
    }

    Step 'waiting for health'
    if (-not (Wait-Healthy 180)) {
        Write-Host "!! still unhealthy after rollback - check 'docker compose logs'" -ForegroundColor Red
        return $false
    }

    $archive = "$record.rolled-back-$(Get-Stamp)"
    Move-Item -LiteralPath $record -Destination $archive -ErrorAction SilentlyContinue

    Write-Host ''
    Write-Host 'rolled back. States, secrets, corpus and .env were never touched, so nothing of yours moved.'
    return $true
}

# ---------------------------------------------------------------- run
switch ($Mode) {
    'check'    { Invoke-Check }
    'import'   { Invoke-Import }
    'rollback' { if (-not (Invoke-Rollback 'requested')) { exit 1 } }
}
