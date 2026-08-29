using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Barotrauma;
using Barotrauma.Networking;

namespace AI_NPCs
{
    static class SendOgg
    {
        public const string MSG_BOT_TTS_OGG = "BotTTSOgg";
        public const string MSG_BOT_SOUNDEFFECT_OGG = "BotSoundEffectOgg";
        public const string MSG_BOT_TTS_AUTONOMOUS_OGG = "BotTTSAutonomousOgg";
        public const string MSG_BOT_TTS_AUTONOMOUS_CANCEL = "BotTTSAutonomousCancel";

        // Sub-protocol inside the LuaCs message.
        private const byte KIND_START = 0x01;
        private const byte KIND_DATA  = 0x02;
        private const byte KIND_END   = 0x03;

        private static readonly object ConversionQueueLock = new object();
        private static readonly Queue<Action<Action>> ConversionQueue = new Queue<Action<Action>>();
        private const long MaxTTSInputBytes = 64L * 1024L * 1024L;
        private static bool conversionRunning;

        private sealed class AutonomousJob
        {
            public int SessionToken;
            public int JobToken;
            public int EstimatedDurationMilliseconds;
            public Action OnComplete;
            public int Completed;
            public int AwaitingPlaybackStart;
        }

        private sealed class AutonomousJobResult
        {
            public int Status; // 1 = playback started, -1 = failed, -2 = cancelled
            public int DurationMilliseconds;
        }

        private static readonly object AutonomousLock = new object();
        private static readonly Dictionary<int, AutonomousJob> AutonomousJobs = new Dictionary<int, AutonomousJob>();
        private static readonly Dictionary<int, AutonomousJobResult> AutonomousResults = new Dictionary<int, AutonomousJobResult>();
        private static readonly HashSet<int> CancelledAutonomousSessions = new HashSet<int>();

        private static void Schedule(Action callback, int delayMilliseconds)
        {
#if TTS_COMPILE_CHECK
            callback();
#else
            GameMain.LuaCs.Timer.Wait(_ => callback(), delayMilliseconds);
#endif
        }

        // Send a finished OGG file to all clients.
        public static void SendOggToClients(Character bot, string path, bool radio, bool speech, bool debug = true)
        {
#if TTS_COMPILE_CHECK
            return;
#else
            var clients = GameMain.Server?.ConnectedClients;
            //LuaCsLogger.LogMessage($"clients={clients.Count}");
            if (bot == null || clients == null || clients.Count == 0) return;
            byte[] ogg = System.IO.File.ReadAllBytes(path);
            ushort botId = (ushort)bot.ID;
            string message_type = speech ? MSG_BOT_TTS_OGG : MSG_BOT_SOUNDEFFECT_OGG;
            
            // START
            {
                var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(message_type);
                m.WriteByte(KIND_START);
                m.WriteUInt16(botId);
                m.WriteInt32(ogg.Length);
                m.WriteByte((byte)(radio ? 1 : 0));   // 1=radio, 0=local
                GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
            }

            // DATA (chunked)
            const int CHUNK = 900;
            for (int off = 0, seq = 0; off < ogg.Length; off += CHUNK, seq++)
            {
                int n = Math.Min(CHUNK, ogg.Length - off);
                var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(message_type);
                m.WriteByte(KIND_DATA);
                m.WriteUInt16(botId);
                m.WriteInt32(seq);
                m.WriteInt32(n);
                m.WriteBytes(ogg, off, n);
                GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
            }

            // END
            {
                var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(message_type);
                m.WriteByte(KIND_END);
                m.WriteUInt16(botId);
                GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
            }
#endif
        }

        // Retained for Lua scripts or extensions that still use the old fixed filename.
        public static void ConvertOpusToOggAndSendToClients(Character character, string saveDirectory, bool radio, bool debug, bool speech, float volume = 1.0f)
        {
            if (character == null || character.Removed)
            {
                Utils.LogError($"[TTSHelper] Invalid character.");
                return;
            }

            string characterDir = Utils.GetCharacterDirectory(saveDirectory, character);
            Directory.CreateDirectory(characterDir);
            string inputPath = Path.Combine(characterDir, "LastMessage.opus");

            ConvertAudioToOggAndSendToClients(character, inputPath, radio, debug, speech, volume);
        }

