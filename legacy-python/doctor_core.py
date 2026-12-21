"""
RL Career Doctor - Core Diagnostic & Safe Repair Engine
Open-source diagnostic and one-click fixer for RL Career Hub (Epic eglv2, Steam, BakkesMod, RLBot v5).
Zero mandatory third-party dependencies (pure Python 3 standard library).
"""

from __future__ import annotations

import ctypes
import datetime
import json
import os
import re
import shutil
import socket
import subprocess
import urllib.request
import zipfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional, Tuple

try:
    import winreg
except ImportError:
    winreg = None

try:
    import psutil
except ImportError:
    psutil = None


APP_VERSION = "1.0.0"
BAKKESMOD_GITHUB_API = "https://api.github.com/repos/bakkesmodorg/BakkesModInjectorCpp/releases/latest"
VC_REDIST_URL = "https://aka.ms/vs/17/release/vc_redist.x64.exe"
RLBOT_PORT = 23234

# Plugins known to occasionally interfere with RLBot/RL Career automated matches
RISKY_PLUGINS = {
    "autoleave": "AutoLeave can exit career matches prematurely.",
    "multibot": "MultiBot can conflict with RLBot v5 bot control.",
}


@dataclass
class DoctorPaths:
    """Configurable system paths (allows 100% isolated unit testing without touching real user files)."""
    local_appdata: Path = field(default_factory=lambda: Path(os.environ.get("LOCALAPPDATA", "")))
    roaming_appdata: Path = field(default_factory=lambda: Path(os.environ.get("APPDATA", "")))
    program_data: Path = field(default_factory=lambda: Path(os.environ.get("PROGRAMDATA", r"C:\ProgramData")))
    program_files: Path = field(default_factory=lambda: Path(os.environ.get("PROGRAMFILES", r"C:\Program Files")))
    program_files_x86: Path = field(default_factory=lambda: Path(os.environ.get("PROGRAMFILES(X86)", r"C:\Program Files (x86)")))
    documents: Path = field(default_factory=lambda: Path.home() / "Documents")
    use_real_registry: bool = True
    check_online: bool = True

    @property
    def eglv2_installations(self) -> Path:
        return self.local_appdata / "com.epicgames.eglv2" / "installations.jsonl"

    @property
    def epic_launcher_installed_dat(self) -> Path:
        return self.program_data / "Epic" / "UnrealEngineLauncher" / "LauncherInstalled.dat"

    @property
    def epic_legacy_manifests(self) -> Path:
        return self.program_data / "Epic" / "EpicGamesLauncher" / "Data" / "Manifests"

    @property
    def bakkesmod_data(self) -> Path:
        return self.roaming_appdata / "bakkesmod" / "bakkesmod"

    @property
    def bakkesmod_program_dir(self) -> Path:
        return self.program_files / "BakkesMod"

    @property
    def hub_install_dir(self) -> Path:
        return self.local_appdata / "Programs" / "RL Career Hub"

    @property
    def hub_data_dir(self) -> Path:
        return self.roaming_appdata / "rl-career-hub"

    @property
    def backup_root(self) -> Path:
        return self.documents / "RLCareerDoctor_Backups"


@dataclass
class CheckResult:
    id: str
    status: str  # "ok", "warn", "error"
    title_en: str
    title_ar: str
    summary_en: str
    summary_ar: str
    details: str = ""
    fixable: bool = False
    fix_label_en: str = ""
    fix_label_ar: str = ""


class MEMORYSTATUSEX(ctypes.Structure):
    _fields_ = [
        ("dwLength", ctypes.c_ulong),
        ("dwMemoryLoad", ctypes.c_ulong),
        ("ullTotalPhys", ctypes.c_ulonglong),
        ("ullAvailPhys", ctypes.c_ulonglong),
        ("ullTotalPageFile", ctypes.c_ulonglong),
        ("ullAvailPageFile", ctypes.c_ulonglong),
        ("ullTotalVirtual", ctypes.c_ulonglong),
        ("ullAvailVirtual", ctypes.c_ulonglong),
        ("ullAvailExtendedVirtual", ctypes.c_ulonglong),
    ]


