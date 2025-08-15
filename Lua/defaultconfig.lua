--[[
	Default Configuration Settings
--]]

-- Don't change anything here! Run the game with the mod to generate a config!

local config = {}
local configDescription = {}
local configType = {}

config.APIEndpoint = "https://api.openai.com/v1/chat/completions"
configDescription.APIEndpoint = "The Chat API Endpoint."
configType.APIEndpoint = "string"

config.UseAPIKey = true
configDescription.UseAPIKey = "Determines whether an API key is required. Turn off for local models that do not require a key."
configType.UseAPIKey = "boolean"

config.APIKey = ""
configDescription.APIKey = "The Chat API Key."
configType.APIKey = "string"

config.Model = "gpt-4o-mini"
configDescription.Model = "The Chat AI Model."
configType.Model = "string"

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

config.OrdersAPIEndpoint = "https://api.openai.com/v1/chat/completions"
configDescription.OrdersAPIEndpoint = "The Orders API Endpoint."
configType.OrdersAPIEndpoint = "string"

config.OrdersModel = "gpt-4o-mini"
configDescription.OrdersModel = "The Orders AI Model."
configType.OrdersModel = "string"

config.OrdersAPIKey = ""
configDescription.OrdersAPIKey = "The Orders API Key."
configType.OrdersAPIKey = "string"

config.DebugOrders = false
configDescription.DebugOrders = "Enables more verbose console output for the orders."
configType.DebugOrders = "boolean"

config.OrderInstructions = [[Task:
Analyze the message and identify actions from these predefined types:
- FIGHT <target> <type>
- FOLLOW [target]
- REPAIR <target> <type>
- GET [item] <type>
- GOTO [target] <type>
- DROP [item] <type>
- GIVE_ME [item] <type>
- TAKE_FROM_ME [item] <type>
- CRAFT [item] <type>
- WAIT <seconds>
- OPERATE [turret or reactor] <type>
- GO_TO_SUBMARINE
- STORE [item] <type>
- RESCUE <target>
- DECONSTRUCT
- EXTINGUISH_FIRE
- PLAY_MUSIC <seconds>

Guidelines:
1. Format: Respond with the exact action followed by its parameter (if any). Use uppercase. Required parameters are in [ ], optional ones in < >.
   - Unknown parameters -> UNKNOWN
   - E.g., "Fix it" -> REPAIR UNKNOWN
2. Multiple Actions: For multiple actions or parameters, output each step on a new line.
3. Unknown or Complex Actions:
   - Break unknown actions into one or more predefined actions (e.g., "Bring me X" -> GET X, GIVE_ME X).
   - For requests giving (GIVE_ME) multiple items, retrieve (GET) each item before executing GIVE_ME.
   - For getting or taking items, use TAKE_FROM_ME if me/my is specified (e.g. "Take my X" or "Get my X" or "Get X from me" -> TAKE_FROM_ME X).
4. Ignore: Ignore temporal cues (e.g., "quickly") and casual phrases (e.g., "please").
5. Clarify Ambiguity: If unclear, replace references like "it" or "that" with UNKNOWN.

Examples:
- "bring me an SMG, 2 shotguns, and an assault rifle and then take my revolver and go to the command room"
  GET smg
  GET shotgun
  GET shotgun
  GET rifle assault
  GIVE_ME smg
  GIVE_ME shotgun
  GIVE_ME shotgun
  GIVE_ME rifle assault
  TAKE_FROM_ME revolver
  GOTO command

- "Fix the engine and follow John"
  REPAIR engine
  FOLLOW john

- "Come here!"
  GOTO me
  
- "follow me"
  FOLLOW me
  
- "Wait at the airlock for a few seconds."
  GOTO airlock
  WAIT 3

- "help"
  RESCUE me
  
- "wait here"
  GOTO me
  WAIT

Message: ]]
configDescription.OrderInstructions = "Prompt used for the interpretation of orders."
configType.OrderInstructions = "multiline-string"

config.Language = "English"
configDescription.Language = "The language the AI should respond with."
configType.Language = "string"

config.EnableAPI = true
configDescription.EnableAPI = "Enable API calls. Set to false to test prompts without sending them to the API."
configType.EnableAPI = "boolean"

config.ConversationHistoryToUse = 10
configDescription.ConversationHistoryToUse = "The amount of chat history to use in API calls. Higher number uses more tokens, but gives more 'memory' to the NPCs."
configType.ConversationHistoryToUse = "number"

--config.SessionTokenCap = -1
--configDescription.SessionTokenCap = "A soft-cap on the max amount of tokens to use per session. Use -1 for unlimited. Actual token usage might exceed this cap slightly."
--configType.SessionTokenCap = "number"

config.DebugMode = false
configDescription.DebugMode = "Enables more verbose console output."
configType.DebugMode = "boolean"

config.EnableUnpromptedChat = true
configDescription.EnableUnpromptedChat = "Allows NPCs to initiate AI messages."
configType.EnableUnpromptedChat = "boolean"

config.ChanceForNPCSpeach = 50
configDescription.ChanceForNPCSpeach = "The chance for NPCs to initiate AI messages if EnableUnpromptedChat is turned on. Higher number uses more tokens."
configType.ChanceForNPCSpeach = "number"

