using Barotrauma;
using System;
//using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Xna.Framework;

using System.Net.Http;
using System.Net.Http.Headers;

namespace AI_NPCs
{
    public static class PushToTalkSTT
    {
        private static object? ffmpegProcess;
        private static object? whisperProcess;

        private static readonly string audioFile =  Path.Combine(Plugin.ModDir, "Whisper", "temp.wav");
        private static readonly string outputTxt =  Path.Combine(Plugin.ModDir, "Whisper", "output");

        public static bool UseWhisper = false;
        public static string APIEndpoint = "";
        public static string APIModel = "";
        public static string APIKey = "";

        // Http client for API calls. Only create one for the whole mod and reuse it (move to Utils if needed elsewhere).
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };

        // Gets set to true once the ffmpeg process is ready to record.
        // (It takes a second to load up.)
        public static bool HasStartedRecording { get; private set; } = false;

        // Is true while the ffmpeg process is running.
        public static bool IsRecording
        {
            get
            {
                if (ffmpegProcess == null) return false;

                try
                {
                    var type = ffmpegProcess.GetType();
                    var hasExitedProp = type.GetProperty("HasExited");
                    return !(bool)(hasExitedProp?.GetValue(ffmpegProcess) ?? true);
                }
                catch
                {
                    // Process is probably dead and no longer accessible.
                    return false;
                }
            }
        }

        // Is true while the whisper process is running.
        public static bool IsTranscribing
        {
            get
            {
                if (whisperProcess == null) return false;

                try
                {
                    var type = whisperProcess.GetType();
                    var hasExitedProp = type.GetProperty("HasExited");
                    return !(bool)(hasExitedProp?.GetValue(whisperProcess) ?? true);
                }
                catch
                {
                    return false;
                }
            }
        }

        public static void StartRecording(string micName, bool debug)
        {
            if (IsRecording) return;

            HasStartedRecording = false;

            new Thread(() =>
            {
                try
                {
                    string exePath = Path.Combine(Plugin.ModDir, "Whisper", "ffmpeg");

                    // Previous arguments, working but slower.
                    //string args = $"-fflags +nobuffer -thread_queue_size 512 -f dshow -i audio=\"{micName}\" -ac 1 -ar 16000 -t 60 -y \"{audioFile}\" -probesize 32 -analyzeduration 0 -use_wallclock_as_timestamps 1";

                    string args = $"-hide_banner -nostats -loglevel info " + // Reduces output.
                                $"-f dshow -rtbufsize 64M -audio_buffer_size 30 -thread_queue_size 256 " +
                                $"-i audio=\"{micName}\" -vn -sn -dn " +
                                $"-ac 1 -ar 16000 -c:a pcm_s16le -t 30 -y \"{audioFile}\""; // 30 second timeout on recording.

                    Utils.LogMessage($"[PushToTalk] {exePath} {args}", debug);

                    ReflectionProcessRunner.StartProcess(false, exePath, args,
                        onExit: () =>
                        {
                            ffmpegProcess = null;
                            Utils.LogMessage($"[PushToTalk] FFmpeg recording ended.", debug);

                            if (!File.Exists(audioFile))
                            {
                                Utils.LogError($"[PushToTalk] No audio file found after recording.");
                                return;
                            }

                                if (UseWhisper)
                                    RunWhisperTranscription(debug);
                                else
                                    RunApiTranscription(debug);
                        },
                        onOutput: data => Utils.LogMessage($"[FFmpeg stdout] {data}", debug),
                        onError: data =>
                        {
                            if(data.Contains("error") || data.Contains("Error"))
                            {
                                Utils.LogError($"[FFmpeg stderr] {data}");
                            }
                            else
                            {
                                Utils.LogMessage($"[FFmpeg stderr] {data}", debug);

                                if (!HasStartedRecording && data.Contains("Output #0"))
                                {
                                    // It ready to record voice.
                                    HasStartedRecording = true;
                                    Utils.LogMessage("[PushToTalk] FFmpeg is now actively recording.", debug);
                                }
                            }
                        },
                        storeProcess: proc =>
                        {
                            ffmpegProcess = proc;
                        }
                    );
                }
                catch (Exception ex)
                {
                   Utils.LogError($"[PushToTalk] Error starting FFmpeg: {ex.Message}");
                }
            }).Start();
        }

