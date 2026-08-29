using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace AI_NPCs.Shared.Bestiary;

public enum BestiaryMechanicSection
{
    Biology,
    Behavior,
    Threats
}

public enum BestiaryMechanicKind
{
    Sensory,
    Latch,
    CaptureFeed,
    Charge,
    ProjectileVolley,
    Tether,
    Aura,
    DamageReaction,
    DeathBurst,
    Summon,
    Transform,
    Growth,
    StateChange,
    PetProduction
}

public sealed class BestiaryMechanicDescriptor
{
    public BestiaryMechanicKind Kind { get; set; }
    public BestiaryMechanicSection Section { get; set; }
    public int Priority { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public string[] Targets { get; set; } = Array.Empty<string>();
    public float? Range { get; set; }
    public float? Magnitude { get; set; }
    public string[] Effects { get; set; } = Array.Empty<string>();
    public string[] SpawnedEntities { get; set; } = Array.Empty<string>();
    public string Summary { get; set; } = string.Empty;
    public string Evidence { get; set; } = string.Empty;
}

public sealed class BestiaryMechanicProfile
{
    public static readonly BestiaryMechanicProfile Empty = new(Array.Empty<BestiaryMechanicDescriptor>());

    public BestiaryMechanicDescriptor[] Mechanics { get; }

    public BestiaryMechanicProfile(IEnumerable<BestiaryMechanicDescriptor> mechanics)
    {
        Mechanics = Consolidate(mechanics)
            .Where(mechanic => !string.IsNullOrWhiteSpace(mechanic.Summary))
            .OrderByDescending(mechanic => mechanic.Priority)
            .ThenBy(mechanic => mechanic.Summary, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IEnumerable<string> GetFacts(BestiaryMechanicSection section, int limit)
        => Mechanics
            .Where(mechanic => mechanic.Section == section)
            .Select(mechanic => mechanic.Summary)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, limit));

    private static IEnumerable<BestiaryMechanicDescriptor> Consolidate(
        IEnumerable<BestiaryMechanicDescriptor> source)
    {
        var mechanics = source.ToList();
        BestiaryMechanicDescriptor[] latches = mechanics
            .Where(mechanic => mechanic.Kind == BestiaryMechanicKind.Latch).ToArray();
        if (latches.Length > 1)
        {
            mechanics.RemoveAll(mechanic => mechanic.Kind == BestiaryMechanicKind.Latch);
            string[] targets = latches.SelectMany(mechanic => mechanic.Targets)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string summary = "can latch onto " + JoinNaturalList(targets);
            float? duration = latches.Where(mechanic => mechanic.Range.HasValue)
                .Select(mechanic => mechanic.Range).Max();
            if (latches.Any(mechanic => mechanic.Summary.Contains("weld itself", StringComparison.OrdinalIgnoreCase)))
            {
                summary += " and weld itself in place";
            }
            if (duration is > 0.0f) { summary += " for up to " + FormatNumber(duration.Value) + " seconds"; }
            if (latches.Any(mechanic => mechanic.Summary.Contains("damaging", StringComparison.OrdinalIgnoreCase)))
            {
                summary += ", damaging its attachment when torn free";
            }
            mechanics.Add(new BestiaryMechanicDescriptor
            {
                Kind = BestiaryMechanicKind.Latch,
                Section = BestiaryMechanicSection.Behavior,
                Priority = latches.Max(mechanic => mechanic.Priority),
                Targets = targets,
                Range = duration,
                Magnitude = latches.Where(mechanic => mechanic.Magnitude.HasValue)
                    .Select(mechanic => mechanic.Magnitude).Max(),
                Summary = summary,
                Evidence = "AI/LatchOnto (consolidated)"
            });
        }

        foreach (IGrouping<string, BestiaryMechanicDescriptor> group in mechanics
                     .Where(mechanic => mechanic.Kind == BestiaryMechanicKind.Aura)
                     .GroupBy(mechanic => string.Join("|", mechanic.Effects
                         .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1)
                     .ToArray())
        {
            BestiaryMechanicDescriptor[] auras = group.ToArray();
            foreach (BestiaryMechanicDescriptor aura in auras) { mechanics.Remove(aura); }
            string[] effects = auras.SelectMany(aura => aura.Effects)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string[] rawTargets = auras.SelectMany(aura => aura.Targets)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string target = rawTargets.Any(value => value.Contains("human", StringComparison.OrdinalIgnoreCase)) &&
                            rawTargets.Any(value => value.Contains("creature", StringComparison.OrdinalIgnoreCase))
                ? "nearby characters"
                : rawTargets.FirstOrDefault() ?? "nearby characters";
            float? range = auras.Where(aura => aura.Range.HasValue).Select(aura => aura.Range).Max();
            string summary = "affects " + target + " with " + JoinNaturalList(effects);
            if (range is > 0.0f) { summary += " within " + FormatNumber(range.Value) + " units"; }
            mechanics.Add(new BestiaryMechanicDescriptor
            {
                Kind = BestiaryMechanicKind.Aura,
                Section = BestiaryMechanicSection.Threats,
                Priority = auras.Max(aura => aura.Priority),
                Trigger = auras[0].Trigger,
                Targets = new[] { target },
                Range = range,
                Effects = effects,
                Summary = summary,
                Evidence = "StatusEffect[NearbyCharacters] (consolidated)"
            });
        }
        return mechanics;
    }

    private static string JoinNaturalList(IReadOnlyList<string> values)
        => values.Count switch
        {
            0 => string.Empty,
            1 => values[0],
            2 => values[0] + " and " + values[1],
            _ => string.Join(", ", values.Take(values.Count - 1)) + ", and " + values[^1]
        };

    private static string FormatNumber(float value)
        => value.ToString(Math.Abs(value % 1.0f) < 0.001f ? "0" : "0.##", CultureInfo.InvariantCulture);
}

public sealed class BestiaryMechanicContext
{
    public string SpeciesIdentifier { get; set; } = string.Empty;
    public IReadOnlyCollection<XElement> CharacterElements { get; set; } = Array.Empty<XElement>();
    public IReadOnlyCollection<XElement> RagdollElements { get; set; } = Array.Empty<XElement>();
    public Func<string, IEnumerable<XElement>> ResolveItemElements { get; set; } = _ => Array.Empty<XElement>();
    public Func<string, IEnumerable<XElement>> ResolveAfflictionElements { get; set; } = _ => Array.Empty<XElement>();
    public Func<string, string> ResolveItemName { get; set; } = HumanizeIdentifier;
    public Func<string, string> ResolveAfflictionName { get; set; } = HumanizeIdentifier;
    public Func<string, string> ResolveCreatureName { get; set; } = HumanizeIdentifier;

