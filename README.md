# GPUMonitorLite

**English** | [简体中文](README.zh-CN.md)

A lightweight, native Windows 11 desktop monitor for checking GPU engines, VRAM, shared memory, and NVIDIA hardware stats in one place.

If you have ever kept Task Manager open alongside `nvidia-smi` just to figure out which GPU is busy, whether an app is spilling into shared memory, and how hot the card is running—this tool puts all of that into a single WinUI 3 window. It is read-only, keeps everything in RAM, and does not ship background services, overlays, or telemetry.

> **Project status:** The hardware collector, automated tests, Performance page, Processes page, and Settings page are all working. Packaging/installer work and 24-hour soak testing are still ahead. See [docs/M1-validation.md](docs/M1-validation.md) for the initial hardware validation notes.

---

## 1. Before You Start

You need:

- **Windows 11 (x64)**
- **.NET 10 SDK** (the runtime alone is not enough to build)
- **Windows 10/11 SDK** (needed by WinUI 3 / Windows App SDK)
- **NVIDIA driver** (optional—only needed for temperature, power, clocks, and process SM readings; Intel/AMD GPUs still work through standard Windows counters)

If you want to double-check your machine first:

```powershell
dotnet --list-sdks
Get-Counter -ListSet 'GPU Engine'
nvidia-smi
```

You do **not** need the CUDA Toolkit to build or run the app.

---

## 2. Building and Launching

Clone the repo, build the solution, and launch the desktop executable:

```powershell
dotnet build GPUMon.slnx -c Release
.\src\GPUMon.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\GPUMonitorLite.exe
```

Want to jump straight to the Processes tab on startup? Pass `--processes`:

```powershell
.\src\GPUMon.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\GPUMonitorLite.exe --processes
```

---

## 3. Using the App

GPUMonitorLite has three pages in the left navigation rail: **Performance**, **Processes**, and **Settings**. All three read from the exact same sampling tick, so switching tabs never starts extra queries.

### Performance Page

Designed to feel familiar if you use Windows 11 Task Manager:

- **Multi-GPU switching:** On wide windows, every hardware GPU appears in the left sidebar with a live 60-second sparkline, utilization, and dedicated VRAM. On narrow windows, the sidebar collapses into a compact dropdown at the top. Switching cards only changes what you are looking at—unselected GPUs keep recording their own 60-second history in the background.
- **2 × 2 Engine Charts:** Each chart has a live dropdown populated from the engines Windows actually exposes on that card. By default the four slots prefer **Compute**, **3D**, **Copy**, and **Video Decode**, filling any missing slots with other real engines (like Video Encode). The app never fakes a "CUDA" label when the driver does not expose one.
- **Memory Charts:** Dedicated GPU memory and Shared GPU memory sit directly below the engine charts, scaled to the card's reported capacity over the last 60 seconds.
- **Hardware & Driver Details:** Expand the bottom panel to inspect LUID/node info, Windows compute utilization, and (when an NVIDIA card is uniquely verified via LUID + UUID) driver version, temperature (°C), power draw (W), core/memory clocks (MHz), NVML busy rates, and driver-reserved VRAM. Non-NVIDIA cards or cards that fail verification simply hide the NVIDIA block and tell you why—data is never borrowed from another GPU.
- **Pause & Update Speed:** Pick **High (0.5 s)**, **Normal (1 s)**, or **Low (4 s)** from the toolbar. Pausing stops sampling completely; resuming leaves a visible gap in the graph rather than drawing a misleading straight line across the pause.

### Processes Page

Use this page when you want to know *who* is using the GPU:

- **Filter and search:** Filter by **All GPUs** or a single adapter, and search by process name or PID.
- **Sort:** Click any column header (or use the sort dropdown) to sort by GPU utilization, Compute, SM, Dedicated VRAM, Shared memory, PID, or Name. Real zeros (`0.0%`, `0 MiB`) always stay ahead of missing readings (`N/A`).
- **Expand a row:** Click the arrow on the left—or just double-click a row—to see every Windows engine that process touched on that card, along with its start time, identity verification status, and explanations for any `N/A` cells.
- **Multi-GPU & memory-only processes:** If one process uses two GPUs, you will see one row per GPU so nothing gets merged or hidden. Processes that only hold VRAM without active engine work still show up.

### Settings Page

- Switch between **System**, **Light**, and **Dark** themes (the title bar and Win2D graphs follow immediately).
- Toggle **Always on top** when keeping an eye on a game, render, or training run.
- Adjust update speed, pause/resume sampling, trigger a manual adapter re-enumeration, or check live PDH/NVML diagnostic notices.

