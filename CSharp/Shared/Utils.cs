using Barotrauma;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Xna.Framework;

namespace AI_NPCs
{
    public static class Utils
    {
        // These are the only files that define the multiplayer room-capture
        // implementation and its shared runtime contract. Keep this list stable:
        // both peers hash the exact same relative-path/byte stream.
        private static readonly string[] VisionCaptureManifestFiles =
        {
            "Lua/AI_NPCs/VisionCapture.lua",
            "CSharp/Client/RoomOnlyScreenshot.cs",
            "CSharp/Shared/Utils.cs",
            "CSharp/RunConfig.xml"
        };

        private static uint ReadUInt32BigEndian(byte[] data, int offset)
            => ((uint)data[offset] << 24) |
               ((uint)data[offset + 1] << 16) |
               ((uint)data[offset + 2] << 8) |
               data[offset + 3];

        private static void WriteUInt32BigEndian(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        private static void WriteUInt64BigEndian(Stream stream, ulong value)
        {
            for (int shift = 56; shift >= 0; shift -= 8)
            {
                stream.WriteByte((byte)(value >> shift));
            }
        }

        /// <summary>
        /// Computes the exact four-file compatibility manifest used by the
        /// multiplayer vision broker. An empty result is a fail-closed signal.
        /// This detects missing, stale, or edited files; it is intentionally not
        /// described as remote attestation because the client owns its runtime.
        /// </summary>
        public static string ComputeVisionCaptureManifestSha256(string modRoot)
        {
            if (string.IsNullOrWhiteSpace(modRoot)) { return string.Empty; }

            try
            {
                string root = Path.GetFullPath(modRoot);
                using var manifest = new MemoryStream();
                foreach (string relativePath in VisionCaptureManifestFiles)
                {
                    string localPath = relativePath.Replace('/', Path.DirectorySeparatorChar);
                    string fullPath = Path.GetFullPath(Path.Combine(root, localPath));
                    if (!File.Exists(fullPath)) { return string.Empty; }

                    byte[] pathBytes = Encoding.UTF8.GetBytes(relativePath);
                    byte[] fileBytes = File.ReadAllBytes(fullPath);
                    WriteUInt32BigEndian(manifest, checked((uint)pathBytes.Length));
                    manifest.Write(pathBytes, 0, pathBytes.Length);
                    WriteUInt64BigEndian(manifest, checked((ulong)fileBytes.LongLength));
                    manifest.Write(fileBytes, 0, fileBytes.Length);
                }

                byte[] digest = SHA256.HashData(manifest.ToArray());
                return Convert.ToHexString(digest).ToLowerInvariant();
            }
            catch
            {
                return string.Empty;
            }
        }

        public static string BuildTTSOutputGainFilter(float gain)
        {
            if (float.IsNaN(gain) || float.IsInfinity(gain)) { gain = 1.0f; }
            gain = Math.Max(0.5f, Math.Min(8.0f, gain));

            // Amplify before encoding, then limit peaks and compensate the limiter's lookahead delay.
            string invariantGain = gain.ToString("0.0###", CultureInfo.InvariantCulture);
            return $"volume={invariantGain},alimiter=limit=0.95:level=false:latency=true";
        }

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

        /// <summary>
        /// Opens an existing directory in the operating system's file browser.
        /// The full validation happens here so Lua never constructs a shell
        /// command or passes command-line arguments.
        /// </summary>
        public static string OpenDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) { return "No directory is available."; }
            try
            {
                string fullPath = Path.GetFullPath(path);
                if (!Directory.Exists(fullPath)) { return "The directory does not exist."; }
                return ReflectionProcessRunner.OpenShellPath(fullPath, out string? error)
                    ? string.Empty
                    : string.IsNullOrWhiteSpace(error)
                        ? "The operating system could not open the directory."
                        : error;
            }
            catch (Exception ex)
            {
                return ex.GetBaseException().Message;
            }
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
                { "Finnish (Google Translate)", "fi" }
            };

