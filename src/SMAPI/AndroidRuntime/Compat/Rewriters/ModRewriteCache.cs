#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using StardewModdingAPI.Internal;

namespace StardewModdingAPI.AndroidRuntime.Compat.Rewriters;

/// <summary>
/// Cached output of SMAPI + Android IL compatibility rewriting for a single mod assembly.
/// </summary>
internal sealed class CachedRewriteEntry
{
    public string AssemblySimpleName { get; }
    public bool WasChanged { get; }
    public int ModWarnings { get; }
    public string AppliedRules { get; }
    public string[] LocalDependencyFiles { get; }
    public byte[] RewrittenDllBytes { get; }
    public byte[] RewrittenPdbBytes { get; }

    public CachedRewriteEntry(
        string assemblySimpleName,
        bool wasChanged,
        int modWarnings,
        string appliedRules,
        string[] localDependencyFiles,
        byte[] rewrittenDllBytes,
        byte[] rewrittenPdbBytes)
    {
        this.AssemblySimpleName = assemblySimpleName;
        this.WasChanged = wasChanged;
        this.ModWarnings = modWarnings;
        this.AppliedRules = appliedRules;
        this.LocalDependencyFiles = localDependencyFiles;
        this.RewrittenDllBytes = rewrittenDllBytes;
        this.RewrittenPdbBytes = rewrittenPdbBytes;
    }
}

/// <summary>
/// Self-developed persistent disk cache for rewritten mod assemblies on Android.
/// Keys every entry on the full SHA-256 of the raw mod DLL bytes plus the active SMAPI/game/plugin
/// pipeline fingerprint so any update to SMAPI, Stardew Valley, ModFixes, or the mod itself automatically
/// invalidates stale entries while letting unchanged mods skip Mono.Cecil parsing and rewriting completely.
/// </summary>
internal static class ModRewriteCache
{
    private const uint Magic = 0x43524D53; // "SMRC"
    private const ushort FormatVersion = 2;
    private static readonly TimeSpan MaxEntryAge = TimeSpan.FromDays(14);
    private const long MaxTotalBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan OrphanTempAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan TouchInterval = TimeSpan.FromHours(24);

    private static readonly string CacheDir = Path.Combine(EarlyConstants.ExternalFilesDir, ".smapi-cache", "mod-rewrite-v1");
    private static readonly Dictionary<(bool RewriteMods, bool ParanoidMode), string> CachedPipelineFingerprints = new();
    private static readonly object FingerprintLock = new();
    private static readonly HashSet<string> ActiveSessionKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object SessionLock = new();

