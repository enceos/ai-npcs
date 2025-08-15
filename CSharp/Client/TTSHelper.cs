using Barotrauma;
using Barotrauma.Items;
using Barotrauma.Items.Components;
using Barotrauma.Sounds;
using Barotrauma.Networking;
using System;
using System.IO;
using System.Threading;
using Microsoft.Xna.Framework;

namespace AI_NPCs
{
    public static class TTSHelper
    {
        public static void ConvertOpusToOggAndPlayAtCharacter(Character character, string saveDirectory, bool radio, bool debug, float range, float volume = 1.0f)
        {
            if (character == null || character.Removed)
            {
                Utils.LogError($"[TTSHelper] Invalid character.");
                return;
            }

            string characterDir = Utils.GetCharacterDirectory(saveDirectory, character);
            Directory.CreateDirectory(characterDir);

            string inputPath = Path.Combine(characterDir, "LastMessage.opus");
            string outputPath = Path.Combine(characterDir, "LastMessage.ogg");
            string exePath = Path.Combine(Plugin.ModDir, "Whisper", "ffmpeg");

            if (!File.Exists(inputPath))
            {
                Utils.LogError($"[FFmpeg] Input file not found: {inputPath}");
                return;
            }

            //string arguments = $"-y -i \"{inputPath}\" -ac 1 -ar 44100 -c:a libvorbis \"{outputPath}\"";
            string arguments = $"-hide_banner -nostats -loglevel info -y -i \"{inputPath}\" -map 0:a:0 -vn -sn -dn -ac 1 -ar 44100 -c:a libvorbis -q:a 3 \"{outputPath}\"";

            new System.Threading.Thread(() =>
            {
                string output = "";
                string error = "";
                bool errored = false;

                Utils.LogMessage($"[FFmpeg] Starting conversion:\n{arguments}", debug);

                ReflectionProcessRunner.StartProcess(debug,
                    exePath,
                    arguments,
                    onExit: () =>
                    {
                        // Delete the original .opus file.
                        if (File.Exists(inputPath))
                        {
                            File.Delete(inputPath);
                        }

                        if (!errored && File.Exists(outputPath))
                        {
                            Utils.LogMessage($"[FFmpeg] Converted to: {outputPath}", debug, Color.LightGreen);
                            GameMain.LuaCs.Timer.Wait(_ =>
                            {
                                PlayOggSpeech(character, outputPath, radio, debug, range, volume);
                            }, 100);
                        }
                        else
                        {
                            Utils.LogError($"[FFmpeg] Output file missing after conversion!");
                        }
                    },
                    onOutput: data =>
                    {
                        output += data + "\n";
                        Utils.LogMessage($"[FFmpeg stdout] {data}", debug);
                    },
                    onError: data =>
                    {
                        if(data.Contains("error") || data.Contains("Error"))
                        {
                            Utils.LogError($"[FFmpeg stderr] {data}");
                            errored = true;
                        }
                        else
                        {
                            error += data + "\n";
                            Utils.LogMessage($"[FFmpeg stderr] {data}", debug);
                        }
                    }
                );
            }).Start();
        }

        const float StaticStartsAt = 0.20f;  // Fraction of range where static begins.
        const float StaticNearFrac = 0.05f;  // Amount of static when listener is near the speaking character. (0..1 of radioNoise)

