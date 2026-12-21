using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace RLCareerDoctor.Core;

/// <summary>
/// Provides transactional backup and rollback for files (DLLs, EXEs, configs, deleted files)
/// and Windows Registry values, plus Zip Slip-safe archive extraction, SHA-256 verification,
/// and shell-free elevated BakkesMod.exe replacement.
/// </summary>
public sealed class RepairTransaction
{
    private readonly string _sessionBackupDir;
    private readonly bool _useRealRegistry;
    private readonly Stack<Action> _rollbackActions = new();
    private readonly List<RegistrySnapshot> _regSnapshots = new();
    private bool _committed;

    public string SessionBackupDir => _sessionBackupDir;

    private sealed record RegistrySnapshot(string Hive, string SubKey, string Name, bool Existed, string? ValueKind, string? Value);

    public RepairTransaction(string backupRoot, string operationName, bool useRealRegistry)
    {
        _useRealRegistry = useRealRegistry;
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        var safeOp = string.Concat(operationName.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));
        _sessionBackupDir = Path.Combine(backupRoot, "repair_sessions", $"{stamp}_{safeOp}");
    }

    private string CreateBackupCopy(string sourceFile)
    {
        Directory.CreateDirectory(_sessionBackupDir);
        var unique = $"{Guid.NewGuid():N}_{Path.GetFileName(sourceFile)}";
        var backupPath = Path.Combine(_sessionBackupDir, unique);
        File.Copy(sourceFile, backupPath, overwrite: true);
        return backupPath;
    }

    /// <summary>Backs up targetPath (if it exists) and atomically replaces it with newContent.</summary>
    public void BackupAndWriteText(string targetPath, string newContent)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        bool existed = File.Exists(targetPath);
        string? backupPath = existed ? CreateBackupCopy(targetPath) : null;

        var tempWrite = targetPath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempWrite, newContent, Encoding.UTF8);
        try
        {
            File.Move(tempWrite, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempWrite)) File.Delete(tempWrite); } catch { }
            throw;
        }

        _rollbackActions.Push(() =>
        {
            if (existed && backupPath != null && File.Exists(backupPath))
                File.Copy(backupPath, targetPath, overwrite: true);
            else if (!existed && File.Exists(targetPath))
                File.Delete(targetPath);
        });
    }

    /// <summary>Backs up targetPath (DLL/EXE/data file) if it exists, then copies sourcePath over it.</summary>
    public void BackupAndCopyFile(string sourcePath, string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        bool existed = File.Exists(targetPath);
        string? backupPath = existed ? CreateBackupCopy(targetPath) : null;

        File.Copy(sourcePath, targetPath, overwrite: true);

        _rollbackActions.Push(() =>
        {
            if (existed && backupPath != null && File.Exists(backupPath))
                File.Copy(backupPath, targetPath, overwrite: true);
            else if (!existed && File.Exists(targetPath))
                File.Delete(targetPath);
        });
    }

    /// <summary>Backs up targetPath before deleting it, restoring it on rollback.</summary>
    public void BackupAndDeleteFile(string targetPath)
    {
        if (!File.Exists(targetPath)) return;
        var backupPath = CreateBackupCopy(targetPath);
        File.Delete(targetPath);

        _rollbackActions.Push(() =>
        {
            if (File.Exists(backupPath))
            {
                var dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(backupPath, targetPath, overwrite: true);
            }
        });
    }

    /// <summary>Snapshots an existing registry value (to disk & rollback stack) before modifying it.</summary>
    public bool BackupAndWriteRegistry(RegistryHive hive, string subKey, string valueName, object newValue, RegistryValueKind newKind)
    {
        if (!_useRealRegistry) return false;

        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
        using var existingKey = baseKey.OpenSubKey(subKey, writable: false);
        object? oldValue = existingKey?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        bool existed = oldValue != null;
        RegistryValueKind oldKind = existed && existingKey != null ? existingKey.GetValueKind(valueName) : newKind;

        _regSnapshots.Add(new RegistrySnapshot(hive.ToString(), subKey, valueName, existed, existed ? oldKind.ToString() : null, oldValue?.ToString()));
        PersistRegistrySnapshots();

        using var writeKey = baseKey.CreateSubKey(subKey);
        if (writeKey == null) return false;
        writeKey.SetValue(valueName, newValue, newKind);

        _rollbackActions.Push(() =>
        {
            using var rbBase = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var rbKey = rbBase.OpenSubKey(subKey, writable: true);
            if (rbKey == null) return;
            if (existed && oldValue != null)
                rbKey.SetValue(valueName, oldValue, oldKind);
            else
                rbKey.DeleteValue(valueName, throwOnMissingValue: false);
        });

        return true;
    }

    private void PersistRegistrySnapshots()
    {
        try
        {
            Directory.CreateDirectory(_sessionBackupDir);
            var jsonPath = Path.Combine(_sessionBackupDir, "registry_backup.json");
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(_regSnapshots, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch { }
    }

    public void Commit() => _committed = true;

    public List<string> Rollback()
    {
        var errors = new List<string>();
        if (_committed) return errors;

        while (_rollbackActions.Count > 0)
        {
            var undo = _rollbackActions.Pop();
            try
            {
                undo();
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }
        return errors;
    }
}

public static class SecurityHelpers
{
    public const long MaxExtractedBytes = 250L * 1024 * 1024; // 250 MB safety cap
    public const int MaxArchiveEntries = 3000;

    /// <summary>
    /// Validates that a download URL uses HTTPS and points exclusively to trusted GitHub release hosts.
    /// </summary>
    public static bool IsTrustedGitHubDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        var host = uri.Host.ToLowerInvariant();
        return host == "github.com"
            || host == "objects.githubusercontent.com"
            || host == "release-assets.githubusercontent.com"
            || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    public static string ComputeSha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies exact file size (if supplied), SHA-256 hex digest (if supplied), and optional magic bytes.
    /// </summary>
    public static (bool Ok, string Reason) VerifyFileIntegrity(
        string filePath,
        long? expectedSize,
        string? expectedSha256Hex,
        byte[]? requiredMagicBytes = null)
    {
        if (!File.Exists(filePath))
            return (false, "Downloaded file does not exist.");

        var fi = new FileInfo(filePath);
        if (fi.Length == 0)
            return (false, "Downloaded file is empty.");

        if (expectedSize is long sz && sz > 0 && fi.Length != sz)
            return (false, $"File size mismatch (expected {sz} bytes, got {fi.Length} bytes).");

        if (requiredMagicBytes is { Length: > 0 })
        {
            if (fi.Length < requiredMagicBytes.Length)
                return (false, "File is smaller than required header.");
            var header = new byte[requiredMagicBytes.Length];
            using (var fs = File.OpenRead(filePath))
            {
                if (fs.Read(header, 0, header.Length) != header.Length || !header.SequenceEqual(requiredMagicBytes))
                    return (false, "File header signature does not match expected binary/archive format.");
            }
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            var expected = expectedSha256Hex.Trim().ToLowerInvariant();
            if (expected.StartsWith("sha256:", StringComparison.Ordinal))
                expected = expected["sha256:".Length..];

            var actual = ComputeSha256Hex(filePath);
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expected)))
                return (false, $"SHA-256 mismatch (expected {expected[..Math.Min(12, expected.Length)]}..., got {actual[..12]}...).");
        }

        return (true, "Integrity verified.");
    }

    /// <summary>
    /// Extracts a ZIP archive into targetRoot with strict Zip Slip / Path Traversal protection,
    /// absolute path rejection, and extraction size/count limits.
    /// </summary>
    public static List<string> SafeExtractZipToDirectory(
        string zipPath,
        string targetRoot,
        Func<string, bool>? shouldSkipRelativePath = null)
    {
        var rootFull = Path.GetFullPath(targetRoot);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;
        Directory.CreateDirectory(rootFull);

        var extractedFiles = new List<string>();
        long totalBytes = 0;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException($"Archive exceeds maximum allowed entry count ({MaxArchiveEntries}).");

        // Pass 1: Validate every entry BEFORE extracting anything (all-or-nothing security check)
        var plan = new List<(ZipArchiveEntry Entry, string RelativeNorm, string DestPath)>();
        foreach (var entry in archive.Entries)
        {
            var rawName = entry.FullName;
            if (rawName.Contains('\0'))
                throw new InvalidDataException("Archive entry contains null byte.");

            var norm = rawName.Replace('\\', '/');
            if (norm.StartsWith('/') || norm.Contains(':') || Path.IsPathRooted(rawName))
                throw new InvalidDataException($"Blocked rooted archive entry: {rawName}");

            var segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s == ".."))
                throw new InvalidDataException($"Blocked path traversal archive entry: {rawName}");

            if (string.IsNullOrEmpty(entry.Name) || norm.EndsWith('/'))
                continue; // Directory entry

            var combined = Path.Combine(rootFull, Path.Combine(segments));
            var fullDest = Path.GetFullPath(combined);
            if (!fullDest.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Archive entry escapes target directory: {rawName}");

            if (shouldSkipRelativePath != null && shouldSkipRelativePath(norm))
                continue;

            totalBytes += entry.Length;
            if (totalBytes > MaxExtractedBytes)
                throw new InvalidDataException($"Archive exceeds maximum allowed uncompressed size ({MaxExtractedBytes / (1024 * 1024)} MB).");

            plan.Add((entry, norm, fullDest));
        }

        // Pass 2: Extract validated entries while guarding actual streamed byte count
        long writtenTotal = 0;
        foreach (var (entry, _, destPath) in plan)
        {
            var parent = Path.GetDirectoryName(destPath)!;
            Directory.CreateDirectory(parent);

            // Guard against symlink/reparse point redirection inside target tree
            if (File.Exists(destPath) && (File.GetAttributes(destPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Refusing to overwrite symlink/reparse point: {destPath}");

            using var src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                writtenTotal += read;
                if (writtenTotal > MaxExtractedBytes)
                    throw new InvalidDataException("Archive decompressed stream exceeded safety limit.");
                dst.Write(buffer, 0, read);
            }
            extractedFiles.Add(destPath);
        }

        return extractedFiles;
    }
}

