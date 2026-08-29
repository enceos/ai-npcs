using Barotrauma;
using System;
using System.Collections.Generic;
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
        private static int testTranscriptionRunning;

        private static readonly string audioFile =  Path.Combine(Plugin.ModDir, "Whisper", "temp.wav");
        private static readonly string outputTxt =  Path.Combine(Plugin.ModDir, "Whisper", "output");
        private static readonly string promptFile =  Path.Combine(Plugin.ModDir, "Whisper", "stt_prompt.txt");

        public static bool UseWhisper = false;
        public static string RequestSpecJson = "";

        public static void ConfigureRequestSpecJson(string json)
        {
            RequestSpecJson = json ?? "";
        }

        public static bool IsTestTranscribing => Volatile.Read(ref testTranscriptionRunning) != 0;

        /// <summary>
        /// Transcribes an existing WAV file with the currently selected STT path and writes a
        /// small status file for Lua to poll. The first line is SUCCESS or ERROR; the remainder
        /// is the transcript or error message. Keeping the callback file-based avoids invoking
        /// Lua UI code from an HTTP/process worker thread.
        /// </summary>
        public static bool StartTestTranscription(
            string requestSpecText,
            string sourceAudioPath,
            string resultPath,
            bool useWhisper,
            int beamSize,
            bool debug)
        {
            if (Interlocked.CompareExchange(ref testTranscriptionRunning, 1, 0) != 0)
            {
                return false;
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(resultPath) && File.Exists(resultPath))
                {
                    File.Delete(resultPath);
                }

                if (string.IsNullOrWhiteSpace(sourceAudioPath) || !File.Exists(sourceAudioPath))
                {
                    WriteTestResult(resultPath, false, "Test audio file not found: " + sourceAudioPath);
                    Interlocked.Exchange(ref testTranscriptionRunning, 0);
                    return true;
                }

                if (useWhisper)
                {
                    StartWhisperTestTranscription(sourceAudioPath, resultPath, debug, beamSize);
                }
                else
                {
                    new Thread(() =>
                    {
                        try
                        {
                            if (TryExecuteSpecTranscription(
                                requestSpecText, sourceAudioPath, debug, 10000,
                                out string transcript, out string error))
                            {
                                WriteTestResult(resultPath, true, transcript);
                            }
                            else
                            {
                                WriteTestResult(resultPath, false, error);
                            }
                        }
                        finally
                        {
                            Interlocked.Exchange(ref testTranscriptionRunning, 0);
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "PushToTalkSTT_Test"
                    }.Start();
                }

                return true;
            }
            catch (Exception ex)
            {
                WriteTestResult(resultPath, false, ex.GetBaseException().Message);
                Interlocked.Exchange(ref testTranscriptionRunning, 0);
                return true;
            }
        }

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

        public static void StartRecording(string micName, bool debug, int beamSize)
        {
            if (IsRecording) return;

            HasStartedRecording = false;
            int whisperBeamSize = Math.Max(1, Math.Min(5, beamSize));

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
                                    RunWhisperTranscription(debug, whisperBeamSize);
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

        private static void GetWhisperModelAndLanguage(out string model, out string languageCode)
        {
            languageCode = Utils.GetLanguageCode(GameSettings.CurrentConfig.Language.ToString());
            if (languageCode == "en")
            {
                // Use .en model if language is English.
                model = Path.Combine(Plugin.ModDir, "Whisper", "ggml-tiny.en-q8_0.bin");
            }
            else if (string.IsNullOrEmpty(languageCode))
            {
                // Set language code to "auto" so that it will automatically detect language. Slightly slower.
                languageCode = "auto";
                model = Path.Combine(Plugin.ModDir, "Whisper", "ggml-tiny-q8_0.bin");
            }
            else
            {
                model = Path.Combine(Plugin.ModDir, "Whisper", "ggml-tiny-q8_0.bin");
            }
        }

        private static void RunWhisperTranscription(bool debug, int beamSize)
        {
            string exePath = Path.Combine(Plugin.ModDir, "Whisper", "whisper-cli.exe");
            GetWhisperModelAndLanguage(out string model, out string languageCode);

            Utils.LogMessage($"[PushToTalk] Game language set to: {GameSettings.CurrentConfig.Language.ToString()}", debug);
            Utils.LogMessage($"[PushToTalk] Using model: {model}", debug);

            string promptArg = "";
            try
            {
                if (File.Exists(promptFile))
                {
                    string prompt = File.ReadAllText(promptFile)
                        .Replace("\r", " ")
                        .Replace("\n", " ")
                        .Replace("\"", "'")
                        .Trim();
                    if (!string.IsNullOrWhiteSpace(prompt))
                    {
                        promptArg = $" --prompt \"{prompt}\"";
                    }
                }
            }
            catch (Exception ex)
            {
                Utils.LogMessage($"[PushToTalk] Unable to read STT prompt: {ex.Message}", debug);
            }

            string args = $"--model \"{model}\" --file \"{audioFile}\" --language {languageCode} --output-txt --output-file \"{outputTxt}\" --threads 4 --no-timestamps --no-prints --beam-size {beamSize}{promptArg}";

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

        private static void StartWhisperTestTranscription(
            string sourceAudioPath,
            string resultPath,
            bool debug,
            int beamSize)
        {
            string exePath = Path.Combine(Plugin.ModDir, "Whisper", "whisper-cli.exe");
            GetWhisperModelAndLanguage(out string model, out string languageCode);
            int clampedBeamSize = Math.Max(1, Math.Min(5, beamSize));
            string outputBase = Path.Combine(Plugin.ModDir, "Whisper", "stt_test_output");
            string outputPath = outputBase + ".txt";
            var stderr = new System.Text.StringBuilder();

            if (!File.Exists(exePath))
            {
                WriteTestResult(resultPath, false, "Bundled Whisper executable not found.");
                Interlocked.Exchange(ref testTranscriptionRunning, 0);
                return;
            }
            if (!File.Exists(model))
            {
                WriteTestResult(resultPath, false, "Bundled Whisper model not found: " + Path.GetFileName(model));
                Interlocked.Exchange(ref testTranscriptionRunning, 0);
                return;
            }
            if (File.Exists(outputPath)) File.Delete(outputPath);

            string args = $"--model \"{model}\" --file \"{sourceAudioPath}\" --language {languageCode} " +
                          $"--output-txt --output-file \"{outputBase}\" --threads 4 --no-timestamps " +
                          $"--no-prints --beam-size {clampedBeamSize}";
            Utils.LogMessage($"[PushToTalk] STT test: {exePath} {args}", debug);

            ReflectionProcessRunner.StartProcess(false, exePath, args,
                onExitWithCode: exitCode =>
                {
                    try
                    {
                        if (exitCode != 0)
                        {
                            string detail;
                            lock (stderr) { detail = stderr.ToString().Trim(); }
                            WriteTestResult(resultPath, false,
                                string.IsNullOrWhiteSpace(detail)
                                    ? $"Bundled Whisper test exited with code {exitCode}."
                                    : detail);
                        }
                        else if (!File.Exists(outputPath))
                        {
                            WriteTestResult(resultPath, false, "Bundled Whisper produced no transcript file.");
                        }
                        else
                        {
                            WriteTestResult(resultPath, true, File.ReadAllText(outputPath));
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteTestResult(resultPath, false, ex.GetBaseException().Message);
                    }
                    finally
                    {
                        try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                        Interlocked.Exchange(ref testTranscriptionRunning, 0);
                    }
                },
                onError: data =>
                {
                    lock (stderr)
                    {
                        if (stderr.Length > 0) stderr.AppendLine();
                        stderr.Append(data);
                    }
                    Utils.LogMessage($"[Whisper test stderr] {data}", debug);
                },
                timeoutMilliseconds: 10000);
        }

        // Uploads .wav to transcription API. Receives text back and writes it output file.
        private static void RunApiTranscription(bool debug)
        {
            new Thread(() =>
            {
                try
                {
                    /*if (string.IsNullOrWhiteSpace(APIEndpoint))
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
                    }*/

                    if (!string.IsNullOrWhiteSpace(RequestSpecJson))
                    {
                        ExecuteSpecTranscription(RequestSpecJson, debug);
                        return;
                    }

                    /*using var form = new MultipartFormDataContent();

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

                    Utils.LogMessage($"[PushToTalk] Transcription complete. Wrote: {outPath}", debug);*/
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

        private static void ExecuteSpecTranscription(string specText, bool debug)
        {
            if (!TryExecuteSpecTranscription(specText, audioFile, debug, 0,
                out string outputText, out string error))
            {
                Utils.LogError("[PushToTalk] Spec transcription error: " + error);
                return;
            }

            var dir = Path.GetDirectoryName(outputTxt);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var outPath = outputTxt + ".txt";
            File.WriteAllText(outPath, outputText);
            Utils.LogMessage($"[PushToTalk] Transcription complete. Wrote: {outPath}", debug);
        }

        private static bool TryExecuteSpecTranscription(
            string specText,
            string sourceAudioPath,
            bool debug,
            int timeoutMilliseconds,
            out string outputText,
            out string error)
        {
            outputText = "";
            error = "";
            try
            {
                var spec = ParseSpecText(specText);

                if (string.IsNullOrWhiteSpace(spec.Endpoint))
                {
                    error = "STT request endpoint is missing.";
                    return false;
                }

                using var req = new HttpRequestMessage(new HttpMethod(spec.Method ?? "POST"), spec.Endpoint);

                // Headers
                foreach (var kv in spec.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    {
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                // Accept
                req.Headers.Accept.Clear();
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(spec.Accept ?? "text/plain"));

                if (spec.Kind.Equals("multipart", StringComparison.OrdinalIgnoreCase))
                {
                    var form = new MultipartFormDataContent();

                    foreach (var kv in spec.MultipartFields)
                    {
                        form.Add(new StringContent(kv.Value ?? ""), kv.Key);
                    }

                    if (!File.Exists(sourceAudioPath))
                    {
                        error = "Audio file not found: " + sourceAudioPath;
                        return false;
                    }

                    var stream = File.OpenRead(sourceAudioPath);
                    var fileContent = new StreamContent(stream);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue(spec.FileMimeType ?? "audio/wav");

                    var uploadName = string.IsNullOrWhiteSpace(spec.FileName)
                        ? Path.GetFileName(sourceAudioPath)
                        : spec.FileName;

                    form.Add(fileContent, spec.FileFieldName ?? "file", uploadName);

                    req.Content = form;
                }
                else if (spec.Kind.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    req.Content = new StringContent(spec.Body ?? "", System.Text.Encoding.UTF8, spec.ContentType ?? "application/json");
                }
                else
                {
                    error = "Unknown STT request kind: " + spec.Kind;
                    return false;
                }

                Utils.LogMessage("[PushToTalk] Sending spec-driven transcription request...", debug);

                using var timeout = timeoutMilliseconds > 0
                    ? new CancellationTokenSource(timeoutMilliseconds)
                    : new CancellationTokenSource();
                using var resp = _http.SendAsync(req, timeout.Token).GetAwaiter().GetResult();
                var bodyText = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();

                if (!resp.IsSuccessStatusCode)
                {
                    string responseDetail = string.IsNullOrWhiteSpace(bodyText) ? "" : " " + bodyText.Trim();
                    error = $"Transcription HTTP {(int)resp.StatusCode}: {resp.ReasonPhrase}.{responseDetail}";
                    return false;
                }

                outputText = bodyText ?? "";

                if (!string.IsNullOrWhiteSpace(spec.ResponseJsonField))
                {
                    var extracted = ExtractJsonStringField(outputText, spec.ResponseJsonField!);
                    if (!string.IsNullOrEmpty(extracted))
                    {
                        outputText = extracted;
                    }
                }

                return true;
            }
            catch (OperationCanceledException) when (timeoutMilliseconds > 0)
            {
                error = $"STT test timed out after {timeoutMilliseconds / 1000} seconds.";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                return false;
            }
        }

        private static void WriteTestResult(string resultPath, bool success, string message)
        {
            if (string.IsNullOrWhiteSpace(resultPath)) return;
            try
            {
                string? dir = Path.GetDirectoryName(resultPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                string tempPath = resultPath + ".tmp";
                File.WriteAllText(tempPath, (success ? "SUCCESS\n" : "ERROR\n") + (message ?? ""));
                if (File.Exists(resultPath)) File.Delete(resultPath);
                File.Move(tempPath, resultPath);
            }
            catch (Exception ex)
            {
                Utils.LogError("[PushToTalk] Could not write STT test result: " + ex.Message);
            }
        }

        private sealed class ParsedSpec
        {
            public string Endpoint = "";
            public string Method = "POST";
            public string Kind = "multipart";
            public string Accept = "text/plain";

            public readonly Dictionary<string, string> Headers = new();
            public readonly Dictionary<string, string> MultipartFields = new();

            public string FileFieldName = "file";
            public string? FileName = null;
            public string FileMimeType = "audio/wav";

            public string? Body = null;          // for kind=json (optional)
            public string ContentType = "application/json";

            public string? ResponseJsonField = null;
        }

        private static ParsedSpec ParseSpecText(string specText)
        {
            var spec = new ParsedSpec();
            if (string.IsNullOrWhiteSpace(specText)) return spec;

            var lines = specText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#") || line.StartsWith("//") || line.StartsWith(";")) continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key = line.Substring(0, eq).Trim();
                var val = line.Substring(eq + 1).Trim();

                if (key.Equals("endpoint", StringComparison.OrdinalIgnoreCase)) spec.Endpoint = val;
                else if (key.Equals("method", StringComparison.OrdinalIgnoreCase)) spec.Method = val;
                else if (key.Equals("kind", StringComparison.OrdinalIgnoreCase)) spec.Kind = val;
                else if (key.Equals("accept", StringComparison.OrdinalIgnoreCase)) spec.Accept = val;
                else if (key.Equals("body", StringComparison.OrdinalIgnoreCase)) spec.Body = val;
                else if (key.Equals("contentType", StringComparison.OrdinalIgnoreCase)) spec.ContentType = val;

                else if (key.StartsWith("header.", StringComparison.OrdinalIgnoreCase))
                {
                    var headerName = key.Substring("header.".Length).Trim();
                    if (headerName.Length > 0) spec.Headers[headerName] = val;
                }
                else if (key.StartsWith("multipart.field.", StringComparison.OrdinalIgnoreCase))
                {
                    var fieldName = key.Substring("multipart.field.".Length).Trim();
                    if (fieldName.Length > 0) spec.MultipartFields[fieldName] = val;
                }
                else if (key.Equals("multipart.file.fieldName", StringComparison.OrdinalIgnoreCase)) spec.FileFieldName = val;
                else if (key.Equals("multipart.file.fileName", StringComparison.OrdinalIgnoreCase)) spec.FileName = val;
                else if (key.Equals("multipart.file.mimeType", StringComparison.OrdinalIgnoreCase)) spec.FileMimeType = val;

                else if (key.Equals("response.jsonField", StringComparison.OrdinalIgnoreCase)) spec.ResponseJsonField = val;
            }

            return spec;
        }

        // Minimal JSON string-field extractor (no JSON library):
        // Extracts the value of a top-level string field like:  "text": "hello"
        private static string? ExtractJsonStringField(string json, string fieldName)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(fieldName)) return null;

            // Look for "fieldName"
            string needle = "\"" + fieldName + "\"";
            int i = json.IndexOf(needle, StringComparison.Ordinal);
            if (i < 0) return null;

            // Find ':'
            i = json.IndexOf(':', i + needle.Length);
            if (i < 0) return null;
            i++;

            // Skip whitespace
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;
            if (i >= json.Length || json[i] != '"') return null;
            i++; // past opening quote

            // Parse JSON string with escapes
            var sb = new System.Text.StringBuilder();
            while (i < json.Length)
            {
                char c = json[i++];
                if (c == '"') break;
                if (c == '\\' && i < json.Length)
                {
                    char e = json[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            // \uXXXX
                            if (i + 3 < json.Length)
                            {
                                string hex = json.Substring(i, 4);
                                if (ushort.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var code))
                                {
                                    sb.Append((char)code);
                                    i += 4;
                                }
                            }
                            break;
                        default:
                            // Unknown escape, keep it
                            sb.Append(e);
                            break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }

            return sb.ToString();
        }
    }
}
