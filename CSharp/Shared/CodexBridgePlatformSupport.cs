using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace AI_NPCs
{
    internal static class CodexBridgePlatformSupport
    {
        internal static bool IsWindows => OperatingSystem.IsWindows();
        internal static bool IsLinux => OperatingSystem.IsLinux();

        internal static string AppServerPlatform =>
            IsWindows ? "windows" :
            IsLinux ? "linux" :
            "unsupported";

        internal static string InstallationLabel =>
            IsLinux ? "Codex CLI" : "ChatGPT/Codex desktop installation";

        internal static string SignInHint => IsLinux
            ? "Run 'codex login' as the same Unix account that runs Barotrauma."
            : "Open ChatGPT or Codex Desktop and sign in first.";
    }

    internal static class CodexBridgeExecutableDiscovery
    {
        internal const string OverrideEnvironmentVariable = "AI_NPCS_CODEX_PATH";

        internal static string? FindLinuxCodex(out string error)
        {
            error = string.Empty;
            if (!OperatingSystem.IsLinux())
            {
                error = "Linux Codex discovery was requested on a non-Linux host.";
                return null;
            }

            string? explicitPath = Environment.GetEnvironmentVariable(OverrideEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(explicitPath))
            {
                if (TryResolveTrustedLinuxExecutable(explicitPath, out string resolved, out string reason))
                {
                    return resolved;
                }

                error = OverrideEnvironmentVariable + " was rejected: " + reason;
                return null;
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string? path = Environment.GetEnvironmentVariable("PATH");
            var rejected = new List<string>();
            foreach (string candidate in EnumerateLinuxCandidates(home, path))
            {
                if (TryResolveTrustedLinuxExecutable(candidate, out string resolved, out string reason))
                {
                    return resolved;
                }

                if (File.Exists(candidate) && rejected.Count < 3)
                {
                    rejected.Add(candidate + " (" + reason + ")");
                }
            }

            error = rejected.Count == 0
                ? "No Codex CLI executable was found in absolute PATH entries or ~/.local/bin."
                : "Codex CLI candidates were rejected: " + string.Join("; ", rejected);
            return null;
        }

        internal static IEnumerable<string> EnumerateLinuxCandidates(string? home, string? path)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            if (!string.IsNullOrEmpty(path))
            {
                foreach (string entry in path.Split(Path.PathSeparator))
                {
                    if (entry.Length == 0 || !Path.IsPathRooted(entry))
                    {
                        continue;
                    }

                    string candidate;
                    try
                    {
                        candidate = Path.GetFullPath(Path.Combine(entry, "codex"));
                    }
                    catch (Exception ex) when (
                        ex is ArgumentException ||
                        ex is NotSupportedException ||
                        ex is PathTooLongException)
                    {
                        continue;
                    }

                    if (seen.Add(candidate))
                    {
                        yield return candidate;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(home) && Path.IsPathRooted(home))
            {
                string candidate;
                try
                {
                    candidate = Path.GetFullPath(Path.Combine(home, ".local", "bin", "codex"));
                }
                catch (Exception ex) when (
                    ex is ArgumentException ||
                    ex is NotSupportedException ||
                    ex is PathTooLongException)
                {
                    yield break;
                }

                if (seen.Add(candidate))
                {
                    yield return candidate;
                }
            }
        }

        [SupportedOSPlatform("linux")]
        internal static bool TryResolveTrustedLinuxExecutable(
            string? candidate,
            out string resolvedPath,
            out string reason)
        {
            resolvedPath = string.Empty;
            reason = string.Empty;
            if (!OperatingSystem.IsLinux())
            {
                reason = "the host is not Linux";
                return false;
            }
            if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathRooted(candidate))
            {
                reason = "the path is empty or relative";
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(candidate);
                if (!File.Exists(fullPath))
                {
                    reason = "the file does not exist";
                    return false;
                }

                var info = new FileInfo(fullPath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo? target = info.ResolveLinkTarget(true);
                    if (target == null)
                    {
                        reason = "the symbolic-link target could not be resolved";
                        return false;
                    }
                    fullPath = Path.GetFullPath(target.FullName);
                    info = new FileInfo(fullPath);
                }

                if (!info.Exists || (info.Attributes & FileAttributes.Directory) != 0)
                {
                    reason = "the resolved target is not a regular file";
                    return false;
                }
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    reason = "the resolved target is still a symbolic link";
                    return false;
                }

                UnixFileMode mode = File.GetUnixFileMode(fullPath);
                UnixFileMode executableBits =
                    UnixFileMode.UserExecute |
                    UnixFileMode.GroupExecute |
                    UnixFileMode.OtherExecute;
                UnixFileMode unsafeWriteBits =
                    UnixFileMode.GroupWrite |
                    UnixFileMode.OtherWrite;
                if ((mode & executableBits) == 0)
                {
                    reason = "the file has no executable bit";
                    return false;
                }
                if ((mode & unsafeWriteBits) != 0)
                {
                    reason = "the file is writable by group or other users";
                    return false;
                }
                if (!HasSecureDirectoryChain(Path.GetDirectoryName(fullPath), out reason))
                {
                    return false;
                }

                resolvedPath = fullPath;
                return true;
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is IOException ||
                ex is NotSupportedException ||
                ex is PlatformNotSupportedException ||
                ex is UnauthorizedAccessException)
            {
                reason = ex.GetBaseException().Message;
                return false;
            }
        }

        [SupportedOSPlatform("linux")]
        private static bool HasSecureDirectoryChain(string? directory, out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
            {
                reason = "the executable directory is not absolute";
                return false;
            }

            DirectoryInfo? current;
            try
            {
                current = new DirectoryInfo(Path.GetFullPath(directory));
            }
            catch (Exception ex) when (
                ex is ArgumentException ||
                ex is NotSupportedException ||
                ex is PathTooLongException)
            {
                reason = ex.GetBaseException().Message;
                return false;
            }

            while (current != null)
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(current.FullName);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        reason = "directory path contains a symbolic link: " + current.FullName;
                        return false;
                    }

                    UnixFileMode mode = File.GetUnixFileMode(current.FullName);
                    UnixFileMode unsafeWriteBits =
                        UnixFileMode.GroupWrite |
                        UnixFileMode.OtherWrite;
                    if ((mode & unsafeWriteBits) != 0)
                    {
                        reason = "directory is writable by group or other users: " + current.FullName;
                        return false;
                    }
                }
                catch (Exception ex) when (
                    ex is IOException ||
                    ex is NotSupportedException ||
                    ex is PlatformNotSupportedException ||
                    ex is UnauthorizedAccessException)
                {
                    reason = ex.GetBaseException().Message;
                    return false;
                }

                current = current.Parent;
            }

            return true;
        }
    }

    internal static class CodexBridgeRuntimePaths
    {
        private static readonly Lazy<string> RuntimeDirectory =
            new Lazy<string>(CreatePrivateRuntimeDirectory, true);

        internal static string PrivateRuntimeDirectory => RuntimeDirectory.Value;

        internal static string CreatePrivateRuntimeDirectory()
        {
            if (OperatingSystem.IsLinux())
            {
                string? xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
                if (!string.IsNullOrWhiteSpace(xdgRuntime) &&
                    Path.IsPathRooted(xdgRuntime) &&
                    Directory.Exists(xdgRuntime) &&
                    IsOwnerOnlyDirectory(xdgRuntime))
                {
                    try
                    {
                        return CreatePrivateDirectoryUnder(Path.GetFullPath(xdgRuntime));
                    }
                    catch (Exception ex) when (
                        ex is IOException ||
                        ex is UnauthorizedAccessException)
                    {
                        // Fall back to a random owner-only directory under the OS temp root.
                    }
                }
            }

            return CreatePrivateDirectoryUnder(Path.GetFullPath(Path.GetTempPath()));
        }

        private static string CreatePrivateDirectoryUnder(string baseDirectory)
        {
            Directory.CreateDirectory(baseDirectory);
            for (int attempt = 0; attempt < 16; attempt++)
            {
                string candidate = Path.Combine(
                    baseDirectory,
                    "ai-npcs-codex-" + Environment.ProcessId.ToString() + "-" + CreateRandomSuffix());
                if (Directory.Exists(candidate) || File.Exists(candidate))
                {
                    continue;
                }

                UnixFileMode ownerOnly =
                    UnixFileMode.UserRead |
                    UnixFileMode.UserWrite |
                    UnixFileMode.UserExecute;
                if (OperatingSystem.IsWindows())
                {
                    Directory.CreateDirectory(candidate);
                    return candidate;
                }

                Directory.CreateDirectory(candidate, ownerOnly);
                try
                {
                    File.SetUnixFileMode(candidate, ownerOnly);
                    if (!IsOwnerOnlyDirectory(candidate))
                    {
                        throw new IOException("The Codex bridge runtime directory is not owner-only.");
                    }
                    return candidate;
                }
                catch
                {
                    try { Directory.Delete(candidate, false); } catch { }
                    throw;
                }
            }

            throw new IOException("Could not allocate a private Codex bridge runtime directory.");
        }

        [UnsupportedOSPlatform("windows")]
        private static bool IsOwnerOnlyDirectory(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                UnixFileMode mode = File.GetUnixFileMode(path);
                UnixFileMode disallowed =
                    UnixFileMode.GroupRead |
                    UnixFileMode.GroupWrite |
                    UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead |
                    UnixFileMode.OtherWrite |
                    UnixFileMode.OtherExecute;
                return (mode & disallowed) == 0;
            }
            catch (Exception ex) when (
                ex is IOException ||
                ex is NotSupportedException ||
                ex is PlatformNotSupportedException ||
                ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static string CreateRandomSuffix()
        {
            byte[] bytes = new byte[16];
            RandomNumberGenerator.Fill(bytes);
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes)
            {
                builder.Append(value.ToString("x2"));
            }
            return builder.ToString();
        }
    }
}
