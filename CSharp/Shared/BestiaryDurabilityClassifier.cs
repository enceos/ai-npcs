using System;
using System.Collections.Generic;
using System.Linq;

namespace AI_NPCs.Shared.Bestiary;

public static class BestiaryDurabilityClassifier
{
    public readonly struct HitRegion
    {
        public float Area { get; }
        public float DirectDamageMultiplier { get; }
        public bool HasArmor { get; }
        public bool HasVulnerability { get; }

        public HitRegion(float area, float directDamageMultiplier, bool hasArmor, bool hasVulnerability)
        {
            Area = area;
            DirectDamageMultiplier = directDamageMultiplier;
            HasArmor = hasArmor;
            HasVulnerability = hasVulnerability;
        }
    }

    public static IReadOnlyList<string> BuildFacts(
        float? vitality,
        string? size,
        IEnumerable<HitRegion>? regions,
        bool hasDirectionalArmor,
        bool hasProjectileDeflection,
        bool hasVulnerableRegions)
    {
        var facts = new List<string>();
        if (vitality is > 0.0f)
        {
            string baseTier = EnduranceTier(vitality.Value);
            facts.Add(baseTier == "fragile"
                ? "fragile, with very little endurance"
                : baseTier + " endurance");

            float? baseline = SizeBaseline(size);
            if (baseline is > 0.0f)
            {
                float ratio = vitality.Value / baseline.Value;
                facts.Add(ratio switch
                {
                    < 0.5f => "unusually frail for its size",
                    <= 1.5f => "proportionate to its size",
                    <= 3.0f => "unusually hardy for its size",
                    _ => "exceptionally hardy for its size"
                });
            }
        }

        HitRegion[] validRegions = regions?
            .Where(region => IsFinitePositive(region.Area) &&
                             IsFinitePositive(region.DirectDamageMultiplier))
            .ToArray() ?? Array.Empty<HitRegion>();
        if (validRegions.Length > 0)
        {
            float totalArea = validRegions.Sum(region => region.Area);
            float armoredArea = validRegions
                .Where(region => region.HasArmor || region.DirectDamageMultiplier < 0.99f)
                .Sum(region => region.Area);
            float armorCoverage = totalArea > 0.0f ? armoredArea / totalArea : 0.0f;
            float ordinaryMultiplier = totalArea > 0.0f
                ? validRegions.Sum(region =>
                    region.Area * Math.Clamp(region.DirectDamageMultiplier, 0.05f, 1.0f)) / totalArea
                : 1.0f;

            if (vitality is > 0.0f && armorCoverage >= 0.25f && ordinaryMultiplier < 0.9f)
            {
                float practicalEndurance = vitality.Value / ordinaryMultiplier;
                string practicalTier = EnduranceTier(practicalEndurance);
                if (EnduranceTierRank(practicalTier) > EnduranceTierRank(EnduranceTier(vitality.Value)))
                {
                    facts.Add(ArmorCoverageName(armorCoverage) +
                              " raises its practical durability into the " + practicalTier + " range");
                }
                else
                {
                    facts.Add(ArmorCoverageName(armorCoverage) + " makes ordinary hits less effective");
                }
            }
            else if (armorCoverage >= 0.67f)
            {
                facts.Add("broad armor makes ordinary hits less effective");
            }
            else if (armorCoverage >= 0.25f)
            {
                facts.Add("patchy armor protects much of its body");
            }
            else if (armoredArea > 0.0f)
            {
                facts.Add("localized armor protects limited regions");
            }

            hasVulnerableRegions |= validRegions.Any(region =>
                region.HasVulnerability || region.DirectDamageMultiplier > 1.01f);
        }

        if (hasDirectionalArmor)
        {
            facts.Add("directional armor protects it from some approach angles");
        }
        if (hasProjectileDeflection)
        {
            facts.Add("some armored regions can deflect low-penetration projectiles");
        }
        if (hasVulnerableRegions)
        {
            facts.Add("exposed regions are substantially more vulnerable");
        }
        return facts;
    }

    public static string DescribeRegeneration(float? vitality, float? rate, bool whileFeeding)
    {
        if (rate is not > 0.0f) { return string.Empty; }
        if (vitality is not > 0.0f)
        {
            return whileFeeding ? "regenerates while feeding" : "regenerates health continuously";
        }

        float recoverySeconds = vitality.Value / rate.Value;
        string pace = recoverySeconds switch
        {
            <= 30.0f => "extremely rapidly",
            <= 120.0f => "rapidly",
            <= 600.0f => "steadily",
            _ => "slowly"
        };
        return whileFeeding
            ? "regenerates health " + pace + " while feeding"
            : "regenerates health " + pace;
    }

    public static string DescribePoisonResponse(bool? poisonImmunity, float? vulnerability)
    {
        if (poisonImmunity == true) { return "immune to poison"; }
        if (!vulnerability.HasValue ||
            float.IsNaN(vulnerability.Value) ||
            float.IsInfinity(vulnerability.Value))
        {
            return string.Empty;
        }

        return vulnerability.Value switch
        {
            <= 0.0f => "effectively immune to poison",
            < 0.25f => "exceptionally resistant to poison",
            < 0.5f => "highly resistant to poison",
            < 0.75f => "resistant to poison",
            < 0.95f => "slightly resistant to poison",
            <= 1.05f => string.Empty,
            < 1.5f => "slightly vulnerable to poison",
            < 2.5f => "vulnerable to poison",
            < 4.0f => "highly vulnerable to poison",
            _ => "extremely vulnerable to poison"
        };
    }

    public static bool IsFullCoverageSector(string? armorSector)
    {
        if (string.IsNullOrWhiteSpace(armorSector)) { return true; }
        string[] values = armorSector.Split(
            new[] { ',', ';' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length != 2 ||
            !float.TryParse(values[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float start) ||
            !float.TryParse(values[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float end))
        {
            return false;
        }
        return Math.Abs(end - start) >= 359.0f;
    }

    private static bool IsFinitePositive(float value)
        => value > 0.0f && !float.IsNaN(value) && !float.IsInfinity(value);

    private static string ArmorCoverageName(float coverage)
        => coverage >= 0.67f ? "broad armor" : "patchy armor";

    private static float? SizeBaseline(string? size)
        => size?.Trim().ToLowerInvariant() switch
        {
            "tiny" => 25.0f,
            "small" => 150.0f,
            "medium" => 300.0f,
            "large" => 500.0f,
            "giant" => 3000.0f,
            "colossal" => 6000.0f,
            _ => null
        };

    private static string EnduranceTier(float endurance)
        => endurance switch
        {
            < 50.0f => "fragile",
            < 150.0f => "modest",
            < 400.0f => "moderate",
            < 1000.0f => "substantial",
            < 2500.0f => "formidable",
            < 6000.0f => "massive",
            < 12000.0f => "leviathan-grade",
            _ => "monumental"
        };

    private static int EnduranceTierRank(string tier)
        => tier switch
        {
            "fragile" => 0,
            "modest" => 1,
            "moderate" => 2,
            "substantial" => 3,
            "formidable" => 4,
            "massive" => 5,
            "leviathan-grade" => 6,
            "monumental" => 7,
            _ => -1
        };
}