        public static void PlayOggSpeech(
            Character character,
            string path,
            bool radio,
            bool debug,
            float range,
            float volume = 1.0f,
            float radioNoise = 1.0f,
            bool applyGarble = true,
            bool autoSwitchByHeadset = true
        )
        {
            if (character == null || character.Removed) { Utils.LogError("[TTSHelper] Invalid character."); return; }
            if (!File.Exists(path)) { Utils.LogError($"[TTSHelper] OGG file not found: {path}"); return; }

            try
            {
                var sound = GameMain.SoundManager.LoadSound(path, stream: false);
                if (sound == null) { Utils.LogError($"[TTSHelper] Failed to load sound: {path}"); return; }

                // Change this number and reload lua to check the static at different distances.
                float DEBUG_TEST_DIST = -1;

                GameMain.LuaCs.Timer.Wait(_ =>
                {
                    if (sound.Loading) { GameMain.LuaCs.Timer.Wait(__ => PlayOggSpeech(character, path, radio, debug, range, volume, radioNoise, applyGarble, autoSwitchByHeadset), 100); return; }

                    var pos0 = new Microsoft.Xna.Framework.Vector3(character.WorldPosition, 0f);
                    var channel = new SoundChannel(
                        sound, volume,
                        position: GameSettings.CurrentConfig.Audio.UseDirectionalVoiceChat ? pos0 : (Microsoft.Xna.Framework.Vector3?)null,
                        freqMult: 1.0f,
                        near: 0f, far: 0f,
                        category: SoundManager.SoundCategoryVoip,
                        muffle: false // Muffle makes it sound like it's under water.
                    );

                    SoundChannel radioNoiseChannel = null;
                    bool radioActive = radio;
                    if (autoSwitchByHeadset)
                    {
                        var listener = Character.Controlled;
                        radioActive = radio && HasHeadset(character) && HasHeadset(listener);
                    }
                    ReconfigureForMode(channel, ref radioNoiseChannel, character, radioActive, range);

                    if (sound.DurationSeconds is double duration)
                    {
                        float elapsed = 0f;
                        const float interval = 0.1f;
                        int tick = 0;

                        void Follow()
                        {
                            // Stops playing if the character can't speak.
                            if (character.IsDead || character.IsUnconscious || !character.CanSpeak || character.Removed || !channel.IsPlaying)
                            {
                                radioNoiseChannel?.Dispose(); radioNoiseChannel = null; sound.Dispose(); return;
                            }

                            // If the speech started as a radio communication, change it to local if headset of the speaker or listener were removed.
                            // Change it back if they put them back on.
                            if (autoSwitchByHeadset)
                            {
                                var listener = Character.Controlled;
                                bool shouldBeRadio = radio && HasHeadset(character) && HasHeadset(listener);

                                if (shouldBeRadio != radioActive)
                                {
                                    radioActive = shouldBeRadio;
                                    ReconfigureForMode(channel, ref radioNoiseChannel, character, radioActive, range);

                                    if (debug)
                                    {
                                        Utils.LogMessage($"[TTS] mode switched -> {(radioActive ? "RADIO" : "LOCAL")}", debug);
                                    }
                                }
                            }

                            // Only update position if client setting for that is turned on.
                            var pos = new Microsoft.Xna.Framework.Vector3(character.WorldPosition, 0f);
                            if (GameSettings.CurrentConfig.Audio.UseDirectionalVoiceChat)
                                channel.Position = pos;

                            // Reduce gain based on distance. Already done in GetGarbleAmount, but VOIP code also does it.
                            float gain = 1.0f;
                            if (!GameSettings.CurrentConfig.Audio.UseDirectionalVoiceChat)
                            {
                                var lp = GameMain.SoundManager.ListenerPosition;
                                float dist = Microsoft.Xna.Framework.Vector3.Distance(new Microsoft.Xna.Framework.Vector3(character.WorldPosition, 0f), lp);
                                gain = 1.0f - InverseLerp(channel.Near, channel.Far, dist);
                                gain = ClampF(gain, 0f, 1f);
                            }

                            // If it's not radio communication, get garble amount and adjust the volume.
                            // Garble takes into account obstacles.
                            if (!radioActive && applyGarble)
                            {
                                try
                                {
                                    float g = ChatMessage.GetGarbleAmount(Character.Controlled, character, range);
                                    gain *= (1f - ClampF(g, 0f, 1f));
                                }
                                catch {  }
                            }

                            // If it's radio communication, reduce voice volume and increase static volume as distance increases.
                            // Have to do this manually because we can't use Near/Far for radio, it gets blocked by ostacles.
                            float voiceGain = gain, noiseGain = 0f;
                            float rRange = 0f, edge = 0f, cutoff = 1f, rn = 0f;

                            if (radioActive)
                            {
                                var lp = GameMain.SoundManager.ListenerPosition;
                                float dist = (DEBUG_TEST_DIST >= 0f)
                                    ? DEBUG_TEST_DIST
                                    : Microsoft.Xna.Framework.Vector3.Distance(
                                        new Microsoft.Xna.Framework.Vector3(character.WorldPosition, 0f),
                                        GameMain.SoundManager.ListenerPosition);
                                rRange = (range > 0f) ? range : 35000f;
                                edge = ClampF(rRange * 0.12f, 800f, Math.Min(6000f, rRange * 0.5f));
                                cutoff = 1f - SmoothStep(rRange - edge, rRange, dist); // 1 near, 0 at/after range

                                float staticStartDist = ClampF(StaticStartsAt, 0f, 0.95f) * rRange;
                                float staticMix = SmoothStep(staticStartDist, rRange - edge, dist); // 0..1 mid→far
                                float rnMax = ClampF(radioNoise, 0f, 1f);
                                float rnMin = ClampF(StaticNearFrac, 0f, rnMax);
                                rn = LerpF(rnMin, rnMax, staticMix);

                                noiseGain = gain * rn      * cutoff;
                                voiceGain = gain * (1f-rn) * cutoff;
                            }

                            // Apply volume changes.
                            channel.Gain = volume * voiceGain;

                            if (radioActive && noiseGain > 0f)
                            {
                                if (radioNoiseChannel == null || !radioNoiseChannel.IsPlaying)
                                {
                                    radioNoiseChannel = SoundPlayer.PlaySound("radiostatic");
                                    if (radioNoiseChannel != null)
                                    {
                                        radioNoiseChannel.Category = SoundManager.SoundCategoryVoip;
                                        radioNoiseChannel.Looping  = true;
                                        radioNoiseChannel.Muffled  = false;
                                        // Have to set near/far to 0 so that it doesn't get blocked by obstacles.
                                        radioNoiseChannel.Near = 0f;
                                        radioNoiseChannel.Far  = 0f;
                                    }
                                }
                                if (radioNoiseChannel != null)
                                {
                                    radioNoiseChannel.Near = 0f;
                                    radioNoiseChannel.Far  = 0f;
                                    radioNoiseChannel.Position = GameSettings.CurrentConfig.Audio.UseDirectionalVoiceChat ? pos : (Microsoft.Xna.Framework.Vector3?)null;
                                    radioNoiseChannel.Gain = volume * noiseGain;
                                }
                            }
                            else if (radioNoiseChannel != null)
                            {
                                radioNoiseChannel.Gain = 0f;
                            }

                            // Print a debug message every 3 ticks.
                            if (debug && (++tick % 3 == 0))
                            {
                                var lp = GameMain.SoundManager.ListenerPosition;
                                float dist = (DEBUG_TEST_DIST >= 0f)
                                    ? DEBUG_TEST_DIST
                                    : Microsoft.Xna.Framework.Vector3.Distance(
                                        new Microsoft.Xna.Framework.Vector3(character.WorldPosition, 0f),
                                        GameMain.SoundManager.ListenerPosition);
                                float staticOut = (radioNoiseChannel != null) ? radioNoiseChannel.Gain : 0f;
                                Utils.LogMessage($"[TTS] mode={(radioActive ? "RAD" : "LOC")} v={channel.Gain:0.00} s={staticOut:0.00} dist={dist:0} " +
                                    (radioActive ? $"range={rRange:0} edge={edge:0} cutoff={cutoff:0.00} rn={rn:0.00}" : ""), debug);
                            }

                            elapsed += interval;
                            if (elapsed < duration) GameMain.LuaCs.Timer.Wait(__ => Follow(), (int)(interval * 1000));
                            else { radioNoiseChannel?.Dispose(); radioNoiseChannel = null; sound.Dispose(); }
                        }

                        Follow();
                    }

                    Utils.LogMessage($"[TTSHelper] Playing {path} at character.", debug);
                }, 50);
            }
            catch (Exception ex)
            {
                Utils.LogError($"[TTSHelper] Error playing OGG at character {character?.Name}: {ex.Message}");
            }
        }

