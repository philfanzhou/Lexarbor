using System.Collections.Concurrent;
using System.Text.Json;
using Lexarbor.Learning.Database;
using Lexarbor.Learning.Database.Repositories;
using Lexarbor.Learning.Domain.Calendar;
using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Services;
using Lexarbor.Learning.Service;
using Lexarbor.Service.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Service.Tests;

/// <summary>
/// How daily learning merges the plan scope with the notebook: order, the word-family quota,
/// when the quota lifts, and how an open slot is refilled. Each test reads the frozen roster.
/// </summary>
public sealed class DailySourceRulesTests : IAsyncDisposable
{
    private const string Caller = "daily-source-rules";
    private static readonly object Student = new { type = "student" };
    private readonly List<IAsyncDisposable> _hosts = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var host in Enumerable.Reverse(_hosts)) await host.DisposeAsync();
    }

    [Fact]
    public async Task SingleWordAlternatesAndCreditsOnlyAfterPracticeWithOneRating()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1")), dailyNewWords: 1);
        foreach (var direction in new[] { "EnglishToChinese", "ChineseToEnglish", "EnglishToChinese" })
        {
            Assert.False((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
            var next = await learner.NextNewAsync();
            var question = next.GetProperty("question");
            Assert.Equal("New", question.GetProperty("kind").GetString());
            Assert.Equal(direction, question.GetProperty("direction").GetString());
            Assert.Equal(question.GetProperty("id").GetGuid(), (await learner.NextNewAsync()).GetProperty("question").GetProperty("id").GetGuid());
            await learner.AnswerAsync(next);
            await learner.AnswerAsync(next);
        }
        Assert.True((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
        Assert.Equal(1, await learner.RatingCountAsync());
        Assert.Equal(3, Assert.Single((await learner.TasksAsync()).Practice).Answers);

        learner.NextDay();
        await learner.AnswerAsync(await learner.NextReviewAsync());
        Assert.False((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
        var reverse = await learner.NextReviewAsync();
        Assert.Equal("ChineseToEnglish", reverse.GetProperty("question").GetProperty("direction").GetString());
        await learner.AnswerAsync(reverse);
        Assert.True((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
        Assert.Equal(2, await learner.RatingCountAsync());
    }

    [Fact]
    public async Task MissesRepeatSoonerAndLeadExtraReviewWithoutAdditionalRatings()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3", "p4", "p5", "p6")), dailyNewWords: 6);
        await learner.AnswerAsync(await learner.NextNewAsync());
        await learner.AnswerAsync(await learner.NextNewAsync(), wrong: true);
        await learner.AnswerAsync(await learner.NextNewAsync());
        await learner.AnswerAsync(await learner.NextNewAsync());
        var repeat = await learner.NextNewAsync();
        Assert.Equal("p2", repeat.GetProperty("question").GetProperty("prompt").GetString());
        await learner.AnswerAsync(repeat);
        await learner.FinishGroupAsync();
        Assert.Equal(3, Assert.Single((await learner.TasksAsync()).Practice, item => item.Key.WordKey == "p2").Answers);
        var extra = await learner.NextExtraReviewAsync(Guid.NewGuid());
        Assert.Equal("p2", extra.GetProperty("question").GetProperty("prompt").GetString());
        await learner.AnswerAsync(extra);
        Assert.Equal(6, await learner.RatingCountAsync());
    }

    [Fact]
    public async Task UnavailableReverseFallsBackAndMissingChoicesCannotTrapTheDay()
    {
        var catalog = new SourceCatalog(Plan("p1")) { Unavailable = request => request.Types is ["ChineseToEnglish"] };
        var learner = await LearnerAsync(catalog, dailyNewWords: 1);
        await learner.AnswerAsync(await learner.NextNewAsync());
        var fallback = await learner.NextNewAsync();
        Assert.Equal("EnglishToChinese", fallback.GetProperty("question").GetProperty("direction").GetString());
        await learner.AnswerAsync(fallback);
        catalog.Unavailable = _ => true;
        await learner.FinishGroupAsync();
        Assert.True((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
        Assert.Equal(1, await learner.RatingCountAsync());
    }

    [Fact]
    public async Task RepeatedMissesStopAtThreeAndTwoAndDoNotMultiplyMemoryUpdates()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1")), dailyNewWords: 1);
        for (var i = 0; i < 3; i++)
        {
            var next = await learner.NextNewAsync();
            await learner.AnswerAsync(next, wrong: true);
            await learner.AnswerAsync(next, wrong: true);
            AssertProgress(await learner.TodayAsync(), i + 1, 3);
        }
        Assert.True((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
        Assert.Equal("done", (await learner.NextNewAsync()).GetProperty("status").GetString());
        learner.NextDay();
        for (var i = 0; i < 2; i++)
        {
            await learner.AnswerAsync(await learner.NextReviewAsync(), unknown: true);
            AssertProgress(await learner.TodayAsync(), i + 1, 2);
        }
        Assert.True((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
        Assert.Equal("done", (await learner.NextReviewAsync()).GetProperty("status").GetString());
        Assert.Equal(2, await learner.RatingCountAsync());
    }

    private static void AssertProgress(JsonElement today, int answered, int target)
    {
        var progress = today.GetProperty("dailyWords");
        Assert.Equal(answered, progress.GetProperty("counted").GetInt32());
        Assert.Equal(target, progress.GetProperty("target").GetInt32());
    }

    [Theory]
    [InlineData(false, false, ReviewRating.Good)]
    [InlineData(true, false, ReviewRating.Hard)]
    [InlineData(false, true, ReviewRating.Again)]
    [InlineData(true, true, ReviewRating.Again)]
    public async Task DailyGradeRevisesOneEventFromTheOriginalCard(bool secondMiss, bool lastMiss, ReviewRating expected)
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1")), dailyNewWords: 1);
        await learner.AnswerAsync(await learner.NextNewAsync());
        await learner.AnswerAsync(await learner.NextNewAsync(), wrong: secondMiss);
        var final = await learner.NextNewAsync();
        await learner.AnswerAsync(final, wrong: lastMiss);
        await learner.AnswerAsync(final, wrong: !lastMiss);
        await learner.AssertScheduleAsync(expected);
        await learner.AnswerAsync(await learner.NextExtraReviewAsync(Guid.NewGuid()), wrong: true);
        await learner.AssertScheduleAsync(expected);
        AssertProgress(await learner.TodayAsync(), 4, 3);
    }

    [Theory]
    [InlineData(false, 6)]
    [InlineData(true, 4)]
    public async Task DifferentMeaningsCountEachAnswerAndFinishTogether(bool upgradeAfterFirstAnswer, int answers)
    {
        var entries = Plan("p1");
        entries.Add(entries[0] with { MeaningId = "p1-m2", Meaning = "second meaning", MeaningKey = "second meaning" });
        var learner = await LearnerAsync(new SourceCatalog(entries), dailyNewWords: 1);
        for (var i = 0; i < answers; i++)
        {
            Assert.False((await learner.TodayAsync()).GetProperty("dayCompleted").GetBoolean());
            await learner.AnswerAsync(await learner.NextNewAsync());
            if (i == 0 && upgradeAfterFirstAnswer) await learner.RestorePrePracticeSnapshotAsync();
        }
        var today = await learner.TodayAsync();
        Assert.True(today.GetProperty("dayCompleted").GetBoolean());
        AssertProgress(today, upgradeAfterFirstAnswer ? 3 : 6, upgradeAfterFirstAnswer ? 3 : 6);
        Assert.Equal(2, await learner.RatingCountAsync());
    }

    [Fact]
    public async Task UpgradeSettlesAnOldOpenWordWithoutRequiringExtraAnswers()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1")), dailyNewWords: 1);
        for (var i = 0; i < 3; i++) await learner.AnswerAsync(await learner.NextNewAsync(), wrong: true);
        await learner.RestoreOpenWordAsync();
        var today = await learner.TodayAsync();
        AssertProgress(today, 3, 3);
        Assert.True(today.GetProperty("dayCompleted").GetBoolean());
        Assert.Equal("done", (await learner.NextNewAsync()).GetProperty("status").GetString());
        Assert.Equal(1, await learner.RatingCountAsync());
    }

    [Fact]
    public async Task ManualWordsComeFirstThenAThirdForFamilyWordsThenThePlan()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3", "p4", "p5", "p6")), dailyNewWords: 6);
        await learner.AddNotebookAsync(Manual("m1"), Family("f1"), Family("f2"), Family("f3"), Family("f4"));

        await learner.NextNewAsync();

        // max(1, 6 / 3) = 2 family words while plan words remain; each group keeps its own order.
        Assert.Equal(["m1", "f1", "f2", "p1", "p2", "p3"], await learner.RosterAsync());
    }

    [Fact]
    public async Task FamilyWordsAreNotLimitedOnceThePlanHasNothingLeftToLearn()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1")), dailyNewWords: 6);
        await learner.AddNotebookAsync(Manual("m1"), Family("f1"), Family("f2"), Family("f3"), Family("f4"));
        await learner.AddCardAsync("p1", Meaning("p1"));

        await learner.NextNewAsync();

        Assert.Equal(["m1", "f1", "f2", "f3", "f4"], await learner.RosterAsync());
    }

    [Fact]
    public async Task AFamilyWordThePlanCoversUsesNoQuotaAndIsLearnedAtThePlanLocation()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3")), dailyNewWords: 3);
        await learner.AddNotebookAsync(Family("f1"), Family("f2"), Family("p3", Meaning("p3")));

        await learner.NextNewAsync();

        // max(1, 3 / 3) = 1: f1 takes the family slot and f2 waits. p3 keeps its notebook place among
        // the plan words, ahead of the plan's own order.
        Assert.Equal(["f1", "p3", "p1"], await learner.RosterAsync());
        var covered = Assert.Single((await learner.TasksAsync()).NewWords, word => word.WordKey == "p3");
        Assert.Equal(("book", "one", "p3", (bool?)false), (covered.BookId, covered.UnitId, covered.WordId, covered.UsesFamilyQuota));
    }

    [Fact]
    public async Task AManualWordWithAFamilySourceUsesNoQuota()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3")), dailyNewWords: 3);
        await learner.AddNotebookAsync(Family("m1", familyOnly: false), Family("f1"), Family("f2"));

        await learner.NextNewAsync();

        Assert.Equal(["m1", "f1", "p1"], await learner.RosterAsync());
    }

    [Fact]
    public async Task AnOpenSlotIsRefilledWithinTheQuotaWhilePlanWordsRemain()
    {
        var catalog = new SourceCatalog(Plan("p1", "p2")) { Unavailable = request => request.MeaningId == "p1-m" };
        var learner = await LearnerAsync(catalog, dailyNewWords: 2);
        await learner.AddNotebookAsync(Family("f1"), Family("f2"));

        await learner.NextNewAsync();
        Assert.Equal(["f1", "p1"], await learner.RosterAsync());
        await learner.AnswerAsync(await learner.NextNewAsync());

        // p1 gives no question. f1 already used the only family slot, so p2 takes the open place.
        var next = await learner.NextNewAsync();
        Assert.Equal("p2", next.GetProperty("question").GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task TheQuotaLiftsWhenTheLastPlanWordsGiveNoQuestion()
    {
        var catalog = new SourceCatalog(Plan("p1")) { Unavailable = request => request.MeaningId == "p1-m" };
        var learner = await LearnerAsync(catalog, dailyNewWords: 2);
        await learner.AddNotebookAsync(Family("f1"), Family("f2"));

        await learner.NextNewAsync();
        Assert.Equal(["f1", "p1"], await learner.RosterAsync());
        await learner.AnswerAsync(await learner.NextNewAsync());

        var next = await learner.NextNewAsync();
        Assert.Equal("f2-w", next.GetProperty("question").GetProperty("prompt").GetString());
    }

    [Fact]
    public async Task ExtraLearningUsesTheSameOrderAndQuota()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3", "p4", "p5", "p6")), dailyNewWords: 3);
        await learner.AddNotebookAsync(Manual("m1"));

        // Finish the day: m1 and two plan words.
        await learner.FinishGroupAsync();
        await learner.AddNotebookAsync(Manual("m2"), Family("f1"), Family("f2"));

        var extra = await learner.NextExtraAsync();

        Assert.Equal("m2-w", extra.GetProperty("question").GetProperty("prompt").GetString());
        var batch = Assert.Single((await learner.TasksAsync()).ExtraBatches);
        Assert.Equal(["m2", "f1", "p3"], batch.Words.Select(word => word.WordKey).Distinct().ToArray());
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(25, 50)]
    public async Task ExtraReviewAddsCreditWithoutChangingTheDailyTarget(int priorWords, int required)
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan(Enumerable.Range(0, 52).Select(n => $"plan{n:D2}").ToArray())), dailyNewWords: 25);
        if (priorWords > 0)
        {
            await learner.FinishGroupAsync();
            learner.NextDay();
        }
        var total = 75 + priorWords * 2;
        AssertProgress(await learner.TodayAsync(), 0, total);
        var reviewing = false;
        for (var i = 0; i < total; i++)
        {
            var next = reviewing ? await learner.NextReviewAsync() : await learner.NextNewAsync();
            if (!reviewing && next.GetProperty("status").GetString() == "done")
            {
                reviewing = true;
                next = await learner.NextReviewAsync();
            }
            Assert.Equal("question", next.GetProperty("status").GetString());
            await learner.AnswerAsync(next, wrong: i % 5 == 1, unknown: i % 5 == 2, elapsedMs: i % 5 == 3 ? 12000 : 800);
            var progress = await learner.TodayAsync();
            AssertProgress(progress, i + 1, total);
            Assert.Equal(i + 1 == total, progress.GetProperty("dayCompleted").GetBoolean());
        }
        var before = await learner.TodayAsync();
        Assert.True(before.GetProperty("dayCompleted").GetBoolean());
        Assert.Equal(50, before.GetProperty("extraReviewBatchSize").GetInt32());
        var batchId = Guid.NewGuid();
        var first = await learner.NextExtraReviewAsync(batchId);
        var alias = Guid.NewGuid();
        var resumed = await learner.NextExtraReviewAsync(alias);
        Assert.Equal(first.GetProperty("question").GetProperty("id").GetGuid(), resumed.GetProperty("question").GetProperty("id").GetGuid());
        var prompts = new HashSet<string>();
        for (var n = 0; n < required; n++)
        {
            var next = await learner.NextExtraReviewAsync(alias);
            var batch = next.GetProperty("extraBatch");
            Assert.Equal(batchId, batch.GetProperty("id").GetGuid());
            Assert.Equal(required, batch.GetProperty("required").GetInt32());
            Assert.Equal(n, batch.GetProperty("completed").GetInt32());
            var question = next.GetProperty("question");
            Assert.Equal("Review", question.GetProperty("kind").GetString());
            Assert.True(prompts.Add(question.GetProperty("prompt").GetString()!));
            var progress = (await learner.AnswerAsync(next)).GetProperty("extraBatch");
            Assert.Equal(batchId, progress.GetProperty("id").GetGuid());
            Assert.Equal(n + 1, progress.GetProperty("completed").GetInt32());
            Assert.Equal(n + 1 == required, progress.GetProperty("completedAt").ValueKind == JsonValueKind.String);
            if (n == 0)
                Assert.Equal(progress.GetRawText(), (await learner.AnswerAsync(next)).GetProperty("extraBatch").GetRawText());
        }
        var done = await learner.NextExtraReviewAsync(batchId);
        Assert.Equal("extra-batch-completed", done.GetProperty("reason").GetString());
        var after = await learner.TodayAsync();
        AssertProgress(after, total + required, total);
        Assert.Equal(before.GetProperty("newWords").GetRawText(), after.GetProperty("newWords").GetRawText());
        Assert.Equal(before.GetProperty("learning").GetRawText(), after.GetProperty("learning").GetRawText());
        Assert.Equal(before.GetProperty("completedAt").GetString(), after.GetProperty("completedAt").GetString());
        Assert.Equal(required, after.GetProperty("extraReviewBatch").GetProperty("completed").GetInt32());
        Assert.Equal(0, (await learner.NextExtraReviewAsync(Guid.NewGuid())).GetProperty("extraBatch").GetProperty("completed").GetInt32());
        var replay = (await learner.AnswerAsync(first)).GetProperty("extraBatch");
        Assert.Equal(batchId, replay.GetProperty("id").GetGuid());
        Assert.Equal(required, replay.GetProperty("completed").GetInt32());
        Assert.Equal(JsonValueKind.String, replay.GetProperty("completedAt").ValueKind);
    }

    [Fact]
    public async Task NextDayAssignedReviewAndOpenExtraReviewKeepTheirOwnQuestionAndProgress()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3")), dailyNewWords: 1);
        await learner.FinishGroupAsync();
        var batchId = Guid.NewGuid();
        var extra = await learner.NextExtraReviewAsync(batchId);
        var extraQuestion = extra.GetProperty("question").GetProperty("id").GetGuid();

        learner.NextDay();
        await learner.AnswerAsync(await learner.NextNewAsync());
        // The learning queue borrows today's review to space the new word.
        var daily = await learner.NextNewAsync();
        Assert.Equal("Review", daily.GetProperty("question").GetProperty("kind").GetString());
        var dailyQuestion = daily.GetProperty("question").GetProperty("id").GetGuid();
        Assert.NotEqual(extraQuestion, dailyQuestion);
        Assert.Equal(dailyQuestion, (await learner.NextReviewAsync()).GetProperty("question").GetProperty("id").GetGuid());
        await learner.AnswerAsync(daily);
        await learner.FinishGroupAsync();
        await learner.FinishGroupAsync("review");
        var resumed = await learner.NextExtraReviewAsync(batchId);
        Assert.Equal(extraQuestion, resumed.GetProperty("question").GetProperty("id").GetGuid());
        Assert.Equal(0, resumed.GetProperty("extraBatch").GetProperty("completed").GetInt32());
        await learner.AnswerAsync(resumed);
        var progress = (await learner.TodayAsync()).GetProperty("extraReviewBatch");
        Assert.Equal(1, progress.GetProperty("completed").GetInt32());
        Assert.Equal(batchId, progress.GetProperty("id").GetGuid());
        Assert.Equal("extra-batch-completed", (await learner.NextExtraReviewAsync(batchId)).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task TwoDevicesShareOneExtraReviewQuestionAndOneBatch()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2")), dailyNewWords: 1);
        await learner.FinishGroupAsync();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var issued = await Task.WhenAll(ids.Select(learner.NextExtraReviewAsync));
        Assert.Equal(issued[0].GetProperty("question").GetProperty("id").GetGuid(), issued[1].GetProperty("question").GetProperty("id").GetGuid());
        Assert.Single((await learner.TasksAsync()).ExtraReviewBatches);
        await learner.AnswerAsync(issued[0]);
        foreach (var id in ids)
            Assert.Equal("extra-batch-completed", (await learner.NextExtraReviewAsync(id)).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task UnavailableLearnedWordsYieldAnEmptyReviewBatchEvenWithNewWordsInScope()
    {
        var catalog = new SourceCatalog(Plan("p1", "p2"));
        var learner = await LearnerAsync(catalog, dailyNewWords: 1);
        await learner.FinishGroupAsync();
        catalog.Unavailable = _ => true;
        var next = await learner.NextExtraReviewAsync(Guid.NewGuid());
        Assert.Equal("no-reviewable-words", next.GetProperty("reason").GetString());
        Assert.Equal(0, next.GetProperty("extraBatch").GetProperty("required").GetInt32());
    }

    [Fact]
    public async Task ACreatedCardRecordsWhereAndFromWhichSourceItWasLearned()
    {
        var learner = await LearnerAsync(new SourceCatalog(Plan("p1", "p2", "p3")), dailyNewWords: 4);
        await learner.AddNotebookAsync(Manual("m1"), Family("f1"), Family("p3", Meaning("p3")));

        for (var answered = 0; answered < 4; answered++) await learner.AnswerAsync(await learner.NextNewAsync());

        Assert.Equal(new Dictionary<string, (string, string, string, VocabularySourceKind?)>
        {
            ["m1"] = ("other", "m1-w", "m1-other-m", VocabularySourceKind.Notebook),
            ["f1"] = ("other", "f1-w", "f1-other-m", VocabularySourceKind.NotebookFamily),
            // Learned at the plan's location, but it came from the notebook.
            ["p3"] = ("book", "p3", "p3-m", VocabularySourceKind.NotebookFamily),
            ["p1"] = ("book", "p1", "p1-m", VocabularySourceKind.Plan),
        }, await learner.LocationsAsync());
    }

    [Fact]
    public async Task ANotebookWordLearnedAtItsNotebookLocationKeepsTheNotebookSource()
    {
        var catalog = new SourceCatalog(Plan("p1")) { Unavailable = request => request is { BookId: "book", MeaningId: "p1-m" } };
        var learner = await LearnerAsync(catalog, dailyNewWords: 1);
        await learner.AddNotebookAsync(Manual("p1", Meaning("p1")));

        await learner.AnswerAsync(await learner.NextNewAsync());

        Assert.Equal(("other", "p1-w", "p1-other-m", (VocabularySourceKind?)VocabularySourceKind.Notebook),
            (await learner.LocationsAsync())["p1"]);
    }

    [Fact]
    public async Task AReviewUsesTheSavedLocationWhateverQuestionsCameLater()
    {
        var catalog = new SourceCatalog(Plan("p1"));
        var learner = await LearnerAsync(catalog, dailyNewWords: 1);
        await learner.AnswerAsync(await learner.NextNewAsync());
        await learner.AddLaterQuestionAsync("p1", "expired-elsewhere", answered: false);
        await learner.AddLaterQuestionAsync("p1", "answered-elsewhere", answered: true);
        learner.NextDay();

        var review = await learner.NextReviewAsync();

        Assert.Equal("question", review.GetProperty("status").GetString());
        Assert.Equal(("book", "p1-m"), (catalog.Requests.Last().BookId, catalog.Requests.Last().MeaningId));
    }

    [Fact]
    public async Task TheLatestAnsweredLocationStandsInWithoutMovingTheSavedOne()
    {
        var catalog = new SourceCatalog(Plan("p1"));
        var learner = await LearnerAsync(catalog, dailyNewWords: 1);
        await learner.AnswerAsync(await learner.NextNewAsync());
        await learner.AddLaterQuestionAsync("p1", "answered-elsewhere", answered: true);
        await learner.AddLaterQuestionAsync("p1", "expired-elsewhere", answered: false);
        learner.NextDay();
        catalog.Unavailable = request => request.BookId == "book";

        var review = await learner.NextReviewAsync();

        Assert.Equal("question", review.GetProperty("status").GetString());
        Assert.Equal("answered-elsewhere", catalog.Requests.Last().BookId);
        Assert.Equal("book", (await learner.LocationsAsync())["p1"].Item1);
    }

    private static List<CatalogEntry> Plan(params string[] words) => words.Select(word =>
        new CatalogEntry(word, word, word, null, null, word + "-m", "noun", Meaning(word), Meaning(word), null, [new("one", 1, null, null)]))
        .ToList();

    private static string Meaning(string word) => word + " meaning";

    private static NotebookSeed Manual(string word, string? meaning = null) => new(word, meaning ?? Meaning(word), FamilyOnly: false, WithFamily: false);

    private static NotebookSeed Family(string word, string? meaning = null, bool familyOnly = true) =>
        new(word, meaning ?? Meaning(word), familyOnly, WithFamily: true);

    private async Task<Learner> LearnerAsync(SourceCatalog catalog, int dailyNewWords)
    {
        var clock = new Clock();
        var factory = new VocabularyWebApplicationFactory();
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ICatalogClient>(catalog);
            services.AddSingleton<IVocabularyNotebookCatalog>(new EmptyNotebookCatalog());
            services.AddSingleton<TimeProvider>(clock);
        }));
        _hosts.Add(factory);
        _hosts.Add(host);
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", await host.SeedKeyAsync(Caller, catalog: false, learning: true));
        var student = Guid.NewGuid();
        (await client.PutAsync($"/learning/v1/learners/{student}", null, Ct)).EnsureSuccessStatusCode();
        var learner = new Learner(host, client, student, clock);
        await Data(await client.PostAsJsonAsync($"{learner.Root}/plans",
            new { actor = Student, bookId = "book", unitIds = new[] { "one" }, dailyNewWords }, Ct));
        return learner;
    }

    private sealed record NotebookSeed(string Word, string Meaning, bool FamilyOnly, bool WithFamily);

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
        private DateTimeOffset _addedAt = DateTimeOffset.UtcNow.AddHours(-1);

        public string Root { get; } = $"/learning/v1/api/vocabulary/students/{student}";

        public async Task AddNotebookAsync(params NotebookSeed[] seeds)
        {
            await using var db = Open();
            var notebook = new VocabNotebookRepository(db);
            foreach (var seed in seeds)
            {
                _addedAt = _addedAt.AddSeconds(1);
                var item = new VocabNotebookItem
                {
                    Id = Guid.NewGuid(),
                    StudentId = student,
                    WordKey = seed.Word,
                    MeaningKey = seed.Meaning,
                    Word = seed.Word,
                    Meaning = seed.Meaning,
                    Status = VocabNotebookItemStatus.Ready,
                    BookId = "other",
                    WordId = seed.Word + "-w",
                    MeaningId = seed.Word + "-other-m",
                    FamilyOnly = seed.FamilyOnly,
                    AddedBy = VocabNotebookActorType.Student,
                    AddedAt = _addedAt,
                    UpdatedAt = _addedAt,
                };
                if (seed.WithFamily) item.AttachFamily(new("root", "root", "root-w", "derived_noun", "outgoing"));
                await notebook.AddAsync(item, Ct);
            }
            await db.SaveChangesAsync(Ct);
        }

        public async Task AddCardAsync(string word, string meaning)
        {
            await using var db = Open();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO vocab_memory_card(student_id, word_key, meaning_key, state, due_at, reps, lapses, last_reviewed_at,
                    first_learned_at, version)
                VALUES ({student}, {word}, {meaning}, 2, now() + interval '30 days', 1, 0, now(), now(), 1)
                """, Ct);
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

        public async Task<JsonElement> TodayAsync() => await Data(await client.GetAsync($"{Root}/today?localDate={Today}&tzOffsetMinutes=0", Ct));

        public async Task<JsonElement> NextExtraReviewAsync(Guid batchId) => await Data(await client.PostAsJsonAsync(
            $"{Root}/questions/next?localDate={Today}&tzOffsetMinutes=0", new { mode = "extra-review", extraBatchId = batchId }, Ct));

        public Task<JsonElement> NextExtraAsync() => NextAsync("extra");

        public async Task<JsonElement> AnswerAsync(JsonElement next, bool wrong = false, bool unknown = false, int elapsedMs = 800)
        {
            var question = next.GetProperty("question");
            var option = question.GetProperty("options")[wrong ? 1 : 0].GetProperty("optionId").GetGuid();
            return await Data(await client.PostAsJsonAsync($"/learning/v1/api/vocabulary/questions/{question.GetProperty("id").GetGuid()}/answer",
                new { studentId = student, optionId = unknown ? (Guid?)null : option, unknown, elapsedMs, localDate = Today, tzOffsetMinutes = 0 }, Ct));
        }

        public async Task RestoreOpenWordAsync()
        {
            await using var db = Open();
            var plan = await db.VocabPlans.AsNoTracking().SingleAsync(row => row.StudentId == student, Ct);
            var day = await db.VocabPlanDays.SingleAsync(row => row.PlanId == plan.Id && row.LocalDate == Day, Ct);
            var snapshot = System.Text.Json.Nodes.JsonNode.Parse(day.DailyTasks!)!.AsObject();
            snapshot.Remove(nameof(VocabDailyTasks.FixedPractice));
            snapshot[nameof(VocabDailyTasks.LearnedWords)] = new System.Text.Json.Nodes.JsonArray();
            day.NewWordsLearned = 0;
            day.CompletedAt = null;
            day.DailyTasks = snapshot.ToJsonString();
            await db.SaveChangesAsync(Ct);
        }

        public async Task RestorePrePracticeSnapshotAsync()
        {
            await using var db = Open();
            var plan = await db.VocabPlans.AsNoTracking().SingleAsync(row => row.StudentId == student, Ct);
            var day = await db.VocabPlanDays.SingleAsync(row => row.PlanId == plan.Id && row.LocalDate == Day, Ct);
            var snapshot = System.Text.Json.Nodes.JsonNode.Parse(day.DailyTasks!)!.AsObject();
            Assert.True(snapshot.Remove(nameof(VocabDailyTasks.Practice)));
            day.DailyTasks = snapshot.ToJsonString();
            await db.SaveChangesAsync(Ct);
        }

        public async Task AssertScheduleAsync(ReviewRating rating)
        {
            await using var db = Open();
            var card = await db.MemoryCards.SingleAsync(row => row.StudentId == student, Ct);
            var log = await db.MemoryReviewLogs.SingleAsync(row => row.StudentId == student, Ct);
            Assert.Equal((int)rating, log.Rating);
            Assert.Equal(1, card.Reps);
            Assert.Equal(log.DueAfter, card.DueAt);
            Assert.Equal(log.StabilityAfter, card.Stability);
            Assert.Equal(log.DifficultyAfter, card.Difficulty);
            Assert.Equal(log.ReviewedAt, card.LastReviewedAt);
        }

        public async Task<int> RatingCountAsync()
        {
            await using var db = Open();
            return await db.MemoryReviewLogs.CountAsync(row => row.StudentId == student, Ct);
        }

        public async Task<VocabDailyTasks> TasksAsync()
        {
            await using var db = Open();
            var plan = await db.VocabPlans.AsNoTracking().SingleAsync(row => row.StudentId == student, Ct);
            var day = await new VocabPlanDayRepository(db).FindAsync(plan.Id, Day, Ct);
            return day!.Tasks!;
        }

        /// <summary>The distinct words of today's new-word roster, in order.</summary>
        public async Task<string[]> RosterAsync() =>
            (await TasksAsync()).NewWords.Select(word => word.WordKey).Distinct().ToArray();

        public async Task<Dictionary<string, (string, string, string, VocabularySourceKind?)>> LocationsAsync()
        {
            await using var db = Open();
            return await db.VocabCardLocations.AsNoTracking().Where(row => row.StudentId == student)
                .ToDictionaryAsync(row => row.WordKey,
                    row => (row.BookId, row.WordId, row.MeaningId, (VocabularySourceKind?)row.Source), Ct);
        }

        /// <summary>A question for the word after it was learned, at another book.</summary>
        public async Task AddLaterQuestionAsync(string word, string bookId, bool answered)
        {
            await using var db = Open();
            var option = Guid.NewGuid();
            var options = JsonSerializer.Serialize(new[] { new { optionId = option.ToString("D"), text = "right" } });
            DateTimeOffset? answeredAt = answered ? DateTimeOffset.UtcNow.AddMinutes(1) : null;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO vocab_issued_question(id, student_id, kind, word_key, meaning_key, word_id, meaning_id, book_id,
                    direction, prompt, options_snapshot, correct_option_id, issued_at, expires_at, answered_at)
                VALUES ({Guid.NewGuid()}, {student}, 2, {word}, {Meaning(word)}, {word + "-x"}, {word + "-x-m"}, {bookId},
                    1, {word}, {options}, {option}, now() + interval '1 minute', now() + interval '2 minutes', {answeredAt})
                """, Ct);
            if (!answered)
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE vocab_issued_question SET expires_at = now() - interval '1 minute' WHERE book_id = {bookId}", Ct);
        }

        /// <summary>Moves to the next learning day, whose daily reviews include every learned card.</summary>
        public void NextDay() => clock.Now = clock.Now.AddDays(1);

        public Task<JsonElement> NextReviewAsync() => NextAsync("review");

        private async Task<JsonElement> NextAsync(string mode) =>
            await Data(await client.PostAsJsonAsync($"{Root}/questions/next?localDate={Today}&tzOffsetMinutes=0", new { mode }, Ct));

        private LearningDbContext Open() =>
            new(host.Services.GetRequiredService<LearningStorage>().Options(Caller));
    }

    private sealed class SourceCatalog(List<CatalogEntry> entries) : ICatalogClient
    {
        public Func<CatalogLearningQuestionRequest, bool> Unavailable { get; set; } = _ => false;
        public ConcurrentQueue<CatalogLearningQuestionRequest> Requests { get; } = new();

        public Task<CatalogEntryPage> GetEntriesAsync(string bookId, string? unitId, int page, int size, CancellationToken cancellationToken)
        {
            Assert.Equal("book", bookId);
            return Task.FromResult(new CatalogEntryPage(entries, 1, entries.Count, entries.Count));
        }

        public Task<IReadOnlyList<CatalogUnit>> GetUnitsAsync(string bookId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CatalogUnit>>([new CatalogUnit("one", 1, null, entries.Count, entries.Count)]);

        public Task<CatalogAudio> GetAudioAsync(string wordId, string bookId, string meaningId, string locale, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<VocabGeneratedQuestion?> GetLearningQuestionAsync(CatalogLearningQuestionRequest request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            if (Unavailable(request)) return Task.FromResult<VocabGeneratedQuestion?>(null);
            return Task.FromResult<VocabGeneratedQuestion?>(new(request.Types is ["ChineseToEnglish"]
                    ? VocabQuestionDirection.ChineseToEnglish : VocabQuestionDirection.EnglishToChinese, request.WordId,
                [new("right", true), new("wrong one", false), new("wrong two", false), new("wrong three", false)]));
        }
    }

    private sealed class EmptyNotebookCatalog : IVocabularyNotebookCatalog
    {
        public Task<IReadOnlyList<VocabCatalogMeaning>> SearchAsync(string keyword, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VocabCatalogMeaning>>([]);

        public Task<VocabMeaningSubmission> SubmitAsync(string word, string? partOfSpeech, string meaning, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<VocabMeaningSubmission>> LookupAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VocabMeaningSubmission>>([]);
    }

    private static async Task<JsonElement> Data(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data");
    }
}
