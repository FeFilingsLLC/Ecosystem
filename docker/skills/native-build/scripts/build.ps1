<#
.SYNOPSIS
    Build the native library (and its JNI wrapper) for every target in build/matrix.json - the PowerShell twin of
    build.sh.

.DESCRIPTION
    Mirrors build.sh step for step: same matrix, same images, same verification, same delivery layout. It exists
    because the Windows side of this project is driven from PowerShell, and a build that only works from a bash
    shell is a build half the team cannot run.

    ! NOTHING IS INSTALLED ON THE HOST. Every compiler lives in a pinned image named by build/matrix.json; the
    host needs only a reachable Docker daemon (Docker Desktop on Windows).

    ! THIS MUST PRODUCE THE SAME ARTIFACTS AS build.sh. If a flag or a target changes, change it in
    build/matrix.json or build/inside.sh - never in one of the two entry scripts only, or the two drift and the
    delivery depends on who ran it.

.PARAMETER Target
    One or more target names from the matrix (linux-x64, windows-x64, android-arm64-v8a ...). Default: all.

.PARAMETER DeliverTo
    Write a delivery folder (lib/<lib>.jar, natives/<target>/, android/jniLibs/<abi>/, manifest.json) here.

.PARAMETER Images
    (Re)build the builder images from build/images/*.Dockerfile.

.PARAMETER List
    Print what the matrix can build and exit.

.EXAMPLE
    .\build.ps1 -Target windows-x64 -DeliverTo ..\delivery
#>
[CmdletBinding()]
param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]] $Target,

    [string] $DeliverTo,

    [switch] $Images,

    [switch] $List
)

$ErrorActionPreference = 'Stop'

# ! script root, not the caller's directory: the matrix, the Dockerfiles and the sources are all relative to it.
Push-Location $PSScriptRoot
try {
    function Get-Matrix {
        Get-Content -Raw 'build/matrix.json' | ConvertFrom-Json
    }

    function Get-Rows {
        param($Matrix, [string[]] $Wanted)

        $baseline = $Matrix.baseline
        $rows = foreach ($name in $Matrix.targets.PSObject.Properties.Name) {
            if ($Wanted -and ($Wanted -notcontains $name)) { continue }

            $t = $Matrix.targets.$name
            [pscustomobject]@{
                Target   = $name
                Os       = $t.os
                Arch     = $t.arch
                Image    = $t.image
                Artifact = $t.artifact
                JniLibs  = if ($t.jniLibs) { $t.jniLibs } else { '-' }
                Glibc    = $baseline.glibc
                Api      = if ($t.os -eq 'android') { "$($baseline.androidApi)" } else { '' }
            }
        }

        $rows
    }

    function Assert-Docker {
        docker info *> $null

        if ($LASTEXITCODE -ne 0) {
            throw @'
no Docker daemon reachable.

The builders are container images on purpose: the host installs no compiler, so the versions are identical
everywhere. If Docker Desktop is running and the socket is still not visible to this shell, docs/sockets.md has
the ways to fix it and what to do if the environment forbids all of them.
'@
        }
    }

    $matrix = Get-Matrix

    if ($List) {
        Get-Rows -Matrix $matrix | Format-Table -AutoSize | Out-String | Write-Host
        Write-Host "glibc baseline $($matrix.baseline.glibc) * android API $($matrix.baseline.androidApi)"
        return
    }

    Assert-Docker

    if ($Images) {
        $seen = @{}

        foreach ($row in (Get-Rows -Matrix $matrix)) {
            if ($seen.ContainsKey($row.Image)) { continue }
            $seen[$row.Image] = $true

            # one Dockerfile per OS, named the same way build.sh derives it
            $dockerfile = "build/images/$($row.Os).Dockerfile"

            Write-Host "== image $($row.Image) ($dockerfile)"
            docker build -f $dockerfile -t $row.Image .

            if ($LASTEXITCODE -ne 0) { throw "image build failed: $($row.Image)" }
        }

        return
    }

    $rows = Get-Rows -Matrix $matrix -Wanted $Target

    if (-not $rows) { throw "no target matched [$($Target -join ', ')]" }

    New-Item -ItemType Directory -Force -Path dist | Out-Null

    # ! The mount path comes from Docker, not from PowerShell: a Windows path with a drive letter must be handed
    # to Docker Desktop in the form it understands, and PWD is already in that form.
    $mount = (Get-Location).Path

    foreach ($row in $rows) {
        Write-Host ''
        Write-Host "===== $($row.Target) ($($row.Os)/$($row.Arch)) - $($row.Image)"

        # ! On Linux/macOS the container runs as the invoking user, or every artifact lands owned by root and the
        # next build cannot replace it. On Windows the bind mount already maps to the Windows user, and a POSIX
        # uid means nothing to the daemon there.
        #
        # ! NOT `$IsWindows`: that variable only exists from PowerShell 6. Under Windows PowerShell 5.1 it is
        # $null, `-not $null` is $true, and the script would hand `--user $(id -u)` to a Windows daemon. 5.1 runs
        # only on Windows, so the version is the honest test.
        $onWindows = if ($PSVersionTable.PSVersion.Major -ge 6) { $IsWindows } else { $true }

        $userArgs = @()
        if (-not $onWindows) {
            $userArgs = @('--user', "$(id -u):$(id -g)", '-e', 'HOME=/tmp')
        }

        docker run --rm @userArgs `
            -v "${mount}:/work" -w /work `
            -e "TARGET=$($row.Target)" -e "OS=$($row.Os)" -e "ARCH=$($row.Arch)" `
            -e "ARTIFACT=$($row.Artifact)" -e "GLIBC_FLOOR=$($row.Glibc)" -e "ANDROID_API=$($row.Api)" `
            -e "LIBRARY=$($matrix.library)" `
            $row.Image sh build/inside.sh

        if ($LASTEXITCODE -ne 0) { throw "build failed: $($row.Target)" }
    }

    if ($DeliverTo) {
        # ! NOT `python`. Windows has python.exe, Linux images and WSL have python3, and the delivery step failing
        # on the name of the interpreter after a clean six-target build is the least useful failure there is.
        $python = @('python3', 'python') |
                  Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } |
                  Select-Object -First 1

        if (-not $python) {
            throw 'python3 (or python) is needed to lay out the delivery from build/matrix.json'
        }

        & $python tools/deliver.py --dist dist --out $DeliverTo --matrix build/matrix.json

        if ($LASTEXITCODE -ne 0) { throw "delivery layout failed" }
    }

    Write-Host ''
    Write-Host '== done. artifacts are under dist/. A delivery layout needs -DeliverTo DIR.'
}
finally {
    Pop-Location
}