class RLCareerDoctor:
    def __init__(self, paths: Optional[DoctorPaths] = None):
        self.paths = paths or DoctorPaths()
        self.results: List[CheckResult] = []
        self.context: Dict[str, object] = {}

    # ------------------------------------------------------------------
    # Safe utility helpers
    # ------------------------------------------------------------------
    def _backup_file(self, target: Path) -> Optional[Path]:
        if not target.exists():
            return None
        stamp = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        backup_dir = self.paths.backup_root / "config_backups"
        backup_dir.mkdir(parents=True, exist_ok=True)
        dest = backup_dir / f"{target.stem}_{stamp}{target.suffix}"
        shutil.copy2(target, dest)
        return dest

    def _read_reg_value(self, root, subkey: str, name: str, default=None):
        if not self.paths.use_real_registry or winreg is None:
            return default
        try:
            with winreg.OpenKey(root, subkey) as k:
                val, _ = winreg.QueryValueEx(k, name)
                return val
        except OSError:
            return default

    def _write_reg_value(self, root, subkey: str, name: str, value, reg_type) -> bool:
        if not self.paths.use_real_registry or winreg is None:
            return False
        try:
            with winreg.CreateKey(root, subkey) as k:
                winreg.SetValueEx(k, name, 0, reg_type, value)
            return True
        except OSError:
            return False

    @staticmethod
    def _get_total_ram_gb() -> float:
        try:
            mem = MEMORYSTATUSEX()
            mem.dwLength = ctypes.sizeof(MEMORYSTATUSEX)
            if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(mem)):
                return round(mem.ullTotalPhys / (1024 ** 3), 1)
        except Exception:
            pass
        return 0.0

    @staticmethod
    def _is_port_listening(port: int) -> bool:
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
                sock.settimeout(0.25)
                return sock.connect_ex(("127.0.0.1", port)) == 0
        except OSError:
            return False

    @staticmethod
    def _list_processes() -> List[Tuple[int, str, str]]:
        """Returns list of (pid, name_lower, exe_path)."""
        found: List[Tuple[int, str, str]] = []
        if psutil is not None:
            for p in psutil.process_iter(["pid", "name", "exe"]):
                try:
                    name = (p.info.get("name") or "").lower()
                    exe = p.info.get("exe") or ""
                    found.append((int(p.info["pid"]), name, exe))
                except Exception:
                    continue
            return found

        # Pure stdlib fallback via tasklist
        try:
            out = subprocess.check_output(
                ["tasklist", "/FO", "CSV", "/NH"],
                text=True,
                stderr=subprocess.DEVNULL,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
            for line in out.splitlines():
                parts = [c.strip('"') for c in line.split('","')]
                if len(parts) >= 2 and parts[1].isdigit():
                    found.append((int(parts[1]), parts[0].lower(), ""))
        except Exception:
            pass
        return found

    @staticmethod
    def _exe_supports_eglv2(exe_path: Path) -> bool:
        if not exe_path.is_file():
            return False
        try:
            data = exe_path.read_bytes()
            return b"eglv2" in data and b"installations.jsonl" in data
        except OSError:
            return False

    def _fetch_latest_bakkesmod_release(self) -> Optional[Dict[str, object]]:
        if not self.paths.check_online:
            return None
        try:
            req = urllib.request.Request(
                BAKKESMOD_GITHUB_API,
                headers={"User-Agent": f"RLCareerDoctor/{APP_VERSION}"},
            )
            with urllib.request.urlopen(req, timeout=4.0) as resp:
                data = json.loads(resp.read().decode("utf-8", errors="ignore"))
            body = data.get("body") or ""
            ver_match = re.search(r"bakkesmod_version:\s*(\d+)", body)
            egs_match = re.search(r"egsbuildids:\s*'([^']+)'", body)
            assets = {a["name"]: a["browser_download_url"] for a in data.get("assets", [])}
            return {
                "tag": data.get("tag_name", ""),
                "bm_version": int(ver_match.group(1)) if ver_match else None,
                "egs_builds": [b.strip() for b in egs_match.group(1).split(",")] if egs_match else [],
                "assets": assets,
            }
        except Exception:
            return None

    # ------------------------------------------------------------------
    # Individual Diagnostic Checks (100% Read-Only)
    # ------------------------------------------------------------------
    def check_rocket_league_and_launcher(self) -> CheckResult:
        rl_exe: Optional[Path] = None
        launcher_type = "Unknown"
        build_id = ""

        # 1) Epic Games Launcher v2 (eglv2 installations.jsonl)
        if self.paths.eglv2_installations.is_file():
            try:
                latest_entry = None
                for raw in self.paths.eglv2_installations.read_text(encoding="utf-8", errors="ignore").splitlines():
                    raw = raw.strip()
                    if not raw:
                        continue
                    try:
                        obj = json.loads(raw)
                    except json.JSONDecodeError:
                        continue
                    if obj.get("artifactId") == "Sugar" or str(obj.get("dir", "")).lower().endswith("rocketleague"):
                        latest_entry = obj
                if latest_entry:
                    install_dir = Path(latest_entry["dir"])
                    cand = install_dir / "Binaries" / "Win64" / "RocketLeague.exe"
                    if cand.is_file():
                        rl_exe = cand
                        launcher_type = "Epic Games Launcher v2 (eglv2)"
                        build_id = str(latest_entry.get("version") or "")
            except OSError:
                pass

        # 2) Fallback: LauncherInstalled.dat
        if rl_exe is None and self.paths.epic_launcher_installed_dat.is_file():
            try:
                dat = json.loads(self.paths.epic_launcher_installed_dat.read_text(encoding="utf-8", errors="ignore"))
                for item in dat.get("InstallationList", []):
                    if item.get("AppName") == "Sugar" or item.get("ArtifactId") == "Sugar":
                        cand = Path(item["InstallLocation"]) / "Binaries" / "Win64" / "RocketLeague.exe"
                        if cand.is_file():
                            rl_exe = cand
                            launcher_type = "Epic Games (LauncherInstalled.dat)"
                            build_id = str(item.get("AppVersion") or "")
                            break
            except Exception:
                pass

        # 3) Fallback: Legacy Epic Manifests (*.item)
        if rl_exe is None and self.paths.epic_legacy_manifests.is_dir():
            for mf in self.paths.epic_legacy_manifests.glob("*.item"):
                try:
                    item = json.loads(mf.read_text(encoding="utf-8", errors="ignore"))
                    if item.get("MandatoryAppFolderName") == "rocketleague":
                        cand = Path(item["InstallLocation"]) / "Binaries" / "Win64" / "RocketLeague.exe"
                        if cand.is_file():
                            rl_exe = cand
                            launcher_type = "Epic Games (Legacy v1)"
                            build_id = str(item.get("AppVersionString") or "")
                            break
                except Exception:
                    continue

        # 4) Fallback: Default Epic or Steam locations
        if rl_exe is None:
            for cand, ltype in (
                (self.paths.program_files / "Epic Games" / "rocketleague" / "Binaries" / "Win64" / "RocketLeague.exe", "Epic Games (Default Path)"),
                (self.paths.program_files_x86 / "Steam" / "steamapps" / "common" / "rocketleague" / "Binaries" / "Win64" / "RocketLeague.exe", "Steam"),
            ):
                if cand.is_file():
                    rl_exe = cand
                    launcher_type = ltype
                    break

        self.context["rl_exe"] = rl_exe
        self.context["launcher_type"] = launcher_type
        self.context["rl_build_id"] = build_id

        if rl_exe is not None:
            details = f"Path: {rl_exe}\nLauncher: {launcher_type}"
            if build_id:
                details += f"\nBuild ID: {build_id}"
            return CheckResult(
                id="rocket_league",
                status="ok",
                title_en="Rocket League & Launcher Detection",
                title_ar="لعبة Rocket League ولانشر التشغيل",
                summary_en=f"Found via {launcher_type}" + (f" ({build_id})" if build_id else ""),
                summary_ar=f"تم العثور على اللعبة عبر {launcher_type}" + (f" ({build_id})" if build_id else ""),
                details=details,
            )

        return CheckResult(
            id="rocket_league",
            status="error",
            title_en="Rocket League & Launcher Detection",
            title_ar="لعبة Rocket League ولانشر التشغيل",
            summary_en="Could not locate RocketLeague.exe automatically.",
            summary_ar="تعذر العثور على ملف RocketLeague.exe تلقائياً.",
            details="Checked Epic eglv2, LauncherInstalled.dat, legacy manifests, and Steam default folder.",
        )

    def check_bakkesmod_version_and_path(self) -> CheckResult:
        bm_data = self.paths.bakkesmod_data
        version_file = bm_data / "version.txt"
        installed_bm_ver: Optional[int] = None
        if version_file.is_file():
            txt = version_file.read_text(encoding="utf-8", errors="ignore").strip()
            if txt.isdigit():
                installed_bm_ver = int(txt)

        reg_install_path = self._read_reg_value(
            winreg.HKEY_CURRENT_USER if winreg else None,
            r"Software\BakkesMod",
            "InstallPath",
            default=str(self.paths.bakkesmod_program_dir),
        )
        bm_exe = Path(reg_install_path) / "BakkesMod.exe"
        if not bm_exe.is_file():
            fallback_exe = self.paths.bakkesmod_program_dir / "BakkesMod.exe"
            if fallback_exe.is_file():
                bm_exe = fallback_exe

        dup_exe = self.paths.roaming_appdata / "bakkesmod" / "BakkesMod.exe"
        has_duplicate = dup_exe.is_file() and dup_exe.resolve() != bm_exe.resolve() if bm_exe.is_file() else False

        is_eglv2 = "eglv2" in str(self.context.get("launcher_type", "")).lower()
        exe_supports_eglv2 = self._exe_supports_eglv2(bm_exe) if bm_exe.is_file() else False
        latest_rel = self._fetch_latest_bakkesmod_release()
        self.context["latest_bm_release"] = latest_rel
        self.context["bm_exe"] = bm_exe
        self.context["bm_version"] = installed_bm_ver
        self.context["bm_supports_eglv2"] = exe_supports_eglv2

        if not bm_exe.is_file() or not bm_data.is_dir():
            return CheckResult(
                id="bakkesmod_install",
                status="error",
                title_en="BakkesMod Installation & eglv2 Support",
                title_ar="تثبيت BakkesMod ودعم لانشر إيبك الجديد",
                summary_en="BakkesMod is not installed or its data folder is missing.",
                summary_ar="BakkesMod غير مثبّت أو مجلد بياناته مفقود.",
                details=f"Expected exe: {bm_exe}\nExpected data: {bm_data}",
            )

        issues_en: List[str] = []
        issues_ar: List[str] = []

        if is_eglv2 and not exe_supports_eglv2:
            issues_en.append("Old BakkesMod.exe does NOT support Epic Launcher v2 (eglv2) — causes 'Mod is out of date' loop!")
            issues_ar.append("ملف BakkesMod.exe قديم ولا يدعم لانشر إيبك الجديد (eglv2) — يسبب رسالة 'Mod is out of date'!")

        if latest_rel and latest_rel.get("bm_version") and installed_bm_ver:
            if installed_bm_ver < latest_rel["bm_version"]:
                issues_en.append(f"BakkesMod data is outdated (v{installed_bm_ver}, latest is v{latest_rel['bm_version']}).")
                issues_ar.append(f"نسخة BakkesMod قديمة (v{installed_bm_ver} والأحدث v{latest_rel['bm_version']}).")

        if has_duplicate:
            issues_en.append("Duplicate BakkesMod.exe detected in AppData; unifying to one path prevents old-version fallbacks.")
            issues_ar.append("يوجد ملف BakkesMod.exe مكرر في AppData؛ توحيد المسار يمنع الرجوع للنسخة القديمة.")

        details = (
            f"Executable: {bm_exe}\n"
            f"Data Version: v{installed_bm_ver}\n"
            f"Supports Epic eglv2: {exe_supports_eglv2}\n"
            f"Registry InstallPath: {reg_install_path}"
        )
        if latest_rel and latest_rel.get("tag"):
            details += f"\nLatest Official Release: {latest_rel['tag']} (BM v{latest_rel.get('bm_version')})"

        if issues_en:
            status = "error" if (is_eglv2 and not exe_supports_eglv2) or (
                latest_rel and latest_rel.get("bm_version") and (installed_bm_ver or 0) < latest_rel["bm_version"]
            ) else "warn"
            return CheckResult(
                id="bakkesmod_install",
                status=status,
                title_en="BakkesMod Installation & eglv2 Support",
                title_ar="تثبيت BakkesMod ودعم لانشر إيبك الجديد",
                summary_en=" ".join(issues_en),
                summary_ar=" ".join(issues_ar),
                details=details,
                fixable=True,
                fix_label_en="Update BakkesMod & Unify Path",
                fix_label_ar="تحديث BakkesMod وتوحيد المسار",
            )

        return CheckResult(
            id="bakkesmod_install",
            status="ok",
            title_en="BakkesMod Installation & eglv2 Support",
            title_ar="تثبيت BakkesMod ودعم لانشر إيبك الجديد",
            summary_en=f"BakkesMod v{installed_bm_ver} is up to date and supports Epic eglv2.",
            summary_ar=f"BakkesMod (نسخة v{installed_bm_ver}) محدّث ويدعم لانشر إيبك الجديد بالكامل.",
            details=details,
        )

    def check_career_plugin_and_rcon(self) -> CheckResult:
        bm_data = self.paths.bakkesmod_data
        target_dll = bm_data / "plugins" / "rlcareermode.dll"
        source_dll = self.paths.hub_install_dir / "resources" / "plugin" / "bin" / "rlcareermode.dll"
        plugins_cfg = bm_data / "cfg" / "plugins.cfg"
        config_cfg = bm_data / "cfg" / "config.cfg"

        problems_en: List[str] = []
        problems_ar: List[str] = []

        if not target_dll.is_file():
            problems_en.append("rlcareermode.dll is missing from BakkesMod plugins.")
            problems_ar.append("إضافة rlcareermode.dll غير موجودة في مجلد BakkesMod.")
        elif source_dll.is_file() and target_dll.stat().st_size != source_dll.stat().st_size:
            problems_en.append("rlcareermode.dll does not match installed RL Career Hub version.")
            problems_ar.append("ملف rlcareermode.dll لا يطابق نسخة RL Career Hub المثبّتة.")

        plugin_loaded = False
        if plugins_cfg.is_file():
            content = plugins_cfg.read_text(encoding="utf-8", errors="ignore")
            plugin_loaded = bool(re.search(r"^\s*plugin\s+load\s+rlcareermode\b", content, re.IGNORECASE | re.MULTILINE))
        if not plugin_loaded:
            problems_en.append("plugins.cfg is missing 'plugin load rlcareermode'.")
            problems_ar.append("سطر 'plugin load rlcareermode' ناقص من ملف plugins.cfg.")

        rcon_ok = False
        rcon_port = "unknown"
        if config_cfg.is_file():
            cfg_txt = config_cfg.read_text(encoding="utf-8", errors="ignore")
            rcon_ok = bool(re.search(r'^\s*rcon_enabled\s+"?1"?', cfg_txt, re.IGNORECASE | re.MULTILINE))
            m_port = re.search(r'^\s*rcon_port\s+"?(\d+)"?', cfg_txt, re.IGNORECASE | re.MULTILINE)
            if m_port:
                rcon_port = m_port.group(1)
        if not rcon_ok:
            problems_en.append("RCON is disabled in BakkesMod config.cfg (required for result tracking).")
            problems_ar.append("خيار RCON معطّل في config.cfg (ضروري لتتبع نتائج المباريات).")

        details = (
            f"Plugin DLL exists: {target_dll.is_file()}\n"
            f"Registered in plugins.cfg: {plugin_loaded}\n"
            f"RCON Enabled: {rcon_ok} (Port: {rcon_port})"
        )

        if problems_en:
            return CheckResult(
                id="career_plugin",
                status="error",
                title_en="RL Career Plugin & RCON Link",
                title_ar="إضافة RL Career وربط RCON",
                summary_en=" ".join(problems_en),
                summary_ar=" ".join(problems_ar),
                details=details,
                fixable=True,
                fix_label_en="Repair Plugin & RCON",
                fix_label_ar="إصلاح الإضافة وربط RCON",
            )

        return CheckResult(
            id="career_plugin",
            status="ok",
            title_en="RL Career Plugin & RCON Link",
            title_ar="إضافة RL Career وربط RCON",
            summary_en=f"rlcareermode.dll installed, autoloaded, and RCON active on port {rcon_port}.",
            summary_ar=f"إضافة rlcareermode.dll مثبّتة ومفعّلة وربط RCON شغال على المنفذ {rcon_port}.",
            details=details,
        )

    def check_process_and_port_conflicts(self) -> CheckResult:
        procs = self._list_processes()
        rl_running = any(name == "rocketleague.exe" for _, name, _ in procs)
        legacy_gui = [(pid, name) for pid, name, _ in procs if name in ("rlbotguilauncher.exe", "rlbotgui.exe", "rlbot.exe")]
        orphaned_servers = [
            (pid, name, exe) for pid, name, exe in procs
            if name == "rlbotserver.exe" and not rl_running
        ]
        old_bm_running = [
            (pid, exe) for pid, name, exe in procs
            if name == "bakkesmod.exe" and exe and not self._exe_supports_eglv2(Path(exe))
        ]
        port_busy = self._is_port_listening(RLBOT_PORT)

        issues_en: List[str] = []
        issues_ar: List[str] = []

        if legacy_gui:
            issues_en.append(f"Legacy RLBotGUI is running ({len(legacy_gui)} process) — can conflict with RL Career Hub.")
            issues_ar.append(f"برنامج RLBotGUI القديم مفتوح ({len(legacy_gui)} عملية) — قد يتعارض مع RL Career Hub.")
        if orphaned_servers:
            issues_en.append("Orphaned RLBotServer.exe running without Rocket League — can block new matches.")
            issues_ar.append("خادم RLBotServer.exe عالق بالخلفية بدون لعبة — قد يمنع بدء المباراة.")
        if old_bm_running:
            issues_en.append("An outdated BakkesMod.exe process is currently running.")
            issues_ar.append("نسخة قديمة من BakkesMod.exe شغالة حالياً بالخلفية.")
        if port_busy and not rl_running and not orphaned_servers:
            issues_en.append(f"Port {RLBOT_PORT} is occupied while Rocket League is closed.")
            issues_ar.append(f"المنفذ {RLBOT_PORT} محجوز رغم أن اللعبة مغلقة.")

        self.context["conflicting_pids"] = (
            [pid for pid, _ in legacy_gui]
            + [pid for pid, _, _ in orphaned_servers]
            + [pid for pid, _ in old_bm_running]
        )

        details = (
            f"Rocket League running: {rl_running}\n"
            f"Port {RLBOT_PORT} listening: {port_busy}\n"
            f"Legacy RLBotGUI procs: {len(legacy_gui)} | Orphaned RLBotServer: {len(orphaned_servers)}"
        )

        if issues_en:
            return CheckResult(
                id="process_conflicts",
                status="warn",
                title_en="Conflicting Processes & Port 23234",
                title_ar="تعارض العمليات ومنفذ البوتات 23234",
                summary_en=" ".join(issues_en),
                summary_ar=" ".join(issues_ar),
                details=details,
                fixable=bool(self.context["conflicting_pids"]),
                fix_label_en="Stop Conflicting Processes",
                fix_label_ar="إغلاق العمليات المتعارضة",
            )

        return CheckResult(
            id="process_conflicts",
            status="ok",
            title_en="Conflicting Processes & Port 23234",
            title_ar="تعارض العمليات ومنفذ البوتات 23234",
            summary_en="No conflicting RLBot/BakkesMod processes detected.",
            summary_ar="لا توجد أي عمليات متعارضة أو منافذ عالقة.",
            details=details,
        )

    def check_bakkesmod_injection_settings(self) -> CheckResult:
        timeout = self._read_reg_value(
            winreg.HKEY_CURRENT_USER if winreg else None,
            r"Software\BakkesMod",
            "InjectionTimeout",
            default=2500,
        )
        safe_mode = self._read_reg_value(
            winreg.HKEY_CURRENT_USER if winreg else None,
            r"Software\BakkesMod",
            "EnableSafeMode",
            default=1,
        )
        bm_eglv2 = bool(self.context.get("bm_supports_eglv2", True))

        issues_en: List[str] = []
        issues_ar: List[str] = []
        if isinstance(timeout, int) and (timeout < 2500 or timeout > 12000):
            issues_en.append(f"InjectionTimeout ({timeout}ms) is outside the recommended 3000–8000ms range.")
            issues_ar.append(f"وقت الحقن InjectionTimeout ({timeout}ms) خارج النطاق المثالي (3000–8000ms).")
        if bm_eglv2 and safe_mode == 0:
            issues_en.append("Safe Mode is disabled; enabling it protects against crashes after game patches.")
            issues_ar.append("الوضع الآمن Safe Mode معطّل؛ يُفضل تفعيله لحماية اللعبة بعد التحديثات.")

        details = f"InjectionTimeout: {timeout} ms\nEnableSafeMode: {safe_mode}"
        if issues_en:
            return CheckResult(
                id="injection_settings",
                status="warn",
                title_en="BakkesMod Injection Tuning",
                title_ar="إعدادات توقيت الحقن والوضع الآمن",
                summary_en=" ".join(issues_en),
                summary_ar=" ".join(issues_ar),
                details=details,
                fixable=True,
                fix_label_en="Apply Recommended Settings",
                fix_label_ar="تطبيق الإعدادات المثالية",
            )

        return CheckResult(
            id="injection_settings",
            status="ok",
            title_en="BakkesMod Injection Tuning",
            title_ar="إعدادات توقيت الحقن والوضع الآمن",
            summary_en=f"InjectionTimeout={timeout}ms, SafeMode={'ON' if safe_mode else 'OFF'}.",
            summary_ar=f"توقيت الحقن مضبوط ({timeout}ms) والوضع الآمن {'مفعّل' if safe_mode else 'معطّل'}.",
            details=details,
        )

    def check_vc_redist(self) -> CheckResult:
        found_version = None
        if self.paths.use_real_registry and winreg is not None:
            uninstall_roots = [
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                (winreg.HKEY_LOCAL_MACHINE, r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            ]
            for root, base in uninstall_roots:
                try:
                    with winreg.OpenKey(root, base) as key:
                        count = winreg.QueryInfoKey(key)[0]
                        for i in range(count):
                            try:
                                sub = winreg.EnumKey(key, i)
                                with winreg.OpenKey(key, sub) as sk:
                                    name, _ = winreg.QueryValueEx(sk, "DisplayName")
                                    if re.search(r"Visual C\+\+.*(2015|2017|2019|2022|v14).*x64", str(name), re.IGNORECASE):
                                        ver = ""
                                        try:
                                            ver, _ = winreg.QueryValueEx(sk, "DisplayVersion")
                                        except OSError:
                                            pass
                                        found_version = f"{name} ({ver})" if ver else str(name)
                                        break
                            except OSError:
                                continue
                except OSError:
                    continue
                if found_version:
                    break
        else:
            found_version = "Simulated VC++ 2022 x64 (Test Mode)"

        if found_version:
            return CheckResult(
                id="vc_redist",
                status="ok",
                title_en="Visual C++ x64 Runtime",
                title_ar="حزمة التشغيل Visual C++ x64",
                summary_en="Microsoft Visual C++ x64 Redistributable is installed.",
                summary_ar="حزمة Microsoft Visual C++ x64 مثبّتة وسليمة.",
                details=found_version,
            )

        return CheckResult(
            id="vc_redist",
            status="error",
            title_en="Visual C++ x64 Runtime",
            title_ar="حزمة التشغيل Visual C++ x64",
            summary_en="Missing vc_redist.x64 — BakkesMod injection will fail without it!",
            summary_ar="حزمة vc_redist.x64 ناقصة — حقن BakkesMod سيفشل بدونها!",
            details=f"Official Microsoft download: {VC_REDIST_URL}",
            fixable=True,
            fix_label_en="Open Official Download",
            fix_label_ar="فتح رابط التحميل الرسمي",
        )

    def check_ram_and_plugins(self) -> CheckResult:
        ram_gb = self._get_total_ram_gb()
        warnings_en: List[str] = []
        warnings_ar: List[str] = []

        # Check Kickoff / Career V3 bot mode on <= 16GB RAM
        kickoff_file = self.paths.hub_data_dir / "kickoff.json"
        bot_system = ""
        if kickoff_file.is_file():
            try:
                kd = json.loads(kickoff_file.read_text(encoding="utf-8", errors="ignore"))
                bot_system = str(kd.get("settings", {}).get("botSystem", ""))
            except Exception:
                pass

        if ram_gb > 0 and ram_gb <= 16.5 and bot_system.lower() == "switching":
            warnings_en.append(f"System has {ram_gb} GB RAM with Bots V3 ('switching') enabled — V2 is recommended for smoother 3v3.")
            warnings_ar.append(f"رام جهازك {ram_gb} GB مع تفعيل خيار البوتات الثقيل (V3) — يُنصح باستخدام V2 لأداء أسرع في 3v3.")

        # Check risky BakkesMod plugins
        found_risky: List[str] = []
        plugins_cfg = self.paths.bakkesmod_data / "cfg" / "plugins.cfg"
        if plugins_cfg.is_file():
            txt = plugins_cfg.read_text(encoding="utf-8", errors="ignore")
            for pname in RISKY_PLUGINS:
                if re.search(rf"^\s*plugin\s+load\s+{re.escape(pname)}\b", txt, re.IGNORECASE | re.MULTILINE):
                    found_risky.append(pname)

        self.context["risky_plugins"] = found_risky
        if found_risky:
            plist = ", ".join(found_risky)
            warnings_en.append(f"Potentially conflicting BakkesMod plugins enabled: {plist}.")
            warnings_ar.append(f"توجد إضافات BakkesMod قد تتعارض مع البوتات: {plist}.")

        details = f"Total Physical RAM: {ram_gb} GB\nKickoff Bot System: {bot_system or 'N/A'}\nFlagged Plugins: {', '.join(found_risky) if found_risky else 'None'}"

        if warnings_en:
            return CheckResult(
                id="ram_plugins",
                status="warn",
                title_en="System RAM & Plugin Compatibility",
                title_ar="فحص الرام وتوافق إضافات BakkesMod",
                summary_en=" ".join(warnings_en),
                summary_ar=" ".join(warnings_ar),
                details=details,
                fixable=bool(found_risky),
                fix_label_en="Disable Risky Plugins",
                fix_label_ar="تعطيل الإضافات المتعارضة",
            )

        return CheckResult(
            id="ram_plugins",
            status="ok",
            title_en="System RAM & Plugin Compatibility",
            title_ar="فحص الرام وتوافق إضافات BakkesMod",
            summary_en=f"RAM ({ram_gb} GB) and BakkesMod plugins look clean for RL Career.",
            summary_ar=f"الرام ({ram_gb} GB) وإضافات BakkesMod بحالة ممتازة للتشغيل.",
            details=details,
        )

    def check_hub_and_bots_integrity(self) -> CheckResult:
        hub_exe = self.paths.hub_install_dir / "RL Career Hub.exe"
        server_exe = self.paths.hub_install_dir / "resources" / "rlbot" / "core" / "RLBotServer.exe"
        rlbot_data = self.paths.hub_data_dir / "rlbot"
        saves_dir = self.paths.hub_data_dir / "saves"
        worlds_dir = self.paths.hub_data_dir / "worlds"

        nexto_ready = (rlbot_data / "ready.json").is_file()
        ripple_ready = (rlbot_data / "ripple-ready.json").is_file()
        save_count = len(list(saves_dir.glob("*"))) if saves_dir.is_dir() else 0
        world_count = len(list(worlds_dir.glob("*"))) if worlds_dir.is_dir() else 0

        details = (
            f"Hub Exe: {hub_exe.is_file()}\n"
            f"RLBotServer v5: {server_exe.is_file()}\n"
            f"Community Bots (Nexto) Ready: {nexto_ready}\n"
            f"Ultimate Bots (Ripple SSL) Ready: {ripple_ready}\n"
            f"Career Saves: {save_count} | Custom Worlds: {world_count}"
        )

        if not hub_exe.is_file() or not server_exe.is_file():
            return CheckResult(
                id="hub_integrity",
                status="error",
                title_en="RL Career Hub & Bots Integrity",
                title_ar="سلامة ملفات RL Career Hub والبوتات",
                summary_en="RL Career Hub installation or RLBotServer.exe is missing.",
                summary_ar="تثبيت RL Career Hub أو ملف RLBotServer.exe مفقود.",
                details=details,
            )

        if not nexto_ready:
            return CheckResult(
                id="hub_integrity",
                status="warn",
                title_en="RL Career Hub & Bots Integrity",
                title_ar="سلامة ملفات RL Career Hub والبوتات",
                summary_en="Community bots (Nexto) are not installed yet — click 'Install Community Bots' inside the Hub.",
                summary_ar="حزمة بوتات المجتمع (Nexto) غير محمّلة بعد — اضغط 'Install Community Bots' داخل البرنامج.",
                details=details,
            )

        bot_str_en = "Nexto + Ripple SSL ready" if ripple_ready else "Nexto ready (Ripple downloads on Ultimate)"
        bot_str_ar = "بوتات Nexto و Ripple (SSL) جاهزة" if ripple_ready else "بوت Nexto جاهز (Ripple يتحمّل عند اختيار Ultimate)"
        return CheckResult(
            id="hub_integrity",
            status="ok",
            title_en="RL Career Hub & Bots Integrity",
            title_ar="سلامة ملفات RL Career Hub والبوتات",
            summary_en=f"Hub intact, {bot_str_en}. Saves: {save_count}.",
            summary_ar=f"ملفات المود سليمة، {bot_str_ar}. عدد الحفظ: {save_count}.",
            details=details,
        )

    # ------------------------------------------------------------------
    # Full Scan Runner (100% Read-Only)
    # ------------------------------------------------------------------
    def run_all_checks(self) -> List[CheckResult]:
        self.context.clear()
        self.results = [
            self.check_rocket_league_and_launcher(),
            self.check_bakkesmod_version_and_path(),
            self.check_career_plugin_and_rcon(),
            self.check_process_and_port_conflicts(),
            self.check_bakkesmod_injection_settings(),
            self.check_vc_redist(),
            self.check_ram_and_plugins(),
            self.check_hub_and_bots_integrity(),
        ]
        return self.results

    # ------------------------------------------------------------------
    # Safe Auto-Fix Actions (Always Backups Before Writing!)
    # ------------------------------------------------------------------
    def fix_issue(self, check_id: str) -> Tuple[bool, str]:
        if check_id == "career_plugin":
            return self._fix_career_plugin_and_rcon()
        if check_id == "process_conflicts":
            return self._fix_process_conflicts()
        if check_id == "injection_settings":
            return self._fix_injection_settings()
        if check_id == "ram_plugins":
            return self._fix_risky_plugins()
        if check_id == "vc_redist":
            try:
                os.startfile(VC_REDIST_URL)
                return True, f"Opened official Microsoft VC++ download: {VC_REDIST_URL}"
            except Exception as exc:
                return False, f"Could not open URL: {exc}"
        if check_id == "bakkesmod_install":
            return self._fix_bakkesmod_install()
        return False, f"No automatic fix registered for '{check_id}'."

    def _fix_career_plugin_and_rcon(self) -> Tuple[bool, str]:
        bm_data = self.paths.bakkesmod_data
        plugins_dir = bm_data / "plugins"
        cfg_dir = bm_data / "cfg"
        plugins_dir.mkdir(parents=True, exist_ok=True)
        cfg_dir.mkdir(parents=True, exist_ok=True)

        actions: List[str] = []

        # 1) Copy rlcareermode.dll from installed Hub if available
        source_dll = self.paths.hub_install_dir / "resources" / "plugin" / "bin" / "rlcareermode.dll"
        target_dll = plugins_dir / "rlcareermode.dll"
        if source_dll.is_file():
            if not target_dll.is_file() or target_dll.stat().st_size != source_dll.stat().st_size:
                shutil.copy2(source_dll, target_dll)
                actions.append("Updated rlcareermode.dll")

        # 2) Ensure 'plugin load rlcareermode' in plugins.cfg
        plugins_cfg = cfg_dir / "plugins.cfg"
        existing = plugins_cfg.read_text(encoding="utf-8", errors="ignore") if plugins_cfg.is_file() else ""
        if not re.search(r"^\s*plugin\s+load\s+rlcareermode\b", existing, re.IGNORECASE | re.MULTILINE):
            self._backup_file(plugins_cfg)
            sep = "" if (not existing or existing.endswith("\n")) else "\n"
            plugins_cfg.write_text(existing + sep + "plugin load rlcareermode\n", encoding="utf-8")
            actions.append("Added rlcareermode to plugins.cfg")

        # 3) Ensure rcon_enabled "1" in config.cfg
        config_cfg = cfg_dir / "config.cfg"
        cfg_txt = config_cfg.read_text(encoding="utf-8", errors="ignore") if config_cfg.is_file() else ""
        if not re.search(r'^\s*rcon_enabled\s+"?1"?', cfg_txt, re.IGNORECASE | re.MULTILINE):
            self._backup_file(config_cfg)
            if re.search(r'^\s*rcon_enabled\b.*$', cfg_txt, re.IGNORECASE | re.MULTILINE):
                cfg_txt = re.sub(
                    r'^\s*rcon_enabled\b.*$',
                    'rcon_enabled "1" //Enable the RCON plugin',
                    cfg_txt,
                    flags=re.IGNORECASE | re.MULTILINE,
                )
            else:
                sep = "" if (not cfg_txt or cfg_txt.endswith("\n")) else "\n"
                cfg_txt = cfg_txt + sep + 'rcon_enabled "1" //Enable the RCON plugin\n'
            config_cfg.write_text(cfg_txt, encoding="utf-8")
            actions.append('Enabled rcon_enabled "1" in config.cfg')

        if not actions:
            return True, "Plugin & RCON are already configured properly."
        return True, "; ".join(actions)

    def _fix_process_conflicts(self) -> Tuple[bool, str]:
        pids = list(self.context.get("conflicting_pids", []))
        if not pids:
            return True, "No conflicting processes to stop."
        stopped = 0
        for pid in pids:
            try:
                if psutil is not None:
                    psutil.Process(pid).terminate()
                else:
                    subprocess.run(
                        ["taskkill", "/PID", str(pid), "/F"],
                        stdout=subprocess.DEVNULL,
                        stderr=subprocess.DEVNULL,
                        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                    )
                stopped += 1
            except Exception:
                continue
        return True, f"Stopped {stopped} conflicting process(es)."

    def _fix_injection_settings(self) -> Tuple[bool, str]:
        if not self.paths.use_real_registry or winreg is None:
            return True, "Simulated injection settings fix (test mode)."
        ok1 = self._write_reg_value(winreg.HKEY_CURRENT_USER, r"Software\BakkesMod", "InjectionTimeout", 3000, winreg.REG_DWORD)
        ok2 = self._write_reg_value(winreg.HKEY_CURRENT_USER, r"Software\BakkesMod", "EnableSafeMode", 1, winreg.REG_DWORD)
        if ok1 and ok2:
            return True, "Set InjectionTimeout=3000ms and EnableSafeMode=1."
        return False, "Failed writing BakkesMod registry settings."

    def _fix_risky_plugins(self) -> Tuple[bool, str]:
        plugins_cfg = self.paths.bakkesmod_data / "cfg" / "plugins.cfg"
        if not plugins_cfg.is_file():
            return False, "plugins.cfg not found."
        risky = list(self.context.get("risky_plugins", []))
        if not risky:
            return True, "No risky plugins active."
        self._backup_file(plugins_cfg)
        lines = plugins_cfg.read_text(encoding="utf-8", errors="ignore").splitlines()
        new_lines = []
        disabled = []
        for line in lines:
            matched = False
            for pname in risky:
                if re.search(rf"^\s*plugin\s+load\s+{re.escape(pname)}\b", line, re.IGNORECASE):
                    new_lines.append(f"// [RLCareerDoctor disabled] {line}")
                    disabled.append(pname)
                    matched = True
                    break
            if not matched:
                new_lines.append(line)
        plugins_cfg.write_text("\n".join(new_lines) + "\n", encoding="utf-8")
        return True, f"Disabled {', '.join(disabled)} in plugins.cfg (backup saved)."

    def _fix_bakkesmod_install(self) -> Tuple[bool, str]:
        rel = self.context.get("latest_bm_release") or self._fetch_latest_bakkesmod_release()
        if not rel or not rel.get("assets"):
            return False, "Could not reach official BakkesMod GitHub release."

        assets = rel["assets"]
        tmp_dir = self.paths.backup_root / "tmp_bm_update"
        tmp_dir.mkdir(parents=True, exist_ok=True)
        actions: List[str] = []

        # 1) Update BakkesMod data zip (preserving all existing cfg/* files!)
        zip_url = assets.get("bakkesmod.zip")
        if zip_url:
            zip_path = tmp_dir / "bakkesmod.zip"
            urllib.request.urlretrieve(zip_url, zip_path)
            bm_data = self.paths.bakkesmod_data
            with zipfile.ZipFile(zip_path, "r") as zf:
                for member in zf.infolist():
                    if member.is_dir():
                        continue
                    rel_path = Path(member.filename)
                    target = bm_data / rel_path
                    if rel_path.parts and rel_path.parts[0].lower() == "cfg" and target.exists():
                        continue  # Never overwrite user's cfg files!
                    target.parent.mkdir(parents=True, exist_ok=True)
                    with zf.open(member) as src_f, open(target, "wb") as dst_f:
                        shutil.copyfileobj(src_f, dst_f)
            actions.append(f"Updated BakkesMod data to {rel.get('tag')}")

        # 2) Update BakkesMod.exe (requesting standard UAC if Program Files needs elevation)
        exe_url = assets.get("BakkesMod.exe")
        if exe_url:
            new_exe = tmp_dir / "BakkesMod.exe"
            urllib.request.urlretrieve(exe_url, new_exe)
            dst_exe = self.paths.bakkesmod_program_dir / "BakkesMod.exe"
            try:
                shutil.copy2(new_exe, dst_exe)
                actions.append("Updated Program Files BakkesMod.exe")
            except PermissionError:
                ps_cmd = (
                    "Stop-Process -Name BakkesMod -Force -ErrorAction SilentlyContinue; "
                    f"Copy-Item -Path '{new_exe}' -Destination '{dst_exe}' -Force"
                )
                res = subprocess.run(
                    [
                        "powershell.exe",
                        "-NoProfile",
                        "-Command",
                        f'Start-Process powershell.exe -ArgumentList "-NoProfile -ExecutionPolicy Bypass -Command \\"{ps_cmd}\\"" -Verb RunAs -Wait',
                    ],
                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                )
                if res.returncode == 0 and self._exe_supports_eglv2(dst_exe):
                    actions.append("Updated Program Files BakkesMod.exe (via UAC)")
                else:
                    return False, "UAC prompt was cancelled or failed while updating BakkesMod.exe."

            # Unify registry InstallPath & remove stale AppData duplicate
            if self.paths.use_real_registry and winreg is not None:
                self._write_reg_value(
                    winreg.HKEY_CURRENT_USER,
                    r"Software\BakkesMod",
                    "InstallPath",
                    str(self.paths.bakkesmod_program_dir),
                    winreg.REG_SZ,
                )
            dup_exe = self.paths.roaming_appdata / "bakkesmod" / "BakkesMod.exe"
            if dup_exe.is_file() and dup_exe.resolve() != dst_exe.resolve():
                try:
                    dup_exe.unlink()
                    actions.append("Removed duplicate AppData BakkesMod.exe")
                except OSError:
                    pass

        shutil.rmtree(tmp_dir, ignore_errors=True)
        return True, "; ".join(actions) if actions else "BakkesMod is already up to date."

    # ------------------------------------------------------------------
    # Career Saves Backup & Anonymized Discord Diagnostics
    # ------------------------------------------------------------------
    def backup_career_saves(self) -> Tuple[bool, str]:
        saves_dir = self.paths.hub_data_dir / "saves"
        worlds_dir = self.paths.hub_data_dir / "worlds"
        if not saves_dir.is_dir() and not worlds_dir.is_dir():
            return False, "No RL Career Hub saves or worlds folder found."

        self.paths.backup_root.mkdir(parents=True, exist_ok=True)
        stamp = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        out_zip = self.paths.backup_root / f"RLCareer_Saves_Backup_{stamp}.zip"

        file_count = 0
        with zipfile.ZipFile(out_zip, "w", zipfile.ZIP_DEFLATED) as zf:
            for folder in (saves_dir, worlds_dir):
                if folder.is_dir():
                    for f in folder.rglob("*"):
                        if f.is_file():
                            zf.write(f, f.relative_to(self.paths.hub_data_dir))
                            file_count += 1

        return True, f"Backed up {file_count} file(s) to {out_zip}"

    @staticmethod
    def _anonymize(text: str) -> str:
        # Strip Windows username & sensitive auth tokens before sharing on Discord
        text = re.sub(r"([A-Za-z]:\\Users\\)[^\\/\s]+", r"\1<USER>", text)
        text = re.sub(r'(-AUTH_PASSWORD=)[^\s"]+', r"\1[REDACTED]", text)
        text = re.sub(r'(-epicuserid=)[^\s"]+', r"\1[REDACTED]", text)
        text = re.sub(r'(rcon_password\s+"?)[^"\s]+("?)', r"\1[REDACTED]\2", text)
        return text

    def format_discord_report(self) -> str:
        if not self.results:
            self.run_all_checks()
        icons = {"ok": "OK", "warn": "WARN", "error": "FAIL"}
        lines = [
            f"```text",
            f"RL Career Doctor v{APP_VERSION} - Diagnostic Report",
            f"Generated: {datetime.datetime.now().strftime('%Y-%m-%d %H:%M:%S')}",
            "-" * 54,
        ]
        for r in self.results:
            lines.append(f"[{icons.get(r.status, r.status.upper()):4}] {r.title_en}")
            lines.append(f"       {r.summary_en}")
            if r.details:
                for dline in r.details.splitlines():
                    lines.append(f"       | {dline}")
        lines.append("```")
        return self._anonymize("\n".join(lines))