        // Function for toggling between local and radio chat.
        static void ReconfigureForMode(SoundChannel ch, ref SoundChannel noiseCh, Character src, bool radioActive, float range)
        {
            if (radioActive)
            {
                // These both set to 0f makes the sound not falloff over distance or get blocked by obstacles.
                ch.Near = 0f; ch.Far = 0f;
            }
            else
            {
                ch.Near = 100f; ch.Far = range;
            }

            if (GameSettings.CurrentConfig.Audio.UseDirectionalVoiceChat)
                ch.Position = new Microsoft.Xna.Framework.Vector3(src.WorldPosition, 0f);
            else
                ch.Position = null;

            if (!radioActive && noiseCh != null) { noiseCh.Dispose(); noiseCh = null; }
        }

        // Checks if a character has a radio equipped.
        static bool HasHeadset(Character c)
        {
            try
            {
                if (c?.Inventory == null) return false;
                var item = c.Inventory.GetItemInLimbSlot(InvSlotType.Headset);
                if (item == null || item.Removed) return false;

                var wifi = item.GetComponent<WifiComponent>();
                return wifi != null && wifi.Range > 0f; // simple, fast check
            }
            catch { return false; }
        }

        // Math helper functions.
        static float ClampF(float v, float lo, float hi) { if (v < lo) return lo; if (v > hi) return hi; return v; }
        static float LerpF(float a, float b, float t)    { return a + (b - a) * t; }
        static float InverseLerp(float a, float b, float x) { if (Math.Abs(b - a) < 1e-6f) return 0f; return ClampF((x - a) / (b - a), 0f, 1f); }
        static float SmoothStep(float a, float b, float x)  { float t = InverseLerp(a, b, x); return t * t * (3f - 2f * t); }

