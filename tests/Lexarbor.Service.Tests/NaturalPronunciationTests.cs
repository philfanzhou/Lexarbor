using System.Text.Json;
using System.Text.Json.Nodes;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Services;
using Lexarbor.Host.Integration;

namespace Lexarbor.Service.Tests;

public sealed partial class PronunciationSpeechTests
{
    private static PronunciationPreparationRequest DefaultRequest(string text, string? ipa, bool reviewed)
    {
        var word = new AudioWordInput("word", text, ipa, null);
        var input = AudioSelectionService.GetInput(word, null, AudioLocale.EnGb);
        return new(word, null, input.Locale, new("revision", AudioSelectionService.ComputeRevision(input), null),
            [new(new("meaning", text.Contains(' ') ? null : "adj.", "test meaning"), [])], ReviewedDefaultPhonetic: reviewed);
    }

    [Theory]
    [InlineData(false, "interdisciplinary", "ˌɪn.tə.dɪ.sɪ.plɪ.nər.i")]
    [InlineData(true, "interdisciplinary", "ˌɪn.tə.dɪ.sɪ.plɪ.nər.i")]
    [InlineData(false, "high crop yield", null)]
    [InlineData(true, "high crop yield", null)]
    public async Task TurboSendsPlainEnglishWithoutPlanningOrDictionary(bool relay, string text, string? ipa)
    {
        using var f = new Fixture(true);
        await f.Publish(new()
        {
            ["Enrichment:Tts:Model"] = "speech-2.8-turbo",
            ["Enrichment:Tts:Provider"] = relay ? "MiniMaxViaNewAPI" : "Auto",
            ["Enrichment:Tts:ApiKey"] = relay ? "synthetic-relay-key" : Secret,
            ["Enrichment:Tts:Endpoint"] = relay ? "https://relay.example.test/v1" : "https://api.minimax.io/v1"
        });
        var request = DefaultRequest(text, ipa, ipa != null);
        Assert.Null(OpenAiPreparationClient.BatchItem("call", request, f.Runtime.Current));
        var result = await new OpenAiPreparationClient(f.Factory, f.Runtime).PrepareAsync(request, Ct,
            (_, _) => throw new InvalidOperationException("A local plan cannot charge a text call."));
        Assert.False(result.RequestMade);
        Assert.Equal(PronunciationControl.Natural, result.Plan!.Control);
        var stored = JsonSerializer.Serialize(EnrichmentPreparedPlans.Store(result.Plan, null));
        var restored = EnrichmentPreparedPlans.Restore(JsonSerializer.Deserialize<EnrichmentPlan>(stored));
        Assert.Equal(ipa, restored!.Input.Phonetic);
        f.Handler.Respond = (_, _) => Task.FromResult(relay ? Audio() : Native());
        var speech = await f.Client.GenerateAsync(result with { Plan = restored }, Ct);
        Assert.Equal(PronunciationSpeechOutcome.Ready, speech.Outcome);
        var body = JsonNode.Parse(Assert.Single(f.Handler.Bodies))!;
        Assert.Equal(text, body[relay ? "input" : "text"]!.GetValue<string>());
        Assert.False((relay ? body["metadata"]! : body).AsObject().ContainsKey("pronunciation_dict"));
        var changed = restored with { Content = restored.Content with { SpokenText = "different words" } };
        Assert.Equal(PronunciationSpeechOutcome.InvalidPlan, (await f.Client.GenerateAsync(result with { Plan = changed }, Ct)).Outcome);
        Assert.Single(f.Handler.Bodies);
    }

    [Theory]
    [InlineData("record", "ˈrekɔːd", true)]
    [InlineData("panorama", "pænəˈrɑːmə", false)]
    [InlineData("London", "ˈlʌndən", true)]
    [InlineData("lead", null, false)]
    public async Task TurboKeepsSensitiveTargetsUnderPlannerControl(string text, string? ipa, bool reviewed)
    {
        using var f = new Fixture(true);
        await f.Publish(new() { ["Enrichment:Tts:Model"] = "speech-2.8-turbo" });
        var item = OpenAiPreparationClient.BatchItem("call", DefaultRequest(text, ipa, reviewed), f.Runtime.Current);
        var proposal = JsonNode.Parse(item!.Prompt)!;
        Assert.Equal("ipa", proposal["speech"]!["requiredControl"]!.GetValue<string>());
        Assert.Equal(ipa, proposal["requiredPhonetic"]?.GetValue<string>());
        Assert.Equal("adj.", proposal["meanings"]![0]!["partOfSpeech"]!.GetValue<string>());
        Assert.Null(item.Validate(NaturalAnswer(text, "word", null)).Plan);
    }

    private static string NaturalAnswer(string text, string kind, string? candidate) => JsonSerializer.Serialize(new
    {
        certain = true,
        entryKind = kind,
        classificationBasis = "Ordinary English.",
        spokenText = text,
        pronunciationHint = (string?)null,
        requiredPhonetic = (string?)null,
        phonetic = candidate,
        partsOfSpeech = Array.Empty<object>(),
        pronunciationControl = "natural",
        speechPhonetic = (string?)null
    });

    [Fact]
    public async Task TurboRequiresExactPlaceholderExpansionAndKeepsCatalogCandidates()
    {
        using var f = new Fixture(true);
        await f.Publish(new() { ["Enrichment:Tts:Model"] = "speech-2.8-turbo" });
        var phrase = DefaultRequest("give (sb.) sth.", null, false);
        var item = OpenAiPreparationClient.BatchItem("call", phrase, f.Runtime.Current)!;
        Assert.Contains("natural", item.Prompt);
        Assert.Null(item.Validate(NaturalAnswer("give something somebody", "phrase", null)).Plan);
        Assert.Null(item.Validate(NaturalAnswer("give sb. sth.", "phrase", null)).Plan);
        var ipa = JsonNode.Parse(NaturalAnswer("give something somebody", "phrase", null))!;
        ipa["pronunciationControl"] = "ipa";
        ipa["pronunciationHint"] = "ɡɪv ˈsʌmθɪŋ ˈsʌmbədi";
        ipa["speechPhonetic"] = "ɡɪv ˈsʌmθɪŋ ˈsʌmbədi";
        Assert.Null(item.Validate(ipa.ToJsonString()).Plan);
        ipa["spokenText"] = "give somebody something";
        ipa["pronunciationHint"] = "ɡɪv ˈsʌmbədi ˈsʌmθɪŋ";
        ipa["speechPhonetic"] = "ɡɪv ˈsʌmbədi ˈsʌmθɪŋ";
        Assert.Equal(PronunciationControl.Ipa, item.Validate(ipa.ToJsonString()).Plan!.Control);
        Assert.Null(item.Validate(NaturalAnswer("give somebody something", "word", "ɡɪv")).Plan);
        var result = item.Validate(NaturalAnswer("give somebody something", "phrase", null));
        Assert.Equal(PronunciationSpeechOutcome.Ready, (await f.Client.GenerateAsync(result, Ct)).Outcome);
        Assert.DoesNotContain("pronunciation_dict", Assert.Single(f.Handler.Bodies));
        var missing = DefaultRequest("panorama", null, false);
        var fields = OpenAiPreparationClient.BatchItem("fields", missing, f.Runtime.Current)!;
        Assert.Null(fields.Validate(NaturalAnswer("panorama", "word", "<laughs>")).Plan);
        var plan = fields.Validate(NaturalAnswer("panorama", "word", "pænəˈrɑːmə")).Plan!;
        Assert.Equal("pænəˈrɑːmə", plan.Content.Phonetic);
        Assert.Null(plan.SpeechPhonetic);
    }
}
