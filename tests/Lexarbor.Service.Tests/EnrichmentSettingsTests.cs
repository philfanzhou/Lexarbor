using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Repositories;
using Lexarbor.Host;
using Lexarbor.Host.Configuration;
using Lexarbor.Host.Integration;
using Lexarbor.Service.Tests.TestInfrastructure;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using OpenTelemetry.Trace;

namespace Lexarbor.Service.Tests;

public sealed partial class EnrichmentSettingsTests : IDisposable
{
    private const string Url = EnrichmentSettingsEndpoints.Path;
    private const string Secret = "synthetic-enrichment-key-marker";
    private readonly string _root = VocabularyWebApplicationFactory.CreateGateSafeDirectory("enrichment-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string FilePath => Path.Combine(_root, "data", "appsettings.json");
    public EnrichmentSettingsTests() => File.WriteAllText(Path.Combine(_root, "appsettings.json"), "{\"Unknown\":{\"keep\":42},\"Audio\":{\"SecretKey\":\"synthetic-existing-s3-key\"}}");
    private VocabularyWebApplicationFactory Factory(Dictionary<string, string?>? config = null) => new("Testing", true, legacyFileStore: true, contentRootPath: _root, extraConfiguration: config);
    private static HttpClient Admin(VocabularyWebApplicationFactory factory)
    {
        var client = factory.CreateClient(); client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken("admin")); return client;
    }
    private static async Task<JsonNode> Read(HttpClient client)
    {
        using var response = await client.GetAsync(Url, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        var text = await response.Content.ReadAsStringAsync(Ct); Assert.DoesNotContain(Secret, text); Assert.DoesNotContain("Digest", text); Assert.DoesNotContain("EnrichmentConfigurationVersions", text);
        var body = JsonNode.Parse(text)!; Assert.Equal(response.Headers.ETag!.ToString(), body["revision"]!.GetValue<string>()); return body;
    }
    private static async Task<HttpResponseMessage> Put(HttpClient client, string? revision, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (revision is not null) request.Headers.TryAddWithoutValidation("If-Match", revision);
        var response = await client.SendAsync(request, Ct);
        Assert.DoesNotContain(Secret, await response.Content.ReadAsStringAsync(Ct)); return response;
    }
    private static string Revision(JsonNode body) => body["revision"]!.GetValue<string>();
    private static EnrichmentConfigurationSnapshot Snapshot(VocabularyWebApplicationFactory factory) => factory.Services.GetRequiredService<EnrichmentRuntimeConfiguration>().Current;

    [Fact]
    public async Task NewApiSettingsRequireExplicitCredentialsAndSurviveRestart()
    {
        var store = new PersistentConfigurationFileStore(_root);
        var config = new ConfigurationBuilder().SetBasePath(_root).AddJsonFile("data/appsettings.json", optional: true).Build();
        using var lifetime = config as IDisposable;
        var runtime = new EnrichmentRuntimeConfiguration(config, store);
        var coordinator = new PersistentConfigurationCoordinator(config, store);
        async Task<ConfigurationSaveStatus> Save(JsonElement patch)
        {
            var changes = new Dictionary<string, JsonNode?>();
            Assert.True(EnrichmentSettingsEndpoints.ReadChanges(patch, "", changes, []));
            return (await coordinator.SaveAsync((await coordinator.ReadAsync(Ct)).Revision, changes, runtime.PrepareAsync, Ct)).Status;
        }
        var original = JsonSerializer.SerializeToElement(new
        {
            enrichment = new
            {
                tts = new
                {
                    endpoint = "https://api.minimax.io/v1",
                    apiKey = new { action = "replace", value = Secret }
                }
            }
        });
        Assert.Equal(ConfigurationSaveStatus.Success, await Save(original));
        const string relay = "MiniMaxViaNewAPI";
        const string endpoint = "https://relay.example.test/v1";
        var unsafeChange = JsonSerializer.SerializeToElement(new { enrichment = new { tts = new { adapter = relay, endpoint } } });
        Assert.Equal(ConfigurationSaveStatus.InvalidCandidate, await Save(unsafeChange));
        Assert.Equal("MiniMaxNative", runtime.Current.Enrichment.Provider);
        var apiKey = new { action = "replace", value = "synthetic-relay-only" };
        var patch = JsonSerializer.SerializeToElement(new
        {
            enrichment = new
            {
                tts = new { adapter = relay, endpoint, apiKey },
                text = new { provider = relay, endpoint, apiKey, model = "MiniMax-M4" }
            },
            tasks = new { preparation = new { model = "MiniMax-M3.1-Flash" } }
        });
        Assert.Equal(ConfigurationSaveStatus.Success, await Save(patch));
        config.Reload();
        var restarted = new EnrichmentRuntimeConfiguration(config, store).Current;
        Assert.Equal(relay, restarted.Enrichment.Provider);
        Assert.Equal(relay, restarted.Enrichment.Text.Provider);
        Assert.Equal(runtime.Current.TextVersion, restarted.TextVersion);
        Assert.Equal(runtime.Current.UkTtsVersion, restarted.UkTtsVersion);
        var flash = JsonNode.Parse(EnrichmentTextRequest.Body(restarted.Enrichment.Text, "fixture", "{}", 300))!;
        Assert.Equal("low", flash["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(4096, flash["max_completion_tokens"]!.GetValue<int>());
        var m4 = JsonNode.Parse(EnrichmentTextRequest.Body(restarted.Enrichment.Expansion, "fixture", "{}", 6144))!;
        Assert.Null(m4["reasoning_effort"]);
        Assert.Null(m4["max_completion_tokens"]);
        var response = EnrichmentSettingsEndpoints.Body(await coordinator.ReadAsync(Ct), restarted);
        Assert.Equal(relay, response["enrichment"]!["tts"]!["adapter"]!.GetValue<string>());
        Assert.DoesNotContain(apiKey.value, response.ToJsonString());
        var legacyOverride = new ConfigurationBuilder().SetBasePath(_root).AddJsonFile("data/appsettings.json")
            .AddCommandLine(["--Enrichment:Tts:Provider=MiniMaxNative"]).Build();
        using var overrideLifetime = legacyOverride as IDisposable;
        Assert.Equal(relay, new EnrichmentRuntimeConfiguration(legacyOverride, store).Current.Enrichment.Provider);
    }

    [Theory]
    [InlineData("http://relay.example.test/v1")]
    [InlineData("http://169.254.169.254/v1")]
    [InlineData("https://relay.example.test/v1?token=fixture")]
    [InlineData("https://relay.example.test/v2")]
    public void NewApiInvalidEndpointRejectedBeforeDispatch(string endpoint)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Models:Speech:Provider"] = "MiniMaxViaNewAPI",
            ["Models:Speech:Endpoint"] = endpoint
        }).Build();
        using var lifetime = config as IDisposable;
        Assert.Throws<InvalidOperationException>(() => new EnrichmentRuntimeConfiguration(config, new PersistentConfigurationFileStore(_root)));
    }

