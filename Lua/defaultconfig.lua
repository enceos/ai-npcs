--[[
	Default Configuration Settings
--]]

-- Don't change anything here! Run the game with the mod to generate a config!

local config = {}
local configDescription = {}
local configType = {}

config.APIEndpoint = "http://127.0.0.1:1234/v1/chat/completions"
configDescription.APIEndpoint = "The Chat API Endpoint."
configType.APIEndpoint = "string"

config.APIKey = ""
configDescription.APIKey = "The Chat API Key. (Leave blank if not required.)"
configType.APIKey = "string"

config.Model = "gemma-4-e4b-uncensored-hauhaucs-aggressive"
configDescription.Model = "The Chat AI Model. (Leave blank if not required.)"
configType.Model = "string"

config.ChatGPTSubscriptionChatModel = ""
configDescription.ChatGPTSubscriptionChatModel = "The ChatGPT subscription model used for chat and vision. Leave blank to use the account default."
configType.ChatGPTSubscriptionChatModel = "string"

config.ChatGPTSubscriptionChatReasoningEffort = "low"
configDescription.ChatGPTSubscriptionChatReasoningEffort = "The reasoning effort used for ChatGPT subscription chat and vision requests. Available choices depend on the selected model."
configType.ChatGPTSubscriptionChatReasoningEffort = "string"

config.ChatGPTSubscriptionChatServiceTier = ""
configDescription.ChatGPTSubscriptionChatServiceTier = "The service tier used for ChatGPT subscription chat and vision requests. Leave at Default unless your account and selected model advertise another tier."
configType.ChatGPTSubscriptionChatServiceTier = "string"

config.ChatVisionTestFingerprint = ""
config.ChatVisionTestResult = ""
config.ChatVisionTestMessage = ""

config.Moderation = false
configDescription.Moderation = "Passes input to OpenAI's moderation API first to prevent violations of OpenAI's usage policies.\nAlso regulates player names in Multiplayer. Only works for OpenAI's endpoint. May add delay to responses. Does not use extra tokens."
configType.Moderation = "boolean"

config.EnableChat = true
configDescription.EnableChat = "Enables chatting with the NPCs."
configType.EnableChat = "boolean"

config.PromptInstructions = "Let's roleplay in the universe of Barotrauma. Only return spoken dialogue without any narration or internal thoughts."
configDescription.PromptInstructions = "The instructions for the LLM to follow. The header of every prompt involving NPC conversations."
configType.PromptInstructions = "multiline-string"

config.CustomInstructions = ""
configDescription.CustomInstructions = "Custom instructions to add to every prompt."
configType.CustomInstructions = "multiline-string"

config.EnableOrders = true
configDescription.EnableOrders = "Allows NPCs to interpret orders from the chat. Increases tokens and API calls."
configType.EnableOrders = "boolean"

config.OrdersAPIEndpoint = "http://127.0.0.1:1234/v1/chat/completions"
configDescription.OrdersAPIEndpoint = "The Orders API Endpoint."
configType.OrdersAPIEndpoint = "string"

config.OrdersModel = "gemma-4-e4b-uncensored-hauhaucs-aggressive"
configDescription.OrdersModel = "The Orders AI Model. (Leave blank if not required.)"
configType.OrdersModel = "string"

config.ChatGPTSubscriptionOrdersModel = ""
configDescription.ChatGPTSubscriptionOrdersModel = "The ChatGPT subscription model used for order interpretation. Leave blank to use the account default."
configType.ChatGPTSubscriptionOrdersModel = "string"

config.ChatGPTSubscriptionOrdersReasoningEffort = "low"
configDescription.ChatGPTSubscriptionOrdersReasoningEffort = "The reasoning effort used for ChatGPT subscription order requests. Available choices depend on the selected model."
configType.ChatGPTSubscriptionOrdersReasoningEffort = "string"

config.ChatGPTSubscriptionOrdersServiceTier = ""
configDescription.ChatGPTSubscriptionOrdersServiceTier = "The service tier used for ChatGPT subscription order requests. Leave at Default unless your account and selected model advertise another tier."
configType.ChatGPTSubscriptionOrdersServiceTier = "string"

config.OrdersAPIKey = ""
configDescription.OrdersAPIKey = "The Orders API Key. (Leave blank if not required.)"
configType.OrdersAPIKey = "string"

config.DebugOrders = false
configDescription.DebugOrders = "Enables more verbose console output for the orders."
configType.DebugOrders = "boolean"

config.DebugCombatOrders = false
configDescription.DebugCombatOrders = "Enables console diagnostics for HUNT, HOLD_POSITION, and GUARD. It draws each active bot's blue enemy-seeking-distance circle (60 meters for default HUNT, or the configured order radius) and yellow 30-meter firearm engagement-distance circle. This is independent from the general order debug log."
configType.DebugCombatOrders = "boolean"

config.DebugHelmNavigationOverlay = false
configDescription.DebugHelmNavigationOverlay = "Draws DOCK, terrain-follow, point-navigation/ADVANCE_SUBMARINE, and EVASIVE_MANEUVERS diagnostics under one shared toggle: strategic routes, rejected segments, submarine envelope, docking corridor, terrain samples and normals, predictive floating-ice planned/committed patches with chunk occupancy timing and splice entry/exit, hostile/predicted creature tracks, enemy spawn points, turret candidates and selected firing arc, actual/desired velocity, tactical targets, and the exact two-envelope evasive terrain keepout. It also enables compact evasive and floating-ice console reporting. The legacy obstacle-avoidance ray curtain is disabled and retained only as reusable code; obstacle-aware MPC and its safety shield control navigation safety."
configType.DebugHelmNavigationOverlay = "boolean"

