using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AI_NPCs.Shared.Memory;

public static partial class AIMemoryService
{
    private const int ConversationSessionSchemaVersion = SchemaVersion;
    private const int MaxClosedConversationSessionsPerOwner = 24;
    private const int MaxConversationSessionUtterances = 64;
    private const int MaxConversationPromptUtterances = 24;
    private const int MaxConversationPromptCharacters = 4200;
    private const int MinConversationPromptCharacters = 512;
    private const int MaxRecentDialogueExchanges = 16;
    private static readonly TimeSpan DirectConversationInactivity = TimeSpan.FromSeconds(180);

    private static readonly List<ConversationSession> ConversationSessions = new();
    private static string conversationSessionsFile = string.Empty;
    private static long nextConversationSessionSequence = 1;

    public static string BeginDirectConversationExchangeJson(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        string playerText,
        int campaignStep,
        string roundId,
        string kind)
        => BeginDirectConversationExchangeJson(
            ownerId, ownerName, speakerId, speakerName, playerText,
            campaignStep, roundId, kind, MaxConversationPromptCharacters);

    public static string BeginDirectConversationExchangeJson(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        string playerText,
        int campaignStep,
        string roundId,
        string kind,
        int promptCharacterBudget)
    {
        ownerId = CleanId(ownerId);
        speakerId = CleanId(speakerId);
        ownerName = CleanText(ownerName, 160);
        speakerName = CleanText(speakerName, 160);
        playerText = CleanText(playerText, 600);
        kind = CleanId(kind, "direct");
        promptCharacterBudget = Math.Clamp(
            promptCharacterBudget,
            MinConversationPromptCharacters,
            MaxConversationPromptCharacters);
        if (kind != "npc_exchange") { kind = "direct"; }

        if (!configured || string.IsNullOrWhiteSpace(ownerId) ||
            string.IsNullOrWhiteSpace(speakerId) || string.IsNullOrWhiteSpace(playerText))
        {
            return JsonSerializer.Serialize(new
            {
                available = false,
                reason = "conversation session input is incomplete"
            }, LuaTransportJsonOptions);
        }

        lock (Sync)
        {
            CloseStaleDirectConversationSessionsLocked();
            foreach (ConversationSession other in ConversationSessions.Where(session =>
                         session.Status == "active" &&
                         session.OwnerId == ownerId &&
                         session.Kind is "direct" or "npc_exchange" &&
                         (session.Kind != kind ||
                          !session.Participants.Any(participant => participant.Id == speakerId))).ToList())
            {
                CloseConversationSessionLocked(other, "interrupted", "participant_changed");
            }

            ConversationSession? session = ConversationSessions
                .Where(candidate =>
                    candidate.Status == "active" &&
                    candidate.OwnerId == ownerId &&
                    candidate.Kind == kind &&
                    candidate.Participants.Any(participant => participant.Id == speakerId))
                .OrderByDescending(candidate => candidate.UpdatedUtc, StringComparer.Ordinal)
                .FirstOrDefault();
            if (session == null)
            {
                string now = DateTime.UtcNow.ToString("O");
                session = new ConversationSession
                {
                    Id = "conv_" + Guid.NewGuid().ToString("N"),
                    Kind = kind,
                    Status = "active",
                    OwnerId = ownerId,
                    OwnerName = ownerName,
                    Participants = new List<ConversationSessionParticipant>
                    {
                        new() { Id = ownerId, Name = ownerName, ActorKind = "bot" },
                        new() { Id = speakerId, Name = speakerName, ActorKind = kind == "npc_exchange" ? "bot" : "player" }
                    },
                    CampaignStep = Math.Max(0, campaignStep),
                    RoundId = CleanText(roundId, 200),
                    Sequence = nextConversationSessionSequence++,
                    Revision = 1,
                    CreatedUtc = now,
                    UpdatedUtc = now
                };
                ConversationSessions.Add(session);
            }
            else
            {
                session.OwnerName = ownerName;
                UpdateConversationParticipantLocked(session, ownerId, ownerName, "bot");
                UpdateConversationParticipantLocked(session, speakerId, speakerName,
                    kind == "npc_exchange" ? "bot" : "player");
                session.CampaignStep = Math.Max(0, campaignStep);
                session.RoundId = CleanText(roundId, 200);

                // A newer message is the authoritative next turn. Keep the older
                // spoken input in context, but prevent its delayed HTTP response
                // from being attached after the conversation has moved on.
                foreach (ConversationSessionUtterance pending in session.Utterances.Where(utterance =>
                             utterance.AwaitingReply && !utterance.Abandoned))
                {
                    pending.AwaitingReply = false;
                    pending.Abandoned = true;
                    pending.FailureReason = "superseded_by_new_turn";
                }
            }

            // Only complete exchanges from this active session are replayed.
            // The same selected exchange objects also drive Memory V2's recent
            // history suppression, so trimming cannot hide a different set.
            ConversationPromptSelection promptSelection = BuildDirectConversationTurnsLocked(
                session, ownerId, ownerName, speakerId, speakerName, promptCharacterBudget);
            List<ConversationSessionRecentExchange> recentExchanges =
                BuildRecentDialogueExchangesFromSelection(
                    promptSelection, speakerId, speakerName, MaxRecentDialogueExchanges);

            string exchangeToken = "exchange_" + Guid.NewGuid().ToString("N");
            session.Utterances.Add(new ConversationSessionUtterance
            {
                Id = "utterance_" + Guid.NewGuid().ToString("N"),
                Sequence = nextConversationSessionSequence++,
                Ordinal = session.Utterances.Count + 1,
                SpeakerId = speakerId,
                SpeakerName = speakerName,
                RecipientIds = new List<string> { ownerId },
                Text = playerText,
                Role = "speaker",
                Emitted = true,
                AwaitingReply = true,
                ExchangeToken = exchangeToken,
                CreatedUtc = DateTime.UtcNow.ToString("O")
            });
            session.Revision++;
            session.UpdatedUtc = DateTime.UtcNow.ToString("O");
            TrimConversationSessionLocked(session);
            PruneConversationSessionsLocked();
            QueueConversationSessionsSnapshotLocked();

            return JsonSerializer.Serialize(new
            {
                available = true,
                sessionId = session.Id,
                exchangeToken,
                revision = session.Revision,
                promptBudgetCharacters = promptCharacterBudget,
                renderedPromptCharacters = promptSelection.Characters,
                renderedExchangeCount = promptSelection.Exchanges.Count,
                turns = promptSelection.Turns.Select(turn => new
                {
                    speakerId = turn.SpeakerId,
                    speakerName = turn.SpeakerName,
                    text = turn.Text,
                    role = turn.Role,
                    sessionId = turn.SessionId,
                    exchangeToken = turn.ExchangeToken,
                    ordinal = turn.Ordinal
                }).ToList(),
                recentDialogueExchanges = recentExchanges.Select(exchange => new
                {
                    SpeakerId = exchange.SpeakerId,
                    SpeakerName = exchange.SpeakerName,
                    PlayerClaim = exchange.PlayerClaim,
                    CharacterReply = exchange.CharacterReply,
                    OccurrenceToken = exchange.OccurrenceToken,
                    SessionId = exchange.SessionId
                }).ToList()
            }, LuaTransportJsonOptions);
        }
    }

