# FanSwitch - tray control for the Dell fan override (FanCtrlOvrd).
#
# The setting chooses WHO controls fan speed, not whether the fan spins:
#   Enabled  -> forced full speed
#   Disabled -> firmware curve takes over
# There is no "off" state, and no percentage - the BIOS exposes only these two.
#
# Design notes:
#   cctk.exe takes 7-10 s per call; the Dell WMI provider 0.3-4 s. Both run in a
#   background runspace that publishes to a synchronized hashtable. The UI timer
#   only reads that hashtable, so it never blocks. An earlier version called
#   cctk from a 5 s WinForms timer and froze permanently.
#
#   Initial state comes from preferencia.txt so the icon is correct immediately;
#   cctk confirms it in the background.
#
# Requires elevation - cctk needs admin even to read. The "FanSwitch (bandeja)"
# scheduled task provides it.
#
# ASCII only: PowerShell 5.1 reads BOM-less .ps1 as ANSI.

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -Name Win -Namespace Con -MemberDefinition @'
[DllImport("kernel32.dll")] public static extern IntPtr GetConsoleWindow();
[DllImport("user32.dll")]   public static extern bool ShowWindow(IntPtr h, int c);
'@
$console = [Con.Win]::GetConsoleWindow()
if ($console -ne [IntPtr]::Zero) { [Con.Win]::ShowWindow($console, 0) | Out-Null }

# cctk is located at runtime: the install path differs between 32/64-bit
# packages and Dell versions.
function Find-Cctk {
    $candidates = @(
        'C:\Program Files (x86)\Dell\Command Configure\X86_64\cctk.exe',
        'C:\Program Files\Dell\Command Configure\X86_64\cctk.exe',
        'C:\Program Files (x86)\Dell\Command Configure\X86\cctk.exe',
        'C:\Program Files\Dell\Command Configure\X86\cctk.exe'
    )
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    foreach ($root in @('C:\Program Files (x86)\Dell', 'C:\Program Files\Dell')) {
        if (Test-Path $root) {
            $hit = Get-ChildItem $root -Recurse -Filter cctk.exe -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($hit) { return $hit.FullName }
        }
    }
    return $null
}

$cctk = Find-Cctk

# ProgramData, not the script folder: the "Manter desempenho maximo" task runs
# as SYSTEM and reads this at boot to honour the choice made here.
$prefDir = Join-Path $env:ProgramData 'FanSwitch'
if (-not (Test-Path $prefDir)) { New-Item -ItemType Directory -Path $prefDir -Force | Out-Null }
$pref = Join-Path $prefDir 'preference.txt'

$TaskName = 'FanSwitch'
$ScriptPath = $PSCommandPath

function Test-Startup {
    [bool](Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue)
}

# A scheduled task with RunLevel Highest, not a Run key: cctk needs admin, and
# a Run key entry would start the app unelevated and leave it unable to read
# or write the BIOS setting.
function Set-Startup([bool]$enable) {
    try {
        if ($enable) {
            $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
            $action = New-ScheduledTaskAction -Execute 'powershell.exe' `
                      -Argument ('-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}"' -f $ScriptPath)
            $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
            $principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
                        -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable
            Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
                -Principal $principal -Settings $settings -Force `
                -Description 'Starts FanSwitch elevated at logon.' | Out-Null
        } else {
            Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
        }
    } catch { }
}

$sync = [hashtable]::Synchronized(@{
    State   = 'Checking'   # Enabled | Disabled | Checking | NoCctk | NoAdmin | Error
    Rpm     = $null
    Temp    = $null
    Busy    = $false
    Request = $null
    Quit    = $false
})

if (Test-Path $pref) {
    $saved = (Get-Content $pref -ErrorAction SilentlyContinue | Select-Object -First 1)
    if ($saved) { $sync.State = $saved.Trim() }
}

# --- background worker -------------------------------------------------------
$rs = [runspacefactory]::CreateRunspace()
$rs.ApartmentState = 'MTA'
$rs.ThreadOptions  = 'ReuseThread'
$rs.Open()
$rs.SessionStateProxy.SetVariable('sync', $sync)
$rs.SessionStateProxy.SetVariable('cctk', $cctk)
$rs.SessionStateProxy.SetVariable('pref', $pref)

