using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AI_NPCs.Shared.Memory;

public static partial class AIMemoryService
{
    private const int CrewProfileSchemaVersion = SchemaVersion;
    private const int MaxRecentActivities = 3;
    private const int MaxRecentCrewInteractionEventsPerPerspective = 12;
    private const int MaxSignificantCrewInteractionEventsPerPerspective = 5;
    private const int DetailedCrewInteractionRetentionSteps = 2;
    private const int MaxMusicRelationshipLevel = 7;

    private static readonly List<CrewInteractionEvent> CrewInteractionEvents = new();
    private static readonly Dictionary<string, CrewProfile> CrewProfiles = new(StringComparer.Ordinal);
    private static string crewProfilesFile = string.Empty;

    public static string RecordCrewInteraction(
        string actorId,
        string actorName,
        string targetId,
        string targetName,
        string interactionType,
        int units,
        string summary,
        double significance,
        int campaignStep,
        string roundId,
        string evidenceJson)
    {
        actorId = CleanId(actorId);
        targetId = CleanId(targetId);
        interactionType = CleanId(interactionType);
        if (!configured ||
            string.IsNullOrWhiteSpace(actorId) ||
            string.IsNullOrWhiteSpace(targetId) ||
            actorId == targetId ||
            !IsSupportedCrewInteraction(interactionType))
        {
            return string.Empty;
        }

        lock (Sync)
        {
            if (!configured) { return string.Empty; }
            actorName = CleanText(actorName, 160);
            targetName = CleanText(targetName, 160);
            units = Math.Max(1, units);
            campaignStep = Math.Max(0, campaignStep);
            roundId = CleanText(roundId, 200);
            significance = Math.Clamp(significance, 0.0, 1.0);

            EvidenceMetadata evidence = ParseEvidence(
                evidenceJson,
                "authoritative_telemetry",
                "direct_participant",
                "success",
                new[] { actorId },
                new[] { targetId });
            evidence.OutcomeCode = "success";

            // A linked authoritative event is an idempotency key. This matters
            // for armed assistance, which is emitted from the same death hook as
            // the combat record and must not double-count if that hook is retried.
            if (evidence.SourceEventIds.Count > 0)
            {
                CrewInteractionEvent? duplicate = CrewInteractionEvents.FirstOrDefault(existing =>
                    existing.InteractionType == interactionType &&
                    existing.ActorId == actorId &&
                    existing.TargetId == targetId &&
                    existing.Evidence.SourceEventIds.Intersect(
                        evidence.SourceEventIds,
                        StringComparer.Ordinal).Any());
                if (duplicate != null) { return duplicate.Id; }
            }

            CrewProfile actorProfile = GetOrCreateCrewProfileLocked(actorId, actorName);
            CrewProfile targetProfile = GetOrCreateCrewProfileLocked(targetId, targetName);
            RelationshipStats actorRelationship = GetOrCreateRelationshipLocked(actorProfile, targetId, targetName);
            RelationshipStats targetRelationship = GetOrCreateRelationshipLocked(targetProfile, actorId, actorName);
            if (!UpdateRelationshipCounters(
                actorRelationship,
                targetRelationship,
                interactionType,
                units,
                roundId,
                campaignStep))
            {
                // Repeated music in one mission may still provide a gameplay
                // buff, but it must not inflate the persistent relationship.
                return string.Empty;
            }
            actorRelationship.LastInteractionStep = campaignStep;
            targetRelationship.LastInteractionStep = campaignStep;

            string eventId = "crew_evt_" + Guid.NewGuid().ToString("N");
            long sequence = nextSequence++;
            string createdUtc = DateTime.UtcNow.ToString("O");
            string eventSummary = CleanText(summary, 1200);
            if (string.IsNullOrWhiteSpace(eventSummary))
            {
                eventSummary = BuildCrewInteractionSummary(actorName, targetName, interactionType, units);
            }
            var interactionEvent = new CrewInteractionEvent
            {
                Id = eventId,
                InteractionType = interactionType,
                ActorId = actorId,
                ActorName = actorName,
                TargetId = targetId,
                TargetName = targetName,
                Units = units,
                Summary = eventSummary,
                Significance = significance,
                CampaignStep = campaignStep,
                RoundId = roundId,
                Sequence = sequence,
                CreatedUtc = createdUtc,
                Evidence = evidence
            };
            CrewInteractionEvents.Add(interactionEvent);
            TrackCrewInteractionEventLocked(actorRelationship, interactionEvent);
            TrackCrewInteractionEventLocked(targetRelationship, interactionEvent);
            CompactCrewProfilesLocked(campaignStep);

            QueueEventAppendLocked(new EventRecord
            {
                SchemaVersion = SchemaVersion,
                Id = eventId,
                Sequence = sequence,
                EventType = "crew_interaction_" + interactionType,
                Summary = eventSummary,
                OwnerIds = new List<string> { actorId, targetId },
                EntityIds = new List<string> { actorId, targetId },
                Tags = new List<string> { "crew_interaction", interactionType },
                Provenance = "game_telemetry",
                Confidence = 1.0,
                Importance = significance,
                CampaignStep = campaignStep,
                RoundId = interactionEvent.RoundId,
                CreatedUtc = createdUtc,
                Terminal = true,
                WorkUnits = units,
                Evidence = evidence.Clone()
            });
            QueueCrewSnapshotLocked();
            Log($"crew interaction id={eventId} type={interactionType} actor={actorName} target={targetName} units={units} significance={significance:0.00}");
            return eventId;
        }
    }

