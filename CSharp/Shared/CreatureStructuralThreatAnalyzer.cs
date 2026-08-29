using Barotrauma;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace AI_NPCs.Shared.Creatures;

public readonly struct CreatureStructuralThreatProfile
{
    public float PeakStructuralHit { get; }
    public float StructuralPressurePerSecond { get; }
    public float ThreeSecondThreat => PeakStructuralHit + StructuralPressurePerSecond * 3f;

    public CreatureStructuralThreatProfile(float peakStructuralHit, float structuralPressurePerSecond)
    {
        PeakStructuralHit = Sanitize(peakStructuralHit);
        StructuralPressurePerSecond = Sanitize(structuralPressurePerSecond);
    }

    private static float Sanitize(float value)
        => float.IsNaN(value) || float.IsInfinity(value) || value < 0f ? 0f : value;
}

public static class CreatureStructuralThreatAnalyzer
{
    private const int MaximumPayloadDepth = 8;
    private const int MaximumSpawnCount = 128;

    private sealed class CachedProfile
    {
        public CreatureStructuralThreatProfile Profile { get; }
        public bool Success { get; }

        public CachedProfile(CreatureStructuralThreatProfile profile, bool success)
        {
            Profile = profile;
            Success = success;
        }
    }

    private sealed class StaticPayloadProfile
    {
        public float PeakStructuralHit { get; }
        public float StructuralPressurePerSecond { get; }

        public StaticPayloadProfile(float peakStructuralHit, float structuralPressurePerSecond)
        {
            PeakStructuralHit = peakStructuralHit;
            StructuralPressurePerSecond = structuralPressurePerSecond;
        }
    }

    private static readonly ConditionalWeakTable<Character, CachedProfile> CharacterProfiles = new();
    private static readonly ConditionalWeakTable<CharacterPrefab, StaticPayloadProfile> StaticPayloadProfiles = new();

    public static bool TryGetProfile(Character character, out CreatureStructuralThreatProfile profile)
    {
        profile = default;
        if (character?.Prefab == null || character.AnimController?.RagdollParams?.OriginalElement == null)
        {
            return false;
        }

        CachedProfile cached = CharacterProfiles.GetValue(character, BuildCharacterProfile);
        profile = cached.Profile;
        return cached.Success;
    }

