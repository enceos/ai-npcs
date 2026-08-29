using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Barotrauma;

namespace AI_NPCs.Shared.Memory;

/// <summary>
/// Small runtime-only bridge for facts that are already calculated by vanilla
/// Barotrauma but are awkward to query safely from Lua. This service does not
/// change health or infer results from vitality deltas: it asks the game's own
/// XML-driven treatment suitability evaluator before the medicine is applied.
/// </summary>
public static class MemoryTelemetryService
{
    private const float SuitabilityEpsilon = 0.001f;

    public static string ClassifyTreatmentJson(
        Item item,
        Character user,
        Character target,
        Limb? targetLimb)
    {
        try
        {
            if (item == null || user == null || target == null ||
                item.Removed || target.IsDead || !item.UseInHealthInterface ||
                item.Prefab == null || target.CharacterHealth == null)
            {
                return SerializeResult("none", 0f, item, "not_applicable");
            }

            // ApplyTreatment exits when no component has the contained items it
            // needs. Mirror that gate so an empty syringe or applicator cannot
            // create a relationship memory.
            bool hasUsableComponent = item.Components.Any(component =>
                component != null && component.HasRequiredContainedItems(user, false));
            if (!hasUsableComponent)
            {
                return SerializeResult("none", 0f, item, "missing_required_item");
            }

            var suitabilityByTreatment = new Dictionary<Identifier, float>();
            target.CharacterHealth.GetSuitableTreatments(
                suitabilityByTreatment,
                user,
                targetLimb,
                ignoreHiddenAfflictions: false,
                checkTreatmentThreshold: false,
                checkTreatmentSuggestionThreshold: false,
                predictFutureDuration: 0f);

            Identifier identifier = item.Prefab.Identifier;
            suitabilityByTreatment.TryGetValue(identifier, out float suitability);
            string classification = suitability > SuitabilityEpsilon
                ? "beneficial"
                : suitability < -SuitabilityEpsilon
                    ? "harmful"
                    : "none";
            return SerializeResult(classification, suitability, item, "vanilla_treatment_suitability");
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                classification = "none",
                suitability = 0f,
                itemName = SafeItemName(item),
                itemIdentifier = SafeItemIdentifier(item),
                reason = "classification_failed",
                error = ex.GetType().Name
            });
        }
    }

    private static string SerializeResult(string classification, float suitability, Item? item, string reason) =>
        JsonSerializer.Serialize(new
        {
            classification,
            suitability = float.IsFinite(suitability) ? suitability : 0f,
            itemName = SafeItemName(item),
            itemIdentifier = SafeItemIdentifier(item),
            reason
        });

    private static string SafeItemName(Item? item)
    {
        try { return item?.Name ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeItemIdentifier(Item? item)
    {
        try { return item?.Prefab?.Identifier.Value ?? string.Empty; }
        catch { return string.Empty; }
    }
}