        private static bool SendAutonomousOggToClients(
            Character bot,
            string path,
            bool radio,
            int sessionToken,
            int jobToken,
            bool debug)
        {
#if TTS_COMPILE_CHECK
            return true;
#else
            var clients = GameMain.Server?.ConnectedClients;
            if (bot == null || clients == null || clients.Count == 0) { return false; }
            byte[] ogg = File.ReadAllBytes(path);
            ushort botId = (ushort)bot.ID;

            {
                var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(MSG_BOT_TTS_AUTONOMOUS_OGG);
                m.WriteByte(KIND_START);
                m.WriteUInt16(botId);
                m.WriteInt32(jobToken);
                m.WriteInt32(ogg.Length);
                m.WriteByte((byte)(radio ? 1 : 0));
                m.WriteInt32(sessionToken);
                GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
            }

            const int CHUNK = 900;
            for (int off = 0, seq = 0; off < ogg.Length; off += CHUNK, seq++)
            {
                int n = Math.Min(CHUNK, ogg.Length - off);
                var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(MSG_BOT_TTS_AUTONOMOUS_OGG);
                m.WriteByte(KIND_DATA);
                m.WriteInt32(jobToken);
                m.WriteInt32(seq);
                m.WriteInt32(n);
                m.WriteBytes(ogg, off, n);
                GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
            }

            {
                var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(MSG_BOT_TTS_AUTONOMOUS_OGG);
                m.WriteByte(KIND_END);
                m.WriteInt32(jobToken);
                GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
            }
            Utils.LogMessage($"[BOT-TTS][SV][Banter] Sent job={jobToken} session={sessionToken} bytes={ogg.Length}", debug);
            return true;
#endif
        }

        private static void SendAutonomousCancelToClients(int sessionToken)
        {
#if TTS_COMPILE_CHECK
            return;
#else
            var clients = GameMain.Server?.ConnectedClients;
            if (clients == null || clients.Count == 0) { return; }
            var m = (WriteOnlyMessage)GameMain.LuaCs.Networking.Start(MSG_BOT_TTS_AUTONOMOUS_CANCEL);
            m.WriteInt32(sessionToken);
            GameMain.LuaCs.Networking.Send(m, null, DeliveryMethod.Reliable);
#endif
        }

        public static void ConvertAudioToOggAndSendToClients(
            Character character,
            string inputPath,
            bool radio,
            bool debug,
            bool speech,
            float volume = 1.0f)
        {
            if (character == null || character.Removed)
            {
                // The HTTP response is temporary even if its character vanished before conversion.
                TryDeleteFile(inputPath);
                Utils.LogError("[TTSHelper] Invalid character.");
                return;
            }

            if (!TryStageAudioInput(inputPath, out string stagedInputPath, out string outputPath))
            {
                return;
            }

            // Serial conversion protects the shared process callbacks and keeps network sends ordered.
            EnqueueConversion(done =>
            {
                string exePath = Path.Combine(Plugin.ModDir, "Whisper", "ffmpeg");
                string gainFilter = Utils.BuildTTSOutputGainFilter(volume);
                string arguments = $"-hide_banner -nostats -loglevel info -y -i \"{stagedInputPath}\" -map 0:a:0 -vn -sn -dn -af \"{gainFilter}\" -ac 1 -ar 44100 -c:a libvorbis -q:a 3 \"{outputPath}\"";
                int errored = 0;
                int completed = 0;

                void CompleteOnce()
                {
                    if (Interlocked.Exchange(ref completed, 1) == 0) { done(); }
                }

                Utils.LogMessage($"[FFmpeg] Starting conversion:\n{arguments}", debug);
                ReflectionProcessRunner.StartProcess(
                    debug,
                    exePath,
                    arguments,
                    onExitWithCode: exitCode =>
                    {
                        try
                        {
                            TryDeleteFile(stagedInputPath);
                            bool validOutput = exitCode == 0
                                && Volatile.Read(ref errored) == 0
                                && File.Exists(outputPath)
                                && new FileInfo(outputPath).Length > 0;

                            if (!validOutput)
                            {
                                TryDeleteFile(outputPath);
                                Utils.LogError("[FFmpeg] Output file missing or invalid after conversion.");
                                return;
                            }

                            if (character == null || character.Removed)
                            {
                                TryDeleteFile(outputPath);
                                Utils.LogError("[BOT-TTS][SV] Character was removed before speech could be sent.");
                                return;
                            }

                            SendOggToClients(character, outputPath, radio, speech, debug);
                            Schedule(() => TryDeleteFile(outputPath), 2000);
                        }
                        catch (Exception ex)
                        {
                            TryDeleteFile(stagedInputPath);
                            TryDeleteFile(outputPath);
                            Utils.LogError($"[BOT-TTS][SV] Conversion or send failed: {ex.Message}");
                        }
                        finally
                        {
                            CompleteOnce();
                        }
                    },
                    onOutput: data => Utils.LogMessage($"[FFmpeg stdout] {data}", debug),
                    onError: data =>
                    {
                        if (data.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            Interlocked.Exchange(ref errored, 1);
                            Utils.LogError($"[FFmpeg stderr] {data}");
                        }
                        else
                        {
                            Utils.LogMessage($"[FFmpeg stderr] {data}", debug);
                        }
                    },
                    timeoutMilliseconds: 120000);
            });
        }

