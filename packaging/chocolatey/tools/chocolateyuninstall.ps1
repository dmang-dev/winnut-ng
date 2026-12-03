$ErrorActionPreference = 'Stop'

# WinNUT-Client 2.x is listed as "WinNUT-Client", so this finds only WinNUT-ng.
[array]$keys = Get-UninstallRegistryKey -SoftwareName 'WinNUT-ng'

if ($keys.Count -eq 1) {
  Uninstall-ChocolateyPackage -PackageName $env:ChocolateyPackageName `
    -FileType 'msi' `
    -SilentArgs "$($keys[0].PSChildName) /qn /norestart" `
    -ValidExitCodes @(0, 3010, 1605, 1614, 1641)
}
elseif ($keys.Count -eq 0) {
  Write-Warning "WinNUT-ng is no longer installed; nothing to uninstall."
}
else {
  Write-Warning "$($keys.Count) entries named WinNUT-ng were found, so none was uninstalled. Uninstall it from Installed apps."
  $keys | ForEach-Object { Write-Warning "- $($_.DisplayName) $($_.DisplayVersion)" }
}
