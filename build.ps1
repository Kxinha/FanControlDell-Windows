# Builds FanSwitch.exe with the C# compiler that ships with the .NET Framework.
# No SDK, no NuGet, no downloads.

$ErrorActionPreference = 'Stop'

$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
if (-not (Test-Path $csc)) { throw 'C# compiler not found. Is the .NET Framework 4.x installed?' }

$root = $PSScriptRoot
$out  = Join-Path $root 'FanSwitch.exe'

& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /out:"$out" `
    /win32manifest:"$root\src\app.manifest" `
    /reference:System.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Management.dll `
    "$root\src\FanSwitch.cs"

if ($LASTEXITCODE -ne 0) { throw "Build failed (exit $LASTEXITCODE)." }

$size = [math]::Round((Get-Item $out).Length / 1KB, 1)
Write-Host "Built $out ($size KB)" -ForegroundColor Green
