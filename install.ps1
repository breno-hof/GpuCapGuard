# Installs GpuCapGuard: starts at your logon with admin rights (no UAC prompt) and shows a tray icon.
# Run as Administrator.
#   .\install.ps1            build from source (default)
#   .\install.ps1 -Prebuilt  use the GpuCapGuard.exe from a GitHub release (verify it first, see README)
param([switch]$Prebuilt)
$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
           [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw 'Run this script from an Administrator PowerShell.' }

$src  = Split-Path -Parent $MyInvocation.MyCommand.Path
$dst  = Join-Path $env:ProgramFiles 'GpuCapGuard'    # admin-only folder: the elevated task can't be hijacked
$user = (Get-CimInstance Win32_ComputerSystem).UserName   # the signed-in user (DOMAIN\name)
if (-not $user) { $user = "$env:USERDOMAIN\$env:USERNAME" }

if ($Prebuilt) {
    if (-not (Test-Path "$src\GpuCapGuard.exe")) { throw 'GpuCapGuard.exe not found next to install.ps1.' }
    'Using the prebuilt GpuCapGuard.exe (SHA256 ' + (Get-FileHash "$src\GpuCapGuard.exe").Hash + ')'
} else {
    & "$src\build.ps1"   # build from source, so the installed exe matches the code
}

Stop-ScheduledTask -TaskName GpuCapGuard -ErrorAction SilentlyContinue
Get-Process GpuCapGuard -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep 1
New-Item -ItemType Directory -Force $dst | Out-Null
Copy-Item "$src\GpuCapGuard.exe" $dst -Force
$ini = "$dst\GpuCapGuard.ini"
if ((Test-Path $ini) -and (Select-String -Path $ini -Pattern '^\s*Mode\s*=' -Quiet)) {
    Move-Item $ini "$ini.v1.bak" -Force    # 1.x settings don't apply to 2.x
    "Old 1.x settings saved as GpuCapGuard.ini.v1.bak"
}
if (-not (Test-Path $ini)) { Copy-Item "$src\GpuCapGuard.ini" $dst }   # keep existing 2.x settings
else {
    # Add settings introduced by newer versions (with their comments), keeping the user's values.
    $have = @{}
    Get-Content $ini | ForEach-Object { if ($_ -match '^\s*([A-Za-z]+)\s*=') { $have[$Matches[1].ToLower()] = 1 } }
    $block = @(); $added = @()
    foreach ($line in Get-Content "$src\GpuCapGuard.ini") {
        if ($line -match '^\s*;') { $block += $line; continue }
        if ($line -match '^\s*([A-Za-z]+)\s*=' -and -not $have.ContainsKey($Matches[1].ToLower())) {
            $added += ''; $added += $block; $added += $line
        }
        $block = @()
    }
    if ($added.Count) { Add-Content $ini $added -Encoding ascii; "Added new settings to GpuCapGuard.ini" }
}

$action    = New-ScheduledTaskAction -Execute "$dst\GpuCapGuard.exe"
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
             -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName GpuCapGuard -Action $action -Trigger $trigger -Principal $principal `
                       -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName GpuCapGuard
"Installed to $dst for $user and started (look for the G icon in the tray)."
"Settings: $dst\GpuCapGuard.ini   Log: $env:ProgramData\GpuCapGuard\log.txt"