    private static string HumanizeIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var result = new StringBuilder(value.Length + 8);
        char previous = '\0';
        foreach (char c in value.Trim())
        {
            if (c is '_' or '-' or '.')
            {
                if (result.Length > 0 && result[^1] != ' ') { result.Append(' '); }
            }
            else
            {
                if (char.IsUpper(c) && char.IsLower(previous) && result.Length > 0 && result[^1] != ' ')
                {
                    result.Append(' ');
                }
                result.Append(c);
            }
            previous = c;
        }
        return result.ToString().Trim();
    }
}

public static class BestiaryMechanicClassifier
{
    public static BestiaryMechanicProfile Analyze(BestiaryMechanicContext context)
        => new Analyzer(context).Analyze();

    private sealed class Analyzer
    {
        private const int MaximumDependencyDepth = 3;

        private readonly BestiaryMechanicContext context;
        private readonly List<BestiaryMechanicDescriptor> mechanics = new();
        private readonly HashSet<string> mechanicKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> visitedItems = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> visitedAfflictions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, XElement[]> itemCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, XElement[]> afflictionCache = new(StringComparer.OrdinalIgnoreCase);

        public Analyzer(BestiaryMechanicContext context)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public BestiaryMechanicProfile Analyze()
        {
            XElement[] characterElements = context.CharacterElements.Where(element => element != null).ToArray();
            XElement[] ragdollElements = context.RagdollElements.Where(element => element != null).ToArray();

            AnalyzeSensoryTraits(characterElements);
            AnalyzeAi(characterElements);

            foreach (XElement ragdoll in ragdollElements)
            {
                foreach (XElement attack in ragdoll.Descendants().Where(element => IsNamed(element, "attack")))
                {
                    AnalyzeAttack(attack);
                }
            }

            foreach (XElement root in characterElements.Concat(ragdollElements))
            {
                foreach (XElement effect in root.Descendants().Where(element =>
                             IsNamed(element, "statuseffect") &&
                             !element.Ancestors().Any(ancestor => IsNamed(ancestor, "attack"))))
                {
                    AnalyzeStatusEffect(effect, string.Empty, 0);
                }
            }

            return new BestiaryMechanicProfile(mechanics);
        }

