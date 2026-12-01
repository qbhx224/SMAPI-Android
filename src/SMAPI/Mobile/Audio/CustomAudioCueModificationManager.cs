using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI.Framework;
using StardewModdingAPI.Internal;
using StardewModdingAPI.Mobile.Facade;
using StardewValley;
using StardewValley.Audio;
using StardewValley.Extensions;
using StardewValley.GameData;

namespace StardewModdingAPI.Mobile.Audio;

[HarmonyPatch]
internal class CustomAudioCueModificationManager : AudioCueModificationManager
{
    public enum LoadStage
    {
        None,
        Loading,
        Loaded,
    }

    private readonly struct PreparedTrack
    {
        public string FilePath { get; }
        public bool IsStreamedVorbis { get; }
        public bool IsVorbisPcm { get; }
        public DecodedPcmAudio DecodedPcm { get; }
        public OggStreamMetadata StreamMetadata { get; }
        public Exception? Error { get; }

        public PreparedTrack(
            string filePath,
            bool isStreamedVorbis = false,
            bool isVorbisPcm = false,
            DecodedPcmAudio decodedPcm = default,
            OggStreamMetadata streamMetadata = default,
            Exception? error = null)
        {
            this.FilePath = filePath;
            this.IsStreamedVorbis = isStreamedVorbis;
            this.IsVorbisPcm = isVorbisPcm;
            this.DecodedPcm = decodedPcm;
            this.StreamMetadata = streamMetadata;
            this.Error = error;
        }
    }

    private readonly record struct CueChange(string Key, AudioCueData Data, string[] FilePaths, string Signature);

    private sealed class CueBatch(int pendingCueCount)
    {
        public int PendingCueCount { get; } = pendingCueCount;
        public int CompletedCueCount;
    }

    public static CustomAudioCueModificationManager Instance { get; private set; } = null!;
    private readonly IMonitor monitor;

    public LoadStage loadStage = LoadStage.None;
    private readonly ConcurrentDictionary<string, CueDefinition> cueLoadedDict = new();
    private readonly ConcurrentDictionary<string, string> appliedCueSignatures = new();
    private CueBatch? activeBatch;
    private int updateHookActive;

