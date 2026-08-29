using Barotrauma;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Xna.Framework;

namespace AI_NPCs
{
    public static class ReflectionProcessRunner
    {
        private static readonly Type? ProcessType =
            AppDomain.CurrentDomain.GetAssemblies().SelectMany(SafeTypes)
            .FirstOrDefault(t => t.FullName == "System.Diagnostics.Process") ??
            Type.GetType("System.Diagnostics.Process, System.Diagnostics.Process");

        private static readonly Type? PsiType =
            AppDomain.CurrentDomain.GetAssemblies().SelectMany(SafeTypes)
            .FirstOrDefault(t => t.FullName == "System.Diagnostics.ProcessStartInfo") ??
            Type.GetType("System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process");

        public sealed class InteractiveProcessSession : IDisposable
        {
            private readonly Type processType;
            private readonly object process;
            private readonly TextWriter standardInput;
            private readonly TextReader standardOutput;
            private readonly TextReader standardError;
            private readonly Action<string>? onOutput;
            private readonly Action<string>? onError;
            private readonly Action? onExit;
            private readonly object writeLock = new object();
            private int stopped;
            private int exitNotified;

            internal InteractiveProcessSession(
                Type processType,
                object process,
                TextWriter standardInput,
                TextReader standardOutput,
                TextReader standardError,
                Action<string>? onOutput,
                Action<string>? onError,
                Action? onExit)
            {
                this.processType = processType;
                this.process = process;
                this.standardInput = standardInput;
                this.standardOutput = standardOutput;
                this.standardError = standardError;
                this.onOutput = onOutput;
                this.onError = onError;
                this.onExit = onExit;

                var stdoutThread = new Thread(ReadStandardOutput)
                {
                    IsBackground = true,
                    Name = "AI NPCs interactive process stdout"
                };
                var stderrThread = new Thread(ReadStandardError)
                {
                    IsBackground = true,
                    Name = "AI NPCs interactive process stderr"
                };
                stdoutThread.Start();
                stderrThread.Start();
            }

            public bool WriteLine(string line)
            {
                if (Volatile.Read(ref stopped) != 0) { return false; }
                try
                {
                    lock (writeLock)
                    {
                        standardInput.WriteLine(line ?? string.Empty);
                        standardInput.Flush();
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    onError?.Invoke("Failed to write to process stdin: " + ex.Message);
                    return false;
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref stopped, 1) != 0) { return; }
                try { standardInput.Dispose(); } catch { }

                try
                {
                    bool hasExited = (bool?)processType.GetProperty("HasExited")?.GetValue(process) ?? true;
                    if (!hasExited)
                    {
                        MethodInfo? killTree = processType.GetMethod("Kill", new[] { typeof(bool) });
                        if (killTree != null)
                        {
                            killTree.Invoke(process, new object[] { true });
                        }
                        else
                        {
                            processType.GetMethod("Kill", Type.EmptyTypes)?.Invoke(process, null);
                        }
                    }
                }
                catch { }
            }

            private void ReadStandardOutput()
            {
                try
                {
                    string? line;
                    while ((line = standardOutput.ReadLine()) != null)
                    {
                        if (line.Length > 0) { onOutput?.Invoke(line); }
                    }
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref stopped) == 0)
                    {
                        onError?.Invoke("Failed to read process stdout: " + ex.Message);
                    }
                }
                finally
                {
                    NotifyExit();
                }
            }