/// <summary>
/// Shell-free elevated helper for replacing BakkesMod.exe in protected directories (e.g. Program Files).
/// Invoked via: RLCareerDoctor.exe --elevated-install-bm "<job.json>"
/// Eliminates PowerShell string interpolation and command injection risks completely.
/// </summary>
public static class ElevatedBakkesUpdater
{
    public const string CliFlag = "--elevated-install-bm";

    public sealed class UpdateJob
    {
        public string SourceExe { get; set; } = "";
        public string TargetExe { get; set; } = "";
        public string BackupExe { get; set; } = "";
        public string ExpectedSha256 { get; set; } = "";
    }

    public static int RunElevatedJob(string jobJsonPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(jobJsonPath) || !File.Exists(jobJsonPath))
                return 10;

            var job = JsonSerializer.Deserialize<UpdateJob>(File.ReadAllText(jobJsonPath, Encoding.UTF8));
            if (job == null) return 11;

            if (!ValidateJob(job)) return 12;

            // Verify source binary integrity BEFORE stopping anything or touching target
            var (ok, _) = SecurityHelpers.VerifyFileIntegrity(
                job.SourceExe,
                expectedSize: null,
                expectedSha256Hex: job.ExpectedSha256,
                requiredMagicBytes: new byte[] { 0x4D, 0x5A });
            if (!ok) return 13;

