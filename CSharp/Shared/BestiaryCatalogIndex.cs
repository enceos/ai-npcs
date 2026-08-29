using Barotrauma;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AI_NPCs.Shared.Bestiary;

public static class BestiaryCatalogIndex
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly Dictionary<string, CatalogItem> Items = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DiscoveryRecord> Discoveries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CardOverride> Overrides = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> CuratedNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> CuratedSpecies = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ReportedFailures = new(StringComparer.Ordinal);

    private static IEnumerator<CharacterPrefab>? scanEnumerator;
    private static Dictionary<string, CatalogCandidate>? scanCandidates;
    private static string modRoot = string.Empty;
    private static string overridesPath = string.Empty;
    private static string localHash = string.Empty;
    private static string serverHash = string.Empty;
    private static int serverTotal;
    private static int revision;
    private static int scannedCount;
    private static long discoverySequence;
    private static bool initialized;
    private static bool scanInProgress;
    private static bool serverManifestComplete;

    public static void Initialize(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) { return; }
        string fullRoot = Path.GetFullPath(rootPath);
        lock (Sync)
        {
            if (initialized && string.Equals(modRoot, fullRoot, StringComparison.OrdinalIgnoreCase)) { return; }
            modRoot = fullRoot;
            overridesPath = Path.Combine(modRoot, "SaveData", "BestiaryOverrides.json");
            Directory.CreateDirectory(Path.GetDirectoryName(overridesPath)!);
            Items.Clear();
            Discoveries.Clear();
            Overrides.Clear();
            CuratedNames.Clear();
            CuratedSpecies.Clear();
            ReportedFailures.Clear();
            localHash = string.Empty;
            serverHash = string.Empty;
            serverTotal = 0;
            serverManifestComplete = false;
            discoverySequence = 0;
            revision = 0;
            LoadCuratedIndexLocked();
            LoadOverridesLocked();
            initialized = true;
            BeginRefreshLocked();
        }
    }

    public static void BeginRefresh()
    {
        lock (Sync)
        {
            if (!initialized) { return; }
            BeginRefreshLocked();
        }
    }

    public static bool TickRefresh(int maxPrefabs)
    {
        lock (Sync)
        {
            if (!initialized || !scanInProgress || scanEnumerator == null || scanCandidates == null)
            {
                return false;
            }

            int budget = Math.Clamp(maxPrefabs, 1, 64);
            try
            {
                for (int i = 0; i < budget; i++)
                {
                    if (!scanEnumerator.MoveNext())
                    {
                        CompleteRefreshLocked();
                        return true;
                    }
                    scannedCount++;
                    CharacterPrefab prefab = scanEnumerator.Current;
                    if (!TryCreateCandidate(prefab, out CatalogCandidate? candidate) || candidate == null) { continue; }
                    scanCandidates[candidate.CanonicalId] = candidate;
                }
            }
            catch (InvalidOperationException)
            {
                BeginRefreshLocked();
            }
            catch (Exception ex)
            {
                scanEnumerator.Dispose();
                scanEnumerator = null;
                scanCandidates = null;
                scanInProgress = false;
                LogFailureOnceLocked("catalog-refresh", "[AI_NPC Bestiary/FAIL] creature catalog refresh failed: " + ex.Message);
            }
            return false;
        }
    }

    public static int GetRevision()
    {
        lock (Sync) { return revision; }
    }

    public static bool IsRefreshComplete()
    {
        lock (Sync) { return initialized && !scanInProgress && Items.Count > 0; }
    }

    public static string GetManifestJson()
    {
        lock (Sync)
        {
            return JsonSerializer.Serialize(new CatalogManifest
            {
                Revision = revision,
                Complete = initialized && !scanInProgress,
                Hash = localHash,
                ServerHash = serverHash,
                MatchesServer = string.IsNullOrWhiteSpace(serverHash) ||
                    string.Equals(localHash, serverHash, StringComparison.Ordinal),
                Total = Items.Count,
                Items = Items.Values
                    .OrderBy(item => item.Number)
                    .ThenBy(item => item.CanonicalId, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            }, JsonOptions);
        }
    }

    public static string GetManifestStatusJson()
    {
        lock (Sync)
        {
            return JsonSerializer.Serialize(new
            {
                Revision = revision,
                Complete = initialized && !scanInProgress,
                Hash = localHash,
                Total = Items.Count,
                Scanned = scannedCount,
                ServerHash = serverHash,
                ServerTotal = serverTotal,
                ServerComplete = serverManifestComplete,
                MatchesServer = string.IsNullOrWhiteSpace(serverHash) ||
                    string.Equals(localHash, serverHash, StringComparison.Ordinal),
                Discovered = Discoveries.Count
            }, JsonOptions);
        }
    }

    public static void ApplyServerManifestStatusJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) { return; }
        lock (Sync)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            serverHash = ReadString(root, "Hash");
            serverTotal = ReadInt(root, "Total");
            serverManifestComplete = ReadBool(root, "Complete");
            revision++;
        }
    }

    public static string MarkLocalDiscovery(string speciesIdentifier)
    {
        string key = NormalizeKey(speciesIdentifier);
        if (string.IsNullOrWhiteSpace(key)) { return string.Empty; }
        lock (Sync)
        {
            discoverySequence = Math.Max(discoverySequence + 1, DateTime.UtcNow.Ticks);
            CatalogItem? item = Items.TryGetValue(key, out CatalogItem? found) ? found : null;
            var discovery = new DiscoveryRecord
            {
                CanonicalId = key,
                SpeciesIdentifier = item?.SpeciesIdentifier ?? speciesIdentifier,
                Name = item?.Name ?? CuratedNames.GetValueOrDefault(key) ?? Humanize(speciesIdentifier),
                SourcePackageName = item?.SourcePackageName ?? "Unknown package",
                Number = item?.Number ?? 0,
                Sequence = discoverySequence
            };
            Discoveries[key] = discovery;
            ClearTombstoneForEncounterLocked(key, discovery.Sequence);
            revision++;
            return JsonSerializer.Serialize(discovery, JsonOptions);
        }
    }

    public static bool ApplyServerDiscoveryJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) { return false; }
        DiscoveryRecord? incoming = JsonSerializer.Deserialize<DiscoveryRecord>(json, JsonOptions);
        if (incoming == null) { return false; }
        string key = NormalizeKey(string.IsNullOrWhiteSpace(incoming.CanonicalId)
            ? incoming.SpeciesIdentifier
            : incoming.CanonicalId);
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        lock (Sync)
        {
            incoming.CanonicalId = key;
            incoming.ServerAuthoritative = true;
            if (Discoveries.TryGetValue(key, out DiscoveryRecord? existing) &&
                existing.Sequence > incoming.Sequence)
            {
                return false;
            }
            Discoveries[key] = incoming;
            discoverySequence = Math.Max(discoverySequence, incoming.Sequence);
            ClearTombstoneForEncounterLocked(key, incoming.Sequence);
            revision++;
            return true;
        }
    }

    public static bool IsDiscoveredSpecies(string speciesIdentifier)
    {
        string key = NormalizeKey(speciesIdentifier);
        lock (Sync) { return Discoveries.ContainsKey(key); }
    }

    public static int GetDiscoveredCount()
    {
        lock (Sync) { return Discoveries.Count; }
    }

    public static string GetDiscoveryChunkJson(int offset, int count)
    {
        lock (Sync)
        {
            DiscoveryRecord[] records = Discoveries.Values
                .OrderBy(item => item.Number <= 0 ? int.MaxValue : item.Number)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.CanonicalId, StringComparer.OrdinalIgnoreCase)
                .Skip(Math.Max(0, offset))
                .Take(Math.Clamp(count, 1, 64))
                .ToArray();
            return JsonSerializer.Serialize(records, JsonOptions);
        }
    }

    public static string GetDiscoveriesJson()
    {
        lock (Sync)
        {
            return JsonSerializer.Serialize(Discoveries.Values
                .OrderBy(item => item.Number <= 0 ? int.MaxValue : item.Number)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray(), JsonOptions);
        }
    }

    public static void SeedDiscoveredEntriesJson(string generatedCatalogJson)
    {
        if (string.IsNullOrWhiteSpace(generatedCatalogJson)) { return; }
        lock (Sync)
        {
            using JsonDocument document = JsonDocument.Parse(generatedCatalogJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) { return; }
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                JsonElement entry = property.Value;
                string species = ReadString(entry, "SpeciesIdentifier");
                string key = NormalizeKey(string.IsNullOrWhiteSpace(species) ? property.Name : species);
                if (string.IsNullOrWhiteSpace(key) || Discoveries.ContainsKey(key)) { continue; }
                Items.TryGetValue(key, out CatalogItem? item);
                Discoveries[key] = new DiscoveryRecord
                {
                    CanonicalId = key,
                    SpeciesIdentifier = string.IsNullOrWhiteSpace(species) ? property.Name : species,
                    Name = ReadString(entry, "Name", item?.Name ?? Humanize(species)),
                    SourcePackageName = ReadString(entry, "SourcePackageName", item?.SourcePackageName ?? "Unknown package"),
                    Number = item?.Number ?? 0,
                    Sequence = 0
                };
            }
            revision++;
        }
    }

    public static string GetOverridesJson()
    {
        lock (Sync) { return JsonSerializer.Serialize(Overrides, JsonOptions); }
    }

    public static bool SaveCardOverride(string keyOrSpecies, string description, string targeting)
    {
        string key = NormalizeKey(keyOrSpecies);
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        lock (Sync)
        {
            Overrides.TryGetValue(key, out CardOverride? entry);
            entry ??= new CardOverride();
            entry.Description = (description ?? string.Empty).Trim();
            entry.Targeting = (targeting ?? string.Empty).Trim();
            entry.HasDescription = true;
            entry.HasTargeting = true;
            entry.Hidden = false;
            entry.DeletedAtDiscoverySequence = 0;
            Overrides[key] = entry;
            SaveOverridesLocked();
            revision++;
            return true;
        }
    }

    public static bool RevertCardOverride(string keyOrSpecies)
    {
        string key = NormalizeKey(keyOrSpecies);
        lock (Sync)
        {
            if (!Overrides.Remove(key)) { return false; }
            SaveOverridesLocked();
            revision++;
            return true;
        }
    }

    public static bool HideCardUntilRediscovered(string keyOrSpecies)
    {
        string key = NormalizeKey(keyOrSpecies);
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        lock (Sync)
        {
            Overrides.TryGetValue(key, out CardOverride? entry);
            entry ??= new CardOverride();
            entry.Description = null;
            entry.Targeting = null;
            entry.HasDescription = false;
            entry.HasTargeting = false;
            entry.Hidden = true;
            entry.DeletedAtDiscoverySequence = Discoveries.TryGetValue(key, out DiscoveryRecord? discovery)
                ? discovery.Sequence
                : 0;
            Overrides[key] = entry;
            SaveOverridesLocked();
            revision++;
            return true;
        }
    }

    public static bool IsCardHidden(string keyOrSpecies)
    {
        string key = NormalizeKey(keyOrSpecies);
        lock (Sync)
        {
            return Overrides.TryGetValue(key, out CardOverride? entry) && entry.Hidden;
        }
    }

    public static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var builder = new StringBuilder(value.Length);
        bool separator = false;
        foreach (char c in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                if (separator && builder.Length > 0) { builder.Append('_'); }
                builder.Append(c);
                separator = false;
            }
            else
            {
                separator = true;
            }
        }
        return builder.ToString().Trim('_');
    }

    public static string ResolveDisplayName(string speciesIdentifier, string fallback = "")
    {
        string key = NormalizeKey(speciesIdentifier);
        string name = string.Empty;
        lock (Sync)
        {
            if (Items.TryGetValue(key, out CatalogItem? item))
            {
                name = item.Name;
            }
            else if (CuratedNames.TryGetValue(key, out string? curatedName))
            {
                name = curatedName;
            }
        }

        if (string.IsNullOrWhiteSpace(name) &&
            CharacterPrefab.Prefabs.TryGet(speciesIdentifier, out CharacterPrefab? prefab) && prefab != null)
        {
            name = prefab.Name;
        }
        if (string.IsNullOrWhiteSpace(name)) { name = fallback; }
        if (string.IsNullOrWhiteSpace(name)) { name = speciesIdentifier; }
        name = name.Trim();
        return name.Any(char.IsUpper) ? name : Humanize(name);
    }

    private static void BeginRefreshLocked()
    {
        scanEnumerator?.Dispose();
        scanEnumerator = CharacterPrefab.Prefabs.GetEnumerator();
        scanCandidates = new Dictionary<string, CatalogCandidate>(StringComparer.OrdinalIgnoreCase);
        scannedCount = 0;
        scanInProgress = true;
        revision++;
    }

    private static void CompleteRefreshLocked()
    {
        scanEnumerator?.Dispose();
        scanEnumerator = null;
        CatalogCandidate[] sorted = scanCandidates!.Values
            .OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.SpeciesIdentifier, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.SourcePackageName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.SourceIdentity, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        scanCandidates = null;
        Items.Clear();
        for (int i = 0; i < sorted.Length; i++)
        {
            CatalogCandidate candidate = sorted[i];
            Items[candidate.CanonicalId] = new CatalogItem
            {
                Number = i + 1,
                CanonicalId = candidate.CanonicalId,
                Name = candidate.Name,
                SpeciesIdentifier = candidate.SpeciesIdentifier,
                SourcePackageName = candidate.SourcePackageName,
                Available = true
            };
        }
        foreach ((string key, DiscoveryRecord discovery) in Discoveries)
        {
            if (!Items.TryGetValue(key, out CatalogItem? item)) { continue; }
            if (!discovery.ServerAuthoritative) { discovery.Number = item.Number; }
            discovery.Name = item.Name;
            discovery.SpeciesIdentifier = item.SpeciesIdentifier;
            discovery.SourcePackageName = item.SourcePackageName;
        }
        localHash = ComputeManifestHash(sorted);
        scanInProgress = false;
        revision++;
    }

    private static bool TryCreateCandidate(CharacterPrefab prefab, out CatalogCandidate? candidate)
    {
        candidate = null;
        if (prefab == null) { return false; }
        string species = prefab.Identifier.Value;
        string key = NormalizeKey(species);
        if (string.IsNullOrWhiteSpace(key)) { return false; }
        if (prefab.HasCharacterInfo && !CuratedSpecies.Contains(key)) { return false; }

        string? name = CuratedNames.GetValueOrDefault(key);
        if (string.IsNullOrWhiteSpace(name)) { name = prefab.Name; }
        if (string.IsNullOrWhiteSpace(name)) { name = Humanize(species); }
        string sourceName = prefab.ContentPackage?.Name ?? "Unknown package";
        candidate = new CatalogCandidate
        {
            CanonicalId = key,
            Name = name.Trim(),
            SpeciesIdentifier = species,
            SourcePackageName = sourceName,
            SourceIdentity = sourceName
        };
        return true;
    }

    private static string ComputeManifestHash(IEnumerable<CatalogCandidate> candidates)
    {
        string text = string.Join("\n", candidates.Select(candidate =>
            candidate.CanonicalId + "|" + candidate.Name.ToLowerInvariant() + "|" +
            candidate.SourceIdentity.ToLowerInvariant()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static void LoadCuratedIndexLocked()
    {
        string path = Path.Combine(modRoot, "Data", "Bestiary.json");
        if (!File.Exists(path)) { return; }
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object) { return; }
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                JsonElement entry = property.Value;
                string species = ReadString(entry, "SpeciesIdentifier", property.Name);
                string key = NormalizeKey(species);
                if (string.IsNullOrWhiteSpace(key)) { continue; }
                CuratedSpecies.Add(key);
                CuratedNames[key] = ReadString(entry, "Name", Humanize(species));
            }
        }
        catch (Exception ex)
        {
            LogFailureOnceLocked("curated-catalog", "[AI_NPC Bestiary/FAIL] curated catalog index could not load: " + ex.Message);
        }
    }

    private static void LoadOverridesLocked()
    {
        if (!File.Exists(overridesPath)) { return; }
        try
        {
            Dictionary<string, CardOverride>? loaded =
                JsonSerializer.Deserialize<Dictionary<string, CardOverride>>(File.ReadAllText(overridesPath), JsonOptions);
            if (loaded == null) { return; }
            foreach ((string key, CardOverride value) in loaded)
            {
                Overrides[NormalizeKey(key)] = value;
            }
        }
        catch (Exception ex)
        {
            LogFailureOnceLocked("card-overrides", "[AI_NPC Bestiary/FAIL] card overrides could not load: " + ex.Message);
        }
    }

    private static void SaveOverridesLocked()
    {
        string json = JsonSerializer.Serialize(Overrides, JsonOptions);
        string temp = overridesPath + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, overridesPath, true);
    }

    private static void LogFailureOnceLocked(string key, string message)
    {
        if (ReportedFailures.Add(key)) { LuaCsLogger.LogMessage(message); }
    }

    private static void ClearTombstoneForEncounterLocked(string key, long encounterSequence)
    {
        if (!Overrides.TryGetValue(key, out CardOverride? entry) ||
            !entry.Hidden ||
            encounterSequence <= entry.DeletedAtDiscoverySequence)
        {
            return;
        }
        entry.Hidden = false;
        entry.DeletedAtDiscoverySequence = 0;
        if (!entry.HasDescription && !entry.HasTargeting &&
            entry.Description == null && entry.Targeting == null)
        {
            Overrides.Remove(key);
        }
        SaveOverridesLocked();
    }

    private static string Humanize(string? value)
    {
        string text = (value ?? string.Empty).Replace('_', ' ').Trim();
        if (text.Length == 0) { return "Unknown creature"; }
        var builder = new StringBuilder(text.Length + 8);
        char previous = '\0';
        foreach (char c in text)
        {
            if (builder.Length > 0 && char.IsUpper(c) && char.IsLower(previous)) { builder.Append(' '); }
            builder.Append(c);
            previous = c;
        }
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(builder.ToString().ToLowerInvariant());
    }

    private static string ReadString(JsonElement element, string property, string fallback = "")
    {
        if (!element.TryGetProperty(property, out JsonElement value)) { return fallback; }
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    }

    private static int ReadInt(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement value) && value.TryGetInt32(out int result)
            ? result
            : 0;
    }

    private static bool ReadBool(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out JsonElement value) &&
            value.ValueKind is JsonValueKind.True;
    }

    private sealed class CatalogCandidate
    {
        public string CanonicalId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string SourcePackageName { get; set; } = string.Empty;
        public string SourceIdentity { get; set; } = string.Empty;
    }

    public sealed class CatalogItem
    {
        public int Number { get; set; }
        public string CanonicalId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string SourcePackageName { get; set; } = string.Empty;
        public bool Available { get; set; }
    }

    public sealed class DiscoveryRecord
    {
        public string CanonicalId { get; set; } = string.Empty;
        public string SpeciesIdentifier { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string SourcePackageName { get; set; } = string.Empty;
        public int Number { get; set; }
        public long Sequence { get; set; }
        [JsonIgnore]
        public bool ServerAuthoritative { get; set; }
    }

    public sealed class CardOverride
    {
        public string? Description { get; set; }
        public string? Targeting { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool HasDescription { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool HasTargeting { get; set; }
        public bool Hidden { get; set; }
        public long DeletedAtDiscoverySequence { get; set; }
    }

    private sealed class CatalogManifest
    {
        public int Revision { get; set; }
        public bool Complete { get; set; }
        public string Hash { get; set; } = string.Empty;
        public string ServerHash { get; set; } = string.Empty;
        public bool MatchesServer { get; set; }
        public int Total { get; set; }
        public CatalogItem[] Items { get; set; } = Array.Empty<CatalogItem>();
    }
}
