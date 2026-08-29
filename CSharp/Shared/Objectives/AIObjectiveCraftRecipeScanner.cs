using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public class AIObjectiveCraftRecipeScanner : AIObjective
{
    public override Identifier Identifier { get; set; } = "craft_recipe_scanner".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => false;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;

    public int ResultCount => results.Count;
    public int FabricatorsScanned { get; private set; }
    public int RecipesScanned { get; private set; }
    public int MatchedRecipes { get; private set; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public Item FoundFabricator => selectedRegular.Item;
    public Item FoundMedicalFabricator => selectedMedical.Item;

    private const int DefaultItemsPerFrame = 40;
    private const int RecipesPerFrame = 40;
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();

    private readonly string target;
    private readonly string targetType;
    private readonly int itemsPerFrame;
    private readonly SearchText search;
    private readonly List<FabricatorCandidate> regularFabricators = new();
    private readonly List<FabricatorCandidate> medicalFabricators = new();
    private readonly List<RecipeCandidate> candidates = new();
    private readonly List<RecipeCandidate> results = new();

    private List<Item> itemSnapshot = new();
    private int itemSnapshotIndex;
    private readonly Queue<FabricatorCandidate> recipeSources = new();
    private IEnumerator<FabricationRecipe> recipeEnumerator;
    private FabricatorCandidate activeRecipeSource;
    private FabricatorCandidate selectedRegular;
    private FabricatorCandidate selectedMedical;
    private int orderIndex;
    private bool scanningRecipes;
    private bool finished;

    public AIObjectiveCraftRecipeScanner(Character character, AIObjectiveManager manager, string target, string targetType, int itemsPerFrame)
        : base(character, manager, 1f)
    {
        this.target = target ?? "";
        this.targetType = targetType ?? "";
        this.itemsPerFrame = ClampItemsPerFrame(itemsPerFrame);
        search = SearchText.Create(this.target, this.targetType);
        ResetItemSnapshot();
        LogStep($"created target={this.target} type={this.targetType} firstToken={search.FullText} itemsPerFrame={this.itemsPerFrame}");
    }

    public FabricationRecipe GetRecipe(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Recipe : null;
    }

    public Item GetFabricator(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Fabricator.Item : null;
    }

    public Fabricator GetComponent(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Fabricator.Component : null;
    }

    public string GetLabel(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Fabricator.Label : "";
    }

    public float GetScore(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Score : -1f;
    }

    public int GetOrderIndex(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].OrderIndex : 0;
    }

    public override float GetPriority()
    {
        Priority = finished || Abandon ? 0f : 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        if (!scanningRecipes)
        {
            ScanFabricators();
        }
        else
        {
            ScanRecipes();
        }
    }

    private void ScanFabricators()
    {
        int processed = 0;
        while (processed < itemsPerFrame)
        {
            processed++;
            if (itemSnapshotIndex >= itemSnapshot.Count)
            {
                CompleteFabricatorScan();
                return;
            }

            FabricatorsScanned++;
            TryAddFabricator(itemSnapshot[itemSnapshotIndex++]);
        }
    }

    private static int ClampItemsPerFrame(int value)
    {
        if (value <= 0) { value = DefaultItemsPerFrame; }
        value = (int)Math.Round(value / 10.0) * 10;
        return Math.Clamp(value, 10, 1000);
    }

    private void CompleteFabricatorScan()
    {
        DisposeItemEnumerator();

        selectedRegular = regularFabricators
            .OrderByDescending(c => c.SameSub)
            .ThenBy(c => c.DistanceSquared)
            .FirstOrDefault();
        selectedMedical = medicalFabricators
            .OrderByDescending(c => c.SameSub)
            .ThenBy(c => c.DistanceSquared)
            .FirstOrDefault();

        if (selectedRegular.Item != null) { recipeSources.Enqueue(selectedRegular); }
        if (selectedMedical.Item != null) { recipeSources.Enqueue(selectedMedical); }

        scanningRecipes = true;
        StartNextRecipeSource();
        LogStep($"fabricator scan complete scanned={FabricatorsScanned} regular={regularFabricators.Count} medical={medicalFabricators.Count} selectedRegular={ItemText(selectedRegular.Item)} selectedMedical={ItemText(selectedMedical.Item)}");

        if (activeRecipeSource.Item == null)
        {
            FinishScan();
        }
    }

    private void TryAddFabricator(Item item)
    {
        if (item == null || item.Removed || item.Prefab == null || item.ParentInventory != null) { return; }
        if (item.HasTag(IgnoreByAITag)) { return; }
        if (!TryGetReachableSub(item, out bool sameSub)) { return; }

        var component = item.GetComponent<Fabricator>();
        if (component == null) { return; }

        float dx = item.WorldPosition.X - character.WorldPosition.X;
        float dy = item.WorldPosition.Y - character.WorldPosition.Y;
        var candidate = new FabricatorCandidate
        {
            Item = item,
            Component = component,
            SameSub = sameSub,
            DistanceSquared = dx * dx + dy * dy,
            Label = item.HasTag("medicalfabricator".ToIdentifier()) ? "medical" : "regular"
        };

        if (item.HasTag("medicalfabricator".ToIdentifier()))
        {
            medicalFabricators.Add(candidate);
        }
        else if (item.HasTag("fabricator".ToIdentifier()))
        {
            regularFabricators.Add(candidate);
        }
    }

    private bool TryGetReachableSub(Item item, out bool sameSub)
    {
        sameSub = false;
        if (item?.Submarine == null || character?.Submarine == null) { return false; }
        Submarine currentSub = character.Submarine;
        try
        {
            if (currentSub.IsEntityFoundOnThisSub(item, false))
            {
                sameSub = true;
                return true;
            }
            if (currentSub.IsEntityFoundOnThisSub(item, true))
            {
                sameSub = false;
                return true;
            }
        }
        catch
        {
            // Fall through to direct checks.
        }

        if (item.Submarine == currentSub)
        {
            sameSub = true;
            return true;
        }
        return currentSub.IsConnectedTo(item.Submarine);
    }

    private void ScanRecipes()
    {
        if (activeRecipeSource.Item == null)
        {
            FinishScan();
            return;
        }

        int processed = 0;
        while (processed < RecipesPerFrame)
        {
            processed++;
            bool movedNext;
            try
            {
                movedNext = recipeEnumerator.MoveNext();
            }
            catch (Exception ex)
            {
                Fail("recipe scan failed: " + ex.Message);
                return;
            }

            if (!movedNext)
            {
                StartNextRecipeSource();
                if (activeRecipeSource.Item == null)
                {
                    FinishScan();
                    return;
                }
                continue;
            }

            RecipesScanned++;
            TryAddRecipeCandidate(activeRecipeSource, recipeEnumerator.Current);
        }
    }

    private void StartNextRecipeSource()
    {
        DisposeRecipeEnumerator();
        activeRecipeSource = recipeSources.Count > 0 ? recipeSources.Dequeue() : default;
        if (activeRecipeSource.Item == null)
        {
            recipeEnumerator = null;
            return;
        }

        activeRecipeSource.Component.user = character;
        IEnumerable<FabricationRecipe> recipes = activeRecipeSource.Component.fabricationRecipes?.Values ?? Enumerable.Empty<FabricationRecipe>();
        recipeEnumerator = recipes.GetEnumerator();
    }

    private void TryAddRecipeCandidate(FabricatorCandidate source, FabricationRecipe recipe)
    {
        if (recipe == null || source.Component == null) { return; }
        float score = RecipeMatchScore(recipe, broadPhase: false);
        if (score < 0f)
        {
            score = RecipeMatchScore(recipe, broadPhase: true);
        }
        if (score < 0f) { return; }
        if (RecipeIsLocked(source.Component, recipe)) { return; }

        orderIndex++;
        candidates.Add(new RecipeCandidate
        {
            Recipe = recipe,
            Fabricator = source,
            Score = score,
            OrderIndex = orderIndex
        });
        MatchedRecipes++;
    }

    private bool RecipeIsLocked(Fabricator component, FabricationRecipe recipe)
    {
        try
        {
            return recipe.RequiresRecipe && component.MissingRequiredRecipe(recipe, character);
        }
        catch
        {
            return true;
        }
    }

    private void FinishScan()
    {
        results.Clear();
        foreach (RecipeCandidate candidate in candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.OrderIndex))
        {
            results.Add(candidate);
        }

        StatusText = $"fabricatorsScanned={FabricatorsScanned} recipesScanned={RecipesScanned} matched={MatchedRecipes} results={results.Count}";
        finished = true;
        IsCompleted = true;
        LogStep($"completed {StatusText} selected={RecipeName(results.FirstOrDefault().Recipe)}");
    }

    private float RecipeMatchScore(FabricationRecipe recipe, bool broadPhase)
    {
        if (recipe == null || !search.StrictSearch) { return -1f; }
        RecipeProfile profile = RecipeProfile.Create(recipe);

        if (!string.IsNullOrWhiteSpace(search.CanonicalCompactText) &&
            (profile.CompactName == search.CanonicalCompactText || profile.CompactId == search.CanonicalCompactText))
        {
            return 100f + search.AllTokens.Count;
        }
        if (!string.IsNullOrWhiteSpace(search.FullText) &&
            (profile.Name == search.FullText || profile.Id == search.FullText))
        {
            return 95f + search.AllTokens.Count;
        }
        if (profile.MatchesTokens(search.AllTokens))
        {
            return 50f + search.AllTokens.Count;
        }
        if (search.TypeTokens.Count > 0 || !broadPhase) { return -1f; }

        float score = 0f;
        if (profile.MatchesTokens(search.TargetTokens))
        {
            score += 10f + search.TargetTokens.Count;
        }
        if (profile.MatchesTokens(search.TypeTokens))
        {
            score += 5f + search.TypeTokens.Count;
        }
        return score > 0f ? score : -1f;
    }

    private void Fail(string reason)
    {
        FailureReason = reason;
        Abandon = true;
        DisposeItemEnumerator();
        DisposeRecipeEnumerator();
        LogFail(reason);
    }

    private void DisposeItemEnumerator()
    {
        itemSnapshot?.Clear();
        itemSnapshotIndex = 0;
    }

    private void ResetItemSnapshot()
    {
        DisposeItemEnumerator();
        try
        {
            itemSnapshot = Item.ItemList.ToList();
            itemSnapshotIndex = 0;
        }
        catch (Exception ex)
        {
            FailureReason = "item snapshot failed: " + ex.Message;
            itemSnapshot = new List<Item>();
            itemSnapshotIndex = 0;
            LogFail(FailureReason);
        }
    }

    private void DisposeRecipeEnumerator()
    {
        if (recipeEnumerator is IDisposable disposable) { disposable.Dispose(); }
        recipeEnumerator = null;
    }

    private static string RecipeName(FabricationRecipe recipe)
    {
        if (recipe == null) { return ""; }
        string display = recipe.DisplayName.ToString();
        if (!string.IsNullOrWhiteSpace(display)) { return display; }
        return recipe.TargetItem?.Name.ToString() ?? recipe.ToString();
    }

    private static string NormalizeText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return ""; }
        string text = value.ToLowerInvariant();
        var chars = text.Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray();
        text = new string(chars);
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }
        return text.Trim();
    }

    private static string NormalizeToken(string value)
    {
        value = NormalizeText(value);
        if (value.EndsWith("ies", StringComparison.Ordinal) && value.Length > 4)
        {
            value = value[..^3] + "y";
        }
        else if (value.EndsWith("s", StringComparison.Ordinal) && value.Length > 3)
        {
            value = value[..^1];
        }
        return value;
    }

    private static string CompactText(string value)
    {
        return NormalizeText(value).Replace(" ", "", StringComparison.Ordinal);
    }

    private static string CanonicalCompactQuery(string value)
    {
        string compact = CompactText(value);
        return compact is "c4" or "c4charge" or "c4explosive" ? "c4block" : compact;
    }

    private static List<string> BuildTokens(string target, string targetType)
    {
        var tokens = new List<string>();
        void Add(string value)
        {
            value = NormalizeText(value);
            if (string.IsNullOrWhiteSpace(value) || value is "unknown" or "nil") { return; }
            foreach (string word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string token = NormalizeToken(word);
                if (!string.IsNullOrWhiteSpace(token) && token != "any")
                {
                    tokens.Add(token);
                }
            }
        }
        Add(target);
        Add(targetType);
        return tokens;
    }

    private static string ItemText(Item item)
    {
        return item == null ? "nil" : $"{item.Name} id={item.ID} prefab={item.Prefab?.Identifier.ToString() ?? "nil"}";
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC CraftRecipeScanner/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC CraftRecipeScanner/C#/FAIL] " + message);
    }

    public override void Reset()
    {
        regularFabricators.Clear();
        medicalFabricators.Clear();
        candidates.Clear();
        results.Clear();
        recipeSources.Clear();
        FabricatorsScanned = 0;
        RecipesScanned = 0;
        MatchedRecipes = 0;
        StatusText = "";
        FailureReason = "";
        selectedRegular = default;
        selectedMedical = default;
        activeRecipeSource = default;
        orderIndex = 0;
        scanningRecipes = false;
        finished = false;
        ResetItemSnapshot();
        DisposeRecipeEnumerator();
    }

    public override void OnAbandon()
    {
        DisposeItemEnumerator();
        DisposeRecipeEnumerator();
        LogFail($"abandoned {StatusText} reason={FailureReason}");
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        DisposeItemEnumerator();
        DisposeRecipeEnumerator();
        base.OnCompleted();
    }

    private readonly struct FabricatorCandidate
    {
        public Item Item { get; init; }
        public Fabricator Component { get; init; }
        public bool SameSub { get; init; }
        public float DistanceSquared { get; init; }
        public string Label { get; init; }
    }

    private readonly struct RecipeCandidate
    {
        public FabricationRecipe Recipe { get; init; }
        public FabricatorCandidate Fabricator { get; init; }
        public float Score { get; init; }
        public int OrderIndex { get; init; }
    }

    private readonly struct SearchText
    {
        public List<string> TargetTokens { get; init; }
        public List<string> TypeTokens { get; init; }
        public List<string> AllTokens { get; init; }
        public string FullText { get; init; }
        public string CompactText { get; init; }
        public string CanonicalCompactText { get; init; }
        public bool StrictSearch => AllTokens.Count > 0;

        public static SearchText Create(string target, string targetType)
        {
            string targetText = NormalizeText(target);
            string typeText = NormalizeText(targetType);
            string fullText = NormalizeText(targetText + " " + typeText);
            string firstWord = fullText.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var recipeTokens = new List<string>();
            if (!string.IsNullOrWhiteSpace(firstWord))
            {
                recipeTokens.Add(NormalizeToken(firstWord));
            }
            return new SearchText
            {
                TargetTokens = recipeTokens,
                TypeTokens = new List<string>(),
                AllTokens = recipeTokens,
                FullText = firstWord,
                CompactText = firstWord.Replace(" ", "", StringComparison.Ordinal),
                CanonicalCompactText = CanonicalCompactQuery(firstWord)
            };
        }
    }

    private readonly struct RecipeProfile
    {
        public string Name { get; init; }
        public string Id { get; init; }
        public string CompactName { get; init; }
        public string CompactId { get; init; }
        public HashSet<string> Tags { get; init; }

        public static RecipeProfile Create(FabricationRecipe recipe)
        {
            string displayName = recipe?.DisplayName.ToString() ?? "";
            string itemName = recipe?.TargetItem?.Name.ToString() ?? "";
            string id = recipe?.TargetItemPrefabIdentifier.ToString() ?? "";
            string name = NormalizeText(displayName + " " + itemName);
            string normalizedId = NormalizeText(id);
            var tags = new HashSet<string>();
            if (recipe?.TargetItem?.Tags != null)
            {
                foreach (Identifier tag in recipe.TargetItem.Tags)
                {
                    string normalized = NormalizeToken(tag.Value);
                    if (!string.IsNullOrWhiteSpace(normalized)) { tags.Add(normalized); }
                }
            }
            return new RecipeProfile
            {
                Name = name,
                Id = normalizedId,
                CompactName = name.Replace(" ", "", StringComparison.Ordinal),
                CompactId = normalizedId.Replace(" ", "", StringComparison.Ordinal),
                Tags = tags
            };
        }

        public bool MatchesTokens(List<string> tokens)
        {
            if (tokens == null || tokens.Count == 0) { return false; }
            foreach (string token in tokens)
            {
                if (!MatchesToken(token)) { return false; }
            }
            return true;
        }

        private bool MatchesToken(string rawToken)
        {
            string token = NormalizeToken(rawToken);
            if (string.IsNullOrWhiteSpace(token)) { return false; }
            return Name.Contains(token, StringComparison.Ordinal) ||
                   Id.Contains(token, StringComparison.Ordinal) ||
                   CompactName.Contains(token, StringComparison.Ordinal) ||
                   CompactId.Contains(token, StringComparison.Ordinal) ||
                   (Tags != null && Tags.Contains(token));
        }
    }
}

