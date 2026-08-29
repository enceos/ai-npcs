using Barotrauma;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AI_NPCs.Shared.Bestiary;

public sealed class BestiaryTargetingRegion
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int Count { get; set; } = 1;
    [JsonIgnore]
    public string Channel { get; set; } = "direct";
    [JsonIgnore]
    public string Facing { get; set; } = string.Empty;
    [JsonIgnore]
    public bool DeflectsProjectiles { get; set; }
    [JsonIgnore]
    public bool IsFallback { get; set; }
}

public sealed class BestiaryTargetingAnalysis
{
    public static readonly BestiaryTargetingAnalysis Empty = new(
        Array.Empty<BestiaryTargetingRegion>(),
        Array.Empty<BestiaryTargetingRegion>(),
        Array.Empty<BestiaryTargetingRegion>(),
        Array.Empty<BestiaryTargetingRegion>(),
        Array.Empty<string>());

    public BestiaryTargetingRegion[] Reliable { get; }
    public BestiaryTargetingRegion[] Supplemental { get; }
    public BestiaryTargetingRegion[] Conditional { get; }
    public BestiaryTargetingRegion[] Avoid { get; }

    [JsonIgnore]
    public bool HasAdvice => Reliable.Length > 0 || Conditional.Length > 0 || Avoid.Length > 0;

    [JsonIgnore]
    internal string[] IgnoredCollisionlessLabels { get; }

    internal BestiaryTargetingAnalysis(
        IEnumerable<BestiaryTargetingRegion> reliable,
        IEnumerable<BestiaryTargetingRegion> supplemental,
        IEnumerable<BestiaryTargetingRegion> conditional,
        IEnumerable<BestiaryTargetingRegion> avoid,
        IEnumerable<string> ignoredCollisionlessLabels)
    {
        Reliable = AssignIds(reliable, "r");
        Supplemental = AssignIds(supplemental, "s");
        Conditional = AssignIds(conditional, "w");
        Avoid = AssignIds(avoid, "a");
        IgnoredCollisionlessLabels = ignoredCollisionlessLabels
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string BuildAdvice(
        IReadOnlyDictionary<string, string>? visualLabels,
        string? supplementalReliableTargetId = null)
    {
        var clauses = new List<string>();
        BestiaryTargetingRegion? supplemental = string.IsNullOrWhiteSpace(supplementalReliableTargetId)
            ? null
            : Supplemental.FirstOrDefault(region =>
                string.Equals(region.Id, supplementalReliableTargetId.Trim(), StringComparison.OrdinalIgnoreCase));
        IEnumerable<BestiaryTargetingRegion> reliableRegions = supplemental == null
            ? Reliable
            : new[] { supplemental }.Concat(Reliable);
        string[] reliable = reliableRegions
            .Select(region => ResolveDisplayLabel(region, visualLabels))
            .Where(label => label.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (reliable.Length > 0)
        {
            clauses.Add("Aim at its " + JoinWords(reliable));
        }

        HashSet<string> reliableAnalyzerLabels = Reliable
            .Select(region => region.Label)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        BestiaryTargetingRegion? weakness = Conditional.FirstOrDefault(region =>
            !reliableAnalyzerLabels.Contains(region.Label) ||
            region.Facing is "outer-facing" or "inner-facing" or "side-facing");
        if (weakness != null)
        {
            string label = ResolveDisplayLabel(weakness, visualLabels);
            if (label.Length > 0)
            {
                string exposedLabel = AddFacing(label, weakness.Facing);
                clauses.Add(weakness.Channel == "burn"
                    ? "use heat against its " + exposedLabel + " when exposed"
                    : "shoot its " + exposedLabel + " when exposed");
            }
        }

        string[] avoid = Avoid
            .Select(region => ResolveProtectedLabel(region, visualLabels))
            .Where(label => label.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (avoid.Length > 0)
        {
            clauses.Add("avoid its " + JoinWords(avoid));
        }

        if (clauses.Count == 0) { return string.Empty; }
        string sentence = clauses.Count switch
        {
            1 => clauses[0],
            2 => clauses[0] + ", and " + clauses[1],
            _ => string.Join(", ", clauses.Take(clauses.Count - 1)) + ", and " + clauses[^1]
        };
        return char.ToUpperInvariant(sentence[0]) + sentence[1..].TrimEnd('.', '!', '?') + ".";
    }

    private static BestiaryTargetingRegion[] AssignIds(
        IEnumerable<BestiaryTargetingRegion> source,
        string prefix)
    {
        BestiaryTargetingRegion[] regions = source.ToArray();
        for (int i = 0; i < regions.Length; i++) { regions[i].Id = prefix + i; }
        return regions;
    }

    private static string ResolveDisplayLabel(
        BestiaryTargetingRegion region,
        IReadOnlyDictionary<string, string>? visualLabels)
    {
        string label = NormalizeDisplayLabel(region.Label);
        if ((IsGenericAnalyzerLabel(region.Label) || IsGenericAnalyzerLabel(label)) &&
            visualLabels != null &&
            visualLabels.TryGetValue(region.Id, out string? candidate))
        {
            string cleaned = CleanVisualLabel(candidate);
            if (cleaned.Length > 0) { label = cleaned; }
        }
        if (label is "body region" or "body part" or "unknown region") { label = "body"; }
        return region.Count > 1 && ShouldPluralizePhrase(label)
            ? PluralizePhrase(label)
            : label;
    }

    private static string NormalizeDisplayLabel(string value)
    {
        string label = Regex.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), @"\s+", " ");
        label = Regex.Replace(label, @"\s+regions?$", string.Empty);
        return label;
    }

    private static string CleanVisualLabel(string value)
    {
        string label = (value ?? string.Empty).Trim().Trim('"', '\'', '.', ',', ';', ':');
        label = Regex.Replace(label, @"^(?:the|its)\s+", string.Empty, RegexOptions.IgnoreCase);
        label = Regex.Replace(label, @"\s+", " ");
        if (label.Length == 0 || label.Length > 64) { return string.Empty; }
        if (label.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5) { return string.Empty; }
        if (!Regex.IsMatch(label, @"^[\p{L}\p{M}][\p{L}\p{M}\p{N}\s'-]*$")) { return string.Empty; }
        string normalized = Normalize(label);
        string[] tacticalWords =
        {
            "aim", "avoid", "shoot", "target", "weak", "vulnerable", "damage",
            "multiplier", "percentage", "collidable", "hitbox", "protected"
        };
        if (tacticalWords.Any(normalized.Contains)) { return string.Empty; }
        return label.ToLowerInvariant();
    }

    private static bool IsGenericAnalyzerLabel(string label)
    {
        string normalized = Normalize(label);
        return normalized.Length == 0 ||
               normalized is "bodyregion" or "bodypart" or "unknownregion" or "limb" or "appendage" ||
               normalized.Contains("structureattack", StringComparison.Ordinal) ||
               normalized.StartsWith("limb", StringComparison.Ordinal) ||
               normalized.StartsWith("bodyregion", StringComparison.Ordinal);
    }

    private static string AddFacing(string label, string facing)
    {
        if (label.Length == 0) { return string.Empty; }
        return facing switch
        {
            "outer-facing" => "outer-facing " + label,
            "inner-facing" => "inner-facing " + label,
            "side-facing" => "side-facing " + label,
            _ => label
        };
    }

    private static string ResolveProtectedLabel(
        BestiaryTargetingRegion region,
        IReadOnlyDictionary<string, string>? visualLabels)
    {
        string label = ResolveDisplayLabel(region, visualLabels);
        if (label.Length == 0) { return string.Empty; }
        string facingPrefix = region.Facing switch
        {
            "outer-facing" => "outer-facing ",
            "inner-facing" => "inner-facing ",
            "side-facing" => "side-facing ",
            _ => string.Empty
        };
        if (label.EndsWith(" armor", StringComparison.OrdinalIgnoreCase) ||
            label.EndsWith(" armour", StringComparison.OrdinalIgnoreCase))
        {
            int separator = label.LastIndexOf(' ');
            string anatomy = label[..separator];
            if (region.Count > 1 && ShouldPluralizePhrase(anatomy))
            {
                anatomy = PluralizePhrase(anatomy);
            }
            return "armored " + facingPrefix + anatomy;
        }
        string normalized = Normalize(label);
        return normalized.Contains("armor", StringComparison.Ordinal) ||
               normalized.Contains("armour", StringComparison.Ordinal) ||
               normalized.Contains("shell", StringComparison.Ordinal) ||
               normalized.Contains("plate", StringComparison.Ordinal)
            ? facingPrefix + label
            : "armored " + facingPrefix + label;
    }

    private static string JoinWords(IReadOnlyList<string> values)
    {
        if (values.Count == 0) { return string.Empty; }
        if (values.Count == 1) { return values[0]; }
        return string.Join(", ", values.Take(values.Count - 1)) + " and " + values[^1];
    }

    private static string PluralizePhrase(string phrase)
    {
        string[] words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) { return phrase; }
        words[^1] = PluralizeWord(words[^1]);
        return string.Join(" ", words);
    }

