using System.Text.RegularExpressions;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Services;
using Lexarbor.Host.Configuration;

namespace Lexarbor.Host.Integration;

internal static class NaturalPronunciation
{
    // Even with a single catalog sense, isolated heteronyms need the meaning and POS.
    private static readonly HashSet<string> ContextDependent = new(StringComparer.Ordinal)
    {
        "abstract", "address", "alternate", "bass", "bow", "close", "conduct", "conflict", "content", "contest",
        "contract", "convert", "desert", "digest", "does", "dove", "entrance", "excuse", "export", "house",
        "import", "increase", "invalid", "lead", "live", "minute", "object", "permit", "present", "produce",
        "project", "read", "record", "refuse", "repeat", "resume", "row", "separate", "subject", "suspect",
        "tear", "use", "wind", "wound", "sb", "sth", "cm", "cms", "kg", "kgs", "km", "kms", "mm", "mms"
    };

    private static bool Eligible(PronunciationPreparationRequest request, AudioGenerationInput input,
        EnrichmentConfigurationSnapshot snapshot) =>
        snapshot.Enrichment.Tts.Model == "speech-2.8-turbo" && SpeechProviderCapabilities.UsesIpa(snapshot.Enrichment.Provider)
        && snapshot.HasTtsConfiguration(input.Locale == AudioLocale.EnGb ? "uk" : "us")
        && !input.IsMeaning && request.Meanings.Count <= 1
        && !request.Meanings.Any(m => !string.IsNullOrWhiteSpace(m.Meaning.PhoneticUk) || !string.IsNullOrWhiteSpace(m.Meaning.PhoneticUs))
        && (string.IsNullOrWhiteSpace(input.Phonetic) || request.ReviewedDefaultPhonetic
            && PronunciationPhonetics.SingleReading(input.Phonetic) != null);

    internal static PreparedPronunciation? Local(PronunciationPreparationRequest request, AudioGenerationInput input,
        EnrichmentConfigurationSnapshot snapshot, string? explicitKind)
    {
        if (!Eligible(request, input, snapshot) || !Plain(input.Word)) return null;
        // Unclassified multiword entries with a pronunciation or specific POS still need classification.
        if (explicitKind == null && input.Word.Contains(' ') && (!string.IsNullOrWhiteSpace(input.Phonetic)
            || request.Meanings.Any(m => !string.IsNullOrWhiteSpace(m.Meaning.PartOfSpeech)))) return null;
        var kind = explicitKind ?? (input.Word.Contains(' ') ? "phrase" : "word");
        // Missing catalog fields still need the planner. Never manufacture a field to save a request.
        if (kind == "word" && (string.IsNullOrWhiteSpace(input.Phonetic)
            || request.Meanings.Any(m => string.IsNullOrWhiteSpace(m.Meaning.PartOfSpeech)))) return null;
        return new(new(input.Word, null, null, [], explicitKind == null ? kind : null), input, request.InputVersion,
            snapshot.TextVersion!, kind, "Plain English with no manual pronunciation constraint.", null,
            Control: PronunciationControl.Natural);
    }

    internal static bool CanPlan(PronunciationPreparationRequest request, AudioGenerationInput input,
        EnrichmentConfigurationSnapshot snapshot) =>
        Eligible(request, input, snapshot) && Plain(Expanded(input.Word));

    internal static bool Valid(PreparedPronunciation plan) =>
        plan.Control == PronunciationControl.Natural && !plan.Input.IsMeaning && plan.RequiredPhonetic == null
        && plan.SpeechPhonetic == null && plan.Content.PronunciationHint == null
        && Plain(plan.Content.SpokenText) && MatchesTarget(plan.Input.Word, plan.Content.SpokenText, plan.EntryKind);

    internal static bool MatchesTarget(string word, string spoken, string kind) =>
        spoken == Expanded(word) && (spoken == word || kind == "phrase");

    // A model can expand a placeholder, but cannot add speech or change word order.
    private static string Expanded(string word) => Regex.Replace(word, @"(?<!\S)(?:\((?:sb|sth)\.\)|(?:sb|sth)\.)(?!\S)",
        m => m.Value.Contains("sth", StringComparison.Ordinal) ? "something" : "somebody");

    private static bool Plain(string word) =>
        Regex.IsMatch(word, @"\A[a-z]+(?:'[a-z]+)*(?: [a-z]+(?:'[a-z]+)*)*\z", RegexOptions.NonBacktracking)
        && !word.Split(' ').Any(ContextDependent.Contains);
}
