using Barotrauma;
using Barotrauma.Items;
using Barotrauma.Items.Components;
using Barotrauma.Sounds;
using Barotrauma.Networking;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Xna.Framework;

namespace AI_NPCs
{
    public static class TTSHelper
    {
        private static readonly object ConversionQueueLock = new object();
        private static readonly Queue<Action<Action>> ConversionQueue = new Queue<Action<Action>>();
        private const long MaxTTSInputBytes = 64L * 1024L * 1024L;
        private static bool conversionRunning;

        // Autonomous banter uses a separate tracked lifecycle. The ordinary
        // fire-and-forget methods below remain unchanged for compatibility.
        private sealed class AutonomousJob
        {
            public int SessionToken;
            public int JobToken;
            public Action OnComplete;
            public int Completed;
        }

        private sealed class AutonomousJobResult
        {
            public int Status; // 1 = playback started, -1 = failed, -2 = cancelled
            public int DurationMilliseconds;
        }

        private sealed class AutonomousPlayback
        {
            public int SessionToken;
            public int JobToken;
            public Character Character;
            public string Path;
            public bool Radio;
            public bool Debug;
            public Action<bool, int> OnStarted;
            public SoundChannel Channel;
        }

        private static readonly object AutonomousLock = new object();
        private static readonly Dictionary<int, AutonomousJob> AutonomousJobs = new Dictionary<int, AutonomousJob>();
        private static readonly Dictionary<int, AutonomousJobResult> AutonomousResults = new Dictionary<int, AutonomousJobResult>();
        private static readonly Dictionary<int, Queue<AutonomousPlayback>> AutonomousPlaybackQueues = new Dictionary<int, Queue<AutonomousPlayback>>();
        private static readonly Dictionary<int, AutonomousPlayback> AutonomousActivePlayback = new Dictionary<int, AutonomousPlayback>();
        private static readonly HashSet<int> CancelledAutonomousSessions = new HashSet<int>();

        private static void Schedule(Action callback, int delayMilliseconds)
        {
#if TTS_COMPILE_CHECK
            // The compile-check reference assemblies do not contain LuaCsForBarotrauma's
            // injected GameMain.LuaCs member. Tests only need type/syntax validation.
            callback();
#else
            GameMain.LuaCs.Timer.Wait(_ => callback(), delayMilliseconds);
#endif
        }

        // Retained for Lua scripts or extensions that still use the old fixed filename.
        public static void ConvertOpusToOggAndPlayAtCharacter(Character character, string saveDirectory, bool radio, bool debug, float volume = 1.0f)
        {
            if (character == null || character.Removed)
            {
                Utils.LogError($"[TTSHelper] Invalid character.");
                return;
            }

            string characterDir = Utils.GetCharacterDirectory(saveDirectory, character);
            Directory.CreateDirectory(characterDir);
            string inputPath = Path.Combine(characterDir, "LastMessage.opus");

            ConvertAudioToOggAndPlayAtCharacter(character, inputPath, radio, debug, volume);
        }

