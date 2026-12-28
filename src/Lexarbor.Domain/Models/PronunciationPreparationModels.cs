namespace Lexarbor.Domain.Models;

// Position kinds are explicit catalog data. Null means unclassified; an empty
// list means no positions. Neither spelling whitespace nor the model rewrites it.
public sealed record PronunciationMeaningContext(AudioMeaningInput Meaning, IReadOnlyList<string?> PositionKinds);
public sealed record PronunciationPreparationRequest(AudioWordInput Word, AudioMeaningInput? TargetMeaning,
    AudioLocale Locale, EnrichmentInputVersion InputVersion, IReadOnlyList<PronunciationMeaningContext> Meanings,
    int PreviousFailures = 0, string? PreviousError = null, bool ReviewedDefaultPhonetic = false);

public enum PronunciationPreparationOutcome
{
    Ready, InheritsDefault, Waiting, Throttled, ServiceFailure, InvalidInput, InvalidPlan, Uncertain, Rejected, Superseded
}

public sealed record PronunciationPreparationDispatch(EnrichmentInputVersion InputVersion, string ConfigurationVersion);
public enum PronunciationControl { Instructions, Ipa, Natural }

// Server-only validated preparation output, not an API DTO. Content uses the
// existing bounded persistence plan. RequiredPhonetic is a mandatory TTS
// constraint, including in audio-only mode; Content.Phonetic is only a writable
// missing-default candidate. A provider adapter must reject constraints it cannot
// express. Never use the headword as fallback when preparation has no plan.
// Ipa mode means SpeechPhonetic covers the complete spoken target and is the
// entire hint, with no additional directions. It never grants field permission.
// Natural is selected locally for an unconstrained Turbo target. A generated
// catalog transcription still belongs to the versioned input, never the hint.
// Recovery must preserve this envelope, not only Content.
public sealed record PreparedPronunciation(EnrichmentPlan Content, AudioGenerationInput Input,
    EnrichmentInputVersion InputVersion, string ConfigurationVersion, string EntryKind,
    string ClassificationBasis, string? RequiredPhonetic,
    string? SpeechPhonetic = null, PronunciationControl Control = PronunciationControl.Instructions);
public sealed record PronunciationPreparationResult(PronunciationPreparationOutcome Outcome,
    PreparedPronunciation? Plan = null, string? ErrorCode = null, bool RequestMade = false,
    TimeSpan? RetryAfter = null);
