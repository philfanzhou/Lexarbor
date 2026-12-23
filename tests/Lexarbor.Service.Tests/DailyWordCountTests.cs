using System.Text.Json;
using Lexarbor.Learning.Database;
using Lexarbor.Learning.Database.Repositories;
using Lexarbor.Learning.Domain.Calendar;
using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Services;
using Lexarbor.Learning.Service;
using Lexarbor.Service.Tests.TestInfrastructure;
using Lexarbor.Tests.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Service.Tests;

/// <summary>
/// The daily word count: each answered question from the day's two groups, extra batches and correct unit practice
/// answers. A day with assigned words is checked in once the count reaches the words assigned to it.
/// </summary>
public sealed class DailyWordCountTests : IAsyncDisposable
{
    private const string Caller = "daily-word-count";
    private static readonly object Student = new { type = "student" };
    private readonly List<IAsyncDisposable> _hosts = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in Enumerable.Reverse(_hosts)) await host.DisposeAsync();
    }

    [Fact]
    public async Task CorrectUnitPracticeAnswersCheckTheDayInAndRemainingDailyWordsStillCount()
    {
        var learner = await LearnerAsync();
        await learner.CreatePlanAsync(dailyNewWords: 1);
        Assert.Equal((0, 3, false), Count(await learner.TodayAsync()));

        var practice = await learner.StartPracticeAsync(Guid.NewGuid());
        await learner.AnswerPracticeAsync(practice, "p1", correct: true);
        Assert.Equal((1, 3, false), Count(await learner.TodayAsync()));
        var u1 = await learner.AnswerPracticeAsync(practice, "u1", correct: false);
        await learner.AnswerPracticeAsync(practice, "u2", correct: true);
        Assert.Equal(2, await learner.CreditedAsync());
        Assert.Null(await learner.CompletedAtAsync());
        Assert.Equal((2, 3, false), Count(await learner.TodayAsync()));

        // A replayed answer and the wrong first pass credit nothing more; the retry's correct answer does.
        await learner.ReplayAsync(practice, u1);
        Assert.Equal(2, await learner.CreditedAsync());
        var retry = await learner.RetryAsync(practice, 2);
        await learner.AnswerPracticeAsync(retry, "u1", correct: true);
        Assert.Equal((3, 3, true), Count(await learner.TodayAsync()));

        // Three assigned answers on p1 still count after its unit practice credit.
        Assert.NotNull(await learner.CompletedAtAsync());
        await learner.FinishGroupAsync();
        Assert.Equal((6, 3, true), Count(await learner.TodayAsync()));
    }

    [Fact]
    public async Task CreditsOutliveTheSessionAndCountForAPlanSetUpLaterThatDay()
    {
        var learner = await LearnerAsync();
        var practice = await learner.StartPracticeAsync(Guid.NewGuid());
        await learner.AnswerPracticeAsync(practice, "p1", correct: true);
        Assert.Equal(1, await learner.CreditedAsync());

        await learner.CreatePlanAsync(dailyNewWords: 1);
        Assert.Equal((1, 3, false), Count(await learner.TodayAsync()));

        var replaced = await learner.StartPracticeAsync(Guid.NewGuid(), previous: practice);
        await learner.AnswerPracticeAsync(replaced, "p1", correct: true);
        Assert.Equal((1, 3, false), Count(await learner.TodayAsync()));
        await learner.AnswerPracticeAsync(replaced, "u1", correct: true);
        Assert.Equal((2, 3, false), Count(await learner.TodayAsync()));
    }

    [Fact]
    public async Task UnitPracticeOnTheNextDayCountsForThatDayOnly()
    {
        var learner = await LearnerAsync();
        await learner.CreatePlanAsync(dailyNewWords: 1);
        var practice = await learner.StartPracticeAsync(Guid.NewGuid());
        await learner.AnswerPracticeAsync(practice, "p1", correct: true);
        Assert.Equal((1, 3, false), Count(await learner.TodayAsync()));

        learner.NextDay();
        await learner.AnswerPracticeAsync(practice, "u1", correct: true);
        Assert.Equal((1, 3, false), Count(await learner.TodayAsync()));
    }

    [Fact]
    public async Task ExtraLearningAndExtraReviewWordsAddToTheUncappedCount()
    {
        var learner = await LearnerAsync();
        await learner.CreatePlanAsync(dailyNewWords: 2);
        await learner.FinishGroupAsync();
        Assert.Equal((6, 6, true), Count(await learner.TodayAsync()));
        // Extra learning (legacy API) adds the words it teaches.
        for (var n = 0; n < 2; n++) await learner.AnswerAsync(await learner.NextExtraAsync());
        Assert.Equal((8, 6, true), Count(await learner.TodayAsync()));

        learner.NextDay();
        var today = await learner.TodayAsync();
        var target = Count(today).Target;
        while (!Count(await learner.TodayAsync()).CheckedIn)
        {
            var next = await learner.NextNewAsync();
            if (next.GetProperty("status").GetString() != "question") next = await learner.NextReviewAsync();
            await learner.AnswerAsync(next);
        }
        var counted = Count(await learner.TodayAsync()).Counted;
        Assert.Equal(target, counted);

        // Each distinct extra review word is added once, even after assigned practice.
        var batchId = Guid.NewGuid();
        var reviewed = new HashSet<string>();
        while (true)
        {
            var next = await learner.NextExtraReviewAsync(batchId);
            if (next.GetProperty("status").GetString() != "question") break;
            reviewed.Add(next.GetProperty("question").GetProperty("prompt").GetString()!);
            await learner.AnswerAsync(next);
        }
        var groups = await learner.TodayWordsAsync();
        Assert.NotEmpty(reviewed.Except(groups));
        Assert.Equal(target + reviewed.Count, Count(await learner.TodayAsync()).Counted);
        Assert.Equal(reviewed.Count, await learner.CreditedAsync());
    }

    [Fact]
    public async Task AnswersBeforeTodayIsPreparedLeaveTheCheckInToTheNextReadOfToday()
    {
        var learner = await LearnerAsync();
        await learner.CreatePlanAsync(dailyNewWords: 1);
        var practice = await learner.StartPracticeAsync(Guid.NewGuid());
        await learner.AnswerPracticeAsync(practice, "p1", correct: true);
        await learner.AnswerPracticeAsync(practice, "u1", correct: true);
        await learner.AnswerPracticeAsync(practice, "u2", correct: true);
        // The answers prepare no day, so they never wait for the catalog.
        Assert.Null(await learner.DayAsync());
        Assert.Equal(3, await learner.CreditedAsync());
        Assert.Equal((3, 3, true), Count(await learner.TodayAsync()));
    }

    [Fact]
    public async Task AnExtraLearningBatchLeavesTodaysUnlearnedNewWordsInTheirGroup()
    {
        var learner = await LearnerAsync();
        await learner.CreatePlanAsync(dailyNewWords: 1);
        await learner.TodayAsync();
        var practice = await learner.StartPracticeAsync(Guid.NewGuid());
        await learner.AnswerPracticeAsync(practice, "p1", correct: true);
        await learner.AnswerPracticeAsync(practice, "u1", correct: true);
        await learner.AnswerPracticeAsync(practice, "u2", correct: true);
        Assert.Equal((3, 3, true), Count(await learner.TodayAsync()));

        var group = (await learner.DayAsync())!.Tasks!.NewWords.Select(word => word.WordKey).ToHashSet();
        Assert.NotEmpty(group);
        var extra = await learner.NextExtraAsync();
        Assert.Equal("question", extra.GetProperty("status").GetString());
        Assert.DoesNotContain(extra.GetProperty("question").GetProperty("prompt").GetString()!, group);
    }

    [Fact]
    public async Task AnExtraReviewBatchLeavesTodaysUnfinishedReviewCardsInTheirGroup()
    {
        var learner = await LearnerAsync();
        await learner.CreatePlanAsync(dailyNewWords: 1);
        while (!Count(await learner.TodayAsync()).CheckedIn) await learner.AnswerAsync(await learner.NextNewAsync());

        // Move on until the learned word is due in today's review group.
        VocabPlanDay? day = null;
        for (var n = 0; n < 30 && day?.DueInScope.Count is null or 0; n++)
        {
            learner.NextDay();
            await learner.TodayAsync();
            day = await learner.DayAsync();
        }
        var open = day!.DueInScope.Select(key => key.WordKey).ToHashSet();
        Assert.NotEmpty(open);

        var practice = await learner.StartPracticeAsync(Guid.NewGuid());
        foreach (var word in new[] { "p1", "u1", "u2" }) await learner.AnswerPracticeAsync(practice, word, correct: true);
        // Finish the two remaining credits without finishing the assigned review.
        await learner.AnswerAsync(await learner.NextNewAsync());
        await learner.AnswerAsync(await learner.NextNewAsync());
        Assert.True(Count(await learner.TodayAsync()).CheckedIn);

        var batchId = Guid.NewGuid();
        for (var next = await learner.NextExtraReviewAsync(batchId); next.GetProperty("status").GetString() == "question";
             next = await learner.NextExtraReviewAsync(batchId))
        {
            Assert.DoesNotContain(next.GetProperty("question").GetProperty("prompt").GetString()!, open);
            await learner.AnswerAsync(next);
        }
        var review = await learner.NextReviewAsync();
        Assert.Equal("question", review.GetProperty("status").GetString());
        Assert.Contains(review.GetProperty("question").GetProperty("prompt").GetString()!, open);
    }

    private static (int Counted, int Target, bool CheckedIn) Count(JsonElement today)
    {
        var words = today.GetProperty("dailyWords");
        return (words.GetProperty("counted").GetInt32(), words.GetProperty("target").GetInt32(), today.GetProperty("dayCompleted").GetBoolean());
    }

    private async Task<Learner> LearnerAsync()
    {
        var clock = new Clock();
        var factory = new VocabularyWebApplicationFactory();
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ICatalogClient>(new Catalog());
            services.AddSingleton<TimeProvider>(clock);
        }));
        _hosts.Add(factory);
        _hosts.Add(host);
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync(Caller, catalog: false, learning: true));
        var student = Guid.NewGuid();
        (await client.PutAsync($"/learning/v1/learners/{student}", null, Ct)).EnsureSuccessStatusCode();
        return new Learner(host, client, student, clock);
    }

    /// <summary>The server's learning calendar follows this clock, so a test can move to the next day.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Learner(WebApplicationFactory<Program> host, HttpClient client, Guid student, Clock clock)
    {
        private DateOnly Day => host.Services.GetRequiredService<LearningCalendar>().Today(clock);
        private string Today => Day.ToString("yyyy-MM-dd");
        private string Root { get; } = $"/learning/v1/api/vocabulary/students/{student}";
        private string Practice => $"{Root}/unit-practice";

        public async Task CreatePlanAsync(int dailyNewWords) => await Data(await client.PostAsJsonAsync($"{Root}/plans",
            new { actor = Student, bookId = "book", unitIds = new[] { "one" }, dailyNewWords }, Ct));

        public async Task<JsonElement> TodayAsync() => await Data(await client.GetAsync($"{Root}/today?localDate={Today}&tzOffsetMinutes=0", Ct));

        public void NextDay() => clock.Now = clock.Now.AddDays(1);

        /// <summary>Spelling practice of unit two: p1, which the plan's unit one also contains, then u1 and u2.</summary>
        public async Task<Guid> StartPracticeAsync(Guid session, Guid? previous = null)
        {
            await Data(await client.PostAsJsonAsync(Practice,
                new { sessionId = session, bookId = "book", unitId = "two", previousSessionId = previous }, Ct));
            return session;
        }

        /// <summary>Answers the session's open question for the word; returns the question ID.</summary>
        public async Task<Guid> AnswerPracticeAsync(Guid session, string word, bool correct)
        {
            var view = await Data(await client.GetAsync(Practice, Ct));
            var question = view.GetProperty("nextQuestion");
            Assert.Equal(Meaning(word), question.GetProperty("meaning").GetString());
            var id = question.GetProperty("questionId").GetGuid();
            var feedback = await Data(await client.PostAsJsonAsync($"{Practice}/{session}/answers",
                new { questionId = id, answer = correct ? word.ToUpperInvariant() : "wrong" }, Ct));
            Assert.Equal(correct, feedback.GetProperty("correct").GetBoolean());
            return id;
        }

        public async Task ReplayAsync(Guid session, Guid question) => await Data(await client.PostAsJsonAsync(
            $"{Practice}/{session}/answers", new { questionId = question, answer = "u1" }, Ct));

        public async Task<Guid> RetryAsync(Guid session, int round)
        {
            await Data(await client.PutAsync($"{Practice}/{session}/rounds/{round}", null, Ct));
            return session;
        }

        public async Task FinishGroupAsync(string mode = "new")
        {
            for (var i = 0; i < 300; i++)
            {
                var next = await NextAsync(mode);
                if (next.GetProperty("status").GetString() != "question") return;
                await AnswerAsync(next);
            }
            Assert.Fail("Daily questions did not terminate.");
        }

        public Task<JsonElement> NextNewAsync() => NextAsync("new");
        public Task<JsonElement> NextReviewAsync() => NextAsync("review");
        public Task<JsonElement> NextExtraAsync() => NextAsync("extra");

        public async Task<JsonElement> NextExtraReviewAsync(Guid batchId) => await Data(await client.PostAsJsonAsync(
            $"{Root}/questions/next?localDate={Today}&tzOffsetMinutes=0", new { mode = "extra-review", extraBatchId = batchId }, Ct));

        public async Task AnswerAsync(JsonElement next)
        {
            var question = next.GetProperty("question");
            var option = question.GetProperty("options").EnumerateArray().First().GetProperty("optionId").GetGuid();
            await Data(await client.PostAsJsonAsync($"/learning/v1/api/vocabulary/questions/{question.GetProperty("id").GetGuid()}/answer",
                new { studentId = student, optionId = option, elapsedMs = 800, localDate = Today, tzOffsetMinutes = 0 }, Ct));
        }

        public async Task<int> CreditedAsync()
        {
            await using var db = Open();
            return await db.VocabDailyCredits.CountAsync(row => row.StudentId == student && row.LocalDate == Day, Ct);
        }

        public async Task<VocabPlanDay?> DayAsync()
        {
            await using var db = Open();
            var plan = await db.VocabPlans.AsNoTracking().SingleAsync(row => row.StudentId == student, Ct);
            return await new VocabPlanDayRepository(db).FindAsync(plan.Id, Day, Ct);
        }

        public async Task<DateTimeOffset?> CompletedAtAsync()
        {
            await using var db = Open();
            var plan = await db.VocabPlans.AsNoTracking().SingleAsync(row => row.StudentId == student, Ct);
            return (await new VocabPlanDayRepository(db).FindAsync(plan.Id, Day, Ct))?.CompletedAt;
        }

        /// <summary>Words learned today or finished in today's two groups.</summary>
        public async Task<HashSet<string>> TodayWordsAsync()
        {
            await using var db = Open();
            var plan = await db.VocabPlans.AsNoTracking().SingleAsync(row => row.StudentId == student, Ct);
            var day = (await new VocabPlanDayRepository(db).FindAsync(plan.Id, Day, Ct))!;
            return [.. day.Tasks!.LearnedWords, .. day.Tasks.FillReviewed.Select(key => key.WordKey),
                .. day.ReviewedInScope.Select(key => key.WordKey)];
        }

        private async Task<JsonElement> NextAsync(string mode) =>
            await Data(await client.PostAsJsonAsync($"{Root}/questions/next?localDate={Today}&tzOffsetMinutes=0", new { mode }, Ct));

        private LearningDbContext Open() => new(host.Services.GetRequiredService<LearningStorage>().Options(Caller));
    }

    private static string Meaning(string word) => word + " meaning";

    /// <summary>Unit one holds p1–p8; unit two holds u1, u2 and p1. Questions show the word as their prompt.</summary>
    private sealed class Catalog : ICatalogClient
    {
        private static readonly List<CatalogEntry> Entries =
        [
            .. Enumerable.Range(1, 8).Select(n => Entry($"p{n}", n == 1 ? ["one", "two"] : ["one"])),
            Entry("u1", ["two"]),
            Entry("u2", ["two"]),
        ];

        private static CatalogEntry Entry(string word, string[] units) => new(word, word, word, null, null, word + "-m", "noun",
            Meaning(word), Meaning(word), null, [.. units.Select(unit => new CatalogEntryPosition(unit, 1, null, null))]);

        public Task<CatalogEntryPage> GetEntriesAsync(string bookId, string? unitId, int page, int size, CancellationToken cancellationToken)
        {
            Assert.Equal("book", bookId);
            var entries = Entries.Where(entry => unitId is null || entry.Positions.Any(position => position.UnitId == unitId)).ToList();
            return Task.FromResult(new CatalogEntryPage(entries, 1, entries.Count, entries.Count));
        }

        public Task<IReadOnlyList<CatalogUnit>> GetUnitsAsync(string bookId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CatalogUnit>>([new CatalogUnit("one", 1, null, 8, 8), new CatalogUnit("two", 2, null, 3, 3)]);

        public Task<CatalogAudio> GetAudioAsync(string wordId, string bookId, string meaningId, string locale, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<VocabGeneratedQuestion?> GetLearningQuestionAsync(CatalogLearningQuestionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<VocabGeneratedQuestion?>(new(request.Types is ["ChineseToEnglish"]
                    ? VocabQuestionDirection.ChineseToEnglish : VocabQuestionDirection.EnglishToChinese, request.WordId,
                [new("right", true), new("wrong one", false), new("wrong two", false), new("wrong three", false)]));
    }

    private static async Task<JsonElement> Data(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data");
    }
}
