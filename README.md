<div align="center">

<img src="docs/icon.png" width="96" alt="PC Monitor icon">

# PC Monitor

**A lightweight Windows system monitor with a modern dashboard.**
See what's slowing your PC, end heavy apps, free up RAM, check temperatures and battery health, see which app is using your internet, and run a speed test â€” all from one page.

[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?logo=windows)](#requirements)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)
[![Latest release](https://img.shields.io/github/v/release/Adnanarodiya/pc-monitor?label=download)](https://github.com/Adnanarodiya/pc-monitor/releases/latest)

</div>

![Live CPU, memory, disk, GPU and network cards](docs/live-cards.png)
![Hardware and health: CPU and GPU temperatures, SSD health and battery wear](docs/hardware-health.png)

## Features

| | |
|---|---|
| **Live usage** | CPU, RAM, disk, GPU and network with ring gauges and live graphs |
| **Apps & processes** | Every running app with icon, CPU, memory, disk I/O and GPU usage. Sort, search, group by app, and **End** apps in one click (core Windows processes are protected) |
| **Clean memory** | Frees RAM the same way [Mem Reduct](https://github.com/henrypp/memreduct) does: combines duplicate pages, trims working sets, flushes the system file cache and modified list, clears the low-priority standby list |
| **Hardware & health** | CPU temperature and current clock speed, NVIDIA GPU temperature / power / clock / VRAM / P-state, integrated GPU load, SSD health / temperature / life left, battery health (original vs current capacity) and charge rate |
| **Internet usage by app** | Live download/upload speed per app and total data used since the monitor opened |
| **Speed test** | Ping, jitter, download and upload against the nearest Cloudflare server â€” runs only when you click it |
| **Lightweight** | One ~160 KB `.exe`, no installer, no dependencies, ~60 MB RAM. Background work stops when you pause or close the dashboard |

## Download & run

1. Download **`PC-Monitor.zip`** from the [latest release](https://github.com/Adnanarodiya/pc-monitor/releases/latest) and extract it.
2. Right-click **`PCMonitor.exe`** â†’ **Run as administrator** â†’ **Yes**.
3. If Windows shows *"Windows protected your PC"*, click **More info â†’ Run anyway** (the exe is not code-signed).

The dashboard opens in your default browser and a small icon appears in the system tray.

**Desktop shortcut that always opens as admin:** right-click `PCMonitor.exe` â†’ *Send to â†’ Desktop (create shortcut)*, then right-click the shortcut â†’ *Properties â†’ Advancedâ€¦* â†’ tick **Run as administrator**.

**Close it completely:** click the power button in the dashboard (top right) â†’ **Exit**, or right-click the tray icon â†’ **Exit PC Monitor**. Closing just the browser tab leaves the tray app running.

### Admin vs. limited mode

Everything works without admin, except these, which need Windows admin rights:

| Feature | Without admin | As admin |
|---|---|---|
| Clean memory | Quick clean (trims app memory) | Full Mem Reduct-style deep clean |
| Internet usage by app | â€” | âœ“ |
| SSD temperature, life left, power-on hours | â€” | âœ“ |
| Ending apps that run as admin | â€” | âœ“ |

If you started without admin, click **Limited mode** in the header or **Restart as admin** to switch.

## Requirements

- Windows 10 or 11 (64-bit)
- .NET Framework 4.x â€” already included in Windows 10/11
- NVIDIA details need an NVIDIA driver (it provides `nvml.dll`); other GPUs show usage only

## Build from source

No Visual Studio or SDK needed â€” it builds with the C# compiler that ships with Windows.

```powershell
git clone https://github.com/Adnanarodiya/pc-monitor.git
cd pc-monitor
powershell -ExecutionPolicy Bypass -File src\build.ps1 -Package
```

Output goes to `dist\`: `PCMonitor.exe` and `PC-Monitor.zip`. Close a running PC Monitor first, or the exe will be locked.

> The compiler is the .NET Framework one (`csc.exe` v4), which supports **C# 5** only â€” no string interpolation, `?.`, or other newer syntax in `PCMonitor.cs`.

## How it works

```
PCMonitor.exe (tray app, C#)
 â”œâ”€ tiny HTTP server on 127.0.0.1:47821  â”€â”€â–º  your browser shows index.html (embedded in the exe)
 â”œâ”€ /api/stats      processes, CPU, RAM, disk, network, GPU, sensors   (collected only when the page asks)
 â”œâ”€ /api/clean      memory cleaning (NtSetSystemInformation / SetSystemFileCacheSize)
 â”œâ”€ /api/kill       end a process or all processes of an app
 â””â”€ /api/speedtest  speed test against speed.cloudflare.com
```

| Data | Source |
|---|---|
| CPU, per-app CPU, disk I/O | `GetSystemTimes`, `GetProcessTimes`, `GetProcessIoCounters` |
| GPU usage (all GPUs, per app) | Windows "GPU Engine" performance counters â€” the same ones Task Manager uses |
| NVIDIA temperature, power, clocks, VRAM | NVML (`nvml.dll`, installed with the NVIDIA driver) |
| CPU temperature | ACPI thermal zone (laptop sensor near the CPU) |
| Per-app internet usage | ETW real-time session on `Microsoft-Windows-Kernel-Network` |
| SSD health | `MSFT_PhysicalDisk` and `MSFT_StorageReliabilityCounter` |
| Battery health | `BatteryStaticData`, `BatteryFullChargedCapacity`, `BatteryStatus` (WMI) |

## Privacy & security

- The server listens on **127.0.0.1 only** â€” nothing on your network can reach it.
- Every request needs a random **secret token** created on first run (stored in `%LOCALAPPDATA%\PCMonitor\token.txt`). The server also rejects requests whose `Host` or `Origin` isn't its own, so websites you visit can't control it.
- **No telemetry, no accounts, no data leaves your PC.** The only outside connection is the speed test, which talks to `speed.cloudflare.com` and only when you click it (each test uses about 150 MB of data).
- Core Windows processes (`csrss`, `lsass`, `svchost`, `dwm`, Defender, â€¦) are protected and can't be ended from the dashboard.
- When run as admin, the browser is still opened as a normal user.

## FAQ

**My antivirus flags it.** The exe is unsigned and can end other programs, which some antivirus tools treat as suspicious. The full source is here â€” build it yourself if you prefer.

**The CPU temperature looks different from other tools.** Windows exposes the laptop's ACPI thermal zone, which is close to the CPU but not the exact per-core sensor. Exact core temperatures need a kernel driver, which this app deliberately avoids.

**Does cleaning memory make my PC faster?** It helps when RAM is nearly full and Windows starts swapping to disk. If you have plenty of free RAM, it makes little difference â€” Windows reuses cached memory anyway.

**How do I uninstall it?** Exit the app, delete its folder, and optionally delete `%LOCALAPPDATA%\PCMonitor`.

## Project structure

```
src/
  PCMonitor.cs     the app: tray icon, local server, stats, cleaner, network trace, speed test, sensors
  index.html       the dashboard (HTML/CSS/JS, embedded into the exe at build time)
  make-icon.ps1    draws the app icon at every Windows size
  build.ps1        builds dist\PCMonitor.exe (and the zip with -Package)
  READ ME.txt      plain-text instructions shipped inside the zip
docs/              images used in this README
```

## Contributing

Issues and pull requests are welcome. Please keep it dependency-free and C# 5 compatible so it keeps building with the compiler built into Windows.

## License

[MIT](LICENSE)