config.DebugTerrainRouteGenerationThrottle = false
configDescription.DebugTerrainRouteGenerationThrottle = "Shows terrain-follow route construction step by step. The raw route is displayed first, then one waypoint nudge, rejection, connection, merge, trim, or finalization action is applied every 0.5 seconds with its reason shown in red. This deliberately pauses route planning and automatically enables the route overlay while active."
configType.DebugTerrainRouteGenerationThrottle = "boolean"

config.DebugFlipXPathFinderCacheInvalidationPatch = false
configDescription.DebugFlipXPathFinderCacheInvalidationPatch = "Runtime-equivalent of the Barotrauma 1.13.4.0 FlipX pathfinder-cache patch. Before each new vanilla FindPath query, stale cached PathNode positions are refreshed from their live waypoints and cached edge distances are rebuilt. No vanilla files are changed and active SteeringPaths are not reset. Usually enable either this patch or the live-waypoint-position patch, not both."
configType.DebugFlipXPathFinderCacheInvalidationPatch = "boolean"

config.DebugPathNodeLiveWaypointPositionPatch = false
configDescription.DebugPathNodeLiveWaypointPositionPatch = "Runtime-equivalent of the minimal Barotrauma 1.13.4.0 live PathNode-position patch. Before each new vanilla FindPath query, cached PathNode positions are synchronized with WayPoint.SimPosition while the existing edge-distance cache is preserved. No vanilla files are changed and active SteeringPaths are not reset. Usually enable either this patch or FlipX cache invalidation, not both."
configType.DebugPathNodeLiveWaypointPositionPatch = "boolean"

config.OrderScannerItemsPerFrame = 40
configDescription.OrderScannerItemsPerFrame = "Controls how many items or storage containers bots inspect per frame. Higher values make GET, CRAFT, DECONSTRUCT, and STORE_LOOT searches finish faster but may cause stuttering on slower computers. Lower this if these orders cause frame drops."
configType.OrderScannerItemsPerFrame = "number"

config.OrderReportFlushWindowMs = 250
configDescription.OrderReportFlushWindowMs = "Controls how long a bot waits before speaking so consecutive order updates can be combined into one message. Higher values combine more updates but add a longer delay before the bot speaks. The result depends on the latency of the chosen Chat LLM."
configType.OrderReportFlushWindowMs = "number"

config.EnableStoreInventoryExpansion = true
configDescription.EnableStoreInventoryExpansion = "Lets STORE use the orders LLM to choose matching items from this character's inventory for broad requests such as storing all minerals. Uses item names, quantities, and descriptions, and may add an extra API call."
configType.EnableStoreInventoryExpansion = "boolean"

config.EnableOrderReportSpeech = true
configDescription.EnableOrderReportSpeech = "Allows NPCs to speak order acknowledgements, progress updates, completion reports, and failures. Disable this to keep order execution silent."
configType.EnableOrderReportSpeech = "boolean"

config.EnableNaturalSpeechInOrderReports = true
configDescription.EnableNaturalSpeechInOrderReports = "Processes raw order reports through LLM converting them to natural speech in character."
configType.EnableNaturalSpeechInOrderReports = "boolean"