            if (languageCodes.TryGetValue(languageName, out string code))
            {
                return code;
            }

            return "";
        }

        /// <summary>
        /// Decodes a base64-encoded PNG (or any binary) string and writes it to outputPath.
        /// Returns true on success; false with error message on failure.
        /// </summary>
        public static bool TryWriteBytesFromBase64(string b64, string outputPath)
        {
            if (string.IsNullOrWhiteSpace(b64))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return false;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(b64);
            }
            catch (FormatException)
            {
                return false;
            }

            try
            {
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.WriteAllBytes(outputPath, bytes);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Fully decodes an uploaded PNG and validates its bounded chunk layout.
        /// This is a transport trust boundary for multiplayer vision capture;
        /// RoomOnlyScreenshot itself remains the sole image renderer.
        /// </summary>
        public static bool IsValidPngBase64(
            string b64,
            int maxEncodedChars,
            int maxWidth,
            int maxHeight,
            int maxPixels)
        {
            if (string.IsNullOrWhiteSpace(b64) ||
                b64.Length > maxEncodedChars ||
                (b64.Length & 3) != 0)
            {
                return false;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(b64);
            }
            catch (FormatException)
            {
                return false;
            }

            byte[] signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
            if (bytes.Length < 45) { return false; }
            for (int i = 0; i < signature.Length; i++)
            {
                if (bytes[i] != signature[i]) { return false; }
            }

            int position = signature.Length;
            bool sawHeader = false;
            bool sawImageData = false;
            bool sawEnd = false;
            long imageDataBytes = 0;

            while (position + 12 <= bytes.Length)
            {
                uint rawLength = ReadUInt32BigEndian(bytes, position);
                if (rawLength > int.MaxValue) { return false; }
                int length = (int)rawLength;
                long nextPosition = (long)position + 12L + length;
                if (nextPosition > bytes.Length) { return false; }

                int typeOffset = position + 4;
                for (int i = 0; i < 4; i++)
                {
                    byte typeByte = bytes[typeOffset + i];
                    if (!((typeByte >= (byte)'A' && typeByte <= (byte)'Z') ||
                          (typeByte >= (byte)'a' && typeByte <= (byte)'z')))
                    {
                        return false;
                    }
                }

                bool isHeader = bytes[typeOffset] == (byte)'I' &&
                                bytes[typeOffset + 1] == (byte)'H' &&
                                bytes[typeOffset + 2] == (byte)'D' &&
                                bytes[typeOffset + 3] == (byte)'R';
                bool isImageData = bytes[typeOffset] == (byte)'I' &&
                                   bytes[typeOffset + 1] == (byte)'D' &&
                                   bytes[typeOffset + 2] == (byte)'A' &&
                                   bytes[typeOffset + 3] == (byte)'T';
                bool isEnd = bytes[typeOffset] == (byte)'I' &&
                             bytes[typeOffset + 1] == (byte)'E' &&
                             bytes[typeOffset + 2] == (byte)'N' &&
                             bytes[typeOffset + 3] == (byte)'D';

                if (!sawHeader)
                {
                    if (!isHeader || length != 13) { return false; }
                    uint width = ReadUInt32BigEndian(bytes, position + 8);
                    uint height = ReadUInt32BigEndian(bytes, position + 12);
                    if (width == 0 || height == 0 ||
                        width > maxWidth || height > maxHeight ||
                        (ulong)width * height > (ulong)maxPixels)
                    {
                        return false;
                    }
                    sawHeader = true;
                }
                else if (isHeader)
                {
                    return false;
                }

                if (isImageData)
                {
                    sawImageData = true;
                    imageDataBytes += length;
                }
                if (isEnd)
                {
                    if (length != 0 || nextPosition != bytes.Length)
                    {
                        return false;
                    }
                    sawEnd = true;
                    break;
                }

                position = (int)nextPosition;
            }

            return sawHeader && sawImageData && imageDataBytes > 0 && sawEnd;
        }
    }
}
