# <img src="assets/icon.png" alt="DeskStats" width="32" height="32" align="absmiddle" /> DeskStats

A lightweight, native Windows 11 desktop and taskbar telemetry overlay written in **C# (.NET 8)** using borderless Win32 layered windows (`UpdateLayeredWindow`) and GDI+ rendering—designed for minimal CPU/RAM overhead with zero third-party widget dependencies.

## Features

- **Borderless & `Win+D` Proof Desktop Overlay:** Pinned to the desktop wallpaper layer (`HWND_BOTTOM`), excluded from `Alt+Tab` and the taskbar, and intercepts `WM_WINDOWPOSCHANGING`, `SC_MINIMIZE`, and `WM_SHOWWINDOW` so `Win+D` never hides it.
- **Compact Taskbar Overlay:** Optional 2×2 topmost overlay docked on the Windows taskbar displaying **CPU %**, **Memory %**, **Download (`↓`)**, and **Upload (`↑`)** speeds. Automatically docks left of the system tray, hides when a fullscreen window is active on the target monitor, and can be toggled or positioned left/right from the tray menu.
- **Per-Monitor DPI Aware (`PerMonitorV2`):** Crisp `Segoe UI` and `Consolas` typography, `3px` rounded threshold progress bars (accent → amber ≥ 80% → coral ≥ 92%), and `1.2px` rolling 60-sample sparklines across mixed-DPI multi-monitor setups.
- **Click-Through & Drag Mode:** Both overlays are click-through (`WS_EX_TRANSPARENT`) by default. Press **`Ctrl+Alt+D`** (or toggle **Unlock / Adjust Position** in the System Tray menu) to show a translucent grab surface and dashed border, drag either overlay into place, and lock again.
- **Zero-Config Native Metrics:**
  - **CPU:** Total utilization via Win32 `GetSystemTimes` + 60-sample rolling history.
  - **Memory:** Physical RAM used/total GB and `%` via Win32 `GlobalMemoryStatusEx`.
  - **NVIDIA GPU (`nvml.dll`):** Native NVML fallback for Core Load `%`, Temperature `°C`, VRAM used/total GB & `%`, and Power `W` (gracefully skipped on non-NVIDIA systems).
  - **Storage:** Dynamic fixed-drive discovery (`DriveInfo`) with capacity bars and live Read/Write throughput (`PerformanceCounter` `LogicalDisk`).
  - **Network:** Active adapter throughput (`↓ Down` / `↑ Up`) via `GetIPv4Statistics()` deltas + dual-line 60-sample graph.
- **HWiNFO64 Registry Gadget Integration:** Dynamically reads `HKCU\Software\HWiNFO64\VSB` (supporting both `Unit{N}` keys and inline units inside `Value{N}`) for CPU Package Temp, GPU sensor overrides, additional thermals, and active cooling fans (`RPM > 0`).

## System Tray & Controls

Right-click the DeskStats tray icon for:

- **Monitor ▸** — Switch active display (auto-falls back to Primary if disconnected).
- **Taskbar Overlay** — Show or hide the compact taskbar telemetry widget.
- **Taskbar Position ▸** — Nudge left/right (`20px` or `100px`), `Snap to Left Edge`, or reset to `Auto (Left of System Tray)`.
- **Unlock / Adjust Position (`Ctrl+Alt+D`)** — Toggle click-through lock and drag positioning for both overlays.
- **Refresh Rate ▸** — `1s`, `2s`, or `5s` polling interval.
- **Start with Windows** — Toggles `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\DeskStats`.
- **Open `config.json`** / **Reload Config** — Edit and apply configuration live without restarting.
- **Exit**

## HWiNFO64 Setup (Optional for CPU Temps, Extra Thermals & Fans)

DeskStats works out-of-the-box for CPU, RAM, NVIDIA GPU, Storage, and Network. To add CPU Package Temp, motherboard/NVMe thermals, fan RPMs, or non-NVIDIA GPU sensors:

