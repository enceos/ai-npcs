using Barotrauma;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace AI_NPCs.Shared.Bestiary;

public static partial class BestiaryDiscoveryService
{
    private static CreatureSnapshot? CreatePrefabSnapshot(
        CharacterPrefab prefab,
        bool summaryOnly,
        PortraitPoseMode poseMode = PortraitPoseMode.MidpointRest,
        bool portraitOnly = false)
    {
        RagdollParams ragdollParams = LoadPrefabRagdollParams(prefab);
        CreatureDescriptor descriptor;
        try
        {
            descriptor = portraitOnly
                ? BuildPortraitDescriptor(prefab, ragdollParams)
                : BuildCreatureDescriptor(prefab, ragdollParams, character: null);
        }
        catch (Exception ex)
        {
            descriptor = new CreatureDescriptor
            {
                Version = 0,
                ExtractionWarnings = new[] { Trim(ex.Message, 300) }
            };
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] prefab descriptor extraction failed for " +
                prefab.Identifier + "; preserving portrait generation: " + ex.Message);
        }

        string species = prefab.Identifier.Value;
        string key = BuildKey(species);
        var snapshot = new CreatureSnapshot
        {
            Key = key,
            SpeciesIdentifier = species,
            BaseSpeciesIdentifier = prefab.GetBaseCharacterSpeciesName(prefab.Identifier).Value,
            Name = GetCreatureDisplayName(prefab),
            LocalizedAliases = GetLocalizedAliases(prefab, species, prefab.ContentPackage?.Name),
            SourcePackageName = prefab.ContentPackage?.Name ?? "Unknown package",
            Fingerprint = GetPrefabFingerprint(key, prefab, ragdollParams),
            Descriptor = descriptor,
            SummaryOnly = summaryOnly,
            PortraitOnly = portraitOnly,
            IncludeTargetingPortrait = targetingGuidanceEnabled && !DescriptorIsPet(descriptor)
        };

        bool needsTargetingAnalysis = targetingGuidanceEnabled && !DescriptorIsPet(descriptor);
        if (summaryOnly && !needsTargetingAnalysis) { return snapshot; }

        RagdollParams.LimbParams[] limbs = ragdollParams.Limbs?
            .Where(limb => limb != null)
            .ToArray() ?? Array.Empty<RagdollParams.LimbParams>();
        if (limbs.Length == 0) { return null; }

        bool poseCreated = poseMode == PortraitPoseMode.AnimationTarget
            ? TryCreatePrefabAnimationPose(prefab, ragdollParams, limbs, out RestPose[]? poses)
            : TryCreatePrefabRestPose(ragdollParams, limbs, out poses);
        if (!poseCreated && poseMode == PortraitPoseMode.AnimationTarget)
        {
            poseCreated = TryCreatePrefabRestPose(ragdollParams, limbs, out poses);
        }
        if (!poseCreated || poses == null)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] prefab ragdoll pose is disconnected for " +
                prefab.Identifier + "; limbs=" + limbs.Length + " joints=" + ragdollParams.Joints.Count);
            return null;
        }

        if (needsTargetingAnalysis)
        {
            try
            {
                var targetingPose = new Dictionary<int, BestiaryTargetingAnalyzer.PoseDefinition>();
                for (int i = 0; i < limbs.Length; i++)
                {
                    targetingPose[limbs[i].ID] = new BestiaryTargetingAnalyzer.PoseDefinition(
                        poses[i].Position,
                        poses[i].Rotation);
                }
                snapshot.TargetingPlan = BestiaryTargetingAnalyzer.Analyze(limbs, targetingPose);
            }
            catch (Exception ex)
            {
                PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] prefab targeting analysis failed for " +
                    prefab.Identifier + ": " + Trim(ex.Message, 240));
            }
        }
        if (summaryOnly) { return snapshot; }

        int decorationSeed = GetStablePrefabSeed(key);
        for (int i = 0; i < limbs.Length; i++)
        {
            RagdollParams.LimbParams limb = limbs[i];
            if (limb.Hide) { continue; }

            RestPose pose = poses[i];
            Vector2 bodyPosition = new(pose.Position.X, -pose.Position.Y);
            float bodyRotation = -pose.Rotation;
            float limbScale = limb.Scale * ragdollParams.LimbScale;
            bool flipHorizontal = limb.MirrorHorizontally;
            bool flipVertical = limb.MirrorVertically;
            TargetingRegionKind targetingRegion = ClassifyTargetingRegion(limb, descriptor);

            RagdollParams.SpriteParams? baseSprite = limb.GetSprite();
            if (baseSprite != null)
            {
                AddSpriteSnapshot(snapshot.Parts, prefab, baseSprite, bodyPosition, bodyRotation,
                    limbScale * ragdollParams.TextureScale, false, flipHorizontal, flipVertical,
                    baseSprite.IgnoreTint ? baseSprite.Color : Multiply(baseSprite.Color, ragdollParams.Color),
                    targetingRegion);
            }

            var decorations = new List<DecorationCandidate>();
            foreach (RagdollParams.DecorativeSpriteParams decorative in limb.decorativeSpriteParams)
            {
                XElement element = decorative.Element;
                int groupId = ParseInt(element, "randomgroupid", 0);
                Vector2 offset = ParseVector2(element, "offset", Vector2.Zero) * limbScale;
                float c = MathF.Cos(-pose.Rotation);
                float s = MathF.Sin(-pose.Rotation);
                Vector2 transformedOffset = new(
                    c * offset.X + s * offset.Y,
                    -s * offset.X + c * offset.Y);
                float rotation = bodyRotation + MathHelper.ToRadians(ParseFloat(element, "rotation", 0.0f));
                Vector2 randomRotation = ParseVector2(element, "randomrotation", Vector2.Zero);
                rotation += MathHelper.ToRadians((randomRotation.X + randomRotation.Y) * 0.5f);
                Vector2 randomScale = ParseVector2(element, "randomscale", Vector2.Zero);
                float decorativeScale = randomScale == Vector2.Zero
                    ? ParseFloat(element, "scale", 1.0f)
                    : (randomScale.X + randomScale.Y) * 0.5f;

                decorations.Add(new DecorationCandidate
                {
                    GroupId = groupId,
                    Sprite = decorative,
                    Position = bodyPosition + new Vector2(transformedOffset.X, -transformedOffset.Y),
                    Rotation = rotation,
                    Scale = decorativeScale * limbScale,
                    FlipHorizontal = flipHorizontal,
                    FlipVertical = flipVertical
                });
            }

            foreach (DecorationCandidate decoration in SelectPrefabDecorations(decorations, decorationSeed))
            {
                AddSpriteSnapshot(snapshot.Parts, prefab, decoration.Sprite, decoration.Position,
                    decoration.Rotation, decoration.Scale, false, decoration.FlipHorizontal,
                    decoration.FlipVertical, decoration.Sprite.Color, TargetingRegionKind.NonTargetable);
            }
        }

        return snapshot.Parts.Count == 0 ? null : snapshot;
    }

    private static RagdollParams LoadPrefabRagdollParams(CharacterPrefab prefab)
    {
        bool humanoid = prefab.ConfigElement.GetAttributeBool(
            "humanoid",
            prefab.Identifier == CharacterPrefab.HumanSpeciesName);
        return humanoid
            ? RagdollParams.GetDefaultRagdollParams<HumanRagdollParams>(
                prefab.Identifier,
                prefab.ConfigElement,
                prefab.ContentPackage)
            : RagdollParams.GetDefaultRagdollParams<FishRagdollParams>(
                prefab.Identifier,
                prefab.ConfigElement,
                prefab.ContentPackage);
    }

    private static T? LoadPrefabAnimationParams<T>(
        CharacterPrefab prefab,
        AnimationType animationType)
        where T : AnimationParams, new()
    {
        try
        {
            Identifier species = prefab.Identifier;
            Identifier fallbackSpecies = prefab.GetBaseCharacterSpeciesName(species);
            Identifier animationSpecies = species;
            if (!prefab.VariantOf.IsEmpty)
            {
                XElement? animations = prefab.ConfigElement.Elements()
                    .FirstOrDefault(element => IsNamed(element, "animations"));
                string folder = AttributeValue(animations, "folder");
                if (string.IsNullOrWhiteSpace(folder) ||
                    string.Equals(folder, "default", StringComparison.OrdinalIgnoreCase))
                {
                    animationSpecies = fallbackSpecies;
                }
            }

            return AnimationParams.GetAnimParams<T>(
                species,
                animationSpecies,
                fallbackSpecies,
                animationType,
                file: null,
                throwErrors: false);
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] prefab animation load failed for " +
                prefab.Identifier + " type=" + animationType + ": " + Trim(ex.Message, 220));
            return null;
        }
    }

    private static bool TryCreatePrefabRestPose(
        RagdollParams ragdollParams,
        IReadOnlyList<RagdollParams.LimbParams> limbs,
        out RestPose[]? poses)
    {
        poses = null;
        return TryBuildPrefabPoseGraph(ragdollParams, limbs, out int rootIndex, out List<RestJoint> joints) &&
               TrySolveRestPose(limbs.Count, rootIndex, joints, out poses);
    }

    private static bool TryCreatePrefabAnimationPose(
        CharacterPrefab prefab,
        RagdollParams ragdollParams,
        IReadOnlyList<RagdollParams.LimbParams> limbs,
        out RestPose[]? poses)
    {
        poses = null;
        bool humanoid = prefab.ConfigElement.GetAttributeBool(
            "humanoid",
            prefab.Identifier == CharacterPrefab.HumanSpeciesName);
        if (humanoid) { return false; }

        AnimationParams animation;
        IReadOnlyDictionary<int, float> footAngles;
        float tailAngle;
        bool isSwimming;
        bool rotateTowardsMovement;
        if (ragdollParams.CanWalk &&
            LoadPrefabAnimationParams<FishWalkParams>(prefab, AnimationType.Walk) is FishGroundedParams grounded)
        {
            animation = grounded;
            footAngles = grounded.FootAnglesInRadians;
            tailAngle = grounded.TailAngleInRadians;
            isSwimming = false;
            rotateTowardsMovement = false;
        }
        else if (LoadPrefabAnimationParams<FishSwimSlowParams>(
                     prefab,
                     AnimationType.SwimSlow) is FishSwimParams swimming)
        {
            animation = swimming;
            footAngles = swimming.FootAnglesInRadians;
            tailAngle = swimming.TailAngleInRadians;
            isSwimming = true;
            rotateTowardsMovement = swimming.RotateTowardsMovement;
        }
        else
        {
            return false;
        }

        if (!TryBuildPrefabPoseGraph(ragdollParams, limbs, out int rootIndex, out List<RestJoint> joints) ||
            !TrySolveRestPose(limbs.Count, rootIndex, joints, out RestPose[] restPose))
        {
            return false;
        }

        float bodyBaseAngle = isSwimming && rotateTowardsMovement ? -MathHelper.PiOver2 : 0.0f;
        float footBaseAngle = isSwimming ? -MathHelper.PiOver2 : 0.0f;
        float rootTargetAngle = bodyBaseAngle;
        RagdollParams.LimbParams root = limbs[rootIndex];
        if (root.Type == LimbType.Torso && IsFiniteAngle(animation.TorsoAngleInRadians))
        {
            rootTargetAngle += animation.TorsoAngleInRadians;
        }
        else if (root.Type == LimbType.Head && IsFiniteAngle(animation.HeadAngleInRadians))
        {
            rootTargetAngle += animation.HeadAngleInRadians;
        }

        float globalRotation = MathHelper.WrapAngle(rootTargetAngle - restPose[rootIndex].Rotation);
        var rotations = new float[limbs.Count];
        var priorities = new int[limbs.Count];
        for (int i = 0; i < rotations.Length; i++)
        {
            rotations[i] = MathHelper.WrapAngle(restPose[i].Rotation + globalRotation);
        }

        ApplyFirstLimbAngle(LimbType.Head, animation.HeadAngleInRadians, bodyBaseAngle, 2);
        ApplyFirstLimbAngle(LimbType.Torso, animation.TorsoAngleInRadians, bodyBaseAngle, 3);

        if (IsFiniteAngle(tailAngle))
        {
            int[] tailIndices = limbs.Select((limb, index) => (limb, index))
                .Where(pair => pair.limb.ApplyTailAngle &&
                    (isSwimming && rotateTowardsMovement || pair.limb.Type == LimbType.Tail))
                .Select(pair => pair.index)
                .ToArray();
            if (tailIndices.Length == 0)
            {
                int firstTail = FindLimbIndex(limbs, limb => limb.Type == LimbType.Tail);
                if (firstTail >= 0) { tailIndices = new[] { firstTail }; }
            }
            foreach (int index in tailIndices)
            {
                rotations[index] = MathHelper.WrapAngle(bodyBaseAngle + tailAngle);
                priorities[index] = Math.Max(priorities[index], 1);
            }
        }

        for (int i = 0; i < limbs.Count; i++)
        {
            RagdollParams.LimbParams limb = limbs[i];
            if (limb.Type is not (LimbType.LeftFoot or LimbType.RightFoot) ||
                !footAngles.TryGetValue(limb.ID, out float angle))
            {
                continue;
            }
            rotations[i] = MathHelper.WrapAngle(footBaseAngle + angle);
            priorities[i] = Math.Max(priorities[i], 1);
        }

        rotations[rootIndex] = MathHelper.WrapAngle(rootTargetAngle);
        priorities[rootIndex] = 4;
        ApplyLockedJointRotations(limbs.Count, rootIndex, joints, rotations, priorities);
        return TrySolvePoseWithRotations(limbs.Count, rootIndex, joints, rotations, out poses);

        void ApplyFirstLimbAngle(LimbType type, float angle, float baseAngle, int priority)
        {
            if (!IsFiniteAngle(angle)) { return; }
            int index = FindLimbIndex(limbs, limb => limb.Type == type);
            if (index < 0) { return; }
            rotations[index] = MathHelper.WrapAngle(baseAngle + angle);
            priorities[index] = Math.Max(priorities[index], priority);
        }
    }

    private static bool TryBuildPrefabPoseGraph(
        RagdollParams ragdollParams,
        IReadOnlyList<RagdollParams.LimbParams> limbs,
        out int rootIndex,
        out List<RestJoint> joints)
    {
        rootIndex = FindLimbIndex(limbs, limb => limb.Type == ragdollParams.MainLimb);
        if (rootIndex < 0) { rootIndex = 0; }

        var indicesById = new Dictionary<int, int>();
        for (int i = 0; i < limbs.Count; i++) { indicesById[limbs[i].ID] = i; }

        joints = new List<RestJoint>();
        foreach (RagdollParams.JointParams joint in ragdollParams.Joints)
        {
            if (!indicesById.TryGetValue(joint.Limb1, out int limbAIndex) ||
                !indicesById.TryGetValue(joint.Limb2, out int limbBIndex))
            {
                continue;
            }

            float jointScale = joint.Scale * ragdollParams.JointScale;
            joints.Add(new RestJoint(
                limbAIndex,
                limbBIndex,
                joint.Limb1Anchor * jointScale,
                joint.Limb2Anchor * jointScale,
                joint.WeldJoint
                    ? 0.0f
                    : MathHelper.ToRadians((joint.LowerLimit + joint.UpperLimit) * 0.5f),
                joint.WeldJoint ||
                joint.LimitEnabled &&
                Math.Abs(joint.LowerLimit) < 0.001f &&
                Math.Abs(joint.UpperLimit) < 0.001f));
        }
        return limbs.Count > 0;
    }

    private static int FindLimbIndex(
        IReadOnlyList<RagdollParams.LimbParams> limbs,
        Func<RagdollParams.LimbParams, bool> predicate)
    {
        for (int i = 0; i < limbs.Count; i++)
        {
            if (predicate(limbs[i])) { return i; }
        }
        return -1;
    }

    private static void AddSpriteSnapshot(
        List<SpriteSnapshot> destination,
        CharacterPrefab prefab,
        RagdollParams.SpriteParams sprite,
        Vector2 position,
        float rotation,
        float scale,
        bool facingLeft,
        bool flipHorizontal,
        bool flipVertical,
        Color tint,
        TargetingRegionKind targetingRegion)
    {
        string texturePath = ResolveTexturePath(prefab, sprite);
        if (string.IsNullOrWhiteSpace(texturePath)) { return; }
        Rectangle rect = sprite.SourceRect;
        float originX = sprite.Origin.X * rect.Width;
        float originY = sprite.Origin.Y * rect.Height;
        if (facingLeft) { originX = rect.Width - originX; }
        destination.Add(new SpriteSnapshot
        {
            TexturePath = texturePath,
            RectX = rect.X,
            RectY = rect.Y,
            RectWidth = rect.Width,
            RectHeight = rect.Height,
            OriginX = originX,
            OriginY = originY,
            PositionX = position.X,
            PositionY = position.Y,
            Rotation = rotation,
            ScaleX = flipHorizontal ? -scale : scale,
            ScaleY = flipVertical ? -scale : scale,
            TintR = tint.R,
            TintG = tint.G,
            TintB = tint.B,
            TintA = tint.A,
            Depth = sprite.Depth,
            TargetingRegion = targetingRegion
        });
    }

    private static string ResolveTexturePath(
        CharacterPrefab prefab,
        RagdollParams.SpriteParams sprite)
    {
        ContentPath? path = sprite.Element?.GetAttributeContentPath("texture");
        if (ReferenceEquals(path, null) || path.IsPathNullOrWhiteSpace())
        {
            path = ContentPath.FromRaw(
                sprite.Element?.ContentPackage ?? prefab.ContentPackage,
                sprite.GetTexturePath());
        }
        return path?.FullPath ?? string.Empty;
    }

    private static IEnumerable<DecorationCandidate> SelectPrefabDecorations(
        IEnumerable<DecorationCandidate> candidates,
        int seed)
    {
        DecorationCandidate[] values = candidates.ToArray();
        foreach (DecorationCandidate candidate in values.Where(candidate => candidate.GroupId <= 0))
        {
            yield return candidate;
        }
        foreach (IGrouping<int, DecorationCandidate> group in values
                     .Where(candidate => candidate.GroupId > 0)
                     .GroupBy(candidate => candidate.GroupId))
        {
            DecorationCandidate[] options = group.ToArray();
            int index = (seed & int.MaxValue) % options.Length;
            yield return options[index];
        }
    }

    private static int GetStablePrefabSeed(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return BitConverter.ToInt32(hash, 0);
    }

    private static TargetingRegionKind ClassifyTargetingRegion(
        RagdollParams.LimbParams limb,
        CreatureDescriptor descriptor)
    {
        if (limb.IgnoreCollisions || limb.AttackPriority <= 0.0f)
        {
            return TargetingRegionKind.NonTargetable;
        }

        DefenseDescriptor[] broadModifiers = descriptor.Defenses
            .Where(defense => DefenseAppliesToLimb(defense, limb) &&
                              IsGeneralDirectDamageModifier(defense))
            .ToArray();
        if (broadModifiers.Any(defense =>
                defense.DeflectsProjectiles == true ||
                defense.DamageMultiplier is < 0.99f))
        {
            return TargetingRegionKind.Armored;
        }
        return broadModifiers.Any(defense => defense.DamageMultiplier is > 1.01f)
            ? TargetingRegionKind.Vulnerable
            : TargetingRegionKind.Exposed;
    }

    private static bool DefenseAppliesToLimb(
        DefenseDescriptor defense,
        RagdollParams.LimbParams limb)
    {
        if (defense.LimbId >= 0) { return defense.LimbId == limb.ID; }
        string defenseLimb = Normalize(defense.Limb);
        return defenseLimb.Length > 0 &&
               (defenseLimb == Normalize(limb.Name) ||
                defenseLimb == Normalize(limb.Type.ToString()) ||
                defenseLimb == Normalize(limb.ID.ToString(CultureInfo.InvariantCulture)));
    }

    private static DurabilityDescriptor ReadDurabilityDescriptor(
        Character? character,
        RagdollParams ragdollParams,
        DefenseDescriptor[] defenses)
    {
        if (character != null) { return ReadDurabilityDescriptor(character, defenses); }

        var regions = new List<(RagdollParams.LimbParams Limb, float Area)>();
        foreach (RagdollParams.LimbParams limb in ragdollParams.Limbs)
        {
            if (limb == null || limb.Hide || limb.IgnoreCollisions) { continue; }
            float area = GetPrefabLimbArea(limb, ragdollParams.LimbScale);
            if (area <= 0.0f || float.IsNaN(area) || float.IsInfinity(area)) { continue; }
            regions.Add((limb, area));
        }
        return BuildDurabilityDescriptor(defenses, regions);
    }

    private static DurabilityDescriptor BuildDurabilityDescriptor(
        DefenseDescriptor[] defenses,
        IEnumerable<(RagdollParams.LimbParams Limb, float Area)> sourceRegions)
    {
        DefenseDescriptor[] directDamageModifiers = defenses
            .Where(IsGeneralDirectDamageModifier)
            .ToArray();
        var durability = new DurabilityDescriptor
        {
            HasDirectionalArmor = directDamageModifiers.Any(defense =>
                defense.DamageMultiplier is < 0.99f &&
                !BestiaryDurabilityClassifier.IsFullCoverageSector(defense.ArmorSector)),
            HasProjectileDeflection = defenses.Any(defense => defense.DeflectsProjectiles == true),
            HasVulnerableRegions = directDamageModifiers.Any(defense =>
                defense.DamageMultiplier is > 1.01f)
        };

        var regions = new List<BestiaryDurabilityClassifier.HitRegion>();
        foreach ((RagdollParams.LimbParams limb, float area) in sourceRegions)
        {
            DefenseDescriptor[] fullCoverageModifiers = directDamageModifiers
                .Where(defense =>
                    DefenseAppliesToLimb(defense, limb) &&
                    BestiaryDurabilityClassifier.IsFullCoverageSector(defense.ArmorSector))
                .ToArray();
            float multiplier = 1.0f;
            bool hasArmor = false;
            bool hasVulnerability = false;
            foreach (DefenseDescriptor defense in fullCoverageModifiers)
            {
                if (!defense.DamageMultiplier.HasValue || defense.DamageMultiplier.Value < 0.0f) { continue; }
                multiplier *= Math.Clamp(defense.DamageMultiplier.Value, 0.01f, 10.0f);
                hasArmor |= defense.DamageMultiplier.Value < 0.99f;
                hasVulnerability |= defense.DamageMultiplier.Value > 1.01f;
            }
            regions.Add(new BestiaryDurabilityClassifier.HitRegion(
                area,
                Math.Clamp(multiplier, 0.01f, 10.0f),
                hasArmor,
                hasVulnerability));
        }
        durability.Regions = regions.ToArray();
        return durability;
    }

    private static float GetPrefabLimbArea(
        RagdollParams.LimbParams limb,
        float ragdollLimbScale)
    {
        float scale = Math.Abs(limb.Scale * ragdollLimbScale);
        float radius = Math.Abs(limb.Radius) * scale;
        float width = Math.Abs(limb.Width) * scale;
        float height = Math.Abs(limb.Height) * scale;
        if (radius > 0.0f)
        {
            float length = Math.Max(width, height);
            return MathF.PI * radius * radius +
                   Math.Max(0.0f, length - radius * 2.0f) * radius * 2.0f;
        }
        return width * height;
    }

    private static SpawnContextDescriptor[] ReadDeclaredSpawnContexts(CharacterPrefab prefab)
    {
        string cacheKey = BuildKey(prefab.Identifier.Value);
        if (SpawnContextCache.TryGetValue(cacheKey, out SpawnContextDescriptor[]? cached)) { return cached; }

        var raw = new List<SpawnContextDescriptor>();
        try
        {
            foreach (EventPrefab eventPrefab in EventSet.GetAllEventPrefabs())
            {
                XElement root = eventPrefab.ConfigElement;
                foreach (XElement element in root.DescendantsAndSelf())
                {
                    bool monsterEvent = IsNamed(element, "monsterevent");
                    bool scriptedSpawn = IsNamed(element, "spawnaction") &&
                                           AttributeValue(element, "speciesname").Length > 0;
                    if (!monsterEvent && !scriptedSpawn) { continue; }

                    string creatureReference = monsterEvent
                        ? AttributeValue(element, "characterfile")
                        : AttributeValue(element, "speciesname");
                    if (!MatchesCreatureReference(creatureReference, prefab)) { continue; }
                    raw.Add(CreateSpawnContext(
                        eventPrefab,
                        element,
                        monsterEvent ? "monster event" : "scripted event"));
                }
            }
        }
        catch (Exception ex)
        {
            PendingLogs.Enqueue("[AI_NPC Bestiary/FAIL] loaded spawn-context scan failed for " +
                prefab.Identifier + ": " + ex.Message);
        }

        SpawnContextDescriptor[] result = raw
            .GroupBy(context =>
                    context.Source + "|" +
                    string.Join(",", context.Locations.OrderBy(value => value)) + "|" +
                    Normalize(context.Biome) + "|" +
                    Normalize(context.SpawnPointTag),
                StringComparer.OrdinalIgnoreCase)
            .Select(MergeSpawnContexts)
            .Take(48)
            .ToArray();
        SpawnContextCache[cacheKey] = result;
        return result;
    }

    private static bool MatchesCreatureReference(
        string creatureReference,
        CharacterPrefab prefab)
    {
        if (string.IsNullOrWhiteSpace(creatureReference)) { return false; }
        try
        {
            CharacterPrefab? resolved = CharacterPrefab.FindByFilePath(creatureReference);
            if (resolved != null)
            {
                return resolved == prefab ||
                       resolved.Identifier == prefab.Identifier ||
                       resolved.Identifier == prefab.GetBaseCharacterSpeciesName(prefab.Identifier);
            }
        }
        catch
        {
        }

        string candidate = Normalize(System.IO.Path.GetFileNameWithoutExtension(creatureReference));
        return candidate == Normalize(prefab.Identifier.Value) ||
               candidate == Normalize(prefab.GetBaseCharacterSpeciesName(prefab.Identifier).Value) ||
               candidate == Normalize(prefab.Name);
    }

    private static string GetPrefabFingerprint(
        string key,
        CharacterPrefab prefab,
        RagdollParams ragdollParams)
    {
        lock (Sync)
        {
            if (RuntimeFingerprints.TryGetValue(key, out string? cached)) { return cached; }
        }
        string fingerprint = ComputeFingerprint(prefab.ConfigElement, ragdollParams.OriginalElement);
        lock (Sync) { RuntimeFingerprints[key] = fingerprint; }
        return fingerprint;
    }

    private static string GetCreatureDisplayName(CharacterPrefab prefab)
    {
        return string.IsNullOrWhiteSpace(prefab.Name)
            ? HumanizeIdentifier(prefab.Identifier.Value)
            : prefab.Name;
    }
}
