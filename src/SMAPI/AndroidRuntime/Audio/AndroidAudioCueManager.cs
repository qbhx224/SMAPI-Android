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
using StardewValley;
using StardewValley.Audio;
using StardewValley.Extensions;
using StardewValley.GameData;

namespace StardewModdingAPI.AndroidRuntime.Audio;

[HarmonyPatch]
internal class AndroidAudioCueManager : AudioCueModificationManager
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
        public VorbisStreamMetadata StreamMetadata { get; }
        public Exception? Error { get; }

        public PreparedTrack(
            string filePath,
            bool isStreamedVorbis = false,
            bool isVorbisPcm = false,
            DecodedPcmAudio decodedPcm = default,
            VorbisStreamMetadata streamMetadata = default,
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

    private readonly record struct CueSnapshot(
        string Key, string Id, string? Category, bool Looped, bool UseReverb, bool StreamedVorbis,
        string[] FilePaths, string? AppliedSignature
    );

    private readonly record struct CueChange(CueSnapshot Cue, string Signature);

    private sealed class CueBatch
    {
        // Negative until the worker knows which cues actually changed.
        public int PendingCueCount = -1;
        public int CompletedCueCount;
    }

    public static AndroidAudioCueManager Instance { get; private set; } = null!;
    private readonly IMonitor monitor;

    public LoadStage loadStage = LoadStage.None;
    private readonly ConcurrentDictionary<string, CueDefinition> cueLoadedDict = new();
    private readonly ConcurrentDictionary<string, string> appliedCueSignatures = new();
    private CueBatch? activeBatch;
    private int updateHookActive;

    public AndroidAudioCueManager()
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
        var batch = new CueBatch();
        Interlocked.Exchange(ref this.activeBatch, batch);
        if (StardewModdingAPI.AndroidRuntime.Host.AndroidThreadAffinity.IsOnBackgroundThread)
            StardewModdingAPI.AndroidRuntime.Loop.AndroidModHooks.EnqueueMainThreadTask(() => this.CaptureCueBatch(batch), "Snapshot audio cues");
        else
            this.CaptureCueBatch(batch);
    }

    private void CaptureCueBatch(CueBatch batch)
    {
        if (Volatile.Read(ref this.activeBatch) != batch)
            return;

        try
        {
            var entries = new List<CueSnapshot>(this.cueModificationData.Count);
            var soundBank = (Game1.soundBank as SoundBankWrapper)?.UnwrapSoundBank();
            var effectiveCueOwner = new Dictionary<string, string>(this.cueModificationData.Count, StringComparer.Ordinal);
            foreach (var (key, data) in this.cueModificationData)
            {
                if (!string.IsNullOrEmpty(data.Id))
                    effectiveCueOwner[data.Id] = key;
            }
            foreach (var (key, data) in this.cueModificationData)
            {
                if (!string.IsNullOrEmpty(data.Id)
                    && effectiveCueOwner.TryGetValue(data.Id, out string? activeEntryKey)
                    && !string.Equals(key, activeEntryKey, StringComparison.Ordinal))
                    continue;

                string? appliedSignature = this.appliedCueSignatures.TryGetValue(key, out string? signature)
                    && this.cueLoadedDict.TryGetValue(key, out CueDefinition? loadedCue)
                    && soundBank?.Exists(data.Id) == true
                    && ReferenceEquals(soundBank.GetCueDefinition(data.Id), loadedCue)
                    ? signature : null;
                entries.Add(this.CaptureCue(key, data, appliedSignature));
            }

            if (Volatile.Read(ref this.activeBatch) != batch)
                return;
            if (entries.Count == 0)
            {
                this.FinishBatch(batch);
                return;
            }

            this.loadStage = LoadStage.Loading;
            if (Interlocked.CompareExchange(ref this.updateHookActive, 1, 0) == 0)
                StardewModdingAPI.AndroidRuntime.Loop.AndroidGameLoopHost.RegisterTick(this.OnGameUpdating);

            Task.Run(() => this.PrepareCueBatch(entries, batch));
        }
        catch (Exception ex)
        {
            this.FinishBatch(batch);
            this.monitor.Log(ex.GetLogSummary(), LogLevel.Error);
        }
    }

    private CueSnapshot CaptureCue(string key, AudioCueData data, string? appliedSignature = null)
    {
        string[] filePaths = data.FilePaths is { Count: > 0 } paths
            ? paths.Select(path => Path.GetFullPath(this.GetFilePath(path))).ToArray()
            : Array.Empty<string>();
        bool preferStreaming = data.StreamedVorbis || string.Equals(data.Category, "Music", StringComparison.OrdinalIgnoreCase);
        return new CueSnapshot(key, data.Id, data.Category, data.Looped, data.UseReverb, preferStreaming, filePaths, appliedSignature);
    }

    private static string ComputeCueSignature(CueSnapshot data)
    {
        var signature = new StringBuilder();
        AppendValue(signature, data.Id);
        AppendValue(signature, data.Category);
        signature.Append(data.Looped).Append('|')
            .Append(data.UseReverb).Append('|')
            .Append(data.StreamedVorbis).Append('|');

        foreach (string filePath in data.FilePaths)
        {
            var file = new FileInfo(filePath);
            AppendValue(signature, filePath);
            if (file.Exists)
                signature.Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks).Append('|');
            else
                signature.Append("missing|");
        }

        return signature.ToString();

        static void AppendValue(StringBuilder signature, string? value)
        {
            signature.Append(value?.Length ?? -1).Append(':').Append(value);
        }
    }

    private void PrepareCueBatch(List<CueSnapshot> entries, CueBatch batch)
    {
        try
        {
            var changedEntries = new List<CueChange>();
            foreach (CueSnapshot entry in entries)
            {
                if (Volatile.Read(ref this.activeBatch) != batch)
                    return;

                string signature = ComputeCueSignature(entry);
                if (signature != entry.AppliedSignature)
                    changedEntries.Add(new CueChange(entry, signature));
            }

            Volatile.Write(ref batch.PendingCueCount, changedEntries.Count);
            if (changedEntries.Count > 0)
                this.PrepareAndEnqueueAll(changedEntries, batch, entries.Count - changedEntries.Count);
            else
                this.monitor.Log($"[AudioPcmCache] Skipped {entries.Count} unchanged audio cue(s).", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref batch.PendingCueCount, 0);
            this.monitor.Log($"Background audio signature check failed: {ex.GetLogSummary()}", LogLevel.Error);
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

                    var tracks = PrepareTracks(entry.Cue.FilePaths, entry.Cue.StreamedVorbis, out int hits, out int decoded, out int streamed);
                    Interlocked.Add(ref cacheHits, hits);
                    Interlocked.Add(ref decodedCount, decoded);
                    Interlocked.Add(ref streamedCount, streamed);

                    if (Volatile.Read(ref this.activeBatch) != batch)
                        return;

                    StardewModdingAPI.AndroidRuntime.Loop.AndroidModHooks.EnqueueMainThreadTask(() =>
                    {
                        try
                        {
                            if (Volatile.Read(ref this.activeBatch) == batch)
                                this.CommitCueOnGameThread(entry.Cue, tracks, entry.Signature);
                        }
                        finally
                        {
                            Interlocked.Increment(ref batch.CompletedCueCount);
                        }
                    }, $"Apply CueModify key: {entry.Cue.Key}");
                }
            );
        }
        catch (Exception ex)
        {
            this.monitor.Log($"Background audio preparation failed: {ex.GetLogSummary()}", LogLevel.Error);
            Volatile.Write(ref batch.PendingCueCount, 0);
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
        if (batch is null)
            return false;

        int pending = Volatile.Read(ref batch.PendingCueCount);
        if (pending < 0 || Volatile.Read(ref batch.CompletedCueCount) < pending)
            return true;

        this.FinishBatch(batch);
        return false;
    }

    private void FinishBatch(CueBatch batch)
    {
        if (Interlocked.CompareExchange(ref this.activeBatch, null, batch) != batch)
            return;

        this.loadStage = LoadStage.Loaded;
        if (Interlocked.Exchange(ref this.updateHookActive, 0) == 1)
            StardewModdingAPI.AndroidRuntime.Loop.AndroidGameLoopHost.UnregisterTick(this.OnGameUpdating);
    }

    public override void ApplyCueModification(string key)
    {
        if (!this.cueModificationData.TryGetValue(key, out AudioCueData? data))
            return;

        CueSnapshot cue = this.CaptureCue(key, data);
        string signature = ComputeCueSignature(cue);
        var tracks = PrepareTracks(cue.FilePaths, cue.StreamedVorbis, out _, out _, out _);
        this.CommitCueOnGameThread(cue, tracks, signature);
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
                    var metadata = AndroidOggStreamEffect.ProbeMetadata(filePath);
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

    private void CommitCueOnGameThread(CueSnapshot modificationData, PreparedTrack[] preparedTracks, string signature)
    {
        string key = modificationData.Key;
        string cueId = modificationData.Id;
        string cueContext = $"audio cue '{cueId}' (key '{key}')";
        this.appliedCueSignatures.TryRemove(key, out _);
        string phase = "resolving the cue and audio category";
        SoundEffect[]? effects = null;
        bool soundsAttached = false;
        try
        {
            bool isModification = false;
            bool allTracksLoaded = true;
            int categoryIndex = Game1.audioEngine.GetCategoryIndex("Default");
            SoundBankWrapper? soundBankWrapper = Game1.soundBank as SoundBankWrapper;
            if (soundBankWrapper is null)
                return;

            SoundBank soundBank = soundBankWrapper.UnwrapSoundBank();
            CueDefinition cueDefinition;

            if (soundBank.Exists(cueId))
            {
                cueDefinition = soundBank.GetCueDefinition(cueId);
                isModification = true;
            }
            else
            {
                cueDefinition = new CueDefinition { name = cueId };
            }

            if (modificationData.Category != null)
                categoryIndex = Game1.audioEngine.GetCategoryIndex(modificationData.Category);

            if (preparedTracks.Length > 0)
            {
                phase = "loading tracks";
                effects = new SoundEffect[preparedTracks.Length];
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
                            soundEffect = AndroidOggStreamEffect.CreateFromMetadata(track.FilePath, track.StreamMetadata);
                        else if (track.IsVorbisPcm)
                            soundEffect = AndroidVorbisSoundEffect.CreateFromDecodedPcm(track.DecodedPcm);
                        else
                            soundEffect = SoundEffect.FromFile(track.FilePath);

                        effects[validCount++] = soundEffect;
                    }
                    catch (Exception e)
                    {
                        Game1.log.Error($"Error loading track '{track.FilePath}' for {cueContext}.", e);
                    }
                }

                if (validCount == 0)
                {
                    string outcome = isModification ? "Keeping the existing cue." : "Skipping cue registration.";
                    this.monitor.Log($"All {preparedTracks.Length} tracks failed to load for {cueContext}. {outcome}", LogLevel.Warn);
                    return;
                }

                if (validCount != effects.Length)
                {
                    allTracksLoaded = false;
                    Array.Resize(ref effects, validCount);
                }

                phase = "replacing cue sounds";
                ReplaceCueSoundsSafely(cueDefinition, effects, categoryIndex, modificationData.Looped, modificationData.UseReverb, out soundsAttached);
            }

            phase = "registering the cue";
            soundBank.AddCue(cueDefinition);

            phase = "recording the applied cue";
            this.cueLoadedDict[key] = cueDefinition;
            if (allTracksLoaded)
                this.appliedCueSignatures[key] = signature;

            if (isModification && soundsAttached)
            {
                try
                {
                    cueDefinition.OnModified?.Invoke();
                }
                catch (Exception ex)
                {
                    this.monitor.Log($"Error invoking the OnModified callback for {cueContext}: {ex}", LogLevel.Error);
                }
            }
        }
        catch (NoAudioHardwareException)
        {
            Game1.log.Warn($"No audio hardware available while {phase} for {cueContext}.");
        }
        catch (Exception ex)
        {
            this.monitor.Log($"Error while {phase} for {cueContext}: {ex}", LogLevel.Error);
        }
        finally
        {
            if (!soundsAttached && effects != null)
            {
                foreach (SoundEffect? effect in effects)
                {
                    try
                    {
                        effect?.Dispose();
                    }
                    catch
                    {
                        // Keep disposing the other unattached effects if one fails.
                    }
                }
            }
        }
    }

    private static void ReplaceCueSoundsSafely(CueDefinition cueDefinition, SoundEffect[] effects, int categoryIndex, bool looped, bool useReverb, out bool soundsAttached)
    {
        soundsAttached = false;
        var oldEffects = new List<SoundEffect>();
        foreach (XactSoundBankSound sound in cueDefinition.sounds)
        {
            if (sound.soundClips is null)
            {
                if (sound.soundBank?.GetSoundEffect(sound.waveBankIndex, sound.trackIndex) is { } oldEffect)
                    oldEffects.Add(oldEffect);
                continue;
            }

            foreach (XactClip? clip in sound.soundClips)
            {
                if (clip?.clipEvents is not { } clipEvents)
                    continue;

                foreach (ClipEvent? clipEvent in clipEvents)
                {
                    if (clipEvent is not PlayWaveEvent playWaveEvent || playWaveEvent.GetVariants() is not { } variants)
                        continue;

                    foreach (PlayWaveVariant? variant in variants)
                    {
                        if (variant?.GetSoundEffect() is { } oldEffect)
                            oldEffects.Add(oldEffect);
                    }
                }
            }
        }

        var replacement = new XactSoundBankSound(effects, categoryIndex, looped, useReverb);
        cueDefinition.sounds.Clear();
        cueDefinition.sounds.Add(replacement);
        soundsAttached = true;

        foreach (SoundEffect? effect in effects)
            effect?.AddDependency();

        foreach (SoundEffect effect in oldEffects)
            effect.RemoveDependency();
    }
}
