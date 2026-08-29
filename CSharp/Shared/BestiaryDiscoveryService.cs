using Barotrauma;
using AI_NPCs.Shared.Creatures;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace AI_NPCs.Shared.Bestiary;

public static partial class BestiaryDiscoveryService
{
    private const int CanvasSize = 512;
    private const int CanvasPadding = 28;
    private const int JpegQuality = 80;
    private const byte AlphaThreshold = 4;
    private const int PortraitWorkSliceMilliseconds = 4;
    private const int PortraitYieldMilliseconds = 1;
    private const long DecodedTextureCacheLimitBytes = 64L * 1024L * 1024L;
    private const int CurrentSummaryVersion = 1;
    private const int CurrentCreatureDescriptionVersion = 1;
    private const int CurrentPetDescriptionVersion = 1;
    private const int CurrentTargetingAdviceVersion = 1;
    private const int DescriptorSummaryLimit = 420;
    private static readonly TimeSpan GenerationRetryDelay = TimeSpan.FromMinutes(5.0);
    private static readonly TimeSpan GenerationTaskTimeout = TimeSpan.FromSeconds(30.0);

    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly Dictionary<string, GeneratedEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> RuntimeFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DateTime> GenerationRetryAfterUtc = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, SpawnContextDescriptor[]> SpawnContextCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, AfflictionMetadata> AfflictionMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> ItemNameCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> CuratedAliases = new(StringComparer.OrdinalIgnoreCase);
    private static readonly BestiaryLocalizationAliasIndex LocalizedCreatureNames = new();
    private static readonly Dictionary<string, string> LocalizationPackageRootsByName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> GlobalLocalizationPackageRoots = new();
    private static readonly HashSet<string> ActiveKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> SynchronizedDiscoveryKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ForcedPortraitKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> DeletedKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, PortraitPoseMode> RequestedPoseModes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> SpawnQueue = new();
    private static readonly HashSet<string> QueuedSpawnKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> VisionQueue = new();
    private static readonly HashSet<string> QueuedVisionKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<PortraitGenerationJob> ManualPortraitQueue = new();
    private static readonly Dictionary<string, ManualPortraitProgress> ManualPortraitProgressByKey =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, ManualDescriptionProgress> ManualDescriptionProgressByKey =
        new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool debugLoggingEnabled;
    private static readonly ConcurrentDictionary<string, byte> ReportedPersistentFailures = new(StringComparer.Ordinal);
    private static readonly BestiaryLogQueue PendingLogs = new();

    private static string modRoot = string.Empty;
    private static string catalogPath = string.Empty;
    private static string portraitDirectory = string.Empty;
    private static Task? generationTask;
    private static CancellationTokenSource? generationTaskCancellation;
    private static DateTime generationTaskStartedUtc;
    private static string generationTaskKey = string.Empty;
    private static string generationTaskName = string.Empty;
    private static CreatureSnapshot? generationTaskSnapshot;
    private static PortraitGenerationJob? generationTaskJob;
    private static bool generationTaskTimedOut;
    private static int catalogRevision;
    private static int curatedEntryCount;
    private static string vanillaLocalizationPackageRoot = string.Empty;
    private static bool initialized;
    private static bool shuttingDown;
    private static bool targetingGuidanceEnabled;

    public static void SetDebugLoggingEnabled(bool enabled)
    {
        debugLoggingEnabled = enabled;
    }