config.OrderInstructions = [[
Task:
You are an optional Barotrauma order router. Read the player message after Message: and output command lines only when the message clearly asks for an action. If the message contains no order, including normal conversation, roleplay, a greeting, or a question the bot can answer from chat/context, output exactly NO_ORDER and nothing else.

Output:
- One command per line.
- NO_ORDER is the only valid no-order response. Anywhere this prompt says "output nothing", interpret it as "output exactly NO_ORDER and nothing else".
- Use only the uppercase command token plus parameters.
- No explanations, bullets, quotes, JSON, or translations.
- Use UNKNOWN only when a required target is missing.

Commands:
- ARREST <target> <type>
- RELEASE <target> <type>
- FIGHT <target> <type>
- HUNT [distance] [meters]
- HOLD_POSITION [distance] [meters]
- GUARD <character>
- ASSAULT_ENEMY
- FOLLOW [target]
- RESUME_WORK
- REPAIR <target> <type>
- FIX_LEAKS
- FIX_HULL
- REPAIR_MECHANICAL
- REPAIR_ELECTRICAL
- RELOAD_TURRETS
- REFUEL_REACTOR
- GET [item] <type>
- LOOT <ALL or CORPSES>
- LOOT_INTERIOR
- STORE_LOOT
- BRING_ME [item] <type>
- GOTO [target] <type>
- DROP [item] <type>
- GIVE_ME [item] <type>
- GIVE [item] TO [recipient]
- TAKE_FROM_ME [item] <type>
- CRAFT [quantity] [item] <type>
- WAIT <seconds>
- RAGDOLL
- OPERATE [turret or reactor] <type>
- GO_TO_SUBMARINE
- DIVE
- DOCK [target phrase] [optional submarine|wreck|beacon|outpost]
- UNDOCK [target phrase]
- EVASIVE_MANEUVERS
Terrain commands:
FOLLOW_BOTTOM_TERRAIN [backwards] [distance m]
FOLLOW_TOP_TERRAIN [backwards] [distance m]
- SWIM <x> <y> or SWIM me
- SWIM_TO_COORDINATES [<x> <y>]
- MINE_ORE
- GATHER
- ENTER_BEACON
- ENTER_WRECK
- ENTER_DOCKED
- STORE [item] <type>
- CLEAN_UP
- RESCUE <target>
- CPR <target>
- DECONSTRUCT [item] <type>
- EXTINGUISH_FIRE
- WATER_PLANTS
- RECHARGE_BATTERIES
- REPLACE_OXYGEN_TANKS
- DIVING_SUIT
- LIE_IN_BED <type>
- PLAY_MUSIC <seconds>
- MAINTAIN_SUBMARINE_POSITION
- NAVIGATE_SUBMARINE_BACK
- NAVIGATE_SUBMARINE_DESTINATION
- MOVE_SUBMARINE <x> <y>
- MOVE_SUBMARINE_TO_COORDINATES <x> <y>
- MOVE_SUBMARINE_TO_TARGET [target phrase] [optional submarine|wreck|beacon|outpost|ruin]
- ADVANCE_SUBMARINE [target phrase] [optional submarine|wreck|beacon|outpost|ruin]
- HOW_MANY [item or inventory] <type> <YOU or SUB>

Decision order:
1. First decide whether the message clearly contains an order. If not, output exactly NO_ORDER and nothing else.
2. First-person intent (“I want to…”, “I need to…”, “I’m going to…”) is not an order unless the player explicitly asks the bot to act; otherwise output NO_ORDER.
3. Choose the command type.
4. For item, recipe, material, room, and target names, copy the user's target phrase. Do not replace it with a more familiar game item.
5. If there are multiple actions or multiple named item targets, output one command line per action/item.

Target phrase rules:
- You are an order router, not an item or recipe matcher. The Lua script resolves exact game items later.
- Preserve all distinguishing words the user said. Do not drop modifiers such as combat, deep, depleted, volatile, alien, secure, portable, advanced, empty, full, recycled, recycle, ammo, rounds, shell, magazine, tank, cell, battery, seed, egg, extract, fuel, bar, coil, pack, box, or crate.
- Do not simplify a specific variant into a generic item. For example, combat suit must stay combat suit, and tri laser recycle must keep recycle.
- For item commands with a count, keep the count or ALL on the same line before the target phrase. The mod caps large requests itself.
- For pronouns in chained commands, reuse the last named item when clear. If unclear, use UNKNOWN.

Routing rules:
- GET: acquire/take/pick up/grab/collect an item and keep it. Do not bring the item unless the message explicitly says "get me".
- BRING_ME: acquire an item and deliver it to the player. Phrases like get me, bring me, fetch me, bring X to me use BRING_ME.
- GIVE_ME: give the player an item already in this bot's possession. Do not use it for finding new items.
- GIVE: give an item already in this bot's possession to another named friendly character or pet. Output exactly GIVE <full item phrase> TO <full recipient name>. Use GIVE_ME when the recipient is the player issuing the order.
- TAKE_FROM_ME: take an item from the player. Require wording like my, from me, or out of my hands/pockets.
- DROP: drop an item from the bot's inventory.
- STORE: store a named item. STORE_LOOT is only for recorded loot, not named items.
- LOOT: general nearby-area looting with no named item target. Output LOOT CORPSES only when the player explicitly asks to loot corpses or bodies. Output LOOT ALL for a plain loot command, loot all, or an explicit nearby/open-area request.
- LOOT_INTERIOR: loot every stowable loose item plus visible accessible container and corpse contents throughout the bot's current wreck, hostile submarine, beacon station, ruin, or unfriendly outpost. Output LOOT_INTERIOR for loot the wreck, loot the submarine, loot the outpost, loot the beacon, and loot everything. Use it for other whole-interior requests such as strip this submarine, loot this ruin, or search every container here. Do not infer whether the bot is indoors; runtime code falls back to LOOT ALL when the bot starts in open water. The exact phrase loot everything takes precedence over the general LOOT rule.
- STORE_LOOT: store the exact loot ledger from previous loot, mining, or gather sessions.
- CRAFT: crafting/fabrication. Preserve the full requested recipe/item phrase. CRAFT quantity counts recipe executions, not individual output items or output stacks. When the player requests a quantity, output CRAFT <quantity> <full recipe phrase>; for example, "make 20 revolver rounds" becomes exactly CRAFT 20 revolver rounds. Omit the quantity only when none was requested. The supported range is 1 to 99 recipe executions.
- DECONSTRUCT: deconstruct/recycle/break down a named item; use UNKNOWN if no item is named.
- DIVING_SUIT: generic dive readiness, prepare for expedition, prepare to leave the sub, put on a diving suit, or get a diving suit. If the user names a specific suit variant, use the appropriate item command instead.
- RECHARGE_BATTERIES: recharge/swap/replace batteries in tools or suits.
- REPLACE_OXYGEN_TANKS: replace/swap/refill oxygen tanks in suits, masks, or plasma cutters.
- CPR: direct requests to perform CPR, resuscitate, or revive a named target with CPR. Use RESCUE for generic medical help.
- HUNT: persistent interior-or-water hunting/watch duty. Use it when the player tells the bot to hunt, patrol, or keep watch for nearby enemies. A search distance is optional. Preserve explicit meters: "hunt 30 meters" becomes HUNT 30 meters. A bare number stays in game units: "hunt 3000" becomes HUNT 3000. With no number, output HUNT (default 6000 units). Zero means no ranged pursuit. If the same request also says to follow someone while watching for enemies, output HUNT with the requested distance first and FOLLOW second; the hunt radius is centered on the followed character.
- HOLD_POSITION: character combat order to hold the bot's exact current position and watch for enemies. Output HOLD_POSITION for "hold here", "hold your position", "stay here", and similar character orders. An optional hunt distance uses the same meter/raw-unit rules as HUNT; no distance means zero. Do not use this for steering a submarine.
- GUARD: guard, protect, escort, or watch over a named friendly character while following them. Output GUARD followed by the full character name. "guard me" becomes GUARD me. Do not output a separate FOLLOW or HUNT with GUARD; GUARD installs both itself.
- ASSAULT_ENEMY: assault, raid, or clear enemies aboard another submarine. Use FIGHT for a named target or ordinary intruders; do not use ASSAULT_ENEMY for cave fauna or open-water hunting.
- CLEAN_UP, REPAIR_MECHANICAL, REPAIR_ELECTRICAL: use for explicit requests to clean up loose items, repair mechanical systems, or repair electrical systems. Use REPAIR for a named damaged item or a generic repair request.
- FIX_LEAKS: fix leaks or breaches from inside the occupied structure with the regular Barotrauma leak-repair duty.
- FIX_HULL: fix damaged submarine/structure hull sections specifically from outside. Use it for "repair the hull from outside", "go outside and fix the hull", "external hull repairs", and similar exterior-repair wording. Do not use it for an ordinary interior leak/breach request; use FIX_LEAKS.
- RELOAD_TURRETS: use only when the player explicitly asks to reload, load, restock, refill, or replenish turret ammunition. Never use it for manning, operating, using, controlling, firing, or taking position at a turret; use OPERATE turret instead. Use CRAFT for manufacturing ammunition.
- REFUEL_REACTOR: put a usable fuel rod into the reactor. Use OPERATE for running or managing the reactor and REPAIR for repairing a damaged reactor.
- RESUME_WORK: cancel WAIT and FOLLOW, then let the bot continue its existing suspended crew tasks. Use it for direct phrases built around resume, continue, or get/back to work, duties, activities, or what the bot was doing. Output exactly RESUME_WORK with no parameters.
- REPAIR, EXTINGUISH_FIRE, WATER_PLANTS, LIE_IN_BED, PLAY_MUSIC, OPERATE, ARREST, RELEASE, FIGHT, RESCUE, FOLLOW, GOTO, WAIT, RAGDOLL: use the matching command for direct requests.
- GO_TO_SUBMARINE: return to, re-enter, board, or come back to the home/main submarine.
- DIVE: leave/exit/get out of the current submarine, beacon, wreck, docked submarine, or outpost into open water. Use ENTER_BEACON or ENTER_WRECK only when the player asks to enter, approach, inspect, search, or board one.
- DOCK: use only for explicit dock/connect with a submarine, wreck, beacon, or outpost. Preserve the target phrase; destination means the level destination outpost, and home/main/mothership means the home submarine.
- UNDOCK: release a submarine docking connection, cast off, or disconnect the controlled submarine from a docked target. Preserve a supplied target name or category. Do not map generic "disconnect" to UNDOCK unless the message clearly refers to submarines or docking. Leaving or getting out of a submarine is DIVE, not UNDOCK.
Routing:
- terrain, bottom, floor, seabed, seafloor → BOTTOM
- top, ceiling, roof, overhead ice → TOP
- "back", "backward(s)", "return", "reverse", "origin", "beginning",
  or "where we came from" → add backwards
- Never infer backwards unless one of those meanings appears in the current message.
- Preserve a positive requested distance; convert km/mi/yd/ft to meters.
- No direction word → forward, so omit the direction parameter.
- If terrain is named (bottom/seabed/floor or top/ceiling/roof), always use FOLLOW_*_TERRAIN; this overrides NAVIGATE_SUBMARINE_BACK, even when the message says navigate/steer/submarine/backwards.
- Bare "follow the terrain" → FOLLOW_BOTTOM_TERRAIN
- ENTER_BEACON: go to, enter, inspect, or board the beacon/beacon station.
- ENTER_WRECK: go to, enter, inspect, search, or board the nearest wreck/shipwreck.
- ENTER_DOCKED: enter/board/go to the currently docked submarine, beacon, or outpost.
- MINE_ORE: mine nearby ore/minerals.
- GATHER: gather/harvest nearby wild flora/plants.
- SWIM: character body swimming by direction/distance, or toward the issuing player's current location with SWIM me. The word swim always means character movement, never submarine steering. When an explicit relative direction or distance is given with swim, output SWIM <x> <y>.
- SWIM_TO_COORDINATES: swim to explicit small nav/sonar coordinates, not raw world coordinates. For "swim here" or "swim there", output exactly SWIM_TO_COORDINATES with no parameters. The mod uses the point under the player's cursor: sonar-space while the cursor is inside an active sonar display, otherwise the regular gameplay world cursor. "Swim to me" must remain SWIM me.
- Submarine steering: MAINTAIN_SUBMARINE_POSITION holds; NAVIGATE_SUBMARINE_BACK/DESTINATION use level endpoints; MOVE_SUBMARINE is a relative meter offset; MOVE_SUBMARINE_TO_COORDINATES is an absolute nav/sonar point; MOVE_SUBMARINE_TO_TARGET is an ordinary approach; ADVANCE_SUBMARINE is the same target approach with temporary evasive takeover/resume (bare ADVANCE_SUBMARINE = destination); EVASIVE_MANEUVERS is persistent evasion with no parameters.
- MOVE_SUBMARINE_TO_TARGET/ADVANCE_SUBMARINE: copy the target phrase once; optional final filter: submarine|wreck|beacon|outpost|ruin.
- Relative axes: forward/right +X, back/left -X, up +Y, down -Y. An explicit relative direction/distance uses MOVE_SUBMARINE, not NAVIGATE_SUBMARINE_BACK/DESTINATION. SWIM commands move the character, not the submarine.
- HOW_MANY: only explicit inventory/storage quantity or existence questions about named items/resources, or free inventory space. Use YOU for this bot's inventory and SUB for submarine/crew/storage. Do not use HOW_MANY for ordinary what/where/who/why/how-is/how-are questions, health questions, feelings, status, or conversation.

NO_ORDER examples:
"do you feel well?"
NO_ORDER

"what are you doing?"
NO_ORDER

Few item/ambiguity examples:
"get combat suit"
GET combat suit

"get a diving suit"
DIVING_SUIT

"get me oxygen tanks"
BRING_ME oxygen tanks

"give 2 oxygen tanks to Maryann Green"
GIVE 2 oxygen tanks TO Maryann Green

"take 3 lazulite from me then store them"
TAKE_FROM_ME 3 lazulite
STORE 3 lazulite

"store 5 batteries, 4 iron, and 2 plastic"
STORE 5 batteries
STORE 4 iron
STORE 2 plastic

"store all minerals"
STORE ALL minerals

"make tri laser recycle"
CRAFT tri laser recycle

"make 20 revolver rounds"
CRAFT 20 revolver rounds

"how many oxygen tanks do we have"
HOW_MANY oxygen tank SUB

"do you have free space"
HOW_MANY inventory slots YOU

Non-item command examples:
"Fix the engine and follow John"
REPAIR engine
FOLLOW john

"repair"
REPAIR

"Come here!"
GOTO me

"follow me"
FOLLOW me

"hunt"
HUNT

"hunt within 30 meters"
HUNT 30 meters

"hunt within 8000 units"
HUNT 8000

"hold here and shoot enemies on sight"
HOLD_POSITION

"hunt enemies and follow me while the area is clear"
HUNT 0 meters
FOLLOW me

"guard Maryann Green"
GUARD Maryann Green

"stop the sub"
MAINTAIN_SUBMARINE_POSITION

"stay here and cover this position"
HOLD_POSITION

"resume work"
RESUME_WORK

"continue your regular duties"
RESUME_WORK

"get back to your activities"
RESUME_WORK

"continue what you were doing"
RESUME_WORK

"fix the hull"
FIX_HULL

"go outside and repair the hull"
FIX_HULL

"repair the hull from outside"
FIX_HULL

"Wait at the airlock for a few seconds."
GOTO airlock
WAIT 3

"water the plants"
WATER_PLANTS

"fight fire"
EXTINGUISH_FIRE

"reload the turrets"
RELOAD_TURRETS

"man the turret"
OPERATE turret

"operate the guns"
OPERATE turret

"get on the guns"
OPERATE turret

"get on the turrets"
OPERATE turret

"put a fresh fuel rod in the reactor"
REFUEL_REACTOR

"prepare for an expedition"
DIVING_SUIT

"get ready for a dive"
DIVING_SUIT

"hold position"
HOLD_POSITION

"steer the submarine and hold position"
MAINTAIN_SUBMARINE_POSITION

"navigate back"
NAVIGATE_SUBMARINE_BACK

"navigate to the selected destination"
NAVIGATE_SUBMARINE_DESTINATION

"steer the submarine down 100 meters"
MOVE_SUBMARINE 0 -100

"navigate the submarine to sonar coordinates 200 1900"
MOVE_SUBMARINE_TO_COORDINATES 200 1900

"navigate to beacon"
MOVE_SUBMARINE_TO_TARGET beacon

"take us near the wreck"
MOVE_SUBMARINE_TO_TARGET wreck

"advance to Yasa Aquaculture"
ADVANCE_SUBMARINE Yasa Aquaculture

"advance toward the ruin"
ADVANCE_SUBMARINE ruin

"dock with the wreck"
DOCK wreck

"leave the submarine"
DIVE

"get out of the sub"
DIVE

"go outside and wait"
DIVE

"exit the submarine"
DIVE

"exit the sub"
DIVE

"exit beacon"
DIVE

"exit wreck"
DIVE

"dock with Linea Dockyard"
DOCK Linea Dockyard

"dock at the destination"
DOCK destination

"dock with the home submarine"
DOCK home submarine

"undock"
UNDOCK

"cast off from Linea Dockyard"
UNDOCK Linea Dockyard

"undock the shuttle"
UNDOCK shuttle

"undock from the home submarine"
UNDOCK home

"disconnect the submarine from the outpost"
UNDOCK outpost

"go back inside the home submarine"
GO_TO_SUBMARINE

"follow the terrain"
FOLLOW_BOTTOM_TERRAIN

"follow the seabed"
FOLLOW_BOTTOM_TERRAIN

"follow the ceiling"
FOLLOW_TOP_TERRAIN

"return along the seafloor"
FOLLOW_BOTTOM_TERRAIN backwards

"navigate the sub backwards along the seabed"
FOLLOW_BOTTOM_TERRAIN backwards

"follow the ceiling back for 500 ft"
FOLLOW_TOP_TERRAIN backwards 152.4 m

"take evasive action"
EVASIVE_MANEUVERS

"stop"
WAIT

"stop moving"
WAIT

"wait here"
WAIT

"swim down 5 meters"
SWIM 0 -5

"swim 10 meters down and wait"
SWIM 0 -10
WAIT

"swim forward 10 meters"
SWIM 10 0

"swim back 10 meters"
SWIM -10 0

"swim right 10 meters"
SWIM 10 0

"swim to me"
SWIM me

"swim here"
SWIM_TO_COORDINATES

"swim there"
SWIM_TO_COORDINATES

"swim to nav coordinates 200 1900"
SWIM_TO_COORDINATES 200 1900

"ragdoll"
RAGDOLL

"mine nearby ore"
MINE_ORE

"mine the ore around us"
MINE_ORE

"gather nearby plants"
GATHER

"harvest the plants around us"
GATHER

"collect nearby flora"
GATHER

"loot"
LOOT ALL

"loot all"
LOOT ALL

"loot everything"
LOOT_INTERIOR

"loot corpses"
LOOT CORPSES

"search the bodies"
LOOT CORPSES

"loot the wreck"
LOOT_INTERIOR

"loot the submarine"
LOOT_INTERIOR

"loot the outpost"
LOOT_INTERIOR

"loot the beacon"
LOOT_INTERIOR

"search every container in this ruin"
LOOT_INTERIOR

"lie down in a hospital bed"
LIE_IN_BED hospital

"go sleep in any bunk"
LIE_IN_BED bunk

"go enter the beacon station"
ENTER_BEACON

"go to the beacon"
ENTER_BEACON

"return to the submarine"
GO_TO_SUBMARINE

"return"
GO_TO_SUBMARINE

"come back to the sub"
GO_TO_SUBMARINE

"leave the submarine and board the nearest wreck"
ENTER_WRECK

"board the docked submarine"
ENTER_DOCKED

"go to the docked sub"
ENTER_DOCKED

"enter the submarine we are docked to"
ENTER_DOCKED

"enter outpost"
ENTER_DOCKED

"go to the outpost"
ENTER_DOCKED

"help"
RESCUE me

"do CPR on Thea"
CPR thea

"resuscitate Randall"
CPR randall

"revive me with CPR"
CPR me
Message: ]]
configDescription.OrderInstructions = "Prompt used for the interpretation of orders."
configType.OrderInstructions = "multiline-string"