        private void AnalyzeSensoryTraits(IReadOnlyCollection<XElement> characterElements)
        {
            if (FirstBool(characterElements, "hideinsonar") == true)
            {
                Add(BestiaryMechanicKind.Sensory, BestiaryMechanicSection.Threats, 92,
                    "hidden from active sonar", evidence: "Character@HideInSonar");
            }
            if (FirstBool(characterElements, "hideinthermalgoggles") == true)
            {
                Add(BestiaryMechanicKind.Sensory, BestiaryMechanicSection.Threats, 91,
                    "hidden from thermal goggles", evidence: "Character@HideInThermalGoggles");
            }

            float? sonarDisruption = FirstFloat(characterElements, "sonardisruption");
            if (sonarDisruption is > 0.0f)
            {
                Add(BestiaryMechanicKind.Sensory, BestiaryMechanicSection.Threats, 90,
                    "disrupts sonar at strength " + FormatNumber(sonarDisruption.Value),
                    magnitude: sonarDisruption, evidence: "Character@SonarDisruption");
            }

            float? distantSonarRange = FirstFloat(characterElements, "distantsonarrange");
            if (distantSonarRange is > 0.0f)
            {
                Add(BestiaryMechanicKind.Sensory, BestiaryMechanicSection.Behavior, 55,
                    "produces a distant sonar signature detectable up to " +
                    FormatNumber(distantSonarRange.Value) + " units",
                    range: distantSonarRange, evidence: "Character@DistantSonarRange");
            }
        }

