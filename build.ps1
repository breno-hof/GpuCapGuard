# Builds GpuCapGuard.exe with the C# compiler that ships with Windows (.NET Framework 4.x). No SDK needed.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc  = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is required)." }
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
       /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll `
       "/out:$here\GpuCapGuard.exe" "$here\GpuCapGuard.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
"Built $here\GpuCapGuard.exe"