    private static bool ShouldPluralizePhrase(string phrase)
    {
        string lastWord = phrase
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?
            .ToLowerInvariant() ?? string.Empty;
        return lastWord is
            "arm" or "claw" or "eye" or "fin" or "foot" or "hand" or "jaw" or
            "leg" or "mandible" or "pincer" or "pleopod" or "spike" or "tail" or "tentacle" or
            "thigh" or "tooth" or "wing";
    }

    private static string PluralizeWord(string word)
    {
        string lower = word.ToLowerInvariant();
        if (lower is "foot") { return "feet"; }
        if (lower is "tooth") { return "teeth"; }
        if (lower is "body") { return "bodies"; }
        if (lower is "torso") { return "torsos"; }
        if (lower.EndsWith("s", StringComparison.Ordinal) ||
            lower.EndsWith("x", StringComparison.Ordinal) ||
            lower.EndsWith("ch", StringComparison.Ordinal) ||
            lower.EndsWith("sh", StringComparison.Ordinal))
        {
            return word + "es";
        }
        if (lower.EndsWith("y", StringComparison.Ordinal) &&
            lower.Length > 1 &&
            !"aeiou".Contains(lower[^2]))
        {
            return word[..^1] + "ies";
        }
        return word + "s";
    }

    private static string Normalize(string? value)
        => new((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());
}

public static class BestiaryTargetingAnalyzer
{
    private const int AngularSamples = 72;
    private const float NeutralTolerance = 0.05f;

    public readonly struct PoseDefinition
    {
        public readonly Vector2 Position;
        public readonly float Rotation;

        public PoseDefinition(Vector2 position, float rotation)
        {
            Position = position;
            Rotation = rotation;
        }
    }

    public static BestiaryTargetingAnalysis Analyze(Character character)
        => Analyze(character, null);

