# ============================================================
# Stand the Ecosystem harness up on a WINDOWS laptop.
#
#   powershell -ExecutionPolicy Bypass -File .\scripts\bootstrap-windows.ps1
#   powershell ... -Address 192.0.2.50 -ConsolePassword 'something'
#
# It is the twin of scripts/bootstrap-host.sh and does the same things in the same order:
# load the bundled images, make the directories, generate the gate's certificate and login,
# then bring the stack up. Idempotent -- run it again after changing anything; it never
# overwrites state that already exists.
#
# ! Docker Desktop must be installed AND running, with file sharing allowed for the drive
# this folder sits on. The containers run as uid 10001 and write into ./state, so a drive
# that is not shared shows up later as "permission denied" from the seed container.
#
# For LATER upgrades of this installation use scripts/update.ps1 - the twin of update.sh, with the same
# -Check / -Import / -Rollback verbs. A release archive carries it at its root.
#
# ! The certificate is generated inside a container, because Windows has no openssl and
# PowerShell 5.1 cannot write a PEM private key. That step needs network the FIRST time
# (`apk add openssl`); every other step works offline from the bundle.
# ============================================================
[CmdletBinding()]
param(
    [string]$Address = 'localhost',
    [string]$User = 'Ecosystem',
    [string]$Tag = 'prod',
    [string]$ConsolePassword = '',
    [switch]$Pull
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root

function Step($text) { Write-Host "== $text" -ForegroundColor Cyan }
function Die($text)  { Write-Host "!! $text" -ForegroundColor Red; exit 1 }

# ---------------------------------------------------------------- docker
Step 'docker'
try { docker version --format '   client {{.Client.Version}} / server {{.Server.Version}}' }
catch { Die 'Docker is not installed, or Docker Desktop is not running. Start it and try again.' }

docker compose version | ForEach-Object { Write-Host "   $_" }

# ---------------------------------------------------------------- directories
Step 'directories'
foreach ($d in 'state', 'config', 'secrets', 'tls', 'repos', 'kb', 'console') {
    New-Item -ItemType Directory -Force -Path (Join-Path $Root $d) | Out-Null
}

$registryCfg = Join-Path $Root 'config/LinuxRegistry.cfg'
if (-not (Test-Path $registryCfg)) {
    Copy-Item (Join-Path $Root 'seed/reg/LinuxRegistry.cfg') $registryCfg
    Write-Host '   wrote config/LinuxRegistry.cfg from the seed'
}

$connCache = Join-Path $Root 'secrets/llm_connection_cache.cfg'
if (-not (Test-Path $connCache)) {
    Copy-Item (Join-Path $Root 'seed/llm_connection_cache.example.cfg') $connCache
    Write-Host '   !! created secrets/llm_connection_cache.cfg from the TEMPLATE' -ForegroundColor Yellow
    Write-Host '      It holds placeholder keys -- every model call fails until you put real ones in.' -ForegroundColor Yellow
}

# ---------------------------------------------------------------- images
Step 'images'
$manifest = Join-Path $Root 'images/manifest.env'
$bundledTag = $Tag
$bundledRegistry = 'ecosystem-local'

if ((-not $Pull) -and (Test-Path $manifest)) {
    Get-Content $manifest | ForEach-Object {
        if ($_ -match '^\s*BUNDLE_REGISTRY\s*=\s*(.+)$') { $bundledRegistry = $Matches[1].Trim() }
        if ($_ -match '^\s*BUNDLE_TAG\s*=\s*(.+)$')      { $bundledTag = $Matches[1].Trim() }
    }
}

if ($Pull) {
    $registry = if ($env:REGISTRY) { $env:REGISTRY } else { 'ecosystem-local' }
    foreach ($service in 'llmproxy', 'esengine', 'esroutine', 'escentral', 'esprojects', 'eskb', 'seed') {
        Write-Host "   pulling $registry/ecosystem-$service`:$Tag"
        docker pull -q "$registry/ecosystem-$service`:$Tag" | Out-Null
    }
}
else {
    $tars = Get-ChildItem (Join-Path $Root 'images') -Filter '*.tar.gz' -ErrorAction SilentlyContinue
    if (-not $tars) { Die 'No images/*.tar.gz and no -Pull given. Nothing to run.' }

    foreach ($tar in $tars) {
        Write-Host "   loading $($tar.Name)"
        docker load -i $tar.FullName | Out-Null
    }
}

$Tag = $bundledTag
$env:REGISTRY = $bundledRegistry
$env:TAG = $bundledTag

# ---------------------------------------------------------------- certificate + login
Step 'the gate'

$crt = Join-Path $Root 'tls/server.crt'
$htpasswd = Join-Path $Root 'tls/htpasswd'

if (-not (Test-Path $crt)) {
    # IP literal and DNS name need different SAN entries; getting this wrong is the usual
    # reason a self-signed certificate "does not work" when it is in fact correct.
    $san = if ($Address -match '^\d{1,3}(\.\d{1,3}){3}$') { "IP:$Address" } else { "DNS:$Address" }

    Write-Host "   issuing a certificate for $san (needs network for openssl, once)"
    docker run --rm -v "${Root}/tls:/tls" nginx:stable-alpine sh -c @"
apk add --no-cache openssl >/dev/null 2>&1 || { echo 'NO-OPENSSL'; exit 3; }
openssl req -x509 -newkey rsa:2048 -nodes -days 825 \
  -keyout /tls/server.key -out /tls/server.crt \
  -subj '/CN=ecosystem-central' \
  -addext 'subjectAltName=$san' \
  -addext 'basicConstraints=critical,CA:FALSE' \
  -addext 'keyUsage=critical,digitalSignature,keyEncipherment' \
  -addext 'extendedKeyUsage=serverAuth' 2>/dev/null || exit 4
"@

    if ($LASTEXITCODE -eq 3) { Die 'The certificate step needs network (apk add openssl). Connect once and re-run.' }
    if ($LASTEXITCODE -ne 0) { Die "Certificate generation failed (exit $LASTEXITCODE)." }

    Write-Host "   wrote tls/server.{crt,key} for $san"
}

if (-not (Test-Path $htpasswd)) {
    if ([string]::IsNullOrWhiteSpace($ConsolePassword)) {
        $bytes = New-Object byte[] 18
        # PowerShell 5.1 has no method chaining on a static call, so Create() and GetBytes()
        # are two statements -- the one-liner parses on 7 and fails on 5.1, which is what a
        # Windows laptop actually runs.
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        $rng.GetBytes($bytes)
        $ConsolePassword = [Convert]::ToBase64String($bytes) -replace '[/+=]', ''
    }

    # apr1: nginx reads it, and it is what openssl gives us without apache's htpasswd.
    # The hash is 0644 on purpose -- nginx's worker user must read it, and it is a hash.
    $line = docker run --rm nginx:stable-alpine sh -c "apk add --no-cache openssl >/dev/null 2>&1; openssl passwd -apr1 '$ConsolePassword'"
    if ($LASTEXITCODE -ne 0) { Die 'Could not build the htpasswd entry (needs openssl).' }

    $entry = "$User`:$($line | Select-Object -Last 1)"
    [IO.File]::WriteAllText($htpasswd, "$entry`n", (New-Object Text.UTF8Encoding($false)))

    Write-Host ''
    Write-Host '   ============================================================' -ForegroundColor Green
    Write-Host "   login for $User" -ForegroundColor Green
    Write-Host "     $ConsolePassword" -ForegroundColor Green
    Write-Host '   Printed once. Stored only as a hash in tls/htpasswd.' -ForegroundColor Green
    Write-Host '   ============================================================' -ForegroundColor Green
    Write-Host ''
}
else {
    Write-Host '   tls/htpasswd already exists -- keeping it'
}

# ---------------------------------------------------------------- .env
Step '.env'
$envFile = Join-Path $Root '.env'
$envText = @(
    '# Written by bootstrap-windows.ps1 -- the bundle''s own images, not a registry.'
    "REGISTRY=$bundledRegistry"
    "TAG=$bundledTag"
    'REPOS_PATH=./repos'
    'WITH_ENGINE_SDK=0'
    'FORCE_CONFIG=0'
    'KB_SEARCH_URL='
    'BOARD_EDGE_ADDRESS='
    'GATE_PORT=443'
) -join "`n"

[IO.File]::WriteAllText($envFile, "$envText`n", (New-Object Text.UTF8Encoding($false)))
Write-Host "   wrote .env (GATE_PORT=443, TAG=$bundledTag)"

# ---------------------------------------------------------------- up
Step 'starting'
docker compose -f docker-compose.yml --profile tls up -d --remove-orphans
if ($LASTEXITCODE -ne 0) { Die 'docker compose up failed -- see the output above.' }

Step 'waiting for health'
for ($i = 0; $i -lt 40; $i++) {
    $bad = docker compose -f docker-compose.yml --profile tls ps --format '{{.Name}} {{.Health}}' |
           Where-Object { $_ -notmatch 'healthy' }

    if (-not $bad) { break }
    Start-Sleep -Seconds 3
}

docker compose -f docker-compose.yml --profile tls ps

Write-Host ''
Write-Host '== the harness is up' -ForegroundColor Green
Write-Host "   console:  https://${Address}/          (self-signed -- the browser warns once)"
Write-Host "   board:    https://${Address}:8443/     (paste the board token once)"
Write-Host "   kb:       https://${Address}:8444/"
Write-Host "   token:    $Root\state\projects\token"
Write-Host "   trigger:  http://${Address}:59798/trigger/{routineId}   (X-Routine-Key)"
Write-Host "   key:      $Root\secrets\routine-trigger.key  -- generated on first seed;"
Write-Host '             copy the same value into the portal''s RoutineTrigger:Key'
Write-Host ''
Write-Host '   The board and the KB are on their own ports: the board authenticates with a'
Write-Host '   bearer token in the same header basic auth uses, so sharing a port makes the'
Write-Host '   browser throw a login popup over the board''s own API calls.'
Write-Host ''
Write-Host '   Put real keys in secrets\llm_connection_cache.cfg before expecting a model call'
Write-Host '   to succeed -- the template ships placeholders on purpose.'