    public static bool TryGetProfile(
        CharacterPrefab prefab,
        XElement ragdollElement,
        out CreatureStructuralThreatProfile profile)
    {
        profile = default;
        if (prefab == null || ragdollElement == null) { return false; }
        try
        {
            StaticPayloadProfile cached = StaticPayloadProfiles.GetValue(
                prefab,
                _ => AnalyzeStaticPayloads(ragdollElement));
            profile = new CreatureStructuralThreatProfile(
                cached.PeakStructuralHit,
                cached.StructuralPressurePerSecond);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static CachedProfile BuildCharacterProfile(Character character)
    {
        try
        {
            StaticPayloadProfile staticPayload = StaticPayloadProfiles.GetValue(
                character.Prefab,
                _ => AnalyzeStaticPayloads(character.AnimController.RagdollParams.OriginalElement));
            AnalyzeRuntimeAttacks(character, out float runtimePeak, out float runtimePressure);
            return new CachedProfile(
                new CreatureStructuralThreatProfile(
                    Math.Max(runtimePeak, staticPayload.PeakStructuralHit),
                    Math.Max(runtimePressure, staticPayload.StructuralPressurePerSecond)),
                true);
        }
        catch
        {
            return new CachedProfile(default, false);
        }
    }

    private static void AnalyzeRuntimeAttacks(
        Character character,
        out float peakStructuralHit,
        out float structuralPressurePerSecond)
    {
        peakStructuralHit = 0f;
        structuralPressurePerSecond = 0f;
        var seen = new HashSet<Attack>();
        foreach (Limb? limb in character.AnimController.Limbs)
        {
            Attack? attack = limb?.attack;
            if (attack == null || !seen.Add(attack) || !attack.IsValidTarget(AttackTarget.Structure))
            {
                continue;
            }

            float damage = PositiveFinite(attack.StructureDamage);
            if (damage <= 0f) { continue; }
            float cooldown = Math.Max(0.1f, PositiveFinite(attack.CoolDown, 0.1f));
            peakStructuralHit = Math.Max(peakStructuralHit, damage);
            structuralPressurePerSecond = Math.Max(structuralPressurePerSecond, damage / cooldown);
        }
    }

    private static StaticPayloadProfile AnalyzeStaticPayloads(XElement ragdollElement)
    {
        float peakStructuralHit = 0f;
        float structuralPressurePerSecond = 0f;
        var itemPayloadCache = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        foreach (XElement attack in ragdollElement.Descendants().Where(element => IsNamed(element, "attack")))
        {
            if (!TargetsStructures(attack)) { continue; }

            float payloadDamage = 0f;
            foreach (XElement explosion in attack.Descendants().Where(element => IsNamed(element, "explosion")))
            {
                payloadDamage += ReadPositiveFloat(explosion, "structuredamage");
            }
            foreach (XElement spawnItem in attack.Descendants().Where(element => IsNamed(element, "spawnitem")))
            {
                payloadDamage += AnalyzeSpawnItem(spawnItem, itemPayloadCache, new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0);
            }
            float directDamage = ReadPositiveFloat(attack, "structuredamage");
            float sequenceDamage = directDamage + payloadDamage;
            if (sequenceDamage <= 0f) { continue; }
            float cooldown = Math.Max(0.1f, ReadPositiveFloat(attack, "cooldown", 5f));
            peakStructuralHit = Math.Max(peakStructuralHit, sequenceDamage);
            structuralPressurePerSecond = Math.Max(structuralPressurePerSecond, sequenceDamage / cooldown);
        }

        return new StaticPayloadProfile(peakStructuralHit, structuralPressurePerSecond);
    }

    private static float AnalyzeSpawnItem(
        XElement spawnItem,
        Dictionary<string, float> itemPayloadCache,
        HashSet<string> ancestry,
        int depth)
    {
        string[] identifiers = ReadSpawnIdentifiers(spawnItem);
        float strongestPayload = 0f;
        foreach (string identifier in identifiers)
        {
            strongestPayload = Math.Max(
                strongestPayload,
                AnalyzeItemPayload(identifier, itemPayloadCache, ancestry, depth + 1));
        }
        return strongestPayload * ReadSpawnCount(spawnItem);
    }

    private static float AnalyzeItemPayload(
        string identifier,
        Dictionary<string, float> itemPayloadCache,
        HashSet<string> ancestry,
        int depth)
    {
        if (string.IsNullOrWhiteSpace(identifier) || depth > MaximumPayloadDepth)
        {
            return 0f;
        }
        if (itemPayloadCache.TryGetValue(identifier, out float cached))
        {
            return cached;
        }
        if (!ancestry.Add(identifier))
        {
            return 0f;
        }

        float payload = 0f;
        try
        {
            if (!ItemPrefab.Prefabs.TryGet(identifier, out ItemPrefab? prefab) || prefab?.ConfigElement == null)
            {
                return 0f;
            }

            XElement root = prefab.ConfigElement;
            float strongestAttack = root
                .DescendantsAndSelf()
                .Where(element => IsNamed(element, "attack") && TargetsStructures(element))
                .Select(element => ReadPositiveFloat(element, "structuredamage"))
                .DefaultIfEmpty(0f)
                .Max();
            float explosions = root
                .DescendantsAndSelf()
                .Where(element => IsNamed(element, "explosion"))
                .Sum(element => ReadPositiveFloat(element, "structuredamage"));
            float spawnedPayloads = 0f;
            foreach (XElement nestedSpawn in root.DescendantsAndSelf().Where(element => IsNamed(element, "spawnitem")))
            {
                spawnedPayloads += AnalyzeSpawnItem(nestedSpawn, itemPayloadCache, ancestry, depth);
            }
            payload = strongestAttack + explosions + spawnedPayloads;
            itemPayloadCache[identifier] = payload;
            return payload;
        }
        finally
        {
            ancestry.Remove(identifier);
        }
    }

    private static bool TargetsStructures(XElement attack)
    {
        string targetType = AttributeValue(attack, "targettype");
        if (string.IsNullOrWhiteSpace(targetType)) { return true; }
        return targetType
            .Split(new[] { ',', '|', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(value => value.Equals("structure", StringComparison.OrdinalIgnoreCase) ||
                          value.Equals("any", StringComparison.OrdinalIgnoreCase));
    }

    private static string[] ReadSpawnIdentifiers(XElement element)
    {
        string value = AttributeValue(element, "identifiers");
        if (string.IsNullOrWhiteSpace(value))
        {
            value = AttributeValue(element, "identifier");
        }
        return value
            .Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(identifier => identifier.Trim())
            .Where(identifier => identifier.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static int ReadSpawnCount(XElement element)
    {
        int count = ReadPositiveInt(element, "count");
        if (count <= 0) { count = ReadPositiveInt(element, "amount"); }
        if (count <= 0) { count = ReadPositiveInt(element, "maxamount"); }
        return Math.Clamp(count <= 0 ? 1 : count, 1, MaximumSpawnCount);
    }

    private static float ReadPositiveFloat(XElement element, string name, float fallback = 0f)
    {
        string value = AttributeValue(element, name);
        return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? PositiveFinite(parsed, fallback)
            : fallback;
    }

    private static int ReadPositiveInt(XElement element, string name)
    {
        string value = AttributeValue(element, name);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0
            ? parsed
            : 0;
    }

    private static string AttributeValue(XElement? element, string name)
        => element?.Attributes()
            .FirstOrDefault(attribute => attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?.Value ?? string.Empty;

    private static bool IsNamed(XElement element, string name)
        => element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static float PositiveFinite(float value, float fallback = 0f)
        => float.IsNaN(value) || float.IsInfinity(value) || value < 0f ? fallback : value;
}
