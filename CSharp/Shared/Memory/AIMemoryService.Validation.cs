using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AI_NPCs.Shared.Memory;

public static partial class AIMemoryService
{
    private const int MaxValidationIssues = 250;

    public static string ValidateMemoryStateJson(string ownerId = "")
    {
        ownerId = CleanId(ownerId);
        lock (Sync)
        {
            return JsonSerializer.Serialize(BuildValidationReportLocked(ownerId), JsonOptions);
        }
    }

    public static string WriteMemoryValidation(string ownerId = "")
    {
        ownerId = CleanId(ownerId);
        string directory;
        string contents;
        lock (Sync)
        {
            if (!configured || string.IsNullOrWhiteSpace(storeDirectory)) { return string.Empty; }
            directory = storeDirectory;
            contents = JsonSerializer.Serialize(
                BuildValidationReportLocked(ownerId),
                new JsonSerializerOptions { WriteIndented = true });
        }

        try
        {
            string suffix = string.IsNullOrWhiteSpace(ownerId)
                ? "all"
                : CleanText(ownerId, 80);
            string path = Path.Combine(directory, "MemoryValidation_" + suffix + ".json");
            WriteAtomic(path, contents);
            return path;
        }
        catch (Exception ex)
        {
            Fail("validation report write failed: " + ex.Message);
            return string.Empty;
        }
    }

    private static MemoryValidationReport BuildValidationReportLocked(string ownerId)
    {
        var report = new MemoryValidationReport
        {
            SchemaVersion = SchemaVersion,
            ConversationSessionSchemaVersion = ConversationSessionSchemaVersion,
            Configured = configured,
            OwnerFilter = ownerId,
            GeneratedUtc = DateTime.UtcNow.ToString("O")
        };
        if (!configured)
        {
            AddValidationError(report, "service_not_configured", "service", "MemoryV2 is not configured.");
            report.Valid = false;
            return report;
        }

        List<MemoryRecord> scopedMemories = string.IsNullOrWhiteSpace(ownerId)
            ? Memories.ToList()
            : Memories.Where(memory => memory.OwnerId == ownerId).ToList();
        HashSet<string> scopedMemoryIds = scopedMemories
            .Where(memory => !string.IsNullOrWhiteSpace(memory.Id))
            .Select(memory => memory.Id)
            .ToHashSet(StringComparer.Ordinal);
        List<EmbeddingJob> scopedJobs = string.IsNullOrWhiteSpace(ownerId)
            ? EmbeddingJobs.ToList()
            : EmbeddingJobs.Where(job => job.MemoryIds.Any(scopedMemoryIds.Contains)).ToList();
        List<CombatKillEvent> scopedCombatEvents = string.IsNullOrWhiteSpace(ownerId)
            ? CombatEvents.ToList()
            : CombatEvents.Where(combatEvent =>
                combatEvent.KillerOwnerId == ownerId ||
                combatEvent.WitnessOwnerIds.Contains(ownerId, StringComparer.Ordinal)).ToList();
        List<CrewInteractionEvent> scopedCrewEvents = string.IsNullOrWhiteSpace(ownerId)
            ? CrewInteractionEvents.ToList()
            : CrewInteractionEvents.Where(interactionEvent =>
                interactionEvent.ActorId == ownerId || interactionEvent.TargetId == ownerId).ToList();
        List<ConversationSession> scopedConversationSessions = string.IsNullOrWhiteSpace(ownerId)
            ? ConversationSessions.ToList()
            : ConversationSessions.Where(session =>
                session.OwnerId == ownerId ||
                session.Participants.Any(participant => participant.Id == ownerId)).ToList();

        report.Counts["memories"] = scopedMemories.Count;
        report.Counts["activeMemories"] = scopedMemories.Count(memory => memory.Status == "active");
        report.Counts["pendingEmbeddingMemories"] = scopedMemories.Count(memory => memory.Status == "pending_embedding");
        report.Counts["embeddingJobs"] = scopedJobs.Count;
        report.Counts["pendingEmbeddingJobs"] = scopedJobs.Count(job => job.Status == "pending");
        report.Counts["processingEmbeddingJobs"] = scopedJobs.Count(job => job.Status == "processing");
        report.Counts["failedEmbeddingJobs"] = scopedJobs.Count(job => job.Status == "failed");
        report.Counts["completedEmbeddingJobs"] = scopedJobs.Count(job => job.Status == "completed");
        if (report.Counts["completedEmbeddingJobs"] > 0)
        {
            AddValidationWarning(report, "completed_embedding_jobs_retained", "embedding_jobs",
                "Completed embedding jobs should be removed from the in-memory queue.");
        }
        report.Counts["combatEvents"] = scopedCombatEvents.Count;
        report.Counts["crewInteractionEvents"] = scopedCrewEvents.Count;
        report.Counts["combatProfiles"] = string.IsNullOrWhiteSpace(ownerId)
            ? CombatProfiles.Count
            : CombatProfiles.ContainsKey(ownerId) ? 1 : 0;
        report.Counts["crewProfiles"] = string.IsNullOrWhiteSpace(ownerId)
            ? CrewProfiles.Count
            : CrewProfiles.ContainsKey(ownerId) ? 1 : 0;
        report.Counts["conversationSessions"] = scopedConversationSessions.Count;
        report.Counts["activeConversationSessions"] = scopedConversationSessions.Count(session => session.Status == "active");
        report.Counts["completedConversationSessions"] = scopedConversationSessions.Count(session => session.Status == "completed");
        report.Counts["interruptedConversationSessions"] = scopedConversationSessions.Count(session => session.Status == "interrupted");
        report.Counts["abandonedConversationSessions"] = scopedConversationSessions.Count(session => session.Status == "abandoned");
        report.Counts["conversationSessionUtterances"] = scopedConversationSessions.Sum(session => session.Utterances.Count);
        report.StoreWritable["memories"] = memoryStoreWritable;
        report.StoreWritable["embeddingJobs"] = jobsStoreWritable;
        report.StoreWritable["combatProfiles"] = combatStoreWritable;
        report.StoreWritable["crewProfiles"] = crewStoreWritable;
        report.StoreWritable["conversationSessions"] = conversationSessionsStoreWritable;
        foreach ((string storeName, bool writable) in report.StoreWritable.Where(entry => !entry.Value))
        {
            AddValidationWarning(report, "store_read_only", storeName,
                "This component failed loading or uses a newer schema; writes are disabled to preserve its file.");
        }

        ValidateMemoriesLocked(report, scopedMemories);
        ValidateEmbeddingJobsLocked(report, scopedMemories, scopedJobs);
        ValidateCombatProfilesLocked(report, ownerId, scopedCombatEvents);
        ValidateCrewProfilesLocked(report, ownerId, scopedCrewEvents);
        ValidateConversationSessionsLocked(report, scopedConversationSessions);
        report.Valid = report.Errors.Count == 0;
        return report;
    }