        /// <summary>
        /// Server-side autonomous TTS route. Completion is acknowledged only
        /// after a valid OGG has been sent through the reliable banter protocol.
        /// </summary>
        public static bool ConvertAudioToOggAndSendAutonomous(
            Character character,
            string inputPath,
            bool radio,
            bool debug,
            float volume,
            int sessionToken,
            int jobToken,
            int estimatedDurationMilliseconds,
            Action onComplete)
        {
            if (sessionToken <= 0 || jobToken <= 0 || character == null || character.Removed)
            {
                TryDeleteFile(inputPath);
                return false;
            }
            if (!TryStageAudioInput(inputPath, out string stagedInputPath, out string outputPath))
            {
                return false;
            }

            var job = new AutonomousJob
            {
                SessionToken = sessionToken,
                JobToken = jobToken,
                EstimatedDurationMilliseconds = Math.Max(0, estimatedDurationMilliseconds),
                OnComplete = onComplete
            };
            lock (AutonomousLock)
            {
                CancelledAutonomousSessions.Remove(sessionToken);
                AutonomousJobs[jobToken] = job;
            }

            EnqueueConversion(done =>
            {
                if (IsAutonomousSessionCancelled(sessionToken))
                {
                    TryDeleteFile(stagedInputPath);
                    TryDeleteFile(outputPath);
                    CompleteAutonomousJob(job, -2, 0);
                    done();
                    return;
                }

                string exePath = Path.Combine(Plugin.ModDir, "Whisper", "ffmpeg");
                string gainFilter = Utils.BuildTTSOutputGainFilter(volume);
                string arguments = $"-hide_banner -nostats -loglevel info -y -i \"{stagedInputPath}\" -map 0:a:0 -vn -sn -dn -af \"{gainFilter}\" -ac 1 -ar 44100 -c:a libvorbis -q:a 3 \"{outputPath}\"";
                int errored = 0;
                int completed = 0;

                void CompleteConversionOnce()
                {
                    if (Interlocked.Exchange(ref completed, 1) == 0) { done(); }
                }

                try
                {
                    Utils.LogMessage($"[FFmpeg][Banter] Starting server conversion:\n{arguments}", debug);
                    ReflectionProcessRunner.StartProcess(
                        debug,
                        exePath,
                        arguments,
                        onExitWithCode: exitCode =>
                        {
                            try
                            {
                                TryDeleteFile(stagedInputPath);
                                bool validOutput = exitCode == 0
                                    && Volatile.Read(ref errored) == 0
                                    && File.Exists(outputPath)
                                    && new FileInfo(outputPath).Length > 0;

                                if (!validOutput)
                                {
                                    TryDeleteFile(outputPath);
                                    CompleteAutonomousJob(job, -1, 0);
                                    Utils.LogError("[FFmpeg][Banter] Output file missing or invalid after conversion.");
                                    return;
                                }
                                if (IsAutonomousSessionCancelled(sessionToken) ||
                                    character == null || character.Removed)
                                {
                                    TryDeleteFile(outputPath);
                                    CompleteAutonomousJob(job, -2, 0);
                                    return;
                                }

                                // Networking and Lua callbacks belong on the game
                                // thread, while FFmpeg completion runs on a worker.
                                Schedule(() =>
                                {
                                    if (IsAutonomousSessionCancelled(sessionToken) ||
                                        character == null || character.Removed)
                                    {
                                        TryDeleteFile(outputPath);
                                        CompleteAutonomousJob(job, -2, 0);
                                        return;
                                    }
                                    Volatile.Write(ref job.AwaitingPlaybackStart, 1);
                                    bool sent = SendAutonomousOggToClients(character, outputPath,
                                        radio, sessionToken, jobToken, debug);
                                    if (!sent)
                                    {
                                        CompleteAutonomousJob(job, -1, 0);
                                    }
                                    else
                                    {
                                        // Remote playback may start after packet assembly and
                                        // sound loading. Fail cleanly if no client acknowledges
                                        // that real start rather than guessing from text length.
                                        Schedule(() =>
                                        {
                                            if (Volatile.Read(ref job.Completed) == 0)
                                            {
                                                CompleteAutonomousJob(job, -1, 0);
                                            }
                                        }, 20000);
                                    }
                                    Schedule(() => TryDeleteFile(outputPath), 2000);
                                }, 0);
                            }
                            catch (Exception ex)
                            {
                                TryDeleteFile(stagedInputPath);
                                TryDeleteFile(outputPath);
                                CompleteAutonomousJob(job, -1, 0);
                                Utils.LogError($"[BOT-TTS][SV][Banter] Conversion or send failed: {ex.Message}");
                            }
                            finally
                            {
                                CompleteConversionOnce();
                            }
                        },
                        onOutput: data => Utils.LogMessage($"[FFmpeg stdout] {data}", debug),
                        onError: data =>
                        {
                            if (data.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                Interlocked.Exchange(ref errored, 1);
                                Utils.LogError($"[FFmpeg stderr] {data}");
                            }
                            else
                            {
                                Utils.LogMessage($"[FFmpeg stderr] {data}", debug);
                            }
                        },
                        timeoutMilliseconds: 120000);
                }
                catch (Exception ex)
                {
                    TryDeleteFile(stagedInputPath);
                    TryDeleteFile(outputPath);
                    CompleteAutonomousJob(job, -1, 0);
                    Utils.LogError($"[FFmpeg][Banter] Failed to start server conversion: {ex.Message}");
                    CompleteConversionOnce();
                }
            });
            return true;
        }

