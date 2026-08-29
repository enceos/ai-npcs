--[[
	ConversationForms

	Pure, server-side planning data for autonomous crew banter. Topics answer
	"what are they discussing?"; this module answers "what kind of social moment
	is this, who speaks next, and how may it end?". Selection is local and never
	adds an LLM request before the first spoken turn.
--]]

AI_NPC.ConversationForms = AI_NPC.ConversationForms or {}
local Forms = AI_NPC.ConversationForms

local function Normalize(value)
	local text = tostring(value or ""):lower()
	text = text:match("^%s*(.-)%s*$") or ""
	return text:gsub("[%s%-]+", "_")
end

local function CopyTable(value)
	if type(value) ~= "table" then return value end
	local copy = {}
	for key, child in pairs(value) do copy[key] = CopyTable(child) end
	return copy
end

local function AsSet(values)
	local result = {}
	for _, value in ipairs(values or {}) do result[value] = true end
	return result
end

local ALL_NON_POETRY_TOPICS = AsSet({
	"memory", "recent_history", "ask_profile", "ask_trait", "work", "combat",
	"relationship", "crew_life", "surroundings", "creatures", "world", "vision",
	"custom"
})

local FREEFORM_TOPICS = AsSet({
	"memory", "recent_history", "ask_profile", "ask_trait", "work", "combat",
	"relationship", "crew_life", "surroundings", "custom"
})

local JOKE_TOPICS = AsSet({
	"ask_profile", "ask_trait", "work", "relationship", "crew_life",
	"surroundings", "vision", "custom"
})

local RUMOR_TOPICS = AsSet({
	"memory", "recent_history", "crew_life", "world", "custom"
})

local ANECDOTE_TOPICS = AsSet({
	"memory", "recent_history", "work", "combat", "relationship", "crew_life",
	"custom"
})

-- These social forms are deliberately narrower than general discussion. They
-- need either grounded experience or an ordinary low-stakes crew subject; they
-- must not turn a lore card, visual observation, or profile description into a
-- fabricated confession or present emergency.
local SUPPORT_TOPICS = AsSet({
	"memory", "recent_history", "work", "combat", "relationship", "crew_life",
	"custom"
})

local BOAST_TOPICS = AsSet({
	"memory", "recent_history", "work", "combat", "relationship", "crew_life",
	"creatures", "custom"
})

local GRUMBLE_TOPICS = AsSet({
	"memory", "recent_history", "work", "relationship", "crew_life",
	"surroundings", "custom"
})

-- The callback form is available only when the manager has already proved
-- that both opening speakers share bounded recent dialogue to reference.
local CALLBACK_TOPICS = AsSet({ "recent_history" })

-- Momentary tones color one exchange without replacing the stable personality
-- and speaking style already supplied by the profile system.
local TONES = {
	natural = {
		weight = 40,
		direction = "Let the stable personality, speaking style, and actual exchange determine the delivery. Do not add a separate mannerism merely to make the line colorful."
	},
	earnest = {
		weight = 15,
		direction = "Keep the moment sincere and conversational without becoming solemn or formal."
	},
	dry = {
		weight = 15,
		direction = "Use understated, dry delivery. Let the wording carry the humor or opinion without explaining it."
	},
	playful = {
		weight = 12,
		direction = "Keep the moment playful and spontaneous without forcing a joke into every line."
	},
	morbid = {
		weight = 8,
		direction = "A touch of Europan gallows humor or unease is welcome, but do not invent a present emergency."
	},
	skeptical = {
		weight = 7,
		direction = "Sound questioning or unconvinced while still listening and responding to the other crewmate."
	},
	awkward = {
		weight = 3,
		direction = "Allow hesitation, imperfect phrasing, or a slightly awkward social beat without becoming incoherent."
	}
}

local TONE_ORDER = { "natural", "earnest", "dry", "playful", "morbid", "skeptical", "awkward" }

local ENDINGS = {
	natural_close = "A natural final response, compact rhetorical question, or simple stopping point may close the subject. Do not manufacture a formal sign-off.",
	standalone_silence = "This standalone remark may simply hang in the air. It does not need to ask for or predict a reply.",
	answered = "The direct answer or acknowledgment is enough to end this brief exchange; no sign-off is required.",
	reaction = "End on a specific human reaction or acknowledgment rather than summarizing the whole topic.",
	punchline_reaction = "Let the punchline, groan, laugh, correction, or deadpan reaction end the bit naturally.",
	unresolved_question = "The exchange may end on a focused question, doubt, or unresolved thought. Do not answer it for another speaker.",
	dismissal = "The final speaker may cut the bit off, dismiss it, or say they are done with it.",
	awkward_silence = "Let the last spoken line hang awkwardly without adding an empty chat line or narrating silence.",
	partial_reassurance = "A modest sense of relief, acceptance, support, uncertainty, or an unfinished but understood concern may end the moment. Do not pretend the concern vanished or promise certain safety.",
	status_shift = "The boast may end in earned respect, comic deflation, qualification, face-saving, or no clear verdict. Do not force a status change the dialogue did not earn.",
	callback_payoff = "Transform the earlier phrase or detail through reversal, escalation, or new relevance, then stop without explaining the callback.",
	shared_solidarity = "The complaint may land in shared recognition, dry solidarity, disagreement, or one compact final cap. Do not force agreement."
}

local FORM_ALIASES = {
	discussion = "ordinary_discussion",
	ordinary = "ordinary_discussion",
	ambient = "ambient_remark",
	bark = "ambient_remark",
	question = "quick_question",
	reaction = "observation_reaction",
	observation = "observation_reaction",
	joke = "joke_wordplay",
	wordplay = "joke_wordplay",
	misunderstanding = "misunderstanding_correction",
	correction = "misunderstanding_correction",
	tease = "tease_retort",
	concern = "concern_reassurance",
	reassurance = "concern_reassurance",
	reassure = "concern_reassurance",
	confide = "concern_reassurance",
	boast = "boast_challenge",
	challenge = "boast_challenge",
	callback = "callback_reframing",
	reframe = "callback_reframing",
	grumble = "shared_grumble",
	complaint = "shared_grumble",
	rumor = "rumor_hypothesis",
	hypothesis = "rumor_hypothesis",
	story = "anecdote",
	debate = "extended_bit"
}

-- Base weights sum to exactly 100 for neutral duo and trio contexts. Topic and
-- personality filtering renormalize the available set rather than introducing
-- additional Options-screen controls.
local FORMS = {
	ordinary_discussion = {
		duoWeight = 12, trioWeight = 17, topics = ALL_NON_POETRY_TOPICS,
		direction = "Have a responsive discussion in which each turn adds one useful reaction, opinion, question, or observation.",
		roleDirection = "When a supplied crew role is relevant, role-informed experience may color the exchange without turning banter into an order or report.",
		tones = TONE_ORDER,
		variants = { duo = { "discussion_five" }, trio = { "group_discussion_six" } }
	},
	ambient_remark = {
		duoWeight = 8, trioWeight = 0, topics = ALL_NON_POETRY_TOPICS,
		direction = "Make one self-contained audible observation, thought, complaint, interjection, or rhetorical question. The nearby crewmate need not answer.",
		roleDirection = "The remark may reflect the speaker's role, but it must not sound like an operational order or emergency report.",
		tones = { "earnest", "dry", "playful", "morbid", "awkward" },
		variants = { duo = { "ambient_one", "ambient_rhetorical_one" }, trio = {} }
	},
	quick_question = {
		duoWeight = 10, trioWeight = 12, topics = ALL_NON_POETRY_TOPICS,
		direction = "Build the moment around one focused question and a direct, characterful response. Do not bury the question under a speech.",
		roleDirection = "If the listener's supplied role is relevant, the question may invite role-informed experience without assuming private facts.",
		tones = TONE_ORDER,
		variants = {
			duo = { "question_answer_two", "question_callback_three" },
			trio = { "group_question_four" }
		}
	},
	observation_reaction = {
		duoWeight = 8, trioWeight = 8, topics = ALL_NON_POETRY_TOPICS,
		direction = "Begin with one concrete observation or opinion, then let the others react to that exact point instead of opening new subjects.",
		roleDirection = "Roles may influence what each crewmate notices or values, but no one should invent a current duty or alarm.",
		tones = TONE_ORDER,
		variants = { duo = { "observation_three" }, trio = { "reaction_round_three" } }
	},
	joke_wordplay = {
		duoWeight = 8, trioWeight = 8, topics = JOKE_TOPICS,
		direction = "Create an original little joke, piece of wordplay, bad proverb, or harmless verbal bit and allow a genuine reaction. Never quote known lyrics, published poetry, or catalog dialogue.",
		roleDirection = "A role-specific joke is welcome only when it follows from supplied roles and does not fabricate an incident.",
		tones = { "playful", "dry", "awkward" },
		variants = {
			duo = { "joke_setup_punchline_three", "joke_misread_three" },
			trio = { "group_punchline_four" }
		}
	},
	misunderstanding_correction = {
		duoWeight = 8, trioWeight = 12, topics = FREEFORM_TOPICS,
		direction = "Let one plausible misunderstanding, overly literal reading, or confidently wrong interpretation fuel the exchange, followed by a correction or retort.",
		roleDirection = "A specialist may correct dubious role-related reasoning, but must not invent technical facts or a present emergency.",
		tones = { "dry", "playful", "skeptical", "awkward" },
		variants = { duo = { "misunderstanding_four" }, trio = { "group_misunderstanding_five" } }
	},
	tease_retort = {
		duoWeight = 6, trioWeight = 8, topics = FREEFORM_TOPICS,
		direction = "Use light, relationship-appropriate teasing followed by a retort. Keep it crew banter rather than cruelty, harassment, or a real command dispute.",
		roleDirection = "Roles can be teased gently, but do not belittle a crewmate for protected or private traits.",
		tones = { "playful", "dry", "skeptical" },
		variants = { duo = { "tease_three" }, trio = { "group_tease_four" } }
	},
	concern_reassurance = {
		duoWeight = 6, trioWeight = 6, topics = SUPPORT_TOPICS,
		direction = "Let one crewmate voice a small grounded concern or guarded feeling. Others may reassure, listen, offer a practical thought, remain uncertain, or gently deflect as their personalities and the actual exchange warrant. Never invent trauma, dismiss the concern, or promise certain safety.",
		roleDirection = "A role-informed practical perspective may reassure, but it must not become an order, diagnosis, fabricated alarm, or guarantee.",
		tones = { "earnest", "dry", "morbid", "awkward" },
		variants = {
			duo = { "brief_reassurance_three", "concern_reassurance_four" },
			trio = { "group_reassurance_five" }
		}
	},
	boast_challenge = {
		duoWeight = 5, trioWeight = 5, topics = BOAST_TOPICS,
		direction = "Let one crewmate make a grounded boast or confident claim, then give others room to doubt, test, qualify, respect, ignore, or comically deflate it. A status shift is possible, not a required outcome.",
		roleDirection = "Use only supplied work, combat, memory, or role context. Never invent accomplishments, steal another crewmate's credit, or turn the challenge into an order dispute.",
		tones = { "earnest", "dry", "playful", "skeptical" },
		variants = {
			duo = { "boast_deflation_three", "boast_challenge_four" },
			trio = { "group_boast_five" }
		}
	},
	callback_reframing = {
		duoWeight = 4, trioWeight = 3, topics = CALLBACK_TOPICS,
		direction = "Bring back one actual phrase or concrete detail from the supplied recent conversation history, then give it changed meaning through reversal, escalation, or new relevance. Recognition alone is not the payoff.",
		roleDirection = "The callback may reflect role or personality, but it remains dialogue history rather than factual proof of a new event.",
		tones = { "earnest", "dry", "playful", "morbid", "awkward" },
		variants = {
			duo = { "callback_reframing_three" },
			trio = { "group_callback_four" }
		}
	},
	shared_grumble = {
		duoWeight = 5, trioWeight = 5, topics = GRUMBLE_TOPICS,
		direction = "Let the crew air one low-stakes complaint about the same routine, inconvenience, or habit. A related one-up, understatement, exaggeration, disagreement, or brief silence may follow; dry solidarity is welcome but not mandatory.",
		roleDirection = "Role-specific complaints are welcome when grounded, but they must not masquerade as a present failure report, emergency, command, or accusation against a player.",
		tones = { "dry", "playful", "morbid", "skeptical", "awkward" },
		variants = {
			duo = { "shared_grumble_three", "competitive_grumble_four" },
			trio = { "group_grumble_four" }
		}
	},
	rumor_hypothesis = {
		duoWeight = 8, trioWeight = 4, topics = RUMOR_TOPICS,
		direction = "Offer one rumor, tentative explanation, or odd possibility and let another crewmate believe, doubt, or qualify it. Preserve all supplied uncertainty.",
		roleDirection = "Role experience may support skepticism, but never upgrades hearsay into established fact.",
		tones = { "earnest", "dry", "morbid", "skeptical", "awkward" },
		variants = { duo = { "rumor_four" }, trio = { "group_rumor_four" } }
	},
	anecdote = {
		duoWeight = 8, trioWeight = 8, topics = ANECDOTE_TOPICS,
		direction = "Let one speaker tell a compact grounded anecdote across several turns before the listeners react. Continue the same event instead of inventing a chain of unrelated incidents.",
		roleDirection = "Role experience may shape the anecdote only when supplied memory or context supports it; otherwise keep details general and plausible.",
		tones = TONE_ORDER,
		variants = {
			duo = { "anecdote_five", "interrupted_anecdote_five" },
			trio = { "group_anecdote_six" }
		}
	},
	extended_bit = {
		duoWeight = 4, trioWeight = 4, topics = ALL_NON_POETRY_TOPICS,
		direction = "Sustain one unusually engaging bit, debate, story, or philosophical question for several turns. Each turn must respond to the same thread; length is permission for development, not padding.",
		roleDirection = "Use role-informed perspectives when relevant, while keeping the exchange casual and non-operational.",
		tones = TONE_ORDER,
		variants = { duo = { "extended_debate_seven", "extended_bit_eight" }, trio = { "extended_group_eight" } }
	}
}