    private static void ValidateMemoriesLocked(
        MemoryValidationReport report,
        List<MemoryRecord> scopedMemories)
    {
        foreach (IGrouping<string, MemoryRecord> duplicate in scopedMemories
            .Where(memory => !string.IsNullOrWhiteSpace(memory.Id))
            .GroupBy(memory => memory.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_memory_id", duplicate.Key,
                "The memory ID is used by " + duplicate.Count() + " records.");
        }
        foreach (IGrouping<string, MemoryRecord> duplicate in scopedMemories
            .Where(memory =>
                !string.IsNullOrWhiteSpace(memory.OwnerId) &&
                !string.IsNullOrWhiteSpace(memory.EventId))
            .GroupBy(memory => memory.OwnerId + "\u001f" + memory.EventId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_owner_event_id", duplicate.Key,
                "The owner has " + duplicate.Count() + " memories for the same event ID.");
        }
        foreach (IGrouping<string, MemoryRecord> ownerGroup in scopedMemories
            .Where(memory => !string.IsNullOrWhiteSpace(memory.OwnerId))
            .GroupBy(memory => memory.OwnerId, StringComparer.Ordinal)
            .Where(group => group.Count() > MaxMemoriesPerOwner))
        {
            AddValidationError(report, "owner_memory_limit_exceeded", ownerGroup.Key,
                $"Owner has {ownerGroup.Count()} memories; the limit is {MaxMemoriesPerOwner}.");
        }

        Dictionary<string, List<MemoryRecord>> memoryEvents = Memories
            .Where(memory => !string.IsNullOrWhiteSpace(memory.EventId))
            .GroupBy(memory => memory.EventId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(memory => memory.Sequence).ToList(),
                StringComparer.Ordinal);
        Dictionary<string, CombatKillEvent> combatEvents = CombatEvents
            .Where(combatEvent => !string.IsNullOrWhiteSpace(combatEvent.Id))
            .GroupBy(combatEvent => combatEvent.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        Dictionary<string, CrewInteractionEvent> crewEvents = CrewInteractionEvents
            .Where(interactionEvent => !string.IsNullOrWhiteSpace(interactionEvent.Id))
            .GroupBy(interactionEvent => interactionEvent.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (MemoryRecord memory in scopedMemories)
        {
            string scope = string.IsNullOrWhiteSpace(memory.Id) ? "memory" : memory.Id;
            if (string.IsNullOrWhiteSpace(memory.Id))
            {
                AddValidationError(report, "blank_memory_id", scope, "A memory has no stable ID.");
            }
            if (string.IsNullOrWhiteSpace(memory.EventId))
            {
                AddValidationWarning(report, "blank_event_id", scope, "The memory has no current source event ID.");
            }
            if (string.IsNullOrWhiteSpace(memory.OwnerId))
            {
                AddValidationError(report, "blank_owner_id", scope, "The memory has no owner ID.");
            }
            if (memory.Status is not "active" and not "pending_embedding")
            {
                AddValidationError(report, "invalid_memory_status", scope,
                    "Unsupported memory status: " + memory.Status);
            }
            if (memory.Revision <= 0)
            {
                AddValidationError(report, "invalid_memory_revision", scope, "Memory revision must be positive.");
            }
            if (memory.VectorDimensions < 0)
            {
                AddValidationError(report, "invalid_vector_dimensions", scope, "Vector dimensions cannot be negative.");
            }
            if (memory.VectorDimensions > 0)
            {
                if (string.IsNullOrWhiteSpace(memory.VectorBase64) || string.IsNullOrWhiteSpace(memory.EmbeddingModel))
                {
                    AddValidationError(report, "incomplete_vector_metadata", scope,
                        "A stored vector is missing its encoded data or model name.");
                }
                else
                {
                    try
                    {
                        byte[] bytes = Convert.FromBase64String(memory.VectorBase64);
                        if (bytes.Length != memory.VectorDimensions * sizeof(float))
                        {
                            AddValidationError(report, "vector_length_mismatch", scope,
                                "Encoded vector length does not match VectorDimensions.");
                        }
                    }
                    catch
                    {
                        AddValidationError(report, "invalid_vector_encoding", scope,
                            "The stored vector is not valid base64 float data.");
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(memory.VectorBase64))
            {
                AddValidationError(report, "orphan_vector_data", scope,
                    "Encoded vector data exists while VectorDimensions is zero.");
            }

            if (IsActivityMemory(memory))
            {
                ValidateActivityMemory(report, memory, scope);
            }
            if (memory.EventType == "expedition_reflection")
            {
                ValidateReflectionMemory(
                    report, memory, scope, memoryEvents, combatEvents, crewEvents);
            }
            if (memory.EventType == AutonomousConversationEventType)
            {
                ValidateAutonomousConversationMemoryLocked(report, memory, scope);
            }
        }
    }

    private static void ValidateActivityMemory(
        MemoryValidationReport report,
        MemoryRecord memory,
        string scope)
    {
        if (string.IsNullOrWhiteSpace(memory.MemoryKey))
        {
            AddValidationError(report, "blank_activity_key", scope, "Activity episode has no stable activity key.");
        }
        if (memory.OccurrenceCount <= 0)
        {
            AddValidationError(report, "invalid_activity_occurrence", scope, "Activity occurrence count must be positive.");
        }
        ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
        if (string.IsNullOrWhiteSpace(activity.Kind) || activity.Kind == "UNKNOWN_ACTIVITY")
        {
            AddValidationWarning(report, "unknown_activity_kind", scope,
                "Activity kind could not be recovered from this record.");
        }
        if (activity.Phase is not "active" and not "ended")
        {
            AddValidationError(report, "invalid_activity_phase", scope,
                "Unsupported activity phase: " + activity.Phase);
        }
        if (activity.StartedSequence <= 0)
        {
            AddValidationWarning(report, "missing_activity_start_sequence", scope,
                "Activity has no recorded start sequence; this is expected only for very old migrated records.");
        }
        if (activity.Phase == "active" &&
            (!string.IsNullOrWhiteSpace(activity.EndReason) || activity.EndedSequence > 0 || activity.Result != null))
        {
            AddValidationError(report, "active_activity_has_terminal_data", scope,
                "Active activity contains an end reason, end sequence, or result.");
        }
        if (activity.Phase == "ended")
        {
            if (string.IsNullOrWhiteSpace(activity.EndReason))
            {
                AddValidationError(report, "ended_activity_missing_reason", scope,
                    "Ended activity has no end reason.");
            }
            if (activity.EndedSequence < activity.StartedSequence)
            {
                AddValidationError(report, "activity_sequence_inversion", scope,
                    "Activity ended before its recorded start sequence.");
            }
        }
        if (activity.Observations.Count > MaxActivityObservations)
        {
            AddValidationError(report, "activity_observation_limit_exceeded", scope,
                $"Activity contains {activity.Observations.Count} observations; the limit is {MaxActivityObservations}.");
        }
        foreach (ActivityObservation observation in activity.Observations)
        {
            if (string.IsNullOrWhiteSpace(observation.Text))
            {
                AddValidationError(report, "blank_activity_observation", scope,
                    "Activity contains an observation without text.");
            }
        }
        string evidenceResult = NormalizeActivityResultCode(memory.Evidence?.OutcomeCode ?? "none");
        if (activity.Result == null && evidenceResult != "none")
        {
            AddValidationWarning(report, "activity_result_evidence_without_result", scope,
                "Evidence has a result classification but the activity has no Result object.");
        }
        if (activity.Result != null && evidenceResult != activity.Result.Classification)
        {
            AddValidationError(report, "activity_result_evidence_mismatch", scope,
                "Activity result and evidence classification do not match.");
        }
    }

    private static void ValidateReflectionMemory(
        MemoryValidationReport report,
        MemoryRecord memory,
        string scope,
        IReadOnlyDictionary<string, List<MemoryRecord>> memoryEvents,
        IReadOnlyDictionary<string, CombatKillEvent> combatEvents,
        IReadOnlyDictionary<string, CrewInteractionEvent> crewEvents)
    {
        if (memory.Provenance != "llm_reflection")
        {
            AddValidationError(report, "reflection_provenance_mismatch", scope,
                "Expedition reflection provenance must be llm_reflection.");
        }
        if (memory.Confidence > ReflectionConfidence)
        {
            AddValidationError(report, "reflection_confidence_too_high", scope,
                $"Reflection confidence {memory.Confidence:0.00} exceeds {ReflectionConfidence:0.00}.");
        }
        if (memory.Evidence == null || memory.Evidence.EpistemicStatus != "generated_reflection")
        {
            AddValidationError(report, "reflection_epistemic_status_mismatch", scope,
                "Expedition reflection evidence must be marked generated_reflection.");
            return;
        }
        if (memory.Evidence.SourceEventIds.Count == 0)
        {
            AddValidationError(report, "reflection_without_sources", scope,
                "Expedition reflection has no source event IDs.");
            return;
        }

        foreach (string sourceId in memory.Evidence.SourceEventIds)
        {
            if (memoryEvents.TryGetValue(sourceId, out List<MemoryRecord>? sourceMemories))
            {
                MemoryRecord? sourceMemory = sourceMemories
                    .FirstOrDefault(candidate => candidate.OwnerId == memory.OwnerId);
                if (sourceMemory == null)
                {
                    AddValidationError(report, "reflection_cross_owner_source", scope,
                        "Reflection cites another owner's memory event: " + sourceId);
                }
                else if (sourceMemory.Sequence > memory.Sequence)
                {
                    AddValidationWarning(report, "reflection_source_updated_later", scope,
                        "A canonical source memory was updated after this reflection: " + sourceId);
                }
                continue;
            }
            if (combatEvents.TryGetValue(sourceId, out CombatKillEvent? combatEvent))
            {
                if (combatEvent.KillerOwnerId != memory.OwnerId &&
                    !combatEvent.WitnessOwnerIds.Contains(memory.OwnerId, StringComparer.Ordinal))
                {
                    AddValidationError(report, "reflection_cross_owner_combat_source", scope,
                        "Reflection cites a combat event the owner did not participate in: " + sourceId);
                }
                continue;
            }
            if (crewEvents.TryGetValue(sourceId, out CrewInteractionEvent? crewEvent))
            {
                if (crewEvent.ActorId != memory.OwnerId && crewEvent.TargetId != memory.OwnerId)
                {
                    AddValidationError(report, "reflection_cross_owner_crew_source", scope,
                        "Reflection cites a crew event the owner did not participate in: " + sourceId);
                }
                continue;
            }
            AddValidationWarning(report, "reflection_source_not_loaded", scope,
                "Source event is no longer present in compact in-memory detail: " + sourceId);
        }
    }

    private static void ValidateEmbeddingJobsLocked(
        MemoryValidationReport report,
        List<MemoryRecord> scopedMemories,
        List<EmbeddingJob> scopedJobs)
    {
        Dictionary<string, MemoryRecord> memoriesById = Memories
            .Where(memory => !string.IsNullOrWhiteSpace(memory.Id))
            .GroupBy(memory => memory.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(memory => memory.Sequence).First(), StringComparer.Ordinal);
        foreach (IGrouping<string, EmbeddingJob> duplicate in scopedJobs
            .Where(job => !string.IsNullOrWhiteSpace(job.Id))
            .GroupBy(job => job.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_embedding_job_id", duplicate.Key,
                "The embedding job ID is not unique.");
        }

        foreach (EmbeddingJob job in scopedJobs)
        {
            string scope = string.IsNullOrWhiteSpace(job.Id) ? "embedding_job" : job.Id;
            if (string.IsNullOrWhiteSpace(job.Id))
            {
                AddValidationError(report, "blank_embedding_job_id", scope, "Embedding job has no ID.");
            }
            if (job.Status is not "pending" and not "processing" and not "failed" and not "completed")
            {
                AddValidationError(report, "invalid_embedding_job_status", scope,
                    "Unsupported embedding job status: " + job.Status);
            }
            if (job.MemoryIds.Count == 0)
            {
                AddValidationError(report, "empty_embedding_job", scope, "Embedding job has no memory IDs.");
            }
            if (job.MemoryIds.Count != job.MemoryIds.Distinct(StringComparer.Ordinal).Count())
            {
                AddValidationError(report, "duplicate_embedding_job_memory", scope,
                    "Embedding job contains duplicate memory IDs.");
            }
            if (string.IsNullOrWhiteSpace(job.Model))
            {
                AddValidationError(report, "blank_embedding_job_model", scope, "Embedding job has no model.");
            }
            foreach (string memoryId in job.MemoryIds)
            {
                if (!memoriesById.TryGetValue(memoryId, out MemoryRecord? memory))
                {
                    AddValidationError(report, "dangling_embedding_job_memory", scope,
                        "Embedding job references a missing memory: " + memoryId);
                    continue;
                }
                if (!job.MemoryRevisions.TryGetValue(memoryId, out int revision))
                {
                    AddValidationError(report, "missing_embedding_job_revision", scope,
                        "Embedding job has no revision for memory: " + memoryId);
                }
                else if (revision != memory.Revision)
                {
                    AddValidationWarning(report, "stale_embedding_job_revision", scope,
                        $"Embedding revision {revision} does not match memory {memoryId} revision {memory.Revision}.");
                }
            }
            foreach (string memoryId in job.MemoryRevisions.Keys.Where(id => !job.MemoryIds.Contains(id, StringComparer.Ordinal)))
            {
                AddValidationWarning(report, "orphan_embedding_job_revision", scope,
                    "Revision metadata exists for an unlisted memory: " + memoryId);
            }
        }

        HashSet<string> queuedMemoryIds = scopedJobs
            .Where(job => job.Status is "pending" or "processing")
            .SelectMany(job => job.MemoryIds)
            .ToHashSet(StringComparer.Ordinal);
        foreach (MemoryRecord memory in scopedMemories.Where(memory => memory.Status == "pending_embedding"))
        {
            bool terminalEmbeddingDeferred =
                IsActivityMemory(memory) &&
                ActivityPhase(memory) == "active" &&
                string.Equals(memory.OrderCommand, "STORE_LOOT", StringComparison.OrdinalIgnoreCase);
            if (!queuedMemoryIds.Contains(memory.Id) && !terminalEmbeddingDeferred)
            {
                AddValidationError(report, "pending_memory_without_job", memory.Id,
                    "Pending embedding memory has no pending or processing job.");
            }
        }
    }

    private static void ValidateCombatProfilesLocked(
        MemoryValidationReport report,
        string ownerId,
        List<CombatKillEvent> scopedEvents)
    {
        foreach (IGrouping<string, CombatKillEvent> duplicate in scopedEvents
            .Where(combatEvent => !string.IsNullOrWhiteSpace(combatEvent.Id))
            .GroupBy(combatEvent => combatEvent.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_combat_event_id", duplicate.Key,
                "Combat event ID is not unique.");
        }
        Dictionary<string, CombatKillEvent> eventsById = CombatEvents
            .Where(combatEvent => !string.IsNullOrWhiteSpace(combatEvent.Id))
            .GroupBy(combatEvent => combatEvent.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        IEnumerable<KeyValuePair<string, CombatProfile>> profiles = string.IsNullOrWhiteSpace(ownerId)
            ? CombatProfiles
            : CombatProfiles.Where(entry => entry.Key == ownerId);
        foreach ((string key, CombatProfile profile) in profiles)
        {
            string scope = "combat_profile:" + key;
            if (key != profile.OwnerId)
            {
                AddValidationError(report, "combat_profile_key_mismatch", scope,
                    "Dictionary key does not match profile OwnerId.");
            }
            ValidateCombatEventList(report, scope, profile.OwnerId, profile.RecentPersonalEventIds,
                MaxRecentCombatEventsPerPerspective, eventsById, true);
            ValidateCombatEventList(report, scope, profile.OwnerId, profile.RecentWitnessedEventIds,
                MaxRecentCombatEventsPerPerspective, eventsById, false);
            ValidateCombatEventList(report, scope, profile.OwnerId, profile.SignificantPersonalEventIds,
                MaxSignificantCombatEventsPerPerspective, eventsById, true);
            ValidateCombatEventList(report, scope, profile.OwnerId, profile.SignificantWitnessedEventIds,
                MaxSignificantCombatEventsPerPerspective, eventsById, false);
        }
    }

    private static void ValidateCombatEventList(
        MemoryValidationReport report,
        string scope,
        string profileOwnerId,
        List<string> eventIds,
        int limit,
        IReadOnlyDictionary<string, CombatKillEvent> eventsById,
        bool personal)
    {
        if (eventIds.Count > limit)
        {
            AddValidationError(report, "combat_event_list_limit_exceeded", scope,
                $"A combat detail list contains {eventIds.Count} entries; the limit is {limit}.");
        }
        if (eventIds.Count != eventIds.Distinct(StringComparer.Ordinal).Count())
        {
            AddValidationError(report, "duplicate_combat_event_reference", scope,
                "A combat detail list contains duplicate event IDs.");
        }
        foreach (string eventId in eventIds)
        {
            if (!eventsById.TryGetValue(eventId, out CombatKillEvent? combatEvent))
            {
                AddValidationError(report, "missing_combat_event_reference", scope,
                    "Combat profile references missing detail: " + eventId);
            }
            else if (personal && combatEvent.KillerOwnerId != profileOwnerId)
            {
                AddValidationError(report, "cross_owner_personal_kill", scope,
                    "Personal kill list references another owner's event: " + eventId);
            }
            else if (!personal && !combatEvent.WitnessOwnerIds.Contains(profileOwnerId, StringComparer.Ordinal))
            {
                AddValidationError(report, "cross_owner_witnessed_kill", scope,
                    "Witnessed kill list references an event the owner did not witness: " + eventId);
            }
        }
    }

    private static void ValidateCrewProfilesLocked(
        MemoryValidationReport report,
        string ownerId,
        List<CrewInteractionEvent> scopedEvents)
    {
        foreach (IGrouping<string, CrewInteractionEvent> duplicate in scopedEvents
            .Where(interactionEvent => !string.IsNullOrWhiteSpace(interactionEvent.Id))
            .GroupBy(interactionEvent => interactionEvent.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_crew_event_id", duplicate.Key,
                "Crew interaction event ID is not unique.");
        }
        Dictionary<string, CrewInteractionEvent> eventsById = CrewInteractionEvents
            .Where(interactionEvent => !string.IsNullOrWhiteSpace(interactionEvent.Id))
            .GroupBy(interactionEvent => interactionEvent.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        IEnumerable<KeyValuePair<string, CrewProfile>> profiles = string.IsNullOrWhiteSpace(ownerId)
            ? CrewProfiles
            : CrewProfiles.Where(entry => entry.Key == ownerId);
        foreach ((string key, CrewProfile profile) in profiles)
        {
            string scope = "crew_profile:" + key;
            if (key != profile.OwnerId)
            {
                AddValidationError(report, "crew_profile_key_mismatch", scope,
                    "Dictionary key does not match profile OwnerId.");
            }
            if (profile.RecentActivities.Count > MaxRecentActivities)
            {
                AddValidationError(report, "recent_activity_limit_exceeded", scope,
                    $"Crew profile contains {profile.RecentActivities.Count} recent activities; the limit is {MaxRecentActivities}.");
            }
            foreach ((string otherId, RelationshipStats relationship) in profile.Relationships)
            {
                string relationshipScope = scope + "/relationship:" + otherId;
                if (otherId != relationship.OtherId)
                {
                    AddValidationError(report, "relationship_key_mismatch", relationshipScope,
                        "Dictionary key does not match relationship OtherId.");
                }
                if (otherId == profile.OwnerId)
                {
                    AddValidationError(report, "self_relationship", relationshipScope,
                        "Crew profile contains a relationship with itself.");
                }
                ValidateCrewEventList(report, relationshipScope, profile.OwnerId,
                    relationship.RecentEventIds, MaxRecentCrewInteractionEventsPerPerspective, eventsById);
                ValidateCrewEventList(report, relationshipScope, profile.OwnerId,
                    relationship.SignificantEventIds, MaxSignificantCrewInteractionEventsPerPerspective, eventsById);
            }
        }
    }

    private static void ValidateCrewEventList(
        MemoryValidationReport report,
        string scope,
        string profileOwnerId,
        List<string> eventIds,
        int limit,
        IReadOnlyDictionary<string, CrewInteractionEvent> eventsById)
    {
        if (eventIds.Count > limit)
        {
            AddValidationError(report, "crew_event_list_limit_exceeded", scope,
                $"A crew detail list contains {eventIds.Count} entries; the limit is {limit}.");
        }
        if (eventIds.Count != eventIds.Distinct(StringComparer.Ordinal).Count())
        {
            AddValidationError(report, "duplicate_crew_event_reference", scope,
                "A crew detail list contains duplicate event IDs.");
        }
        foreach (string eventId in eventIds)
        {
            if (!eventsById.TryGetValue(eventId, out CrewInteractionEvent? interactionEvent))
            {
                AddValidationError(report, "missing_crew_event_reference", scope,
                    "Crew profile references missing detail: " + eventId);
            }
            else if (interactionEvent.ActorId != profileOwnerId && interactionEvent.TargetId != profileOwnerId)
            {
                AddValidationError(report, "cross_owner_crew_event", scope,
                    "Relationship references an event the profile owner did not participate in: " + eventId);
            }
        }
    }

    private static void ValidateConversationSessionsLocked(
        MemoryValidationReport report,
        List<ConversationSession> sessions)
    {
        foreach (IGrouping<string, ConversationSession> duplicate in sessions
                     .Where(session => !string.IsNullOrWhiteSpace(session.Id))
                     .GroupBy(session => session.Id, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_conversation_session_id", duplicate.Key,
                "The conversation session ID is used by more than one record.");
        }

        foreach (IGrouping<string, ConversationSession> duplicate in sessions
                     .Where(session => session.Status == "active" && !string.IsNullOrWhiteSpace(session.ExternalId))
                     .GroupBy(session => session.ExternalId, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_active_conversation_external_id", duplicate.Key,
                "More than one active session uses the same external session ID.");
        }

        foreach (IGrouping<string, ConversationSession> duplicate in sessions
                     .Where(session =>
                         session.Status == "active" &&
                         (session.Kind is "direct" or "npc_exchange"))
                     .SelectMany(session => session.Participants
                         .Where(participant => participant.Id != session.OwnerId)
                         .Select(participant => new { Session = session, SpeakerId = participant.Id }))
                     .GroupBy(entry =>
                         entry.Session.OwnerId + "\u001f" + entry.SpeakerId,
                         StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_active_direct_conversation", duplicate.Key,
                "The same owner and speaker have more than one active direct session.");
        }

        foreach (IGrouping<string, ConversationSession> ownerSessions in sessions
                     .Where(session => session.Status != "active")
                     .GroupBy(session => session.OwnerId, StringComparer.Ordinal)
                     .Where(group => group.Count() > MaxClosedConversationSessionsPerOwner))
        {
            AddValidationError(report, "conversation_session_retention_exceeded", ownerSessions.Key,
                $"Owner has {ownerSessions.Count()} closed sessions; the limit is {MaxClosedConversationSessionsPerOwner}.");
        }

        foreach (IGrouping<string, ConversationSessionUtterance> duplicate in sessions
                     .SelectMany(session => session.Utterances)
                     .Where(utterance => !string.IsNullOrWhiteSpace(utterance.Id))
                     .GroupBy(utterance => utterance.Id, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_conversation_utterance_id", duplicate.Key,
                "The conversation utterance ID is used more than once.");
        }

        foreach (IGrouping<long, ConversationSessionUtterance> duplicate in sessions
                     .SelectMany(session => session.Utterances)
                     .Where(utterance => utterance.Sequence > 0)
                     .GroupBy(utterance => utterance.Sequence)
                     .Where(group => group.Count() > 1))
        {
            AddValidationError(report, "duplicate_conversation_utterance_sequence", duplicate.Key.ToString(),
                "The conversation utterance sequence is used more than once.");
        }

        foreach (ConversationSession session in sessions)
        {
            string scope = string.IsNullOrWhiteSpace(session.Id) ? "conversation_session" : session.Id;
            if (string.IsNullOrWhiteSpace(session.Id))
            {
                AddValidationError(report, "blank_conversation_session_id", scope,
                    "A conversation session has no stable ID.");
            }
            if (string.IsNullOrWhiteSpace(session.OwnerId))
            {
                AddValidationError(report, "blank_conversation_session_owner", scope,
                    "A conversation session has no owner ID.");
            }
            if (session.Kind is not "direct" and not "npc_exchange" and not "autonomous")
            {
                AddValidationError(report, "invalid_conversation_session_kind", scope,
                    "Unsupported conversation session kind: " + session.Kind);
            }
            if (session.Status is not "active" and not "completed" and not "interrupted" and not "abandoned")
            {
                AddValidationError(report, "invalid_conversation_session_status", scope,
                    "Unsupported conversation session status: " + session.Status);
            }
            if (session.Status == "active" && !string.IsNullOrWhiteSpace(session.ClosedUtc))
            {
                AddValidationError(report, "active_conversation_session_has_closed_time", scope,
                    "An active session has a closed timestamp.");
            }
            if (session.Status != "active" && string.IsNullOrWhiteSpace(session.ClosedUtc))
            {
                AddValidationWarning(report, "closed_conversation_session_missing_closed_time", scope,
                    "A closed session has no closed timestamp.");
            }
            if (session.Utterances.Count > MaxConversationSessionUtterances)
            {
                AddValidationError(report, "conversation_session_utterance_limit_exceeded", scope,
                    $"Session contains {session.Utterances.Count} utterances; the limit is {MaxConversationSessionUtterances}.");
            }
            if (session.Sequence <= 0)
            {
                AddValidationError(report, "invalid_conversation_session_sequence", scope,
                    "A conversation session must have a positive creation sequence.");
            }
            if (session.Revision < 1)
            {
                AddValidationError(report, "invalid_conversation_session_revision", scope,
                    "A conversation session must have a positive revision.");
            }
            if (session.Participants.Any(participant => string.IsNullOrWhiteSpace(participant.Id)))
            {
                AddValidationError(report, "blank_conversation_session_participant", scope,
                    "A conversation session contains a participant with no stable ID.");
            }
            if (session.Participants.Select(participant => participant.Id)
                .Distinct(StringComparer.Ordinal).Count() != session.Participants.Count)
            {
                AddValidationError(report, "duplicate_conversation_session_participant", scope,
                    "A conversation session contains the same participant more than once.");
            }
            if ((session.Kind is "direct" or "npc_exchange") && session.Participants.Count != 2)
            {
                AddValidationError(report, "invalid_direct_conversation_participant_count", scope,
                    "A direct conversation must have exactly two participants.");
            }
            if (session.Kind == "autonomous" && session.Participants.Count is < 2 or > 3)
            {
                AddValidationError(report, "invalid_autonomous_conversation_participant_count", scope,
                    "An autonomous conversation must have two or three participants.");
            }
            HashSet<string> participantIds = session.Participants
                .Select(participant => participant.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            if (!participantIds.Contains(session.OwnerId))
            {
                AddValidationError(report, "conversation_session_owner_not_participant", scope,
                    "The session owner is not present in its participant list.");
            }
            if (session.Status != "active" && session.Utterances.Any(utterance => utterance.AwaitingReply))
            {
                AddValidationError(report, "closed_conversation_session_has_pending_reply", scope,
                    "A closed session still has an utterance awaiting a reply.");
            }
            if (session.Status == "active" && session.Utterances.Count(utterance => utterance.AwaitingReply) > 1)
            {
                AddValidationError(report, "multiple_pending_conversation_exchanges", scope,
                    "An active direct session has more than one pending exchange.");
            }

            for (int index = 0; index < session.Utterances.Count; index++)
            {
                ConversationSessionUtterance utterance = session.Utterances[index];
                string utteranceScope = scope + "/" + utterance.Id;
                if (string.IsNullOrWhiteSpace(utterance.Id))
                {
                    AddValidationError(report, "blank_conversation_utterance_id", utteranceScope,
                        "A conversation utterance has no stable ID.");
                }
                if (utterance.Sequence <= 0)
                {
                    AddValidationError(report, "invalid_conversation_utterance_sequence", utteranceScope,
                        "A conversation utterance must have a positive sequence.");
                }
                if (utterance.Ordinal != index + 1)
                {
                    AddValidationError(report, "invalid_conversation_utterance_ordinal", utteranceScope,
                        $"Expected ordinal {index + 1}, found {utterance.Ordinal}.");
                }
                if (index > 0 && utterance.Sequence <= session.Utterances[index - 1].Sequence)
                {
                    AddValidationError(report, "unordered_conversation_utterance_sequence", utteranceScope,
                        "Utterance sequences are not strictly increasing inside the session.");
                }
                if (!participantIds.Contains(utterance.SpeakerId))
                {
                    AddValidationError(report, "conversation_session_unknown_speaker", utteranceScope,
                        "The utterance speaker is not a session participant.");
                }
                if (string.IsNullOrWhiteSpace(utterance.Text))
                {
                    AddValidationError(report, "blank_conversation_utterance_text", utteranceScope,
                        "A conversation utterance has no text.");
                }
                if (utterance.RecipientIds.Count != utterance.RecipientIds
                    .Distinct(StringComparer.Ordinal).Count())
                {
                    AddValidationError(report, "duplicate_conversation_utterance_recipient", utteranceScope,
                        "An utterance contains a duplicate recipient.");
                }
                if (utterance.RecipientIds.Contains(utterance.SpeakerId, StringComparer.Ordinal))
                {
                    AddValidationError(report, "self_addressed_conversation_utterance", utteranceScope,
                        "An utterance lists its own speaker as a recipient.");
                }
                foreach (string recipientId in utterance.RecipientIds.Where(id => !participantIds.Contains(id)))
                {
                    AddValidationError(report, "conversation_session_unknown_recipient", utteranceScope,
                        "The utterance recipient is not a session participant: " + recipientId);
                }
                int stateCount = (utterance.AwaitingReply ? 1 : 0) +
                    (utterance.Answered ? 1 : 0) +
                    (utterance.Abandoned ? 1 : 0);
                if (stateCount > 1)
                {
                    AddValidationError(report, "conflicting_conversation_utterance_state", utteranceScope,
                        "Awaiting, answered, and abandoned states are mutually exclusive.");
                }

                if (session.Kind is "direct" or "npc_exchange")
                {
                    if (!utterance.Emitted)
                    {
                        AddValidationError(report, "non_emitted_direct_conversation_utterance", utteranceScope,
                            "A direct-session utterance must represent emitted dialogue.");
                    }
                    if (utterance.Role is not "speaker" and not "owner")
                    {
                        AddValidationError(report, "invalid_direct_conversation_role", utteranceScope,
                            "A direct-session utterance must use the speaker or owner role.");
                    }
                    if (string.IsNullOrWhiteSpace(utterance.ExchangeToken))
                    {
                        AddValidationError(report, "missing_direct_conversation_exchange_token", utteranceScope,
                            "A direct-session utterance has no exchange token.");
                    }
                    if (!HasExactConversationAudience(utterance, participantIds))
                    {
                        AddValidationError(report, "incomplete_direct_conversation_audience", utteranceScope,
                            "A direct-session utterance does not prove the exact two-person audience.");
                    }
                    if (utterance.Role == "speaker" && utterance.SpeakerId == session.OwnerId)
                    {
                        AddValidationError(report, "direct_conversation_claim_from_owner", utteranceScope,
                            "The speaker-side claim is incorrectly attributed to the session owner.");
                    }
                    if (utterance.Role == "owner" && utterance.SpeakerId != session.OwnerId)
                    {
                        AddValidationError(report, "direct_conversation_reply_not_from_owner", utteranceScope,
                            "The owner-side reply is not attributed to the session owner.");
                    }
                    if (utterance.Role == "speaker" && stateCount != 1)
                    {
                        AddValidationError(report, "direct_conversation_claim_missing_state", utteranceScope,
                            "A direct-session claim must be awaiting, answered, or abandoned.");
                    }
                    if (utterance.Role == "owner" && stateCount != 0)
                    {
                        AddValidationError(report, "direct_conversation_reply_has_claim_state", utteranceScope,
                            "An owner reply cannot be awaiting, answered, or abandoned.");
                    }
                }
                else if (utterance.Role != "participant")
                {
                    AddValidationError(report, "invalid_autonomous_conversation_role", utteranceScope,
                        "An autonomous-session utterance must use the participant role.");
                }
            }

            if (session.Kind is "direct" or "npc_exchange")
            {
                foreach (IGrouping<string, ConversationSessionUtterance> exchange in session.Utterances
                             .Where(utterance => !string.IsNullOrWhiteSpace(utterance.ExchangeToken))
                             .GroupBy(utterance => utterance.ExchangeToken, StringComparer.Ordinal))
                {
                    string exchangeScope = scope + "/" + exchange.Key;
                    List<ConversationSessionUtterance> claims = exchange
                        .Where(utterance => utterance.Role == "speaker")
                        .ToList();
                    List<ConversationSessionUtterance> replies = exchange
                        .Where(utterance => utterance.Role == "owner")
                        .ToList();
                    if (claims.Count != 1)
                    {
                        AddValidationError(report, "invalid_conversation_exchange_claim_count", exchangeScope,
                            $"A direct exchange must contain one claim; found {claims.Count}.");
                    }
                    if (replies.Count > 1)
                    {
                        AddValidationError(report, "invalid_conversation_exchange_reply_count", exchangeScope,
                            $"A direct exchange can contain at most one reply; found {replies.Count}.");
                    }
                    if (claims.Count != 1) { continue; }
                    ConversationSessionUtterance claim = claims[0];
                    if (claim.Answered && replies.Count != 1)
                    {
                        AddValidationError(report, "answered_conversation_exchange_missing_reply", exchangeScope,
                            "An answered claim does not have exactly one owner reply.");
                    }
                    if (!claim.Answered && replies.Count != 0)
                    {
                        AddValidationError(report, "unanswered_conversation_exchange_has_reply", exchangeScope,
                            "A pending or abandoned claim has an owner reply.");
                    }
                    if (replies.Count == 1 && replies[0].Sequence <= claim.Sequence)
                    {
                        AddValidationError(report, "conversation_exchange_reply_precedes_claim", exchangeScope,
                            "The owner reply sequence does not follow its claim.");
                    }
                }
            }
        }
    }

    private static void AddValidationError(
        MemoryValidationReport report,
        string code,
        string scope,
        string message) => AddValidationIssue(report, report.Errors, code, scope, message);

    private static void AddValidationWarning(
        MemoryValidationReport report,
        string code,
        string scope,
        string message) => AddValidationIssue(report, report.Warnings, code, scope, message);

    private static void AddValidationIssue(
        MemoryValidationReport report,
        List<MemoryValidationIssue> destination,
        string code,
        string scope,
        string message)
    {
        if (report.Errors.Count + report.Warnings.Count >= MaxValidationIssues)
        {
            report.TruncatedIssues++;
            return;
        }
        destination.Add(new MemoryValidationIssue
        {
            Code = CleanId(code),
            Scope = CleanText(scope, 240),
            Message = CleanText(message, 600)
        });
    }

    private sealed class MemoryValidationReport
    {
        public int SchemaVersion { get; set; }
        public int ConversationSessionSchemaVersion { get; set; }
        public bool Configured { get; set; }
        public string OwnerFilter { get; set; } = string.Empty;
        public string GeneratedUtc { get; set; } = string.Empty;
        public bool Valid { get; set; }
        public Dictionary<string, int> Counts { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, bool> StoreWritable { get; set; } = new(StringComparer.Ordinal);
        public List<MemoryValidationIssue> Errors { get; set; } = new();
        public List<MemoryValidationIssue> Warnings { get; set; } = new();
        public int TruncatedIssues { get; set; }
    }

    private sealed class MemoryValidationIssue
    {
        public string Code { get; set; } = string.Empty;
        public string Scope { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }
}