1. Open **HWiNFO64** in **Sensors-only** mode.
2. Open **Settings** (gear icon) → **HWiNFO64 Gadget** tab.
3. Check **Enable** (this populates `HKCU\Software\HWiNFO64\VSB`).
4. Select the sensors you want DeskStats to display and check **Show in Gadget** / **Report value in Gadget**.
5. Click **OK**. DeskStats picks them up automatically on the next poll.

> **Tip:** To hide specific HWiNFO sensors without removing them from the HWiNFO Gadget, add substring or wildcard (`*`, `?`) patterns to `SensorExcludePatterns` in `config.json`.

## Build & Run

Requires the **.NET 8+ SDK** (`win-x64`) on Windows 10/11 to build, and the **.NET 8 Desktop Runtime** on the target machine to run:

```powershell
dotnet publish DeskStats.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\publish
```

Run the compiled single-file executable:

```powershell
.\publish\DeskStats.exe
```

## Configuration (`config.json`)

`config.json` is automatically created next to `DeskStats.exe` on first run and can be opened or reloaded from the System Tray menu:

```json
{
  "MonitorDeviceName": null,
  "ColumnWidth": 270,
  "MarginRight": 24,
  "MarginTop": 24,
  "PollingIntervalMs": 2000,
  "AccentColorHex": "#64B5F6",
  "Opacity": 0.95,
  "SensorExcludePatterns": [],
  "TaskbarOverlayEnabled": true,
  "TaskbarOffsetRight": null
}
```

| Setting | Default | Description |
| --- | --- | --- |
| `MonitorDeviceName` | `null` | Target display `DeviceName` (`null` = Primary monitor). |
| `ColumnWidth` | `270` | Desktop overlay width in logical pixels (`180`–`600`). |
| `MarginRight` | `24` | Distance from monitor right work-area edge in logical pixels. |
| `MarginTop` | `24` | Distance from monitor top work-area edge in logical pixels. |
| `PollingIntervalMs` | `2000` | Background sensor polling interval in ms (`500`–`60000`). |
| `AccentColorHex` | `"#64B5F6"` | Accent hex color used for bars, sparklines, and tray icon. |
| `Opacity` | `0.95` | Master layered-window opacity (`0.2`–`1.0`). |
| `SensorExcludePatterns` | `[]` | Substring or wildcard patterns to hide matching HWiNFO sensors. |
| `TaskbarOverlayEnabled` | `true` | Enables/disables the compact taskbar widget. |
| `TaskbarOffsetRight` | `null` | Logical px offset from taskbar right edge (`null` = auto left of system tray). |

## Project Structure

- **[DeskStats.csproj](DeskStats.csproj)**, **[app.manifest](app.manifest)** & **[DeskStats.ico](DeskStats.ico)** — `net8.0-windows` WinForms configuration, `PerMonitorV2` DPI manifest, and embedded application icon.
- **[Program.cs](Program.cs)** — Single-instance entry point, `NotifyIcon`, dark-themed context menu, and startup registry toggle.
- **[OverlayWindow.cs](OverlayWindow.cs)** — `HWND_BOTTOM` desktop layered window, `Win+D` protection, `Ctrl+Alt+D` hotkey, and drag handler.
- **[TaskbarOverlayWindow.cs](TaskbarOverlayWindow.cs)** — Topmost taskbar layered window, `Shell_TrayWnd` / `TrayNotifyWnd` docking, fullscreen auto-hide, and horizontal drag/nudge support.
- **[Renderer.cs](Renderer.cs)** — High-DPI GDI+ (`Format32bppPArgb`) rendering for both the desktop column and compact taskbar widget.
- **[HardwareMonitor.cs](HardwareMonitor.cs)** — Background telemetry polling (`GetSystemTimes`, `GlobalMemoryStatusEx`, `DriveInfo`/`LogicalDisk`, `GetIPv4Statistics`) and history buffers.
- **[HwinfoRegistryReader.cs](HwinfoRegistryReader.cs)** — Dynamic parser/categorizer for `HKCU\Software\HWiNFO64\VSB`.
- **[NvmlGpuReader.cs](NvmlGpuReader.cs)** — Native `nvml.dll` loader for zero-config NVIDIA GPU telemetry.
- **[AppConfig.cs](AppConfig.cs)** — JSON configuration loader, normalizer, and persistence next to the executable.