    [Fact]
    public async Task ExpansionDefaultsOffAndItsLiveSwitchSurvivesRestart()
    {
        var store = new PersistentConfigurationFileStore(_root);
        var config = new ConfigurationBuilder().SetBasePath(_root).AddJsonFile("data/appsettings.json", optional: true)
            .AddCommandLine(["--Models:Reasoning:Endpoint=https://example.test/v1", "--Models:Reasoning:Model=shared",
                "--Models:Reasoning:ApiKey=" + Secret]).Build();
        using var lifetime = config as IDisposable;
        var coordinator = new PersistentConfigurationCoordinator(config, store);
        var runtime = new EnrichmentRuntimeConfiguration(config, store);
        await runtime.InitializeAsync(coordinator, Ct);
        Assert.True(runtime.Current.CanPrepare);
        Assert.False(runtime.Current.CanExpand);
        var version = runtime.Current.ExpansionVersion;
        foreach (var enabled in new[] { true, false })
        {
            var changes = new Dictionary<string, JsonNode?>();
            var request = JsonSerializer.SerializeToElement(new { enrichment = new { expansionEnabled = enabled } });
            Assert.True(EnrichmentSettingsEndpoints.ReadChanges(request, "", changes, []));
            var result = await coordinator.SaveAsync((await coordinator.ReadAsync(Ct)).Revision, changes, runtime.PrepareAsync, Ct);
            Assert.Equal(ConfigurationSaveStatus.Success, result.Status);
            Assert.Equal(enabled, runtime.Current.CanExpand);
            Assert.True(runtime.Current.CanPrepare);
            Assert.Equal(version, runtime.Current.ExpansionVersion);
            config.Reload();
            Assert.Equal(enabled, new EnrichmentRuntimeConfiguration(config, store).Current.CanExpand);
        }
    }

    [Fact]
    public async Task TaskModelSettingsPublishIndependentlyAndSurviveRestart()
    {
        var store = new PersistentConfigurationFileStore(_root);
        var config = new ConfigurationBuilder().SetBasePath(_root)
            .AddJsonFile("data/appsettings.json", optional: true)
            .AddCommandLine(["--Models:Reasoning:Model=shared"]).Build();
        using var lifetime = config as IDisposable;
        var runtime = new EnrichmentRuntimeConfiguration(config, store);
        var coordinator = new PersistentConfigurationCoordinator(config, store);
        var changes = new Dictionary<string, JsonNode?>();
        var input = JsonSerializer.SerializeToElement(new
        {
            tasks = new
            {
                preparation = new { effort = "medium" },
                expansion = new { model = "expand", effort = "low" },
                automaticReview = new { model = "automatic" },
                manualReview = new { effort = "high" },
                photo = new { model = "vision", effort = "provider" }
            }
        });
        Assert.True(EnrichmentSettingsEndpoints.ReadChanges(input, "", changes, []));
        Assert.False(EnrichmentSettingsEndpoints.ReadChanges(JsonSerializer.SerializeToElement(
            new { tasks = new { preparation = new { effort = "invalid" } } }), "", new(), []));
        var revision = (await coordinator.ReadAsync(Ct)).Revision;
        var result = await coordinator.SaveAsync(revision, changes, runtime.PrepareAsync, Ct);
        Assert.Equal(ConfigurationSaveStatus.Success, result.Status);
        void Verify(EnrichmentConfigurationSnapshot snapshot)
        {
            Assert.Equal(("shared", "medium"), (snapshot.Enrichment.Text.Model, snapshot.Enrichment.Text.Effort));
            Assert.Equal(("expand", "low"), (snapshot.Enrichment.Expansion.Model, snapshot.Enrichment.Expansion.Effort));
            Assert.Equal(("automatic", "auto"), (snapshot.ReviewAssistant.Model, snapshot.ReviewAssistant.Effort));
            Assert.Equal(("shared", "high"), (snapshot.Enrichment.ManualReview.Model, snapshot.Enrichment.ManualReview.Effort));
            Assert.Equal(("vision", "provider"), (snapshot.Enrichment.Photo.Model, snapshot.Enrichment.Photo.Effort));
            Assert.NotNull(snapshot.ExpansionVersion);
            Assert.NotEqual(snapshot.TextVersion, snapshot.ExpansionVersion);
        }
        Verify(runtime.Current);
        config.Reload();
        Verify(new EnrichmentRuntimeConfiguration(config, store).Current);
        var before = runtime.Current;
        revision = (await coordinator.ReadAsync(Ct)).Revision;
        result = await coordinator.SaveAsync(revision, new Dictionary<string, JsonNode?> { ["Models:Tasks:Expansion:Model"] = "" }, runtime.PrepareAsync, Ct);
        Assert.Equal(ConfigurationSaveStatus.Success, result.Status);
        Assert.Equal("shared", runtime.Current.Enrichment.Expansion.Model);
        Assert.Equal(before.TextVersion, runtime.Current.TextVersion);
        Assert.Equal(before.ReviewVersion, runtime.Current.ReviewVersion);
        Assert.NotEqual(before.ExpansionVersion, runtime.Current.ExpansionVersion);
    }

    [Theory]
    [InlineData(null, null, 120, 120)]
    [InlineData("30", null, 30, 120)]
    [InlineData(null, "90", 120, 90)]
    public void UsesModelTimeoutDefaultsUnlessIndependentlyOverridden(string? reasoning, string? speech, int textTimeout, int speechTimeout)
    {
        var values = new Dictionary<string, string?>();
        if (reasoning != null) values["Models:Reasoning:TimeoutSeconds"] = reasoning;
        if (speech != null) values["Models:Speech:TimeoutSeconds"] = speech;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        using var lifetime = config as IDisposable;
        var current = new EnrichmentRuntimeConfiguration(config, new PersistentConfigurationFileStore(_root)).Current;
        Assert.Equal(textTimeout, current.Enrichment.Text.TimeoutSeconds);
        Assert.Equal(textTimeout, current.ReviewAssistant.TimeoutSeconds);
        Assert.Equal(speechTimeout, current.Enrichment.Tts.TimeoutSeconds);
    }