        public static void ConvertAudioToOggAndPlayAtCharacter(
            Character character,
            string inputPath,
            bool radio,
            bool debug,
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

            // One FFmpeg job at a time avoids callback and file races while requests remain asynchronous.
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

                            Utils.LogMessage($"[FFmpeg] Converted to: {outputPath}", debug, Color.LightGreen);
                            Schedule(() =>
                            {
                                if (character == null || character.Removed)
                                {
                                    TryDeleteFile(outputPath);
                                    return;
                                }

                                // Output gain is already baked into the OGG; runtime gain remains available for spatial attenuation.
                                PlayOggSpeech(character, outputPath, radio, debug, true, 1.0f);
                            }, 100);
                        }
                        catch (Exception ex)
                        {
                            TryDeleteFile(stagedInputPath);
                            TryDeleteFile(outputPath);
                            Utils.LogError($"[FFmpeg] Conversion completion failed: {ex.Message}");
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
        /// Converts one autonomous-banter clip and acknowledges Lua only when
        /// the clip has actually begun playing. sessionToken cancels every clip
        /// in the exchange; jobToken identifies this one completion result.
        /// </summary>
        public static bool ConvertAudioToOggAndPlayAutonomous(
            Character character,
            string inputPath,
            bool radio,
            bool debug,
            float volume,
            int sessionToken,
            int jobToken,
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
                OnComplete = onComplete
            };
            lock (AutonomousLock)
            {
                // Session tokens are monotonically allocated by Lua. Registering
                // a new job is the only place that may clear a stale token.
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
                    Utils.LogMessage($"[FFmpeg][Banter] Starting conversion:\n{arguments}", debug);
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

                                QueueAutonomousOggSpeechInternal(
                                    character, outputPath, radio, debug,
                                    sessionToken, jobToken,
                                    (started, durationMilliseconds) =>
                                    {
                                        CompleteAutonomousJob(job,
                                            started ? 1 :
                                                (IsAutonomousSessionCancelled(sessionToken) ? -2 : -1),
                                            durationMilliseconds);
                                    });
                            }
                            catch (Exception ex)
                            {
                                TryDeleteFile(stagedInputPath);
                                TryDeleteFile(outputPath);
                                CompleteAutonomousJob(job, -1, 0);
                                Utils.LogError($"[FFmpeg][Banter] Conversion completion failed: {ex.Message}");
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
                    Utils.LogError($"[FFmpeg][Banter] Failed to start conversion: {ex.Message}");
                    CompleteConversionOnce();
                }
            });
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
            List<string> pendingPaths = new List<string>();
            AutonomousPlayback active = null;
            bool found = false;

            lock (AutonomousLock)
            {
                CancelledAutonomousSessions.Add(sessionToken);
                foreach (var job in AutonomousJobs.Values)
                {
                    if (job.SessionToken == sessionToken) { jobs.Add(job); found = true; }
                }
                if (AutonomousPlaybackQueues.TryGetValue(sessionToken, out var queue))
                {
                    while (queue.Count > 0) { pendingPaths.Add(queue.Dequeue().Path); }
                    AutonomousPlaybackQueues.Remove(sessionToken);
                    found = true;
                }
                if (AutonomousActivePlayback.TryGetValue(sessionToken, out active))
                {
                    found = true;
                }
            }

