using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace AI_NPCs.Shared.Bestiary;

internal sealed class BestiaryLocalizationAliasIndex
{
    private readonly object sync = new();
    private readonly Dictionary<string, PackageTexts> packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> errors = new();
    private int registeredTextFileCount;
    private int loadedTextFileCount;

    public int PackageCount
    {
        get { lock (sync) { return packages.Count; } }
    }

    public int RegisteredTextFileCount
    {
        get { lock (sync) { return registeredTextFileCount; } }
    }

    public int LoadedTextFileCount
    {
        get { lock (sync) { return loadedTextFileCount; } }
    }

    public void Clear()
    {
        lock (sync)
        {
            packages.Clear();
            errors.Clear();
            registeredTextFileCount = 0;
            loadedTextFileCount = 0;
            BestiaryAliasUtility.ClearMorphologicalAliases();
        }
    }

    public void RegisterTextFile(string? packageIdentity, string? filePath)
    {
        string packageKey = NormalizePackageIdentity(packageIdentity);
        string path = NormalizeFilePath(filePath);
        if (packageKey.Length == 0 || path.Length == 0) { return; }

        lock (sync)
        {
            if (!packages.TryGetValue(packageKey, out PackageTexts? package))
            {
                package = new PackageTexts();
                packages.Add(packageKey, package);
            }
            if (package.TextFiles.Add(path)) { registeredTextFileCount++; }
        }
    }

    public string[] GetAliases(
        IEnumerable<string?> packageIdentities,
        IEnumerable<string?> translationIdentifiers)
    {
        lock (sync)
        {
            string[] identifiers = translationIdentifiers
                .Select(NormalizeTranslationIdentifier)
                .Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (identifiers.Length == 0) { return Array.Empty<string>(); }

            var aliases = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string packageKey in packageIdentities
                         .Select(NormalizePackageIdentity)
                         .Where(value => value.Length > 0)
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!packages.TryGetValue(packageKey, out PackageTexts? package)) { continue; }
                EnsureLoaded(packageKey, package);
                foreach (string identifier in identifiers)
                {
                    if (!package.Aliases.TryGetValue(identifier, out List<string>? values)) { continue; }
                    foreach (string value in values)
                    {
                        if (seen.Add(value)) { aliases.Add(value); }
                    }
                }
            }
            return aliases.ToArray();
        }
    }

    public string[] DrainErrors()
    {
        lock (sync)
        {
            string[] result = errors.ToArray();
            errors.Clear();
            return result;
        }
    }

    public static string NormalizePackageIdentity(string? packagePathOrRoot)
    {
        string value = packagePathOrRoot?.Trim() ?? string.Empty;
        if (value.Length == 0) { return string.Empty; }
        try
        {
            string fullPath = Path.GetFullPath(value);
            if (File.Exists(fullPath) ||
                Path.GetExtension(fullPath).Equals(".xml", StringComparison.OrdinalIgnoreCase))
            {
                fullPath = Path.GetDirectoryName(fullPath) ?? fullPath;
            }
            return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    private void EnsureLoaded(string packageKey, PackageTexts package)
    {
        if (package.Loaded) { return; }
        package.Loaded = true;
        foreach (string path in package.TextFiles)
        {
            try
            {
                XDocument document = XDocument.Load(path, LoadOptions.None);
                string language = document.Root?.Attributes()
                    .FirstOrDefault(attribute =>
                        attribute.Name.LocalName.Equals("language", StringComparison.OrdinalIgnoreCase))
                    ?.Value ?? string.Empty;
                bool registerMorphology = IsNonEnglishLanguage(language);
                foreach (XElement element in document.Descendants().Where(element => !element.HasElements))
                {
                    if (!TryGetTranslationIdentifier(element.Name.LocalName, out string identifier)) { continue; }
                    string value = element.Value.Trim();
                    if (value.Length == 0) { continue; }
                    if (!package.Aliases.TryGetValue(identifier, out List<string>? aliases))
                    {
                        aliases = new List<string>();
                        package.Aliases.Add(identifier, aliases);
                    }
                    if (!aliases.Contains(value, StringComparer.OrdinalIgnoreCase)) { aliases.Add(value); }
                    if (registerMorphology) { BestiaryAliasUtility.RegisterMorphologicalAlias(value); }
                }
                loadedTextFileCount++;
            }
            catch (Exception ex)
            {
                errors.Add("could not read creature localization file " + path +
                           " from " + packageKey + ": " + ex.GetBaseException().Message);
            }
        }
    }

    private static bool IsNonEnglishLanguage(string? value)
    {
        string language = value?.Trim() ?? string.Empty;
        return language.Length > 0 &&
               !language.StartsWith("english", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetTranslationIdentifier(string localName, out string identifier)
    {
        foreach (string prefix in new[] { "character.", "charactername." })
        {
            if (!localName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { continue; }
            identifier = NormalizeTranslationIdentifier(localName[prefix.Length..]);
            return identifier.Length > 0;
        }
        identifier = string.Empty;
        return false;
    }

    private static string NormalizeTranslationIdentifier(string? value)
        => value?.Trim().ToLowerInvariant() ?? string.Empty;

    private static string NormalizeFilePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        try { return Path.GetFullPath(value); }
        catch { return value.Trim(); }
    }

    private sealed class PackageTexts
    {
        public readonly HashSet<string> TextFiles = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, List<string>> Aliases = new(StringComparer.OrdinalIgnoreCase);
        public bool Loaded;
    }
}