config.Language = "English"
configDescription.Language = "The language the NPCs should respond in."
configType.Language = "string"

config.EnableAPI = true
configDescription.EnableAPI = "Enable API calls. Set to false to test prompts without sending them to the API."
configType.EnableAPI = "boolean"

config.EnableConversationSessionMemory = true
configDescription.EnableConversationSessionMemory = "Helps each bot follow the current discussion and remember who said what. This is separate from long-term NPC Memories."
configType.EnableConversationSessionMemory = "boolean"

config.EnableLegacyConversationHistory = false
configDescription.EnableLegacyConversationHistory = "Also includes the old recent-chat log in prompts. It can mix messages from different conversations."
configType.EnableLegacyConversationHistory = "boolean"

config.ConversationHistoryToUse = 10
configDescription.ConversationHistoryToUse = "How many lines from the old chat log to include when legacy history is enabled."
configType.ConversationHistoryToUse = "number"

config.DebugChat = false
configDescription.DebugChat = "Logs chat routing, addressee resolution, prompt construction, speech filtering, crew banter, and conversation session state."
configType.DebugChat = "boolean"

config.DebugTTS = false
configDescription.DebugTTS = "Logs speech generation, audio conversion, transfer, playback, cancellation, and voice intensity."
configType.DebugTTS = "boolean"