/// <summary>
/// Server-authoritative bridge for starting and cancelling exactly one
/// fabricator recipe run. CRAFT repetition is owned by Lua and is scheduled
/// only after the preceding run has finished.
/// </summary>
public static class FabricatorSingleRunBridge
{
    private sealed class FabricatorHorizontalAlignmentTarget : ISpatialEntity
    {
        private readonly Item fabricator;
        private readonly Character character;

        public Submarine Submarine => fabricator?.Submarine;

        public Vector2 WorldPosition
        {
            get
            {
                float x = fabricator?.WorldPosition.X ?? character?.WorldPosition.X ?? 0f;
                float y = character?.WorldPosition.Y ?? fabricator?.WorldPosition.Y ?? 0f;
                return new Vector2(x, y);
            }
        }

        public Vector2 Position => Submarine == null
            ? WorldPosition
            : WorldPosition - Submarine.Position;

        public Vector2 SimPosition => ConvertUnits.ToSimUnits(Position);

        public FabricatorHorizontalAlignmentTarget(Item fabricator, Character character)
        {
            this.fabricator = fabricator;
            this.character = character;
        }

        public override string ToString() => $"horizontal alignment with {fabricator?.Name}";
    }

    private static readonly BindingFlags InstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly MethodInfo StartFabricatingMethod =
        typeof(Fabricator)
            .GetMethods(InstanceFlags)
            .FirstOrDefault(method =>
            {
                if (method.Name != "StartFabricating") { return false; }
                ParameterInfo[] parameters = method.GetParameters();
                return parameters.Length >= 2 &&
                       parameters[0].ParameterType == typeof(FabricationRecipe) &&
                       parameters[1].ParameterType == typeof(Character) &&
                       (parameters.Length == 2 ||
                        (parameters.Length == 3 && parameters[2].ParameterType == typeof(bool)));
            });