    internal static BestiaryTargetingAnalysis Analyze(
        Character character,
        IReadOnlyDictionary<Limb, PoseDefinition>? poseByLimb)
    {
        if (character?.AnimController?.Limbs == null) { return BestiaryTargetingAnalysis.Empty; }

        var regions = new List<RegionDefinition>();
        foreach (Limb limb in character.AnimController.Limbs)
        {
            if (limb?.Params == null || limb.Params.Hide) { continue; }

            PoseDefinition pose = default;
            bool hasPose = poseByLimb != null && poseByLimb.TryGetValue(limb, out pose);
            regions.Add(new RegionDefinition
            {
                Name = limb.Params.Name,
                LimbType = limb.Params.Type.ToString(),
                Area = GetLimbArea(limb),
                Position = hasPose ? pose.Position : limb.SimPosition,
                RotationRadians = hasPose ? pose.Rotation : limb.body.TransformedRotation,
                Direction = limb.Dir,
                Targetable = !limb.IgnoreCollisions,
                Modifiers = limb.DamageModifiers?
                    .Select(ToDefinition)
                    .ToArray() ?? Array.Empty<ModifierDefinition>()
            });
        }
        SetRelativePositions(regions);
        return AnalyzeRegions(regions);
    }

    internal static BestiaryTargetingAnalysis Analyze(
        IReadOnlyList<RagdollParams.LimbParams> limbs,
        IReadOnlyDictionary<int, PoseDefinition>? poseByLimbId)
    {
        if (limbs == null || limbs.Count == 0) { return BestiaryTargetingAnalysis.Empty; }

        var regions = new List<RegionDefinition>();
        foreach (RagdollParams.LimbParams limb in limbs)
        {
            if (limb == null || limb.Hide) { continue; }

            PoseDefinition pose = default;
            bool hasPose = poseByLimbId != null && poseByLimbId.TryGetValue(limb.ID, out pose);
            regions.Add(new RegionDefinition
            {
                Name = limb.Name,
                LimbType = limb.Type.ToString(),
                Area = GetLimbArea(limb),
                Position = hasPose ? pose.Position : Vector2.Zero,
                RotationRadians = hasPose ? pose.Rotation : 0.0f,
                Direction = 1.0f,
                Targetable = !limb.IgnoreCollisions,
                Modifiers = limb.DamageModifiers?
                    .Where(modifier => modifier?.DamageModifier != null)
                    .Select(modifier => ToDefinition(modifier.DamageModifier))
                    .ToArray() ?? Array.Empty<ModifierDefinition>()
            });
        }
        SetRelativePositions(regions);
        return AnalyzeRegions(regions);
    }

    internal static BestiaryTargetingAnalysis AnalyzeRegions(IEnumerable<RegionDefinition> source)
    {
        RegionDefinition[] allRegions = source?.ToArray() ?? Array.Empty<RegionDefinition>();
        RegionDefinition[] targetable = allRegions
            .Where(region => region.Targetable)
            .ToArray();
        if (targetable.Length == 0) { return BestiaryTargetingAnalysis.Empty; }

        float maximumDistance = targetable
            .Select(region => region.RelativePosition.Length())
            .DefaultIfEmpty(0.0f)
            .Max();
        RegionAnalysis[] analyzed = targetable
            .Select(region => AnalyzeRegion(region, maximumDistance))
            .ToArray();
        float totalArea = analyzed.Sum(region => region.Area);
        if (totalArea <= 0.0f)
        {
            totalArea = analyzed.Length;
            foreach (RegionAnalysis region in analyzed) { region.Area = 1.0f; }
        }

        GroupAnalysis[] groups = analyzed
            .GroupBy(region => region.GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                float groupArea = group.Sum(region => region.Area);
                return new GroupAnalysis
                {
                    Label = group.First().Label,
                    GroupKey = group.Key,
                    Count = group.Count(),
                    Area = groupArea,
                    CenterScore = groupArea > 0.0f
                        ? group.Sum(region => region.CenterScore * region.Area) / groupArea
                        : group.Average(region => region.CenterScore),
                    Direct = group.First().Direct,
                    Burn = group.First().Burn
                };
            })
            .OrderByDescending(group => group.Area)
            .ToArray();
        foreach (GroupAnalysis group in groups) { group.AreaShare = group.Area / totalArea; }

        List<GroupAnalysis> selectedReliable = SelectReliableTargets(groups);
        GroupAnalysis[] weaknesses = SelectWeaknesses(groups);
        GroupAnalysis[] supplemental = SelectSupplementalReliableTargets(groups, selectedReliable, weaknesses);
        GroupAnalysis[] avoid = SelectAvoidTargets(groups, selectedReliable, weaknesses);
        string[] collisionless = allRegions
            .Where(region => !region.Targetable)
            .Select(region => CanonicalRegionLabel(region.Name, region.LimbType))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new BestiaryTargetingAnalysis(
            selectedReliable.Select((group, index) =>
                ToRegion(group, isFallback: !IsReliable(group))),
            supplemental.Select(group => ToRegion(group)),
            weaknesses.Select(group => ToWeaknessRegion(group)),
            avoid.Select(group => ToRegion(group, includeProtectedFacing: true)),
            collisionless);
    }