local FORM_ORDER = {
	-- Ordinary discussion is intentionally first: deterministic tests that stub
	-- the RNG to its minimum retain the historical five/six-turn behavior.
	"ordinary_discussion", "ambient_remark", "quick_question",
	"observation_reaction", "joke_wordplay", "misunderstanding_correction",
	"tease_retort", "concern_reassurance", "boast_challenge",
	"callback_reframing", "shared_grumble", "rumor_hypothesis", "anecdote",
	"extended_bit"
}

local function PacingBeat(expansive, mixed, snappy)
	return { expansive = expansive, mixed = mixed, snappy = snappy }
end

local function Entry(speaker, listener, beat, direction, options)
	local entry = { speaker = speaker, listener = listener, kind = "generated", beat = beat,
		direction = direction }
	for key, value in pairs(options or {}) do entry[key] = value end
	return entry
end

local TEMPLATES = {
	memory_remark_one = {
		participants = 2, endingKey = "standalone_silence",
		entries = { Entry("initiator", "partner", "memory_recall") }
	},
	memory_reaction_two = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "memory_recall"),
			Entry("partner", "initiator", "memory_reaction")
		}
	},
	memory_question_three = {
		participants = 2, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "memory_question"),
			Entry("partner", "initiator", "direct_answer"),
			Entry("initiator", "partner", "acknowledge_close")
		}
	},
	memory_anecdote_four = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "memory_recall"),
			Entry("initiator", "partner", "memory_development"),
			Entry("partner", "initiator", "memory_reaction"),
			Entry("initiator", "partner", "acknowledge_close")
		}
	},
	group_memory_reaction_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "memory_recall"),
			Entry("partner", "initiator", "memory_reaction"),
			Entry("joiner", "initiator", "join_memory_reaction",
				"Join only by reacting to this same remembered event or outcome."),
			Entry("initiator", "joiner", "acknowledge_close")
		}
	},
	group_memory_question_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "memory_question"),
			Entry("partner", "initiator", "direct_answer"),
			Entry("joiner", "initiator", "join_memory_reaction",
				"Join only with a distinct answer or reaction to the same grounded memory."),
			Entry("initiator", "joiner", "acknowledge_close")
		}
	},
	group_memory_anecdote_five = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "memory_recall"),
			Entry("initiator", "partner", "memory_development"),
			Entry("partner", "initiator", "memory_reaction"),
			Entry("joiner", "initiator", "join_memory_reaction",
				"Join only with a reaction to the same anecdote; never add another remembered event."),
			Entry("initiator", "joiner", "acknowledge_close")
		}
	},
	recent_remark_one = {
		participants = 2, endingKey = "standalone_silence",
		entries = {
			Entry("initiator", "partner", "recent_callback_observation", nil, { maxWords = 24 })
		}
	},
	recent_reaction_two = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "recent_callback_observation", nil, { maxWords = 24 }),
			Entry("partner", "initiator", "recent_callback_reaction", nil, { maxWords = 20 })
		}
	},
	recent_question_two = {
		participants = 2, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "recent_callback_question", nil, { maxWords = 20 }),
			Entry("partner", "initiator", "recent_callback_answer", nil, { maxWords = 24 })
		}
	},
	recent_reframe_three = {
		participants = 2, endingKey = "status_shift",
		entries = {
			Entry("initiator", "partner", "recent_callback_observation", nil, { maxWords = 24 }),
			Entry("partner", "initiator", "recent_callback_reaction",
				"Reinterpret the exact archived remark without turning it into a new event or fact.", { maxWords = 24 }),
			Entry("initiator", "partner", "acknowledge_close", nil, { maxWords = 16 })
		}
	},
	group_recent_reaction_three = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "recent_callback_observation", nil, { maxWords = 24 }),
			Entry("partner", "initiator", "recent_callback_reaction", nil, { maxWords = 20 }),
			Entry("joiner", "initiator", "join_recent_reaction",
				"React only to what was said in this exchange; do not claim to remember the archived remark.", { maxWords = 16 })
		}
	},
	group_recent_question_three = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "recent_callback_question", nil, { maxWords = 20 }),
			Entry("partner", "initiator", "recent_callback_answer", nil, { maxWords = 24 }),
			Entry("joiner", "partner", "join_recent_reaction",
				"React only to the current answer; do not claim prior knowledge of the archived remark.", { maxWords = 16 })
		}
	},
	group_recent_reframe_four = {
		participants = 3, endingKey = "status_shift",
		entries = {
			Entry("initiator", "partner", "recent_callback_observation", nil, { maxWords = 24 }),
			Entry("partner", "initiator", "recent_callback_reaction",
				"Reinterpret the exact archived remark without turning it into a new event or fact.", { maxWords = 24 }),
			Entry("joiner", "partner", "join_recent_reaction",
				"React only to the current exchange; do not claim to remember the archived remark.", { maxWords = 16 }),
			Entry("initiator", "joiner", "acknowledge_close", nil, { maxWords = 16 })
		}
	},
	profile_remark_one = {
		participants = 2, endingKey = "standalone_silence",
		entries = { Entry("initiator", "partner", "profile_observation", nil, { maxWords = 24 }) }
	},
	profile_reaction_two = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "profile_observation", nil, { maxWords = 24 }),
			Entry("partner", "initiator", "profile_answer", nil, { maxWords = 24 })
		}
	},
	profile_question_three = {
		participants = 2, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "profile_question", nil, { maxWords = 20 }),
			Entry("partner", "initiator", "profile_answer", nil, { maxWords = 28 }),
			Entry("initiator", "partner", "acknowledge_close", nil, { maxWords = 14 })
		}
	},
	group_profile_reaction_three = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "profile_observation", nil, { maxWords = 24 }),
			Entry("partner", "initiator", "profile_answer", nil, { maxWords = 24 }),
			Entry("joiner", "partner", "join_profile_reaction",
				"Join only if the transcript itself gives you a specific relevant reaction.", { maxWords = 18 })
		}
	},
	group_profile_question_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "profile_question", nil, { maxWords = 20 }),
			Entry("partner", "initiator", "profile_answer", nil, { maxWords = 28 }),
			Entry("joiner", "partner", "join_profile_reaction",
				"Join only with a distinct reaction to the answer already spoken.", { maxWords = 18 }),
			Entry("initiator", "joiner", "acknowledge_close", nil, { maxWords = 14 })
		}
	},
	combat_reaction_two = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "combat_claim", nil, { maxWords = 26 }),
			Entry("partner", "initiator", "combat_reaction", nil, { maxWords = 22 })
		}
	},
	combat_question_three = {
		participants = 2, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "combat_question", nil, { maxWords = 20 }),
			Entry("partner", "initiator", "combat_answer", nil, { maxWords = 28 }),
			Entry("initiator", "partner", "acknowledge_close", nil, { maxWords = 14 })
		}
	},
	combat_boast_three = {
		participants = 2, endingKey = "status_shift",
		entries = {
			Entry("initiator", "partner", "combat_claim", nil, { maxWords = 26 }),
			Entry("partner", "initiator", "challenge_claim", nil, { maxWords = 20 }),
			Entry("initiator", "partner", "combat_answer", nil, { maxWords = 24 })
		}
	},
	group_combat_reaction_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "combat_claim", nil, { maxWords = 26 }),
			Entry("partner", "initiator", "combat_reaction", nil, { maxWords = 22 }),
			Entry("joiner", "initiator", "join_combat_reaction",
				"Join only if your own combat packet or the transcript gives you a distinct contribution.", { maxWords = 18 }),
			Entry("initiator", "joiner", "acknowledge_close", nil, { maxWords = 14 })
		}
	},
	group_combat_question_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "combat_question", nil, { maxWords = 20 }),
			Entry("partner", "initiator", "combat_answer", nil, { maxWords = 28 }),
			Entry("joiner", "partner", "join_combat_reaction",
				"Join only if your own combat packet or the answer gives you a distinct contribution.", { maxWords = 18 }),
			Entry("initiator", "joiner", "acknowledge_close", nil, { maxWords = 14 })
		}
	},
	creature_remark_one = {
		participants = 2, endingKey = "standalone_silence",
		entries = {
			Entry("initiator", "partner", "creature_remark", nil,
				{ maxWords = 22, subjectLocked = true })
		}
	},
	creature_reaction_two = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "creature_observation", nil,
				{ maxWords = 22, subjectLocked = true }),
			Entry("partner", "initiator", "creature_reaction", nil,
				{ maxWords = 18, subjectLocked = true })
		}
	},
	creature_question_two = {
		participants = 2, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "creature_question", nil,
				{ maxWords = 18, allowQuestion = true, subjectLocked = true }),
			Entry("partner", "initiator", "creature_answer", nil,
				{ maxWords = 24, subjectLocked = true })
		}
	},
	creature_discussion_three = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "creature_observation", nil,
				{ maxWords = 22, subjectLocked = true }),
			Entry("partner", "initiator", "creature_answer", nil,
				{ maxWords = 24, subjectLocked = true }),
			Entry("initiator", "partner", "creature_close", nil,
				{ maxWords = 14, subjectLocked = true })
		}
	},
	group_creature_reaction_three = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "creature_observation", nil,
				{ maxWords = 22, subjectLocked = true }),
			Entry("partner", "initiator", "creature_reaction", nil,
				{ maxWords = 18, subjectLocked = true }),
			Entry("joiner", "initiator", "join_creature_reaction",
				"Join only with a distinct reaction to the same active creature fact.",
				{ maxWords = 16, subjectLocked = true })
		}
	},
	group_creature_question_three = {
		participants = 3, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "creature_question", nil,
				{ maxWords = 18, allowQuestion = true, subjectLocked = true }),
			Entry("partner", "initiator", "creature_answer", nil,
				{ maxWords = 24, subjectLocked = true }),
			Entry("joiner", "partner", "join_creature_reaction",
				"React to the question or answer without opening a second subject.",
				{ maxWords = 16, subjectLocked = true })
		}
	},
	group_creature_discussion_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "creature_observation", nil,
				{ maxWords = 22, subjectLocked = true }),
			Entry("partner", "initiator", "creature_answer", nil,
				{ maxWords = 24, subjectLocked = true }),
			Entry("joiner", "partner", "join_creature_reaction",
				"Join with one compact angle on the exact active subject.",
				{ maxWords = 16, subjectLocked = true }),
			Entry("initiator", "joiner", "creature_close", nil,
				{ maxWords = 14, subjectLocked = true })
		}
	},
	discussion_five = {
		participants = 2, endingKey = "natural_close",
		entries = {
			Entry("initiator", "partner", PacingBeat("full_opener", "full_opener", "brief_opener")),
			Entry("partner", "initiator", PacingBeat("full", "micro", "micro")),
			Entry("initiator", "partner", PacingBeat("full", "full_response", "nudge")),
			Entry("partner", "initiator", PacingBeat("full", "nudge", "brief_answer")),
			Entry("initiator", "partner", PacingBeat("full_close", "answer_close", "short_close"))
		}
	},
	group_discussion_six = {
		participants = 3, endingKey = "natural_close",
		entries = {
			Entry("initiator", "partner", PacingBeat("full_opener", "full_opener", "brief_opener")),
			Entry("partner", "initiator", PacingBeat("full", "micro", "micro")),
			Entry("joiner", "initiator", PacingBeat("join_full", "join_brief", "join_nudge"),
				"Join by reacting to something already said; do not restart the topic."),
			Entry("initiator", "joiner", PacingBeat("full", "full_response", "brief_answer")),
			Entry("partner", "joiner", PacingBeat("full", "nudge", "micro")),
			Entry("joiner", "partner", PacingBeat("full_close", "answer_close", "short_close"))
		}
	},
	ambient_one = {
		participants = 2, endingKey = "standalone_silence",
		entries = { Entry("initiator", "partner", "standalone_remark") }
	},
	ambient_rhetorical_one = {
		participants = 2, endingKey = "awkward_silence", allowFinalQuestion = true,
		entries = { Entry("initiator", "partner", "standalone_rhetorical") }
	},
	question_answer_two = {
		participants = 2, endingKey = "answered",
		entries = {
			Entry("initiator", "partner", "question_open"),
			Entry("partner", "initiator", "direct_answer")
		}
	},
	question_callback_three = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "question_open"),
			Entry("partner", "initiator", "direct_answer"),
			Entry("initiator", "partner", "acknowledge_close")
		}
	},
	group_question_four = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "question_open"),
			Entry("partner", "initiator", "direct_answer"),
			Entry("joiner", "initiator", "join_reaction", "Join with a distinct answer or reaction to the same question."),
			Entry("initiator", "joiner", "acknowledge_close")
		}
	},
	observation_three = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", PacingBeat("observation_open", "observation_open", "brief_opener")),
			Entry("partner", "initiator", "specific_reaction"),
			Entry("initiator", "partner", "acknowledge_close")
		}
	},
	reaction_round_three = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", PacingBeat("observation_open", "observation_open", "brief_opener")),
			Entry("partner", "initiator", "specific_reaction"),
			Entry("joiner", "initiator", "join_reaction", "Join with one distinct reaction to the opening observation.")
		}
	},
	joke_setup_punchline_three = {
		participants = 2, endingKey = "punchline_reaction",
		entries = {
			Entry("initiator", "partner", "joke_setup"),
			Entry("initiator", "partner", "punchline"),
			Entry("partner", "initiator", "laugh_or_groan")
		}
	},
	joke_misread_three = {
		participants = 2, endingKey = "punchline_reaction",
		entries = {
			Entry("initiator", "partner", "joke_setup"),
			Entry("partner", "initiator", "literal_reply"),
			Entry("initiator", "partner", "punchline")
		}
	},
	group_punchline_four = {
		participants = 3, endingKey = "punchline_reaction",
		entries = {
			Entry("initiator", "partner", "joke_setup"),
			Entry("initiator", "partner", "punchline"),
			Entry("partner", "initiator", "laugh_or_groan"),
			Entry("joiner", "initiator", "join_punchline", "Join with a second punchline, deadpan correction, or compact reaction.")
		}
	},
	misunderstanding_four = {
		participants = 2, endingKey = "dismissal",
		entries = {
			Entry("initiator", "partner", "brief_opener"),
			Entry("partner", "initiator", "misunderstand"),
			Entry("initiator", "partner", "correct"),
			Entry("partner", "initiator", "retort_or_dismiss")
		}
	},
	group_misunderstanding_five = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "brief_opener"),
			Entry("partner", "initiator", "misunderstand"),
			Entry("joiner", "partner", "join_correction", "Join by correcting or complicating the misunderstanding."),
			Entry("initiator", "joiner", "retort"),
			Entry("partner", "initiator", "short_close")
		}
	},
	tease_three = {
		participants = 2, endingKey = "punchline_reaction",
		entries = {
			Entry("initiator", "partner", "tease"),
			Entry("partner", "initiator", "retort"),
			Entry("initiator", "partner", "short_close")
		}
	},
	group_tease_four = {
		participants = 3, endingKey = "punchline_reaction",
		entries = {
			Entry("initiator", "partner", "tease"),
			Entry("partner", "initiator", "retort"),
			Entry("joiner", "initiator", "join_punchline", "Join by undercutting one or both speakers with a compact, good-natured remark."),
			Entry("initiator", "joiner", "laugh_or_groan")
		}
	},
	brief_reassurance_three = {
		participants = 2, endingKey = "partial_reassurance",
		entries = {
			Entry("initiator", "partner", "concern_open"),
			Entry("partner", "initiator", "reassure"),
			Entry("initiator", "partner", "relief_close")
		}
	},
	concern_reassurance_four = {
		participants = 2, endingKey = "partial_reassurance",
		entries = {
			Entry("initiator", "partner", "concern_open"),
			Entry("partner", "initiator", "invite_elaboration"),
			Entry("initiator", "partner", "guarded_detail"),
			Entry("partner", "initiator", "reassure_close")
		}
	},
	group_reassurance_five = {
		participants = 3, endingKey = "partial_reassurance",
		entries = {
			Entry("initiator", "partner", "concern_open"),
			Entry("partner", "initiator", "invite_elaboration"),
			Entry("initiator", "partner", "guarded_detail"),
			Entry("joiner", "initiator", "join_reassurance",
				"Join with a distinct supportive or practical perspective; do not pile on or dismiss the concern."),
			Entry("initiator", "joiner", "relief_close")
		}
	},
	boast_deflation_three = {
		participants = 2, endingKey = "status_shift",
		entries = {
			Entry("initiator", "partner", "boast_open"),
			Entry("partner", "initiator", "deflate"),
			Entry("initiator", "partner", "save_face_close")
		}
	},
	boast_challenge_four = {
		participants = 2, endingKey = "status_shift",
		entries = {
			Entry("initiator", "partner", "boast_open"),
			Entry("partner", "initiator", "challenge_claim"),
			Entry("initiator", "partner", "defend_or_backpedal"),
			Entry("partner", "initiator", "status_payoff")
		}
	},
	group_boast_five = {
		participants = 3, endingKey = "status_shift",
		entries = {
			Entry("initiator", "partner", "boast_open"),
			Entry("partner", "initiator", "challenge_claim"),
			Entry("joiner", "initiator", "join_status_check",
				"Join by testing, qualifying, or teasing the exact claim already being discussed."),
			Entry("initiator", "joiner", "defend_or_backpedal"),
			Entry("partner", "initiator", "status_payoff")
		}
	},
	callback_reframing_three = {
		participants = 2, endingKey = "callback_payoff",
		entries = {
			Entry("initiator", "partner", "callback_open"),
			Entry("partner", "initiator", "reinterpret_callback"),
			Entry("initiator", "partner", "callback_payoff")
		}
	},
	group_callback_four = {
		participants = 3, endingKey = "callback_payoff",
		entries = {
			Entry("initiator", "partner", "callback_open"),
			Entry("partner", "initiator", "recognize_callback"),
			Entry("joiner", "initiator", "join_callback",
				"Join by changing the earlier phrase's meaning or relevance; do not merely announce that you remember it."),
			Entry("initiator", "joiner", "callback_payoff")
		}
	},
	shared_grumble_three = {
		participants = 2, endingKey = "shared_solidarity",
		entries = {
			Entry("initiator", "partner", "grumble_open"),
			Entry("partner", "initiator", "one_up_or_understate"),
			Entry("initiator", "partner", "solidarity_close")
		}
	},
	competitive_grumble_four = {
		participants = 2, endingKey = "shared_solidarity",
		entries = {
			Entry("initiator", "partner", "grumble_open"),
			Entry("partner", "initiator", "one_up_or_understate"),
			Entry("initiator", "partner", "grumble_counter"),
			Entry("partner", "initiator", "solidarity_close")
		}
	},
	group_grumble_four = {
		participants = 3, endingKey = "shared_solidarity",
		entries = {
			Entry("initiator", "partner", "grumble_open"),
			Entry("partner", "initiator", "one_up_or_understate"),
			Entry("joiner", "initiator", "join_grumble",
				"Join with a third angle on the same low-stakes complaint; do not introduce another problem."),
			Entry("initiator", "joiner", "solidarity_close")
		}
	},
	rumor_four = {
		participants = 2, endingKey = "unresolved_question", allowFinalQuestion = true,
		entries = {
			Entry("initiator", "partner", "rumor_open"),
			Entry("partner", "initiator", "skeptical_reaction"),
			Entry("initiator", "partner", "tentative_defense"),
			Entry("partner", "initiator", "unresolved_close")
		}
	},
	group_rumor_four = {
		participants = 3, endingKey = "unresolved_question", allowFinalQuestion = true,
		entries = {
			Entry("initiator", "partner", "rumor_open"),
			Entry("partner", "initiator", "skeptical_reaction"),
			Entry("joiner", "initiator", "join_reaction", "Join with a cautious opinion while preserving the rumor's uncertainty."),
			Entry("initiator", "joiner", "unresolved_close")
		}
	},
	anecdote_five = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "anecdote_setup"),
			Entry("initiator", "partner", "anecdote_continue"),
			Entry("initiator", "partner", "anecdote_payoff"),
			Entry("partner", "initiator", "specific_reaction"),
			Entry("initiator", "partner", "acknowledge_close")
		}
	},
	interrupted_anecdote_five = {
		participants = 2, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "anecdote_setup"),
			Entry("initiator", "partner", "anecdote_continue"),
			Entry("partner", "initiator", "interrupt_question"),
			Entry("initiator", "partner", "anecdote_payoff"),
			Entry("partner", "initiator", "specific_reaction")
		}
	},
	group_anecdote_six = {
		participants = 3, endingKey = "reaction",
		entries = {
			Entry("initiator", "partner", "anecdote_setup"),
			Entry("initiator", "partner", "anecdote_continue"),
			Entry("initiator", "partner", "anecdote_payoff"),
			Entry("partner", "initiator", "specific_reaction"),
			Entry("joiner", "initiator", "join_reaction", "Join with a separate compact reaction to the anecdote."),
			Entry("initiator", "joiner", "acknowledge_close")
		}
	},
	extended_debate_seven = {
		participants = 2, endingKey = "natural_close",
		entries = {
			Entry("initiator", "partner", "full_opener"),
			Entry("partner", "initiator", "full_response"),
			Entry("initiator", "partner", "skeptical_reaction"),
			Entry("partner", "initiator", "full_response"),
			Entry("initiator", "partner", "nudge"),
			Entry("partner", "initiator", "brief_answer"),
			Entry("initiator", "partner", "full_close")
		}
	},
	extended_bit_eight = {
		participants = 2, endingKey = "punchline_reaction", allowIntentionalRepetition = true,
		entries = {
			Entry("initiator", "partner", "joke_setup"),
			Entry("initiator", "partner", "anecdote_continue"),
			Entry("partner", "initiator", "misunderstand"),
			Entry("initiator", "partner", "correct"),
			Entry("partner", "initiator", "retort"),
			Entry("initiator", "partner", "echo_or_refrain"),
			Entry("partner", "initiator", "laugh_or_groan"),
			Entry("initiator", "partner", "short_close")
		}
	},
	extended_group_eight = {
		participants = 3, endingKey = "natural_close",
		entries = {
			Entry("initiator", "partner", "full_opener"),
			Entry("initiator", "partner", "full"),
			Entry("partner", "initiator", "specific_reaction"),
			Entry("joiner", "initiator", "join_full", "Join by addressing a specific point already made."),
			Entry("initiator", "joiner", "full_response"),
			Entry("partner", "joiner", "skeptical_reaction"),
			Entry("joiner", "partner", "brief_answer"),
			Entry("initiator", "joiner", "full_close")
		}
	}
}