            foreach (string path in pendingPaths) { TryDeleteFile(path); }
            foreach (var job in jobs) { CompleteAutonomousJob(job, -2, 0); }
            if (active?.Channel != null)
            {
                try { active.Channel.Gain = 0f; active.Channel.Dispose(); } catch { }
            }
            return found;
        }

        public static bool CancelAllAutonomousSpeech()
        {
            HashSet<int> sessions = new HashSet<int>();
            lock (AutonomousLock)
            {
                foreach (var job in AutonomousJobs.Values) { sessions.Add(job.SessionToken); }
                foreach (int token in AutonomousPlaybackQueues.Keys) { sessions.Add(token); }
                foreach (int token in AutonomousActivePlayback.Keys) { sessions.Add(token); }
            }
            bool cancelled = false;
            foreach (int token in sessions)
            {
                cancelled = CancelAutonomousSpeech(token) || cancelled;
            }
            return cancelled;
        }

        // Used by the multiplayer receiver. Reliable packets are serialized by
        // session here as a second line of defence against slow client loading.
        public static void QueueAutonomousOggSpeech(
            Character character,
            string path,
            bool radio,
            bool debug,
            int sessionToken,
            int jobToken,
            Action<bool, int> onStarted = null)
        {
            QueueAutonomousOggSpeechInternal(character, path, radio, debug,
                sessionToken, jobToken, onStarted);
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
                // Lua callbacks must run on the game thread, never the FFmpeg worker.
                Schedule(() =>
                {
                    try { job.OnComplete(); }
                    catch (Exception ex)
                    {
                        Utils.LogError($"[TTSHelper][Banter] Completion callback failed: {ex.Message}");
                    }
                }, 0);
            }
            catch (Exception ex)
            {
                Utils.LogError($"[TTSHelper][Banter] Could not schedule completion callback: {ex.Message}");
            }
        }

        private static void QueueAutonomousOggSpeechInternal(
            Character character,
            string path,
            bool radio,
            bool debug,
            int sessionToken,
            int jobToken,
            Action<bool, int> onStarted)
        {
            if (sessionToken <= 0 || character == null || character.Removed ||
                IsAutonomousSessionCancelled(sessionToken))
            {
                TryDeleteFile(path);
                onStarted?.Invoke(false, 0);
                return;
            }

            var entry = new AutonomousPlayback
            {
                SessionToken = sessionToken,
                JobToken = jobToken,
                Character = character,
                Path = path,
                Radio = radio,
                Debug = debug,
                OnStarted = onStarted
            };
            bool startNow = false;
            lock (AutonomousLock)
            {
                if (!AutonomousPlaybackQueues.TryGetValue(sessionToken, out var queue))
                {
                    queue = new Queue<AutonomousPlayback>();
                    AutonomousPlaybackQueues[sessionToken] = queue;
                }
                queue.Enqueue(entry);
                if (!AutonomousActivePlayback.ContainsKey(sessionToken))
                {
                    AutonomousActivePlayback[sessionToken] = queue.Dequeue();
                    startNow = true;
                }
            }
            if (startNow) { StartAutonomousPlayback(entry); }
        }

        private static void StartAutonomousPlayback(AutonomousPlayback entry)
        {
            // FFmpeg exits on a worker thread. Sound loading, channel creation,
            // and any Lua completion callback must be marshalled to game time.
            Schedule(() =>
            {
                PlayOggSpeechCore(
                    entry.Character, entry.Path, entry.Radio, entry.Debug, true, 1.0f,
                    1.0f, true, true,
                    () => !IsAutonomousSessionCancelled(entry.SessionToken),
                    channel => entry.Channel = channel,
                    (started, durationMilliseconds) =>
                    {
                        try { entry.OnStarted?.Invoke(started, durationMilliseconds); }
                        catch (Exception ex)
                        {
                            Utils.LogError($"[TTSHelper][Banter] Start callback failed: {ex.Message}");
                        }
                    },
                    () => FinishAutonomousPlayback(entry));
            }, 0);
        }

        private static void FinishAutonomousPlayback(AutonomousPlayback entry)
        {
            AutonomousPlayback next = null;
            lock (AutonomousLock)
            {
                if (AutonomousActivePlayback.TryGetValue(entry.SessionToken, out var active) &&
                    ReferenceEquals(active, entry))
                {
                    AutonomousActivePlayback.Remove(entry.SessionToken);
                }
                entry.Channel = null;

                if (!CancelledAutonomousSessions.Contains(entry.SessionToken) &&
                    AutonomousPlaybackQueues.TryGetValue(entry.SessionToken, out var queue) &&
                    queue.Count > 0)
                {
                    next = queue.Dequeue();
                    AutonomousActivePlayback[entry.SessionToken] = next;
                }
                if (AutonomousPlaybackQueues.TryGetValue(entry.SessionToken, out var remaining) &&
                    remaining.Count == 0)
                {
                    AutonomousPlaybackQueues.Remove(entry.SessionToken);
                }
            }
            if (next != null) { StartAutonomousPlayback(next); }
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

                // Moving immediately isolates this response from later writes to a legacy path.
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

        const float StaticStartsAt = 0.20f;  // Fraction of range where static begins.
        const float StaticNearFrac = 0.05f;  // Amount of static when listener is near the speaking character. (0..1 of radioNoise)

        public static void PlayOggSpeech(
            Character character,
            string path,
            bool radio,
            bool debug,
            bool fromServer,
            float volume = 1.0f,
            float radioNoise = 1.0f,
            bool applyGarble = true,
            bool autoSwitchByHeadset = true
        )
        {
            PlayOggSpeechCore(character, path, radio, debug, fromServer, volume,
                radioNoise, applyGarble, autoSwitchByHeadset,
                null, null, null, null);
        }

        private static void PlayOggSpeechCore(
            Character character,
            string path,
            bool radio,
            bool debug,
            bool fromServer,
            float volume,
            float radioNoise,
            bool applyGarble,
            bool autoSwitchByHeadset,
            Func<bool> isCurrent,
            Action<SoundChannel> onChannel,
            Action<bool, int> onStarted,
            Action onEnded
        )
        {
            int startReported = 0;
            int endReported = 0;
            void ReportStarted(bool started, int durationMilliseconds)
            {
                if (Interlocked.Exchange(ref startReported, 1) == 0)
                {
                    try { onStarted?.Invoke(started, durationMilliseconds); } catch { }
                }
            }
            void ReportEnded()
            {
                if (Interlocked.Exchange(ref endReported, 1) == 0)
                {
                    try { onEnded?.Invoke(); } catch { }
                }
            }
            bool Current()
            {
                try { return isCurrent == null || isCurrent(); }
                catch { return false; }
            }

            if (character == null || character.Removed)
            {
                if (fromServer) { TryDeleteFile(path); }
                Utils.LogError("[TTSHelper] Invalid character.");
                ReportStarted(false, 0);
                ReportEnded();
                return;
            }
            if (!File.Exists(path))
            {
                Utils.LogError($"[TTSHelper] OGG file not found: {path}");
                ReportStarted(false, 0);
                ReportEnded();
                return;
            }
            if (!Current())
            {
                if (fromServer) { TryDeleteFile(path); }
                ReportStarted(false, 0);
                ReportEnded();
                return;
            }

            try
            {
                var sound = GameMain.SoundManager.LoadSound(path, stream: false);
                if (sound == null)
                {
                    if (fromServer) { TryDeleteFile(path); }
                    Utils.LogError($"[TTSHelper] Failed to load sound: {path}");
                    ReportStarted(false, 0);
                    ReportEnded();
                    return;
                }

                // Change this number and reload lua to test the static at different distances.
                float DEBUG_TEST_DIST = -1;

                void BeginWhenLoaded()
                {
                    if (sound.Loading)
                    {
                        if (!Current())
                        {
                            try { sound.Dispose(); } catch { }
                            if (fromServer) { TryDeleteFile(path); }
                            ReportStarted(false, 0);
                            ReportEnded();
                            return;
                        }
                        Schedule(BeginWhenLoaded, 100);
                        return;
                    }

                    if (!Current())
                    {
                        try { sound.Dispose(); } catch { }
                        if (fromServer) { TryDeleteFile(path); }
                        ReportStarted(false, 0);
                        ReportEnded();
                        return;
                    }

                    var pos0 = new Microsoft.Xna.Framework.Vector3(character.WorldPosition, 0f);
                    var channel = new SoundChannel(
                        sound, volume,
                        position: GameSettings.CurrentConfig.Audio.UseDirectionalVoiceChat ? pos0 : (Microsoft.Xna.Framework.Vector3?)null,
                        freqMult: 1.0f,
                        near: 0f, far: 0f,
                        category: SoundManager.SoundCategoryVoip,
                        muffle: false // Muffle makes it sound like it's under water.
                    );
                    try { onChannel?.Invoke(channel); } catch { }

                    SoundChannel radioNoiseChannel = null;

                    float localRange = GetLocalVoipRange();
                    float radioRange = GetHeadsetRange(character);
                    bool radioActive = radio;
                    if (autoSwitchByHeadset)
                    {
                        var listener = Character.Controlled;
                        radioActive = radio && HasHeadset(character) && HasHeadset(listener);
                    }

                    float activeRange = radioActive ? radioRange : localRange;

                    ReconfigureForMode(channel, ref radioNoiseChannel, character, radioActive, activeRange);

                    int cleaned = 0;
                    void Cleanup()
                    {
                        if (Interlocked.Exchange(ref cleaned, 1) != 0) { return; }
                        try { channel.Dispose(); } catch { }
                        try { radioNoiseChannel?.Dispose(); } catch {}
                        radioNoiseChannel = null;
                        try { sound.Dispose(); } catch {}

                        if(fromServer)
                        {
                            // Delete temporary speech after its sound handle has been released.
                            Schedule(() =>
                            {
                                try
                                {
                                    if (File.Exists(path)) File.Delete(path);
                                }
                                catch { /* ignore */ }
                            }, 200);
                        }
                        ReportEnded();
                    }

                    if (sound.DurationSeconds is double duration)
                    {
                        ReportStarted(true, Math.Max(1, (int)Math.Ceiling(duration * 1000.0)));
                        float elapsed = 0f;
                        const float interval = 0.1f;
                        int tick = 0;

                        void Follow()
                        {
                            // Stops playing if the character can't speak.
                            if (!Current() || character.IsDead || character.IsUnconscious ||
                                !character.CanSpeak || character.Removed || !channel.IsPlaying)
                            {
                                Cleanup();
                                return;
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

                                     // recompute ranges when mode changes
                                    localRange = GetLocalVoipRange();
                                    radioRange = GetHeadsetRange(character);
                                    activeRange = radioActive ? radioRange : localRange;
                                    
                                    ReconfigureForMode(channel, ref radioNoiseChannel, character, radioActive, activeRange);

                                    if (debug)
                                    {
                                        Utils.LogMessage($"[TTSHelper] mode switched -> {(radioActive ? "RADIO" : "LOCAL")}", debug);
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
                                    float g = ChatMessage.GetGarbleAmount(Character.Controlled, character, localRange);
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
                                rRange = (radioRange  > 0f) ? radioRange : 35000f;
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
                                Utils.LogMessage($"[TTSHelper] mode={(radioActive ? "RAD" : "LOC")} v={channel.Gain:0.00} s={staticOut:0.00} dist={dist:0} " +
                                    (radioActive ? $"range={rRange:0} edge={edge:0} cutoff={cutoff:0.00} rn={rn:0.00}" : ""), debug);
                            }

                            elapsed += interval;
                            if (elapsed < duration) Schedule(Follow, (int)(interval * 1000));
                            else { Cleanup(); }
                        }

                        Follow();
                    }
                    else
                    {
                        ReportStarted(true, 0);
                        // A missing duration must not leave a temporary file and sound alive forever.
                        Schedule(Cleanup, 120000);
                    }

                    Utils.LogMessage($"[TTSHelper] Playing {path} at character.", debug);
                }

                Schedule(BeginWhenLoaded, 50);
            }
            catch (Exception ex)
            {
                if (fromServer) { TryDeleteFile(path); }
                Utils.LogError($"[TTSHelper] Error playing OGG at character {character?.Name}: {ex.Message}");
                ReportStarted(false, 0);
                ReportEnded();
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

        // Get headset range.
        static float GetHeadsetRange(Character c, float fallback = 35000f)
        {
            try
            {
                var item = c?.Inventory?.GetItemInLimbSlot(InvSlotType.Headset);
                if (item == null || item.Removed) return fallback;
                var wifi = item.GetComponent<WifiComponent>();
                return (wifi != null && wifi.Range > 0f) ? wifi.Range : fallback;
            }
            catch { return fallback; }
        }

        // Local chat range.
        static float GetLocalVoipRange() => ChatMessage.SpeakRangeVOIP;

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