        /// <summary>
        /// Accepts the first real playback-start acknowledgement from a client.
        /// The decoded Sound.DurationSeconds value is the authoritative length
        /// used by Lua to schedule the next response prompt at 70% playback.
        /// </summary>
        public static bool ReportAutonomousPlaybackStarted(
            int sessionToken, int jobToken, int durationMilliseconds)
        {
            if (sessionToken <= 0 || jobToken <= 0 ||
                durationMilliseconds <= 0 || durationMilliseconds > 600000)
            {
                return false;
            }

            AutonomousJob job;
            lock (AutonomousLock)
            {
                if (!AutonomousJobs.TryGetValue(jobToken, out job) ||
                    job.SessionToken != sessionToken ||
                    Volatile.Read(ref job.AwaitingPlaybackStart) == 0 ||
                    Volatile.Read(ref job.Completed) != 0)
                {
                    return false;
                }
            }

            CompleteAutonomousJob(job, 1, durationMilliseconds);
            return true;
        }

        public static int GetAutonomousJobStatus(int jobToken)
        {
            lock (AutonomousLock)
            {
                return AutonomousResults.TryGetValue(jobToken, out var result) ? result.Status : 0;
            }
        }

        public static int GetAutonomousJobDurationMilliseconds(int jobToken)
        {
            lock (AutonomousLock)
            {
                return AutonomousResults.TryGetValue(jobToken, out var result)
                    ? result.DurationMilliseconds : 0;
            }
        }

        public static void ForgetAutonomousJobResult(int jobToken)
        {
            lock (AutonomousLock) { AutonomousResults.Remove(jobToken); }
        }

        public static bool CancelAutonomousSpeech(int sessionToken)
        {
            if (sessionToken <= 0) { return false; }
            List<AutonomousJob> jobs = new List<AutonomousJob>();
            lock (AutonomousLock)
            {
                CancelledAutonomousSessions.Add(sessionToken);
                foreach (var job in AutonomousJobs.Values)
                {
                    if (job.SessionToken == sessionToken) { jobs.Add(job); }
                }
            }
            foreach (var job in jobs) { CompleteAutonomousJob(job, -2, 0); }
            SendAutonomousCancelToClients(sessionToken);
            return jobs.Count > 0;
        }

