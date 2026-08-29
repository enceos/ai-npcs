# Barotrauma AI NPCs

Source and release files for AI NPCs, a Barotrauma mod that connects human NPCs to AI chat providers.

## Version 1.6.9

This release includes the mod's Lua, C#, data, shared XML, lightweight Whisper runtime files, and third-party image-codec notices. FFmpeg and Whisper model files are not bundled.

## Installation

Use the release ZIP as the mod package. Extract it into the AI NPCs mod directory used by Barotrauma, then enable the mod from the game's mod list.

API keys are not included. Configure providers from the mod's options after installation.

## Repository layout

- `Lua/` - mod logic and provider integrations
- `CSharp/` - client, server, and shared extensions
- `Data/` and `Shared/` - mod data, localization, and orders
- `Whisper/` - local speech-to-text integration files (model files are supplied separately)
