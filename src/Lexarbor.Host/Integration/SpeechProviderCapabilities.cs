using System.Text.RegularExpressions;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Services;
using Lexarbor.Host.Configuration;

namespace Lexarbor.Host.Integration;

internal static class SpeechProviderCapabilities
{
    internal const string NewApi = "MiniMaxViaNewAPI";
    public static bool UsesIpa(string provider) => provider is "MiniMaxNative" or NewApi;

    public static bool NewApiBase(string endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsolutePath.TrimEnd('/') != "/v1"
            || endpoint.Any(char.IsControl) || uri.Port == 0) return false;
        if (uri.Scheme == "https") return true;
        // Permit a host-local bridge without making arbitrary HTTP origins eligible for bearer credentials.
        return uri.Scheme == "http" && System.Net.IPAddress.TryParse(uri.Host, out var address)
            && address.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [127, _, _, _];
    }

    public static byte[]? Request(PreparedPronunciation plan, EnrichmentSettings settings, EnrichmentVoiceSettings voice)
        => settings.Provider switch
        {
            "MiniMaxNative" or NewApi => MiniMaxSpeechAdapter.Request(plan, settings.Tts, voice),
            "OpenAICompatible" => OpenAiCompatibleSpeechAdapter.Request(plan, settings.Tts, voice),
            _ => null
        };

    public static string? PreparationError(PreparedPronunciation plan, EnrichmentConfigurationSnapshot snapshot)
    {
        if (!snapshot.Enrichment.AudioEnabled || !snapshot.HasTtsConfiguration(plan.Input.Locale == AudioLocale.EnGb ? "uk" : "us")) return null;
        var settings = snapshot.Enrichment.Tts;
        if (UsesIpa(snapshot.Enrichment.Provider) && !MiniMax(settings.Model)
            || snapshot.Enrichment.Provider == "OpenAICompatible" && (!OfficialOpenAi(settings.Endpoint) || !OpenAiText(settings.Model)))
            return "capability_unsupported";
        if (UsesIpa(snapshot.Enrichment.Provider) && plan.Content.SpokenText.IndexOfAny(['/', '(', ')', '<', '>', '[', ']']) >= 0)
            return "template_unexpanded";
        var voice = plan.Input.Locale == AudioLocale.EnGb ? snapshot.Enrichment.Uk : snapshot.Enrichment.Us;
        var body = Request(plan, snapshot.Enrichment, voice);
        return body == null ? "pronunciation_control_unsupported" : null;
    }
    // Deliberate allowlist, not a claim that arbitrary compatible servers or
    // future model aliases implement these pronunciation controls.
    public static bool OpenAiInstructions(string model) => model is "gpt-4o-mini-tts" or "gpt-4o-mini-tts-2025-12-15";
    public static bool OpenAiText(string model) => OpenAiInstructions(model) || model is "tts-1" or "tts-1-hd";
    public static bool MiniMax(string model) => model is "speech-2.8-hd" or "speech-2.8-turbo";
    public static string ProviderFor(string endpoint, string provider) => provider == NewApi ? NewApi
        : OfficialOpenAi(endpoint) ? "OpenAICompatible"
        : endpoint.Length == 0 || OfficialMiniMax(endpoint) ? "MiniMaxNative" : "Unsupported";

    public static bool OfficialOpenAi(string endpoint) => OfficialBase(endpoint, "api.openai.com");
    public static bool OfficialMiniMax(string endpoint) => OfficialBase(endpoint, "api.minimax.io", "api.minimax.cn");
    private static bool OfficialBase(string endpoint, params string[] hosts) => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && hosts.Contains(uri.Host, StringComparer.Ordinal) && uri.IsDefaultPort
        && uri.AbsolutePath.TrimEnd('/') == "/v1" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    public static bool ValidVoice(EnrichmentVoiceSettings voice) => !string.IsNullOrWhiteSpace(voice.Voice)
        && voice.Voice.Length <= 2048 && !voice.Voice.Any(char.IsControl);

    // One exact original/replacement rule covers the entire unchanged spoken
    // target. Never guess word offsets after a template expansion, pass an IPA
    // wrapper as syntax, or allow native pause/interjection/dictionary injection.
    public static string? NativeIpa(PreparedPronunciation plan)
    {
        if (plan.Control != PronunciationControl.Ipa) return null;
        if (plan.RequiredPhonetic != null && !PronunciationText.SameSurface(plan.Input.Word, plan.Content.SpokenText)) return null;
        return ValidatedIpa(plan.SpeechPhonetic);
    }

    internal static string? ValidatedIpa(string? value)
    {
        var ipa = PronunciationPhonetics.Concrete(value);
        if (ipa == null) return null;
        return ipa.Length > 0 && ipa is not ("laughs" or "chuckle" or "coughs" or "clear-throat" or "groans" or "breath" or "pant" or "inhale" or "exhale" or "gasps" or "sniffs" or "sighs" or "snorts" or "burps" or "lip-smacking" or "humming" or "hissing" or "emm" or "sneezes")
            && Regex.IsMatch(ipa, @"\A[a-zæøðŋœθβχ\u0250-\u02FF\u0300-\u036F\u1D00-\u1D7F \u00A0.‿↗↘|‖]+\z", RegexOptions.CultureInvariant)
            && !ipa.Any(char.IsControl) ? ipa : null;
    }
}