    private static RegionAnalysis AnalyzeRegion(RegionDefinition region, float maximumDistance)
    {
        string label = CanonicalRegionLabel(region.Name, region.LimbType);
        ChannelProfile direct = AnalyzeChannel(region, DamageChannel.Direct);
        ChannelProfile burn = AnalyzeChannel(region, DamageChannel.Burn);
        float distance = region.RelativePosition.Length();
        float centerScore = maximumDistance <= 0.0001f
            ? 1.0f
            : 1.0f - Math.Clamp(distance / maximumDistance, 0.0f, 1.0f);
        return new RegionAnalysis
        {
            Label = label,
            Area = IsFinitePositive(region.Area) ? region.Area : 1.0f,
            CenterScore = centerScore,
            Direct = direct,
            Burn = burn,
            GroupKey = label + "|" + direct.Signature + "|" + burn.Signature
        };
    }

    private static ChannelProfile AnalyzeChannel(RegionDefinition region, DamageChannel channel)
    {
        ModifierDefinition[] matching = region.Modifiers
            .Where(modifier => ModifierMatchesChannel(modifier, channel))
            .Where(ModifierCanApply)
            .ToArray();
        if (matching.Length == 0) { return ChannelProfile.Neutral; }

        var damageValues = new float[AngularSamples];
        var probabilityValues = new float[AngularSamples];
        var deflecting = new bool[AngularSamples];
        for (int sample = 0; sample < AngularSamples; sample++)
        {
            float angle = MathHelper.TwoPi * sample / AngularSamples;
            float damageMultiplier = 1.0f;
            float probabilityMultiplier = 1.0f;
            foreach (ModifierDefinition modifier in matching)
            {
                if (!SectorContainsAngle(modifier, region, angle)) { continue; }
                damageMultiplier *= Math.Clamp(modifier.DamageMultiplier, 0.0f, 20.0f);
                probabilityMultiplier *= Math.Clamp(modifier.ProbabilityMultiplier, 0.0f, 1.0f);
                deflecting[sample] |= modifier.DeflectProjectiles;
            }
            damageValues[sample] = Math.Clamp(damageMultiplier, 0.0f, 100.0f);
            probabilityValues[sample] = Math.Clamp(probabilityMultiplier, 0.0f, 1.0f);
        }

        float[] sortedDamage = damageValues.OrderBy(value => value).ToArray();
        float[] sortedProbability = probabilityValues.OrderBy(value => value).ToArray();
        float minimum = sortedDamage[0];
        float maximum = sortedDamage[^1];
        float median = sortedDamage[sortedDamage.Length / 2];
        float probabilityMinimum = sortedProbability[0];
        float probabilityMedian = sortedProbability[sortedProbability.Length / 2];
        float armoredCoverage = damageValues.Count(value => value < 1.0f - NeutralTolerance) /
                                (float)AngularSamples;
        float vulnerableCoverage = damageValues.Count(value => value > 1.0f + NeutralTolerance) /
                                   (float)AngularSamples;
        float suppressedCoverage = probabilityValues.Count(value => value < 0.5f) /
                                   (float)AngularSamples;
        float deflectCoverage = deflecting.Count(value => value) / (float)AngularSamples;

        bool[] vulnerableSamples = damageValues
            .Select(value => value > 1.0f + NeutralTolerance &&
                             value >= maximum - Math.Max(0.01f, Math.Abs(maximum) * 0.02f))
            .ToArray();
        bool[] protectedSamples = damageValues
            .Select((value, index) =>
                value < 1.0f - NeutralTolerance ||
                probabilityValues[index] < 0.5f ||
                deflecting[index])
            .ToArray();
        FacingClassification vulnerableFacing = ClassifyFacing(region.RelativePosition, vulnerableSamples);
        FacingClassification armoredFacing = ClassifyFacing(region.RelativePosition, protectedSamples);

        return new ChannelProfile(
            minimum,
            maximum,
            median,
            armoredCoverage,
            vulnerableCoverage,
            deflectCoverage,
            probabilityMinimum,
            probabilityMedian,
            suppressedCoverage,
            vulnerableFacing.Label,
            vulnerableFacing.Confidence,
            armoredFacing.Label,
            armoredFacing.Confidence);
    }

    private static bool ModifierMatchesChannel(ModifierDefinition modifier, DamageChannel channel)
    {
        if (modifier.AfflictionTypes.Length == 0 && modifier.AfflictionIdentifiers.Length == 0) { return true; }

        string expectedType = channel switch
        {
            DamageChannel.Direct => "damage",
            DamageChannel.Burn => "burn",
            _ => string.Empty
        };
        if (modifier.AfflictionTypes.Any(type => Normalize(type) == expectedType)) { return true; }

        foreach (string identifier in modifier.AfflictionIdentifiers)
        {
            if (AfflictionPrefab.Prefabs.TryGet(identifier, out AfflictionPrefab? prefab) &&
                prefab != null &&
                Normalize(prefab.AfflictionType.Value) == expectedType)
            {
                return true;
            }
            if (channel == DamageChannel.Direct && LooksLikeDirectDamageIdentifier(identifier)) { return true; }
        }
        return false;
    }

    private static bool LooksLikeDirectDamageIdentifier(string identifier)
    {
        string value = Normalize(identifier);
        return value.Contains("damage", StringComparison.Ordinal) ||
               value.Contains("wound", StringComparison.Ordinal) ||
               value.Contains("lacerat", StringComparison.Ordinal) ||
               value.Contains("blunt", StringComparison.Ordinal) ||
               value.Contains("gunshot", StringComparison.Ordinal) ||
               value.Contains("bite", StringComparison.Ordinal);
    }

    private static bool ModifierCanApply(ModifierDefinition modifier)
    {
        if (!IsFinite(modifier.DamageMultiplier) || !IsFinite(modifier.ProbabilityMultiplier))
        {
            return false;
        }
        float span = Math.Abs(modifier.SectorEndDegrees - modifier.SectorStartDegrees);
        return span > 0.001f;
    }