        public static bool CancelAllAutonomousSpeech()
        {
            HashSet<int> sessions = new HashSet<int>();
            lock (AutonomousLock)
            {
                foreach (var job in AutonomousJobs.Values) { sessions.Add(job.SessionToken); }
            }
            bool cancelled = false;
            foreach (int token in sessions)
            {
                CancelAutonomousSpeech(token);
                cancelled = true;
            }
            return cancelled;
        }

        private static bool IsAutonomousSessionCancelled(int sessionToken)
        {
            lock (AutonomousLock) { return CancelledAutonomousSessions.Contains(sessionToken); }
        }

        private static void CompleteAutonomousJob(
            AutonomousJob job, int status, int durationMilliseconds)
        {
            if (job == null || Interlocked.Exchange(ref job.Completed, 1) != 0) { return; }
            lock (AutonomousLock)
            {
                AutonomousJobs.Remove(job.JobToken);
                AutonomousResults[job.JobToken] = new AutonomousJobResult
                {
                    Status = status,
                    DurationMilliseconds = Math.Max(0, durationMilliseconds)
                };
            }

            if (job.OnComplete == null) { return; }
            try
            {
                Schedule(() =>
                {
                    try { job.OnComplete(); }
                    catch (Exception ex)
                    {
                        Utils.LogError($"[BOT-TTS][SV][Banter] Completion callback failed: {ex.Message}");
                    }
                }, 0);
            }
            catch (Exception ex)
            {
                Utils.LogError($"[BOT-TTS][SV][Banter] Could not schedule completion callback: {ex.Message}");
            }
        }

        private static bool TryStageAudioInput(string inputPath, out string stagedInputPath, out string outputPath)
        {
            stagedInputPath = string.Empty;
            outputPath = string.Empty;

            try
            {
                if (string.IsNullOrWhiteSpace(inputPath))
                {
                    Utils.LogError("[FFmpeg] Input path was empty.");
                    return false;
                }

                string fullInputPath = Path.GetFullPath(inputPath);
                string allowedRoot = Path.GetFullPath(Plugin.ModDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!fullInputPath.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    Utils.LogError("[FFmpeg] Refusing TTS input outside the mod directory.");
                    return false;
                }
                if (!File.Exists(fullInputPath))
                {
                    Utils.LogError($"[FFmpeg] Input file not found: {fullInputPath}");
                    return false;
                }
                long inputLength = new FileInfo(fullInputPath).Length;
                if (inputLength <= 0 || inputLength > MaxTTSInputBytes)
                {
                    Utils.LogError($"[FFmpeg] TTS input size is invalid: {inputLength} bytes.");
                    TryDeleteFile(fullInputPath);
                    return false;
                }

                string directory = Path.GetDirectoryName(fullInputPath) ?? Plugin.ModDir;
                Directory.CreateDirectory(directory);
                string extension = Path.GetExtension(fullInputPath);
                if (string.IsNullOrWhiteSpace(extension)) { extension = ".audio"; }
                string token = Guid.NewGuid().ToString("N");
                stagedInputPath = Path.Combine(directory, "TTSInput_" + token + extension);
                outputPath = Path.Combine(directory, "TTSOutput_" + token + ".ogg");
                File.Move(fullInputPath, stagedInputPath);
                return true;
            }
            catch (Exception ex)
            {
                Utils.LogError($"[FFmpeg] Failed to stage input audio: {ex.Message}");
                TryDeleteFile(stagedInputPath);
                return false;
            }
        }

        private static void EnqueueConversion(Action<Action> conversion)
        {
            Action<Action> next = null;
            lock (ConversionQueueLock)
            {
                ConversionQueue.Enqueue(conversion);
                if (!conversionRunning)
                {
                    conversionRunning = true;
                    next = ConversionQueue.Dequeue();
                }
            }
            if (next != null) { StartQueuedConversion(next); }
        }

        private static void StartQueuedConversion(Action<Action> conversion)
        {
            try { conversion(CompleteQueuedConversion); }
            catch (Exception ex)
            {
                Utils.LogError($"[FFmpeg] Failed to start queued conversion: {ex.Message}");
                CompleteQueuedConversion();
            }
        }

        private static void CompleteQueuedConversion()
        {
            Action<Action> next = null;
            lock (ConversionQueueLock)
            {
                if (ConversionQueue.Count > 0)
                {
                    next = ConversionQueue.Dequeue();
                }
                else
                {
                    conversionRunning = false;
                }
            }
            if (next != null) { StartQueuedConversion(next); }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) { File.Delete(path); }
            }
            catch { }
        }
    }
}
