#if SMAPI_FOR_ANDROID
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using StardewModdingAPI.Internal;

namespace StardewModdingAPI.Mobile.Compat;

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

    private static readonly string CacheDir = Path.Combine(EarlyConstants.ExternalFilesDir, ".smapi-cache", "mod-rewrite-v1");
    private static string? cachedPipelineFingerprint;
    private static readonly object FingerprintLock = new();

    internal static string GetPipelineFingerprint(bool rewriteMods, bool paranoidMode)
    {
        lock (FingerprintLock)
        {
            if (cachedPipelineFingerprint != null)
                return cachedPipelineFingerprint;

            StringBuilder sb = new(512);
            sb.Append("v").Append(FormatVersion);
            sb.Append("|smapi=").Append(Constants.ApiVersion);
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
                    string[] dlls = Directory.GetFiles(modFixesDir, "*.dll", SearchOption.AllDirectories);
                    Array.Sort(dlls, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < dlls.Length; i++)
                        AppendFileIdentity(sb, "fix", dlls[i]);
                }
            }
            catch
            {
                // best-effort plugin scan
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            cachedPipelineFingerprint = Convert.ToHexString(hash);
            return cachedPipelineFingerprint;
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
        }
        catch
        {
            TryDeleteQuietly(tempPath);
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