    /// <summary>
    /// Advances the mission-based relationship clock. Music appreciation fades
    /// by one of seven internal degrees only when that same crewmate did not
    /// provide another musical benefit during the mission being completed.
    /// </summary>
    public static int AdvanceCrewRelationshipsAfterMission(int campaignStep, string roundId)
    {
        campaignStep = Math.Max(0, campaignStep);
        roundId = CleanText(roundId, 200);
        if (!configured || string.IsNullOrWhiteSpace(roundId)) { return 0; }

        lock (Sync)
        {
            if (!configured) { return 0; }
            int levelsDecayed = 0;
            bool changed = false;
            foreach (CrewProfile profile in CrewProfiles.Values)
            {
                foreach (RelationshipStats relationship in profile.Relationships.Values)
                {
                    relationship.Normalize();
                    if (relationship.LastMusicDecayRoundId == roundId) { continue; }
                    if (relationship.MusicAppreciationLevel <= 0 &&
                        relationship.MusicPerformanceLevel <= 0)
                    {
                        continue;
                    }

                    if (relationship.MusicAppreciationLevel > 0 &&
                        relationship.LastMusicAppreciationIncreaseRoundId != roundId)
                    {
                        relationship.MusicAppreciationLevel--;
                        levelsDecayed++;
                    }
                    if (relationship.MusicPerformanceLevel > 0 &&
                        relationship.LastMusicPerformanceIncreaseRoundId != roundId)
                    {
                        relationship.MusicPerformanceLevel--;
                        levelsDecayed++;
                    }
                    relationship.LastMusicDecayRoundId = roundId;
                    changed = true;
                }
            }

            if (changed)
            {
                CompactCrewProfilesLocked(campaignStep);
                QueueCrewSnapshotLocked();
                Log($"advanced music relationships round={roundId} decayedLevels={levelsDecayed}");
            }
            return levelsDecayed;
        }
    }

    public static string GetCrewProfileStatusJson(string ownerId = "")
    {
        ownerId = CleanId(ownerId);
        lock (Sync)
        {
            if (!string.IsNullOrWhiteSpace(ownerId))
            {
                return CrewProfiles.TryGetValue(ownerId, out CrewProfile? profile)
                    ? JsonSerializer.Serialize(profile.Clone(), JsonOptions)
                    : "{}";
            }

            return JsonSerializer.Serialize(new
            {
                crewProfiles = CrewProfiles.Count,
                relationshipProfiles = CrewProfiles.Values.Sum(profile => profile.Relationships.Count),
                crewInteractionEvents = CrewInteractionEvents.Count,
                recentActivities = CrewProfiles.Values.Sum(profile => profile.RecentActivities.Count)
            }, JsonOptions);
        }
    }

    private static bool RecordRecentActivityLocked(
        MemoryRecord memory,
        string resultCode,
        string resultText,
        int workUnits,
        int campaignStep)
    {
        ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
        if (activity.Phase != "ended") { return false; }

        CrewProfile profile = GetOrCreateCrewProfileLocked(memory.OwnerId, memory.OwnerName);
        string occurrenceKey = string.IsNullOrWhiteSpace(memory.MemoryKey)
            ? memory.Id
            : memory.MemoryKey;
        int occurrence = Math.Max(1, memory.OccurrenceCount);
        string occurrenceId = CleanText(
            occurrenceKey + "#" + occurrence,
            900).ToLowerInvariant();
        RecentActivity? recent = profile.RecentActivities.FirstOrDefault(
            entry => string.Equals(entry.Id, occurrenceId, StringComparison.Ordinal));
        if (recent == null)
        {
            recent = new RecentActivity { Id = occurrenceId };
            profile.RecentActivities.Add(recent);
        }

        recent.Command = activity.Kind;
        recent.Category = activity.Category;
        recent.Target = activity.Target;
        recent.RequesterId = activity.Origin.RequesterId;
        recent.RequesterName = activity.Origin.RequesterName;
        recent.EndReason = activity.EndReason;
        recent.ResultCode = NormalizeActivityResultCode(resultCode);
        recent.ResultText = CleanText(resultText, 1200);
        recent.LatestObservation = activity.Observations
            .OrderByDescending(observation => observation.Sequence)
            .Select(observation => observation.Text)
            .FirstOrDefault() ?? string.Empty;
        recent.WorkUnits = Math.Max(0, workUnits);
        recent.CampaignStep = Math.Max(0, campaignStep);
        recent.RoundId = CleanText(memory.RoundId, 200);
        recent.Sequence = memory.Sequence;
        recent.Normalize();
        profile.RecentActivities = profile.RecentActivities
            .OrderByDescending(entry => entry.Sequence)
            .Take(MaxRecentActivities)
            .ToList();

        Log($"recent activity owner={memory.OwnerId} kind={recent.Command} occurrence={occurrence} result={recent.ResultCode} retained={profile.RecentActivities.Count}");
        return true;
    }