    private static bool SectorContainsAngle(
        ModifierDefinition modifier,
        RegionDefinition region,
        float angle)
    {
        float start = MathHelper.ToRadians(modifier.SectorStartDegrees);
        float end = MathHelper.ToRadians(modifier.SectorEndDegrees);
        float span = Math.Abs(end - start);
        if (span >= MathHelper.TwoPi) { return true; }
        if (span <= 0.00001f) { return false; }

        float center = region.RotationRadians +
                       (MathHelper.PiOver2 - (start + end) * 0.5f) *
                       (region.Direction < 0.0f ? -1.0f : 1.0f);
        return Math.Abs(WrapAngle(angle - center)) < span * 0.5f;
    }

    private static FacingClassification ClassifyFacing(
        Vector2 relativePosition,
        IReadOnlyList<bool> relevantSamples)
    {
        int relevantCount = relevantSamples.Count(value => value);
        if (relevantCount == 0) { return FacingClassification.None; }
        if (relevantCount >= AngularSamples * 0.75f)
        {
            return new FacingClassification("all-around", 1.0f);
        }
        if (relativePosition.LengthSquared() < 0.0001f)
        {
            return new FacingClassification("directional", 0.0f);
        }

        Vector2 outward = Vector2.Normalize(relativePosition);
        int outer = 0;
        int inner = 0;
        int side = 0;
        for (int sample = 0; sample < relevantSamples.Count; sample++)
        {
            if (!relevantSamples[sample]) { continue; }
            float angle = MathHelper.TwoPi * sample / AngularSamples;
            Vector2 surfaceDirection = -new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            float radialAlignment = Vector2.Dot(surfaceDirection, outward);
            if (radialAlignment > 0.35f) { outer++; }
            else if (radialAlignment < -0.35f) { inner++; }
            else { side++; }
        }

        int strongest = Math.Max(outer, Math.Max(inner, side));
        float confidence = strongest / (float)relevantCount;
        if (confidence < 0.6f) { return new FacingClassification("directional", confidence); }
        if (outer == strongest) { return new FacingClassification("outer-facing", confidence); }
        if (inner == strongest) { return new FacingClassification("inner-facing", confidence); }
        return new FacingClassification("side-facing", confidence);
    }

    private static float WrapAngle(float angle)
    {
        while (angle > MathHelper.Pi) { angle -= MathHelper.TwoPi; }
        while (angle < -MathHelper.Pi) { angle += MathHelper.TwoPi; }
        return angle;
    }

    private static List<GroupAnalysis> SelectReliableTargets(GroupAnalysis[] groups)
    {
        GroupAnalysis[] reliable = groups
            .Where(IsReliable)
            .OrderByDescending(TargetScore)
            .ToArray();
        List<GroupAnalysis> selected = SelectDistinctLabels(reliable, 2);
        if (selected.Count > 1 && selected[1].AreaShare < 0.03f)
        {
            selected.RemoveAt(1);
        }
        if (selected.Count > 0) { return selected; }

        GroupAnalysis? fallback = groups
            .OrderByDescending(EffectiveDamage)
            .ThenByDescending(TargetScore)
            .FirstOrDefault();
        return fallback == null ? new List<GroupAnalysis>() : new List<GroupAnalysis> { fallback };
    }

