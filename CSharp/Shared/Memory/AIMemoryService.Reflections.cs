using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AI_NPCs.Shared.Memory;

public static partial class AIMemoryService
{
    private const int MaxReflectionCharacters = 700;
    private const int MaxReflectionSources = 8;
    private const int MaxReflectionThemes = 4;
    private const double ReflectionConfidence = 0.45;
    private const double ReflectionImportance = 0.60;
    private const double ReflectionSourceThreshold = 1.15;
    private const int MaxReflectionWorkSources = 4;
    private const int MaxReflectionCombatSources = 2;
    private const int MaxReflectionCrewSources = 2;
    private const double MinimumReflectionDialogueScore = 0.28;

    private static readonly HashSet<string> ReflectionThemeVocabulary =
        new(StringComparer.Ordinal)
        {
            "work",
            "crew",
            "combat",
            "dialogue"
        };

    private static readonly Regex ReflectionNumberPattern = new(
        @"(?<![\p{L}\p{N}_])\d+(?:[.,]\d+)?(?![\p{L}\p{N}_])",
        RegexOptions.CultureInvariant);

    private static readonly Regex ReflectionProperNamePattern = new(
        @"\b\p{Lu}[\p{L}\p{M}'\u2019\u2013-]{1,}(?:\s+\p{Lu}[\p{L}\p{M}'\u2019\u2013-]{1,})+\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex ReflectionCapitalizedWordPattern = new(
        @"\b\p{Lu}[\p{L}\p{M}'\u2019\u2013-]{1,}\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex ReflectionSourceLeakPattern = new(
        @"(?<![\p{L}\p{N}_])(?:evt|combat)_[\p{L}\p{N}_-]+|(?<![\p{L}\p{N}_])S[1-8](?![\p{L}\p{N}_])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly string[][] ReflectionControlledFactGroups =
    {
        new[] { "kill", "killed", "killing", "slay", "slain", "slew" },
        new[] { "witness", "witnessed" },
        new[] { "die", "died", "dead", "death" },
        new[] { "repair", "repaired", "fix", "fixed" },
        new[] { "craft", "crafted", "fabricate", "fabricated" },
        new[] { "get", "fetch", "fetched", "retrieve", "retrieved", "bring", "brought" },
        new[] { "store", "stored", "storing", "stow", "stowed" },
        new[] { "give", "gave", "take", "took", "handed", "transfer", "transferred" },
        new[] { "rescue", "rescued", "revive", "revived", "resuscitate", "resuscitated", "cpr" },
        new[] { "arrest", "arrested", "release", "released", "uncuff", "uncuffed" },
        new[] { "mine", "mined", "mining" },
        new[] { "gather", "gathered", "gathering" },
        new[] { "deconstruct", "deconstructed", "deconstruction" },
        new[] { "success", "successful", "succeed", "succeeded", "complete", "completed", "finish", "finished" },
        new[] { "fail", "failed", "failure", "unsuccessful" },
        new[] { "partial", "partially" },
        new[] { "interrupt", "interrupted" },
        new[] { "cancel", "cancelled", "canceled" }
    };

    private static readonly HashSet<string> ReflectionClaimAttributionTokens =
        new(StringComparer.Ordinal)
        {
            "said", "told", "claimed", "reported", "heard", "according",
            "mentioned", "noted", "warned", "thanked"
        };

    private static readonly HashSet<string> ReflectionGenericAnchorTokens =
        new(StringComparer.Ordinal)
        {
            "the", "and", "that", "this", "with", "from", "into", "during", "after", "before",
            "you", "your", "yours", "were", "was", "are", "had", "have", "has", "did", "done",
            "task", "tasks", "assignment", "assignments", "assigned", "concerned", "recorded", "report",
            "reported", "outcome", "unit", "units", "work", "expedition", "crew", "crewmember", "captain",
            "said"
        };

    private static long reflectionCandidateScans;
    private static long reflectionCandidatesBuilt;
    private static long reflectionCompletions;
    private static long reflectionRetries;
    private static long reflectionRejections;
    private static long reflectionStores;
    private static string lastReflectionFailure = string.Empty;

    public static string BuildReflectionCandidatesJson(string roundId, string voiceContextsJson)
    {
        roundId = CleanText(roundId, 200);
        if (!configured || string.IsNullOrWhiteSpace(roundId)) { return "[]"; }

        try
        {
            List<ReflectionVoiceContext> voiceContexts = ParseReflectionVoiceContexts(voiceContextsJson);
            var candidates = new List<object>();
            lock (Sync)
            {
                reflectionCandidateScans++;
                foreach (ReflectionVoiceContext voice in voiceContexts)
                {
                    if (!Owners.TryGetValue(voice.OwnerId, out OwnerInfo? owner)) { continue; }
                    if (Memories.Any(memory =>
                        memory.OwnerId == voice.OwnerId &&
                        memory.RoundId == roundId &&
                        memory.EventType == "expedition_reflection" &&
                        (memory.Status == "active" || memory.Status == "pending_embedding")))
                    {
                        continue;
                    }

                    List<ReflectionSource> sources = SelectReflectionSourcesLocked(voice.OwnerId, roundId);
                    if (sources.Count == 0) { continue; }

                    string prompt = BuildReflectionPrompt(owner, voice, sources);
                    candidates.Add(new
                    {
                        ownerId = voice.OwnerId,
                        ownerName = owner.Name,
                        roundId,
                        prompt,
                        priorityScore = sources.Sum(source => source.Score),
                        eligibleSourceIds = sources.Select(source => source.Id).ToArray()
                    });
                }
                reflectionCandidatesBuilt += candidates.Count;
            }

            return JsonSerializer.Serialize(candidates, LuaTransportJsonOptions);
        }
        catch (Exception ex)
        {
            lock (Sync) { lastReflectionFailure = CleanText(ex.Message, 600); }
            Fail("reflection candidate generation failed: " + ex.Message);
            return "[]";
        }
    }

    public static string BuildReflectionSelectionPreviewJson(string ownerId, string roundId)
    {
        ownerId = CleanId(ownerId);
        roundId = CleanText(roundId, 200);
        lock (Sync)
        {
            if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(roundId))
            {
                return string.Empty;
            }

            // The settings preview stays entirely in runtime memory. The explicit
            // diagnostic command below remains available when a durable trace is wanted.
            return JsonSerializer.Serialize(
                BuildReflectionSelectionPacketLocked(ownerId, roundId),
                LuaTransportJsonOptions);
        }
    }