    private static CrewProfile GetOrCreateCrewProfileLocked(string ownerId, string ownerName)
    {
        ownerId = CleanId(ownerId);
        if (!CrewProfiles.TryGetValue(ownerId, out CrewProfile? profile))
        {
            profile = new CrewProfile
            {
                OwnerId = ownerId,
                OwnerName = CleanText(ownerName, 160)
            };
            CrewProfiles[ownerId] = profile;
        }
        else if (!string.IsNullOrWhiteSpace(ownerName))
        {
            profile.OwnerName = CleanText(ownerName, 160);
        }
        profile.Normalize();
        return profile;
    }

    private static RelationshipStats GetOrCreateRelationshipLocked(
        CrewProfile profile,
        string otherId,
        string otherName)
    {
        otherId = CleanId(otherId);
        if (!profile.Relationships.TryGetValue(otherId, out RelationshipStats? relationship))
        {
            relationship = new RelationshipStats
            {
                OtherId = otherId,
                OtherName = CleanText(otherName, 160)
            };
            profile.Relationships[otherId] = relationship;
        }
        else if (!string.IsNullOrWhiteSpace(otherName))
        {
            relationship.OtherName = CleanText(otherName, 160);
        }
        relationship.Normalize();
        return relationship;
    }

    private static bool UpdateCrewProfileNameLocked(string ownerId, string ownerName)
    {
        ownerId = CleanId(ownerId);
        ownerName = CleanText(ownerName, 160);
        bool changed = false;
        if (CrewProfiles.TryGetValue(ownerId, out CrewProfile? profile) &&
            !string.IsNullOrWhiteSpace(ownerName) &&
            !string.Equals(profile.OwnerName, ownerName, StringComparison.Ordinal))
        {
            profile.OwnerName = ownerName;
            changed = true;
        }
        foreach (CrewProfile counterpart in CrewProfiles.Values)
        {
            if (counterpart.Relationships.TryGetValue(ownerId, out RelationshipStats? relationship) &&
                !string.IsNullOrWhiteSpace(ownerName) &&
                !string.Equals(relationship.OtherName, ownerName, StringComparison.Ordinal))
            {
                relationship.OtherName = ownerName;
                changed = true;
            }
        }
        return changed;
    }

    private static bool UpdateRelationshipCounters(
        RelationshipStats actor,
        RelationshipStats target,
        string interactionType,
        int units,
        string roundId,
        int campaignStep)
    {
        switch (interactionType)
        {
            case "rescue":
                actor.RescuedThem++;
                target.RescuedBy++;
                break;
            case "cpr":
                actor.CPRGivenTo++;
                target.CPRReceivedFrom++;
                break;
            case "cpr_hurt":
                actor.CPRGivenTo++;
                actor.CPRHurtThem++;
                target.CPRReceivedFrom++;
                target.CPRHurtBy++;
                break;
            case "cpr_skilled":
                actor.CPRGivenTo++;
                actor.SkilledCPRGivenTo++;
                target.CPRReceivedFrom++;
                target.SkilledCPRReceivedFrom++;
                break;
            case "arrest":
                actor.ArrestedThem++;
                target.ArrestedBy++;
                break;
            case "release":
                actor.ReleasedThem++;
                target.ReleasedBy++;
                break;
            case "harm":
                actor.HarmedThem += units;
                target.HarmedBy += units;
                break;
            case "medicine_beneficial":
                actor.BeneficialMedicineGivenTo++;
                target.BeneficialMedicineReceivedFrom++;
                break;
            case "medicine_harmful":
                actor.HarmfulMedicineGivenTo++;
                target.HarmfulMedicineReceivedFrom++;
                break;
            case "armed_assistance":
                actor.ArmedAssistanceGivenTo++;
                target.ArmedAssistanceReceivedFrom++;
                break;
            case "music_benefit":
                string missionKey = string.IsNullOrWhiteSpace(roundId)
                    ? "campaign_step:" + campaignStep
                    : roundId;
                if (target.LastMusicAppreciationIncreaseRoundId == missionKey)
                {
                    return false;
                }
                target.MusicAppreciationLevel = Math.Min(
                    MaxMusicRelationshipLevel,
                    target.MusicAppreciationLevel + 1);
                actor.MusicPerformanceLevel = Math.Min(
                    MaxMusicRelationshipLevel,
                    actor.MusicPerformanceLevel + 1);
                target.LastMusicAppreciationIncreaseRoundId = missionKey;
                actor.LastMusicPerformanceIncreaseRoundId = missionKey;
                break;
        }
        return true;
    }

