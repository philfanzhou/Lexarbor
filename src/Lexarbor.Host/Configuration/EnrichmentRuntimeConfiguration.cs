using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lexarbor.Host.Integration;

namespace Lexarbor.Host.Configuration;

internal enum EnrichmentFieldKind { String, Boolean, Integer, Speed, Decimal, Style, Emotion, TaskModel, TaskEffort, Provider }
internal sealed record EnrichmentConfigurationField(string Name, string Key, EnrichmentFieldKind Kind,
    object? Default, decimal Minimum = 0, decimal Maximum = 0, bool Secret = false)
{
    public bool Valid(JsonNode? value) => Kind switch
    {
        EnrichmentFieldKind.Provider => value is JsonValue provider && provider.TryGetValue<string>(out var adapter) && EnrichmentConfigurationFields.Providers.Contains(adapter, StringComparer.Ordinal),
        EnrichmentFieldKind.TaskEffort => value is JsonValue effort && effort.TryGetValue<string>(out var mode) && EnrichmentConfigurationFields.Efforts.Contains(mode, StringComparer.Ordinal),
        EnrichmentFieldKind.TaskModel => value is JsonValue model && model.TryGetValue<string>(out var name) && name.Length <= 200 && !name.Any(char.IsControl),
        EnrichmentFieldKind.Decimal => value is JsonValue number && number.TryGetValue<decimal>(out var d) && d >= Minimum && d <= Maximum,
        EnrichmentFieldKind.Style => value is JsonValue style && style.TryGetValue<string>(out var description) && description.Length <= 512 && !description.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')),
        EnrichmentFieldKind.Emotion => value is JsonValue emotion && emotion.TryGetValue<string>(out var e) && e is "" or "happy" or "sad" or "angry" or "fearful" or "disgusted" or "surprised" or "calm",
        EnrichmentFieldKind.Speed => value is null || value is JsonValue speed && speed.TryGetValue<decimal>(out var n) && n >= Minimum && n <= Maximum,
        EnrichmentFieldKind.Boolean => value is JsonValue boolean && boolean.TryGetValue<bool>(out _),
        EnrichmentFieldKind.Integer => value is JsonValue integer && integer.TryGetValue<int>(out var n) && n >= Minimum && n <= Maximum,
        _ => value is JsonValue text && text.TryGetValue<string>(out var s) && s.Length <= (Secret ? 4096 : 2048) && (!Secret || !s.Any(char.IsControl))
    };
}