    public static string WriteReflectionSelectionTrace(string ownerId, string roundId)
    {
        ownerId = CleanId(ownerId);
        roundId = CleanText(roundId, 200);
        string directory;
        string contents;
        lock (Sync)
        {
            if (!configured || string.IsNullOrWhiteSpace(storeDirectory) ||
                string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(roundId))
            {
                return string.Empty;
            }

            directory = storeDirectory;
            contents = JsonSerializer.Serialize(
                BuildReflectionSelectionPacketLocked(ownerId, roundId),
                new JsonSerializerOptions { WriteIndented = true });
        }

        try
        {
            string path = Path.Combine(directory, "MemoryReflectionSelection_" + ownerId + ".json");
            WriteAtomic(path, contents);
            return path;
        }
        catch (Exception ex)
        {
            Fail("reflection selection trace write failed: " + ex.Message);
            return string.Empty;
        }
    }

    private static object BuildReflectionSelectionPacketLocked(string ownerId, string roundId)
    {
        List<ReflectionSource> pool = BuildReflectionSourcePoolLocked(ownerId, roundId);
        List<ReflectionSource> selected = SelectReflectionSourcesFromPool(pool);
        var selectedIds = selected.Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
        var selectedDedupKeys = selected
            .Select(source => source.DedupKey)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.Ordinal);
        return new
        {
            ownerId,
            ownerName = Owners.TryGetValue(ownerId, out OwnerInfo? owner) ? owner.Name : string.Empty,
            roundId,
            generatedUtc = DateTime.UtcNow.ToString("O"),
            limits = new
            {
                total = MaxReflectionSources,
                work = MaxReflectionWorkSources,
                combat = MaxReflectionCombatSources,
                crew = MaxReflectionCrewSources,
                dialogue = 1,
                minimumDialogueScore = MinimumReflectionDialogueScore
            },
            candidates = pool.Select(source => new
            {
                source.Id,
                source.Category,
                source.EvidenceLabel,
                source.Text,
                source.Score,
                source.Sequence,
                source.PersonalCombat,
                source.DedupKey,
                selected = selectedIds.Contains(source.Id),
                reason = selectedIds.Contains(source.Id)
                    ? "selected"
                    : source.Category == "dialogue" && source.Score < MinimumReflectionDialogueScore
                        ? "dialogue below salience threshold"
                        : !string.IsNullOrWhiteSpace(source.DedupKey) && selectedDedupKeys.Contains(source.DedupKey)
                            ? "deduplicated by expedition event"
                            : "not selected after category balancing"
            }).ToArray(),
            selected = selected.Select(source => new
            {
                source.Id,
                source.Category,
                source.Text,
                source.Score
            }).ToArray()
        };
    }

    public static string CompleteReflection(
        string ownerId,
        string roundId,
        string responseJson,
        int attempt)
    {
        ownerId = CleanId(ownerId);
        roundId = CleanText(roundId, 200);
        attempt = Math.Max(0, attempt);
        if (!configured || string.IsNullOrWhiteSpace(ownerId) || string.IsNullOrWhiteSpace(roundId))
        {
            return SerializeReflectionResult("rejected", "Memory service or reflection identity is unavailable.");
        }

        try
        {
            lock (Sync)
            {
                reflectionCompletions++;
                if (!Owners.TryGetValue(ownerId, out OwnerInfo? owner))
                {
                    return RejectReflectionLocked(attempt, "The reflection owner is no longer registered.");
                }
                if (Memories.Any(memory =>
                    memory.OwnerId == ownerId &&
                    memory.RoundId == roundId &&
                    memory.EventType == "expedition_reflection" &&
                    (memory.Status == "active" || memory.Status == "pending_embedding")))
                {
                    return SerializeReflectionResult("stored", string.Empty);
                }

                List<ReflectionSource> sources = SelectReflectionSourcesLocked(ownerId, roundId);
                if (sources.Count == 0)
                {
                    return RejectReflectionLocked(attempt, "The committed source events are no longer eligible.");
                }

                if (!TryParseReflectionResponse(
                    responseJson,
                    sources,
                    owner.Name,
                    out ReflectionResponse? response,
                    out ReflectionValidationFailure validationFailure))
                {
                    return RejectReflectionLocked(
                        attempt,
                        validationFailure.Message,
                        validationFailure.Code,
                        validationFailure.OffendingValue);
                }

                Dictionary<string, ReflectionSource> sourcesById =
                    sources.ToDictionary(source => source.Id, StringComparer.Ordinal);
                List<ReflectionSource> citedSources = response!.SourceEventIds
                    .Select(sourceId => sourcesById[sourceId])
                    .ToList();
                int campaignStep = citedSources.Max(source => source.CampaignStep);
                List<string> entityIds = citedSources
                    .SelectMany(source => source.EntityIds)
                    .Append(ownerId)
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.Ordinal)
                    .Take(32)
                    .ToList();
                List<string> tags = response.Themes
                    .Append("reflection")
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var evidence = new EvidenceMetadata
                {
                    EpistemicStatus = "generated_reflection",
                    Perception = "not_applicable",
                    OutcomeCode = "none",
                    SourceEventIds = response.SourceEventIds.ToList(),
                    SubjectIds = new List<string> { ownerId },
                    TargetIds = new List<string>(),
                    Location = new LocationSnapshot()
                };

                string eventId = RecordMemoryLocked(
                    new[] { owner },
                    response.Reflection,
                    "episodic",
                    "expedition_reflection",
                    "llm_reflection",
                    ReflectionConfidence,
                    ReflectionImportance,
                    false,
                    campaignStep,
                    roundId,
                    tags,
                    entityIds,
                    evidence);
                bool stored = !string.IsNullOrWhiteSpace(eventId) && Memories.Any(memory =>
                    memory.OwnerId == ownerId &&
                    memory.EventId == eventId &&
                    memory.EventType == "expedition_reflection");
                if (!stored)
                {
                    return RejectReflectionLocked(
                        attempt: 1,
                        error: "The validated reflection could not be added to the memory store.");
                }

                reflectionStores++;
                lastReflectionFailure = string.Empty;
                Log(
                    $"reflection stored owner={ownerId} round={roundId} " +
                    $"sources={response.SourceEventIds.Count} themes={string.Join(",", response.Themes)}");
                return SerializeReflectionResult("stored", string.Empty, eventId);
            }
        }
        catch (Exception ex)
        {
            lock (Sync)
            {
                lastReflectionFailure = CleanText(ex.Message, 600);
                reflectionRejections++;
            }
            Fail("reflection completion failed: " + ex.Message);
            return SerializeReflectionResult("rejected", ex.Message);
        }
    }

    private static string RejectReflectionLocked(
        int attempt,
        string error,
        string errorCode = "reflection_validation_failed",
        string offendingValue = "")
    {
        error = CleanText(error, 600);
        errorCode = CleanId(errorCode);
        offendingValue = CleanText(offendingValue, 240);
        lastReflectionFailure = error;
        if (attempt < 1)
        {
            reflectionRetries++;
            Log("reflection retry requested: " + error);
            return SerializeReflectionResult("retry", error, errorCode: errorCode, offendingValue: offendingValue);
        }

        reflectionRejections++;
        Log("reflection rejected: " + error);
        return SerializeReflectionResult("rejected", error, errorCode: errorCode, offendingValue: offendingValue);
    }

    private static string SerializeReflectionResult(
        string status,
        string error,
        string eventId = "",
        string errorCode = "",
        string offendingValue = "")
    {
        return JsonSerializer.Serialize(new
        {
            status,
            error = CleanText(error, 600),
            eventId = CleanText(eventId, 160),
            errorCode = CleanId(errorCode),
            offendingValue = CleanText(offendingValue, 240)
        }, LuaTransportJsonOptions);
    }

    private static List<ReflectionVoiceContext> ParseReflectionVoiceContexts(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) { return new List<ReflectionVoiceContext>(); }
        try
        {
            List<ReflectionVoiceContext>? contexts =
                JsonSerializer.Deserialize<List<ReflectionVoiceContext>>(json, JsonOptions);
            if (contexts == null) { return new List<ReflectionVoiceContext>(); }

            foreach (ReflectionVoiceContext context in contexts) { context.Normalize(); }
            return contexts
                .Where(context => !string.IsNullOrWhiteSpace(context.OwnerId))
                .GroupBy(context => context.OwnerId, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(64)
                .ToList();
        }
        catch
        {
            return new List<ReflectionVoiceContext>();
        }
    }

    private static List<ReflectionSource> SelectReflectionSourcesLocked(string ownerId, string roundId)
    {
        return SelectReflectionSourcesFromPool(BuildReflectionSourcePoolLocked(ownerId, roundId));
    }

    private static List<ReflectionSource> BuildReflectionSourcePoolLocked(string ownerId, string roundId)
    {
        var candidates = new List<ReflectionSource>();

        candidates.AddRange(Memories
            .Where(memory =>
                memory.OwnerId == ownerId &&
                memory.RoundId == roundId &&
                IsActivityMemory(memory) &&
                ActivityPhase(memory) == "ended" &&
                (memory.Status == "active" || memory.Status == "pending_embedding"))
            .Select(memory =>
            {
                ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
                string resultCode = activity.Result?.Classification ?? "none";
                double resultScore = resultCode switch
                {
                    "partial" => 0.70,
                    "failure" => 0.65,
                    "success" => 0.55,
                    _ => 0.30
                };
                return new ReflectionSource
                {
                    Id = memory.EventId,
                    Category = "work",
                    EvidenceLabel = "recorded mission activity",
                    Text = BuildReflectionActivitySource(memory),
                    Score = resultScore +
                        Math.Clamp(memory.Importance, 0.0, 1.0) * 0.20 +
                        Math.Min(5, Math.Max(0, memory.OrderWorkUnits)) * 0.04 +
                        Math.Min(4, activity.Observations.Count) * 0.03,
                    CampaignStep = memory.CampaignStep,
                    Sequence = memory.Sequence,
                    DedupKey = memory.OrderCommand == "ENTER_BEACON"
                        ? "work:enter_beacon"
                        : "work:" + memory.EventId,
                    EntityIds = memory.EntityIds.ToList(),
                    GroundingTerms = new List<string>
                    {
                        memory.OwnerName,
                        memory.RequesterName,
                        memory.OrderCommand,
                        memory.OrderTarget,
                        activity.EndReason,
                        resultCode,
                        activity.Result?.Summary ?? string.Empty,
                        string.Join(" ", activity.Observations.Select(observation => observation.Text))
                    }
                };
            }));

        candidates.AddRange(CombatEvents
            .Where(combatEvent =>
                combatEvent.RoundId == roundId &&
                (combatEvent.KillerOwnerId == ownerId ||
                    combatEvent.WitnessOwnerIds.Contains(ownerId, StringComparer.Ordinal)))
            .Select(combatEvent =>
            {
                bool personalKill = combatEvent.KillerOwnerId == ownerId;
                string action = personalKill
                    ? $"You killed {combatEvent.VictimName} with {combatEvent.WeaponName}."
                    : $"{combatEvent.KillerName} killed {combatEvent.VictimName} with {combatEvent.WeaponName}; you witnessed it.";
                return new ReflectionSource
                {
                    Id = combatEvent.Id,
                    Category = "combat",
                    EvidenceLabel = "authoritative combat telemetry",
                    Text = CleanText(action, 700),
                    Score = 0.55 + Math.Min(0.45, Math.Max(0.0, combatEvent.Significance) / 500.0 * 0.45),
                    CampaignStep = combatEvent.CampaignStep,
                    Sequence = combatEvent.Sequence,
                    PersonalCombat = personalKill,
                    DedupKey = "combat:" + combatEvent.Id,
                    GroundingTerms = new List<string>
                    {
                        combatEvent.KillerName,
                        combatEvent.VictimName,
                        combatEvent.VictimSpecies,
                        combatEvent.WeaponName,
                        combatEvent.WeaponIdentifier
                    },
                    EntityIds = new[]
                    {
                        combatEvent.KillerOwnerId,
                        combatEvent.VictimSpecies,
                        combatEvent.WeaponIdentifier
                    }
                    .Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.Ordinal)
                    .ToList()
                };
            }));

        candidates.AddRange(CrewInteractionEvents
            .Where(interaction =>
                interaction.RoundId == roundId &&
                (interaction.ActorId == ownerId || interaction.TargetId == ownerId))
            .Select(interaction => new ReflectionSource
            {
                Id = interaction.Id,
                Category = "crew",
                EvidenceLabel = "authoritative crew interaction",
                Text = CleanText(interaction.Summary, 700),
                Score = 0.45 + Math.Clamp(interaction.Significance, 0.0, 1.0) * 0.55,
                CampaignStep = interaction.CampaignStep,
                Sequence = interaction.Sequence,
                DedupKey = interaction.InteractionType == "armed_assistance"
                    ? (interaction.Evidence.SourceEventIds
                        .Where(sourceId => CombatEvents.Any(combatEvent => combatEvent.Id == sourceId))
                        .Select(sourceId => "combat:" + sourceId)
                        .FirstOrDefault() ?? "crew:" + interaction.Id)
                    : "crew:" + interaction.Id,
                GroundingTerms = new List<string>
                {
                    interaction.InteractionType,
                    interaction.ActorName,
                    interaction.TargetName
                },
                EntityIds = new List<string> { interaction.ActorId, interaction.TargetId }
            }));

        candidates.AddRange(Memories
            .Where(memory =>
                memory.OwnerId == ownerId &&
                memory.RoundId == roundId &&
                memory.EventType == "crew_death" &&
                (memory.Status == "active" || memory.Status == "pending_embedding"))
            .Select(memory => new ReflectionSource
            {
                Id = memory.EventId,
                Category = "crew",
                EvidenceLabel = "authoritative crew telemetry",
                Text = CleanText(memory.Summary, 700),
                Score = 0.85 + Math.Clamp(memory.Importance, 0.0, 1.0) * 0.25,
                CampaignStep = memory.CampaignStep,
                Sequence = memory.Sequence,
                DedupKey = "crew_death:" + memory.EventId,
                GroundingTerms = memory.Tags
                    .Concat(memory.EntityIds)
                    .Append(memory.Summary)
                    .ToList(),
                EntityIds = memory.EntityIds.ToList()
            }));

        candidates.AddRange(Memories
            .Where(memory =>
                memory.OwnerId == ownerId &&
                memory.RoundId == roundId &&
                memory.EventType == "conversation" &&
                memory.Dialogue != null &&
                memory.Dialogue.Exchanges.Count > 0 &&
                (memory.Status == "active" || memory.Status == "pending_embedding"))
            .SelectMany(memory => memory.Dialogue!.Exchanges.Select((exchange, index) =>
            {
                string claim = CleanText(exchange.PlayerClaim, 600);
                int tokenCount = Tokenize(claim).Count;
                double dialogueScore = 0.22 + Math.Min(0.28, tokenCount * 0.015);
                if (IsQuestionText(claim)) { dialogueScore -= 0.18; }
                if (tokenCount < 4) { dialogueScore -= 0.08; }
                dialogueScore += Math.Min(0.02, index * 0.001);
                return new ReflectionSource
                {
                    Id = memory.EventId,
                    Category = "dialogue",
                    EvidenceLabel = "unverified recorded dialogue",
                    Text = CleanText($"{memory.Dialogue.SpeakerName} said: \"{claim}\"", 700),
                    Score = Math.Max(0.0, dialogueScore),
                    CampaignStep = memory.CampaignStep,
                    Sequence = memory.Sequence,
                    DedupKey = "dialogue:" + memory.EventId,
                    AttributionName = memory.Dialogue.SpeakerName,
                    GroundingTerms = new List<string> { memory.Dialogue.SpeakerName, claim },
                    EntityIds = memory.EntityIds.ToList()
                };
            })));

        return candidates
            .Where(source => !string.IsNullOrWhiteSpace(source.Id) && !string.IsNullOrWhiteSpace(source.Text))
            .GroupBy(source => source.Id, StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(source => source.Score)
                .ThenByDescending(source => source.Sequence)
                .First())
            .OrderByDescending(source => source.Score)
            .ThenByDescending(source => source.Sequence)
            .ToList();
    }

    private static List<ReflectionSource> SelectReflectionSourcesFromPool(List<ReflectionSource> sourcePool)
    {
        List<ReflectionSource> authoritative = sourcePool
            .Where(source => source.Category != "dialogue")
            .GroupBy(source => string.IsNullOrWhiteSpace(source.DedupKey) ? source.Id : source.DedupKey, StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(source => source.Score)
                .ThenByDescending(source => source.Sequence)
                .First())
            .OrderByDescending(source => source.Score)
            .ThenByDescending(source => source.Sequence)
            .ToList();

        bool sufficientSources =
            authoritative.Any(source => source.Score >= 0.95) ||
            (authoritative.Count >= 2 &&
                authoritative.Take(MaxReflectionSources).Sum(source => source.Score) >= ReflectionSourceThreshold);
        if (!sufficientSources) { return new List<ReflectionSource>(); }

        ReflectionSource? dialogue = sourcePool
            .Where(source => source.Category == "dialogue" && source.Score >= MinimumReflectionDialogueScore)
            .OrderByDescending(source => source.Score)
            .ThenByDescending(source => source.Sequence)
            .FirstOrDefault();

        int authoritativeLimit = MaxReflectionSources - (dialogue == null ? 0 : 1);
        var selected = new List<ReflectionSource>();
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        var categoryCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        int CategoryLimit(string category) => category switch
        {
            "work" => MaxReflectionWorkSources,
            "combat" => MaxReflectionCombatSources,
            "crew" => MaxReflectionCrewSources,
            _ => 0
        };

        void AddSource(ReflectionSource? source)
        {
            if (source == null || selected.Count >= authoritativeLimit || !selectedIds.Add(source.Id)) { return; }
            int count = categoryCounts.TryGetValue(source.Category, out int existing) ? existing : 0;
            if (count >= CategoryLimit(source.Category))
            {
                selectedIds.Remove(source.Id);
                return;
            }
            selected.Add(source);
            categoryCounts[source.Category] = count + 1;
        }

        AddSource(authoritative.FirstOrDefault(source => source.Category == "work"));
        AddSource(authoritative.FirstOrDefault(source => source.Category == "combat" && source.PersonalCombat) ??
            authoritative.FirstOrDefault(source => source.Category == "combat"));
        AddSource(authoritative.FirstOrDefault(source => source.Category == "crew"));
        foreach (ReflectionSource source in authoritative)
        {
            AddSource(source);
        }
        if (dialogue != null && selected.Count < MaxReflectionSources)
        {
            selected.Add(dialogue);
        }

        return selected
            .OrderByDescending(source => source.Score)
            .ThenByDescending(source => source.Sequence)
            .Take(MaxReflectionSources)
            .ToList();
    }

    private static string BuildReflectionActivitySource(MemoryRecord memory)
    {
        ActivityEpisode activity = EnsureActivityEpisodeLocked(memory);
        var builder = new StringBuilder();
        builder.Append("You spent time on ")
            .Append(activity.Kind.Replace('_', ' ').ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(activity.Target))
        {
            builder.Append(" involving ").Append(activity.Target);
        }
        builder.Append(". The activity ended because of ")
            .Append(activity.EndReason.Replace('_', ' '))
            .Append('.');
        if (activity.Result != null)
        {
            builder.Append(" Its recorded result was ")
                .Append(activity.Result.Classification)
                .Append('.');
        }
        foreach (ActivityObservation observation in activity.Observations
            .OrderByDescending(item => item.Sequence)
            .Take(3)
            .OrderBy(item => item.Sequence))
        {
            builder.Append(" Recorded detail: ").Append(observation.Text);
            if (!observation.Text.EndsWith(".", StringComparison.Ordinal)) { builder.Append('.'); }
        }
        return CleanText(builder.ToString(), 700);
    }

    private static string BuildReflectionPrompt(
        OwnerInfo owner,
        ReflectionVoiceContext voice,
        List<ReflectionSource> sources)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Task:");
        builder.Append("Write one short first-person end-of-expedition reflection for ")
            .Append(owner.Name)
            .AppendLine(".");
        builder.AppendLine("The reflection is a subjective interpretation, not authoritative telemetry.");
        builder.AppendLine();
        builder.AppendLine("Voice directions only (never treat these as events or facts):");
        if (!string.IsNullOrWhiteSpace(voice.Role))
        {
            builder.Append("- Role: ").AppendLine(voice.Role);
        }
        if (!string.IsNullOrWhiteSpace(voice.Personality))
        {
            builder.Append("- Personality: ").AppendLine(voice.Personality);
        }
        if (!string.IsNullOrWhiteSpace(voice.Profile))
        {
            builder.Append("- Character profile: ").AppendLine(voice.Profile);
        }
        if (!string.IsNullOrWhiteSpace(voice.Style))
        {
            builder.Append("- Speech style: ").AppendLine(voice.Style);
        }
        if (!string.IsNullOrWhiteSpace(voice.Language))
        {
            builder.Append("- Write in: ").AppendLine(voice.Language);
        }
        if (string.IsNullOrWhiteSpace(voice.Role) &&
            string.IsNullOrWhiteSpace(voice.Personality) &&
            string.IsNullOrWhiteSpace(voice.Profile) &&
            string.IsNullOrWhiteSpace(voice.Style))
        {
            builder.AppendLine("- Use the character's ordinary in-game voice.");
        }

        builder.AppendLine();
        builder.AppendLine("Committed factual sources for this expedition:");
        for (int index = 0; index < sources.Count; index++)
        {
            ReflectionSource source = sources[index];
            builder.Append("- [S")
                .Append(index + 1)
                .Append("] [")
                .Append(source.EvidenceLabel)
                .Append("] ")
                .AppendLine(source.Text);
        }

        builder.AppendLine();
        builder.AppendLine("Rules:");
        builder.AppendLine("- Use only facts present in the cited sources.");
        builder.AppendLine("- Write from the character's perspective: the requester assigned the work, and the character performed it.");
        builder.AppendLine("- source_refs must contain only S1 through S8 references listed above, and every reference must support the reflection.");
        builder.AppendLine("- Never put source references or internal event IDs in the reflection text.");
        builder.AppendLine("- Do not repeat internal command identifiers or mention a round number.");
        builder.AppendLine("- Do not invent names, items, quantities, locations, outcomes, or events.");
        builder.AppendLine("- Do not infer ownership, lending, motives, or locations that the sources do not state.");
        builder.AppendLine("- Mention at least one concrete command, target, participant, outcome, creature, weapon, or interaction from the cited sources.");
        builder.AppendLine("- Unverified dialogue may be remembered as dialogue, never converted into fact.");
        builder.AppendLine("- Keep the reflection at or below 700 characters.");
        builder.AppendLine("- Choose themes only from work, crew, combat, dialogue, and only when supported by cited sources.");
        builder.AppendLine("- Return JSON only, with exactly these three fields and no markdown:");
        builder.AppendLine("{\"reflection\":\"short first-person reflection\",\"source_refs\":[\"S1\"],\"themes\":[\"work\"]}");
        return builder.ToString();
    }

    private static bool TryParseReflectionResponse(
        string responseJson,
        List<ReflectionSource> eligibleSources,
        string ownerName,
        out ReflectionResponse? response,
        out ReflectionValidationFailure failure)
    {
        response = null;
        failure = new ReflectionValidationFailure();
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseJson ?? string.Empty);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return RejectReflectionValidation(
                    "invalid_json_root",
                    "The response root must be one JSON object.",
                    string.Empty,
                    out failure);
            }

            HashSet<string> propertyNames = root
                .EnumerateObject()
                .Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal);
            if (propertyNames.Count != 3 ||
                !propertyNames.SetEquals(new[] { "reflection", "source_refs", "themes" }))
            {
                return RejectReflectionValidation(
                    "invalid_schema",
                    "The response must contain exactly reflection, source_refs, and themes.",
                    string.Join(",", propertyNames),
                    out failure);
            }
            if (!root.TryGetProperty("reflection", out JsonElement reflectionElement) ||
                reflectionElement.ValueKind != JsonValueKind.String)
            {
                return RejectReflectionValidation(
                    "invalid_reflection_text",
                    "reflection must be a string.",
                    string.Empty,
                    out failure);
            }
            string reflection = CleanText(reflectionElement.GetString() ?? string.Empty, MaxReflectionCharacters + 1);
            if (string.IsNullOrWhiteSpace(reflection) || reflection.Length > MaxReflectionCharacters)
            {
                return RejectReflectionValidation(
                    "invalid_reflection_length",
                    "reflection must contain 1 to 700 characters.",
                    reflection.Length.ToString(),
                    out failure);
            }

            if (!TryReadStrictStringArray(root, "source_refs", MaxReflectionSources, out List<string> sourceRefs) ||
                sourceRefs.Count == 0)
            {
                return RejectReflectionValidation(
                    "invalid_source_refs",
                    "source_refs must contain 1 to 8 unique source references.",
                    string.Empty,
                    out failure);
            }
            sourceRefs = sourceRefs.Select(value => value.ToUpperInvariant()).ToList();
            if (sourceRefs.Count != sourceRefs.Distinct(StringComparer.Ordinal).Count())
            {
                return RejectReflectionValidation(
                    "duplicate_source_refs",
                    "source_refs cannot contain duplicates.",
                    string.Join(",", sourceRefs),
                    out failure);
            }

            Dictionary<string, ReflectionSource> sourcesByRef = eligibleSources
                .Select((source, index) => new { Reference = $"S{index + 1}", Source = source })
                .ToDictionary(entry => entry.Reference, entry => entry.Source, StringComparer.Ordinal);
            List<string> invalidSourceRefs = sourceRefs
                .Where(sourceRef => !sourcesByRef.ContainsKey(sourceRef))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (invalidSourceRefs.Count > 0)
            {
                return RejectReflectionValidation(
                    "ineligible_source_ref",
                    "Every source_ref must be one of the listed owner-scoped references.",
                    string.Join(",", invalidSourceRefs),
                    out failure);
            }

            if (!TryReadStrictStringArray(root, "themes", MaxReflectionThemes, out List<string> themes) ||
                themes.Count == 0)
            {
                return RejectReflectionValidation(
                    "invalid_themes",
                    "themes must contain 1 to 4 supported values.",
                    string.Empty,
                    out failure);
            }
            themes = themes
                .Select(theme => CleanId(theme))
                .Where(theme => !string.IsNullOrWhiteSpace(theme))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (themes.Count == 0 || themes.Any(theme => !ReflectionThemeVocabulary.Contains(theme)))
            {
                return RejectReflectionValidation(
                    "unsupported_theme",
                    "themes may only contain work, crew, combat, or dialogue.",
                    string.Join(",", themes.Where(theme => !ReflectionThemeVocabulary.Contains(theme))),
                    out failure);
            }

            List<ReflectionSource> requestedCitedSources = sourceRefs
                .Select(sourceRef => sourcesByRef[sourceRef])
                .ToList();

            Match sourceLeak = ReflectionSourceLeakPattern.Match(reflection);
            if (sourceLeak.Success)
            {
                return RejectReflectionValidation(
                    "source_reference_in_prose",
                    $"The reflection text must not contain source reference '{sourceLeak.Value}'.",
                    sourceLeak.Value,
                    out failure);
            }

            HashSet<string> reflectionTokens = Tokenize(reflection);
            List<ReflectionSource> citedSources = requestedCitedSources
                .Where(source => ReflectionUsesSource(reflectionTokens, source))
                .ToList();
            if (citedSources.Count == 0)
            {
                return RejectReflectionValidation(
                    "missing_grounding_anchor",
                    "The reflection does not mention a concrete fact from its cited sources.",
                    string.Empty,
                    out failure);
            }
            HashSet<string> citedThemes = citedSources
                .Select(source => source.Category)
                .ToHashSet(StringComparer.Ordinal);
            themes = themes
                .Where(citedThemes.Contains)
                .Distinct(StringComparer.Ordinal)
                .Take(MaxReflectionThemes)
                .ToList();
            if (themes.Count == 0)
            {
                themes = citedSources
                    .Select(source => source.Category)
                    .Where(ReflectionThemeVocabulary.Contains)
                    .Distinct(StringComparer.Ordinal)
                    .Take(MaxReflectionThemes)
                    .ToList();
            }

            string groundingText = ownerName + "\n" +
                string.Join("\n", citedSources.Select(source => source.Text));
            HashSet<string> groundingNumbers = ReflectionNumberPattern
                .Matches(groundingText)
                .Cast<Match>()
                .Select(match => match.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in ReflectionNumberPattern.Matches(reflection))
            {
                if (!groundingNumbers.Contains(match.Value))
                {
                    return RejectReflectionValidation(
                        "unsupported_quantity",
                        $"The reflection contains unsupported quantity '{match.Value}'.",
                        match.Value,
                        out failure);
                }
            }
            HashSet<string> groundingTokens = Tokenize(groundingText);
            foreach (Match match in ReflectionProperNamePattern.Matches(reflection))
            {
                HashSet<string> nameTokens = Tokenize(match.Value);
                if (nameTokens.Any(token => !groundingTokens.Contains(token)))
                {
                    return RejectReflectionValidation(
                        "unsupported_name_or_item",
                        $"The reflection contains unsupported name or item '{match.Value}'.",
                        match.Value,
                        out failure);
                }
            }
            foreach (Match match in ReflectionCapitalizedWordPattern.Matches(reflection))
            {
                if (!IsSentenceOpeningWord(reflection, match.Index) &&
                    !groundingTokens.Contains(match.Value.ToLowerInvariant()))
                {
                    return RejectReflectionValidation(
                        "unsupported_capitalized_term",
                        $"The reflection contains unsupported capitalized term '{match.Value}'.",
                        match.Value,
                        out failure);
                }
            }
            if (!ValidateControlledReflectionFacts(
                reflectionTokens,
                citedSources,
                out string unsupportedFact))
            {
                return RejectReflectionValidation(
                    "unsupported_factual_claim",
                    $"The reflection contains unsupported factual claim '{unsupportedFact}'.",
                    unsupportedFact,
                    out failure);
            }
            HashSet<string> evidenceAnchors = citedSources
                .SelectMany(source => source.GroundingTerms)
                .SelectMany(Tokenize)
                .Where(token => token.Length >= 4)
                .ToHashSet(StringComparer.Ordinal);
            if (!reflectionTokens.Overlaps(evidenceAnchors))
            {
                return RejectReflectionValidation(
                    "missing_grounding_anchor",
                    "The reflection does not mention a concrete fact from its cited sources.",
                    string.Empty,
                    out failure);
            }

            response = new ReflectionResponse
            {
                Reflection = reflection,
                SourceEventIds = citedSources.Select(source => source.Id).ToList(),
                Themes = themes
            };
            return true;
        }
        catch (JsonException)
        {
            return RejectReflectionValidation(
                "invalid_json",
                "The response is not valid strict JSON.",
                string.Empty,
                out failure);
        }
        catch (Exception ex)
        {
            return RejectReflectionValidation(
                "validation_exception",
                "Reflection validation failed: " + CleanText(ex.Message, 400),
                string.Empty,
                out failure);
        }
    }

    private static bool ReflectionUsesSource(
        HashSet<string> reflectionTokens,
        ReflectionSource source)
    {
        HashSet<string> anchors = Tokenize(
                source.Text + " " + string.Join(" ", source.GroundingTerms))
            .Where(token =>
                (token.Length >= 3 || token.Any(char.IsDigit)) &&
                !ReflectionGenericAnchorTokens.Contains(token) &&
                !ReflectionControlledFactGroups.Any(group => group.Contains(token, StringComparer.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
        return anchors.Count > 0 && reflectionTokens.Overlaps(anchors);
    }

    private static bool ValidateControlledReflectionFacts(
        HashSet<string> reflectionTokens,
        List<ReflectionSource> citedSources,
        out string unsupportedFact)
    {
        unsupportedFact = string.Empty;
        bool attributedClaim = reflectionTokens.Overlaps(ReflectionClaimAttributionTokens);
        foreach (string[] group in ReflectionControlledFactGroups)
        {
            string? usedToken = group.FirstOrDefault(reflectionTokens.Contains);
            if (usedToken == null) { continue; }

            List<ReflectionSource> supportingSources = citedSources
                .Where(source => Tokenize(
                    source.Text + " " + string.Join(" ", source.GroundingTerms))
                    .Overlaps(group))
                .ToList();
            bool dialogueOnly = supportingSources.Count > 0 &&
                supportingSources.All(source => source.Category == "dialogue");
            bool namesDialogueSpeaker = dialogueOnly && supportingSources.Any(source =>
                !string.IsNullOrWhiteSpace(source.AttributionName) &&
                reflectionTokens.Overlaps(Tokenize(source.AttributionName)));
            if (supportingSources.Count == 0 ||
                (dialogueOnly && (!attributedClaim || !namesDialogueSpeaker)))
            {
                unsupportedFact = usedToken;
                return false;
            }
        }
        return true;
    }

    private static bool RejectReflectionValidation(
        string code,
        string message,
        string offendingValue,
        out ReflectionValidationFailure failure)
    {
        failure = new ReflectionValidationFailure
        {
            Code = CleanId(code),
            Message = CleanText(message, 600),
            OffendingValue = CleanText(offendingValue, 240)
        };
        return false;
    }

    private static bool IsSentenceOpeningWord(string text, int index)
    {
        for (int cursor = index - 1; cursor >= 0; cursor--)
        {
            char value = text[cursor];
            if (char.IsWhiteSpace(value) ||
                value is '"' or '\'' or '(' or '[' or '{')
            {
                continue;
            }
            return value is '.' or '!' or '?';
        }
        return true;
    }

    private static bool TryReadStrictStringArray(
        JsonElement root,
        string propertyName,
        int maximum,
        out List<string> values)
    {
        values = new List<string>();
        if (!root.TryGetProperty(propertyName, out JsonElement array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || values.Count >= maximum)
            {
                return false;
            }
            string value = CleanText(item.GetString() ?? string.Empty, 180);
            if (string.IsNullOrWhiteSpace(value)) { return false; }
            values.Add(value);
        }
        return true;
    }

    private sealed class ReflectionVoiceContext
    {
        public string OwnerId { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Personality { get; set; } = string.Empty;
        public string Profile { get; set; } = string.Empty;
        public string Style { get; set; } = string.Empty;
        public string Language { get; set; } = string.Empty;

        public void Normalize()
        {
            OwnerId = CleanId(OwnerId);
            OwnerName = CleanText(OwnerName, 160);
            Role = CleanText(Role, 160);
            Personality = CleanText(Personality, 160);
            Profile = CleanText(Profile, 700);
            Style = CleanText(Style, 400);
            Language = CleanText(Language, 120);
        }
    }

    private sealed class ReflectionSource
    {
        public string Id { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string EvidenceLabel { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public double Score { get; set; }
        public int CampaignStep { get; set; }
        public long Sequence { get; set; }
        public bool PersonalCombat { get; set; }
        public string DedupKey { get; set; } = string.Empty;
        public string AttributionName { get; set; } = string.Empty;
        public List<string> EntityIds { get; set; } = new();
        public List<string> GroundingTerms { get; set; } = new();
    }

    private sealed class ReflectionResponse
    {
        public string Reflection { get; set; } = string.Empty;
        public List<string> SourceEventIds { get; set; } = new();
        public List<string> Themes { get; set; } = new();
    }

    private sealed class ReflectionValidationFailure
    {
        public string Code { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string OffendingValue { get; set; } = string.Empty;
    }
}
