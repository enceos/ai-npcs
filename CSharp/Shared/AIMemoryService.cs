using Barotrauma;
using AI_NPCs.Shared.Bestiary;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace AI_NPCs.Shared.Memory;

public static partial class AIMemoryService
{
    private const int SchemaVersion = 1;
    private const string StoreGenerationId = "memory-v2-clean-v1";
    private const string StoreGenerationFileName = "store_generation.json";
    private const int MaxActivityObservations = 8;
    private const int MaxMemoriesPerOwner = 500;
    private const int MaxConversationTurns = 4;
    private const int MaxConversationCharacters = 1800;
    private const int MaxRecentCombatEventsPerPerspective = 12;
    private const int MaxSignificantCombatEventsPerPerspective = 5;
    private const int DetailedCombatRetentionSteps = 2;

    private static readonly object Sync = new();
    private static readonly object PersistenceSync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };
    private static readonly JsonSerializerOptions LuaTransportJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private static readonly List<MemoryRecord> Memories = new();
    private static readonly List<EmbeddingJob> EmbeddingJobs = new();
    private static readonly Dictionary<string, OwnerInfo> Owners = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ConversationBuffer> ConversationBuffers = new(StringComparer.Ordinal);
    private static readonly List<CombatKillEvent> CombatEvents = new();
    private static readonly Dictionary<string, CombatProfile> CombatProfiles = new(StringComparer.Ordinal);

    private static Task persistenceTail = Task.CompletedTask;
    private static string storeDirectory = string.Empty;
    private static string memoryFile = string.Empty;
    private static string jobsFile = string.Empty;
    private static string eventsFile = string.Empty;
    private static string combatFile = string.Empty;
    private static string storeGenerationFile = string.Empty;
    private static string embeddingModel = string.Empty;
    private static int requestedDimensions;
    private static long nextSequence = 1;
    private static bool configured;
    private static bool debug;
    private static bool evidenceParseFailureLogged;
    private static bool episodeActive;
    private static string episodeRoundId = string.Empty;
    private static bool episodeMemoryDirty;
    private static bool episodeJobsDirty;
    private static bool episodeCombatDirty;
    private static bool episodeCrewDirty;
    private static bool episodeConversationSessionsDirty;
    private static bool memoryStoreWritable = true;
    private static bool jobsStoreWritable = true;
    private static bool combatStoreWritable = true;
    private static bool crewStoreWritable = true;
    private static bool conversationSessionsStoreWritable = true;
    private static bool storeGenerationAccepted;
    private static readonly List<string> EpisodeEventLines = new();
    private static long conversationDuplicateMerges;
    private static long conversationRetrievalQueries;
    private static long conversationRetrievalCandidates;
    private static long conversationRetrievalSelections;

    public static bool Configure(string campaignSaveDirectory, string model, int dimensions, bool debugEnabled)
    {
        if (string.IsNullOrWhiteSpace(campaignSaveDirectory)) { return false; }

        bool storeSwitchStarted = false;
        try
        {
            string nextDirectory = Path.Combine(Path.GetFullPath(campaignSaveDirectory), "MemoryV2");
            lock (Sync)
            {
                string nextModel = CleanText(model, 256);
                int nextDimensions = Math.Max(0, dimensions);
                bool storeChanged = !configured || !string.Equals(storeDirectory, nextDirectory, StringComparison.OrdinalIgnoreCase);
                bool modelChanged = !string.Equals(embeddingModel, nextModel, StringComparison.Ordinal);
                bool dimensionsChanged = requestedDimensions != nextDimensions;
                if (storeChanged && episodeActive)
                {
                    Fail("configuration stopped because the active episode must end before switching memory stores");
                    return false;
                }
                // Store replacement is destructive when the old generation has no
                // marker, so never race it against a queued snapshot write.
                if (storeChanged && !FlushPersistence(5000))
                {
                    Fail("configuration stopped because pending persistence did not finish before the store switch");
                    return false;
                }
                debug = debugEnabled;
                embeddingModel = nextModel;
                requestedDimensions = nextDimensions;

                if (storeChanged)
                {
                    storeSwitchStarted = true;
                    evidenceParseFailureLogged = false;
                    configured = false;
                    storeGenerationAccepted = false;
                    storeDirectory = nextDirectory;
                    memoryFile = Path.Combine(storeDirectory, "memories.json");
                    jobsFile = Path.Combine(storeDirectory, "embedding_jobs.json");
                    eventsFile = Path.Combine(storeDirectory, "events.jsonl");
                    combatFile = Path.Combine(storeDirectory, "combat_profiles.json");
                    crewProfilesFile = Path.Combine(storeDirectory, "crew_profiles.json");
                    conversationSessionsFile = Path.Combine(storeDirectory, "conversation_sessions.json");
                    storeGenerationFile = Path.Combine(storeDirectory, StoreGenerationFileName);
                    Directory.CreateDirectory(storeDirectory);
                    if (!EnsureCurrentStoreGenerationLocked())
                    {
                        ClearLoadedStateLocked();
                        memoryStoreWritable = false;
                        jobsStoreWritable = false;
                        combatStoreWritable = false;
                        crewStoreWritable = false;
                        conversationSessionsStoreWritable = false;
                        return false;
                    }
                    storeGenerationAccepted = true;
                    LoadLocked();
                    configured = true;
                    storeSwitchStarted = false;
                }

                if (modelChanged)
                {
                    foreach (EmbeddingJob job in EmbeddingJobs.Where(j => j.Status == "pending")) { job.Model = embeddingModel; }
                    QueueJobsSnapshotLocked();
                }

                if (storeChanged || modelChanged || dimensionsChanged)
                {
                    Log($"configured path={storeDirectory} memories={Memories.Count} jobs={EmbeddingJobs.Count} model={embeddingModel} requestedDimensions={requestedDimensions}");
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            if (storeSwitchStarted)
            {
                lock (Sync) { InvalidateConfigurationLocked(); }
            }
            Fail("configuration failed: " + ex.Message);
            return false;
        }
    }

    public static bool BeginEpisode(string roundId)
    {
        roundId = CleanText(roundId, 200);
        bool replaceActiveEpisode;
        lock (Sync)
        {
            if (!configured) { return false; }
            if (episodeActive && string.Equals(episodeRoundId, roundId, StringComparison.Ordinal))
            {
                return true;
            }
            replaceActiveEpisode = episodeActive;
        }

        if (replaceActiveEpisode)
        {
            RollbackEpisode();
        }
        FlushPersistence(5000);

        lock (Sync)
        {
            if (!configured) { return false; }
            episodeActive = true;
            episodeRoundId = roundId;
            episodeMemoryDirty = false;
            episodeJobsDirty = false;
            episodeCombatDirty = false;
            episodeCrewDirty = false;
            episodeConversationSessionsDirty = false;
            EpisodeEventLines.Clear();
        }
        Log("episode begun");
        return true;
    }

    public static bool CommitEpisode()
    {
        lock (Sync)
        {
            if (!configured || !episodeActive) { return false; }
        }

        FlushAllConversationBuffers();

        lock (Sync)
        {
            if (!configured || !episodeActive) { return false; }

            bool conversationSessionsChanged =
                CloseAllActiveConversationSessionsLocked("interrupted", "round_end") > 0;
            conversationSessionsChanged |= PruneConversationSessionsLocked();

            bool writeMemories = episodeMemoryDirty;
            bool writeJobs = episodeJobsDirty;
            bool writeCombat = episodeCombatDirty;
            bool writeCrew = episodeCrewDirty;
            bool writeConversationSessions = episodeConversationSessionsDirty || conversationSessionsChanged;
            List<string> eventLines = EpisodeEventLines.ToList();

            episodeActive = false;
            if (writeMemories) { QueueStoreSnapshotLocked(); }
            if (writeJobs) { QueueJobsSnapshotLocked(); }
            if (writeCombat) { QueueCombatSnapshotLocked(); }
            if (writeCrew) { QueueCrewSnapshotLocked(); }
            if (writeConversationSessions) { QueueConversationSessionsSnapshotLocked(); }
            QueueEventLinesAppendLocked(eventLines);
            ClearEpisodeStateLocked();
        }

        FlushPersistence(5000);
        Log("episode committed");
        return true;
    }

    public static bool RollbackEpisode()
    {
        FlushPersistence(5000);

        lock (Sync)
        {
            if (!configured || !episodeActive) { return false; }
            episodeActive = false;
            ConversationBuffers.Clear();
            ClearEpisodeStateLocked();
            LoadLocked();
        }

        FlushPersistence(5000);
        Log("episode rolled back");
        return true;
    }

    public static int RecoverInterruptedEmbeddingJobs()
    {
        lock (Sync)
        {
            int recovered = 0;
            foreach (EmbeddingJob job in EmbeddingJobs.Where(j => j.Status == "processing"))
            {
                job.Status = "pending";
                job.Model = embeddingModel;
                recovered++;
            }
            if (recovered > 0)
            {
                QueueJobsSnapshotLocked();
                Log("recovered interrupted embedding jobs=" + recovered);
            }
            return recovered;
        }
    }

    public static bool RegisterOwner(string ownerId, string ownerName, string legacyCharacterDirectory)
    {
        ownerId = CleanId(ownerId);
        if (!configured || string.IsNullOrWhiteSpace(ownerId)) { return false; }

        lock (Sync)
        {
            Owners[ownerId] = new OwnerInfo
            {
                Id = ownerId,
                Name = CleanText(ownerName, 160),
                LegacyDirectory = legacyCharacterDirectory ?? string.Empty
            };
            if (UpdateCrewProfileNameLocked(ownerId, Owners[ownerId].Name))
            {
                QueueCrewSnapshotLocked();
            }
            return true;
        }
    }

    public static int RecordConversationTurn(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        string playerText,
        string replyText,
        int campaignStep,
        string roundId)
        => RecordConversationTurn(
            ownerId, ownerName, speakerId, speakerName, playerText, replyText,
            campaignStep, roundId, string.Empty);

    public static int RecordConversationTurn(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        string playerText,
        string replyText,
        int campaignStep,
        string roundId,
        string evidenceJson)
        => RecordConversationTurn(
            ownerId, ownerName, speakerId, speakerName, playerText, replyText,
            campaignStep, roundId, evidenceJson, string.Empty);

    public static int RecordConversationTurn(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        string playerText,
        string replyText,
        int campaignStep,
        string roundId,
        string evidenceJson,
        string replySourceEventIdsJson)
        => RecordConversationTurn(
            ownerId, ownerName, speakerId, speakerName, playerText, replyText,
            campaignStep, roundId, evidenceJson, replySourceEventIdsJson, string.Empty);

    public static int RecordConversationTurn(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        string playerText,
        string replyText,
        int campaignStep,
        string roundId,
        string evidenceJson,
        string replySourceEventIdsJson,
        string occurrenceToken)
    {
        ownerId = CleanId(ownerId);
        speakerId = CleanId(speakerId);
        occurrenceToken = CleanText(occurrenceToken, 120);
        if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(playerText) || string.IsNullOrWhiteSpace(replyText))
        {
            return 0;
        }

        lock (Sync)
        {
            if (!Owners.ContainsKey(ownerId))
            {
                Owners[ownerId] = new OwnerInfo { Id = ownerId, Name = CleanText(ownerName, 160) };
            }

            string key = ConversationKey(ownerId, speakerId);
            if (!ConversationBuffers.TryGetValue(key, out ConversationBuffer? buffer))
            {
                buffer = new ConversationBuffer
                {
                    OwnerId = ownerId,
                    OwnerName = CleanText(ownerName, 160),
                    SpeakerId = speakerId,
                    SpeakerName = CleanText(speakerName, 160)
                };
                ConversationBuffers[key] = buffer;
            }

            buffer.CampaignStep = Math.Max(0, campaignStep);
            buffer.RoundId = CleanText(roundId, 200);
            buffer.Evidence = ParseEvidence(
                evidenceJson,
                "recorded_dialogue",
                "direct_address",
                "none",
                new[] { speakerId },
                Array.Empty<string>());
            buffer.Revision++;
            buffer.Turns.Add(new ConversationTurn
            {
                PlayerText = CleanText(playerText, 600),
                ReplyText = CleanText(replyText, 600),
                ReplySourceEventIds = NormalizeEvidenceIds(ParseStringList(replySourceEventIdsJson)),
                OccurrenceToken = occurrenceToken
            });

            int characters = buffer.Turns.Sum(t => t.PlayerText.Length + t.ReplyText.Length);
            if (buffer.Turns.Count >= MaxConversationTurns || characters >= MaxConversationCharacters)
            {
                FlushConversationBufferLocked(key, buffer);
                return 0;
            }
            return buffer.Revision;
        }
    }

    public static bool FlushConversation(string ownerId, string speakerId, int expectedRevision)
    {
        string key = ConversationKey(CleanId(ownerId), CleanId(speakerId));
        lock (Sync)
        {
            if (!ConversationBuffers.TryGetValue(key, out ConversationBuffer? buffer)) { return false; }
            if (expectedRevision > 0 && buffer.Revision != expectedRevision) { return false; }
            FlushConversationBufferLocked(key, buffer);
            return true;
        }
    }

    public static int FlushAllConversationBuffers()
    {
        lock (Sync)
        {
            int count = ConversationBuffers.Count;
            foreach (var entry in ConversationBuffers.ToArray())
            {
                FlushConversationBufferLocked(entry.Key, entry.Value);
            }
            return count;
        }
    }

    public static string RecordMemory(
        string ownerId,
        string ownerName,
        string summary,
        string kind,
        string eventType,
        string provenance,
        double confidence,
        double importance,
        bool pinned,
        int campaignStep,
        string roundId,
        string tagsJson,
        string entityIdsJson)
        => RecordMemory(
            ownerId, ownerName, summary, kind, eventType, provenance, confidence,
            importance, pinned, campaignStep, roundId, tagsJson, entityIdsJson, string.Empty);

    public static string RecordMemory(
        string ownerId,
        string ownerName,
        string summary,
        string kind,
        string eventType,
        string provenance,
        double confidence,
        double importance,
        bool pinned,
        int campaignStep,
        string roundId,
        string tagsJson,
        string entityIdsJson,
        string evidenceJson)
    {
        ownerId = CleanId(ownerId);
        if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(summary)) { return string.Empty; }

        lock (Sync)
        {
            if (!Owners.ContainsKey(ownerId))
            {
                Owners[ownerId] = new OwnerInfo { Id = ownerId, Name = CleanText(ownerName, 160) };
            }
            return RecordMemoryLocked(
                new[] { Owners[ownerId] }, summary, kind, eventType, provenance, confidence,
                importance, pinned, campaignStep, roundId, ParseStringList(tagsJson), ParseStringList(entityIdsJson),
                ParseEvidence(evidenceJson, DefaultEpistemicStatus(eventType, provenance), DefaultPerception(eventType), "none"));
        }
    }

    public static string RecordSharedMemory(
        string ownersJson,
        string summary,
        string kind,
        string eventType,
        string provenance,
        double confidence,
        double importance,
        bool pinned,
        int campaignStep,
        string roundId,
        string tagsJson,
        string entityIdsJson)
        => RecordSharedMemory(
            ownersJson, summary, kind, eventType, provenance, confidence, importance,
            pinned, campaignStep, roundId, tagsJson, entityIdsJson, string.Empty);

    public static string RecordSharedMemory(
        string ownersJson,
        string summary,
        string kind,
        string eventType,
        string provenance,
        double confidence,
        double importance,
        bool pinned,
        int campaignStep,
        string roundId,
        string tagsJson,
        string entityIdsJson,
        string evidenceJson)
    {
        if (!configured || string.IsNullOrWhiteSpace(summary)) { return string.Empty; }
        List<OwnerInfo> parsedOwners = ParseOwners(ownersJson);
        if (parsedOwners.Count == 0) { return string.Empty; }

        lock (Sync)
        {
            foreach (OwnerInfo owner in parsedOwners)
            {
                Owners[owner.Id] = owner;
            }
            return RecordMemoryLocked(
                parsedOwners, summary, kind, eventType, provenance, confidence,
                importance, pinned, campaignStep, roundId, ParseStringList(tagsJson), ParseStringList(entityIdsJson),
                ParseEvidence(evidenceJson, DefaultEpistemicStatus(eventType, provenance), DefaultPerception(eventType), "none"));
        }
    }

    public static string RecordCombatKill(
        string deathKey,
        string killerOwnerId,
        string killerName,
        string witnessOwnersJson,
        string victimName,
        string victimSpecies,
        string weaponName,
        string weaponIdentifier,
        bool turretKill,
        double victimMaxVitality,
        double victimCombatStrength,
        int campaignStep,
        string roundId)
    {
        deathKey = CleanText(deathKey, 300);
        killerOwnerId = CleanId(killerOwnerId);
        killerName = CleanText(killerName, 160);
        victimName = CleanText(victimName, 160);
        victimSpecies = CleanId(victimSpecies, CleanId(victimName, "unknown_creature"));
        weaponName = CleanText(weaponName, 160);
        weaponIdentifier = CleanId(weaponIdentifier, CleanId(weaponName, "unarmed"));
        campaignStep = Math.Max(0, campaignStep);
        roundId = CleanText(roundId, 200);
        if (!configured || string.IsNullOrWhiteSpace(deathKey) || string.IsNullOrWhiteSpace(killerName))
        {
            return string.Empty;
        }

        List<OwnerInfo> witnesses = ParseOwners(witnessOwnersJson);
        if (string.IsNullOrWhiteSpace(killerOwnerId) && witnesses.Count == 0) { return string.Empty; }

        lock (Sync)
        {
            CombatKillEvent? duplicate = CombatEvents.FirstOrDefault(e => e.DeathKey == deathKey);
            if (duplicate != null) { return duplicate.Id; }

            if (!string.IsNullOrWhiteSpace(killerOwnerId))
            {
                Owners[killerOwnerId] = new OwnerInfo { Id = killerOwnerId, Name = killerName };
            }
            foreach (OwnerInfo witness in witnesses)
            {
                Owners[witness.Id] = witness;
            }

            string eventId = "combat_" + Guid.NewGuid().ToString("N");
            long sequence = nextSequence++;
            string method = turretKill ? "turret" : "direct";
            double healthPool = Math.Max(0.0, victimMaxVitality);
            double combatStrength = double.IsFinite(victimCombatStrength) ? Math.Max(0.0, victimCombatStrength) : 0.0;
            int combatStrengthTier = BestiaryDiscoveryService.GetCombatStrengthTierMultiplier(combatStrength);
            double significance = healthPool * (turretKill ? 0.2 : 1.0) * combatStrengthTier;
            var combatEvent = new CombatKillEvent
            {
                Id = eventId,
                DeathKey = deathKey,
                KillerOwnerId = killerOwnerId,
                KillerName = killerName,
                VictimName = string.IsNullOrWhiteSpace(victimName) ? victimSpecies : victimName,
                VictimSpecies = victimSpecies,
                WeaponName = string.IsNullOrWhiteSpace(weaponName) ? "unarmed" : weaponName,
                WeaponIdentifier = weaponIdentifier,
                Method = method,
                VictimMaxVitality = healthPool,
                VictimCombatStrength = combatStrength,
                CombatStrengthTier = combatStrengthTier,
                Significance = significance,
                WitnessOwnerIds = witnesses.Select(w => w.Id)
                    .Where(id => id != killerOwnerId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                CampaignStep = campaignStep,
                RoundId = roundId,
                Sequence = sequence,
                CreatedUtc = DateTime.UtcNow.ToString("O")
            };
            CombatEvents.Add(combatEvent);

            if (!string.IsNullOrWhiteSpace(killerOwnerId))
            {
                CombatProfile profile = GetOrCreateCombatProfileLocked(killerOwnerId, killerName);
                profile.TotalKills++;
                IncrementCount(profile.KillsBySpecies, combatEvent.VictimSpecies);
                IncrementCount(profile.KillsByMethod, combatEvent.Method);
                IncrementCount(profile.KillsByWeapon, combatEvent.WeaponIdentifier);
                if (!profile.SpeciesDisplayNames.ContainsKey(combatEvent.VictimSpecies))
                {
                    profile.SpeciesDisplayNames[combatEvent.VictimSpecies] = combatEvent.VictimName;
                }
                TrackCombatEventLocked(profile.RecentPersonalEventIds, profile.SignificantPersonalEventIds, combatEvent);
            }

            foreach (OwnerInfo witness in witnesses.Where(w => w.Id != killerOwnerId))
            {
                CombatProfile profile = GetOrCreateCombatProfileLocked(witness.Id, witness.Name);
                profile.WitnessedKills++;
                IncrementCount(profile.WitnessedKillsBySpecies, combatEvent.VictimSpecies);
                IncrementCount(profile.WitnessedKillsByKiller, combatEvent.KillerName);
                if (!profile.SpeciesDisplayNames.ContainsKey(combatEvent.VictimSpecies))
                {
                    profile.SpeciesDisplayNames[combatEvent.VictimSpecies] = combatEvent.VictimName;
                }
                TrackCombatEventLocked(profile.RecentWitnessedEventIds, profile.SignificantWitnessedEventIds, combatEvent);
            }

            CompactCombatLocked(campaignStep);
            string summary = BuildCombatEventSummary(combatEvent, firstPerson: false, campaignStep);
            var ownerIds = combatEvent.WitnessOwnerIds.ToList();
            if (!string.IsNullOrWhiteSpace(killerOwnerId)) { ownerIds.Insert(0, killerOwnerId); }
            QueueEventAppendLocked(new EventRecord
            {
                SchemaVersion = SchemaVersion,
                Id = eventId,
                Sequence = sequence,
                EventType = "combat_kill",
                Summary = summary,
                OwnerIds = ownerIds.Distinct(StringComparer.Ordinal).ToList(),
                EntityIds = new[] { killerOwnerId, victimSpecies, weaponIdentifier }
                    .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList(),
                Tags = new List<string> { "combat", "kill", method, victimSpecies },
                Provenance = "game_telemetry",
                Confidence = 1.0,
                Importance = Math.Clamp(combatEvent.Significance /
                    Math.Max(1.0, healthPool * combatStrengthTier), 0.0, 1.0),
                CampaignStep = campaignStep,
                RoundId = roundId,
                CreatedUtc = combatEvent.CreatedUtc,
                Evidence = ParseEvidence(
                    string.Empty,
                    "authoritative_telemetry",
                    "system_telemetry",
                    "success",
                    new[] { killerOwnerId },
                    new[] { victimSpecies })
            });
            QueueCombatSnapshotLocked();
            Log($"combat kill id={eventId} killer={killerName} victim={combatEvent.VictimName} weapon={combatEvent.WeaponName} method={method} health={healthPool:0.0} combatStrength={combatStrength:0.0} tier=x{combatStrengthTier} significance={combatEvent.Significance:0.0} witnesses={combatEvent.WitnessOwnerIds.Count}");
            return eventId;
        }
    }

    public static string BeginOrderMemory(
        string ownerId,
        string ownerName,
        string requesterId,
        string requesterName,
        string orderKey,
        string command,
        string target,
        string originalRequest,
        int campaignStep,
        string roundId)
        => BeginActivityMemory(
            ownerId, ownerName, requesterId, requesterName, orderKey, command,
            target, originalRequest, InferActivityCategory(command), "player_instruction",
            campaignStep, roundId, string.Empty);

    public static string BeginOrderMemory(
        string ownerId,
        string ownerName,
        string requesterId,
        string requesterName,
        string orderKey,
        string command,
        string target,
        string originalRequest,
        int campaignStep,
        string roundId,
        string evidenceJson)
        => BeginActivityMemory(
            ownerId, ownerName, requesterId, requesterName, orderKey, command,
            target, originalRequest, InferActivityCategory(command), "player_instruction",
            campaignStep, roundId, evidenceJson);

    /// <summary>
    /// Begins a mission activity. The order-shaped parameters are retained for
    /// Lua hot-reload and old-save compatibility, but new records are activity
    /// episodes and do not imply that a result is owed.
    /// </summary>
    public static string BeginActivityMemory(
        string ownerId,
        string ownerName,
        string requesterId,
        string requesterName,
        string activityKey,
        string activityKind,
        string target,
        string originalRequest,
        string category,
        string originKind,
        int campaignStep,
        string roundId,
        string evidenceJson)
    {
        ownerId = CleanId(ownerId);
        activityKey = CleanText(activityKey, 700).ToLowerInvariant();
        activityKind = CleanText(activityKind, 120).ToUpperInvariant();
        category = NormalizeActivityCategory(category, InferActivityCategory(activityKind));
        originKind = NormalizeActivityOriginKind(originKind, "player_instruction");
        roundId = CleanText(roundId, 200);
        if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(activityKey)) { return string.Empty; }

        lock (Sync)
        {
            if (!Owners.ContainsKey(ownerId))
            {
                Owners[ownerId] = new OwnerInfo { Id = ownerId, Name = CleanText(ownerName, 160) };
            }

            MemoryRecord? activeMemory = Memories
                .Where(m =>
                    m.OwnerId == ownerId &&
                    IsActivityMemory(m) &&
                    m.MemoryKey == activityKey &&
                    ActivityPhase(m) == "active")
                .OrderByDescending(m => m.Sequence)
                .FirstOrDefault();
            if (activeMemory != null) { return activityKey; }

            string now = DateTime.UtcNow.ToString("O");
            long sequence = nextSequence++;
            string eventId = "evt_" + Guid.NewGuid().ToString("N");
            int occurrence = Memories.Count(m =>
                m.OwnerId == ownerId &&
                IsActivityMemory(m) &&
                m.MemoryKey == activityKey) + 1;
            EvidenceMetadata evidence = ParseEvidence(
                evidenceJson,
                "observed_event",
                "direct_participant",
                "none",
                new[] { ownerId },
                Array.Empty<string>());
            evidence.OutcomeCode = "none";
            var activity = new ActivityEpisode
            {
                Kind = activityKind,
                Category = category,
                Target = CleanText(target, 500),
                Phase = "active",
                StartedSequence = sequence,
                StartLocation = evidence.Location.Clone(),
                Origin = new ActivityOrigin
                {
                    Kind = originKind,
                    RequesterId = CleanId(requesterId),
                    RequesterName = CleanText(requesterName, 160),
                    OriginalText = CleanText(originalRequest, 1000)
                }
            };
            var memory = new MemoryRecord
            {
                Id = "mem_" + Guid.NewGuid().ToString("N"),
                EventId = eventId,
                CreatedUtc = now,
                UpdatedUtc = now,
                OwnerId = ownerId,
                OwnerName = Owners[ownerId].Name,
                Kind = "episodic",
                EventType = "activity_episode",
                Provenance = "observed_activity",
                Confidence = 1.0,
                Importance = 0.65,
                Tags = new List<string> { "activity", CleanId(activityKind, "unknown_activity") },
                EntityIds = string.IsNullOrWhiteSpace(requesterId)
                    ? new List<string>()
                    : new List<string> { CleanId(requesterId) },
                MemoryKey = activityKey,
                RequesterId = activity.Origin.RequesterId,
                RequesterName = activity.Origin.RequesterName,
                OrderCommand = activityKind,
                OrderTarget = activity.Target,
                OriginalRequest = activity.Origin.OriginalText,
                OrderState = "in_progress",
                OrderOutcome = string.Empty,
                OrderWorkUnits = 0,
                OccurrenceCount = occurrence,
                CampaignStep = Math.Max(0, campaignStep),
                RoundId = roundId,
                Sequence = sequence,
                Revision = 1,
                Evidence = evidence,
                Activity = activity
            };
            memory.Summary = BuildOrderSummary(memory);
            Memories.Add(memory);
            if (activityKind == "STORE_LOOT")
            {
                // STORE_LOOT can emit many batch observations; embed its final
                // manifest rather than churning the embedding queue per batch.
                DeferEmbeddingUntilOrderResolutionLocked(memory);
            }
            else
            {
                QueueLatestEmbeddingLocked(memory);
            }
            PruneAllOwnersLocked();

            QueueEventAppendLocked(new EventRecord
            {
                SchemaVersion = SchemaVersion,
                Id = eventId,
                Sequence = sequence,
                EventType = "activity_started",
                Summary = memory.Summary,
                OwnerIds = new List<string> { ownerId },
                EntityIds = memory.EntityIds.ToList(),
                Tags = memory.Tags.ToList(),
                Provenance = memory.Provenance,
                Confidence = memory.Confidence,
                Importance = memory.Importance,
                CampaignStep = memory.CampaignStep,
                RoundId = memory.RoundId,
                CreatedUtc = now,
                MemoryKey = memory.MemoryKey,
                LifecycleState = activity.Phase,
                OccurrenceCount = memory.OccurrenceCount,
                Terminal = false,
                WorkUnits = 0,
                Evidence = memory.Evidence.Clone(),
                Activity = activity.Clone()
            });
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            Log($"activity started owner={ownerId} key={activityKey} kind={activityKind} occurrence={memory.OccurrenceCount}");
            return activityKey;
        }
    }

    public static bool RecordActivityObservation(
        string ownerId,
        string activityKey,
        string text,
        string observationKind,
        int workUnits,
        int campaignStep,
        string roundId,
        string evidenceJson)
    {
        ownerId = CleanId(ownerId);
        activityKey = CleanText(activityKey, 700).ToLowerInvariant();
        observationKind = NormalizeActivityObservationKind(observationKind, "status");
        roundId = CleanText(roundId, 200);
        if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(activityKey)) { return false; }

        lock (Sync)
        {
            MemoryRecord? memory = FindLatestActivityLocked(ownerId, activityKey, activeOnly: true);
            if (memory == null) { return false; }
            ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
            int textLimit = activity.Kind == "STORE_LOOT" ? 2000 : 1200;
            text = CleanText(text, textLimit);
            if (string.IsNullOrWhiteSpace(text)) { return false; }

            string now = DateTime.UtcNow.ToString("O");
            long sequence = nextSequence++;
            string eventId = "evt_" + Guid.NewGuid().ToString("N");
            AppendActivityObservationLocked(activity, observationKind, text, workUnits, sequence);
            memory.EventId = eventId;
            memory.OrderOutcome = text;
            memory.CampaignStep = Math.Max(0, campaignStep);
            memory.RoundId = roundId;
            memory.Sequence = sequence;
            memory.UpdatedUtc = now;
            memory.Revision = Math.Max(0, memory.Revision) + 1;
            EvidenceMetadata observationEvidence = ParseEvidence(
                evidenceJson,
                "observed_event",
                "direct_participant",
                "none",
                memory.Evidence.SubjectIds,
                memory.Evidence.TargetIds);
            observationEvidence.OutcomeCode = "none";
            memory.Evidence = MergeOutcomeEvidence(memory.Evidence, observationEvidence);
            memory.Evidence.OutcomeCode = "none";
            memory.Summary = BuildOrderSummary(memory);
            if (activity.Kind != "STORE_LOOT") { QueueLatestEmbeddingLocked(memory); }

            QueueEventAppendLocked(new EventRecord
            {
                SchemaVersion = SchemaVersion,
                Id = eventId,
                Sequence = sequence,
                EventType = "activity_observation",
                Summary = text,
                OwnerIds = new List<string> { ownerId },
                EntityIds = memory.EntityIds.ToList(),
                Tags = new List<string> { "activity", "observation", observationKind },
                Provenance = memory.Provenance,
                Confidence = memory.Confidence,
                Importance = memory.Importance,
                CampaignStep = memory.CampaignStep,
                RoundId = memory.RoundId,
                CreatedUtc = now,
                MemoryKey = memory.MemoryKey,
                LifecycleState = activity.Phase,
                OccurrenceCount = memory.OccurrenceCount,
                Terminal = false,
                WorkUnits = Math.Max(0, workUnits),
                Evidence = memory.Evidence.Clone(),
                Activity = activity.Clone()
            });
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            Log($"activity observation owner={ownerId} key={activityKey} kind={observationKind}");
            return true;
        }
    }

    public static bool EndActivityMemory(
        string ownerId,
        string activityKey,
        string endReason,
        string resultCode,
        string resultText,
        int workUnits,
        int campaignStep,
        string roundId,
        string evidenceJson)
    {
        ownerId = CleanId(ownerId);
        activityKey = CleanText(activityKey, 700).ToLowerInvariant();
        endReason = NormalizeActivityEndReason(endReason, "ended");
        resultCode = NormalizeActivityResultCode(resultCode);
        roundId = CleanText(roundId, 200);
        if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(activityKey)) { return false; }

        lock (Sync)
        {
            MemoryRecord? memory = FindLatestActivityLocked(ownerId, activityKey, activeOnly: true)
                ?? FindLatestActivityLocked(ownerId, activityKey, activeOnly: false);
            if (memory == null) { return false; }
            ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
            int textLimit = activity.Kind == "STORE_LOOT" ? 2000 : 1200;
            resultText = CleanText(resultText, textLimit);
            workUnits = Math.Max(0, workUnits);
            if (activity.Phase == "ended") { return true; }

            string now = DateTime.UtcNow.ToString("O");
            long sequence = nextSequence++;
            string eventId = "evt_" + Guid.NewGuid().ToString("N");
            if (!string.IsNullOrWhiteSpace(resultText))
            {
                string finalKind = resultCode == "failure" ? "problem" :
                    resultCode is "success" or "partial" ? "completion" : "status";
                AppendActivityObservationLocked(activity, finalKind, resultText, workUnits, sequence);
            }

            bool hasResult = resultCode is "success" or "failure" or "partial";
            activity.Phase = "ended";
            activity.EndReason = endReason;
            activity.EndedSequence = sequence;
            activity.EndLocation = ParseEvidence(
                evidenceJson,
                "observed_event",
                "direct_participant",
                hasResult ? resultCode : "none",
                memory.Evidence.SubjectIds,
                memory.Evidence.TargetIds).Location.Clone();
            activity.Result = hasResult
                ? new ActivityResult
                {
                    Classification = resultCode,
                    Summary = resultText,
                    WorkUnits = workUnits
                }
                : null;

            bool oncePerRoundWork = IsOncePerRoundWorkCommand(activity.Kind);
            int eligibleWorkUnits = oncePerRoundWork && resultCode != "success" ? 0 : workUnits;
            bool roundWorkAlreadyCredited = oncePerRoundWork && Memories.Any(candidate =>
                candidate != memory &&
                candidate.OwnerId == ownerId &&
                IsActivityMemory(candidate) &&
                ActivityKind(candidate) == activity.Kind &&
                candidate.RoundId == roundId &&
                candidate.OrderWorkUnits > 0);
            int occurrenceWorkUnits = roundWorkAlreadyCredited ? 0 : eligibleWorkUnits;

            memory.EventId = eventId;
            memory.OrderState = "resolved";
            memory.OrderOutcome = resultText;
            memory.OrderWorkUnits = occurrenceWorkUnits;
            memory.CampaignStep = Math.Max(0, campaignStep);
            memory.RoundId = roundId;
            memory.Sequence = sequence;
            memory.UpdatedUtc = now;
            memory.Revision = Math.Max(0, memory.Revision) + 1;
            EvidenceMetadata endEvidence = ParseEvidence(
                evidenceJson,
                "observed_event",
                "direct_participant",
                hasResult ? resultCode : "none",
                memory.Evidence.SubjectIds,
                memory.Evidence.TargetIds);
            endEvidence.OutcomeCode = hasResult ? resultCode : "none";
            memory.Evidence = MergeOutcomeEvidence(memory.Evidence, endEvidence);
            memory.Evidence.OutcomeCode = hasResult ? resultCode : "none";
            memory.Summary = BuildOrderSummary(memory);
            QueueLatestEmbeddingLocked(memory);
            bool crewProfileChanged = RecordRecentActivityLocked(
                memory,
                resultCode,
                resultText,
                occurrenceWorkUnits,
                memory.CampaignStep);

            QueueEventAppendLocked(new EventRecord
            {
                SchemaVersion = SchemaVersion,
                Id = eventId,
                Sequence = sequence,
                EventType = "activity_ended",
                Summary = memory.Summary,
                OwnerIds = new List<string> { ownerId },
                EntityIds = memory.EntityIds.ToList(),
                Tags = memory.Tags.ToList(),
                Provenance = memory.Provenance,
                Confidence = memory.Confidence,
                Importance = memory.Importance,
                CampaignStep = memory.CampaignStep,
                RoundId = memory.RoundId,
                CreatedUtc = now,
                MemoryKey = memory.MemoryKey,
                LifecycleState = activity.Phase,
                OccurrenceCount = memory.OccurrenceCount,
                Terminal = true,
                WorkUnits = occurrenceWorkUnits,
                Evidence = memory.Evidence.Clone(),
                Activity = activity.Clone()
            });
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            if (crewProfileChanged) { QueueCrewSnapshotLocked(); }
            Log($"activity ended owner={ownerId} key={activityKey} reason={endReason} result={(hasResult ? resultCode : "none")}");
            return true;
        }
    }

    public static bool FinishOrderMemory(
        string ownerId,
        string orderKey,
        string outcome,
        int campaignStep,
        string roundId)
        => FinishOrderMemory(
            ownerId, orderKey, outcome, "unknown", true, 0,
            campaignStep, roundId, string.Empty);

    public static bool FinishOrderMemory(
        string ownerId,
        string orderKey,
        string outcome,
        string outcomeCode,
        bool terminal,
        int workUnits,
        int campaignStep,
        string roundId,
        string evidenceJson)
    {
        outcomeCode = NormalizeOutcomeCode(outcomeCode, "unknown");
        string observationKind = outcomeCode switch
        {
            "accepted" => "accepted",
            "progress" => "progress",
            "success" or "partial" => "completion",
            "failure" => "problem",
            "interrupted" or "cancelled" => "status",
            _ => "status"
        };
        bool observed = string.IsNullOrWhiteSpace(outcome) || RecordActivityObservation(
            ownerId, orderKey, outcome, observationKind, workUnits,
            campaignStep, roundId, evidenceJson);
        if (!terminal) { return observed; }

        string endReason = outcomeCode switch
        {
            "success" => "completed",
            "partial" => "completed_partial",
            "failure" => "failed",
            "interrupted" => "reassigned",
            "cancelled" => "cancelled",
            "accepted" => "assigned",
            _ => "ended"
        };
        return EndActivityMemory(
            ownerId,
            orderKey,
            endReason,
            NormalizeActivityResultCode(outcomeCode),
            outcome,
            workUnits,
            campaignStep,
            roundId,
            evidenceJson);
    }

    private static bool IsActivityMemory(MemoryRecord memory) =>
        memory.EventType is "activity_episode" or "order_lifecycle";

    private static string ActivityPhase(MemoryRecord memory) =>
        memory.Activity?.Phase == "ended" || memory.OrderState is "resolved" or "interrupted"
            ? "ended"
            : "active";

    private static string ActivityKind(MemoryRecord memory) =>
        !string.IsNullOrWhiteSpace(memory.Activity?.Kind)
            ? memory.Activity.Kind
            : CleanText(memory.OrderCommand, 120).ToUpperInvariant();

    private static MemoryRecord? FindLatestActivityLocked(
        string ownerId,
        string activityKey,
        bool activeOnly)
    {
        IEnumerable<MemoryRecord> candidates = Memories.Where(memory =>
            memory.OwnerId == ownerId &&
            IsActivityMemory(memory) &&
            memory.MemoryKey == activityKey);
        if (activeOnly)
        {
            candidates = candidates.Where(memory => ActivityPhase(memory) == "active");
        }
        return candidates.OrderByDescending(memory => memory.Sequence).FirstOrDefault();
    }

    private static ActivityEpisode EnsureActivityEpisodeLocked(MemoryRecord memory)
    {
        if (memory.Activity != null)
        {
            memory.Activity.Normalize();
            return memory.Activity;
        }

        string resultCode = NormalizeActivityResultCode(memory.Evidence?.OutcomeCode ?? string.Empty);
        string phase = memory.OrderState == "in_progress" ? "active" : "ended";
        string observationText = CleanText(memory.OrderOutcome, 2000);
        var activity = new ActivityEpisode
        {
            Kind = CleanText(memory.OrderCommand, 120).ToUpperInvariant(),
            Category = InferActivityCategory(memory.OrderCommand),
            Target = CleanText(memory.OrderTarget, 500),
            Phase = phase,
            EndReason = phase == "ended"
                ? memory.Evidence?.OutcomeCode switch
                {
                    "interrupted" => "reassigned",
                    "cancelled" => "cancelled",
                    "failure" => "failed",
                    "success" => "completed",
                    "partial" => "completed_partial",
                    _ => "legacy_close"
                }
                : string.Empty,
            StartedSequence = Math.Max(0, memory.Sequence),
            EndedSequence = phase == "ended" ? Math.Max(0, memory.Sequence) : 0,
            StartLocation = memory.Evidence?.Location?.Clone() ?? new LocationSnapshot(),
            EndLocation = phase == "ended"
                ? memory.Evidence?.Location?.Clone() ?? new LocationSnapshot()
                : new LocationSnapshot(),
            Origin = new ActivityOrigin
            {
                Kind = "legacy_order",
                RequesterId = CleanId(memory.RequesterId),
                RequesterName = CleanText(memory.RequesterName, 160),
                OriginalText = CleanText(memory.OriginalRequest, 1000)
            }
        };
        if (!string.IsNullOrWhiteSpace(observationText))
        {
            activity.Observations.Add(new ActivityObservation
            {
                Sequence = Math.Max(0, memory.Sequence),
                Kind = resultCode == "failure" ? "problem" :
                    resultCode is "success" or "partial" ? "completion" : "status",
                Text = observationText,
                WorkUnits = Math.Max(0, memory.OrderWorkUnits)
            });
        }
        if (resultCode is "success" or "failure" or "partial")
        {
            activity.Result = new ActivityResult
            {
                Classification = resultCode,
                Summary = observationText,
                WorkUnits = Math.Max(0, memory.OrderWorkUnits)
            };
        }
        activity.Normalize();
        memory.Activity = activity;
        memory.EventType = "activity_episode";
        memory.OrderCommand = activity.Kind;
        memory.OrderTarget = activity.Target;
        memory.OrderState = activity.Phase == "active" ? "in_progress" : "resolved";
        memory.Tags ??= new List<string>();
        memory.Tags.RemoveAll(tag => string.Equals(tag, "order", StringComparison.OrdinalIgnoreCase));
        if (!memory.Tags.Contains("activity", StringComparer.OrdinalIgnoreCase)) { memory.Tags.Insert(0, "activity"); }
        return activity;
    }

    private static void AppendActivityObservationLocked(
        ActivityEpisode activity,
        string observationKind,
        string text,
        int workUnits,
        long sequence)
    {
        activity.Normalize();
        observationKind = NormalizeActivityObservationKind(observationKind, "status");
        text = CleanText(text, activity.Kind == "STORE_LOOT" ? 2000 : 1200);
        if (string.IsNullOrWhiteSpace(text)) { return; }

        ActivityObservation? latest = activity.Observations
            .OrderByDescending(observation => observation.Sequence)
            .FirstOrDefault();
        if (latest != null &&
            latest.Kind == observationKind &&
            string.Equals(latest.Text, text, StringComparison.Ordinal))
        {
            latest.Occurrences = Math.Max(1, latest.Occurrences) + 1;
            latest.Sequence = Math.Max(latest.Sequence, sequence);
            latest.WorkUnits = Math.Max(latest.WorkUnits, Math.Max(0, workUnits));
        }
        else
        {
            activity.Observations.Add(new ActivityObservation
            {
                Sequence = Math.Max(0, sequence),
                Kind = observationKind,
                Text = text,
                WorkUnits = Math.Max(0, workUnits),
                Occurrences = 1
            });
        }
        activity.Observations = activity.Observations
            .OrderByDescending(observation => observation.Sequence)
            .Take(MaxActivityObservations)
            .OrderBy(observation => observation.Sequence)
            .ToList();
    }

    private static string NormalizeActivityCategory(string value, string fallback)
    {
        string category = CleanId(value, fallback);
        return category is "standing_duty" or "vanilla_duty" or "work" or "travel" or
            "composite" or "control" or "observation"
                ? category
                : fallback;
    }

    private static string NormalizeActivityOriginKind(string value, string fallback)
    {
        string origin = CleanId(value, fallback);
        return origin is "player_instruction" or "vanilla_assignment" or "autonomous_duty" or
            "composite" or "legacy_order"
                ? origin
                : fallback;
    }

    private static string NormalizeActivityObservationKind(string value, string fallback)
    {
        string kind = CleanId(value, fallback);
        return kind is "accepted" or "started" or "progress" or "arrival" or "work_done" or
            "problem" or "completion" or "handoff" or "status"
                ? kind
                : fallback;
    }

    private static string NormalizeActivityEndReason(string value, string fallback)
    {
        string reason = CleanId(value, fallback);
        return string.IsNullOrWhiteSpace(reason) ? fallback : reason;
    }

    private static string NormalizeActivityResultCode(string value)
    {
        string code = NormalizeOutcomeCode(value, "none");
        return code is "success" or "failure" or "partial" ? code : "none";
    }

    private static string InferActivityCategory(string command)
    {
        command = CleanText(command, 120).ToUpperInvariant();
        return command switch
        {
            "FIGHT" or "HUNT" or "HOLD_POSITION" or "GUARD" or "FOLLOW" or "WAIT" or
            "RAGDOLL" or "OPERATE" or "LIE_IN_BED" or "PLAY_MUSIC" or
            "MAINTAIN_SUBMARINE_POSITION" => "standing_duty",
            "ASSAULT_ENEMY" or "CLEAN_UP" or "REPAIR_MECHANICAL" or "REPAIR_ELECTRICAL" or
            "RELOAD_TURRETS" or "EXTINGUISH_FIRE" or "DIVING_SUIT" => "vanilla_duty",
            "GOTO" or "GO_TO_SUBMARINE" or "DIVE" or "DOCK" or "UNDOCK" or
            "EVASIVE_MANEUVERS" or "FOLLOW_BOTTOM_TERRAIN" or "FOLLOW_TOP_TERRAIN" or
            "SWIM" or "SWIM_TO_COORDINATES" or "ENTER_BEACON" or "ENTER_WRECK" or
            "ENTER_DOCKED" or "NAVIGATE_SUBMARINE_BACK" or "NAVIGATE_SUBMARINE_DESTINATION" or
            "MOVE_SUBMARINE" or "MOVE_SUBMARINE_TO_COORDINATES" or "MOVE_SUBMARINE_TO_TARGET" or
            "ADVANCE_SUBMARINE" => "travel",
            "BRING_ME" => "composite",
            "RESUME_WORK" => "control",
            "HOW_MANY" => "observation",
            _ => "work"
        };
    }

    private static bool IsOncePerRoundWorkCommand(string command) =>
        string.Equals(command, "ENTER_BEACON", StringComparison.Ordinal) ||
        string.Equals(command, "ENTER_WRECK", StringComparison.Ordinal);

    public static string GetNextEmbeddingJobJson()
    {
        lock (Sync)
        {
            EmbeddingJob? job = ClaimNextEmbeddingJobLocked();
            if (job == null) { return string.Empty; }
            return JsonSerializer.Serialize(new
            {
                id = job.Id,
                embeddingText = job.EmbeddingText,
                model = job.Model,
                memoryCount = job.MemoryIds.Count
            }, JsonOptions);
        }
    }

    public static string GetNextEmbeddingJobPayload()
    {
        lock (Sync)
        {
            EmbeddingJob? job = ClaimNextEmbeddingJobLocked();
            return job == null ? string.Empty : job.Id + "\n" + job.EmbeddingText;
        }
    }

    private static EmbeddingJob? ClaimNextEmbeddingJobLocked()
    {
        bool removedStale = false;
        foreach (EmbeddingJob job in EmbeddingJobs.ToList())
        {
            foreach (string memoryId in job.MemoryIds.ToList())
            {
                MemoryRecord? memory = Memories.FirstOrDefault(m => m.Id == memoryId);
                bool revisionMatches = memory != null &&
                    (!job.MemoryRevisions.TryGetValue(memoryId, out int revision) || revision == memory.Revision);
                if (revisionMatches) { continue; }
                job.MemoryIds.Remove(memoryId);
                job.MemoryRevisions.Remove(memoryId);
                removedStale = true;
            }
        }
        if (EmbeddingJobs.RemoveAll(j => j.MemoryIds.Count == 0) > 0) { removedStale = true; }
        if (removedStale)
        {
            QueueJobsSnapshotLocked();
            Log("discarded stale embedding job revisions");
        }

        EmbeddingJob? next = EmbeddingJobs.FirstOrDefault(j => j.Status == "pending");
        if (next == null) { return null; }
        next.Status = "processing";
        next.Attempts++;
        QueueJobsSnapshotLocked();
        return next;
    }

    public static bool CompleteEmbeddingJob(string jobId, string vectorJson)
    {
        float[] vector = ParseVector(vectorJson);
        if (vector.Length == 0)
        {
            return FailEmbeddingJob(jobId, "embedding vector was empty or invalid");
        }

        lock (Sync)
        {
            EmbeddingJob? job = EmbeddingJobs.FirstOrDefault(j => j.Id == jobId);
            if (job == null) { return false; }

            string encoded = EncodeVector(vector);
            foreach (MemoryRecord memory in Memories.Where(m => job.MemoryIds.Contains(m.Id)))
            {
                if (job.MemoryRevisions.TryGetValue(memory.Id, out int revision) && revision != memory.Revision) { continue; }
                memory.VectorBase64 = encoded;
                memory.VectorDimensions = vector.Length;
                memory.EmbeddingModel = job.Model;
                memory.Status = "active";
                memory.VectorCache = vector;
            }
            string completedJobId = job.Id;
            int completedMemoryCount = job.MemoryIds.Count;
            EmbeddingJobs.Remove(job);
            PruneAllOwnersLocked();
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            Log($"embedding completed job={completedJobId} memories={completedMemoryCount} dimensions={vector.Length}");
            return true;
        }
    }

    public static bool FailEmbeddingJob(string jobId, string error)
    {
        lock (Sync)
        {
            EmbeddingJob? job = EmbeddingJobs.FirstOrDefault(j => j.Id == jobId);
            if (job == null) { return false; }
            job.Status = "failed";
            job.LastError = CleanText(error, 500);
            foreach (MemoryRecord memory in Memories.Where(m => job.MemoryIds.Contains(m.Id)))
            {
                if (job.MemoryRevisions.TryGetValue(memory.Id, out int revision) && revision != memory.Revision) { continue; }
                memory.Status = "active";
            }
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            Fail($"embedding failed job={job.Id}: {job.LastError}");
            return true;
        }
    }

    public static bool HasMemories(string ownerId)
    {
        ownerId = CleanId(ownerId);
        lock (Sync)
        {
            return Memories.Any(m =>
                    m.OwnerId == ownerId && m.Status == "active" &&
                    m.EventType != "autonomous_conversation") ||
                CombatProfiles.TryGetValue(ownerId, out CombatProfile? profile) &&
                (profile.TotalKills > 0 || profile.WitnessedKills > 0) ||
                CrewProfiles.TryGetValue(ownerId, out CrewProfile? crewProfile) &&
                (crewProfile.RecentActivities.Count > 0 || crewProfile.Relationships.Count > 0);
        }
    }

    public static bool NeedsQueryEmbedding(string ownerId)
    {
        ownerId = CleanId(ownerId);
        lock (Sync)
        {
            return Memories.Any(m =>
                m.OwnerId == ownerId && m.Status == "active" && m.VectorDimensions > 0 &&
                !string.IsNullOrWhiteSpace(m.VectorBase64) &&
                string.Equals(m.EmbeddingModel, embeddingModel, StringComparison.Ordinal) &&
                m.EventType != "autonomous_conversation");
        }
    }

    public static string BuildPromptPacket(string ownerId, string queryText, string queryVectorJson, int currentCampaignStep, int maxResults)
        => BuildPromptPacket(ownerId, queryText, queryVectorJson, currentCampaignStep, maxResults, string.Empty);

    /// <summary>
    /// Builds one compact, attributed combat evidence packet for every member of
    /// an autonomous conversation. Unlike the legacy pairwise prose block, this
    /// packet gives Lua stable ownership fields that can be used for prompt
    /// grounding and post-generation credit checks.
    /// </summary>
    public static string BuildCombatBanterPacketJson(
        string ownerIdsJson,
        string activeSpeciesIdsJson,
        string queryText,
        int currentCampaignStep)
    {
        if (!configured)
        {
            return JsonSerializer.Serialize(new { available = false, prompt = string.Empty }, LuaTransportJsonOptions);
        }

        List<string> ownerIds;
        try
        {
            ownerIds = (JsonSerializer.Deserialize<List<string>>(ownerIdsJson ?? "[]", JsonOptions) ?? new List<string>())
                .Select(id => CleanId(id))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToList();
        }
        catch
        {
            ownerIds = new List<string>();
        }

        if (ownerIds.Count < 2)
        {
            return JsonSerializer.Serialize(new { available = false, prompt = string.Empty }, LuaTransportJsonOptions);
        }

        HashSet<string>? activeSpeciesIds = null;
        try
        {
            List<string> requestedSpecies = (JsonSerializer.Deserialize<List<string>>(
                    activeSpeciesIdsJson ?? "[]", JsonOptions) ?? new List<string>())
                .Select(id => CleanId(id))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToList();
            if (requestedSpecies.Count > 0)
            {
                activeSpeciesIds = requestedSpecies.ToHashSet(StringComparer.Ordinal);
            }
        }
        catch
        {
            activeSpeciesIds = null;
        }

        lock (Sync)
        {
            HashSet<string> queryTokens = Tokenize(queryText);
            var participantPackets = new List<object>();
            var allowedSpecies = new Dictionary<string, string>(StringComparer.Ordinal);
            var allowedWeapons = new Dictionary<string, string>(StringComparer.Ordinal);
            var allowedNumbers = new HashSet<int> { 0 };
            var prompt = new StringBuilder(
                "[CREW COMBAT EVIDENCE] These are the only confirmed personal combat accomplishments available for this conversation.");
            bool available = false;

            foreach (string ownerId in ownerIds)
            {
                CombatProfiles.TryGetValue(ownerId, out CombatProfile? profile);
                string ownerName = profile?.OwnerName ?? string.Empty;
                if (string.IsNullOrWhiteSpace(ownerName) && Owners.TryGetValue(ownerId, out OwnerInfo? owner))
                {
                    ownerName = owner.Name;
                }
                ownerName = string.IsNullOrWhiteSpace(ownerName) ? "Crew member" : CleanText(ownerName, 160);

                Dictionary<string, int> discoveredKills = profile?.KillsBySpecies
                    .Where(pair => pair.Value > 0 && BestiaryCatalogIndex.IsDiscoveredSpecies(pair.Key) &&
                        (activeSpeciesIds == null || activeSpeciesIds.Contains(CleanId(pair.Key))))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                    ?? new Dictionary<string, int>(StringComparer.Ordinal);
                int discoveredKillTotal = discoveredKills.Values.Sum();
                available |= discoveredKillTotal > 0;
                allowedNumbers.Add(discoveredKillTotal);

                var species = new List<object>();
                foreach ((string speciesId, int count) in discoveredKills
                    .OrderByDescending(pair => pair.Value)
                    .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                    .Take(5))
                {
                    string fallbackName = profile != null && profile.SpeciesDisplayNames.TryGetValue(speciesId, out string? displayName)
                        ? displayName
                        : speciesId;
                    string speciesName = BestiaryCatalogIndex.ResolveDisplayName(speciesId, fallbackName);
                    species.Add(new { id = speciesId, name = speciesName, count });
                    allowedSpecies[speciesId] = speciesName;
                    allowedNumbers.Add(count);
                }

                HashSet<string> knownIds = profile == null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : profile.RecentPersonalEventIds
                        .Concat(profile.SignificantPersonalEventIds)
                        .ToHashSet(StringComparer.Ordinal);
                CombatKillEvent? notable = CombatEvents
                    .Where(combatEvent => knownIds.Contains(combatEvent.Id) &&
                        string.Equals(combatEvent.KillerOwnerId, ownerId, StringComparison.Ordinal) &&
                        BestiaryCatalogIndex.IsDiscoveredSpecies(combatEvent.VictimSpecies) &&
                        (activeSpeciesIds == null || activeSpeciesIds.Contains(CleanId(combatEvent.VictimSpecies))))
                    .Select(combatEvent => new
                    {
                        Event = combatEvent,
                        Matches = queryTokens.Count == 0
                            ? 0
                            : queryTokens.Count(BuildCombatEventSearchTokens(combatEvent, ownerId).Contains)
                    })
                    .OrderByDescending(item => item.Matches > 0)
                    .ThenByDescending(item => item.Matches)
                    .ThenByDescending(item => item.Event.Significance)
                    .ThenByDescending(item => item.Event.Sequence)
                    .Select(item => item.Event)
                    .FirstOrDefault();

                var facts = new List<object>();
                if (notable != null)
                {
                    int age = Math.Max(0, currentCampaignStep - notable.CampaignStep);
                    string speciesName = ResolveCombatVictimName(notable);
                    string weaponId = CleanId(notable.WeaponIdentifier);
                    string weaponName = CleanText(notable.WeaponName, 160);
                    facts.Add(new
                    {
                        factId = "combat:" + notable.Id,
                        eventId = notable.Id,
                        speciesId = notable.VictimSpecies,
                        speciesName,
                        weaponId,
                        weaponName,
                        method = notable.Method,
                        age
                    });
                    allowedSpecies[notable.VictimSpecies] = speciesName;
                    if (!string.IsNullOrWhiteSpace(weaponId) && weaponId != "unarmed")
                    {
                        allowedWeapons[weaponId] = weaponName;
                    }
                    allowedNumbers.Add(age);
                }

                participantPackets.Add(new
                {
                    ownerId,
                    ownerName,
                    confirmedDiscoveredKills = discoveredKillTotal,
                    species,
                    facts
                });

                prompt.Append("\n- ").Append(ownerName).Append(": ");
                if (discoveredKillTotal <= 0)
                {
                    prompt.Append("no confirmed personal kills of discovered species in this record.");
                }
                else
                {
                    prompt.Append(discoveredKillTotal).Append(" confirmed personal kills of discovered species");
                    string counts = FormatCombatCounts(discoveredKills, profile!.SpeciesDisplayNames, 5);
                    if (!string.IsNullOrWhiteSpace(counts)) { prompt.Append(" (").Append(counts).Append(')'); }
                    prompt.Append('.');
                    if (notable != null)
                    {
                        prompt.Append(" One usable event: ")
                            .Append(BuildCombatEventSummary(notable, firstPerson: false, currentCampaignStep));
                    }
                }
            }

            prompt.Append("\n[COMBAT EVIDENCE RULES] Keep every kill attached to its listed owner. A zero-record participant may react or ask a question but must not claim a kill. Do not add injuries, locations, tactics, creature behavior, or other combat history not stated here.");
            return JsonSerializer.Serialize(new
            {
                available,
                prompt = FitStructuredBlock(prompt.ToString(), 2200, preserveLastLine: true),
                participants = participantPackets,
                allowedSpecies = allowedSpecies.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new { id = pair.Key, name = pair.Value }).ToList(),
                allowedWeapons = allowedWeapons.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new { id = pair.Key, name = pair.Value }).ToList(),
                allowedNumbers = allowedNumbers.OrderBy(value => value).ToList()
            }, LuaTransportJsonOptions);
        }
    }

    public static string BuildPromptPacket(
        string ownerId,
        string queryText,
        string queryVectorJson,
        int currentCampaignStep,
        int maxResults,
        string retrievalContextJson)
        => BuildPromptPacketCore(
            ownerId,
            queryText,
            queryVectorJson,
            currentCampaignStep,
            maxResults,
            retrievalContextJson,
            captureTrace: false).Prompt;

    public static string BuildPromptPacketJson(
        string ownerId,
        string queryText,
        string queryVectorJson,
        int currentCampaignStep,
        int maxResults,
        string retrievalContextJson)
    {
        PromptBuildResult result = BuildPromptPacketCore(
            ownerId,
            queryText,
            queryVectorJson,
            currentCampaignStep,
            maxResults,
            retrievalContextJson,
            captureTrace: false);
        string packetJson = JsonSerializer.Serialize(new
        {
            prompt = result.Prompt,
            selectedMemoryIds = result.SelectedMemoryIds,
            selectedEventIds = result.SelectedEventIds,
            selectedConversationEventIds = result.SelectedConversationEventIds,
            replySourceEventIds = result.ReplySourceEventIds,
            banterAnchor = result.BanterAnchor
        }, LuaTransportJsonOptions);
        return packetJson;
    }

    public static string BuildPromptPacket(
        string ownerId,
        string currentSpeakerId,
        string currentSpeakerName,
        string queryText,
        string queryVectorJson,
        int currentCampaignStep,
        int maxResults)
    {
        string contextJson = JsonSerializer.Serialize(new RetrievalContext
        {
            SpeakerId = currentSpeakerId,
            SpeakerName = currentSpeakerName
        }, JsonOptions);
        return BuildPromptPacket(
            ownerId,
            queryText,
            queryVectorJson,
            currentCampaignStep,
            maxResults,
            contextJson);
    }

    public static bool RemoveOwner(string ownerId)
    {
        ownerId = CleanId(ownerId);
        lock (Sync)
        {
            int removed = Memories.RemoveAll(m => m.OwnerId == ownerId);
            bool removedCombatProfile = CombatProfiles.Remove(ownerId);
            bool removedCrewProfile = RemoveCrewOwnerLocked(ownerId);
            ConversationBuffers.Keys.Where(k => k.StartsWith(ownerId + "\u001f", StringComparison.Ordinal)).ToList()
                .ForEach(k => ConversationBuffers.Remove(k));
            foreach (EmbeddingJob job in EmbeddingJobs)
            {
                job.MemoryIds.RemoveAll(id => !Memories.Any(m => m.Id == id));
                foreach (string id in job.MemoryRevisions.Keys.Where(id => !Memories.Any(m => m.Id == id)).ToList())
                {
                    job.MemoryRevisions.Remove(id);
                }
            }
            EmbeddingJobs.RemoveAll(j => j.MemoryIds.Count == 0);
            CompactCombatLocked(CombatEvents.Count == 0 ? 0 : CombatEvents.Max(e => e.CampaignStep));
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            QueueCombatSnapshotLocked();
            QueueCrewSnapshotLocked();
            Log($"removed owner={ownerId} memories={removed} combatProfile={removedCombatProfile} crewProfile={removedCrewProfile}");
            return removed > 0 || removedCombatProfile || removedCrewProfile;
        }
    }

    public static string GetStatusJson()
    {
        lock (Sync)
        {
            return JsonSerializer.Serialize(new
            {
                schemaVersion = SchemaVersion,
                storageGeneration = StoreGenerationId,
                conversationSessionSchemaVersion = ConversationSessionSchemaVersion,
                configured,
                storeDirectory,
                model = embeddingModel,
                requestedDimensions,
                memories = Memories.Count,
                activeMemories = Memories.Count(m => m.Status == "active"),
                activityMemories = Memories.Count(IsActivityMemory),
                orderMemories = Memories.Count(IsActivityMemory),
                evidenceMemories = Memories.Count(m => m.Evidence != null && m.Evidence.EpistemicStatus != "unspecified"),
                legacyEvidenceMemories = Memories.Count(m => m.Evidence != null && m.Evidence.EpistemicStatus == "legacy_unknown"),
                structuredActivityResults = Memories.Count(m =>
                    IsActivityMemory(m) && m.Activity?.Result != null),
                structuredOrderOutcomes = Memories.Count(m =>
                    IsActivityMemory(m) && m.Activity?.Result != null),
                conversationMemories = Memories.Count(m => m.EventType == "conversation"),
                structuredConversationMemories = Memories.Count(m =>
                    m.EventType == "conversation" &&
                    m.Dialogue != null &&
                    m.Dialogue.Exchanges.Count > 0),
                legacyConversationMemories = Memories.Count(m =>
                    m.EventType == "conversation" &&
                    (m.Dialogue == null || m.Dialogue.Exchanges.Count == 0)),
                conversationExchanges = Memories
                    .Where(m => m.EventType == "conversation" && m.Dialogue != null)
                    .Sum(m => m.Dialogue!.Exchanges.Count),
                conversationOccurrences = Memories
                    .Where(m => m.EventType == "conversation")
                    .Sum(m => Math.Max(1, m.OccurrenceCount)),
                memoryOwners = Memories
                    .Select(memory => memory.OwnerId)
                    .Concat(CombatProfiles.Keys)
                    .Concat(CrewProfiles.Keys)
                    .Where(ownerId => !string.IsNullOrWhiteSpace(ownerId))
                    .Distinct(StringComparer.Ordinal)
                    .Count(),
                autonomousConversationMemories = Memories.Count(m =>
                    m.EventType == "autonomous_conversation"),
                autonomousInteractions = Memories
                    .Where(m => m.EventType == "autonomous_conversation" && m.Interaction != null)
                    .Select(m => m.Interaction!.InteractionId)
                    .Distinct(StringComparer.Ordinal)
                    .Count(),
                autonomousUtterances = Memories
                    .Where(m => m.EventType == "autonomous_conversation" && m.Interaction != null)
                    .GroupBy(m => m.Interaction!.InteractionId, StringComparer.Ordinal)
                    .Sum(group => group.First().Interaction!.Utterances.Count),
                conversationDuplicateMerges,
                conversationRetrievalQueries,
                conversationRetrievalCandidates,
                conversationRetrievalSelections,
                generatedReflections = Memories.Count(m =>
                    m.EventType == "expedition_reflection" &&
                    m.Status == "active"),
                reflectionCandidateScans,
                reflectionCandidatesBuilt,
                reflectionCompletions,
                reflectionRetries,
                reflectionRejections,
                reflectionStores,
                lastReflectionFailure,
                episodeActive,
                episodeRoundId,
                episodeMemoryDirty,
                episodeJobsDirty,
                episodeCombatDirty,
                episodeCrewDirty,
                episodeConversationSessionsDirty,
                episodeBufferedEvents = EpisodeEventLines.Count,
                memoryStoreWritable,
                jobsStoreWritable,
                combatStoreWritable,
                crewStoreWritable,
                conversationSessionsStoreWritable,
                pendingJobs = EmbeddingJobs.Count(j => j.Status == "pending" || j.Status == "processing"),
                failedJobs = EmbeddingJobs.Count(j => j.Status == "failed"),
                conversationBuffers = ConversationBuffers.Count,
                conversationSessions = ConversationSessions.Count,
                activeConversationSessions = ConversationSessions.Count(session => session.Status == "active"),
                completedConversationSessions = ConversationSessions.Count(session => session.Status == "completed"),
                interruptedConversationSessions = ConversationSessions.Count(session => session.Status == "interrupted"),
                abandonedConversationSessions = ConversationSessions.Count(session => session.Status == "abandoned"),
                conversationSessionUtterances = ConversationSessions.Sum(session => session.Utterances.Count),
                combatProfiles = CombatProfiles.Count,
                detailedCombatEvents = CombatEvents.Count,
                crewProfiles = CrewProfiles.Count,
                relationshipProfiles = CrewProfiles.Values.Sum(profile => profile.Relationships.Count),
                crewInteractionEvents = CrewInteractionEvents.Count,
                recentActivities = CrewProfiles.Values.Sum(profile => profile.RecentActivities.Count),
                recentOrderOutcomes = CrewProfiles.Values.Sum(profile => profile.RecentActivities.Count),
                personalKills = CombatProfiles.Values.Sum(p => p.TotalKills),
                witnessedKills = CombatProfiles.Values.Sum(p => p.WitnessedKills),
                nextSequence
            }, JsonOptions);
        }
    }

    /// <summary>
    /// Returns a bounded, vector-free view of one character's long-term memory.
    /// This is intended for the in-game memory manager and never exposes the
    /// Base64 embedding payloads stored in memories.json.
    /// </summary>
    public static string GetOwnerMemoryInspectionJson(string ownerId, int maxItems = 60)
    {
        ownerId = CleanId(ownerId);
        maxItems = Math.Clamp(maxItems, 1, 100);
        lock (Sync)
        {
            if (!configured || string.IsNullOrWhiteSpace(ownerId))
            {
                return JsonSerializer.Serialize(new
                {
                    available = false,
                    ownerId,
                    ownerName = string.Empty,
                    total = 0,
                    items = Array.Empty<object>()
                }, LuaTransportJsonOptions);
            }

            List<MemoryRecord> ownerMemories = Memories
                .Where(memory => memory.OwnerId == ownerId)
                .OrderByDescending(memory => memory.Sequence)
                .ToList();
            string ownerName = Owners.TryGetValue(ownerId, out OwnerInfo? owner)
                ? owner.Name
                : ownerMemories.Select(memory => memory.OwnerName)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name))
                    ?? (CombatProfiles.TryGetValue(ownerId, out CombatProfile? combatOwner)
                        ? combatOwner.OwnerName
                        : CrewProfiles.TryGetValue(ownerId, out CrewProfile? crewOwner)
                            ? crewOwner.OwnerName
                            : ownerId);

            CombatProfile? combat = CombatProfiles.TryGetValue(ownerId, out CombatProfile? combatProfile)
                ? combatProfile
                : null;
            CrewProfile? crew = CrewProfiles.TryGetValue(ownerId, out CrewProfile? crewProfile)
                ? crewProfile
                : null;

            return JsonSerializer.Serialize(new
            {
                available = true,
                ownerId,
                ownerName,
                total = ownerMemories.Count,
                active = ownerMemories.Count(memory => memory.Status == "active"),
                pending = ownerMemories.Count(memory => memory.Status == "pending_embedding"),
                failed = ownerMemories.Count(memory => memory.Status == "embedding_failed"),
                manual = ownerMemories.Count(memory => memory.EventType == "manual_memory"),
                conversations = ownerMemories.Count(memory => memory.EventType == "conversation"),
                activities = ownerMemories.Count(IsActivityMemory),
                orders = ownerMemories.Count(IsActivityMemory),
                reflections = ownerMemories.Count(memory => memory.EventType == "expedition_reflection"),
                combat = new
                {
                    personalKills = combat?.TotalKills ?? 0,
                    witnessedKills = combat?.WitnessedKills ?? 0
                },
                recentActivities = crew?.RecentActivities
                    .OrderByDescending(order => order.Sequence)
                    .Select(order => new
                    {
                        command = order.Command,
                        target = order.Target,
                        resultCode = order.ResultCode,
                        resultText = order.ResultText,
                        campaignStep = order.CampaignStep
                    })
                    .ToArray() ?? Array.Empty<object>(),
                recentOrders = crew?.RecentActivities
                    .OrderByDescending(activity => activity.Sequence)
                    .Select(activity => new
                    {
                        command = activity.Command,
                        target = activity.Target,
                        outcomeCode = activity.ResultCode,
                        outcomeText = activity.ResultText,
                        campaignStep = activity.CampaignStep
                    })
                    .ToArray() ?? Array.Empty<object>(),
                relationships = crew?.Relationships.Values
                    .Where(relationship => relationship.HasMeaningfulHistory())
                    .OrderByDescending(relationship => relationship.LastInteractionStep)
                    .Select(relationship => new
                    {
                        name = relationship.OtherName,
                        rescuedBy = relationship.RescuedBy,
                        rescuedThem = relationship.RescuedThem,
                        cprReceivedFrom = relationship.CPRReceivedFrom,
                        cprGivenTo = relationship.CPRGivenTo,
                        cprHurtBy = relationship.CPRHurtBy,
                        cprHurtThem = relationship.CPRHurtThem,
                        skilledCprReceivedFrom = relationship.SkilledCPRReceivedFrom,
                        skilledCprGivenTo = relationship.SkilledCPRGivenTo,
                        arrestedBy = relationship.ArrestedBy,
                        arrestedThem = relationship.ArrestedThem,
                        releasedBy = relationship.ReleasedBy,
                        releasedThem = relationship.ReleasedThem,
                        harmedBy = relationship.HarmedBy,
                        harmedThem = relationship.HarmedThem,
                        beneficialMedicineReceivedFrom = relationship.BeneficialMedicineReceivedFrom,
                        beneficialMedicineGivenTo = relationship.BeneficialMedicineGivenTo,
                        harmfulMedicineReceivedFrom = relationship.HarmfulMedicineReceivedFrom,
                        harmfulMedicineGivenTo = relationship.HarmfulMedicineGivenTo,
                        armedAssistanceReceivedFrom = relationship.ArmedAssistanceReceivedFrom,
                        armedAssistanceGivenTo = relationship.ArmedAssistanceGivenTo,
                        musicAppreciationLevel = relationship.MusicAppreciationLevel,
                        musicPerformanceLevel = relationship.MusicPerformanceLevel,
                        campaignStep = relationship.LastInteractionStep
                    })
                    .ToArray() ?? Array.Empty<object>(),
                items = ownerMemories.Take(maxItems).Select(memory => new
                {
                    id = memory.Id,
                    eventType = memory.EventType,
                    summary = CleanText(memory.Summary, 800),
                    status = memory.Status,
                    provenance = memory.Provenance,
                    epistemicStatus = memory.Evidence?.EpistemicStatus ?? "unspecified",
                    importance = memory.Importance,
                    pinned = memory.Pinned,
                    campaignStep = memory.CampaignStep,
                    occurrenceCount = Math.Max(1, memory.OccurrenceCount),
                    createdUtc = memory.CreatedUtc
                }).ToArray()
            }, LuaTransportJsonOptions);
        }
    }

    public static void Dispose()
    {
        try
        {
            bool discardEpisode;
            lock (Sync) { discardEpisode = episodeActive; }
            if (discardEpisode)
            {
                FlushPersistence(5000);
                lock (Sync)
                {
                    ConversationBuffers.Clear();
                    episodeActive = false;
                    ClearEpisodeStateLocked();
                    configured = false;
                }
                Log("episode rolled back");
                return;
            }

            FlushAllConversationBuffers();
            lock (Sync)
            {
                if (configured)
                {
                    QueueStoreSnapshotLocked();
                    QueueJobsSnapshotLocked();
                    QueueCombatSnapshotLocked();
                    QueueCrewSnapshotLocked();
                    QueueConversationSessionsSnapshotLocked();
                }
                configured = false;
            }
            FlushPersistence(5000);
        }
        catch (Exception ex)
        {
            Fail("dispose failed: " + ex.Message);
        }
    }

    public static void DiscardTemporarySession()
        => ScheduleTemporarySessionCleanup(string.Empty);

    /// <summary>
    /// Hands ownership of a temporary save directory to the persistence queue.
    /// Returning true tells Lua not to delete the directory independently: an
    /// accepted store is removed after all earlier writes, while an unknown
    /// generation is deliberately preserved.
    /// </summary>
    public static bool ScheduleTemporarySessionCleanup(string temporarySaveDirectory)
    {
        string directory = string.Empty;
        bool canDeleteDirectory = false;
        string cleanupTarget = string.Empty;
        try
        {
            lock (Sync)
            {
                directory = storeDirectory;
                canDeleteDirectory = storeGenerationAccepted;
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    string resolvedStore = Path.GetFullPath(directory)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!string.Equals(Path.GetFileName(resolvedStore), "MemoryV2", StringComparison.OrdinalIgnoreCase))
                    {
                        Fail("temporary session cleanup refused a store not named MemoryV2");
                        ClearTemporarySessionStateLocked();
                        return true;
                    }
                    cleanupTarget = resolvedStore;
                    if (!string.IsNullOrWhiteSpace(temporarySaveDirectory))
                    {
                        string resolvedParent = Path.GetFullPath(temporarySaveDirectory)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string? volumeRoot = Path.GetPathRoot(resolvedParent)?.TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (string.IsNullOrWhiteSpace(resolvedParent) ||
                            string.Equals(resolvedParent, volumeRoot, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(Path.GetDirectoryName(resolvedStore), resolvedParent, StringComparison.OrdinalIgnoreCase))
                        {
                            Fail("temporary session cleanup refused a parent outside the active MemoryV2 store");
                            ClearTemporarySessionStateLocked();
                            return true;
                        }
                        cleanupTarget = resolvedParent;
                    }
                }
                ClearTemporarySessionStateLocked();
            }
        }
        catch (Exception ex)
        {
            // Once a MemoryV2 store was observed, Lua must preserve the parent
            // rather than falling back to an uncoordinated recursive delete.
            lock (Sync) { ClearTemporarySessionStateLocked(); }
            Fail("temporary session cleanup was preserved after validation failed: " + ex.Message);
            return !string.IsNullOrWhiteSpace(directory);
        }

        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        // A rejected future/unknown generation is owned by the memory service,
        // but must not be erased by either this method or SaveData.lua.
        if (!canDeleteDirectory) { return true; }

        string queuedCleanupTarget = cleanupTarget;
        QueuePersistence(() =>
        {
            if (Directory.Exists(queuedCleanupTarget))
            {
                Directory.Delete(queuedCleanupTarget, true);
            }
        });
        return true;
    }

    private static void ClearTemporarySessionStateLocked()
    {
        configured = false;
        Memories.Clear();
        EmbeddingJobs.Clear();
        Owners.Clear();
        ConversationBuffers.Clear();
        CombatEvents.Clear();
        CombatProfiles.Clear();
        ClearCrewProfilesLocked();
        ClearConversationSessionsLocked();
        episodeActive = false;
        ClearEpisodeStateLocked();
        conversationDuplicateMerges = 0;
        conversationRetrievalQueries = 0;
        conversationRetrievalCandidates = 0;
        conversationRetrievalSelections = 0;
        storeDirectory = string.Empty;
        memoryFile = string.Empty;
        jobsFile = string.Empty;
        eventsFile = string.Empty;
        combatFile = string.Empty;
        storeGenerationFile = string.Empty;
        crewProfilesFile = string.Empty;
        conversationSessionsFile = string.Empty;
        memoryStoreWritable = true;
        jobsStoreWritable = true;
        combatStoreWritable = true;
        crewStoreWritable = true;
        conversationSessionsStoreWritable = true;
        storeGenerationAccepted = false;
        nextSequence = 1;
    }

    private static void FlushConversationBufferLocked(string key, ConversationBuffer buffer)
    {
        ConversationBuffers.Remove(key);
        if (buffer.Turns.Count == 0) { return; }

        ConversationEvidence dialogue = BuildConversationEvidence(buffer);
        string summary = BuildConversationSummary(dialogue);
        RecordMemoryLocked(
            new[] { Owners[buffer.OwnerId] }, summary, "episodic", "conversation",
            "direct_conversation", 1.0, 0.45, false, buffer.CampaignStep, buffer.RoundId,
            new List<string> { "conversation" }, new List<string> { buffer.SpeakerId },
            buffer.Evidence.Clone(), dialogue);
    }

    private static ConversationEvidence BuildConversationEvidence(ConversationBuffer buffer)
    {
        return new ConversationEvidence
        {
            SpeakerId = buffer.SpeakerId,
            SpeakerName = buffer.SpeakerName,
            Exchanges = buffer.Turns
                .Select(turn => new DialogueExchange
                {
                    PlayerClaim = turn.PlayerText,
                    CharacterReply = turn.ReplyText,
                    ReplySourceEventIds = turn.ReplySourceEventIds.ToList(),
                    OccurrenceToken = turn.OccurrenceToken
                })
                .ToList()
        };
    }

    private static string BuildConversationSummary(ConversationEvidence dialogue)
    {
        dialogue.Normalize();
        var text = new StringBuilder("Conversation with ")
            .Append(dialogue.SpeakerName)
            .Append('.');
        foreach (DialogueExchange exchange in dialogue.Exchanges)
        {
            text.Append(" Player claim: ")
                .Append(exchange.PlayerClaim)
                .Append(" Character replied: ")
                .Append(exchange.CharacterReply);
        }
        return CleanText(text.ToString(), 2400);
    }

    private static bool SameConversationEvidence(
        ConversationEvidence existing,
        ConversationEvidence incoming)
    {
        existing.Normalize();
        incoming.Normalize();
        bool sameSpeaker = !string.IsNullOrWhiteSpace(existing.SpeakerId) ||
            !string.IsNullOrWhiteSpace(incoming.SpeakerId)
                ? string.Equals(existing.SpeakerId, incoming.SpeakerId, StringComparison.Ordinal)
                : string.Equals(
                    NormalizeExactDialogueText(existing.SpeakerName),
                    NormalizeExactDialogueText(incoming.SpeakerName),
                    StringComparison.Ordinal);
        if (!sameSpeaker || existing.Exchanges.Count != incoming.Exchanges.Count) { return false; }
        for (int i = 0; i < existing.Exchanges.Count; i++)
        {
            DialogueExchange left = existing.Exchanges[i];
            DialogueExchange right = incoming.Exchanges[i];
            if (!string.Equals(
                    NormalizeExactDialogueText(left.PlayerClaim),
                    NormalizeExactDialogueText(right.PlayerClaim),
                    StringComparison.Ordinal) ||
                !string.Equals(
                    NormalizeExactDialogueText(left.CharacterReply),
                    NormalizeExactDialogueText(right.CharacterReply),
                    StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static string NormalizeExactDialogueText(string value) =>
        CleanText(value, 1200).ToLowerInvariant();

    private static string RecordMemoryLocked(
        IEnumerable<OwnerInfo> owners,
        string summary,
        string kind,
        string eventType,
        string provenance,
        double confidence,
        double importance,
        bool pinned,
        int campaignStep,
        string roundId,
        List<string> tags,
        List<string> entityIds,
        EvidenceMetadata evidence,
        ConversationEvidence? dialogue = null,
        InteractionMetadata? interaction = null)
    {
        summary = CleanText(summary, 2400);
        kind = CleanId(kind, "episodic");
        eventType = CleanId(eventType, "event");
        provenance = CleanId(provenance, "system");
        dialogue = dialogue?.Clone();
        interaction = interaction?.Clone();
        List<OwnerInfo> ownerList = owners.Where(o => o != null && !string.IsNullOrWhiteSpace(o.Id)).GroupBy(o => o.Id).Select(g => g.First()).ToList();
        if (ownerList.Count == 0 || string.IsNullOrWhiteSpace(summary)) { return string.Empty; }

        string eventId = "evt_" + Guid.NewGuid().ToString("N");
        long sequence = nextSequence++;
        var memoryIds = new List<string>();
        bool canonicalMemoryChanged = false;
        foreach (OwnerInfo owner in ownerList)
        {
            if (eventType == "conversation" && dialogue != null)
            {
                MemoryRecord? repeatedConversation = Memories
                    .Where(memory =>
                        memory.OwnerId == owner.Id &&
                        memory.EventType == "conversation" &&
                        (memory.Status == "active" || memory.Status == "pending_embedding") &&
                        memory.Dialogue != null &&
                        SameConversationEvidence(memory.Dialogue, dialogue))
                    .OrderByDescending(memory => memory.Sequence)
                    .FirstOrDefault();
                if (repeatedConversation != null)
                {
                    repeatedConversation.CampaignStep = Math.Max(0, campaignStep);
                    repeatedConversation.RoundId = CleanText(roundId, 200);
                    repeatedConversation.Sequence = sequence;
                    repeatedConversation.UpdatedUtc = DateTime.UtcNow.ToString("O");
                    repeatedConversation.OccurrenceCount = Math.Max(1, repeatedConversation.OccurrenceCount) + 1;
                    repeatedConversation.Evidence = evidence.Clone();
                    // The canonical duplicate represents the newest occurrence.
                    // Keep its optional occurrence token and reply lineage aligned
                    // with that occurrence without forcing a re-embedding.
                    repeatedConversation.Dialogue = dialogue.Clone();
                    conversationDuplicateMerges++;
                    canonicalMemoryChanged = true;
                    continue;
                }
            }

            bool duplicate = Memories.Any(m =>
                m.OwnerId == owner.Id && m.Status == "active" && m.CampaignStep == campaignStep &&
                m.EventType == eventType && string.Equals(m.Summary, summary, StringComparison.Ordinal));
            if (duplicate) { continue; }

            string memoryId = "mem_" + Guid.NewGuid().ToString("N");
            Memories.Add(new MemoryRecord
            {
                Id = memoryId,
                EventId = eventId,
                OwnerId = owner.Id,
                OwnerName = owner.Name,
                Kind = kind,
                EventType = eventType,
                Summary = summary,
                EmbeddingText = BuildEmbeddingText(summary, eventType, tags),
                Tags = tags.ToList(),
                EntityIds = entityIds.ToList(),
                Evidence = evidence.Clone(),
                Provenance = provenance,
                Confidence = Math.Clamp(confidence, 0.0, 1.0),
                Importance = Math.Clamp(importance, 0.0, 1.0),
                Pinned = pinned,
                CampaignStep = Math.Max(0, campaignStep),
                RoundId = CleanText(roundId, 200),
                Sequence = sequence,
                Status = "pending_embedding",
                CreatedUtc = DateTime.UtcNow.ToString("O"),
                UpdatedUtc = DateTime.UtcNow.ToString("O"),
                Revision = 1,
                OccurrenceCount = eventType is "conversation" or "autonomous_conversation" ? 1 : 0,
                Dialogue = dialogue?.Clone(),
                Interaction = interaction?.Clone()
            });
            memoryIds.Add(memoryId);
            canonicalMemoryChanged = true;
        }

        var eventRecord = new EventRecord
        {
            SchemaVersion = SchemaVersion,
            Id = eventId,
            Sequence = sequence,
            EventType = eventType,
            Summary = summary,
            OwnerIds = ownerList.Select(o => o.Id).ToList(),
            EntityIds = entityIds.ToList(),
            Tags = tags.ToList(),
            Provenance = provenance,
            Confidence = Math.Clamp(confidence, 0.0, 1.0),
            Importance = Math.Clamp(importance, 0.0, 1.0),
            CampaignStep = Math.Max(0, campaignStep),
            RoundId = CleanText(roundId, 200),
            CreatedUtc = DateTime.UtcNow.ToString("O"),
            Evidence = evidence.Clone(),
            Dialogue = dialogue?.Clone(),
            Interaction = interaction?.Clone()
        };
        QueueEventAppendLocked(eventRecord);

        if (memoryIds.Count > 0)
        {
            MemoryRecord first = Memories.First(m => m.Id == memoryIds[0]);
            EmbeddingJobs.Add(new EmbeddingJob
            {
                Id = "job_" + Guid.NewGuid().ToString("N"),
                MemoryIds = memoryIds,
                MemoryRevisions = memoryIds.ToDictionary(id => id, id => Memories.First(m => m.Id == id).Revision),
                EmbeddingText = first.EmbeddingText,
                Model = embeddingModel,
                Status = "pending",
                CreatedUtc = DateTime.UtcNow.ToString("O")
            });
            PruneAllOwnersLocked();
            QueueJobsSnapshotLocked();
        }
        if (canonicalMemoryChanged) { QueueStoreSnapshotLocked(); }
        Log(
            $"event queued id={eventId} type={eventType} owners={ownerList.Count} " +
            $"memories={memoryIds.Count} merged={canonicalMemoryChanged && memoryIds.Count == 0}");
        return eventId;
    }

    private static string BuildOrderSummary(MemoryRecord memory, string requesterNameOverride = "")
    {
        ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
        string requester = !string.IsNullOrWhiteSpace(requesterNameOverride)
            ? CleanText(requesterNameOverride, 160)
            : activity.Origin.RequesterName;
        string target = string.IsNullOrWhiteSpace(activity.Target)
            ? string.Empty
            : " involving " + activity.Target;
        string origin = activity.Origin.Kind switch
        {
            "player_instruction" when !string.IsNullOrWhiteSpace(requester) =>
                " after " + requester + " asked you to do it",
            "vanilla_assignment" => " as part of your assigned crew duty",
            "autonomous_duty" => " as part of your normal duties",
            "composite" => " as part of a larger requested task",
            _ => string.Empty
        };
        string phase = activity.Phase == "active"
            ? " You are still engaged in this activity."
            : " The activity ended" +
                (string.IsNullOrWhiteSpace(activity.EndReason)
                    ? "."
                    : " because of " + activity.EndReason.Replace('_', ' ') + ".");
        string observations = string.Join(" ", activity.Observations
            .OrderByDescending(observation => observation.Sequence)
            .Take(3)
            .OrderBy(observation => observation.Sequence)
            .Select(observation =>
                observation.Text + (observation.Occurrences > 1
                    ? $" (observed {observation.Occurrences} times)."
                    : observation.Text.EndsWith(".", StringComparison.Ordinal) ? string.Empty : ".")));
        string observationBlock = string.IsNullOrWhiteSpace(observations)
            ? string.Empty
            : " Recorded details: " + observations;
        string result = activity.Result == null
            ? string.Empty
            : $" Recorded result ({activity.Result.Classification}): {activity.Result.Summary}" +
                (activity.Result.Summary.EndsWith(".", StringComparison.Ordinal) ? string.Empty : ".");
        return CleanText(
            $"During the mission, you spent time on {activity.Kind}{target}{origin}.{phase}{observationBlock}{result}",
            2400);
    }

    private static void QueueLatestEmbeddingLocked(MemoryRecord memory)
    {
        foreach (EmbeddingJob job in EmbeddingJobs.Where(j => j.Status != "processing").ToList())
        {
            job.MemoryIds.Remove(memory.Id);
            job.MemoryRevisions.Remove(memory.Id);
        }
        EmbeddingJobs.RemoveAll(j => j.MemoryIds.Count == 0);

        memory.EmbeddingText = BuildEmbeddingText(memory.Summary, memory.EventType, memory.Tags);
        memory.EmbeddingModel = string.Empty;
        memory.VectorDimensions = 0;
        memory.VectorBase64 = string.Empty;
        memory.VectorCache = null;
        memory.Status = "pending_embedding";
        EmbeddingJobs.Add(new EmbeddingJob
        {
            Id = "job_" + Guid.NewGuid().ToString("N"),
            MemoryIds = new List<string> { memory.Id },
            MemoryRevisions = new Dictionary<string, int> { [memory.Id] = memory.Revision },
            EmbeddingText = memory.EmbeddingText,
            Model = embeddingModel,
            Status = "pending",
            CreatedUtc = DateTime.UtcNow.ToString("O")
        });
    }

    private static void DeferEmbeddingUntilOrderResolutionLocked(MemoryRecord memory)
    {
        RemoveMemoryIdsFromJobsLocked(new HashSet<string>(StringComparer.Ordinal) { memory.Id });
        memory.EmbeddingText = string.Empty;
        memory.EmbeddingModel = string.Empty;
        memory.VectorDimensions = 0;
        memory.VectorBase64 = string.Empty;
        memory.VectorCache = null;
        // Pending records are excluded from retrieval. FinishOrderMemory replaces
        // this state with the one and only embedding job for the terminal outcome.
        memory.Status = "pending_embedding";
    }

    private static void RemoveMemoryIdsFromJobsLocked(HashSet<string> removedIds)
    {
        if (removedIds.Count == 0) { return; }
        foreach (EmbeddingJob job in EmbeddingJobs)
        {
            job.MemoryIds.RemoveAll(removedIds.Contains);
            foreach (string id in removedIds) { job.MemoryRevisions.Remove(id); }
        }
        EmbeddingJobs.RemoveAll(j => j.MemoryIds.Count == 0);
    }

    private static RankedMemory RankMemory(
        MemoryRecord memory,
        string phraseQueryText,
        HashSet<string> queryTokens,
        IReadOnlyDictionary<string, double> queryTokenWeights,
        HashSet<string> memoryTokens,
        float[] queryVector,
        int currentStep,
        RetrievalContext context)
    {
        string searchable = BuildMemorySearchText(memory, context);
        List<string> matchedLexicalTokens = queryTokens
            .Where(memoryTokens.Contains)
            .OrderBy(token => token, StringComparer.Ordinal)
            .ToList();
        double totalQueryTokenWeight = queryTokens.Sum(token =>
            queryTokenWeights.TryGetValue(token, out double weight) ? weight : 1.0);
        double matchedQueryTokenWeight = matchedLexicalTokens.Sum(token =>
            queryTokenWeights.TryGetValue(token, out double weight) ? weight : 1.0);
        double lexical = totalQueryTokenWeight > 0.0
            ? matchedQueryTokenWeight / totalQueryTokenWeight
            : 0.0;
        string normalizedQuery = NormalizePhraseForComparison(phraseQueryText);
        bool exactQueryMatch = normalizedQuery.Length >= 3 &&
            NormalizePhraseForComparison(searchable).Contains(normalizedQuery, StringComparison.Ordinal);
        if (exactQueryMatch)
        {
            lexical = Math.Max(lexical, 1.0);
        }

        double semantic = 0.0;
        if (queryVector.Length > 0 && memory.VectorDimensions == queryVector.Length &&
            string.Equals(memory.EmbeddingModel, embeddingModel, StringComparison.Ordinal))
        {
            float[] vector = DecodeVector(memory);
            semantic = Math.Clamp(Cosine(vector, queryVector), 0.0, 1.0);
        }

        int age = Math.Max(0, currentStep - memory.CampaignStep);
        double halfLife = memory.Pinned ? 100000.0 : memory.EventType == "conversation" ? 6.0 : 15.0;
        double recency = Math.Pow(2.0, -age / halfLife);
        var ranked = new RankedMemory(memory)
        {
            Semantic = semantic,
            Lexical = lexical,
            MemoryTokens = memoryTokens,
            MatchedLexicalTokens = matchedLexicalTokens,
            ExactQueryMatch = exactQueryMatch,
            Importance = memory.Importance * 0.10,
            Recency = recency * 0.05
        };
        if (semantic < 0.18 && lexical <= 0.0)
        {
            ranked.RejectionReason = "no_semantic_or_lexical_relevance";
            return ranked;
        }

        ranked.EntityBonus = MemoryMatchesSpeakerTarget(memory, context) ? 0.10 : 0.0;
        ranked.SpeakerBonus = MemoryInvolvesSpeaker(memory, context) ? 0.08 : 0.0;
        ranked.SubmarineBonus = MemoryMatchesSubmarine(memory, context) ? 0.04 : 0.0;
        ranked.HullBonus = MemoryMatchesHull(memory, context) ? 0.03 : 0.0;
        ranked.BiomeMissionBonus = MemoryMatchesBiomeOrMission(memory, context) ? 0.03 : 0.0;
        ranked.CommitmentBonus = 0.0;
        if (IsActivityMemory(memory) &&
            ActivityPhase(memory) == "ended" &&
            (semantic >= ConcreteSubjectSemanticThreshold || lexical >= 0.25))
        {
            // A bounded relevance bonus protects a directly matching activity,
            // not a supposed unresolved obligation or required outcome.
            ranked.OrderOutcomeBonus = 0.08;
        }
        if (memory.Pinned && (semantic >= 0.25 || lexical > 0.0)) { ranked.PinnedBonus = 0.05; }
        ranked.Score = Math.Clamp(
            semantic * 0.60 +
            lexical * 0.25 +
            ranked.Importance +
            ranked.Recency +
            ranked.EntityBonus +
            ranked.SpeakerBonus +
            ranked.SubmarineBonus +
            ranked.HullBonus +
            ranked.BiomeMissionBonus +
            ranked.CommitmentBonus +
            ranked.OrderOutcomeBonus +
            ranked.PinnedBonus,
            0.0,
            1.5);
        return ranked;
    }

    private static CombatProfile GetOrCreateCombatProfileLocked(string ownerId, string ownerName)
    {
        ownerId = CleanId(ownerId);
        if (!CombatProfiles.TryGetValue(ownerId, out CombatProfile? profile))
        {
            profile = new CombatProfile { OwnerId = ownerId, OwnerName = CleanText(ownerName, 160) };
            CombatProfiles[ownerId] = profile;
        }
        else if (!string.IsNullOrWhiteSpace(ownerName))
        {
            profile.OwnerName = CleanText(ownerName, 160);
        }
        profile.Normalize();
        return profile;
    }

    private static void IncrementCount(Dictionary<string, int> counts, string key)
    {
        key = CleanText(key, 200);
        if (string.IsNullOrWhiteSpace(key)) { return; }
        counts[key] = counts.TryGetValue(key, out int current) ? current + 1 : 1;
    }

    private static void TrackCombatEventLocked(List<string> recentIds, List<string> significantIds, CombatKillEvent combatEvent)
    {
        recentIds.RemoveAll(id => id == combatEvent.Id);
        recentIds.Add(combatEvent.Id);
        significantIds.RemoveAll(id => id == combatEvent.Id);
        significantIds.Add(combatEvent.Id);
        TrimSignificantCombatIdsLocked(significantIds);
    }

    private static void TrimSignificantCombatIdsLocked(List<string> ids)
    {
        List<CombatKillEvent> candidates = ids
            .Distinct(StringComparer.Ordinal)
            .Select(id => CombatEvents.FirstOrDefault(e => e.Id == id))
            .Where(e => e != null)
            .Cast<CombatKillEvent>()
            .ToList();
        double strongestScore = candidates.Count == 0 ? 0.0 : candidates.Max(e => e.Significance);
        List<string> retained = candidates
            .Where(e => strongestScore <= 0.0 || e.Significance >= strongestScore * 0.5)
            .OrderByDescending(e => e.Significance)
            .ThenByDescending(e => e.Sequence)
            .Take(MaxSignificantCombatEventsPerPerspective)
            .Select(e => e.Id)
            .ToList();
        ids.Clear();
        ids.AddRange(retained);
    }

    private static bool TrimRecentCombatIdsLocked(List<string> ids, int currentCampaignStep)
    {
        string before = string.Join("\u001f", ids);
        int oldestDetailedStep = Math.Max(0, currentCampaignStep - DetailedCombatRetentionSteps);
        List<string> retained = ids
            .Distinct(StringComparer.Ordinal)
            .Select(id => CombatEvents.FirstOrDefault(e => e.Id == id))
            .Where(e => e != null && e.CampaignStep >= oldestDetailedStep)
            .Cast<CombatKillEvent>()
            .OrderByDescending(e => e.Sequence)
            .Take(MaxRecentCombatEventsPerPerspective)
            .OrderBy(e => e.Sequence)
            .Select(e => e.Id)
            .ToList();
        ids.Clear();
        ids.AddRange(retained);
        return before != string.Join("\u001f", ids);
    }

    private static bool CompactCombatLocked(int currentCampaignStep)
    {
        bool changed = false;
        foreach (CombatProfile profile in CombatProfiles.Values)
        {
            profile.Normalize();
            changed |= TrimRecentCombatIdsLocked(profile.RecentPersonalEventIds, currentCampaignStep);
            changed |= TrimRecentCombatIdsLocked(profile.RecentWitnessedEventIds, currentCampaignStep);

            string personalBefore = string.Join("\u001f", profile.SignificantPersonalEventIds);
            TrimSignificantCombatIdsLocked(profile.SignificantPersonalEventIds);
            changed |= personalBefore != string.Join("\u001f", profile.SignificantPersonalEventIds);

            string witnessedBefore = string.Join("\u001f", profile.SignificantWitnessedEventIds);
            TrimSignificantCombatIdsLocked(profile.SignificantWitnessedEventIds);
            changed |= witnessedBefore != string.Join("\u001f", profile.SignificantWitnessedEventIds);
        }

        HashSet<string> retainedEventIds = CombatProfiles.Values
            .SelectMany(profile => profile.RecentPersonalEventIds
                .Concat(profile.RecentWitnessedEventIds)
                .Concat(profile.SignificantPersonalEventIds)
                .Concat(profile.SignificantWitnessedEventIds))
            .ToHashSet(StringComparer.Ordinal);
        int removed = CombatEvents.RemoveAll(e => !retainedEventIds.Contains(e.Id));
        if (removed > 0)
        {
            changed = true;
            Log($"compacted detailed combat events={removed} retained={CombatEvents.Count}");
        }
        return changed;
    }

    private static List<CombatKillEvent> GetStrongestCombatEventsLocked(IEnumerable<string> ids, int limit)
    {
        HashSet<string> wanted = ids.ToHashSet(StringComparer.Ordinal);
        return CombatEvents
            .Where(e => wanted.Contains(e.Id))
            .OrderByDescending(e => e.Significance)
            .ThenByDescending(e => e.Sequence)
            .Take(Math.Max(0, limit))
            .ToList();
    }

    private static string BuildCombatPromptLocked(string ownerId, string queryText, int currentCampaignStep)
    {
        if (!CombatProfiles.TryGetValue(ownerId, out CombatProfile? profile) ||
            profile.TotalKills <= 0 && profile.WitnessedKills <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder("\n\n[COMBAT RECORD] This is authoritative game telemetry.");
        if (profile.TotalKills > 0)
        {
            builder.Append("\n- Your confirmed personal kills: ").Append(profile.TotalKills).Append('.');
            string speciesCounts = FormatCombatCounts(profile.KillsBySpecies, profile.SpeciesDisplayNames, 5);
            if (!string.IsNullOrWhiteSpace(speciesCounts)) { builder.Append(" Breakdown: ").Append(speciesCounts).Append('.'); }
        }

        List<CombatKillEvent> personalLandmarks = GetStrongestCombatEventsLocked(profile.SignificantPersonalEventIds, 2);
        if (personalLandmarks.Count > 0)
        {
            builder.Append("\n- Your strongest significant kill: ")
                .Append(BuildCombatEventSummary(personalLandmarks[0], firstPerson: true, currentCampaignStep));
            if (personalLandmarks.Count > 1)
            {
                builder.Append("\n- Another significant kill: ")
                    .Append(BuildCombatEventSummary(personalLandmarks[1], firstPerson: true, currentCampaignStep));
            }
        }

        List<CombatKillEvent> witnessedLandmarks = GetStrongestCombatEventsLocked(profile.SignificantWitnessedEventIds, 2);
        if (witnessedLandmarks.Count > 0)
        {
            builder.Append("\n- Strongest significant kill you witnessed: ")
                .Append(BuildCombatEventSummary(witnessedLandmarks[0], firstPerson: false, currentCampaignStep));
            if (witnessedLandmarks.Count > 1)
            {
                builder.Append("\n- Another significant kill you witnessed: ")
                    .Append(BuildCombatEventSummary(witnessedLandmarks[1], firstPerson: false, currentCampaignStep));
            }
        }

        HashSet<string> queryTokens = Tokenize(queryText);
        if (queryTokens.Count > 0)
        {
            var excluded = new HashSet<string>(StringComparer.Ordinal);
            excluded.UnionWith(personalLandmarks.Select(e => e.Id));
            excluded.UnionWith(witnessedLandmarks.Select(e => e.Id));
            var recentKnownIds = profile.RecentPersonalEventIds.Concat(profile.RecentWitnessedEventIds).ToHashSet(StringComparer.Ordinal);
            List<CombatKillEvent> relevant = CombatEvents
                .Where(e => recentKnownIds.Contains(e.Id) && !excluded.Contains(e.Id))
                .Select(e => new
                {
                    Event = e,
                    EventTokens = BuildCombatEventSearchTokens(e, ownerId)
                })
                .Select(x => new { x.Event, Matches = queryTokens.Count(x.EventTokens.Contains) })
                .Where(x => x.Matches > 0)
                .GroupBy(x => x.Event.KillerOwnerId + "\u001f" + x.Event.VictimSpecies + "\u001f" +
                    x.Event.WeaponIdentifier + "\u001f" + x.Event.Method + "\u001f" + x.Event.CampaignStep,
                    StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(x => x.Matches)
                    .ThenByDescending(x => x.Event.Sequence).First())
                .OrderByDescending(x => x.Matches)
                .ThenByDescending(x => x.Event.Sequence)
                .Take(2)
                .Select(x => x.Event)
                .ToList();
            if (relevant.Count > 0)
            {
                string summaries = string.Join("; ", relevant.Select(combatEvent =>
                    BuildCombatEventSummary(combatEvent, combatEvent.KillerOwnerId == ownerId, currentCampaignStep)
                        .TrimEnd('.')));
                builder.Append("\n- Relevant recent kills: ").Append(summaries).Append('.');
            }
        }

        builder.Append("\n[COMBAT RECORD RULES] You may naturally boast about your own kills when relevant. Never claim a witnessed kill as your own. Do not invent combat details beyond this record.");
        return builder.ToString();
    }

    private static string FormatCombatCounts(Dictionary<string, int> counts, Dictionary<string, string> displayNames, int limit)
    {
        return string.Join(", ", counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(pair => pair.Value + " " + BestiaryCatalogIndex.ResolveDisplayName(
                pair.Key,
                displayNames.TryGetValue(pair.Key, out string? displayName) ? displayName : pair.Key)));
    }

    private static HashSet<string> BuildCombatEventSearchTokens(CombatKillEvent combatEvent, string ownerId)
    {
        string text = ResolveCombatVictimName(combatEvent) + " " + combatEvent.VictimName + " " +
            combatEvent.VictimSpecies + " " + combatEvent.WeaponName + " " + combatEvent.WeaponIdentifier;
        if (combatEvent.KillerOwnerId != ownerId) { text += " " + combatEvent.KillerName; }
        return Tokenize(text);
    }

    private static string ResolveCombatVictimName(CombatKillEvent combatEvent) =>
        BestiaryCatalogIndex.ResolveDisplayName(combatEvent.VictimSpecies, combatEvent.VictimName);

    private static string BuildCombatEventSummary(CombatKillEvent combatEvent, bool firstPerson, int currentCampaignStep)
    {
        string subject = firstPerson ? "You" : combatEvent.KillerName;
        string weapon = combatEvent.WeaponIdentifier == "unarmed" ||
            string.Equals(combatEvent.WeaponName, "unarmed", StringComparison.OrdinalIgnoreCase)
                ? "without a weapon"
                : combatEvent.Method == "turret"
                    ? "using the " + combatEvent.WeaponName + " turret"
                    : "with " + combatEvent.WeaponName;
        int age = Math.Max(0, currentCampaignStep - combatEvent.CampaignStep);
        string when = age == 0 ? "during this expedition" : age == 1 ? "one expedition ago" : age + " expeditions ago";
        return CleanText($"{subject} killed {ResolveCombatVictimName(combatEvent)} {weapon} {when}.", 600);
    }

    private static void PruneAllOwnersLocked()
    {
        foreach (string ownerId in Memories.Select(m => m.OwnerId).Distinct().ToList())
        {
            List<MemoryRecord> ownerMemories = Memories.Where(m => m.OwnerId == ownerId).ToList();
            int excess = ownerMemories.Count - MaxMemoriesPerOwner;
            if (excess <= 0) { continue; }
            HashSet<string> remove = ownerMemories
                .Where(m => !m.Pinned && (m.Status == "active" || m.Status == "pending_embedding"))
                .OrderBy(m => m.Importance)
                .ThenBy(m => m.CampaignStep)
                .Take(excess)
                .Select(m => m.Id)
                .ToHashSet();
            Memories.RemoveAll(m => remove.Contains(m.Id));
            RemoveMemoryIdsFromJobsLocked(remove);
        }
    }

    private static bool SanitizeOrderMemoriesLocked()
    {
        var remove = Memories
            .Where(m => m.EventType == "order_assigned")
            .Select(m => m.Id)
            .ToHashSet();
        bool changed = remove.Count > 0;
        if (changed)
        {
            Memories.RemoveAll(m => remove.Contains(m.Id));
            RemoveMemoryIdsFromJobsLocked(remove);
        }

        foreach (MemoryRecord memory in Memories.Where(IsActivityMemory).ToList())
        {
            bool legacy = memory.EventType == "order_lifecycle" || memory.Activity == null;
            ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
            bool closedOnLoad = activity.Phase == "active";
            if (closedOnLoad)
            {
                activity.Phase = "ended";
                activity.EndReason = "session_reloaded";
                activity.EndedSequence = Math.Max(activity.StartedSequence, memory.Sequence);
                activity.EndLocation = memory.Evidence?.Location?.Clone() ?? new LocationSnapshot();
                memory.OrderState = "resolved";
            }
            memory.Evidence ??= new EvidenceMetadata();
            memory.Evidence.Normalize();
            memory.Evidence.OutcomeCode = activity.Result?.Classification ?? "none";
            if (legacy || closedOnLoad || memory.Summary.Contains("gave you a", StringComparison.OrdinalIgnoreCase) ||
                memory.Summary.Contains("recorded outcome", StringComparison.OrdinalIgnoreCase))
            {
                memory.UpdatedUtc = DateTime.UtcNow.ToString("O");
                memory.Revision = Math.Max(0, memory.Revision) + 1;
                memory.Summary = BuildOrderSummary(memory);
                QueueLatestEmbeddingLocked(memory);
                changed = true;
            }
        }
        return changed;
    }

    private static bool EnsureCurrentStoreGenerationLocked()
    {
        if (string.IsNullOrWhiteSpace(storeDirectory) || string.IsNullOrWhiteSpace(storeGenerationFile))
        {
            Fail("storage generation check failed because the MemoryV2 path is unavailable");
            return false;
        }

        if (!File.Exists(storeGenerationFile))
        {
            ResetStoreGenerationLocked();
            return true;
        }

        try
        {
            string contents = File.ReadAllText(storeGenerationFile);
            StoreGenerationFile? marker = JsonSerializer.Deserialize<StoreGenerationFile>(contents, JsonOptions);
            if (marker == null || marker.SchemaVersion <= 0 || string.IsNullOrWhiteSpace(marker.GenerationId))
            {
                throw new JsonException("generation marker is incomplete");
            }
            if (marker.SchemaVersion > SchemaVersion)
            {
                Fail($"storage generation schema {marker.SchemaVersion} is newer than supported schema {SchemaVersion}; existing files were preserved");
                return false;
            }
            if (marker.SchemaVersion != SchemaVersion ||
                !string.Equals(marker.GenerationId, StoreGenerationId, StringComparison.Ordinal))
            {
                Fail($"storage generation '{marker.GenerationId}' is not recognized by this build; existing files were preserved");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Fail("storage generation marker could not be verified; existing files were preserved: " + ex.Message);
            return false;
        }
    }

    private static void ResetStoreGenerationLocked()
    {
        string resolvedDirectory = Path.GetFullPath(storeDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!string.Equals(Path.GetFileName(resolvedDirectory), "MemoryV2", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("refusing to reset a directory that is not named MemoryV2");
        }

        Directory.CreateDirectory(resolvedDirectory);
        string[] generationFiles =
        {
            memoryFile,
            jobsFile,
            eventsFile,
            combatFile,
            crewProfilesFile,
            conversationSessionsFile,
            storeGenerationFile
        };
        bool discardedExistingData = generationFiles.Any(File.Exists);
        foreach (string path in generationFiles)
        {
            string resolvedPath = Path.GetFullPath(path);
            if (!string.Equals(Path.GetDirectoryName(resolvedPath), resolvedDirectory, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("refusing to reset a memory file outside the active MemoryV2 directory");
            }
            File.Delete(resolvedPath);
            File.Delete(resolvedPath + ".tmp");
        }

        // The marker is written last. If the process stops during the reset, its
        // absence makes the next Configure repeat the whole reset instead of
        // loading a mixture of old and new component files.
        WriteAtomic(memoryFile, JsonSerializer.Serialize(new MemoryStoreFile
        {
            SchemaVersion = SchemaVersion,
            NextSequence = 1,
            Memories = new List<MemoryRecord>()
        }, JsonOptions));
        WriteAtomic(jobsFile, JsonSerializer.Serialize(new JobStoreFile
        {
            SchemaVersion = SchemaVersion,
            Jobs = new List<EmbeddingJob>()
        }, JsonOptions));
        WriteAtomic(combatFile, JsonSerializer.Serialize(new CombatStoreFile
        {
            SchemaVersion = SchemaVersion,
            NextSequence = 1,
            Events = new List<CombatKillEvent>(),
            Profiles = new List<CombatProfile>()
        }, JsonOptions));
        WriteAtomic(crewProfilesFile, JsonSerializer.Serialize(new CrewProfileStoreFile
        {
            SchemaVersion = CrewProfileSchemaVersion,
            NextSequence = 1,
            Events = new List<CrewInteractionEvent>(),
            Profiles = new List<CrewProfile>()
        }, JsonOptions));
        WriteAtomic(conversationSessionsFile, JsonSerializer.Serialize(new ConversationSessionStoreFile
        {
            SchemaVersion = ConversationSessionSchemaVersion,
            NextSequence = 1,
            Sessions = new List<ConversationSession>()
        }, JsonOptions));
        WriteAtomic(eventsFile, string.Empty);
        WriteAtomic(storeGenerationFile, JsonSerializer.Serialize(new StoreGenerationFile
        {
            SchemaVersion = SchemaVersion,
            GenerationId = StoreGenerationId
        }, JsonOptions));

        string action = discardedExistingData ? "discarded the previous unmarked memory generation" : "initialized a fresh memory generation";
        LuaCsLogger.LogMessage($"[AI_NPC MemoryV2] {action}; all stores now use schema v{SchemaVersion}.");
    }

    private static void NormalizeLoadedMemoryEvidence(MemoryRecord memory)
    {
        memory.Tags ??= new List<string>();
        memory.EntityIds ??= new List<string>();
        memory.Evidence ??= new EvidenceMetadata();
        memory.Evidence.Normalize();
        if (memory.Dialogue != null)
        {
            memory.Dialogue.Normalize();
            if (memory.Dialogue.Exchanges.Count == 0) { memory.Dialogue = null; }
        }
        if (memory.Interaction != null)
        {
            memory.Interaction.Normalize();
            if (memory.Interaction.Utterances.Count == 0) { memory.Interaction = null; }
        }

        string defaultStatus = DefaultEpistemicStatus(memory.EventType, memory.Provenance);
        string defaultPerception = DefaultPerception(memory.EventType);
        if (memory.Evidence.EpistemicStatus == "unspecified")
        {
            memory.Evidence.EpistemicStatus = defaultStatus;
        }
        if (memory.Evidence.Perception == "unspecified")
        {
            memory.Evidence.Perception = defaultPerception;
        }

        if (memory.EventType == "order_lifecycle" || memory.EventType == "activity_episode")
        {
            EnsureActivityEpisodeLocked(memory);
        }

        if (memory.Evidence.SubjectIds.Count == 0 && memory.EventType == "conversation")
        {
            memory.Evidence.SubjectIds = NormalizeEvidenceIds(memory.EntityIds);
        }
        if (memory.Evidence.SubjectIds.Count == 0 && IsActivityMemory(memory))
        {
            memory.Evidence.SubjectIds = NormalizeEvidenceIds(new[] { memory.OwnerId });
        }
    }

    private static void LoadLocked()
    {
        ClearLoadedStateLocked();

        memoryStoreWritable = TryReadStoreLocked(
            memoryFile, SchemaVersion, "memory", out MemoryStoreFile? memoryStore, out _);
        if (memoryStoreWritable && memoryStore != null)
        {
            try
            {
                List<MemoryRecord> loadedMemories = (memoryStore.Memories ?? new List<MemoryRecord>())
                    .Where(memory => memory != null)
                    .ToList();
                foreach (MemoryRecord memory in loadedMemories)
                {
                    if (memory.Revision <= 0) { memory.Revision = 1; }
                    if (string.IsNullOrWhiteSpace(memory.UpdatedUtc)) { memory.UpdatedUtc = memory.CreatedUtc; }
                    NormalizeLoadedMemoryEvidence(memory);
                }
                Memories.AddRange(loadedMemories);
                nextSequence = Math.Max(1, memoryStore.NextSequence);
                if (Memories.Count > 0) { nextSequence = Math.Max(nextSequence, Memories.Max(memory => memory.Sequence) + 1); }
            }
            catch (Exception ex)
            {
                Memories.Clear();
                memoryStoreWritable = false;
                Fail("memory store validation failed; writes disabled: " + ex.Message);
            }
        }

        jobsStoreWritable = TryReadStoreLocked(
            jobsFile, SchemaVersion, "embedding job", out JobStoreFile? jobStore, out _);
        if (!memoryStoreWritable)
        {
            jobsStoreWritable = false;
            Fail("embedding job writes disabled because the memory store is unavailable");
        }
        else if (jobsStoreWritable && jobStore != null)
        {
            try
            {
                List<EmbeddingJob> loadedJobs = (jobStore.Jobs ?? new List<EmbeddingJob>())
                    .Where(job => job != null)
                    .ToList();
                foreach (EmbeddingJob job in loadedJobs)
                {
                    job.MemoryIds ??= new List<string>();
                    job.MemoryRevisions ??= new Dictionary<string, int>();
                    if (job.Status == "processing") { job.Status = "pending"; }
                }
                EmbeddingJobs.AddRange(loadedJobs.Where(job => job.Status != "completed" && job.MemoryIds.Count > 0));
            }
            catch (Exception ex)
            {
                EmbeddingJobs.Clear();
                jobsStoreWritable = false;
                Fail("embedding job store validation failed; writes disabled: " + ex.Message);
            }
        }

        combatStoreWritable = TryReadStoreLocked(
            combatFile, SchemaVersion, "combat profile", out CombatStoreFile? combatStore, out _);
        if (combatStoreWritable && combatStore != null)
        {
            try
            {
                List<CombatKillEvent> loadedCombatEvents = (combatStore.Events ?? new List<CombatKillEvent>())
                    .Where(combatEvent => combatEvent != null)
                    .ToList();
                foreach (CombatKillEvent combatEvent in loadedCombatEvents)
                {
                    combatEvent.WitnessOwnerIds = (combatEvent.WitnessOwnerIds ?? new List<string>())
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                }
                CombatEvents.AddRange(loadedCombatEvents);
                foreach (CombatProfile profile in (combatStore.Profiles ?? new List<CombatProfile>()).Where(profile => profile != null))
                {
                    profile.Normalize();
                    if (!string.IsNullOrWhiteSpace(profile.OwnerId)) { CombatProfiles[profile.OwnerId] = profile; }
                }
                nextSequence = Math.Max(nextSequence, combatStore.NextSequence);
                if (CombatEvents.Count > 0) { nextSequence = Math.Max(nextSequence, CombatEvents.Max(combatEvent => combatEvent.Sequence) + 1); }
            }
            catch (Exception ex)
            {
                CombatEvents.Clear();
                CombatProfiles.Clear();
                combatStoreWritable = false;
                Fail("combat profile store validation failed; writes disabled: " + ex.Message);
            }
        }

        LoadCrewProfilesLocked();
        LoadConversationSessionsLocked();
        bool sanitizedOrders = memoryStoreWritable && SanitizeOrderMemoriesLocked();
        if (sanitizedOrders)
        {
            QueueStoreSnapshotLocked();
            QueueJobsSnapshotLocked();
            Log("sanitized loaded activity records and safely closed interrupted activity episodes");
        }
    }

    private static void ClearLoadedStateLocked()
    {
        Memories.Clear();
        EmbeddingJobs.Clear();
        Owners.Clear();
        ConversationBuffers.Clear();
        CombatEvents.Clear();
        CombatProfiles.Clear();
        ClearCrewProfilesLocked();
        ClearConversationSessionsLocked();
        conversationDuplicateMerges = 0;
        conversationRetrievalQueries = 0;
        conversationRetrievalCandidates = 0;
        conversationRetrievalSelections = 0;
        nextSequence = 1;
    }

    private static void InvalidateConfigurationLocked()
    {
        configured = false;
        storeGenerationAccepted = false;
        ClearLoadedStateLocked();
        episodeActive = false;
        ClearEpisodeStateLocked();
        memoryStoreWritable = false;
        jobsStoreWritable = false;
        combatStoreWritable = false;
        crewStoreWritable = false;
        conversationSessionsStoreWritable = false;
        storeDirectory = string.Empty;
        memoryFile = string.Empty;
        jobsFile = string.Empty;
        eventsFile = string.Empty;
        combatFile = string.Empty;
        crewProfilesFile = string.Empty;
        conversationSessionsFile = string.Empty;
        storeGenerationFile = string.Empty;
    }

    private static bool TryReadStoreLocked<T>(
        string path,
        int supportedSchema,
        string label,
        out T? store,
        out int loadedSchema)
        where T : class
    {
        store = null;
        loadedSchema = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { return true; }

        try
        {
            string contents = File.ReadAllText(path);
            using JsonDocument document = JsonDocument.Parse(contents);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("root value is not an object");
            }
            bool foundSchema = false;
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("SchemaVersion", StringComparison.OrdinalIgnoreCase) &&
                    property.Value.TryGetInt32(out int schema))
                {
                    loadedSchema = schema;
                    foundSchema = true;
                    break;
                }
            }
            if (!foundSchema || loadedSchema <= 0)
            {
                throw new JsonException("SchemaVersion is missing or invalid");
            }
            if (loadedSchema != supportedSchema)
            {
                string relation = loadedSchema > supportedSchema ? "newer" : "older";
                Fail($"{label} store schema {loadedSchema} is {relation} than required schema {supportedSchema}; writes disabled");
                return false;
            }
            store = JsonSerializer.Deserialize<T>(contents, JsonOptions);
            if (store == null) { throw new JsonException("deserialized store was null"); }
            return true;
        }
        catch (Exception ex)
        {
            Fail($"{label} store load failed; writes disabled: {ex.Message}");
            store = null;
            return false;
        }
    }

    private static void QueueStoreSnapshotLocked()
    {
        if (!memoryStoreWritable || string.IsNullOrWhiteSpace(memoryFile)) { return; }
        if (episodeActive)
        {
            episodeMemoryDirty = true;
            return;
        }
        string path = memoryFile;
        var snapshot = new MemoryStoreFile
        {
            SchemaVersion = SchemaVersion,
            NextSequence = nextSequence,
            Memories = Memories.Select(m => m.Clone()).ToList()
        };
        QueuePersistence(() => WriteAtomic(path, JsonSerializer.Serialize(snapshot, JsonOptions)));
    }

    private static void QueueJobsSnapshotLocked()
    {
        if (!jobsStoreWritable || string.IsNullOrWhiteSpace(jobsFile)) { return; }
        if (episodeActive)
        {
            episodeJobsDirty = true;
            return;
        }
        string path = jobsFile;
        var snapshot = new JobStoreFile
        {
            SchemaVersion = SchemaVersion,
            Jobs = EmbeddingJobs.Where(j => j.Status != "completed").Select(j => j.Clone()).ToList()
        };
        QueuePersistence(() => WriteAtomic(path, JsonSerializer.Serialize(snapshot, JsonOptions)));
    }

    private static void QueueCombatSnapshotLocked()
    {
        if (!combatStoreWritable || string.IsNullOrWhiteSpace(combatFile)) { return; }
        if (episodeActive)
        {
            episodeCombatDirty = true;
            return;
        }
        string path = combatFile;
        var snapshot = new CombatStoreFile
        {
            SchemaVersion = SchemaVersion,
            NextSequence = nextSequence,
            Events = CombatEvents.Select(e => e.Clone()).ToList(),
            Profiles = CombatProfiles.Values.Select(p => p.Clone()).ToList()
        };
        QueuePersistence(() => WriteAtomic(path, JsonSerializer.Serialize(snapshot, JsonOptions)));
    }

    private static void QueueEventAppendLocked(EventRecord eventRecord)
    {
        if (string.IsNullOrWhiteSpace(eventsFile)) { return; }
        string line = JsonSerializer.Serialize(eventRecord, JsonOptions);
        if (episodeActive)
        {
            EpisodeEventLines.Add(line);
            return;
        }
        QueueEventLinesAppendLocked(new[] { line });
    }

    private static void QueueEventLinesAppendLocked(IReadOnlyCollection<string> lines)
    {
        if (string.IsNullOrWhiteSpace(eventsFile) || lines.Count == 0) { return; }
        string path = eventsFile;
        string contents = string.Join(Environment.NewLine, lines) + Environment.NewLine;
        QueuePersistence(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, contents, Encoding.UTF8);
        });
    }

    private static void ClearEpisodeStateLocked()
    {
        episodeRoundId = string.Empty;
        episodeMemoryDirty = false;
        episodeJobsDirty = false;
        episodeCombatDirty = false;
        episodeCrewDirty = false;
        episodeConversationSessionsDirty = false;
        EpisodeEventLines.Clear();
    }

    private static void QueuePersistence(Action action)
    {
        lock (PersistenceSync)
        {
            persistenceTail = persistenceTail.ContinueWith(_ =>
            {
                try { action(); }
                catch (Exception ex) { Fail("persistence failed: " + ex.Message); }
            }, TaskScheduler.Default);
        }
    }

    private static bool FlushPersistence(int milliseconds)
    {
        Task task;
        lock (PersistenceSync) { task = persistenceTail; }
        try { return task.Wait(milliseconds); }
        catch { return false; }
    }

    private static void WriteAtomic(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, contents, Encoding.UTF8);
        File.Move(temp, path, true);
    }

    private static List<OwnerInfo> ParseOwners(string json)
    {
        var owners = new List<OwnerInfo>();
        try
        {
            using JsonDocument document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) { return owners; }
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                string id = CleanId(ReadString(item, "id"));
                if (string.IsNullOrWhiteSpace(id)) { continue; }
                owners.Add(new OwnerInfo
                {
                    Id = id,
                    Name = CleanText(ReadString(item, "name"), 160),
                    LegacyDirectory = ReadString(item, "directory")
                });
            }
        }
        catch { }
        return owners
            .GroupBy(owner => owner.Id, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToList();
    }

    private static List<string> ParseStringList(string json)
    {
        var result = new List<string>();
        try
        {
            using JsonDocument document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) { return result; }
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                string value = CleanText(item.ToString(), 200);
                if (!string.IsNullOrWhiteSpace(value) && !result.Contains(value)) { result.Add(value); }
            }
        }
        catch { }
        return result;
    }

    private static EvidenceMetadata ParseEvidence(
        string json,
        string defaultEpistemicStatus,
        string defaultPerception,
        string defaultOutcomeCode,
        IEnumerable<string>? defaultSubjectIds = null,
        IEnumerable<string>? defaultTargetIds = null)
    {
        EvidenceMetadata evidence = new();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                evidence = JsonSerializer.Deserialize<EvidenceMetadata>(json, JsonOptions) ?? new EvidenceMetadata();
            }
            catch (Exception ex)
            {
                if (debug && !evidenceParseFailureLogged)
                {
                    evidenceParseFailureLogged = true;
                    Log($"evidence parse failed type={ex.GetType().Name} message={ex.Message}");
                }
                evidence = new EvidenceMetadata();
            }
        }

        evidence.Normalize();
        if (evidence.EpistemicStatus == "unspecified")
        {
            evidence.EpistemicStatus = CleanId(defaultEpistemicStatus, "unspecified");
        }
        if (evidence.Perception == "unspecified")
        {
            evidence.Perception = CleanId(defaultPerception, "unspecified");
        }
        if (evidence.OutcomeCode == "none" && !string.IsNullOrWhiteSpace(defaultOutcomeCode))
        {
            evidence.OutcomeCode = NormalizeOutcomeCode(defaultOutcomeCode, "none");
        }
        if (evidence.SubjectIds.Count == 0 && defaultSubjectIds != null)
        {
            evidence.SubjectIds = NormalizeEvidenceIds(defaultSubjectIds);
        }
        if (evidence.TargetIds.Count == 0 && defaultTargetIds != null)
        {
            evidence.TargetIds = NormalizeEvidenceIds(defaultTargetIds);
        }
        return evidence;
    }

    private static EvidenceMetadata MergeOutcomeEvidence(EvidenceMetadata existing, EvidenceMetadata outcome)
    {
        existing ??= new EvidenceMetadata();
        outcome ??= new EvidenceMetadata();
        existing.Normalize();
        outcome.Normalize();
        return new EvidenceMetadata
        {
            EpistemicStatus = outcome.EpistemicStatus == "unspecified" ? existing.EpistemicStatus : outcome.EpistemicStatus,
            Perception = outcome.Perception == "unspecified" ? existing.Perception : outcome.Perception,
            OutcomeCode = outcome.OutcomeCode,
            SourceEventIds = existing.SourceEventIds.Concat(outcome.SourceEventIds).Distinct(StringComparer.Ordinal).ToList(),
            SubjectIds = outcome.SubjectIds.Count > 0 ? outcome.SubjectIds.ToList() : existing.SubjectIds.ToList(),
            TargetIds = outcome.TargetIds.Count > 0 ? outcome.TargetIds.ToList() : existing.TargetIds.ToList(),
            Location = outcome.Location.HasValue() ? outcome.Location.Clone() : existing.Location.Clone()
        };
    }

    private static List<string> NormalizeEvidenceIds(IEnumerable<string>? values)
    {
        return (values ?? Array.Empty<string>())
            .Select(value => CleanId(value))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string NormalizeOutcomeCode(string value, string fallback)
    {
        return CleanId(value, fallback);
    }

    private static string DefaultEpistemicStatus(string eventType, string provenance)
    {
        eventType = CleanId(eventType);
        provenance = CleanId(provenance);
        if (eventType is "conversation" or "autonomous_conversation") { return "recorded_dialogue"; }
        if (eventType == "legacy_import") { return "legacy_unknown"; }
        if (eventType == "combat_kill" || eventType == "crew_death" || provenance == "game_telemetry")
        {
            return "authoritative_telemetry";
        }
        if (eventType is "activity_episode" or "order_lifecycle") { return "observed_event"; }
        if (eventType == "manual_memory") { return "reported_claim"; }
        return "unspecified";
    }

    private static string DefaultPerception(string eventType)
    {
        eventType = CleanId(eventType);
        if (eventType is "conversation" or "autonomous_conversation") { return "direct_address"; }
        if (eventType == "combat_kill") { return "system_telemetry"; }
        if (eventType == "crew_death") { return "crew_shared"; }
        if (eventType is "activity_episode" or "order_lifecycle") { return "direct_participant"; }
        return "not_applicable";
    }

    private static float[] ParseVector(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            return ParseVector(document.RootElement);
        }
        catch { return Array.Empty<float>(); }
    }

    private static float[] ParseVector(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array) { return Array.Empty<float>(); }
        var values = new List<float>();
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (!item.TryGetSingle(out float value) || float.IsNaN(value) || float.IsInfinity(value)) { return Array.Empty<float>(); }
            values.Add(value);
        }
        return values.ToArray();
    }

    private static string EncodeVector(float[] vector)
    {
        if (vector == null || vector.Length == 0) { return string.Empty; }
        byte[] bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    private static float[] DecodeVector(MemoryRecord memory)
    {
        if (memory.VectorCache != null) { return memory.VectorCache; }
        try
        {
            byte[] bytes = Convert.FromBase64String(memory.VectorBase64 ?? string.Empty);
            if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0) { return Array.Empty<float>(); }
            float[] vector = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
            memory.VectorCache = vector;
            return vector;
        }
        catch { return Array.Empty<float>(); }
    }

    private static double Cosine(float[] left, float[] right)
    {
        if (left.Length == 0 || left.Length != right.Length) { return 0.0; }
        double dot = 0.0, leftNorm = 0.0, rightNorm = 0.0;
        for (int i = 0; i < left.Length; i++)
        {
            dot += left[i] * right[i];
            leftNorm += left[i] * left[i];
            rightNorm += right[i] * right[i];
        }
        double denominator = Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm);
        return denominator > 0.0 ? dot / denominator : 0.0;
    }

    private static List<string> TokenizeOrdered(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (char c in (text ?? string.Empty).ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
            }
            else if (current.Length > 0)
            {
                if (current.Length >= 2) { tokens.Add(current.ToString()); }
                current.Clear();
            }
        }
        if (current.Length >= 2) { tokens.Add(current.ToString()); }
        return tokens;
    }

    private static HashSet<string> Tokenize(string text) =>
        new(TokenizeOrdered(text), StringComparer.Ordinal);

    private static string BuildEmbeddingText(string summary, string eventType, IEnumerable<string> tags)
    {
        string tagText = string.Join(", ", tags.Where(t => !string.IsNullOrWhiteSpace(t)));
        return CleanText(eventType + ". " + summary + (tagText.Length > 0 ? " Tags: " + tagText + "." : string.Empty), 2600);
    }

    private static string ConversationKey(string ownerId, string speakerId) => ownerId + "\u001f" + speakerId;

    private static string CleanId(string value, string fallback = "")
    {
        string cleaned = CleanText(value, 200).ToLowerInvariant().Replace(' ', '_');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    private static string CleanText(string value, int maxLength)
    {
        string cleaned = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        while (cleaned.Contains("  ", StringComparison.Ordinal)) { cleaned = cleaned.Replace("  ", " ", StringComparison.Ordinal); }
        return cleaned.Length <= maxLength ? cleaned : cleaned.Substring(0, maxLength);
    }

    private static string NormalizeForComparison(string value)
    {
        return string.Join(" ", Tokenize(value).OrderBy(t => t));
    }

    private static string NormalizePhraseForComparison(string value) =>
        string.Join(" ", TokenizeOrdered(value));

    private static string ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out JsonElement value)) { return string.Empty; }
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    private static void Log(string message)
    {
        if (debug) { LuaCsLogger.LogMessage("[AI_NPC MemoryV2/STEP] " + message); }
    }

    private static void Fail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC MemoryV2/FAIL] " + message);
    }

    private sealed class RankedMemory
    {
        public MemoryRecord Memory { get; }
        public double Score { get; set; }
        public double Semantic { get; set; }
        public double Lexical { get; set; }
        public HashSet<string> MemoryTokens { get; set; } = new(StringComparer.Ordinal);
        public List<string> MatchedLexicalTokens { get; set; } = new();
        public bool ExactQueryMatch { get; set; }
        public double FocusedLexicalCoverage { get; set; }
        public double Importance { get; set; }
        public double Recency { get; set; }
        public double EntityBonus { get; set; }
        public double SpeakerBonus { get; set; }
        public double SubmarineBonus { get; set; }
        public double HullBonus { get; set; }
        public double BiomeMissionBonus { get; set; }
        public double CommitmentBonus { get; set; }
        public double OrderOutcomeBonus { get; set; }
        public double PinnedBonus { get; set; }
        public bool Selected { get; set; }
        public string SelectionReason { get; set; } = string.Empty;
        public string RejectionReason { get; set; } = string.Empty;
        public string RenderedLine { get; set; } = string.Empty;
        public string RenderedDialogueContextLine { get; set; } = string.Empty;
        public RankedMemory(MemoryRecord memory) => Memory = memory;
    }

    private sealed class OwnerInfo
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string LegacyDirectory { get; set; } = string.Empty;
    }

    private sealed class EvidenceMetadata
    {
        public string EpistemicStatus { get; set; } = "unspecified";
        public string Perception { get; set; } = "unspecified";
        public string OutcomeCode { get; set; } = "none";
        public List<string> SourceEventIds { get; set; } = new();
        public List<string> SubjectIds { get; set; } = new();
        public List<string> TargetIds { get; set; } = new();
        public LocationSnapshot Location { get; set; } = new();

        public void Normalize()
        {
            EpistemicStatus = CleanId(EpistemicStatus, "unspecified");
            Perception = CleanId(Perception, "unspecified");
            OutcomeCode = NormalizeOutcomeCode(OutcomeCode, "none");
            SourceEventIds = NormalizeEvidenceIds(SourceEventIds);
            SubjectIds = NormalizeEvidenceIds(SubjectIds);
            TargetIds = NormalizeEvidenceIds(TargetIds);
            Location ??= new LocationSnapshot();
            Location.Normalize();
        }

        public EvidenceMetadata Clone()
        {
            Normalize();
            return new EvidenceMetadata
            {
                EpistemicStatus = EpistemicStatus,
                Perception = Perception,
                OutcomeCode = OutcomeCode,
                SourceEventIds = SourceEventIds.ToList(),
                SubjectIds = SubjectIds.ToList(),
                TargetIds = TargetIds.ToList(),
                Location = Location.Clone()
            };
        }
    }

    private sealed class LocationSnapshot
    {
        public string SubmarineId { get; set; } = string.Empty;
        public string SubmarineName { get; set; } = string.Empty;
        public string HullName { get; set; } = string.Empty;
        public string BiomeId { get; set; } = string.Empty;
        public string LevelSeed { get; set; } = string.Empty;
        public List<string> MissionIds { get; set; } = new();

        public void Normalize()
        {
            SubmarineId = CleanText(SubmarineId, 200);
            SubmarineName = CleanText(SubmarineName, 200);
            HullName = CleanText(HullName, 200);
            BiomeId = CleanText(BiomeId, 200);
            LevelSeed = CleanText(LevelSeed, 200);
            MissionIds = (MissionIds ?? new List<string>())
                .Select(id => CleanText(id, 200))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public bool HasValue() =>
            !string.IsNullOrWhiteSpace(SubmarineId) ||
            !string.IsNullOrWhiteSpace(SubmarineName) ||
            !string.IsNullOrWhiteSpace(HullName) ||
            !string.IsNullOrWhiteSpace(BiomeId) ||
            !string.IsNullOrWhiteSpace(LevelSeed) ||
            MissionIds.Count > 0;

        public LocationSnapshot Clone()
        {
            Normalize();
            return new LocationSnapshot
            {
                SubmarineId = SubmarineId,
                SubmarineName = SubmarineName,
                HullName = HullName,
                BiomeId = BiomeId,
                LevelSeed = LevelSeed,
                MissionIds = MissionIds.ToList()
            };
        }
    }

    private sealed class ConversationBuffer
    {
        public string OwnerId { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public int Revision { get; set; }
        public List<ConversationTurn> Turns { get; set; } = new();
        public EvidenceMetadata Evidence { get; set; } = new();
    }

    private sealed class ConversationTurn
    {
        public string PlayerText { get; set; } = string.Empty;
        public string ReplyText { get; set; } = string.Empty;
        public List<string> ReplySourceEventIds { get; set; } = new();
        public string OccurrenceToken { get; set; } = string.Empty;
    }

    private sealed class ConversationEvidence
    {
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public List<DialogueExchange> Exchanges { get; set; } = new();

        public void Normalize()
        {
            SpeakerId = CleanId(SpeakerId);
            SpeakerName = CleanText(SpeakerName, 160);
            Exchanges = (Exchanges ?? new List<DialogueExchange>())
                .Where(exchange => exchange != null)
                .Take(MaxConversationTurns)
                .ToList();
            foreach (DialogueExchange exchange in Exchanges) { exchange.Normalize(); }
            Exchanges.RemoveAll(exchange =>
                string.IsNullOrWhiteSpace(exchange.PlayerClaim) ||
                string.IsNullOrWhiteSpace(exchange.CharacterReply));
        }

        public ConversationEvidence Clone()
        {
            Normalize();
            return new ConversationEvidence
            {
                SpeakerId = SpeakerId,
                SpeakerName = SpeakerName,
                Exchanges = Exchanges.Select(exchange => exchange.Clone()).ToList()
            };
        }
    }

    private sealed class DialogueExchange
    {
        public string PlayerClaim { get; set; } = string.Empty;
        public string CharacterReply { get; set; } = string.Empty;
        public List<string> ReplySourceEventIds { get; set; } = new();
        // Optional for old-save compatibility. Structured sessions can carry
        // their stable exchange token into canonical dialogue memory.
        public string OccurrenceToken { get; set; } = string.Empty;

        public void Normalize()
        {
            PlayerClaim = CleanText(PlayerClaim, 600);
            CharacterReply = CleanText(CharacterReply, 600);
            ReplySourceEventIds = NormalizeEvidenceIds(ReplySourceEventIds);
            OccurrenceToken = CleanText(OccurrenceToken, 120);
        }

        public DialogueExchange Clone()
        {
            Normalize();
            return new DialogueExchange
            {
                PlayerClaim = PlayerClaim,
                CharacterReply = CharacterReply,
                ReplySourceEventIds = ReplySourceEventIds.ToList(),
                OccurrenceToken = OccurrenceToken
            };
        }
    }

    private sealed class CombatStoreFile
    {
        public int SchemaVersion { get; set; } = AIMemoryService.SchemaVersion;
        public long NextSequence { get; set; } = 1;
        public List<CombatKillEvent> Events { get; set; } = new();
        public List<CombatProfile> Profiles { get; set; } = new();
    }

    private sealed class CombatKillEvent
    {
        public string Id { get; set; } = string.Empty;
        public string DeathKey { get; set; } = string.Empty;
        public string KillerOwnerId { get; set; } = string.Empty;
        public string KillerName { get; set; } = string.Empty;
        public string VictimName { get; set; } = string.Empty;
        public string VictimSpecies { get; set; } = string.Empty;
        public string WeaponName { get; set; } = string.Empty;
        public string WeaponIdentifier { get; set; } = string.Empty;
        public string Method { get; set; } = "direct";
        public double VictimMaxVitality { get; set; }
        public double VictimCombatStrength { get; set; }
        public int CombatStrengthTier { get; set; } = 1;
        public double Significance { get; set; }
        public List<string> WitnessOwnerIds { get; set; } = new();
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public string CreatedUtc { get; set; } = string.Empty;

        public CombatKillEvent Clone()
        {
            return new CombatKillEvent
            {
                Id = Id,
                DeathKey = DeathKey,
                KillerOwnerId = KillerOwnerId,
                KillerName = KillerName,
                VictimName = VictimName,
                VictimSpecies = VictimSpecies,
                WeaponName = WeaponName,
                WeaponIdentifier = WeaponIdentifier,
                Method = Method,
                VictimMaxVitality = VictimMaxVitality,
                VictimCombatStrength = VictimCombatStrength,
                CombatStrengthTier = CombatStrengthTier,
                Significance = Significance,
                WitnessOwnerIds = WitnessOwnerIds.ToList(),
                CampaignStep = CampaignStep,
                RoundId = RoundId,
                Sequence = Sequence,
                CreatedUtc = CreatedUtc
            };
        }
    }

    private sealed class CombatProfile
    {
        public string OwnerId { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public int TotalKills { get; set; }
        public int WitnessedKills { get; set; }
        public Dictionary<string, int> KillsBySpecies { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> KillsByMethod { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> KillsByWeapon { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> WitnessedKillsBySpecies { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> WitnessedKillsByKiller { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> SpeciesDisplayNames { get; set; } = new(StringComparer.Ordinal);
        public List<string> RecentPersonalEventIds { get; set; } = new();
        public List<string> RecentWitnessedEventIds { get; set; } = new();
        public List<string> SignificantPersonalEventIds { get; set; } = new();
        public List<string> SignificantWitnessedEventIds { get; set; } = new();

        public void Normalize()
        {
            KillsBySpecies ??= new Dictionary<string, int>(StringComparer.Ordinal);
            KillsByMethod ??= new Dictionary<string, int>(StringComparer.Ordinal);
            KillsByWeapon ??= new Dictionary<string, int>(StringComparer.Ordinal);
            WitnessedKillsBySpecies ??= new Dictionary<string, int>(StringComparer.Ordinal);
            WitnessedKillsByKiller ??= new Dictionary<string, int>(StringComparer.Ordinal);
            SpeciesDisplayNames ??= new Dictionary<string, string>(StringComparer.Ordinal);
            RecentPersonalEventIds ??= new List<string>();
            RecentWitnessedEventIds ??= new List<string>();
            SignificantPersonalEventIds ??= new List<string>();
            SignificantWitnessedEventIds ??= new List<string>();
        }

        public CombatProfile Clone()
        {
            Normalize();
            return new CombatProfile
            {
                OwnerId = OwnerId,
                OwnerName = OwnerName,
                TotalKills = TotalKills,
                WitnessedKills = WitnessedKills,
                KillsBySpecies = new Dictionary<string, int>(KillsBySpecies, StringComparer.Ordinal),
                KillsByMethod = new Dictionary<string, int>(KillsByMethod, StringComparer.Ordinal),
                KillsByWeapon = new Dictionary<string, int>(KillsByWeapon, StringComparer.Ordinal),
                WitnessedKillsBySpecies = new Dictionary<string, int>(WitnessedKillsBySpecies, StringComparer.Ordinal),
                WitnessedKillsByKiller = new Dictionary<string, int>(WitnessedKillsByKiller, StringComparer.Ordinal),
                SpeciesDisplayNames = new Dictionary<string, string>(SpeciesDisplayNames, StringComparer.Ordinal),
                RecentPersonalEventIds = RecentPersonalEventIds.ToList(),
                RecentWitnessedEventIds = RecentWitnessedEventIds.ToList(),
                SignificantPersonalEventIds = SignificantPersonalEventIds.ToList(),
                SignificantWitnessedEventIds = SignificantWitnessedEventIds.ToList()
            };
        }
    }

    private sealed class StoreGenerationFile
    {
        public int SchemaVersion { get; set; } = AIMemoryService.SchemaVersion;
        public string GenerationId { get; set; } = StoreGenerationId;
    }

    private sealed class MemoryStoreFile
    {
        public int SchemaVersion { get; set; } = AIMemoryService.SchemaVersion;
        public long NextSequence { get; set; } = 1;
        public List<MemoryRecord> Memories { get; set; } = new();
    }

    private sealed class JobStoreFile
    {
        public int SchemaVersion { get; set; } = AIMemoryService.SchemaVersion;
        public List<EmbeddingJob> Jobs { get; set; } = new();
    }

    private sealed class EventRecord
    {
        public int SchemaVersion { get; set; } = AIMemoryService.SchemaVersion;
        public string Id { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public string EventType { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public List<string> OwnerIds { get; set; } = new();
        public List<string> EntityIds { get; set; } = new();
        public List<string> Tags { get; set; } = new();
        public string Provenance { get; set; } = string.Empty;
        public double Confidence { get; set; }
        public double Importance { get; set; }
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public string CreatedUtc { get; set; } = string.Empty;
        public string MemoryKey { get; set; } = string.Empty;
        public string LifecycleState { get; set; } = string.Empty;
        public int OccurrenceCount { get; set; }
        public bool Terminal { get; set; }
        public int WorkUnits { get; set; }
        public EvidenceMetadata Evidence { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ActivityEpisode? Activity { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ConversationEvidence? Dialogue { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public InteractionMetadata? Interaction { get; set; }
    }

    private sealed class ActivityEpisode
    {
        public string Kind { get; set; } = string.Empty;
        public string Category { get; set; } = "work";
        public string Target { get; set; } = string.Empty;
        public ActivityOrigin Origin { get; set; } = new();
        public string Phase { get; set; } = "active";
        public string EndReason { get; set; } = string.Empty;
        public long StartedSequence { get; set; }
        public long EndedSequence { get; set; }
        public LocationSnapshot StartLocation { get; set; } = new();
        public LocationSnapshot EndLocation { get; set; } = new();
        public List<ActivityObservation> Observations { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ActivityResult? Result { get; set; }

        public void Normalize()
        {
            Kind = CleanText(Kind, 120).ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(Kind)) { Kind = "UNKNOWN_ACTIVITY"; }
            Category = NormalizeActivityCategory(Category, InferActivityCategory(Kind));
            Target = CleanText(Target, 500);
            Origin ??= new ActivityOrigin();
            Origin.Normalize();
            Phase = CleanId(Phase, "active") == "ended" ? "ended" : "active";
            EndReason = Phase == "ended"
                ? NormalizeActivityEndReason(EndReason, "ended")
                : string.Empty;
            StartedSequence = Math.Max(0, StartedSequence);
            EndedSequence = Phase == "ended" ? Math.Max(StartedSequence, EndedSequence) : 0;
            StartLocation ??= new LocationSnapshot();
            EndLocation ??= new LocationSnapshot();
            StartLocation.Normalize();
            EndLocation.Normalize();
            Observations = (Observations ?? new List<ActivityObservation>())
                .Where(observation => observation != null)
                .Select(observation =>
                {
                    observation.Normalize();
                    return observation;
                })
                .Where(observation => !string.IsNullOrWhiteSpace(observation.Text))
                .OrderByDescending(observation => observation.Sequence)
                .Take(MaxActivityObservations)
                .OrderBy(observation => observation.Sequence)
                .ToList();
            if (Result != null)
            {
                Result.Normalize();
                if (Result.Classification == "none") { Result = null; }
            }
        }

        public ActivityEpisode Clone()
        {
            Normalize();
            return new ActivityEpisode
            {
                Kind = Kind,
                Category = Category,
                Target = Target,
                Origin = Origin.Clone(),
                Phase = Phase,
                EndReason = EndReason,
                StartedSequence = StartedSequence,
                EndedSequence = EndedSequence,
                StartLocation = StartLocation.Clone(),
                EndLocation = EndLocation.Clone(),
                Observations = Observations.Select(observation => observation.Clone()).ToList(),
                Result = Result?.Clone()
            };
        }
    }

    private sealed class ActivityOrigin
    {
        public string Kind { get; set; } = "player_instruction";
        public string RequesterId { get; set; } = string.Empty;
        public string RequesterName { get; set; } = string.Empty;
        public string OriginalText { get; set; } = string.Empty;

        public void Normalize()
        {
            Kind = NormalizeActivityOriginKind(Kind, "player_instruction");
            RequesterId = CleanId(RequesterId);
            RequesterName = CleanText(RequesterName, 160);
            OriginalText = CleanText(OriginalText, 1000);
        }

        public ActivityOrigin Clone()
        {
            Normalize();
            return new ActivityOrigin
            {
                Kind = Kind,
                RequesterId = RequesterId,
                RequesterName = RequesterName,
                OriginalText = OriginalText
            };
        }
    }

    private sealed class ActivityObservation
    {
        public long Sequence { get; set; }
        public string Kind { get; set; } = "status";
        public string Text { get; set; } = string.Empty;
        public int WorkUnits { get; set; }
        public int Occurrences { get; set; } = 1;

        public void Normalize()
        {
            Sequence = Math.Max(0, Sequence);
            Kind = NormalizeActivityObservationKind(Kind, "status");
            Text = CleanText(Text, 2000);
            WorkUnits = Math.Max(0, WorkUnits);
            Occurrences = Math.Max(1, Occurrences);
        }

        public ActivityObservation Clone()
        {
            Normalize();
            return new ActivityObservation
            {
                Sequence = Sequence,
                Kind = Kind,
                Text = Text,
                WorkUnits = WorkUnits,
                Occurrences = Occurrences
            };
        }
    }

    private sealed class ActivityResult
    {
        public string Classification { get; set; } = "none";
        public string Summary { get; set; } = string.Empty;
        public int WorkUnits { get; set; }

        public void Normalize()
        {
            Classification = NormalizeActivityResultCode(Classification);
            Summary = CleanText(Summary, 2000);
            WorkUnits = Math.Max(0, WorkUnits);
        }

        public ActivityResult Clone()
        {
            Normalize();
            return new ActivityResult
            {
                Classification = Classification,
                Summary = Summary,
                WorkUnits = WorkUnits
            };
        }
    }

    private sealed class MemoryRecord
    {
        public string Id { get; set; } = string.Empty;
        public string EventId { get; set; } = string.Empty;
        public string OwnerId { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string Kind { get; set; } = "episodic";
        public string EventType { get; set; } = "event";
        public string Summary { get; set; } = string.Empty;
        public string EmbeddingText { get; set; } = string.Empty;
        public List<string> Tags { get; set; } = new();
        public List<string> EntityIds { get; set; } = new();
        public string Provenance { get; set; } = "system";
        public double Confidence { get; set; } = 1.0;
        public double Importance { get; set; } = 0.5;
        public bool Pinned { get; set; }
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public string Status { get; set; } = "pending_embedding";
        public string CreatedUtc { get; set; } = string.Empty;
        public string UpdatedUtc { get; set; } = string.Empty;
        public int Revision { get; set; }
        public string MemoryKey { get; set; } = string.Empty;
        public string RequesterId { get; set; } = string.Empty;
        public string RequesterName { get; set; } = string.Empty;
        public string OrderCommand { get; set; } = string.Empty;
        public string OrderTarget { get; set; } = string.Empty;
        public string OriginalRequest { get; set; } = string.Empty;
        public string OrderState { get; set; } = string.Empty;
        public string OrderOutcome { get; set; } = string.Empty;
        public int OrderWorkUnits { get; set; }
        public int OccurrenceCount { get; set; }
        public EvidenceMetadata Evidence { get; set; } = new();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ActivityEpisode? Activity { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ConversationEvidence? Dialogue { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public InteractionMetadata? Interaction { get; set; }
        public string EmbeddingModel { get; set; } = string.Empty;
        public int VectorDimensions { get; set; }
        public string VectorBase64 { get; set; } = string.Empty;
        [JsonIgnore] public float[]? VectorCache { get; set; }

        public MemoryRecord Clone()
        {
            return new MemoryRecord
            {
                Id = Id, EventId = EventId, OwnerId = OwnerId, OwnerName = OwnerName, Kind = Kind,
                EventType = EventType, Summary = Summary, EmbeddingText = EmbeddingText,
                Tags = Tags.ToList(), EntityIds = EntityIds.ToList(), Provenance = Provenance,
                Confidence = Confidence, Importance = Importance, Pinned = Pinned, CampaignStep = CampaignStep,
                RoundId = RoundId, Sequence = Sequence, Status = Status, CreatedUtc = CreatedUtc,
                UpdatedUtc = UpdatedUtc, Revision = Revision, MemoryKey = MemoryKey,
                RequesterId = RequesterId, RequesterName = RequesterName, OrderCommand = OrderCommand,
                OrderTarget = OrderTarget, OriginalRequest = OriginalRequest, OrderState = OrderState,
                OrderOutcome = OrderOutcome, OrderWorkUnits = OrderWorkUnits, OccurrenceCount = OccurrenceCount,
                Evidence = Evidence.Clone(), Activity = Activity?.Clone(), Dialogue = Dialogue?.Clone(), Interaction = Interaction?.Clone(),
                EmbeddingModel = EmbeddingModel, VectorDimensions = VectorDimensions, VectorBase64 = VectorBase64
            };
        }
    }

    private sealed class EmbeddingJob
    {
        public string Id { get; set; } = string.Empty;
        public List<string> MemoryIds { get; set; } = new();
        public Dictionary<string, int> MemoryRevisions { get; set; } = new();
        public string EmbeddingText { get; set; } = string.Empty;
        public string Model { get; set; } = string.Empty;
        public string Status { get; set; } = "pending";
        public int Attempts { get; set; }
        public string LastError { get; set; } = string.Empty;
        public string CreatedUtc { get; set; } = string.Empty;

        public EmbeddingJob Clone()
        {
            return new EmbeddingJob
            {
                Id = Id, MemoryIds = MemoryIds.ToList(), MemoryRevisions = new Dictionary<string, int>(MemoryRevisions), EmbeddingText = EmbeddingText,
                Model = Model, Status = Status, Attempts = Attempts, LastError = LastError, CreatedUtc = CreatedUtc
            };
        }
    }
}
