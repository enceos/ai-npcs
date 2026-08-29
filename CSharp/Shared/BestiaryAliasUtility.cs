using System;
using System.Collections.Generic;
using System.Text;

namespace AI_NPCs.Shared.Bestiary;

public static class BestiaryAliasUtility
{
    private const int MinimumMorphologicalStemLength = 4;
    private const double MorphologicalStemRatio = 0.70;
    private static readonly object MorphologySync = new();
    private static readonly HashSet<string> MorphologicalAliases = new(StringComparer.Ordinal);

    public static string[] Build(
        IEnumerable<string>? existing,
        string? name,
        IEnumerable<string>? exactAliases = null)
    {
        string normalizedName = NormalizeForLookup(name);
        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? value)
        {
            string alias = value?.Trim() ?? string.Empty;
            string normalized = NormalizeForLookup(alias);
            if (normalized.Length == 0 || normalized == normalizedName || !seen.Add(normalized)) { return; }
            aliases.Add(alias);
        }

        if (existing != null)
        {
            foreach (string alias in existing) { Add(alias); }
        }
        Add(PluralizePhrase(name));
        if (exactAliases != null)
        {
            foreach (string alias in exactAliases) { Add(alias); }
        }
        return aliases.ToArray();
    }

    public static bool UsesUnsegmentedScript(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return false; }
        foreach (char c in value)
        {
            if (c is >= '\u3040' and <= '\u30ff' or
                >= '\u3400' and <= '\u4dbf' or
                >= '\u4e00' and <= '\u9fff' or
                >= '\uac00' and <= '\ud7af' or
                >= '\uf900' and <= '\ufaff')
            {
                return true;
            }
        }
        return false;
    }

    internal static void RegisterMorphologicalAlias(string? value)
    {
        string normalized = NormalizeForLookup(value);
        if (normalized.Length == 0 || UsesUnsegmentedScript(normalized)) { return; }
        lock (MorphologySync) { MorphologicalAliases.Add(normalized); }
    }

    internal static void ClearMorphologicalAliases()
    {
        lock (MorphologySync) { MorphologicalAliases.Clear(); }
    }

    public static bool IsMorphologicalAlias(string? value)
    {
        string normalized = NormalizeForLookup(value);
        if (normalized.Length == 0) { return false; }
        lock (MorphologySync) { return MorphologicalAliases.Contains(normalized); }
    }

    public static string GetMorphologicalStem(string? value)
    {
        string token = NormalizeForLookup(value);
        if (token.Length == 0 || token.Contains(' ') || UsesUnsegmentedScript(token)) { return string.Empty; }

        var runes = new List<Rune>();
        foreach (Rune rune in token.EnumerateRunes()) { runes.Add(rune); }
        if (runes.Count < MinimumMorphologicalStemLength) { return string.Empty; }

        int stemLength = Math.Max(
            MinimumMorphologicalStemLength,
            (int)Math.Round(
                runes.Count * MorphologicalStemRatio,
                MidpointRounding.AwayFromZero));
        var builder = new StringBuilder(stemLength);
        for (int i = 0; i < stemLength; i++) { builder.Append(runes[i]); }
        return builder.ToString();
    }

    private static string PluralizePhrase(string? value)
    {
        string phrase = value?.Trim() ?? string.Empty;
        if (phrase.Length == 0) { return string.Empty; }
        int separator = phrase.LastIndexOf(' ');
        string prefix = separator < 0 ? string.Empty : phrase[..(separator + 1)];
        string word = separator < 0 ? phrase : phrase[(separator + 1)..];
        string lower = word.ToLowerInvariant();
        if (lower.EndsWith("fish", StringComparison.Ordinal)) { return phrase; }
        if (lower.EndsWith("y", StringComparison.Ordinal) && word.Length > 1 &&
            !"aeiou".Contains(char.ToLowerInvariant(word[^2])))
        {
            return prefix + word[..^1] + "ies";
        }
        if (lower.EndsWith("s", StringComparison.Ordinal) ||
            lower.EndsWith("x", StringComparison.Ordinal) ||
            lower.EndsWith("z", StringComparison.Ordinal) ||
            lower.EndsWith("sh", StringComparison.Ordinal))
        {
            return prefix + word + "es";
        }
        return prefix + word + "s";
    }

    public static string NormalizeForLookup(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        var builder = new StringBuilder(value.Length);
        bool separator = false;
        foreach (char c in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                if (separator && builder.Length > 0) { builder.Append(' '); }
                builder.Append(c);
                separator = false;
            }
            else
            {
                separator = true;
            }
        }
        return builder.ToString().Trim();
    }
}