    private static GroupAnalysis[] SelectSupplementalReliableTargets(
        GroupAnalysis[] groups,
        IReadOnlyCollection<GroupAnalysis> selectedReliable,
        IReadOnlyCollection<GroupAnalysis> weaknesses)
    {
        var excludedKeys = selectedReliable
            .Concat(weaknesses)
            .Select(group => group.GroupKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludedLabels = selectedReliable
            .Concat(weaknesses)
            .Select(group => group.Label)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        GroupAnalysis[] candidates = groups
            .Where(IsReliable)
            .Where(group => !excludedKeys.Contains(group.GroupKey) &&
                            !excludedLabels.Contains(group.Label))
            .ToArray();
        GroupAnalysis? coreBody = candidates
            .Where(group => group.AreaShare >= 0.01f && IsCoreBodyLabel(group.Label))
            .OrderByDescending(group => CoreBodyPriority(group.Label))
            .ThenByDescending(TargetScore)
            .FirstOrDefault();
        IEnumerable<GroupAnalysis> ranked = coreBody == null
            ? candidates
            : new[] { coreBody }.Concat(candidates.Where(group => group != coreBody));
        return SelectDistinctLabels(
                ranked
                    .Where(group => group == coreBody || group.AreaShare >= 0.03f)
                    .OrderByDescending(group => group == coreBody)
                    .ThenByDescending(TargetScore),
                4)
            .ToArray();
    }

    private static bool IsCoreBodyLabel(string label)
        => CoreBodyPriority(label) > 0;

    private static int CoreBodyPriority(string label)
    {
        string normalized = Normalize(label);
        return normalized switch
        {
            "torso" or "body" or "mainbody" or "trunk" => 3,
            "chest" or "abdomen" or "belly" or "core" => 2,
            "waist" or "pelvis" => 1,
            _ => 0
        };
    }

    private static GroupAnalysis[] SelectWeaknesses(GroupAnalysis[] groups)
    {
        GroupAnalysis? direct = groups
            .Where(group => group.Direct.Maximum > 1.0f + NeutralTolerance &&
                            group.Direct.VulnerableCoverage >= 0.05f)
            .OrderByDescending(group =>
                group.Direct.Maximum *
                MathF.Sqrt(Math.Max(group.AreaShare, 0.005f)) *
                (0.5f + group.Direct.VulnerableCoverage))
            .ThenByDescending(TargetScore)
            .FirstOrDefault();
        if (direct != null) { return new[] { direct }; }

        GroupAnalysis? burn = groups
            .Where(group => group.Burn.Maximum >= 1.5f &&
                            group.Burn.Maximum > group.Direct.Maximum + 0.25f &&
                            group.Burn.VulnerableCoverage >= 0.05f)
            .OrderByDescending(group =>
                group.Burn.Maximum *
                MathF.Sqrt(Math.Max(group.AreaShare, 0.005f)) *
                (0.5f + group.Burn.VulnerableCoverage))
            .ThenByDescending(TargetScore)
            .FirstOrDefault();
        return burn == null ? Array.Empty<GroupAnalysis>() : new[] { burn };
    }

    private static GroupAnalysis[] SelectAvoidTargets(
        GroupAnalysis[] groups,
        IReadOnlyCollection<GroupAnalysis> selectedReliable,
        IReadOnlyCollection<GroupAnalysis> weaknesses)
    {
        if (selectedReliable.Count == 0) { return Array.Empty<GroupAnalysis>(); }
        var selectedKeys = selectedReliable
            .Select(group => group.GroupKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedLabels = selectedReliable
            .Select(group => group.Label)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, GroupAnalysis> weaknessesByLabel = weaknesses
            .GroupBy(group => group.Label, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        float referenceEffectiveness = selectedReliable.Max(EffectiveDamage);

        GroupAnalysis[] candidates = groups
            .Where(group => !selectedKeys.Contains(group.GroupKey))
            .Where(group => !selectedLabels.Contains(group.Label))
            .Where(group => group.AreaShare >= 0.03f)
            .Where(IsProtected)
            .Where(group => !weaknessesByLabel.TryGetValue(group.Label, out GroupAnalysis? weakness) ||
                            HasDistinctDirectionalArcs(weakness.Direct, group.Direct))
            .Where(group =>
                EffectiveDamage(group) <= referenceEffectiveness * 0.85f ||
                group.Direct.DeflectCoverage >= 0.5f ||
                group.Direct.SuppressedCoverage >= 0.5f)
            .OrderBy(EffectiveDamage)
            .ThenByDescending(group => group.Area)
            .ToArray();
        return SelectDistinctLabels(candidates, 3).ToArray();
    }

    private static bool HasDistinctDirectionalArcs(
        ChannelProfile weakness,
        ChannelProfile protection)
    {
        string weakFacing = ReliableFacing(
            weakness.VulnerableFacing,
            weakness.VulnerableFacingConfidence);
        string protectedFacing = ReliableFacing(
            protection.ArmoredFacing,
            protection.ArmoredFacingConfidence);
        return weakFacing is "outer-facing" or "inner-facing" or "side-facing" &&
               protectedFacing is "outer-facing" or "inner-facing" or "side-facing" &&
               !string.Equals(weakFacing, protectedFacing, StringComparison.Ordinal);
    }

    private static List<GroupAnalysis> SelectDistinctLabels(
        IEnumerable<GroupAnalysis> source,
        int limit)
    {
        var selected = new List<GroupAnalysis>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GroupAnalysis group in source)
        {
            if (!labels.Add(group.Label)) { continue; }
            selected.Add(group);
            if (selected.Count >= limit) { break; }
        }
        return selected;
    }

    private static bool IsReliable(GroupAnalysis group)
        => group.Direct.ArmoredCoverage < 0.25f &&
           group.Direct.DeflectCoverage < 0.25f &&
           group.Direct.Median >= 0.95f &&
           group.Direct.ProbabilityMedian >= 0.9f &&
           group.Direct.SuppressedCoverage < 0.25f;

    private static bool IsProtected(GroupAnalysis group)
        => (group.Direct.ArmoredCoverage >= 0.4f && group.Direct.Median < 0.8f) ||
           group.Direct.DeflectCoverage >= 0.4f ||
           group.Direct.ProbabilityMedian < 0.6f ||
           group.Direct.SuppressedCoverage >= 0.5f;

    private static float TargetScore(GroupAnalysis group)
    {
        float area = MathF.Sqrt(Math.Max(group.AreaShare, 0.005f));
        float center = 1.0f + 1.75f * group.CenterScore * group.CenterScore;
        float repeat = 1.0f + Math.Min(Math.Max(group.Count - 1, 0), 3) * 0.08f;
        return EffectiveDamage(group) * area * center * repeat;
    }

    private static float EffectiveDamage(GroupAnalysis group)
        => group.Direct.Median *
           group.Direct.ProbabilityMedian *
           (1.0f - Math.Clamp(group.Direct.DeflectCoverage, 0.0f, 1.0f) * 0.75f);

    private static BestiaryTargetingRegion ToRegion(
        GroupAnalysis group,
        bool isFallback = false,
        bool includeProtectedFacing = false)
        => new()
        {
            Label = group.Label,
            Count = group.Count,
            Facing = includeProtectedFacing
                ? ReliableFacing(group.Direct.ArmoredFacing, group.Direct.ArmoredFacingConfidence)
                : string.Empty,
            DeflectsProjectiles = group.Direct.DeflectCoverage > 0.0f,
            IsFallback = isFallback
        };

    private static BestiaryTargetingRegion ToWeaknessRegion(GroupAnalysis group)
    {
        bool direct = group.Direct.Maximum > 1.0f + NeutralTolerance &&
                      group.Direct.VulnerableCoverage >= 0.05f;
        ChannelProfile profile = direct ? group.Direct : group.Burn;
        return new BestiaryTargetingRegion
        {
            Label = group.Label,
            Count = group.Count,
            Channel = direct ? "direct" : "burn",
            Facing = ReliableFacing(profile.VulnerableFacing, profile.VulnerableFacingConfidence)
        };
    }

    private static string ReliableFacing(string facing, float confidence)
    {
        if (string.IsNullOrWhiteSpace(facing)) { return string.Empty; }
        return confidence >= 0.6f || facing == "all-around" ? facing : "directional";
    }

    private static ModifierDefinition ToDefinition(DamageModifier modifier)
        => new()
        {
            DamageMultiplier = modifier.DamageMultiplier,
            ProbabilityMultiplier = modifier.ProbabilityMultiplier,
            SectorStartDegrees = modifier.ArmorSector.X,
            SectorEndDegrees = modifier.ArmorSector.Y,
            DeflectProjectiles = modifier.DeflectProjectiles,
            AfflictionTypes = SplitValues(modifier.AfflictionTypes),
            AfflictionIdentifiers = SplitValues(modifier.AfflictionIdentifiers)
        };

    private static string[] SplitValues(string? value)
        => (value ?? string.Empty)
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part.Length > 0)
            .ToArray();

    private static float GetLimbArea(Limb limb)
    {
        try
        {
            if (limb.body?.FarseerBody?.FixtureList != null)
            {
                float area = limb.body.FarseerBody.FixtureList
                    .Select(fixture => fixture.Shape.MassData.Area)
                    .Where(IsFinitePositive)
                    .Sum();
                if (area > 0.0f) { return area; }
            }
        }
        catch
        {
        }

        return GetLimbArea(limb.Params);
    }

    private static float GetLimbArea(RagdollParams.LimbParams limb)
    {
        float radius = Math.Abs(limb.Radius);
        float width = Math.Abs(limb.Width);
        float height = Math.Abs(limb.Height);
        if (radius > 0.0f)
        {
            float length = Math.Max(width, height);
            return MathF.PI * radius * radius +
                   Math.Max(0.0f, length - radius * 2.0f) * radius * 2.0f;
        }
        return Math.Max(width, 1.0f) * Math.Max(height, 1.0f);
    }

    private static void SetRelativePositions(IReadOnlyList<RegionDefinition> regions)
    {
        RegionDefinition[] centered = regions
            .Where(region => region.Targetable &&
                             IsFinite(region.Position.X) &&
                             IsFinite(region.Position.Y))
            .ToArray();
        if (centered.Length == 0) { return; }

        float totalWeight = centered.Sum(region =>
            IsFinitePositive(region.Area) ? region.Area : 1.0f);
        Vector2 center = Vector2.Zero;
        foreach (RegionDefinition region in centered)
        {
            float weight = IsFinitePositive(region.Area) ? region.Area : 1.0f;
            center += region.Position * (weight / totalWeight);
        }
        foreach (RegionDefinition region in regions)
        {
            region.RelativePosition = region.Position - center;
        }
    }

    private static string CanonicalRegionLabel(string? name, string? limbType)
    {
        string raw = string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();
        string typeLabel = CanonicalLimbTypeLabel(limbType);
        if (raw.Length == 0 || LooksGeneratedRegionName(raw, typeLabel))
        {
            raw = typeLabel.Length > 0 ? typeLabel : "body region";
        }

        raw = Regex.Replace(raw, @"\(\s*\d+\s*\)$", string.Empty);
        raw = raw.Replace('_', ' ').Replace('-', ' ');
        raw = Regex.Replace(raw, @"(?<=[a-z])(?=[A-Z])", " ");
        raw = Regex.Replace(raw, @"(?:\s*\d+)+[A-Za-z]?$", string.Empty);
        if (Regex.IsMatch(
                raw,
                @"^(?:arm|leg|hand|foot|thigh|tail|fin|tentacle|appendage|pleopod)\s+[A-Za-z]$",
                RegexOptions.IgnoreCase))
        {
            raw = Regex.Replace(raw, @"\s+[A-Za-z]$", string.Empty);
        }
        raw = Regex.Replace(raw, @"\s+", " ").Trim();
        if (raw.Length == 0 || Regex.IsMatch(raw, @"^limb\s*\d*$", RegexOptions.IgnoreCase))
        {
            raw = typeLabel.Length > 0 ? typeLabel : "body region";
        }
        raw = Regex.Replace(
            raw,
            @"^(.+)\s+(small|large)$",
            "$2 $1",
            RegexOptions.IgnoreCase);
        return raw.ToLowerInvariant();
    }

    private static bool LooksGeneratedRegionName(string raw, string typeLabel)
    {
        string compact = Normalize(raw);
        if (compact.Length == 0 ||
            compact.StartsWith("limb", StringComparison.Ordinal) ||
            compact is "none" or "bodypart" or "bodyregion")
        {
            return true;
        }
        if (typeLabel.Length == 0 || !compact.Any(char.IsDigit)) { return false; }

        string type = Normalize(typeLabel);
        if (compact.Contains(type, StringComparison.Ordinal)) { return true; }
        return Regex.IsMatch(
            compact,
            @"^(?:left|right|front|back|upper|lower)?(?:arm|leg|hand|foot|thigh|tail|fin|tentacle|appendage|body|part|segment)[a-z]*\d+[a-z]*$",
            RegexOptions.IgnoreCase);
    }

    private static string CanonicalLimbTypeLabel(string? limbType)
    {
        string normalized = Normalize(limbType);
        if (normalized is "" or "none") { return string.Empty; }
        if (normalized is "leftthigh" or "rightthigh") { return "thigh"; }
        if (normalized is "leftleg" or "rightleg") { return "leg"; }
        if (normalized is "leftfoot" or "rightfoot") { return "foot"; }
        if (normalized is "leftarm" or "rightarm") { return "arm"; }
        if (normalized is "lefthand" or "righthand") { return "hand"; }
        return Regex.Replace(limbType ?? string.Empty, @"(?<=[a-z])(?=[A-Z])", " ");
    }

    private static string Normalize(string? value)
        => new((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

    private static bool IsFinite(float value)
        => !float.IsNaN(value) && !float.IsInfinity(value);

    private static bool IsFinitePositive(float value)
        => value > 0.0f && IsFinite(value);

    private enum DamageChannel
    {
        Direct,
        Burn
    }

    internal sealed class RegionDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string LimbType { get; set; } = string.Empty;
        public float Area { get; set; }
        public Vector2 Position { get; set; }
        public Vector2 RelativePosition { get; set; }
        public float RotationRadians { get; set; }
        public float Direction { get; set; } = 1.0f;
        public bool Targetable { get; set; } = true;
        public ModifierDefinition[] Modifiers { get; set; } = Array.Empty<ModifierDefinition>();
    }

    internal sealed class ModifierDefinition
    {
        public float DamageMultiplier { get; set; } = 1.0f;
        public float ProbabilityMultiplier { get; set; } = 1.0f;
        public float SectorStartDegrees { get; set; }
        public float SectorEndDegrees { get; set; } = 360.0f;
        public bool DeflectProjectiles { get; set; }
        public string[] AfflictionTypes { get; set; } = Array.Empty<string>();
        public string[] AfflictionIdentifiers { get; set; } = Array.Empty<string>();
    }

    private sealed class RegionAnalysis
    {
        public string Label { get; set; } = string.Empty;
        public string GroupKey { get; set; } = string.Empty;
        public float Area { get; set; }
        public float CenterScore { get; set; }
        public ChannelProfile Direct { get; set; } = ChannelProfile.Neutral;
        public ChannelProfile Burn { get; set; } = ChannelProfile.Neutral;
    }

    private sealed class GroupAnalysis
    {
        public string Label { get; set; } = string.Empty;
        public string GroupKey { get; set; } = string.Empty;
        public int Count { get; set; }
        public float Area { get; set; }
        public float AreaShare { get; set; }
        public float CenterScore { get; set; }
        public ChannelProfile Direct { get; set; } = ChannelProfile.Neutral;
        public ChannelProfile Burn { get; set; } = ChannelProfile.Neutral;
    }

    private readonly struct FacingClassification
    {
        public static readonly FacingClassification None = new(string.Empty, 0.0f);

        public readonly string Label;
        public readonly float Confidence;

        public FacingClassification(string label, float confidence)
        {
            Label = label;
            Confidence = confidence;
        }
    }

    private sealed class ChannelProfile
    {
        public static readonly ChannelProfile Neutral = new(
            1.0f,
            1.0f,
            1.0f,
            0.0f,
            0.0f,
            0.0f,
            1.0f,
            1.0f,
            0.0f,
            string.Empty,
            0.0f,
            string.Empty,
            0.0f);

        public float Minimum { get; }
        public float Maximum { get; }
        public float Median { get; }
        public float ArmoredCoverage { get; }
        public float VulnerableCoverage { get; }
        public float DeflectCoverage { get; }
        public float ProbabilityMinimum { get; }
        public float ProbabilityMedian { get; }
        public float SuppressedCoverage { get; }
        public string VulnerableFacing { get; }
        public float VulnerableFacingConfidence { get; }
        public string ArmoredFacing { get; }
        public float ArmoredFacingConfidence { get; }
        public string Signature { get; }

        public ChannelProfile(
            float minimum,
            float maximum,
            float median,
            float armoredCoverage,
            float vulnerableCoverage,
            float deflectCoverage,
            float probabilityMinimum,
            float probabilityMedian,
            float suppressedCoverage,
            string vulnerableFacing,
            float vulnerableFacingConfidence,
            string armoredFacing,
            float armoredFacingConfidence)
        {
            Minimum = minimum;
            Maximum = maximum;
            Median = median;
            ArmoredCoverage = armoredCoverage;
            VulnerableCoverage = vulnerableCoverage;
            DeflectCoverage = deflectCoverage;
            ProbabilityMinimum = probabilityMinimum;
            ProbabilityMedian = probabilityMedian;
            SuppressedCoverage = suppressedCoverage;
            VulnerableFacing = vulnerableFacing;
            VulnerableFacingConfidence = vulnerableFacingConfidence;
            ArmoredFacing = armoredFacing;
            ArmoredFacingConfidence = armoredFacingConfidence;
            Signature = string.Join("|",
                Math.Round(minimum, 2),
                Math.Round(maximum, 2),
                Math.Round(median, 2),
                Math.Round(armoredCoverage, 2),
                Math.Round(vulnerableCoverage, 2),
                Math.Round(deflectCoverage, 2),
                Math.Round(probabilityMinimum, 2),
                Math.Round(probabilityMedian, 2),
                Math.Round(suppressedCoverage, 2),
                vulnerableFacing,
                Math.Round(vulnerableFacingConfidence, 2),
                armoredFacing,
                Math.Round(armoredFacingConfidence, 2));
        }
    }
}