    public static bool CompleteDirectConversationExchangeJson(
        string sessionId,
        string exchangeToken,
        string replyText,
        string sourceEventIdsJson)
    {
        sessionId = CleanText(sessionId, 120);
        exchangeToken = CleanText(exchangeToken, 120);
        replyText = CleanText(replyText, 600);
        if (!configured || sessionId == "" || exchangeToken == "" || replyText == "") { return false; }

        lock (Sync)
        {
            ConversationSession? session = ConversationSessions.FirstOrDefault(candidate =>
                candidate.Id == sessionId && candidate.Status == "active");
            ConversationSessionUtterance? pending = session?.Utterances.FirstOrDefault(utterance =>
                utterance.ExchangeToken == exchangeToken && utterance.AwaitingReply && !utterance.Abandoned);
            if (session == null || pending == null) { return false; }

            List<string> sourceEventIds = ParseConversationStringList(sourceEventIdsJson);
            session.Utterances.Add(new ConversationSessionUtterance
            {
                Id = "utterance_" + Guid.NewGuid().ToString("N"),
                Sequence = nextConversationSessionSequence++,
                Ordinal = session.Utterances.Count + 1,
                SpeakerId = session.OwnerId,
                SpeakerName = session.OwnerName,
                RecipientIds = new List<string> { pending.SpeakerId },
                Text = replyText,
                Role = "owner",
                Emitted = true,
                ExchangeToken = exchangeToken,
                SourceEventIds = sourceEventIds,
                CreatedUtc = DateTime.UtcNow.ToString("O")
            });
            pending.AwaitingReply = false;
            pending.Answered = true;
            session.Revision++;
            session.UpdatedUtc = DateTime.UtcNow.ToString("O");
            TrimConversationSessionLocked(session);
            PruneConversationSessionsLocked();
            QueueConversationSessionsSnapshotLocked();
            return true;
        }
    }

    public static bool AbandonDirectConversationExchange(
        string sessionId,
        string exchangeToken,
        string reason)
    {
        sessionId = CleanText(sessionId, 120);
        exchangeToken = CleanText(exchangeToken, 120);
        lock (Sync)
        {
            if (!configured) { return false; }
            ConversationSession? session = ConversationSessions.FirstOrDefault(candidate =>
                candidate.Id == sessionId && candidate.Status == "active");
            ConversationSessionUtterance? pending = session?.Utterances.FirstOrDefault(utterance =>
                utterance.ExchangeToken == exchangeToken && utterance.AwaitingReply);
            if (session == null || pending == null) { return false; }
            pending.AwaitingReply = false;
            pending.Abandoned = true;
            pending.FailureReason = CleanText(reason, 200);
            session.Revision++;
            session.UpdatedUtc = DateTime.UtcNow.ToString("O");
            QueueConversationSessionsSnapshotLocked();
            return true;
        }
    }

    public static bool IsDirectConversationExchangeCurrent(string sessionId, string exchangeToken)
    {
        sessionId = CleanText(sessionId, 120);
        exchangeToken = CleanText(exchangeToken, 120);
        lock (Sync)
        {
            return configured && ConversationSessions.Any(session =>
                session.Id == sessionId &&
                session.Status == "active" &&
                session.Utterances.Any(utterance =>
                    utterance.ExchangeToken == exchangeToken &&
                    utterance.AwaitingReply &&
                    !utterance.Abandoned));
        }
    }

    public static int CloseDirectConversationSessions(string ownerId, string speakerId, string reason)
    {
        ownerId = CleanId(ownerId);
        speakerId = CleanId(speakerId);
        lock (Sync)
        {
            if (!configured) { return 0; }
            int closed = 0;
            foreach (ConversationSession session in ConversationSessions.Where(candidate =>
                         candidate.Status == "active" &&
                         candidate.OwnerId == ownerId &&
                         candidate.Kind is "direct" or "npc_exchange" &&
                         (speakerId == "" || candidate.Participants.Any(participant => participant.Id == speakerId))).ToList())
            {
                CloseConversationSessionLocked(session, "interrupted", reason);
                closed++;
            }
            if (closed > 0)
            {
                PruneConversationSessionsLocked();
                QueueConversationSessionsSnapshotLocked();
            }
            return closed;
        }
    }

    public static int CloseAllConversationSessions(string reason)
    {
        lock (Sync)
        {
            if (!configured) { return 0; }
            int closed = CloseAllActiveConversationSessionsLocked("interrupted", reason);
            if (closed > 0)
            {
                PruneConversationSessionsLocked();
                QueueConversationSessionsSnapshotLocked();
            }
            return closed;
        }
    }

