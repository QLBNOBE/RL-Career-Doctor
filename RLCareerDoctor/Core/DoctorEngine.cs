using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace RLCareerDoctor.Core;

public sealed class DoctorEngine
{
    public const string AppVersion = "2.0.0-beta";
    public const string BakkesModGitHubApi = "https://api.github.com/repos/bakkesmodorg/BakkesModInjectorCpp/releases/latest";
    public const string VcRedistUrl = "https://aka.ms/vs/17/release/vc_redist.x64.exe";
    public const int RlBotPort = 23234;

    private static readonly HashSet<string> AllowedKillProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "rlbotguilauncher",
        "rlbotgui",
        "rlbot",
        "rlbotserver",
        "bakkesmod"
    };

    private static readonly Dictionary<string, string> RiskyPlugins = new(StringComparer.OrdinalIgnoreCase)
    {
        ["autoleave"] = "AutoLeave can exit career matches prematurely.",
        ["multibot"] = "MultiBot can conflict with RLBot v5 bot control.",
    };

    private static readonly HttpClient ApiHttp = CreateHttpClient(TimeSpan.FromSeconds(8));
    private static readonly HttpClient DownloadHttp = CreateHttpClient(TimeSpan.FromSeconds(90));

    public DoctorPaths Paths { get; }
    public List<CheckResult> Results { get; private set; } = new();

    private string? _rlExe;
    private string _launcherType = "Unknown";
    private string _rlBuildId = "";
    private string? _resolvedBmExeDir;
    private string? _resolvedHubDir;
    private BakkesReleaseInfo? _latestBmRelease;
    private bool _bmSupportsEglv2 = true;
    private List<ConflictingProcessInfo> _conflictingProcs = new();
    private List<string> _riskyPluginsFound = new();

    public DoctorEngine(DoctorPaths? paths = null)
    {
        Paths = paths ?? new DoctorPaths();
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"RLCareerDoctor/{AppVersion}");
        return client;
    }

    // ------------------------------------------------------------------
    // Safe system & path discovery helpers
    // ------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    private static double GetTotalRamGb()
    {
        try
        {
            var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref mem))
                return Math.Round(mem.ullTotalPhys / Math.Pow(1024, 3), 1);
        }
        catch { }
        return 0.0;
    }

    private static bool IsPortListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync("127.0.0.1", port);
            return task.Wait(250) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRocketLeagueRunning()
    {
        try
        {
            var procs = Process.GetProcessesByName("RocketLeague");
            bool running = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    private object? ReadRegValue(RegistryHive hive, string subkey, string name, object? defaultValue = null)
    {
        if (!Paths.UseRealRegistry) return defaultValue;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(subkey);
            return key?.GetValue(name) ?? defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    public static bool ExeSupportsEglv2(string exePath)
    {
        if (!File.Exists(exePath)) return false;
        try
        {
            var bytes = File.ReadAllBytes(exePath);
            return ContainsAscii(bytes, "eglv2"u8) && ContainsAscii(bytes, "installations.jsonl"u8);
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsAscii(byte[] haystack, ReadOnlySpan<byte> needle)
        => haystack.AsSpan().IndexOf(needle) >= 0;

    /// <summary>
    /// Discovers Steam installation root and all secondary library folders from libraryfolders.vdf.
    /// </summary>
    public List<string> DiscoverSteamLibraryRoots()
    {
        var steamRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(Paths.SteamRootOverride) && Directory.Exists(Paths.SteamRootOverride))
            steamRoots.Add(Paths.SteamRootOverride);

        if (Paths.UseRealRegistry)
        {
            foreach (var (hive, sub, val) in new[]
            {
                (RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
                (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                (RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
            })
            {
                var p = ReadRegValue(hive, sub, val)?.ToString();
                if (!string.IsNullOrWhiteSpace(p))
                {
                    var norm = p.Replace('/', Path.DirectorySeparatorChar);
                    if (Directory.Exists(norm)) steamRoots.Add(norm);
                }
            }
        }

        var defaultSteam = Path.Combine(Paths.ProgramFilesX86, "Steam");
        if (Directory.Exists(defaultSteam))
            steamRoots.Add(defaultSteam);

        var libraries = new HashSet<string>(steamRoots, StringComparer.OrdinalIgnoreCase);
        foreach (var sr in steamRoots)
        {
            var vdfPath = Path.Combine(sr, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath)) continue;
            try
            {
                var content = File.ReadAllText(vdfPath);
                foreach (Match m in Regex.Matches(content, @"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase))
                {
                    var libPath = m.Groups[1].Value.Replace(@"\\", @"\").Replace('/', Path.DirectorySeparatorChar);
                    if (Directory.Exists(libPath)) libraries.Add(libPath);
                }
            }
            catch { }
        }

        return libraries.ToList();
    }

    /// <summary>
    /// Resolves RL Career Hub install directory across explicit override, env var, default path,
    /// Windows Uninstall registry entries, and any currently running RL Career Hub process.
    /// </summary>
    public string ResolveHubInstallDir()
    {
        if (!string.IsNullOrWhiteSpace(Paths.HubInstallDirOverride))
            return Paths.HubInstallDirOverride;

        var envOverride = Environment.GetEnvironmentVariable("RL_CAREER_HUB_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride) && File.Exists(Path.Combine(envOverride, "RL Career Hub.exe")))
            return envOverride;

        var defaultDir = Paths.HubInstallDir;
        if (File.Exists(Path.Combine(defaultDir, "RL Career Hub.exe")))
            return defaultDir;

        if (Paths.UseRealRegistry)
        {
            var uninstallLocations = new[]
            {
                (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
                (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")
            };

            foreach (var (hive, sub) in uninstallLocations)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var key = baseKey.OpenSubKey(sub);
                    if (key == null) continue;
                    foreach (var name in key.GetSubKeyNames())
                    {
                        using var sk = key.OpenSubKey(name);
                        var display = sk?.GetValue("DisplayName")?.ToString() ?? "";
                        if (!display.Contains("RL Career", StringComparison.OrdinalIgnoreCase)) continue;

                        var loc = sk?.GetValue("InstallLocation")?.ToString()?.Trim('"');
                        if (!string.IsNullOrWhiteSpace(loc) && File.Exists(Path.Combine(loc, "RL Career Hub.exe")))
                            return loc;

                        var icon = sk?.GetValue("DisplayIcon")?.ToString()?.Split(',')[0].Trim('"');
                        if (!string.IsNullOrWhiteSpace(icon) && File.Exists(icon))
                        {
                            var dir = Path.GetDirectoryName(icon);
                            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "RL Career Hub.exe")))
                                return dir;
                        }
                    }
                }
                catch { }
            }

            try
            {
                foreach (var p in Process.GetProcessesByName("RL Career Hub"))
                {
                    try
                    {
                        var exe = p.MainModule?.FileName;
                        var dir = !string.IsNullOrWhiteSpace(exe) ? Path.GetDirectoryName(exe) : null;
                        if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, "RL Career Hub.exe")))
                            return dir;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        return defaultDir;
    }

    private async Task<BakkesReleaseInfo?> FetchLatestBakkesModReleaseAsync()
    {
        if (!Paths.CheckOnline) return null;
        try
        {
            using var resp = await ApiHttp.GetAsync(BakkesModGitHubApi).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

            int? bmVer = null;
            var vm = Regex.Match(body, @"bakkesmod_version:\s*(\d+)");
            if (vm.Success && int.TryParse(vm.Groups[1].Value, out var v)) bmVer = v;

            var builds = new List<string>();
            var em = Regex.Match(body, @"egsbuildids:\s*'([^']+)'");
            if (em.Success)
                builds.AddRange(em.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

            var assets = new Dictionary<string, AssetInfo>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    var aname = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var aurl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    long? asize = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : null;
                    string? digest = a.TryGetProperty("digest", out var dg) ? dg.GetString() : null;
                    if (!string.IsNullOrEmpty(aname) && !string.IsNullOrEmpty(aurl))
                        assets[aname] = new AssetInfo(aname, aurl, asize, digest);
                }
            }

            return new BakkesReleaseInfo { Tag = tag, BmVersion = bmVer, EgsBuilds = builds, Assets = assets };
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // 8 Read-Only Diagnostic Checks
    // ------------------------------------------------------------------
    public CheckResult CheckRocketLeagueAndLauncher()
    {
        string? rlExe = null;
        var launcherType = "Unknown";
        var buildId = "";

        // 1) Epic Games Launcher v2 (eglv2 installations.jsonl)
        if (File.Exists(Paths.Eglv2Installations))
        {
            try
            {
                string? lastDir = null;
                string? lastVer = null;
                foreach (var raw in File.ReadLines(Paths.Eglv2Installations))
                {
                    var line = raw.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var obj = doc.RootElement;
                        var artifact = obj.TryGetProperty("artifactId", out var a) ? a.GetString() ?? "" : "";
                        var dir = obj.TryGetProperty("dir", out var d) ? d.GetString() ?? "" : "";
                        if (artifact.Equals("Sugar", StringComparison.OrdinalIgnoreCase) ||
                            dir.EndsWith("rocketleague", StringComparison.OrdinalIgnoreCase))
                        {
                            lastDir = dir;
                            lastVer = obj.TryGetProperty("version", out var v) ? v.GetString() ?? "" : "";
                        }
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(lastDir))
                {
                    var cand = Path.Combine(lastDir, "Binaries", "Win64", "RocketLeague.exe");
                    if (File.Exists(cand))
                    {
                        rlExe = cand;
                        launcherType = "Epic Games Launcher v2 (eglv2)";
                        buildId = lastVer ?? "";
                    }
                }
            }
            catch { }
        }

        // 2) Fallback: LauncherInstalled.dat
        if (rlExe == null && File.Exists(Paths.EpicLauncherInstalledDat))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Paths.EpicLauncherInstalledDat));
                if (doc.RootElement.TryGetProperty("InstallationList", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        var appName = item.TryGetProperty("AppName", out var an) ? an.GetString() ?? "" : "";
                        var artId = item.TryGetProperty("ArtifactId", out var ai) ? ai.GetString() ?? "" : "";
                        if (appName == "Sugar" || artId == "Sugar")
                        {
                            var loc = item.TryGetProperty("InstallLocation", out var il) ? il.GetString() ?? "" : "";
                            var cand = Path.Combine(loc, "Binaries", "Win64", "RocketLeague.exe");
                            if (File.Exists(cand))
                            {
                                rlExe = cand;
                                launcherType = "Epic Games (LauncherInstalled.dat)";
                                buildId = item.TryGetProperty("AppVersion", out var av) ? av.GetString() ?? "" : "";
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 3) Fallback: Legacy Epic Manifests
        if (rlExe == null && Directory.Exists(Paths.EpicLegacyManifests))
        {
            foreach (var mf in Directory.EnumerateFiles(Paths.EpicLegacyManifests, "*.item"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(mf));
                    var root = doc.RootElement;
                    var folder = root.TryGetProperty("MandatoryAppFolderName", out var f) ? f.GetString() ?? "" : "";
                    if (folder.Equals("rocketleague", StringComparison.OrdinalIgnoreCase))
                    {
                        var loc = root.TryGetProperty("InstallLocation", out var il) ? il.GetString() ?? "" : "";
                        var cand = Path.Combine(loc, "Binaries", "Win64", "RocketLeague.exe");
                        if (File.Exists(cand))
                        {
                            rlExe = cand;
                            launcherType = "Epic Games (Legacy v1)";
                            buildId = root.TryGetProperty("AppVersionString", out var av) ? av.GetString() ?? "" : "";
                            break;
                        }
                    }
                }
                catch { }
            }
        }

        // 4) Fallback: Custom Steam Libraries (Registry + libraryfolders.vdf + appmanifest_252950.acf)
        if (rlExe == null)
        {
            foreach (var lib in DiscoverSteamLibraryRoots())
            {
                var installSub = "rocketleague";
                var steamBuild = "";
                var acfPath = Path.Combine(lib, "steamapps", "appmanifest_252950.acf");
                if (File.Exists(acfPath))
                {
                    try
                    {
                        var acf = File.ReadAllText(acfPath);
                        var mDir = Regex.Match(acf, @"""installdir""\s+""([^""]+)""", RegexOptions.IgnoreCase);
                        if (mDir.Success) installSub = mDir.Groups[1].Value;
                        var mBuild = Regex.Match(acf, @"""buildid""\s+""([^""]+)""", RegexOptions.IgnoreCase);
                        if (mBuild.Success) steamBuild = mBuild.Groups[1].Value;
                    }
                    catch { }
                }

                var cand = Path.Combine(lib, "steamapps", "common", installSub, "Binaries", "Win64", "RocketLeague.exe");
                if (File.Exists(cand))
                {
                    rlExe = cand;
                    launcherType = "Steam";
                    buildId = steamBuild;
                    break;
                }
            }
        }

        // 5) Final fallback: Default Epic path
        if (rlExe == null)
        {
            var epicDefault = Path.Combine(Paths.ProgramFiles, "Epic Games", "rocketleague", "Binaries", "Win64", "RocketLeague.exe");
            if (File.Exists(epicDefault))
            {
                rlExe = epicDefault;
                launcherType = "Epic Games (Default Path)";
            }
        }

        _rlExe = rlExe;
        _launcherType = launcherType;
        _rlBuildId = buildId;

        if (rlExe != null)
        {
            var details = $"Path: {rlExe}\nLauncher: {launcherType}" + (string.IsNullOrEmpty(buildId) ? "" : $"\nBuild ID: {buildId}");
            var verSuffix = string.IsNullOrEmpty(buildId) ? "" : $" ({buildId})";
            return new CheckResult
            {
                Id = "rocket_league",
                Status = CheckStatus.Ok,
                TitleEn = "Rocket League & Launcher Detection",
                TitleFr = "Détection de Rocket League et du lanceur",
                TitleAr = "لعبة Rocket League ولانشر التشغيل",
                SummaryEn = $"Found via {launcherType}{verSuffix}",
                SummaryFr = $"Trouvé via {launcherType}{verSuffix}",
                SummaryAr = $"تم العثور على اللعبة عبر {launcherType}{verSuffix}",
                Details = details
            };
        }

        return new CheckResult
        {
            Id = "rocket_league",
            Status = CheckStatus.Error,
            TitleEn = "Rocket League & Launcher Detection",
            TitleFr = "Détection de Rocket League et du lanceur",
            TitleAr = "لعبة Rocket League ولانشر التشغيل",
            SummaryEn = "Could not locate RocketLeague.exe automatically.",
            SummaryFr = "Impossible de localiser RocketLeague.exe automatiquement.",
            SummaryAr = "تعذر العثور على ملف RocketLeague.exe تلقائياً.",
            Details = "Checked Epic eglv2, LauncherInstalled.dat, legacy manifests, and Steam libraries (including custom libraryfolders.vdf)."
        };
    }

    public async Task<CheckResult> CheckBakkesModVersionAndPathAsync()
    {
        var bmData = Paths.BakkesModData;
        var versionFile = Path.Combine(bmData, "version.txt");
        int? installedVer = null;
        if (File.Exists(versionFile))
        {
            try
            {
                var txt = File.ReadAllText(versionFile).Trim();
                if (int.TryParse(txt, out var parsed)) installedVer = parsed;
            }
            catch { }
        }

        var regPath = ReadRegValue(RegistryHive.CurrentUser, @"Software\BakkesMod", "InstallPath", Paths.BakkesModProgramDir)?.ToString()
                      ?? Paths.BakkesModProgramDir;
        var bmExe = Path.Combine(regPath, "BakkesMod.exe");
        if (!File.Exists(bmExe))
        {
            var fallback = Path.Combine(Paths.BakkesModProgramDir, "BakkesMod.exe");
            if (File.Exists(fallback)) bmExe = fallback;
        }
        _resolvedBmExeDir = File.Exists(bmExe) ? Path.GetDirectoryName(bmExe) : Paths.BakkesModProgramDir;

        var dupExe = Path.Combine(Paths.RoamingAppData, "bakkesmod", "BakkesMod.exe");
        var hasDuplicate = File.Exists(dupExe) && File.Exists(bmExe) &&
                           !Path.GetFullPath(dupExe).Equals(Path.GetFullPath(bmExe), StringComparison.OrdinalIgnoreCase);

        var isEglv2 = _launcherType.Contains("eglv2", StringComparison.OrdinalIgnoreCase);
        var supportsEglv2 = File.Exists(bmExe) && ExeSupportsEglv2(bmExe);
        var latestRel = await FetchLatestBakkesModReleaseAsync().ConfigureAwait(false);

        _latestBmRelease = latestRel;
        _bmSupportsEglv2 = supportsEglv2;

        if (!File.Exists(bmExe) || !Directory.Exists(bmData))
        {
            return new CheckResult
            {
                Id = "bakkesmod_install",
                Status = CheckStatus.Error,
                TitleEn = "BakkesMod Installation & eglv2 Support",
                TitleFr = "Installation de BakkesMod et support eglv2",
                TitleAr = "تثبيت BakkesMod ودعم لانشر إيبك الجديد",
                SummaryEn = "BakkesMod is not installed or its data folder is missing.",
                SummaryFr = "BakkesMod n'est pas installé ou son dossier de données est introuvable.",
                SummaryAr = "BakkesMod غير مثبّت أو مجلد بياناته مفقود.",
                Details = $"Expected exe: {bmExe}\nExpected data: {bmData}"
            };
        }

        var issuesEn = new List<string>();
        var issuesFr = new List<string>();
        var issuesAr = new List<string>();

        if (isEglv2 && !supportsEglv2)
        {
            issuesEn.Add("Old BakkesMod.exe does NOT support Epic Launcher v2 (eglv2) — causes 'Mod is out of date' loop!");
            issuesFr.Add("Ancien BakkesMod.exe incompatible avec Epic Launcher v2 (eglv2) — provoque l'erreur 'Mod is out of date' !");
            issuesAr.Add("ملف BakkesMod.exe قديم ولا يدعم لانشر إيبك الجديد (eglv2) — يسبب رسالة 'Mod is out of date'!");
        }

        if (latestRel?.BmVersion is int latestV && installedVer is int curV && curV < latestV)
        {
            issuesEn.Add($"BakkesMod data is outdated (v{curV}, latest is v{latestV}).");
            issuesFr.Add($"Les données BakkesMod sont obsolètes (v{curV}, dernière : v{latestV}).");
            issuesAr.Add($"نسخة BakkesMod قديمة (v{curV} والأحدث v{latestV}).");
        }

        if (hasDuplicate)
        {
            issuesEn.Add("Duplicate BakkesMod.exe detected in AppData; unifying to one path prevents old-version fallbacks.");
            issuesFr.Add("Doublon BakkesMod.exe détecté dans AppData ; l'unification évite les retours vers une ancienne version.");
            issuesAr.Add("يوجد ملف BakkesMod.exe مكرر في AppData؛ توحيد المسار يمنع الرجوع للنسخة القديمة.");
        }

        var details = $"Executable: {bmExe}\nData Version: v{installedVer?.ToString() ?? "?"}\nSupports Epic eglv2: {supportsEglv2}\nRegistry InstallPath: {regPath}";
        if (!string.IsNullOrEmpty(latestRel?.Tag))
            details += $"\nLatest Official Release: {latestRel.Tag} (BM v{latestRel.BmVersion})";

        if (issuesEn.Count > 0)
        {
            var isErr = (isEglv2 && !supportsEglv2) || (latestRel?.BmVersion is int lv && (installedVer ?? 0) < lv);
            return new CheckResult
            {
                Id = "bakkesmod_install",
                Status = isErr ? CheckStatus.Error : CheckStatus.Warn,
                TitleEn = "BakkesMod Installation & eglv2 Support",
                TitleFr = "Installation de BakkesMod et support eglv2",
                TitleAr = "تثبيت BakkesMod ودعم لانشر إيبك الجديد",
                SummaryEn = string.Join(" ", issuesEn),
                SummaryFr = string.Join(" ", issuesFr),
                SummaryAr = string.Join(" ", issuesAr),
                Details = details,
                Fixable = true,
                FixLabelEn = "Update BakkesMod",
                FixLabelFr = "Mettre à jour",
                FixLabelAr = "تحديث BakkesMod"
            };
        }

        return new CheckResult
        {
            Id = "bakkesmod_install",
            Status = CheckStatus.Ok,
            TitleEn = "BakkesMod Installation & eglv2 Support",
            TitleFr = "Installation de BakkesMod et support eglv2",
            TitleAr = "تثبيت BakkesMod ودعم لانشر إيبك الجديد",
            SummaryEn = $"BakkesMod v{installedVer} is up to date and supports Epic eglv2.",
            SummaryFr = $"BakkesMod v{installedVer} est à jour et compatible avec Epic eglv2.",
            SummaryAr = $"BakkesMod (نسخة v{installedVer}) محدّث ويدعم لانشر إيبك الجديد بالكامل.",
            Details = details
        };
    }

    public CheckResult CheckCareerPluginAndRcon()
    {
        _resolvedHubDir ??= ResolveHubInstallDir();
        var bmData = Paths.BakkesModData;
        var targetDll = Path.Combine(bmData, "plugins", "rlcareermode.dll");
        var sourceDll = Path.Combine(_resolvedHubDir, "resources", "plugin", "bin", "rlcareermode.dll");
        var pluginsCfg = Path.Combine(bmData, "cfg", "plugins.cfg");
        var configCfg = Path.Combine(bmData, "cfg", "config.cfg");

        var problemsEn = new List<string>();
        var problemsFr = new List<string>();
        var problemsAr = new List<string>();

        if (!File.Exists(targetDll))
        {
            problemsEn.Add("rlcareermode.dll is missing from BakkesMod plugins.");
            problemsFr.Add("rlcareermode.dll est manquant dans les plugins BakkesMod.");
            problemsAr.Add("إضافة rlcareermode.dll غير موجودة في مجلد BakkesMod.");
        }
        else if (File.Exists(sourceDll) && new FileInfo(targetDll).Length != new FileInfo(sourceDll).Length)
        {
            problemsEn.Add("rlcareermode.dll does not match installed RL Career Hub version.");
            problemsFr.Add("rlcareermode.dll ne correspond pas à la version installée de RL Career Hub.");
            problemsAr.Add("ملف rlcareermode.dll لا يطابق نسخة RL Career Hub المثبّتة.");
        }

        var pluginLoaded = false;
        if (File.Exists(pluginsCfg))
        {
            try
            {
                var content = File.ReadAllText(pluginsCfg);
                pluginLoaded = Regex.IsMatch(content, @"^\s*plugin\s+load\s+rlcareermode\b", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            }
            catch { }
        }
        if (!pluginLoaded)
        {
            problemsEn.Add("plugins.cfg is missing 'plugin load rlcareermode'.");
            problemsFr.Add("'plugin load rlcareermode' manque dans plugins.cfg.");
            problemsAr.Add("سطر 'plugin load rlcareermode' ناقص من ملف plugins.cfg.");
        }

        var rconOk = false;
        var rconPort = "unknown";
        if (File.Exists(configCfg))
        {
            try
            {
                var cfgTxt = File.ReadAllText(configCfg);
                rconOk = Regex.IsMatch(cfgTxt, @"^\s*rcon_enabled\s+""?1""?", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                var m = Regex.Match(cfgTxt, @"^\s*rcon_port\s+""?(\d+)""?", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                if (m.Success) rconPort = m.Groups[1].Value;
            }
            catch { }
        }
        if (!rconOk)
        {
            problemsEn.Add("RCON is disabled in BakkesMod config.cfg (required for result tracking).");
            problemsFr.Add("RCON est désactivé dans config.cfg (requis pour le suivi des matchs).");
            problemsAr.Add("خيار RCON معطّل في config.cfg (ضروري لتتبع نتائج المباريات).");
        }

        var details = $"Plugin DLL exists: {File.Exists(targetDll)}\nRegistered in plugins.cfg: {pluginLoaded}\nRCON Enabled: {rconOk} (Port: {rconPort})";

        if (problemsEn.Count > 0)
        {
            return new CheckResult
            {
                Id = "career_plugin",
                Status = CheckStatus.Error,
                TitleEn = "RL Career Plugin & RCON Link",
                TitleFr = "Plugin RL Career et liaison RCON",
                TitleAr = "إضافة RL Career وربط RCON",
                SummaryEn = string.Join(" ", problemsEn),
                SummaryFr = string.Join(" ", problemsFr),
                SummaryAr = string.Join(" ", problemsAr),
                Details = details,
                Fixable = true,
                FixLabelEn = "Repair Plugin & RCON",
                FixLabelFr = "Réparer Plugin & RCON",
                FixLabelAr = "إصلاح الإضافة و RCON"
            };
        }

        return new CheckResult
        {
            Id = "career_plugin",
            Status = CheckStatus.Ok,
            TitleEn = "RL Career Plugin & RCON Link",
            TitleFr = "Plugin RL Career et liaison RCON",
            TitleAr = "إضافة RL Career وربط RCON",
            SummaryEn = $"rlcareermode.dll installed, autoloaded, and RCON active on port {rconPort}.",
            SummaryFr = $"rlcareermode.dll installé, chargé automatiquement et RCON actif sur le port {rconPort}.",
            SummaryAr = $"إضافة rlcareermode.dll مثبّتة ومفعّلة وربط RCON شغال على المنفذ {rconPort}.",
            Details = details
        };
    }

    public CheckResult CheckProcessAndPortConflicts()
    {
        var allProcs = Process.GetProcesses();
        bool rlRunning = false;
        var legacyList = new List<ConflictingProcessInfo>();
        var orphanServers = new List<ConflictingProcessInfo>();
        var oldBmList = new List<ConflictingProcessInfo>();

        foreach (var p in allProcs)
        {
            try
            {
                var n = p.ProcessName.ToLowerInvariant();
                if (n == "rocketleague")
                {
                    rlRunning = true;
                }
                else if (n is "rlbotguilauncher" or "rlbotgui" or "rlbot")
                {
                    string? exe = null;
                    try { exe = p.MainModule?.FileName; } catch { }
                    legacyList.Add(new ConflictingProcessInfo(p.Id, p.ProcessName, p.StartTime.ToUniversalTime(), exe, "legacy_rlbot"));
                }
                else if (n == "rlbotserver")
                {
                    string? exe = null;
                    try { exe = p.MainModule?.FileName; } catch { }
                    orphanServers.Add(new ConflictingProcessInfo(p.Id, p.ProcessName, p.StartTime.ToUniversalTime(), exe, "orphan_server"));
                }
                else if (n == "bakkesmod")
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path) && !ExeSupportsEglv2(path))
                            oldBmList.Add(new ConflictingProcessInfo(p.Id, p.ProcessName, p.StartTime.ToUniversalTime(), path, "old_bakkesmod"));
                    }
                    catch { }
                }
            }
            catch { }
            finally { p.Dispose(); }
        }

        if (rlRunning) orphanServers.Clear();
        var portBusy = IsPortListening(RlBotPort);

        var issuesEn = new List<string>();
        var issuesFr = new List<string>();
        var issuesAr = new List<string>();

        if (legacyList.Count > 0)
        {
            issuesEn.Add($"Legacy RLBotGUI is running ({legacyList.Count} process) — can conflict with RL Career Hub.");
            issuesFr.Add($"L'ancien RLBotGUI est actif ({legacyList.Count} processus) — risque de conflit avec RL Career Hub.");
            issuesAr.Add($"برنامج RLBotGUI القديم مفتوح ({legacyList.Count} عملية) — قد يتعارض مع RL Career Hub.");
        }
        if (orphanServers.Count > 0)
        {
            issuesEn.Add("Orphaned RLBotServer.exe running without Rocket League — can block new matches.");
            issuesFr.Add("RLBotServer.exe bloqué en arrière-plan sans Rocket League — peut empêcher le lancement des matchs.");
            issuesAr.Add("خادم RLBotServer.exe عالق بالخلفية بدون لعبة — قد يمنع بدء المباراة.");
        }
        if (oldBmList.Count > 0)
        {
            issuesEn.Add("An outdated BakkesMod.exe process is currently running.");
            issuesFr.Add("Une ancienne version de BakkesMod.exe tourne actuellement en arrière-plan.");
            issuesAr.Add("نسخة قديمة من BakkesMod.exe شغالة حالياً بالخلفية.");
        }
        if (portBusy && !rlRunning && orphanServers.Count == 0)
        {
            issuesEn.Add($"Port {RlBotPort} is occupied while Rocket League is closed.");
            issuesFr.Add($"Le port {RlBotPort} est occupé alors que Rocket League est fermé.");
            issuesAr.Add($"المنفذ {RlBotPort} محجوز رغم أن اللعبة مغلقة.");
        }

        _conflictingProcs = legacyList.Concat(orphanServers).Concat(oldBmList).ToList();

        var details = $"Rocket League running: {rlRunning}\nPort {RlBotPort} listening: {portBusy}\nLegacy RLBotGUI procs: {legacyList.Count} | Orphaned RLBotServer: {orphanServers.Count}";

        if (issuesEn.Count > 0)
        {
            return new CheckResult
            {
                Id = "process_conflicts",
                Status = CheckStatus.Warn,
                TitleEn = "Conflicting Processes & Port 23234",
                TitleFr = "Conflits de processus et port 23234",
                TitleAr = "تعارض العمليات ومنفذ البوتات 23234",
                SummaryEn = string.Join(" ", issuesEn),
                SummaryFr = string.Join(" ", issuesFr),
                SummaryAr = string.Join(" ", issuesAr),
                Details = details,
                Fixable = _conflictingProcs.Count > 0,
                FixLabelEn = "Stop Conflicts",
                FixLabelFr = "Arrêter les conflits",
                FixLabelAr = "إغلاق المتعارضة"
            };
        }

        return new CheckResult
        {
            Id = "process_conflicts",
            Status = CheckStatus.Ok,
            TitleEn = "Conflicting Processes & Port 23234",
            TitleFr = "Conflits de processus et port 23234",
            TitleAr = "تعارض العمليات ومنفذ البوتات 23234",
            SummaryEn = "No conflicting RLBot/BakkesMod processes detected.",
            SummaryFr = "Aucun processus RLBot ou BakkesMod en conflit détecté.",
            SummaryAr = "لا توجد أي عمليات متعارضة أو منافذ عالقة.",
            Details = details
        };
    }

    public CheckResult CheckBakkesModInjectionSettings()
    {
        var timeoutObj = ReadRegValue(RegistryHive.CurrentUser, @"Software\BakkesMod", "InjectionTimeout", 2500);
        var safeObj = ReadRegValue(RegistryHive.CurrentUser, @"Software\BakkesMod", "EnableSafeMode", 1);

        int timeout = timeoutObj is int ti ? ti : 2500;
        int safeMode = safeObj is int si ? si : 1;

        var issuesEn = new List<string>();
        var issuesFr = new List<string>();
        var issuesAr = new List<string>();

        if (timeout < 2500 || timeout > 12000)
        {
            issuesEn.Add($"InjectionTimeout ({timeout}ms) is outside the recommended 3000–8000ms range.");
            issuesFr.Add($"InjectionTimeout ({timeout} ms) est hors de la plage recommandée (3000–8000 ms).");
            issuesAr.Add($"وقت الحقن InjectionTimeout ({timeout}ms) خارج النطاق المثالي (3000–8000ms).");
        }
        if (_bmSupportsEglv2 && safeMode == 0)
        {
            issuesEn.Add("Safe Mode is disabled; enabling it protects against crashes after game patches.");
            issuesFr.Add("Le mode sans échec (Safe Mode) est désactivé ; l'activer évite les crashs après mise à jour.");
            issuesAr.Add("الوضع الآمن Safe Mode معطّل؛ يُفضل تفعيله لحماية اللعبة بعد التحديثات.");
        }

        var details = $"InjectionTimeout: {timeout} ms\nEnableSafeMode: {safeMode}";
        if (issuesEn.Count > 0)
        {
            return new CheckResult
            {
                Id = "injection_settings",
                Status = CheckStatus.Warn,
                TitleEn = "BakkesMod Injection Tuning",
                TitleFr = "Réglages d'injection BakkesMod",
                TitleAr = "إعدادات توقيت الحقن والوضع الآمن",
                SummaryEn = string.Join(" ", issuesEn),
                SummaryFr = string.Join(" ", issuesFr),
                SummaryAr = string.Join(" ", issuesAr),
                Details = details,
                Fixable = true,
                FixLabelEn = "Apply Recommended",
                FixLabelFr = "Appliquer",
                FixLabelAr = "تطبيق المثالي"
            };
        }

        return new CheckResult
        {
            Id = "injection_settings",
            Status = CheckStatus.Ok,
            TitleEn = "BakkesMod Injection Tuning",
            TitleFr = "Réglages d'injection BakkesMod",
            TitleAr = "إعدادات توقيت الحقن والوضع الآمن",
            SummaryEn = $"InjectionTimeout={timeout}ms, SafeMode={(safeMode != 0 ? "ON" : "OFF")}.",
            SummaryFr = $"Délai d'injection = {timeout} ms, SafeMode = {(safeMode != 0 ? "Activé" : "Désactivé")}.",
            SummaryAr = $"توقيت الحقن مضبوط ({timeout}ms) والوضع الآمن {(safeMode != 0 ? "مفعّل" : "معطّل")}.",
            Details = details
        };
    }

    public CheckResult CheckVcRedist()
    {
        string? found = null;
        if (!Paths.UseRealRegistry)
        {
            found = "Simulated VC++ 2022 x64 (Test Mode)";
        }
        else
        {
            var roots = new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (var sub in roots)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                    using var key = baseKey.OpenSubKey(sub);
                    if (key == null) continue;
                    foreach (var name in key.GetSubKeyNames())
                    {
                        using var sk = key.OpenSubKey(name);
                        var display = sk?.GetValue("DisplayName")?.ToString();
                        if (display != null && Regex.IsMatch(display, @"Visual C\+\+.*(2015|2017|2019|2022|v14).*x64", RegexOptions.IgnoreCase))
                        {
                            var ver = sk?.GetValue("DisplayVersion")?.ToString();
                            found = string.IsNullOrEmpty(ver) ? display : $"{display} ({ver})";
                            break;
                        }
                    }
                }
                catch { }
                if (found != null) break;
            }
        }

        if (found != null)
        {
            return new CheckResult
            {
                Id = "vc_redist",
                Status = CheckStatus.Ok,
                TitleEn = "Visual C++ x64 Runtime",
                TitleFr = "Runtime Visual C++ x64",
                TitleAr = "حزمة التشغيل Visual C++ x64",
                SummaryEn = "Microsoft Visual C++ x64 Redistributable is installed.",
                SummaryFr = "Microsoft Visual C++ x64 Redistributable est installé.",
                SummaryAr = "حزمة Microsoft Visual C++ x64 مثبّتة وسليمة.",
                Details = found
            };
        }

        return new CheckResult
        {
            Id = "vc_redist",
            Status = CheckStatus.Error,
            TitleEn = "Visual C++ x64 Runtime",
            TitleFr = "Runtime Visual C++ x64",
            TitleAr = "حزمة التشغيل Visual C++ x64",
            SummaryEn = "Missing vc_redist.x64 — BakkesMod injection will fail without it!",
            SummaryFr = "vc_redist.x64 manquant — l'injection BakkesMod échouera sans ce composant !",
            SummaryAr = "حزمة vc_redist.x64 ناقصة — حقن BakkesMod سيفشل بدونها!",
            Details = $"Official Microsoft download: {VcRedistUrl}",
            Fixable = true,
            FixLabelEn = "Download",
            FixLabelFr = "Télécharger",
            FixLabelAr = "تحميل رسمي"
        };
    }

    public CheckResult CheckRamAndPlugins()
    {
        var ramGb = GetTotalRamGb();
        var warningsEn = new List<string>();
        var warningsFr = new List<string>();
        var warningsAr = new List<string>();

        var kickoffFile = Path.Combine(Paths.HubDataDir, "kickoff.json");
        var botSystem = "";
        if (File.Exists(kickoffFile))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(kickoffFile));
                if (doc.RootElement.TryGetProperty("settings", out var s) &&
                    s.ValueKind == JsonValueKind.Object &&
                    s.TryGetProperty("botSystem", out var bs))
                {
                    botSystem = bs.GetString() ?? "";
                }
            }
            catch { }
        }

        if (ramGb > 0 && ramGb <= 16.5 && botSystem.Equals("switching", StringComparison.OrdinalIgnoreCase))
        {
            warningsEn.Add($"System has {ramGb} GB RAM with Bots V3 ('switching') enabled — V2 is recommended for smoother 3v3.");
            warningsFr.Add($"RAM de {ramGb} Go avec Bots V3 activé — le mode V2 est recommandé pour plus de fluidité en 3v3.");
            warningsAr.Add($"رام جهازك {ramGb} GB مع تفعيل خيار البوتات الثقيل (V3) — يُنصح باستخدام V2 لأداء أسرع في 3v3.");
        }

        var foundRisky = new List<string>();
        var pluginsCfg = Path.Combine(Paths.BakkesModData, "cfg", "plugins.cfg");
        if (File.Exists(pluginsCfg))
        {
            try
            {
                var txt = File.ReadAllText(pluginsCfg);
                foreach (var pname in RiskyPlugins.Keys)
                {
                    if (Regex.IsMatch(txt, $@"^\s*plugin\s+load\s+{Regex.Escape(pname)}\b", RegexOptions.IgnoreCase | RegexOptions.Multiline))
                        foundRisky.Add(pname);
                }
            }
            catch { }
        }

        _riskyPluginsFound = foundRisky;
        if (foundRisky.Count > 0)
        {
            var plist = string.Join(", ", foundRisky);
            warningsEn.Add($"Potentially conflicting BakkesMod plugins enabled: {plist}.");
            warningsFr.Add($"Plugins BakkesMod potentiellement incompatibles actifs : {plist}.");
            warningsAr.Add($"توجد إضافات BakkesMod قد تتعارض مع البوتات: {plist}.");
        }

        var details = $"Total Physical RAM: {ramGb} GB\nKickoff Bot System: {(string.IsNullOrEmpty(botSystem) ? "N/A" : botSystem)}\nFlagged Plugins: {(foundRisky.Count > 0 ? string.Join(", ", foundRisky) : "None")}";

        if (warningsEn.Count > 0)
        {
            return new CheckResult
            {
                Id = "ram_plugins",
                Status = CheckStatus.Warn,
                TitleEn = "System RAM & Plugin Compatibility",
                TitleFr = "RAM système et compatibilité des plugins",
                TitleAr = "فحص الرام وتوافق إضافات BakkesMod",
                SummaryEn = string.Join(" ", warningsEn),
                SummaryFr = string.Join(" ", warningsFr),
                SummaryAr = string.Join(" ", warningsAr),
                Details = details,
                Fixable = foundRisky.Count > 0,
                FixLabelEn = "Disable Plugins",
                FixLabelFr = "Désactiver",
                FixLabelAr = "تعطيل الإضافات"
            };
        }

        return new CheckResult
        {
            Id = "ram_plugins",
            Status = CheckStatus.Ok,
            TitleEn = "System RAM & Plugin Compatibility",
            TitleFr = "RAM système et compatibilité des plugins",
            TitleAr = "فحص الرام وتوافق إضافات BakkesMod",
            SummaryEn = $"RAM ({ramGb} GB) and BakkesMod plugins look clean for RL Career.",
            SummaryFr = $"RAM ({ramGb} Go) et plugins BakkesMod parfaitement compatibles avec RL Career.",
            SummaryAr = $"الرام ({ramGb} GB) وإضافات BakkesMod بحالة ممتازة للتشغيل.",
            Details = details
        };
    }

    public CheckResult CheckHubAndBotsIntegrity()
    {
        var hubDir = ResolveHubInstallDir();
        _resolvedHubDir = hubDir;

        var hubExe = Path.Combine(hubDir, "RL Career Hub.exe");
        var serverExe = Path.Combine(hubDir, "resources", "rlbot", "core", "RLBotServer.exe");
        var rlbotData = Path.Combine(Paths.HubDataDir, "rlbot");
        var savesDir = Path.Combine(Paths.HubDataDir, "saves");
        var worldsDir = Path.Combine(Paths.HubDataDir, "worlds");

        var nextoReady = File.Exists(Path.Combine(rlbotData, "ready.json"));
        var rippleReady = File.Exists(Path.Combine(rlbotData, "ripple-ready.json"));
        var saveCount = Directory.Exists(savesDir) ? Directory.GetFileSystemEntries(savesDir).Length : 0;
        var worldCount = Directory.Exists(worldsDir) ? Directory.GetFileSystemEntries(worldsDir).Length : 0;

        var details = $"Hub Folder: {hubDir}\nHub Exe: {File.Exists(hubExe)}\nRLBotServer v5: {File.Exists(serverExe)}\nCommunity Bots (Nexto) Ready: {nextoReady}\nUltimate Bots (Ripple SSL) Ready: {rippleReady}\nCareer Saves: {saveCount} | Custom Worlds: {worldCount}";

        if (!File.Exists(hubExe) || !File.Exists(serverExe))
        {
            return new CheckResult
            {
                Id = "hub_integrity",
                Status = CheckStatus.Error,
                TitleEn = "RL Career Hub & Bots Integrity",
                TitleFr = "Intégrité de RL Career Hub et des bots",
                TitleAr = "سلامة ملفات RL Career Hub والبوتات",
                SummaryEn = "RL Career Hub installation or RLBotServer.exe is missing.",
                SummaryFr = "L'installation de RL Career Hub ou RLBotServer.exe est introuvable.",
                SummaryAr = "تثبيت RL Career Hub أو ملف RLBotServer.exe مفقود.",
                Details = details
            };
        }

        if (!nextoReady)
        {
            return new CheckResult
            {
                Id = "hub_integrity",
                Status = CheckStatus.Warn,
                TitleEn = "RL Career Hub & Bots Integrity",
                TitleFr = "Intégrité de RL Career Hub et des bots",
                TitleAr = "سلامة ملفات RL Career Hub والبوتات",
                SummaryEn = "Community bots (Nexto) are not installed yet — click 'Install Community Bots' inside the Hub.",
                SummaryFr = "Les bots communautaires (Nexto) ne sont pas encore installés — cliquez sur 'Install Community Bots' dans le Hub.",
                SummaryAr = "حزمة بوتات المجتمع (Nexto) غير محمّلة بعد — اضغط 'Install Community Bots' داخل البرنامج.",
                Details = details
            };
        }

        var botEn = rippleReady ? "Nexto + Ripple SSL ready" : "Nexto ready (Ripple downloads on Ultimate)";
        var botFr = rippleReady ? "Nexto + Ripple SSL prêts" : "Nexto prêt (Ripple se télécharge en Ultimate)";
        var botAr = rippleReady ? "بوتات Nexto و Ripple (SSL) جاهزة" : "بوت Nexto جاهز (Ripple يتحمّل عند اختيار Ultimate)";

        return new CheckResult
        {
            Id = "hub_integrity",
            Status = CheckStatus.Ok,
            TitleEn = "RL Career Hub & Bots Integrity",
            TitleFr = "Intégrité de RL Career Hub et des bots",
            TitleAr = "سلامة ملفات RL Career Hub والبوتات",
            SummaryEn = $"Hub intact, {botEn}. Saves: {saveCount}.",
            SummaryFr = $"Hub intact, {botFr}. Sauvegardes : {saveCount}.",
            SummaryAr = $"ملفات المود سليمة، {botAr}. عدد الحفظ: {saveCount}.",
            Details = details
        };
    }

    public async Task<List<CheckResult>> RunAllChecksAsync()
    {
        _resolvedHubDir = ResolveHubInstallDir();
        var list = new List<CheckResult>
        {
            CheckRocketLeagueAndLauncher(),
            await CheckBakkesModVersionAndPathAsync().ConfigureAwait(false),
            CheckCareerPluginAndRcon(),
            CheckProcessAndPortConflicts(),
            CheckBakkesModInjectionSettings(),
            CheckVcRedist(),
            CheckRamAndPlugins(),
            CheckHubAndBotsIntegrity()
        };
        Results = list;
        return list;
    }

    // ------------------------------------------------------------------
    // Transactional Safe Auto-Fix Actions (Backup + Automatic Rollback)
    // ------------------------------------------------------------------
    public async Task<FixOutcome> FixIssueAsync(string checkId)
    {
        try
        {
            return checkId switch
            {
                "career_plugin" => FixCareerPluginAndRcon(),
                "process_conflicts" => FixProcessConflicts(),
                "injection_settings" => FixInjectionSettings(),
                "ram_plugins" => FixRiskyPlugins(),
                "vc_redist" => OpenVcRedistUrl(),
                "bakkesmod_install" => await FixBakkesModInstallAsync().ConfigureAwait(false),
                _ => new FixOutcome(checkId, false, $"No automatic fix registered for '{checkId}'.")
            };
        }
        catch (Exception ex)
        {
            return new FixOutcome(checkId, false, $"Unexpected error: {ex.Message}");
        }
    }

    private FixOutcome FixCareerPluginAndRcon()
    {
        if (IsRocketLeagueRunning())
            return new FixOutcome("career_plugin", false, "Rocket League is currently running. Close Rocket League first before updating plugin files.");

        var tx = new RepairTransaction(Paths.BackupRoot, "career_plugin", Paths.UseRealRegistry);
        try
        {
            var hubDir = _resolvedHubDir ?? ResolveHubInstallDir();
            var pluginsDir = Path.Combine(Paths.BakkesModData, "plugins");
            var cfgDir = Path.Combine(Paths.BakkesModData, "cfg");
            Directory.CreateDirectory(pluginsDir);
            Directory.CreateDirectory(cfgDir);

            var actions = new List<string>();
            var sourceDll = Path.Combine(hubDir, "resources", "plugin", "bin", "rlcareermode.dll");
            var targetDll = Path.Combine(pluginsDir, "rlcareermode.dll");

            if (File.Exists(sourceDll) && (!File.Exists(targetDll) || new FileInfo(targetDll).Length != new FileInfo(sourceDll).Length))
            {
                tx.BackupAndCopyFile(sourceDll, targetDll);
                actions.Add("Updated rlcareermode.dll (previous DLL backed up)");
            }

            var pluginsCfg = Path.Combine(cfgDir, "plugins.cfg");
            var existing = File.Exists(pluginsCfg) ? File.ReadAllText(pluginsCfg) : "";
            if (!Regex.IsMatch(existing, @"^\s*plugin\s+load\s+rlcareermode\b", RegexOptions.IgnoreCase | RegexOptions.Multiline))
            {
                var sep = string.IsNullOrEmpty(existing) || existing.EndsWith("\n") ? "" : "\n";
                tx.BackupAndWriteText(pluginsCfg, existing + sep + "plugin load rlcareermode\n");
                actions.Add("Added rlcareermode to plugins.cfg");
            }

            var configCfg = Path.Combine(cfgDir, "config.cfg");
            var cfgTxt = File.Exists(configCfg) ? File.ReadAllText(configCfg) : "";
            if (!Regex.IsMatch(cfgTxt, @"^\s*rcon_enabled\s+""?1""?", RegexOptions.IgnoreCase | RegexOptions.Multiline))
            {
                if (Regex.IsMatch(cfgTxt, @"^\s*rcon_enabled\b.*$", RegexOptions.IgnoreCase | RegexOptions.Multiline))
                {
                    cfgTxt = Regex.Replace(cfgTxt, @"^\s*rcon_enabled\b.*$", "rcon_enabled \"1\" //Enable the RCON plugin", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                }
                else
                {
                    var sep = string.IsNullOrEmpty(cfgTxt) || cfgTxt.EndsWith("\n") ? "" : "\n";
                    cfgTxt += sep + "rcon_enabled \"1\" //Enable the RCON plugin\n";
                }
                tx.BackupAndWriteText(configCfg, cfgTxt);
                actions.Add("Enabled rcon_enabled \"1\" in config.cfg");
            }

            tx.Commit();
            return new FixOutcome("career_plugin", true, actions.Count == 0 ? "Plugin & RCON are already configured properly." : string.Join("; ", actions));
        }
        catch (Exception ex)
        {
            var rbErrs = tx.Rollback();
            var rbNote = rbErrs.Count == 0 ? "All partial changes rolled back cleanly." : $"Rollback warnings: {string.Join("; ", rbErrs)}";
            return new FixOutcome("career_plugin", false, $"Repair failed ({ex.Message}). {rbNote}");
        }
    }

    /// <summary>
    /// Verifies that a live process matches the exact identity captured at scan time
    /// (name allowlist, start time within ±2s, executable path, and live Rocket League guard)
    /// to prevent terminating unrelated processes due to Windows PID reuse.
    /// </summary>
    public static bool VerifyProcessIdentity(
        ConflictingProcessInfo expected,
        string actualName,
        DateTime actualStartUtc,
        string? actualExePath,
        bool rocketLeagueCurrentlyRunning)
    {
        if (!AllowedKillProcessNames.Contains(actualName))
            return false;
        if (!actualName.Equals(expected.ProcessName, StringComparison.OrdinalIgnoreCase))
            return false;
        if (Math.Abs((actualStartUtc - expected.StartTimeUtc).TotalSeconds) > 2.0)
            return false;
        if (!string.IsNullOrEmpty(expected.ExePath) && !string.IsNullOrEmpty(actualExePath) &&
            !Path.GetFullPath(actualExePath).Equals(Path.GetFullPath(expected.ExePath), StringComparison.OrdinalIgnoreCase))
            return false;
        if (actualName.Equals("rlbotserver", StringComparison.OrdinalIgnoreCase) && rocketLeagueCurrentlyRunning)
            return false;
        if (actualName.Equals("bakkesmod", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrEmpty(actualExePath) && ExeSupportsEglv2(actualExePath))
            return false;
        return true;
    }

    private FixOutcome FixProcessConflicts()
    {
        if (_conflictingProcs.Count == 0)
            return new FixOutcome("process_conflicts", true, "No conflicting processes to stop.");

        bool rlRunningNow = IsRocketLeagueRunning();
        int stopped = 0;
        int skipped = 0;

        foreach (var expected in _conflictingProcs)
        {
            try
            {
                using var p = Process.GetProcessById(expected.Pid);
                if (p.HasExited) continue;

                string? liveExe = null;
                try { liveExe = p.MainModule?.FileName; } catch { }

                if (!VerifyProcessIdentity(expected, p.ProcessName, p.StartTime.ToUniversalTime(), liveExe, rlRunningNow))
                {
                    skipped++;
                    continue;
                }

                // Prefer graceful close first, fall back to Kill only if still running
                try { p.CloseMainWindow(); } catch { }
                if (!p.WaitForExit(1200))
                    p.Kill();
                p.WaitForExit(2000);
                stopped++;
            }
            catch
            {
                skipped++;
            }
        }

        var note = skipped > 0 ? $" ({skipped} skipped — already exited or changed identity)" : "";
        return new FixOutcome("process_conflicts", true, $"Stopped {stopped} verified conflicting process(es){note}.");
    }

    private FixOutcome FixInjectionSettings()
    {
        if (!Paths.UseRealRegistry)
            return new FixOutcome("injection_settings", true, "Simulated injection settings fix (test mode).");

        var tx = new RepairTransaction(Paths.BackupRoot, "injection_settings", Paths.UseRealRegistry);
        try
        {
            var ok1 = tx.BackupAndWriteRegistry(RegistryHive.CurrentUser, @"Software\BakkesMod", "InjectionTimeout", 3000, RegistryValueKind.DWord);
            var ok2 = tx.BackupAndWriteRegistry(RegistryHive.CurrentUser, @"Software\BakkesMod", "EnableSafeMode", 1, RegistryValueKind.DWord);
            if (!ok1 || !ok2)
                throw new InvalidOperationException("Failed to write one or more BakkesMod registry values.");

            tx.Commit();
            return new FixOutcome("injection_settings", true, "Set InjectionTimeout=3000ms and EnableSafeMode=1 (previous registry values backed up).");
        }
        catch (Exception ex)
        {
            tx.Rollback();
            return new FixOutcome("injection_settings", false, $"Registry update failed ({ex.Message}). Rolled back to previous values.");
        }
    }

    private FixOutcome FixRiskyPlugins()
    {
        var pluginsCfg = Path.Combine(Paths.BakkesModData, "cfg", "plugins.cfg");
        if (!File.Exists(pluginsCfg))
            return new FixOutcome("ram_plugins", false, "plugins.cfg not found.");
        if (_riskyPluginsFound.Count == 0)
            return new FixOutcome("ram_plugins", true, "No risky plugins active.");

        var tx = new RepairTransaction(Paths.BackupRoot, "ram_plugins", Paths.UseRealRegistry);
        try
        {
            var lines = File.ReadAllLines(pluginsCfg);
            var newLines = new List<string>(lines.Length);
            var disabled = new List<string>();

            foreach (var line in lines)
            {
                var matched = false;
                foreach (var pname in _riskyPluginsFound)
                {
                    if (Regex.IsMatch(line, $@"^\s*plugin\s+load\s+{Regex.Escape(pname)}\b", RegexOptions.IgnoreCase))
                    {
                        newLines.Add($"// [RLCareerDoctor disabled] {line}");
                        disabled.Add(pname);
                        matched = true;
                        break;
                    }
                }
                if (!matched) newLines.Add(line);
            }

            tx.BackupAndWriteText(pluginsCfg, string.Join("\n", newLines) + "\n");
            tx.Commit();
            return new FixOutcome("ram_plugins", true, $"Disabled {string.Join(", ", disabled)} in plugins.cfg (backup saved).");
        }
        catch (Exception ex)
        {
            tx.Rollback();
            return new FixOutcome("ram_plugins", false, $"Could not update plugins.cfg ({ex.Message}). Rolled back.");
        }
    }

    private static FixOutcome OpenVcRedistUrl()
    {
        try
        {
            Process.Start(new ProcessStartInfo(VcRedistUrl) { UseShellExecute = true });
            return new FixOutcome("vc_redist", true, $"Opened official Microsoft VC++ download: {VcRedistUrl}");
        }
        catch (Exception ex)
        {
            return new FixOutcome("vc_redist", false, $"Could not open URL: {ex.Message}");
        }
    }

    private async Task<FixOutcome> FixBakkesModInstallAsync()
    {
        if (IsRocketLeagueRunning())
            return new FixOutcome("bakkesmod_install", false, "Rocket League is currently running. Close Rocket League before updating BakkesMod.");

        var rel = _latestBmRelease ?? await FetchLatestBakkesModReleaseAsync().ConfigureAwait(false);
        if (rel == null || rel.Assets.Count == 0)
            return new FixOutcome("bakkesmod_install", false, "Could not reach official BakkesMod GitHub release.");

        var tmpDir = Path.Combine(Paths.BackupRoot, $"tmp_bm_update_{Guid.NewGuid():N}");
        var stagedDataDir = Path.Combine(tmpDir, "staged_data");
        Directory.CreateDirectory(tmpDir);

        var tx = new RepairTransaction(Paths.BackupRoot, "bakkesmod_update", Paths.UseRealRegistry);
        var actions = new List<string>();

        try
        {
            string? downloadedExe = null;
            string? downloadedExeSha256 = null;
            List<string> stagedFiles = new();

            // Phase 1: Download, verify integrity (HTTPS host, size, SHA-256, magic bytes), and safely stage BEFORE touching real files!
            if (rel.Assets.TryGetValue("bakkesmod.zip", out var zipAsset))
            {
                if (!SecurityHelpers.IsTrustedGitHubDownloadUrl(zipAsset.Url))
                    return new FixOutcome("bakkesmod_install", false, "Blocked untrusted download URL for bakkesmod.zip.");

                var zipPath = Path.Combine(tmpDir, "bakkesmod.zip");
                var bytes = await DownloadHttp.GetByteArrayAsync(zipAsset.Url).ConfigureAwait(false);
                await File.WriteAllBytesAsync(zipPath, bytes).ConfigureAwait(false);

                var (ok, reason) = SecurityHelpers.VerifyFileIntegrity(zipPath, zipAsset.Size, zipAsset.Sha256Hex, new byte[] { 0x50, 0x4B });
                if (!ok)
                    return new FixOutcome("bakkesmod_install", false, $"bakkesmod.zip integrity check failed: {reason}");

                stagedFiles = SecurityHelpers.SafeExtractZipToDirectory(
                    zipPath,
                    stagedDataDir,
                    shouldSkipRelativePath: relNorm =>
                    {
                        var liveDest = Path.Combine(Paths.BakkesModData, relNorm.Replace('/', Path.DirectorySeparatorChar));
                        return relNorm.StartsWith("cfg/", StringComparison.OrdinalIgnoreCase) && File.Exists(liveDest);
                    });
            }

            if (rel.Assets.TryGetValue("BakkesMod.exe", out var exeAsset))
            {
                if (!SecurityHelpers.IsTrustedGitHubDownloadUrl(exeAsset.Url))
                    return new FixOutcome("bakkesmod_install", false, "Blocked untrusted download URL for BakkesMod.exe.");

                var newExe = Path.Combine(tmpDir, "BakkesMod.exe");
                var exeBytes = await DownloadHttp.GetByteArrayAsync(exeAsset.Url).ConfigureAwait(false);
                await File.WriteAllBytesAsync(newExe, exeBytes).ConfigureAwait(false);

                var (ok, reason) = SecurityHelpers.VerifyFileIntegrity(newExe, exeAsset.Size, exeAsset.Sha256Hex, new byte[] { 0x4D, 0x5A });
                if (!ok)
                    return new FixOutcome("bakkesmod_install", false, $"BakkesMod.exe integrity check failed: {reason}");

                if (!ExeSupportsEglv2(newExe))
                    return new FixOutcome("bakkesmod_install", false, "Downloaded BakkesMod.exe did not pass eglv2 signature check; update aborted.");

                downloadedExe = newExe;
                downloadedExeSha256 = SecurityHelpers.ComputeSha256Hex(newExe);
            }

            // Phase 2: Apply staged BakkesMod data files transactionally (every overwritten file is backed up!)
            if (stagedFiles.Count > 0)
            {
                foreach (var stagedFile in stagedFiles)
                {
                    var relPath = Path.GetRelativePath(stagedDataDir, stagedFile);
                    var dest = Path.Combine(Paths.BakkesModData, relPath);
                    tx.BackupAndCopyFile(stagedFile, dest);
                }
                actions.Add($"Updated BakkesMod data to {rel.Tag} (SHA-256 verified)");
            }

            // Phase 3: Apply BakkesMod.exe (direct or via shell-free self-elevated helper)
            if (downloadedExe != null && downloadedExeSha256 != null)
            {
                var targetDir = !string.IsNullOrWhiteSpace(_resolvedBmExeDir) ? _resolvedBmExeDir : Paths.BakkesModProgramDir;
                var dstExe = Path.Combine(targetDir, "BakkesMod.exe");

                try
                {
                    Directory.CreateDirectory(targetDir);
                    tx.BackupAndCopyFile(downloadedExe, dstExe);
                    actions.Add("Updated BakkesMod.exe (SHA-256 verified, backup saved)");
                }
                catch (UnauthorizedAccessException)
                {
                    var selfExe = Process.GetCurrentProcess().MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe))
                        throw new InvalidOperationException("Cannot locate RLCareerDoctor.exe for UAC elevation.");

                    Directory.CreateDirectory(tx.SessionBackupDir);
                    var backupExePath = Path.Combine(tx.SessionBackupDir, "BakkesMod_backup.exe");
                    var jobPath = Path.Combine(tmpDir, "elevated_bm_job.json");
                    if (jobPath.Contains('"'))
                        throw new InvalidOperationException("Temporary job path contains unsupported quote characters.");

                    var job = new ElevatedBakkesUpdater.UpdateJob
                    {
                        SourceExe = downloadedExe,
                        TargetExe = dstExe,
                        BackupExe = backupExePath,
                        ExpectedSha256 = downloadedExeSha256
                    };
                    await File.WriteAllTextAsync(jobPath, JsonSerializer.Serialize(job), Encoding.UTF8).ConfigureAwait(false);

                    var psi = new ProcessStartInfo(selfExe)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        Arguments = $"{ElevatedBakkesUpdater.CliFlag} \"{jobPath}\""
                    };

                    using var proc = Process.Start(psi);
                    if (proc == null)
                        throw new InvalidOperationException("Failed to launch elevated updater.");

                    await proc.WaitForExitAsync().ConfigureAwait(false);
                    if (proc.ExitCode != 0)
                        throw new InvalidOperationException($"Elevated update did not complete (exit code {proc.ExitCode}).");

                    actions.Add("Updated BakkesMod.exe via UAC helper (SHA-256 verified, backup saved)");
                }

                if (Paths.UseRealRegistry)
                    tx.BackupAndWriteRegistry(RegistryHive.CurrentUser, @"Software\BakkesMod", "InstallPath", targetDir, RegistryValueKind.String);

                var dupExe = Path.Combine(Paths.RoamingAppData, "bakkesmod", "BakkesMod.exe");
                if (File.Exists(dupExe) && !Path.GetFullPath(dupExe).Equals(Path.GetFullPath(dstExe), StringComparison.OrdinalIgnoreCase))
                {
                    tx.BackupAndDeleteFile(dupExe);
                    actions.Add("Backed up & removed duplicate AppData BakkesMod.exe");
                }
            }

            tx.Commit();
            return new FixOutcome("bakkesmod_install", true, actions.Count > 0 ? string.Join("; ", actions) : "BakkesMod is already up to date.");
        }
        catch (Exception ex)
        {
            var rbErrs = tx.Rollback();
            var rbNote = rbErrs.Count == 0 ? "All modified files & registry values were rolled back." : $"Rollback warnings: {string.Join("; ", rbErrs)}";
            return new FixOutcome("bakkesmod_install", false, $"BakkesMod update failed ({ex.Message}). {rbNote}");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Career Saves Backup & Comprehensive Sensitive Data Redaction
    // ------------------------------------------------------------------
    public (bool Success, string Message) BackupCareerSaves()
    {
        try
        {
            var savesDir = Path.Combine(Paths.HubDataDir, "saves");
            var worldsDir = Path.Combine(Paths.HubDataDir, "worlds");
            if (!Directory.Exists(savesDir) && !Directory.Exists(worldsDir))
                return (false, "No RL Career Hub saves or worlds folder found.");

            Directory.CreateDirectory(Paths.BackupRoot);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var outZip = Path.Combine(Paths.BackupRoot, $"RLCareer_Saves_Backup_{stamp}.zip");
            var tempZip = outZip + ".tmp";

            int count = 0;
            try
            {
                using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
                {
                    foreach (var folder in new[] { savesDir, worldsDir })
                    {
                        if (!Directory.Exists(folder)) continue;
                        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                        {
                            var rel = Path.GetRelativePath(Paths.HubDataDir, file);
                            zip.CreateEntryFromFile(file, rel, CompressionLevel.Optimal);
                            count++;
                        }
                    }
                }
                File.Move(tempZip, outZip, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                throw;
            }

            return (true, $"Backed up {count} file(s) to {outZip}");
        }
        catch (Exception ex)
        {
            return (false, $"Backup failed: {ex.Message}");
        }
    }

    public static string Anonymize(string text, string? extraUsername = null)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // 1) Redact Windows user profile paths (both \ and / separators)
        text = Regex.Replace(text, @"([A-Za-z]:[\\/]Users[\\/])[^\\/\s""'<>|]+", "$1<USER>", RegexOptions.IgnoreCase);

        // 2) Redact Epic / Rocket League CLI credentials & identities (quoted or unquoted)
        text = Regex.Replace(text, @"(-AUTH_PASSWORD=)(?:""[^""]*""|[^\s""]+)", "$1[REDACTED]", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(-AUTH_LOGIN=)(?:""[^""]*""|[^\s""]+)", "$1[REDACTED]", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(-epicuserid=)(?:""[^""]*""|[^\s""]+)", "$1[REDACTED]", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(-epicusername=)(?:""[^""]*""|[^\s""]+)", "$1[REDACTED]", RegexOptions.IgnoreCase);

        // 3) Redact BakkesMod RCON password
        text = Regex.Replace(text, @"(rcon_password\s+""?)[^""\r\n]+("")?", "$1[REDACTED]$2", RegexOptions.IgnoreCase);

        // 4) Redact Bearer tokens and common secret/password/token key=value pairs
        text = Regex.Replace(text, @"(Bearer\s+)[A-Za-z0-9\-._~+/]+=*", "$1[REDACTED]", RegexOptions.IgnoreCase);
        text = Regex.Replace(
            text,
            @"(\b(?:password|passwd|secret|token|api_key|apikey|access_token|refresh_token|authorization|cookie)\s*[:=]\s*""?)([^""\s,\r\n;]+)("")?",
            "$1[REDACTED]$3",
            RegexOptions.IgnoreCase);

        // 5) Redact current OS username if explicitly provided or active (only when >= 3 chars to avoid mangling common words)
        var user = extraUsername ?? Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 3)
            text = Regex.Replace(text, $@"(?<![A-Za-z0-9]){Regex.Escape(user)}(?![A-Za-z0-9])", "<USER>", RegexOptions.IgnoreCase);

        return text;
    }

    public string FormatDiscordReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine("```text");
        sb.AppendLine($"RL Career Doctor v{AppVersion} (C# .NET 8) - Diagnostic Report");
        sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(new string('-', 54));
        foreach (var r in Results)
        {
            var tag = r.Status switch
            {
                CheckStatus.Ok => "OK  ",
                CheckStatus.Warn => "WARN",
                _ => "FAIL"
            };
            sb.AppendLine($"[{tag}] {r.TitleEn}");
            sb.AppendLine($"       {r.SummaryEn}");
            if (!string.IsNullOrWhiteSpace(r.Details))
            {
                foreach (var d in r.Details.Split('\n'))
                    sb.AppendLine($"       | {d.TrimEnd('\r')}");
            }
        }
        sb.Append("```");
        return Anonymize(sb.ToString());
    }
}
