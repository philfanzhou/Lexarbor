using System.Net;
using System.Text.Json;
using Lexarbor.Service.Tests.TestInfrastructure;

namespace Lexarbor.Service.Tests;

public sealed class VocabularyRosterTests
{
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