    public static string BeginAutonomousConversationSessionJson(
        string externalSessionId,
        string participantsJson,
        int campaignStep,
        string roundId,
        string metadataJson)
    {
        if (!configured)
        {
            return JsonSerializer.Serialize(new { available = false, reason = "service is not configured" },
                LuaTransportJsonOptions);
        }
        List<ConversationSessionParticipant> participants;
        try
        {
            participants = JsonSerializer.Deserialize<List<ConversationSessionParticipant>>(
                participantsJson ?? "[]", JsonOptions) ?? new List<ConversationSessionParticipant>();
        }
        catch
        {
            participants = new List<ConversationSessionParticipant>();
        }
        participants = participants
            .Where(participant => participant != null)
            .Select(participant => participant.CloneNormalized())
            .Where(participant => participant.Id != "")
            .GroupBy(participant => participant.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(3)
            .ToList();
        if (participants.Count < 2)
        {
            return JsonSerializer.Serialize(new { available = false, reason = "at least two participants are required" },
                LuaTransportJsonOptions);
        }

        ConversationSessionMetadata metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<ConversationSessionMetadata>(metadataJson ?? "{}", JsonOptions) ?? new();
        }
        catch
        {
            metadata = new ConversationSessionMetadata();
        }
        metadata.Normalize();
        externalSessionId = CleanText(externalSessionId, 200);
        lock (Sync)
        {
            foreach (ConversationSession existing in ConversationSessions.Where(session =>
                         session.Status == "active" && session.ExternalId == externalSessionId).ToList())
            {
                CloseConversationSessionLocked(existing, "interrupted", "replaced");
            }
            string now = DateTime.UtcNow.ToString("O");
            var session = new ConversationSession
            {
                Id = "conv_" + Guid.NewGuid().ToString("N"),
                ExternalId = externalSessionId,
                Kind = "autonomous",
                Status = "active",
                OwnerId = participants[0].Id,
                OwnerName = participants[0].Name,
                Participants = participants,
                CampaignStep = Math.Max(0, campaignStep),
                RoundId = CleanText(roundId, 200),
                Metadata = metadata,
                Sequence = nextConversationSessionSequence++,
                Revision = 1,
                CreatedUtc = now,
                UpdatedUtc = now
            };
            ConversationSessions.Add(session);
            PruneConversationSessionsLocked();
            QueueConversationSessionsSnapshotLocked();
            return JsonSerializer.Serialize(new { available = true, sessionId = session.Id }, LuaTransportJsonOptions);
        }
    }

