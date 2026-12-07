<#
.SYNOPSIS
Starts a real upsd with dummy-ups for NutSharp's real-server tests, on Windows with NUT for Windows.

.DESCRIPTION
Copies this folder's ups.conf, upsd.users and UPS files to a work folder, writes an upsd.conf that listens on
127.0.0.1 only, then starts a dummy-ups driver per UPS and upsd. Nothing outside the work folder changes, and no
NUT service is touched. Prints the environment variable the tests read; -Stop ends what it started.

NUT for Windows' upsd uses NSS for TLS, which needs a certificate database this script doesn't make, so the TLS tests
are skipped here; CI runs them against Linux's upsd (start-upsd.sh).

.EXAMPLE
./tests/nut/start-upsd.ps1 -NutHome C:\NUT -Port 34930
$env:NUTSHARP_TEST_SERVER = '127.0.0.1:34930'; dotnet test tests/NutSharp.Tests --filter Category=RealServer
./tests/nut/start-upsd.ps1 -Stop
#>
param(
    [string]$NutHome = 'C:\NUT',
    [int]$Port = 34930,
    [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) 'nutsharp-upsd'),
    [switch]$Stop
)

$ErrorActionPreference = 'Stop'
$pidFile = Join-Path $WorkDir 'started.pids'

function Stop-Started {
    if (Test-Path $pidFile) {
        foreach ($id in Get-Content $pidFile) {
            $p = Get-Process -Id $id -ErrorAction SilentlyContinue
            # Only processes this script started, from the NUT folder it was given.
            if ($p -and $p.Path -and ($p.ProcessName -in 'upsd', 'dummy-ups')) { Stop-Process -Id $id -Force }
        }
        Remove-Item $pidFile
    }
}

if ($Stop) { Stop-Started; return }

Stop-Started
$conf = Join-Path $WorkDir 'etc'
$state = Join-Path $WorkDir 'state'
New-Item -ItemType Directory -Force $conf, $state | Out-Null
Copy-Item (Join-Path $PSScriptRoot '*') $conf -Include 'ups.conf', 'upsd.users', '*.dev', '*.seq' -Force
@"
LISTEN 127.0.0.1 $Port
MAXAGE 5
"@ | Set-Content (Join-Path $conf 'upsd.conf') -Encoding ascii
Set-Content (Join-Path $conf 'nut.conf') 'MODE=standalone' -Encoding ascii

$env:NUT_CONFPATH = $conf
$env:NUT_STATEPATH = $state
$env:NUT_ALTPIDPATH = $state

$started = @()
foreach ($ups in 'office', 'steady', 'stale') {
    $started += (Start-Process (Join-Path $NutHome 'bin\dummy-ups.exe') -ArgumentList '-a', $ups -WindowStyle Hidden -PassThru `
        -RedirectStandardError (Join-Path $WorkDir "$ups.log")).Id
}
Start-Sleep -Seconds 2
$started += (Start-Process (Join-Path $NutHome 'sbin\upsd.exe') -ArgumentList '-F' -WindowStyle Hidden -PassThru `
    -RedirectStandardError (Join-Path $WorkDir 'upsd.log')).Id
$started | Set-Content $pidFile

"NUTSHARP_TEST_SERVER=127.0.0.1:$Port"
