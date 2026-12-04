using System.Net;
using System.Text.Json;
using Lexarbor.Database;
using Lexarbor.Database.Entities;
using Lexarbor.Learning.Domain.Services;
using Lexarbor.Service.Tests.TestInfrastructure;
using Microsoft.AspNetCore.TestHost;
using Moq;

namespace Lexarbor.Service.Tests;

public sealed class BookScreeningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WholeBookFreezes3500DistinctWordsAndDifferentBookStartsCannotBothWin()
    {
        await using var host = new VocabularyWebApplicationFactory();
        var book = await SeedBook(host, 3500);
        var other = await SeedBook(host, 4);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync("screen-large", catalog: false, learning: true));
        var student = Guid.NewGuid();
        var path = $"/learning/v1/api/vocabulary/students/{student}/screening";
        (await client.PutAsync($"/learning/v1/learners/{student}", null, Ct)).EnsureSuccessStatusCode();
        var large = new { taskId = Guid.NewGuid(), bookId = book };
        var task = await Data(await client.PostAsJsonAsync(path, large, Ct));
        Assert.Equal(3500, task.GetProperty("total").GetInt32());
        var q = await Data(await client.PostAsJsonAsync($"{path}/{large.taskId}/next", new { }, Ct));
        Assert.Equal(4, q.GetProperty("question").GetProperty("options").GetArrayLength());

        var anotherStudent = Guid.NewGuid();
        (await client.PutAsync($"/learning/v1/learners/{anotherStudent}", null, Ct)).EnsureSuccessStatusCode();
        var anotherPath = $"/learning/v1/api/vocabulary/students/{anotherStudent}/screening";
        var responses = await Task.WhenAll(new[] { book, other }.Select(bookId =>
            client.PostAsJsonAsync(anotherPath, new { taskId = Guid.NewGuid(), bookId }, Ct)));
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{anotherPath}/{large.taskId}/next", new { }, Ct)).StatusCode);
    }

    [Fact]
    public async Task OnlyOneBookIsActiveAndAnswersSurviveReconnects()
    {
        await using var host = new VocabularyWebApplicationFactory();
        var firstBook = await SeedBook(host, 5);
        var nextBook = await SeedBook(host, 1);
        // Only the notebook's external spelling lookup is stubbed. Writes, membership and
        // screening results use the same caller-scoped PostgreSQL database as in production.
        var spelling = firstBook + "-1";
        var lookup = new Mock<IVocabularyNotebookCatalog>();
        lookup.Setup(c => c.SearchAsync(spelling, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new VocabCatalogMeaning(spelling, spelling, spelling, null, null, firstBook, firstBook,
                spelling, null, "meaning-1", "meaning-1")]);
        var audio = new Mock<IVocabularyAudioSource>(MockBehavior.Strict);
        audio.Setup(x => x.GetAsync(firstBook + "-0", firstBook, firstBook + "-0", "en-GB", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VocabAudio("en-GB", "missing", null, null));
        await using var learnerHost = host.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton(lookup.Object);
            services.AddSingleton(audio.Object);
        }));
        using var client = learnerHost.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", await learnerHost.SeedKeyAsync("screen", catalog: false, learning: true));
        var student = Guid.NewGuid();
        var path = $"/learning/v1/api/vocabulary/students/{student}/screening";
        (await client.PutAsync($"/learning/v1/learners/{student}", null, Ct)).EnsureSuccessStatusCode();
        var starts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            client.PostAsJsonAsync(path, new { taskId = Guid.NewGuid(), bookId = firstBook }, Ct)));
        var task = await Data(starts[0]);
        Assert.Equal(5, task.GetProperty("total").GetInt32());
        Assert.Equal(task.GetProperty("id").GetGuid(), (await Data(starts[1])).GetProperty("id").GetGuid());
        var id = task.GetProperty("id").GetGuid();
        var nextStart = new { taskId = Guid.NewGuid(), bookId = nextBook };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path, nextStart, Ct)).StatusCode);
        var answers = $"{path}/{id}/answers";
        var next = $"{path}/{id}/next";
        var q = (await Data(await client.PostAsJsonAsync(next, new { }, Ct))).GetProperty("question");
        async Task<HttpResponseMessage> GetAudio(JsonElement issued, Guid owner) => await client.GetAsync(
            $"/learning/v1/api/vocabulary/questions/{issued.GetProperty("questionId").GetGuid()}/audio?studentId={owner}&locale=en-GB", Ct);
        Assert.Equal("missing", (await Data(await GetAudio(q, student))).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await GetAudio(q, Guid.NewGuid())).StatusCode);
        var resumed = (await Data(await client.PostAsJsonAsync(next, new { }, Ct))).GetProperty("question");
        Assert.Equal(q.GetRawText(), resumed.GetRawText());
        Assert.Equal(4, q.GetProperty("options").GetArrayLength());
        Assert.DoesNotContain("correct", q.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var unknown = new { questionId = q.GetProperty("questionId").GetGuid(), unknown = true };
        foreach (var response in await Task.WhenAll(client.PostAsJsonAsync(answers, unknown, Ct), client.PostAsJsonAsync(answers, unknown, Ct)))
            Assert.Equal(1, (await Data(response)).GetProperty("answered").GetInt32());

        var rows = await Data(await client.GetAsync(path + "/candidates", Ct));
        Assert.Equal("unknown", Assert.Single(rows.GetProperty("items").EnumerateArray()).GetProperty("outcome").GetString());
        var second = (await Data(await client.PostAsJsonAsync(next, new { }, Ct))).GetProperty("question");
        var switchToB = new { nextStart.taskId, nextStart.bookId, previousTaskId = id };
        var failedSwitch = await client.PostAsJsonAsync(path, new { taskId = Guid.NewGuid(), bookId = "missing", previousTaskId = id }, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failedSwitch.StatusCode);
        await Data(await client.PostAsJsonAsync(path, switchToB, Ct));
        var selectedB = await Data(await client.GetAsync(path, Ct));
        Assert.Equal(nextStart.taskId, selectedB.GetProperty("task").GetProperty("id").GetGuid());
        Assert.Equal(1, selectedB.GetProperty("pending").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(next, new { }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(answers,
            new { questionId = second.GetProperty("questionId").GetGuid(), unknown = true }, Ct)).StatusCode);
        var switchBack = new { taskId = Guid.NewGuid(), bookId = firstBook, previousTaskId = nextStart.taskId };
        var restored = await Data(await client.PostAsJsonAsync(path, switchBack, Ct));
        Assert.Equal(id, restored.GetProperty("id").GetGuid());
        Assert.Equal(1, restored.GetProperty("answered").GetInt32());
        Assert.Equal(second.GetRawText(), (await Data(await client.PostAsJsonAsync(next, new { }, Ct))).GetProperty("question").GetRawText());
        var retry = (await Data(await client.PostAsJsonAsync(next, new { reviewQuestionId = unknown.questionId }, Ct))).GetProperty("question");
        Assert.Equal("missing", (await Data(await GetAudio(retry, student))).GetProperty("status").GetString());
        var correct = retry.GetProperty("options").EnumerateArray().Single(o => o.GetProperty("text").GetString() == "meaning-0");
        var reviewed = await Data(await client.PostAsJsonAsync(answers, new
        {
            questionId = retry.GetProperty("questionId").GetGuid(),
            optionId = correct.GetProperty("optionId").GetGuid()
        }, Ct));
        Assert.Equal(1, reviewed.GetProperty("answered").GetInt32());
        Assert.Equal(0, (await Data(await client.GetAsync(path + "/candidates", Ct))).GetProperty("total").GetInt32());
        for (var i = 1; i < 5; i++)
        {
            var word = (await Data(await client.PostAsJsonAsync(next, new { }, Ct))).GetProperty("question");
            var questionId = word.GetProperty("questionId").GetGuid();
            if (i == 4)
                await Data(await client.PostAsJsonAsync(answers, new { questionId, unknown = true }, Ct));
            else
            {
                var wrong = word.GetProperty("options").EnumerateArray().First(o => o.GetProperty("text").GetString() != $"meaning-{i}");
                await Data(await client.PostAsJsonAsync(answers, new { questionId, optionId = wrong.GetProperty("optionId").GetGuid() }, Ct));
            }
        }
        Assert.Equal(JsonValueKind.Null, (await Data(await client.PostAsJsonAsync(next, new { }, Ct))).GetProperty("question").ValueKind);
        await Data(await client.PostAsJsonAsync(path, nextStart, Ct));
        Assert.Equal(4, (await Data(await client.GetAsync(path, Ct))).GetProperty("pending").GetInt32());
        var add = new { word = spelling, meaningId = spelling, actor = new { type = "student" } };
        var notebook = $"/learning/v1/api/vocabulary/students/{student}/notebook";
        await Data(await client.PostAsJsonAsync(notebook + "/items", add, Ct));
        await Data(await client.PostAsJsonAsync(notebook + "/items", add, Ct));
        Assert.Equal(3, (await Data(await client.GetAsync(path, Ct))).GetProperty("pending").GetInt32());
        Assert.Equal(1, (await Data(await client.GetAsync(notebook + "/summary", Ct))).GetProperty("words").GetInt32());
        async Task<JsonElement> NextReview() => await Data(await client.PostAsJsonAsync(path + "/reviews/next", new { }, Ct));
        // Word 1 was added directly. Words 2 and 3 still need review, even with a different book selected.
        Assert.Equal(2, (await Data(await client.GetAsync(path + "/candidates?page=2", Ct))).GetProperty("reviewable").GetInt32());
        for (var i = 2; i <= 3; i++)
        {
            var batch = await NextReview();
            Assert.Equal(4 - i, batch.GetProperty("remaining").GetInt32());
            Assert.Equal(id, batch.GetProperty("task").GetProperty("id").GetGuid());
            var word = batch.GetProperty("question");
            Assert.Equal(firstBook + "-" + i, word.GetProperty("word").GetString());
            Assert.Equal(word.GetRawText(), (await NextReview()).GetProperty("question").GetRawText());
            var option = word.GetProperty("options").EnumerateArray().First(o => (o.GetProperty("text").GetString() == $"meaning-{i}") == (i == 2));
            await Data(await client.PostAsJsonAsync(answers, new { questionId = word.GetProperty("questionId").GetGuid(), optionId = option.GetProperty("optionId").GetGuid() }, Ct));
        }
        Assert.Equal(JsonValueKind.Null, (await NextReview()).GetProperty("question").ValueKind);
        var afterReview = await Data(await client.GetAsync(path + "/candidates", Ct));
        Assert.Equal(2, afterReview.GetProperty("total").GetInt32());
        Assert.Equal(0, afterReview.GetProperty("reviewable").GetInt32());
        var singleNext = $"{path}/{nextStart.taskId}/next";
        var unavailable = (await Data(await client.PostAsJsonAsync(singleNext, new { }, Ct))).GetProperty("question");
        Assert.Empty(unavailable.GetProperty("options").EnumerateArray());
        var skipped = await Data(await client.PostAsJsonAsync($"{path}/{nextStart.taskId}/answers",
            new { questionId = unavailable.GetProperty("questionId").GetGuid(), skip = true }, Ct));
        Assert.Equal(0, skipped.GetProperty("answered").GetInt32());
        Assert.Equal(1, skipped.GetProperty("skipped").GetInt32());
    }

    private static async Task<JsonElement> Data(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("data");
    }

    private static async Task<string> SeedBook(VocabularyWebApplicationFactory host, int count)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<VocabularyDbContext>();
        var book = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        db.VocabularyBooks.Add(new VocabularyBookEntity { Id = book, BookName = book, Status = true, CreatedAt = now, UpdatedAt = now });
        for (var i = 0; i < count; i++)
        {
            var word = book + "-" + i;
            db.Vocabularies.Add(new VocabularyEntity { Id = word, Word = word, CreatedAt = now, UpdatedAt = now });
            db.VocabularyMeanings.Add(new VocabularyMeaningEntity
            {
                Id = word,
                BookId = book,
                VocabularyId = word,
                Meaning = "meaning-" + i,
                CreatedAt = now,
                UpdatedAt = now
            });
            if (i == 0 && count > 1)
                db.VocabularyMeanings.Add(new VocabularyMeaningEntity
                {
                    Id = word + "-secondary",
                    BookId = book,
                    VocabularyId = word,
                    Meaning = "another meaning",
                    CreatedAt = now,
                    UpdatedAt = now
                });
        }
        await db.SaveChangesAsync(Ct);
        return book;
    }
}
