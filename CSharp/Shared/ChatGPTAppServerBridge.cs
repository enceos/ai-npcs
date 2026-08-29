using Barotrauma;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace AI_NPCs
{
    public static class ChatGPTAppServerBridge
    {
        private const string PumpName = "AI NPCs ChatGPT app-server callback pump";
        private const string AppServerArguments =
            "app-server --disable apps --disable plugins --disable hooks " +
            "--disable browser_use --disable browser_use_external --disable computer_use " +
            "--disable in_app_browser --disable image_generation --disable multi_agent " +
            "--disable shell_tool --disable workspace_dependencies " +
            "-c web_search=\"disabled\" -c mcp_servers={}";
        private const int StartupTimeoutMilliseconds = 30000;
        private const int RequestTimeoutMilliseconds = 180000;
        private const int MaxPendingRequests = 32;

        private static readonly JsonSerializerOptions LuaJsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly object Sync = new object();
        private static readonly Queue<BridgeRequest> RequestQueue = new Queue<BridgeRequest>();
        private static readonly Dictionary<long, PendingRpc> PendingRpcs = new Dictionary<long, PendingRpc>();
        private static readonly List<Action> StatusCallbacks = new List<Action>();
        private static readonly List<Action> ModelCallbacks = new List<Action>();
        private static readonly ConcurrentQueue<Action> MainThreadQueue = new ConcurrentQueue<Action>();

        private static ReflectionProcessRunner.InteractiveProcessSession? session;
        private static BridgeRequest? activeRequest;
        private static System.Threading.Timer? startupTimeout;
        private static string? executablePath;
        private static string statusText = "Codex installation has not been checked.";
        private static string executableDiscoveryError = string.Empty;
        private static string planType = string.Empty;
        private static string appServerUserAgent = string.Empty;
        private static string compatibilityStatusText = "Compatibility has not been checked.";
        private static string lastError = string.Empty;
        private static string lastResponse = string.Empty;
        private static string modelsJson = string.Empty;
        private static string modelStatusText = "Models have not been loaded.";
        private static int loadedModelCount;
        private static Dictionary<string, object?> isolatedThreadConfig = BuildBaseThreadConfig();
        private static long nextRpcId;
        private static int processGeneration;
        private static bool initialized;
        private static bool serverStarting;
        private static bool serverReady;
        private static bool modelsLoading;
        private static bool readyLogged;
        private static bool disposing;
        private static bool pumpRunning;

        public static bool IsInstalled
        {
            get { lock (Sync) { return !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath); } }
        }

        public static bool IsConnected
        {
            get { lock (Sync) { return serverReady; } }
        }

        public static string StatusText
        {
            get { lock (Sync) { return statusText; } }
        }

        public static string PlanType
        {
            get { lock (Sync) { return planType; } }
        }

        public static string LastError
        {
            get { lock (Sync) { return lastError; } }
        }

        public static string ExecutablePath
        {
            get { lock (Sync) { return executablePath ?? string.Empty; } }
        }

        public static string LastResponse
        {
            get { lock (Sync) { return lastResponse; } }
        }

        public static string ModelsJson
        {
            get { lock (Sync) { return modelsJson; } }
        }

        public static string ModelStatusText
        {
            get { lock (Sync) { return modelStatusText; } }
        }

        public static string CompatibilityStatusText
        {
            get { lock (Sync) { return compatibilityStatusText; } }
        }

        public static void Initialize()
        {
            lock (Sync)
            {
                if (initialized) { return; }
                initialized = true;
                disposing = false;
                executablePath = FindInstalledExecutable(out executableDiscoveryError);
                statusText = executablePath == null
                    ? BuildExecutableNotFoundStatus()
                    : CodexBridgePlatformSupport.InstallationLabel + " found. Connection not checked.";
                lastError = executablePath == null ? statusText : string.Empty;
                pumpRunning = true;
            }

            CoroutineManager.StartCoroutine(MainThreadPump(), PumpName);
        }

        public static void Dispose()
        {
            ReflectionProcessRunner.InteractiveProcessSession? oldSession;
            List<BridgeRequest> abandonedRequests;
            lock (Sync)
            {
                disposing = true;
                pumpRunning = false;
                serverReady = false;
                serverStarting = false;
                CancelStartupTimeoutLocked();
                oldSession = session;
                session = null;
                PendingRpcs.Clear();

                abandonedRequests = RequestQueue.ToList();
                RequestQueue.Clear();
                if (activeRequest != null)
                {
                    abandonedRequests.Insert(0, activeRequest);
                    activeRequest = null;
                }
                StatusCallbacks.Clear();
                ModelCallbacks.Clear();
                loadedModelCount = 0;
            }

            oldSession?.Dispose();
            foreach (BridgeRequest request in abandonedRequests)
            {
                request.DisposeResources();
            }
            while (MainThreadQueue.TryDequeue(out _)) { }
        }

        public static bool RefreshStatus(Action onDone)
        {
            Initialize();
            lock (Sync)
            {
                if (onDone != null) { StatusCallbacks.Add(onDone); }
                if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                {
                    executablePath = FindInstalledExecutable(out executableDiscoveryError);
                }
                if (string.IsNullOrWhiteSpace(executablePath))
                {
                    SetStatusLocked(BuildExecutableNotFoundStatus(), false);
                    FlushStatusCallbacksLocked();
                    return false;
                }

                if (serverReady)
                {
                    ReadAccountLocked(false);
                    return true;
                }

                EnsureServerStartedLocked();
                return true;
            }
        }

        public static bool RefreshModels(Action onDone)
        {
            Initialize();
            lock (Sync)
            {
                if (onDone != null) { ModelCallbacks.Add(onDone); }
                if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                {
                    executablePath = FindInstalledExecutable(out executableDiscoveryError);
                }
                if (string.IsNullOrWhiteSpace(executablePath))
                {
                    modelStatusText = BuildExecutableNotFoundStatus();
                    FlushModelCallbacksLocked();
                    return false;
                }

                if (serverReady)
                {
                    ReadModelsLocked();
                    return true;
                }

                modelStatusText = "Connecting before loading models...";
                EnsureServerStartedLocked();
                return true;
            }
        }

        public static bool SendPrompt(
            string prompt,
            string imageBase64,
            string model,
            string reasoningEffort,
            string serviceTier,
            string purpose,
            bool allowEmptyResponse,
            Action callback)
        {
            Initialize();
            if (callback == null) { return false; }

            var request = new BridgeRequest(
                prompt ?? string.Empty,
                imageBase64 ?? string.Empty,
                model ?? string.Empty,
                reasoningEffort ?? string.Empty,
                serviceTier ?? string.Empty,
                purpose ?? string.Empty,
                allowEmptyResponse,
                callback);
            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                {
                    executablePath = FindInstalledExecutable(out executableDiscoveryError);
                }
                if (string.IsNullOrWhiteSpace(executablePath))
                {
                    string error = BuildExecutableNotFoundStatus();
                    SetStatusLocked(error, false);
                    CompleteOnMainThread(request, BuildErrorResponse(error));
                    return false;
                }

                int pendingCount = RequestQueue.Count + (activeRequest == null ? 0 : 1);
                if (pendingCount >= MaxPendingRequests)
                {
                    string error = "ChatGPT request queue is full (" + MaxPendingRequests + " pending requests).";
                    CompleteOnMainThread(request, BuildErrorResponse(error));
                    return false;
                }

                RequestQueue.Enqueue(request);
                request.Timeout = new System.Threading.Timer(
                    _ => HandleRequestTimeout(request),
                    null,
                    RequestTimeoutMilliseconds,
                    Timeout.Infinite);
                EnsureServerStartedLocked();
                if (serverReady) { StartNextRequestLocked(); }
                return true;
            }
        }

        private static IEnumerable<CoroutineStatus> MainThreadPump()
        {
            while (pumpRunning)
            {
                while (MainThreadQueue.TryDequeue(out Action? action))
                {
                    try { action?.Invoke(); }
                    catch (Exception ex)
                    {
                        LuaCsLogger.LogMessage("[AI_NPC ChatGPT/FAIL] callback failed: " + ex.Message);
                    }
                }
                yield return CoroutineStatus.Running;
            }
        }

        private static void EnsureServerStartedLocked()
        {
            if (disposing || serverReady || serverStarting || session != null) { return; }
            if (string.IsNullOrWhiteSpace(executablePath)) { return; }

            serverStarting = true;
            SetStatusLocked("Connecting to the signed-in Codex account...", false);
            string workingDirectory = GetIsolatedWorkingDirectory();
            int generation = ++processGeneration;
            session = ReflectionProcessRunner.StartInteractiveProcess(
                executablePath,
                AppServerArguments,
                workingDirectory,
                line => HandleOutputLine(generation, line),
                line => HandleErrorLine(generation, line),
                () => HandleProcessExit(generation),
                out string? error);

            if (session == null)
            {
                serverStarting = false;
                FailServerLocked("Could not start ChatGPT app-server: " + (error ?? "unknown error"));
                return;
            }

            CancelStartupTimeoutLocked();
            startupTimeout = new System.Threading.Timer(
                _ => HandleStartupTimeout(generation),
                null,
                StartupTimeoutMilliseconds,
                Timeout.Infinite);

            var initializeParams = new Dictionary<string, object?>
            {
                ["clientInfo"] = new Dictionary<string, object?>
                {
                    ["name"] = "barotrauma_ai_npcs",
                    ["title"] = "Barotrauma AI NPCs",
                    ["version"] = Plugin.ModVersion
                },
                ["capabilities"] = new Dictionary<string, object?>
                {
                    ["experimentalApi"] = true,
                    ["optOutNotificationMethods"] = new[] { "item/agentMessage/delta" }
                }
            };

            SendRpcLocked("initialize", initializeParams,
                result =>
                {
                    lock (Sync)
                    {
                        if (session == null || disposing) { return; }
                        if (!TryValidateInitializeResponse(result, out string foundUserAgent, out string compatibilityError))
                        {
                            FailServerLocked("Installed ChatGPT app-server is incompatible: " + compatibilityError);
                            return;
                        }
                        appServerUserAgent = foundUserAgent;
                        compatibilityStatusText = "Compatible ChatGPT app-server protocol (" + appServerUserAgent + ").";
                        SendNotificationLocked("initialized", new Dictionary<string, object?>());
                        ReadAccountLocked(true);
                    }
                },
                errorMessage =>
                {
                    lock (Sync) { FailServerLocked("ChatGPT app-server initialization failed: " + errorMessage); }
                });
        }

        private static void ReadAccountLocked(bool continueStartup)
        {
            SendRpcLocked("account/read", new Dictionary<string, object?>(),
                result =>
                {
                    lock (Sync)
                    {
                        if (!TryReadChatGptAccount(result, out string foundPlan, out string error))
                        {
                            FailServerLocked(error);
                            return;
                        }

                        planType = foundPlan;
                        if (continueStartup)
                        {
                            ReadIsolationConfigLocked();
                        }
                        else
                        {
                            SetConnectedStatusLocked();
                            FlushStatusCallbacksLocked();
                        }
                    }
                },
                errorMessage =>
                {
                    lock (Sync) { FailServerLocked("Could not read the ChatGPT account: " + errorMessage); }
                });
        }

        private static void ReadIsolationConfigLocked()
        {
            SendRpcLocked("config/read", new Dictionary<string, object?>
            {
                ["cwd"] = GetIsolatedWorkingDirectory(),
                ["includeLayers"] = false
            },
                result =>
                {
                    lock (Sync)
                    {
                        isolatedThreadConfig = BuildIsolatedThreadConfig(result, out int disabledMcpCount);
                        ReadModelsLocked(() => CompleteStartupLocked(disabledMcpCount), true);
                    }
                },
                errorMessage =>
                {
                    lock (Sync)
                    {
                        FailServerLocked("Could not isolate ChatGPT integrations: " + errorMessage);
                    }
                });
        }

        private static void ReadModelsLocked(Action? onComplete = null, bool compatibilityHandshake = false)
        {
            if ((!serverReady && !serverStarting) || modelsLoading) { return; }
            modelsLoading = true;
            modelStatusText = "Loading ChatGPT models...";
            ReadModelPageLocked(null, new List<JsonElement>(), onComplete, compatibilityHandshake);
        }

        private static void ReadModelPageLocked(
            string? cursor,
            List<JsonElement> models,
            Action? onComplete,
            bool compatibilityHandshake)
        {
            var parameters = new Dictionary<string, object?>
            {
                ["includeHidden"] = false,
                ["limit"] = 100
            };
            if (!string.IsNullOrWhiteSpace(cursor)) { parameters["cursor"] = cursor; }

            SendRpcLocked("model/list", parameters,
                result =>
                {
                    lock (Sync)
                    {
                        if (!result.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array)
                        {
                            modelsLoading = false;
                            string error = "model/list returned an invalid response.";
                            modelStatusText = "Could not load ChatGPT models: " + error;
                            FlushModelCallbacksLocked();
                            if (compatibilityHandshake)
                            {
                                FailServerLocked("Installed ChatGPT app-server is incompatible: " + error);
                            }
                            return;
                        }

                        foreach (JsonElement model in data.EnumerateArray())
                        {
                            models.Add(model.Clone());
                        }

                        string nextCursor = ReadString(result, "nextCursor");
                        if (!string.IsNullOrWhiteSpace(nextCursor))
                        {
                            ReadModelPageLocked(nextCursor, models, onComplete, compatibilityHandshake);
                            return;
                        }

                        modelsJson = JsonSerializer.Serialize(new { data = models }, LuaJsonOptions);
                        loadedModelCount = models.Count;
                        modelStatusText = models.Count == 0
                            ? "No ChatGPT models are available for this account."
                            : "Loaded " + models.Count + " ChatGPT model" + (models.Count == 1 ? "." : "s.");
                        modelsLoading = false;
                        FlushModelCallbacksLocked();
                        onComplete?.Invoke();
                    }
                },
                errorMessage =>
                {
                    lock (Sync)
                    {
                        modelsLoading = false;
                        modelStatusText = "Could not load ChatGPT models: " + errorMessage;
                        FlushModelCallbacksLocked();
                        if (compatibilityHandshake)
                        {
                            FailServerLocked("Installed ChatGPT app-server is incompatible: model/list failed: " + errorMessage);
                        }
                    }
                });
        }

        private static void CompleteStartupLocked(int disabledMcpCount)
        {
            CancelStartupTimeoutLocked();
            serverStarting = false;
            serverReady = true;
            SetConnectedStatusLocked();
            if (!readyLogged)
            {
                readyLogged = true;
                LuaCsLogger.LogMessage(
                    "[AI_NPC ChatGPT/STEP] subscription bridge ready; app-server=" + appServerUserAgent +
                    "; models=" + loadedModelCount +
                    "; disabled MCP servers=" + disabledMcpCount);
            }
            FlushStatusCallbacksLocked();
            StartNextRequestLocked();
        }

        private static void SetConnectedStatusLocked()
        {
            lastError = string.Empty;
            statusText = string.IsNullOrWhiteSpace(planType)
                ? "Connected to ChatGPT."
                : "Connected to ChatGPT (" + FormatPlanName(planType) + ").";
            serverReady = true;
        }

        private static bool TryReadChatGptAccount(JsonElement result, out string foundPlan, out string error)
        {
            foundPlan = string.Empty;
            error = string.Empty;
            if (!result.TryGetProperty("account", out JsonElement account) || account.ValueKind == JsonValueKind.Null)
            {
                error = "Codex is not signed into ChatGPT. " + CodexBridgePlatformSupport.SignInHint;
                return false;
            }

            string accountType = ReadString(account, "type");
            if (!string.Equals(accountType, "chatgpt", StringComparison.OrdinalIgnoreCase))
            {
                error = "The installed ChatGPT app is not using a ChatGPT subscription account.";
                return false;
            }

            foundPlan = ReadString(account, "planType");
            return true;
        }

        private static bool TryValidateInitializeResponse(
            JsonElement result,
            out string foundUserAgent,
            out string error)
        {
            foundUserAgent = string.Empty;
            error = string.Empty;
            if (result.ValueKind != JsonValueKind.Object)
            {
                error = "initialize returned a non-object response.";
                return false;
            }

            string codexHome = ReadString(result, "codexHome");
            string platformFamily = ReadString(result, "platformFamily");
            string platformOs = ReadString(result, "platformOs");
            foundUserAgent = ReadString(result, "userAgent");
            if (string.IsNullOrWhiteSpace(codexHome) ||
                string.IsNullOrWhiteSpace(platformFamily) ||
                string.IsNullOrWhiteSpace(platformOs) ||
                string.IsNullOrWhiteSpace(foundUserAgent))
            {
                error = "initialize response is missing required protocol fields.";
                return false;
            }
            if (!string.Equals(platformOs, CodexBridgePlatformSupport.AppServerPlatform, StringComparison.OrdinalIgnoreCase))
            {
                error = "app-server reported unsupported platform '" + platformOs + "'.";
                return false;
            }
            return true;
        }

        private static void StartNextRequestLocked()
        {
            if (!serverReady || activeRequest != null || RequestQueue.Count == 0 || session == null) { return; }

            BridgeRequest request = RequestQueue.Dequeue();
            activeRequest = request;

            try
            {
                request.PrepareTemporaryImage(GetIsolatedWorkingDirectory());
            }
            catch (Exception ex)
            {
                CompleteActiveRequestLocked(BuildErrorResponse("Could not prepare the vision image: " + ex.Message));
                return;
            }

            var threadParams = new Dictionary<string, object?>
            {
                ["cwd"] = GetIsolatedWorkingDirectory(),
                ["approvalPolicy"] = "never",
                ["sandbox"] = "read-only",
                ["ephemeral"] = true,
                ["personality"] = "none",
                ["environments"] = Array.Empty<object>(),
                ["dynamicTools"] = Array.Empty<object>(),
                ["serviceName"] = "barotrauma-ai-npcs",
                ["config"] = isolatedThreadConfig,
                ["baseInstructions"] = "Act only as a text completion backend for a game. Return the requested answer and do not use tools or inspect the computer.",
                ["developerInstructions"] = "Do not execute commands, access files, browse, or mention this bridge. Produce only the answer requested by the user input."
            };
            if (!string.IsNullOrWhiteSpace(request.Model))
            {
                threadParams["model"] = request.Model;
            }
            if (!string.IsNullOrWhiteSpace(request.ServiceTier))
            {
                threadParams["serviceTier"] = request.ServiceTier;
            }

            SendRpcLocked("thread/start", threadParams,
                result =>
                {
                    lock (Sync)
                    {
                        if (activeRequest != request) { return; }
                        if (!TryReadNestedId(result, "thread", out string threadId))
                        {
                            CompleteActiveRequestLocked(BuildErrorResponse("ChatGPT did not return a thread id."));
                            return;
                        }
                        request.ThreadId = threadId;
                        StartTurnLocked(request);
                    }
                },
                errorMessage =>
                {
                    lock (Sync)
                    {
                        if (activeRequest == request)
                        {
                            CompleteActiveRequestLocked(BuildErrorResponse("Could not start a ChatGPT thread: " + errorMessage));
                        }
                    }
                });
        }

        private static void StartTurnLocked(BridgeRequest request)
        {
            var input = new List<object>
            {
                new Dictionary<string, object?>
                {
                    ["type"] = "text",
                    ["text"] = request.Prompt
                }
            };
            if (!string.IsNullOrWhiteSpace(request.TemporaryImagePath))
            {
                input.Add(new Dictionary<string, object?>
                {
                    ["type"] = "localImage",
                    ["path"] = request.TemporaryImagePath
                });
            }

            var turnParams = new Dictionary<string, object?>
            {
                ["threadId"] = request.ThreadId,
                ["input"] = input,
                ["summary"] = "none",
                ["personality"] = "none"
            };
            if (!string.IsNullOrWhiteSpace(request.ReasoningEffort))
            {
                turnParams["effort"] = request.ReasoningEffort;
            }

            SendRpcLocked("turn/start", turnParams,
                result =>
                {
                    lock (Sync)
                    {
                        if (activeRequest != request) { return; }
                        if (TryReadNestedId(result, "turn", out string turnId))
                        {
                            request.TurnId = turnId;
                        }
                    }
                },
                errorMessage =>
                {
                    lock (Sync)
                    {
                        if (activeRequest == request)
                        {
                            CompleteActiveRequestLocked(BuildErrorResponse("Could not start a ChatGPT turn: " + errorMessage));
                        }
                    }
                });
        }

        private static void HandleOutputLine(int generation, string line)
        {
            try
            {
                lock (Sync)
                {
                    if (generation != processGeneration || disposing) { return; }
                }
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (CodexJsonRpcProtocolGuard.TryCreateMethodNotFoundResponse(root, out string methodNotFoundResponse))
                {
                    ReflectionProcessRunner.InteractiveProcessSession? responseSession;
                    lock (Sync)
                    {
                        if (generation != processGeneration || disposing) { return; }
                        responseSession = session;
                    }
                    responseSession?.WriteLine(methodNotFoundResponse);
                    return;
                }

                if (root.TryGetProperty("id", out JsonElement idElement) && TryReadRpcId(idElement, out long id))
                {
                    lock (Sync)
                    {
                        if (generation != processGeneration || disposing) { return; }
                        if (!PendingRpcs.TryGetValue(id, out PendingRpc? pending)) { return; }
                        PendingRpcs.Remove(id);

                        if (root.TryGetProperty("error", out JsonElement rpcError) && rpcError.ValueKind != JsonValueKind.Null)
                        {
                            pending.OnError(ReadRpcError(rpcError));
                        }
                        else if (root.TryGetProperty("result", out JsonElement result))
                        {
                            pending.OnResult(result.Clone());
                        }
                        else
                        {
                            pending.OnError("response contained neither result nor error");
                        }
                    }
                    return;
                }

                if (root.TryGetProperty("method", out JsonElement methodElement))
                {
                    string method = methodElement.GetString() ?? string.Empty;
                    JsonElement parameters = root.TryGetProperty("params", out JsonElement value)
                        ? value.Clone()
                        : default;
                    HandleNotification(method, parameters);
                }
            }
            catch (Exception ex)
            {
                LuaCsLogger.LogMessage("[AI_NPC ChatGPT/FAIL] invalid app-server output: " + ex.Message);
            }
        }

        private static void HandleNotification(string method, JsonElement parameters)
        {
            lock (Sync)
            {
                BridgeRequest? request = activeRequest;
                if (request == null) { return; }

                if (method == "item/completed" &&
                    parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("item", out JsonElement item) &&
                    string.Equals(ReadString(item, "type"), "agentMessage", StringComparison.OrdinalIgnoreCase))
                {
                    string text = ReadString(item, "text");
                    string phase = ReadString(item, "phase");
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        request.LastAgentText = text;
                        if (string.Equals(phase, "final_answer", StringComparison.OrdinalIgnoreCase))
                        {
                            request.FinalAnswer = text;
                        }
                    }
                    return;
                }

                if (method != "turn/completed" || parameters.ValueKind != JsonValueKind.Object) { return; }
                if (!parameters.TryGetProperty("turn", out JsonElement turn))
                {
                    CompleteActiveRequestLocked(BuildErrorResponse("ChatGPT completed without turn details."));
                    return;
                }

                string status = ReadString(turn, "status");
                if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    string error = turn.TryGetProperty("error", out JsonElement turnError)
                        ? ReadRpcError(turnError)
                        : "turn status was " + (string.IsNullOrWhiteSpace(status) ? "unknown" : status);
                    CompleteActiveRequestLocked(BuildErrorResponse("ChatGPT turn failed: " + error));
                    return;
                }

                string answer = !string.IsNullOrWhiteSpace(request.FinalAnswer)
                    ? request.FinalAnswer
                    : request.LastAgentText;
                if (string.IsNullOrWhiteSpace(answer))
                {
                    if (request.AllowEmptyResponse)
                    {
                        CompleteActiveRequestLocked(BuildCompletionResponse(string.Empty));
                    }
                    else
                    {
                        string purpose = string.IsNullOrWhiteSpace(request.Purpose) ? "request" : request.Purpose;
                        CompleteActiveRequestLocked(BuildErrorResponse("ChatGPT returned an empty " + purpose + " response."));
                    }
                    return;
                }

                CompleteActiveRequestLocked(BuildCompletionResponse(answer));
            }
        }

        private static void HandleErrorLine(int generation, string line)
        {
            if (string.IsNullOrWhiteSpace(line)) { return; }
            lock (Sync)
            {
                if (generation != processGeneration || disposing) { return; }
            }
            if (line.IndexOf("Model personality requested but model_messages is missing", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return;
            }
            LuaCsLogger.LogMessage("[AI_NPC ChatGPT/app-server] " + line);
        }

        private static void HandleProcessExit(int generation)
        {
            lock (Sync)
            {
                if (disposing || generation != processGeneration) { return; }
                session = null;
                serverReady = false;
                serverStarting = false;
                PendingRpcs.Clear();
                FailServerLocked("ChatGPT app-server stopped unexpectedly.");
            }
        }

        private static void HandleStartupTimeout(int generation)
        {
            lock (Sync)
            {
                if (disposing || generation != processGeneration || serverReady || !serverStarting) { return; }
                FailServerLocked("ChatGPT app-server startup timed out after " +
                    (StartupTimeoutMilliseconds / 1000) + " seconds.");
            }
        }

        private static void HandleRequestTimeout(BridgeRequest request)
        {
            lock (Sync)
            {
                if (activeRequest != request)
                {
                    if (RemoveQueuedRequestLocked(request))
                    {
                        CompleteOnMainThread(request, BuildErrorResponse(
                            "ChatGPT request expired while waiting in the queue."));
                    }
                    return;
                }
                ReflectionProcessRunner.InteractiveProcessSession? oldSession = session;
                session = null;
                processGeneration++;
                serverReady = false;
                serverStarting = false;
                CancelStartupTimeoutLocked();
                PendingRpcs.Clear();
                CompleteActiveRequestLocked(BuildErrorResponse("ChatGPT request timed out."));
                oldSession?.Dispose();
                EnsureServerStartedLocked();
            }
        }

        private static bool RemoveQueuedRequestLocked(BridgeRequest target)
        {
            bool removed = false;
            int count = RequestQueue.Count;
            for (int i = 0; i < count; i++)
            {
                BridgeRequest request = RequestQueue.Dequeue();
                if (!removed && ReferenceEquals(request, target))
                {
                    removed = true;
                    continue;
                }
                RequestQueue.Enqueue(request);
            }
            return removed;
        }

        private static void CompleteActiveRequestLocked(string response)
        {
            BridgeRequest? request = activeRequest;
            activeRequest = null;
            if (request != null)
            {
                CompleteOnMainThread(request, response);
            }
            StartNextRequestLocked();
        }

        private static void CompleteOnMainThread(BridgeRequest request, string response)
        {
            request.DisposeResources();
            MainThreadQueue.Enqueue(() =>
            {
                lock (Sync) { lastResponse = response; }
                request.Callback();
            });
        }

        private static void FailServerLocked(string error)
        {
            ReflectionProcessRunner.InteractiveProcessSession? oldSession = session;
            session = null;
            processGeneration++;
            CancelStartupTimeoutLocked();
            PendingRpcs.Clear();
            isolatedThreadConfig = BuildBaseThreadConfig();
            SetStatusLocked(error, false);
            serverStarting = false;
            serverReady = false;
            modelsLoading = false;
            readyLogged = false;
            appServerUserAgent = string.Empty;
            compatibilityStatusText = error;
            modelsJson = string.Empty;
            loadedModelCount = 0;
            modelStatusText = error;
            FlushStatusCallbacksLocked();
            FlushModelCallbacksLocked();

            var failed = new List<BridgeRequest>();
            if (activeRequest != null)
            {
                failed.Add(activeRequest);
                activeRequest = null;
            }
            while (RequestQueue.Count > 0) { failed.Add(RequestQueue.Dequeue()); }
            foreach (BridgeRequest request in failed)
            {
                CompleteOnMainThread(request, BuildErrorResponse(error));
            }
            oldSession?.Dispose();
        }

        private static void CancelStartupTimeoutLocked()
        {
            startupTimeout?.Dispose();
            startupTimeout = null;
        }

        private static void SetStatusLocked(string text, bool connected)
        {
            statusText = text;
            lastError = connected ? string.Empty : text;
            serverReady = connected;
            if (!connected) { planType = string.Empty; }
        }

        private static void FlushStatusCallbacksLocked()
        {
            if (StatusCallbacks.Count == 0) { return; }
            Action[] callbacks = StatusCallbacks.ToArray();
            StatusCallbacks.Clear();
            foreach (Action callback in callbacks)
            {
                MainThreadQueue.Enqueue(callback);
            }
        }

        private static void FlushModelCallbacksLocked()
        {
            if (ModelCallbacks.Count == 0) { return; }
            Action[] callbacks = ModelCallbacks.ToArray();
            ModelCallbacks.Clear();
            foreach (Action callback in callbacks)
            {
                MainThreadQueue.Enqueue(callback);
            }
        }

        private static void SendRpcLocked(
            string method,
            object parameters,
            Action<JsonElement> onResult,
            Action<string> onError)
        {
            if (session == null)
            {
                onError("app-server process is not running");
                return;
            }

            long id = ++nextRpcId;
            PendingRpcs[id] = new PendingRpc(onResult, onError);
            string line = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["method"] = method,
                ["id"] = id,
                ["params"] = parameters
            });
            if (!session.WriteLine(line))
            {
                PendingRpcs.Remove(id);
                onError("failed to write request to app-server");
            }
        }

        private static void SendNotificationLocked(string method, object parameters)
        {
            if (session == null) { return; }
            string line = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["method"] = method,
                ["params"] = parameters
            });
            session.WriteLine(line);
        }

        private static string? FindInstalledExecutable(out string error)
        {
            error = string.Empty;
            if (CodexBridgePlatformSupport.IsLinux)
            {
                return CodexBridgeExecutableDiscovery.FindLinuxCodex(out error);
            }
            if (!CodexBridgePlatformSupport.IsWindows)
            {
                error = "This operating system is not supported by the Codex bridge.";
                return null;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                error = "Windows local application data could not be resolved.";
                return null;
            }

            string[] roots =
            {
                Path.Combine(localAppData, "OpenAI", "ChatGPT", "bin"),
                Path.Combine(localAppData, "OpenAI", "Codex", "bin")
            };

            var candidates = new List<string>();
            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) { continue; }
                try { candidates.AddRange(Directory.EnumerateFiles(root, "codex.exe", SearchOption.AllDirectories)); }
                catch { }
            }

            string? found = candidates
                .Where(IsOpenAiSignedExecutable)
                .OrderByDescending(path => File.GetLastWriteTimeUtc(path))
                .FirstOrDefault();
            if (found == null)
            {
                error = "No OpenAI-signed codex.exe was found in the ChatGPT or Codex Desktop installation folders.";
            }
            return found;
        }

        private static bool IsOpenAiSignedExecutable(string path)
        {
            try
            {
                using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
                return certificate.Subject.IndexOf("OpenAI", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static string GetIsolatedWorkingDirectory()
        {
            string directory = Path.Combine(CodexBridgeRuntimePaths.PrivateRuntimeDirectory, "working");
            Directory.CreateDirectory(directory);
            return directory;
        }

        private static string BuildExecutableNotFoundStatus()
        {
            string hint = CodexBridgePlatformSupport.IsLinux
                ? "Install the official Codex CLI, ensure it is on an absolute PATH entry, and run 'codex login'."
                : "Install ChatGPT or Codex Desktop and sign in.";
            string detail = string.IsNullOrWhiteSpace(executableDiscoveryError)
                ? string.Empty
                : " " + executableDiscoveryError;
            return CodexBridgePlatformSupport.InstallationLabel + " was not found. " + hint + detail;
        }

        private static string BuildCompletionResponse(string content)
        {
            return JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        message = new { role = "assistant", content },
                        finish_reason = "stop"
                    }
                }
            }, LuaJsonOptions);
        }

        private static Dictionary<string, object?> BuildBaseThreadConfig()
        {
            return new Dictionary<string, object?>
            {
                ["web_search"] = "disabled",
                ["include_apps_instructions"] = false,
                ["include_environment_context"] = false,
                ["include_permissions_instructions"] = false,
                ["apps"] = new Dictionary<string, object?>
                {
                    ["_default"] = new Dictionary<string, object?>
                    {
                        ["enabled"] = false,
                        ["open_world_enabled"] = false,
                        ["destructive_enabled"] = false
                    }
                }
            };
        }

        private static Dictionary<string, object?> BuildIsolatedThreadConfig(JsonElement result, out int disabledMcpCount)
        {
            var config = BuildBaseThreadConfig();
            var disabledServers = new Dictionary<string, object?>();
            disabledMcpCount = 0;

            if (result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("config", out JsonElement effectiveConfig) &&
                effectiveConfig.ValueKind == JsonValueKind.Object)
            {
                if (effectiveConfig.TryGetProperty("mcp_servers", out JsonElement mcpServers) &&
                    mcpServers.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty server in mcpServers.EnumerateObject())
                    {
                        disabledServers[server.Name] = new Dictionary<string, object?> { ["enabled"] = false };
                        disabledMcpCount++;
                    }
                }

                if (effectiveConfig.TryGetProperty("apps", out JsonElement apps) && apps.ValueKind == JsonValueKind.Object)
                {
                    var disabledApps = (Dictionary<string, object?>)config["apps"]!;
                    foreach (JsonProperty app in apps.EnumerateObject())
                    {
                        if (app.Name == "_default") { continue; }
                        disabledApps[app.Name] = new Dictionary<string, object?>
                        {
                            ["enabled"] = false,
                            ["open_world_enabled"] = false,
                            ["destructive_enabled"] = false
                        };
                    }
                }
            }

            config["mcp_servers"] = disabledServers;
            return config;
        }

        private static string BuildErrorResponse(string error)
        {
            LuaCsLogger.LogMessage("[AI_NPC ChatGPT/FAIL] " + error);
            return JsonSerializer.Serialize(new { ai_npc_bridge_error = error }, LuaJsonOptions);
        }

        private static string ReadString(JsonElement value, string property)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out JsonElement item))
            {
                return string.Empty;
            }
            return item.ValueKind == JsonValueKind.String ? item.GetString() ?? string.Empty : item.ToString();
        }

        private static bool TryReadNestedId(JsonElement result, string property, out string id)
        {
            id = string.Empty;
            if (result.ValueKind != JsonValueKind.Object ||
                !result.TryGetProperty(property, out JsonElement nested) ||
                nested.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            id = ReadString(nested, "id");
            return !string.IsNullOrWhiteSpace(id);
        }

        private static bool TryReadRpcId(JsonElement value, out long id)
        {
            if (value.ValueKind == JsonValueKind.Number) { return value.TryGetInt64(out id); }
            if (value.ValueKind == JsonValueKind.String) { return long.TryParse(value.GetString(), out id); }
            id = 0;
            return false;
        }

        private static string ReadRpcError(JsonElement error)
        {
            if (error.ValueKind == JsonValueKind.Object)
            {
                string message = ReadString(error, "message");
                if (!string.IsNullOrWhiteSpace(message)) { return message; }
            }
            return error.ToString();
        }

        private static string FormatPlanName(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
            return char.ToUpperInvariant(value[0]) + value.Substring(1);
        }

        private sealed class PendingRpc
        {
            public readonly Action<JsonElement> OnResult;
            public readonly Action<string> OnError;

            public PendingRpc(Action<JsonElement> onResult, Action<string> onError)
            {
                OnResult = onResult;
                OnError = onError;
            }
        }

        private sealed class BridgeRequest
        {
            public readonly string Prompt;
            public readonly string ImageBase64;
            public readonly string Model;
            public readonly string ReasoningEffort;
            public readonly string ServiceTier;
            public readonly string Purpose;
            public readonly bool AllowEmptyResponse;
            public readonly Action Callback;
            public string ThreadId = string.Empty;
            public string TurnId = string.Empty;
            public string LastAgentText = string.Empty;
            public string FinalAnswer = string.Empty;
            public string TemporaryImagePath = string.Empty;
            public System.Threading.Timer? Timeout;

            public BridgeRequest(
                string prompt,
                string imageBase64,
                string model,
                string reasoningEffort,
                string serviceTier,
                string purpose,
                bool allowEmptyResponse,
                Action callback)
            {
                Prompt = prompt;
                ImageBase64 = imageBase64;
                Model = model;
                ReasoningEffort = reasoningEffort;
                ServiceTier = serviceTier;
                Purpose = purpose;
                AllowEmptyResponse = allowEmptyResponse;
                Callback = callback;
            }

            public void PrepareTemporaryImage(string directory)
            {
                if (string.IsNullOrWhiteSpace(ImageBase64)) { return; }
                string encoded = ImageBase64;
                string extension = ".png";
                int comma = encoded.IndexOf(',');
                if (encoded.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
                {
                    string mediaType = encoded.Substring(5, comma - 5);
                    int separator = mediaType.IndexOf(';');
                    if (separator >= 0) { mediaType = mediaType.Substring(0, separator); }
                    if (mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase) ||
                        mediaType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        extension = ".jpg";
                    }
                    encoded = encoded.Substring(comma + 1);
                }
                byte[] bytes = Convert.FromBase64String(encoded);
                TemporaryImagePath = Path.Combine(directory, "vision_" + Guid.NewGuid().ToString("N") + extension);
                File.WriteAllBytes(TemporaryImagePath, bytes);
            }

            public void DisposeTemporaryImage()
            {
                if (string.IsNullOrWhiteSpace(TemporaryImagePath)) { return; }
                try { File.Delete(TemporaryImagePath); } catch { }
                TemporaryImagePath = string.Empty;
            }

            public void DisposeResources()
            {
                Timeout?.Dispose();
                Timeout = null;
                DisposeTemporaryImage();
            }
        }
    }
}