    public CustomAudioCueModificationManager()
    {
        Instance = this;
        this.monitor = SCore.Instance.SMAPIMonitor;
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(AudioCueModificationManager), nameof(OnStartup))]
    private static bool Prefix_OnStartup()
    {
        Instance.MyStartUp();
        return false;
    }

    private void MyStartUp()
    {
        this.monitor.Log("Starting load cueModificationData...");
        this.cueModificationData = DataLoader.AudioChanges(Game1.content);
        this.ApplyAllCueModifications();
    }

    public override void ApplyAllCueModifications()
    {
        // A newer asset invalidation supersedes queued work even when it has no changes to apply.
        Volatile.Write(ref this.activeBatch, null);
        try
        {
            var entries = this.cueModificationData.ToArray();
            var changedEntries = new List<CueChange>();
            var soundBank = (Game1.soundBank as SoundBankWrapper)?.GetSoundBank();
            foreach (var (key, data) in entries)
            {
                string signature = this.ComputeCueSignature(data, out string[] filePaths);
                if (this.appliedCueSignatures.TryGetValue(key, out string? appliedSignature)
                    && appliedSignature == signature
                    && this.cueLoadedDict.TryGetValue(key, out CueDefinition? loadedCue)
                    && soundBank?.Exists(data.Id) == true
                    && ReferenceEquals(soundBank.GetCueDefinition(data.Id), loadedCue))
                {
                    continue;
                }

                changedEntries.Add(new CueChange(key, data, filePaths, signature));
            }

            if (changedEntries.Count == 0)
            {
                this.FinishBatch();
                this.monitor.Log($"[AudioPcmCache] Skipped {entries.Length} unchanged audio cue(s).", LogLevel.Trace);
                return;
            }

            var batch = new CueBatch(changedEntries.Count);
            Volatile.Write(ref this.activeBatch, batch);
            this.loadStage = LoadStage.Loading;
            if (Interlocked.CompareExchange(ref this.updateHookActive, 1, 0) == 0)
                AndroidGameLoopManager.RegisterOnGameUpdating(this.OnGameUpdating);

            int skipped = entries.Length - changedEntries.Count;
            Task.Run(() => this.PrepareAndEnqueueAll(changedEntries, batch, skipped));
        }
        catch (Exception ex)
        {
            this.FinishBatch();
            this.monitor.Log(ex.GetLogSummary(), LogLevel.Error);
        }
    }

    private string ComputeCueSignature(AudioCueData data, out string[] filePaths)
    {
        var signature = new StringBuilder();
        AppendValue(signature, data.Id);
        AppendValue(signature, data.Category);
        signature.Append(data.Looped).Append('|')
            .Append(data.UseReverb).Append('|')
            .Append(data.StreamedVorbis).Append('|');

        if (data.FilePaths is { Count: > 0 } paths)
        {
            filePaths = new string[paths.Count];
            for (int i = 0; i < paths.Count; i++)
            {
                var file = new FileInfo(this.GetFilePath(paths[i]));
                filePaths[i] = file.FullName;
                AppendValue(signature, file.FullName);
                if (file.Exists)
                    signature.Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks).Append('|');
                else
                    signature.Append("missing|");
            }
        }
        else
        {
            filePaths = Array.Empty<string>();
        }

        return signature.ToString();

        static void AppendValue(StringBuilder signature, string? value)
        {
            signature.Append(value?.Length ?? -1).Append(':').Append(value);
        }
    }

    private void PrepareAndEnqueueAll(List<CueChange> entries, CueBatch batch, int skipped)
    {
        Stopwatch sw = Stopwatch.StartNew();
        int cacheHits = 0;
        int decodedCount = 0;
        int streamedCount = 0;
        int maxWorkers = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

        try
        {
            Parallel.ForEach(
                entries,
                new ParallelOptions { MaxDegreeOfParallelism = maxWorkers },
                entry =>
                {
                    if (Volatile.Read(ref this.activeBatch) != batch)
                        return;

                    var tracks = PrepareTracks(entry.FilePaths, entry.Data.StreamedVorbis, out int hits, out int decoded, out int streamed);
                    Interlocked.Add(ref cacheHits, hits);
                    Interlocked.Add(ref decodedCount, decoded);
                    Interlocked.Add(ref streamedCount, streamed);

                    if (Volatile.Read(ref this.activeBatch) != batch)
                        return;

                    AndroidSModHooks.AddTaskRunOnMainThread(() =>
                    {
                        try
                        {
                            if (Volatile.Read(ref this.activeBatch) == batch)
                                this.CommitCueOnGameThread(entry.Key, entry.Data, tracks, entry.Signature);
                        }
                        finally
                        {
                            Interlocked.Increment(ref batch.CompletedCueCount);
                        }
                    }, $"Apply CueModify key: {entry.Key}");
                }
            );
        }
        catch (Exception ex)
        {
            this.monitor.Log($"Background audio preparation failed: {ex.GetLogSummary()}", LogLevel.Error);
            Volatile.Write(ref batch.CompletedCueCount, batch.PendingCueCount);
        }
        finally
        {
            sw.Stop();
            this.monitor.Log(
                $"[AudioPcmCache] Prepared {entries.Count} audio cue(s) off game thread in {sw.ElapsedMilliseconds}ms " +
                $"(skipped={skipped}, cacheHits={cacheHits}, decoded={decodedCount}, streamed={streamedCount}, workers={maxWorkers})."
            );
        }
    }

    private bool OnGameUpdating(GameTime time)
    {
        var batch = Volatile.Read(ref this.activeBatch);
        if (batch != null && Volatile.Read(ref batch.CompletedCueCount) < batch.PendingCueCount)
            return true;

        this.FinishBatch();
        return false;
    }

    private void FinishBatch()
    {
        Volatile.Write(ref this.activeBatch, null);
        this.loadStage = LoadStage.Loaded;
        if (Interlocked.Exchange(ref this.updateHookActive, 0) == 1)
            AndroidGameLoopManager.UnregisterOnGameUpdating(this.OnGameUpdating);
    }

    public override void ApplyCueModification(string key)
    {
        if (!this.cueModificationData.TryGetValue(key, out AudioCueData? data))
            return;

        string signature = this.ComputeCueSignature(data, out string[] filePaths);
        var tracks = PrepareTracks(filePaths, data.StreamedVorbis, out _, out _, out _);
        this.CommitCueOnGameThread(key, data, tracks, signature);
    }

    private static PreparedTrack[] PrepareTracks(
        string[] filePaths, bool streamedVorbis, out int cacheHits, out int decodedCount, out int streamedCount)
    {
        cacheHits = 0;
        decodedCount = 0;
        streamedCount = 0;
        if (filePaths.Length == 0)
            return Array.Empty<PreparedTrack>();

        var tracks = new PreparedTrack[filePaths.Length];
        for (int i = 0; i < filePaths.Length; i++)
        {
            string filePath = filePaths[i];
            if (!Path.GetExtension(filePath).EqualsIgnoreCase(".ogg"))
            {
                tracks[i] = new PreparedTrack(filePath);
                continue;
            }

            try
            {
                if (streamedVorbis)
                {
                    var metadata = OggStreamSoundEffect.ProbeMetadata(filePath);
                    tracks[i] = new PreparedTrack(filePath, isStreamedVorbis: true, streamMetadata: metadata);
                    streamedCount++;
                    continue;
                }

                DecodedPcmAudio pcm = AudioPcmCache.LoadOrDecodeVorbis(filePath, out bool hit);
                tracks[i] = new PreparedTrack(filePath, isVorbisPcm: true, decodedPcm: pcm);
                if (hit)
                    cacheHits++;
                else
                    decodedCount++;
            }
            catch (Exception ex)
            {
                tracks[i] = new PreparedTrack(filePath, error: ex);
            }
        }

        return tracks;
    }

    private void CommitCueOnGameThread(string key, AudioCueData modificationData, PreparedTrack[] preparedTracks, string signature)
    {
        this.appliedCueSignatures.TryRemove(key, out _);
        try
        {
            bool isModification = false;
            bool allTracksLoaded = true;
            int categoryIndex = Game1.audioEngine.IAudioEngine_GetCategoryIndex("Default");
            SoundBankWrapper? soundBankWrapper = Game1.soundBank as SoundBankWrapper;
            if (soundBankWrapper is null)
                return;

            SoundBank soundBank = soundBankWrapper.GetSoundBank();
            CueDefinition cueDefinition;

            if (soundBank.Exists(modificationData.Id))
            {
                cueDefinition = soundBank.GetCueDefinition(modificationData.Id);
                isModification = true;
            }
            else
            {
                cueDefinition = new CueDefinition { name = modificationData.Id };
            }

            if (modificationData.Category != null)
                categoryIndex = Game1.audioEngine.IAudioEngine_GetCategoryIndex(modificationData.Category);

            if (preparedTracks.Length > 0)
            {
                SoundEffect[] effects = new SoundEffect[preparedTracks.Length];
                int validCount = 0;

                for (int i = 0; i < preparedTracks.Length; i++)
                {
                    PreparedTrack track = preparedTracks[i];
                    try
                    {
                        if (track.Error != null)
                            throw track.Error;

                        SoundEffect soundEffect;
                        if (track.IsStreamedVorbis)
                            soundEffect = OggStreamSoundEffect.CreateFromMetadata(track.FilePath, track.StreamMetadata);
                        else if (track.IsVorbisPcm)
                            soundEffect = SoundEffectVorbis.CreateFromDecodedPcm(track.DecodedPcm);
                        else
                            soundEffect = SoundEffect.FromFile(track.FilePath);

                        effects[validCount++] = soundEffect;
                    }
                    catch (Exception e)
                    {
                        Game1.log.Error("Error loading sound: " + track.FilePath, e);
                    }
                }

                if (validCount != effects.Length)
                {
                    allTracksLoaded = false;
                    Array.Resize(ref effects, validCount);
                }

                cueDefinition.SetSound(effects, categoryIndex, modificationData.Looped, modificationData.UseReverb);
                if (isModification)
                    cueDefinition.OnModified?.Invoke();
            }

            soundBank.AddCue(cueDefinition);
            this.cueLoadedDict[key] = cueDefinition;
            if (allTracksLoaded)
                this.appliedCueSignatures[key] = signature;
        }
        catch (NoAudioHardwareException)
        {
            Game1.log.Warn("Can't apply modifications for audio cue '" + key + "' because there's no audio hardware available.");
        }
        catch (Exception ex)
        {
            this.monitor.Log(ex.ToString(), LogLevel.Error);
        }
    }
}
