# Installs the PowerShell build of FanSwitch. Run once, as administrator.
#
# Registers a scheduled task that starts the app elevated at logon, then starts
# it immediately. A scheduled task is used rather than a Run registry key
# because cctk.exe requires elevation even to read a BIOS setting; a Run entry
# would start the app without an elevated token and leave it unable to work.

$ErrorActionPreference = 'Stop'

$identity = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host ''
    Write-Host '  Administrator rights required.' -ForegroundColor Red
    Write-Host '  Open PowerShell with Ctrl+Shift+Enter and run this again.'
    Write-Host ''
    return
}

$user     = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$app      = Join-Path $PSScriptRoot 'FanSwitch.ps1'
$taskName = 'FanSwitch'

if (-not (Test-Path $app)) { throw "FanSwitch.ps1 not found in $PSScriptRoot" }

$action = New-ScheduledTaskAction -Execute 'powershell.exe' `
          -Argument ('-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}"' -f $app)

$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest

# ExecutionTimeLimit zero means no limit; the default would eventually kill a
# tray app that is meant to stay resident.
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
            -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Force `
    -Description 'Starts FanSwitch elevated at logon.' | Out-Null

Write-Host ''
Write-Host "  Scheduled task '$taskName' registered for $user." -ForegroundColor Green

Start-ScheduledTask -TaskName $taskName
Start-Sleep -Seconds 5
Write-Host '  Started. Look for the fan icon in the notification area.' -ForegroundColor Green

Write-Host ''
Write-Host '  To uninstall:'
Write-Host "    Unregister-ScheduledTask -TaskName '$taskName' -Confirm:`$false"
Write-Host ''