internal static class EnrichmentConfigurationFields
{
    internal static readonly string[] Providers = ["Auto", SpeechProviderCapabilities.NewApi];
    internal static readonly string[] Efforts = ["auto", "provider", "low", "medium", "high", "xhigh", "max"];
    public static readonly IReadOnlyList<EnrichmentConfigurationField> All = Build();
    public static EnrichmentConfigurationField? Find(string key) => All.FirstOrDefault(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
    private static List<EnrichmentConfigurationField> Build()
    {
        var fields = new List<EnrichmentConfigurationField>();
        void Add(string name, string key, EnrichmentFieldKind kind, object? value, decimal min = 0, decimal max = 0, bool secret = false)
            => fields.Add(new(name, key, kind, value, min, max, secret));
        void Client(string name, string key)
        {
            Add(name + ".endpoint", key + ":Endpoint", EnrichmentFieldKind.String, "");
            Add(name + ".model", key + ":Model", EnrichmentFieldKind.String, "");
            Add(name + ".apiKey", key + ":ApiKey", EnrichmentFieldKind.String, "", secret: true);
            Add(name + ".timeoutSeconds", key + ":TimeoutSeconds", EnrichmentFieldKind.Integer, EnrichmentClientSettings.DefaultTimeoutSeconds, 1, 300);
        }
        Add("reviewAssistant.autoReviewEnabled", OpenAiCompatibleReviewAssistant.Section + ":AutoReviewEnabled", EnrichmentFieldKind.Boolean, false);
        Add("enrichment.expansionEnabled", "Enrichment:ExpansionEnabled", EnrichmentFieldKind.Boolean, false);
        Add("enrichment.text.provider", "Enrichment:Text:Provider", EnrichmentFieldKind.Provider, "Auto");
        Client("enrichment.text", "Enrichment:Text");
        foreach (var task in new[] { "Preparation", "Expansion", "AutomaticReview", "ManualReview", "Photo" })
        {
            var prefix = "tasks." + char.ToLowerInvariant(task[0]) + task[1..];
            Add(prefix + ".model", $"Models:Tasks:{task}:Model", EnrichmentFieldKind.TaskModel, "");
            Add(prefix + ".effort", $"Models:Tasks:{task}:Effort", EnrichmentFieldKind.TaskEffort, "auto");
        }
        Add("enrichment.tts.adapter", "Enrichment:Tts:Provider", EnrichmentFieldKind.Provider, "Auto");
        Add("enrichment.tts.endpoint", "Enrichment:Tts:Endpoint", EnrichmentFieldKind.String, "");
        Add("enrichment.tts.model", "Enrichment:Tts:Model", EnrichmentFieldKind.String, "speech-2.8-hd");
        Add("enrichment.tts.apiKey", "Enrichment:Tts:ApiKey", EnrichmentFieldKind.String, "", secret: true);
        Add("enrichment.tts.additionalApiKeys", "Enrichment:Tts:AdditionalApiKeys", EnrichmentFieldKind.String, "", secret: true);
        Add("enrichment.tts.timeoutSeconds", "Enrichment:Tts:TimeoutSeconds", EnrichmentFieldKind.Integer, EnrichmentClientSettings.DefaultTimeoutSeconds, 1, 300);
        foreach (var locale in new[] { "Uk", "Us" })
        {
            var name = "enrichment.tts." + locale.ToLowerInvariant();
            Add(name + ".voice", "Enrichment:Tts:" + locale + ":Voice", EnrichmentFieldKind.String, "");
            Add(name + ".style", "Enrichment:Tts:" + locale + ":Style", EnrichmentFieldKind.Style, "");
            Add(name + ".emotion", "Enrichment:Tts:" + locale + ":Emotion", EnrichmentFieldKind.Emotion, "");
            Add(name + ".pitch", "Enrichment:Tts:" + locale + ":Pitch", EnrichmentFieldKind.Integer, 0, -12, 12);
            Add(name + ".volume", "Enrichment:Tts:" + locale + ":Volume", EnrichmentFieldKind.Decimal, 1m, 0.1m, 10m);
            Add(name + ".speed", "Enrichment:Tts:" + locale + ":Speed", EnrichmentFieldKind.Speed, null, 0.1m, 4m);
        }
        foreach (var setting in new[] {
            ("concurrency", "Concurrency", 1, 1, 8), ("textConcurrency", "TextConcurrency", 1, 1, 2), ("failureBudget", "FailureBudget", 5, 1, 20),
            ("serviceFailureThreshold", "ServiceFailureThreshold", 5, 1, 20),
            ("servicePauseSeconds", "ServicePauseSeconds", 60, 1, 600),
            ("maxServicePauseSeconds", "MaxServicePauseSeconds", 600, 1, 3600),
            ("throttleInitialSeconds", "ThrottleInitialSeconds", 8, 1, 120),
            ("throttleMaxSeconds", "ThrottleMaxSeconds", 120, 1, 3600),
            ("discoveryBatchSize", "DiscoveryBatchSize", 20, 1, 1000),
            ("scanIntervalSeconds", "ScanIntervalSeconds", 30, 1, 3600) })
            Add("enrichment." + setting.Item1, "Enrichment:" + setting.Item2, EnrichmentFieldKind.Integer, setting.Item3, setting.Item4, setting.Item5);
        return fields;
    }

    // The previous settings API names remain aliases for clients using the review settings resource.
    internal static readonly IReadOnlyList<EnrichmentConfigurationField> ApiFields = All.Concat(
        All.Where(field => field.Key.StartsWith("Enrichment:Text:", StringComparison.Ordinal))
            .Select(field => field with { Name = field.Name.Replace("enrichment.text.", "reviewAssistant.", StringComparison.Ordinal) })).ToArray();

    public static Dictionary<string, JsonNode?> Read(IConfiguration configuration, ModelConfigurationPaths? paths = null)
    {
        var fields = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in All)
        {
            var text = configuration[paths?.PhysicalKey(field.Key) ?? field.Key];
            JsonNode? value = text is null ? JsonSerializer.SerializeToNode(field.Default) : field.Kind switch
            {
                EnrichmentFieldKind.Boolean when bool.TryParse(text, out var boolean) => JsonValue.Create(boolean),
                EnrichmentFieldKind.Integer when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer) => JsonValue.Create(integer),
                EnrichmentFieldKind.Speed when string.IsNullOrEmpty(text) => null,
                EnrichmentFieldKind.Speed or EnrichmentFieldKind.Decimal when decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var speed) => JsonValue.Create(decimal.Parse(speed.ToString("G29", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)),
                // Previously the speech provider was only a derived display value.
                EnrichmentFieldKind.Provider when text is "MiniMaxNative" or "OpenAICompatible" => JsonValue.Create("Auto"),
                EnrichmentFieldKind.Provider or EnrichmentFieldKind.String or EnrichmentFieldKind.Style or EnrichmentFieldKind.Emotion or EnrichmentFieldKind.TaskModel or EnrichmentFieldKind.TaskEffort => JsonValue.Create(field.Secret ? text : text.Trim()),
                _ => throw new InvalidOperationException("Invalid enrichment settings.")
            };
            if (!field.Valid(value)) throw new InvalidOperationException("Invalid enrichment settings.");
            if (field.Key.EndsWith(":Endpoint", StringComparison.Ordinal) && value!.GetValue<string>() is { Length: > 0 } endpoint
                && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                    || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0))
                throw new InvalidOperationException("Invalid enrichment settings.");
            fields.Add(field.Key, value);
        }
        foreach (var section in new[] { "Enrichment:Text", "Enrichment:Tts" })
            if (fields[section + ":Provider"]!.GetValue<string>() == SpeechProviderCapabilities.NewApi
                && fields[section + ":Endpoint"]!.GetValue<string>() is { Length: > 0 } address
                && !SpeechProviderCapabilities.NewApiBase(address))
                throw new InvalidOperationException("Invalid New API endpoint.");
        if (fields["Enrichment:MaxServicePauseSeconds"]!.GetValue<int>() < fields["Enrichment:ServicePauseSeconds"]!.GetValue<int>()
            || fields["Enrichment:ThrottleMaxSeconds"]!.GetValue<int>() < fields["Enrichment:ThrottleInitialSeconds"]!.GetValue<int>())
            throw new InvalidOperationException("Invalid enrichment settings.");
        return fields;
    }
}

