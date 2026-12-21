"""
Isolated unit tests for RL Career Doctor.
Runs 100% inside a temporary sandbox directory — NEVER touches real user files or Windows Registry.
"""

import json
import tempfile
import unittest
from pathlib import Path

from doctor_core import DoctorPaths, RLCareerDoctor


class TestRLCareerDoctorIsolated(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name)

        self.paths = DoctorPaths(
            local_appdata=self.root / "Local",
            roaming_appdata=self.root / "Roaming",
            program_data=self.root / "ProgramData",
            program_files=self.root / "ProgramFiles",
            program_files_x86=self.root / "ProgramFilesX86",
            documents=self.root / "Documents",
            use_real_registry=False,
            check_online=False,
        )

        # Create mock Rocket League + eglv2 installations.jsonl
        rl_dir = self.paths.program_files / "Epic Games" / "rocketleague"
        (rl_dir / "Binaries" / "Win64").mkdir(parents=True)
        (rl_dir / "Binaries" / "Win64" / "RocketLeague.exe").write_bytes(b"MZ-MOCK-RL")

        self.paths.eglv2_installations.parent.mkdir(parents=True)
        self.paths.eglv2_installations.write_text(
            json.dumps({"version": 1}) + "\n" +
            json.dumps({
                "artifactId": "Sugar",
                "dir": str(rl_dir),
                "version": "++Prime+Update61-CL-537469-pchotfix1",
            }) + "\n",
            encoding="utf-8",
        )

        # Create mock RL Career Hub + plugin DLL + saves
        hub = self.paths.hub_install_dir
        (hub / "resources" / "plugin" / "bin").mkdir(parents=True)
        (hub / "resources" / "rlbot" / "core").mkdir(parents=True)
        (hub / "RL Career Hub.exe").write_bytes(b"MZ-HUB")
        (hub / "resources" / "rlbot" / "core" / "RLBotServer.exe").write_bytes(b"MZ-SERVER")
        (hub / "resources" / "plugin" / "bin" / "rlcareermode.dll").write_bytes(b"DLL-V38-CONTENT")

        (self.paths.hub_data_dir / "rlbot").mkdir(parents=True)
        (self.paths.hub_data_dir / "rlbot" / "ready.json").write_text("{}", encoding="utf-8")
        (self.paths.hub_data_dir / "rlbot" / "ripple-ready.json").write_text("{}", encoding="utf-8")
        (self.paths.hub_data_dir / "saves").mkdir(parents=True)
        (self.paths.hub_data_dir / "saves" / "career1.json").write_text('{"club":"Falcons"}', encoding="utf-8")

        # Create mock BakkesMod with BROKEN plugin/RCON + risky plugins
        (self.paths.bakkesmod_program_dir).mkdir(parents=True)
        (self.paths.bakkesmod_program_dir / "BakkesMod.exe").write_bytes(b"MZ-BM-eglv2-installations.jsonl")
        (self.paths.bakkesmod_data / "plugins").mkdir(parents=True)
        (self.paths.bakkesmod_data / "cfg").mkdir(parents=True)
        (self.paths.bakkesmod_data / "version.txt").write_text("231", encoding="utf-8")
        (self.paths.bakkesmod_data / "cfg" / "plugins.cfg").write_text(
            "plugin load trainingplugin\nplugin load autoleave\nplugin load multibot\n",
            encoding="utf-8",
        )
        (self.paths.bakkesmod_data / "cfg" / "config.cfg").write_text(
            'rcon_enabled "0"\nrcon_password "SUPER_SECRET_PW"\nrcon_port "9002"\n',
            encoding="utf-8",
        )

    def tearDown(self):
        self._tmp.cleanup()

    def test_scan_detects_broken_plugin_rcon_and_risky_plugins_then_fixes_cleanly(self):
        doc = RLCareerDoctor(self.paths)
        results = {r.id: r for r in doc.run_all_checks()}

        self.assertEqual(results["rocket_league"].status, "ok")
        self.assertEqual(results["bakkesmod_install"].status, "ok")
        self.assertEqual(results["hub_integrity"].status, "ok")

        # Broken plugin & RCON detected
        self.assertEqual(results["career_plugin"].status, "error")
        self.assertTrue(results["career_plugin"].fixable)

        # Risky plugins detected
        self.assertEqual(results["ram_plugins"].status, "warn")
        self.assertTrue(results["ram_plugins"].fixable)

        # Apply isolated auto-fixes
        ok_p, _ = doc.fix_issue("career_plugin")
        self.assertTrue(ok_p)
        ok_r, _ = doc.fix_issue("ram_plugins")
        self.assertTrue(ok_r)

        # Re-scan must now be clean!
        after = {r.id: r for r in doc.run_all_checks()}
        self.assertEqual(after["career_plugin"].status, "ok")
        self.assertEqual(after["ram_plugins"].status, "ok")

        # Verify backups were created before modifying configs
        backups = list((self.paths.backup_root / "config_backups").glob("*"))
        self.assertGreaterEqual(len(backups), 2)

    def test_backup_career_saves_and_anonymization(self):
        doc = RLCareerDoctor(self.paths)
        ok, msg = doc.backup_career_saves()
        self.assertTrue(ok, msg)
        zips = list(self.paths.backup_root.glob("RLCareer_Saves_Backup_*.zip"))
        self.assertEqual(len(zips), 1)

        sample = (
            r'Path: C:\Users\YousefSecret\AppData\Local\x '
            r'-AUTH_PASSWORD=abc12345 -epicuserid=deadbeef rcon_password "mySecret99"'
        )
        redacted = doc._anonymize(sample)
        self.assertNotIn("YousefSecret", redacted)
        self.assertNotIn("abc12345", redacted)
        self.assertNotIn("deadbeef", redacted)
        self.assertNotIn("mySecret99", redacted)
        self.assertIn("<USER>", redacted)
        self.assertIn("[REDACTED]", redacted)


if __name__ == "__main__":
    unittest.main(verbosity=2)