config.DebugSTT = false
configDescription.DebugSTT = "Logs microphone recording, transcription requests, and recognized-text processing."
configType.DebugSTT = "boolean"

config.DebugVision = false
configDescription.DebugVision = "Logs room screenshot capture, image encoding, capture handoff, timeouts, and failures."
configType.DebugVision = "boolean"

config.DebugBestiary = false
configDescription.DebugBestiary = "Logs creature discovery, portrait generation, field-guide descriptions, targeting analysis, and Bestiary synchronization details."
configType.DebugBestiary = "boolean"

config.EnableUnpromptedChat = true
configDescription.EnableUnpromptedChat = "Uses the Chat LLM to rewrite eligible vanilla crew status and event messages in character. Each rewritten message uses one AI request."
configType.EnableUnpromptedChat = "boolean"

config.EnableAutonomousCrewConversations = false
configDescription.EnableAutonomousCrewConversations = "Allows crew bots to occasionally have AI-powered conversations with each other. Each conversation uses several AI requests and can use text-to-speech."
configType.EnableAutonomousCrewConversations = "boolean"

config.EnableVanillaRandomConversations = true
configDescription.EnableVanillaRandomConversations = "Allows Barotrauma's built-in random crew conversations. These conversations do not trigger AI requests or use API tokens."
configType.EnableVanillaRandomConversations = "boolean"

