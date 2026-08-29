using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AI_NPCs.Shared.Memory;

public static partial class AIMemoryService
{
    private const int MemoryConversationSchemaVersion = SchemaVersion;
    private const int ExactEpisodeCooldownSteps = 1;
    private const int SemanticCooldownSteps = 2;
    private const int MaxAutonomousUtterances = 12;
    private const string AutonomousConversationEventType = "autonomous_conversation";

    private static readonly JsonSerializerOptions MemoryConversationJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    /// <summary>
    /// Selects one past episode that is actually eligible for the autonomous Memory topic.
    /// This API is deliberately separate from BuildPromptPacketJson: direct dialogue keeps
    /// its generic recall behavior, while crew banter receives an evidence frame.
    /// </summary>
    public static string BuildMemoryConversationEpisodeJson(
        string participantsJson,
        int currentCampaignStep,
        string currentRoundId,
        string optionsJson)
    {
        if (!configured)
        {
            return SerializeMemoryConversationPacket(false, "unavailable", "memory_service_not_configured", "", null);
        }

        List<MemoryConversationPerson> participants;
        MemoryConversationOptions options;
        try
        {
            participants = JsonSerializer.Deserialize<List<MemoryConversationPerson>>(
                string.IsNullOrWhiteSpace(participantsJson) ? "[]" : participantsJson,
                MemoryConversationJsonOptions) ?? new List<MemoryConversationPerson>();
            options = JsonSerializer.Deserialize<MemoryConversationOptions>(
                string.IsNullOrWhiteSpace(optionsJson) ? "{}" : optionsJson,
                MemoryConversationJsonOptions) ?? new MemoryConversationOptions();
        }
        catch (Exception ex)
        {
            return SerializeMemoryConversationPacket(
                false, "invalid_request", "invalid_json:" + CleanId(ex.GetType().Name), "", null);
        }

        participants = NormalizeMemoryConversationPeople(participants);
        if (participants.Count < 2)
        {
            return SerializeMemoryConversationPacket(false, "invalid_request", "at_least_two_participants_required", "", null);
        }

        options.Normalize();
        currentCampaignStep = Math.Max(0, currentCampaignStep);
        currentRoundId = CleanText(currentRoundId, 200);
        string focalSpeakerId = CleanId(options.FocalSpeakerId);
        if (string.IsNullOrWhiteSpace(focalSpeakerId) || participants.All(person => person.Id != focalSpeakerId))
        {
            focalSpeakerId = participants[0].Id;
        }

        lock (Sync)
        {
            List<MemoryConversationCandidate> candidates = BuildMemoryConversationCandidatesLocked(
                participants,
                focalSpeakerId,
                currentCampaignStep,
                currentRoundId,
                options,
                out int candidateCount,
                out List<MemoryConversationRejection> rejections);
            if (candidates.Count == 0)
            {
                return SerializeMemoryConversationPacket(
                    false,
                    "skipped_no_eligible_memory",
                    "no_notable_event_or_meaningful_interaction",
                    "F_ROUTE_OR_PASS",
                    null,
                    candidateCount,
                    0,
                    options.IncludeDiagnostics ? rejections : null);
            }

            MemoryConversationCandidate selected = candidates
                .OrderBy(candidate => SourcePassPriority(candidate.SourcePass))
                .ThenByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.Sequence)
                .ThenBy(candidate => candidate.Episode.EpisodeId, StringComparer.Ordinal)
                .First();
            selected.Episode.Rank = new MemoryConversationRank
            {
                Pass = selected.SourcePass,
                ConversationValue = Math.Round(selected.Score, 3),
                NoveltyPenalty = Math.Round(selected.NoveltyPenalty, 3)
            };
            CompleteEpisodePolicies(selected.Episode, participants, focalSpeakerId);
            selected.Episode.InformationBudget = DetermineInformationBudget(
                selected.Episode,
                participants);
            return SerializeMemoryConversationPacket(
                true,
                "selected",
                "eligible_memory_selected",
                selected.SourcePass,
                selected.Episode,
                candidateCount,
                candidates.Count,
                options.IncludeDiagnostics ? rejections : null);
        }
    }

    /// <summary>
    /// Checks a semantic turn plan and its realized line against the selected episode.
    /// It validates IDs and deterministic ownership rules; it does not treat prose as evidence.
    /// </summary>
    public static string ValidateMemoryConversationTurnJson(string episodeJson, string planJson, string line)
    {
        var violations = new List<string>();
        MemoryConversationEpisode? episode = null;
        MemoryConversationTurnPlan? plan = null;
        try
        {
            episode = JsonSerializer.Deserialize<MemoryConversationEpisode>(
                string.IsNullOrWhiteSpace(episodeJson) ? "{}" : episodeJson,
                MemoryConversationJsonOptions);
            plan = JsonSerializer.Deserialize<MemoryConversationTurnPlan>(
                string.IsNullOrWhiteSpace(planJson) ? "{}" : planJson,
                MemoryConversationJsonOptions);
        }
        catch
        {
            violations.Add("invalid_json");
        }

        episode?.Normalize();
        if (episode == null || !IsEligibleEpisode(episode))
        {
            violations.Add("invalid_or_ineligible_episode");
        }
        if (plan == null)
        {
            violations.Add("missing_plan");
        }
        else
        {
            plan.Normalize();
            if (plan.Action is not ("SPEAK" or "END" or "PASS")) { violations.Add("invalid_action"); }
            if (plan.Action == "SPEAK" && !AllowedSpeechActs.Contains(plan.SpeechAct))
            {
                violations.Add("invalid_speech_act");
            }

            if (episode != null)
            {
                HashSet<string> availableIds = episode.Propositions
                    .Concat(episode.SupportingOperationalFacts)
                    .Concat(episode.UncertainMaterial)
                    .Select(proposition => proposition.Id)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .ToHashSet(StringComparer.Ordinal);
                foreach (string propositionId in plan.Propositions.Where(id => !availableIds.Contains(id)))
                {
                    violations.Add("unknown_proposition:" + propositionId);
                }
                HashSet<string> validQuestionTargets = episode.Participants
                    .Select(person => person.Id)
                    .Concat(episode.SpeakerPolicies.Select(policy => policy.SpeakerId))
                    .ToHashSet(StringComparer.Ordinal);
                if (!string.IsNullOrWhiteSpace(plan.QuestionTarget) && !validQuestionTargets.Contains(plan.QuestionTarget))
                {
                    violations.Add("unknown_question_target:" + plan.QuestionTarget);
                }
				foreach (string propositionId in plan.SpokenPropositionIds.Where(id => !availableIds.Contains(id)))
				{
					violations.Add("unknown_spoken_proposition:" + propositionId);
				}

                MemoryConversationSpeakerPolicy? policy = episode.SpeakerPolicies.FirstOrDefault(
                    candidate => candidate.SpeakerId == plan.SpeakerId);
                if (policy == null)
                {
                    violations.Add("speaker_has_no_episode_policy");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(plan.EpistemicPolicy) && plan.EpistemicPolicy != policy.Policy)
                    {
                        violations.Add("epistemic_policy_mismatch");
                    }
                    HashSet<string> allowedForTurn = policy.AllowedPropositionIds.ToHashSet(StringComparer.Ordinal);
                    bool mayReactToSpokenContext =
                        policy.Policy is "LISTENER_REACTION" or "QUOTED_REPORT_LISTENER" &&
                        plan.SpeechAct is "REACTION" or "QUESTION" or "TEASE" or "ACKNOWLEDGE";
                    if (mayReactToSpokenContext)
                    {
                        allowedForTurn.UnionWith(plan.SpokenPropositionIds.Where(availableIds.Contains));
                    }
                    foreach (string propositionId in plan.Propositions)
                    {
                        if (!allowedForTurn.Contains(propositionId))
                        {
                            violations.Add("proposition_not_known_by_speaker:" + propositionId);
                        }
                    }
					if (plan.SpeechAct == "QUESTION")
					{
						MemoryConversationSpeakerPolicy? targetPolicy = episode.SpeakerPolicies.FirstOrDefault(
							candidate => candidate.SpeakerId == plan.QuestionTarget);
						if (string.IsNullOrWhiteSpace(plan.QuestionTarget) || plan.QuestionTarget == plan.SpeakerId)
						{
							violations.Add("invalid_question_target");
						}
						else if (targetPolicy == null)
						{
							violations.Add("question_target_has_no_episode_policy");
						}
						else
						{
							HashSet<string> targetKnowledge = targetPolicy.AllowedPropositionIds
								.ToHashSet(StringComparer.Ordinal);
							foreach (string propositionId in plan.Propositions.Where(id =>
								!targetKnowledge.Contains(id)))
							{
								violations.Add("question_target_cannot_answer:" + propositionId);
							}
						}
					}
					if (plan.SpeechAct == "ANSWER")
					{
						HashSet<string> speakerKnowledge = policy.AllowedPropositionIds
							.ToHashSet(StringComparer.Ordinal);
						foreach (string propositionId in plan.SpokenPropositionIds.Where(id =>
							availableIds.Contains(id) && !speakerKnowledge.Contains(id)))
						{
							violations.Add("answer_proposition_not_known_by_speaker:" + propositionId);
						}
					}
                }
            }

            string cleanLine = CleanText(line, 600);
            if (plan.Action == "SPEAK" && string.IsNullOrWhiteSpace(cleanLine)) { violations.Add("empty_spoken_line"); }
            if (plan.Action != "SPEAK" && !string.IsNullOrWhiteSpace(cleanLine)) { violations.Add("line_present_for_non_speak_action"); }
            if (cleanLine.Length > 280) { violations.Add("line_exceeds_280_characters"); }
            if (ContainsAuditVocabulary(cleanLine)) { violations.Add("audit_vocabulary_leak"); }
            if (plan.EpistemicPolicy == "LISTENER_REACTION" && ClaimsPriorWitnessKnowledge(cleanLine))
            {
                violations.Add("listener_claims_prior_witness_knowledge");
            }
            if (episode != null &&
                plan.SpeechAct is "REPORT" or "ANSWER" or "QUOTE_CALLBACK" &&
                ReferencesAttributedOnlyMaterialAsFact(episode, plan, cleanLine))
            {
                violations.Add("attributed_claim_promoted_to_fact");
            }
        }

        bool valid = violations.Count == 0;
        return JsonSerializer.Serialize(new
        {
            valid,
            status = valid ? "valid" : "rejected",
            reason = valid ? "ok" : violations[0],
            violations
        }, MemoryConversationJsonOptions);
    }

    /// <summary>
    /// Stores only dialogue that the autonomous emitter actually returned as spoken.
    /// Each participant receives an owner-scoped MemoryRecord sharing one event ID and
    /// embedding job. Factual content remains attributed-only interaction evidence.
    /// </summary>
    public static string RecordAutonomousConversationJson(string payloadJson)
    {
        if (!configured)
        {
            return SerializeAutonomousRecordResult("unavailable", "memory_service_not_configured", "", Array.Empty<string>());
        }

        AutonomousConversationPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<AutonomousConversationPayload>(
                string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson,
                MemoryConversationJsonOptions) ?? new AutonomousConversationPayload();
        }
        catch
        {
            return SerializeAutonomousRecordResult("invalid_request", "invalid_json", "", Array.Empty<string>());
        }

        payload.Normalize();
        if (!payload.Completed || payload.CompletionStatus != "completed")
        {
            return SerializeAutonomousRecordResult("ignored", "session_not_completed", "", Array.Empty<string>());
        }
        if (payload.Participants.Count < 2)
        {
            return SerializeAutonomousRecordResult("invalid_request", "at_least_two_participants_required", "", Array.Empty<string>());
        }
        HashSet<string> participantIds = payload.Participants.Select(person => person.Id).ToHashSet(StringComparer.Ordinal);
        payload.Utterances = payload.Utterances
            .Where(utterance => utterance.Emitted != false && participantIds.Contains(utterance.SpeakerId))
            .Take(MaxAutonomousUtterances)
            .ToList();
        if (payload.Utterances.Count == 0)
        {
            return SerializeAutonomousRecordResult("ignored", "no_emitted_utterances", "", Array.Empty<string>());
        }

        for (int index = 0; index < payload.Utterances.Count; index++)
        {
            AutonomousUtterance utterance = payload.Utterances[index];
            if (utterance.RecipientIds.Count == 0)
            {
                utterance.RecipientIds = participantIds.Where(id => id != utterance.SpeakerId).ToList();
            }
            else
            {
                utterance.RecipientIds = utterance.RecipientIds
                    .Where(id => participantIds.Contains(id) && id != utterance.SpeakerId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
            }
            utterance.ClaimStatus = "ATTRIBUTED_ONLY";
        }
        string interactionId = string.IsNullOrWhiteSpace(payload.InteractionId)
            ? BuildDeterministicAutonomousInteractionId(payload)
            : payload.InteractionId;
        payload.InteractionId = interactionId;
        for (int index = 0; index < payload.Utterances.Count; index++)
        {
            AutonomousUtterance utterance = payload.Utterances[index];
            if (string.IsNullOrWhiteSpace(utterance.UtteranceId))
            {
                utterance.UtteranceId = interactionId + ":u" + (index + 1);
            }
        }

        lock (Sync)
        {
            MemoryRecord? existing = Memories.FirstOrDefault(memory =>
                memory.EventType == AutonomousConversationEventType &&
                memory.Interaction != null &&
                memory.Interaction.InteractionId == interactionId);
            if (existing != null)
            {
                string[] existingMemoryIds = Memories
                    .Where(memory => memory.EventId == existing.EventId)
                    .Select(memory => memory.Id)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                return SerializeAutonomousRecordResult("stored", "already_recorded", existing.EventId, existingMemoryIds);
            }

            foreach (MemoryConversationPerson participant in payload.Participants)
            {
                Owners[participant.Id] = new OwnerInfo { Id = participant.Id, Name = participant.Name };
            }
            var interaction = new InteractionMetadata
            {
                InteractionId = interactionId,
                SessionId = payload.SessionId,
                TopicKey = payload.TopicKey,
                FormKey = payload.FormKey,
                Completed = payload.Completed,
                CompletionStatus = payload.CompletionStatus,
                CompletionReason = payload.CompletionReason,
                Participants = payload.Participants.Select(person => person.Clone()).ToList(),
                Utterances = payload.Utterances.Select(utterance => utterance.Clone()).ToList(),
                SourceEpisodeId = payload.SourceEpisodeId,
                SourceEpisodeIds = payload.SourceEpisodeIds.ToList(),
                SemanticFamilyId = payload.SemanticFamilyId,
                PairSubjectKey = payload.PairSubjectKey,
                SocialBeat = payload.SocialBeat
            };
            interaction.Normalize();
            string summary = BuildAutonomousTranscriptSummary(interaction);
            EvidenceMetadata evidence = ParseEvidence(
                string.Empty,
                "recorded_dialogue",
                "direct_participant",
                "none",
                participantIds,
                participantIds);
            evidence.SourceEventIds = NormalizeEvidenceIds(payload.SourceEpisodeIds);
            string eventId = RecordMemoryLocked(
                payload.Participants.Select(person => Owners[person.Id]),
                summary,
                "episodic",
                AutonomousConversationEventType,
                "emitted_autonomous_dialogue",
                1.0,
                0.55,
                false,
                payload.CampaignStep,
                payload.RoundId,
                new List<string> { "conversation", "autonomous", "emitted", interaction.SocialBeat },
                participantIds.ToList(),
                evidence,
                dialogue: null,
                interaction);
            string[] memoryIds = Memories
                .Where(memory => memory.EventId == eventId)
                .Select(memory => memory.Id)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            return SerializeAutonomousRecordResult("stored", "emitted_transcript_recorded", eventId, memoryIds);
        }
    }

    private static readonly HashSet<string> AllowedSpeechActs = new(StringComparer.Ordinal)
    {
        "REPORT", "REACTION", "QUESTION", "ANSWER", "TEASE", "ACKNOWLEDGE", "QUOTE_CALLBACK"
    };

    private static string SerializeMemoryConversationPacket(
        bool available,
        string status,
        string reason,
        string sourcePass,
        MemoryConversationEpisode? episode,
        int candidateCount = 0,
        int eligibleCandidateCount = 0,
        IEnumerable<MemoryConversationRejection>? rejections = null) =>
        JsonSerializer.Serialize(new
        {
            available,
            status,
            reason,
            sourcePass,
            candidateCount,
            eligibleCandidateCount,
            diagnostics = rejections == null ? null : new { rejections = rejections.ToList() },
            episode
        }, MemoryConversationJsonOptions);

    private static string SerializeAutonomousRecordResult(
        string status,
        string reason,
        string eventId,
        IEnumerable<string> memoryIds) =>
        JsonSerializer.Serialize(new
        {
            status,
            reason,
            eventId,
            memoryIds = memoryIds.ToList()
        }, MemoryConversationJsonOptions);

    private static List<MemoryConversationCandidate> BuildMemoryConversationCandidatesLocked(
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        string focalSpeakerId,
        int currentCampaignStep,
        string currentRoundId,
        MemoryConversationOptions options,
        out int candidateCount,
        out List<MemoryConversationRejection> rejections)
    {
        rejections = new List<MemoryConversationRejection>();
        var candidates = new List<MemoryConversationCandidate>();
        BuildDirectConversationCandidatesLocked(candidates, currentParticipants, currentCampaignStep);
        BuildAutonomousConversationCandidatesLocked(candidates, currentParticipants, currentCampaignStep);
        BuildCombatEpisodeCandidatesLocked(candidates, currentParticipants, currentCampaignStep, options);
        BuildCrewInteractionCandidatesLocked(candidates, currentParticipants, currentCampaignStep);
        BuildCrewDeathCandidatesLocked(candidates, currentParticipants, currentCampaignStep);

        Dictionary<string, MemoryConversationCandidate> eligibleBaseById = candidates
            .Where(candidate => candidate.Episode.EpisodeClass is "NOTABLE_EVENT" or "PAST_INTERACTION")
            .GroupBy(candidate => candidate.Episode.EpisodeId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Sequence).First(), StringComparer.Ordinal);
        BuildEventLinkedTaskCandidatesLocked(candidates, eligibleBaseById, currentParticipants, currentCampaignStep);
        BuildReflectionCandidatesLocked(candidates, eligibleBaseById, currentParticipants, currentCampaignStep);

        foreach (MemoryRecord routineActivity in Memories
            .Where(memory =>
                IsActivityMemory(memory) &&
                (memory.Evidence == null || memory.Evidence.SourceEventIds.Count == 0))
            .GroupBy(memory => memory.EventId, StringComparer.Ordinal)
            .Select(group => group.First()))
        {
            rejections.Add(new MemoryConversationRejection
            {
                SourceId = routineActivity.EventId,
                ReasonCode = "routine_operation"
            });
        }

        candidateCount = candidates
            .Select(candidate => candidate.Episode.EpisodeId)
            .Distinct(StringComparer.Ordinal)
            .Count();

        HashSet<string> currentIds = currentParticipants.Select(person => person.Id).ToHashSet(StringComparer.Ordinal);
        MemoryConversationCooldowns cooldowns = BuildMemoryConversationCooldownsLocked(options, currentCampaignStep);
        var selected = new List<MemoryConversationCandidate>();
        foreach (MemoryConversationCandidate candidate in candidates
            .GroupBy(item => item.Episode.EpisodeId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(item => item.Sequence).First()))
        {
			candidate.Episode.PairSubjectKey = BuildPairSubjectKey(
				currentParticipants.Take(2).Select(person => person.Id),
				candidate.Episode.Subject);
            HashSet<string> cooledQuotedUtterances = candidate.Episode.LoggedUtterances
                .Select(utterance => utterance.UtteranceId)
                .Where(cooldowns.UtteranceIds.Contains)
                .ToHashSet(StringComparer.Ordinal);
            if (cooledQuotedUtterances.Count > 0)
            {
                // Keep the full logged exchange for attribution/social-beat
                // context, but remove propositions tied to a quote that is on
                // cooldown so the planner cannot select that wording again.
                candidate.Episode.Propositions.RemoveAll(proposition =>
                    proposition.SourceUtteranceIds.Any(cooledQuotedUtterances.Contains));
                candidate.Episode.SupportingOperationalFacts.RemoveAll(proposition =>
                    proposition.SourceUtteranceIds.Any(cooledQuotedUtterances.Contains));
                candidate.Episode.UncertainMaterial.RemoveAll(proposition =>
                    proposition.SourceUtteranceIds.Any(cooledQuotedUtterances.Contains));
            }
            // Candidate scoring includes listener/joiner contribution value, so
            // policies and affordances must exist before ranking—not only after
            // a winner has already been chosen.
            CompleteEpisodePolicies(candidate.Episode, currentParticipants, focalSpeakerId);
            string sourcePass = DetermineSourcePass(candidate.Episode, currentIds, focalSpeakerId);
            if (string.IsNullOrWhiteSpace(sourcePass))
            {
                rejections.Add(new MemoryConversationRejection
                {
                    SourceId = candidate.Episode.EpisodeId,
                    ReasonCode = "participant_knowledge_mismatch"
                });
                continue;
            }
            if (!IsEligibleEpisode(candidate.Episode))
            {
                rejections.Add(new MemoryConversationRejection
                {
                    SourceId = candidate.Episode.EpisodeId,
                    ReasonCode = "ineligible_episode_structure"
                });
                continue;
            }
            if (cooldowns.EpisodeIds.Contains(candidate.Episode.EpisodeId))
            {
                rejections.Add(new MemoryConversationRejection
                {
                    SourceId = candidate.Episode.EpisodeId,
                    ReasonCode = "exact_episode_cooldown"
                });
                continue;
            }
            if (candidate.Episode.LoggedUtterances.Count > 0 &&
                candidate.Episode.LoggedUtterances.All(utterance => cooldowns.UtteranceIds.Contains(utterance.UtteranceId)))
            {
                rejections.Add(new MemoryConversationRejection
                {
                    SourceId = candidate.Episode.EpisodeId,
                    ReasonCode = "quoted_utterance_cooldown"
                });
                continue;
            }

            candidate.SourcePass = sourcePass;
            candidate.Score = ScoreMemoryConversationCandidate(
                candidate,
                currentIds,
                focalSpeakerId,
                options,
                cooldowns,
                out double noveltyPenalty);
            candidate.NoveltyPenalty = noveltyPenalty;
            selected.Add(candidate);
        }
        return selected;
    }

    private static MemoryConversationCooldowns BuildMemoryConversationCooldownsLocked(
        MemoryConversationOptions options,
        int currentCampaignStep)
    {
        var cooldowns = new MemoryConversationCooldowns(options);
        foreach (MemoryRecord memory in Memories.Where(memory =>
            memory.EventType == AutonomousConversationEventType &&
            memory.Interaction != null &&
            memory.CampaignStep >= Math.Max(0, currentCampaignStep - SemanticCooldownSteps)))
        {
            InteractionMetadata interaction = memory.Interaction!;
            if (memory.CampaignStep >= Math.Max(0, currentCampaignStep - ExactEpisodeCooldownSteps))
            {
                cooldowns.EpisodeIds.Add(memory.EventId);
                cooldowns.EpisodeIds.Add(interaction.InteractionId);
                if (!string.IsNullOrWhiteSpace(interaction.SourceEpisodeId))
                {
                    cooldowns.EpisodeIds.Add(interaction.SourceEpisodeId);
                }
            }
            if (!string.IsNullOrWhiteSpace(interaction.SemanticFamilyId))
            {
                cooldowns.FamilyIds.Add(interaction.SemanticFamilyId);
            }
            if (!string.IsNullOrWhiteSpace(interaction.PairSubjectKey))
            {
                cooldowns.PairSubjects.Add(interaction.PairSubjectKey);
            }
            if (!string.IsNullOrWhiteSpace(interaction.SocialBeat))
            {
                cooldowns.SocialBeats.Add(interaction.SocialBeat);
            }
            foreach (AutonomousUtterance utterance in interaction.Utterances)
            {
                cooldowns.UtteranceIds.Add(utterance.UtteranceId);
				foreach (string sourceUtteranceId in utterance.SourceUtteranceIds)
				{
					cooldowns.UtteranceIds.Add(sourceUtteranceId);
				}
            }
        }
        return cooldowns;
    }

    private static string DetermineSourcePass(
        MemoryConversationEpisode episode,
        HashSet<string> currentIds,
        string focalSpeakerId)
    {
        bool focalKnows = episode.KnownBy.Contains(focalSpeakerId);
        bool anotherCurrentKnows = episode.KnownBy.Any(id => id != focalSpeakerId && currentIds.Contains(id));
        bool focalParticipated = episode.Participants.Any(person => person.Id == focalSpeakerId);
        bool anotherCurrentParticipated = episode.Participants.Any(person =>
            person.Id != focalSpeakerId && currentIds.Contains(person.Id));
        int currentKnowledgeCount = episode.KnownBy.Count(currentIds.Contains);
        int currentParticipantCount = episode.Participants.Count(person => currentIds.Contains(person.Id));

        if (episode.EpisodeClass == "PAST_INTERACTION" && focalParticipated && anotherCurrentParticipated)
        {
            return "A_SHARED_INTERACTION";
        }
        if (episode.EpisodeClass is "NOTABLE_EVENT" or "EVENT_LINKED_TASK" && focalKnows && anotherCurrentKnows)
        {
            return "B_SHARED_NOTABLE_EVENT";
        }
        if (episode.EpisodeClass is "NOTABLE_EVENT" or "EVENT_LINKED_TASK" && focalKnows && focalParticipated)
        {
            return "C_SPEAKER_NOTABLE_EVENT";
        }
        if (episode.EpisodeClass == "SUBJECTIVE_RECOLLECTION" && focalKnows)
        {
            return "D_EVENT_LINKED_REFLECTION";
        }
        if (currentKnowledgeCount >= 2 ||
            (episode.EpisodeClass == "PAST_INTERACTION" && currentParticipantCount >= 2))
        {
            return "E_ALTERNATE_PAIR_OR_PARTICIPANT";
        }
        return string.Empty;
    }

    private static int SourcePassPriority(string sourcePass) => sourcePass switch
    {
        "A_SHARED_INTERACTION" => 0,
        "B_SHARED_NOTABLE_EVENT" => 1,
        "C_SPEAKER_NOTABLE_EVENT" => 2,
        "D_EVENT_LINKED_REFLECTION" => 3,
        "E_ALTERNATE_PAIR_OR_PARTICIPANT" => 4,
        _ => 9
    };

    private static double ScoreMemoryConversationCandidate(
        MemoryConversationCandidate candidate,
        HashSet<string> currentIds,
        string focalSpeakerId,
        MemoryConversationOptions options,
        MemoryConversationCooldowns cooldowns,
        out double noveltyPenalty)
    {
        MemoryConversationEpisode episode = candidate.Episode;
        bool shared = episode.KnownBy.Contains(focalSpeakerId) &&
            episode.KnownBy.Any(id => id != focalSpeakerId && currentIds.Contains(id));
        double sharedParticipantRelevance = shared ? 1.0 :
            episode.Participants.Any(person => person.Id == focalSpeakerId) ? 0.55 : 0.0;
        double socialBeatStrength = IsStrongSocialBeat(episode.SocialBeat) ? 1.0 :
            episode.EpisodeClass == "PAST_INTERACTION" ? 0.4 : 0.0;
        double consequenceOrSurprise = episode.MemorabilityHooks.Any(hook =>
            hook is "CONSEQUENCE" or "SURPRISE" or "FAILURE" or "UNUSUAL_SUCCESS" or "DANGER" or "RESCUE" or "LOSS") ? 1.0 : 0.0;
        double concreteSpecificity = episode.Propositions.Count >= 3 ? 1.0 : episode.Propositions.Count >= 2 ? 0.6 : 0.25;
        double listenerAffordance = episode.JoinerAffordances.Any(affordance => currentIds.Contains(affordance.ParticipantId)) ? 1.0 :
            shared ? 0.7 : 0.35;
        double presentTriggerRelevance = LexicalOverlap(options.QueryText, episode.Subject + " " +
            string.Join(" ", episode.Propositions.Select(proposition => proposition.Text)));
        double characterRelevance = episode.Participants.Any(person => currentIds.Contains(person.Id)) ? 1.0 : 0.0;

        if (candidate.SourceMemory != null && options.QueryVector.Count > 0)
        {
            float[] sourceVector = DecodeVector(candidate.SourceMemory);
            if (sourceVector.Length == options.QueryVector.Count)
            {
                presentTriggerRelevance = Math.Max(
                    presentTriggerRelevance,
                    Math.Clamp(Cosine(sourceVector, options.QueryVector.ToArray()), 0.0, 1.0));
            }
        }

        noveltyPenalty = 0.0;
        if (cooldowns.FamilyIds.Contains(episode.SemanticFamilyId)) { noveltyPenalty += 3.0; }
        if (cooldowns.PairSubjects.Contains(episode.PairSubjectKey)) { noveltyPenalty += 2.0; }
        if (cooldowns.SocialBeats.Contains(episode.SocialBeat)) { noveltyPenalty += 1.0; }
        if (episode.LoggedUtterances.Any(utterance => cooldowns.UtteranceIds.Contains(utterance.UtteranceId)))
        {
            noveltyPenalty += 1.0;
        }

        return 3.0 * sharedParticipantRelevance +
            3.0 * socialBeatStrength +
            2.0 * consequenceOrSurprise +
            2.0 * concreteSpecificity +
            2.0 * listenerAffordance +
            presentTriggerRelevance +
            characterRelevance -
            noveltyPenalty;
    }

    private static double LexicalOverlap(string left, string right)
    {
        HashSet<string> leftTokens = Tokenize(left).Where(token => token.Length >= 3).ToHashSet(StringComparer.Ordinal);
        if (leftTokens.Count == 0) { return 0.0; }
        HashSet<string> rightTokens = Tokenize(right).Where(token => token.Length >= 3).ToHashSet(StringComparer.Ordinal);
        return Math.Clamp((double)leftTokens.Count(rightTokens.Contains) / leftTokens.Count, 0.0, 1.0);
    }

    private static void BuildDirectConversationCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep)
    {
        foreach (MemoryRecord memory in Memories
            .Where(memory =>
                memory.EventType == "conversation" &&
                memory.Dialogue != null &&
                memory.Status is "active" or "pending_embedding")
            .GroupBy(memory => memory.EventId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(memory => memory.Sequence).First()))
        {
            ConversationEvidence dialogue = memory.Dialogue!;
            var people = new List<MemoryConversationPerson>
            {
                new() { Id = memory.OwnerId, Name = ResolveMemoryConversationName(memory.OwnerId, memory.OwnerName, currentParticipants) },
                new() { Id = dialogue.SpeakerId, Name = ResolveMemoryConversationName(dialogue.SpeakerId, dialogue.SpeakerName, currentParticipants) }
            };
            people = NormalizeMemoryConversationPeople(people);
            if (people.Count < 2) { continue; }

            var utterances = new List<AutonomousUtterance>();
            for (int index = 0; index < dialogue.Exchanges.Count; index++)
            {
                DialogueExchange exchange = dialogue.Exchanges[index];
                utterances.Add(new AutonomousUtterance
                {
                    UtteranceId = memory.EventId + ":exchange" + (index + 1) + ":speaker",
                    SpeakerId = dialogue.SpeakerId,
                    SpeakerName = people.First(person => person.Id == dialogue.SpeakerId).Name,
                    RecipientIds = new List<string> { memory.OwnerId },
                    Text = exchange.PlayerClaim,
                    SpeechAct = InferSpeechAct(exchange.PlayerClaim),
                    ClaimStatus = "ATTRIBUTED_ONLY",
                    Emitted = true
                });
                utterances.Add(new AutonomousUtterance
                {
                    UtteranceId = memory.EventId + ":exchange" + (index + 1) + ":owner",
                    SpeakerId = memory.OwnerId,
                    SpeakerName = people.First(person => person.Id == memory.OwnerId).Name,
                    RecipientIds = new List<string> { dialogue.SpeakerId },
                    Text = exchange.CharacterReply,
                    SpeechAct = InferSpeechAct(exchange.CharacterReply),
                    ClaimStatus = "ATTRIBUTED_ONLY",
                    SourceEventIds = exchange.ReplySourceEventIds.ToList(),
                    Emitted = true
                });
            }
            var interaction = new InteractionMetadata
            {
                InteractionId = memory.EventId,
                TopicKey = "direct_dialogue",
                Completed = true,
                Participants = people,
                Utterances = utterances,
                SocialBeat = InferSocialBeat(utterances.Select(utterance => utterance.Text))
            };
            interaction.Normalize();
            if (!IsMeaningfulInteraction(interaction)) { continue; }
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = BuildInteractionEpisode(memory.EventId, interaction, memory, currentCampaignStep),
                Sequence = memory.Sequence,
                SourceMemory = memory
            });
        }
    }

    private static void BuildAutonomousConversationCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep)
    {
        foreach (MemoryRecord memory in Memories
            .Where(memory =>
                memory.EventType == AutonomousConversationEventType &&
                memory.Interaction != null &&
                memory.Interaction.Completed &&
                memory.Interaction.CompletionStatus == "completed" &&
                memory.Status is "active" or "pending_embedding")
            .GroupBy(memory => memory.Interaction!.InteractionId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(memory => memory.Sequence).First()))
        {
            InteractionMetadata interaction = memory.Interaction!.Clone();
            foreach (MemoryConversationPerson person in interaction.Participants)
            {
                person.Name = ResolveMemoryConversationName(person.Id, person.Name, currentParticipants);
            }
            if (!IsMeaningfulInteraction(interaction)) { continue; }
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = BuildInteractionEpisode(memory.EventId, interaction, memory, currentCampaignStep),
                Sequence = memory.Sequence,
                SourceMemory = memory
            });
        }
    }

    private static MemoryConversationEpisode BuildInteractionEpisode(
        string episodeId,
        InteractionMetadata interaction,
        MemoryRecord sourceMemory,
        int currentCampaignStep)
    {
        List<string> knownBy = interaction.Participants.Select(person => person.Id)
            .Concat(interaction.Utterances.Select(utterance => utterance.SpeakerId))
            .Concat(interaction.Utterances.SelectMany(utterance => utterance.RecipientIds))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var participants = interaction.Participants.Select(person => new MemoryConversationEpisodeParticipant
        {
            Id = person.Id,
            Name = person.Name,
            Roles = new List<string> { "interaction_participant" }
        }).ToList();
        foreach (MemoryConversationEpisodeParticipant participant in participants)
        {
            if (interaction.Utterances.Any(utterance => utterance.SpeakerId == participant.Id))
            {
                participant.Roles.Add("speaker");
            }
            if (interaction.Utterances.Any(utterance => utterance.RecipientIds.Contains(participant.Id)))
            {
                participant.Roles.Add("recipient");
            }
            participant.Roles = participant.Roles.Distinct(StringComparer.Ordinal).ToList();
        }

        List<MemoryConversationLoggedUtterance> logged = interaction.Utterances.Select(utterance =>
            new MemoryConversationLoggedUtterance
            {
                UtteranceId = utterance.UtteranceId,
                SpeakerId = utterance.SpeakerId,
                SpeakerName = utterance.SpeakerName,
                RecipientIds = utterance.RecipientIds.ToList(),
                Text = utterance.Text,
                SpeechAct = utterance.SpeechAct,
                ClaimStatus = "ATTRIBUTED_ONLY",
                SourceEventIds = utterance.SourceEventIds.ToList()
            }).ToList();
        List<MemoryConversationProposition> propositions = logged.Select((utterance, index) =>
            new MemoryConversationProposition
            {
                Id = "P" + (index + 1),
                Kind = "ATTRIBUTED_UTTERANCE",
                Text = utterance.SpeakerName + " said: “" + CleanText(utterance.Text, 360) + "”",
                Authority = "ATTRIBUTED_ONLY",
                KnownBy = utterance.RecipientIds.Append(utterance.SpeakerId).Distinct(StringComparer.Ordinal).ToList(),
				SourceEventIds = new List<string> { episodeId },
				SourceUtteranceIds = new List<string> { utterance.UtteranceId }
            }).ToList();
        string participantNames = string.Join(" and ", participants.Take(3).Select(person => person.Name));
        string beat = interaction.SocialBeat;
        string subject = string.IsNullOrWhiteSpace(beat)
            ? "an earlier exchange between " + participantNames
            : "the earlier " + beat.Replace('_', ' ') + " between " + participantNames;
        string familyId = interaction.SemanticFamilyId;
        if (string.IsNullOrWhiteSpace(familyId) && interaction.SourceEpisodeIds.Count > 0)
        {
            familyId = "source:" + interaction.SourceEpisodeIds[0];
        }
        if (string.IsNullOrWhiteSpace(familyId))
        {
            familyId = BuildStableMemoryConversationKey(
                "interaction",
                beat + "|" + string.Join("|", logged.Select(utterance => utterance.Text)));
        }
        string pairSubject = interaction.PairSubjectKey;
        if (string.IsNullOrWhiteSpace(pairSubject))
        {
            pairSubject = BuildPairSubjectKey(knownBy, subject);
        }
        return new MemoryConversationEpisode
        {
            EpisodeId = episodeId,
            EpisodeClass = "PAST_INTERACTION",
            Subject = CleanText(subject, 360),
            Time = BuildEpisodeTime(sourceMemory.CampaignStep, sourceMemory.RoundId, sourceMemory.CreatedUtc, currentCampaignStep),
            Participants = participants,
            KnownBy = knownBy,
            Propositions = propositions,
            LoggedUtterances = logged,
            MemorabilityHooks = new List<string> { SocialBeatToHook(beat) }.Where(value => value.Length > 0).ToList(),
            SupportingOperationalFacts = new List<MemoryConversationProposition>(),
            UncertainMaterial = new List<MemoryConversationProposition>(),
            SemanticFamilyId = familyId,
            PairSubjectKey = pairSubject,
            SocialBeat = beat,
            SourceEventIds = interaction.SourceEpisodeIds.Prepend(episodeId).Distinct(StringComparer.Ordinal).ToList(),
            SourceMemoryIds = new List<string> { sourceMemory.Id },
            SourceProvenance = sourceMemory.Provenance,
            SourceReliability = "speech_occurrence_authoritative_claims_attributed_only"
        };
    }

    private static void BuildCombatEpisodeCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep,
        MemoryConversationOptions options)
    {
        HashSet<string> discovered = options.DiscoveredCreatureIds
            .Select(id => CleanId(id))
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        if (discovered.Count == 0) { return; }
        foreach (CombatKillEvent combatEvent in CombatEvents)
        {
            if (string.IsNullOrWhiteSpace(combatEvent.Id) || combatEvent.Significance <= 0.0) { continue; }
            if (discovered.Count > 0 &&
                !discovered.Contains(CleanId(combatEvent.VictimSpecies)) &&
                !discovered.Contains(CleanId(combatEvent.VictimName)))
            {
                continue;
            }

            List<CrewInteractionEvent> linkedAssistance = CrewInteractionEvents
                .Where(interaction =>
                    interaction.InteractionType == "armed_assistance" &&
                    interaction.Evidence.SourceEventIds.Contains(combatEvent.Id, StringComparer.Ordinal))
                .ToList();
            List<string> knownBy = combatEvent.WitnessOwnerIds.ToList();
            if (!string.IsNullOrWhiteSpace(combatEvent.KillerOwnerId)) { knownBy.Insert(0, combatEvent.KillerOwnerId); }
            knownBy.AddRange(linkedAssistance.SelectMany(interaction =>
                new[] { interaction.ActorId, interaction.TargetId }));
            knownBy = knownBy.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
            if (knownBy.Count == 0) { continue; }
            var episodeParticipants = new List<MemoryConversationEpisodeParticipant>();
            if (!string.IsNullOrWhiteSpace(combatEvent.KillerOwnerId))
            {
                episodeParticipants.Add(new MemoryConversationEpisodeParticipant
                {
                    Id = combatEvent.KillerOwnerId,
                    Name = ResolveMemoryConversationName(combatEvent.KillerOwnerId, combatEvent.KillerName, currentParticipants),
                    Roles = new List<string> { "killer", "event_owner" }
                });
            }
            foreach (string witnessId in combatEvent.WitnessOwnerIds)
            {
                episodeParticipants.Add(new MemoryConversationEpisodeParticipant
                {
                    Id = witnessId,
                    Name = ResolveMemoryConversationName(witnessId, string.Empty, currentParticipants),
                    Roles = new List<string> { "witness" }
                });
            }
            foreach (CrewInteractionEvent assistance in linkedAssistance)
            {
                episodeParticipants.Add(new MemoryConversationEpisodeParticipant
                {
                    Id = assistance.TargetId,
                    Name = ResolveMemoryConversationName(
                        assistance.TargetId,
                        assistance.TargetName,
                        currentParticipants),
                    Roles = new List<string> { "assisted_crew", "event_participant" }
                });
            }
            episodeParticipants = episodeParticipants
                .GroupBy(person => person.Id, StringComparer.Ordinal)
                .Select(group => new MemoryConversationEpisodeParticipant
                {
                    Id = group.Key,
                    Name = group.Select(person => person.Name)
                        .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? group.Key,
                    Roles = group.SelectMany(person => person.Roles)
                        .Distinct(StringComparer.Ordinal)
                        .ToList()
                })
                .ToList();

            string killerName = string.IsNullOrWhiteSpace(combatEvent.KillerName) ? "A crewmember" : combatEvent.KillerName;
            string victimName = string.IsNullOrWhiteSpace(combatEvent.VictimName) ? combatEvent.VictimSpecies : combatEvent.VictimName;
            string occurrence = killerName + " killed " + victimName + ".";
            var propositions = new List<MemoryConversationProposition>
            {
                AuthoritativeProposition("P1", "OCCURRENCE", occurrence, knownBy, combatEvent.Id),
                AuthoritativeProposition(
                    "P2",
                    "OUTCOME",
                    victimName + " was killed during that encounter.",
                    knownBy,
                    combatEvent.Id)
            };
            if (!string.IsNullOrWhiteSpace(combatEvent.WeaponName))
            {
                propositions.Insert(1, AuthoritativeProposition(
                    "P2",
                    "OCCURRENCE",
                    killerName + " used " + combatEvent.WeaponName + ".",
                    knownBy,
                    combatEvent.Id));
            }
            foreach (CrewInteractionEvent assistance in linkedAssistance)
            {
                propositions.Add(AuthoritativeProposition(
                    string.Empty,
                    "OUTCOME",
                    CrewInteractionOutcome(
                        assistance,
                        ResolveMemoryConversationName(assistance.ActorId, assistance.ActorName, currentParticipants),
                        ResolveMemoryConversationName(assistance.TargetId, assistance.TargetName, currentParticipants)),
                    knownBy,
                    assistance.Id));
            }
            for (int index = 0; index < propositions.Count; index++) { propositions[index].Id = "P" + (index + 1); }
            var hooks = new List<string> { "DANGER", "CONSEQUENCE" };
            if (combatEvent.CombatStrengthTier >= 2) { hooks.Add("UNUSUAL_SUCCESS"); }
            if (linkedAssistance.Count > 0)
            {
                hooks.Add("RESCUE");
                hooks.Add("GRATITUDE");
            }
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = new MemoryConversationEpisode
                {
                    EpisodeId = combatEvent.Id,
                    EpisodeClass = "NOTABLE_EVENT",
                    Subject = CleanText(occurrence.TrimEnd('.'), 360),
                    Time = BuildEpisodeTime(combatEvent.CampaignStep, combatEvent.RoundId, combatEvent.CreatedUtc, currentCampaignStep),
                    Participants = episodeParticipants,
                    KnownBy = knownBy,
                    Propositions = propositions,
                    MemorabilityHooks = hooks,
                    SemanticFamilyId = "combat:" + CleanId(combatEvent.KillerOwnerId, "unknown") + ":" + CleanId(combatEvent.VictimSpecies, "creature"),
                    PairSubjectKey = BuildPairSubjectKey(knownBy, occurrence),
                    SocialBeat = linkedAssistance.Count > 0 ? "gratitude" : string.Empty,
                    SourceEventIds = new[] { combatEvent.Id }
                        .Concat(linkedAssistance.Select(interaction => interaction.Id))
                        .Distinct(StringComparer.Ordinal)
                        .ToList(),
                    SourceProvenance = "game_telemetry",
                    SourceReliability = "authoritative_telemetry"
                },
                Sequence = Math.Max(
                    combatEvent.Sequence,
                    linkedAssistance.Select(interaction => interaction.Sequence).DefaultIfEmpty(0).Max())
            });
        }
    }

    private static void BuildCrewInteractionCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep)
    {
        foreach (CrewInteractionEvent interaction in CrewInteractionEvents)
        {
            if (!IsNotableCrewInteraction(interaction)) { continue; }
            if (interaction.InteractionType == "armed_assistance" &&
                interaction.Evidence.SourceEventIds.Any(sourceId =>
                    candidates.Any(candidate =>
                        candidate.Episode.EpisodeId == sourceId &&
                        candidate.Episode.SourceEventIds.Contains(interaction.Id, StringComparer.Ordinal))))
            {
                // The relationship beat is folded into its authoritative combat
                // candidate so the same rescue is not offered twice. A linked
                // combat record that was discovery-gated never suppresses the
                // generic, creature-safe assistance candidate below.
                continue;
            }
            List<string> knownBy = new[] { interaction.ActorId, interaction.TargetId }
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (knownBy.Count < 2) { continue; }
            string actorName = ResolveMemoryConversationName(interaction.ActorId, interaction.ActorName, currentParticipants);
            string targetName = ResolveMemoryConversationName(interaction.TargetId, interaction.TargetName, currentParticipants);
            string subject = interaction.InteractionType == "armed_assistance"
                ? BuildCrewInteractionSummary(actorName, targetName, interaction.InteractionType, interaction.Units)
                : string.IsNullOrWhiteSpace(interaction.Summary)
                    ? BuildCrewInteractionSummary(actorName, targetName, interaction.InteractionType, interaction.Units)
                    : interaction.Summary;
            string hook = interaction.InteractionType switch
            {
                "rescue" or "cpr" or "cpr_hurt" or "cpr_skilled" or "armed_assistance" => "RESCUE",
                "arrest" or "release" => "RELATIONSHIP_CHANGE",
                "harm" or "medicine_harmful" => "CONFLICT",
                "medicine_beneficial" or "music_benefit" => "GRATITUDE",
                _ => "CONSEQUENCE"
            };
            var propositions = new List<MemoryConversationProposition>
            {
                AuthoritativeProposition("P1", "OCCURRENCE", subject, knownBy, interaction.Id),
                AuthoritativeProposition(
                    "P2",
                    "OUTCOME",
                    CrewInteractionOutcome(interaction, actorName, targetName),
                    knownBy,
                    interaction.Id)
            };
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = new MemoryConversationEpisode
                {
                    EpisodeId = interaction.Id,
                    EpisodeClass = "NOTABLE_EVENT",
                    Subject = CleanText(subject.TrimEnd('.'), 360),
                    Time = BuildEpisodeTime(interaction.CampaignStep, interaction.RoundId, interaction.CreatedUtc, currentCampaignStep),
                    Participants = new List<MemoryConversationEpisodeParticipant>
                    {
                        new() { Id = interaction.ActorId, Name = actorName, Roles = new List<string> { "actor", "event_owner" } },
                        new() { Id = interaction.TargetId, Name = targetName, Roles = new List<string> { "target", "event_participant" } }
                    },
                    KnownBy = knownBy,
                    Propositions = propositions,
                    MemorabilityHooks = new List<string> { hook, "CONSEQUENCE" }.Distinct(StringComparer.Ordinal).ToList(),
                    SemanticFamilyId = "crew:" + interaction.InteractionType + ":" + string.Join(":", knownBy.OrderBy(id => id, StringComparer.Ordinal)),
                    PairSubjectKey = BuildPairSubjectKey(knownBy, subject),
                    SocialBeat = interaction.InteractionType is "harm" or "arrest" or "medicine_harmful" ? "conflict" :
                        interaction.InteractionType is "rescue" or "cpr" or "cpr_hurt" or "cpr_skilled" or
                            "armed_assistance" or "medicine_beneficial" or "music_benefit"
                            ? "gratitude"
                            : "relationship_change",
                    SourceEventIds = new[] { interaction.Id }
                        .Concat(interaction.Evidence.SourceEventIds)
                        .Distinct(StringComparer.Ordinal)
                        .ToList(),
                    SourceProvenance = "game_telemetry",
                    SourceReliability = "authoritative_telemetry"
                },
                Sequence = interaction.Sequence
            });
        }
    }

    private static void BuildCrewDeathCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep)
    {
        foreach (IGrouping<string, MemoryRecord> group in Memories
            .Where(memory =>
                memory.EventType == "crew_death" &&
                memory.Status is "active" or "pending_embedding" &&
                !string.IsNullOrWhiteSpace(memory.EventId))
            .GroupBy(memory => memory.EventId, StringComparer.Ordinal))
        {
            MemoryRecord memory = group.OrderByDescending(item => item.Sequence).First();
            List<string> knownBy = group.Select(item => item.OwnerId).Distinct(StringComparer.Ordinal).ToList();
            if (knownBy.Count == 0) { continue; }
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = new MemoryConversationEpisode
                {
                    EpisodeId = memory.EventId,
                    EpisodeClass = "NOTABLE_EVENT",
                    Subject = CleanText(memory.Summary.TrimEnd('.'), 360),
                    Time = BuildEpisodeTime(memory.CampaignStep, memory.RoundId, memory.CreatedUtc, currentCampaignStep),
                    Participants = knownBy.Select(id => new MemoryConversationEpisodeParticipant
                    {
                        Id = id,
                        Name = ResolveMemoryConversationName(id, group.First(item => item.OwnerId == id).OwnerName, currentParticipants),
                        Roles = new List<string> { "crew_recipient" }
                    }).ToList(),
                    KnownBy = knownBy,
                    Propositions = new List<MemoryConversationProposition>
                    {
                        AuthoritativeProposition("P1", "OCCURRENCE", memory.Summary, knownBy, memory.EventId)
                    },
                    MemorabilityHooks = new List<string> { "LOSS", "CONSEQUENCE" },
                    SemanticFamilyId = BuildStableMemoryConversationKey("crew_death", memory.Summary),
                    PairSubjectKey = BuildPairSubjectKey(knownBy, memory.Summary),
                    SourceEventIds = new List<string> { memory.EventId },
                    SourceMemoryIds = group.Select(item => item.Id).ToList(),
                    SourceProvenance = memory.Provenance,
                    SourceReliability = "authoritative_telemetry"
                },
                Sequence = memory.Sequence,
                SourceMemory = memory
            });
        }
    }

    private static bool IsNotableCrewInteraction(CrewInteractionEvent interaction)
    {
        if (interaction.InteractionType is "rescue" or "cpr" or "cpr_hurt" or "cpr_skilled" or
            "arrest" or "armed_assistance") { return true; }
        if (interaction.InteractionType == "release") { return interaction.Significance >= 0.25; }
        if (interaction.InteractionType is "harm" or "medicine_harmful")
        {
            return interaction.Significance >= 0.2 || interaction.Units > 1;
        }
        if (interaction.InteractionType is "medicine_beneficial" or "music_benefit")
        {
            return interaction.Significance >= 0.3;
        }
        return false;
    }

    private static string CrewInteractionOutcome(CrewInteractionEvent interaction, string actorName, string targetName) =>
        interaction.InteractionType switch
        {
            "rescue" => targetName + " was rescued by " + actorName + ".",
            "cpr" => targetName + " was resuscitated by " + actorName + ".",
            "cpr_hurt" => actorName + " tried to help " + targetName + " with CPR, but poor technique caused internal injury.",
            "cpr_skilled" => actorName + " gave " + targetName + " skilled CPR and earned deep gratitude.",
            "arrest" => targetName + " was arrested by " + actorName + ".",
            "release" => actorName + " released " + targetName + " from handcuffs.",
            "harm" => actorName + " harmed " + targetName + ".",
            "medicine_beneficial" => actorName + " applied medicine that benefited " + targetName + ".",
            "medicine_harmful" => actorName + " applied medicine that harmed " + targetName + ".",
            "armed_assistance" => actorName + " killed the enemy targeting badly injured " + targetName + ".",
            "music_benefit" => actorName + " played music that made " + targetName + " feel better.",
            _ => CleanText(interaction.Summary, 360)
        };

    private static void BuildEventLinkedTaskCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyDictionary<string, MemoryConversationCandidate> eligibleBaseById,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep)
    {
        foreach (MemoryRecord order in Memories
            .Where(memory =>
                IsActivityMemory(memory) &&
                ActivityPhase(memory) == "ended" &&
                memory.Evidence != null &&
                memory.Evidence.SourceEventIds.Count > 0 &&
                memory.Status is "active" or "pending_embedding")
            .GroupBy(memory => memory.EventId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(memory => memory.Sequence).First()))
        {
            string linkedSourceId = order.Evidence.SourceEventIds.FirstOrDefault(eligibleBaseById.ContainsKey) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(linkedSourceId)) { continue; }
            MemoryConversationCandidate root = eligibleBaseById[linkedSourceId];
            MemoryConversationEpisode episode = root.Episode.Clone();
            episode.EpisodeId = order.EventId;
            episode.EpisodeClass = "EVENT_LINKED_TASK";
            episode.Time = BuildEpisodeTime(order.CampaignStep, order.RoundId, order.CreatedUtc, currentCampaignStep);
            episode.SourceEventIds = episode.SourceEventIds
                .Concat(order.Evidence.SourceEventIds)
                .Append(order.EventId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            episode.SourceMemoryIds.Add(order.Id);
			string orderFact = BuildSpeechSafeLinkedTaskFact(order);
            var knownBy = new[] { order.OwnerId, order.RequesterId }
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            episode.SupportingOperationalFacts.Add(new MemoryConversationProposition
            {
                Id = "O1",
                Kind = "SUPPORTING_OPERATIONAL_FACT",
                Text = orderFact,
                Authority = order.Evidence.EpistemicStatus is "authoritative_telemetry" or "observed_event"
                    ? "AUTHORITATIVE_TELEMETRY"
                    : "ATTRIBUTED_ONLY",
                KnownBy = knownBy,
                SourceEventIds = new List<string> { order.EventId }
            });
            foreach (string ownerId in knownBy)
            {
                if (!episode.KnownBy.Contains(ownerId)) { episode.KnownBy.Add(ownerId); }
                string linkedRole = ownerId == order.OwnerId
                    ? "linked_task_owner"
                    : "linked_task_participant";
                MemoryConversationEpisodeParticipant? existingParticipant =
                    episode.Participants.FirstOrDefault(person => person.Id == ownerId);
                if (existingParticipant == null)
                {
                    episode.Participants.Add(new MemoryConversationEpisodeParticipant
                    {
                        Id = ownerId,
                        Name = ResolveMemoryConversationName(
                            ownerId,
                            ownerId == order.OwnerId ? order.OwnerName : order.RequesterName,
                            currentParticipants),
                        Roles = new List<string> { linkedRole }
                    });
                }
                else if (!existingParticipant.Roles.Contains(linkedRole, StringComparer.Ordinal))
                {
                    existingParticipant.Roles.Add(linkedRole);
                }
            }
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = episode,
                Sequence = Math.Max(order.Sequence, root.Sequence),
                SourceMemory = order
            });
        }
    }

	private static string BuildSpeechSafeLinkedTaskFact(MemoryRecord order)
	{
		ActivityEpisode activity = EnsureActivityEpisodeLocked(order);
		string ownerName = string.IsNullOrWhiteSpace(order.OwnerName)
			? "The crewmember"
			: CleanText(order.OwnerName, 160);
		string target = string.IsNullOrWhiteSpace(activity.Target)
			? string.Empty
			: " involving " + CleanText(activity.Target, 180);
		string fact = ownerName + " spent time on " +
			activity.Kind.Replace('_', ' ').ToLowerInvariant() + target;
		if (activity.Result != null)
		{
			fact += activity.Result.Classification switch
			{
				"success" => ", with a recorded successful result",
				"partial" => ", with a recorded partly successful result",
				"failure" => ", with a recorded unsuccessful result",
				_ => string.Empty
			};
		}
		else if (activity.EndReason is "reassigned" or "cancelled" or "round_end" or "session_reloaded")
		{
			fact += " before the activity ended because of " + activity.EndReason.Replace('_', ' ');
		}
		return fact + ".";
	}

    private static void BuildReflectionCandidatesLocked(
        List<MemoryConversationCandidate> candidates,
        IReadOnlyDictionary<string, MemoryConversationCandidate> eligibleBaseById,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        int currentCampaignStep)
    {
        foreach (MemoryRecord reflection in Memories
            .Where(memory =>
                memory.EventType == "expedition_reflection" &&
                memory.Evidence != null &&
                memory.Evidence.SourceEventIds.Count > 0 &&
                memory.Status is "active" or "pending_embedding")
            .GroupBy(memory => memory.EventId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(memory => memory.Sequence).First()))
        {
            string linkedSourceId = reflection.Evidence.SourceEventIds.FirstOrDefault(eligibleBaseById.ContainsKey) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(linkedSourceId)) { continue; }
            MemoryConversationCandidate root = eligibleBaseById[linkedSourceId];
            if (!root.Episode.KnownBy.Contains(reflection.OwnerId) &&
                root.Episode.Participants.All(person => person.Id != reflection.OwnerId))
            {
                continue;
            }
            MemoryConversationEpisode episode = root.Episode.Clone();
            episode.EpisodeId = reflection.EventId;
            episode.EpisodeClass = "SUBJECTIVE_RECOLLECTION";
            episode.Time = BuildEpisodeTime(reflection.CampaignStep, reflection.RoundId, reflection.CreatedUtc, currentCampaignStep);
            episode.KnownBy = new List<string> { reflection.OwnerId };
            episode.SourceEventIds = episode.SourceEventIds
                .Concat(reflection.Evidence.SourceEventIds)
                .Append(reflection.EventId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            episode.SourceMemoryIds.Add(reflection.Id);
            episode.SourceProvenance = reflection.Provenance;
            episode.SourceReliability = "generated_subjective_recollection_linked_to_eligible_episode";
            episode.UncertainMaterial.Add(new MemoryConversationProposition
            {
                Id = "U1",
                Kind = "SUBJECTIVE",
                Text = reflection.Summary,
                Authority = "GENERATED_REFLECTION",
                KnownBy = new List<string> { reflection.OwnerId },
                SourceEventIds = reflection.Evidence.SourceEventIds.ToList()
            });
            if (episode.Participants.All(person => person.Id != reflection.OwnerId))
            {
                episode.Participants.Add(new MemoryConversationEpisodeParticipant
                {
                    Id = reflection.OwnerId,
                    Name = ResolveMemoryConversationName(reflection.OwnerId, reflection.OwnerName, currentParticipants),
                    Roles = new List<string> { "recollector" }
                });
            }
            else
            {
                MemoryConversationEpisodeParticipant owner = episode.Participants.First(person => person.Id == reflection.OwnerId);
                if (!owner.Roles.Contains("recollector")) { owner.Roles.Add("recollector"); }
            }
            candidates.Add(new MemoryConversationCandidate
            {
                Episode = episode,
                Sequence = reflection.Sequence,
                SourceMemory = reflection
            });
        }
    }

    private static MemoryConversationProposition AuthoritativeProposition(
        string id,
        string kind,
        string text,
        IEnumerable<string> knownBy,
        string sourceEventId) => new()
        {
            Id = id,
            Kind = kind,
            Text = CleanText(text, 600),
            Authority = "AUTHORITATIVE_TELEMETRY",
            KnownBy = knownBy.Distinct(StringComparer.Ordinal).ToList(),
            SourceEventIds = new List<string> { sourceEventId }
        };

    private static MemoryConversationEpisodeTime BuildEpisodeTime(
        int campaignStep,
        string roundId,
        string createdUtc,
        int currentCampaignStep) => new()
        {
            CampaignStep = Math.Max(0, campaignStep),
            RoundId = CleanText(roundId, 200),
            CreatedUtc = CleanText(createdUtc, 80),
            AgeSteps = Math.Max(0, currentCampaignStep - Math.Max(0, campaignStep))
        };

    private static void CompleteEpisodePolicies(
        MemoryConversationEpisode episode,
        IReadOnlyList<MemoryConversationPerson> currentParticipants,
        string focalSpeakerId)
    {
        int currentWitnesses = episode.KnownBy.Count(id => currentParticipants.Any(person => person.Id == id));
        episode.SpeakerPolicies.Clear();
        episode.JoinerAffordances.Clear();
        foreach (MemoryConversationPerson person in currentParticipants)
        {
            bool knowsEpisode = episode.KnownBy.Contains(person.Id);
            bool interactionParticipant = episode.EpisodeClass == "PAST_INTERACTION" &&
                episode.Participants.Any(participant => participant.Id == person.Id);
            string policy = interactionParticipant
                ? "INTERACTION_PARTICIPANT"
                : episode.EpisodeClass == "SUBJECTIVE_RECOLLECTION" && knowsEpisode
                    ? "OWNER_REPORT"
                    : knowsEpisode && currentWitnesses >= 2
                        ? "SHARED_WITNESS"
                        : knowsEpisode
                            ? "OWNER_REPORT"
                            : episode.LoggedUtterances.Count > 0
                                ? "QUOTED_REPORT_LISTENER"
                                : "LISTENER_REACTION";
            List<string> allowedPropositionIds = episode.Propositions
                .Concat(episode.SupportingOperationalFacts)
                .Concat(episode.UncertainMaterial)
                .Where(proposition => proposition.KnownBy.Contains(person.Id))
                .Select(proposition => proposition.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            List<string> allowedUtteranceIds = episode.LoggedUtterances
                .Where(utterance =>
                    utterance.SpeakerId == person.Id ||
                    utterance.RecipientIds.Contains(person.Id))
                .Select(utterance => utterance.UtteranceId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            episode.SpeakerPolicies.Add(new MemoryConversationSpeakerPolicy
            {
                SpeakerId = person.Id,
                Policy = policy,
                AllowedPropositionIds = allowedPropositionIds,
                AllowedUtteranceIds = allowedUtteranceIds
            });

            if (person.Id == focalSpeakerId) { continue; }
            string affordanceKind;
            List<string> affordancePropositions;
            if (interactionParticipant)
            {
                affordanceKind = "LOGGED_INTERACTION_PARTICIPANT";
                affordancePropositions = allowedPropositionIds;
            }
            else if (knowsEpisode)
            {
                affordanceKind = "SHARED_EPISODE_DETAIL";
                affordancePropositions = allowedPropositionIds;
            }
            else
            {
                affordanceKind = "ROLE_REACTION_TO_SPOKEN_FACT";
                affordancePropositions = new List<string>();
            }
            episode.JoinerAffordances.Add(new MemoryConversationJoinerAffordance
            {
                ParticipantId = person.Id,
                Kind = affordanceKind,
                PropositionIds = affordancePropositions
            });
        }
    }

    private static string DetermineInformationBudget(
        MemoryConversationEpisode episode,
        IReadOnlyList<MemoryConversationPerson> currentParticipants)
    {
        int independentParts = episode.Propositions.Count +
            episode.SupportingOperationalFacts.Count +
            episode.UncertainMaterial.Count;
        if (episode.EpisodeClass == "PAST_INTERACTION" && IsStrongSocialBeat(episode.SocialBeat))
        {
            independentParts++;
        }
        string designatedJoinerId = currentParticipants.Count >= 3 ? currentParticipants[2].Id : string.Empty;
        bool distinctThirdContribution = !string.IsNullOrWhiteSpace(designatedJoinerId) &&
            episode.JoinerAffordances.Any(affordance =>
                affordance.ParticipantId == designatedJoinerId &&
                (((affordance.Kind is "SHARED_EPISODE_DETAIL" or "LOGGED_INTERACTION_PARTICIPANT") &&
                    affordance.PropositionIds.Count > 0) ||
                 (affordance.Kind == "ROLE_REACTION_TO_SPOKEN_FACT" && independentParts >= 4)));
        if (distinctThirdContribution && independentParts >= 4) { return "GROUP_CAPABLE"; }
        if (independentParts >= 4) { return "DEVELOPED"; }
        if (independentParts >= 3 || episode.LoggedUtterances.Count >= 2) { return "COMPACT"; }
        return "MINIMAL";
    }

    private static bool IsEligibleEpisode(MemoryConversationEpisode episode)
    {
        if (!IsEligibleEpisodeClass(episode.EpisodeClass) || string.IsNullOrWhiteSpace(episode.Subject)) { return false; }
        if (episode.EpisodeClass == "PAST_INTERACTION")
        {
            return episode.LoggedUtterances.Count >= 2 && episode.Propositions.Count > 0 &&
                IsStrongSocialBeat(episode.SocialBeat);
        }
        if (episode.EpisodeClass == "EVENT_LINKED_TASK")
        {
            return episode.SupportingOperationalFacts.Count > 0 && episode.MemorabilityHooks.Any(IsNonRoutineHook);
        }
        if (episode.EpisodeClass == "SUBJECTIVE_RECOLLECTION")
        {
            return episode.UncertainMaterial.Count > 0 && episode.SourceEventIds.Count > 1 && episode.MemorabilityHooks.Any(IsNonRoutineHook);
        }
        return episode.Propositions.Count > 0 && episode.MemorabilityHooks.Any(IsNonRoutineHook);
    }

    private static bool IsEligibleEpisodeClass(string episodeClass) =>
        episodeClass is "NOTABLE_EVENT" or "PAST_INTERACTION" or "EVENT_LINKED_TASK" or "SUBJECTIVE_RECOLLECTION";

    private static bool IsNonRoutineHook(string hook) => hook is
        "CONSEQUENCE" or "OBSTACLE" or "SURPRISE" or "FAILURE" or "UNUSUAL_SUCCESS" or
        "DANGER" or "DISCOVERY" or "RESCUE" or "EMBARRASSMENT" or "DISAGREEMENT" or
        "MEMORABLE_QUOTE" or "GRATITUDE" or "PRAISE" or "BLAME" or "WARNING" or
        "ADMISSION" or "REASSURANCE" or "CONFLICT" or "RELATIONSHIP_CHANGE" or "LOSS";

    private static bool IsMeaningfulInteraction(InteractionMetadata interaction)
    {
        if (interaction.Utterances.Count < 2 || !IsStrongSocialBeat(interaction.SocialBeat)) { return false; }

        // A social label is not enough on its own. Require an actual two-sided,
        // substantive exchange so terse operational reminders and acknowledgments
        // cannot become Memory subjects through a loose lexical match.
        int substantiveUtterances = interaction.Utterances.Count(utterance =>
            Tokenize(utterance.Text).Distinct(StringComparer.Ordinal).Count() >= 3);
        int distinctSpeakers = interaction.Utterances
            .Select(utterance => utterance.SpeakerId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Count();
        return substantiveUtterances >= 2 && distinctSpeakers >= 2;
    }

    private static bool IsStrongSocialBeat(string socialBeat) => socialBeat is
        "disagreement" or "joke" or "warning" or "correction" or "conflict" or "admission" or
        "reassurance" or "tease" or "embarrassment" or "praise" or "blame" or
        "relationship_change" or "memorable_quote" or "unusual_request" or "gratitude";

    private static string InferSocialBeat(IEnumerable<string> utteranceTexts)
    {
        string text = " " + string.Join(" ", utteranceTexts).ToLowerInvariant() + " ";
        if (ContainsAny(text, " disagree", " you're wrong", " you are wrong", " not true")) { return "disagreement"; }
        if (ContainsAny(text, " watch out", " be careful", " careful!", " warning", " dangerous", " unsafe")) { return "warning"; }
        if (ContainsAny(text, " correction", " i meant", " that's not what", " that is not what", " got it wrong")) { return "correction"; }
        if (ContainsAny(text, " my fault", " i admit", " i shouldn't", " i should not")) { return "admission"; }
        if (ContainsAny(text, " it'll be okay", " it will be okay", " you're safe", " you are safe", " don't worry")) { return "reassurance"; }
        if (ContainsAny(text, " haha", " heh", " funny", " joke", " kidding")) { return "joke"; }
        if (ContainsAny(text, " idiot", " bastard", " shut up", " damn you")) { return "conflict"; }
        if (ContainsAny(text, " good work", " well done", " proud of", " impressive")) { return "praise"; }
        if (ContainsAny(text, " your fault", " blame", " because of you")) { return "blame"; }
        if (ContainsAny(text, " thank you", " thanks"))
        {
            // Gratitude is meaningful only when the exchange names more than the bare courtesy.
            return Tokenize(text).Distinct(StringComparer.Ordinal).Count() >= 8 ? "gratitude" : string.Empty;
        }
        return string.Empty;
    }

    private static string InferSpeechAct(string text)
    {
        text = CleanText(text, 600);
        if (text.EndsWith("?", StringComparison.Ordinal)) { return "QUESTION"; }
        string lowered = text.ToLowerInvariant();
        if (ContainsAny(lowered, "thanks", "thank you", "good work", "well done")) { return "ACKNOWLEDGE"; }
        if (ContainsAny(lowered, "remember", "you said", "you told")) { return "QUOTE_CALLBACK"; }
        return "REPORT";
    }

    private static string SocialBeatToHook(string socialBeat) => socialBeat switch
    {
        "disagreement" => "DISAGREEMENT",
        "joke" or "tease" or "memorable_quote" => "MEMORABLE_QUOTE",
        "warning" => "WARNING",
        "correction" => "DISAGREEMENT",
        "conflict" => "CONFLICT",
        "admission" => "ADMISSION",
        "reassurance" => "REASSURANCE",
        "gratitude" => "GRATITUDE",
        "praise" => "PRAISE",
        "blame" => "BLAME",
        "embarrassment" => "EMBARRASSMENT",
        "relationship_change" => "RELATIONSHIP_CHANGE",
        "unusual_request" => "SURPRISE",
        _ => string.Empty
    };

    private static bool ContainsAny(string text, params string[] values) =>
        values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAuditVocabulary(string line)
    {
        string lowered = " " + line.ToLowerInvariant() + " ";
        return ContainsAny(
            lowered,
            " schema ", " fact id", " source class", " epistemic", " campaign step", " enum",
            " according to the log", " the record says", " recorded memory", " memory database");
    }

    private static bool ClaimsPriorWitnessKnowledge(string line)
    {
        string lowered = " " + line.ToLowerInvariant() + " ";
        return ContainsAny(lowered, " i remember", " we remember", " when we ", " i saw ", " i was there", " we were there");
    }

    private static bool ReferencesAttributedOnlyMaterialAsFact(
        MemoryConversationEpisode episode,
        MemoryConversationTurnPlan plan,
        string line)
    {
        HashSet<string> referencedIds = plan.Propositions.ToHashSet(StringComparer.Ordinal);
        if (plan.SpeechAct == "ANSWER")
        {
            referencedIds.UnionWith(plan.SpokenPropositionIds);
        }
        bool usesAttributed = episode.Propositions
            .Concat(episode.SupportingOperationalFacts)
            .Concat(episode.UncertainMaterial)
            .Any(proposition =>
                referencedIds.Contains(proposition.Id) && proposition.Authority == "ATTRIBUTED_ONLY");
        if (!usesAttributed || string.IsNullOrWhiteSpace(line)) { return false; }
        HashSet<string> tokens = Tokenize(line).ToHashSet(StringComparer.Ordinal);
        bool attributed = tokens.Overlaps(new[]
        {
            "said", "told", "asked", "claimed", "joked", "warned", "recalled", "remembered",
            "according", "apparently", "supposedly"
        });
        return !attributed;
    }

    private static string BuildAutonomousTranscriptSummary(InteractionMetadata interaction)
    {
        string names = string.Join(", ", interaction.Participants.Select(person => person.Name));
        string transcript = string.Join(" ", interaction.Utterances.Select(utterance =>
            utterance.SpeakerName + " said, “" + CleanText(utterance.Text, 300) + "”"));
        return CleanText("Past crew exchange involving " + names + ". " + transcript, 2400);
    }

    private static List<MemoryConversationPerson> NormalizeMemoryConversationPeople(IEnumerable<MemoryConversationPerson> people)
    {
        var result = new List<MemoryConversationPerson>();
        foreach (MemoryConversationPerson person in people ?? Array.Empty<MemoryConversationPerson>())
        {
            person.Normalize();
            if (string.IsNullOrWhiteSpace(person.Id)) { continue; }
            MemoryConversationPerson? existing = result.FirstOrDefault(candidate => candidate.Id == person.Id);
            if (existing == null) { result.Add(person); }
            else if (string.IsNullOrWhiteSpace(existing.Name)) { existing.Name = person.Name; }
        }
        return result;
    }

    private static string ResolveMemoryConversationName(
        string ownerId,
        string preferredName,
        IReadOnlyList<MemoryConversationPerson> currentParticipants)
    {
        ownerId = CleanId(ownerId);
        preferredName = CleanText(preferredName, 160);
        if (!string.IsNullOrWhiteSpace(preferredName)) { return preferredName; }
        MemoryConversationPerson? current = currentParticipants.FirstOrDefault(person => person.Id == ownerId);
        if (current != null && !string.IsNullOrWhiteSpace(current.Name)) { return current.Name; }
        if (Owners.TryGetValue(ownerId, out OwnerInfo? owner) && !string.IsNullOrWhiteSpace(owner.Name)) { return owner.Name; }
        if (CrewProfiles.TryGetValue(ownerId, out CrewProfile? crew) && !string.IsNullOrWhiteSpace(crew.OwnerName)) { return crew.OwnerName; }
        if (CombatProfiles.TryGetValue(ownerId, out CombatProfile? combat) && !string.IsNullOrWhiteSpace(combat.OwnerName)) { return combat.OwnerName; }
        MemoryRecord? memory = Memories.FirstOrDefault(item => item.OwnerId == ownerId && !string.IsNullOrWhiteSpace(item.OwnerName));
        return memory != null ? memory.OwnerName : ownerId;
    }

    private static string BuildStableMemoryConversationKey(string prefix, string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizePhraseForComparison(value)));
        return prefix + ":" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static string BuildDeterministicAutonomousInteractionId(
        AutonomousConversationPayload payload)
    {
        string canonical = JsonSerializer.Serialize(new
        {
            payload.RoundId,
            payload.CampaignStep,
            payload.SessionId,
            payload.TopicKey,
            payload.FormKey,
            payload.SourceEpisodeId,
            sourceEpisodeIds = payload.SourceEpisodeIds.OrderBy(id => id, StringComparer.Ordinal),
            participants = payload.Participants
                .OrderBy(person => person.Id, StringComparer.Ordinal)
                .Select(person => new { person.Id, person.Name }),
            utterances = payload.Utterances.Select(utterance => new
            {
                utterance.SpeakerId,
                utterance.SpeakerName,
                recipientIds = utterance.RecipientIds.OrderBy(id => id, StringComparer.Ordinal),
                utterance.Text,
                utterance.SpeechAct,
                sourceEventIds = utterance.SourceEventIds.OrderBy(id => id, StringComparer.Ordinal),
                sourcePropositionIds = utterance.SourcePropositionIds.OrderBy(id => id, StringComparer.Ordinal),
                sourceUtteranceIds = utterance.SourceUtteranceIds.OrderBy(id => id, StringComparer.Ordinal)
            })
        }, MemoryConversationJsonOptions);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return "autonomous_" + Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static string BuildPairSubjectKey(IEnumerable<string> participantIds, string subject)
    {
        string pair = string.Join(":", participantIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal));
        return pair + ":" + BuildStableMemoryConversationKey("subject", subject);
    }

    private static void ValidateAutonomousConversationMemoryLocked(
        MemoryValidationReport report,
        MemoryRecord memory,
        string scope)
    {
        InteractionMetadata? interaction = memory.Interaction;
        if (interaction == null)
        {
            AddValidationError(report, "missing_interaction_metadata", scope,
                "An autonomous conversation memory has no structured interaction metadata.");
            return;
        }
        interaction.Normalize();
        if (!interaction.Completed || interaction.CompletionStatus != "completed")
        {
            AddValidationError(report, "incomplete_interaction_persisted", scope,
                "Only completed autonomous conversations may be persisted.");
        }
        if (interaction.Participants.Count < 2 ||
            interaction.Participants.All(person => person.Id != memory.OwnerId))
        {
            AddValidationError(report, "invalid_interaction_participants", scope,
                "The owner-scoped transcript must contain at least two participants and include its owner.");
        }
        HashSet<string> participantIds = interaction.Participants.Select(person => person.Id).ToHashSet(StringComparer.Ordinal);
        if (interaction.Utterances.Count == 0)
        {
            AddValidationError(report, "empty_emitted_transcript", scope,
                "An autonomous conversation memory contains no emitted utterance.");
        }
        foreach (AutonomousUtterance utterance in interaction.Utterances)
        {
            if (!participantIds.Contains(utterance.SpeakerId) ||
                utterance.RecipientIds.Any(recipientId => !participantIds.Contains(recipientId)))
            {
                AddValidationError(report, "interaction_identity_mismatch", scope,
                    "An emitted utterance references a speaker or recipient outside the interaction participants.");
                break;
            }
            if (utterance.ClaimStatus != "ATTRIBUTED_ONLY")
            {
                AddValidationError(report, "autonomous_claim_not_attributed", scope,
                    "Generated autonomous utterance content must remain attributed-only.");
                break;
            }
        }
    }

    private sealed class MemoryConversationCandidate
    {
        public MemoryConversationEpisode Episode { get; set; } = new();
        public string SourcePass { get; set; } = string.Empty;
        public double Score { get; set; }
        public double NoveltyPenalty { get; set; }
        public long Sequence { get; set; }
        public MemoryRecord? SourceMemory { get; set; }
    }

    private sealed class MemoryConversationRejection
    {
        public string SourceId { get; set; } = string.Empty;
        public string ReasonCode { get; set; } = string.Empty;
    }

    private sealed class MemoryConversationCooldowns
    {
        public HashSet<string> EpisodeIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FamilyIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> UtteranceIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> PairSubjects { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SocialBeats { get; } = new(StringComparer.Ordinal);

        public MemoryConversationCooldowns(MemoryConversationOptions options)
        {
            EpisodeIds.UnionWith(options.RecentEpisodeIds);
            FamilyIds.UnionWith(options.RecentFamilyIds);
            UtteranceIds.UnionWith(options.RecentUtteranceIds);
            PairSubjects.UnionWith(options.RecentPairSubjects);
            SocialBeats.UnionWith(options.RecentSocialBeats);
        }
    }

    private sealed class MemoryConversationOptions
    {
        public string FocalSpeakerId { get; set; } = string.Empty;
        public string QueryText { get; set; } = string.Empty;
        public List<float> QueryVector { get; set; } = new();
        public List<string> DiscoveredCreatureIds { get; set; } = new();
        public List<string> RecentEpisodeIds { get; set; } = new();
        public List<string> RecentFamilyIds { get; set; } = new();
        public List<string> RecentUtteranceIds { get; set; } = new();
        public List<string> RecentPairSubjects { get; set; } = new();
        public List<string> RecentSocialBeats { get; set; } = new();
        public bool IncludeDiagnostics { get; set; }

        public void Normalize()
        {
            FocalSpeakerId = CleanId(FocalSpeakerId);
            QueryText = CleanText(QueryText, 2000);
            QueryVector = (QueryVector ?? new List<float>()).Where(float.IsFinite).Take(4096).ToList();
            DiscoveredCreatureIds = NormalizeLowerIds(DiscoveredCreatureIds);
            RecentEpisodeIds = NormalizeExactIds(RecentEpisodeIds);
            RecentFamilyIds = NormalizeLowerIds(RecentFamilyIds);
            RecentUtteranceIds = NormalizeExactIds(RecentUtteranceIds);
            RecentPairSubjects = NormalizeLowerIds(RecentPairSubjects);
            RecentSocialBeats = NormalizeLowerIds(RecentSocialBeats);
        }
    }

    private sealed class AutonomousConversationPayload
    {
        public string InteractionId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string TopicKey { get; set; } = string.Empty;
        public string FormKey { get; set; } = string.Empty;
        public bool Completed { get; set; }
        public string CompletionStatus { get; set; } = string.Empty;
        public string CompletionReason { get; set; } = string.Empty;
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public List<MemoryConversationPerson> Participants { get; set; } = new();
        public List<AutonomousUtterance> Utterances { get; set; } = new();
        public string SourceEpisodeId { get; set; } = string.Empty;
        public List<string> SourceEpisodeIds { get; set; } = new();
        public string SemanticFamilyId { get; set; } = string.Empty;
        public string PairSubjectKey { get; set; } = string.Empty;
        public string SocialBeat { get; set; } = string.Empty;

        public void Normalize()
        {
            InteractionId = CleanText(InteractionId, 200);
            SessionId = CleanText(SessionId, 200);
            TopicKey = CleanId(TopicKey);
            FormKey = CleanId(FormKey);
            CompletionStatus = CleanId(CompletionStatus);
            if (string.IsNullOrWhiteSpace(CompletionStatus))
            {
                CompletionStatus = Completed ? "completed" : "incomplete";
            }
            CompletionReason = CleanText(CompletionReason, 360);
            CampaignStep = Math.Max(0, CampaignStep);
            RoundId = CleanText(RoundId, 200);
            Participants = NormalizeMemoryConversationPeople(Participants ?? new List<MemoryConversationPerson>());
            Utterances = (Utterances ?? new List<AutonomousUtterance>())
                .Where(utterance => utterance != null)
                .Take(MaxAutonomousUtterances)
                .ToList();
            foreach (AutonomousUtterance utterance in Utterances) { utterance.Normalize(); }
            Utterances.RemoveAll(utterance =>
                string.IsNullOrWhiteSpace(utterance.SpeakerId) || string.IsNullOrWhiteSpace(utterance.Text));
            SourceEpisodeId = CleanText(SourceEpisodeId, 200);
            SourceEpisodeIds = NormalizeExactIds(SourceEpisodeIds);
            SemanticFamilyId = CleanId(SemanticFamilyId);
            PairSubjectKey = CleanText(PairSubjectKey, 600).ToLowerInvariant();
            SocialBeat = CleanId(SocialBeat);
        }
    }

    private sealed class InteractionMetadata
    {
        public string InteractionId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string TopicKey { get; set; } = string.Empty;
        public string FormKey { get; set; } = string.Empty;
        public bool Completed { get; set; }
        public string CompletionStatus { get; set; } = string.Empty;
        public string CompletionReason { get; set; } = string.Empty;
        public List<MemoryConversationPerson> Participants { get; set; } = new();
        public List<AutonomousUtterance> Utterances { get; set; } = new();
        public string SourceEpisodeId { get; set; } = string.Empty;
        public List<string> SourceEpisodeIds { get; set; } = new();
        public string SemanticFamilyId { get; set; } = string.Empty;
        public string PairSubjectKey { get; set; } = string.Empty;
        public string SocialBeat { get; set; } = string.Empty;

        public void Normalize()
        {
            InteractionId = CleanText(InteractionId, 200);
            SessionId = CleanText(SessionId, 200);
            TopicKey = CleanId(TopicKey);
            FormKey = CleanId(FormKey);
            CompletionStatus = CleanId(CompletionStatus);
            if (string.IsNullOrWhiteSpace(CompletionStatus))
            {
                CompletionStatus = Completed ? "completed" : "incomplete";
            }
            CompletionReason = CleanText(CompletionReason, 360);
            Participants = NormalizeMemoryConversationPeople(Participants ?? new List<MemoryConversationPerson>());
            Utterances = (Utterances ?? new List<AutonomousUtterance>())
                .Where(utterance => utterance != null)
                .Take(MaxAutonomousUtterances)
                .ToList();
            foreach (AutonomousUtterance utterance in Utterances) { utterance.Normalize(); }
            Utterances.RemoveAll(utterance =>
                string.IsNullOrWhiteSpace(utterance.SpeakerId) || string.IsNullOrWhiteSpace(utterance.Text));
            SourceEpisodeId = CleanText(SourceEpisodeId, 200);
            SourceEpisodeIds = NormalizeExactIds(SourceEpisodeIds);
            SemanticFamilyId = CleanId(SemanticFamilyId);
            PairSubjectKey = CleanText(PairSubjectKey, 600).ToLowerInvariant();
            SocialBeat = CleanId(SocialBeat);
        }

        public InteractionMetadata Clone()
        {
            Normalize();
            return new InteractionMetadata
            {
                InteractionId = InteractionId,
                SessionId = SessionId,
                TopicKey = TopicKey,
                FormKey = FormKey,
                Completed = Completed,
                CompletionStatus = CompletionStatus,
                CompletionReason = CompletionReason,
                Participants = Participants.Select(person => person.Clone()).ToList(),
                Utterances = Utterances.Select(utterance => utterance.Clone()).ToList(),
                SourceEpisodeId = SourceEpisodeId,
                SourceEpisodeIds = SourceEpisodeIds.ToList(),
                SemanticFamilyId = SemanticFamilyId,
                PairSubjectKey = PairSubjectKey,
                SocialBeat = SocialBeat
            };
        }
    }

    private sealed class AutonomousUtterance
    {
        public string UtteranceId { get; set; } = string.Empty;
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public List<string> RecipientIds { get; set; } = new();
        public string Text { get; set; } = string.Empty;
        public string SpeechAct { get; set; } = string.Empty;
        public string ClaimStatus { get; set; } = "ATTRIBUTED_ONLY";
        public List<string> SourceEventIds { get; set; } = new();
		public List<string> SourcePropositionIds { get; set; } = new();
		public List<string> SourceUtteranceIds { get; set; } = new();
        public bool? Emitted { get; set; }

        public void Normalize()
        {
            UtteranceId = CleanText(UtteranceId, 240);
            SpeakerId = CleanId(SpeakerId);
            SpeakerName = CleanText(SpeakerName, 160);
            RecipientIds = NormalizeLowerIds(RecipientIds);
            Text = CleanText(Text, 600);
            SpeechAct = CleanText(SpeechAct, 60).ToUpperInvariant();
            ClaimStatus = "ATTRIBUTED_ONLY";
            SourceEventIds = NormalizeExactIds(SourceEventIds);
			SourcePropositionIds = NormalizePropositionIds(SourcePropositionIds);
			SourceUtteranceIds = NormalizeExactIds(SourceUtteranceIds);
        }

        public AutonomousUtterance Clone()
        {
            Normalize();
            return new AutonomousUtterance
            {
                UtteranceId = UtteranceId,
                SpeakerId = SpeakerId,
                SpeakerName = SpeakerName,
                RecipientIds = RecipientIds.ToList(),
                Text = Text,
                SpeechAct = SpeechAct,
                ClaimStatus = ClaimStatus,
                SourceEventIds = SourceEventIds.ToList(),
				SourcePropositionIds = SourcePropositionIds.ToList(),
				SourceUtteranceIds = SourceUtteranceIds.ToList(),
                Emitted = Emitted
            };
        }
    }

    private sealed class MemoryConversationPerson
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;

        public void Normalize()
        {
            Id = CleanId(Id);
            Name = CleanText(Name, 160);
            if (string.IsNullOrWhiteSpace(Name)) { Name = Id; }
        }

        public MemoryConversationPerson Clone() => new() { Id = Id, Name = Name };
    }

    private sealed class MemoryConversationTurnPlan
    {
        public string SpeakerId { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string SpeechAct { get; set; } = string.Empty;
        public List<string> Propositions { get; set; } = new();
        public string QuestionTarget { get; set; } = string.Empty;
        public string Stance { get; set; } = string.Empty;
        public string EpistemicPolicy { get; set; } = string.Empty;
        public List<string> SpokenPropositionIds { get; set; } = new();

        public void Normalize()
        {
            SpeakerId = CleanId(SpeakerId);
            Action = CleanText(Action, 20).ToUpperInvariant();
            SpeechAct = CleanText(SpeechAct, 40).ToUpperInvariant();
            Propositions = NormalizePropositionIds(Propositions);
            QuestionTarget = CleanId(QuestionTarget);
            Stance = CleanId(Stance);
            EpistemicPolicy = CleanText(EpistemicPolicy, 60).ToUpperInvariant();
            SpokenPropositionIds = NormalizePropositionIds(SpokenPropositionIds);
        }
    }

    private sealed class MemoryConversationEpisode
    {
        public int SchemaVersion { get; set; } = MemoryConversationSchemaVersion;
        public string EpisodeId { get; set; } = string.Empty;
        public string EpisodeClass { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public MemoryConversationEpisodeTime Time { get; set; } = new();
        public List<MemoryConversationEpisodeParticipant> Participants { get; set; } = new();
        public List<string> KnownBy { get; set; } = new();
        public List<MemoryConversationProposition> Propositions { get; set; } = new();
        public List<MemoryConversationLoggedUtterance> LoggedUtterances { get; set; } = new();
        public List<string> MemorabilityHooks { get; set; } = new();
        public List<MemoryConversationProposition> SupportingOperationalFacts { get; set; } = new();
        public List<MemoryConversationProposition> UncertainMaterial { get; set; } = new();
        public List<MemoryConversationSpeakerPolicy> SpeakerPolicies { get; set; } = new();
        public string InformationBudget { get; set; } = "MINIMAL";
        public string SemanticFamilyId { get; set; } = string.Empty;
        public string PairSubjectKey { get; set; } = string.Empty;
        public string SocialBeat { get; set; } = string.Empty;
        public List<string> SourceEventIds { get; set; } = new();
        public List<string> SourceMemoryIds { get; set; } = new();
        public string SourceProvenance { get; set; } = string.Empty;
        public string SourceReliability { get; set; } = string.Empty;
        public MemoryConversationRank Rank { get; set; } = new();
        public List<MemoryConversationJoinerAffordance> JoinerAffordances { get; set; } = new();

        public void Normalize()
        {
            EpisodeId = CleanText(EpisodeId, 240);
            EpisodeClass = CleanText(EpisodeClass, 60).ToUpperInvariant();
            Subject = CleanText(Subject, 360);
            Time ??= new MemoryConversationEpisodeTime();
            Participants ??= new List<MemoryConversationEpisodeParticipant>();
            foreach (MemoryConversationEpisodeParticipant participant in Participants) { participant.Normalize(); }
            Participants.RemoveAll(participant => string.IsNullOrWhiteSpace(participant.Id));
            KnownBy = NormalizeLowerIds(KnownBy);
            Propositions = NormalizePropositions(Propositions);
            LoggedUtterances ??= new List<MemoryConversationLoggedUtterance>();
            foreach (MemoryConversationLoggedUtterance utterance in LoggedUtterances) { utterance.Normalize(); }
            LoggedUtterances.RemoveAll(utterance => string.IsNullOrWhiteSpace(utterance.UtteranceId));
            MemorabilityHooks = (MemorabilityHooks ?? new List<string>())
                .Select(value => CleanText(value, 60).ToUpperInvariant())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            SupportingOperationalFacts = NormalizePropositions(SupportingOperationalFacts);
            UncertainMaterial = NormalizePropositions(UncertainMaterial);
            SpeakerPolicies ??= new List<MemoryConversationSpeakerPolicy>();
            foreach (MemoryConversationSpeakerPolicy policy in SpeakerPolicies) { policy.Normalize(); }
            InformationBudget = CleanText(InformationBudget, 40).ToUpperInvariant();
            SemanticFamilyId = CleanId(SemanticFamilyId);
            PairSubjectKey = CleanText(PairSubjectKey, 600).ToLowerInvariant();
            SocialBeat = CleanId(SocialBeat);
            SourceEventIds = NormalizeExactIds(SourceEventIds);
            SourceMemoryIds = NormalizeExactIds(SourceMemoryIds);
            SourceProvenance = CleanId(SourceProvenance);
            SourceReliability = CleanId(SourceReliability);
            Rank ??= new MemoryConversationRank();
            JoinerAffordances ??= new List<MemoryConversationJoinerAffordance>();
            foreach (MemoryConversationJoinerAffordance affordance in JoinerAffordances) { affordance.Normalize(); }
        }

        public MemoryConversationEpisode Clone()
        {
            Normalize();
            return new MemoryConversationEpisode
            {
                SchemaVersion = SchemaVersion,
                EpisodeId = EpisodeId,
                EpisodeClass = EpisodeClass,
                Subject = Subject,
                Time = Time.Clone(),
                Participants = Participants.Select(participant => participant.Clone()).ToList(),
                KnownBy = KnownBy.ToList(),
                Propositions = Propositions.Select(proposition => proposition.Clone()).ToList(),
                LoggedUtterances = LoggedUtterances.Select(utterance => utterance.Clone()).ToList(),
                MemorabilityHooks = MemorabilityHooks.ToList(),
                SupportingOperationalFacts = SupportingOperationalFacts.Select(proposition => proposition.Clone()).ToList(),
                UncertainMaterial = UncertainMaterial.Select(proposition => proposition.Clone()).ToList(),
                SpeakerPolicies = SpeakerPolicies.Select(policy => policy.Clone()).ToList(),
                InformationBudget = InformationBudget,
                SemanticFamilyId = SemanticFamilyId,
                PairSubjectKey = PairSubjectKey,
                SocialBeat = SocialBeat,
                SourceEventIds = SourceEventIds.ToList(),
                SourceMemoryIds = SourceMemoryIds.ToList(),
                SourceProvenance = SourceProvenance,
                SourceReliability = SourceReliability,
                Rank = Rank.Clone(),
                JoinerAffordances = JoinerAffordances.Select(affordance => affordance.Clone()).ToList()
            };
        }
    }

    private sealed class MemoryConversationEpisodeTime
    {
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public string CreatedUtc { get; set; } = string.Empty;
        public int AgeSteps { get; set; }

        public MemoryConversationEpisodeTime Clone() => new()
        {
            CampaignStep = CampaignStep,
            RoundId = RoundId,
            CreatedUtc = CreatedUtc,
            AgeSteps = AgeSteps
        };
    }

    private sealed class MemoryConversationEpisodeParticipant
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public List<string> Roles { get; set; } = new();

        public void Normalize()
        {
            Id = CleanId(Id);
            Name = CleanText(Name, 160);
            if (string.IsNullOrWhiteSpace(Name)) { Name = Id; }
            Roles = NormalizeLowerIds(Roles);
        }

        public MemoryConversationEpisodeParticipant Clone() => new()
        {
            Id = Id,
            Name = Name,
            Roles = Roles.ToList()
        };
    }

    private sealed class MemoryConversationProposition
    {
        public string Id { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string Authority { get; set; } = string.Empty;
        public List<string> KnownBy { get; set; } = new();
        public List<string> SourceEventIds { get; set; } = new();
		public List<string> SourceUtteranceIds { get; set; } = new();

        public void Normalize()
        {
            Id = CleanText(Id, 40).ToUpperInvariant();
            Kind = CleanText(Kind, 80).ToUpperInvariant();
            Text = CleanText(Text, 600);
            Authority = CleanText(Authority, 80).ToUpperInvariant();
            KnownBy = NormalizeLowerIds(KnownBy);
            SourceEventIds = NormalizeExactIds(SourceEventIds);
			SourceUtteranceIds = NormalizeExactIds(SourceUtteranceIds);
        }

        public MemoryConversationProposition Clone()
        {
            Normalize();
            return new MemoryConversationProposition
            {
                Id = Id,
                Kind = Kind,
                Text = Text,
                Authority = Authority,
                KnownBy = KnownBy.ToList(),
				SourceEventIds = SourceEventIds.ToList(),
				SourceUtteranceIds = SourceUtteranceIds.ToList()
            };
        }
    }

    private sealed class MemoryConversationLoggedUtterance
    {
        public string UtteranceId { get; set; } = string.Empty;
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public List<string> RecipientIds { get; set; } = new();
        public string Text { get; set; } = string.Empty;
        public string SpeechAct { get; set; } = string.Empty;
        public string ClaimStatus { get; set; } = "ATTRIBUTED_ONLY";
        public List<string> SourceEventIds { get; set; } = new();

        public void Normalize()
        {
            UtteranceId = CleanText(UtteranceId, 240);
            SpeakerId = CleanId(SpeakerId);
            SpeakerName = CleanText(SpeakerName, 160);
            RecipientIds = NormalizeLowerIds(RecipientIds);
            Text = CleanText(Text, 600);
            SpeechAct = CleanText(SpeechAct, 60).ToUpperInvariant();
            ClaimStatus = "ATTRIBUTED_ONLY";
            SourceEventIds = NormalizeExactIds(SourceEventIds);
        }

        public MemoryConversationLoggedUtterance Clone()
        {
            Normalize();
            return new MemoryConversationLoggedUtterance
            {
                UtteranceId = UtteranceId,
                SpeakerId = SpeakerId,
                SpeakerName = SpeakerName,
                RecipientIds = RecipientIds.ToList(),
                Text = Text,
                SpeechAct = SpeechAct,
                ClaimStatus = ClaimStatus,
                SourceEventIds = SourceEventIds.ToList()
            };
        }
    }

    private sealed class MemoryConversationSpeakerPolicy
    {
        public string SpeakerId { get; set; } = string.Empty;
        public string Policy { get; set; } = string.Empty;
        public List<string> AllowedPropositionIds { get; set; } = new();
        public List<string> AllowedUtteranceIds { get; set; } = new();

        public void Normalize()
        {
            SpeakerId = CleanId(SpeakerId);
            Policy = CleanText(Policy, 80).ToUpperInvariant();
            AllowedPropositionIds = NormalizePropositionIds(AllowedPropositionIds);
            AllowedUtteranceIds = NormalizeExactIds(AllowedUtteranceIds);
        }

        public MemoryConversationSpeakerPolicy Clone() => new()
        {
            SpeakerId = SpeakerId,
            Policy = Policy,
            AllowedPropositionIds = AllowedPropositionIds.ToList(),
            AllowedUtteranceIds = AllowedUtteranceIds.ToList()
        };
    }

    private sealed class MemoryConversationJoinerAffordance
    {
        public string ParticipantId { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public List<string> PropositionIds { get; set; } = new();

        public void Normalize()
        {
            ParticipantId = CleanId(ParticipantId);
            Kind = CleanText(Kind, 80).ToUpperInvariant();
            PropositionIds = NormalizePropositionIds(PropositionIds);
        }

        public MemoryConversationJoinerAffordance Clone() => new()
        {
            ParticipantId = ParticipantId,
            Kind = Kind,
            PropositionIds = PropositionIds.ToList()
        };
    }

    private sealed class MemoryConversationRank
    {
        public string Pass { get; set; } = string.Empty;
        public double ConversationValue { get; set; }
        public double NoveltyPenalty { get; set; }

        public MemoryConversationRank Clone() => new()
        {
            Pass = Pass,
            ConversationValue = ConversationValue,
            NoveltyPenalty = NoveltyPenalty
        };
    }

    private static List<string> NormalizeLowerIds(IEnumerable<string>? values) =>
        (values ?? Array.Empty<string>())
            .Select(value => CleanId(value))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static List<string> NormalizeExactIds(IEnumerable<string>? values) =>
        (values ?? Array.Empty<string>())
            .Select(value => CleanText(value, 240))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static List<string> NormalizePropositionIds(IEnumerable<string>? values) =>
        (values ?? Array.Empty<string>())
            .Select(value => CleanText(value, 40).ToUpperInvariant())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static List<MemoryConversationProposition> NormalizePropositions(
        IEnumerable<MemoryConversationProposition>? propositions)
    {
        var result = (propositions ?? Array.Empty<MemoryConversationProposition>())
            .Where(proposition => proposition != null)
            .ToList();
        foreach (MemoryConversationProposition proposition in result) { proposition.Normalize(); }
        return result.Where(proposition =>
                !string.IsNullOrWhiteSpace(proposition.Id) &&
                !string.IsNullOrWhiteSpace(proposition.Text))
            .GroupBy(proposition => proposition.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
    }
}