/// <summary>Immutable operation input. It is server-only and must never be serialized or logged.</summary>
public sealed class EnrichmentClientSettings(string endpoint, string model, string apiKey, int timeoutSeconds, string effort = "auto", string provider = "Auto")
{
    internal const int DefaultTimeoutSeconds = 120;
    public string Endpoint { get; } = endpoint;
    public string Model { get; } = model;
    public string ApiKey { get; } = apiKey;
    public string Effort { get; } = effort;
    public string Provider { get; } = provider;
    public int TimeoutSeconds { get; } = timeoutSeconds;
    internal bool ReusesKeyAcrossRelayChange(EnrichmentClientSettings previous)
        => (Provider == SpeechProviderCapabilities.NewApi || previous.Provider == SpeechProviderCapabilities.NewApi)
            && (Provider != previous.Provider || Endpoint.TrimEnd('/') != previous.Endpoint.TrimEnd('/'))
            && !string.IsNullOrWhiteSpace(ApiKey) && ApiKey == previous.ApiKey;

    public bool HasModel => Endpoint.Length > 0 && Model.Length > 0;
    public bool Configured => HasModel && !string.IsNullOrWhiteSpace(ApiKey);
}
public sealed record EnrichmentVoiceSettings(string Voice, decimal? Speed, string Style = "", string Emotion = "", int Pitch = 0, decimal Volume = 1m);
public sealed class EnrichmentSettings
{
    internal EnrichmentSettings(IReadOnlyDictionary<string, JsonNode?> fields)
    {
        string S(string key) => fields["Enrichment:" + key]!.GetValue<string>();
        int I(string key) => fields["Enrichment:" + key]!.GetValue<int>();
        EnrichmentClientSettings ForTask(string task)
        {
            var model = fields[$"Models:Tasks:{task}:Model"]!.GetValue<string>();
            return new(S("Text:Endpoint"), model.Length == 0 ? S("Text:Model") : model, S("Text:ApiKey"), I("Text:TimeoutSeconds"),
                fields[$"Models:Tasks:{task}:Effort"]!.GetValue<string>(), S("Text:Provider"));
        }
        Text = ForTask("Preparation");
        ExpansionEnabled = fields["Enrichment:ExpansionEnabled"]!.GetValue<bool>();
        Expansion = ForTask("Expansion");
        AutomaticReview = ForTask("AutomaticReview");
        ManualReview = ForTask("ManualReview");
        Photo = ForTask("Photo");
        Tts = new(S("Tts:Endpoint"), S("Tts:Model"), S("Tts:ApiKey"), I("Tts:TimeoutSeconds"), provider: S("Tts:Provider"));
        Provider = SpeechProviderCapabilities.ProviderFor(Tts.Endpoint, Tts.Provider);
        var primaryId = EnrichmentServiceGate.Identity("enrichment.tts", Tts.Endpoint, Provider);
        var credentials = new Dictionary<string, string> { [primaryId] = Tts.ApiKey };
        // The relay owns upstream failover. Never send retained vendor keys to it.
        var additional = Provider == SpeechProviderCapabilities.NewApi ? "" : S("Tts:AdditionalApiKeys");
        foreach (var key in additional.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal))
        {
            if (key == Tts.ApiKey) continue;
            var digest = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(primaryId));
            var id = "enrichment.tts." + Convert.ToHexStringLower(digest);
            credentials.Add(id, key);
        }
        SpeechCredentials = credentials;
        Uk = new(S("Tts:Uk:Voice"), fields["Enrichment:Tts:Uk:Speed"]?.GetValue<decimal>(),
            S("Tts:Uk:Style"), S("Tts:Uk:Emotion"), I("Tts:Uk:Pitch"), fields["Enrichment:Tts:Uk:Volume"]!.GetValue<decimal>());
        Us = new(S("Tts:Us:Voice"), fields["Enrichment:Tts:Us:Speed"]?.GetValue<decimal>(),
            S("Tts:Us:Style"), S("Tts:Us:Emotion"), I("Tts:Us:Pitch"), fields["Enrichment:Tts:Us:Volume"]!.GetValue<decimal>());
        Concurrency = I("Concurrency"); TextConcurrency = I("TextConcurrency"); FailureBudget = I("FailureBudget");
        ServiceFailureThreshold = I("ServiceFailureThreshold"); ServicePauseSeconds = I("ServicePauseSeconds");
        MaxServicePauseSeconds = I("MaxServicePauseSeconds"); ThrottleInitialSeconds = I("ThrottleInitialSeconds");
        ThrottleMaxSeconds = I("ThrottleMaxSeconds"); DiscoveryBatchSize = I("DiscoveryBatchSize"); ScanIntervalSeconds = I("ScanIntervalSeconds");
    }
    public bool ExpansionEnabled { get; }
    public bool FieldsEnabled => Text.Configured;
    public bool AudioEnabled => Text.Configured && Tts.Configured;
    public EnrichmentClientSettings Text { get; }
    public EnrichmentClientSettings Expansion { get; }
    public EnrichmentClientSettings AutomaticReview { get; }
    public EnrichmentClientSettings ManualReview { get; }
    public EnrichmentClientSettings Photo { get; }
    internal IReadOnlyDictionary<string, string> SpeechCredentials { get; }
    public EnrichmentClientSettings Tts { get; }
    public string Provider { get; }
    public EnrichmentVoiceSettings Uk { get; }
    public EnrichmentVoiceSettings Us { get; }
    public int Concurrency { get; }
    public int TextConcurrency { get; }
    public int FailureBudget { get; }
    public int ServiceFailureThreshold { get; }
    public int ServicePauseSeconds { get; }
    public int MaxServicePauseSeconds { get; }
    public int ThrottleInitialSeconds { get; }
    public int ThrottleMaxSeconds { get; }
    public int DiscoveryBatchSize { get; }
    public int ScanIntervalSeconds { get; }
}
public sealed class EnrichmentConfigurationSnapshot
{
    internal EnrichmentConfigurationSnapshot(Dictionary<string, JsonNode?> fields, string? text, string? uk, string? us, string? ttsService, string? reviewVersion = null, string? expansionVersion = null)
    {
        Fields = fields;
        Enrichment = new(fields);
        var model = Enrichment.AutomaticReview;
        ReviewAssistant = new()
        {
            Endpoint = model.Endpoint,
            Model = model.Model,
            Effort = model.Effort,
            ApiKey = model.ApiKey,
            TimeoutSeconds = model.TimeoutSeconds,
            AutoReviewEnabled = fields[OpenAiCompatibleReviewAssistant.Section + ":AutoReviewEnabled"]!.GetValue<bool>()
        };
        TextVersion = text;
        UkTtsVersion = uk;
        UsTtsVersion = us;
        TtsServiceVersion = ttsService;
        ReviewVersion = reviewVersion;
        ExpansionVersion = expansionVersion;
    }
    internal IReadOnlyDictionary<string, JsonNode?> Fields { get; }
    public ReviewAssistantOptions ReviewAssistant { get; }
    public EnrichmentSettings Enrichment { get; }
    public string? TextVersion { get; }
    public string? ExpansionVersion { get; }
    public bool CanExpand => Enrichment.ExpansionEnabled && ExpansionVersion != null && Enrichment.Expansion.Configured;
    // The endpoint gate is shared by both background tasks. Either override can unblock it.
    public string? TextServiceVersion => ExpansionVersion == TextVersion ? TextVersion : TextVersion + ":" + ExpansionVersion;
    internal string? BatchVersion(string kind) => kind == "Expand" ? (CanExpand ? ExpansionVersion : null) : TextVersion;
    public string? UkTtsVersion { get; }
    public string? UsTtsVersion { get; }
    public string? TtsServiceVersion { get; }
    public string? ReviewVersion { get; }
    public bool ConfigurationReady => TextVersion is not null && UkTtsVersion is not null && UsTtsVersion is not null && TtsServiceVersion is not null;
    public bool CanPrepare => ConfigurationReady && Enrichment.Text.Configured;
    public bool HasTtsConfiguration(string locale) => CanPrepare && Enrichment.Tts.Configured
        && (locale == "uk" ? Enrichment.Uk : locale == "us" ? Enrichment.Us : null) is { Voice.Length: > 0, Speed: not null };
}

