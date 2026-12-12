#if SMAPI_FOR_ANDROID
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Mobile;
using StardewValley;

namespace StardewModdingAPI.AndroidRuntime.Save;

/// <summary>Creates daily rolling zip backups of Stardew Valley save folders on Android startup.</summary>
internal sealed class AndroidSaveArchiveService
{
    private const int RetainedBackupCount = 5;

    private readonly string backupDirectory = Path.Combine(EarlyConstants.ExternalFilesDir, "save-backups");
    private readonly string archiveStem =
        $"{DateTime.UtcNow:yyyy-MM-dd} - SMAPI {Constants.ApiVersionForAndroid} - {SMAPIAndroidBuild.BuildCode} with Stardew Valley {Game1.version}";

    private IMonitor Monitor => SCore.Instance.SMAPIMonitor;

    public void StartBackgroundBackup()
    {
        this.Monitor.Log("Starting daily save backup...");
        try
        {
            DirectoryInfo targetRoot = new(this.backupDirectory);
            targetRoot.Create();

            Task.Run(() =>
            {
                this.WriteDailyArchive(targetRoot);
                this.PruneExpiredBackups(targetRoot);
            });
        }
        catch (Exception ex)
        {
            this.Monitor.Log($"Failed to start save backup: {ex}", LogLevel.Error);
        }
    }

    private void WriteDailyArchive(DirectoryInfo backupRoot)
    {
        try
        {
            FileInfo zipFile = new(Path.Combine(backupRoot.FullName, this.archiveStem + ".zip"));
            if (zipFile.Exists)
            {
                this.Monitor.Log("Daily save backup already exists.");
                return;
            }

            DirectoryInfo savesRoot = new(Constants.SavesPath);
            if (!savesRoot.Exists)
            {
                this.Monitor.Log("No saves directory found.");
                return;
            }

            DirectoryInfo[] saveFolders = savesRoot
                .EnumerateDirectories()
                .Where(IsSaveFolder)
                .ToArray();

            if (saveFolders.Length == 0)
            {
                this.Monitor.Log("No saves found to back up.");
                return;
            }

            string token = Guid.NewGuid().ToString("N");
            DirectoryInfo stagingDir = new(Path.Combine(backupRoot.FullName, $".tmp-{this.archiveStem}-{token}"));
            string tempZipPath = Path.Combine(backupRoot.FullName, $".tmp-{this.archiveStem}-{token}.zip");

            try
            {
                foreach (DirectoryInfo saveFolder in saveFolders)
                    CopyDirectoryRecursive(saveFolder, Path.Combine(stagingDir.FullName, saveFolder.Name));

                ZipFile.CreateFromDirectory(stagingDir.FullName, tempZipPath, CompressionLevel.Fastest, includeBaseDirectory: false);
                VerifyArchive(tempZipPath);
                File.Move(tempZipPath, zipFile.FullName, overwrite: true);
                this.Monitor.Log($"Backed up saves to {zipFile.FullName}.");
            }
            catch (Exception compressEx)
            {
                TryDeleteFile(tempZipPath);
                this.Monitor.Log($"Couldn't complete daily save backup (will retry on next launch): {compressEx.Message}", LogLevel.Warn);
            }
            finally
            {
                TryDeleteDirectory(stagingDir.FullName);
            }
        }
        catch (Exception ex)
        {
            this.Monitor.Log("Couldn't back up saves (see log for details).", LogLevel.Warn);
            this.Monitor.Log(ex.ToString());
        }
    }

    private void PruneExpiredBackups(DirectoryInfo backupRoot)
    {
        try
        {
            foreach (FileSystemInfo entry in backupRoot.GetFileSystemInfos())
            {
                if (entry.Name.StartsWith(".tmp-", StringComparison.OrdinalIgnoreCase))
                {
                    if (entry is DirectoryInfo tmpDir)
                        TryDeleteDirectory(tmpDir.FullName);
                    else
                        TryDeleteFile(entry.FullName);
                }
            }

            foreach (FileSystemInfo stale in backupRoot
                .GetFileSystemInfos()
                .Where(static e => !e.Name.StartsWith(".tmp-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static e => e.CreationTimeUtc)
                .Skip(RetainedBackupCount))
            {
                try
                {
                    this.Monitor.Log($"Pruning old save backup '{stale.Name}'...");
                    if (stale is DirectoryInfo dir)
                        dir.Delete(recursive: true);
                    else
                        stale.Delete();
                }
                catch (Exception ex)
                {
                    this.Monitor.Log($"Error deleting old save backup '{stale.Name}': {ex}", LogLevel.Error);
                }
            }
        }
        catch (Exception ex)
        {
            this.Monitor.Log($"Couldn't prune old save backups: {ex}", LogLevel.Warn);
        }
    }

    private static bool IsSaveFolder(DirectoryInfo dir)
    {
        int sep = dir.Name.LastIndexOf('_');
        return sep > 0 && ulong.TryParse(dir.Name.AsSpan(sep + 1), out _);
    }

    private static void CopyDirectoryRecursive(DirectoryInfo source, string destinationPath)
    {
        Directory.CreateDirectory(destinationPath);
        foreach (FileInfo file in source.EnumerateFiles())
            file.CopyTo(Path.Combine(destinationPath, file.Name), overwrite: true);

        foreach (DirectoryInfo child in source.EnumerateDirectories())
            CopyDirectoryRecursive(child, Path.Combine(destinationPath, child.Name));
    }

    private static void VerifyArchive(string zipPath)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        if (!archive.Entries.Any(static e => e.Length > 0))
            throw new InvalidDataException("Generated save backup archive contains no non-empty entries.");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
#endif