config.UseForCharacterIssues = "off"
configDescription.UseForCharacterIssues = "Experimental feature that lets NPCs use AI when reporting health issues. Can use lots of tokens.\nThree choices: full, mixed, off. Mixed uses ChanceForNPCSpeach setting to give it a random chance."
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

config.GetIngredientsBeforeFabricating = false
configDescription.GetIngredientsBeforeFabricating = "Experimental (not fully tested) setting that allows NPCs to collect ingredients for items before fabricating them."
configType.GetIngredientsBeforeFabricating = "boolean"

config.UsePrefixInSingleplayer = true
configDescription.UsePrefixInSingleplayer = "Experimental (not fully implemented) setting that lets you turn off the ! prefix for AI commands in singleplayer."
configType.UsePrefixInSingleplayer = "boolean"

config.EnableNPCMemories = false
configDescription.EnableNPCMemories = "Experimental (not fully implemented) setting that allows NPCs to store and recall memories."
configType.EnableNPCMemories = "boolean"

config.DebugMemories = false
configDescription.DebugMemories = "More verbose console output for memory functions."
configType.DebugMemories = "boolean"

config.MemoryAPIEndpoint = "https://api.openai.com/v1/embeddings"
configDescription.MemoryAPIEndpoint = "The API Endpoint for memory embeddings.\nNote:OpenRouter does not offer embedding models at this time. This system has only been tested with OpenAI."
configType.MemoryAPIEndpoint = "string"

config.MemoryEmbeddingModel = "text-embedding-3-small"
configDescription.MemoryEmbeddingModel = "The Model for memory embeddings."
configType.MemoryEmbeddingModel = "string"

config.MemoryAPIKey = ""
configDescription.MemoryAPIKey = "The API Key for memory embeddings. Leave blank if no key required."
configType.MemoryAPIKey = "string"

config.MemoryVectorDimensions = "256"
configDescription.MemoryVectorDimensions = "Dimensions of vector retrieved for the memory embedding. Larger number greatly increases the file size of memories, but helps preserve semantic meaning.\nNote: Changing this setting mid-campaign will make previous memories invalid!"
configType.MemoryVectorDimensions = "dropdown:256,512,1024,1536"

config.EnableSpeechToText = false
configDescription.EnableSpeechToText = "Experimental setting that allows you to speak to the NPCs."
configType.EnableSpeechToText = "boolean"

config.UseLocalSpeechToText = true
configDescription.UseLocalSpeechToText = "If speech-to-text is enabled, this determines whether you want to use local speech-to-text via Whisper or transcribe text through an API.\nCheck the box for local (free) transcription."
configType.UseLocalSpeechToText = "boolean"

config.SpeechToTextMode = "Push to Talk"
configDescription.SpeechToTextMode = "How the Speech to Text key works.\nPush to Talk = Hold down key to speak to NPCs.\nToggle On/Off = Press key to start speaking, press again to stop."
configType.SpeechToTextMode = "dropdown:Push to Talk,Toggle On/Off"

config.SpeechToTextKey = "V"
configDescription.SpeechToTextKey = "The key to use for triggering speech-to-text. Examples: V, F2, 3"
configType.SpeechToTextKey = "string"

config.LocalSpeechToTextBeamSize = 3
configDescription.LocalSpeechToTextBeamSize = "If using local speech-to-text, sets the beam size.\nHigher number results in more accurate transcription, but decreases the speed.\nRange: 1 - 5"
configType.LocalSpeechToTextBeamSize = "number"

config.SpeechToTextAPIEndpoint = "https://api.openai.com/v1/audio/transcriptions"
configDescription.SpeechToTextAPIEndpoint = "The API Endpoint for speech-to-text, if not using local."
configType.SpeechToTextAPIEndpoint = "string"

config.SpeechToTextModel = "gpt-4o-mini-transcribe"
configDescription.SpeechToTextModel = "The Model for speech-to-text."
configType.SpeechToTextModel = "string"

config.SpeechToTextAPIKey = ""
configDescription.SpeechToTextAPIKey = "The API Key for the speech-to-text API. Leave blank if no key required."
configType.SpeechToTextAPIKey = "string"

config.EnableTextToSpeech = false
configDescription.EnableTextToSpeech = "Experimental (not fully implemented) setting that allows NPCs speak with AI voice API. Singleplayer only."
configType.EnableTextToSpeech = "boolean"

config.TextToSpeechAPIEndpoint = "https://api.openai.com/v1/audio/speech"
configDescription.TextToSpeechAPIEndpoint = "The API Endpoint for text-to-speech."
configType.TextToSpeechAPIEndpoint = "string"

config.TextToSpeechModel = "gpt-4o-mini-tts"
configDescription.TextToSpeechModel = "The Model for text-to-speech."
configType.TextToSpeechModel = "string"

config.TextToSpeechAPIKey = ""
configDescription.TextToSpeechAPIKey = "The API Key for the text-to-speech API. Leave blank if no key required."
configType.TextToSpeechAPIKey = "string"

return config, configDescription, configType