using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        public Exception? Error { get; }

        public PreparedTrack(string filePath, bool isStreamedVorbis, bool isVorbisPcm, DecodedPcmAudio decodedPcm, Exception? error)
        {
            this.FilePath = filePath;
            this.IsStreamedVorbis = isStreamedVorbis;
            this.IsVorbisPcm = isVorbisPcm;
            this.DecodedPcm = decodedPcm;
            this.Error = error;
        }
    }

    public static CustomAudioCueModificationManager Instance { get; private set; } = null!;
    private readonly IMonitor monitor;

    public LoadStage loadStage = LoadStage.None;
    private readonly ConcurrentDictionary<string, CueDefinition> cueLoadedDict = new();
    private int pendingCueCount;
    private int completedCueCount;
    private int activeBatchId;
    private int overlayActive;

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
        try
        {
            if (this.cueModificationData.Count == 0)
            {
                this.loadStage = LoadStage.Loaded;
                return;
            }

            this.loadStage = LoadStage.Loading;
            int batchId = Interlocked.Increment(ref this.activeBatchId);
            KeyValuePair<string, AudioCueData>[] entries = this.cueModificationData.ToArray();
            Volatile.Write(ref this.pendingCueCount, entries.Length);
            Volatile.Write(ref this.completedCueCount, 0);

            if (Interlocked.CompareExchange(ref this.overlayActive, 1, 0) == 0)
            {
                AndroidModLoaderManager.StartLoggerToScreen();
                AndroidGameLoopManager.RegisterOnGameUpdating(this.OnGameUpdating);
            }

            // Prepare PCM off the game thread with bounded parallelism, then submit only fast OpenAL uploads to the game thread.
            Task.Run(() => this.PrepareAndEnqueueAll(entries, batchId));
        }
        catch (Exception ex)
        {
            this.monitor.Log(ex.GetLogSummary(), LogLevel.Error);
        }
    }

    private void PrepareAndEnqueueAll(KeyValuePair<string, AudioCueData>[] entries, int batchId)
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
                    if (Volatile.Read(ref this.activeBatchId) != batchId)
                        return;

                    string key = entry.Key;
                    AudioCueData data = entry.Value;
                    PreparedTrack[]? preparedTracks = null;

                    if (data.FilePaths is { Count: > 0 })
                    {
                        preparedTracks = new PreparedTrack[data.FilePaths.Count];
                        for (int i = 0; i < data.FilePaths.Count; i++)
                        {
                            string filePath = this.GetFilePath(data.FilePaths[i]);
                            bool vorbis = Path.GetExtension(filePath).EqualsIgnoreCase(".ogg");
                            if (vorbis && !data.StreamedVorbis)
                            {
                                try
                                {
                                    DecodedPcmAudio pcm = AudioPcmCache.LoadOrDecodeVorbis(filePath, out bool hit);
                                    if (hit)
                                        Interlocked.Increment(ref cacheHits);
                                    else
                                        Interlocked.Increment(ref decodedCount);

                                    preparedTracks[i] = new PreparedTrack(filePath, isStreamedVorbis: false, isVorbisPcm: true, pcm, error: null);
                                }
                                catch (Exception ex)
                                {
                                    preparedTracks[i] = new PreparedTrack(filePath, isStreamedVorbis: false, isVorbisPcm: true, default, ex);
                                }
                            }
                            else
                            {
                                bool streamed = vorbis && data.StreamedVorbis;
                                if (streamed)
                                    Interlocked.Increment(ref streamedCount);
                                preparedTracks[i] = new PreparedTrack(filePath, isStreamedVorbis: streamed, isVorbisPcm: false, default, error: null);
                            }
                        }
                    }

                    PreparedTrack[]? capturedTracks = preparedTracks;
                    AndroidSModHooks.AddTaskRunOnMainThread(() =>
                    {
                        try
                        {
                            if (Volatile.Read(ref this.activeBatchId) == batchId)
                                this.CommitCueOnGameThread(key, data, capturedTracks);
                        }
                        finally
                        {
                            if (Volatile.Read(ref this.activeBatchId) == batchId)
                                Interlocked.Increment(ref this.completedCueCount);
                        }
                    }, $"Apply CueModify key: {key}");
                }
            );
        }
        catch (Exception ex)
        {
            this.monitor.Log($"Background audio preparation failed: {ex.GetLogSummary()}", LogLevel.Error);
            if (Volatile.Read(ref this.activeBatchId) == batchId)
                Volatile.Write(ref this.completedCueCount, entries.Length);
        }
        finally
        {
            sw.Stop();
            this.monitor.Log(
                $"[AudioPcmCache] Prepared {entries.Length} audio cue(s) off game thread in {sw.ElapsedMilliseconds}ms " +
                $"(cacheHits={cacheHits}, decoded={decodedCount}, streamed={streamedCount}, workers={maxWorkers})."
            );
        }
    }

    private bool OnGameUpdating(GameTime time)
    {
        if (Volatile.Read(ref this.completedCueCount) >= Volatile.Read(ref this.pendingCueCount))
        {
            this.loadStage = LoadStage.Loaded;
            if (Interlocked.Exchange(ref this.overlayActive, 0) == 1)
            {
                AndroidGameLoopManager.UnregisterOnGameUpdating(this.OnGameUpdating);
                AndroidModLoaderManager.StopLoggerToScreen();
            }
            return false;
        }

        return true;
    }

    public override void ApplyCueModification(string key)
    {
        if (!this.cueModificationData.TryGetValue(key, out AudioCueData? data))
            return;

        PreparedTrack[]? tracks = null;
        if (data.FilePaths is { Count: > 0 })
        {
            tracks = new PreparedTrack[data.FilePaths.Count];
            for (int i = 0; i < data.FilePaths.Count; i++)
            {
                string filePath = this.GetFilePath(data.FilePaths[i]);
                bool vorbis = Path.GetExtension(filePath).EqualsIgnoreCase(".ogg");
                if (vorbis && !data.StreamedVorbis)
                {
                    try
                    {
                        DecodedPcmAudio pcm = AudioPcmCache.LoadOrDecodeVorbis(filePath, out _);
                        tracks[i] = new PreparedTrack(filePath, isStreamedVorbis: false, isVorbisPcm: true, pcm, error: null);
                    }
                    catch (Exception ex)
                    {
                        tracks[i] = new PreparedTrack(filePath, isStreamedVorbis: false, isVorbisPcm: true, default, ex);
                    }
                }
                else
                {
                    tracks[i] = new PreparedTrack(filePath, isStreamedVorbis: vorbis && data.StreamedVorbis, isVorbisPcm: false, default, error: null);
                }
            }
        }

        this.CommitCueOnGameThread(key, data, tracks);
    }

    private void CommitCueOnGameThread(string key, AudioCueData modificationData, PreparedTrack[]? preparedTracks)
    {
        try
        {
            bool isModification = false;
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

            if (preparedTracks is { Length: > 0 })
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
                            soundEffect = OggStreamSoundEffect.CreateOggStreamFromFileName(track.FilePath);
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
                    Array.Resize(ref effects, validCount);

                cueDefinition.SetSound(effects, categoryIndex, modificationData.Looped, modificationData.UseReverb);
                if (isModification)
                    cueDefinition.OnModified?.Invoke();
            }

            soundBank.AddCue(cueDefinition);
            this.cueLoadedDict.TryAdd(key, cueDefinition);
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
