# FanControlDell-Windows

Windows tray switch for the Dell BIOS fan override (`FanCtrlOvrd`), using Dell Command | Configure.

Two states, one click:

| Icon | State | Meaning |
|---|---|---|
| 🟢 green | Full speed | Override on — the fan runs at full speed permanently |
| 🔵 blue | Automatic | Override off — the firmware curve controls the fan |
| 🟠 amber | Applying | Writing to the BIOS (takes about 10 seconds) |
| 🔴 red | Problem | Not supported, no admin rights, or cctk not found |

## What it does not do

- **There is no "off".** The setting chooses *who* controls fan speed, not whether the fan spins. It spins in both modes.
- **There is no percentage.** The BIOS exposes `FanCtrlOvrd` as an on/off option only. `--FanSpeed` and `--ThermalManagement` exist in the tool but are rejected by many models, including the OptiPlex Micro 7010 this was written on.
- **It does not improve performance by itself.** On a power-limited CPU (any `T` suffix, 35 W), the machine is capped by watts, not heat. Measured on an i5-13500T: forcing the fan from 1996 to 5555 RPM moved the CPU from 76 °C to 73 °C and left sustained all-core clocks unchanged. What you gain is thermal headroom, not speed.

## Requirements

**Hardware**

- A Dell business system: OptiPlex, Latitude, or Precision. Consumer lines (Inspiron, Vostro) usually cannot run Dell Command | Configure.
- A BIOS that exposes `FanCtrlOvrd`. This varies **by model**, not by vendor — the same tool on the same machine accepts `FanCtrlOvrd` and rejects `ThermalManagement`.

**Software**

- Windows 10 or 11.
- [Dell Command | Configure](https://www.dell.com/support/kbdoc/en-us/000178000/dell-command-configure) — provides `cctk.exe`. Required. Without it the app starts and reports `Dell Command Configure not installed`.
- .NET Framework 4.x — already present on Windows 10/11 (`.exe` build only).
- Dell Command | Monitor — **optional**. Only used to display fan RPM and CPU temperature. Without it everything still works, the menu just shows `no sensor data`.

**Permissions**

- Administrator rights. `cctk.exe` requires elevation *even to read* a setting. The `.exe` requests elevation through its manifest; the PowerShell build relies on a scheduled task with `RunLevel Highest`.
- No BIOS setup password. If one is set, `cctk` refuses the write. The app detects this and reports an error instead of showing a state change that did not happen.

### Checking whether your model is supported

```powershell
& "C:\Program Files (x86)\Dell\Command Configure\X86_64\cctk.exe" --FanCtrlOvrd
```

- `FanCtrlOvrd=Disabled` or `FanCtrlOvrd=Enabled` — supported.
- `The option 'FanCtrlOvrd' is not available...` — not supported on your model.
- `'admin/root' privileges required` — run the shell as administrator.

## Two builds, and which one you need

**`FanSwitch.exe`** — single portable binary, ~16 KB, no install. Locates `cctk.exe` at runtime. Use this one.

**`powershell/FanSwitch.ps1`** — identical behaviour, run by `powershell.exe`.

The PowerShell build exists for a specific reason: managed corporate machines often run an EDR or application-control policy that blocks **unsigned** executables. On the machine this was developed on, the compiled `.exe` is blocked with *Access denied* — and so is a freshly compiled "hello world", while a signed Microsoft binary in the same folder runs fine. The PowerShell build sidesteps this because the process being executed is Microsoft-signed `powershell.exe`.

If the `.exe` fails to start with *Access denied* and no visible error, that is the cause. Use the PowerShell build, or ask IT to allow the binary by hash.

> The `.exe` is unsigned, so SmartScreen will warn on first run. *More info → Run anyway.*

## Install

**Portable executable**

1. Download the `.zip` from [Releases](../../releases) and extract it.
2. Run `FanSwitch.exe` and accept the UAC prompt.
3. Right-click the tray icon → **Start with Windows** to persist it.

**PowerShell build**

```powershell
# From an elevated PowerShell prompt
.\powershell\install.ps1
```

This registers a scheduled task that starts the app elevated at logon, and launches it immediately.

**Updating.** Right-click the tray icon → **Check for updates**. It downloads the new version from GitHub, checks its SHA-256, replaces the file and restarts by itself. Both builds have it since 1.1.0.

**Start with Windows** uses a scheduled task with `RunLevel Highest`, not a `Run` registry key. A `Run` entry would start the app without an elevated token, leaving it unable to read or write the BIOS setting.

## Build from source

No SDK required — this uses the C# compiler shipped with the .NET Framework:

```powershell
.\build.ps1
```

## Notes on design

`cctk.exe` takes 7–10 seconds per call and the Dell WMI provider up to 4 seconds. All of it runs on a background thread; the UI only reads cached state. An earlier version called `cctk` from a 5-second UI timer and froze permanently — a 7-second blocking call on a 5-second interval never leaves the UI thread free.

The state written by the app is stored in `%ProgramData%\FanSwitch\preference.txt` so that a boot-time task running as `SYSTEM` can read it and reapply the choice. Without this, any script that reasserts performance settings at boot would silently undo a user's decision to return the fan to automatic.

## Where the setting lives

`FanCtrlOvrd` is stored in BIOS NVRAM, so it survives reboots and OS reinstalls on its own. The app is a front end, not a resident service — closing it does not revert anything.

## License

MIT — see [LICENSE](LICENSE).