            // Refuse if Rocket League is actively running to prevent half-injected instability
            if (Process.GetProcessesByName("RocketLeague").Length > 0)
                return 14;

            // Gracefully stop ONLY verified BakkesMod.exe processes
            foreach (var p in Process.GetProcessesByName("BakkesMod"))
            {
                try
                {
                    if (!p.HasExited)
                    {
                        p.CloseMainWindow();
                        if (!p.WaitForExit(1500)) p.Kill();
                        p.WaitForExit(2000);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            var targetDir = Path.GetDirectoryName(job.TargetExe);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            bool targetExisted = File.Exists(job.TargetExe);
            if (targetExisted && !string.IsNullOrWhiteSpace(job.BackupExe))
            {
                var backupDir = Path.GetDirectoryName(job.BackupExe);
                if (!string.IsNullOrEmpty(backupDir)) Directory.CreateDirectory(backupDir);
                File.Copy(job.TargetExe, job.BackupExe, overwrite: true);
            }

            try
            {
                File.Copy(job.SourceExe, job.TargetExe, overwrite: true);

                // Verify written file matches expected SHA-256
                var (postOk, _) = SecurityHelpers.VerifyFileIntegrity(job.TargetExe, null, job.ExpectedSha256, new byte[] { 0x4D, 0x5A });
                if (!postOk)
                    throw new IOException("Post-copy integrity check failed.");
            }
            catch
            {
                // Roll back target executable on any copy or verification failure
                try
                {
                    if (targetExisted && !string.IsNullOrWhiteSpace(job.BackupExe) && File.Exists(job.BackupExe))
                        File.Copy(job.BackupExe, job.TargetExe, overwrite: true);
                    else if (!targetExisted && File.Exists(job.TargetExe))
                        File.Delete(job.TargetExe);
                }
                catch { }
                return 15;
            }

            return 0;
        }
        catch
        {
            return 20;
        }
    }

    public static bool ValidateJob(UpdateJob job)
    {
        if (string.IsNullOrWhiteSpace(job.SourceExe) || string.IsNullOrWhiteSpace(job.TargetExe))
            return false;
        if (!Path.IsPathRooted(job.SourceExe) || !Path.IsPathRooted(job.TargetExe))
            return false;
        if (!File.Exists(job.SourceExe))
            return false;
        if (!Path.GetFileName(job.TargetExe).Equals("BakkesMod.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(job.ExpectedSha256) || job.ExpectedSha256.Length < 64)
            return false;
        return true;
    }
}
