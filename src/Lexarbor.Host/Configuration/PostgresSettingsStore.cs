using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

namespace Lexarbor.Host.Configuration;

internal sealed class SettingsConflictException : IOException;

/// <summary>
/// One optimistic revision for all settings modules. The recoverable document only
/// contains known non-secret leaves. The exact working document (including unknown
/// legacy fields) is authenticated and encrypted under the deployment root.
/// </summary>
internal sealed class PostgresSettingsStore(string root, string connection, IConfiguration bootstrap, IConfiguration? deployment = null)
    : PersistentConfigurationFileStore(root)
{
    internal const string Role = "AdminAuthentication:RequiredRole";
    internal IConfigurationProvider? Provider { get; set; }
    private Guid? _revision;
    private ConfigurationFileSnapshot _snapshot = new(null, null);
    private bool _ready;

    private static IOException Unavailable() => new(ConfigurationSaveResult.StorageFailureMessage);

    // Read before binding authentication, models, networking and other startup-only options.
    // Creation is deliberately deferred until after the catalog migration gate.
    public async Task LoadAsync(Func<ConfigurationFileSnapshot> legacy)
    {
        try
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            await using var exists = new NpgsqlCommand("SELECT to_regnamespace('lexarbor_control') IS NOT NULL", db);
            if (await exists.ExecuteScalarAsync() is true)
            {
                await using var command = new NpgsqlCommand(
                    "SELECT revision, settings, envelope FROM lexarbor_control.configuration WHERE singleton", db);
                await using var row = await command.ExecuteReaderAsync();
                if (!await row.ReadAsync()) throw Unavailable();
                var revision = row.GetGuid(0);
                var settings = row.GetString(1);
                if (row.IsDBNull(2)) throw Unavailable();
                var bytes = Decrypt(row.GetFieldValue<byte[]>(2), revision, settings);
                _snapshot = new(Parse(bytes), bytes);
                _revision = revision;
                return;
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // A fresh installation may not have a database yet.
        }
        catch (NpgsqlException)
        {
            throw new InvalidOperationException("The database startup migration was refused: settings unavailable.");
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException(DataProtectionRootKey.StartupFailureMessage);
        }

        var document = legacy().Document ?? new JsonObject();
        // Bootstrap material must never override the target of a restored installation.
        foreach (var name in document.Select(p => p.Key).ToArray())
            if (name.Split(':')[0].Equals("ConnectionStrings", StringComparison.OrdinalIgnoreCase)
                || name.Split(':')[0].Equals("DataProtection", StringComparison.OrdinalIgnoreCase))
                document.Remove(name);
        var source = new ConfigurationBuilder().AddJsonStream(
            new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(document))).Build();
        using var lifetime = source as IDisposable;
        var role = bootstrap[Role] ?? source[Role] ?? new Authentication.AdminAuthenticationOptions().RequiredRole;
        PersistentConfigurationCoordinator.Write(document, Role, JsonValue.Create(role), true);
        _snapshot = new(document, JsonSerializer.SerializeToUtf8Bytes(document));
    }

    public async Task ActivateAsync(bool initialize)
    {
        if (_revision is null && !initialize) return;
        try
        {
            if (_revision is null)
            {
                await using var db = new NpgsqlConnection(connection);
                await db.OpenAsync();
                await using var tx = await db.BeginTransactionAsync();
                await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(4927118041002)", db, tx);
                await gate.ExecuteNonQueryAsync();
                await using var exists = new NpgsqlCommand("SELECT to_regnamespace('lexarbor_control') IS NOT NULL", db, tx);
                if (await exists.ExecuteScalarAsync() is true)
                {
                    // A simultaneous first start won. Only identical snapshots can safely proceed.
                    var expected = _snapshot.Document;
                    await tx.RollbackAsync();
                    await LoadAsync(() => throw Unavailable());
                    if (!JsonNode.DeepEquals(expected, _snapshot.Document)) throw Unavailable();
                    _ready = true;
                    return;
                }
                await using var sql = new NpgsqlCommand("""
                    CREATE SCHEMA lexarbor_control;
                    CREATE TABLE lexarbor_control.configuration (
                        singleton boolean PRIMARY KEY CHECK(singleton), revision uuid NOT NULL,
                        settings text NOT NULL CHECK(jsonb_typeof(settings::jsonb)='object'), envelope bytea NOT NULL
                    );
                    INSERT INTO lexarbor_control.configuration VALUES(true, @revision, @settings, @envelope);
                    """, db, tx);
                var revision = Bind(sql, _snapshot.Bytes!);
                await sql.ExecuteNonQueryAsync();
                await tx.CommitAsync();
                _revision = revision;
            }
            _ready = true;
        }
        catch (NpgsqlException) { throw Unavailable(); }
    }

    public override ConfigurationFileSnapshot Read()
    {
        if (!_ready) return _snapshot;
        try
        {
            using var db = new NpgsqlConnection(connection);
            db.Open();
            using var sql = new NpgsqlCommand("SELECT revision FROM lexarbor_control.configuration WHERE singleton", db);
            if (sql.ExecuteScalar() is not Guid revision) throw Unavailable();
            // Never combine running settings with another writer's publication.
            if (revision != _revision) throw new SettingsConflictException();
            return _snapshot;
        }
        catch (NpgsqlException) { throw Unavailable(); }
    }

    public override async Task CommitBytesAsync(byte[] bytes, CancellationToken cancellationToken, bool overwrite = true)
    {
        if (!_ready || !overwrite || !_revision.HasValue) throw Unavailable();
        var next = new ConfigurationFileSnapshot(Parse(bytes), bytes);
        try
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync(cancellationToken);
            await using var sql = new NpgsqlCommand("""
                UPDATE lexarbor_control.configuration SET revision=@revision, settings=@settings, envelope=@envelope
                WHERE singleton AND revision=@expected
                """, db);
            sql.Parameters.AddWithValue("expected", _revision.Value);
            var revision = Bind(sql, bytes);
            if (await sql.ExecuteNonQueryAsync(cancellationToken) != 1) throw new SettingsConflictException();
            _revision = revision;
            _snapshot = next;
        }
        catch (Exception e) when (e is NpgsqlException or CryptographicException)
        {
            throw Unavailable();
        }
    }

    private Guid Bind(NpgsqlCommand command, byte[] bytes)
    {
        var revision = Guid.NewGuid();
        var settings = RecoveryDocument(Parse(bytes), deployment).ToJsonString();
        var encrypted = Seal(bytes, revision, settings, RootKey());
        command.Parameters.AddWithValue("settings", settings);
        command.Parameters.AddWithValue("envelope", encrypted);
        command.Parameters.AddWithValue("revision", revision);
        return revision;
    }

    private string RootKey() => DataProtectionRootKey.Resolve(bootstrap, Path.GetDirectoryName(DirectoryPath)!);

    internal static byte[] Seal(byte[] bytes, Guid revision, string settings, string rootKey)
    {
        var encrypted = new byte[28 + bytes.Length];
        RandomNumberGenerator.Fill(encrypted.AsSpan(0, 12));
        using var cipher = Cipher(rootKey);
        cipher.Encrypt(encrypted.AsSpan(0, 12), bytes, encrypted.AsSpan(28), encrypted.AsSpan(12, 16),
            Encoding.UTF8.GetBytes(revision.ToString("N") + settings));
        return encrypted;
    }

    private static AesGcm Cipher(string rootKey)
    {
        var source = Encoding.UTF8.GetBytes(rootKey);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, source, 32,
            info: "lexarbor/settings/v1"u8.ToArray());
        try { return new AesGcm(key, 16); }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(source);
        }
    }

    private byte[] Decrypt(byte[] encrypted, Guid revision, string settings)
    {
        if (encrypted.Length < 28) throw Unavailable();
        var bytes = new byte[encrypted.Length - 28];
        using var cipher = Cipher(RootKey());
        cipher.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16),
            bytes, Encoding.UTF8.GetBytes(revision.ToString("N") + settings));
        return bytes;
    }

    internal static JsonObject RecoveryDocument(JsonObject document, IConfiguration? deployment = null)
    {
        var safe = new JsonObject();
        void Copy(JsonObject section, string prefix)
        {
            foreach (var (name, node) in section)
            {
                var path = prefix + name;
                if (node is JsonObject child)
                {
                    Copy(child, path + ":");
                    continue;
                }
                var field = ConfigurationCatalog.Find(path);
                if (field is null)
                {
                    foreach (var (old, current) in new[]
                    {
                        (ModelConfigurationPaths.OldText, ModelConfigurationPaths.ReasoningKey),
                        (ModelConfigurationPaths.OldReview, ModelConfigurationPaths.ReasoningKey),
                        (ModelConfigurationPaths.OldSpeech, ModelConfigurationPaths.SpeechKey)
                    })
                        if (path.StartsWith(old + ":", StringComparison.OrdinalIgnoreCase))
                            field = ConfigurationCatalog.Find(current + path[old.Length..]);
                }
                if (field is null || field.Secret || field.EnvironmentVariable
                    || field.Key == ConfigurationCatalog.ConnectionString || field.Key.StartsWith("DataProtection:", StringComparison.Ordinal)
                    || path.EndsWith("ApiKeys", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith("ApiKey", StringComparison.OrdinalIgnoreCase)) continue;
                if (node is JsonArray list && (!field.Items || list.Any(item => item is not JsonValue))) continue;
                PersistentConfigurationCoordinator.Write(safe, path, node?.DeepClone(), true);
            }
        }
        Copy(document, "");
        // Keep a recovery copy of known deployment choices without mixing a deployment
        // endpoint with a stored credential in the working document. The role was adopted
        // once and always follows the database. Deployment secrets never enter either copy.
        if (deployment is not null)
        {
            foreach (var field in ConfigurationCatalog.Fields)
            {
                if (field.Secret || field.EnvironmentVariable || field.Apply == ConfigurationApply.ReadOnly
                    || field.Key == Role) continue;
                var section = deployment.GetSection(field.Key);
                if (!section.Exists()) continue;
                JsonNode? value = field.Kind switch
                {
                    ConfigurationValueKind.List => JsonSerializer.SerializeToNode(section.Get<string[]>()),
                    ConfigurationValueKind.IntegerList => JsonSerializer.SerializeToNode(section.Get<int[]>()),
                    ConfigurationValueKind.Boolean or ConfigurationValueKind.TriState
                        when bool.TryParse(section.Value, out var enabled) => JsonValue.Create(enabled),
                    ConfigurationValueKind.Number or ConfigurationValueKind.Integer
                        when decimal.TryParse(section.Value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var number) => JsonValue.Create(number),
                    _ => JsonValue.Create(section.Value)
                };
                if (value is not null && field.Valid(value))
                    PersistentConfigurationCoordinator.Write(safe, field.Key, value, true);
            }
        }
        return safe;
    }
}