    private static readonly MethodInfo CancelFabricatingMethod =
        typeof(Fabricator)
            .GetMethods(InstanceFlags)
            .FirstOrDefault(method =>
            {
                if (method.Name != "CancelFabricating") { return false; }
                ParameterInfo[] parameters = method.GetParameters();
                return parameters.Length == 0 ||
                       (parameters.Length == 1 && parameters[0].ParameterType == typeof(Character));
            });

    private static string lastError = "";

    public static bool IsAvailable => StartFabricatingMethod != null;

    public static string GetLastError() => lastError;

    public static bool IsRunning(Fabricator component) => component?.IsActive == true;

    public static AIObjectiveGoTo CreateHorizontalAlignmentObjective(
        Item fabricator,
        Character character,
        AIObjectiveManager objectiveManager)
    {
        if (fabricator == null || fabricator.Removed || character == null || objectiveManager == null)
        {
            return null;
        }

        return new AIObjectiveGoTo(
            new FabricatorHorizontalAlignmentTarget(fabricator, character),
            character,
            objectiveManager,
            repeat: false,
            closeEnough: 50f)
        {
            BasePriority = 120f,
            ForceHighestPriority = true,
            SpeakIfFails = false,
            AlwaysUseEuclideanDistance = false,
            UseDistanceRelativeToAimSourcePos = false,
            ExtraDistanceOutsideSub = 0f,
            ExtraDistanceWhileSwimming = 0f
        };
    }