        public static void StopRecording(bool debug)
        {
            if (ffmpegProcess == null) return;

            try
            {
                var type = ffmpegProcess.GetType();
                var hasExitedProp = type.GetProperty("HasExited");

                if (!(bool)(hasExitedProp?.GetValue(ffmpegProcess) ?? true))
                {
                    var standardInputProp = type.GetProperty("StandardInput");
                    var standardInput = standardInputProp?.GetValue(ffmpegProcess);

                    var writeMethod = standardInput?.GetType().GetMethod("Write", new[] { typeof(string) });
                    var flushMethod = standardInput?.GetType().GetMethod("Flush");

                    // Send 'q' and flush input.
                    writeMethod?.Invoke(standardInput, new object[] { "q" });
                    flushMethod?.Invoke(standardInput, null);

                    Utils.LogMessage("[PushToTalk] Sent 'q' to FFmpeg for graceful shutdown.", debug);
                }
            }
            catch (Exception ex)
            {
                Utils.LogError($"[PushToTalk] Error stopping FFmpeg: {ex.Message}");
            }
            finally
            {
                ffmpegProcess = null;
                HasStartedRecording = false;
            }
        }

        private static void RunWhisperTranscription(bool debug)
        {
            string exePath = Path.Combine(Plugin.ModDir, "Whisper", "whisper-cli.exe");

            string model = "";
            string languageCode = Utils.GetLanguageCode(GameSettings.CurrentConfig.Language.ToString());
            if(languageCode == "en")
            {
                // Use .en model if language is English.
                model = Path.Combine(Plugin.ModDir, "Whisper", "ggml-tiny.en-q8_0.bin");
            }
            else if(string.IsNullOrEmpty(languageCode))
            {
                // Set language code to "auto" so that it will automatically detect language. Slightly slower.
                languageCode = "auto";
                model = Path.Combine(Plugin.ModDir, "Whisper", "ggml-tiny-q8_0.bin");
            }
            else
            {
                model = Path.Combine(Plugin.ModDir, "Whisper", "ggml-tiny-q8_0.bin");
            }

            Utils.LogMessage($"[PushToTalk] Game language set to: {GameSettings.CurrentConfig.Language.ToString()}", debug);
            Utils.LogMessage($"[PushToTalk] Using model: {model}", debug);

            string args = $"--model \"{model}\" --file \"{audioFile}\" --language {languageCode} --output-txt --output-file \"{outputTxt}\" --threads 4 --no-timestamps --no-prints --beam-size 3";

            Utils.LogMessage($"[PushToTalk] {exePath} {args}", debug);

            ReflectionProcessRunner.StartProcess(false, exePath, args,
                onExit: () =>
                {
                    whisperProcess = null;
                },
                onError: data => Utils.LogMessage($"[Whisper stderr] {data}", debug),
                storeProcess: proc =>
                {
                    whisperProcess = proc;
                }
            );
        }

        // Uploads .wav to transcription API. Receives text back and writes it output file.
        private static void RunApiTranscription(bool debug)
        {
            new Thread(() =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(APIEndpoint))
                    {
                        Utils.LogError("[PushToTalk] APIEndpoint is not set.");
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(APIModel))
                    {
                        Utils.LogError("[PushToTalk] APIModel is not set.");
                        return;
                    }
                    if (!File.Exists(audioFile))
                    {
                        Utils.LogError($"[PushToTalk] Audio file not found: {audioFile}");
                        return;
                    }

                    using var form = new MultipartFormDataContent();

                    form.Add(new StringContent(APIModel), "model");
                    form.Add(new StringContent("text"), "response_format");

                    // Include language code to improve speed and accuracy.
                    string languageCode = Utils.GetLanguageCode(GameSettings.CurrentConfig.Language.ToString());
                    if(!string.IsNullOrEmpty(languageCode))
                    {
                        form.Add(new StringContent(languageCode), "language");
                    }

                    // Attach the WAV.
                    var stream = File.OpenRead(audioFile);
                    using var fileContent = new StreamContent(stream);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
                    form.Add(fileContent, "file", Path.GetFileName(audioFile));

                    using var req = new HttpRequestMessage(HttpMethod.Post, APIEndpoint);

                    if(!string.IsNullOrWhiteSpace(APIKey))
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", APIKey);

                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
                    req.Content = form;

                    Utils.LogMessage("[PushToTalk] Uploading audio for transcription...", debug);

                    using var resp = _http.SendAsync(req).GetAwaiter().GetResult();
                    var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                    if (!resp.IsSuccessStatusCode)
                    {
                        Utils.LogError($"[PushToTalk] Transcription HTTP {(int)resp.StatusCode}: {resp.ReasonPhrase}");
                        Utils.LogError($"[PushToTalk] Response: {body}");
                        return;
                    }

                    var dir = Path.GetDirectoryName(outputTxt);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    var outPath = outputTxt + ".txt";
                    File.WriteAllText(outPath, body ?? string.Empty);

                    Utils.LogMessage($"[PushToTalk] Transcription complete. Wrote: {outPath}", debug);
                }
                catch (Exception ex)
                {
                    Utils.LogError($"[PushToTalk] API transcription error: {ex.Message}");
                }
            })
            {
                IsBackground = true,
                Name = "PushToTalkSTT_API"
            }.Start();
        }
    }
}