-- The template is a maximum arc, not a quota. Once its essential setup has
-- landed, later generated turns may end the exchange silently rather than
-- inventing fuel for a predetermined payoff. Longer anecdotes and verbal bits
-- retain more protected setup turns so they can still breathe when they work.
local MINIMUM_TURNS_BY_VARIANT = {
	memory_remark_one = 1,
	memory_reaction_two = 2,
	memory_question_three = 2,
	memory_anecdote_four = 3,
	group_memory_reaction_four = 2,
	group_memory_question_four = 2,
	group_memory_anecdote_five = 3,
	recent_remark_one = 1,
	recent_reaction_two = 2,
	recent_question_two = 2,
	recent_reframe_three = 2,
	group_recent_reaction_three = 2,
	group_recent_question_three = 2,
	group_recent_reframe_four = 2,
	profile_remark_one = 1,
	profile_reaction_two = 2,
	profile_question_three = 2,
	group_profile_reaction_three = 2,
	group_profile_question_four = 2,
	combat_reaction_two = 2,
	combat_question_three = 2,
	combat_boast_three = 2,
	group_combat_reaction_four = 2,
	group_combat_question_four = 2,
	creature_remark_one = 1,
	creature_reaction_two = 2,
	creature_question_two = 2,
	creature_discussion_three = 2,
	group_creature_reaction_three = 2,
	group_creature_question_three = 2,
	group_creature_discussion_four = 2,
	discussion_five = 1,
	group_discussion_six = 1,
	ambient_one = 1,
	ambient_rhetorical_one = 1,
	question_answer_two = 2,
	question_callback_three = 2,
	group_question_four = 2,
	observation_three = 2,
	reaction_round_three = 2,
	joke_setup_punchline_three = 2,
	joke_misread_three = 3,
	group_punchline_four = 2,
	misunderstanding_four = 3,
	group_misunderstanding_five = 3,
	tease_three = 2,
	group_tease_four = 2,
	brief_reassurance_three = 2,
	concern_reassurance_four = 2,
	group_reassurance_five = 2,
	boast_deflation_three = 2,
	boast_challenge_four = 2,
	group_boast_five = 2,
	callback_reframing_three = 2,
	group_callback_four = 2,
	shared_grumble_three = 2,
	competitive_grumble_four = 2,
	group_grumble_four = 2,
	rumor_four = 2,
	group_rumor_four = 2,
	anecdote_five = 3,
	interrupted_anecdote_five = 4,
	group_anecdote_six = 3,
	extended_debate_seven = 2,
	extended_bit_eight = 3,
	extended_group_eight = 2
}

