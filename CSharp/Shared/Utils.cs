using Barotrauma;
using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;

namespace AI_NPCs
{
    public static class Utils
    {
        public static string GetCharacterDirectory(string saveDirectory, Character character)
        {
            string identifier = character.Info.GetIdentifierUsingOriginalName().ToString();
            string originalName = character.Info.OriginalName;
            return Path.Combine(saveDirectory, $"{identifier} - {originalName}");
        }

        public static void LogMessage(string msg, bool debug = false, Color? color = null)
        {
            Color finalColor = color ?? Color.Green;
            if (debug) DebugConsole.NewMessage(msg, finalColor);
        }

        public static void LogError(string msg)
        {
            DebugConsole.NewMessage(msg, Color.Red);
        }

        public static string GetLanguageCode(string languageName)
        {   
            var languageCodes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Brazilian Portuguese", "pt" }, // Whisper treats all Portuguese as "pt".
                { "Castilian Spanish", "es" }, // Same code as Latin American Spanish.
                { "Latinamerican Spanish", "es" }, // Both map to "es".
                { "English", "en" },
                { "French", "fr" },
                { "German", "de" },
                { "Japanese", "ja" },
                { "Korean", "ko" },
                { "Polish", "pl" },
                { "Russian", "ru" },
                { "Simplified Chinese", "zh" },
                { "Traditional Chinese", "zh" }, // Whisper doesn't distinguish script.
                { "Turkish", "tr" },
                { "Finnish", "fi" }
            };

            if (languageCodes.TryGetValue(languageName, out string code))
            {
                return code;
            }

            return "";
        }
    }
}