        private void AnalyzeAi(IEnumerable<XElement> characterElements)
        {
            XElement[] aiElements = characterElements.SelectMany(element =>
                    element.DescendantsAndSelf().Where(candidate => IsNamed(candidate, "ai")))
                .ToArray();

            foreach (XElement latch in aiElements.SelectMany(ai => ai.Descendants())
                         .Where(element => IsNamed(element, "latchonto")))
            {
                var targets = new List<string>();
                if (ParseBool(latch, "attachtocharacters") == true) { targets.Add("characters"); }
                if (ParseBool(latch, "attachtosub") == true) { targets.Add("submarines"); }
                if (ParseBool(latch, "attachtowalls") == true) { targets.Add("walls"); }
                if (targets.Count == 0) { targets.Add("targets"); }

                string summary = "can latch onto " + JoinNaturalList(targets);
                if (ParseBool(latch, "weld") == true) { summary += " and weld itself in place"; }
                float? duration = ParseFloat(latch, "maxattachduration");
                if (duration is > 0.0f) { summary += " for up to " + FormatNumber(duration.Value) + " seconds"; }
                float? damage = ParseFloat(latch, "damageondetach");
                if (damage is > 0.0f) { summary += ", damaging its attachment when torn free"; }

                Add(BestiaryMechanicKind.Latch, BestiaryMechanicSection.Behavior, 82, summary,
                    targets: targets, range: duration, magnitude: damage, evidence: "AI/LatchOnto");
            }

            foreach (XElement pet in aiElements.SelectMany(ai => ai.Descendants())
                         .Where(element => IsNamed(element, "petbehavior")))
            {
                string[] produced = pet.Descendants().Where(element =>
                        IsNamed(element, "itemproduction"))
                    .SelectMany(production => production.Descendants().Where(element => IsNamed(element, "item")))
                    .Select(element => Attribute(element, "identifier"))
                    .Where(identifier => identifier.Length > 0)
                    .Select(SafeItemName)
                    .Where(name => name.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .ToArray();
                if (produced.Length == 0) { continue; }

                Add(BestiaryMechanicKind.PetProduction, BestiaryMechanicSection.Biology, 72,
                    "can produce " + JoinNaturalList(produced) + " when fed and content",
                    effects: produced, evidence: "AI/PetBehavior/ItemProduction");
            }
        }

        private void AnalyzeAttack(XElement attack)
        {
            string condition = DescribeCondition(attack.Descendants()
                .FirstOrDefault(element => IsNamed(element, "conditional")));
            string afterAttack = Normalize(Attribute(attack, "afterattack"));
            string secondary = Normalize(Attribute(attack, "afterattacksecondary"));

            if (afterAttack == "eat" || secondary == "eat")
            {
                Add(BestiaryMechanicKind.CaptureFeed, BestiaryMechanicSection.Behavior, 98,
                    AppendCondition("can seize and consume characters after a successful attack", condition),
                    trigger: "attack", targets: new[] { "characters" }, evidence: "Attack@AfterAttack=Eat");
            }
            if (afterAttack == "followthroughwithoutobstacleavoidance" ||
                secondary == "followthroughwithoutobstacleavoidance")
            {
                Add(BestiaryMechanicKind.Charge, BestiaryMechanicSection.Behavior, 84,
                    AppendCondition("follows through on charge attacks without obstacle avoidance", condition),
                    trigger: "attack", evidence: "Attack@AfterAttack=FollowThroughWithoutObstacleAvoidance");
            }

            XElement[] spawnItems = attack.Descendants().Where(element => IsNamed(element, "spawnitem")).ToArray();
            foreach (IGrouping<string, XElement> group in spawnItems
                         .SelectMany(element => SplitValues(FirstNonEmpty(
                                 Attribute(element, "identifier"),
                                 Attribute(element, "identifiers")))
                             .Select(identifier => (Identifier: identifier, Element: element)))
                         .GroupBy(pair => pair.Identifier, pair => pair.Element, StringComparer.OrdinalIgnoreCase))
            {
                int count = group.Sum(element => Math.Max(1,
                    ParseInt(element, "count") ?? ParseInt(element, "amount") ?? 1));
                float maximumDelay = group.Select(element =>
                        element.AncestorsAndSelf()
                            .FirstOrDefault(ancestor => IsNamed(ancestor, "statuseffect")))
                    .Select(effect => ParseFloat(effect, "delay") ?? 0.0f)
                    .DefaultIfEmpty(0.0f)
                    .Max();
                string itemName = SafeItemName(group.Key);
                ItemTraits traits = ReadItemTraits(group.Key, 0);

                if (count > 1)
                {
                    string timing = maximumDelay > 0.0f ? "a delayed volley of up to " : "a volley of up to ";
                    string projectileType = traits.ExplosionRange is > 0.0f ? "explosive " : string.Empty;
                    Add(BestiaryMechanicKind.ProjectileVolley, BestiaryMechanicSection.Threats, 94,
                        AppendCondition("fires " + timing + count.ToString(CultureInfo.InvariantCulture) + " " +
                                        projectileType + itemName + " projectiles", condition),
                        trigger: "attack", effects: traits.Afflictions, evidence: "Attack/StatusEffect/SpawnItem");
                }

                if (traits.PullForce.HasValue || traits.SticksToCharacters || traits.SticksToStructures)
                {
                    var targets = new List<string>();
                    if (traits.SticksToCharacters) { targets.Add("characters"); }
                    if (traits.SticksToStructures) { targets.Add("structures"); }
                    string action = traits.PullForce is < 0.0f ? "push" : traits.PullForce is > 0.0f ? "pull" : "stick to";
                    string summary = "uses " + itemName + " projectiles that " + action + " " +
                                     JoinNaturalList(targets.Count > 0 ? targets : new List<string> { "their targets" });
                    if (traits.PullForce.HasValue)
                    {
                        summary += " with force " + FormatNumber(Math.Abs(traits.PullForce.Value));
                    }
                    Add(BestiaryMechanicKind.Tether, BestiaryMechanicSection.Threats, 96,
                        AppendCondition(summary, condition), trigger: "attack", targets: targets,
                        magnitude: traits.PullForce, effects: traits.Afflictions,
                        evidence: "SpawnItem/" + group.Key + "/Rope|Projectile");
                }
                else if (count <= 1 && traits.ExplosionRange is > 0.0f)
                {
                    Add(BestiaryMechanicKind.ProjectileVolley, BestiaryMechanicSection.Threats, 88,
                        AppendCondition("fires explosive " + itemName + " projectiles", condition),
                        trigger: "attack", range: traits.ExplosionRange, effects: traits.Afflictions,
                        evidence: "SpawnItem/" + group.Key + "/Explosion");
                }
            }

            foreach (XElement statusEffect in attack.Descendants()
                         .Where(element => IsNamed(element, "statuseffect")))
            {
                AnalyzeStatusEffect(statusEffect, "attack", 0);
            }
        }

        private void AnalyzeStatusEffect(XElement effect, string triggerOverride, int depth)
        {
            if (depth > MaximumDependencyDepth) { return; }
            if (!MatchesSpeciesCondition(effect)) { return; }
            string trigger = triggerOverride.Length > 0 ? Normalize(triggerOverride) : Normalize(Attribute(effect, "type"));
            if (trigger.Contains("ondeconstructed", StringComparison.Ordinal) ||
                trigger.Contains("onsevered", StringComparison.Ordinal))
            {
                return;
            }

            string target = Normalize(FirstNonEmpty(Attribute(effect, "target"), Attribute(effect, "targets")));
            float? range = ParseFloat(effect, "range");
            string[] afflictionNames = OwnDescendants(effect, "affliction")
                .Select(element => FirstNonEmpty(Attribute(element, "identifier"), Attribute(element, "afflictionidentifier")))
                .Where(identifier => identifier.Length > 0)
                .Select(SafeAfflictionName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();

            string[] spawnedCharacters = OwnDescendants(effect, "spawncharacter")
                .Select(element => FirstNonEmpty(Attribute(element, "speciesname"), Attribute(element, "identifier")))
                .Where(identifier => identifier.Length > 0)
                .Select(SafeCreatureName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToArray();

            bool removesCharacter = OwnDescendants(effect, "removecharacter").Any();
            bool hasExplosion = OwnDescendants(effect, "explosion").Any();
            bool hasFire = OwnDescendants(effect, "fire").Any();
            string[] aiStates = OwnDescendants(effect, "aitrigger")
                .Select(element => FirstNonEmpty(Attribute(element, "state"), Attribute(element, "aistate")))
                .Where(state => state.Length > 0)
                .Select(DescribeAiState)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var effects = new List<string>(afflictionNames);
            if (hasExplosion) { effects.Add("an explosive blast"); }
            if (hasFire) { effects.Add("fire"); }

            foreach (XElement spawnItem in OwnDescendants(effect, "spawnitem"))
            {
                foreach (string identifier in SplitValues(FirstNonEmpty(
                             Attribute(spawnItem, "identifier"), Attribute(spawnItem, "identifiers"))))
                {
                    ItemTraits traits = ReadItemTraits(identifier, depth + 1);
                    effects.AddRange(traits.Afflictions);
                    if (traits.ExplosionRange is > 0.0f) { effects.Add("an explosive blast"); }
                    if (traits.CreatesFire) { effects.Add("fire"); }
                }
            }
            effects = effects.Where(value => value.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();

            bool nearbyCharacters = target.Contains("nearbycharacters", StringComparison.Ordinal) ||
                                    target.Contains("nearby characters", StringComparison.Ordinal);
            if (nearbyCharacters && trigger is "onactive" or "always" or "onuse" && effects.Count > 0)
            {
                string targets = DescribeNearbyTargets(effect);
                string summary = "affects " + targets + " with " + JoinNaturalList(effects);
                if (range is > 0.0f) { summary += " within " + FormatNumber(range.Value) + " units"; }
                Add(BestiaryMechanicKind.Aura, BestiaryMechanicSection.Threats, 93, summary,
                    trigger: trigger, targets: new[] { targets }, range: range, effects: effects,
                    evidence: "StatusEffect@" + Attribute(effect, "type") + "[NearbyCharacters]");
            }

            if (trigger.Contains("ondamaged", StringComparison.Ordinal))
            {
                if (spawnedCharacters.Length > 0)
                {
                    Add(BestiaryMechanicKind.Summon, BestiaryMechanicSection.Behavior, 86,
                        "can spawn " + JoinNaturalList(spawnedCharacters) + " when injured",
                        trigger: trigger, spawned: spawnedCharacters, evidence: "StatusEffect@OnDamaged/SpawnCharacter");
                }
                if (effects.Count > 0)
                {
                    Add(BestiaryMechanicKind.DamageReaction, BestiaryMechanicSection.Threats, 95,
                        "retaliates when damaged with " + JoinNaturalList(effects),
                        trigger: trigger, range: range, effects: effects, evidence: "StatusEffect@OnDamaged");
                }
                if (aiStates.Length > 0)
                {
                    Add(BestiaryMechanicKind.StateChange, BestiaryMechanicSection.Behavior, 78,
                        "may " + JoinNaturalList(aiStates) + " when injured",
                        trigger: trigger, effects: aiStates, evidence: "StatusEffect@OnDamaged/AITrigger");
                }
            }
            else if (trigger.Contains("ondeath", StringComparison.Ordinal))
            {
                if (spawnedCharacters.Length > 0)
                {
                    Add(BestiaryMechanicKind.Summon, BestiaryMechanicSection.Behavior, 88,
                        "spawns " + JoinNaturalList(spawnedCharacters) + " on death",
                        trigger: trigger, spawned: spawnedCharacters, evidence: "StatusEffect@OnDeath/SpawnCharacter");
                }
                if (effects.Count > 0)
                {
                    string summary = "releases " + JoinNaturalList(effects) + " on death";
                    if (range is > 0.0f) { summary += " within " + FormatNumber(range.Value) + " units"; }
                    Add(BestiaryMechanicKind.DeathBurst, BestiaryMechanicSection.Threats, 97, summary,
                        trigger: trigger, range: range, effects: effects, evidence: "StatusEffect@OnDeath");
                }
            }
            else if (trigger.Contains("oneating", StringComparison.Ordinal) && spawnedCharacters.Length > 0)
            {
                Add(removesCharacter ? BestiaryMechanicKind.Growth : BestiaryMechanicKind.Transform,
                    BestiaryMechanicSection.Biology, 90,
                    (removesCharacter ? "matures into " : "can produce ") +
                    JoinNaturalList(spawnedCharacters) + " through feeding",
                    trigger: trigger, spawned: spawnedCharacters, evidence: "StatusEffect@OnEating/SpawnCharacter");
            }

            foreach (XElement affliction in OwnDescendants(effect, "affliction"))
            {
                string identifier = FirstNonEmpty(Attribute(affliction, "identifier"),
                    Attribute(affliction, "afflictionidentifier"));
                if (identifier.Length > 0) { AnalyzeAfflictionDependency(identifier, trigger, depth + 1); }
            }
        }

        private void AnalyzeAfflictionDependency(string identifier, string inheritedTrigger, int depth)
        {
            string visitKey = Normalize(identifier) + "|" + Normalize(inheritedTrigger);
            if (depth > MaximumDependencyDepth || !visitedAfflictions.Add(visitKey)) { return; }
            foreach (XElement root in ResolveAffliction(identifier))
            {
                foreach (XElement effect in root.Descendants().Where(element => IsNamed(element, "statuseffect")))
                {
                    if (!MatchesSpeciesCondition(effect)) { continue; }
                    string[] spawned = OwnDescendants(effect, "spawncharacter")
                        .Select(element => FirstNonEmpty(Attribute(element, "speciesname"), Attribute(element, "identifier")))
                        .Where(value => value.Length > 0)
                        .Select(SafeCreatureName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    bool removesCharacter = OwnDescendants(effect, "removecharacter").Any();
                    if (spawned.Length > 0 && removesCharacter)
                    {
                        bool feeding = inheritedTrigger.Contains("eating", StringComparison.Ordinal);
                        Add(feeding ? BestiaryMechanicKind.Growth : BestiaryMechanicKind.Transform,
                            BestiaryMechanicSection.Biology, feeding ? 92 : 84,
                            (feeding ? "matures into " : "can transform into ") +
                            JoinNaturalList(spawned) + (feeding ? " through feeding" : string.Empty),
                            trigger: inheritedTrigger, spawned: spawned,
                            evidence: "Affliction/" + identifier + "/SpawnCharacter+RemoveCharacter");
                    }
                }
            }
        }

        private bool MatchesSpeciesCondition(XElement effect)
        {
            string[] requiredSpecies = effect.DescendantsAndSelf()
                .Where(element => IsNamed(element, "conditional"))
                .Select(element => Attribute(element, "speciesname"))
                .Where(value => value.Length > 0)
                .SelectMany(SplitValues)
                .Select(Normalize)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (requiredSpecies.Length == 0) { return true; }
            string current = Normalize(context.SpeciesIdentifier);
            return current.Length > 0 && requiredSpecies.Contains(current, StringComparer.OrdinalIgnoreCase);
        }

        private ItemTraits ReadItemTraits(string identifier, int depth)
        {
            if (depth > MaximumDependencyDepth) { return ItemTraits.Empty; }
            string normalized = Normalize(identifier);
            if (!visitedItems.Add(normalized) && itemCache.TryGetValue(normalized, out XElement[]? cachedRoots))
            {
                return InspectItemRoots(cachedRoots);
            }
            return InspectItemRoots(ResolveItem(identifier));
        }

        private ItemTraits InspectItemRoots(IEnumerable<XElement> roots)
        {
            var traits = new ItemTraits();
            foreach (XElement root in roots)
            {
                foreach (XElement rope in root.Descendants().Where(element => IsNamed(element, "rope")))
                {
                    float? force = ParseFloat(rope, "targetpullforce");
                    if (!traits.PullForce.HasValue || Math.Abs(force ?? 0.0f) > Math.Abs(traits.PullForce.Value))
                    {
                        traits.PullForce = force;
                    }
                }
                foreach (XElement projectile in root.Descendants().Where(element => IsNamed(element, "projectile")))
                {
                    traits.SticksToCharacters |= ParseBool(projectile, "sticktocharacters") == true;
                    traits.SticksToStructures |= ParseBool(projectile, "sticktostructures") == true;
                }
                foreach (XElement explosion in root.Descendants().Where(element => IsNamed(element, "explosion")))
                {
                    if (!IsMeaningfulProjectileExplosion(explosion)) { continue; }
                    float? range = ParseFloat(explosion, "range");
                    if (range.HasValue)
                    {
                        traits.ExplosionRange = Math.Max(traits.ExplosionRange ?? 0.0f, range.Value);
                    }
                }
                traits.CreatesFire |= root.Descendants().Any(element => IsNamed(element, "fire"));
                traits.Afflictions = traits.Afflictions
                    .Concat(root.Descendants().Where(element => IsNamed(element, "affliction"))
                        .Select(element => FirstNonEmpty(Attribute(element, "identifier"),
                            Attribute(element, "afflictionidentifier")))
                        .Where(value => value.Length > 0)
                        .Select(SafeAfflictionName))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .ToArray();
            }
            return traits;
        }

        private static bool IsMeaningfulProjectileExplosion(XElement explosion)
        {
            if (ParseBool(explosion, "showeffects") != false) { return true; }
            if (ParseBool(explosion, "flames") == true ||
                ParseBool(explosion, "shockwave") == true ||
                ParseBool(explosion, "smoke") == true ||
                ParseBool(explosion, "sparks") == true ||
                ParseBool(explosion, "flash") == true ||
                ParseBool(explosion, "debris") == true ||
                ParseBool(explosion, "underwaterbubble") == true)
            {
                return true;
            }
            return ParseFloat(explosion, "structuredamage") is > 0.0f ||
                   ParseFloat(explosion, "itemdamage") is > 0.0f ||
                   ParseFloat(explosion, "levelwalldamage") is > 0.0f ||
                   ParseFloat(explosion, "empstrength") is > 0.0f ||
                   ParseFloat(explosion, "force") is >= 10.0f;
        }

        private XElement[] ResolveItem(string identifier)
            => ResolveCached(identifier, itemCache, context.ResolveItemElements);

        private XElement[] ResolveAffliction(string identifier)
            => ResolveCached(identifier, afflictionCache, context.ResolveAfflictionElements);

        private static XElement[] ResolveCached(
            string identifier,
            IDictionary<string, XElement[]> cache,
            Func<string, IEnumerable<XElement>> resolver)
        {
            string key = Normalize(identifier);
            if (cache.TryGetValue(key, out XElement[]? cached)) { return cached; }
            try
            {
                XElement[] resolved = (resolver(identifier) ?? Array.Empty<XElement>())
                    .Where(element => element != null).ToArray();
                cache[key] = resolved;
                return resolved;
            }
            catch
            {
                cache[key] = Array.Empty<XElement>();
                return Array.Empty<XElement>();
            }
        }

        private string SafeItemName(string identifier)
        {
            string name = SafeName(context.ResolveItemName, identifier)
                .Replace("NoDamage", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("No Damage", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim();
            if (name.EndsWith("BIG", StringComparison.Ordinal))
            {
                name = "large " + name[..^3].Trim();
            }
            return name.Length > 0 ? name : Humanize(identifier);
        }
        private string SafeAfflictionName(string identifier) => SafeName(context.ResolveAfflictionName, identifier);
        private string SafeCreatureName(string identifier) => SafeName(context.ResolveCreatureName, identifier);

        private static string SafeName(Func<string, string> resolver, string identifier)
        {
            try
            {
                string name = resolver(identifier);
                return string.IsNullOrWhiteSpace(name) ? Humanize(identifier) : name.Trim();
            }
            catch
            {
                return Humanize(identifier);
            }
        }

        private void Add(
            BestiaryMechanicKind kind,
            BestiaryMechanicSection section,
            int priority,
            string summary,
            string trigger = "",
            IEnumerable<string>? targets = null,
            float? range = null,
            float? magnitude = null,
            IEnumerable<string>? effects = null,
            IEnumerable<string>? spawned = null,
            string evidence = "")
        {
            summary = summary.Trim().TrimEnd('.', ';');
            if (summary.Length == 0) { return; }
            string key = section + "|" + kind + "|" + Normalize(summary);
            if (!mechanicKeys.Add(key)) { return; }
            mechanics.Add(new BestiaryMechanicDescriptor
            {
                Kind = kind,
                Section = section,
                Priority = priority,
                Trigger = trigger,
                Targets = targets?.Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>(),
                Range = range,
                Magnitude = magnitude,
                Effects = effects?.Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>(),
                SpawnedEntities = spawned?.Where(value => !string.IsNullOrWhiteSpace(value))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>(),
                Summary = summary,
                Evidence = evidence
            });
        }
    }

    private sealed class ItemTraits
    {
        public static readonly ItemTraits Empty = new();
        public float? PullForce;
        public bool SticksToCharacters;
        public bool SticksToStructures;
        public float? ExplosionRange;
        public bool CreatesFire;
        public string[] Afflictions = Array.Empty<string>();
    }

    private static IEnumerable<XElement> OwnDescendants(XElement root, string name)
        => root.Descendants().Where(element =>
            IsNamed(element, name) &&
            !element.Ancestors().TakeWhile(ancestor => ancestor != root)
                .Any(ancestor => IsNamed(ancestor, "statuseffect")));

    private static string DescribeCondition(XElement? condition)
    {
        if (condition == null) { return string.Empty; }
        string health = Attribute(condition, "healthpercentage");
        if (health.Length > 0)
        {
            string normalized = Normalize(health);
            string number = new string(health.Where(c => char.IsDigit(c) || c == '.').ToArray());
            if (normalized.StartsWith("lt", StringComparison.Ordinal) ||
                normalized.Contains("less than", StringComparison.Ordinal))
            {
                return "below " + number + "% health";
            }
            if (normalized.StartsWith("gt", StringComparison.Ordinal) ||
                normalized.Contains("greater than", StringComparison.Ordinal))
            {
                return "above " + number + "% health";
            }
            return "at " + health + " health";
        }
        string aiState = FirstNonEmpty(Attribute(condition, "aistate"), Attribute(condition, "state"));
        return aiState.Length > 0 ? "while " + Humanize(aiState).ToLowerInvariant() : string.Empty;
    }

    private static string AppendCondition(string summary, string condition)
        => condition.Length > 0 ? summary + " " + condition : summary;

    private static string DescribeNearbyTargets(XElement effect)
    {
        string filters = Normalize(FirstNonEmpty(Attribute(effect, "targets"), Attribute(effect, "targettypes")));
        if (filters.Contains("human", StringComparison.Ordinal)) { return "nearby humans"; }
        if (filters.Contains("monster", StringComparison.Ordinal)) { return "nearby creatures"; }
        return "nearby characters";
    }

    private static string DescribeAiState(string state)
        => Normalize(state) switch
        {
            "aggressive" or "attack" => "become aggressive",
            "escape" or "flee" => "retreat",
            "follow" => "pursue a target",
            "eat" => "begin feeding",
            "idle" => "become idle",
            _ => "enter its " + Humanize(state).ToLowerInvariant() + " state"
        };

    private static bool IsNamed(XElement? element, string name)
        => element != null && element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static string Attribute(XElement? element, string name)
        => element?.Attributes().FirstOrDefault(attribute =>
            attribute.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim() ?? string.Empty;

    private static bool? FirstBool(IEnumerable<XElement> elements, string name)
    {
        foreach (XElement element in elements)
        {
            bool? value = ParseBool(element, name);
            if (value.HasValue) { return value; }
        }
        return null;
    }

    private static float? FirstFloat(IEnumerable<XElement> elements, string name)
    {
        foreach (XElement element in elements)
        {
            float? value = ParseFloat(element, name);
            if (value.HasValue) { return value; }
        }
        return null;
    }

    private static bool? ParseBool(XElement? element, string name)
    {
        string text = Attribute(element, name);
        if (bool.TryParse(text, out bool value)) { return value; }
        if (text == "1") { return true; }
        if (text == "0") { return false; }
        return null;
    }

    private static float? ParseFloat(XElement? element, string name)
        => float.TryParse(Attribute(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
            ? value
            : null;

    private static int? ParseInt(XElement? element, string name)
        => int.TryParse(Attribute(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : null;

    private static string[] SplitValues(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part => part.Length > 0).ToArray();

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var builder = new StringBuilder(value.Length);
        foreach (char c in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) { builder.Append(c); }
        }
        return builder.ToString();
    }

    private static string Humanize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var builder = new StringBuilder(value.Length + 8);
        char previous = '\0';
        foreach (char c in value.Trim())
        {
            if (c is '_' or '-' or '.')
            {
                if (builder.Length > 0 && builder[^1] != ' ') { builder.Append(' '); }
            }
            else
            {
                if (char.IsUpper(c) && char.IsLower(previous) && builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
                builder.Append(c);
            }
            previous = c;
        }
        return builder.ToString().Trim();
    }

    private static string FirstNonEmpty(params string[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static string FormatNumber(float value)
        => value.ToString(Math.Abs(value % 1.0f) < 0.001f ? "0" : "0.##", CultureInfo.InvariantCulture);

    private static string JoinNaturalList(IReadOnlyList<string> values)
        => values.Count switch
        {
            0 => string.Empty,
            1 => values[0],
            2 => values[0] + " and " + values[1],
            _ => string.Join(", ", values.Take(values.Count - 1)) + ", and " + values[^1]
        };
}