local TRAIT_FORM_BONUS = {
	joker = AsSet({ "joke_wordplay", "tease_retort", "callback_reframing" }),
	professional = AsSet({ "quick_question", "misunderstanding_correction",
		"ordinary_discussion", "concern_reassurance" }),
	tough = AsSet({ "tease_retort", "boast_challenge", "extended_bit" }),
	rude = AsSet({ "tease_retort", "misunderstanding_correction",
		"boast_challenge", "shared_grumble", "extended_bit" }),
	fearful = AsSet({ "rumor_hypothesis", "quick_question", "ambient_remark",
		"concern_reassurance" }),
	laid_back = AsSet({ "ambient_remark", "joke_wordplay", "observation_reaction",
		"shared_grumble" }),
	crazy = AsSet({ "joke_wordplay", "rumor_hypothesis", "boast_challenge",
		"extended_bit" })
}

local TRAIT_TONE_BONUS = {
	joker = AsSet({ "playful", "dry" }),
	professional = AsSet({ "earnest", "dry", "skeptical" }),
	tough = AsSet({ "dry", "morbid" }),
	rude = AsSet({ "dry", "skeptical" }),
	fearful = AsSet({ "morbid", "awkward", "skeptical" }),
	laid_back = AsSet({ "dry", "playful" }),
	crazy = AsSet({ "playful", "awkward" })
}

local function PersonaTraits(context)
	local traits = {}
	local personas = {}
	if context and context.initiatorPersona then
		personas[1] = context.initiatorPersona
	elseif context and type(context.personas) == "table" and context.personas[1] then
		-- Backward-compatible callers conventionally list the initiator first.
		personas[1] = context.personas[1]
	end
	for _, persona in ipairs(personas) do
		local combined = Normalize((persona and persona.personalityKey) or "") .. " " ..
			Normalize((persona and persona.personality) or "")
		for trait in pairs(TRAIT_FORM_BONUS) do
			if combined:find(trait, 1, true) then traits[trait] = true end
		end
	end
	return traits
end

local function AdjustWeight(baseWeight, key, traits, bonuses)
	local weight = math.max(0, math.floor(tonumber(baseWeight) or 0))
	for trait in pairs(traits or {}) do
		if bonuses[trait] and bonuses[trait][key] then
			-- Apply at most one 50% nudge. Traits influence variety without turning
			-- a person into a rigid stereotype.
			return weight + math.max(1, math.floor(weight * 0.5))
		end
	end
	return weight
end

