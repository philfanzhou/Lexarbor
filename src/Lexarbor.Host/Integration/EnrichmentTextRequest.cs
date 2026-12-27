using System.Text.Json;
using System.Text.Json.Nodes;
using Lexarbor.Host.Configuration;

namespace Lexarbor.Host.Integration;

// Provider tuning belongs to the request, including the first attempt. Never
// apply implicit provider tuning to unrelated endpoints or review requests.
internal static class EnrichmentTextRequest
{
    internal static byte[] Body(EnrichmentClientSettings settings, string instructions, string proposal,
        int maximumTokens, bool enrichment = true)
    {
        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["temperature"] = 0,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = instructions },
                new JsonObject { ["role"] = "user", ["content"] = proposal })
        };
        var effort = settings.Effort;
        if (enrichment && settings.Model == "MiniMax-M3.1-Flash" && (SpeechProviderCapabilities.OfficialMiniMax(settings.Endpoint)
            || settings.Provider == SpeechProviderCapabilities.NewApi && SpeechProviderCapabilities.NewApiBase(settings.Endpoint)))
        {
            // Official Chat Completions counts reasoning in this budget and
            // otherwise defaults this model to maximum reasoning effort.
            if (effort == "auto") effort = "low";
            body["max_completion_tokens"] = Math.Clamp(maximumTokens, 4096, 8192);
        }
        if (effort is not ("auto" or "provider")) body["reasoning_effort"] = effort;
        return JsonSerializer.SerializeToUtf8Bytes(body);
    }
}
