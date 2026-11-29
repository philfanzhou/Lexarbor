using System.Net;
using System.Text.Json;
using Lexarbor.Learning.Database;
using Lexarbor.Learning.Domain.Services;
using Lexarbor.Service.Tests.TestInfrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Lexarbor.Service.Tests;

public sealed class VocabularyRosterTests
{
    [Fact]
    public async Task PlanEditedDuringTheScopeReadInvalidatesTheBatch()
    {
        const string path = "/learning/v1/api/vocabulary/roster/summary";
        var ct = TestContext.Current.CancellationToken;
        var catalog = new Mock<IVocabularyScopeEntryReader>();
        await using var factory = new VocabularyWebApplicationFactory();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.AddSingleton(catalog.Object)));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync("roster-edit", catalog: false, learning: true));
        var id = Guid.NewGuid();
        var plan = Guid.NewGuid();
        (await client.PutAsync($"/learning/v1/learners/{id}", null, ct)).EnsureSuccessStatusCode();
        await using var db = new LearningDbContext(host.Services.GetRequiredService<LearningStorage>().Options("roster-edit"));
        const string original = """[{"bookId":"original","unitIds":null}]""";
        const string revised = """[{"bookId":"revised","unitIds":null}]""";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO vocab_plan(id,student_id,daily_new_words,controller,status,start_date,total_words,version,created_at,updated_at,segments)
            VALUES ({plan},{id},10,1,1,current_date,1,1,now(),now(),{original})
            """, ct);
        catalog.Setup(reader => reader.ReadOrderedScopeEntriesAsync("original", null, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await db.Database.ExecuteSqlAsync($"UPDATE vocab_plan SET segments={revised},version=2 WHERE id={plan}", ct);
                return new[] { new VocabularyScopeEntry("w", "word", "m", "meaning", null) };
            });
        catalog.Setup(reader => reader.ReadOrderedScopeEntriesAsync("revised", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new VocabularyScopeEntry("r", "revised", "m", "meaning", null)]);
        var body = new { studentIds = new[] { id } };
        using var changed = await client.PostAsJsonAsync(path, body, ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, changed.StatusCode);
        Assert.Equal("VOCAB_STATISTICS_UNAVAILABLE", (await changed.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("code").GetString());

        using var retry = await client.PostAsJsonAsync(path, body, ct);
        retry.EnsureSuccessStatusCode();
        var row = (await retry.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data")[0];
        Assert.Equal("revised", row.GetProperty("plan").GetProperty("bookId").GetString());
        Assert.Equal(plan, row.GetProperty("progress").GetProperty("planId").GetGuid());
    }

    [Fact]
    public async Task BatchRequiresLearningScopeAndResolvesEveryStudentInTheSameStore()
    {
        const string path = "/learning/v1/api/vocabulary/roster/summary";
        var ct = TestContext.Current.CancellationToken;
        await using var host = new VocabularyWebApplicationFactory();
        using var client = host.CreateClient();
        var students = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var roster = new { studentIds = students };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, roster, ct)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync("roster", catalog: false, learning: true));
        foreach (var id in students)
            (await client.PutAsync($"/learning/v1/learners/{id}", null, ct)).EnsureSuccessStatusCode();
        foreach (var invalid in new[] { Array.Empty<Guid>(), [Guid.Empty], [students[0], students[0]],
                     Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray() })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new { studentIds = invalid }, ct)).StatusCode);
        using var response = await client.PostAsJsonAsync(path, roster, ct);
        response.EnsureSuccessStatusCode();
        var rows = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("data");
        Assert.Equal(students, rows.EnumerateArray().Select(row => row.GetProperty("studentId").GetGuid()));
        foreach (var row in rows.EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, row.GetProperty("plan").ValueKind);
            Assert.Equal(JsonValueKind.Null, row.GetProperty("progress").ValueKind);
            Assert.Equal(0, row.GetProperty("errorProneTotal").GetInt32());
            Assert.Equal(8, row.GetProperty("checkIns").GetProperty("days").GetArrayLength());
        }
        using var other = host.CreateClient();
        other.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync("other-roster", catalog: false, learning: true));
        (await other.PutAsync($"/learning/v1/learners/{students[0]}", null, ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(path, roster, ct)).StatusCode);
        using var catalog = host.CreateClient();
        catalog.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync("roster-catalog", catalog: true, learning: false));
        Assert.Equal(HttpStatusCode.Forbidden, (await catalog.PostAsJsonAsync(path, roster, ct)).StatusCode);
    }
}