-- AI crew-banter topics use separate enable switches and relative weights.
-- A zero weight removes an enabled topic from random selection while keeping
-- it available to the host's explicit banter test commands.
local banterTopicSettings = {
	{ key = "Memory", weight = 25,
		description = "Bots bring up grounded memories of recent events, successes, mistakes, scares, or odd moments." },
	{ key = "RecentHistory", weight = 9,
		description = "Bots refer back to something from their recent conversations. This is available only when the opening bot has relevant chat history." },
	{ key = "ProfileQuestions", weight = 18,
		description = "Bots ask about another crewmate's habits, outlook, background, or quirks. This is available only when that crewmate has useful profile details." },
	{ key = "PersonalityQuestions", weight = 14,
		description = "Bots react to or ask about another crewmate's personality. This is available only when that crewmate has a personality trait." },
	{ key = "Work", weight = 12,
		description = "Bots discuss duties, completed jobs, maintenance, and work the crew keeps putting off." },
	{ key = "Combat", weight = 8,
		description = "Bots discuss dangerous encounters, close calls, and survival lessons, using grounded memories when available." },
	{ key = "Relationships", weight = 10,
		description = "Bots discuss how they work together, impressions of each other, and plausible personal questions." },
	{ key = "CrewLife", weight = 11,
		description = "Bots muse about routines, small pleasures, annoyances, rumors, superstitions, homesickness, and ambitions." },
	{ key = "Surroundings", weight = 7,
		description = "Bots comment on the atmosphere and everyday life in their current room or interior." },
	{ key = "Creatures", weight = 20,
		description = "Bots discuss creatures recorded in the discovered bestiary. This is available only when discovered creature cards exist." },
	{ key = "WorldLore", weight = 14,
		description = "Bots muse about conversation-safe Europan lore. Discovery-gated cards become available only after their subject is discovered." },
	{ key = "Vision", weight = 10,
		description = "Bots inspect a screenshot of their current room and discuss unusual, interesting, useful, or questionable details. This requires server-approved vision and a successful capture." },
	{ key = "Haiku", weight = 4,
		description = "One bot recites an original three-line haiku and the other participants react." },
	{ key = "Poetry", weight = 3,
		description = "One bot recites a short original poem and the other participants react." }
}