            private void ReadStandardError()
            {
                try
                {
                    string? line;
                    while ((line = standardError.ReadLine()) != null)
                    {
                        if (line.Length > 0) { onError?.Invoke(line); }
                    }
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref stopped) == 0)
                    {
                        onError?.Invoke("Failed to read process stderr: " + ex.Message);
                    }
                }
            }

            private void NotifyExit()
            {
                if (Interlocked.Exchange(ref exitNotified, 1) == 0)
                {
                    onExit?.Invoke();
                }
            }
        }

        public static InteractiveProcessSession? StartInteractiveProcess(
            string exePath,
            string arguments,
            string? workingDirectory,
            Action<string>? onOutput,
            Action<string>? onError,
            Action? onExit,
            out string? error)
        {
            error = null;
            object? process = null;
            try
            {
                if (ProcessType == null || PsiType == null)
                {
                    error = "Failed to find required process types.";
                    return null;
                }

                object? psi = Activator.CreateInstance(PsiType);
                if (psi == null)
                {
                    error = "Failed to create ProcessStartInfo.";
                    return null;
                }

                PsiType.GetProperty("FileName")?.SetValue(psi, exePath);
                PsiType.GetProperty("Arguments")?.SetValue(psi, arguments);
                PsiType.GetProperty("UseShellExecute")?.SetValue(psi, false);
                PsiType.GetProperty("RedirectStandardOutput")?.SetValue(psi, true);
                PsiType.GetProperty("RedirectStandardError")?.SetValue(psi, true);
                PsiType.GetProperty("RedirectStandardInput")?.SetValue(psi, true);
                PsiType.GetProperty("CreateNoWindow")?.SetValue(psi, true);
                var utf8NoBom = new UTF8Encoding(false);
                PsiType.GetProperty("StandardInputEncoding")?.SetValue(psi, utf8NoBom);
                PsiType.GetProperty("StandardOutputEncoding")?.SetValue(psi, utf8NoBom);
                PsiType.GetProperty("StandardErrorEncoding")?.SetValue(psi, utf8NoBom);
                if (!string.IsNullOrWhiteSpace(workingDirectory))
                {
                    PsiType.GetProperty("WorkingDirectory")?.SetValue(psi, workingDirectory);
                }

                process = Activator.CreateInstance(ProcessType);
                if (process == null)
                {
                    error = "Failed to create Process.";
                    return null;
                }

                ProcessType.GetProperty("StartInfo")?.SetValue(process, psi);
                object? startResult = ProcessType.GetMethod("Start", Type.EmptyTypes)?.Invoke(process, null);
                if (startResult is bool started && !started)
                {
                    error = "Process.Start returned false.";
                    TryTerminateProcess(process);
                    return null;
                }

                var stdin = ProcessType.GetProperty("StandardInput")?.GetValue(process) as TextWriter;
                var stdout = ProcessType.GetProperty("StandardOutput")?.GetValue(process) as TextReader;
                var stderr = ProcessType.GetProperty("StandardError")?.GetValue(process) as TextReader;
                if (stdin == null || stdout == null || stderr == null)
                {
                    error = "Failed to acquire redirected process streams.";
                    TryTerminateProcess(process);
                    return null;
                }

                return new InteractiveProcessSession(ProcessType, process, stdin, stdout, stderr, onOutput, onError, onExit);
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                TryTerminateProcess(process);
                return null;
            }
        }

        public static bool OpenShellPath(string path, out string? error)
        {
            error = null;
            object? process = null;
            try
            {
                if (ProcessType == null || PsiType == null)
                {
                    error = "Failed to find required process types.";
                    return false;
                }

                object? psi = Activator.CreateInstance(PsiType);
                if (psi == null)
                {
                    error = "Failed to create ProcessStartInfo.";
                    return false;
                }

                PsiType.GetProperty("FileName")?.SetValue(psi, Path.GetFullPath(path));
                PsiType.GetProperty("UseShellExecute")?.SetValue(psi, true);
                process = Activator.CreateInstance(ProcessType);
                if (process == null)
                {
                    error = "Failed to create Process.";
                    return false;
                }

                ProcessType.GetProperty("StartInfo")?.SetValue(process, psi);
                object? startResult = ProcessType.GetMethod("Start", Type.EmptyTypes)?.Invoke(process, null);
                if (startResult is bool started && !started)
                {
                    error = "Process.Start returned false.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
                return false;
            }
        }

        private static void TryTerminateProcess(object? process)
        {
            if (process == null || ProcessType == null) { return; }
            try
            {
                MethodInfo? killTree = ProcessType.GetMethod("Kill", new[] { typeof(bool) });
                if (killTree != null)
                {
                    killTree.Invoke(process, new object[] { true });
                }
                else
                {
                    ProcessType.GetMethod("Kill", Type.EmptyTypes)?.Invoke(process, null);
                }
            }
            catch { }
        }

        private sealed class ProcessDataForwarder
        {
            private readonly Action<string>? callback;

            public ProcessDataForwarder(Action<string>? callback)
            {
                this.callback = callback;
            }

            // Reflection binds this instance method to DataReceivedEventHandler.
            public void Handle(object sender, object eventArgs)
            {
                string? data = eventArgs.GetType().GetProperty("Data")?.GetValue(eventArgs) as string;
                if (!string.IsNullOrEmpty(data)) { callback?.Invoke(data); }
            }
        }

        public static void StartProcess(
            bool debug,
            string exePath,
            string arguments,
            Action? onExit = null,
            Action<int>? onExitWithCode = null,
            Action<string>? onOutput = null,
            Action<string>? onError = null,
            Action<object>? storeProcess = null,
            int timeoutMilliseconds = 0)
        {
            int exitNotified = 0;
            System.Threading.Timer? processTimeout = null;
            void NotifyExitOnce(int exitCode)
            {
                if (Interlocked.Exchange(ref exitNotified, 1) != 0) { return; }
                try { processTimeout?.Dispose(); } catch { }
                try { onExitWithCode?.Invoke(exitCode); }
                catch (Exception ex)
                {
                    DebugConsole.NewMessage(
                        "[ReflectionProcessRunner] Exit-code callback failed: " + ex.Message,
                        Color.Red);
                }
                try { onExit?.Invoke(); }
                catch (Exception ex)
                {
                    DebugConsole.NewMessage(
                        "[ReflectionProcessRunner] Exit callback failed: " + ex.Message,
                        Color.Red);
                }
            }

            object? process = null;
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();

                //var ProcessType = assemblies.SelectMany(a => SafeTypes(a)).FirstOrDefault(t => t.FullName == "System.Diagnostics.Process");
                //var PsiType = assemblies.SelectMany(a => SafeTypes(a)).FirstOrDefault(t => t.FullName == "System.Diagnostics.ProcessStartInfo");

                if (ProcessType == null || PsiType == null)
                {
                    DebugConsole.NewMessage("[ReflectionProcessRunner] Failed to find required types.", Color.Red);
                    NotifyExitOnce(-1);
                    return;
                }

                var psi = Activator.CreateInstance(PsiType);
                PsiType.GetProperty("FileName")?.SetValue(psi, exePath);
                PsiType.GetProperty("Arguments")?.SetValue(psi, arguments);
                PsiType.GetProperty("UseShellExecute")?.SetValue(psi, false);
                PsiType.GetProperty("RedirectStandardOutput")?.SetValue(psi, true);
                PsiType.GetProperty("RedirectStandardError")?.SetValue(psi, true);
                PsiType.GetProperty("RedirectStandardInput")?.SetValue(psi, true); // <-- required for 'q'
                PsiType.GetProperty("CreateNoWindow")?.SetValue(psi, true);

                process = Activator.CreateInstance(ProcessType);
                if (process == null)
                {
                    DebugConsole.NewMessage("[ReflectionProcessRunner] Failed to create Process.", Color.Red);
                    NotifyExitOnce(-1);
                    return;
                }

                // Store it if a handler is provided
                storeProcess?.Invoke(process);

                ProcessType.GetProperty("StartInfo")?.SetValue(process, psi);
                ProcessType.GetProperty("EnableRaisingEvents")?.SetValue(process, true);

                if (onOutput != null)
                {
                    EventInfo? outputEvent = ProcessType.GetEvent("OutputDataReceived");
                    if (outputEvent != null)
                    {
                        if (debug) DebugConsole.NewMessage("[ReflectionProcessRunner] Attached OutputDataReceived event", Color.Gray);
                        var handlerType = outputEvent.EventHandlerType;
                        var forwarder = new ProcessDataForwarder(onOutput);
                        var method = typeof(ProcessDataForwarder).GetMethod(nameof(ProcessDataForwarder.Handle));
                        if (handlerType != null && method != null)
                        {
                            Delegate handler = Delegate.CreateDelegate(handlerType, forwarder, method);
                            outputEvent.AddEventHandler(process, handler);
                        }
                    }
                }

                if (onError != null)
                {
                    EventInfo? errorEvent = ProcessType.GetEvent("ErrorDataReceived");
                    if (errorEvent != null)
                    {
                        if (debug) DebugConsole.NewMessage("[ReflectionProcessRunner] Attached ErrorDataReceived event", Color.Gray);
                        var handlerType = errorEvent.EventHandlerType;
                        var forwarder = new ProcessDataForwarder(onError);
                        var method = typeof(ProcessDataForwarder).GetMethod(nameof(ProcessDataForwarder.Handle));
                        if (handlerType != null && method != null)
                        {
                            Delegate handler = Delegate.CreateDelegate(handlerType, forwarder, method);
                            errorEvent.AddEventHandler(process, handler);
                        }
                    }
                }

                if (debug) DebugConsole.NewMessage("[ReflectionProcessRunner] Starting process", Color.Gray);
                object? startResult = ProcessType.GetMethod("Start", Type.EmptyTypes)?.Invoke(process, null);
                if (startResult is bool started && !started)
                {
                    DebugConsole.NewMessage("[ReflectionProcessRunner] Process.Start returned false.", Color.Red);
                    TryTerminateProcess(process);
                    NotifyExitOnce(-1);
                    try { (process as IDisposable)?.Dispose(); } catch { }
                    return;
                }
                ProcessType.GetMethod("BeginOutputReadLine", Type.EmptyTypes)?.Invoke(process, null);
                ProcessType.GetMethod("BeginErrorReadLine", Type.EmptyTypes)?.Invoke(process, null);

                // Observe completion only after both asynchronous readers have started. The
                // parameterless WaitForExit also waits for their final callbacks to drain.
                object startedProcess = process;
                if (timeoutMilliseconds > 0)
                {
                    processTimeout = new System.Threading.Timer(_ =>
                    {
                        if (Volatile.Read(ref exitNotified) != 0) { return; }
                        DebugConsole.NewMessage(
                            "[ReflectionProcessRunner] Process timed out and will be stopped.",
                            Color.Red);
                        TryTerminateProcess(startedProcess);
                    }, null, timeoutMilliseconds, Timeout.Infinite);
                }
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    int exitCode = -1;
                    try
                    {
                        ProcessType.GetMethod("WaitForExit", Type.EmptyTypes)?.Invoke(startedProcess, null);
                        exitCode = (int?)ProcessType.GetProperty("ExitCode")?.GetValue(startedProcess) ?? -1;
                    }
                    catch (Exception ex)
                    {
                        if (debug)
                        {
                            DebugConsole.NewMessage(
                                "[ReflectionProcessRunner] Failed to read process exit: " + ex.Message,
                                Color.Red);
                        }
                    }
                    finally
                    {
                        NotifyExitOnce(exitCode);
                        try { (startedProcess as IDisposable)?.Dispose(); } catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                DebugConsole.NewMessage("[ReflectionProcessRunner] Exception: " + ex.Message, Color.Red);
                // Queued callers must always be released, including process-start failures.
                TryTerminateProcess(process);
                NotifyExitOnce(-1);
                try { (process as IDisposable)?.Dispose(); } catch { }
            }
        }

        private static Type[] SafeTypes(Assembly asm)
        {
            try { return asm.GetTypes(); } catch { return Array.Empty<Type>(); }
        }

        /*public static int StartProcessWithPid(bool debug, string exePath, string arguments, out object processObj, Action<string>? onOutput = null, Action<string>? onError = null)
        {
            processObj = null;

            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                //var ProcessType = assemblies.SelectMany(a => SafeTypes(a)).FirstOrDefault(t => t.FullName == "System.Diagnostics.Process");
                //var PsiType = assemblies.SelectMany(a => SafeTypes(a)).FirstOrDefault(t => t.FullName == "System.Diagnostics.ProcessStartInfo");

                if (ProcessType == null || PsiType == null)
                {
                    DebugConsole.NewMessage("[ReflectionProcessRunner] Failed to find required types.", Color.Red);
                    return -1;
                }

                var psi = Activator.CreateInstance(PsiType);
                PsiType.GetProperty("FileName")?.SetValue(psi, exePath);
                PsiType.GetProperty("Arguments")?.SetValue(psi, arguments);
                PsiType.GetProperty("UseShellExecute")?.SetValue(psi, false);
                PsiType.GetProperty("RedirectStandardOutput")?.SetValue(psi, true);
                PsiType.GetProperty("RedirectStandardError")?.SetValue(psi, true);
                PsiType.GetProperty("RedirectStandardInput")?.SetValue(psi, true);
                PsiType.GetProperty("CreateNoWindow")?.SetValue(psi, true);

                var process = Activator.CreateInstance(ProcessType);
                ProcessType.GetProperty("StartInfo")?.SetValue(process, psi);
                ProcessType.GetProperty("EnableRaisingEvents")?.SetValue(process, true);

                ProcessType.GetMethod("Start", Type.EmptyTypes)?.Invoke(process, null);
                ProcessType.GetMethod("BeginOutputReadLine", Type.EmptyTypes)?.Invoke(process, null);
                ProcessType.GetMethod("BeginErrorReadLine", Type.EmptyTypes)?.Invoke(process, null);

                if (onOutput != null)
                {
                    var handlerType = ProcessType.GetEvent("OutputDataReceived")?.EventHandlerType;
                    var method = typeof(ReflectionProcessRunner).GetMethod(nameof(HandleOutput), BindingFlags.Static | BindingFlags.NonPublic);
                    if (handlerType != null && method != null)
                    {
                        var handler = Delegate.CreateDelegate(handlerType, method);
                        ProcessType.GetEvent("OutputDataReceived")?.AddEventHandler(process, handler);
                        _outputCallback = onOutput;
                    }
                }

                if (onError != null)
                {
                    var handlerType = ProcessType.GetEvent("ErrorDataReceived")?.EventHandlerType;
                    var method = typeof(ReflectionProcessRunner).GetMethod(nameof(HandleError), BindingFlags.Static | BindingFlags.NonPublic);
                    if (handlerType != null && method != null)
                    {
                        var handler = Delegate.CreateDelegate(handlerType, method);
                        ProcessType.GetEvent("ErrorDataReceived")?.AddEventHandler(process, handler);
                        _errorCallback = onError;
                    }
                }

                processObj = process;
                return (int)ProcessType.GetProperty("Id")?.GetValue(process);
            }
            catch (Exception ex)
            {
                DebugConsole.NewMessage("[ReflectionProcessRunner] Exception: " + ex.Message, Color.Red);
                return -1;
            }
        }

        public static void StopProcessWithQ(object process)
        {
            try
            {
                var ProcessType = process.GetType();
                var stdin = ProcessType.GetProperty("StandardInput")?.GetValue(process);
                var writeMethod = stdin?.GetType().GetMethod("WriteLine", new[] { typeof(string) });
                writeMethod?.Invoke(stdin, new object[] { "q" });
            }
            catch (Exception ex)
            {   
                DebugConsole.NewMessage("[ReflectionProcessRunner] Failed to send 'q' to process: " + ex.Message, Color.Red);
            }
        }*/
    }
}