    public static bool TryStart(
        Fabricator component,
        FabricationRecipe recipe,
        Character character)
    {
        lastError = "";
        if (!IsAvailable) { return Fail("vanilla StartFabricating was not found"); }
        if (component == null) { return Fail("fabricator component is nil"); }
        if (recipe == null) { return Fail("fabrication recipe is nil"); }
        if (character == null) { return Fail("fabricator user is nil"); }

        try
        {
            component.AmountToFabricate = 1;

            ParameterInfo[] parameters = StartFabricatingMethod.GetParameters();
            object[] arguments = parameters.Length switch
            {
                2 => new object[] { recipe, character },
                3 when parameters[2].ParameterType == typeof(bool) =>
                    new object[] { recipe, character, true },
                _ => null
            };
            if (arguments == null)
            {
                return Fail("unsupported StartFabricating signature");
            }

            StartFabricatingMethod.Invoke(component, arguments);

            if (!component.IsActive)
            {
                CancelAfterFailedStart(component, character);
                return Fail("vanilla StartFabricating returned without activating the fabricator");
            }

            if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
            {
                LuaCsLogger.LogMessage(
                    $"[AI_NPC CraftSingleRun/C#/STEP] started recipe={recipe.DisplayName} " +
                    $"bot={character.Name}");
            }
            return true;
        }
        catch (TargetInvocationException ex)
        {
            CancelAfterFailedStart(component, character);
            return Fail("vanilla StartFabricating threw: " +
                (ex.InnerException?.Message ?? ex.Message));
        }
        catch (Exception ex)
        {
            CancelAfterFailedStart(component, character);
            return Fail("could not start the fabricator recipe run: " + ex.Message);
        }
    }

