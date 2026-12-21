using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;
using RLCareerDoctor.Core;

int passed = 0;

void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception($"ASSERTION FAILED: {msg}");
}

async Task RunTest(string name, Func<Task> body)
{
    await body();
    passed++;
    Console.WriteLine($"[PASS] {name}");
}

var rootTmp = Path.Combine(Path.GetTempPath(), "RLCareerDoctor_SecurityTests_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(rootTmp);

try
{
    // ------------------------------------------------------------------
    // Test 1: Happy Path (Epic eglv2, Plugin/RCON fix + DLL backup, Risky plugin fix, Saves ZIP)
    // ------------------------------------------------------------------
    await RunTest("01_HappyPath_Scan_Fix_Backup", async () =>
    {
        var tmp = Path.Combine(rootTmp, "t01");
        var local = Path.Combine(tmp, "Local");
        var roaming = Path.Combine(tmp, "Roaming");
        var progData = Path.Combine(tmp, "ProgramData");
        var progFiles = Path.Combine(tmp, "ProgramFiles");
        var docs = Path.Combine(tmp, "Documents");

        var rlDir = Path.Combine(progFiles, "Epic Games", "rocketleague");
        Directory.CreateDirectory(Path.Combine(rlDir, "Binaries", "Win64"));
        File.WriteAllText(Path.Combine(rlDir, "Binaries", "Win64", "RocketLeague.exe"), "stub");
        var eglv2Dir = Path.Combine(local, "com.epicgames.eglv2");
        Directory.CreateDirectory(eglv2Dir);
        File.WriteAllText(
            Path.Combine(eglv2Dir, "installations.jsonl"),
            $$"""{"artifactId":"Sugar","dir":"{{rlDir.Replace("\\", "\\\\")}}","version":"260309.51748.517545"}""" + "\n");

        var bmProg = Path.Combine(progFiles, "BakkesMod");
        Directory.CreateDirectory(bmProg);
        File.WriteAllText(Path.Combine(bmProg, "BakkesMod.exe"), "MZ stub eglv2 installations.jsonl");

        var bmData = Path.Combine(roaming, "bakkesmod", "bakkesmod");
        Directory.CreateDirectory(Path.Combine(bmData, "cfg"));
        Directory.CreateDirectory(Path.Combine(bmData, "plugins"));
        File.WriteAllText(Path.Combine(bmData, "version.txt"), "231");
        File.WriteAllText(Path.Combine(bmData, "plugins", "rlcareermode.dll"), "old-dll");
        File.WriteAllText(Path.Combine(bmData, "cfg", "plugins.cfg"), "plugin load autoleave\n");
        File.WriteAllText(Path.Combine(bmData, "cfg", "config.cfg"), "rcon_enabled \"0\"\nrcon_port \"9002\"\nrcon_password \"SuperSecret123\"\n");

        var hubDir = Path.Combine(local, "Programs", "RL Career Hub");
        Directory.CreateDirectory(Path.Combine(hubDir, "resources", "plugin", "bin"));
        Directory.CreateDirectory(Path.Combine(hubDir, "resources", "rlbot", "core"));
        File.WriteAllText(Path.Combine(hubDir, "RL Career Hub.exe"), "hub");
        File.WriteAllText(Path.Combine(hubDir, "resources", "plugin", "bin", "rlcareermode.dll"), "new-updated-dll-bytes");
        File.WriteAllText(Path.Combine(hubDir, "resources", "rlbot", "core", "RLBotServer.exe"), "srv");

        var hubData = Path.Combine(roaming, "rl-career-hub");
        Directory.CreateDirectory(Path.Combine(hubData, "rlbot"));
        Directory.CreateDirectory(Path.Combine(hubData, "saves"));
        File.WriteAllText(Path.Combine(hubData, "rlbot", "ready.json"), "{}");
        File.WriteAllText(Path.Combine(hubData, "saves", "my_career.json"), "{\"club\":\"Falcons\"}");

        var paths = new DoctorPaths
        {
            LocalAppData = local,
            RoamingAppData = roaming,
            ProgramData = progData,
            ProgramFiles = progFiles,
            ProgramFilesX86 = progFiles,
            Documents = docs,
            UseRealRegistry = false,
            CheckOnline = false
        };

        var doc = new DoctorEngine(paths);
        var res = await doc.RunAllChecksAsync();
        Assert(res.Count == 8, $"Expected 8 checks, got {res.Count}");
        Assert(res.First(r => r.Id == "rocket_league").Status == CheckStatus.Ok, "RL eglv2 should be OK");
        Assert(res.First(r => r.Id == "career_plugin").Status == CheckStatus.Error, "Plugin mismatch & RCON should be Error");
        Assert(res.First(r => r.Id == "ram_plugins").Status == CheckStatus.Warn, "Risky plugin should be Warn");

        // Verify French & Arabic strings exist on all checks
        foreach (var r in res)
        {
            Assert(!string.IsNullOrWhiteSpace(r.GetTitle(AppLanguage.En)), $"Missing EN title on {r.Id}");
            Assert(!string.IsNullOrWhiteSpace(r.GetTitle(AppLanguage.Fr)), $"Missing FR title on {r.Id}");
            Assert(!string.IsNullOrWhiteSpace(r.GetTitle(AppLanguage.Ar)), $"Missing AR title on {r.Id}");
        }

        var fix1 = await doc.FixIssueAsync("career_plugin");
        Assert(fix1.Success, $"career_plugin fix failed: {fix1.Message}");
        var fix2 = await doc.FixIssueAsync("ram_plugins");
        Assert(fix2.Success, $"ram_plugins fix failed: {fix2.Message}");

        // Verify previous DLL and configs were backed up inside repair_sessions
        var sessionsDir = Path.Combine(docs, "RLCareerDoctor_Backups", "repair_sessions");
        Assert(Directory.Exists(sessionsDir), "repair_sessions directory missing");
        var backedUpFiles = Directory.GetFiles(sessionsDir, "*", SearchOption.AllDirectories);
        Assert(backedUpFiles.Any(f => f.EndsWith("rlcareermode.dll")), "Previous rlcareermode.dll was NOT backed up!");
        Assert(backedUpFiles.Any(f => f.EndsWith("plugins.cfg")), "plugins.cfg was NOT backed up!");
        Assert(backedUpFiles.Any(f => f.EndsWith("config.cfg")), "config.cfg was NOT backed up!");

        var res2 = await doc.RunAllChecksAsync();
        Assert(res2.First(r => r.Id == "career_plugin").Status == CheckStatus.Ok, "career_plugin should be OK after fix");
        Assert(res2.First(r => r.Id == "ram_plugins").Status == CheckStatus.Ok, "ram_plugins should be OK after fix");

        var (bOk, bMsg) = doc.BackupCareerSaves();
        Assert(bOk, $"BackupCareerSaves failed: {bMsg}");
    });

    // ------------------------------------------------------------------
    // Test 2: Zip Slip / Path Traversal Attack Prevention
    // ------------------------------------------------------------------
    await RunTest("02_ZipSlip_PathTraversal_Blocked", () =>
    {
        var tmp = Path.Combine(rootTmp, "t02");
        var target = Path.Combine(tmp, "extract_target");
        Directory.CreateDirectory(target);

        // Case A: Relative traversal (../../escaped.txt)
        var evilZip1 = Path.Combine(tmp, "evil_rel.zip");
        using (var z = ZipFile.Open(evilZip1, ZipArchiveMode.Create))
        {
            var e1 = z.CreateEntry("legit.txt");
            using (var sw = new StreamWriter(e1.Open())) sw.Write("ok");
            var e2 = z.CreateEntry("../../escaped.txt");
            using (var sw = new StreamWriter(e2.Open())) sw.Write("pwned");
        }

        bool threwRel = false;
        try { SecurityHelpers.SafeExtractZipToDirectory(evilZip1, target); }
        catch (InvalidDataException) { threwRel = true; }
        Assert(threwRel, "Relative Zip Slip ../../escaped.txt was NOT blocked!");
        Assert(!File.Exists(Path.Combine(tmp, "escaped.txt")), "Escaped file was written!");
        Assert(!File.Exists(Path.Combine(target, "legit.txt")), "All-or-nothing pre-validation failed (partial write occurred)!");

        // Case B: Drive-letter / absolute entry (C:/evil.txt)
        var evilZip2 = Path.Combine(tmp, "evil_abs.zip");
        using (var z = ZipFile.Open(evilZip2, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("C:/evil.txt");
            using (var sw = new StreamWriter(e.Open())) sw.Write("pwned");
        }

        bool threwAbs = false;
        try { SecurityHelpers.SafeExtractZipToDirectory(evilZip2, target); }
        catch (InvalidDataException) { threwAbs = true; }
        Assert(threwAbs, "Absolute path ZIP entry was NOT blocked!");

        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------
    // Test 3: Download URL Allowlist & SHA-256 / Size / Magic Verification
    // ------------------------------------------------------------------
    await RunTest("03_Download_URL_And_SHA256_Integrity", () =>
    {
        Assert(SecurityHelpers.IsTrustedGitHubDownloadUrl("https://github.com/bakkesmodorg/BakkesModInjectorCpp/releases/download/2.0.80/BakkesMod.exe"), "Valid github.com URL rejected");
        Assert(SecurityHelpers.IsTrustedGitHubDownloadUrl("https://objects.githubusercontent.com/abc/BakkesMod.exe"), "Valid githubusercontent URL rejected");
        Assert(!SecurityHelpers.IsTrustedGitHubDownloadUrl("http://github.com/bakkesmodorg/BakkesMod.exe"), "Insecure HTTP URL allowed!");
        Assert(!SecurityHelpers.IsTrustedGitHubDownloadUrl("https://evil-github.com/BakkesMod.exe"), "Untrusted spoofed host allowed!");

        var tmp = Path.Combine(rootTmp, "t03");
        Directory.CreateDirectory(tmp);
        var bin = Path.Combine(tmp, "sample.exe");
        File.WriteAllBytes(bin, new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00 });
        var realSha = SecurityHelpers.ComputeSha256Hex(bin);

        var (okGood, _) = SecurityHelpers.VerifyFileIntegrity(bin, 6, "sha256:" + realSha, new byte[] { 0x4D, 0x5A });
        Assert(okGood, "Valid SHA-256 + size + MZ magic failed");

        var (okBadHash, _) = SecurityHelpers.VerifyFileIntegrity(bin, 6, new string('0', 64), new byte[] { 0x4D, 0x5A });
        Assert(!okBadHash, "Mismatched SHA-256 was accepted!");

        var (okBadSize, _) = SecurityHelpers.VerifyFileIntegrity(bin, 999, realSha, new byte[] { 0x4D, 0x5A });
        Assert(!okBadSize, "Mismatched file size was accepted!");

        var (okBadMagic, _) = SecurityHelpers.VerifyFileIntegrity(bin, 6, realSha, new byte[] { 0x50, 0x4B });
        Assert(!okBadMagic, "Wrong magic header was accepted!");

        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------
    // Test 4: Transactional Backup & Automatic Rollback on Mid-Repair Failure
    // ------------------------------------------------------------------
    await RunTest("04_Transaction_Rollback_On_Partial_Failure", () =>
    {
        var tmp = Path.Combine(rootTmp, "t04");
        var targetDir = Path.Combine(tmp, "bm");
        Directory.CreateDirectory(targetDir);

        var dllPath = Path.Combine(targetDir, "rlcareermode.dll");
        var cfgPath = Path.Combine(targetDir, "plugins.cfg");
        var delPath = Path.Combine(targetDir, "dup.exe");
        var newPath = Path.Combine(targetDir, "created.cfg");
        var srcDll = Path.Combine(tmp, "new.dll");

        File.WriteAllText(dllPath, "ORIGINAL_DLL");
        File.WriteAllText(cfgPath, "ORIGINAL_CFG");
        File.WriteAllText(delPath, "ORIGINAL_DUP");
        File.WriteAllText(srcDll, "NEW_DLL");

        var tx = new RepairTransaction(Path.Combine(tmp, "backups"), "rollback_test", useRealRegistry: false);
        tx.BackupAndCopyFile(srcDll, dllPath);
        tx.BackupAndWriteText(cfgPath, "MODIFIED_CFG");
        tx.BackupAndDeleteFile(delPath);
        tx.BackupAndWriteText(newPath, "NEW_FILE");

        // Verify mutations happened
        Assert(File.ReadAllText(dllPath) == "NEW_DLL", "DLL should be updated before rollback");
        Assert(!File.Exists(delPath), "dup.exe should be deleted before rollback");

        // Simulate failure -> Rollback!
        var errs = tx.Rollback();
        Assert(errs.Count == 0, $"Rollback returned errors: {string.Join(", ", errs)}");
        Assert(File.ReadAllText(dllPath) == "ORIGINAL_DLL", "DLL was NOT restored on rollback!");
        Assert(File.ReadAllText(cfgPath) == "ORIGINAL_CFG", "plugins.cfg was NOT restored on rollback!");
        Assert(File.Exists(delPath) && File.ReadAllText(delPath) == "ORIGINAL_DUP", "Deleted file was NOT restored on rollback!");
        Assert(!File.Exists(newPath), "Newly created file was NOT removed on rollback!");

        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------
    // Test 5: Process Identity Re-Verification (PID Reuse & Live RL Protection)
    // ------------------------------------------------------------------
    await RunTest("05_ProcessIdentity_ReVerification", () =>
    {
        var start = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var expected = new ConflictingProcessInfo(4242, "RLBotServer", start, @"C:\Hub\RLBotServer.exe", "orphan_server");

        // Exact match with RL closed -> allowed
        Assert(DoctorEngine.VerifyProcessIdentity(expected, "RLBotServer", start.AddSeconds(0.5), @"C:\Hub\RLBotServer.exe", rocketLeagueCurrentlyRunning: false),
            "Exact matching orphan RLBotServer should be allowed");

        // PID reused by explorer.exe -> MUST REJECT
        Assert(!DoctorEngine.VerifyProcessIdentity(expected, "explorer", start, @"C:\Windows\explorer.exe", rocketLeagueCurrentlyRunning: false),
            "PID reuse by explorer.exe was NOT rejected!");

        // Same name, different start time (restarted process reusing PID) -> MUST REJECT
        Assert(!DoctorEngine.VerifyProcessIdentity(expected, "RLBotServer", start.AddSeconds(30), @"C:\Hub\RLBotServer.exe", rocketLeagueCurrentlyRunning: false),
            "Different start time was NOT rejected!");

        // Rocket League launched after scan -> MUST NOT kill RLBotServer!
        Assert(!DoctorEngine.VerifyProcessIdentity(expected, "RLBotServer", start, @"C:\Hub\RLBotServer.exe", rocketLeagueCurrentlyRunning: true),
            "RLBotServer kill was NOT blocked when Rocket League is running!");

        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------
    // Test 6: Comprehensive Sensitive Data Redaction
    // ------------------------------------------------------------------
    await RunTest("06_Comprehensive_Anonymization", () =>
    {
        var raw =
            "WinPath: C:\\Users\\SecretUser\\AppData\\file\n" +
            "SlashPath: C:/Users/SecretUser/Documents/log.txt\n" +
            "CLI: -AUTH_LOGIN=user@mail.com -AUTH_PASSWORD=pw999 -epicuserid=deadbeef123 -epicusername=\"Call Me Atom\"\n" +
            "Cfg: rcon_password \"MyRconPass!\"\n" +
            "Auth: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig\n" +
            "KV: api_key=sk-1234567890 token=tok_abc987\n" +
            "BareUser: SecretUser logged in";

        var clean = DoctorEngine.Anonymize(raw, extraUsername: "SecretUser");
        foreach (var secret in new[] { "SecretUser", "user@mail.com", "pw999", "deadbeef123", "Call Me Atom", "MyRconPass!", "eyJhbGci", "sk-1234567890", "tok_abc987" })
            Assert(!clean.Contains(secret, StringComparison.OrdinalIgnoreCase), $"Secret leaked in anonymized output: {secret}");

        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------
    // Test 7: Custom Steam Library (libraryfolders.vdf) & Custom Hub Path
    // ------------------------------------------------------------------
    await RunTest("07_Custom_Steam_Library_And_Custom_Hub_Path", async () =>
    {
        var tmp = Path.Combine(rootTmp, "t07");
        var steamRoot = Path.Combine(tmp, "CustomSteam");
        var secondLib = Path.Combine(tmp, "D_Games_SteamLib");
        var customHub = Path.Combine(tmp, "CustomApps", "MyRLCareerHub");

        Directory.CreateDirectory(Path.Combine(steamRoot, "steamapps"));
        Directory.CreateDirectory(Path.Combine(secondLib, "steamapps", "common", "rocketleague", "Binaries", "Win64"));
        File.WriteAllText(Path.Combine(secondLib, "steamapps", "common", "rocketleague", "Binaries", "Win64", "RocketLeague.exe"), "rl");
        File.WriteAllText(Path.Combine(secondLib, "steamapps", "appmanifest_252950.acf"), "\"AppState\" { \"installdir\" \"rocketleague\" \"buildid\" \"15889900\" }");
        File.WriteAllText(Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\" { \"0\" { \"path\" \"" + steamRoot.Replace("\\", "\\\\") + "\" } \"1\" { \"path\" \"" + secondLib.Replace("\\", "\\\\") + "\" } }");

        Directory.CreateDirectory(Path.Combine(customHub, "resources", "rlbot", "core"));
        File.WriteAllText(Path.Combine(customHub, "RL Career Hub.exe"), "hub");
        File.WriteAllText(Path.Combine(customHub, "resources", "rlbot", "core", "RLBotServer.exe"), "srv");

        var roaming = Path.Combine(tmp, "Roaming");
        Directory.CreateDirectory(Path.Combine(roaming, "rl-career-hub", "rlbot"));
        File.WriteAllText(Path.Combine(roaming, "rl-career-hub", "rlbot", "ready.json"), "{}");

        var paths = new DoctorPaths
        {
            LocalAppData = Path.Combine(tmp, "Local"),
            RoamingAppData = roaming,
            ProgramData = Path.Combine(tmp, "ProgramData"),
            ProgramFiles = Path.Combine(tmp, "ProgramFiles"),
            ProgramFilesX86 = Path.Combine(tmp, "ProgramFilesX86"),
            Documents = Path.Combine(tmp, "Documents"),
            SteamRootOverride = steamRoot,
            HubInstallDirOverride = customHub,
            UseRealRegistry = false,
            CheckOnline = false
        };

        var doc = new DoctorEngine(paths);
        var res = await doc.RunAllChecksAsync();
        var rl = res.First(r => r.Id == "rocket_league");
        Assert(rl.Status == CheckStatus.Ok && rl.Details.Contains("Steam") && rl.Details.Contains("15889900"),
            $"Custom Steam library detection failed: {rl.Details}");
        var hub = res.First(r => r.Id == "hub_integrity");
        Assert(hub.Status == CheckStatus.Ok && hub.Details.Contains("MyRLCareerHub"),
            $"Custom Hub directory detection failed: {hub.Details}");
    });

    // ------------------------------------------------------------------
    // Test 8: Malformed / Corrupt JSON & Missing Directories Resilience
    // ------------------------------------------------------------------
    await RunTest("08_Malformed_Inputs_Never_Crash", async () =>
    {
        var tmp = Path.Combine(rootTmp, "t08");
        var local = Path.Combine(tmp, "Local");
        var roaming = Path.Combine(tmp, "Roaming");
        var progData = Path.Combine(tmp, "ProgramData");

        Directory.CreateDirectory(Path.Combine(local, "com.epicgames.eglv2"));
        File.WriteAllText(Path.Combine(local, "com.epicgames.eglv2", "installations.jsonl"), "{BROKEN JSON\nnot-json\n");

        Directory.CreateDirectory(Path.Combine(progData, "Epic", "UnrealEngineLauncher"));
        File.WriteAllText(Path.Combine(progData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat"), "CORRUPT");

        Directory.CreateDirectory(Path.Combine(roaming, "rl-career-hub"));
        File.WriteAllText(Path.Combine(roaming, "rl-career-hub", "kickoff.json"), "{{{{invalid");

        Directory.CreateDirectory(Path.Combine(roaming, "bakkesmod", "bakkesmod"));
        File.WriteAllText(Path.Combine(roaming, "bakkesmod", "bakkesmod", "version.txt"), "not_a_number");

        var doc = new DoctorEngine(new DoctorPaths
        {
            LocalAppData = local,
            RoamingAppData = roaming,
            ProgramData = progData,
            ProgramFiles = Path.Combine(tmp, "PF"),
            ProgramFilesX86 = Path.Combine(tmp, "PF86"),
            Documents = Path.Combine(tmp, "Docs"),
            UseRealRegistry = false,
            CheckOnline = false
        });

        var res = await doc.RunAllChecksAsync();
        Assert(res.Count == 8, $"Expected 8 checks even on corrupt inputs, got {res.Count}");
        var unknownFix = await doc.FixIssueAsync("does_not_exist");
        Assert(!unknownFix.Success, "Unknown fix ID should return failure cleanly");
    });

    // ------------------------------------------------------------------
    // Test 9: Shell-Free ElevatedBakkesUpdater Validation, Copy & Backup
    // ------------------------------------------------------------------
    await RunTest("09_ElevatedBakkesUpdater_Validation_And_Execution", () =>
    {
        var tmp = Path.Combine(rootTmp, "t09");
        Directory.CreateDirectory(tmp);
        var srcExe = Path.Combine(tmp, "new_bm.exe");
        var dstExe = Path.Combine(tmp, "BakkesMod.exe");
        var bakExe = Path.Combine(tmp, "BakkesMod_backup.exe");

        File.WriteAllBytes(srcExe, new byte[] { 0x4D, 0x5A, 0x01, 0x02, 0x03, 0x04 });
        File.WriteAllBytes(dstExe, new byte[] { 0x4D, 0x5A, 0xFF, 0xFF });
        var sha = SecurityHelpers.ComputeSha256Hex(srcExe);

        // Reject non-BakkesMod.exe target!
        var badTargetJob = new ElevatedBakkesUpdater.UpdateJob
        {
            SourceExe = srcExe,
            TargetExe = Path.Combine(tmp, "cmd.exe"),
            BackupExe = bakExe,
            ExpectedSha256 = sha
        };
        Assert(!ElevatedBakkesUpdater.ValidateJob(badTargetJob), "Non-BakkesMod.exe target was NOT rejected!");

        // Reject wrong SHA-256!
        var badHashJobPath = Path.Combine(tmp, "bad_hash.json");
        File.WriteAllText(badHashJobPath, JsonSerializer.Serialize(new ElevatedBakkesUpdater.UpdateJob
        {
            SourceExe = srcExe,
            TargetExe = dstExe,
            BackupExe = bakExe,
            ExpectedSha256 = new string('a', 64)
        }));
        Assert(ElevatedBakkesUpdater.RunElevatedJob(badHashJobPath) == 13, "Elevated helper did not reject bad SHA-256!");

        // Valid job -> succeeds, writes exact bytes, creates backup of previous BakkesMod.exe!
        var goodJobPath = Path.Combine(tmp, "good.json");
        File.WriteAllText(goodJobPath, JsonSerializer.Serialize(new ElevatedBakkesUpdater.UpdateJob
        {
            SourceExe = srcExe,
            TargetExe = dstExe,
            BackupExe = bakExe,
            ExpectedSha256 = sha
        }));
        var exitCode = ElevatedBakkesUpdater.RunElevatedJob(goodJobPath);
        Assert(exitCode == 0, $"Valid elevated job failed with code {exitCode}");
        Assert(SecurityHelpers.ComputeSha256Hex(dstExe) == sha, "Copied BakkesMod.exe SHA-256 mismatch!");
        Assert(File.Exists(bakExe) && File.ReadAllBytes(bakExe).SequenceEqual(new byte[] { 0x4D, 0x5A, 0xFF, 0xFF }),
            "Previous BakkesMod.exe was NOT backed up by elevated helper!");

        return Task.CompletedTask;
    });

    // ------------------------------------------------------------------
    // Test 10: Real Windows Registry Backup & Rollback (Strictly Isolated Temp Key)
    // ------------------------------------------------------------------
    await RunTest("10_Real_Registry_Backup_And_Rollback_Isolated", () =>
    {
        var tmp = Path.Combine(rootTmp, "t10");
        var testSubKey = $@"Software\RLCareerDoctor_UnitTest_{Guid.NewGuid():N}";
        try
        {
            // Seed an initial value on an isolated temporary HKCU key
            using (var k = Registry.CurrentUser.CreateSubKey(testSubKey))
            {
                k!.SetValue("TestTimeout", 1000, RegistryValueKind.DWord);
            }

            var tx = new RepairTransaction(tmp, "reg_rollback_test", useRealRegistry: true);
            Assert(tx.BackupAndWriteRegistry(RegistryHive.CurrentUser, testSubKey, "TestTimeout", 3000, RegistryValueKind.DWord), "Failed writing TestTimeout");
            Assert(tx.BackupAndWriteRegistry(RegistryHive.CurrentUser, testSubKey, "AddedKey", "Hello", RegistryValueKind.String), "Failed writing AddedKey");

            // Confirm writes took effect and snapshot JSON was persisted
            using (var k = Registry.CurrentUser.OpenSubKey(testSubKey))
            {
                Assert((int)k!.GetValue("TestTimeout")! == 3000, "Modified TestTimeout not visible before rollback");
                Assert((string)k.GetValue("AddedKey")! == "Hello", "AddedKey not visible before rollback");
            }
            Assert(File.Exists(Path.Combine(tx.SessionBackupDir, "registry_backup.json")), "registry_backup.json was not written!");

            // Roll back and confirm original value is restored and newly added value is removed!
            var errs = tx.Rollback();
            Assert(errs.Count == 0, $"Registry rollback errors: {string.Join(", ", errs)}");
            using (var k = Registry.CurrentUser.OpenSubKey(testSubKey))
            {
                Assert((int)k!.GetValue("TestTimeout")! == 1000, "Original TestTimeout was NOT restored on rollback!");
                Assert(k.GetValue("AddedKey") == null, "Newly added registry value was NOT removed on rollback!");
            }
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
        }
        return Task.CompletedTask;
    });

    Console.WriteLine($"\nALL {passed} SECURITY & RELIABILITY TESTS PASSED!");
}
finally
{
    try { Directory.Delete(rootTmp, recursive: true); } catch { }
}