$worker = [powershell]::Create()
$worker.Runspace = $rs
[void]$worker.AddScript({
    function Read-State {
        if (-not (Test-Path $cctk)) { return 'NoCctk' }
        try   { $r = ((& $cctk --FanCtrlOvrd) -join ' ').Trim() }
        catch { return 'Error' }
        if     ($r -match 'privileges required') { return 'NoAdmin'  }
        elseif ($r -match 'Enabled')             { return 'Enabled'  }
        elseif ($r -match 'Disabled')            { return 'Disabled' }
        else                                     { return 'Error'    }
    }

    function Read-Sensors {
        try {
            $s = Get-CimInstance -Namespace root\dcim\sysman -ClassName DCIM_NumericSensor -ErrorAction Stop |
                 Where-Object { $_.ElementName -match 'CPU Fan|CPU Thermal' }
            $sync.Rpm  = ($s | Where-Object { $_.ElementName -match 'Fan'     } | Select-Object -First 1).CurrentReading
            $sync.Temp = ($s | Where-Object { $_.ElementName -match 'Thermal' } | Select-Object -First 1).CurrentReading
        } catch { }
    }

    Read-Sensors
    $actual = Read-State
    if ($actual -ne 'Error') { $sync.State = $actual }

    $lastSensor = [datetime]::Now

    while (-not $sync.Quit) {
        if ($sync.Request) {
            $value = $sync.Request
            $sync.Request = $null
            $sync.Busy    = $true
            try {
                # The write must be verified. cctk exits 0 even when it refuses
                # (BIOS setup password, unsupported option), so trusting the
                # call would report a change that never happened.
                $out = ((& $cctk "--FanCtrlOvrd=$value") -join ' ').Trim()

                if ($out -match 'privileges required') {
                    $sync.State = 'NoAdmin'
                } elseif ($out -match 'not available|cannot be configured') {
                    $sync.State = 'Unsupported'
                } elseif ($out -match 'password') {
                    $sync.State = 'Error'      # BIOS setup password set
                } elseif ($out -match $value) {
                    # Read at boot by the performance-keeper task, so the choice
                    # survives a restart instead of being forced back on.
                    Set-Content -Path $pref -Value $value -Encoding ascii
                    $sync.State = $value
                } else {
                    $sync.State = 'Error'
                }
            } catch {
                $sync.State = 'Error'
            }
            $sync.Busy = $false
            Read-Sensors
            $lastSensor = [datetime]::Now
        }

        if (([datetime]::Now - $lastSensor).TotalSeconds -ge 5) {
            Read-Sensors
            $lastSensor = [datetime]::Now
        }

        Start-Sleep -Milliseconds 250
    }
})
$handle = $worker.BeginInvoke()

# --- icon --------------------------------------------------------------------
function New-FanIcon([System.Drawing.Color]$color) {
    $bmp = New-Object System.Drawing.Bitmap 32, 32
    $g   = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    $brush = New-Object System.Drawing.SolidBrush $color
    $pen   = New-Object System.Drawing.Pen $color, 2.5

    $g.DrawEllipse($pen, 2, 2, 27, 27)

    $saved = $g.Save()
    $g.TranslateTransform(16, 16)
    for ($i = 0; $i -lt 3; $i++) {
        $g.RotateTransform(120)
        $g.FillEllipse($brush, -3.5, -12.5, 8, 10)
    }
    $g.Restore($saved)
    $g.FillEllipse($brush, 13, 13, 6, 6)

    $pen.Dispose(); $brush.Dispose(); $g.Dispose()
    $h = $bmp.GetHicon()
    $bmp.Dispose()
    return [System.Drawing.Icon]::FromHandle($h)
}

# Blue rather than grey for automatic: grey reads as "stopped", and the fan
# never stops in either mode.
$icoFull  = New-FanIcon ([System.Drawing.Color]::FromArgb(255,  80, 220, 120))
$icoAuto  = New-FanIcon ([System.Drawing.Color]::FromArgb(255,  95, 170, 240))
$icoBusy  = New-FanIcon ([System.Drawing.Color]::FromArgb(255, 240, 182,  72))
$icoError = New-FanIcon ([System.Drawing.Color]::FromArgb(255, 240,  94,  86))

# --- tray --------------------------------------------------------------------
$menu = New-Object System.Windows.Forms.ContextMenuStrip

$miStatus = New-Object System.Windows.Forms.ToolStripMenuItem
$miStatus.Text = 'Checking...'
$miStatus.Enabled = $false

$miFull = New-Object System.Windows.Forms.ToolStripMenuItem
$miFull.Text = 'Full speed'

$miAuto = New-Object System.Windows.Forms.ToolStripMenuItem
$miAuto.Text = 'Automatic  (BIOS controlled)'

$miStartup = New-Object System.Windows.Forms.ToolStripMenuItem
$miStartup.Text = 'Start with Windows'
$miStartup.Checked = Test-Startup

$miExit = New-Object System.Windows.Forms.ToolStripMenuItem
$miExit.Text = 'Exit'

