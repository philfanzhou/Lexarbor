using System.Text.Json;
using Lexarbor.Database;
using Lexarbor.Database.Entities;
using Lexarbor.Host;
using Lexarbor.Host.Authentication;
using Lexarbor.Host.Configuration;
using Lexarbor.Learning.Database;
using Lexarbor.Learning.Database.Entities;
using Lexarbor.Service.Tests.TestInfrastructure;
using Lexarbor.Tests.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using ServiceMantle.Persistence.Relational.DataProtection;

namespace Lexarbor.Service.Tests;

public sealed class KeyRecoveryTests
{
    [Fact]
    public async Task RestoredKeysKeepGrantsAndAudioWithoutRevivingRevokedCallers()
    {
        var connection = SharedTestDatabases.ConnectionString(Guid.NewGuid().ToString("N"));
        await VerifyRecoveryAsync(connection);
    }

    internal static async Task VerifyRecoveryAsync(string connection)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = VocabularyWebApplicationFactory.CreateGateSafeDirectory($"recovery-{Guid.NewGuid():N}");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var options = new DbContextOptionsBuilder<VocabularyDbContext>().UseNpgsql(connection).Options;
            await using var db = new VocabularyDbContext(options);
            var storage = new LearningStorage(connection);
            await storage.EnsureAsync("learner", ct);
            var student = Guid.NewGuid();
            var teacher = Guid.NewGuid();
            var planId = Guid.NewGuid();
            await using (var learning = new LearningDbContext(storage.Options("learner")))
            {
                learning.Learners.Add(new LearnerIdentity { Id = student });
                learning.VocabPlans.Add(new VocabPlanEntity
                {
                    Id = planId,
                    StudentId = student,
                    ControllerTeacherId = teacher,
                    Controller = 1,
                    DailyNewWords = 12,
                    Status = 1,
                    Version = 3,
                    StartDate = new DateOnly(2026, 1, 1),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await learning.SaveChangesAsync(ct);
            }
            var original = BusinessApiKeyAuthentication.GenerateKey();
            var revoked = BusinessApiKeyAuthentication.GenerateKey();
            db.BusinessApiKeys.AddRange(
                new BusinessApiKeyEntity
                {
                    Id = "live",
                    CallerId = "learner",
                    Catalog = true,
                    Learning = true,
                    SecretHash = BusinessApiKeyAuthentication.HashKey(original)
                },
                new BusinessApiKeyEntity
                {
                    Id = "retired",
                    CallerId = "previous",
                    Catalog = true,
                    RevokedAtUnixMs = 10,
                    SecretHash = BusinessApiKeyAuthentication.HashKey(revoked)
                });
            db.AdminSessions.Add(new AdminSessionEntity
            {
                HandleHash = new string('a', 64),
                ProtectedPayload = "lost",
                ExpiresAtUnixMs = 123456789
            });
            db.AudioAssets.Add(new AudioAssetEntity
            {
                Id = Guid.NewGuid().ToString(),
                Bucket = "private",
                ObjectKey = "audio/sample.mp3",
                Sha256 = new string('a', 64),
                ByteLength = 100
            });
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO service_data_protection_keys (service_id,key_id,encrypted_xml) VALUES ('lexarbor','previous','lost')", ct);

            var oldRoot = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DataProtectionRootKey.InjectedKeySetting] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                [PostgresSettingsStore.Role] = "curator"
            }).Build();
            var deployment = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MeaningSubmissions:BookId"] = "book-1",
                ["Audio:AccessKey"] = "discard-access",
                [PostgresSettingsStore.Role] = "obsolete"
            }).Build();
            var settings = new PostgresSettingsStore(directory, connection, oldRoot, deployment);
            var legacy = """
                {"AdminAuthentication":{"RequiredRole":"stale","OidcCode":{"ClientSecret":"discard-client"}},
                 "Audio":{"Enabled":true,"Bucket":"private","SecretKey":"discard-storage"},
                 "Models":{"Speech":{"ApiKey":"discard-speech","AdditionalApiKeys":"discard-extra","Model":"voice"}},
                 "EnrichmentConfigurationVersions":{"Key":"discard-version"},"Unknown":{"Token":"discard-unknown"}}
                """u8.ToArray();
            await settings.LoadAsync(() => new(PersistentConfigurationFileStore.Parse(legacy), legacy));
            await settings.ActivateAsync(true);
            var sanitized = await db.Database.SqlQueryRaw<string>(
                "SELECT settings AS \"Value\" FROM lexarbor_control.configuration").SingleAsync(ct);
            Assert.DoesNotContain("discard-", sanitized);
            var wrong = new PostgresSettingsStore(directory, connection,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [DataProtectionRootKey.InjectedKeySetting] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                }).Build());
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.LoadAsync(() => throw new InvalidOperationException()));
            var plan = await KeyRecoveryCommand.RecoverAsync(connection, directory, null);
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
            await Assert.ThrowsAsync<InvalidOperationException>(() => KeyRecoveryCommand.RecoverAsync(connection, directory, "wrong"));
            var path = Path.Combine(directory, "callers.json");
            await File.WriteAllTextAsync(path, "existing", ct);
            await Assert.ThrowsAsync<IOException>(() => KeyRecoveryCommand.RecoverAsync(connection, directory, plan));
            Assert.Equal("existing", await File.ReadAllTextAsync(path, ct));
            Assert.True(await db.AdminSessions.AnyAsync(ct));
            Assert.True(await db.BusinessApiKeys.AnyAsync(k => k.SecretHash == BusinessApiKeyAuthentication.HashKey(original), ct));
            File.Delete(path);

            await KeyRecoveryCommand.RecoverAsync(connection, directory, plan);
            await Assert.ThrowsAsync<InvalidOperationException>(() => KeyRecoveryCommand.RecoverAsync(connection, directory, plan));
            Assert.False(await db.AdminSessions.AnyAsync(ct));
            Assert.True(await db.AudioAssets.AnyAsync(a => a.Bucket == "private" && a.ObjectKey == "audio/sample.mp3", ct));
            using var output = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
            var key = Assert.Single(output.RootElement.EnumerateArray()).GetProperty("Key").GetString()!;
            var active = await db.BusinessApiKeys.SingleAsync(k => k.RevokedAtUnixMs == null, ct);
            Assert.Equal("learner", active.CallerId);
            await using (var restored = new LearningDbContext(storage.Options(active.CallerId)))
            {
                var schedule = await restored.VocabPlans.SingleAsync(p => p.Id == planId, ct);
                Assert.Equal(student, schedule.StudentId);
                Assert.Equal(teacher, schedule.ControllerTeacherId);
                Assert.Equal(12, schedule.DailyNewWords);
                Assert.Equal(3, schedule.Version);
            }
            Assert.True(active.Catalog && active.Learning && !active.MeaningSubmissions);
            Assert.True(active.SecretHash == BusinessApiKeyAuthentication.HashKey(key));
            Assert.False(active.SecretHash == BusinessApiKeyAuthentication.HashKey(original));
            Assert.Equal(10, (await db.BusinessApiKeys.SingleAsync(k => k.Id == "retired", ct)).RevokedAtUnixMs);

            // Re-open twice with the new persisted root, exactly like the startup probe.
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DataProtectionRootKey.KeyFileSetting] = Path.Combine(directory, DataProtectionRootKey.DefaultKeyFileName)
            }).Build();
            var restoredSettings = new PostgresSettingsStore(directory, connection, configuration);
            await restoredSettings.LoadAsync(() => throw new InvalidOperationException());
            await restoredSettings.ActivateAsync(true);
            var recovered = restoredSettings.Read().Document!;
            Assert.DoesNotContain("discard-", recovered.ToJsonString());
            Assert.Equal("curator", recovered["AdminAuthentication"]!["RequiredRole"]!.GetValue<string>());
            Assert.Equal("book-1", recovered["MeaningSubmissions"]!["BookId"]!.GetValue<string>());
            Assert.Equal("voice", recovered["Models"]!["Speech"]!["Model"]!.GetValue<string>());
            Assert.Equal("private", recovered["Audio"]!["Bucket"]!.GetValue<string>());
            Assert.False(recovered["Audio"]!["Enabled"]!.GetValue<bool>());
            await Assert.ThrowsAsync<SettingsConflictException>(() => settings.CommitBytesAsync(legacy, ct));
            string? protectedValue = null;
            for (var i = 0; i < 2; i++)
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddDbContextFactory<VocabularyDbContext>(o => o.UseNpgsql(connection));
                services.AddDataProtection().SetApplicationName(ApplicationFacts.DataProtectionApplicationName)
                    .PersistKeysToServiceMantleEfCore<VocabularyDbContext>(
                        ServiceMantle.ServiceId.Parse(ApplicationFacts.ServiceName),
                        _ => DataProtectionRootKey.Resolve(configuration, directory));
                await using var provider = services.BuildServiceProvider();
                var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("restore-test");
                protectedValue ??= protector.Protect("probe");
                Assert.Equal("probe", protector.Unprotect(protectedValue));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