    private static bool IsSupportedCrewInteraction(string interactionType) =>
        interactionType is "rescue" or "cpr" or "cpr_hurt" or "cpr_skilled" or
            "arrest" or "release" or "harm" or "medicine_beneficial" or
            "medicine_harmful" or "armed_assistance" or "music_benefit";

    private static bool IsStructuredTerminalOutcome(string outcomeCode) =>
        outcomeCode is "accepted" or "success" or "failure" or "partial" or "interrupted" or "cancelled";

    private static string BuildCrewInteractionSummary(
        string actorName,
        string targetName,
        string interactionType,
        int units)
    {
        return interactionType switch
        {
            "rescue" => $"{actorName} rescued {targetName}.",
            "cpr" => $"{actorName} resuscitated {targetName} with CPR.",
            "cpr_hurt" => $"{actorName} tried to help {targetName} with CPR, but the poor technique caused internal injury.",
            "cpr_skilled" => $"{actorName} gave {targetName} skilled CPR, for which {targetName} was highly grateful.",
            "arrest" => $"{actorName} arrested {targetName}.",
            "release" => $"{actorName} removed {targetName}'s handcuffs.",
            "harm" => $"{actorName} harmed {targetName}.",
            "medicine_beneficial" => $"{actorName} applied medicine that benefited {targetName}.",
            "medicine_harmful" => $"{actorName} applied medicine that harmed {targetName}.",
            "armed_assistance" => $"{actorName} came to {targetName}'s armed assistance.",
            "music_benefit" => $"{actorName}'s music made {targetName} feel better.",
            _ => $"{actorName} interacted with {targetName}."
        };
    }

    private static void TrackCrewInteractionEventLocked(
        RelationshipStats relationship,
        CrewInteractionEvent interactionEvent)
    {
        relationship.RecentEventIds.RemoveAll(id => id == interactionEvent.Id);
        relationship.RecentEventIds.Add(interactionEvent.Id);
        relationship.SignificantEventIds.RemoveAll(id => id == interactionEvent.Id);
        relationship.SignificantEventIds.Add(interactionEvent.Id);
        TrimSignificantCrewInteractionIdsLocked(relationship.SignificantEventIds);
    }

    private static void TrimSignificantCrewInteractionIdsLocked(List<string> ids)
    {
        List<CrewInteractionEvent> candidates = ids
            .Distinct(StringComparer.Ordinal)
            .Select(id => CrewInteractionEvents.FirstOrDefault(interactionEvent => interactionEvent.Id == id))
            .Where(interactionEvent => interactionEvent != null)
            .Cast<CrewInteractionEvent>()
            .ToList();
        double strongestScore = candidates.Count == 0 ? 0.0 : candidates.Max(interactionEvent => interactionEvent.Significance);
        List<string> retained = candidates
            .Where(interactionEvent => strongestScore <= 0.0 || interactionEvent.Significance >= strongestScore * 0.5)
            .OrderByDescending(interactionEvent => interactionEvent.Significance)
            .ThenByDescending(interactionEvent => interactionEvent.Sequence)
            .Take(MaxSignificantCrewInteractionEventsPerPerspective)
            .Select(interactionEvent => interactionEvent.Id)
            .ToList();
        ids.Clear();
        ids.AddRange(retained);
    }

    private static bool TrimRecentCrewInteractionIdsLocked(List<string> ids, int currentCampaignStep)
    {
        string before = string.Join("\u001f", ids);
        int oldestDetailedStep = Math.Max(0, currentCampaignStep - DetailedCrewInteractionRetentionSteps);
        List<string> retained = ids
            .Distinct(StringComparer.Ordinal)
            .Select(id => CrewInteractionEvents.FirstOrDefault(interactionEvent => interactionEvent.Id == id))
            .Where(interactionEvent => interactionEvent != null && interactionEvent.CampaignStep >= oldestDetailedStep)
            .Cast<CrewInteractionEvent>()
            .OrderByDescending(interactionEvent => interactionEvent.Sequence)
            .Take(MaxRecentCrewInteractionEventsPerPerspective)
            .OrderBy(interactionEvent => interactionEvent.Sequence)
            .Select(interactionEvent => interactionEvent.Id)
            .ToList();
        ids.Clear();
        ids.AddRange(retained);
        return before != string.Join("\u001f", ids);
    }