local function PickWeighted(candidates, randomFn)
	local total = 0
	for _, candidate in ipairs(candidates) do total = total + candidate.weight end
	if total <= 0 then return nil end
	local choice = randomFn(1, total)
	for _, candidate in ipairs(candidates) do
		choice = choice - candidate.weight
		if choice <= 0 then return candidate end
	end
	return candidates[#candidates]
end

local function TopicAllowed(form, topicKey)
	return form and form.topics and form.topics[Normalize(topicKey)] == true
end

function Forms.NormalizeFormKey(value)
	local key = Normalize(value)
	return FORM_ALIASES[key] or key
end

function Forms.NormalizeToneKey(value)
	return Normalize(value)
end

function Forms.GetFormKeys()
	local result = {}
	for index, key in ipairs(FORM_ORDER) do result[index] = key end
	return result
end

function Forms.GetToneKeys()
	local result = {}
	for index, key in ipairs(TONE_ORDER) do result[index] = key end
	return result
end

function Forms.GetEligibleForms(context)
	context = context or {}
	local participantCount = (tonumber(context.participantCount) or 2) >= 3 and 3 or 2
	local traits = PersonaTraits(context)
	local result = {}
	local topicKey = Normalize(context.topicKey)
	local specialized = nil
	if topicKey == "ask_profile" then
		specialized = {
			{ key = "ambient_remark", weight = 25 },
			{ key = "observation_reaction", weight = 40 },
			{ key = "quick_question", weight = 35 }
		}
	elseif topicKey == "combat" then
		if context.combatHasFacts ~= true then return result end
		specialized = {
			{ key = "observation_reaction", weight = 45 },
			{ key = "quick_question", weight = 35 },
			{ key = "boast_challenge", weight = 20 }
		}
	elseif topicKey == "recent_history" then
		if context.hasSharedHistory ~= true then return result end
		specialized = {
			{ key = "callback_reframing", weight = 35 },
			{ key = "observation_reaction", weight = 30 },
			{ key = "quick_question", weight = 25 }
		}
		if participantCount < 3 then
			specialized[#specialized + 1] = { key = "ambient_remark", weight = 10 }
		end
	elseif topicKey == "creatures" then
		if participantCount >= 3 then
			specialized = {
				{ key = "observation_reaction", weight = 40 },
				{ key = "quick_question", weight = 35 },
				{ key = "ordinary_discussion", weight = 25 }
			}
		else
			specialized = {
				{ key = "ambient_remark", weight = 30 },
				{ key = "observation_reaction", weight = 30 },
				{ key = "quick_question", weight = 25 },
				{ key = "ordinary_discussion", weight = 15 }
			}
		end
	end
	if specialized then
		for _, candidate in ipairs(specialized) do
			result[#result + 1] = {
				key = candidate.key,
				weight = AdjustWeight(candidate.weight, candidate.key, traits, TRAIT_FORM_BONUS)
			}
		end
		return result
	end
	for _, key in ipairs(FORM_ORDER) do
		local form = FORMS[key]
		local baseWeight = participantCount >= 3 and form.trioWeight or form.duoWeight
		if baseWeight > 0 and TopicAllowed(form, context.topicKey) then
			result[#result + 1] = {
				key = key,
				weight = AdjustWeight(baseWeight, key, traits, TRAIT_FORM_BONUS)
			}
		end
	end
	return result
end

local SelectTone

local function SelectRecentHistoryPlan(context, randomFn, requestedForm, requestedTone)
	local participantCount = (tonumber(context.participantCount) or 2) >= 3 and 3 or 2
	if context.hasSharedHistory ~= true then
		return nil, "no bilateral recent-history callback is available"
	end

	local candidates = Forms.GetEligibleForms(context)
	local requested = Forms.NormalizeFormKey(requestedForm)
	local formKey
	if requested ~= "" and requested ~= "random" then
		for _, candidate in ipairs(candidates) do
			if candidate.key == requested then formKey = requested break end
		end
		if not formKey then
			return nil, "conversation form '" .. requested ..
				"' is unsafe for a recent-history callback"
		end
	else
		local selected = PickWeighted(candidates, randomFn)
		formKey = selected and selected.key or nil
	end
	if not formKey then return nil, "no safe recent-history conversation form is available" end

	local variants = {
		ambient_remark = { duo = "recent_remark_one" },
		observation_reaction = { duo = "recent_reaction_two", trio = "group_recent_reaction_three" },
		quick_question = { duo = "recent_question_two", trio = "group_recent_question_three" },
		callback_reframing = { duo = "recent_reframe_three", trio = "group_recent_reframe_four" }
	}
	local form = FORMS[formKey]
	local variantKey = variants[formKey][participantCount >= 3 and "trio" or "duo"]
	local template = TEMPLATES[variantKey]
	local toneKey, toneError = SelectTone(context, form, requestedTone, randomFn)
	if not toneKey then return nil, toneError end
	local directions = {
		ambient_remark = "Make one self-contained callback to the exact archived remark. Do not imply that anything else happened.",
		observation_reaction = "Refer to one proposition actually present in the archived remark, then react to that proposition without inventing shared experience.",
		quick_question = "Ask one question about the opinion or wording in the archived remark. Do not ask for or supply missing event details.",
		callback_reframing = "Reframe the exact archived remark as an opinion, joke, or present-tense reaction. Do not transform dialogue into evidence of an event."
	}
	return {
		formKey = formKey,
		variantKey = variantKey,
		toneKey = toneKey,
		endingKey = template.endingKey or "natural_close",
		direction = directions[formKey],
		roleDirection = "The archived line is dialogue, not proof. Roles and personalities may color reactions but cannot supply facts.",
		toneDirection = TONES[toneKey] and TONES[toneKey].direction or "",
		endingDirection = ENDINGS[template.endingKey] or ENDINGS.natural_close,
		allowIntentionalRepetition = false,
		allowFinalQuestion = false,
		participantCount = participantCount,
		recentHistorySpecific = true
	}
end

SelectTone = function(context, form, requestedTone, randomFn)
	local requested = Forms.NormalizeToneKey(requestedTone)
	local allowed = AsSet(form.tones or TONE_ORDER)
	-- Natural delivery is always compatible. Specialized forms may restrict the
	-- extra colors they support, but should never be forced to wear one.
	allowed.natural = true
	if requested ~= "" and requested ~= "random" then
		if not TONES[requested] then return nil, "unknown conversation tone '" .. requested .. "'" end
		if not allowed[requested] then
			return nil, "conversation tone '" .. requested .. "' is incompatible with the selected form"
		end
		return requested
	end

	local traits = PersonaTraits(context)
	local candidates = {}
	for _, key in ipairs(TONE_ORDER) do
		if allowed[key] then
			candidates[#candidates + 1] = {
				key = key,
				weight = AdjustWeight(TONES[key].weight, key, traits, TRAIT_TONE_BONUS)
			}
		end
	end
	local selected = PickWeighted(candidates, randomFn)
	return selected and selected.key or "natural"
end

local function SelectMemoryPlan(context, randomFn, requestedForm, requestedTone)
	local participantCount = (tonumber(context.participantCount) or 2) >= 3 and 3 or 2
	local episode = type(context.memoryEpisode) == "table" and context.memoryEpisode or nil
	local episodeClass = Normalize(episode and episode.episodeClass)
	local informationBudget = Normalize(episode and episode.informationBudget)
	if not episode or episodeClass == "" then return nil, "no eligible Memory v3 episode is available" end
	if participantCount >= 3 and informationBudget ~= "group_capable" then
		return nil, "the selected memory episode is not group-capable"
	end
	local function PolicyAllows(speakerId, propositionId)
		if tostring(speakerId or "") == "" or tostring(propositionId or "") == "" then return false end
		for _, policy in ipairs(type(episode.speakerPolicies) == "table" and
			episode.speakerPolicies or {})
		do
			if type(policy) == "table" and tostring(policy.speakerId or "") == tostring(speakerId) then
				for key, value in pairs(type(policy.allowedPropositionIds) == "table" and
					policy.allowedPropositionIds or {})
				do
					local candidate = type(key) == "number" and value or (value == true and key or value)
					if tostring(candidate or "") == tostring(propositionId) then return true end
				end
				return false
			end
		end
		return false
	end
	local hasAnswerableQuestion = false
	local initiatorId, partnerId = tostring(context.initiatorId or ""),
		tostring(context.partnerId or "")
	local initiatorKnownCount, initiatorKnownIds = 0, {}
	if initiatorId ~= "" and partnerId ~= "" then
		for _, collection in ipairs({ episode.propositions, episode.supportingOperationalFacts,
			episode.uncertainMaterial })
		do
			for index, proposition in ipairs(type(collection) == "table" and collection or {}) do
				local propositionId = tostring(type(proposition) == "table" and
					(proposition.id or proposition.propositionId) or ("P" .. tostring(index)))
				if PolicyAllows(initiatorId, propositionId) and not initiatorKnownIds[propositionId] then
					initiatorKnownIds[propositionId] = true
					initiatorKnownCount = initiatorKnownCount + 1
				end
				if PolicyAllows(initiatorId, propositionId) and
					PolicyAllows(partnerId, propositionId)
				then
					hasAnswerableQuestion = true
				end
			end
		end
	end
	local function ParticipantHasRole(participantId, allowedRoles)
		for _, participant in ipairs(type(episode.participants) == "table" and
			episode.participants or {})
		do
			if type(participant) == "table" and tostring(participant.id or participant.ownerId or "") ==
				tostring(participantId or "")
			then
				for key, value in pairs(type(participant.roles) == "table" and
					participant.roles or {})
				do
					local role = Normalize(type(key) == "number" and value or
						(value == true and key or value))
					if allowedRoles[role] then return true end
				end
			end
		end
		return false
	end
	local socialBeat = Normalize(episode.socialBeat)
	local teaseBeats = {
		joke = true, tease = true, teasing = true, disagreement = true,
		correction = true, conflict = true, embarrassment = true,
		memorable_quote = true
	}
	local initiatorOwnsOutcome = ParticipantHasRole(initiatorId, {
		event_owner = true, actor = true, killer = true, linked_task_owner = true
	})

	local formAliases = {
		self_report = "ambient_remark", brief_recollection = "ambient_remark",
		brief_reaction = "observation_reaction", reaction = "observation_reaction",
		observation = "observation_reaction", callback = "callback_reframing",
		wry_recollection = "callback_reframing", gratitude = "observation_reaction",
		disagreement = "tease_retort", clarification = "quick_question",
		question_answer = "quick_question", concern_response = "concern_reassurance",
		compact_anecdote = "anecdote", lesson_learned = "anecdote",
		tease = "tease_retort", boast = "boast_challenge"
	}
	local allowed, hasExplicitAllowed = {}, false
	for key, value in pairs(type(episode.eligibleForms) == "table" and episode.eligibleForms or {}) do
		local raw = nil
		if type(key) == "number" then
			raw = value
		elseif value == true then
			raw = key
		elseif type(value) == "string" or type(value) == "table" then
			raw = value
		end
		if type(raw) == "table" then raw = raw.formKey or raw.key or raw.name end
		local normalized = formAliases[Normalize(raw)] or Normalize(raw)
		if normalized ~= "" then allowed[normalized], hasExplicitAllowed = true, true end
	end

	local candidates = {}
	local function Add(key, weight)
		if weight <= 0 or (hasExplicitAllowed and not allowed[key]) then return end
		if participantCount >= 3 and key == "ambient_remark" then return end
		candidates[#candidates + 1] = { key = key, weight = weight }
	end
	if episodeClass == "past_interaction" then
		Add("callback_reframing", 34)
		if teaseBeats[socialBeat] then Add("tease_retort", 22) end
		Add("observation_reaction", 24)
		if hasAnswerableQuestion then Add("quick_question", 14) end
		if (informationBudget == "developed" or informationBudget == "group_capable") and
			initiatorKnownCount >= 2
		then
			Add("anecdote", 8)
		end
	elseif episodeClass == "subjective_recollection" then
		if informationBudget == "minimal" then Add("ambient_remark", 34) end
		Add("observation_reaction", 40)
		if informationBudget == "developed" or informationBudget == "group_capable" then
			Add("concern_reassurance", 26)
		end
	elseif episodeClass == "notable_event" or episodeClass == "event_linked_task" then
		Add("observation_reaction", 28)
		if hasAnswerableQuestion then Add("quick_question", 20) end
		if informationBudget == "minimal" then Add("ambient_remark", 32) end
		if informationBudget == "developed" or informationBudget == "group_capable" then
			if initiatorKnownCount >= 2 then Add("anecdote", 30) end
			Add("concern_reassurance", 10)
			if episodeClass == "notable_event" and initiatorOwnsOutcome then
				Add("boast_challenge", 6)
			end
		end
	else
		return nil, "unsupported Memory v3 episode class '" .. episodeClass .. "'"
	end
	if informationBudget == "minimal" then
		local compact = {}
		for _, candidate in ipairs(candidates) do
			if candidate.key == "ambient_remark" or candidate.key == "observation_reaction" or
				candidate.key == "callback_reframing"
			then compact[#compact + 1] = candidate end
		end
		candidates = compact
	end

	local requested = Forms.NormalizeFormKey(requestedForm)
	local formKey = nil
	if requested ~= "" and requested ~= "random" then
		for _, candidate in ipairs(candidates) do
			if candidate.key == requested then formKey = requested break end
		end
		if not formKey then
			return nil, "conversation form '" .. requested ..
				"' is unsafe for the selected memory episode"
		end
	else
		local selected = PickWeighted(candidates, randomFn)
		formKey = selected and selected.key or nil
	end
	if not formKey then return nil, "no safe memory conversation form is available" end

	local variants = {
		ambient_remark = { duo = "memory_remark_one", trio = "group_memory_reaction_four" },
		observation_reaction = { duo = "memory_reaction_two", trio = "group_memory_reaction_four" },
		quick_question = { duo = "memory_question_three", trio = "group_memory_question_four" },
		anecdote = { duo = "memory_anecdote_four", trio = "group_memory_anecdote_five" },
		callback_reframing = { duo = "memory_reaction_two", trio = "group_memory_reaction_four" },
		tease_retort = { duo = "memory_reaction_two", trio = "group_memory_reaction_four" },
		concern_reassurance = { duo = "memory_question_three", trio = "group_memory_question_four" },
		boast_challenge = { duo = "memory_reaction_two", trio = "group_memory_reaction_four" }
	}
	local form = FORMS[formKey]
	local variantKey = variants[formKey] and
		variants[formKey][participantCount >= 3 and "trio" or "duo"] or nil
	if not variantKey then return nil, "selected memory form has no safe episode schedule" end
	local template = TEMPLATES[variantKey]
	local toneKey, toneError = SelectTone(context, form, requestedTone, randomFn)
	if not toneKey then return nil, toneError end
	local memoryDirections = {
		ambient_remark = "Offer one self-contained recollection from the selected past episode.",
		observation_reaction = "Establish one concrete episode detail, then react to that exact point.",
		quick_question = "Ask one focused, answerable question about the episode, then answer it directly.",
		anecdote = "Unfold the selected episode briefly, then let a listener give one human reaction.",
		callback_reframing = "Recall the logged interaction through a compact callback or paraphrase and preserve who said what.",
		tease_retort = "Use the episode's supported social beat for light teasing or disagreement without inventing a cause.",
		concern_reassurance = "Share a grounded concern or feeling tied to the episode and allow a modest response.",
		boast_challenge = "Express pride only where episode ownership supports it; otherwise react to the credited crewmate."
	}
	return {
		formKey = formKey,
		variantKey = variantKey,
		toneKey = toneKey,
		endingKey = template.endingKey or "natural_close",
		direction = memoryDirections[formKey],
		roleDirection = "Roles and personalities color diction only; the deterministic turn planner controls facts and ownership.",
		toneDirection = TONES[toneKey] and TONES[toneKey].direction or "",
		endingDirection = ENDINGS[template.endingKey] or ENDINGS.natural_close,
		allowIntentionalRepetition = false,
		allowFinalQuestion = false,
		participantCount = participantCount,
		memorySpecific = true,
		memoryEpisodeClass = episodeClass,
		memoryInformationBudget = informationBudget
	}
end

local function ArrayCopy(values)
	local result = {}
	for _, value in ipairs(type(values) == "table" and values or {}) do result[#result + 1] = value end
	return result
end

local function MemoryPropositionId(proposition, index)
	return tostring(type(proposition) == "table" and
		(proposition.id or proposition.propositionId) or ("P" .. tostring(index)))
end

local function PropositionKnownBy(proposition, speakerId)
	if type(proposition) ~= "table" then return false end
	local lists = { proposition.knownBy, proposition.knownByIds,
		proposition.speakerIds, proposition.eligibleSpeakerIds }
	local constrained = false
	for _, values in ipairs(lists) do
		if type(values) == "table" and next(values) ~= nil then
			constrained = true
			for key, value in pairs(values) do
				local candidate = type(key) == "number" and value or (value == true and key or value)
				if type(candidate) == "table" then
					candidate = candidate.id or candidate.ownerId or candidate.speakerId
				end
				if tostring(candidate or "") == tostring(speakerId or "") then return true end
			end
		end
	end
	return not constrained
end

local function SpeakerPolicy(episode, speakerId, fallback)
	local policies = type(episode) == "table" and episode.speakerPolicies or nil
	if type(policies) == "table" then
		local direct = policies[speakerId] or policies[tostring(speakerId or "")]
		if direct ~= nil then
			return string.upper(tostring(type(direct) == "table" and
				(direct.policy or direct.epistemicPolicy or direct.kind) or direct))
		end
		for _, entry in ipairs(policies) do
			if type(entry) == "table" and tostring(entry.speakerId or entry.ownerId or entry.id or "") ==
				tostring(speakerId or "")
			then
				return string.upper(tostring(entry.policy or entry.epistemicPolicy or entry.kind or fallback))
			end
		end
	end
	return fallback
end

-- Pure deterministic Memory v3 planner. It chooses semantic content and local
-- control actions only; it never writes dialogue and never mutates session state.
function Forms.PlanMemoryTurn(context, scheduleEntry)
	context, scheduleEntry = context or {}, scheduleEntry or {}
	local episode = type(context.episode) == "table" and context.episode or nil
	if not episode then return { action = "END", reason = "missing_episode" } end
	if scheduleEntry.joins == true and context.joinAffordance == nil then
		return { action = "PASS", reason = "no_distinct_join_affordance" }
	end

	local state = type(context.state) == "table" and context.state or {}
	local speakerId, listenerId = tostring(context.speakerId or ""), tostring(context.listenerId or "")
	local used = type(state.usedPropositionIds) == "table" and state.usedPropositionIds or {}
	local propositions = {}
	local propositionCollections = Normalize(episode.episodeClass) == "subjective_recollection" and
		{ episode.uncertainMaterial, episode.propositions, episode.supportingOperationalFacts } or
		{ episode.propositions, episode.supportingOperationalFacts, episode.uncertainMaterial }
	for _, collection in ipairs(propositionCollections)
	do
		for _, proposition in ipairs(type(collection) == "table" and collection or {}) do
			propositions[#propositions + 1] = proposition
		end
	end
	local function NextUnused(requiredKnowerId)
		for index, proposition in ipairs(propositions) do
			local id = MemoryPropositionId(proposition, index)
			if not used[id] and PropositionKnownBy(proposition, speakerId) and
				(tostring(requiredKnowerId or "") == "" or
					PropositionKnownBy(proposition, requiredKnowerId))
			then return id end
		end
		return nil
	end
	local lastIds = ArrayCopy(state.lastPropositionIds)
	local obligation = type(state.answerObligation) == "table" and state.answerObligation or nil
	local beat = Normalize(scheduleEntry.beat)
	local formKey = Normalize(context.formKey)
	if formKey == "" then
		formKey = beat:find("question", 1, true) and "quick_question" or
			"observation_reaction"
	end
	local turn = math.max(1, math.floor(tonumber(context.turn) or 1))
	local action, speechAct, propositionIds, questionTarget, questionIntent, purpose
	local assertsNewProposition = false
	local referencesSpokenContext = false

	if obligation and tostring(obligation.targetId or "") == speakerId then
		action, speechAct = "SPEAK", "ANSWER"
		propositionIds = ArrayCopy(obligation.propositionIds)
		purpose = "Answer the focused question directly, then stop."
		referencesSpokenContext = true
	elseif scheduleEntry.joins == true then
		local id = NextUnused()
		if id then
			action, speechAct, propositionIds = "SPEAK", "REACTION", { id }
			assertsNewProposition = true
			purpose = "Add the distinct contribution identified for this joining crewmate."
		elseif state.joinerReactionUsed ~= true and #lastIds > 0 then
			action, speechAct, propositionIds = "SPEAK", "REACTION", lastIds
			referencesSpokenContext = true
			purpose = "Give one clearly subjective, distinct reaction to the episode detail already spoken."
		else
			return { action = "PASS", reason = "join_affordance_exhausted" }
		end
	elseif formKey == "quick_question" and
		(turn == 1 or beat:find("question", 1, true))
	then
		local id = NextUnused(listenerId)
		if id then
			action, speechAct, propositionIds = "SPEAK", "QUESTION", { id }
			assertsNewProposition = true
			questionTarget = listenerId
			questionIntent = "Ask the listener one focused question answerable from the selected episode detail."
			purpose = questionIntent
		else
			id = NextUnused()
			if not id then return { action = "END", reason = "no_answerable_unused_proposition" } end
			action = "SPEAK"
			speechAct = Normalize(episode.episodeClass) == "past_interaction" and
				"QUOTE_CALLBACK" or "REPORT"
			propositionIds = { id }
			assertsNewProposition = true
			purpose = "State one supported episode detail; do not ask the listener to supply knowledge they lack."
		end
	elseif formKey == "concern_reassurance" then
		if turn == 1 then
			local id = NextUnused()
			if not id then return { action = "END", reason = "no_grounded_concern" } end
			action, speechAct, propositionIds = "SPEAK", "REPORT", { id }
			assertsNewProposition = true
			purpose = "Express one grounded concern or feeling tied to this episode; do not ask for missing facts."
		elseif (tonumber(state.emittedTurns) or 0) == 1 and #lastIds > 0 then
			action, speechAct, propositionIds = "SPEAK", "ACKNOWLEDGE", lastIds
			referencesSpokenContext = true
			purpose = "Offer one modest reassurance or caring response without promising an invented outcome."
		else
			return { action = "END", reason = "concern_response_complete" }
		end
	elseif formKey == "tease_retort" then
		if turn == 1 then
			local id = NextUnused()
			if not id then return { action = "END", reason = "no_grounded_tease" } end
			action, speechAct, propositionIds = "SPEAK", "TEASE", { id }
			referencesSpokenContext = true
			purpose = "Make one light tease or wry callback to the supported interaction wording; invent no cause or incident."
		elseif (tonumber(state.emittedTurns) or 0) == 1 and #lastIds > 0 then
			action, speechAct, propositionIds = "SPEAK", "TEASE", lastIds
			referencesSpokenContext = true
			purpose = "Give one compact retort or good-natured pushback to the tease, then let it rest."
		else
			return { action = "END", reason = "tease_retort_complete" }
		end
	elseif formKey == "callback_reframing" and turn == 1 then
		local id = NextUnused()
		if not id then return { action = "END", reason = "no_logged_callback" } end
		action, speechAct, propositionIds = "SPEAK", "QUOTE_CALLBACK", { id }
		assertsNewProposition = true
		purpose = "Recall or paraphrase the logged words with correct attribution, then give them one compact present-day reframing."
	elseif formKey == "boast_challenge" and turn == 1 then
		local id = NextUnused()
		if not id then return { action = "END", reason = "no_grounded_outcome" } end
		action, speechAct, propositionIds = "SPEAK", "REPORT", { id }
		assertsNewProposition = true
		purpose = "Show modest pride in the credited outcome without claiming another crewmate's action."
	elseif formKey == "boast_challenge" and state.reactionUsed ~= true and #lastIds > 0 then
		action, speechAct, propositionIds = "SPEAK", "TEASE", lastIds
		referencesSpokenContext = true
		purpose = "Answer that pride with one light challenge or skeptical reaction; do not dispute the recorded facts."
	elseif beat:find("question", 1, true) then
		-- A non-question form may share a historical schedule template, but its
		-- semantics come from the selected form. Never let the template silently
		-- turn concern, teasing, or another form into factual Q&A.
		local id = NextUnused()
		if not id then return { action = "END", reason = "episode_complete" } end
		action = "SPEAK"
		speechAct = Normalize(episode.episodeClass) == "past_interaction" and
			"QUOTE_CALLBACK" or "REPORT"
		propositionIds = { id }
		assertsNewProposition = true
		purpose = "State one supported episode detail in the selected form; do not introduce an unplanned question."
	elseif beat:find("recall", 1, true) or beat:find("development", 1, true) then
		local id = NextUnused()
		if not id then
			if scheduleEntry.continuation == true then
				return { action = "END", reason = "no_supported_same_speaker_development" }
			elseif state.reactionUsed ~= true and #lastIds > 0 then
				action, speechAct, propositionIds = "SPEAK", "ACKNOWLEDGE", lastIds
				purpose = "Give one short human reaction to what was just recalled."
			else
				return { action = "END", reason = "episode_complete" }
			end
		else
			action = "SPEAK"
			speechAct = Normalize(episode.episodeClass) == "past_interaction" and
				"QUOTE_CALLBACK" or "REPORT"
			propositionIds = { id }
			assertsNewProposition = true
			purpose = beat:find("development", 1, true) and
				"Add the next supported part of the same episode without recapping the opener." or
				"Introduce this past episode naturally in one compact line."
		end
	else
		if state.reactionUsed == true or #lastIds == 0 then
			return { action = "END", reason = "social_moment_complete" }
		end
		action, propositionIds = "SPEAK", lastIds
		speechAct = (formKey == "tease_retort" or formKey == "boast_challenge") and
			"TEASE" or "REACTION"
		referencesSpokenContext = true
		purpose = formKey == "callback_reframing" and
			"React to the remembered wording itself without treating it as proof of another event." or
			"Give one short subjective reaction or acknowledgment that follows from the previous line."
	end

	local maxWords = ({ REPORT = 22, QUOTE_CALLBACK = 20, QUESTION = 18,
		ANSWER = 18, REACTION = 14, TEASE = 14, ACKNOWLEDGE = 12 })[speechAct] or 18
	if tonumber(scheduleEntry.maxWords) then
		maxWords = math.min(maxWords, math.max(4, math.floor(tonumber(scheduleEntry.maxWords))))
	end
	local stance = Normalize(context.toneKey)
	if stance == "" or stance == "natural" then stance = "neutral" end
	local defaultPolicy = context.speakerRole == "initiator" and "OWNER_REPORT" or "LISTENER_REACTION"
	local spokenPropositionIds = {}
	if referencesSpokenContext or speechAct == "ANSWER" or speechAct == "REACTION" or
		speechAct == "TEASE" or speechAct == "ACKNOWLEDGE"
	then
		spokenPropositionIds = ArrayCopy(lastIds)
		if #spokenPropositionIds == 0 then
			spokenPropositionIds = ArrayCopy(propositionIds)
		end
	end
	local plan = {
		speakerId = speakerId,
		formKey = formKey,
		action = action,
		speechAct = speechAct,
		propositionIds = propositionIds or {},
		propositions = assertsNewProposition and ArrayCopy(propositionIds) or {},
		questionTarget = questionTarget,
		questionIntent = questionIntent,
		stance = stance,
		epistemicPolicy = SpeakerPolicy(episode, speakerId, defaultPolicy),
		spokenPropositionIds = spokenPropositionIds,
		maxWords = maxWords,
		purpose = purpose
	}
	return plan
end

local function SelectGroundedTopicPlan(context, randomFn, requestedForm, requestedTone, topicKey)
	local participantCount = (tonumber(context.participantCount) or 2) >= 3 and 3 or 2
	if topicKey == "combat" and context.combatHasFacts ~= true then
		return nil, "no attributed combat evidence is available"
	end

	local definitions = topicKey == "ask_profile" and {
		candidates = {
			{ key = "ambient_remark", weight = 25 },
			{ key = "observation_reaction", weight = 40 },
			{ key = "quick_question", weight = 35 }
		},
		variants = {
			ambient_remark = { duo = "profile_remark_one", trio = "group_profile_reaction_three" },
			observation_reaction = { duo = "profile_reaction_two", trio = "group_profile_reaction_three" },
			quick_question = { duo = "profile_question_three", trio = "group_profile_question_four" }
		},
		directions = {
			ambient_remark = "Make one present-tense observation using only the supplied profile cue. Do not infer a backstory or past incident.",
			observation_reaction = "Notice one present-tense habit or outlook in the profile cue, then let its owner agree, disagree, or qualify it.",
			quick_question = "Ask about the present-tense habit or outlook in the profile cue. The answer may express preference or self-assessment, but not invent biography."
		}
	} or {
		candidates = {
			{ key = "observation_reaction", weight = 45 },
			{ key = "quick_question", weight = 35 },
			{ key = "boast_challenge", weight = 20 }
		},
		variants = {
			observation_reaction = { duo = "combat_reaction_two", trio = "group_combat_reaction_four" },
			quick_question = { duo = "combat_question_three", trio = "group_combat_question_four" },
			boast_challenge = { duo = "combat_boast_three", trio = "group_combat_reaction_four" }
		},
		directions = {
			observation_reaction = "Use one attributed combat fact, then react to that same fact. Do not expand the scene.",
			quick_question = "Ask one focused question about an attributed combat fact. The answer may give an opinion or feeling, but no missing event details.",
			boast_challenge = "A speaker with a confirmed personal record may make one modest boast. Others may challenge or react without changing ownership or inventing details."
		}
	}

	local requested = Forms.NormalizeFormKey(requestedForm)
	local formKey
	if requested ~= "" and requested ~= "random" then
		for _, candidate in ipairs(definitions.candidates) do
			if candidate.key == requested then formKey = requested break end
		end
		if not formKey then
			return nil, "conversation form '" .. requested .. "' is unsafe for grounded " .. topicKey .. " banter"
		end
	else
		local selected = PickWeighted(definitions.candidates, randomFn)
		formKey = selected and selected.key or nil
	end
	if not formKey then return nil, "no safe grounded conversation form is available" end

	local form = FORMS[formKey]
	local variantKey = definitions.variants[formKey][participantCount >= 3 and "trio" or "duo"]
	local template = TEMPLATES[variantKey]
	local toneKey, toneError = SelectTone(context, form, requestedTone, randomFn)
	if not toneKey then return nil, toneError end
	return {
		formKey = formKey,
		variantKey = variantKey,
		toneKey = toneKey,
		endingKey = template.endingKey or "natural_close",
		direction = definitions.directions[formKey],
		roleDirection = "Roles and personalities control delivery and reaction only; they are not evidence for biography or combat history.",
		toneDirection = TONES[toneKey] and TONES[toneKey].direction or "",
		endingDirection = ENDINGS[template.endingKey] or ENDINGS.natural_close,
		allowIntentionalRepetition = false,
		allowFinalQuestion = false,
		participantCount = participantCount,
		groundedTopicSpecific = true
	}
end

local function SelectCreaturePlan(context, randomFn, requestedForm, requestedTone)
	local participantCount = (tonumber(context.participantCount) or 2) >= 3 and 3 or 2
	local candidates = Forms.GetEligibleForms(context)
	local requested = Forms.NormalizeFormKey(requestedForm)
	local formKey
	if requested ~= "" and requested ~= "random" then
		for _, candidate in ipairs(candidates) do
			if candidate.key == requested then formKey = requested break end
		end
		if not formKey then
			return nil, "conversation form '" .. requested .. "' is unsafe for creature dialogue"
		end
	else
		local selected = PickWeighted(candidates, randomFn)
		formKey = selected and selected.key or nil
	end
	if not formKey then return nil, "no safe creature conversation form is available" end

	local variants = {
		ambient_remark = { duo = "creature_remark_one" },
		observation_reaction = {
			duo = "creature_reaction_two", trio = "group_creature_reaction_three"
		},
		quick_question = {
			duo = "creature_question_two", trio = "group_creature_question_three"
		},
		ordinary_discussion = {
			duo = "creature_discussion_three", trio = "group_creature_discussion_four"
		}
	}
	local side = participantCount >= 3 and "trio" or "duo"
	local variantKey = variants[formKey] and variants[formKey][side] or nil
	local template = variantKey and TEMPLATES[variantKey] or nil
	if not template then return nil, "selected creature form has no safe schedule variant" end
	local form = FORMS[formKey]
	local toneKey, toneError = SelectTone(context, form, requestedTone, randomFn)
	if not toneKey then return nil, toneError end
	local directions = {
		ambient_remark = "Make one self-contained practical remark about the primary creature record. Do not ask for a reply or imply a personal encounter.",
		observation_reaction = "State one grounded creature fact or practical opinion, then react to that exact point without changing species.",
		quick_question = "Ask one focused question answerable from the supplied creature facts, then give a direct answer. Do not add a callback line.",
		ordinary_discussion = "Develop one active creature fact through a compact exchange. Stop as soon as the useful reaction lands."
	}
	return {
		formKey = formKey,
		variantKey = variantKey,
		toneKey = toneKey,
		endingKey = template.endingKey or "reaction",
		direction = directions[formKey],
		roleDirection = "Roles and personalities may color diction or priorities, but they cannot supply an encounter, creature fact, or combat history.",
		toneDirection = TONES[toneKey] and TONES[toneKey].direction or "",
		endingDirection = ENDINGS[template.endingKey] or ENDINGS.reaction,
		allowIntentionalRepetition = false,
		allowFinalQuestion = false,
		participantCount = participantCount,
		creatureSpecific = true
	}
end

function Forms.SelectPlan(context, randomFn, requestedForm, requestedTone)
	context = context or {}
	randomFn = type(randomFn) == "function" and randomFn or math.random
	if Normalize(context.topicKey) == "memory" then
		return SelectMemoryPlan(context, randomFn, requestedForm, requestedTone)
	end
	if Normalize(context.topicKey) == "ask_profile" then
		return SelectGroundedTopicPlan(context, randomFn, requestedForm, requestedTone, "ask_profile")
	end
	if Normalize(context.topicKey) == "combat" then
		return SelectGroundedTopicPlan(context, randomFn, requestedForm, requestedTone, "combat")
	end
	if Normalize(context.topicKey) == "recent_history" then
		return SelectRecentHistoryPlan(context, randomFn, requestedForm, requestedTone)
	end
	if Normalize(context.topicKey) == "creatures" then
		return SelectCreaturePlan(context, randomFn, requestedForm, requestedTone)
	end
	local participantCount = (tonumber(context.participantCount) or 2) >= 3 and 3 or 2
	local requested = Forms.NormalizeFormKey(requestedForm)
	local requestedToneKey = Forms.NormalizeToneKey(requestedTone)
	local hasRequestedTone = requestedToneKey ~= "" and requestedToneKey ~= "random"
	if hasRequestedTone and not TONES[requestedToneKey] then
		return nil, "unknown conversation tone '" .. requestedToneKey .. "'"
	end
	local formKey
	if requested ~= "" and requested ~= "random" then
		local form = FORMS[requested]
		if not form then return nil, "unknown conversation form '" .. requested .. "'" end
		local weight = participantCount >= 3 and form.trioWeight or form.duoWeight
		if weight <= 0 or not TopicAllowed(form, context.topicKey) then
			return nil, "conversation form '" .. requested .. "' is unavailable for this topic or participant count"
		end
		formKey = requested
	else
		local candidates = Forms.GetEligibleForms(context)
		-- A tone-only QA override should choose among forms that can actually use
		-- that tone. Selecting first and validating afterward made commands such as
		-- --tone=earnest fail randomly whenever a joke/tease form won the roll.
		if hasRequestedTone then
			local compatible = {}
			for _, candidate in ipairs(candidates) do
				local candidateForm = FORMS[candidate.key]
				if candidateForm and AsSet(candidateForm.tones or TONE_ORDER)[requestedToneKey] then
					compatible[#compatible + 1] = candidate
				end
			end
			candidates = compatible
		end
		local selected = PickWeighted(candidates, randomFn)
		formKey = selected and selected.key or nil
	end
	if not formKey then return nil, "no compatible conversation form is available" end

	local form = FORMS[formKey]
	local variants = form.variants[participantCount >= 3 and "trio" or "duo"] or {}
	if #variants == 0 then return nil, "selected conversation form has no schedule variant" end
	local variantKey = #variants == 1 and variants[1] or variants[randomFn(1, #variants)]
	local template = TEMPLATES[variantKey]
	if not template then return nil, "selected conversation schedule is missing" end
	local toneKey, toneError = SelectTone(context, form, requestedToneKey, randomFn)
	if not toneKey then return nil, toneError end

	return {
		formKey = formKey,
		variantKey = variantKey,
		toneKey = toneKey,
		endingKey = template.endingKey or "natural_close",
		direction = form.direction,
		roleDirection = form.roleDirection,
		toneDirection = TONES[toneKey] and TONES[toneKey].direction or "",
		endingDirection = ENDINGS[template.endingKey] or ENDINGS.natural_close,
		allowIntentionalRepetition = template.allowIntentionalRepetition == true,
		allowFinalQuestion = template.allowFinalQuestion == true,
		participantCount = participantCount
	}
end

function Forms.BuildDefaultPlan(participantCount)
	local isTrio = (tonumber(participantCount) or 2) >= 3
	return {
		formKey = "ordinary_discussion",
		variantKey = isTrio and "group_discussion_six" or "discussion_five",
		toneKey = "natural",
		endingKey = "natural_close",
		direction = FORMS.ordinary_discussion.direction,
		roleDirection = FORMS.ordinary_discussion.roleDirection,
		toneDirection = "Let the stable personality and speaking style determine the delivery.",
		endingDirection = ENDINGS.natural_close,
		allowIntentionalRepetition = false,
		allowFinalQuestion = false,
		participantCount = isTrio and 3 or 2,
		legacyDefault = true
	}
end

function Forms.BuildSchedule(plan, pacingProfile)
	if type(plan) ~= "table" then return nil, "conversation plan is missing" end
	local template = TEMPLATES[plan.variantKey]
	if not template then return nil, "conversation schedule template is missing" end
	local profile = Normalize(pacingProfile)
	if profile ~= "expansive" and profile ~= "mixed" and profile ~= "snappy" then
		profile = "expansive"
	end
	local schedule = {}
	local minimumTurns = math.max(1, math.min(#template.entries,
		tonumber(MINIMUM_TURNS_BY_VARIANT[plan.variantKey]) or #template.entries))
	local previousSpeaker = nil
	local joinerSeen = false
	for index, canonical in ipairs(template.entries) do
		local entry = CopyTable(canonical)
		if type(entry.beat) == "table" then entry.beat = entry.beat[profile] or entry.beat.expansive end
		entry.kind = entry.kind or "generated"
		entry.allowQuestionHandoff = entry.beat == "memory_question"
		entry.continuation = previousSpeaker == entry.speaker
		if entry.speaker == "joiner" and not joinerSeen then
			entry.joins = true
			entry.canDeclineJoin = true
			joinerSeen = true
		end
		entry.canEndEarly = index > minimumTurns
		entry.isFinal = index == #template.entries
		schedule[index] = entry
		previousSpeaker = entry.speaker
	end
	return schedule
end

function Forms.ValidateCatalog()
	local errors = {}
	local duoWeight, trioWeight = 0, 0
	for _, formKey in ipairs(FORM_ORDER) do
		local form = FORMS[formKey]
		if not form then
			errors[#errors + 1] = "missing form " .. formKey
		else
			duoWeight = duoWeight + (tonumber(form.duoWeight) or 0)
			trioWeight = trioWeight + (tonumber(form.trioWeight) or 0)
			for side, variants in pairs(form.variants or {}) do
				local expectedParticipants = side == "trio" and 3 or 2
				for _, variantKey in ipairs(variants) do
					local template = TEMPLATES[variantKey]
					if not template then
						errors[#errors + 1] = formKey .. " references missing " .. variantKey
					elseif template.participants ~= expectedParticipants then
						errors[#errors + 1] = variantKey .. " has wrong participant count"
					elseif #template.entries < 1 or #template.entries > 8 then
						errors[#errors + 1] = variantKey .. " must contain 1-8 turns"
					end
				end
			end
		end
	end
	if duoWeight ~= 100 then errors[#errors + 1] = "neutral duo weights total " .. tostring(duoWeight) end
	if trioWeight ~= 100 then errors[#errors + 1] = "neutral trio weights total " .. tostring(trioWeight) end
	local memoryTemplates = {
		memory_remark_one = 2,
		memory_reaction_two = 2,
		memory_question_three = 2,
		memory_anecdote_four = 2,
		group_memory_reaction_four = 3,
		group_memory_question_four = 3,
		group_memory_anecdote_five = 3
	}
	for variantKey, expectedParticipants in pairs(memoryTemplates) do
		local template = TEMPLATES[variantKey]
		if not template then
			errors[#errors + 1] = "missing memory template " .. variantKey
		elseif template.participants ~= expectedParticipants then
			errors[#errors + 1] = variantKey .. " has wrong participant count"
		elseif #template.entries < 1 or #template.entries > 5 then
			errors[#errors + 1] = variantKey .. " must contain 1-5 turns"
		elseif not MINIMUM_TURNS_BY_VARIANT[variantKey] then
			errors[#errors + 1] = variantKey .. " has no minimum-turn policy"
		end
	end
	local groundedTemplates = {
		recent_remark_one = 2,
		recent_reaction_two = 2,
		recent_question_two = 2,
		recent_reframe_three = 2,
		group_recent_reaction_three = 3,
		group_recent_question_three = 3,
		group_recent_reframe_four = 3,
		profile_remark_one = 2,
		profile_reaction_two = 2,
		profile_question_three = 2,
		group_profile_reaction_three = 3,
		group_profile_question_four = 3,
		combat_reaction_two = 2,
		combat_question_three = 2,
		combat_boast_three = 2,
		group_combat_reaction_four = 3,
		group_combat_question_four = 3,
		creature_remark_one = 2,
		creature_reaction_two = 2,
		creature_question_two = 2,
		creature_discussion_three = 2,
		group_creature_reaction_three = 3,
		group_creature_question_three = 3,
		group_creature_discussion_four = 3
	}
	for variantKey, expectedParticipants in pairs(groundedTemplates) do
		local template = TEMPLATES[variantKey]
		if not template then
			errors[#errors + 1] = "missing grounded template " .. variantKey
		elseif template.participants ~= expectedParticipants then
			errors[#errors + 1] = variantKey .. " has wrong participant count"
		elseif #template.entries < 1 or #template.entries > 4 then
			errors[#errors + 1] = variantKey .. " must contain 1-4 turns"
		elseif not MINIMUM_TURNS_BY_VARIANT[variantKey] then
			errors[#errors + 1] = variantKey .. " has no minimum-turn policy"
		end
	end
	return #errors == 0, errors
end

-- Narrow read-only test/diagnostic surface. Canonical tables never leave the
-- module, so a test or external integration cannot mutate future sessions.
Forms._Test = {
	FormOrder = CopyTable(FORM_ORDER),
	ToneOrder = CopyTable(TONE_ORDER),
	Endings = CopyTable(ENDINGS),
	Templates = function() return CopyTable(TEMPLATES) end,
	MinimumTurns = CopyTable(MINIMUM_TURNS_BY_VARIANT),
	BaseForms = function() return CopyTable(FORMS) end,
	SelectTone = SelectTone,
	SelectMemoryPlan = SelectMemoryPlan,
	PlanMemoryTurn = Forms.PlanMemoryTurn
}