$menu.Items.AddRange(@(
    $miStatus,
    (New-Object System.Windows.Forms.ToolStripSeparator),
    $miFull,
    $miAuto,
    (New-Object System.Windows.Forms.ToolStripSeparator),
    $miStartup,
    (New-Object System.Windows.Forms.ToolStripSeparator),
    $miExit
))

$tray = New-Object System.Windows.Forms.NotifyIcon
$tray.Icon = $icoAuto
$tray.Text = 'FanSwitch'
$tray.ContextMenuStrip = $menu
$tray.Visible = $true

# Reads the hashtable only - no cctk, no WMI, so it never blocks.
function Update-Ui {
    $reading = if ($sync.Rpm) { "$($sync.Rpm) RPM, $($sync.Temp) C" } else { 'no sensor data' }

    if ($sync.Busy) {
        $tray.Icon = $icoBusy
        $tray.Text = 'FanSwitch - applying...'
        $miStatus.Text  = 'Applying to BIOS (~10s)'
        $miFull.Enabled = $false
        $miAuto.Enabled = $false
        return
    }

    switch ($sync.State) {
        'Enabled' {
            $tray.Icon = $icoFull
            $tray.Text = "Fan: full speed`n$reading"
            $miStatus.Text  = "Full speed - $reading"
            $miFull.Checked = $true;  $miAuto.Checked = $false
            $miFull.Enabled = $false; $miAuto.Enabled = $true
        }
        'Disabled' {
            $tray.Icon = $icoAuto
            $tray.Text = "Fan: automatic`n$reading"
            $miStatus.Text  = "Automatic - $reading"
            $miFull.Checked = $false; $miAuto.Checked = $true
            $miFull.Enabled = $true;  $miAuto.Enabled = $false
        }
        'Checking' {
            $tray.Icon = $icoBusy
            $tray.Text = 'FanSwitch - reading BIOS'
            $miStatus.Text  = 'Reading BIOS...'
            $miFull.Enabled = $false; $miAuto.Enabled = $false
        }
        'Unsupported' {
            $tray.Icon = $icoError
            $tray.Text = 'FanSwitch - not supported on this model'
            $miStatus.Text  = 'This BIOS does not expose FanCtrlOvrd'
            $miFull.Enabled = $false; $miAuto.Enabled = $false
        }
        'NoAdmin' {
            $tray.Icon = $icoError
            $tray.Text = 'FanSwitch - administrator rights required'
            $miStatus.Text  = 'Administrator rights required'
            $miFull.Enabled = $false; $miAuto.Enabled = $false
        }
        'NoCctk' {
            $tray.Icon = $icoError
            $tray.Text = 'FanSwitch - cctk.exe not found'
            $miStatus.Text  = 'Dell Command Configure not found'
            $miFull.Enabled = $false; $miAuto.Enabled = $false
        }
        default {
            $tray.Icon = $icoError
            $tray.Text = 'FanSwitch - BIOS access failed'
            $miStatus.Text  = 'BIOS access failed'
            $miFull.Enabled = $true;  $miAuto.Enabled = $true
        }
    }
}

function Request-Mode([string]$value) {
    if ($sync.Busy) { return }
    $sync.Request = $value
    Update-Ui
    $tray.ShowBalloonTip(3000, 'FanSwitch', 'Applying to BIOS, this takes about 10 seconds.', 'Info')
}

$miFull.Add_Click({ Request-Mode 'Enabled'  })
$miAuto.Add_Click({ Request-Mode 'Disabled' })

# Registering a task takes about a second; acceptable for an occasional click.
$miStartup.Add_Click({
    Set-Startup (-not $miStartup.Checked)
    $miStartup.Checked = Test-Startup
    $msg = if ($miStartup.Checked) { 'FanSwitch will start with Windows.' }
           else                    { 'FanSwitch will no longer start with Windows.' }
    $tray.ShowBalloonTip(3000, 'FanSwitch', $msg, 'Info')
})

$tray.Add_MouseDoubleClick({
    if     ($sync.State -eq 'Enabled')  { Request-Mode 'Disabled' }
    elseif ($sync.State -eq 'Disabled') { Request-Mode 'Enabled'  }
})

$miExit.Add_Click({
    $sync.Quit = $true
    $tray.Visible = $false
    $tray.Dispose()
    [System.Windows.Forms.Application]::Exit()
})

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 1000
$timer.Add_Tick({ Update-Ui })
$timer.Start()

Update-Ui
[System.Windows.Forms.Application]::Run()

$sync.Quit = $true
try { $worker.Stop(); $worker.Dispose(); $rs.Close(); $rs.Dispose() } catch { }