    public static bool TryCancel(Fabricator component, Character character)
    {
        lastError = "";
        if (component == null) { return true; }
        if (CancelFabricatingMethod == null)
        {
            return Fail("vanilla CancelFabricating method was not found");
        }

        try
        {
            ParameterInfo[] parameters = CancelFabricatingMethod.GetParameters();
            object[] arguments = parameters.Length == 0
                ? Array.Empty<object>()
                : new object[] { character };
            CancelFabricatingMethod.Invoke(component, arguments);
            return true;
        }
        catch (TargetInvocationException ex)
        {
            return Fail("vanilla CancelFabricating threw: " +
                (ex.InnerException?.Message ?? ex.Message));
        }
        catch (Exception ex)
        {
            return Fail("could not cancel vanilla fabrication: " + ex.Message);
        }
    }

    private static void CancelAfterFailedStart(Fabricator component, Character character)
    {
        if (component == null || CancelFabricatingMethod == null) { return; }
        try
        {
            ParameterInfo[] parameters = CancelFabricatingMethod.GetParameters();
            object[] arguments = parameters.Length == 0
                ? Array.Empty<object>()
                : new object[] { character };
            CancelFabricatingMethod.Invoke(component, arguments);
        }
        catch
        {
            // Preserve the original startup failure for Lua diagnostics.
        }
    }

    private static bool Fail(string message)
    {
        lastError = message ?? "unknown fabricator bridge failure";
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC CraftSingleRun/C#/FAIL] " + lastError);
        }
        return false;
    }
}