    public static bool RecordConversationSessionUtteranceJson(string sessionId, string payloadJson)
    {
        ConversationSessionUtterancePayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<ConversationSessionUtterancePayload>(
                payloadJson ?? "{}", JsonOptions) ?? new ConversationSessionUtterancePayload();
        }
        catch
        {
            return false;
        }
        sessionId = CleanText(sessionId, 120);
        lock (Sync)
        {
            if (!configured) { return false; }
            ConversationSession? session = ConversationSessions.FirstOrDefault(candidate =>
                candidate.Id == sessionId && candidate.Status == "active");
            if (session == null) { return false; }
            string speakerId = CleanId(payload.SpeakerId);
            if (speakerId == "" || !session.Participants.Any(participant => participant.Id == speakerId))
            {
                return false;
            }
            string utteranceId = CleanText(payload.UtteranceId, 160);
            if (utteranceId != "" && session.Utterances.Any(utterance => utterance.Id == utteranceId))
            {
                return true;
            }
            string text = CleanText(payload.Text, 600);
            if (text == "") { return false; }
            List<string> recipients = (payload.RecipientIds ?? new List<string>())
                .Select(id => CleanId(id))
                .Where(id => id != "" && id != speakerId &&
                    session.Participants.Any(participant => participant.Id == id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            session.Utterances.Add(new ConversationSessionUtterance
            {
                Id = utteranceId == "" ? "utterance_" + Guid.NewGuid().ToString("N") : utteranceId,
                Sequence = nextConversationSessionSequence++,
                Ordinal = session.Utterances.Count + 1,
                SpeakerId = speakerId,
                SpeakerName = CleanText(payload.SpeakerName, 160),
                RecipientIds = recipients,
                Text = text,
                Role = "participant",
                Emitted = payload.Emitted,
                SourceEventIds = (payload.SourceEventIds ?? new List<string>())
                    .Select(id => CleanText(id, 160)).Where(id => id != "")
                    .Distinct(StringComparer.Ordinal).ToList(),
                CreatedUtc = DateTime.UtcNow.ToString("O")
            });
            session.Revision++;
            session.UpdatedUtc = DateTime.UtcNow.ToString("O");
            TrimConversationSessionLocked(session);
            PruneConversationSessionsLocked();
            QueueConversationSessionsSnapshotLocked();
            return true;
        }
    }

    public static bool CloseConversationSession(string sessionId, string status, string reason)
    {
        sessionId = CleanText(sessionId, 120);
        lock (Sync)
        {
            if (!configured) { return false; }
            ConversationSession? session = ConversationSessions.FirstOrDefault(candidate =>
                candidate.Id == sessionId && candidate.Status == "active");
            if (session == null) { return false; }
            CloseConversationSessionLocked(session, status, reason);
            PruneConversationSessionsLocked();
            QueueConversationSessionsSnapshotLocked();
            return true;
        }
    }

    public static string BuildSharedConversationSessionHistoryJson(
        string participantIdsJson,
        int maxLines,
        int maxCharacters)
    {
        List<string> participantIds = ParseConversationStringList(participantIdsJson)
            .Select(id => CleanId(id))
            .Where(id => id != "")
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();
        maxLines = Math.Clamp(maxLines, 1, 32);
        maxCharacters = Math.Clamp(maxCharacters, 256, 8000);
        if (!configured || participantIds.Count < 2)
        {
            return JsonSerializer.Serialize(new
            {
                available = false,
                reason = "at least two exact participants are required",
                lines = Array.Empty<object>()
            }, LuaTransportJsonOptions);
        }

        lock (Sync)
        {
            SharedConversationHistorySelection? selected =
                SelectSharedConversationHistoryLocked(
                    ConversationSessions, participantIds, maxLines, maxCharacters);
            if (selected == null)
            {
                return JsonSerializer.Serialize(new
                {
                    available = false,
                    reason = "no closed session has exact participant and audience proof",
                    lines = Array.Empty<object>()
                }, LuaTransportJsonOptions);
            }

            ConversationSession session = selected.Session;
            return JsonSerializer.Serialize(new
            {
                available = selected.Lines.Count > 0,
                sessionId = session.Id,
                session = new
                {
                    id = session.Id,
                    externalId = session.ExternalId,
                    kind = session.Kind,
                    status = session.Status,
                    closeReason = session.CloseReason,
                    campaignStep = session.CampaignStep,
                    roundId = session.RoundId,
                    topicKey = session.Metadata.TopicKey,
                    formKey = session.Metadata.FormKey,
                    toneKey = session.Metadata.ToneKey,
                    pacingProfile = session.Metadata.PacingProfile,
                    callbackSourceSessionId = session.Metadata.CallbackSourceSessionId,
                    firstOrdinal = selected.Lines.Min(line => line.Ordinal),
                    lastOrdinal = selected.Lines.Max(line => line.Ordinal),
                    truncatedAtStart = selected.TruncatedAtStart,
                    truncatedAtEnd = false,
                    completeExchangeCount = selected.CompleteExchangeCount
                },
                lines = selected.Lines.Select(utterance => new
                {
                    sessionId = session.Id,
                    utteranceId = utterance.Id,
                    ordinal = utterance.Ordinal,
                    speakerId = utterance.SpeakerId,
                    speakerName = utterance.SpeakerName,
                    recipientIds = utterance.RecipientIds,
                    text = utterance.Text,
                    role = utterance.Role,
                    exchangeToken = utterance.ExchangeToken
                }).ToList()
            }, LuaTransportJsonOptions);
        }
    }

    public static string GetRecentConversationDialogueExchangesJson(
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        int maxExchanges)
    {
        ownerId = CleanId(ownerId);
        speakerId = CleanId(speakerId);
        lock (Sync)
        {
            ownerName = CleanText(ownerName, 160);
            speakerName = CleanText(speakerName, 160);
            ConversationSession? session = ConversationSessions
                .Where(candidate =>
                    candidate.Status == "active" &&
                    candidate.OwnerId == ownerId &&
                    candidate.Kind is "direct" or "npc_exchange" &&
                    candidate.Participants.Any(participant => participant.Id == speakerId))
                .OrderByDescending(candidate => candidate.Sequence)
                .FirstOrDefault();
            ConversationPromptSelection selection = session == null
                ? new ConversationPromptSelection()
                : BuildDirectConversationTurnsLocked(
                    session, ownerId, ownerName, speakerId, speakerName,
                    MaxConversationPromptCharacters);
            List<ConversationSessionRecentExchange> exchanges =
                BuildRecentDialogueExchangesFromSelection(
                    selection, speakerId, speakerName,
                    Math.Clamp(maxExchanges, 1, MaxRecentDialogueExchanges));
            return JsonSerializer.Serialize(exchanges.Select(exchange => new
            {
                SpeakerId = exchange.SpeakerId,
                SpeakerName = exchange.SpeakerName,
                PlayerClaim = exchange.PlayerClaim,
                CharacterReply = exchange.CharacterReply,
                OccurrenceToken = exchange.OccurrenceToken,
                SessionId = exchange.SessionId
            }).ToList(), LuaTransportJsonOptions);
        }
    }

    public static int ClearConversationSessions(string ownerId = "")
    {
        ownerId = CleanId(ownerId);
        if (ownerId == "") { return 0; }
        lock (Sync)
        {
            int removed = ConversationSessions.RemoveAll(session =>
                session.OwnerId == ownerId ||
                session.Participants.Any(participant => participant.Id == ownerId));
            if (removed > 0) { QueueConversationSessionsSnapshotLocked(); }
            return removed;
        }
    }

    public static int ClearAllConversationSessions()
    {
        lock (Sync)
        {
            int removed = ConversationSessions.Count;
            if (removed == 0) { return 0; }
            ClearConversationSessionsLocked();
            QueueConversationSessionsSnapshotLocked();
            return removed;
        }
    }

    private static void CloseStaleDirectConversationSessionsLocked()
    {
        DateTime now = DateTime.UtcNow;
        foreach (ConversationSession session in ConversationSessions.Where(candidate =>
                     candidate.Status == "active" && candidate.Kind is "direct" or "npc_exchange").ToList())
        {
            if (!DateTime.TryParse(session.UpdatedUtc, out DateTime updated) ||
                now - updated.ToUniversalTime() >= DirectConversationInactivity)
            {
                CloseConversationSessionLocked(session, "completed", "inactive");
            }
        }
    }

    private static void UpdateConversationParticipantLocked(
        ConversationSession session,
        string id,
        string name,
        string actorKind)
    {
        ConversationSessionParticipant? participant = session.Participants.FirstOrDefault(candidate => candidate.Id == id);
        if (participant == null)
        {
            session.Participants.Add(new ConversationSessionParticipant { Id = id, Name = name, ActorKind = actorKind });
            return;
        }
        participant.Name = CleanText(name, 160);
        participant.ActorKind = CleanId(actorKind, participant.ActorKind);
    }

    private static ConversationPromptSelection BuildDirectConversationTurnsLocked(
        ConversationSession session,
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName,
        int promptCharacterBudget)
    {
        var result = new ConversationPromptSelection();
        if (session.Status != "active" ||
            session.OwnerId != ownerId ||
            session.Kind is not "direct" and not "npc_exchange" ||
            session.Participants.Count != 2 ||
            !session.Participants.Select(participant => participant.Id)
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(new[] { ownerId, speakerId }))
        {
            return result;
        }

        promptCharacterBudget = Math.Clamp(
            promptCharacterBudget,
            MinConversationPromptCharacters,
            MaxConversationPromptCharacters);
        List<ConversationPromptExchange> complete =
            BuildCompleteDirectConversationExchanges(
                session,
                ownerId,
                speakerId,
                new HashSet<string>(new[] { ownerId, speakerId }, StringComparer.Ordinal));
        var selectedNewestFirst = new List<ConversationPromptExchange>();
        int characters = 0;
        foreach (ConversationPromptExchange exchange in complete.OrderByDescending(item => item.Sequence))
        {
            int added = CountConversationLineCharacters(
                            exchange.Claim.SpeakerId == speakerId ? speakerName : exchange.Claim.SpeakerName,
                            exchange.Claim.Text) +
                        CountConversationLineCharacters(
                            exchange.Reply.SpeakerId == ownerId ? ownerName : exchange.Reply.SpeakerName,
                            exchange.Reply.Text);
            if ((selectedNewestFirst.Count + 1) * 2 > MaxConversationPromptUtterances ||
                characters + added > promptCharacterBudget)
            {
                break;
            }
            selectedNewestFirst.Add(exchange);
            characters += added;
        }

        result.Exchanges = selectedNewestFirst
            .OrderBy(exchange => exchange.Sequence)
            .ToList();
        result.Characters = characters;
        foreach (ConversationPromptExchange exchange in result.Exchanges)
        {
            result.Turns.Add(BuildConversationPromptTurn(
                session, exchange.Claim, ownerId, ownerName, speakerId, speakerName));
            result.Turns.Add(BuildConversationPromptTurn(
                session, exchange.Reply, ownerId, ownerName, speakerId, speakerName));
        }
        return result;
    }

    private static ConversationPromptTurn BuildConversationPromptTurn(
        ConversationSession session,
        ConversationSessionUtterance utterance,
        string ownerId,
        string ownerName,
        string speakerId,
        string speakerName)
    {
        string displayName = utterance.SpeakerId == ownerId
            ? ownerName
            : utterance.SpeakerId == speakerId ? speakerName : utterance.SpeakerName;
        return new ConversationPromptTurn
        {
            SessionId = session.Id,
            ExchangeToken = utterance.ExchangeToken,
            Ordinal = utterance.Ordinal,
            SpeakerId = utterance.SpeakerId,
            SpeakerName = displayName,
            Text = utterance.Text,
            Role = utterance.Role,
            Sequence = utterance.Sequence
        };
    }

    private static List<ConversationPromptExchange> BuildCompleteDirectConversationExchanges(
        ConversationSession session,
        string ownerId,
        string speakerId,
        HashSet<string>? exactAudience)
    {
        var complete = new List<ConversationPromptExchange>();
        foreach (IGrouping<string, ConversationSessionUtterance> group in session.Utterances
                     .Where(utterance => !string.IsNullOrWhiteSpace(utterance.ExchangeToken))
                     .GroupBy(utterance => utterance.ExchangeToken, StringComparer.Ordinal))
        {
            List<ConversationSessionUtterance> claims = group
                .Where(utterance =>
                    utterance.Emitted &&
                    utterance.Role == "speaker" &&
                    utterance.SpeakerId == speakerId &&
                    utterance.Answered &&
                    !utterance.Abandoned &&
                    (exactAudience == null || HasExactConversationAudience(utterance, exactAudience)))
                .OrderBy(utterance => utterance.Sequence)
                .ToList();
            if (claims.Count != 1) { continue; }
            ConversationSessionUtterance claim = claims[0];
            List<ConversationSessionUtterance> replies = group
                .Where(utterance =>
                    utterance.Emitted &&
                    utterance.Role == "owner" &&
                    utterance.SpeakerId == ownerId &&
                    utterance.Sequence > claim.Sequence &&
                    (exactAudience == null || HasExactConversationAudience(utterance, exactAudience)))
                .OrderBy(utterance => utterance.Sequence)
                .ToList();
            if (replies.Count != 1) { continue; }
            ConversationSessionUtterance reply = replies[0];
            complete.Add(new ConversationPromptExchange
            {
                SessionId = session.Id,
                ExchangeToken = group.Key,
                Claim = claim,
                Reply = reply,
                Sequence = reply.Sequence
            });
        }
        return complete.OrderBy(exchange => exchange.Sequence).ToList();
    }

    private static List<ConversationSessionRecentExchange> BuildRecentDialogueExchangesFromSelection(
        ConversationPromptSelection selection,
        string speakerId,
        string speakerName,
        int maxExchanges)
    {
        return selection.Exchanges
            .OrderByDescending(exchange => exchange.Sequence)
            .Take(Math.Clamp(maxExchanges, 1, MaxRecentDialogueExchanges))
            .OrderBy(exchange => exchange.Sequence)
            .Select(exchange => new ConversationSessionRecentExchange
            {
                SpeakerId = speakerId,
                SpeakerName = speakerName,
                PlayerClaim = exchange.Claim.Text,
                CharacterReply = exchange.Reply.Text,
                OccurrenceToken = exchange.ExchangeToken,
                SessionId = exchange.SessionId
            })
            .ToList();
    }

    private static SharedConversationHistorySelection? SelectSharedConversationHistoryLocked(
        IEnumerable<ConversationSession> sessions,
        IReadOnlyCollection<string> participantIds,
        int maxLines,
        int maxCharacters)
    {
        var requestedAudience = participantIds.ToHashSet(StringComparer.Ordinal);
        maxLines = Math.Clamp(maxLines, 1, 32);
        maxCharacters = Math.Clamp(maxCharacters, 256, 8000);

        var candidates = new List<SharedConversationHistoryCandidate>();
        foreach (ConversationSession session in sessions.Where(candidate =>
                     candidate.Status != "active" &&
                     (candidate.Status is "completed" or "interrupted" or "abandoned") &&
                     candidate.Participants.Count == requestedAudience.Count &&
                     candidate.Participants.Select(participant => participant.Id)
                         .ToHashSet(StringComparer.Ordinal)
                         .SetEquals(requestedAudience)))
        {
            List<List<ConversationSessionUtterance>> completeGroups;
            if (session.Kind is "direct" or "npc_exchange")
            {
                string? speakerId = session.Participants
                    .Select(participant => participant.Id)
                    .FirstOrDefault(id => id != session.OwnerId);
                if (speakerId == null) { continue; }
                completeGroups = BuildCompleteDirectConversationExchanges(
                        session, session.OwnerId, speakerId, requestedAudience)
                    .Select(exchange => new List<ConversationSessionUtterance>
                    {
                        exchange.Claim,
                        exchange.Reply
                    })
                    .ToList();
            }
            else
            {
                completeGroups = session.Utterances
                    .Where(utterance =>
                        utterance.Emitted &&
                        HasExactConversationAudience(utterance, requestedAudience))
                    .OrderBy(utterance => utterance.Sequence)
                    .Select(utterance => new List<ConversationSessionUtterance> { utterance })
                    .ToList();
            }
            if (completeGroups.Count == 0) { continue; }
            candidates.Add(new SharedConversationHistoryCandidate
            {
                Session = session,
                CompleteGroups = completeGroups,
                LatestEligibleSequence = completeGroups
                    .SelectMany(group => group)
                    .Max(utterance => utterance.Sequence)
            });
        }

        SharedConversationHistoryCandidate? candidate = candidates
            .OrderByDescending(item => item.LatestEligibleSequence)
            .ThenBy(item => item.Session.Status == "completed" ? 0 : 1)
            .ThenByDescending(item => item.Session.Sequence)
            .FirstOrDefault();
        if (candidate == null) { return null; }

        // The callback always refers to the newest eligible source session.
        // If its newest complete unit cannot fit, returning no history is safer
        // than silently substituting an older and semantically unrelated chat.
        ConversationSession selectedSession = candidate.Session;
        List<List<ConversationSessionUtterance>> selectedSessionGroups = candidate.CompleteGroups;
        var selectedNewestFirst = new List<List<ConversationSessionUtterance>>();
        int selectedLineCount = 0;
        int characters = 0;
        foreach (List<ConversationSessionUtterance> group in selectedSessionGroups.AsEnumerable().Reverse())
        {
            int added = group.Sum(utterance =>
                CountConversationLineCharacters(utterance.SpeakerName, utterance.Text));
            if (selectedLineCount + group.Count > maxLines ||
                characters + added > maxCharacters)
            {
                break;
            }
            selectedNewestFirst.Add(group);
            selectedLineCount += group.Count;
            characters += added;
        }
        if (selectedNewestFirst.Count == 0) { return null; }

        List<List<ConversationSessionUtterance>> selectedGroups = selectedNewestFirst
            .AsEnumerable()
            .Reverse()
            .ToList();
        return new SharedConversationHistorySelection
        {
            Session = selectedSession,
            Lines = selectedGroups.SelectMany(group => group).ToList(),
            CompleteExchangeCount = selectedGroups.Count,
            TruncatedAtStart = selectedGroups.Count < selectedSessionGroups.Count
        };
    }

    private static bool HasExactConversationAudience(
        ConversationSessionUtterance utterance,
        HashSet<string> expectedAudience)
    {
        if (string.IsNullOrWhiteSpace(utterance.SpeakerId) ||
            utterance.RecipientIds.Contains(utterance.SpeakerId, StringComparer.Ordinal) ||
            utterance.RecipientIds.Count != utterance.RecipientIds
                .Distinct(StringComparer.Ordinal).Count())
        {
            return false;
        }
        var actualAudience = utterance.RecipientIds
            .Append(utterance.SpeakerId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        return actualAudience.SetEquals(expectedAudience);
    }

    private static int CountConversationLineCharacters(string speakerName, string text) =>
        (speakerName?.Length ?? 0) + (text?.Length ?? 0) + 5;

    private static int CloseAllActiveConversationSessionsLocked(string status, string reason)
    {
        int closed = 0;
        foreach (ConversationSession session in ConversationSessions.Where(candidate => candidate.Status == "active").ToList())
        {
            CloseConversationSessionLocked(session, status, reason);
            closed++;
        }
        return closed;
    }

    private static void CloseConversationSessionLocked(ConversationSession session, string status, string reason)
    {
        if (session.Utterances.Count == 0)
        {
            ConversationSessions.Remove(session);
            return;
        }
        status = CleanId(status, "interrupted");
        if (status is not "completed" and not "interrupted" and not "abandoned")
        {
            status = "interrupted";
        }
        foreach (ConversationSessionUtterance utterance in session.Utterances.Where(utterance => utterance.AwaitingReply))
        {
            utterance.AwaitingReply = false;
            utterance.Abandoned = true;
            utterance.FailureReason = CleanText(reason, 200);
        }
        session.Status = status;
        session.CloseReason = CleanText(reason, 200);
        session.ClosedUtc = DateTime.UtcNow.ToString("O");
        session.UpdatedUtc = session.ClosedUtc;
        session.Revision++;
    }

    private static void TrimConversationSessionLocked(ConversationSession session)
    {
        while (session.Utterances.Count > MaxConversationSessionUtterances)
        {
            string firstToken = session.Utterances[0].ExchangeToken;
            if (firstToken == "")
            {
                session.Utterances.RemoveAt(0);
            }
            else
            {
                // Direct claim/reply pairs are one retention unit. Removing all
                // rows for the oldest token prevents an orphaned half exchange.
                session.Utterances.RemoveAll(utterance =>
                    string.Equals(utterance.ExchangeToken, firstToken, StringComparison.Ordinal));
            }
        }
        for (int index = 0; index < session.Utterances.Count; index++)
        {
            session.Utterances[index].Ordinal = index + 1;
        }
    }

    private static bool PruneConversationSessionsLocked()
    {
        bool changed = false;
        foreach (ConversationSession session in ConversationSessions)
        {
            int before = session.Utterances.Count;
            TrimConversationSessionLocked(session);
            changed |= before != session.Utterances.Count;
        }
        HashSet<string> removeIds = ConversationSessions
            .Where(session => session.Status != "active")
            .GroupBy(session => session.OwnerId, StringComparer.Ordinal)
            .SelectMany(group => group
                .OrderByDescending(session => session.Sequence)
                .Skip(MaxClosedConversationSessionsPerOwner))
            .Select(session => session.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (removeIds.Count > 0)
        {
            ConversationSessions.RemoveAll(session => removeIds.Contains(session.Id));
            changed = true;
        }
        return changed;
    }

    private static void ClearConversationSessionsLocked()
    {
        ConversationSessions.Clear();
        nextConversationSessionSequence = 1;
    }

    private static int LoadConversationSessionsLocked()
    {
        ClearConversationSessionsLocked();
        int loadedSchema = 0;
        bool snapshotNeeded = !File.Exists(conversationSessionsFile);
        conversationSessionsStoreWritable = TryReadStoreLocked(
            conversationSessionsFile,
            ConversationSessionSchemaVersion,
            "conversation session",
            out ConversationSessionStoreFile? store,
            out loadedSchema);
        if (conversationSessionsStoreWritable && store != null)
        {
            try
            {
                foreach (ConversationSession session in (store.Sessions ?? new List<ConversationSession>())
                             .Where(session => session != null))
                {
                    session.Normalize();
                    if (session.Id == "" || session.Participants.Count == 0) { snapshotNeeded = true; continue; }
                    if (session.Status == "active")
                    {
                        CloseConversationSessionLocked(session, "interrupted", "runtime_reloaded");
                        snapshotNeeded = true;
                    }
                    if (session.Utterances.Count == 0) { snapshotNeeded = true; continue; }
                    ConversationSessions.Add(session);
                }
                nextConversationSessionSequence = Math.Max(1, store.NextSequence);
                long loadedMaximum = ConversationSessions
                    .SelectMany(session => session.Utterances.Select(utterance => utterance.Sequence)
                        .Append(session.Sequence))
                    .DefaultIfEmpty(0)
                    .Max();
                nextConversationSessionSequence = Math.Max(nextConversationSessionSequence, loadedMaximum + 1);
                snapshotNeeded |= PruneConversationSessionsLocked();
            }
            catch (Exception ex)
            {
                ClearConversationSessionsLocked();
                conversationSessionsStoreWritable = false;
                Fail("conversation session store validation failed; writes disabled: " + ex.Message);
            }
        }
        if (conversationSessionsStoreWritable && snapshotNeeded) { QueueConversationSessionsSnapshotLocked(); }
        return loadedSchema;
    }

    private static void QueueConversationSessionsSnapshotLocked()
    {
        if (!conversationSessionsStoreWritable || string.IsNullOrWhiteSpace(conversationSessionsFile)) { return; }
        if (episodeActive)
        {
            episodeConversationSessionsDirty = true;
            return;
        }
        string path = conversationSessionsFile;
        var snapshot = new ConversationSessionStoreFile
        {
            SchemaVersion = ConversationSessionSchemaVersion,
            NextSequence = nextConversationSessionSequence,
            Sessions = ConversationSessions.Select(session => session.Clone()).ToList()
        };
        QueuePersistence(() => WriteAtomic(path, JsonSerializer.Serialize(snapshot, JsonOptions)));
    }

    private static List<string> ParseConversationStringList(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json ?? "[]", JsonOptions) ?? new List<string>())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private sealed class ConversationSessionStoreFile
    {
        public int SchemaVersion { get; set; } = ConversationSessionSchemaVersion;
        public long NextSequence { get; set; } = 1;
        public List<ConversationSession> Sessions { get; set; } = new();
    }

    private sealed class ConversationSession
    {
        public string Id { get; set; } = string.Empty;
        public string ExternalId { get; set; } = string.Empty;
        public string Kind { get; set; } = "direct";
        public string Status { get; set; } = "active";
        public string OwnerId { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public List<ConversationSessionParticipant> Participants { get; set; } = new();
        public List<ConversationSessionUtterance> Utterances { get; set; } = new();
        public ConversationSessionMetadata Metadata { get; set; } = new();
        public int CampaignStep { get; set; }
        public string RoundId { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public int Revision { get; set; } = 1;
        public string CreatedUtc { get; set; } = string.Empty;
        public string UpdatedUtc { get; set; } = string.Empty;
        public string ClosedUtc { get; set; } = string.Empty;
        public string CloseReason { get; set; } = string.Empty;

        public void Normalize()
        {
            Id = CleanText(Id, 120);
            ExternalId = CleanText(ExternalId, 200);
            Kind = CleanId(Kind, "direct");
            Status = CleanId(Status, "abandoned");
            OwnerId = CleanId(OwnerId);
            OwnerName = CleanText(OwnerName, 160);
            Participants = (Participants ?? new List<ConversationSessionParticipant>())
                .Where(participant => participant != null)
                .Select(participant => participant.CloneNormalized())
                .Where(participant => participant.Id != "")
                .GroupBy(participant => participant.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .Take(3)
                .ToList();
            Utterances = (Utterances ?? new List<ConversationSessionUtterance>())
                .Where(utterance => utterance != null)
                .Select(utterance => utterance.CloneNormalized())
                .Where(utterance => utterance.Id != "" && utterance.SpeakerId != "" && utterance.Text != "")
                .OrderBy(utterance => utterance.Sequence)
                .ToList();
            Metadata ??= new ConversationSessionMetadata();
            Metadata.Normalize();
            CampaignStep = Math.Max(0, CampaignStep);
            RoundId = CleanText(RoundId, 200);
            Sequence = Math.Max(0, Sequence);
            Revision = Math.Max(1, Revision);
            CreatedUtc = CleanText(CreatedUtc, 80);
            UpdatedUtc = CleanText(UpdatedUtc, 80);
            ClosedUtc = CleanText(ClosedUtc, 80);
            CloseReason = CleanText(CloseReason, 200);
        }

        public ConversationSession Clone()
        {
            Normalize();
            return new ConversationSession
            {
                Id = Id,
                ExternalId = ExternalId,
                Kind = Kind,
                Status = Status,
                OwnerId = OwnerId,
                OwnerName = OwnerName,
                Participants = Participants.Select(participant => participant.CloneNormalized()).ToList(),
                Utterances = Utterances.Select(utterance => utterance.CloneNormalized()).ToList(),
                Metadata = Metadata.Clone(),
                CampaignStep = CampaignStep,
                RoundId = RoundId,
                Sequence = Sequence,
                Revision = Revision,
                CreatedUtc = CreatedUtc,
                UpdatedUtc = UpdatedUtc,
                ClosedUtc = ClosedUtc,
                CloseReason = CloseReason
            };
        }
    }

    private sealed class ConversationSessionParticipant
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ActorKind { get; set; } = "bot";

        public ConversationSessionParticipant CloneNormalized()
        {
            return new ConversationSessionParticipant
            {
                Id = CleanId(Id),
                Name = CleanText(Name, 160),
                ActorKind = CleanId(ActorKind, "bot")
            };
        }
    }

    private sealed class ConversationSessionUtterance
    {
        public string Id { get; set; } = string.Empty;
        public long Sequence { get; set; }
        public int Ordinal { get; set; }
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public List<string> RecipientIds { get; set; } = new();
        public string Text { get; set; } = string.Empty;
        public string Role { get; set; } = "participant";
        public bool Emitted { get; set; }
        public bool AwaitingReply { get; set; }
        public bool Answered { get; set; }
        public bool Abandoned { get; set; }
        public string ExchangeToken { get; set; } = string.Empty;
        public string FailureReason { get; set; } = string.Empty;
        public List<string> SourceEventIds { get; set; } = new();
        public string CreatedUtc { get; set; } = string.Empty;

        public ConversationSessionUtterance CloneNormalized()
        {
            return new ConversationSessionUtterance
            {
                Id = CleanText(Id, 160),
                Sequence = Math.Max(0, Sequence),
                Ordinal = Math.Max(0, Ordinal),
                SpeakerId = CleanId(SpeakerId),
                SpeakerName = CleanText(SpeakerName, 160),
                RecipientIds = (RecipientIds ?? new List<string>()).Select(id => CleanId(id))
                    .Where(id => id != "").Distinct(StringComparer.Ordinal).ToList(),
                Text = CleanText(Text, 600),
                Role = CleanId(Role, "participant"),
                Emitted = Emitted,
                AwaitingReply = AwaitingReply,
                Answered = Answered,
                Abandoned = Abandoned,
                ExchangeToken = CleanText(ExchangeToken, 120),
                FailureReason = CleanText(FailureReason, 200),
                SourceEventIds = (SourceEventIds ?? new List<string>())
                    .Select(id => CleanText(id, 160)).Where(id => id != "")
                    .Distinct(StringComparer.Ordinal).ToList(),
                CreatedUtc = CleanText(CreatedUtc, 80)
            };
        }
    }

    private sealed class ConversationSessionMetadata
    {
        public string TopicKey { get; set; } = string.Empty;
        public string FormKey { get; set; } = string.Empty;
        public string ToneKey { get; set; } = string.Empty;
        public string PacingProfile { get; set; } = string.Empty;
        public string CallbackSourceSessionId { get; set; } = string.Empty;

        public void Normalize()
        {
            TopicKey = CleanId(TopicKey);
            FormKey = CleanId(FormKey);
            ToneKey = CleanId(ToneKey);
            PacingProfile = CleanId(PacingProfile);
            CallbackSourceSessionId = CleanText(CallbackSourceSessionId, 120);
        }

        public ConversationSessionMetadata Clone()
        {
            Normalize();
            return new ConversationSessionMetadata
            {
                TopicKey = TopicKey,
                FormKey = FormKey,
                ToneKey = ToneKey,
                PacingProfile = PacingProfile,
                CallbackSourceSessionId = CallbackSourceSessionId
            };
        }
    }

    private sealed class ConversationSessionUtterancePayload
    {
        public string UtteranceId { get; set; } = string.Empty;
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public List<string> RecipientIds { get; set; } = new();
        public string Text { get; set; } = string.Empty;
        public bool Emitted { get; set; } = true;
        public List<string> SourceEventIds { get; set; } = new();
    }

    private sealed class ConversationPromptTurn
    {
        public string SessionId { get; set; } = string.Empty;
        public string ExchangeToken { get; set; } = string.Empty;
        public int Ordinal { get; set; }
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public long Sequence { get; set; }
    }

    private sealed class ConversationPromptExchange
    {
        public string SessionId { get; set; } = string.Empty;
        public string ExchangeToken { get; set; } = string.Empty;
        public ConversationSessionUtterance Claim { get; set; } = new();
        public ConversationSessionUtterance Reply { get; set; } = new();
        public long Sequence { get; set; }
    }

    private sealed class ConversationPromptSelection
    {
        public List<ConversationPromptExchange> Exchanges { get; set; } = new();
        public List<ConversationPromptTurn> Turns { get; set; } = new();
        public int Characters { get; set; }
    }

    private sealed class SharedConversationHistorySelection
    {
        public ConversationSession Session { get; set; } = new();
        public List<ConversationSessionUtterance> Lines { get; set; } = new();
        public int CompleteExchangeCount { get; set; }
        public bool TruncatedAtStart { get; set; }
    }

    private sealed class SharedConversationHistoryCandidate
    {
        public ConversationSession Session { get; set; } = new();
        public List<List<ConversationSessionUtterance>> CompleteGroups { get; set; } = new();
        public long LatestEligibleSequence { get; set; }
    }

    private sealed class ConversationSessionRecentExchange
    {
        public string SpeakerId { get; set; } = string.Empty;
        public string SpeakerName { get; set; } = string.Empty;
        public string PlayerClaim { get; set; } = string.Empty;
        public string CharacterReply { get; set; } = string.Empty;
        public string OccurrenceToken { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
    }
}