### Keyboard Shortcuts

| Shortcut | Action |
| --- | --- |
| `Alt + 1` / `Alt + 2` / `Alt + 3` | Switch between Performance, Processes, and Settings |
| `Ctrl + P` | Pause or resume sampling |
| `Ctrl + Tab` / `Ctrl + Shift + Tab` | Next / previous GPU |
| `Ctrl + F` | Focus the process search box |
| `F5` | Re-enumerate display adapters |
| Double-click a process row | Expand or collapse per-engine details |

---

## 4. A Few Notes on Reading the Numbers

Windows GPU metrics have a few quirks worth knowing up front so the numbers make sense:

- **`N/A` vs `0`:** `0` means the counter reported an actual zero. `N/A` means the reading is unsupported, access-denied, or missing for that sample. The app never turns missing data into `0`.
- **Why the Compute column may show `N/A` on NVIDIA cards:** On some modern NVIDIA drivers, CUDA kernels are scheduled under the Windows **3D** engine and no separate `Compute` or `CUDA` engine is exposed to PDH (we verified this on an RTX 4070 Ti SUPER in [docs/M1-validation.md](docs/M1-validation.md)). Rather than guessing or copying 3D into Compute, GPUMonitorLite leaves the Windows Compute column as `N/A` and puts NVIDIA's own per-process **SM** activity in its own column. Note that SM covers both graphics and compute work.
- **Why process memory doesn't sum to total GPU memory:** Shared GPU buffers can be mapped by multiple processes at once. Card-level totals are read directly from Windows' adapter memory counters, never by adding up the process table.
- **Restricted processes:** Some system or elevated processes block ordinary users from reading their name or start time. Their PID and GPU counters are still shown, with the name marked `N/A`.

---

## 5. Tests, CLI Probe & Overhead Measurement

If you are hacking on the code or want a quick terminal check without opening the UI:

```powershell
# Run the offline core test suite (26 tests covering multi-GPU, PID reuse, gaps, and sorting)
dotnet run --project tests/GPUMon.Core.Tests -c Release --no-build

# Run the offline adapter/counter mapping checks (10 checks)
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --check-mapping

# Live terminal monitor (M: sort, Left/Right: page, Tab: switch GPU, Q/Esc: quit)
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --live

# Quick NVML JSON check (2 samples, 1 second apart)
dotnet run --project tools/GPUMon.Probe -c Release --no-build

# Combined Windows PDH + NVML JSON trace (5 samples; optionally append a PID)
dotnet run --project tools/GPUMon.Probe -c Release --no-build -- --windows 5
```

To measure how much CPU, GPU, and RAM the Release desktop app itself uses while running (PowerShell 7):

```powershell
.\scripts\measure-app.ps1 -WarmupSeconds 60 -Samples 300
```

There is also an optional end-to-end CUDA load script (`./scripts/verify-m1.ps1`, requires an `sm_75+` NVIDIA GPU) that allocates 256 MiB VRAM + 64 MiB pinned memory, runs a brief arithmetic kernel, and writes traces to the gitignored `artifacts/` folder. Normal runs never launch any test workload.

---

## 6. Project Layout

- `src/GPUMon.Hardware` — Pure P/Invoke wrappers for DXGI, D3DKMT, Windows PDH, NVML, and process metadata.
- `src/GPUMon.Core` — Immutable snapshots, multi-GPU & PID-reuse trackers, 60-second monotonic history windows, non-reentrant sampler service, and formatting/query helpers.
- `src/GPUMon.App` — WinUI 3 + Win2D desktop UI (Performance, Processes, Settings) backed by a single shared `MonitorSession`.
- `tests/GPUMon.Core.Tests` — Deterministic replay tests using a fake clock and synthetic multi-GPU frames.
- `tools/GPUMon.Probe` — Read-only CLI probe, terminal dashboard, mapping verifier, and M1 workload helper.
- `scripts/` — PowerShell scripts for M1 verification and app overhead measurement.

---

## 7. Privacy & Safety

- **Read-only:** Only queries standard Windows and NVIDIA telemetry APIs. It never touches clocks, voltages, fan curves, or power limits.
- **Local and in-memory:** No files written to disk, no network ports opened, no telemetry sent anywhere.

---

## 8. Reporting Issues

When opening an issue, please include your Windows build, GPU model(s), driver version, sampling interval, and steps to reproduce. Scrub usernames, local file paths, or device identifiers from any logs before posting.