    internal static string GetPipelineFingerprint(bool rewriteMods, bool paranoidMode)
    {
        lock (FingerprintLock)
        {
            var key = (rewriteMods, paranoidMode);
            if (CachedPipelineFingerprints.TryGetValue(key, out string? existing))
                return existing;

            StringBuilder sb = new(512);
            sb.Append("v").Append(FormatVersion);
            sb.Append("|smapi=").Append(Constants.ApiVersionForAndroid);
            sb.Append("|smapiMvid=").Append(typeof(ModRewriteCache).Module.ModuleVersionId);
            sb.Append("|rw=").Append(rewriteMods ? '1' : '0');
            sb.Append("|pm=").Append(paranoidMode ? '1' : '0');
            sb.Append("|rules=").Append(AndroidCompatRewriterPipeline.GetRulesSignature());

            AppendFileIdentity(sb, "smapiDll", typeof(ModRewriteCache).Assembly.Location);
            AppendFileIdentity(sb, "gameDll", typeof(StardewValley.Game1).Assembly.Location);

            // Include all installed ModFixes plugin DLL metadata so adding/updating any plugin invalidates cache.
            try
            {
                string modFixesDir = Path.Combine(EarlyConstants.ExternalFilesDir, "ModFixes");
                if (Directory.Exists(modFixesDir))
                {
                    List<string> dlls = Plugins.ModFixPluginLoader.DiscoverPluginDlls(modFixesDir);
                    dlls.Sort(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < dlls.Count; i++)
                        AppendFileIdentity(sb, "fix", dlls[i]);
                }
            }
            catch
            {
                // best-effort plugin scan
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            string fingerprint = Convert.ToHexString(hash);
            CachedPipelineFingerprints[key] = fingerprint;
            return fingerprint;
        }
    }

    internal static string ComputeAssemblyKey(string pipelineFingerprint, FileInfo assemblyFile, byte[] rawAssemblyBytes)
    {
        FileInfo pdbFile = new(Path.Combine(assemblyFile.DirectoryName ?? string.Empty, Path.GetFileNameWithoutExtension(assemblyFile.Name) + ".pdb"));
        string header = $"{pipelineFingerprint}|{assemblyFile.Name}|{rawAssemblyBytes.Length}|{(pdbFile.Exists ? pdbFile.Length : -1)}|{(pdbFile.Exists ? pdbFile.LastWriteTimeUtc.Ticks : 0)}";
        byte[] headerBytes = Encoding.UTF8.GetBytes(header);

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(headerBytes);
        hasher.AppendData(rawAssemblyBytes);
        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    internal static bool TryRead(string cacheKey, out CachedRewriteEntry? entry)
    {
        entry = null;
        string path = GetEntryPath(cacheKey);
        if (!File.Exists(path))
            return false;

        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using BinaryReader br = new(fs, Encoding.UTF8, leaveOpen: false);

            if (br.ReadUInt32() != Magic || br.ReadUInt16() != FormatVersion)
                return false;

            bool wasChanged = br.ReadBoolean();
            _ = br.ReadByte(); // reserved
            int modWarnings = br.ReadInt32();

            string simpleName = br.ReadString();
            string appliedRules = br.ReadString();

            int depCount = br.ReadInt32();
            if (depCount < 0 || depCount > 256)
                return false;

            string[] deps = depCount == 0 ? Array.Empty<string>() : new string[depCount];
            for (int i = 0; i < depCount; i++)
                deps[i] = br.ReadString();

            int dllLen = br.ReadInt32();
            if (dllLen < 0 || dllLen > 64 * 1024 * 1024)
                return false;
            byte[] dllBytes = dllLen == 0 ? Array.Empty<byte>() : br.ReadBytes(dllLen);
            if (dllBytes.Length != dllLen)
                return false;

            int pdbLen = br.ReadInt32();
            if (pdbLen < 0 || pdbLen > 64 * 1024 * 1024)
                return false;
            byte[] pdbBytes = pdbLen == 0 ? Array.Empty<byte>() : br.ReadBytes(pdbLen);
            if (pdbBytes.Length != pdbLen)
                return false;

            if (wasChanged && dllBytes.Length == 0)
                return false;

            entry = new CachedRewriteEntry(simpleName, wasChanged, modWarnings, appliedRules, deps, dllBytes, pdbBytes);
            RecordActiveKey(cacheKey);
            TouchIfStale(path);
            return true;
        }
        catch
        {
            TryDeleteQuietly(path);
            return false;
        }
    }

    internal static void TryWrite(string cacheKey, CachedRewriteEntry entry)
    {
        string path = GetEntryPath(cacheKey);
        string tempPath = path + "." + Environment.CurrentManagedThreadId + ".tmp";
        try
        {
            Directory.CreateDirectory(CacheDir);
            using (FileStream fs = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            using (BinaryWriter bw = new(fs, Encoding.UTF8, leaveOpen: false))
            {
                bw.Write(Magic);
                bw.Write(FormatVersion);
                bw.Write(entry.WasChanged);
                bw.Write((byte)0);
                bw.Write(entry.ModWarnings);

                bw.Write(entry.AssemblySimpleName);
                bw.Write(entry.AppliedRules);

                bw.Write(entry.LocalDependencyFiles.Length);
                for (int i = 0; i < entry.LocalDependencyFiles.Length; i++)
                    bw.Write(entry.LocalDependencyFiles[i]);

                bw.Write(entry.RewrittenDllBytes.Length);
                if (entry.RewrittenDllBytes.Length > 0)
                    bw.Write(entry.RewrittenDllBytes);

                bw.Write(entry.RewrittenPdbBytes.Length);
                if (entry.RewrittenPdbBytes.Length > 0)
                    bw.Write(entry.RewrittenPdbBytes);
            }

            File.Move(tempPath, path, overwrite: true);
            RecordActiveKey(cacheKey);
        }
        catch
        {
            TryDeleteQuietly(tempPath);
        }
    }

    /// <summary>
    /// Prunes stale or oversized <c>*.mcache</c> entries in the background after mod loading finishes.
    /// Entries used during the current session are always preserved.
    /// </summary>
    internal static void PruneStaleEntriesAsync(IMonitor? monitor)
    {
        _ = Task.Run(() => PruneStaleEntries(monitor));
    }

    private static void PruneStaleEntries(IMonitor? monitor)
    {
        try
        {
            if (!Directory.Exists(CacheDir))
                return;

            HashSet<string> activeKeys;
            lock (SessionLock)
                activeKeys = new HashSet<string>(ActiveSessionKeys, StringComparer.OrdinalIgnoreCase);

            DateTime nowUtc = DateTime.UtcNow;
            int deletedCount = 0;
            long freedBytes = 0;

            // Clean up stray temporary files left behind by interrupted writes.
            foreach (string tmpPath in Directory.EnumerateFiles(CacheDir, "*.tmp"))
            {
                try
                {
                    FileInfo tmpInfo = new(tmpPath);
                    if (tmpInfo.Exists && nowUtc - tmpInfo.LastWriteTimeUtc > OrphanTempAge)
                    {
                        long len = tmpInfo.Length;
                        tmpInfo.Delete();
                        deletedCount++;
                        freedBytes += len;
                    }
                }
                catch
                {
                    // ignore locked/inaccessible temp file
                }
            }

            List<(FileInfo File, bool IsActive, DateTime LastWriteUtc, long Length)> entries = new();
            foreach (string path in Directory.EnumerateFiles(CacheDir, "*.mcache"))
            {
                try
                {
                    FileInfo info = new(path);
                    if (!info.Exists)
                        continue;

                    string stem = Path.GetFileNameWithoutExtension(info.Name);
                    bool isActive = activeKeys.Contains(stem);
                    entries.Add((info, isActive, info.LastWriteTimeUtc, info.Length));
                }
                catch
                {
                    // ignore inaccessible file
                }
            }

            if (entries.Count == 0)
                return;

            List<(FileInfo File, DateTime LastWriteUtc, long Length)> inactiveRemaining = new();
            long remainingTotalBytes = 0;

            // Pass 1: Evict inactive cache entries older than MaxEntryAge (14 days).
            foreach (var item in entries)
            {
                if (!item.IsActive && nowUtc - item.LastWriteUtc > MaxEntryAge)
                {
                    if (TryDeleteAndMeasure(item.File, item.Length, ref deletedCount, ref freedBytes))
                        continue;
                }

                remainingTotalBytes += item.Length;
                if (!item.IsActive)
                    inactiveRemaining.Add((item.File, item.LastWriteUtc, item.Length));
            }

            // Pass 2: If total cache size still exceeds MaxTotalBytes (64 MB), evict oldest inactive entries first.
            if (remainingTotalBytes > MaxTotalBytes && inactiveRemaining.Count > 0)
            {
                inactiveRemaining.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
                foreach (var item in inactiveRemaining)
                {
                    if (remainingTotalBytes <= MaxTotalBytes)
                        break;

                    if (TryDeleteAndMeasure(item.File, item.Length, ref deletedCount, ref freedBytes))
                        remainingTotalBytes -= item.Length;
                }
            }

            if (deletedCount > 0)
                monitor?.Log($"[ModRewriteCache] Pruned {deletedCount} stale cache file(s), freed {freedBytes / 1024.0 / 1024.0:0.00} MB.", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            monitor?.Log($"[ModRewriteCache] Background cache prune failed: {ex.Message}", LogLevel.Trace);
        }
    }

    private static void RecordActiveKey(string cacheKey)
    {
        lock (SessionLock)
            ActiveSessionKeys.Add(cacheKey);
    }

    private static void TouchIfStale(string path)
    {
        try
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (nowUtc - File.GetLastWriteTimeUtc(path) > TouchInterval)
                File.SetLastWriteTimeUtc(path, nowUtc);
        }
        catch
        {
            // best-effort timestamp refresh
        }
    }

    private static bool TryDeleteAndMeasure(FileInfo file, long length, ref int deletedCount, ref long freedBytes)
    {
        try
        {
            file.Delete();
            deletedCount++;
            freedBytes += length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetEntryPath(string cacheKey) => Path.Combine(CacheDir, cacheKey + ".mcache");

    private static void AppendFileIdentity(StringBuilder sb, string label, string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            FileInfo fi = new(filePath);
            if (fi.Exists)
                sb.Append('|').Append(label).Append('=').Append(fi.Name).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks);
        }
        catch
        {
            // ignore inaccessible path
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // ignore
        }
    }
}
#endif
