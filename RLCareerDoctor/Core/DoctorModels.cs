using System;
using System.Collections.Generic;
using System.IO;

namespace RLCareerDoctor.Core;

public enum CheckStatus
{
    Ok,
    Warn,
    Error
}

public enum AppLanguage
{
    En,
    Fr,
    Ar
}

public sealed class DoctorPaths
{
    public string LocalAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public string RoamingAppData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public string ProgramData { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
    public string ProgramFiles { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public string ProgramFilesX86 { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    public string Documents { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    /// <summary>Optional explicit Steam root override (also used in isolated tests).</summary>
    public string? SteamRootOverride { get; init; }

    /// <summary>Optional explicit RL Career Hub install folder override (also used in isolated tests).</summary>
    public string? HubInstallDirOverride { get; init; }

    public bool UseRealRegistry { get; init; } = true;
    public bool CheckOnline { get; init; } = true;

    public string Eglv2Installations => Path.Combine(LocalAppData, "com.epicgames.eglv2", "installations.jsonl");
    public string EpicLauncherInstalledDat => Path.Combine(ProgramData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
    public string EpicLegacyManifests => Path.Combine(ProgramData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
    public string BakkesModData => Path.Combine(RoamingAppData, "bakkesmod", "bakkesmod");
    public string BakkesModProgramDir => Path.Combine(ProgramFiles, "BakkesMod");
    public string HubInstallDir => !string.IsNullOrWhiteSpace(HubInstallDirOverride)
        ? HubInstallDirOverride
        : Path.Combine(LocalAppData, "Programs", "RL Career Hub");
    public string HubDataDir => Path.Combine(RoamingAppData, "rl-career-hub");
    public string BackupRoot => Path.Combine(Documents, "RLCareerDoctor_Backups");
}

public sealed class CheckResult
{
    public required string Id { get; init; }
    public required CheckStatus Status { get; init; }
    public required string TitleEn { get; init; }
    public required string TitleFr { get; init; }
    public required string TitleAr { get; init; }
    public required string SummaryEn { get; init; }
    public required string SummaryFr { get; init; }
    public required string SummaryAr { get; init; }
    public string Details { get; init; } = "";
    public bool Fixable { get; init; }
    public string FixLabelEn { get; init; } = "";
    public string FixLabelFr { get; init; } = "";
    public string FixLabelAr { get; init; } = "";

    public string GetTitle(AppLanguage lang) => lang switch
    {
        AppLanguage.Fr => TitleFr,
        AppLanguage.Ar => TitleAr,
        _ => TitleEn
    };

    public string GetSummary(AppLanguage lang) => lang switch
    {
        AppLanguage.Fr => SummaryFr,
        AppLanguage.Ar => SummaryAr,
        _ => SummaryEn
    };

    public string GetFixLabel(AppLanguage lang) => lang switch
    {
        AppLanguage.Fr => string.IsNullOrEmpty(FixLabelFr) ? "Réparer" : FixLabelFr,
        AppLanguage.Ar => string.IsNullOrEmpty(FixLabelAr) ? "إصلاح" : FixLabelAr,
        _ => string.IsNullOrEmpty(FixLabelEn) ? "Fix" : FixLabelEn
    };
}

public sealed record FixOutcome(string CheckId, bool Success, string Message);

public sealed record AssetInfo(
    string Name,
    string Url,
    long? Size,
    string? Sha256Hex);

public sealed class BakkesReleaseInfo
{
    public string Tag { get; init; } = "";
    public int? BmVersion { get; init; }
    public List<string> EgsBuilds { get; init; } = new();
    public Dictionary<string, AssetInfo> Assets { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ConflictingProcessInfo(
    int Pid,
    string ProcessName,
    DateTime StartTimeUtc,
    string? ExePath,
    string Category);
