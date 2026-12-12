# Removes GpuCapGuard and restores the Dell/NVIDIA defaults. Run as Administrator.
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
           [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script from an Administrator PowerShell.' }

Stop-ScheduledTask -TaskName GpuCapGuard -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName GpuCapGuard -Confirm:$false -ErrorAction SilentlyContinue
Get-Process GpuCapGuard -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-Item (Join-Path $env:ProgramFiles 'GpuCapGuard') -Recurse -Force -ErrorAction SilentlyContinue

Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object InstanceId -like 'ACPI\NVDA0820*' |
    ForEach-Object { pnputil /enable-device $_.InstanceId | Out-Null }
'GpuCapGuard removed and NVIDIA Platform Controllers and Framework re-enabled. Restart Windows.'
