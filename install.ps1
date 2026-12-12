# Installs GpuCapGuard as a hidden startup task (runs as SYSTEM). Run as Administrator.
$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
           [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script from an Administrator PowerShell.' }

$src = Split-Path -Parent $MyInvocation.MyCommand.Path
$dst = Join-Path $env:ProgramFiles 'GpuCapGuard'   # admin-only folder: the SYSTEM task can't be hijacked

& "$src\build.ps1"   # always build from source, so the installed exe matches the code

Stop-ScheduledTask -TaskName GpuCapGuard -ErrorAction SilentlyContinue
Get-Process GpuCapGuard -ErrorAction SilentlyContinue | Stop-Process -Force
New-Item -ItemType Directory -Force $dst | Out-Null
Copy-Item "$src\GpuCapGuard.exe" $dst -Force
if (-not (Test-Path "$dst\GpuCapGuard.ini")) { Copy-Item "$src\GpuCapGuard.ini" $dst }   # keep existing settings

$action    = New-ScheduledTaskAction -Execute "$dst\GpuCapGuard.exe"
$trigger   = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
             -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName GpuCapGuard -Action $action -Trigger $trigger -Principal $principal `
                       -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName GpuCapGuard
"Installed to $dst and started. Settings: $dst\GpuCapGuard.ini  Log: $env:ProgramData\GpuCapGuard\log.txt"
