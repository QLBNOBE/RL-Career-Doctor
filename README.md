<div align="center">

# RL Career Doctor (Public Beta)

**Diagnostics & repair assistant for RL Career Hub**
*Epic Games Launcher v2 (`eglv2`) • Steam • BakkesMod • RCON • RLBot v5*

[![Version](https://img.shields.io/badge/version-2.0.0--beta-111215?style=flat-square)](https://github.com/QLBNOBE/RL-Career-Doctor/releases)
[![Runtime](https://img.shields.io/badge/requires-.NET_8_Desktop_Runtime_(x64)-512BD4?style=flat-square)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![Languages](https://img.shields.io/badge/languages-EN%20%7C%20FR%20%7C%20AR-34D399?style=flat-square)](#languages)
[![License: MIT](https://img.shields.io/badge/license-MIT-9CA3AF?style=flat-square)](LICENSE)

[Download Latest Beta](https://github.com/QLBNOBE/RL-Career-Doctor/releases/latest) • [Report an Issue](https://github.com/QLBNOBE/RL-Career-Doctor/issues)

</div>

> **Status: Public Beta (`v2.0.0-beta`)** — Tested on Windows 10/11 (x64) with Epic Games Launcher v2 (`eglv2`) and isolated automated tests. Always keep your own backups of important career saves and report any edge cases on GitHub Issues.

---

## Requirements

- **OS:** Windows 10 or Windows 11 (64-bit).
- **Download Options:**
  - **`RLCareerDoctor_Standalone.exe` (Recommended for most players):** Self-contained single `.exe` — **no `.NET` installation required** (~65 MB).
  - **`RLCareerDoctor.exe` (Lightweight):** ~370 KB single `.exe` — requires **[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)** installed on Windows.
- **Administrator Privileges (UAC):** Not required for scanning. Only requested via Windows UAC if updating `BakkesMod.exe` inside a protected folder such as `C:\Program Files\BakkesMod`.

---

## What It Checks & Repairs

| # | Check | What It Detects | Automated Repair |
|---|---|---|---|
| 1 | **Rocket League & Launcher** | Reads Epic `eglv2\installations.jsonl`, `LauncherInstalled.dat`, legacy Epic manifests, and Steam libraries (including custom `libraryfolders.vdf` / `appmanifest_252950.acf`) | Displays resolved path & Build ID |
| 2 | **BakkesMod & `eglv2` Support** | Inspects `BakkesMod.exe` for `eglv2` support, checks latest GitHub release metadata & duplicate AppData copies | Downloads from GitHub HTTPS, verifies size & SHA-256 digest, stages & extracts with Zip Slip protection, backs up replaced files & updates without overwriting existing `cfg/*` |
| 3 | **RL Career Plugin & RCON** | Checks `rlcareermode.dll` (resolved from default or custom RL Career Hub install path), `plugins.cfg` autoload, and `rcon_enabled "1"` in `config.cfg` | Backs up previous DLL & configs, copies DLL, registers plugin & enables RCON |
| 4 | **Process & Port `23234` Conflicts** | Finds legacy `RLBotGUI`, orphaned `RLBotServer.exe` (when RL is closed), or outdated `BakkesMod.exe` | Re-verifies process name, start time, path & live RL status before stopping |
| 5 | **BakkesMod Injection Tuning** | Checks `InjectionTimeout` & `EnableSafeMode` in `HKCU\Software\BakkesMod` | Saves registry snapshot to disk & applies recommended values |
| 6 | **Visual C++ x64 Runtime** | Checks HKLM Uninstall registry keys for Visual C++ 2015–2022/v14 x64 | Opens official Microsoft download link |
| 7 | **RAM & Plugin Compatibility** | Flags Bots V3 (`switching`) on `<= 16 GB` RAM and potentially conflicting plugins (`autoleave`, `multibot`) | Backs up `plugins.cfg` & comments out flagged entries |
| 8 | **RL Career Hub & Bots Integrity** | Checks Hub installation (default, Uninstall registry, running process, or `RL_CAREER_HUB_DIR`), `RLBotServer.exe`, Nexto, Ripple, saves & worlds | Diagnostic summary |

---

## Safety Model & Known Limitations

### What We Do to Keep Repairs Safe
- **Read-Only Scanning:** Clicking **Scan** reads files, registry keys, and running processes without modifying them.
- **Transactional Backups & Rollback:** Before modifying DLLs, executables, `cfg` files, or registry keys, the tool saves copies to `Documents\RLCareerDoctor_Backups\repair_sessions\` and attempts automatic rollback if a step fails mid-repair.
- **Archive & Download Verification:** ZIP extraction validates every entry before writing to block path traversal (`Zip Slip`) and enforces size/entry limits. Downloads from GitHub Releases verify HTTPS host, byte size, file headers (`MZ`/`PK`), and `SHA-256` digests returned by the GitHub Releases API.
- **No Shell Command Interpolation:** UAC elevation for `BakkesMod.exe` uses a dedicated headless mode inside `RLCareerDoctor.exe` (`--elevated-install-bm`) reading a JSON manifest — no PowerShell or `cmd.exe` command strings are constructed.
- **Best-Effort Log & Report Redaction:** Reports and logs strip common Windows user paths, OS usernames, Epic CLI tokens (`-AUTH_PASSWORD`, `-AUTH_LOGIN`, `-epicuserid`, `-epicusername`), `rcon_password`, and common `token`/`password`/`Bearer` patterns. *Always review pasted reports before sharing publicly.*

### Known Limitations (Public Beta)
- **Unsigned Executables:** Neither upstream `BakkesMod.exe` nor `RLCareerDoctor.exe` currently carries a paid Authenticode code-signing certificate; Windows SmartScreen or antivirus tools may prompt on first run, and download integrity relies on HTTPS + GitHub Release API `SHA-256` digests rather than Authenticode verification.
- **Close Rocket League First:** Repairs that replace `rlcareermode.dll` or `BakkesMod.exe` refuse to run while `RocketLeague.exe` is open to avoid file locks and half-updated states.
- **Non-Standard / Portable Setups:** Custom Steam libraries (`libraryfolders.vdf`) and Registry-registered custom RL Career Hub paths are supported, but completely portable/unregistered Hub folders require setting the `RL_CAREER_HUB_DIR` environment variable.
- **Legacy Python Archive:** The original v1.0 Python Tkinter prototype is preserved in [`legacy-python/`](legacy-python/) for reference only and is not maintained alongside v2.0.

---

## Languages

Switch instantly from the top bar:
- **English (`EN`)** — Default
- **Français (`FR`)**
- **العربية (`AR`)** — Right-to-Left (RTL)

---

## Build from Source

Requires [.NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) on Windows:

```bat
git clone https://github.com/QLBNOBE/RL-Career-Doctor.git
cd RL-Career-Doctor
dotnet run --project RLCareerDoctor\RLCareerDoctor.csproj
```

Run automated unit & security tests (isolated temporary directories only):
```bat
dotnet run --project RLCareerDoctor.Tests\RLCareerDoctor.Tests.csproj
```

Publish single-file `.exe` (`dist_v2\RLCareerDoctor.exe`):
```bat
build_csharp.bat
```

---

## Contact

- **GitHub:** [@QLBNOBE](https://github.com/QLBNOBE)
- **Discord:** `qblnober`