    [Theory]
    [InlineData("shared", true)]
    [InlineData("different", false)]
    public void LegacyAndCurrentApiNamesAcceptOnlyConsistentUpdates(string legacyModel, bool expected)
    {
        var json = JsonSerializer.SerializeToElement(new
        {
            enrichment = new { text = new { model = "shared" } },
            reviewAssistant = new { model = legacyModel }
        });
        var changes = new Dictionary<string, JsonNode?>();
        Assert.Equal(expected, EnrichmentSettingsEndpoints.ReadChanges(json, "", changes, []));
        Assert.Single(changes);
        Assert.Equal("shared", changes["Enrichment:Text:Model"]!.GetValue<string>());
    }

    [Fact]
    public async Task LegacyDeploymentCredentialStaysLockedUnderSharedSettings()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MeaningSubmissions:Ai:Endpoint"] = "https://review.example.test/v1",
            ["MeaningSubmissions:Ai:Model"] = "legacy"
        }).AddCommandLine(["--MeaningSubmissions:Ai:ApiKey=synthetic-override"]).Build();
        using var lifetime = configuration as IDisposable;
        var store = new PersistentConfigurationFileStore(_root);
        var coordinator = new PersistentConfigurationCoordinator(configuration, store);
        var runtime = new EnrichmentRuntimeConfiguration(configuration, store);
        var read = await coordinator.ReadAsync(Ct);
        Assert.False(read.Sources["Enrichment:Text:ApiKey"].Editable);
        Assert.Equal(ConfigurationValueSource.CommandLine, read.Sources["Enrichment:Text:ApiKey"].Source);
        var result = await coordinator.SaveAsync(read.Revision, new Dictionary<string, JsonNode?>
        {
            ["Enrichment:Text:ApiKey"] = ""
        }, runtime.PrepareAsync, Ct);
        Assert.Equal(ConfigurationSaveStatus.Overridden, result.Status);
        Assert.Null(store.Read().Document);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedModelSaveAndClearSurviveRestartWithOldReviewSettings(bool bothConfigured)
    {
        var oldConnection = new { Endpoint = "https://review.example.test/v1", Model = "legacy", ApiKey = "synthetic-review-fixture" };
        var file = new JsonObject { ["MeaningSubmissions"] = new JsonObject { ["Ai"] = JsonSerializer.SerializeToNode(oldConnection) } };
        if (bothConfigured)
            file["Enrichment"] = new JsonObject
            {
                ["Text"] = new JsonObject
                { ["Endpoint"] = "https://text.example.test/v1", ["Model"] = "shared", ["ApiKey"] = "synthetic-text-fixture" }
            };
        file["Enrichment:Tts"] = new JsonObject
        {
            ["Endpoint"] = "https://api.minimax.io/v1",
            ["ApiKey"] = "synthetic-speech",
            ["Provider"] = "MiniMaxNative",
            ["Uk"] = new JsonObject { ["Voice"] = "retained", ["Speed"] = 1 }
        };
        file["Enrichment:FieldsEnabled"] = false;
        file["AdminAuthentication:Oidc:ClientId"] = "retired";
        file["AdminAuthentication"] = new JsonObject
        {
            ["Oidc"] = new JsonObject { ["ClientSecret"] = "synthetic-retired" },
            ["OidcCode"] = new JsonObject { ["ClientId"] = "current" }
        };
        file["VocabularyPhotoImport"] = new JsonObject { ["enabled"] = false, ["ApiKey"] = "synthetic-removed", ["Other"] = 42 };
        file["MeaningSubmissions"]!["Ai"]!["AutoReviewEnabled"] = true;
        if (!bothConfigured)
        {
            file["Enrichment:Text:Model"] = "unfinished";
            file["Enrichment:Text:TimeoutSeconds"] = 90;
        }
        var store = new PersistentConfigurationFileStore(_root);
        await store.CommitBytesAsync(JsonSerializer.SerializeToUtf8Bytes(file, new JsonSerializerOptions { WriteIndented = true }), Ct);
        var configuration = new ConfigurationBuilder().SetBasePath(_root).AddJsonFile("data/appsettings.json").Build();
        using var lifetime = configuration as IDisposable;
        var runtime = new EnrichmentRuntimeConfiguration(configuration, store);
        var coordinator = new PersistentConfigurationCoordinator(configuration, store);
        var initial = runtime.Current;
        Assert.Equal(bothConfigured ? "shared" : "legacy", initial.ReviewAssistant.Model);
        Assert.True(initial.ReviewAssistant.ApiKey == initial.Enrichment.Text.ApiKey);
        var revision = (await coordinator.ReadAsync(Ct)).Revision;
        var migration = await coordinator.SaveAsync(revision, new Dictionary<string, JsonNode?> { ["Enrichment:Concurrency"] = 2 }, runtime.PrepareAsync, Ct);
        Assert.Equal(ConfigurationSaveStatus.Success, migration.Status);
        var disk = store.Read().Document!;
        Assert.Equal(initial.Enrichment.Text.Model, disk["Models"]!["Reasoning"]!["Model"]!.GetValue<string>());
        Assert.True(initial.Enrichment.Text.ApiKey == disk["Models"]!["Reasoning"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("retained", disk["Models"]!["Speech"]!["Uk"]!["Voice"]!.GetValue<string>());
        Assert.Null(disk["Models"]!["Speech"]!["Provider"]);
        Assert.Null(disk["Enrichment:Tts"]);
        Assert.Null(disk["Enrichment"]!["Text"]);
        Assert.Null(disk["Enrichment:FieldsEnabled"]);
        Assert.Null(disk["AdminAuthentication:Oidc:ClientId"]);
        Assert.Single(disk["AdminAuthentication"]!.AsObject());
        Assert.Equal("current", disk["AdminAuthentication"]!["OidcCode"]!["ClientId"]!.GetValue<string>());
        Assert.Single(disk["MeaningSubmissions"]!["Ai"]!.AsObject());
        Assert.True(disk["MeaningSubmissions"]!["Ai"]!["AutoReviewEnabled"]!.GetValue<bool>());
        Assert.Single(disk["VocabularyPhotoImport"]!.AsObject());
        Assert.Equal(42, disk["VocabularyPhotoImport"]!["Other"]!.GetValue<int>());
        revision = migration.Revision!;
        var changes = new Dictionary<string, JsonNode?>
        {
            ["Enrichment:Text:Endpoint"] = "",
            ["Enrichment:Text:Model"] = "",
            ["Enrichment:Text:ApiKey"] = ""
        };
        var saved = await coordinator.SaveAsync(revision, changes, runtime.PrepareAsync, Ct);
        Assert.Equal(ConfigurationSaveStatus.Success, saved.Status);
        Assert.False(runtime.Current.ReviewAssistant.IsEnabled);
        configuration.Reload();
        var restarted = new EnrichmentRuntimeConfiguration(configuration, store);
        Assert.False(restarted.Current.ReviewAssistant.IsEnabled);
        Assert.False(restarted.Current.Enrichment.Text.Configured);
    }

    [Fact]
    public async Task AutomaticReviewFlag_DefaultOff_SharedRevision_PersistsAcrossRestart_AndEnvironmentIsReadOnly()
    {
        using (var factory = Factory())
        using (var client = Admin(factory))
        {
            var initial = await Read(client);
            Assert.False(initial["reviewAssistant"]!["autoReviewEnabled"]!.GetValue<bool>());
            Assert.False(Snapshot(factory).ReviewAssistant.AutoReviewEnabled);
            using var saved = await Put(client, Revision(initial), """{"reviewAssistant":{"autoReviewEnabled":true}}""");
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.True(Snapshot(factory).ReviewAssistant.AutoReviewEnabled);
            Assert.False(Snapshot(factory).ReviewAssistant.IsEnabled);
            Assert.False(Snapshot(factory).Enrichment.FieldsEnabled);
            Assert.True(JsonNode.Parse(File.ReadAllText(FilePath))!["MeaningSubmissions"]!["Ai"]!["AutoReviewEnabled"]!.GetValue<bool>());
            using var page = await client.GetAsync("/admin/meaning-submissions", Ct);
            var body = JsonNode.Parse(await page.Content.ReadAsStringAsync(Ct))!["data"]!;
            Assert.True(body["automaticReview"]!["enabled"]!.GetValue<bool>());
            Assert.True(body["automaticReview"]!["paused"]!.GetValue<bool>());
            Assert.DoesNotContain(Secret, body.ToJsonString());
        }
        using (var restarted = Factory())
        using (var client = Admin(restarted))
            Assert.True((await Read(client))["reviewAssistant"]!["autoReviewEnabled"]!.GetValue<bool>());
        using var baseOverride = Factory();
        using var overridden = baseOverride.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.Add(new AutomaticReviewOverrideSource())));
        using var admin = overridden.CreateHttpsClient(); admin.DefaultRequestHeaders.Authorization = new("Bearer", baseOverride.CreateToken("admin"));
        var state = await Read(admin);
        Assert.False(state["fields"]!["reviewAssistant.autoReviewEnabled"]!["editable"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Conflict, (await Put(admin, Revision(state), """{"reviewAssistant":{"autoReviewEnabled":true}}""")).StatusCode);
    }

    [Fact]
    public async Task Defaults_GetDoesNotCreateFile_AndAudioOnlyRequiresPreparationAndEachLocale()
    {
        using var factory = Factory(); using var client = Admin(factory);
        var initial = await Read(client); var original = Snapshot(factory);
        Assert.False(File.Exists(FilePath)); Assert.False(original.ConfigurationReady); Assert.False(original.CanPrepare);
        Assert.False(initial["enrichment"]!["fieldsEnabled"]!.GetValue<bool>());
        Assert.Equal("MiniMaxNative", original.Enrichment.Provider); Assert.Equal("speech-2.8-hd", original.Enrichment.Tts.Model);
        Assert.Null(original.Enrichment.Uk.Speed); Assert.Equal("", original.Enrichment.Us.Voice);
        var runtime = factory.Services.GetRequiredService<EnrichmentRuntimeConfiguration>();
        var changed = runtime.WaitForChangeAsync(original, Ct);
        using var saved = await Put(client, Revision(initial), """{"enrichment":{"audioEnabled":true,"tts":{"endpoint":"https://tts.example.test/v1","apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"},"uk":{"voice":"uk-fixture","speed":1}}}}""");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var audioOnly = await changed; Assert.True(audioOnly.ConfigurationReady); Assert.False(audioOnly.CanPrepare); Assert.False(audioOnly.HasTtsConfiguration("uk"));
        var state = await Read(client);
        using var prepared = await Put(client, Revision(state), """{"enrichment":{"text":{"endpoint":"https://text.example.test/v1","model":"planner-fixture","apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}}}}""");
        Assert.Equal(HttpStatusCode.OK, prepared.StatusCode);
        var current = Snapshot(factory); Assert.True(current.CanPrepare); Assert.True(current.HasTtsConfiguration("uk")); Assert.False(current.HasTtsConfiguration("us"));
        Assert.True(current.Enrichment.FieldsEnabled); Assert.False(original.Enrichment.AudioEnabled);
        var file = JsonNode.Parse(File.ReadAllText(FilePath))!;
        Assert.Equal(42, file["Unknown"]!["keep"]!.GetValue<int>()); Assert.Equal("synthetic-existing-s3-key", file["Audio"]!["SecretKey"]!.GetValue<string>());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
    }

    [Fact]
    public async Task Versions_OnlyRelevantStepOrLocaleChanges_AndSurviveRestart()
    {
        string? text; string? uk; string? us; string? service; string etag;
        using (var factory = Factory())
        using (var client = Admin(factory))
        {
            var state = await Read(client);
            Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"concurrency":2}}""")).StatusCode);
            var first = Snapshot(factory); Assert.True(first.ConfigurationReady);
            foreach (var version in new[] { first.TextVersion, first.UkTtsVersion, first.UsTtsVersion, first.TtsServiceVersion }) Assert.True(Guid.TryParseExact(version, "N", out _));
            foreach (var patch in new[] { """{"reviewAssistant":{"autoReviewEnabled":true}}""", """{"enrichment":{"fieldsEnabled":true,"audioEnabled":true,"failureBudget":7,"scanIntervalSeconds":12,"concurrency":3}}""" })
            {
                state = await Read(client); Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), patch)).StatusCode);
                Assert.Equal(first.TextVersion, Snapshot(factory).TextVersion); Assert.Equal(first.UkTtsVersion, Snapshot(factory).UkTtsVersion); Assert.Equal(first.UsTtsVersion, Snapshot(factory).UsTtsVersion);
                Assert.Equal(first.TtsServiceVersion, Snapshot(factory).TtsServiceVersion);
            }
            state = await Read(client); Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"text":{"model":"new-plan"}}}""")).StatusCode);
            var second = Snapshot(factory); Assert.Equal("new-plan", second.ReviewAssistant.Model); Assert.NotEqual(first.ReviewVersion, second.ReviewVersion);
            Assert.NotEqual(first.TextVersion, second.TextVersion); Assert.Equal(first.UkTtsVersion, second.UkTtsVersion);
            state = await Read(client); Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"tts":{"uk":{"voice":"uk-only"}}}}""")).StatusCode);
            var third = Snapshot(factory); Assert.NotEqual(second.UkTtsVersion, third.UkTtsVersion); Assert.Equal(second.UsTtsVersion, third.UsTtsVersion);
            Assert.Equal(first.TtsServiceVersion, third.TtsServiceVersion);
            state = await Read(client); Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"tts":{"apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}}}}""")).StatusCode);
            var fourth = Snapshot(factory); Assert.NotEqual(third.UkTtsVersion, fourth.UkTtsVersion); Assert.NotEqual(third.UsTtsVersion, fourth.UsTtsVersion); Assert.Equal(third.TextVersion, fourth.TextVersion);
            Assert.NotEqual(third.TtsServiceVersion, fourth.TtsServiceVersion);
            state = await Read(client); Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"tts":{"apiKey":{"action":"keep"}}}}""")).StatusCode);
            Assert.Equal(fourth.UkTtsVersion, Snapshot(factory).UkTtsVersion);
            text = fourth.TextVersion; uk = fourth.UkTtsVersion; us = fourth.UsTtsVersion; service = fourth.TtsServiceVersion; etag = Revision(await Read(client));
        }
        using var restarted = Factory(); using var restartedClient = Admin(restarted);
        var restored = SnapshotAfterStart(restarted, restartedClient);
        Assert.Equal(text, restored.TextVersion); Assert.Equal(uk, restored.UkTtsVersion); Assert.Equal(us, restored.UsTtsVersion);
        Assert.Equal(service, restored.TtsServiceVersion);
        Assert.NotEqual(etag, Revision(await Read(restartedClient)));
    }
    private static EnrichmentConfigurationSnapshot SnapshotAfterStart(VocabularyWebApplicationFactory factory, HttpClient _) => Snapshot(factory);

    [Theory]
    [InlineData(null, 401)]
    [InlineData("user", 403)]
    [InlineData("submission", 403)]
    [InlineData("admin", 200)]
    public async Task BothMethods_RequireAdmin(string? role, int status)
    {
        using var factory = Factory(); using var client = factory.CreateClient();
        if (role is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken(role));
        using var get = await client.GetAsync(Url, Ct); Assert.Equal((HttpStatusCode)status, get.StatusCode);
        var revision = (await factory.Services.GetRequiredService<PersistentConfigurationCoordinator>().ReadAsync(Ct)).Revision;
        Assert.Equal((HttpStatusCode)status, (await Put(client, revision, """{"enrichment":{"audioEnabled":false}}""")).StatusCode);
    }
    [Fact]
    public async Task CookieCsrfAndBearerPriority_ArePreserved()
    {
        using var factory = Factory(); using var client = factory.CreateClient(); client.DefaultRequestHeaders.Add("Cookie", factory.CreateSessionCookie());
        var state = await Read(client);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Put(client, Revision(state), """{"enrichment":{"audioEnabled":false}}""")).StatusCode);
        AdminTestAntiforgery.Attach(client, factory);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"audioEnabled":false}}""")).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "invalid-synthetic-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Url, Ct)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.CreateToken("admin")); client.DefaultRequestHeaders.Remove("X-SignaCore-CSRF");
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"enrichment":{"audioEnabled":false}}""")).StatusCode);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"enrichment\":{\"skipPreparation\":true}}")]
    [InlineData("{\"enrichment\":{\"tts\":{\"provider\":\"Unknown\"}}}")]
    [InlineData("{\"enrichment\":{\"concurrency\":0}}")]
    [InlineData("{\"enrichment\":{\"concurrency\":1,\"concurrency\":2}}")]
    [InlineData("{\"reviewAssistant\":{\"apiKey\":\"synthetic-enrichment-key-marker\"}}")]
    [InlineData("{\"reviewAssistant\":{\"apiKey\":{\"action\":\"keep\",\"value\":\"synthetic-enrichment-key-marker\"}}}")]
    [InlineData("{\"enrichment\":{\"text\":{\"endpoint\":\"https://user:password@example.test\"}}}")]
    public async Task InvalidInputs_DoNotWriteOrPublish(string json)
    {
        using var factory = Factory(); using var client = Admin(factory); var current = Snapshot(factory);
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(client, Revision(await Read(client)), json)).StatusCode);
        Assert.Same(current, Snapshot(factory)); Assert.False(File.Exists(FilePath));
    }

    public static IEnumerable<object[]> DuplicateSettingRequests()
    {
        var scalarRequests = new[]
        {
            """{"enrichment":{"audioEnabled":true},"enrichment.audioEnabled":false}""",
            """{"enrichment.audioEnabled":false,"enrichment":{"audioEnabled":true}}""",
            """{"enrichment":{"text":{"model":"first"},"text.model":"second"}}""",
            """{"reviewAssistant":{"model":"first"},"reviewAssistant.model":"second"}"""
        };
        var actions = new[] { """{"action":"keep"}""", """{"action":"clear"}""", """{"action":"replace","value":"synthetic-enrichment-key-marker"}""" };
        foreach (var existingFile in new[] { false, true })
        {
            foreach (var json in scalarRequests) yield return [json, existingFile];
            foreach (var (name, prefix, suffix) in new[]
            {
                ("reviewAssistant.apiKey", """{"reviewAssistant":{"apiKey": """, "}}"),
                ("enrichment.text.apiKey", """{"enrichment":{"text":{"apiKey": """, "}}}"),
                ("enrichment.tts.apiKey", """{"enrichment":{"tts":{"apiKey": """, "}}}")
            })
                foreach (var first in actions)
                    foreach (var second in actions)
                    {
                        var nested = prefix + first + suffix;
                        yield return [nested[..^1] + ",\"" + name + "\":" + second + "}", existingFile];
                    }
        }
    }

    [Theory]
    [MemberData(nameof(DuplicateSettingRequests))]
    public async Task DuplicateSettingsAcrossNestedAndDottedNames_DoNotWriteOrPublish(string json, bool existingFile)
    {
        using var factory = Factory(); using var client = Admin(factory);
        if (existingFile)
        {
            using var saved = await Put(client, Revision(await Read(client)), """{"reviewAssistant":{"apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}},"enrichment":{"text":{"apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}},"tts":{"apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}}}}""");
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }
        var state = await Read(client); var current = Snapshot(factory);
        var bytes = existingFile ? await File.ReadAllBytesAsync(FilePath, Ct) : null;
        using var response = await Put(client, Revision(state), json);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid enrichment settings.", (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("message").GetString());
        Assert.Same(current, Snapshot(factory));
        Assert.Equal(state.ToJsonString(), (await Read(client)).ToJsonString());
        if (existingFile) Assert.Equal(bytes, await File.ReadAllBytesAsync(FilePath, Ct));
        else Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task RevisionBoundsAndCrossModuleConcurrency_KeepOneCommit()
    {
        using var factory = Factory(); using var client = Admin(factory); var state = await Read(client);
        Assert.Equal((HttpStatusCode)428, (await Put(client, null, """{"enrichment":{"concurrency":2}}""")).StatusCode);
        foreach (var revision in new[] { "*", "W/" + Revision(state), Revision(state) + ", " + Revision(state) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Put(client, revision, """{"enrichment":{"concurrency":2}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Put(client, Revision(state), new string(' ', 17000))).StatusCode);
        using var other = new HttpRequestMessage(HttpMethod.Put, "/admin/system/settings/rate-limits") { Content = JsonContent.Create(new { adminLoginEnabled = true }) };
        other.Headers.TryAddWithoutValidation("If-Match", Revision(state));
        var results = await Task.WhenAll(Put(client, Revision(state), """{"enrichment":{"concurrency":2}}"""), client.SendAsync(other, Ct));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK); Assert.Single(results, r => r.StatusCode == HttpStatusCode.PreconditionFailed);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeploymentOverrides_AreReadOnlyAndNeverCopied(bool commandLine)
    {
        using var baseFactory = Factory();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
        { if (commandLine) config.AddCommandLine(["--Enrichment:Text:ApiKey=" + Secret, "--Enrichment:Tts:Uk:Voice=locked"]); else config.Add(new OverrideSource()); }));
        using var client = factory.CreateHttpsClient(); client.DefaultRequestHeaders.Authorization = new("Bearer", baseFactory.CreateToken("admin"));
        var state = await Read(client); Assert.False(state["fields"]!["enrichment.text.apiKey"]!["editable"]!.GetValue<bool>());
        Assert.Equal(commandLine ? "commandLine" : "environment", state["fields"]!["enrichment.text.apiKey"]!["source"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await Put(client, Revision(state), """{"enrichment":{"text":{"apiKey":{"action":"clear"}}}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"enrichment":{"text":{"apiKey":{"action":"keep"}},"concurrency":2}}""")).StatusCode);
        Assert.DoesNotContain(Secret, File.ReadAllText(FilePath)); Assert.True(SnapshotFromServices(factory.Services).ConfigurationReady);
    }
    private static EnrichmentConfigurationSnapshot SnapshotFromServices(IServiceProvider services) => services.GetRequiredService<EnrichmentRuntimeConfiguration>().Current;
    private sealed class AutomaticReviewOverrideSource : IConfigurationSource { public IConfigurationProvider Build(IConfigurationBuilder builder) => new AutomaticReviewOverrideProvider(); }
    private sealed class AutomaticReviewOverrideProvider : EnvironmentVariablesConfigurationProvider
    {
        public override void Load() => Data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["MeaningSubmissions:Ai:AutoReviewEnabled"] = "false" };
    }
    private sealed class OverrideSource : IConfigurationSource { public IConfigurationProvider Build(IConfigurationBuilder builder) => new OverrideProvider(); }
    private sealed class OverrideProvider : EnvironmentVariablesConfigurationProvider
    { public override void Load() => Data = new Dictionary<string, string?> { ["Enrichment:Text:ApiKey"] = Secret, ["Enrichment:Tts:Uk:Voice"] = "locked" }; }

    [Theory]
    [InlineData("write")]
    [InlineData("replace")]
    [InlineData("beforeCommit")]
    [InlineData("afterCommit")]
    public async Task AtomicFailureAndCancellation_KeepFileAndRuntimeInSameGeneration(string phase)
    {
        using var cancellation = new CancellationTokenSource();
        var store = new FaultStore(_root, phase, cancellation);
        var configuration = new ConfigurationBuilder().Build();
        using var configurationLifetime = configuration as IDisposable;
        var coordinator = new PersistentConfigurationCoordinator(configuration, store);
        var runtime = new EnrichmentRuntimeConfiguration(configuration, new(_root)); var initial = runtime.Current;
        var fields = new Dictionary<string, JsonNode?> { ["Enrichment:Text:ApiKey"] = JsonValue.Create(Secret) };
        var revision = (await coordinator.ReadAsync(Ct)).Revision;
        if (phase == "beforeCommit")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.SaveAsync(revision, fields, runtime.PrepareAsync, cancellation.Token));
        else
        {
            var result = await coordinator.SaveAsync((await coordinator.ReadAsync(Ct)).Revision, fields, runtime.PrepareAsync, cancellation.Token);
            Assert.Equal(phase == "afterCommit" ? ConfigurationSaveStatus.Success : ConfigurationSaveStatus.StorageFailure, result.Status);
        }
        if (phase == "afterCommit")
        {
            Assert.NotSame(initial, runtime.Current); Assert.True(runtime.Current.ConfigurationReady);
            var restartConfig = new ConfigurationBuilder().AddJsonFile(FilePath).Build(); using var restartLifetime = restartConfig as IDisposable; var restart = new EnrichmentRuntimeConfiguration(restartConfig, new(_root));
            Assert.Equal(runtime.Current.TextVersion, restart.Current.TextVersion);
        }
        else { Assert.Same(initial, runtime.Current); Assert.False(File.Exists(FilePath)); }
    }
    private sealed class FaultStore(string root, string phase, CancellationTokenSource cancellation) : PersistentConfigurationFileStore(root)
    {
        protected override async Task WriteTemporaryAsync(string path, byte[] bytes, CancellationToken token)
        {
            if (phase == "write") throw new IOException(Secret);
            await base.WriteTemporaryAsync(path, bytes, token); if (phase == "beforeCommit") cancellation.Cancel();
        }
        protected override void Replace(string path, bool overwrite)
        { if (phase == "replace") throw new IOException(Secret); base.Replace(path, overwrite); if (phase == "afterCommit") cancellation.Cancel(); }
    }

    [Fact]
    public async Task ReviewOperations_UsePublishedSnapshot_AndKeepInFlightInputs()
    {
        using var baseFactory = Factory(); var handler = new ReviewHandler();
        using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(OpenAiCompatibleReviewAssistant.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler)));
        using var client = factory.CreateHttpsClient(); client.DefaultRequestHeaders.Authorization = new("Bearer", baseFactory.CreateToken("admin"));
        var state = await Read(client);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(state), """{"reviewAssistant":{"endpoint":"https://review.example.test/v1","model":"first-model","apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}}}""")).StatusCode);
        var assistant = factory.Services.GetRequiredService<IMeaningSubmissionReviewAssistant>(); Assert.True(assistant.IsEnabled);
        var first = assistant.ReviewAsync(new MeaningSubmission { Word = "cat", Meaning = "fixture" }, Ct);
        await handler.Started.Task.WaitAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"reviewAssistant":{"model":"next-model","apiKey":{"action":"replace","value":"synthetic-next-key"}}}""")).StatusCode);
        handler.Release.TrySetResult(); await first;
        await assistant.ReviewAsync(new MeaningSubmission { Word = "dog", Meaning = "fixture" }, Ct);
        Assert.Equal(new[] { "first-model", "next-model" }, handler.Models); Assert.Equal(new[] { Secret, "synthetic-next-key" }, handler.Keys);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"reviewAssistant":{"endpoint":"","apiKey":{"action":"clear"}}}""")).StatusCode);
        Assert.False(assistant.IsEnabled);
        await Assert.ThrowsAsync<AssistantUnavailableException>(() => assistant.ReviewAsync(new MeaningSubmission(), Ct)); Assert.Equal(2, handler.Models.Count);
    }
    private sealed class ReviewHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Models { get; } = []; public List<string> Keys { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!; Models.Add(body["model"]!.GetValue<string>()); Keys.Add(request.Headers.Authorization!.Parameter!);
            if (Models.Count == 1) { Started.TrySetResult(); await Release.Task.WaitAsync(token); }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "{\"verdict\":\"accept\",\"meaning\":\"fixture\"}" } } } }) };
        }
    }
    [Fact]
    public async Task EnrichmentConsumer_RepairWakesAndCapturedOperationKeepsItsInputs()
    {
        using var factory = Factory(); using var client = Admin(factory);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)),
            """{"enrichment":{"audioEnabled":true,"text":{"endpoint":"https://planner.example.test/v1","model":"old-plan","apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}}}}""")).StatusCode);
        var runtime = factory.Services.GetRequiredService<EnrichmentRuntimeConfiguration>(); var old = runtime.Current;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static async Task<(string Model, string Key)> Consume(EnrichmentConfigurationSnapshot snapshot, Task release)
        { await release; return (snapshot.Enrichment.Text.Model, snapshot.Enrichment.Text.ApiKey); }
        var operation = Consume(old, release.Task); var wake = runtime.WaitForChangeAsync(old, Ct);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)),
            """{"enrichment":{"text":{"model":"new-plan","apiKey":{"action":"replace","value":"synthetic-next-key"}}}}""")).StatusCode);
        var updated = await wake; release.TrySetResult();
        Assert.Equal(("old-plan", Secret), await operation);
        Assert.Equal(("new-plan", "synthetic-next-key"), await Consume(updated, Task.CompletedTask));
        Assert.NotEqual(old.TextVersion, updated.TextVersion); Assert.Equal(old.UkTtsVersion, updated.UkTtsVersion);
    }

    [Fact]
    public async Task EnabledStartup_InitializesVersions_AndOverrideChangesOnlyAffectedVersion()
    {
        string? text; string? uk; string? us;
        using (var factory = new VocabularyWebApplicationFactory("Testing", true, legacyFileStore: true, contentRootPath: _root,
            extraConfiguration: new Dictionary<string, string?> { ["Enrichment:Text:Endpoint"] = "https://planner.example.test/v1", ["Enrichment:Text:Model"] = "fixture", ["Enrichment:Text:ApiKey"] = "synthetic-initial-key" }))
        using (var client = Admin(factory))
        {
            var current = Snapshot(factory); Assert.True(current.ConfigurationReady); Assert.True(File.Exists(FilePath));
            text = current.TextVersion; uk = current.UkTtsVersion; us = current.UsTtsVersion;
        }
        var configuration = new ConfigurationBuilder().AddJsonFile(FilePath)
            .AddCommandLine(["--Models:Reasoning:ApiKey=" + Secret]).Build();
        using var lifetime = configuration as IDisposable;
        var runtime = new EnrichmentRuntimeConfiguration(configuration, new(_root));
        Assert.Null(runtime.Current.TextVersion); Assert.Equal(uk, runtime.Current.UkTtsVersion); Assert.Equal(us, runtime.Current.UsTtsVersion);
        var coordinator = new PersistentConfigurationCoordinator(configuration, new(_root));
        await runtime.InitializeAsync(coordinator, Ct);
        Assert.True(runtime.Current.ConfigurationReady); Assert.NotEqual(text, runtime.Current.TextVersion);
        Assert.Equal(uk, runtime.Current.UkTtsVersion); Assert.Equal(us, runtime.Current.UsTtsVersion);
        Assert.DoesNotContain(Secret, File.ReadAllText(FilePath));
        var restartedConfiguration = new ConfigurationBuilder().AddJsonFile(FilePath)
            .AddCommandLine(["--Models:Reasoning:ApiKey=" + Secret]).Build();
        using var restartedLifetime = restartedConfiguration as IDisposable;
        Assert.Equal(runtime.Current.TextVersion, new EnrichmentRuntimeConfiguration(restartedConfiguration, new(_root)).Current.TextVersion);
    }
    [Fact]
    public async Task PrivateMetadata_DeploymentValuesCannotImpersonatePersistedVersions()
    {
        string oldVersion; Dictionary<string, string?> privateValues;
        using (var factory = Factory())
        using (var client = Admin(factory))
        {
            Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"enrichment":{"audioEnabled":true}}""")).StatusCode);
            oldVersion = Snapshot(factory).TextVersion!;
            var persisted = new ConfigurationBuilder().AddJsonFile(FilePath).Build(); using var lifetime = persisted as IDisposable;
            privateValues = persisted.AsEnumerable().Where(x => x.Key.StartsWith("EnrichmentConfigurationVersions", StringComparison.Ordinal)).ToDictionary(x => x.Key, x => x.Value);
        }
        File.Delete(FilePath);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Enrichment:Text:Endpoint"] = "https://planner.example.test/v1", ["Enrichment:Text:Model"] = "fixture", ["Enrichment:Text:ApiKey"] = "synthetic-initial-key" })
            .AddInMemoryCollection(privateValues).Build(); using var configLifetime = configuration as IDisposable;
        var runtime = new EnrichmentRuntimeConfiguration(configuration, new(_root)); Assert.False(runtime.Current.ConfigurationReady);
        await runtime.InitializeAsync(new PersistentConfigurationCoordinator(configuration, new(_root)), Ct);
        Assert.True(runtime.Current.ConfigurationReady); Assert.NotEqual(oldVersion, runtime.Current.TextVersion);
    }

    [Fact]
    public async Task StartupStorageFailure_AndUnreadyVersions_CannotEnableConsumers()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Enrichment:AudioEnabled"] = "true", ["Enrichment:Text:Endpoint"] = "https://example.test/v1", ["Enrichment:Text:Model"] = "fixture", ["Enrichment:Text:ApiKey"] = Secret }).Build();
        using var lifetime = configuration as IDisposable; using var cancellation = new CancellationTokenSource();
        var runtime = new EnrichmentRuntimeConfiguration(configuration, new(_root));
        await runtime.InitializeAsync(new PersistentConfigurationCoordinator(configuration, new FaultStore(_root, "replace", cancellation)), Ct);
        Assert.False(runtime.Current.ConfigurationReady); Assert.False(runtime.Current.CanPrepare); Assert.False(File.Exists(FilePath));
    }
    [Fact]
    public async Task ClearKeepAndDamagedFile_DoNotPublishOrLoseVersions()
    {
        using var factory = Factory(); using var client = Admin(factory);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)),
            """{"enrichment":{"tts":{"apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"},"uk":{"speed":1.0}}}}""")).StatusCode);
        var first = Snapshot(factory);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"enrichment":{"tts":{"uk":{"speed":1}}}}""")).StatusCode);
        Assert.Equal(first.UkTtsVersion, Snapshot(factory).UkTtsVersion);
        Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"enrichment":{"tts":{"apiKey":{"action":"clear"}}}}""")).StatusCode);
        var cleared = Snapshot(factory); Assert.NotEqual(first.UkTtsVersion, cleared.UkTtsVersion); Assert.Equal("", cleared.Enrichment.Tts.ApiKey);
        var bytes = File.ReadAllBytes(FilePath); File.WriteAllText(FilePath, "{broken");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Put(client, Revision(await Read(client)), """{"enrichment":{"concurrency":2}}""")).StatusCode);
        Assert.Same(cleared, Snapshot(factory)); Assert.Equal("{broken", File.ReadAllText(FilePath));
        File.WriteAllBytes(FilePath, bytes);
    }
    [Fact]
    public async Task SettingsLogsAndTelemetry_DoNotExposeCredentialsOrPrivateMetadata()
    {
        var previous = Console.Out; using var console = new StringWriter(); Console.SetOut(TextWriter.Synchronized(console));
        try
        {
            var spans = new CapturedSpans();
            using var baseFactory = Factory(new()
            { ["Telemetry:Otlp:Traces:Enabled"] = "true", ["Telemetry:Otlp:Traces:Endpoint"] = "http://127.0.0.1:9/", ["Telemetry:Otlp:Traces:Protocol"] = "HttpProtobuf" });
            using var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.ConfigureOpenTelemetryTracerProvider((_, tracing) => tracing.AddProcessor(spans))));
            using var client = factory.CreateHttpsClient(); client.DefaultRequestHeaders.Authorization = new("Bearer", baseFactory.CreateToken("admin"));
            Assert.Equal(HttpStatusCode.OK, (await Put(client, Revision(await Read(client)), """{"reviewAssistant":{"apiKey":{"action":"replace","value":"synthetic-enrichment-key-marker"}}}""")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Put(client, Revision(await Read(client)), """{"reviewAssistant":{"apiKey":{"action":"keep","value":"synthetic-enrichment-key-marker"}}}""")).StatusCode);
            var relevant = spans.Activities.Where(a => a.TagObjects.Any(t => t.Key == "url.path" && t.Value?.ToString() == Url)).ToArray(); Assert.NotEmpty(relevant);
            foreach (var activity in relevant)
            {
                Assert.DoesNotContain(Secret, activity.DisplayName);
                foreach (var tag in activity.TagObjects.Concat(activity.Events.SelectMany(e => e.Tags))) Assert.DoesNotContain(Secret, tag.Value?.ToString() ?? "");
            }
            Assert.DoesNotContain(Secret, console.ToString()); Assert.DoesNotContain("EnrichmentConfigurationVersions", console.ToString());
        }
        finally { Console.SetOut(previous); }
    }
    private sealed class CapturedSpans : OpenTelemetry.BaseProcessor<Activity>
    {
        public ConcurrentBag<Activity> Activities { get; } = [];
        public override void OnEnd(Activity activity) => Activities.Add(activity);
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
