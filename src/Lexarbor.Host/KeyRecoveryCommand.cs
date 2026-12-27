using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Lexarbor.Database;
using Lexarbor.Host.Authentication;
using Lexarbor.Host.Configuration;
using Lexarbor.Learning.Database;
using Microsoft.EntityFrameworkCore;
using ServiceMantle.Audit;
using ServiceMantle.Persistence.Relational.Stores;

namespace Lexarbor.Host;

internal static class KeyRecoveryCommand
{
    private sealed record SettingsRow(Guid Revision, string Settings);

    private const string Command = "--recover-keys";

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is not [Command] and not [Command, "--apply", _])
        {
            Console.Error.WriteLine("Usage: --recover-keys [--apply PLAN]");
            return 2;
        }

        try
        {
            var connection = Environment.GetEnvironmentVariable("LEXARBOR_RECOVERY_CONNECTION");
            var directory = Environment.GetEnvironmentVariable("LEXARBOR_RECOVERY_DIRECTORY");
            if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrWhiteSpace(directory)
                || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)
                || Directory.EnumerateFileSystemEntries(directory).Any()
                || new DirectoryInfo(directory).LinkTarget != null
                || (!OperatingSystem.IsWindows() && File.GetUnixFileMode(directory) !=
                    (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)))
            {
                Console.Error.WriteLine("Supply a dedicated recovery connection and an empty private output directory.");
                return 2;
            }

            var confirmation = args.Length == 3 ? args[2] : null;
            var plan = await RecoverAsync(PostgreSqlConnectionConfiguration.Build(connection), directory, confirmation);
            Console.WriteLine(confirmation is null
                ? $"Preview only. Review the restored target before using {Command} --apply {plan}"
                : "Recovery committed. Secure the newly generated credentials and verify the isolated deployment.");
            return 0;
        }
        catch (Exception)
        {
            // Database, driver and file exceptions can include secrets. Never retry an ambiguous commit.
            Console.Error.WriteLine("Recovery stopped. Check the isolated restore, schema, permissions and plan. " +
                "Keep the output private. After an uncertain commit use a fresh restore and empty directory.");
            return 1;
        }
    }

    private static void WriteCredentials(string path, object credentials)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(path, options);
        JsonSerializer.Serialize(stream, credentials);
        stream.Flush(flushToDisk: true);
    }

    internal static async Task<string> RecoverAsync(string connectionString, string directory, string? confirmation)
    {
        var options = new DbContextOptionsBuilder<VocabularyDbContext>().UseNpgsql(connectionString).Options;
        await using var db = new VocabularyDbContext(options);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        if (confirmation is not null)
        {
            await db.Database.ExecuteSqlRawAsync(
                "LOCK TABLE service_data_protection_keys, business_api_key, admin_session IN ACCESS EXCLUSIVE MODE NOWAIT");
        }
        if (!db.Database.GetMigrations().Order().SequenceEqual((await db.Database.GetAppliedMigrationsAsync()).Order()))
            throw new InvalidOperationException();

        const string service = ApplicationFacts.ServiceName;
        var keyIds = await db.Database.SqlQuery<string>(
            $"SELECT key_id AS \"Value\" FROM service_data_protection_keys WHERE service_id = {service} ORDER BY key_id")
            .ToListAsync();
        var callers = await db.BusinessApiKeys.AsNoTracking().Where(k => k.RevokedAtUnixMs == null)
            .OrderBy(k => k.Id).ToListAsync();
        // LearningStorage creates a separate schema on first use. A public-only dump can
        // otherwise look healthy and the first request would create an empty learning history.
        var schemas = await db.Database.SqlQueryRaw<string>("""
            SELECT nspname::text AS "Value" FROM pg_namespace
            WHERE length(nspname) = 54 AND nspname ~ '^learn_[0-9a-f]+$' ORDER BY nspname
            """).ToListAsync();
        foreach (var schema in schemas)
        {
            if (!await db.Database.SqlQuery<bool>(
                    $"SELECT to_regclass({schema + ".learning_schema_version"}) IS NOT NULL AS \"Value\"").SingleAsync())
                throw new InvalidOperationException("Incomplete learning schema.");
        }
        var missing = callers.Where(k => k.Learning).Select(k => LearningStorage.Schema(k.CallerId))
            .Distinct(StringComparer.Ordinal).Except(schemas, StringComparer.Ordinal).Count();
        Console.WriteLine($"Learning schemas={schemas.Count}, active learning callers without storage={missing}.");
        if (missing > 0)
            Console.WriteLine("Check for a public-only backup. Proceed only if those callers never used learning.");
        var sessionCount = await db.AdminSessions.CountAsync();
        var configured = await db.Database.SqlQueryRaw<bool>(
            "SELECT to_regnamespace('lexarbor_control') IS NOT NULL AS \"Value\"").SingleAsync();
        Guid? settingsRevision = null;
        string? recoverySettings = null;
        if (configured)
        {
            var row = await db.Database.SqlQueryRaw<SettingsRow>(
                "SELECT revision AS \"Revision\", settings AS \"Settings\" FROM lexarbor_control.configuration WHERE singleton")
                .SingleAsync();
            settingsRevision = row.Revision;
            var safe = PostgresSettingsStore.RecoveryDocument(
                PersistentConfigurationFileStore.Parse(System.Text.Encoding.UTF8.GetBytes(row.Settings)));
            // Credentials are intentionally missing. Do not start an audio worker against an incomplete store.
            PersistentConfigurationCoordinator.Write(safe, "Audio:Enabled", false, true);
            recoverySettings = safe.ToJsonString();
            Console.WriteLine("Stored configuration retained. Replace credentials and re-enable audio after verification.");
        }
        if (!configured && keyIds.Count == 0 && callers.Count == 0 && sessionCount == 0)
            throw new InvalidOperationException();
        var connection = db.Database.GetDbConnection();
        var plan = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            service,
            connection.DataSource,
            connection.Database,
            keyIds,
            sessionCount,
            callers,
            settingsRevision,
            recoverySettings,
            schemas
        })))[..24];
        Console.WriteLine($"Lexarbor. Active keys={callers.Count}, administrator sessions={sessionCount}, " +
            $"key ring entries={keyIds.Count}.");
        if (confirmation is null)
            return plan;
        if (confirmation != plan)
            throw new InvalidOperationException();

        await db.AdminSessions.ExecuteDeleteAsync();
        await db.Database.ExecuteSqlAsync($"DELETE FROM service_data_protection_keys WHERE service_id = {service}");
        var replacements = new List<object>();
        foreach (var caller in callers)
        {
            // Keep the grant's stable ID, caller and scopes. Do not re-enable a revoked key.
            var key = BusinessApiKeyAuthentication.GenerateKey();
            var hash = BusinessApiKeyAuthentication.HashKey(key);
            var changed = await db.BusinessApiKeys.Where(k => k.Id == caller.Id && k.RevokedAtUnixMs == null)
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.SecretHash, hash));
            if (changed != 1)
                throw new InvalidOperationException();
            replacements.Add(new
            {
                caller.Id,
                caller.CallerId,
                caller.Catalog,
                caller.Learning,
                caller.MeaningSubmissions,
                Key = key
            });
        }
        await new EfCoreManagementAuditWriter<VocabularyDbContext>(db).RecordAsync(
            ManagementAuditEvent.Create(
                ManagementAuditOperator.Create(WellKnownManagementAuditOperatorSources.System, "offline-recovery"),
                ManagementAuditAction.Parse("installation.keys.recovered"),
                ManagementAuditTarget.Create(ManagementAuditTargetType.Parse("Installation"), service),
                ManagementAuditOutcome.Success, occurredAtUtc: DateTimeOffset.UtcNow,
                securityDescription: "Rotated active business keys and invalidated restored administrator sessions."),
            CancellationToken.None);
        await db.SaveChangesAsync();

        // The first normal start creates an empty ring's keys under this new external root.
        WriteCredentials(Path.Combine(directory, "callers.json"), replacements);
        var replacementRoot = DataProtectionRootKey.Resolve(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                [DataProtectionRootKey.KeyFileSetting] = Path.Combine(directory, DataProtectionRootKey.DefaultKeyFileName)
            }).Build(), directory);
        if (settingsRevision is Guid previous && recoverySettings is not null)
        {
            var revision = Guid.NewGuid();
            var envelope = PostgresSettingsStore.Seal(System.Text.Encoding.UTF8.GetBytes(recoverySettings),
                revision, recoverySettings, replacementRoot);
            if (await db.Database.ExecuteSqlAsync($"""
                UPDATE lexarbor_control.configuration SET settings={recoverySettings}, envelope={envelope}, revision={revision}
                WHERE singleton AND revision={previous}
                """) != 1)
                throw new InvalidOperationException();
        }
        await tx.CommitAsync();
        return plan;
    }
}