/// <summary>One publication swaps review and enrichment inputs after their file commit.</summary>
public sealed class EnrichmentRuntimeConfiguration
{
    private const string Metadata = "EnrichmentConfigurationVersions";
    private readonly ModelConfigurationPaths _modelPaths;
    private readonly object _gate = new();
    private EnrichmentConfigurationSnapshot _current;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public EnrichmentRuntimeConfiguration(IConfiguration configuration, PersistentConfigurationFileStore store)
    {
        // Private version metadata is authoritative only in the persisted document.
        // Environment/CLI values can configure services, never impersonate durability.
        var document = store.Read().Document ?? new JsonObject();
        var persisted = new ConfigurationBuilder().AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(document))).Build();
        using var lifetime = persisted as IDisposable;
        _modelPaths = ModelConfigurationPaths.Resolve(configuration, document);
        _current = Create(configuration, false, persisted).Snapshot;
    }
    public EnrichmentConfigurationSnapshot Current => Volatile.Read(ref _current);
    // Run before hosted workers start. Disabled legacy deployments and GET remain
    // read-only; enabled deployments establish durable versions without a UI step.
    internal async Task InitializeAsync(PersistentConfigurationCoordinator coordinator, CancellationToken cancellationToken = default)
    {
        var current = Current;
        if ((current.ConfigurationReady && current.ExpansionVersion is not null && current.ReviewVersion is not null) ||
            !current.Enrichment.FieldsEnabled && !(current.Enrichment.ExpansionEnabled && current.Enrichment.Expansion.Configured) && !current.ReviewAssistant.IsEnabled) return;
        var read = await coordinator.ReadAsync(cancellationToken);
        var fields = current.Fields.Where(f => read.Sources[f.Key].Editable)
            .ToDictionary(f => f.Key, f => f.Value?.DeepClone(), StringComparer.OrdinalIgnoreCase);
        await coordinator.SaveAsync(read.Revision, fields, PrepareAsync, cancellationToken, allowEmptyFields: true);
        // Storage failures deliberately retain unready versions and safe waiting.
    }

    public Task<PreparedConfigurationChange?> PrepareAsync(IConfiguration configuration, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = Create(configuration, true);
        var previous = Current.Enrichment;
        var settings = candidate.Snapshot.Enrichment;
        if (settings.Text.ReusesKeyAcrossRelayChange(previous.Text) || settings.Tts.ReusesKeyAcrossRelayChange(previous.Tts))
            throw new InvalidOperationException("Replace or clear the API key when changing a relay.");

        return Task.FromResult<PreparedConfigurationChange?>(new(() => Publish(candidate.Snapshot), enrichmentVersions: candidate.Metadata));
    }
    public async Task<EnrichmentConfigurationSnapshot> WaitForChangeAsync(EnrichmentConfigurationSnapshot observed, CancellationToken cancellationToken)
    {
        Task changed;
        lock (_gate) { if (!ReferenceEquals(_current, observed)) return _current; changed = _changed.Task; }
        await changed.WaitAsync(cancellationToken);
        return Current;
    }
    private void Publish(EnrichmentConfigurationSnapshot candidate)
    {
        TaskCompletionSource changed;
        lock (_gate) { Volatile.Write(ref _current, candidate); changed = _changed; _changed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        changed.TrySetResult();
    }
    private static bool DefaultStyleField(string key, JsonNode? value)
    {
        var field = EnrichmentConfigurationFields.Find(key)!;
        return (key.EndsWith(":Style", StringComparison.Ordinal) || key.EndsWith(":Emotion", StringComparison.Ordinal)
            || key.EndsWith(":Pitch", StringComparison.Ordinal) || key.EndsWith(":Volume", StringComparison.Ordinal))
            && JsonNode.DeepEquals(value, JsonSerializer.SerializeToNode(field.Default));
    }

    private (EnrichmentConfigurationSnapshot Snapshot, JsonObject? Metadata) Create(IConfiguration configuration, bool persist, IConfiguration? persisted = null)
    {
        var fields = EnrichmentConfigurationFields.Read(configuration, _modelPaths);
        var versions = persisted ?? configuration;
        byte[]? key = null;
        try { key = Convert.FromBase64String(versions[Metadata + ":Key"] ?? ""); } catch (FormatException) { }
        if (key?.Length != 32) key = persist ? RandomNumberGenerator.GetBytes(32) : null;
        var metadata = key is null ? null : new JsonObject { ["Key"] = Convert.ToBase64String(key) };
        string? Version(string name, Func<string, bool> include)
        {
            if (key is null) return null;
            var selected = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var field in fields.Where(f => f.Key is not ("Enrichment:Tts:AdditionalApiKeys" or "Enrichment:Tts:Provider")
                && (f.Key != "Enrichment:Text:Provider" || f.Value!.GetValue<string>() != "Auto") && include(f.Key) && !DefaultStyleField(f.Key, f.Value)))
                selected.Add(field.Key, field.Value);
            // Include the resolved protocol under its historical digest key, so an equivalent upgrade keeps its version.
            if (include("Enrichment:Tts:Provider"))
                selected.Add("Enrichment:Tts:Provider", SpeechProviderCapabilities.ProviderFor(fields["Enrichment:Tts:Endpoint"]!.GetValue<string>(), fields["Enrichment:Tts:Provider"]!.GetValue<string>()));
            var digest = Convert.ToBase64String(HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(selected)));
            var oldDigest = versions[$"{Metadata}:{name}:Digest"];
            var version = versions[$"{Metadata}:{name}:Version"];
            var matches = oldDigest == digest && Guid.TryParseExact(version, "N", out _);
            version = matches ? version : persist ? Guid.NewGuid().ToString("N") : null;
            metadata![name] = new JsonObject { ["Digest"] = digest, ["Version"] = version };
            return version;
        }
        bool SharedText(string k) => k.StartsWith("Enrichment:Text:", StringComparison.Ordinal);
        bool TaskOverride(string k, string task) => k.StartsWith($"Models:Tasks:{task}:", StringComparison.Ordinal)
            && !JsonNode.DeepEquals(fields[k], JsonSerializer.SerializeToNode(EnrichmentConfigurationFields.Find(k)!.Default));
        var shared = Version("Text", SharedText);
        string? TaskVersion(string task) => fields.Keys.Any(k => TaskOverride(k, task))
            ? Version(task, k => SharedText(k) || TaskOverride(k, task)) : shared;
        var text = TaskVersion("Preparation");
        var expansion = TaskVersion("Expansion");
        string? Tts(string locale) => Version(locale, fieldKey => fieldKey.StartsWith("Enrichment:Tts:", StringComparison.Ordinal)
            && (!fieldKey.StartsWith("Enrichment:Tts:Uk:", StringComparison.Ordinal) && !fieldKey.StartsWith("Enrichment:Tts:Us:", StringComparison.Ordinal)
                || fieldKey.StartsWith("Enrichment:Tts:" + locale + ":", StringComparison.Ordinal)));
        var uk = Tts("Uk"); var us = Tts("Us");
        var ttsService = Version("TtsService", fieldKey => fieldKey.StartsWith("Enrichment:Tts:", StringComparison.Ordinal)
            && !fieldKey.StartsWith("Enrichment:Tts:Uk:", StringComparison.Ordinal) && !fieldKey.StartsWith("Enrichment:Tts:Us:", StringComparison.Ordinal));
        var reviewVersion = Version("Review", fieldKey => fieldKey.StartsWith("Enrichment:Text:", StringComparison.Ordinal) || fieldKey.StartsWith(OpenAiCompatibleReviewAssistant.Section + ":", StringComparison.Ordinal) || TaskOverride(fieldKey, "AutomaticReview"));
        return (new(fields, text, uk, us, ttsService, reviewVersion, expansion), persist ? metadata : null);
    }
}