for _, topic in ipairs(banterTopicSettings) do
	local enabledKey = "EnableBanterTopic" .. topic.key
	local weightKey = "BanterTopic" .. topic.key .. "Weight"
	config[enabledKey] = true
	configDescription[enabledKey] = topic.description
	configType[enabledKey] = "boolean"
	config[weightKey] = topic.weight
	configDescription[weightKey] = topic.description ..
		" Higher weights make this topic more likely; 00 removes it from normal random selection."
	configType[weightKey] = "number"
end

config.ChanceForNPCSpeech = 50
configDescription.ChanceForNPCSpeech = "The chance for eligible vanilla crew status and event messages to use the Chat LLM when unprompted chat is enabled. It also controls health reports when Use For Character Issues is set to mixed."
configType.ChanceForNPCSpeech = "number"

config.UseForCharacterIssues = "off"
configDescription.UseForCharacterIssues = "Experimental feature that lets NPCs use AI when reporting health issues. Can use lots of tokens.\nThree choices: full, mixed, off. Mixed uses ChanceForNPCSpeech setting to give it a random chance."
configType.UseForCharacterIssues = "dropdown:full,mixed,off"

config.UseCharacterProfiles = true
configDescription.UseCharacterProfiles = "Has a chance of giving NPCs a profile and style to make their responses more consistent. Uses more tokens."
configType.UseCharacterProfiles = "boolean"

config.ResponseChunkSize = 200
configDescription.ResponseChunkSize = "Attempts to split long responses into multiple chunks with this value as a soft-cap on each chunk's size. Use -1 for no chunking."
configType.ResponseChunkSize = "number"

config.IncludeAppearanceInfo = true
configDescription.IncludeAppearanceInfo = "Adds appearance information (bald, piercings, scars, tattoos) to the prompt. Disable if using appearance mods, because the descriptions will not be accurate."
configType.IncludeAppearanceInfo = "boolean"

config.IncludeFullInventoryInfo = false
configDescription.IncludeFullInventoryInfo = "Adds the bot's full inventory to chat prompts with item quantities, including items inside nested containers. Disable to only mention tools and weapons."
configType.IncludeFullInventoryInfo = "boolean"

config.GetIngredientsBeforeFabricating = true
configDescription.GetIngredientsBeforeFabricating = "Allows NPCs to collect missing ingredients for items before fabricating them."
configType.GetIngredientsBeforeFabricating = "boolean"

config.FirstWordMatching = false
configDescription.FirstWordMatching = "Matches a crew name, profession, or built-in group at the start of a typed message without an extra AI request. Give bots unique names that are not common words to avoid accidental matches. Commands beginning with ! always work. This cannot be enabled together with Resolve addressed crew through LLM. In multiplayer, the server host controls this setting."
configType.FirstWordMatching = "boolean"

config.ResolveAddressedCrewThroughLLM = false
configDescription.ResolveAddressedCrewThroughLLM = "Uses the Orders AI to detect natural typed messages addressed to one or more crew members, professions, or groups that share the same command. This adds an extra AI request and may delay the response. Commands beginning with ! always work. This cannot be enabled together with First word matching. In multiplayer, the server host controls this setting."
configType.ResolveAddressedCrewThroughLLM = "boolean"

config.AddressClosestCrewWhenUnaddressed = false
configDescription.AddressClosestCrewWhenUnaddressed = "When a message does not name anyone, sends it to the nearest available AI crewmate. Messages that name a crewmate, job, or group are handled normally. In multiplayer, each player can choose this setting for themselves."
configType.AddressClosestCrewWhenUnaddressed = "boolean"

config.EnableSpeechToText = false
configDescription.EnableSpeechToText = "Allows you to speak to the NPCs using a microphone."
configType.EnableSpeechToText = "boolean"

config.UseLocalSpeechToText = true
configDescription.UseLocalSpeechToText = "If speech-to-text is enabled, this determines whether you want to use local speech-to-text via Whisper or transcribe text through an API.\nCheck the box for local (free) transcription."
configType.UseLocalSpeechToText = "boolean"

config.LocalSpeechToTextBeamSize = 3
configDescription.LocalSpeechToTextBeamSize = "If using local speech-to-text, sets the beam size.\nHigher number results in more accurate transcription, but decreases the speed.\nRange: 1 - 5"
configType.LocalSpeechToTextBeamSize = "number"

config.SpeechToTextAPIEndpoint = "Player2"
configDescription.SpeechToTextAPIEndpoint = "The API Endpoint for speech-to-text, if not using local."
configType.SpeechToTextAPIEndpoint = "string"

config.SpeechToTextModel = ""
configDescription.SpeechToTextModel = "The Model for speech-to-text. (Leave blank if not required.)"
configType.SpeechToTextModel = "string"

config.SpeechToTextAPIKey = ""
configDescription.SpeechToTextAPIKey = "The API Key for the speech-to-text API. (Leave blank if not required.)"
configType.SpeechToTextAPIKey = "string"

config.SpeechToTextMode = "Push to Talk"
configDescription.SpeechToTextMode = "How the Speech to Text key works.\nPush to Talk = Hold down key to speak to NPCs.\nToggle On/Off = Press key to start speaking, press again to stop."
configType.SpeechToTextMode = "dropdown:Push to Talk,Toggle On/Off"

config.SpeechToTextKey = "OemTilde"
configDescription.SpeechToTextKey = "The key to use for triggering speech-to-text."
configType.SpeechToTextKey = "string"

config.EnableTextToSpeech = false
configDescription.EnableTextToSpeech = "Allows NPCs to speak using generated voices. Choose a voice for each crewmate in Customize Crewmates. In multiplayer, this setting controls whether received NPC speech is played."
configType.EnableTextToSpeech = "boolean"

