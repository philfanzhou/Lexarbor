using System.Text;

namespace Lexarbor.Domain.Services;

/// <summary>Bounded dictionary notation for generation only, never playback equality/revisions.</summary>
public static class PronunciationPhonetics
{
    private const int MaximumVariants = 64;
    private const int MaximumNotationLength = 512;

    public static bool Allows(string notation, string reading) => Concrete(reading) is { } candidate
        && Readings(notation) is { } readings && readings.Any(r => ComparisonKey(r) == ComparisonKey(candidate));

    // Keep vowels, stress, optional sounds and alternative readings distinct.
    // Only typographical g and non-phonemic syllable/word separators compare
    // equally. This key never changes stored catalog spelling or revisions.
    private static string ComparisonKey(string value) => string.Concat(value
        .Where(c => !char.IsWhiteSpace(c) && c != '.').Select(c => c == 'g' ? 'ɡ' : c));

    public static string? SingleReading(string notation) => Readings(notation) is { Length: 1 } readings ? readings[0] : null;

    public static bool ShareReading(params string[] notations)
    {
        HashSet<string>? common = null;
        foreach (var notation in notations)
        {
            if (Readings(notation) is not { } readings) return false;
            if (common == null) common = new(readings.Select(ComparisonKey), StringComparer.Ordinal);
            else common.IntersectWith(readings.Select(ComparisonKey));
        }
        return common is { Count: > 0 };
    }

    public static string? Concrete(string? value)
    {
        var clean = Unwrap(value);
        return clean is { Length: > 0 } && clean.IndexOfAny([';', '(', ')', '/', '[', ']']) < 0 ? clean : null;
    }

    private static string? Unwrap(string? value)
    {
        if (value == null || value.Length > MaximumNotationLength || value.Any(char.IsControl)) return null;
        var clean = value.Normalize(NormalizationForm.FormC).Trim();
        if (clean.Length >= 2 && (clean[0] == '/' && clean[^1] == '/' || clean[0] == '[' && clean[^1] == ']'))
            clean = clean[1..^1].Trim();
        return clean;
    }

    private static string[]? Readings(string notation)
    {
        if (notation.Length > MaximumNotationLength) return null;
        // Accept a wrapper around the whole alternatives list as well as one
        // wrapper per alternative, without stripping crossed/nested wrappers.
        var whole = Unwrap(notation);
        if (whole == null) return null;
        if (whole.IndexOfAny(['/', '[', ']']) < 0) notation = whole;
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var alternative in notation.Split(';'))
        {
            var value = Unwrap(alternative);
            if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['/', '[', ']']) >= 0) return null;
            var variants = new List<string> { "" };
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == ')') return null;
                if (value[i] != '(')
                { for (var j = 0; j < variants.Count; j++) variants[j] += value[i]; continue; }
                var end = value.IndexOf(')', i + 1);
                if (end < 0) return null;
                var optional = value[(i + 1)..end];
                // Only phonetic letters/marks may be optional, not nested syntax,
                // empty groups, commentary, stress directions or separators.
                if (optional.Length == 0 || optional.Any(c => !char.IsLetter(c)
                    && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)) return null;
                if (variants.Count * 2 > MaximumVariants) return null;
                variants.AddRange(variants.Select(v => v + optional).ToArray());
                i = end;
            }
            foreach (var variant in variants)
            {
                if (Concrete(variant) is not { } concrete) return null;
                result.Add(concrete);
                if (result.Count > MaximumVariants) return null;
            }
        }
        return result.ToArray();
    }
}