    private static bool CompactCrewProfilesLocked(int currentCampaignStep)
    {
        bool changed = false;
        foreach (CrewProfile profile in CrewProfiles.Values)
        {
            profile.Normalize();
            foreach (RelationshipStats relationship in profile.Relationships.Values)
            {
                changed |= TrimRecentCrewInteractionIdsLocked(relationship.RecentEventIds, currentCampaignStep);
                string significantBefore = string.Join("\u001f", relationship.SignificantEventIds);
                TrimSignificantCrewInteractionIdsLocked(relationship.SignificantEventIds);
                changed |= significantBefore != string.Join("\u001f", relationship.SignificantEventIds);
            }
            List<string> emptyRelationships = profile.Relationships
                .Where(entry => !entry.Value.HasMeaningfulHistory())
                .Select(entry => entry.Key)
                .ToList();
            foreach (string otherId in emptyRelationships)
            {
                changed |= profile.Relationships.Remove(otherId);
            }
        }

        HashSet<string> retainedEventIds = CrewProfiles.Values
            .SelectMany(profile => profile.Relationships.Values)
            .SelectMany(relationship => relationship.RecentEventIds.Concat(relationship.SignificantEventIds))
            .ToHashSet(StringComparer.Ordinal);
        int removed = CrewInteractionEvents.RemoveAll(interactionEvent => !retainedEventIds.Contains(interactionEvent.Id));
        if (removed > 0)
        {
            changed = true;
            Log($"compacted detailed crew interaction events={removed} retained={CrewInteractionEvents.Count}");
        }
        return changed;
    }

    private static bool RemoveCrewOwnerLocked(string ownerId)
    {
        ownerId = CleanId(ownerId);
        bool changed = CrewProfiles.Remove(ownerId);
        foreach (CrewProfile profile in CrewProfiles.Values)
        {
            changed |= profile.Relationships.Remove(ownerId);
        }
        int currentCampaignStep = CrewInteractionEvents.Count == 0
            ? 0
            : CrewInteractionEvents.Max(interactionEvent => interactionEvent.CampaignStep);
        changed |= CompactCrewProfilesLocked(currentCampaignStep);
        return changed;
    }

    private static void ClearCrewProfilesLocked()
    {
        CrewInteractionEvents.Clear();
        CrewProfiles.Clear();
    }

    private static int LoadCrewProfilesLocked()
    {
        ClearCrewProfilesLocked();
        int loadedSchema = 0;
        bool snapshotNeeded = !File.Exists(crewProfilesFile);
        crewStoreWritable = TryReadStoreLocked(
            crewProfilesFile,
            CrewProfileSchemaVersion,
            "crew profile",
            out CrewProfileStoreFile? store,
            out loadedSchema);
        if (crewStoreWritable && store != null)
        {
            try
            {
                CrewInteractionEvents.AddRange((store.Events ?? new List<CrewInteractionEvent>())
                    .Where(interactionEvent => interactionEvent != null));
                foreach (CrewInteractionEvent interactionEvent in CrewInteractionEvents)
                {
                    interactionEvent.Normalize();
                }
                CrewInteractionEvents.RemoveAll(interactionEvent => string.IsNullOrWhiteSpace(interactionEvent.Id));
                int removedItemTransfers = CrewInteractionEvents.RemoveAll(
                    interactionEvent => interactionEvent.InteractionType == "item_transfer");
                snapshotNeeded |= removedItemTransfers > 0;
                foreach (CrewProfile profile in (store.Profiles ?? new List<CrewProfile>())
                    .Where(profile => profile != null))
                {
                    bool hadLegacyRecentOrders = profile.LegacyRecentOrders is { Count: > 0 };
                    int recentActivitiesBeforeNormalize =
                        (profile.RecentActivities?.Count ?? 0) +
                        (profile.LegacyRecentOrders?.Count ?? 0);
                    profile.Normalize();
                    snapshotNeeded |= profile.RecentActivities!.Count != recentActivitiesBeforeNormalize ||
                        hadLegacyRecentOrders;
                    if (!string.IsNullOrWhiteSpace(profile.OwnerId))
                    {
                        CrewProfiles[profile.OwnerId] = profile;
                    }
                }
                nextSequence = Math.Max(nextSequence, store.NextSequence);
            }
            catch (Exception ex)
            {
                ClearCrewProfilesLocked();
                crewStoreWritable = false;
                Fail("crew profile store validation failed; writes disabled: " + ex.Message);
            }
        }
        if (CrewInteractionEvents.Count > 0)
        {
            nextSequence = Math.Max(nextSequence, CrewInteractionEvents.Max(interactionEvent => interactionEvent.Sequence) + 1);
        }
        int currentCampaignStep = CrewInteractionEvents.Count == 0
            ? CrewProfiles.Values
                .SelectMany(profile => profile.Relationships.Values)
                .Select(relationship => relationship.LastInteractionStep)
                .DefaultIfEmpty(0)
                .Max()
            : CrewInteractionEvents.Max(interactionEvent => interactionEvent.CampaignStep);
        snapshotNeeded |= CompactCrewProfilesLocked(currentCampaignStep);
        if (crewStoreWritable && snapshotNeeded) { QueueCrewSnapshotLocked(); }
        return loadedSchema;
    }

