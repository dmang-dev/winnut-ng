# Created with tools/make_packages.py from packaging/chocolatey. Template values are in {{double braces}}.
$ErrorActionPreference = 'Stop'

$packageArgs = @{
  packageName    = $env:ChocolateyPackageName
  fileType       = 'msi'
  url64bit       = 'https://github.com/dmang-dev/winnut-ng/releases/download/v{{Version}}/WinNUT-ng-{{Version}}-x64.msi'
  checksum64     = '{{MsiX64Sha256|lower}}'
  checksumType64 = 'sha256'
  softwareName   = 'WinNUT-ng'
  silentArgs     = "/qn /norestart /l*v `"$($env:TEMP)\$($env:ChocolateyPackageName).$($env:ChocolateyPackageVersion).MsiInstall.log`""
  validExitCodes = @(0, 3010, 1641)
}

# Chocolatey has no separate ARM64 URL: pick the ARM64 MSI on an ARM64 PC. Ask for the OS's architecture rather than
# this process's, which may be emulated; the variables cover an older .NET Framework without RuntimeInformation.
$osArchitecture = try { [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() } catch { '' }
if ($osArchitecture -eq 'Arm64' -or $env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') {
  $packageArgs.url64bit   = 'https://github.com/dmang-dev/winnut-ng/releases/download/v{{Version}}/WinNUT-ng-{{Version}}-arm64.msi'
  $packageArgs.checksum64 = '{{MsiArm64Sha256|lower}}'
}

# /Service: also install the Windows service. On an upgrade the MSI keeps what was installed before.
$pp = Get-PackageParameters
if ($pp.Service) {
  $packageArgs.silentArgs += ' SERVICE=1'
}

Install-ChocolateyPackage @packageArgs