        /*public static void ConvertOpusToOggAndPlay(string inputPath, string outputPath, bool debug, float volume = 1.0f, Vector2? position = null, float range = 1000f)
        {
            string exePath = Path.Combine(Plugin.ModDir, "Whisper", "ffmpeg");
            if (!File.Exists(inputPath))
            {
                Utils.LogError($"[FFmpeg] Input file not found: {inputPath}");
                return;
            }

            string arguments = $"-y -i \"{inputPath}\" -ac 1 -ar 44100 -c:a libvorbis \"{outputPath}\"";

            new Thread(() =>
            {
                string output = "";
                string error = "";

                Utils.LogMessage($"[FFmpeg] Starting conversion:\n{arguments}", debug);

                ReflectionProcessRunner.StartProcess(debug,
                    exePath,
                    arguments,
                    onExit: () =>
                    {
                        if (File.Exists(outputPath))
                        {
                            Utils.LogMessage($"[FFmpeg] Converted to {outputPath}", debug, Color.LightGreen);
                            // Auto-play after successful conversion
                            TTSHelper.PlayOgg(outputPath, debug, volume, position, range);
                        }
                        else
                        {
                            Utils.LogError($"[FFmpeg] Output file missing after conversion!");
                        }
                    },
                    onOutput: data =>
                    {
                        output += data + "\n";
                        Utils.LogMessage($"[ffmpeg stdout] {data}", debug);
                    },
                    onError: data =>
                    {
                        error += data + "\n";
                        Utils.LogMessage($"[ffmpeg stderr] {data}", debug);
                    }
                );
            }).Start();
        }

        public static void PlayOgg(string path, bool debug, float volume = 1.0f, Vector2? position = null, float range = 1000f)
        {
            if (!File.Exists(path))
            {
                Utils.LogError($"TTSHelper: OGG file not found: {path}");
                return;
            }

            try
            {
                var sound = GameMain.SoundManager.LoadSound(path, stream: false);
                if (sound == null)
                {
                    Utils.LogError($"TTSHelper: Failed to load sound: {path}");
                    return;
                }

                GameMain.LuaCs.Timer.Wait(_ =>
                {
                    if (!sound.Loading)
                    {
                        if (position.HasValue)
                        {
                            sound.Play(volume, range, position.Value);
                            Utils.LogMessage($"TTSHelper: Played (positional) {path}", debug);
                        }
                        else
                        {
                            sound.Play(volume);
                            Utils.LogMessage($"TTSHelper: Played {path}", debug);
                        }

                        if (sound.DurationSeconds is double seconds)
                        {
                            GameMain.LuaCs.Timer.Wait(__ =>
                            {
                                sound.Dispose();
                            }, (int)(seconds * 1000));
                        }
                    }
                    else
                    {
                        GameMain.LuaCs.Timer.Wait(__ => PlayOgg(path, debug, volume, position, range), 100);
                    }
                }, 100);
            }
            catch (Exception ex)
            {
                Utils.LogError($"TTSHelper: Error playing OGG at {path}: {ex.Message}");
            }
        }*/
    }
}