    private static void QueueCrewSnapshotLocked()
    {
        if (!crewStoreWritable || string.IsNullOrWhiteSpace(crewProfilesFile)) { return; }
        if (episodeActive)
        {
            episodeCrewDirty = true;
            return;
        }
        string path = crewProfilesFile;
        var snapshot = new CrewProfileStoreFile
        {
            SchemaVersion = CrewProfileSchemaVersion,
            NextSequence = nextSequence,
            Events = CrewInteractionEvents.Select(interactionEvent => interactionEvent.Clone()).ToList(),
            Profiles = CrewProfiles.Values.Select(profile => profile.Clone()).ToList()
        };
        QueuePersistence(() => WriteAtomic(path, JsonSerializer.Serialize(snapshot, JsonOptions)));
    }

    private sealed class CrewProfileStoreFile
    {
        public int SchemaVersion { get; set; } = CrewProfileSchemaVersion;
        public long NextSequence { get; set; } = 1;
        public List<CrewProfile> Profiles { get; set; } = new();
        public List<CrewInteractionEvent> Events { get; set; } = new();
    }

    private sealed class CrewProfile
    {
        public string OwnerId { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public List<RecentActivity> RecentActivities { get; set; } = new();
        [System.Text.Json.Serialization.JsonPropertyName("RecentOrders")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<RecentActivity>? LegacyRecentOrders { get; set; }
        public Dictionary<string, RelationshipStats> Relationships { get; set; } = new(StringComparer.Ordinal);

        public void Normalize()
        {
            OwnerId = CleanId(OwnerId);
            OwnerName = CleanText(OwnerName, 160);
            RecentActivities = (RecentActivities ?? new List<RecentActivity>())
                .Concat(LegacyRecentOrders ?? Enumerable.Empty<RecentActivity>())
                .Where(entry => entry != null)
                .Select(entry =>
                {
                    entry.Normalize();
                    return entry;
                })
                .Where(entry =>
                    !string.IsNullOrWhiteSpace(entry.Id))
                .GroupBy(entry => entry.Id, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(entry => entry.Sequence).First())
                .OrderByDescending(entry => entry.Sequence)
                .Take(MaxRecentActivities)
                .ToList();
            LegacyRecentOrders = null;
            Relationships = (Relationships ?? new Dictionary<string, RelationshipStats>())
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Value != null)
                .ToDictionary(
                    entry => CleanId(entry.Key),
                    entry =>
                    {
                        entry.Value.Normalize();
                        return entry.Value;
                    },
                    StringComparer.Ordinal);
        }

        public CrewProfile Clone()
        {
            Normalize();
            return new CrewProfile
            {
                OwnerId = OwnerId,
                OwnerName = OwnerName,
                RecentActivities = RecentActivities.Select(entry => entry.Clone()).ToList(),
                Relationships = Relationships.ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.Clone(),
                    StringComparer.Ordinal)
            };
        }
    }