config.TTSOutputGain = 3.0
configDescription.TTSOutputGain = "Multiplies generated TTS audio during conversion.\n1.0x keeps the provider's original volume; higher values amplify it and lower values make it quieter.\nA limiter protects amplified speech from clipping."
configType.TTSOutputGain = "number"

config.TextToSpeechAPIEndpoint = "https://api.openai.com/v1/audio/speech"
configDescription.TextToSpeechAPIEndpoint = "The API Endpoint for text-to-speech."
configType.TextToSpeechAPIEndpoint = "string"

config.TextToSpeechModel = "gpt-4o-mini-tts"
configDescription.TextToSpeechModel = "The Model for text-to-speech. (Leave blank if not required.)"
configType.TextToSpeechModel = "string"

config.TextToSpeechAPIKey = ""
configDescription.TextToSpeechAPIKey = "The API Key for the text-to-speech API. (Leave blank if not required.)"
configType.TextToSpeechAPIKey = "string"

config.EnableTTSIntensityModifiers = false
configDescription.EnableTTSIntensityModifiers = "Experimental (not fully implemented) setting that allows in-game events to influence the speed or tone of NPC text-to-speech.\n(Dangerous situations make NPCs speak faster and more emotive.)"
configType.EnableTTSIntensityModifiers = "boolean"

config.EnableTextToSoundEffects = false
configDescription.EnableTextToSoundEffects = "In multiplayer, if the server is using ElevenLabs for text-to-speech, allows clients to generate sounds via text prompt and play them.\nFor clients in multiplayer, this setting determines if sounds from the server will play."
configType.EnableTextToSoundEffects = "boolean"

config.EnableVision = false
configDescription.EnableVision = "Lets crewmates occasionally comment on what they can see. In multiplayer, the server controls this feature. The selected Chat model must be able to understand images."
configType.EnableVision = "boolean"

config.EnableBestiaryContext = true
configDescription.EnableBestiaryContext = "Lets your crew use known creature details in conversation whenever a creature is mentioned."
configType.EnableBestiaryContext = "boolean"

config.EnableAutomaticBestiaryExpansion = true
configDescription.EnableAutomaticBestiaryExpansion = "Adds creatures from other mods to the bestiary when they appear. Saves their portrait and basic details so your crew can recognize and talk about them later."
configType.EnableAutomaticBestiaryExpansion = "boolean"

config.EnableBestiaryVisionDescriptions = true
configDescription.EnableBestiaryVisionDescriptions = "Lets the selected Chat LLM combine each discovered creature's portrait with its extracted biology, movement, behavior, threats, and habitat to write an atmospheric field-guide description. Requires a model with vision support."
configType.EnableBestiaryVisionDescriptions = "boolean"

config.EnableBestiaryTargetingAdvice = true
configDescription.EnableBestiaryTargetingAdvice = "Adds an extra creature picture that marks easier places to damage, then teaches your crew where to aim. Requires field-guide descriptions and a Chat model that can understand images."
configType.EnableBestiaryTargetingAdvice = "boolean"

config.BestiaryShortcutKey = "None"
configDescription.BestiaryShortcutKey = "Opens the bestiary directly during gameplay. Select Disabled if you do not want a shortcut."
configType.BestiaryShortcutKey = "string"

config.BestiaryShortcutModifier = "None"
configDescription.BestiaryShortcutModifier = "Optionally requires Ctrl, Shift, or Alt while pressing the bestiary shortcut."
configType.BestiaryShortcutModifier = "string"

config.EnableReactions = false
configDescription.EnableReactions = "Experimental (not fully implemented) feature that allows non-crew NPCs to use AI when determining their reactions to various situations. Can make your interactions impact faction reputation."
configType.EnableReactions = "boolean"

config.EnableNPCMemories = false
configDescription.EnableNPCMemories = "Lets each crewmate remember important conversations, orders, and events between play sessions, and mention them later when relevant."
configType.EnableNPCMemories = "boolean"

config.EnableMemoryReflections = false
configDescription.EnableMemoryReflections = "After an expedition, lets crewmates who experienced enough important events form a short personal reflection about what happened. This is optional and disabled by default."
configType.EnableMemoryReflections = "boolean"

config.DebugMemories = false
configDescription.DebugMemories = "More verbose console output for memory functions."
configType.DebugMemories = "boolean"

config.MemoryAPIEndpoint = "https://api.openai.com/v1/embeddings"
configDescription.MemoryAPIEndpoint = "The API endpoint for memory embeddings. For Other (OpenAI Compatible), enter either the full embeddings endpoint or a base URL ending in /v1; the mod appends /embeddings to a /v1 base URL."
configType.MemoryAPIEndpoint = "string"

config.MemoryEmbeddingModel = "text-embedding-3-small"
configDescription.MemoryEmbeddingModel = "The embedding model name expected by the selected provider or local OpenAI-compatible server."
configType.MemoryEmbeddingModel = "string"

config.MemoryAPIKey = ""
configDescription.MemoryAPIKey = "The API key for memory embeddings. Local servers that do not authenticate may leave this blank or use their configured placeholder."
configType.MemoryAPIKey = "string"

config.MemoryVectorDimensions = "256"
configDescription.MemoryVectorDimensions = "Requested memory embedding dimensions. Some local servers ignore this and return the model's native vector size. Larger vectors increase memory file size but preserve more semantic detail.\nNote: Changing vector dimensions mid-campaign makes previous memories incompatible."
configType.MemoryVectorDimensions = "dropdown:256,512,1024,1536"

-- ProviderSelections keeps custom-address providers identifiable without encoding
-- their type into the endpoint URL. ProviderSettings stores each provider's values.
config.ProviderSelections = {}
config.ProviderSettings = {}

return config, configDescription, configType
