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
            DirectoryInfo stagingDir = new(Path.Combine(backupRoot.FullName, this.archiveStem));
            if (zipFile.Exists || stagingDir.Exists)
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

            foreach (DirectoryInfo saveFolder in saveFolders)
                CopyDirectoryRecursive(saveFolder, Path.Combine(stagingDir.FullName, saveFolder.Name));

            try
            {
                ZipFile.CreateFromDirectory(stagingDir.FullName, zipFile.FullName, CompressionLevel.Fastest, includeBaseDirectory: false);
                stagingDir.Delete(recursive: true);
                this.Monitor.Log($"Backed up saves to {zipFile.FullName}.");
            }
            catch (Exception compressEx)
            {
                this.Monitor.Log($"Backed up saves to {stagingDir.FullName} (compression failed: {compressEx.Message}).");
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
            foreach (FileSystemInfo stale in backupRoot.GetFileSystemInfos().OrderByDescending(static e => e.CreationTimeUtc).Skip(RetainedBackupCount))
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
}
#endif