    private sealed class RecentActivity
    {
        public string Id { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public string Category { get; set; } = "work";
        public string Target { get; set; } = string.Empty;
        public string RequesterId { get; set; } = string.Empty;
        public string RequesterName { get; set; } = string.Empty;
        public string EndReason { get; set; } = "ended";
        public string ResultCode { get; set; } = "none";
        public string ResultText { get; set; } = string.Empty;
        public string LatestObservation { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("OutcomeCode")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public string LegacyOutcomeCode { get; set; } = string.Empty;
        [System.Text.Json.Serialization.JsonPropertyName("OutcomeText")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public string LegacyOutcomeText { get; set; } = string.Empty;
        public int WorkUnits { get; set; }
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public long Sequence { get; set; }

        public void Normalize()
        {
            Id = CleanText(Id, 900).ToLowerInvariant();
            Command = CleanText(Command, 120).ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(Command)) { Command = "UNKNOWN"; }
            Category = NormalizeActivityCategory(Category, InferActivityCategory(Command));
            Target = CleanText(Target, 500);
            RequesterId = CleanId(RequesterId);
            RequesterName = CleanText(RequesterName, 160);
            EndReason = NormalizeActivityEndReason(EndReason, "ended");
            if (string.IsNullOrWhiteSpace(ResultCode) || ResultCode == "none")
            {
                ResultCode = NormalizeActivityResultCode(LegacyOutcomeCode);
            }
            else
            {
                ResultCode = NormalizeActivityResultCode(ResultCode);
            }
            if (string.IsNullOrWhiteSpace(ResultText)) { ResultText = LegacyOutcomeText; }
            ResultText = CleanText(ResultText, 1200);
            LatestObservation = CleanText(LatestObservation, 1200);
            if (string.IsNullOrWhiteSpace(LatestObservation)) { LatestObservation = ResultText; }
            LegacyOutcomeCode = string.Empty;
            LegacyOutcomeText = string.Empty;
            WorkUnits = Math.Max(0, WorkUnits);
            CampaignStep = Math.Max(0, CampaignStep);
            RoundId = CleanText(RoundId, 200);
            Sequence = Math.Max(0, Sequence);
        }

        public RecentActivity Clone()
        {
            Normalize();
            return new RecentActivity
            {
                Id = Id,
                Command = Command,
                Category = Category,
                Target = Target,
                RequesterId = RequesterId,
                RequesterName = RequesterName,
                EndReason = EndReason,
                ResultCode = ResultCode,
                ResultText = ResultText,
                LatestObservation = LatestObservation,
                WorkUnits = WorkUnits,
                CampaignStep = CampaignStep,
                RoundId = RoundId,
                Sequence = Sequence
            };
        }
    }

    private sealed class RelationshipStats
    {
        public string OtherId { get; set; } = string.Empty;
        public string OtherName { get; set; } = string.Empty;
        public int RescuedBy { get; set; }
        public int RescuedThem { get; set; }
        public int CPRReceivedFrom { get; set; }
        public int CPRGivenTo { get; set; }
        public int CPRHurtBy { get; set; }
        public int CPRHurtThem { get; set; }
        public int SkilledCPRReceivedFrom { get; set; }
        public int SkilledCPRGivenTo { get; set; }
        public int ArrestedBy { get; set; }
        public int ArrestedThem { get; set; }
        public int ReleasedBy { get; set; }
        public int ReleasedThem { get; set; }
        public int HarmedBy { get; set; }
        public int HarmedThem { get; set; }
        public int BeneficialMedicineReceivedFrom { get; set; }
        public int BeneficialMedicineGivenTo { get; set; }
        public int HarmfulMedicineReceivedFrom { get; set; }
        public int HarmfulMedicineGivenTo { get; set; }
        public int ArmedAssistanceReceivedFrom { get; set; }
        public int ArmedAssistanceGivenTo { get; set; }
        public int MusicAppreciationLevel { get; set; }
        public int MusicPerformanceLevel { get; set; }
        public string LastMusicAppreciationIncreaseRoundId { get; set; } = string.Empty;
        public string LastMusicPerformanceIncreaseRoundId { get; set; } = string.Empty;
        public string LastMusicDecayRoundId { get; set; } = string.Empty;
        public int LastInteractionStep { get; set; }
        public List<string> RecentEventIds { get; set; } = new();
        public List<string> SignificantEventIds { get; set; } = new();

        public void Normalize()
        {
            OtherId = CleanId(OtherId);
            OtherName = CleanText(OtherName, 160);
            RescuedBy = Math.Max(0, RescuedBy);
            RescuedThem = Math.Max(0, RescuedThem);
            CPRReceivedFrom = Math.Max(0, CPRReceivedFrom);
            CPRGivenTo = Math.Max(0, CPRGivenTo);
            CPRHurtBy = Math.Max(0, CPRHurtBy);
            CPRHurtThem = Math.Max(0, CPRHurtThem);
            SkilledCPRReceivedFrom = Math.Max(0, SkilledCPRReceivedFrom);
            SkilledCPRGivenTo = Math.Max(0, SkilledCPRGivenTo);
            ArrestedBy = Math.Max(0, ArrestedBy);
            ArrestedThem = Math.Max(0, ArrestedThem);
            ReleasedBy = Math.Max(0, ReleasedBy);
            ReleasedThem = Math.Max(0, ReleasedThem);
            HarmedBy = Math.Max(0, HarmedBy);
            HarmedThem = Math.Max(0, HarmedThem);
            BeneficialMedicineReceivedFrom = Math.Max(0, BeneficialMedicineReceivedFrom);
            BeneficialMedicineGivenTo = Math.Max(0, BeneficialMedicineGivenTo);
            HarmfulMedicineReceivedFrom = Math.Max(0, HarmfulMedicineReceivedFrom);
            HarmfulMedicineGivenTo = Math.Max(0, HarmfulMedicineGivenTo);
            ArmedAssistanceReceivedFrom = Math.Max(0, ArmedAssistanceReceivedFrom);
            ArmedAssistanceGivenTo = Math.Max(0, ArmedAssistanceGivenTo);
            MusicAppreciationLevel = Math.Clamp(MusicAppreciationLevel, 0, MaxMusicRelationshipLevel);
            MusicPerformanceLevel = Math.Clamp(MusicPerformanceLevel, 0, MaxMusicRelationshipLevel);
            LastMusicAppreciationIncreaseRoundId = CleanText(LastMusicAppreciationIncreaseRoundId, 200);
            LastMusicPerformanceIncreaseRoundId = CleanText(LastMusicPerformanceIncreaseRoundId, 200);
            LastMusicDecayRoundId = CleanText(LastMusicDecayRoundId, 200);
            LastInteractionStep = Math.Max(0, LastInteractionStep);
            RecentEventIds = (RecentEventIds ?? new List<string>())
                .Select(id => CleanText(id, 200))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            SignificantEventIds = (SignificantEventIds ?? new List<string>())
                .Select(id => CleanText(id, 200))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        public bool HasMeaningfulHistory()
        {
            Normalize();
            return RescuedBy > 0 ||
                RescuedThem > 0 ||
                CPRReceivedFrom > 0 ||
                CPRGivenTo > 0 ||
                CPRHurtBy > 0 ||
                CPRHurtThem > 0 ||
                SkilledCPRReceivedFrom > 0 ||
                SkilledCPRGivenTo > 0 ||
                ArrestedBy > 0 ||
                ArrestedThem > 0 ||
                ReleasedBy > 0 ||
                ReleasedThem > 0 ||
                HarmedBy > 0 ||
                HarmedThem > 0 ||
                BeneficialMedicineReceivedFrom > 0 ||
                BeneficialMedicineGivenTo > 0 ||
                HarmfulMedicineReceivedFrom > 0 ||
                HarmfulMedicineGivenTo > 0 ||
                ArmedAssistanceReceivedFrom > 0 ||
                ArmedAssistanceGivenTo > 0 ||
                MusicAppreciationLevel > 0 ||
                MusicPerformanceLevel > 0 ||
                RecentEventIds.Count > 0 ||
                SignificantEventIds.Count > 0;
        }

        public RelationshipStats Clone()
        {
            Normalize();
            return new RelationshipStats
            {
                OtherId = OtherId,
                OtherName = OtherName,
                RescuedBy = RescuedBy,
                RescuedThem = RescuedThem,
                CPRReceivedFrom = CPRReceivedFrom,
                CPRGivenTo = CPRGivenTo,
                CPRHurtBy = CPRHurtBy,
                CPRHurtThem = CPRHurtThem,
                SkilledCPRReceivedFrom = SkilledCPRReceivedFrom,
                SkilledCPRGivenTo = SkilledCPRGivenTo,
                ArrestedBy = ArrestedBy,
                ArrestedThem = ArrestedThem,
                ReleasedBy = ReleasedBy,
                ReleasedThem = ReleasedThem,
                HarmedBy = HarmedBy,
                HarmedThem = HarmedThem,
                BeneficialMedicineReceivedFrom = BeneficialMedicineReceivedFrom,
                BeneficialMedicineGivenTo = BeneficialMedicineGivenTo,
                HarmfulMedicineReceivedFrom = HarmfulMedicineReceivedFrom,
                HarmfulMedicineGivenTo = HarmfulMedicineGivenTo,
                ArmedAssistanceReceivedFrom = ArmedAssistanceReceivedFrom,
                ArmedAssistanceGivenTo = ArmedAssistanceGivenTo,
                MusicAppreciationLevel = MusicAppreciationLevel,
                MusicPerformanceLevel = MusicPerformanceLevel,
                LastMusicAppreciationIncreaseRoundId = LastMusicAppreciationIncreaseRoundId,
                LastMusicPerformanceIncreaseRoundId = LastMusicPerformanceIncreaseRoundId,
                LastMusicDecayRoundId = LastMusicDecayRoundId,
                LastInteractionStep = LastInteractionStep,
                RecentEventIds = RecentEventIds.ToList(),
                SignificantEventIds = SignificantEventIds.ToList()
            };
        }
    }

    private sealed class CrewInteractionEvent
    {
        public string Id { get; set; } = string.Empty;
        public string InteractionType { get; set; } = string.Empty;
        public string ActorId { get; set; } = string.Empty;
        public string ActorName { get; set; } = string.Empty;
        public string TargetId { get; set; } = string.Empty;
        public string TargetName { get; set; } = string.Empty;
        public int Units { get; set; }
        public string Summary { get; set; } = string.Empty;
        public double Significance { get; set; }
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public string CreatedUtc { get; set; } = string.Empty;
        public EvidenceMetadata Evidence { get; set; } = new();

        public void Normalize()
        {
            Id = CleanText(Id, 200);
            InteractionType = CleanId(InteractionType);
            ActorId = CleanId(ActorId);
            ActorName = CleanText(ActorName, 160);
            TargetId = CleanId(TargetId);
            TargetName = CleanText(TargetName, 160);
            Units = Math.Max(1, Units);
            Summary = CleanText(Summary, 1200);
            Significance = Math.Clamp(Significance, 0.0, 1.0);
            CampaignStep = Math.Max(0, CampaignStep);
            RoundId = CleanText(RoundId, 200);
            CreatedUtc = CleanText(CreatedUtc, 80);
            Evidence ??= new EvidenceMetadata();
            Evidence.Normalize();
        }

        public CrewInteractionEvent Clone()
        {
            Normalize();
            return new CrewInteractionEvent
            {
                Id = Id,
                InteractionType = InteractionType,
                ActorId = ActorId,
                ActorName = ActorName,
                TargetId = TargetId,
                TargetName = TargetName,
                Units = Units,
                Summary = Summary,
                Significance = Significance,
                CampaignStep = CampaignStep,
                RoundId = RoundId,
                Sequence = Sequence,
                CreatedUtc = CreatedUtc,
                Evidence = Evidence.Clone()
            };
        }
    }
}