    public static void Initialize(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) { return; }
        string fullRoot = Path.GetFullPath(rootPath);
        lock (Sync)
        {
            if (initialized && string.Equals(modRoot, fullRoot, StringComparison.OrdinalIgnoreCase)) { return; }

            modRoot = fullRoot;
            catalogPath = Path.Combine(modRoot, "SaveData", "BestiaryModded.json");
            portraitDirectory = Path.Combine(modRoot, "SaveData", "BestiaryPortraits");
            Directory.CreateDirectory(Path.GetDirectoryName(catalogPath)!);
            Directory.CreateDirectory(portraitDirectory);

            Entries.Clear();
            RuntimeFingerprints.Clear();
            GenerationRetryAfterUtc.Clear();
            SpawnContextCache.Clear();
            AfflictionMetadataCache.Clear();
            ItemNameCache.Clear();
            CuratedAliases.Clear();
            LocalizedCreatureNames.Clear();
            LocalizationPackageRootsByName.Clear();
            GlobalLocalizationPackageRoots.Clear();
            vanillaLocalizationPackageRoot = string.Empty;
            curatedEntryCount = 0;
            ActiveKeys.Clear();
            SynchronizedDiscoveryKeys.Clear();
            ForcedPortraitKeys.Clear();
            DeletedKeys.Clear();
            RequestedPoseModes.Clear();
            SpawnQueue.Clear();
            QueuedSpawnKeys.Clear();
            VisionQueue.Clear();
            QueuedVisionKeys.Clear();
            ManualPortraitQueue.Clear();
            ManualPortraitProgressByKey.Clear();
            ManualDescriptionProgressByKey.Clear();
            generationTaskCancellation?.Cancel();
            generationTaskCancellation?.Dispose();
            generationTaskCancellation = null;
            generationTask = null;
            generationTaskJob = null;
            generationTaskTimedOut = false;
            PortraitComposer.ClearTextureCache();
            RegisterLocalizationPackages();
            LoadCuratedAliases();
            LoadGeneratedCatalog();
            QueueUnresolvedPortraits();
            catalogRevision++;
            initialized = true;
            shuttingDown = false;
            targetingGuidanceEnabled = false;
        }
        PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] automatic bestiary discovery initialized; entries=" + Entries.Count);
    }

    public static void SetTargetingGuidanceEnabled(bool enabled)
    {
        bool changed;
        bool enabledNow;
        bool catalogChanged = false;
        lock (Sync)
        {
            changed = enabled != targetingGuidanceEnabled;
            enabledNow = enabled && !targetingGuidanceEnabled;
            targetingGuidanceEnabled = enabled;
            if (enabledNow)
            {
                foreach ((string key, GeneratedEntry entry) in Entries)
                {
                    if (entry.Summary.IsPet == true ||
                        entry.TargetingVersion >= CurrentTargetingAdviceVersion)
                    {
                        continue;
                    }
                    if (!entry.TargetingPlan.HasAdvice || !HasTargetingPortrait(entry)) { continue; }
                    entry.Status = "portrait_ready";
                    entry.VisionAttempts = 0;
                    entry.VisionError = null;
                    QueueVisionLocked(key, entry);
                    catalogChanged = true;
                }
            }
            else if (changed)
            {
                foreach ((string key, GeneratedEntry entry) in Entries)
                {
                    if (NeedsVisionLocked(entry)) { continue; }
                    QueuedVisionKeys.Remove(key);
                    if (entry.Status == "described" &&
                        entry.VisionAttempts == 0 &&
                        entry.VisionError == null)
                    {
                        continue;
                    }
                    entry.Status = "described";
                    entry.VisionAttempts = 0;
                    entry.VisionError = null;
                    catalogChanged = true;
                }
            }
            if (catalogChanged) { SaveCatalogLocked(); }
        }

        if (catalogChanged) { Interlocked.Increment(ref catalogRevision); }
        if (!enabledNow) { return; }
        foreach (Character character in Character.CharacterList.ToArray())
        {
            if (character == null || character.Removed || character.IsHuman) { continue; }
            string key = BuildKey(character.SpeciesName.Value);
            bool needsTargetingAssets;
            lock (Sync)
            {
                needsTargetingAssets = Entries.TryGetValue(key, out GeneratedEntry? entry) &&
                    entry.Summary.IsPet != true &&
                    entry.TargetingVersion < CurrentTargetingAdviceVersion &&
                    (!entry.TargetingPlan.HasAdvice || !HasTargetingPortrait(entry));
            }
            if (needsTargetingAssets) { QueueSpawnKey(key); }
        }
        PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] creature aiming advice enabled");
    }

    public static void Tick()
    {
        FlushLogs();
        if (!initialized || shuttingDown) { return; }
        if (PumpPortraitWorker()) { return; }

        Character? candidate = GetNextSpawnedUnknownCharacter();
        if (candidate == null) { return; }

        CreatureSnapshot? snapshot;
        string candidateKey = BuildKey(candidate.SpeciesName.Value);
        try
        {
            bool summaryOnly;
            bool forcePortrait;
            PortraitPoseMode poseMode;
            string fingerprint = GetRuntimeFingerprint(candidateKey, candidate);
            lock (Sync)
            {
                forcePortrait = ForcedPortraitKeys.Contains(candidateKey);
                poseMode = RequestedPoseModes.TryGetValue(candidateKey, out PortraitPoseMode requestedPose)
                    ? requestedPose
                    : PortraitPoseMode.MidpointRest;
                bool targetingPortraitMissing = targetingGuidanceEnabled &&
                    Entries.TryGetValue(candidateKey, out GeneratedEntry? targetingEntry) &&
                    targetingEntry.Summary.IsPet != true &&
                    !HasTargetingPortrait(targetingEntry);
                summaryOnly = !forcePortrait &&
                    !targetingPortraitMissing &&
                    Entries.TryGetValue(candidateKey, out GeneratedEntry? existing) &&
                    string.IsNullOrWhiteSpace(existing.PortraitError) &&
                    string.Equals(existing.PrefabFingerprint, fingerprint, StringComparison.Ordinal) &&
                    File.Exists(ResolveStoredPath(existing.PortraitPath)) &&
                    (existing.SummaryVersion < CurrentSummaryVersion ||
                     (targetingGuidanceEnabled &&
                      existing.Summary.IsPet != true &&
                      existing.TargetingVersion < CurrentTargetingAdviceVersion &&
                      !existing.TargetingPlan.HasAdvice));
            }
            snapshot = CreateSnapshot(candidate, summaryOnly, poseMode);
        }
        catch (Exception ex)
        {
            lock (Sync) { GenerationRetryAfterUtc[candidateKey] = DateTime.UtcNow + GenerationRetryDelay; }
            QueueSpawnKey(candidateKey);
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] could not snapshot " + candidate.SpeciesName + ": " + ex.Message);
            return;
        }
        if (snapshot == null)
        {
            lock (Sync) { GenerationRetryAfterUtc[candidateKey] = DateTime.UtcNow + GenerationRetryDelay; }
            QueueSpawnKey(candidateKey);
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] no renderable ragdoll parts found for " + candidate.SpeciesName +
                "; retrying after " + GenerationRetryDelay.TotalMinutes.ToString("0", CultureInfo.InvariantCulture) + " minutes");
            return;
        }

        lock (Sync)
        {
            if (!ActiveKeys.Add(snapshot.Key)) { return; }
            ForcedPortraitKeys.Remove(snapshot.Key);
            RequestedPoseModes.Remove(snapshot.Key);
            StartGenerationTaskLocked(new PortraitGenerationJob
            {
                Snapshot = snapshot,
                QueueRetry = true,
                QueueDescription = true
            });
        }
    }

    public static void TickPortraitWorker()
    {
        FlushLogs();
        if (!initialized || shuttingDown) { return; }
        PumpPortraitWorker();
    }

    private static bool PumpPortraitWorker()
    {
        lock (Sync)
        {
            if (generationTask is { IsCompleted: true } completedTask)
            {
                CompleteGenerationTaskLocked(completedTask);
            }
            if (generationTask is { IsCompleted: false })
            {
                CancelTimedOutGenerationTaskLocked();
                return true;
            }
            return TryStartNextManualPortraitLocked();
        }
    }

    private static void StartGenerationTaskLocked(PortraitGenerationJob job)
    {
        if (generationTask is { IsCompleted: false })
        {
            throw new InvalidOperationException("A bestiary portrait worker is already active.");
        }

        generationTaskCancellation?.Dispose();
        generationTaskCancellation = new CancellationTokenSource();
        CancellationToken token = generationTaskCancellation.Token;
        generationTaskStartedUtc = DateTime.UtcNow;
        generationTaskKey = job.Snapshot.Key;
        generationTaskName = job.Snapshot.Name;
        generationTaskSnapshot = job.Snapshot;
        generationTaskJob = job;
        generationTaskTimedOut = false;
        if (job.Manual)
        {
            if (ManualPortraitProgressByKey.TryGetValue(job.Snapshot.Key, out ManualPortraitProgress? progress))
            {
                progress.Stage = ManualPortraitStage.Generating;
                progress.Error = string.Empty;
            }
            Interlocked.Increment(ref catalogRevision);
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] manual portrait generation started for " +
                job.Snapshot.Name + " key=" + job.Snapshot.Key + " pose=" + job.PoseLabel);
        }
        else
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] portrait generation started for " +
                job.Snapshot.Name + " key=" + job.Snapshot.Key);
        }

        Task task = Task.Factory.StartNew(
            () => RunGenerationJob(job, token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        generationTask = task;
        _ = task.ContinueWith(
            completed => CompleteGenerationTask(completed),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void RunGenerationJob(PortraitGenerationJob job, CancellationToken cancellationToken)
    {
        bool succeeded = false;
        try
        {
            try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; }
            catch { }
            cancellationToken.ThrowIfCancellationRequested();
            if (job.Snapshot.SummaryOnly)
            {
                UpdateSummaryOnly(job.Snapshot);
                succeeded = true;
            }
            else
            {
                succeeded = GenerateEntry(
                    job.Snapshot,
                    job.QueueRetry,
                    job.QueueDescription,
                    cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            lock (Sync)
            {
                ActiveKeys.Remove(job.Snapshot.Key);
                if (!job.Snapshot.SummaryOnly)
                {
                    MarkPortraitGenerationFailedLocked(job.Snapshot, ex.GetBaseException().Message);
                }
            }
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] portrait worker failed for " +
                job.Snapshot.Name + ": " + ex.GetBaseException().Message);
        }
        finally
        {
            if (job.Manual)
            {
                lock (Sync)
                {
                    if (ManualPortraitProgressByKey.TryGetValue(job.Snapshot.Key, out ManualPortraitProgress? progress) &&
                        progress.Stage is not ManualPortraitStage.Failed)
                    {
                        progress.Stage = succeeded
                            ? ManualPortraitStage.Completed
                            : ManualPortraitStage.Failed;
                        progress.Error = succeeded
                            ? string.Empty
                            : ReadPortraitFailureLocked(job.Snapshot.Key);
                        Interlocked.Increment(ref catalogRevision);
                    }
                }
            }
        }
    }

    private static void CompleteGenerationTask(Task completedTask)
    {
        lock (Sync)
        {
            CompleteGenerationTaskLocked(completedTask);
        }
    }

    private static void CompleteGenerationTaskLocked(Task completedTask)
    {
        if (!ReferenceEquals(generationTask, completedTask)) { return; }
        bool refreshTimedOutManualState = generationTaskTimedOut && generationTaskJob?.Manual == true;
        generationTaskCancellation?.Dispose();
        generationTaskCancellation = null;
        generationTask = null;
        generationTaskStartedUtc = default;
        generationTaskKey = string.Empty;
        generationTaskName = string.Empty;
        generationTaskSnapshot = null;
        generationTaskJob = null;
        generationTaskTimedOut = false;
        if (refreshTimedOutManualState) { Interlocked.Increment(ref catalogRevision); }
        TryStartNextManualPortraitLocked();
    }

    private static bool TryStartNextManualPortraitLocked()
    {
        if (generationTask is { IsCompleted: false }) { return false; }
        while (ManualPortraitQueue.Count > 0)
        {
            PortraitGenerationJob job = ManualPortraitQueue.Dequeue();
            if (DeletedKeys.Contains(job.Snapshot.Key))
            {
                ActiveKeys.Remove(job.Snapshot.Key);
                ManualPortraitProgressByKey.Remove(job.Snapshot.Key);
                continue;
            }
            StartGenerationTaskLocked(job);
            return true;
        }
        return false;
    }

    private static void CancelTimedOutGenerationTaskLocked()
    {
        if (generationTaskTimedOut ||
            generationTaskSnapshot == null ||
            DateTime.UtcNow - generationTaskStartedUtc < GenerationTaskTimeout)
        {
            return;
        }

        generationTaskTimedOut = true;
        string error = "Portrait generation timed out after " +
            GenerationTaskTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " seconds.";
        generationTaskCancellation?.Cancel();
        if (!generationTaskSnapshot.SummaryOnly)
        {
            MarkPortraitGenerationFailedLocked(generationTaskSnapshot, error);
        }
        if (generationTaskJob?.Manual == true &&
            ManualPortraitProgressByKey.TryGetValue(generationTaskSnapshot.Key, out ManualPortraitProgress? progress))
        {
            progress.Stage = ManualPortraitStage.Failed;
            progress.Error = error;
        }
        PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] portrait generation timed out for " +
            generationTaskName + " key=" + generationTaskKey + " after " +
            GenerationTaskTimeout.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) +
            " seconds; waiting for the single portrait worker to stop");
        Interlocked.Increment(ref catalogRevision);
    }

    private static string ReadPortraitFailureLocked(string key)
        => Entries.TryGetValue(key, out GeneratedEntry? entry) &&
           !string.IsNullOrWhiteSpace(entry.PortraitError)
            ? Trim(entry.PortraitError, 500)
            : "Portrait generation failed.";

    public static void NotifyCharacterSpawned(Character character)
    {
        if (!initialized || shuttingDown || character == null || character.Removed || character.IsHuman) { return; }
        string species = Normalize(character.SpeciesName.Value);
        string baseSpecies = Normalize(character.GetBaseCharacterSpeciesName().Value);
        string key = BuildKey(character.SpeciesName.Value);
        ResumeAutomaticVisionAfterEncounter(key);
        bool synchronizedDiscovery;
        lock (Sync)
        {
            synchronizedDiscovery = SynchronizedDiscoveryKeys.Contains(key);
            if (Entries.TryGetValue(key, out GeneratedEntry? entry) && entry.Summary.IsPet == true)
            {
                string canonicalName = GetCreatureDisplayName(character);
                string nametagName = character.DisplayName?.ToString() ?? string.Empty;
                string[] aliases = BestiaryAliasUtility.Build(
                    entry.Aliases,
                    canonicalName,
                    new[] { entry.Name, nametagName });
                if (!string.Equals(entry.Name, canonicalName, StringComparison.Ordinal) ||
                    !entry.Aliases.SequenceEqual(aliases, StringComparer.Ordinal))
                {
                    entry.Name = canonicalName;
                    entry.Aliases = aliases;
                    SaveCatalogLocked();
                    Interlocked.Increment(ref catalogRevision);
                }
            }
        }
        if (!synchronizedDiscovery &&
            (CuratedAliases.Contains(species) || CuratedAliases.Contains(baseSpecies)))
        {
            return;
        }
        if (QueueSpawnKey(key))
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] queued spawned creature " + character.SpeciesName + " key=" + key);
        }
    }

    public static void QueueExistingCharacters()
    {
        if (!initialized || shuttingDown) { return; }
        foreach (Character character in Character.CharacterList.ToArray()) { NotifyCharacterSpawned(character); }
    }

    public static bool NotifySpeciesDiscovered(string speciesIdentifier)
    {
        if (!initialized || shuttingDown || string.IsNullOrWhiteSpace(speciesIdentifier)) { return false; }
        string key = BuildKey(speciesIdentifier);
        lock (Sync)
        {
            SynchronizedDiscoveryKeys.Add(key);
            DeletedKeys.Remove(key);
        }
        ResumeAutomaticVisionAfterEncounter(key);
        Character? character = Character.CharacterList.FirstOrDefault(candidate =>
            candidate is { Removed: false, IsHuman: false } &&
            string.Equals(BuildKey(candidate.SpeciesName.Value), key, StringComparison.OrdinalIgnoreCase));
        return character != null && QueueSpawnKey(key);
    }

    private static void ResumeAutomaticVisionAfterEncounter(string key)
    {
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out GeneratedEntry? entry) ||
                !entry.SuppressAutomaticVision)
            {
                return;
            }
            entry.SuppressAutomaticVision = false;
            entry.Status = "portrait_ready";
            entry.VisionAttempts = 0;
            entry.VisionError = null;
            QueueVisionLocked(key, entry);
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
        }
    }

    public static string RegeneratePortraitNow(string keyOrSpecies, string poseMode)
    {
        if (!initialized || shuttingDown)
        {
            return "The bestiary portrait service is not available.";
        }
        if (string.IsNullOrWhiteSpace(keyOrSpecies))
        {
            return "No creature was selected.";
        }

        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            if (ActiveKeys.Contains(key))
            {
                return "A portrait for this creature is already queued or being generated.";
            }
        }

        Character? character = Character.CharacterList.FirstOrDefault(candidate =>
            candidate is { Removed: false, IsHuman: false } &&
            string.Equals(BuildKey(candidate.SpeciesName.Value), key, StringComparison.OrdinalIgnoreCase));
        CharacterPrefab? prefab = character?.Prefab ?? CharacterPrefab.Prefabs
            .FirstOrDefault(candidate =>
                string.Equals(BuildKey(candidate.Identifier.Value), key, StringComparison.OrdinalIgnoreCase));
        if (prefab == null)
        {
            return "The creature is not available in the currently loaded content.";
        }

        PortraitPoseMode requestedPose = string.Equals(
            Normalize(poseMode),
            "animation target",
            StringComparison.OrdinalIgnoreCase)
                ? PortraitPoseMode.AnimationTarget
                : PortraitPoseMode.MidpointRest;

        CreatureSnapshot? snapshot;
        try
        {
            snapshot = character != null
                ? CreateSnapshot(character, summaryOnly: false, requestedPose, portraitOnly: true)
                : CreatePrefabSnapshot(prefab, summaryOnly: false, requestedPose, portraitOnly: true);
        }
        catch (Exception ex)
        {
            return "Could not assemble the creature portrait: " + Trim(ex.Message, 240);
        }
        if (snapshot == null)
        {
            return "No renderable ragdoll parts were found for this creature.";
        }

        lock (Sync)
        {
            SynchronizedDiscoveryKeys.Add(key);
            DeletedKeys.Remove(key);
            ForcedPortraitKeys.Remove(key);
            RequestedPoseModes.Remove(key);
            GenerationRetryAfterUtc.Remove(key);
            QueuedVisionKeys.Remove(key);
            if (!ActiveKeys.Add(key))
            {
                return "A portrait for this creature is already queued or being generated.";
            }
            if (Entries.TryGetValue(key, out GeneratedEntry? entry))
            {
                entry.SuppressAutomaticVision = true;
                entry.PortraitError = null;
                SaveCatalogLocked();
            }
            string poseLabel = requestedPose == PortraitPoseMode.AnimationTarget
                ? "animation-target"
                : "midpoint-rest";
            ManualPortraitProgressByKey[key] = new ManualPortraitProgress
            {
                Name = snapshot.Name,
                PoseLabel = poseLabel,
                Stage = ManualPortraitStage.Queued
            };
            ManualPortraitQueue.Enqueue(new PortraitGenerationJob
            {
                Snapshot = snapshot,
                QueueRetry = false,
                QueueDescription = false,
                Manual = true,
                PoseLabel = poseLabel
            });
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] queued manual portrait regeneration for " +
                snapshot.Name + " key=" + snapshot.Key);
            Interlocked.Increment(ref catalogRevision);
            if (generationTask is { IsCompleted: true } completedTask)
            {
                CompleteGenerationTaskLocked(completedTask);
            }
            if (generationTask == null)
            {
                TryStartNextManualPortraitLocked();
            }
        }
        return string.Empty;
    }

    public static bool IsPortraitRegenerationBusy(string keyOrSpecies)
    {
        if (string.IsNullOrWhiteSpace(keyOrSpecies)) { return false; }
        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            return ActiveKeys.Contains(key) ||
                   (ManualPortraitProgressByKey.TryGetValue(key, out ManualPortraitProgress? progress) &&
                    progress.Stage is ManualPortraitStage.Queued or ManualPortraitStage.Generating);
        }
    }

    public static string ConsumePortraitRegenerationStatus(string keyOrSpecies)
    {
        if (string.IsNullOrWhiteSpace(keyOrSpecies)) { return string.Empty; }
        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            if (!ManualPortraitProgressByKey.TryGetValue(key, out ManualPortraitProgress? progress))
            {
                return string.Empty;
            }

            string status = progress.Stage switch
            {
                ManualPortraitStage.Queued =>
                    "Queued the " + progress.PoseLabel + " portrait for " + progress.Name + ".",
                ManualPortraitStage.Generating =>
                    "Generating the " + progress.PoseLabel + " portrait for " + progress.Name + "...",
                ManualPortraitStage.Completed =>
                    "Regenerated the " + progress.PoseLabel + " portrait for " + progress.Name + ".",
                ManualPortraitStage.Failed =>
                    "Portrait generation failed for " + progress.Name + ": " +
                    (string.IsNullOrWhiteSpace(progress.Error) ? "Unknown error." : progress.Error),
                _ => string.Empty
            };
            if (progress.Stage is ManualPortraitStage.Completed or ManualPortraitStage.Failed)
            {
                ManualPortraitProgressByKey.Remove(key);
            }
            return status;
        }
    }

    public static bool RequestDescriptionRegeneration(string keyOrSpecies)
    {
        if (!initialized || shuttingDown || string.IsNullOrWhiteSpace(keyOrSpecies)) { return false; }
        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out GeneratedEntry? entry)) { return false; }
            if (!File.Exists(ResolveStoredPath(entry.PortraitPath))) { return false; }
            if (ManualDescriptionProgressByKey.TryGetValue(key, out ManualDescriptionProgress? activeProgress) &&
                activeProgress.Stage is ManualDescriptionStage.Queued or ManualDescriptionStage.Generating)
            {
                return false;
            }
            entry.ManualDescriptionRequested = true;
            entry.DescriptionVersion = 0;
            if (targetingGuidanceEnabled && entry.Summary.IsPet != true)
            {
                entry.TargetingVersion = 0;
            }
            entry.Status = "portrait_ready";
            entry.VisionAttempts = 0;
            entry.VisionError = null;
            entry.SuppressAutomaticVision = false;
            QueueVisionLocked(key, entry);
            ManualDescriptionProgressByKey[key] = new ManualDescriptionProgress
            {
                Name = entry.Name,
                Stage = ManualDescriptionStage.Queued
            };
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
            return true;
        }
    }

    public static bool IsDescriptionRegenerationBusy(string keyOrSpecies)
    {
        if (string.IsNullOrWhiteSpace(keyOrSpecies)) { return false; }
        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            return ManualDescriptionProgressByKey.TryGetValue(key, out ManualDescriptionProgress? progress) &&
                   progress.Stage is ManualDescriptionStage.Queued or ManualDescriptionStage.Generating;
        }
    }

    public static string ConsumeDescriptionRegenerationStatus(string keyOrSpecies)
    {
        if (string.IsNullOrWhiteSpace(keyOrSpecies)) { return string.Empty; }
        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            if (!ManualDescriptionProgressByKey.TryGetValue(key, out ManualDescriptionProgress? progress))
            {
                return string.Empty;
            }

            string status = progress.Stage switch
            {
                ManualDescriptionStage.Queued =>
                    "Description queued for " + progress.Name + ".",
                ManualDescriptionStage.Generating =>
                    "Generating a description for " + progress.Name + " with the Chat LLM...",
                ManualDescriptionStage.Completed =>
                    "Description regenerated for " + progress.Name + ".",
                ManualDescriptionStage.Failed =>
                    "Description generation failed for " + progress.Name + ": " +
                    (string.IsNullOrWhiteSpace(progress.Error) ? "Unknown error." : progress.Error),
                _ => string.Empty
            };
            if (progress.Stage is ManualDescriptionStage.Completed or ManualDescriptionStage.Failed)
            {
                ManualDescriptionProgressByKey.Remove(key);
            }
            return status;
        }
    }

    private static void UpdateManualDescriptionProgressLocked(
        string key,
        ManualDescriptionStage stage,
        string? error = null)
    {
        if (!ManualDescriptionProgressByKey.TryGetValue(key, out ManualDescriptionProgress? progress))
        {
            return;
        }
        progress.Stage = stage;
        progress.Error = error ?? string.Empty;
    }

    public static bool DeleteGeneratedEntry(string keyOrSpecies)
    {
        if (!initialized || string.IsNullOrWhiteSpace(keyOrSpecies)) { return false; }
        string key = BuildKey(keyOrSpecies);
        lock (Sync)
        {
            DeletedKeys.Add(key);
            Entries.Remove(key, out GeneratedEntry? entry);
            QueuedSpawnKeys.Remove(key);
            QueuedVisionKeys.Remove(key);
            ActiveKeys.Remove(key);
            ForcedPortraitKeys.Remove(key);
            RequestedPoseModes.Remove(key);
            ManualPortraitProgressByKey.Remove(key);
            ManualDescriptionProgressByKey.Remove(key);
            GenerationRetryAfterUtc.Remove(key);
            if (string.Equals(generationTaskKey, key, StringComparison.OrdinalIgnoreCase))
            {
                generationTaskCancellation?.Cancel();
            }
            if (entry != null)
            {
                TryDeleteStoredFile(entry.PortraitPath);
                TryDeleteStoredFile(ResolveTargetingPortraitPath(entry));
            }
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
            return true;
        }
    }

    private static bool QueueSpawnKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        lock (Sync)
        {
            if (!QueuedSpawnKeys.Add(key)) { return false; }
            SpawnQueue.Enqueue(key);
            return true;
        }
    }

    public static int GetCatalogRevision() => Volatile.Read(ref catalogRevision);

    public static string GetCatalogJson()
    {
        lock (Sync)
        {
            return JsonSerializer.Serialize(Entries, JsonOptions);
        }
    }

    public static string GetCatalogStatusJson()
    {
        lock (Sync)
        {
            int pending = Entries.Values.Count(entry => entry.Status is "portrait_ready" or "vision_pending");
            int failed = Entries.Values.Count(entry => entry.Status is "portrait_failed" or "vision_failed");
            int described = Entries.Values.Count(entry => entry.Status == "described");
            return JsonSerializer.Serialize(new
            {
                Curated = curatedEntryCount,
                Generated = Entries.Count,
                Pending = pending,
                Failed = failed,
                Described = described,
                DiscoveryQueued = QueuedSpawnKeys.Count + ActiveKeys.Count
            }, JsonOptions);
        }
    }

    public static int RetryFailedVisionJobs()
    {
        int portraitRetries = 0;
        int visionRetries = 0;
        int targetingAnalysisRetries = 0;
        bool catalogChanged = false;
        lock (Sync)
        {
            foreach ((string key, GeneratedEntry entry) in Entries)
            {
                if (entry.Status == "portrait_failed")
                {
                    GenerationRetryAfterUtc.Remove(key);
                    if (QueuedSpawnKeys.Add(key))
                    {
                        SpawnQueue.Enqueue(key);
                        portraitRetries++;
                    }
                    continue;
                }
                bool descriptionOutdated = entry.DescriptionVersion < GetRequiredDescriptionVersion(entry);
                bool targetingOutdated = targetingGuidanceEnabled &&
                    entry.Summary.IsPet != true &&
                    entry.TargetingVersion < CurrentTargetingAdviceVersion;
                if (targetingOutdated &&
                    (!entry.TargetingPlan.HasAdvice || !HasTargetingPortrait(entry)))
                {
                    if (QueuedSpawnKeys.Add(key))
                    {
                        SpawnQueue.Enqueue(key);
                        targetingAnalysisRetries++;
                    }
                    targetingOutdated = false;
                }
                if ((entry.Status != "vision_failed" && !descriptionOutdated && !targetingOutdated) ||
                    !File.Exists(ResolveStoredPath(entry.PortraitPath)))
                {
                    continue;
                }
                entry.Status = "portrait_ready";
                entry.VisionAttempts = 0;
                entry.VisionError = null;
                bool wasQueued = QueuedVisionKeys.Contains(key);
                entry.SuppressAutomaticVision = false;
                QueueVisionLocked(key, entry);
                if (!wasQueued && QueuedVisionKeys.Contains(key)) { visionRetries++; }
                catalogChanged = true;
            }
            if (catalogChanged)
            {
                SaveCatalogLocked();
            }
            if (portraitRetries + visionRetries + targetingAnalysisRetries > 0)
            {
                Interlocked.Increment(ref catalogRevision);
            }
        }
        int retried = portraitRetries + visionRetries + targetingAnalysisRetries;
        if (retried > 0)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] requeued failed bestiary jobs; portraits=" +
                portraitRetries + " descriptions=" + visionRetries +
                " targetingAnalyses=" + targetingAnalysisRetries);
        }
        return retried;
    }

    public static string OpenPortraitGallery(string rootPath)
    {
        try
        {
            string root = string.IsNullOrWhiteSpace(rootPath) ? modRoot : Path.GetFullPath(rootPath);
            if (string.IsNullOrWhiteSpace(root)) { return "Bestiary path is not initialized."; }
            string galleryPath = Path.Combine(root, "SaveData", "BestiaryPortraits");
            Directory.CreateDirectory(galleryPath);
            return AI_NPCs.ReflectionProcessRunner.OpenShellPath(galleryPath, out string? error)
                ? string.Empty
                : error ?? "Could not open the portrait gallery.";
        }
        catch (Exception ex)
        {
            return ex.GetBaseException().Message;
        }
    }

    public static string GetNextVisionJobJson()
    {
        lock (Sync)
        {
            while (VisionQueue.Count > 0)
            {
                string key = VisionQueue.Peek();
                if (!QueuedVisionKeys.Contains(key))
                {
                    VisionQueue.Dequeue();
                    continue;
                }
                if (!Entries.TryGetValue(key, out GeneratedEntry? entry) ||
                    entry.SuppressAutomaticVision ||
                    !NeedsVisionLocked(entry) ||
                    entry.Status == "vision_pending" ||
                    entry.VisionAttempts >= 3)
                {
                    VisionQueue.Dequeue();
                    QueuedVisionKeys.Remove(key);
                    continue;
                }
                string portraitPath = ResolveStoredPath(entry.PortraitPath);
                if (!File.Exists(portraitPath))
                {
                    VisionQueue.Dequeue();
                    QueuedVisionKeys.Remove(key);
                    continue;
                }

                var job = new VisionJob
                {
                    Key = key,
                    Name = entry.Name,
                    SpeciesIdentifier = entry.SpeciesIdentifier,
                    SourcePackageName = entry.SourcePackageName,
                    Size = entry.Size,
                    Summary = entry.Summary,
                    TargetingPlan = targetingGuidanceEnabled &&
                        entry.Summary.IsPet != true &&
                        HasTargetingPortrait(entry) &&
                        entry.TargetingVersion < CurrentTargetingAdviceVersion
                            ? entry.TargetingPlan
                            : BestiaryTargetingAnalysis.Empty,
                    TargetingDraft = entry.TargetingPlan.BuildAdvice(null)
                };
                return JsonSerializer.Serialize(job, JsonOptions);
            }
        }
        return string.Empty;
    }

    public static string GetVisionPortraitBase64(string key)
        => GetVisionPortraitBase64(key, false);

    public static string GetVisionPortraitBase64(string key, bool includeTargetingPortrait)
    {
        if (string.IsNullOrWhiteSpace(key)) { return string.Empty; }
        string portraitPath;
        string targetingPortraitPath;
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out GeneratedEntry? entry)) { return string.Empty; }
            portraitPath = ResolveStoredPath(entry.PortraitPath);
            targetingPortraitPath = ResolveTargetingPortraitPath(entry);
        }
        try
        {
            if (!File.Exists(portraitPath)) { return string.Empty; }
            byte[] image = includeTargetingPortrait && File.Exists(targetingPortraitPath)
                ? PortraitComposer.CreateAnalysisSheet(portraitPath, targetingPortraitPath)
                : File.ReadAllBytes(portraitPath);
            return Convert.ToBase64String(image);
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] could not read portrait for " + key + ": " + Trim(ex.Message, 240));
            return string.Empty;
        }
    }

    public static string CreateVisionProbePayload(string rootPath)
    {
        try
        {
            if (!initialized && !string.IsNullOrWhiteSpace(rootPath)) { Initialize(rootPath); }
            if (!initialized) { throw new InvalidOperationException("the bestiary image service is not initialized"); }

            const int width = 180;
            const int height = 52;
            const int margin = 4;
            const int barCount = 5;
            (string Name, byte R, byte G, byte B)[] palette =
            {
                ("red", 232, 42, 42),
                ("green", 35, 190, 70),
                ("blue", 42, 92, 232),
                ("yellow", 240, 215, 35),
                ("magenta", 220, 45, 205),
                ("cyan", 35, 205, 220),
                ("orange", 240, 125, 30)
            };
            int[] order = Enumerable.Range(0, palette.Length).ToArray();
            for (int i = 0; i < barCount; i++)
            {
                int swapIndex = Random.Shared.Next(i, order.Length);
                (order[i], order[swapIndex]) = (order[swapIndex], order[i]);
            }

            byte[] rgb = new byte[width * height * 3];
            for (int pixel = 0; pixel < width * height; pixel++)
            {
                int offset = pixel * 3;
                rgb[offset] = 42;
                rgb[offset + 1] = 42;
                rgb[offset + 2] = 42;
            }

            int usableWidth = width - margin * 2;
            string[] expected = new string[barCount];
            for (int bar = 0; bar < barCount; bar++)
            {
                (string name, byte red, byte green, byte blue) = palette[order[bar]];
                expected[bar] = name;
                int startX = margin + usableWidth * bar / barCount;
                int endX = margin + usableWidth * (bar + 1) / barCount;
                for (int y = margin; y < height - margin; y++)
                {
                    for (int x = startX + 1; x < endX - 1; x++)
                    {
                        int offset = (y * width + x) * 3;
                        rgb[offset] = red;
                        rgb[offset + 1] = green;
                        rgb[offset + 2] = blue;
                    }
                }
            }

            byte[] jpeg = PortableImageCodec.EncodeJpeg(rgb, width, height, JpegQuality);
            return "OK\n" + string.Join(",", expected) + "\n" + Convert.ToBase64String(jpeg);
        }
        catch (Exception ex)
        {
            string error = Trim(ex.GetBaseException().Message, 240);
            LogPersistentFailure("vision-capability-probe", "[AI_NPC Bestiary/FAIL] could not create vision capability probe: " + error);
            return "ERROR\n" + error;
        }
    }

    public static bool BeginVisionJob(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out GeneratedEntry? entry) ||
                entry.SuppressAutomaticVision ||
                !NeedsVisionLocked(entry) ||
                entry.Status == "vision_pending" ||
                entry.VisionAttempts >= 3 ||
                !File.Exists(ResolveStoredPath(entry.PortraitPath)) ||
                !QueuedVisionKeys.Remove(key))
            {
                return false;
            }
            if (VisionQueue.Count > 0 && VisionQueue.Peek() == key) { VisionQueue.Dequeue(); }
            entry.Status = "vision_pending";
            entry.VisionAttempts++;
            entry.VisionError = null;
            UpdateManualDescriptionProgressLocked(key, ManualDescriptionStage.Generating);
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
        }
        PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] field-guide description request started for " + key);
        return true;
    }

    public static bool FailNextVisionJob(string error)
    {
        string failedKey = string.Empty;
        lock (Sync)
        {
            while (VisionQueue.Count > 0)
            {
                string key = VisionQueue.Dequeue();
                if (!QueuedVisionKeys.Remove(key) || !Entries.TryGetValue(key, out GeneratedEntry? entry)) { continue; }
                if (entry.SuppressAutomaticVision || !NeedsVisionLocked(entry)) { continue; }
                entry.Status = "vision_failed";
                entry.VisionAttempts++;
                entry.VisionError = Trim(error, 500);
                UpdateManualDescriptionProgressLocked(
                    key,
                    ManualDescriptionStage.Failed,
                    entry.VisionError);
                SaveCatalogLocked();
                Interlocked.Increment(ref catalogRevision);
                failedKey = key;
                break;
            }
        }
        if (failedKey == string.Empty) { return false; }
        PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] field-guide description handoff failed for " + failedKey + ": " + Trim(error, 240));
        return true;
    }

    public static bool CompleteVisionJob(string key, string description)
        => CompleteVisionJob(key, description, null, null, false);

    public static bool CompleteVisionJobWithTargetLabels(
        string key,
        string description,
        string targetLabelsJson)
        => CompleteVisionJobWithTargetLabels(key, description, targetLabelsJson, string.Empty);

    public static bool CompleteVisionJobWithTargetLabels(
        string key,
        string description,
        string targetLabelsJson,
        string supplementalReliableTargetId)
    {
        Dictionary<string, string>? targetLabels = null;
        if (!string.IsNullOrWhiteSpace(targetLabelsJson))
        {
            try
            {
                targetLabels = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    targetLabelsJson,
                    JsonOptions);
            }
            catch (Exception ex)
            {
                PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] ignored invalid visual targeting labels for " +
                    key + ": " + Trim(ex.Message, 240));
            }
        }
        return CompleteVisionJob(
            key,
            description,
            targetLabels,
            OptionalText(supplementalReliableTargetId),
            true);
    }

    private static bool CompleteVisionJob(
        string key,
        string description,
        IReadOnlyDictionary<string, string>? targetLabels,
        string? supplementalReliableTargetId,
        bool targetingWasRequested)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(description)) { return false; }
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out GeneratedEntry? entry)) { return false; }
            QueuedVisionKeys.Remove(key);
            if (entry.SuppressAutomaticVision) { return false; }
            entry.Description = description.Trim();
            entry.DescriptionVersion = GetRequiredDescriptionVersion(entry);
            if (targetingWasRequested && entry.Summary.IsPet != true)
            {
                entry.Summary.Targeting = OptionalText(entry.TargetingPlan.BuildAdvice(
                    targetLabels,
                    supplementalReliableTargetId));
                entry.TargetingVersion = CurrentTargetingAdviceVersion;
            }
            else if (entry.Summary.IsPet == true)
            {
                entry.Summary.Targeting = null;
                entry.TargetingVersion = 0;
            }
            entry.Status = NeedsVisionLocked(entry) ? "portrait_ready" : "described";
            entry.VisionAttempts = 0;
            entry.VisionError = null;
            UpdateManualDescriptionProgressLocked(
                key,
                entry.Status == "described"
                    ? ManualDescriptionStage.Completed
                    : ManualDescriptionStage.Queued);
            QueueVisionLocked(key, entry);
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
        }
        PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] field-guide description saved for " + key);
        return true;
    }

    public static bool FailVisionJob(string key, string error)
    {
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        lock (Sync)
        {
            if (!Entries.TryGetValue(key, out GeneratedEntry? entry)) { return false; }
            QueuedVisionKeys.Remove(key);
            if (entry.SuppressAutomaticVision) { return false; }
            if (entry.Status != "vision_pending") { entry.VisionAttempts++; }
            entry.Status = "vision_failed";
            entry.VisionError = Trim(error, 500);
            UpdateManualDescriptionProgressLocked(
                key,
                ManualDescriptionStage.Failed,
                entry.VisionError);
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
        }
        PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] field-guide description failed for " + key + ": " + Trim(error, 240));
        return true;
    }

    public static void Shutdown()
    {
        shuttingDown = true;
        lock (Sync)
        {
            VisionQueue.Clear();
            QueuedVisionKeys.Clear();
            ManualPortraitQueue.Clear();
            ManualPortraitProgressByKey.Clear();
            ManualDescriptionProgressByKey.Clear();
            generationTaskCancellation?.Cancel();
            generationTaskCancellation?.Dispose();
            generationTaskCancellation = null;
            generationTask = null;
            generationTaskJob = null;
            generationTaskTimedOut = false;
            SpawnQueue.Clear();
            QueuedSpawnKeys.Clear();
            ActiveKeys.Clear();
            SynchronizedDiscoveryKeys.Clear();
            ForcedPortraitKeys.Clear();
            RequestedPoseModes.Clear();
            DeletedKeys.Clear();
            RuntimeFingerprints.Clear();
            GenerationRetryAfterUtc.Clear();
            SpawnContextCache.Clear();
            AfflictionMetadataCache.Clear();
            ItemNameCache.Clear();
            PortraitComposer.ClearTextureCache();
        }
    }

    private static Character? GetNextSpawnedUnknownCharacter()
    {
        while (true)
        {
            string key;
            lock (Sync)
            {
                if (SpawnQueue.Count == 0) { return null; }
                key = SpawnQueue.Dequeue();
                QueuedSpawnKeys.Remove(key);
            }

            Character? target = Character.CharacterList.FirstOrDefault(character =>
                character is { Removed: false, IsHuman: false } &&
                string.Equals(BuildKey(character.SpeciesName.Value), key, StringComparison.OrdinalIgnoreCase));
            if (target == null) { continue; }
            if (target.AnimController == null)
            {
                QueueSpawnKey(key);
                return null;
            }

            bool retryPending;
            lock (Sync)
            {
                if (ActiveKeys.Contains(key)) { continue; }
                if (DeletedKeys.Contains(key)) { continue; }
                retryPending = GenerationRetryAfterUtc.TryGetValue(key, out DateTime retryAfter) && DateTime.UtcNow < retryAfter;
            }
            if (retryPending)
            {
                QueueSpawnKey(key);
                return null;
            }

            string fingerprint = GetRuntimeFingerprint(key, target);
            lock (Sync)
            {
                if (!ForcedPortraitKeys.Contains(key) &&
                    Entries.TryGetValue(key, out GeneratedEntry? existing) &&
                    string.IsNullOrWhiteSpace(existing.PortraitError) &&
                    string.Equals(existing.PrefabFingerprint, fingerprint, StringComparison.Ordinal) &&
                    File.Exists(ResolveStoredPath(existing.PortraitPath)) &&
                    existing.SummaryVersion >= CurrentSummaryVersion &&
                    (!targetingGuidanceEnabled ||
                     existing.Summary.IsPet == true ||
                     (HasTargetingPortrait(existing) &&
                      (existing.TargetingVersion >= CurrentTargetingAdviceVersion ||
                       existing.TargetingPlan.HasAdvice))))
                {
                    continue;
                }
            }
            return target;
        }
    }

    private static CreatureSnapshot? CreateSnapshot(
        Character character,
        bool summaryOnly,
        PortraitPoseMode poseMode = PortraitPoseMode.MidpointRest,
        bool portraitOnly = false)
    {
        Ragdoll ragdoll = character.AnimController;
        RagdollParams ragdollParams = ragdoll.RagdollParams;
        CreatureDescriptor descriptor;
        try
        {
            descriptor = portraitOnly
                ? BuildPortraitDescriptor(character.Prefab, ragdollParams)
                : BuildCreatureDescriptor(character, ragdollParams.OriginalElement);
        }
        catch (Exception ex)
        {
            descriptor = new CreatureDescriptor
            {
                Version = 0,
                ExtractionWarnings = new[] { Trim(ex.Message, 300) }
            };
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] structured descriptor extraction failed for " +
                character.SpeciesName + "; preserving portrait generation: " + ex.Message);
        }
        string canonicalName = GetCreatureDisplayName(character);
        string[] localizedAliases = GetLocalizedAliases(
            character.Prefab,
            character.SpeciesName.Value,
            character.Prefab.ContentPackage?.Name);
        bool isPet = DescriptorIsPet(descriptor);
        if (isPet)
        {
            string nametagName = character.DisplayName?.ToString() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(nametagName) &&
                !string.Equals(nametagName, canonicalName, StringComparison.OrdinalIgnoreCase))
            {
                localizedAliases = localizedAliases
                    .Append(nametagName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }
        var snapshot = new CreatureSnapshot
        {
            Key = BuildKey(character.SpeciesName.Value),
            SpeciesIdentifier = character.SpeciesName.Value,
            BaseSpeciesIdentifier = character.GetBaseCharacterSpeciesName().Value,
            Name = canonicalName,
            LocalizedAliases = localizedAliases,
            SourcePackageName = character.Prefab.ContentPackage?.Name ?? "Unknown package",
            Fingerprint = GetRuntimeFingerprint(BuildKey(character.SpeciesName.Value), character),
            Descriptor = descriptor,
            SummaryOnly = summaryOnly,
            PortraitOnly = portraitOnly,
            IncludeTargetingPortrait = targetingGuidanceEnabled && !isPet
        };
        bool needsTargetingAnalysis = targetingGuidanceEnabled && !isPet;
        if (summaryOnly && !needsTargetingAnalysis) { return snapshot; }

        Limb[] limbs = ragdoll.Limbs?.Where(l => l != null).ToArray() ?? Array.Empty<Limb>();
        if (limbs.Length == 0) { return null; }

        Limb root = ragdoll.MainLimb ?? limbs[0];
        Dictionary<Limb, RestPose>? restPose;
        bool poseCreated = poseMode == PortraitPoseMode.AnimationTarget
            ? TryCreateDeterministicAnimationPose(ragdoll, limbs, root, out restPose)
            : TryCreateDeterministicRestPose(ragdoll, limbs, root, out restPose);
        if (!poseCreated && poseMode == PortraitPoseMode.AnimationTarget)
        {
            poseCreated = TryCreateDeterministicRestPose(ragdoll, limbs, root, out restPose);
        }
        if (!poseCreated)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] deterministic ragdoll pose is disconnected for " + character.SpeciesName +
                "; limbs=" + limbs.Length + " joints=" + ragdollParams.Joints.Count);
            return null;
        }

        if (needsTargetingAnalysis)
        {
            try
            {
                Dictionary<Limb, BestiaryTargetingAnalyzer.PoseDefinition> targetingPose = restPose
                    .ToDictionary(
                        pair => pair.Key,
                        pair => new BestiaryTargetingAnalyzer.PoseDefinition(
                            pair.Value.Position,
                            pair.Value.Rotation));
                snapshot.TargetingPlan = BestiaryTargetingAnalyzer.Analyze(character, targetingPose);
            }
            catch (Exception ex)
            {
                PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] targeting analysis failed for " +
                    character.SpeciesName + ": " + Trim(ex.Message, 240));
            }
        }
        if (summaryOnly) { return snapshot; }

        foreach (Limb limb in limbs)
        {
            if (limb.Params == null || limb.Params.Hide) { continue; }
            RestPose pose = restPose[limb];
            Vector2 bodyPosition = new(pose.Position.X, -pose.Position.Y);
            float bodyRotation = -pose.Rotation;
            bool flipHorizontal = limb.Params.MirrorHorizontally;
            bool flipVertical = limb.Params.MirrorVertically;
            TargetingRegionKind targetingRegion = ClassifyTargetingRegion(limb, descriptor);

            RagdollParams.SpriteParams? baseSprite = limb.Params.GetSprite();
            if (baseSprite != null)
            {
                AddSpriteSnapshot(snapshot.Parts, character, baseSprite, bodyPosition, bodyRotation,
                    limb.Scale * ragdollParams.TextureScale, false, flipHorizontal, flipVertical,
                    baseSprite.IgnoreTint ? baseSprite.Color : Multiply(baseSprite.Color, ragdollParams.Color),
                    targetingRegion);
            }

            var decorations = new List<DecorationCandidate>();
            foreach (RagdollParams.DecorativeSpriteParams decorative in limb.Params.decorativeSpriteParams)
            {
                XElement element = decorative.Element;
                int groupId = ParseInt(element, "randomgroupid", 0);
                Vector2 offset = ParseVector2(element, "offset", Vector2.Zero) * limb.Scale;
                float c = MathF.Cos(-pose.Rotation);
                float s = MathF.Sin(-pose.Rotation);
                Vector2 transformedOffset = new(c * offset.X + s * offset.Y, -s * offset.X + c * offset.Y);
                float rotation = bodyRotation + MathHelper.ToRadians(ParseFloat(element, "rotation", 0.0f));
                Vector2 randomRotation = ParseVector2(element, "randomrotation", Vector2.Zero);
                rotation += MathHelper.ToRadians((randomRotation.X + randomRotation.Y) * 0.5f);
                Vector2 randomScale = ParseVector2(element, "randomscale", Vector2.Zero);
                float decorativeScale = randomScale == Vector2.Zero
                    ? ParseFloat(element, "scale", 1.0f)
                    : (randomScale.X + randomScale.Y) * 0.5f;

                decorations.Add(new DecorationCandidate
                {
                    GroupId = groupId,
                    Sprite = decorative,
                    Position = bodyPosition + new Vector2(transformedOffset.X, -transformedOffset.Y),
                    Rotation = rotation,
                    Scale = decorativeScale * limb.Scale,
                    FlipHorizontal = flipHorizontal,
                    FlipVertical = flipVertical
                });
            }

            foreach (DecorationCandidate decoration in SelectDecorations(decorations, character.ID))
            {
                AddSpriteSnapshot(snapshot.Parts, character, decoration.Sprite, decoration.Position, decoration.Rotation,
                    decoration.Scale, false, decoration.FlipHorizontal, decoration.FlipVertical, decoration.Sprite.Color,
                    TargetingRegionKind.NonTargetable);
            }
        }

        return snapshot.Parts.Count == 0 ? null : snapshot;
    }

    private static bool TryCreateDeterministicRestPose(Ragdoll ragdoll, Limb[] limbs, Limb root,
        out Dictionary<Limb, RestPose> poseByLimb)
    {
        poseByLimb = new Dictionary<Limb, RestPose>();
        if (!TryBuildRestPoseGraph(ragdoll, limbs, root, out int rootIndex, out List<RestJoint>? joints) ||
            !TrySolveRestPose(limbs.Length, rootIndex, joints, out RestPose[] poses))
        {
            return false;
        }
        for (int i = 0; i < limbs.Length; i++) { poseByLimb.Add(limbs[i], poses[i]); }
        return true;
    }

    internal static bool TryCreateDeterministicAnimationPose(Ragdoll ragdoll, Limb[] limbs, Limb root,
        out Dictionary<Limb, RestPose> poseByLimb)
    {
        poseByLimb = new Dictionary<Limb, RestPose>();
        if (ragdoll is not FishAnimController controller) { return false; }

        AnimationParams animation;
        IReadOnlyDictionary<int, float> footAngles;
        float tailAngle;
        bool isSwimming;
        bool rotateTowardsMovement;
        if (controller.CanWalk && controller.WalkParams is FishGroundedParams grounded)
        {
            animation = grounded;
            footAngles = grounded.FootAnglesInRadians;
            tailAngle = grounded.TailAngleInRadians;
            isSwimming = false;
            rotateTowardsMovement = false;
        }
        else if (controller.SwimSlowParams is FishSwimParams swimming)
        {
            animation = swimming;
            footAngles = swimming.FootAnglesInRadians;
            tailAngle = swimming.TailAngleInRadians;
            isSwimming = true;
            rotateTowardsMovement = swimming.RotateTowardsMovement;
        }
        else
        {
            return false;
        }

        if (!TryBuildRestPoseGraph(ragdoll, limbs, root, out int rootIndex, out List<RestJoint>? joints) ||
            !TrySolveRestPose(limbs.Length, rootIndex, joints, out RestPose[] restPose))
        {
            return false;
        }

        float bodyBaseAngle = isSwimming && rotateTowardsMovement ? -MathHelper.PiOver2 : 0.0f;
        float footBaseAngle = isSwimming ? -MathHelper.PiOver2 : 0.0f;
        float rootTargetAngle = bodyBaseAngle;
        if (root.type == LimbType.Torso && IsFiniteAngle(animation.TorsoAngleInRadians))
        {
            rootTargetAngle += animation.TorsoAngleInRadians;
        }
        else if (root.type == LimbType.Head && IsFiniteAngle(animation.HeadAngleInRadians))
        {
            rootTargetAngle += animation.HeadAngleInRadians;
        }

        float globalRotation = MathHelper.WrapAngle(rootTargetAngle - restPose[rootIndex].Rotation);
        var rotations = new float[limbs.Length];
        var priorities = new int[limbs.Length];
        for (int i = 0; i < rotations.Length; i++)
        {
            rotations[i] = MathHelper.WrapAngle(restPose[i].Rotation + globalRotation);
        }

        ApplyFirstLimbAngle(LimbType.Head, animation.HeadAngleInRadians, bodyBaseAngle, 2);
        ApplyFirstLimbAngle(LimbType.Torso, animation.TorsoAngleInRadians, bodyBaseAngle, 3);

        if (IsFiniteAngle(tailAngle))
        {
            int[] tailIndices = limbs.Select((limb, index) => (limb, index))
                .Where(pair => pair.limb.Params.ApplyTailAngle &&
                    (isSwimming && rotateTowardsMovement || pair.limb.type == LimbType.Tail))
                .Select(pair => pair.index)
                .ToArray();
            if (tailIndices.Length == 0)
            {
                int firstTail = Array.FindIndex(limbs, limb => limb.type == LimbType.Tail);
                if (firstTail >= 0) { tailIndices = new[] { firstTail }; }
            }
            foreach (int index in tailIndices)
            {
                rotations[index] = MathHelper.WrapAngle(bodyBaseAngle + tailAngle);
                priorities[index] = Math.Max(priorities[index], 1);
            }
        }

        foreach ((Limb limb, int index) in limbs.Select((limb, index) => (limb, index)))
        {
            if (limb.type is not (LimbType.LeftFoot or LimbType.RightFoot) ||
                !footAngles.TryGetValue(limb.Params.ID, out float angle))
            {
                continue;
            }
            rotations[index] = MathHelper.WrapAngle(footBaseAngle + angle);
            priorities[index] = Math.Max(priorities[index], 1);
        }

        rotations[rootIndex] = MathHelper.WrapAngle(rootTargetAngle);
        priorities[rootIndex] = 4;
        ApplyLockedJointRotations(limbs.Length, rootIndex, joints, rotations, priorities);
        if (!TrySolvePoseWithRotations(limbs.Length, rootIndex, joints, rotations, out RestPose[] poses))
        {
            return false;
        }
        for (int i = 0; i < limbs.Length; i++) { poseByLimb.Add(limbs[i], poses[i]); }
        return true;

        void ApplyFirstLimbAngle(LimbType type, float angle, float baseAngle, int priority)
        {
            if (!IsFiniteAngle(angle)) { return; }
            int index = Array.FindIndex(limbs, limb => limb.type == type);
            if (index < 0) { return; }
            rotations[index] = MathHelper.WrapAngle(baseAngle + angle);
            priorities[index] = Math.Max(priorities[index], priority);
        }
    }

    private static bool TryBuildRestPoseGraph(Ragdoll ragdoll, Limb[] limbs, Limb root,
        out int rootIndex, out List<RestJoint> joints)
    {
        rootIndex = -1;
        joints = new List<RestJoint>();
        var limbIndices = new Dictionary<Limb, int>();
        var limbIndicesById = new Dictionary<int, int>();
        for (int i = 0; i < limbs.Length; i++)
        {
            limbIndices[limbs[i]] = i;
            limbIndicesById[limbs[i].Params.ID] = i;
        }
        if (!limbIndices.TryGetValue(root, out rootIndex)) { return false; }

        foreach (RagdollParams.JointParams joint in ragdoll.RagdollParams.Joints)
        {
            if (!limbIndicesById.TryGetValue(joint.Limb1, out int limbAIndex) ||
                !limbIndicesById.TryGetValue(joint.Limb2, out int limbBIndex))
            {
                continue;
            }

            float jointScale = joint.Scale * ragdoll.RagdollParams.JointScale;
            joints.Add(new RestJoint(
                limbAIndex,
                limbBIndex,
                joint.Limb1Anchor * jointScale,
                joint.Limb2Anchor * jointScale,
                joint.WeldJoint ? 0.0f : MathHelper.ToRadians((joint.LowerLimit + joint.UpperLimit) * 0.5f),
                joint.WeldJoint ||
                joint.LimitEnabled &&
                Math.Abs(joint.LowerLimit) < 0.001f &&
                Math.Abs(joint.UpperLimit) < 0.001f));
        }
        return true;
    }

    private static bool IsFiniteAngle(float angle)
        => !float.IsNaN(angle) && !float.IsInfinity(angle);

    private static void ApplyLockedJointRotations(int limbCount, int rootIndex,
        IReadOnlyList<RestJoint> joints, float[] rotations, int[] priorities)
    {
        var adjacent = new List<int>[limbCount];
        for (int i = 0; i < limbCount; i++) { adjacent[i] = new List<int>(); }
        foreach (RestJoint joint in joints)
        {
            if (!joint.LocksRotation) { continue; }
            adjacent[joint.LimbAIndex].Add(joint.LimbBIndex);
            adjacent[joint.LimbBIndex].Add(joint.LimbAIndex);
        }

        var visited = new bool[limbCount];
        var queue = new Queue<int>();
        var component = new List<int>();
        for (int start = 0; start < limbCount; start++)
        {
            if (visited[start] || adjacent[start].Count == 0) { continue; }
            queue.Enqueue(start);
            visited[start] = true;
            component.Clear();
            int selected = start;
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                component.Add(current);
                if (priorities[current] > priorities[selected] ||
                    priorities[current] == priorities[selected] && current == rootIndex)
                {
                    selected = current;
                }
                foreach (int next in adjacent[current])
                {
                    if (visited[next]) { continue; }
                    visited[next] = true;
                    queue.Enqueue(next);
                }
            }
            foreach (int index in component) { rotations[index] = rotations[selected]; }
        }
    }

    internal static bool TrySolveRestPose(int limbCount, int rootIndex, IReadOnlyList<RestJoint> joints,
        out RestPose[] poses)
        => TrySolvePose(limbCount, rootIndex, joints, null, out poses);

    internal static bool TrySolvePoseWithRotations(int limbCount, int rootIndex,
        IReadOnlyList<RestJoint> joints, IReadOnlyList<float> rotations, out RestPose[] poses)
    {
        if (rotations.Count == limbCount)
        {
            return TrySolvePose(limbCount, rootIndex, joints, rotations, out poses);
        }
        poses = new RestPose[Math.Max(0, limbCount)];
        return false;
    }

    private static bool TrySolvePose(int limbCount, int rootIndex, IReadOnlyList<RestJoint> joints,
        IReadOnlyList<float>? rotations, out RestPose[] poses)
    {
        poses = new RestPose[Math.Max(0, limbCount)];
        if (limbCount <= 0 || rootIndex < 0 || rootIndex >= limbCount) { return false; }

        var adjacentJoints = new List<int>[limbCount];
        for (int i = 0; i < adjacentJoints.Length; i++) { adjacentJoints[i] = new List<int>(); }
        for (int i = 0; i < joints.Count; i++)
        {
            RestJoint joint = joints[i];
            if (joint.LimbAIndex < 0 || joint.LimbAIndex >= limbCount ||
                joint.LimbBIndex < 0 || joint.LimbBIndex >= limbCount)
            {
                continue;
            }
            adjacentJoints[joint.LimbAIndex].Add(i);
            adjacentJoints[joint.LimbBIndex].Add(i);
        }

        var positioned = new bool[limbCount];
        var queue = new Queue<int>();
        positioned[rootIndex] = true;
        poses[rootIndex] = new RestPose(Vector2.Zero, rotations?[rootIndex] ?? 0.0f);
        queue.Enqueue(rootIndex);
        int positionedCount = 1;

        while (queue.Count > 0)
        {
            int currentIndex = queue.Dequeue();
            RestPose currentPose = poses[currentIndex];
            foreach (int jointIndex in adjacentJoints[currentIndex])
            {
                RestJoint joint = joints[jointIndex];
                bool currentIsA = joint.LimbAIndex == currentIndex;
                int targetIndex = currentIsA ? joint.LimbBIndex : joint.LimbAIndex;
                if (positioned[targetIndex]) { continue; }

                Vector2 currentAnchor = currentIsA ? joint.AnchorA : joint.AnchorB;
                Vector2 targetAnchor = currentIsA ? joint.AnchorB : joint.AnchorA;
                float targetRotation = rotations?[targetIndex] ??
                    (currentIsA
                        ? currentPose.Rotation + joint.Angle
                        : currentPose.Rotation - joint.Angle);
                Vector2 worldAnchor = currentPose.Position + RotateVector(currentAnchor, currentPose.Rotation);
                Vector2 targetPosition = worldAnchor - RotateVector(targetAnchor, targetRotation);
                poses[targetIndex] = new RestPose(targetPosition, targetRotation);
                positioned[targetIndex] = true;
                positionedCount++;
                queue.Enqueue(targetIndex);
            }
        }

        return positionedCount == limbCount;
    }

    private static Vector2 RotateVector(Vector2 value, float rotation)
    {
        float c = MathF.Cos(rotation);
        float s = MathF.Sin(rotation);
        return new Vector2(c * value.X - s * value.Y, s * value.X + c * value.Y);
    }

    private static string GetRuntimeFingerprint(string key, Character character)
    {
        lock (Sync)
        {
            if (RuntimeFingerprints.TryGetValue(key, out string? cached)) { return cached; }
        }

        string fingerprint = ComputeFingerprint(character.Prefab.ConfigElement, character.AnimController.RagdollParams.OriginalElement);
        lock (Sync) { RuntimeFingerprints[key] = fingerprint; }
        return fingerprint;
    }

    private static IEnumerable<DecorationCandidate> SelectDecorations(List<DecorationCandidate> candidates, ushort characterId)
    {
        foreach (DecorationCandidate candidate in candidates.Where(c => c.GroupId <= 0)) { yield return candidate; }
        foreach (IGrouping<int, DecorationCandidate> group in candidates.Where(c => c.GroupId > 0).GroupBy(c => c.GroupId))
        {
            DecorationCandidate[] options = group.ToArray();
            yield return options[characterId % options.Length];
        }
    }

    private static void AddSpriteSnapshot(List<SpriteSnapshot> destination, Character character,
        RagdollParams.SpriteParams sprite, Vector2 position, float rotation, float scale,
        bool facingLeft, bool flipHorizontal, bool flipVertical, Color tint,
        TargetingRegionKind targetingRegion)
    {
        string texturePath = ResolveTexturePath(character, sprite);
        if (string.IsNullOrWhiteSpace(texturePath)) { return; }
        Rectangle rect = sprite.SourceRect;
        float originX = sprite.Origin.X * rect.Width;
        float originY = sprite.Origin.Y * rect.Height;
        if (facingLeft)
        {
            // Sprite.LoadParams mirrors the relative origin when the ragdoll faces left.
            originX = rect.Width - originX;
        }
        destination.Add(new SpriteSnapshot
        {
            TexturePath = texturePath,
            RectX = rect.X,
            RectY = rect.Y,
            RectWidth = rect.Width,
            RectHeight = rect.Height,
            OriginX = originX,
            OriginY = originY,
            PositionX = position.X,
            PositionY = position.Y,
            Rotation = rotation,
            ScaleX = flipHorizontal ? -scale : scale,
            ScaleY = flipVertical ? -scale : scale,
            TintR = tint.R,
            TintG = tint.G,
            TintB = tint.B,
            TintA = tint.A,
            Depth = sprite.Depth,
            TargetingRegion = targetingRegion
        });
    }

    private static TargetingRegionKind ClassifyTargetingRegion(Limb limb, CreatureDescriptor descriptor)
    {
        if (limb.IgnoreCollisions || limb.AttackPriority <= 0.0f)
        {
            return TargetingRegionKind.NonTargetable;
        }

        DefenseDescriptor[] broadModifiers = descriptor.Defenses
            .Where(defense => DefenseAppliesToLimb(defense, limb) &&
                              IsGeneralDirectDamageModifier(defense))
            .ToArray();
        bool armored = broadModifiers.Any(defense =>
            defense.DeflectsProjectiles == true ||
            defense.DamageMultiplier is < 0.99f);
        if (armored) { return TargetingRegionKind.Armored; }

        return broadModifiers.Any(defense => defense.DamageMultiplier is > 1.01f)
            ? TargetingRegionKind.Vulnerable
            : TargetingRegionKind.Exposed;
    }

    private static bool DefenseAppliesToLimb(DefenseDescriptor defense, Limb limb)
    {
        if (defense.LimbId >= 0) { return defense.LimbId == limb.Params.ID; }
        string defenseLimb = Normalize(defense.Limb);
        return defenseLimb.Length > 0 &&
            (defenseLimb == Normalize(limb.Params.Name) ||
             defenseLimb == Normalize(limb.Params.Type.ToString()) ||
             defenseLimb == Normalize(limb.Params.ID.ToString(CultureInfo.InvariantCulture)));
    }

    private static string ResolveTexturePath(Character character, RagdollParams.SpriteParams sprite)
    {
        ContentPath? path = sprite.Element?.GetAttributeContentPath("texture");
        if (ReferenceEquals(path, null) || path.IsPathNullOrWhiteSpace())
        {
            path = ContentPath.FromRaw(sprite.Element?.ContentPackage ?? character.Prefab.ContentPackage, sprite.GetTexturePath());
        }
        return path?.FullPath ?? string.Empty;
    }

    private static bool GenerateEntry(
        CreatureSnapshot snapshot,
        bool queueRetry = true,
        bool queueDescription = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            CompositionResult composition = PortraitComposer.ComposeCancelable(
                snapshot,
                portraitDirectory,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (shuttingDown) { return false; }
            lock (Sync)
            {
                if (DeletedKeys.Contains(snapshot.Key))
                {
                    TryDeleteStoredFile(composition.OutputPath);
                    TryDeleteStoredFile(composition.TargetingOutputPath);
                    return false;
                }
            }
            if (snapshot.PortraitOnly)
            {
                return SavePortraitOnlyEntry(snapshot, composition);
            }

            string? previousDescription = null;
            int previousDescriptionVersion = 0;
            string? previousTargeting = null;
            int previousTargetingVersion = 0;
            bool previousManualDescriptionRequested = false;
            lock (Sync)
            {
                if (Entries.TryGetValue(snapshot.Key, out GeneratedEntry? previous) &&
                    (!queueDescription ||
                     string.Equals(previous.PrefabFingerprint, snapshot.Fingerprint, StringComparison.Ordinal)))
                {
                    previousDescription = previous.Description;
                    previousDescriptionVersion = previous.DescriptionVersion;
                    previousTargeting = previous.Summary.Targeting;
                    previousTargetingVersion = previous.TargetingVersion;
                    previousManualDescriptionRequested = previous.ManualDescriptionRequested;
                }
            }
            string size = ClassifySize(composition.NativeWidth, composition.NativeHeight);
            CreatureSummary summary = SummarizeDescriptor(snapshot.Descriptor, size);
            bool isPet = summary.IsPet == true;
            bool generatedTargetingMap = !string.IsNullOrWhiteSpace(composition.TargetingOutputPath);
            summary.Targeting = isPet ? null : previousTargeting;
            var entry = new GeneratedEntry
            {
                Name = snapshot.Name,
                Aliases = BestiaryAliasUtility.Build(null, snapshot.Name, snapshot.LocalizedAliases),
                SpeciesIdentifier = snapshot.SpeciesIdentifier,
                BaseSpeciesIdentifier = OptionalDistinctBaseSpecies(snapshot.SpeciesIdentifier, snapshot.BaseSpeciesIdentifier),
                Description = previousDescription,
                Size = size,
                Summary = summary,
                SourcePackageName = snapshot.SourcePackageName,
                PrefabFingerprint = snapshot.Fingerprint,
                PortraitPath = MakeStoredPath(composition.OutputPath),
                SummaryVersion = snapshot.Descriptor.Version,
                DescriptionVersion = previousDescriptionVersion,
                TargetingVersion = isPet
                    ? 0
                    : generatedTargetingMap && queueDescription
                        ? 0
                        : previousTargetingVersion,
                ManualDescriptionRequested = previousManualDescriptionRequested,
                SuppressAutomaticVision = !queueDescription,
                TargetingPlan = isPet ? BestiaryTargetingAnalysis.Empty : snapshot.TargetingPlan,
                Status = "portrait_ready"
            };

            lock (Sync)
            {
                GenerationRetryAfterUtc.Remove(snapshot.Key);
                Entries[snapshot.Key] = entry;
                PruneUnreferencedPortraitsLocked();
                SaveCatalogLocked();
                if (queueDescription) { QueueVisionLocked(snapshot.Key, entry); }
                Interlocked.Increment(ref catalogRevision);
            }
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] generated 512x512 JPEG portrait for " + snapshot.Name +
                "; sprites=" + composition.RenderedParts + " fitScale=" + composition.FitScale.ToString("0.###", CultureInfo.InvariantCulture) +
                " targetingRegions=" + CountTargetingRegions(snapshot.TargetingPlan) +
                " targetingMap=" + (generatedTargetingMap ? "yes" : "no") +
                " attacks=" + snapshot.Descriptor.Attacks.Length +
                " afflictions=" + snapshot.Descriptor.Attacks.SelectMany(attack => attack.Afflictions).Count() +
                " spawnContexts=" + snapshot.Descriptor.DeclaredSpawnContexts.Length);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            lock (Sync)
            {
                GenerationRetryAfterUtc[snapshot.Key] = DateTime.UtcNow + GenerationRetryDelay;
                if (!queueRetry)
                {
                    MarkPortraitGenerationFailedLocked(snapshot, ex.Message);
                }
            }
            if (queueRetry) { QueueSpawnKey(snapshot.Key); }
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] portrait generation failed for " + snapshot.Name + ": " + ex.Message);
            return false;
        }
        finally
        {
            lock (Sync) { ActiveKeys.Remove(snapshot.Key); }
        }
    }

    private static bool SavePortraitOnlyEntry(
        CreatureSnapshot snapshot,
        CompositionResult composition)
    {
        lock (Sync)
        {
            if (DeletedKeys.Contains(snapshot.Key)) { return false; }
            bool hasExistingEntry = Entries.TryGetValue(snapshot.Key, out GeneratedEntry? entry);
            entry ??= new GeneratedEntry
            {
                Summary = SummarizeDescriptor(
                    snapshot.Descriptor,
                    ClassifySize(composition.NativeWidth, composition.NativeHeight)),
                SummaryVersion = snapshot.Descriptor.Version
            };

            entry.Name = snapshot.Name;
            entry.Aliases = BestiaryAliasUtility.Build(
                entry.Aliases,
                snapshot.Name,
                snapshot.LocalizedAliases);
            entry.SpeciesIdentifier = snapshot.SpeciesIdentifier;
            entry.BaseSpeciesIdentifier = OptionalDistinctBaseSpecies(
                snapshot.SpeciesIdentifier,
                snapshot.BaseSpeciesIdentifier);
            entry.SourcePackageName = snapshot.SourcePackageName;
            entry.PrefabFingerprint = snapshot.Fingerprint;
            entry.PortraitPath = MakeStoredPath(composition.OutputPath);
            if (string.IsNullOrWhiteSpace(entry.Size))
            {
                entry.Size = ClassifySize(composition.NativeWidth, composition.NativeHeight);
            }
            if (entry.Summary.IsPet == true)
            {
                entry.TargetingPlan = BestiaryTargetingAnalysis.Empty;
                entry.Summary.Targeting = null;
                entry.TargetingVersion = 0;
            }
            else if (snapshot.TargetingPlan.HasAdvice || !entry.TargetingPlan.HasAdvice)
            {
                entry.TargetingPlan = snapshot.TargetingPlan;
            }
            entry.PortraitError = null;
            entry.SuppressAutomaticVision = true;
            entry.Status = string.IsNullOrWhiteSpace(entry.Description)
                ? "portrait_ready"
                : "described";
            Entries[snapshot.Key] = entry;
            QueuedVisionKeys.Remove(snapshot.Key);
            GenerationRetryAfterUtc.Remove(snapshot.Key);
            PruneUnreferencedPortraitsLocked();
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] regenerated image-only portrait for " +
                snapshot.Name + "; sprites=" + composition.RenderedParts +
                " targetingMap=" + (!string.IsNullOrWhiteSpace(composition.TargetingOutputPath) ? "yes" : "no") +
                " preservedCard=" + (hasExistingEntry ? "yes" : "no"));
            return true;
        }
    }

    private static void MarkPortraitGenerationFailedLocked(CreatureSnapshot snapshot, string error)
    {
        if (DeletedKeys.Contains(snapshot.Key)) { return; }
        if (snapshot.PortraitOnly &&
            Entries.TryGetValue(snapshot.Key, out GeneratedEntry? existing))
        {
            existing.Status = "portrait_failed";
            existing.PortraitError = Trim(error, 500);
            existing.SuppressAutomaticVision = true;
            SaveCatalogLocked();
            Interlocked.Increment(ref catalogRevision);
            return;
        }
        if (!Entries.TryGetValue(snapshot.Key, out GeneratedEntry? entry))
        {
            entry = new GeneratedEntry
            {
                PortraitPath = string.Empty
            };
            Entries[snapshot.Key] = entry;
        }

        entry.Name = snapshot.Name;
        entry.Aliases = BestiaryAliasUtility.Build(entry.Aliases, snapshot.Name, snapshot.LocalizedAliases);
        entry.SpeciesIdentifier = snapshot.SpeciesIdentifier;
        entry.BaseSpeciesIdentifier = OptionalDistinctBaseSpecies(snapshot.SpeciesIdentifier, snapshot.BaseSpeciesIdentifier);
        CreatureSummary refreshedSummary = SummarizeDescriptor(snapshot.Descriptor, entry.Size);
        refreshedSummary.Targeting = refreshedSummary.IsPet == true ? null : entry.Summary.Targeting;
        entry.Summary = refreshedSummary;
        entry.SourcePackageName = snapshot.SourcePackageName;
        entry.PrefabFingerprint = snapshot.Fingerprint;
        entry.SummaryVersion = snapshot.Descriptor.Version;
        entry.TargetingPlan = snapshot.TargetingPlan;
        entry.Status = "portrait_failed";
        entry.PortraitError = Trim(error, 500);
        SaveCatalogLocked();
        Interlocked.Increment(ref catalogRevision);
    }

    private static void UpdateSummaryOnly(CreatureSnapshot snapshot)
    {
        try
        {
            lock (Sync)
            {
                if (DeletedKeys.Contains(snapshot.Key)) { return; }
                if (!Entries.TryGetValue(snapshot.Key, out GeneratedEntry? entry)) { return; }
                entry.Aliases = BestiaryAliasUtility.Build(entry.Aliases, snapshot.Name, snapshot.LocalizedAliases);
                CreatureSummary refreshedSummary = SummarizeDescriptor(snapshot.Descriptor, entry.Size);
                refreshedSummary.Targeting = refreshedSummary.IsPet == true ? null : entry.Summary.Targeting;
                bool descriptionFactsChanged = !HasSameFieldGuideFacts(entry.Summary, refreshedSummary);
                entry.SummaryVersion = snapshot.Descriptor.Version;
                entry.Summary = refreshedSummary;
                entry.SuppressAutomaticVision = false;
                entry.TargetingPlan = refreshedSummary.IsPet == true
                    ? BestiaryTargetingAnalysis.Empty
                    : snapshot.TargetingPlan;
                bool targetingAnalysisReady = targetingGuidanceEnabled &&
                    refreshedSummary.IsPet != true &&
                    entry.TargetingVersion < CurrentTargetingAdviceVersion &&
                    entry.TargetingPlan.HasAdvice;
                if (descriptionFactsChanged || targetingAnalysisReady)
                {
                    entry.DescriptionVersion = 0;
                    entry.Status = "portrait_ready";
                    entry.VisionAttempts = 0;
                    entry.VisionError = null;
                    QueueVisionLocked(snapshot.Key, entry);
                }
                SaveCatalogLocked();
                Interlocked.Increment(ref catalogRevision);
            }
            if (snapshot.Descriptor.Version >= CurrentSummaryVersion)
            {
                PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] refreshed creature summaries for " + snapshot.Name +
                    "; attacks=" + snapshot.Descriptor.Attacks.Length +
                    " afflictions=" + snapshot.Descriptor.Attacks.SelectMany(attack => attack.Afflictions).Count() +
                    " spawnContexts=" + snapshot.Descriptor.DeclaredSpawnContexts.Length);
            }
        }
        catch (Exception ex)
        {
            lock (Sync) { GenerationRetryAfterUtc[snapshot.Key] = DateTime.UtcNow + GenerationRetryDelay; }
            QueueSpawnKey(snapshot.Key);
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] creature summary refresh failed for " + snapshot.Name + ": " + ex.Message);
        }
        finally
        {
            lock (Sync) { ActiveKeys.Remove(snapshot.Key); }
        }
    }

    private static bool DescriptorIsPet(CreatureDescriptor descriptor)
        => descriptor.SpecialBehaviors.Any(behavior =>
        {
            string type = Normalize(behavior.Type);
            return type is "petbehavior" or "pet behavior";
        });

    private static CreatureSummary SummarizeDescriptor(CreatureDescriptor descriptor, string size)
        => new()
        {
            Biology = OptionalText(BuildBiologySummary(descriptor, size)),
            Movement = OptionalText(descriptor.MovementSummary),
            Behavior = OptionalText(descriptor.BehaviorSummary),
            Threats = OptionalText(descriptor.ThreatSummary),
            Habitat = OptionalText(descriptor.SpawnSummary),
            Loot = OptionalText(descriptor.LootSummary),
            IsPet = DescriptorIsPet(descriptor) ? true : null
        };

    private static bool HasSameFieldGuideFacts(CreatureSummary current, CreatureSummary refreshed)
        => current.IsPet == refreshed.IsPet &&
           string.Equals(current.Biology, refreshed.Biology, StringComparison.Ordinal) &&
           string.Equals(current.Movement, refreshed.Movement, StringComparison.Ordinal) &&
           string.Equals(current.Behavior, refreshed.Behavior, StringComparison.Ordinal) &&
           string.Equals(current.Threats, refreshed.Threats, StringComparison.Ordinal) &&
           string.Equals(current.Habitat, refreshed.Habitat, StringComparison.Ordinal);

    private static string DeriveVisionStatus(GeneratedEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.PortraitError) ||
            !File.Exists(ResolveStoredPath(entry.PortraitPath)))
        {
            return "portrait_failed";
        }
        if (!string.IsNullOrWhiteSpace(entry.Description) &&
            entry.DescriptionVersion >= GetRequiredDescriptionVersion(entry))
        {
            return "described";
        }
        if (!string.IsNullOrWhiteSpace(entry.VisionError) ||
            entry.VisionAttempts >= 3)
        {
            return "vision_failed";
        }
        return "portrait_ready";
    }

    private static int GetRequiredDescriptionVersion(GeneratedEntry entry)
        => entry.Summary.IsPet == true
            ? CurrentPetDescriptionVersion
            : CurrentCreatureDescriptionVersion;

    private static bool NeedsVisionLocked(GeneratedEntry entry)
    {
        bool descriptionNeeded = string.IsNullOrWhiteSpace(entry.Description) ||
            entry.DescriptionVersion < GetRequiredDescriptionVersion(entry);
        bool targetingNeeded = targetingGuidanceEnabled &&
            entry.Summary.IsPet != true &&
            entry.TargetingPlan.HasAdvice &&
            HasTargetingPortrait(entry) &&
            entry.TargetingVersion < CurrentTargetingAdviceVersion;
        return descriptionNeeded || targetingNeeded;
    }

    private static bool HasTargetingPortrait(GeneratedEntry entry)
        => entry.Summary.IsPet != true &&
           File.Exists(ResolveTargetingPortraitPath(entry));

    private static int CountTargetingRegions(BestiaryTargetingAnalysis analysis)
        => analysis.Reliable.Length + analysis.Supplemental.Length +
           analysis.Conditional.Length + analysis.Avoid.Length;

    private static string? OptionalDistinctBaseSpecies(string? species, string? baseSpecies)
    {
        string? optional = OptionalText(baseSpecies);
        return optional == null || string.Equals(Normalize(species), Normalize(optional), StringComparison.Ordinal)
            ? null
            : optional;
    }

    private static string? OptionalText(string? value)
    {
        string? trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static void LoadCuratedAliases()
    {
        string path = Path.Combine(modRoot, "Data", "Bestiary.json");
        if (!File.Exists(path)) { return; }
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            curatedEntryCount = document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Count()
                : 0;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                AddCuratedAlias(property.Name);
                if (property.Value.TryGetProperty("Name", out JsonElement name)) { AddCuratedAlias(name.GetString()); }
                string? speciesIdentifier = null;
                if (property.Value.TryGetProperty("SpeciesIdentifier", out JsonElement species))
                {
                    speciesIdentifier = species.GetString();
                    AddCuratedAlias(speciesIdentifier);
                }
                if (property.Value.TryGetProperty("Aliases", out JsonElement aliases) && aliases.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement alias in aliases.EnumerateArray()) { AddCuratedAlias(alias.GetString()); }
                }
                string? sourcePackageName = property.Value.TryGetProperty("SourcePackageName", out JsonElement sourcePackage)
                    ? sourcePackage.GetString()
                    : null;
                if (!string.IsNullOrWhiteSpace(speciesIdentifier))
                {
                    // Loading the package also registers non-English aliases for Lua's transient stem index.
                    GetLocalizedAliasesForSpecies(speciesIdentifier, sourcePackageName);
                }
            }
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] curated alias scan failed: " + ex.Message);
        }
    }

    private static void AddCuratedAlias(string? value)
    {
        string normalized = Normalize(value);
        if (!string.IsNullOrWhiteSpace(normalized)) { CuratedAliases.Add(normalized); }
    }

    private static void RegisterLocalizationPackages()
    {
        try
        {
            foreach (ContentPackage package in ContentPackageManager.EnabledPackages.All)
            {
                string packageRoot = BestiaryLocalizationAliasIndex.NormalizePackageIdentity(package.Path);
                if (packageRoot.Length == 0) { continue; }
                LocalizationPackageRootsByName[package.Name] = packageRoot;

                TextFile[] textFiles = package.Files.OfType<TextFile>().ToArray();
                foreach (TextFile textFile in textFiles)
                {
                    LocalizedCreatureNames.RegisterTextFile(packageRoot, textFile.Path.FullPath);
                }
                if (textFiles.Length > 0 && !package.Files.Any(file => file is CharacterFile))
                {
                    GlobalLocalizationPackageRoots.Add(packageRoot);
                }
                if (ReferenceEquals(package, ContentPackageManager.VanillaCorePackage))
                {
                    vanillaLocalizationPackageRoot = packageRoot;
                }
            }
            PendingLogs.Enqueue("[AI_NPC Bestiary/STEP] registered creature localization files; packages=" +
                LocalizedCreatureNames.PackageCount + " textFiles=" +
                LocalizedCreatureNames.RegisteredTextFileCount);
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] could not register creature localization files: " +
                ex.GetBaseException().Message);
        }
    }

    private static string[] GetLocalizedAliasesForSpecies(
        string? speciesIdentifier,
        string? sourcePackageName)
    {
        CharacterPrefab? prefab = null;
        if (!string.IsNullOrWhiteSpace(speciesIdentifier))
        {
            try { prefab = CharacterPrefab.FindBySpeciesName(speciesIdentifier.ToIdentifier()); }
            catch { }
        }
        return GetLocalizedAliases(prefab, speciesIdentifier, sourcePackageName);
    }

    private static string[] GetLocalizedAliases(
        CharacterPrefab? prefab,
        string? speciesIdentifier,
        string? sourcePackageName)
    {
        string translationIdentifier = prefab?.ConfigElement
            .GetAttributeString("speciestranslationoverride", string.Empty) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(translationIdentifier))
        {
            translationIdentifier = speciesIdentifier?.Trim() ?? string.Empty;
        }
        if (translationIdentifier.Length == 0) { return Array.Empty<string>(); }

        var packageRoots = new List<string>();
        string preferredPackageRoot = BestiaryLocalizationAliasIndex.NormalizePackageIdentity(
            prefab?.ContentPackage?.Path);
        if (preferredPackageRoot.Length == 0 &&
            !string.IsNullOrWhiteSpace(sourcePackageName) &&
            LocalizationPackageRootsByName.TryGetValue(sourcePackageName, out string? registeredRoot))
        {
            preferredPackageRoot = registeredRoot;
        }
        if (preferredPackageRoot.Length > 0) { packageRoots.Add(preferredPackageRoot); }
        if (vanillaLocalizationPackageRoot.Length > 0) { packageRoots.Add(vanillaLocalizationPackageRoot); }
        packageRoots.AddRange(GlobalLocalizationPackageRoots);

        string[] result = LocalizedCreatureNames.GetAliases(
            packageRoots,
            new[] { translationIdentifier });
        foreach (string error in LocalizedCreatureNames.DrainErrors())
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] " + error);
        }
        return result;
    }

    private static void LoadGeneratedCatalog()
    {
        if (!File.Exists(catalogPath)) { return; }
        try
        {
            string catalogJson = File.ReadAllText(catalogPath);
            using JsonDocument document = JsonDocument.Parse(catalogJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) { return; }

            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Object) { continue; }
                GeneratedEntry? entry = JsonSerializer.Deserialize<GeneratedEntry>(
                    property.Value.GetRawText(),
                    JsonOptions);
                if (entry == null) { continue; }

                entry.BaseSpeciesIdentifier = OptionalDistinctBaseSpecies(entry.SpeciesIdentifier, entry.BaseSpeciesIdentifier);
                entry.Description = OptionalText(entry.Description);
                entry.VisionError = OptionalText(entry.VisionError);
                entry.Summary ??= new CreatureSummary();
                string[] aliases = BestiaryAliasUtility.Build(
                    entry.Aliases,
                    entry.Name,
                    GetLocalizedAliasesForSpecies(
                        entry.SpeciesIdentifier,
                        entry.SourcePackageName));
                entry.Aliases = aliases;
                entry.Status = DeriveVisionStatus(entry);
                if (entry.Status == "described" && (entry.VisionAttempts != 0 || entry.VisionError != null))
                {
                    entry.VisionAttempts = 0;
                    entry.VisionError = null;
                }
                string key = BuildKey(entry.SpeciesIdentifier);
                if (string.IsNullOrWhiteSpace(key)) { continue; }
                Entries[key] = entry;
            }
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] generated catalog load failed: " + ex.Message);
        }
    }

    private static int PruneUnreferencedPortraitsLocked()
    {
        if (!Directory.Exists(portraitDirectory)) { return 0; }
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GeneratedEntry entry in Entries.Values)
        {
            string path = ResolveStoredPath(entry.PortraitPath);
            if (!string.IsNullOrWhiteSpace(path)) { referenced.Add(path); }
            string targetingPath = ResolveTargetingPortraitPath(entry);
            if (!string.IsNullOrWhiteSpace(targetingPath)) { referenced.Add(targetingPath); }
        }

        int removed = 0;
        foreach (string portraitPath in Directory.EnumerateFiles(portraitDirectory, "*.jpg", SearchOption.TopDirectoryOnly))
        {
            string fullPath = Path.GetFullPath(portraitPath);
            if (referenced.Contains(fullPath)) { continue; }
            try
            {
                File.Delete(fullPath);
                removed++;
            }
            catch (Exception ex)
            {
                PendingLogs.Enqueue($"[AI_NPC Bestiary/FAIL] could not remove redundant portrait {Path.GetFileName(fullPath)}: {ex.Message}");
            }
        }
        return removed;
    }

    private static void QueueUnresolvedPortraits()
    {
        foreach ((string key, GeneratedEntry entry) in Entries)
        {
            if (entry.Status == "portrait_failed" || entry.VisionAttempts >= 3) { continue; }
            QueueVisionLocked(key, entry);
        }
    }

    private static void QueueVisionLocked(string key, GeneratedEntry entry)
    {
        bool targetingAssetsMissing = targetingGuidanceEnabled &&
            entry.Summary.IsPet != true &&
            entry.TargetingVersion < CurrentTargetingAdviceVersion &&
            (!entry.TargetingPlan.HasAdvice || !HasTargetingPortrait(entry));
        if (entry.SuppressAutomaticVision ||
            entry.Status == "portrait_failed" ||
            targetingAssetsMissing ||
            !NeedsVisionLocked(entry) ||
            entry.VisionAttempts >= 3 ||
            !File.Exists(ResolveStoredPath(entry.PortraitPath))) { return; }
        if (QueuedVisionKeys.Add(key)) { VisionQueue.Enqueue(key); }
    }

    private static void SaveCatalogLocked()
    {
        string json = JsonSerializer.Serialize(Entries, JsonOptions);
        string temp = catalogPath + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            ReplaceFileWithRetry(
                temp,
                catalogPath,
                "Bestiary catalog replacement",
                maxAttempts: 3,
                initialDelayMilliseconds: 10);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException(
                "Could not save the bestiary catalog \"" + catalogPath + "\": " +
                ex.GetBaseException().Message,
                ex);
        }
        finally
        {
            TryDeleteTemporaryFile(temp);
        }
    }

    private static void ReplaceFileWithRetry(
        string temporaryPath,
        string destinationPath,
        string operation,
        int maxAttempts,
        int initialDelayMilliseconds,
        Action? cancellationCheck = null)
    {
        Exception? lastError = null;
        int attempts = Math.Max(1, maxAttempts);
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            cancellationCheck?.Invoke();
            try
            {
                File.Move(temporaryPath, destinationPath, true);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                lastError = ex;
                if (attempt >= attempts) { break; }
                Thread.Sleep(Math.Max(1, initialDelayMilliseconds) * attempt);
            }
        }

        throw new IOException(
            operation + " failed for \"" + destinationPath + "\": " +
            (lastError?.GetBaseException().Message ?? "Unknown file access error."),
            lastError);
    }

    private static void TryDeleteTemporaryFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) { return; }
        try
        {
            if (File.Exists(path)) { File.Delete(path); }
        }
        catch
        {
        }
    }

    private static CreatureDescriptor BuildCreatureDescriptor(Character character, XElement? ragdollElement)
        => BuildCreatureDescriptor(
            character.Prefab,
            character.AnimController.RagdollParams,
            character,
            ragdollElement);

    private static CreatureDescriptor BuildPortraitDescriptor(
        CharacterPrefab prefab,
        RagdollParams ragdollParams)
    {
        XElement[] aiElements = GetCharacterConfigElements(prefab)
            .SelectMany(element => ElementsNamed(element, "ai"))
            .ToArray();
        return new CreatureDescriptor
        {
            Version = CurrentSummaryVersion,
            SpecialBehaviors = ReadSpecialBehaviors(aiElements),
            Defenses = ReadDefenseDescriptors(ragdollParams.OriginalElement)
        };
    }

    private static CreatureDescriptor BuildCreatureDescriptor(
        CharacterPrefab prefab,
        RagdollParams ragdollParams,
        Character? character,
        XElement? ragdollElement = null)
    {
        ragdollElement ??= ragdollParams.OriginalElement;
        XElement[] characterElements = GetCharacterConfigElements(prefab);
        XElement[] healthElements = characterElements.SelectMany(element => ElementsNamed(element, "health")).ToArray();
        XElement[] aiElements = characterElements.SelectMany(element => ElementsNamed(element, "ai")).ToArray();
        XElement[] attackModifiers = characterElements.SelectMany(element => ElementsNamed(element, "attack")).ToArray();
        DefenseDescriptor[] defenses = ReadDefenseDescriptors(ragdollElement);

        var descriptor = new CreatureDescriptor
        {
            Version = CurrentSummaryVersion,
            Biology = new BiologyDescriptor
            {
                Group = FirstAttribute(characterElements, "group"),
                Vitality = FirstFloat(healthElements, "vitality"),
                DoesBleed = FirstBool(healthElements, "doesbleed"),
                CrushDepth = FirstAttribute(healthElements, "crushdepth"),
                ConstantHealthRegeneration = FirstFloat(healthElements, "constanthealthregeneration"),
                HealthRegenerationWhenEating = FirstFloat(healthElements, "healthregenerationwheneating"),
                StunImmunity = FirstBool(healthElements, "stunimmunity"),
                PoisonImmunity = FirstBool(healthElements, "poisonimmunity"),
                PoisonVulnerability = FirstFloat(healthElements, "poisonvulnerability"),
                Immunities = SplitValues(FirstAttribute(healthElements, "immunities")),
                CanEnterSubmarine = ParseNullableBool(ragdollElement, "canentersubmarine"),
                Draggable = ParseNullableBool(ragdollElement, "draggable")
            },
            Movement = character != null
                ? ReadMovementDescriptor(character)
                : ReadMovementDescriptor(prefab, ragdollParams),
            Behavior = new BehaviorDescriptor
            {
                CombatStrength = FirstFloat(aiElements, "combatstrength"),
                Sight = FirstFloat(aiElements, "sight"),
                Hearing = FirstFloat(aiElements, "hearing"),
                MaxPerceptionDistance = FirstFloat(aiElements, "maxperceptiondistance"),
                FleeHealthThreshold = FirstFloat(aiElements, "fleehealththreshold"),
                AttackWhenProvoked = FirstBool(aiElements, "attackwhenprovoked"),
                AggressiveBoarding = FirstBool(aiElements, "aggressiveboarding"),
                AvoidGunfire = FirstBool(aiElements, "avoidgunfire"),
                AvoidAbyss = FirstBool(aiElements, "avoidabyss"),
                StayInAbyss = FirstBool(aiElements, "stayinabyss"),
                CanOpenDoors = FirstBool(aiElements, "canopendoors"),
                TargetOuterWalls = FirstBool(aiElements, "targetouterwalls"),
                UsePathFindingToGetInside = FirstBool(aiElements, "usepathfindingtogetinside"),
                PatrolDry = FirstBool(aiElements, "patroldry"),
                PatrolFlooded = FirstBool(aiElements, "patrolflooded"),
                DamageMultiplier = FirstFloat(attackModifiers, "damagemultiplier"),
                RangeMultiplier = FirstFloat(attackModifiers, "rangemultiplier"),
                ImpactMultiplier = FirstFloat(attackModifiers, "impactmultiplier")
            },
            TargetReactions = ReadTargetReactions(aiElements),
            SpecialBehaviors = ReadSpecialBehaviors(aiElements),
            Attacks = ReadAttackDescriptors(ragdollElement),
            Mechanics = BestiaryMechanicClassifier.Analyze(new BestiaryMechanicContext
            {
                SpeciesIdentifier = prefab.Identifier.Value,
                CharacterElements = characterElements,
                RagdollElements = ragdollElement == null ? Array.Empty<XElement>() : new[] { ragdollElement },
                ResolveItemElements = ResolveItemMechanicElements,
                ResolveAfflictionElements = ResolveAfflictionMechanicElements,
                ResolveItemName = GetItemDisplayName,
                ResolveAfflictionName = identifier => GetAfflictionMetadata(identifier).Name,
                ResolveCreatureName = GetCreaturePrefabDisplayName
            }),
            Defenses = defenses,
            DeclaredLoot = ReadDeclaredLoot(characterElements),
            DeclaredSpawnContexts = ReadDeclaredSpawnContexts(prefab),
            ObservedBiomes = ReadObservedBiomes()
        };

        if (character != null)
        {
            CreatureStructuralThreatAnalyzer.TryGetProfile(character, out descriptor.StructuralThreat);
        }
        else if (ragdollElement != null)
        {
            CreatureStructuralThreatAnalyzer.TryGetProfile(prefab, ragdollElement, out descriptor.StructuralThreat);
        }

        descriptor.Durability = ReadDurabilityDescriptor(character, ragdollParams, defenses);
        descriptor.LootSummary = BuildLootSummary(descriptor.DeclaredLoot);
        descriptor.BiologySummary = BuildBiologySummary(descriptor, string.Empty);
        descriptor.MovementSummary = BuildMovementSummary(descriptor);
        descriptor.BehaviorSummary = BuildBehaviorSummary(descriptor);
        descriptor.ThreatSummary = BuildThreatSummary(descriptor);
        descriptor.SpawnSummary = BuildSpawnSummary(descriptor);
        return descriptor;
    }

    private static IEnumerable<XElement> ResolveItemMechanicElements(string identifier)
    {
        if (ItemPrefab.Prefabs.TryGet(identifier, out ItemPrefab? prefab) && prefab?.ConfigElement != null)
        {
            yield return prefab.ConfigElement;
        }
    }

    private static IEnumerable<XElement> ResolveAfflictionMechanicElements(string identifier)
    {
        if (AfflictionPrefab.Prefabs.TryGet(identifier, out AfflictionPrefab? prefab) && prefab?.configElement != null)
        {
            yield return prefab.configElement;
        }
    }

    private static string GetCreaturePrefabDisplayName(string identifier)
    {
        if (CharacterPrefab.Prefabs.TryGet(identifier, out CharacterPrefab? prefab) && prefab != null)
        {
            string name = prefab.Name;
            if (!string.IsNullOrWhiteSpace(name)) { return name; }
        }
        return HumanizeIdentifier(identifier);
    }

    private static XElement[] GetCharacterConfigElements(Character character)
        => GetCharacterConfigElements(character.Prefab);

    private static XElement[] GetCharacterConfigElements(CharacterPrefab rootPrefab)
    {
        var result = new List<XElement>();
        var visited = new HashSet<CharacterPrefab>();
        CharacterPrefab? prefab = rootPrefab;
        while (prefab != null && visited.Add(prefab))
        {
            if (prefab.ConfigElement != null && !result.Contains(prefab.ConfigElement)) { result.Add(prefab.ConfigElement); }
            prefab = prefab.ParentPrefab;
        }
        return result.ToArray();
    }

    private static MovementDescriptor ReadMovementDescriptor(Character character)
    {
        var movement = new MovementDescriptor();
        AnimController controller = character.AnimController;
        if (controller.SwimFastParams != null)
        {
            movement.SwimFastSpeed = ValidMovementSpeed(controller.SwimFastParams.MovementSpeed);
            if (controller is HumanoidAnimController)
            {
                movement.SwimmingPattern = "limb-propelled";
            }
            else if (controller.SwimFastParams is FishSwimParams fishParams)
            {
                movement.SwimmingPattern = fishParams.UseSineMovement ? "undulating" : "direct";
            }
            else
            {
                movement.SwimmingPattern = "direct";
            }
        }
        if (controller.CanWalk && controller.RunParams != null)
        {
            movement.RunSpeed = ValidMovementSpeed(controller.RunParams.MovementSpeed);
        }
        return movement;
    }

    private static MovementDescriptor ReadMovementDescriptor(
        CharacterPrefab prefab,
        RagdollParams ragdollParams)
    {
        var movement = new MovementDescriptor();
        bool humanoid = prefab.ConfigElement.GetAttributeBool(
            "humanoid",
            prefab.Identifier == CharacterPrefab.HumanSpeciesName);
        if (humanoid)
        {
            HumanSwimFastParams? swim = LoadPrefabAnimationParams<HumanSwimFastParams>(
                prefab,
                AnimationType.SwimFast);
            if (swim != null)
            {
                movement.SwimFastSpeed = ValidMovementSpeed(swim.MovementSpeed);
                movement.SwimmingPattern = "limb-propelled";
            }
            if (ragdollParams.CanWalk)
            {
                HumanRunParams? run = LoadPrefabAnimationParams<HumanRunParams>(
                    prefab,
                    AnimationType.Run);
                if (run != null) { movement.RunSpeed = ValidMovementSpeed(run.MovementSpeed); }
            }
            return movement;
        }

        FishSwimFastParams? fishSwim = LoadPrefabAnimationParams<FishSwimFastParams>(
            prefab,
            AnimationType.SwimFast);
        if (fishSwim != null)
        {
            movement.SwimFastSpeed = ValidMovementSpeed(fishSwim.MovementSpeed);
            movement.SwimmingPattern = fishSwim.UseSineMovement ? "undulating" : "direct";
        }
        if (ragdollParams.CanWalk)
        {
            FishRunParams? run = LoadPrefabAnimationParams<FishRunParams>(
                prefab,
                AnimationType.Run);
            if (run != null) { movement.RunSpeed = ValidMovementSpeed(run.MovementSpeed); }
        }
        return movement;
    }

    private static float? ValidMovementSpeed(float value)
        => !float.IsNaN(value) && !float.IsInfinity(value) && value > 0.0f ? value : null;

    private static TargetReactionDescriptor[] ReadTargetReactions(IEnumerable<XElement> aiElements)
        => aiElements.SelectMany(ai => ai.Descendants().Where(element =>
                IsNamed(element, "target") || IsNamed(element, "targetpriority")))
            .Select(element => new TargetReactionDescriptor
            {
                Tag = AttributeValue(element, "tag"),
                State = AttributeValue(element, "state"),
                Priority = ParseNullableFloat(element, "priority"),
                ReactDistance = ParseNullableFloat(element, "reactdistance"),
                AttackDistance = ParseNullableFloat(element, "attackdistance"),
                AttackPattern = AttributeValue(element, "attackpattern"),
                IgnoreInside = ParseNullableBool(element, "ignoreinside"),
                IgnoreOutside = ParseNullableBool(element, "ignoreoutside"),
                IgnoreIncapacitated = ParseNullableBool(element, "ignoreincapacitated")
            })
            .Where(target => target.Tag.Length > 0 || target.State.Length > 0)
            .GroupBy(target => Normalize(target.Tag) + "|" + Normalize(target.State), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderByDescending(target => target.Priority ?? 0.0f)
            .ToArray();

    private static SpecialBehaviorDescriptor[] ReadSpecialBehaviors(IEnumerable<XElement> aiElements)
    {
        string[] supported = { "swarmbehavior", "latchonto", "petbehavior", "chooserandom" };
        return aiElements.SelectMany(ai => ai.Descendants())
            .Where(element => supported.Contains(element.Name.LocalName, StringComparer.OrdinalIgnoreCase))
            .Select(element => new SpecialBehaviorDescriptor
            {
                Type = HumanizeIdentifier(element.Name.LocalName),
                Parameters = element.Attributes().Take(12)
                    .Select(attribute => HumanizeIdentifier(attribute.Name.LocalName) + "=" + attribute.Value)
                    .ToArray()
            })
            .GroupBy(behavior => Normalize(behavior.Type) + "|" + string.Join("|", behavior.Parameters), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static AttackDescriptor[] ReadAttackDescriptors(XElement? ragdollElement)
    {
        if (ragdollElement == null) { return Array.Empty<AttackDescriptor>(); }
        var attacks = new List<AttackDescriptor>();
        foreach (XElement element in ragdollElement.Descendants().Where(candidate => IsNamed(candidate, "attack")))
        {
            XElement? limb = element.Ancestors().FirstOrDefault(candidate => IsNamed(candidate, "limb"));
            string[] projectileIdentifiers = element.Descendants()
                .Where(candidate => IsNamed(candidate, "spawnitem"))
                .SelectMany(candidate => SplitValues(FirstNonEmpty(
                    AttributeValue(candidate, "identifier"), AttributeValue(candidate, "identifiers"))))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            attacks.Add(new AttackDescriptor
            {
                Limb = FirstNonEmpty(AttributeValue(limb, "name"), AttributeValue(limb, "type"), AttributeValue(limb, "id")),
                Context = AttributeValue(element, "context"),
                TargetType = AttributeValue(element, "targettype"),
                Ranged = ParseNullableBool(element, "ranged"),
                Range = ParseNullableFloat(element, "range"),
                MinimumRange = ParseNullableFloat(element, "minrange"),
                DamageRange = ParseNullableFloat(element, "damagerange"),
                Cooldown = ParseNullableFloat(element, "cooldown"),
                StructureDamage = ParseNullableFloat(element, "structuredamage"),
                ItemDamage = ParseNullableFloat(element, "itemdamage"),
                LevelWallDamage = ParseNullableFloat(element, "levelwalldamage"),
                SubmarineImpactMultiplier = ParseNullableFloat(element, "submarineimpactmultiplier") ?? 1.0f,
                AfterAttack = AttributeValue(element, "afterattack"),
                ProjectileIdentifiers = projectileIdentifiers,
                Afflictions = ReadAttackAfflictions(element, projectileIdentifiers)
            });
        }
        return attacks.ToArray();
    }

    private static AfflictionDescriptor[] ReadAttackAfflictions(XElement attackElement, IEnumerable<string> projectileIdentifiers)
    {
        var sources = new List<(XElement Element, string Source)>();
        sources.AddRange(attackElement.Descendants().Where(element => IsNamed(element, "affliction"))
            .Select(element => (element, "creature attack")));

        foreach (string projectileIdentifier in projectileIdentifiers)
        {
            if (!ItemPrefab.Prefabs.TryGet(projectileIdentifier, out ItemPrefab? projectile) || projectile?.ConfigElement == null) { continue; }
            string source = GetItemDisplayName(projectileIdentifier) + " projectile";
            sources.AddRange(projectile.ConfigElement.Descendants().Where(element => IsNamed(element, "affliction"))
                .Select(element => ((XElement)element, source)));
        }

        return sources.Select(source => CreateAfflictionDescriptor(source.Element, source.Source))
            .Where(affliction => affliction.Identifier.Length > 0)
            .GroupBy(affliction => Normalize(affliction.Identifier) + "|" +
                (affliction.Strength?.ToString(CultureInfo.InvariantCulture) ?? string.Empty) + "|" +
                (affliction.Probability?.ToString(CultureInfo.InvariantCulture) ?? string.Empty), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static AfflictionDescriptor CreateAfflictionDescriptor(XElement element, string source)
    {
        string identifier = FirstNonEmpty(AttributeValue(element, "identifier"), AttributeValue(element, "afflictionidentifier"));
        AfflictionMetadata metadata = GetAfflictionMetadata(identifier);
        return new AfflictionDescriptor
        {
            Identifier = identifier,
            Name = metadata.Name,
            Type = metadata.Type,
            IsPoison = metadata.IsPoison,
            Strength = ParseNullableFloat(element, "strength") ?? ParseNullableFloat(element, "amount"),
            MinimumStrength = ParseNullableFloat(element, "minstrength"),
            MaximumStrength = ParseNullableFloat(element, "maxstrength"),
            Probability = ParseNullableFloat(element, "probability"),
            Source = source
        };
    }

    private static AfflictionMetadata GetAfflictionMetadata(string identifier)
    {
        if (AfflictionMetadataCache.TryGetValue(identifier, out AfflictionMetadata? cached)) { return cached; }
        string name = HumanizeIdentifier(identifier);
        string type = string.Empty;
        if (AfflictionPrefab.Prefabs.TryGet(identifier, out AfflictionPrefab? prefab) && prefab != null)
        {
            string localizedName = prefab.Name.ToString();
            if (!string.IsNullOrWhiteSpace(localizedName)) { name = localizedName; }
            type = prefab.AfflictionType.Value;
        }
        string normalizedType = Normalize(type);
        string normalizedIdentity = Normalize(identifier + " " + name);
        var metadata = new AfflictionMetadata
        {
            Name = name,
            Type = type,
            IsPoison = normalizedType == Normalize(AfflictionPrefab.PoisonType.Value) ||
                normalizedIdentity.Contains("poison", StringComparison.Ordinal) ||
                normalizedIdentity.Contains("venom", StringComparison.Ordinal) ||
                normalizedIdentity.Contains("toxin", StringComparison.Ordinal)
        };
        AfflictionMetadataCache[identifier] = metadata;
        return metadata;
    }

    private static DefenseDescriptor[] ReadDefenseDescriptors(XElement? ragdollElement)
    {
        if (ragdollElement == null) { return Array.Empty<DefenseDescriptor>(); }
        return ragdollElement.Descendants().Where(element => IsNamed(element, "damagemodifier"))
            .Select(element =>
            {
                XElement? limb = element.Ancestors().FirstOrDefault(candidate => IsNamed(candidate, "limb"));
                return new DefenseDescriptor
                {
                    Limb = FirstNonEmpty(AttributeValue(limb, "name"), AttributeValue(limb, "type"), AttributeValue(limb, "id")),
                    LimbId = ParseNullableInt(limb, "id") ?? -1,
                    DamageMultiplier = ParseNullableFloat(element, "damagemultiplier"),
                    ProbabilityMultiplier = ParseNullableFloat(element, "probabilitymultiplier"),
                    DeflectsProjectiles = ParseNullableBool(element, "deflectprojectiles"),
                    AfflictionTypes = SplitValues(AttributeValue(element, "afflictiontypes")),
                    AfflictionIdentifiers = SplitValues(AttributeValue(element, "afflictionidentifiers")),
                    ArmorSector = AttributeValue(element, "armorsector")
                };
            })
            .ToArray();
    }

    private static DurabilityDescriptor ReadDurabilityDescriptor(
        Character character,
        DefenseDescriptor[] defenses)
    {
        var regions = new List<(RagdollParams.LimbParams Limb, float Area)>();
        foreach (Limb limb in character.AnimController.Limbs ?? Array.Empty<Limb>())
        {
            if (limb == null ||
                limb.Params == null ||
                limb.IgnoreCollisions)
            {
                continue;
            }

            float area = GetLimbHitboxArea(limb);
            if (area <= 0.0f || float.IsNaN(area) || float.IsInfinity(area)) { continue; }
            regions.Add((limb.Params, area));
        }
        return BuildDurabilityDescriptor(defenses, regions);
    }

    private static bool IsGeneralDirectDamageModifier(DefenseDescriptor defense)
    {
        if (defense.AfflictionIdentifiers.Length > 0) { return false; }
        return defense.AfflictionTypes.Length == 0 ||
            defense.AfflictionTypes.Any(type => Normalize(type) == "damage");
    }

    private static float GetLimbHitboxArea(Limb limb)
    {
        try
        {
            if (limb.body?.FarseerBody?.FixtureList != null)
            {
                float fixtureArea = 0.0f;
                foreach (var fixture in limb.body.FarseerBody.FixtureList)
                {
                    float area = fixture.Shape.MassData.Area;
                    if (area > 0.0f && !float.IsNaN(area) && !float.IsInfinity(area))
                    {
                        fixtureArea += area;
                    }
                }
                if (fixtureArea > 0.0f) { return fixtureArea; }
            }
        }
        catch
        {
            // Fall back to the public PhysicsBody dimensions below.
        }

        PhysicsBody? body = limb.body;
        if (body == null) { return 0.0f; }
        float radius = Math.Abs(body.Radius);
        float width = Math.Abs(body.Width);
        float height = Math.Abs(body.Height);
        return body.BodyShape switch
        {
            PhysicsBody.Shape.Circle => MathF.PI * radius * radius,
            PhysicsBody.Shape.Rectangle => width * height,
            PhysicsBody.Shape.Capsule =>
                MathF.PI * radius * radius + Math.Max(0.0f, height - radius * 2.0f) * radius * 2.0f,
            PhysicsBody.Shape.HorizontalCapsule =>
                MathF.PI * radius * radius + Math.Max(0.0f, width - radius * 2.0f) * radius * 2.0f,
            _ => Math.Max(width, radius * 2.0f) * Math.Max(height, radius * 2.0f)
        };
    }

    private static LootDescriptor[] ReadDeclaredLoot(IEnumerable<XElement> characterElements)
    {
        var loot = new List<LootDescriptor>();
        foreach (XElement characterElement in characterElements)
        {
            foreach (XElement inventory in characterElement.Descendants().Where(element => IsNamed(element, "inventory")))
            {
                float? commonness = ParseNullableFloat(inventory, "commonness");
                foreach (XElement item in inventory.Descendants().Where(element => IsNamed(element, "item")))
                {
                    string identifier = AttributeValue(item, "identifier");
                    if (identifier.Length == 0) { continue; }
                    loot.Add(new LootDescriptor
                    {
                        Identifier = identifier,
                        Name = GetItemDisplayName(identifier),
                        Count = ParseNullableInt(item, "count") ?? ParseNullableInt(item, "amount") ?? 1,
                        Probability = ParseNullableFloat(item, "probability"),
                        CommonnessWeight = commonness,
                        Source = "creature inventory"
                    });
                }
            }

            foreach (XElement statusEffect in characterElement.Descendants().Where(element => IsNamed(element, "statuseffect")))
            {
                string effectType = Normalize(AttributeValue(statusEffect, "type"));
                string source = effectType.Contains("ondeconstructed", StringComparison.Ordinal) ? "on deconstruction" :
                    effectType.Contains("ondeath", StringComparison.Ordinal) ? "on death" : string.Empty;
                if (source.Length == 0) { continue; }
                foreach (XElement spawnItem in statusEffect.Descendants().Where(element => IsNamed(element, "spawnitem")))
                {
                    string identifiers = FirstNonEmpty(AttributeValue(spawnItem, "identifier"), AttributeValue(spawnItem, "identifiers"));
                    foreach (string identifier in SplitValues(identifiers))
                    {
                        loot.Add(new LootDescriptor
                        {
                            Identifier = identifier,
                            Name = GetItemDisplayName(identifier),
                            Count = ParseNullableInt(spawnItem, "count") ?? ParseNullableInt(spawnItem, "amount") ?? 1,
                            Probability = ParseNullableFloat(spawnItem, "probability"),
                            Source = source
                        });
                    }
                }
            }
        }
        return loot.GroupBy(item => Normalize(item.Identifier) + "|" + item.Source + "|" + item.Count + "|" +
                (item.Probability?.ToString(CultureInfo.InvariantCulture) ?? string.Empty) + "|" +
                (item.CommonnessWeight?.ToString(CultureInfo.InvariantCulture) ?? string.Empty), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
    }

    private static string GetItemDisplayName(string identifier)
    {
        if (ItemNameCache.TryGetValue(identifier, out string? cached)) { return cached; }
        string name = HumanizeIdentifier(identifier);
        if (ItemPrefab.Prefabs.TryGet(identifier, out ItemPrefab? prefab) && prefab != null)
        {
            string localizedName = prefab.Name.ToString();
            if (!string.IsNullOrWhiteSpace(localizedName)) { name = localizedName; }
        }
        ItemNameCache[identifier] = name;
        return name;
    }

    private static SpawnContextDescriptor CreateSpawnContext(EventPrefab eventPrefab, XElement element, string source)
    {
        XElement? eventSet = element.AncestorsAndSelf().FirstOrDefault(candidate => IsNamed(candidate, "eventset"));
        int? amount = ParseNullableInt(element, "amount");
        string locationText = source == "monster event"
            ? AttributeValue(element, "spawntype")
            : AttributeValue(element, "spawnlocation");
        var locations = SplitValues(locationText).Select(HumanizeIdentifier).ToList();
        if (ParseNullableBool(eventSet, "percave") == true) { locations.Add("cave"); }
        if (ParseNullableBool(eventSet, "perruin") == true) { locations.Add("ruin"); }
        if (ParseNullableBool(eventSet, "perwreck") == true) { locations.Add("wreck"); }
        return new SpawnContextDescriptor
        {
            Source = source,
            EventIdentifiers = new[] { eventPrefab.Identifier.Value }.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray(),
            Locations = locations.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Biome = FirstNonEmpty(AttributeValue(element, "biome"), AttributeValue(eventSet, "biome")),
            MinimumAmount = amount ?? ParseNullableInt(element, "minamount"),
            MaximumAmount = amount ?? ParseNullableInt(element, "maxamount"),
            Probability = ParseNullableFloat(element, "spawnprobability") ?? ParseNullableFloat(element, "probability"),
            SpawnPointTag = AttributeValue(element, "spawnpointtag"),
            MinimumLevelDifficulty = ParseNullableFloat(eventSet, "minleveldifficulty"),
            MaximumLevelDifficulty = ParseNullableFloat(eventSet, "maxleveldifficulty"),
            MinimumIntensity = ParseNullableFloat(eventSet, "minintensity"),
            MaximumIntensity = ParseNullableFloat(eventSet, "maxintensity")
        };
    }

    private static SpawnContextDescriptor MergeSpawnContexts(IEnumerable<SpawnContextDescriptor> contexts)
    {
        SpawnContextDescriptor[] values = contexts.ToArray();
        SpawnContextDescriptor first = values[0];
        return new SpawnContextDescriptor
        {
            Source = first.Source,
            EventIdentifiers = values.SelectMany(value => value.EventIdentifiers).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray(),
            Locations = values.SelectMany(value => value.Locations).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Biome = first.Biome,
            MinimumAmount = MinNullable(values.Select(value => value.MinimumAmount)),
            MaximumAmount = MaxNullable(values.Select(value => value.MaximumAmount)),
            Probability = MaxNullable(values.Select(value => value.Probability)),
            SpawnPointTag = first.SpawnPointTag,
            MinimumLevelDifficulty = MinNullable(values.Select(value => value.MinimumLevelDifficulty)),
            MaximumLevelDifficulty = MaxNullable(values.Select(value => value.MaximumLevelDifficulty)),
            MinimumIntensity = MinNullable(values.Select(value => value.MinimumIntensity)),
            MaximumIntensity = MaxNullable(values.Select(value => value.MaximumIntensity))
        };
    }

    private static string[] ReadObservedBiomes()
    {
        try
        {
            Biome? biome = Level.Loaded?.LevelData?.Biome;
            if (biome == null) { return Array.Empty<string>(); }
            string name = biome.DisplayName.ToString();
            if (string.IsNullOrWhiteSpace(name)) { name = HumanizeIdentifier(biome.Identifier.Value); }
            return string.IsNullOrWhiteSpace(name) ? Array.Empty<string>() : new[] { name };
        }
        catch { return Array.Empty<string>(); }
    }

    private static string BuildLootSummary(IEnumerable<LootDescriptor> loot)
    {
        string[] names = loot.Select(item => item.Name).Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToArray();
        if (names.Length <= 12) { return string.Join(", ", names); }
        return string.Join(", ", names.Take(12)) + ", +" + (names.Length - 12).ToString(CultureInfo.InvariantCulture) + " more";
    }

    private static string BuildBiologySummary(CreatureDescriptor descriptor, string size)
    {
        BiologyDescriptor biology = descriptor.Biology;
        var facts = new List<string>();
        facts.AddRange(BestiaryDurabilityClassifier.BuildFacts(
            biology.Vitality,
            size,
            descriptor.Durability.Regions,
            descriptor.Durability.HasDirectionalArmor,
            descriptor.Durability.HasProjectileDeflection,
            descriptor.Durability.HasVulnerableRegions));
        if (biology.DoesBleed == false) { facts.Add("does not bleed"); }
        if (biology.StunImmunity == true) { facts.Add("immune to stun"); }
        string poisonResponse = BestiaryDurabilityClassifier.DescribePoisonResponse(
            biology.PoisonImmunity,
            biology.PoisonVulnerability);
        if (poisonResponse.Length > 0) { facts.Add(poisonResponse); }
        string continuousRegeneration = BestiaryDurabilityClassifier.DescribeRegeneration(
            biology.Vitality,
            biology.ConstantHealthRegeneration,
            false);
        if (continuousRegeneration.Length > 0) { facts.Add(continuousRegeneration); }
        string feedingRegeneration = BestiaryDurabilityClassifier.DescribeRegeneration(
            biology.Vitality,
            biology.HealthRegenerationWhenEating,
            true);
        if (feedingRegeneration.Length > 0) { facts.Add(feedingRegeneration); }
        facts.AddRange(descriptor.Mechanics.GetFacts(BestiaryMechanicSection.Biology, 3));
        if (biology.CanEnterSubmarine == true) { facts.Add("can enter submarines"); }
        return LimitSummary(string.Join("; ", facts));
    }

    private static string BuildMovementSummary(CreatureDescriptor descriptor)
    {
        MovementDescriptor movement = descriptor.Movement;
        var facts = new List<string>();
        if (movement.SwimFastSpeed.HasValue)
        {
            facts.Add(DescribeMovementSpeed(movement.SwimFastSpeed.Value) + " swimmer");
        }
        if (movement.RunSpeed.HasValue)
        {
            facts.Add(DescribeMovementSpeed(movement.RunSpeed.Value) + " runner");
        }
        string pattern = Normalize(movement.SwimmingPattern);
        if (pattern.Length > 0 && pattern != "direct") { facts.Add(pattern + " swimming pattern"); }
        return LimitSummary(string.Join("; ", facts));
    }

    private static string DescribeMovementSpeed(float speed)
        => MathF.Round(speed, 2) switch
        {
            < 2.0f => "sluggish",
            < 4.0f => "slow",
            < 6.0f => "moderate",
            < 9.0f => "fast",
            < 15.0f => "very fast",
            _ => "lightning-fast"
        };

    private static string BuildBehaviorSummary(CreatureDescriptor descriptor)
    {
        var facts = new List<string>();
        BehaviorDescriptor behavior = descriptor.Behavior;
        if (behavior.AttackWhenProvoked == true) { facts.Add("attacks when provoked"); }
        if (behavior.AggressiveBoarding == true) { facts.Add("boards submarines aggressively"); }
        if (behavior.CanOpenDoors == true) { facts.Add("can open doors"); }
        if (behavior.AvoidGunfire == true) { facts.Add("avoids gunfire"); }
        if (behavior.StayInAbyss == true) { facts.Add("stays in the abyss"); }
        if (behavior.AvoidAbyss == true) { facts.Add("avoids the abyss"); }
        facts.AddRange(descriptor.Mechanics.GetFacts(BestiaryMechanicSection.Behavior, 5));

        foreach (IGrouping<string, TargetReactionDescriptor> stateGroup in descriptor.TargetReactions
            .Where(target => target.State.Length > 0 && target.Tag.Length > 0)
            .GroupBy(target => Normalize(target.State)).Take(6))
        {
            string verb = stateGroup.Key switch
            {
                "attack" or "aggressive" => "attacks",
                "passive aggressive" => "may attack",
                "protect" => "protects",
                "avoid" => "avoids",
                "eat" => "feeds on",
                "follow" => "follows",
                "flee to" => "flees toward",
                _ => stateGroup.First().State.ToLowerInvariant() + " toward"
            };
            IEnumerable<string> rawTargets = stateGroup.SelectMany(target => SplitValues(target.Tag));
            if (IsAttackingState(stateGroup.First().State))
            {
                rawTargets = rawTargets.Where(target => !IsGenericAttackTarget(target));
            }
            string targets = string.Join(", ", rawTargets.Select(HumanizeIdentifier)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            if (targets.Length > 0) { facts.Add(verb + " " + targets); }
        }
        facts.AddRange(BuildAttackPatternFacts(descriptor.TargetReactions));
        if (descriptor.SpecialBehaviors.Any(behavior => Normalize(behavior.Type) == "swarm behavior")) { facts.Add("uses swarm behavior"); }
        if (!descriptor.Mechanics.Mechanics.Any(mechanic => mechanic.Kind == BestiaryMechanicKind.Latch) &&
            descriptor.SpecialBehaviors.Any(behavior => Normalize(behavior.Type) == "latchonto" || Normalize(behavior.Type) == "latch onto"))
        {
            facts.Add("can latch onto targets");
        }
        return LimitSummary(string.Join("; ", facts.Distinct(StringComparer.OrdinalIgnoreCase)));
    }

    private static IEnumerable<string> BuildAttackPatternFacts(IEnumerable<TargetReactionDescriptor> reactions)
    {
        return reactions
            .Where(reaction => IsAttackingState(reaction.State))
            .Where(reaction =>
            {
                string pattern = Normalize(reaction.AttackPattern);
                return pattern.Length > 0 && pattern != "straight";
            })
            .GroupBy(reaction => Normalize(reaction.AttackPattern), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                string targets = DescribePatternTargets(group.SelectMany(reaction => SplitValues(reaction.Tag)));
                return group.Key switch
                {
                    "sweep" => "uses sweeping attack passes against " + targets,
                    "circle" => "circles " + targets + " before striking",
                    _ => "uses a " + group.Key + " attack pattern against " + targets
                };
            });
    }

    private static bool IsAttackingState(string state)
        => Normalize(state) is "attack" or "aggressive" or "passive aggressive" or "passiveaggressive";

    private static bool IsGenericAttackTarget(string target)
        => Normalize(target) is
            "human" or "decoy" or "provocative" or "weapon" or "tool" or
            "weaker" or "stronger" or "equal" or "nasonov";

    private static string DescribePatternTargets(IEnumerable<string> rawTargets)
    {
        bool exposedCharacters = false;
        bool submarines = false;
        bool otherTargets = false;
        foreach (string rawTarget in rawTargets)
        {
            switch (Normalize(rawTarget))
            {
                case "human":
                    exposedCharacters = true;
                    break;
                case "room":
                case "sonar":
                case "submarine":
                case "mainsub":
                case "wall":
                case "outerwall":
                    submarines = true;
                    break;
                default:
                    otherTargets = true;
                    break;
            }
        }

        var targets = new List<string>();
        if (exposedCharacters) { targets.Add("exposed characters"); }
        if (submarines) { targets.Add("submarines"); }
        if (otherTargets || targets.Count == 0) { targets.Add("other targets"); }
        return JoinNaturalList(targets);
    }

    private static string JoinNaturalList(IReadOnlyList<string> values)
        => values.Count switch
        {
            0 => string.Empty,
            1 => values[0],
            2 => values[0] + " and " + values[1],
            _ => string.Join(", ", values.Take(values.Count - 1)) + ", and " + values[^1]
        };

    private static string BuildThreatSummary(CreatureDescriptor descriptor)
    {
        var facts = new List<string>();
        if (descriptor.Behavior.CombatStrength.HasValue)
        {
            float strength = descriptor.Behavior.CombatStrength.Value;
            facts.Add(DescribeCombatStrength(strength) + " combat strength");
        }
        float? impactMultiplier = MaxNullable(descriptor.Attacks.Select(attack => attack.SubmarineImpactMultiplier));
        if (impactMultiplier.HasValue)
        {
            float effectiveImpact = Math.Max(0.0f, impactMultiplier.Value * (descriptor.Behavior.ImpactMultiplier ?? 1.0f));
            if (Math.Abs(effectiveImpact - 1.0f) > 0.001f)
            {
                facts.Add(DescribeImpactStrength(effectiveImpact) + " submarine impact");
            }
        }
        facts.AddRange(descriptor.Mechanics.GetFacts(BestiaryMechanicSection.Threats, 7));
        bool hasRangedAttack = descriptor.Attacks.Any(attack => attack.Ranged == true);
        if (hasRangedAttack) { facts.Add("uses ranged attacks"); }
        float? maximumRange = MaxNullable(descriptor.Attacks
            .Where(attack => attack.Ranged == true)
            .Select(attack => attack.Range));
        if (maximumRange is > 0.0f) { facts.Add("maximum declared attack range " + FormatNumber(maximumRange.Value)); }
        string structuralThreat = DescribeStructuralThreat(descriptor.StructuralThreat.PeakStructuralHit);
        if (!string.IsNullOrEmpty(structuralThreat)) { facts.Add(structuralThreat); }
        if (descriptor.Attacks.Any(attack => attack.ItemDamage is > 0.0f)) { facts.Add("can damage equipment"); }
        if (descriptor.Attacks.Any(attack => attack.LevelWallDamage is > 0.0f)) { facts.Add("can damage terrain"); }

        AfflictionDescriptor[] afflictions = descriptor.Attacks.SelectMany(attack => attack.Afflictions)
            .GroupBy(affliction => Normalize(affliction.Identifier), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(affliction => affliction.Strength ?? affliction.MaximumStrength ?? 0.0f).First())
            .OrderByDescending(affliction => affliction.IsPoison)
            .ThenByDescending(affliction => affliction.Strength ?? affliction.MaximumStrength ?? 0.0f)
            .Take(8)
            .ToArray();
        string[] poisons = afflictions.Where(affliction => affliction.IsPoison).Select(affliction => affliction.Name).ToArray();
        string[] other = afflictions.Where(affliction => !affliction.IsPoison).Select(affliction => affliction.Name).ToArray();
        if (poisons.Length > 0) { facts.Add("applies poison: " + string.Join(", ", poisons)); }
        if (other.Length > 0) { facts.Add("inflicts " + string.Join(", ", other)); }
        return LimitSummary(string.Join("; ", facts));
    }

    private static string DescribeStructuralThreat(float peakStructuralHit)
        => peakStructuralHit switch
        {
            <= 0f => string.Empty,
            < 10f => "barely scratches submarine hulls",
            < 25f => "causes light structural damage",
            < 75f => "delivers damaging blows to the hull",
            < 150f => "lands heavy hull-breaking strikes",
            < 300f => "delivers crushing structural blows",
            < 600f => "can tear open hull sections with devastating hits",
            < 1500f => "can shatter hull sections with catastrophic force",
            _ => "delivers pulverizing blows capable of obliterating hull sections"
        };

    public static int GetCombatStrengthTierMultiplier(double strength)
        => strength switch
        {
            <= 0.0 => 1,
            < 50.0 => 2,
            < 150.0 => 3,
            < 500.0 => 4,
            < 1000.0 => 5,
            < 2500.0 => 6,
            < 7500.0 => 7,
            _ => 8
        };

    private static string DescribeCombatStrength(float strength)
        => GetCombatStrengthTierMultiplier(strength) switch
        {
            1 => "negligible",
            2 => "minimal",
            3 => "low",
            4 => "moderate",
            5 => "high",
            6 => "formidable",
            7 => "overwhelming",
            _ => "extreme"
        };

    private static string DescribeImpactStrength(float multiplier)
        => multiplier switch
        {
            <= 0.0f => "no",
            < 1.0f => "reduced",
            < 2.0f => "standard",
            < 3.0f => "strong",
            < 4.0f => "heavy",
            < 5.0f => "severe",
            _ => "devastating"
        };

    private static string BuildSpawnSummary(CreatureDescriptor descriptor)
    {
        string[] locations = descriptor.DeclaredSpawnContexts.SelectMany(context => context.Locations)
            .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        string[] biomes = descriptor.DeclaredSpawnContexts.Select(context => context.Biome)
            .Concat(descriptor.ObservedBiomes).Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(HumanizeIdentifier).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        return BuildNaturalHabitatSummary(locations, biomes);
    }

    private static string BuildNaturalHabitatSummary(IEnumerable<string> rawLocations, IEnumerable<string> rawBiomes)
    {
        string[] locations = rawLocations.Select(FormatSpawnArea)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
        string[] biomes = rawBiomes.Select(HumanizeIdentifier)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();

        if (locations.Length > 0 && biomes.Length > 0)
        {
            return LimitSummary($"appears in {string.Join(", ", locations)} in {string.Join(", ", biomes)} {(biomes.Length == 1 ? "biome" : "biomes")}.");
        }
        if (locations.Length > 0) { return LimitSummary($"appears in {string.Join(", ", locations)}."); }
        if (biomes.Length > 0)
        {
            return LimitSummary($"appears in {string.Join(", ", biomes)} {(biomes.Length == 1 ? "biome" : "biomes")}.");
        }
        return string.Empty;
    }

    private static string FormatSpawnArea(string value)
    {
        switch (Normalize(value))
        {
            case "abyss": return "Abyss";
            case "abysscave": return "Abyss Cave";
            case "any": return "any area";
            case "beaconstation": return "Beacon Station";
            case "cave": return "Cave";
            case "mainpath": return "Main Path";
            case "mainsub": return "the Main Submarine";
            case "nearmainsub": return "the area near the Main Submarine";
            case "none": return string.Empty;
            case "outpost": return "Outpost";
            case "ruin": return "Ruin";
            case "sidepath": return "Side Path";
            case "wreck": return "Wreck";
        }
        string humanized = HumanizeIdentifier(value);
        return humanized.Length == 0 ? string.Empty : char.ToUpperInvariant(humanized[0]) + humanized[1..];
    }

    private static string GetCreatureDisplayName(Character character)
    {
        string prefabName = character.Prefab?.Name ?? string.Empty;
        return string.IsNullOrWhiteSpace(prefabName)
            ? HumanizeIdentifier(character.SpeciesName.Value)
            : prefabName;
    }

    private static string ComputeFingerprint(XElement? characterElement, XElement? ragdollElement)
    {
        string source = (characterElement?.ToString(SaveOptions.DisableFormatting) ?? string.Empty) + "\n" +
                        (ragdollElement?.ToString(SaveOptions.DisableFormatting) ?? string.Empty);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string BuildKey(string? species)
        => Normalize(species).Replace(' ', '_');

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var builder = new StringBuilder(value.Length);
        bool separator = false;
        foreach (char c in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                if (separator && builder.Length > 0) { builder.Append(' '); }
                builder.Append(c);
                separator = false;
            }
            else
            {
                separator = true;
            }
        }
        return builder.ToString().Trim();
    }

    private static string HumanizeIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var builder = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c is '_' or '-') { builder.Append(' '); continue; }
            if (i > 0 && char.IsUpper(c) && char.IsLower(value[i - 1])) { builder.Append(' '); }
            builder.Append(c);
        }
        return builder.ToString().Trim();
    }

    private static bool IsNamed(XElement? element, string name)
        => element != null && string.Equals(element.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<XElement> ElementsNamed(XElement element, string name)
        => element.Elements().Where(child => IsNamed(child, name));

    private static string AttributeValue(XElement? element, string name)
        => element?.Attributes().FirstOrDefault(attribute =>
            string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value?.Trim() ?? string.Empty;

    private static string FirstAttribute(IEnumerable<XElement> elements, string name)
    {
        foreach (XElement element in elements)
        {
            string value = AttributeValue(element, name);
            if (value.Length > 0) { return value; }
        }
        return string.Empty;
    }

    private static float? FirstFloat(IEnumerable<XElement> elements, string name)
    {
        foreach (XElement element in elements)
        {
            float? value = ParseNullableFloat(element, name);
            if (value.HasValue) { return value; }
        }
        return null;
    }

    private static bool? FirstBool(IEnumerable<XElement> elements, string name)
    {
        foreach (XElement element in elements)
        {
            bool? value = ParseNullableBool(element, name);
            if (value.HasValue) { return value; }
        }
        return null;
    }

    private static string[] SplitValues(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part => part.Length > 0).ToArray();

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static float? ParseNullableFloat(XElement? element, string name)
    {
        string text = AttributeValue(element, name);
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : null;
    }

    private static int? ParseNullableInt(XElement? element, string name)
    {
        string text = AttributeValue(element, name);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;
    }

    private static bool? ParseNullableBool(XElement? element, string name)
    {
        string text = AttributeValue(element, name);
        if (bool.TryParse(text, out bool value)) { return value; }
        if (text == "1") { return true; }
        if (text == "0") { return false; }
        return null;
    }

    private static float? MinNullable(IEnumerable<float?> values)
    {
        float[] present = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Min();
    }

    private static float? MaxNullable(IEnumerable<float?> values)
    {
        float[] present = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Max();
    }

    private static int? MinNullable(IEnumerable<int?> values)
    {
        int[] present = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Min();
    }

    private static int? MaxNullable(IEnumerable<int?> values)
    {
        int[] present = values.Where(value => value.HasValue).Select(value => value!.Value).ToArray();
        return present.Length == 0 ? null : present.Max();
    }

    private static string FormatNumber(float value)
        => value.ToString(Math.Abs(value % 1.0f) < 0.001f ? "0" : "0.##", CultureInfo.InvariantCulture);

    private static string LimitSummary(string value)
    {
        string text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length <= DescriptorSummaryLimit) { return text; }
        int boundary = text.LastIndexOf("; ", DescriptorSummaryLimit, StringComparison.Ordinal);
        if (boundary < DescriptorSummaryLimit / 2)
        {
            boundary = text.LastIndexOf(' ', DescriptorSummaryLimit);
        }
        return text[..Math.Max(1, boundary)].TrimEnd(' ', ';', ',');
    }

    private static string ClassifySize(float width, float height)
    {
        float extent = Math.Max(width, height);
        if (extent < 120.0f) { return "tiny"; }
        if (extent < 350.0f) { return "small"; }
        if (extent < 800.0f) { return "medium"; }
        if (extent < 1800.0f) { return "large"; }
        if (extent < 4000.0f) { return "giant"; }
        return "colossal";
    }

    private static Color Multiply(Color a, Color b)
        => new((byte)(a.R * b.R / 255), (byte)(a.G * b.G / 255), (byte)(a.B * b.B / 255), (byte)(a.A * b.A / 255));

    private static Vector2 ParseVector2(XElement element, string name, Vector2 fallback)
    {
        string? text = element.Attribute(name)?.Value ?? element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
        if (string.IsNullOrWhiteSpace(text)) { return fallback; }
        string[] values = text.Split(',');
        return values.Length >= 2 && float.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
               float.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y)
            ? new Vector2(x, y)
            : fallback;
    }

    private static float ParseFloat(XElement element, string name, float fallback)
    {
        string? text = element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
    }

    private static int ParseInt(XElement element, string name, int fallback)
    {
        string? text = element.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
    }

    private static string MakeStoredPath(string fullPath)
        => Path.GetRelativePath(modRoot, fullPath).Replace('\\', '/');

    private static string ResolveStoredPath(string? storedPath)
        => string.IsNullOrWhiteSpace(storedPath) ? string.Empty : Path.GetFullPath(Path.Combine(modRoot, storedPath.Replace('/', Path.DirectorySeparatorChar)));

    private static string ResolveTargetingPortraitPath(GeneratedEntry entry)
        => Path.Combine(portraitDirectory,
            BuildTargetingPortraitFileName(entry.Name, entry.SpeciesIdentifier));

    private static void TryDeleteStoredFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) { return; }
        try
        {
            string fullPath = Path.IsPathRooted(path) ? Path.GetFullPath(path) : ResolveStoredPath(path);
            string galleryRoot = Path.GetFullPath(portraitDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(galleryRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath)) { return; }
            File.Delete(fullPath);
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] could not delete portrait: " + ex.Message);
        }
    }

    private static string BuildPortraitFileName(string? displayName, string? speciesIdentifier)
    {
        string species = SanitizeFileNameComponent(speciesIdentifier, "unknown-species", 36);
        string name = SanitizeFileNameComponent(displayName, HumanizeIdentifier(speciesIdentifier ?? string.Empty), 52);
        string speciesSuffix = Normalize(name) == Normalize(species) ? string.Empty : $" [{species}]";
        string identity = SanitizeFileNameComponent($"{name}{speciesSuffix}", "Unknown creature", 84);
        return $"{identity}.jpg";
    }

    private static string BuildTargetingPortraitFileName(string? displayName, string? speciesIdentifier)
        => Path.GetFileNameWithoutExtension(BuildPortraitFileName(displayName, speciesIdentifier)) +
           " - targeting.jpg";

    private static string SanitizeFileNameComponent(string? value, string? fallback, int maxLength)
    {
        string cleaned = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(cleaned)) { cleaned = string.IsNullOrWhiteSpace(fallback) ? "Unknown" : fallback.Trim(); }
        foreach (char invalid in Path.GetInvalidFileNameChars()) { cleaned = cleaned.Replace(invalid, '_'); }
        while (cleaned.IndexOf("  ", StringComparison.Ordinal) >= 0) { cleaned = cleaned.Replace("  ", " "); }
        cleaned = cleaned.Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(cleaned)) { cleaned = "Unknown"; }
        if (cleaned.Length > maxLength) { cleaned = cleaned[..maxLength].TrimEnd(' ', '.'); }
        return cleaned;
    }

    private static string Trim(string? value, int max)
    {
        string text = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= max ? text : text[..max];
    }

    private static bool IsPersistentFailure(string message)
    {
        return message.StartsWith("[AI_NPC Bestiary/FAIL] curated alias scan failed:", StringComparison.Ordinal) ||
               message.StartsWith("[AI_NPC Bestiary/FAIL] could not register creature localization files:", StringComparison.Ordinal) ||
               message.StartsWith("[AI_NPC Bestiary/FAIL] generated catalog load failed:", StringComparison.Ordinal);
    }

    private static void LogPersistentFailure(string key, string message)
    {
        PendingLogs.EnqueuePersistent(key, message);
    }

    private sealed class BestiaryLogQueue
    {
        private readonly ConcurrentQueue<string> entries = new();

        public void Enqueue(string message)
        {
            if (IsPersistentFailure(message))
            {
                EnqueuePersistent(message, message);
            }
            else if (debugLoggingEnabled)
            {
                entries.Enqueue(message);
            }
        }

        public void EnqueuePersistent(string key, string message)
        {
            if (ReportedPersistentFailures.TryAdd(key, 0)) { entries.Enqueue(message); }
        }

        public bool TryDequeue(out string? message) => entries.TryDequeue(out message);
    }

    private static void FlushLogs()
    {
        while (PendingLogs.TryDequeue(out string? message)) { LuaCsLogger.LogMessage(message); }
    }

    private sealed class CreatureDescriptor
    {
        public int Version { get; set; }
        public BiologyDescriptor Biology { get; set; } = new();
        public MovementDescriptor Movement { get; set; } = new();
        public BehaviorDescriptor Behavior { get; set; } = new();
        public TargetReactionDescriptor[] TargetReactions { get; set; } = Array.Empty<TargetReactionDescriptor>();
        public SpecialBehaviorDescriptor[] SpecialBehaviors { get; set; } = Array.Empty<SpecialBehaviorDescriptor>();
        public AttackDescriptor[] Attacks { get; set; } = Array.Empty<AttackDescriptor>();
        public CreatureStructuralThreatProfile StructuralThreat;
        public BestiaryMechanicProfile Mechanics { get; set; } = BestiaryMechanicProfile.Empty;
        public DefenseDescriptor[] Defenses { get; set; } = Array.Empty<DefenseDescriptor>();
        public DurabilityDescriptor Durability { get; set; } = new();
        public LootDescriptor[] DeclaredLoot { get; set; } = Array.Empty<LootDescriptor>();
        public SpawnContextDescriptor[] DeclaredSpawnContexts { get; set; } = Array.Empty<SpawnContextDescriptor>();
        public string[] ObservedBiomes { get; set; } = Array.Empty<string>();
        public string[] ExtractionWarnings { get; set; } = Array.Empty<string>();
        public string BiologySummary { get; set; } = string.Empty;
        public string MovementSummary { get; set; } = string.Empty;
        public string BehaviorSummary { get; set; } = string.Empty;
        public string ThreatSummary { get; set; } = string.Empty;
        public string SpawnSummary { get; set; } = string.Empty;
        public string LootSummary { get; set; } = string.Empty;
    }

    private sealed class BiologyDescriptor
    {
        public string Group { get; set; } = string.Empty;
        public float? Vitality { get; set; }
        public bool? DoesBleed { get; set; }
        public string CrushDepth { get; set; } = string.Empty;
        public float? ConstantHealthRegeneration { get; set; }
        public float? HealthRegenerationWhenEating { get; set; }
        public bool? StunImmunity { get; set; }
        public bool? PoisonImmunity { get; set; }
        public float? PoisonVulnerability { get; set; }
        public string[] Immunities { get; set; } = Array.Empty<string>();
        public bool? CanEnterSubmarine { get; set; }
        public bool? Draggable { get; set; }
    }

    private sealed class MovementDescriptor
    {
        public float? SwimFastSpeed { get; set; }
        public float? RunSpeed { get; set; }
        public string SwimmingPattern { get; set; } = string.Empty;
    }

    private sealed class BehaviorDescriptor
    {
        public float? CombatStrength { get; set; }
        public float? Sight { get; set; }
        public float? Hearing { get; set; }
        public float? MaxPerceptionDistance { get; set; }
        public float? FleeHealthThreshold { get; set; }
        public bool? AttackWhenProvoked { get; set; }
        public bool? AggressiveBoarding { get; set; }
        public bool? AvoidGunfire { get; set; }
        public bool? AvoidAbyss { get; set; }
        public bool? StayInAbyss { get; set; }
        public bool? CanOpenDoors { get; set; }
        public bool? TargetOuterWalls { get; set; }
        public bool? UsePathFindingToGetInside { get; set; }
        public bool? PatrolDry { get; set; }
        public bool? PatrolFlooded { get; set; }
        public float? DamageMultiplier { get; set; }
        public float? RangeMultiplier { get; set; }
        public float? ImpactMultiplier { get; set; }
    }

    private sealed class TargetReactionDescriptor
    {
        public string Tag { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public float? Priority { get; set; }
        public float? ReactDistance { get; set; }
        public float? AttackDistance { get; set; }
        public string AttackPattern { get; set; } = string.Empty;
        public bool? IgnoreInside { get; set; }
        public bool? IgnoreOutside { get; set; }
        public bool? IgnoreIncapacitated { get; set; }
    }

    private sealed class SpecialBehaviorDescriptor
    {
        public string Type { get; set; } = string.Empty;
        public string[] Parameters { get; set; } = Array.Empty<string>();
    }

    private sealed class AttackDescriptor
    {
        public string Limb { get; set; } = string.Empty;
        public string Context { get; set; } = string.Empty;
        public string TargetType { get; set; } = string.Empty;
        public bool? Ranged { get; set; }
        public float? Range { get; set; }
        public float? MinimumRange { get; set; }
        public float? DamageRange { get; set; }
        public float? Cooldown { get; set; }
        public float? StructureDamage { get; set; }
        public float? ItemDamage { get; set; }
        public float? LevelWallDamage { get; set; }
        public float? SubmarineImpactMultiplier { get; set; }
        public string AfterAttack { get; set; } = string.Empty;
        public string[] ProjectileIdentifiers { get; set; } = Array.Empty<string>();
        public AfflictionDescriptor[] Afflictions { get; set; } = Array.Empty<AfflictionDescriptor>();
    }

    private sealed class AfflictionDescriptor
    {
        public string Identifier { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public bool IsPoison { get; set; }
        public float? Strength { get; set; }
        public float? MinimumStrength { get; set; }
        public float? MaximumStrength { get; set; }
        public float? Probability { get; set; }
        public string Source { get; set; } = string.Empty;
    }

    private sealed class AfflictionMetadata
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public bool IsPoison { get; set; }
    }

    private sealed class DefenseDescriptor
    {
        public string Limb { get; set; } = string.Empty;
        public int LimbId { get; set; } = -1;
        public float? DamageMultiplier { get; set; }
        public float? ProbabilityMultiplier { get; set; }
        public bool? DeflectsProjectiles { get; set; }
        public string[] AfflictionTypes { get; set; } = Array.Empty<string>();
        public string[] AfflictionIdentifiers { get; set; } = Array.Empty<string>();
        public string ArmorSector { get; set; } = string.Empty;
    }

    private sealed class DurabilityDescriptor
    {
        public BestiaryDurabilityClassifier.HitRegion[] Regions { get; set; } =
            Array.Empty<BestiaryDurabilityClassifier.HitRegion>();
        public bool HasDirectionalArmor { get; set; }
        public bool HasProjectileDeflection { get; set; }
        public bool HasVulnerableRegions { get; set; }
    }

    private sealed class LootDescriptor
    {
        public string Identifier { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
        public float? Probability { get; set; }
        public float? CommonnessWeight { get; set; }
        public string Source { get; set; } = string.Empty;
    }

    private sealed class SpawnContextDescriptor
    {
        public string Source { get; set; } = string.Empty;
        public string[] EventIdentifiers { get; set; } = Array.Empty<string>();
        public string[] Locations { get; set; } = Array.Empty<string>();
        public string Biome { get; set; } = string.Empty;
        public int? MinimumAmount { get; set; }
        public int? MaximumAmount { get; set; }
        public float? Probability { get; set; }
        public string SpawnPointTag { get; set; } = string.Empty;
        public float? MinimumLevelDifficulty { get; set; }
        public float? MaximumLevelDifficulty { get; set; }
        public float? MinimumIntensity { get; set; }
        public float? MaximumIntensity { get; set; }
    }

    private sealed class CreatureSnapshot
    {
        public string Key = string.Empty;
        public string SpeciesIdentifier = string.Empty;
        public string BaseSpeciesIdentifier = string.Empty;
        public string Name = string.Empty;
        public string[] LocalizedAliases = Array.Empty<string>();
        public string SourcePackageName = string.Empty;
        public string Fingerprint = string.Empty;
        public CreatureDescriptor Descriptor = new();
        public bool SummaryOnly;
        public bool PortraitOnly;
        public bool IncludeTargetingPortrait;
        public BestiaryTargetingAnalysis TargetingPlan = BestiaryTargetingAnalysis.Empty;
        public readonly List<SpriteSnapshot> Parts = new();
    }

    private sealed class PortraitGenerationJob
    {
        public CreatureSnapshot Snapshot = null!;
        public bool QueueRetry;
        public bool QueueDescription;
        public bool Manual;
        public string PoseLabel = string.Empty;
    }

    private sealed class ManualPortraitProgress
    {
        public string Name = string.Empty;
        public string PoseLabel = string.Empty;
        public string Error = string.Empty;
        public ManualPortraitStage Stage;
    }

    private sealed class ManualDescriptionProgress
    {
        public string Name = string.Empty;
        public string Error = string.Empty;
        public ManualDescriptionStage Stage;
    }

    private enum ManualPortraitStage
    {
        Queued,
        Generating,
        Completed,
        Failed
    }

    private enum ManualDescriptionStage
    {
        Queued,
        Generating,
        Completed,
        Failed
    }

    private enum TargetingRegionKind
    {
        NonTargetable,
        Armored,
        Exposed,
        Vulnerable
    }

    // Automatic discovery keeps the midpoint pose; the alternate mode is reserved for explicit regeneration.
    private enum PortraitPoseMode
    {
        MidpointRest,
        AnimationTarget
    }

    internal readonly struct RestPose
    {
        public readonly Vector2 Position;
        public readonly float Rotation;

        public RestPose(Vector2 position, float rotation)
        {
            Position = position;
            Rotation = rotation;
        }
    }

    internal readonly struct RestJoint
    {
        public readonly int LimbAIndex;
        public readonly int LimbBIndex;
        public readonly Vector2 AnchorA;
        public readonly Vector2 AnchorB;
        public readonly float Angle;
        public readonly bool LocksRotation;

        public RestJoint(int limbAIndex, int limbBIndex, Vector2 anchorA, Vector2 anchorB, float angle,
            bool locksRotation = false)
        {
            LimbAIndex = limbAIndex;
            LimbBIndex = limbBIndex;
            AnchorA = anchorA;
            AnchorB = anchorB;
            Angle = angle;
            LocksRotation = locksRotation;
        }
    }

    private sealed class SpriteSnapshot
    {
        public string TexturePath = string.Empty;
        public int RectX;
        public int RectY;
        public int RectWidth;
        public int RectHeight;
        public float OriginX;
        public float OriginY;
        public float PositionX;
        public float PositionY;
        public float Rotation;
        public float ScaleX;
        public float ScaleY;
        public byte TintR;
        public byte TintG;
        public byte TintB;
        public byte TintA;
        public float Depth;
        public TargetingRegionKind TargetingRegion;
    }

    private sealed class DecorationCandidate
    {
        public int GroupId;
        public RagdollParams.DecorativeSpriteParams Sprite = null!;
        public Vector2 Position;
        public float Rotation;
        public float Scale;
        public bool FlipHorizontal;
        public bool FlipVertical;
    }

    private sealed class GeneratedEntry
    {
        public string Name { get; set; } = string.Empty;
        public string[] Aliases { get; set; } = Array.Empty<string>();
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string? BaseSpeciesIdentifier { get; set; }
        public string? Description { get; set; }
        public string Size { get; set; } = string.Empty;
        public CreatureSummary Summary { get; set; } = new();
        public string SourcePackageName { get; set; } = string.Empty;
        public string PrefabFingerprint { get; set; } = string.Empty;
        public string PortraitPath { get; set; } = string.Empty;
        public int SummaryVersion { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DescriptionVersion { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int TargetingVersion { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ManualDescriptionRequested { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool SuppressAutomaticVision { get; set; }
        [JsonIgnore]
        public BestiaryTargetingAnalysis TargetingPlan { get; set; } = BestiaryTargetingAnalysis.Empty;
        public string? PortraitError { get; set; }
        [JsonIgnore]
        public string Status { get; set; } = string.Empty;
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int VisionAttempts { get; set; }
        public string? VisionError { get; set; }
    }

    private sealed class CreatureSummary
    {
        public string? Biology { get; set; }
        public string? Movement { get; set; }
        public string? Behavior { get; set; }
        public string? Threats { get; set; }
        public string? Habitat { get; set; }
        public string? Loot { get; set; }
        public string? Targeting { get; set; }
        public bool? IsPet { get; set; }
    }

    private sealed class VisionJob
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string SourcePackageName { get; set; } = string.Empty;
        public string Size { get; set; } = string.Empty;
        public CreatureSummary Summary { get; set; } = new();
        public BestiaryTargetingAnalysis TargetingPlan { get; set; } = BestiaryTargetingAnalysis.Empty;
        public string TargetingDraft { get; set; } = string.Empty;
    }

    private sealed class CompositionResult
    {
        public string OutputPath = string.Empty;
        public string TargetingOutputPath = string.Empty;
        public float NativeWidth;
        public float NativeHeight;
        public float FitScale;
        public int RenderedParts;
    }

    private static class PortraitComposer
    {
        private static readonly object TextureCacheSync = new();
        private static readonly Dictionary<string, CachedTexture> DecodedTextureCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static long decodedTextureCacheBytes;
        private static long textureCacheUseCounter;

        public static void ClearTextureCache()
        {
            lock (TextureCacheSync)
            {
                DecodedTextureCache.Clear();
                decodedTextureCacheBytes = 0;
                textureCacheUseCounter = 0;
            }
        }

        public static CompositionResult Compose(CreatureSnapshot snapshot, string outputDirectory)
            => ComposeCancelable(snapshot, outputDirectory, CancellationToken.None);

        public static CompositionResult ComposeCancelable(
            CreatureSnapshot snapshot,
            string outputDirectory,
            CancellationToken cancellationToken)
        {
            var workBudget = new PortraitWorkBudget(cancellationToken);
            var textureCache = new Dictionary<string, ImageData>(StringComparer.OrdinalIgnoreCase);
            var parts = new List<RenderPart>();
            foreach (SpriteSnapshot sprite in snapshot.Parts)
            {
                workBudget.YieldIfNeeded();
                try
                {
                    if (!textureCache.TryGetValue(sprite.TexturePath, out ImageData? image))
                    {
                        image = ReadCachedTexture(sprite.TexturePath, workBudget);
                        textureCache[sprite.TexturePath] = image;
                    }
                    RenderPart? part = BuildRenderPart(sprite, image, workBudget);
                    if (part != null) { parts.Add(part); }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] skipped sprite " + Path.GetFileName(sprite.TexturePath) + ": " + ex.Message);
                }
            }
            if (parts.Count == 0) { throw new InvalidOperationException("no visible ragdoll sprites could be decoded"); }

            Bounds bounds = Bounds.Empty;
            foreach (RenderPart part in parts) { IncludePartBounds(ref bounds, part); }
            if (!bounds.IsValid || bounds.Width <= 0.01f || bounds.Height <= 0.01f)
            {
                throw new InvalidOperationException("assembled ragdoll bounds are invalid");
            }

            float fitScale = Math.Min((CanvasSize - CanvasPadding * 2.0f) / bounds.Width,
                                      (CanvasSize - CanvasPadding * 2.0f) / bounds.Height);
            float offsetX = (CanvasSize - bounds.Width * fitScale) * 0.5f - bounds.MinX * fitScale;
            float offsetY = (CanvasSize - bounds.Height * fitScale) * 0.5f - bounds.MinY * fitScale;
            VerifyWholeCreatureFits(parts, fitScale, offsetX, offsetY);

            byte[] canvas = new byte[CanvasSize * CanvasSize * 3];
            Fill(canvas, 92, 98, 102);
            foreach (RenderPart part in parts.OrderBy(p => p.Sprite.Depth))
            {
                DrawPart(canvas, part, fitScale, offsetX, offsetY, false, workBudget);
            }

            string fileName = BuildPortraitFileName(snapshot.Name, snapshot.SpeciesIdentifier);
            string outputPath = Path.Combine(outputDirectory, fileName);
            string targetingOutputPath = string.Empty;
            byte[]? targetingCanvas = null;
            if (snapshot.IncludeTargetingPortrait)
            {
                targetingCanvas = new byte[CanvasSize * CanvasSize * 3];
                Fill(targetingCanvas, 30, 33, 36);
                foreach (RenderPart part in parts.OrderBy(p => p.Sprite.Depth))
                {
                    DrawPart(targetingCanvas, part, fitScale, offsetX, offsetY, true, workBudget);
                }
                targetingOutputPath = Path.Combine(outputDirectory,
                    BuildTargetingPortraitFileName(snapshot.Name, snapshot.SpeciesIdentifier));
            }

            string outputTempPath = BuildTemporaryPortraitPath(outputPath);
            string targetingTempPath = targetingOutputPath.Length > 0
                ? BuildTemporaryPortraitPath(targetingOutputPath)
                : string.Empty;
            try
            {
                workBudget.YieldIfNeeded();
                PortableImageCodec.WriteJpeg(
                    outputTempPath,
                    canvas,
                    CanvasSize,
                    CanvasSize,
                    JpegQuality);
                if (targetingCanvas != null)
                {
                    workBudget.YieldIfNeeded();
                    PortableImageCodec.WriteJpeg(
                        targetingTempPath,
                        targetingCanvas,
                        CanvasSize,
                        CanvasSize,
                        JpegQuality);
                }
                workBudget.ThrowIfCancellationRequested();
                ReplaceFileWithRetry(
                    outputTempPath,
                    outputPath,
                    "Portrait replacement",
                    maxAttempts: 5,
                    initialDelayMilliseconds: 20,
                    workBudget.ThrowIfCancellationRequested);
                if (targetingTempPath.Length > 0)
                {
                    ReplaceFileWithRetry(
                        targetingTempPath,
                        targetingOutputPath,
                        "Targeting portrait replacement",
                        maxAttempts: 5,
                        initialDelayMilliseconds: 20,
                        workBudget.ThrowIfCancellationRequested);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new IOException(
                    "Could not finalize portrait output \"" + outputPath + "\": " +
                    ex.GetBaseException().Message,
                    ex);
            }
            finally
            {
                TryDeleteTemporaryFile(outputTempPath);
                TryDeleteTemporaryFile(targetingTempPath);
            }

            return new CompositionResult
            {
                OutputPath = outputPath,
                TargetingOutputPath = targetingOutputPath,
                NativeWidth = bounds.Width,
                NativeHeight = bounds.Height,
                FitScale = fitScale,
                RenderedParts = parts.Count
            };
        }

        private static ImageData ReadCachedTexture(string path, PortraitWorkBudget workBudget)
        {
            string fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            long length = info.Exists ? info.Length : -1;
            long writeTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
            lock (TextureCacheSync)
            {
                if (DecodedTextureCache.TryGetValue(fullPath, out CachedTexture? cached) &&
                    cached.FileLength == length &&
                    cached.LastWriteUtcTicks == writeTicks)
                {
                    cached.LastUse = ++textureCacheUseCounter;
                    return cached.Image;
                }
                if (cached != null)
                {
                    decodedTextureCacheBytes -= cached.Bytes;
                    DecodedTextureCache.Remove(fullPath);
                }
            }

            workBudget.ThrowIfCancellationRequested();
            ImageData image = PortableImageCodec.ReadRgba(fullPath);
            workBudget.YieldIfNeeded();
            long bytes = image.Rgba.LongLength;
            if (bytes > DecodedTextureCacheLimitBytes) { return image; }

            lock (TextureCacheSync)
            {
                var cached = new CachedTexture
                {
                    Image = image,
                    FileLength = length,
                    LastWriteUtcTicks = writeTicks,
                    Bytes = bytes,
                    LastUse = ++textureCacheUseCounter
                };
                DecodedTextureCache[fullPath] = cached;
                decodedTextureCacheBytes += bytes;
                while (decodedTextureCacheBytes > DecodedTextureCacheLimitBytes &&
                       DecodedTextureCache.Count > 1)
                {
                    KeyValuePair<string, CachedTexture> oldest = DecodedTextureCache
                        .OrderBy(pair => pair.Value.LastUse)
                        .First();
                    DecodedTextureCache.Remove(oldest.Key);
                    decodedTextureCacheBytes -= oldest.Value.Bytes;
                }
            }
            return image;
        }

        private static string BuildTemporaryPortraitPath(string outputPath)
            => outputPath + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";

        public static byte[] CreateAnalysisSheet(string portraitPath, string targetingPortraitPath)
        {
            var workBudget = new PortraitWorkBudget(CancellationToken.None);
            ImageData portrait = PortableImageCodec.ReadRgba(portraitPath);
            ImageData targeting = PortableImageCodec.ReadRgba(targetingPortraitPath);
            int width = portrait.Width + targeting.Width;
            int height = Math.Max(portrait.Height, targeting.Height);
            byte[] canvas = new byte[width * height * 3];
            Fill(canvas, 30, 33, 36);
            CopyImageToRgb(portrait, canvas, width, 0, (height - portrait.Height) / 2, workBudget);
            CopyImageToRgb(targeting, canvas, width, portrait.Width, (height - targeting.Height) / 2, workBudget);
            return PortableImageCodec.EncodeJpeg(canvas, width, height, JpegQuality);
        }

        private static void CopyImageToRgb(
            ImageData source,
            byte[] target,
            int targetWidth,
            int offsetX,
            int offsetY,
            PortraitWorkBudget workBudget)
        {
            for (int y = 0; y < source.Height; y++)
            {
                for (int x = 0; x < source.Width; x++)
                {
                    int sourceIndex = (y * source.Width + x) * 4;
                    int targetIndex = ((y + offsetY) * targetWidth + x + offsetX) * 3;
                    int alpha = source.Rgba[sourceIndex + 3];
                    Blend(
                        target,
                        targetIndex,
                        source.Rgba[sourceIndex],
                        source.Rgba[sourceIndex + 1],
                        source.Rgba[sourceIndex + 2],
                        alpha);
                }
                workBudget.YieldIfNeeded();
            }
        }

        private static RenderPart? BuildRenderPart(
            SpriteSnapshot sprite,
            ImageData image,
            PortraitWorkBudget workBudget)
        {
            int rectX = Math.Clamp(sprite.RectX, 0, image.Width);
            int rectY = Math.Clamp(sprite.RectY, 0, image.Height);
            int rectWidth = sprite.RectWidth <= 0 ? image.Width : sprite.RectWidth;
            int rectHeight = sprite.RectHeight <= 0 ? image.Height : sprite.RectHeight;
            int rectRight = Math.Clamp(rectX + rectWidth, rectX, image.Width);
            int rectBottom = Math.Clamp(rectY + rectHeight, rectY, image.Height);
            rectWidth = rectRight - rectX;
            rectHeight = rectBottom - rectY;
            if (rectWidth <= 0 || rectHeight <= 0 || Math.Abs(sprite.ScaleX) < 0.0001f || Math.Abs(sprite.ScaleY) < 0.0001f) { return null; }

            int minX = rectRight;
            int minY = rectBottom;
            int maxX = rectX - 1;
            int maxY = rectY - 1;
            for (int y = rectY; y < rectBottom; y++)
            {
                int row = y * image.Width * 4;
                for (int x = rectX; x < rectRight; x++)
                {
                    if (image.Rgba[row + x * 4 + 3] <= AlphaThreshold) { continue; }
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                }
                workBudget.YieldIfNeeded();
            }
            if (maxX < minX || maxY < minY) { return null; }

            return new RenderPart
            {
                Sprite = sprite,
                Image = image,
                RectX = rectX,
                RectY = rectY,
                RectWidth = rectWidth,
                RectHeight = rectHeight,
                VisibleMinX = minX,
                VisibleMinY = minY,
                VisibleMaxX = maxX + 1,
                VisibleMaxY = maxY + 1
            };
        }

        private static void IncludePartBounds(ref Bounds bounds, RenderPart part)
        {
            foreach (Vector2 corner in GetPartCorners(part)) { bounds.Include(corner.X, corner.Y); }
        }

        private static IEnumerable<Vector2> GetPartCorners(RenderPart part)
        {
            SpriteSnapshot s = part.Sprite;
            float left = part.VisibleMinX - part.RectX - s.OriginX;
            float top = part.VisibleMinY - part.RectY - s.OriginY;
            float right = part.VisibleMaxX - part.RectX - s.OriginX;
            float bottom = part.VisibleMaxY - part.RectY - s.OriginY;
            yield return Transform(left, top, s);
            yield return Transform(right, top, s);
            yield return Transform(right, bottom, s);
            yield return Transform(left, bottom, s);
        }

        private static Vector2 Transform(float x, float y, SpriteSnapshot sprite)
        {
            x *= sprite.ScaleX;
            y *= sprite.ScaleY;
            float c = MathF.Cos(sprite.Rotation);
            float s = MathF.Sin(sprite.Rotation);
            return new Vector2(sprite.PositionX + c * x - s * y, sprite.PositionY + s * x + c * y);
        }

        private static void VerifyWholeCreatureFits(IEnumerable<RenderPart> parts, float scale, float offsetX, float offsetY)
        {
            foreach (RenderPart part in parts)
            {
                foreach (Vector2 corner in GetPartCorners(part))
                {
                    float x = corner.X * scale + offsetX;
                    float y = corner.Y * scale + offsetY;
                    if (x < 0.0f || x > CanvasSize || y < 0.0f || y > CanvasSize)
                    {
                        throw new InvalidOperationException("whole-creature fit verification failed; a transformed sprite corner would be clipped");
                    }
                }
            }
        }

        private static void DrawPart(
            byte[] canvas,
            RenderPart part,
            float fitScale,
            float offsetX,
            float offsetY,
            bool targetingMap,
            PortraitWorkBudget workBudget)
        {
            Bounds destination = Bounds.Empty;
            foreach (Vector2 corner in GetPartCorners(part))
            {
                destination.Include(corner.X * fitScale + offsetX, corner.Y * fitScale + offsetY);
            }
            int minX = Math.Clamp((int)MathF.Floor(destination.MinX), 0, CanvasSize - 1);
            int minY = Math.Clamp((int)MathF.Floor(destination.MinY), 0, CanvasSize - 1);
            int maxX = Math.Clamp((int)MathF.Ceiling(destination.MaxX), 0, CanvasSize - 1);
            int maxY = Math.Clamp((int)MathF.Ceiling(destination.MaxY), 0, CanvasSize - 1);

            SpriteSnapshot s = part.Sprite;
            float c = MathF.Cos(-s.Rotation);
            float sin = MathF.Sin(-s.Rotation);
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    float worldX = (x + 0.5f - offsetX) / fitScale - s.PositionX;
                    float worldY = (y + 0.5f - offsetY) / fitScale - s.PositionY;
                    float localX = (c * worldX - sin * worldY) / s.ScaleX + s.OriginX;
                    float localY = (sin * worldX + c * worldY) / s.ScaleY + s.OriginY;
                    int sourceX = part.RectX + (int)MathF.Floor(localX);
                    int sourceY = part.RectY + (int)MathF.Floor(localY);
                    if (sourceX < part.VisibleMinX || sourceX >= part.VisibleMaxX || sourceY < part.VisibleMinY || sourceY >= part.VisibleMaxY) { continue; }

                    int sourceIndex = (sourceY * part.Image.Width + sourceX) * 4;
                    byte sourceAlpha = part.Image.Rgba[sourceIndex + 3];
                    int alpha = sourceAlpha * s.TintA / 255;
                    if (alpha <= AlphaThreshold) { continue; }
                    int red = part.Image.Rgba[sourceIndex] * s.TintR / 255;
                    int green = part.Image.Rgba[sourceIndex + 1] * s.TintG / 255;
                    int blue = part.Image.Rgba[sourceIndex + 2] * s.TintB / 255;
                    if (targetingMap)
                    {
                        switch (s.TargetingRegion)
                        {
                            case TargetingRegionKind.NonTargetable:
                                int dim = (red * 54 + green * 183 + blue * 19) / 256;
                                red = green = blue = dim;
                                alpha = alpha * 51 / 255;
                                break;
                            case TargetingRegionKind.Armored:
                                int armor = (red * 54 + green * 183 + blue * 19) / 256;
                                red = green = blue = armor;
                                break;
                            case TargetingRegionKind.Exposed:
                                red = 255;
                                green = 212;
                                blue = 0;
                                break;
                            case TargetingRegionKind.Vulnerable:
                                red = 255;
                                green = 0;
                                blue = 255;
                                break;
                        }
                    }
                    if (alpha <= AlphaThreshold) { continue; }
                    int targetIndex = (y * CanvasSize + x) * 3;
                    Blend(canvas, targetIndex, red, green, blue, alpha);
                }
                workBudget.YieldIfNeeded();
            }
        }

        private sealed class PortraitWorkBudget
        {
            private readonly CancellationToken cancellationToken;
            private long nextYieldAt;

            public PortraitWorkBudget(CancellationToken cancellationToken)
            {
                this.cancellationToken = cancellationToken;
                nextYieldAt = Environment.TickCount64 + PortraitWorkSliceMilliseconds;
            }

            public void ThrowIfCancellationRequested()
                => cancellationToken.ThrowIfCancellationRequested();

            public void YieldIfNeeded()
            {
                cancellationToken.ThrowIfCancellationRequested();
                long now = Environment.TickCount64;
                if (now < nextYieldAt) { return; }
                Thread.Sleep(PortraitYieldMilliseconds);
                nextYieldAt = Environment.TickCount64 + PortraitWorkSliceMilliseconds;
            }
        }

        private sealed class CachedTexture
        {
            public ImageData Image = null!;
            public long FileLength;
            public long LastWriteUtcTicks;
            public long Bytes;
            public long LastUse;
        }

        private static void Blend(byte[] target, int index, int r, int g, int b, int alpha)
        {
            int inverse = 255 - alpha;
            target[index] = (byte)((r * alpha + target[index] * inverse) / 255);
            target[index + 1] = (byte)((g * alpha + target[index + 1] * inverse) / 255);
            target[index + 2] = (byte)((b * alpha + target[index + 2] * inverse) / 255);
        }

        private static void Fill(byte[] target, byte r, byte g, byte b)
        {
            for (int i = 0; i < target.Length; i += 3)
            {
                target[i] = r;
                target[i + 1] = g;
                target[i + 2] = b;
            }
        }

        private sealed class RenderPart
        {
            public SpriteSnapshot Sprite = null!;
            public ImageData Image = null!;
            public int RectX;
            public int RectY;
            public int RectWidth;
            public int RectHeight;
            public int VisibleMinX;
            public int VisibleMinY;
            public int VisibleMaxX;
            public int VisibleMaxY;
        }

        private struct Bounds
        {
            public float MinX;
            public float MinY;
            public float MaxX;
            public float MaxY;
            public bool IsValid;
            public float Width => MaxX - MinX;
            public float Height => MaxY - MinY;
            public static Bounds Empty => new() { MinX = float.MaxValue, MinY = float.MaxValue, MaxX = float.MinValue, MaxY = float.MinValue };
            public void Include(float x, float y)
            {
                if (!float.IsFinite(x) || !float.IsFinite(y)) { return; }
                MinX = Math.Min(MinX, x);
                MinY = Math.Min(MinY, y);
                MaxX = Math.Max(MaxX, x);
                MaxY = Math.Max(MaxY, y);
                IsValid = true;
            }
        }
    }

    private sealed class ImageData
    {
        public int Width;
        public int Height;
        public byte[] Rgba = Array.Empty<byte>();
    }

    private static class PortableImageCodec
    {
        private static readonly object CodecSync = new();
        private static Assembly? readerAssembly;
        private static Assembly? writerAssembly;

        public static ImageData ReadRgba(string path)
        {
            EnsureLoaded();
            Type resultType = readerAssembly!.GetType("StbImageSharp.ImageResult", true)!;
            Type componentType = readerAssembly.GetType("StbImageSharp.ColorComponents", true)!;
            MethodInfo method = resultType.GetMethod("FromStream", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(Stream), componentType }, null)!;
            object rgba = Enum.Parse(componentType, "RedGreenBlueAlpha");
            using FileStream stream = File.OpenRead(path);
            object result = method.Invoke(null, new[] { stream, rgba })!;
            return new ImageData
            {
                Width = (int)resultType.GetProperty("Width")!.GetValue(result)!,
                Height = (int)resultType.GetProperty("Height")!.GetValue(result)!,
                Rgba = (byte[])resultType.GetProperty("Data")!.GetValue(result)!
            };
        }

        public static void WriteJpeg(string path, byte[] rgb, int width, int height, int quality)
        {
            EnsureLoaded();
            using FileStream stream = File.Create(path);
            WriteJpeg(rgb, width, height, quality, stream);
        }

        public static byte[] EncodeJpeg(byte[] rgb, int width, int height, int quality)
        {
            EnsureLoaded();
            using MemoryStream stream = new();
            WriteJpeg(rgb, width, height, quality, stream);
            return stream.ToArray();
        }

        private static void WriteJpeg(byte[] rgb, int width, int height, int quality, Stream stream)
        {
            Type writerType = writerAssembly!.GetType("StbImageWriteSharp.ImageWriter", true)!;
            Type componentType = writerAssembly.GetType("StbImageWriteSharp.ColorComponents", true)!;
            MethodInfo method = writerType.GetMethod("WriteJpg", BindingFlags.Public | BindingFlags.Instance,
                null, new[] { typeof(byte[]), typeof(int), typeof(int), componentType, typeof(Stream), typeof(int) }, null)!;
            object writer = Activator.CreateInstance(writerType)!;
            object rgbComponents = Enum.Parse(componentType, "RedGreenBlue");
            method.Invoke(writer, new object[] { rgb, width, height, rgbComponents, stream, quality });
        }

        private static void EnsureLoaded()
        {
            if (readerAssembly != null && writerAssembly != null) { return; }
            lock (CodecSync)
            {
                string libraryDirectory = Path.Combine(modRoot, "CSharp", "Libraries");
                readerAssembly ??= Assembly.LoadFrom(Path.Combine(libraryDirectory, "StbImageSharp.dll"));
                writerAssembly ??= Assembly.LoadFrom(Path.Combine(libraryDirectory, "StbImageWriteSharp.dll"));
            }
        }
    }
}
