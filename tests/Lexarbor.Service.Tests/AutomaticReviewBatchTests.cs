using System.Text.Json;
using Lexarbor.Database.Repositories;
using Lexarbor.Domain.Models;
using Lexarbor.Host.Integration;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Service.Tests;

public sealed partial class AutomaticReviewClientTests
{
    [Theory]
    [InlineData("go → went", "去", "去", "OK")]
    [InlineData("give (sb. sth.", "给予", "给予", "OK")]
    [InlineData("learn v.", "学习", "学习", "OK")]
    [InlineData("abbrevation", "缩写", "缩写", "应拼作 abbreviation")]
    [InlineData("high crop yeild", "高产量", "高产量", "应为 high crop yield")]
    [InlineData("information digest", "消化信息", "信息摘要", "更正释义")]
    [InlineData("information digest", "消化信息", "整理资料", "可能是 digest information")]
    public async Task SuspiciousApprovalCannotBeStagedButAnExplicitRejectionCan(string word, string original, string revised, string comment)
    {
        using var clients = new HttpFactory(new Handler());
        var client = new AutomaticReviewClient(clients, new Clock());
        var submission = new MeaningSubmission { Id = "id", Word = word, Meaning = original };
        var settings = new ReviewAssistantOptions { Endpoint = "https://review.example.test/v1", Model = "test" };
        var item = client.BatchItem(submission, "attempt", settings);
        var decision = Decision(original == revised ? "accept" : "revise", revised, comment: comment);
        Assert.Equal("invalid_response", item.Validate(decision).FailureCode);
        Assert.Equal("reject", item.Validate(Decision("reject", comment: comment)).Review!.Verdict);
        using var single = new HttpFactory(new Handler { Respond = (_, _) => Task.FromResult(Completion(decision)) });
        Assert.Null((await new AutomaticReviewClient(single, new Clock()).ReviewAsync(submission, "attempt", settings, Ct)).Review);
    }

    [Fact]
    public async Task UnsafeApprovalsRetryAloneAndNeverPublishTheBadBatch()
    {
        await using var f = await Fixture.Create();
        await f.Submit("go → went");
        await f.Submit("broken (");
        await f.Submit("give (sb.) sth.");
        f.Http.Respond = (_, _) => Task.FromResult(Completion(BatchDecisions(f)));
        Assert.Equal(3, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal(MeaningSubmissionStatus.Approved, (await f.Read("give (sb.) sth.")).Status);
        Assert.Equal(2, (await f.Status()).PendingCount);
        Assert.Equal(0, await f.BatchWorker().RunAsync(Ct));
        f.Clock.Now += 8001;
        f.Http.Respond = (_, _) => Task.FromResult(Completion(Decision("reject", comment: "请核对原图")));
        Assert.Equal(1, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal(1, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal(0, (await f.Status()).PendingCount);
        Assert.All(f.Http.Proposals.Skip(1), p => Assert.True(p.TryGetProperty("word", out _)));
        Assert.All(f.Http.Instructions.Skip(1), text => Assert.Contains("independent retry", text));
        await using var db = f.Open();
        Assert.Equal(1, await db.Vocabularies.CountAsync(Ct));
        Assert.Equal(2, await db.MeaningSubmissionAiReviews.CountAsync(r => r.Verdict == "reject", Ct));
    }

    [Fact]
    public async Task OnlyUneditedNewReviewDefaultsAreEligibleForNaturalSpeech()
    {
        await using var f = await Fixture.Create();
        await f.Submit("panorama");
        await f.Worker.RunBatchAsync(Ct);
        var id = (await f.Read("panorama")).ResultWordId!;
        await using var db = f.Open();
        var catalog = new EnrichmentExecutionRepository(db, new EnrichmentTaskRepository(db, f.Clock), f.Clock);
        var key = new EnrichmentTargetKey(id, null, AudioLocale.EnGb, EnrichmentStep.Prepare);
        Assert.True((await catalog.ReadAsync(key, Ct))!.Request.ReviewedDefaultPhonetic);
        await db.Vocabularies.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.PhoneticUk, "manual"), Ct);
        Assert.False((await catalog.ReadAsync(key, Ct))!.Request.ReviewedDefaultPhonetic);
        await db.Vocabularies.Where(w => w.Id == id).ExecuteUpdateAsync(s => s.SetProperty(w => w.PhoneticUk, "ai-uk")
            .SetProperty(w => w.UpdatedAt, w => w.CreatedAt.AddSeconds(1)), Ct);
        Assert.False((await catalog.ReadAsync(key, Ct))!.Request.ReviewedDefaultPhonetic);
    }

    [Fact]
    public async Task BatchReviewProcessesSixSubmissionsInOneRequestAndDrainsRemainder()
    {
        await using var f = await Fixture.Create();
        for (var i = 0; i < 7; i++) await f.Submit("word" + i);
        f.Http.Respond = (_, _) => Task.FromResult(Completion(BatchDecisions(f)));
        Assert.Equal(6, await f.BatchWorker().RunAsync(Ct)); Assert.Equal(1, f.Http.Calls);
        Assert.Equal(1, (await f.Status()).PendingCount);
        f.Http.Respond = (_, _) => Task.FromResult(Completion(Decision()));
        Assert.Equal(1, await f.BatchWorker().RunAsync(Ct)); Assert.Equal(2, f.Http.Calls);
        Assert.Equal(0, (await f.Status()).PendingCount);
        await using var db = f.Open();
        Assert.Equal(7, await db.MeaningSubmissionAiReviews.CountAsync(Ct));
        Assert.Equal(2, await db.AiRequestBatches.CountAsync(Ct)); Assert.Equal(7, await db.AiRequestBatchMembers.CountAsync(Ct));
    }
    [Fact]
    public async Task BatchReviewPersistsAllValidResultsBeforePublicationAndRestartReusesThem()
    {
        await using var f = await Fixture.Create(); await f.Submit("first"); await f.Submit("second");
        f.Http.Respond = (_, _) => Task.FromResult(Completion(BatchDecisions(f)));
        f.Fault.Enabled = true;
        Assert.Equal(2, await f.BatchWorker().RunAsync(Ct));
        await using (var db = f.Open()) Assert.Equal(2, await db.MeaningSubmissionAutoReviews.CountAsync(r => r.ValidatedReviewJson != null, Ct));
        f.Fault.Enabled = false; f.Clock.Now += 8001;
        Assert.Equal(2, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal(1, f.Http.Calls); Assert.Equal(0, (await f.Status()).PendingCount);
    }
    [Fact]
    public async Task BatchReviewPartialResponseOnlyRetriesMissingSubmission()
    {
        await using var f = await Fixture.Create(); await f.Submit("first"); await f.Submit("second");
        f.Http.Respond = (_, _) => Task.FromResult(Completion(BatchDecisions(f, 1)));
        Assert.Equal(2, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal(1, (await f.Status()).PendingCount);
        Assert.Equal(0, await f.BatchWorker().RunAsync(Ct));
        f.Clock.Now += 8001;
        f.Http.Respond = (_, _) => Task.FromResult(Completion(Decision()));
        Assert.Equal(1, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal(2, f.Http.Calls); Assert.Equal(0, (await f.Status()).PendingCount);
        await using var db = f.Open(); Assert.Equal(2, await db.MeaningSubmissionAiReviews.CountAsync(Ct));
    }
    [Fact]
    public async Task BatchReviewManualDecisionWinsWithoutDiscardingSiblingOrLateHistory()
    {
        await using var f = await Fixture.Create(); await f.Submit("first"); await f.Submit("second");
        f.Http.Respond = async (_, _) =>
        {
            await using var db = f.Open(); await f.Service(db).Submissions.RejectAsync(f.Ids["first"], "Manual wins", Ct);
            return Completion(BatchDecisions(f));
        };
        Assert.Equal(2, await f.BatchWorker().RunAsync(Ct));
        Assert.Equal("Manual wins", (await f.Read("first")).ReviewComment);
        Assert.Equal(MeaningSubmissionStatus.Approved, (await f.Read("second")).Status);
        await using var verify = f.Open();
        Assert.Equal(2, await verify.MeaningSubmissionAiReviews.CountAsync(Ct));
        Assert.Equal(1, await verify.MeaningSubmissionAiReviews.CountAsync(r => r.Applied, Ct));
    }

    [Fact]
    public async Task BatchReviewCancellationDuringPublicationRetainsEveryValidatedConclusionWithoutApplying()
    {
        await using var f = await Fixture.Create(); await f.Submit("first"); await f.Submit("second");
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        f.Fault.Cancel = cancelled;
        f.Http.Respond = (_, _) => Task.FromResult(Completion(BatchDecisions(f)));
        Assert.Equal(2, await f.BatchWorker().RunAsync(cancelled.Token));
        Assert.True(f.Fault.Triggered); Assert.Equal(1, f.Http.Calls);
        await using var db = f.Open();
        Assert.Equal(2, await db.MeaningSubmissionAiReviews.CountAsync(Ct));
        Assert.Equal(0, await db.MeaningSubmissionAiReviews.CountAsync(r => r.Applied, Ct));
        Assert.Equal(2, (await f.Status()).PendingCount);
    }

    private static string BatchDecisions(Fixture f, int count = 6) => JsonSerializer.Serialize(new
    {
        results = f.Http.Proposals.Last().GetProperty("items").EnumerateArray().Reverse().Take(count).Select(item => new
        { id = item.GetProperty("id").GetString(), result = JsonSerializer.Deserialize<JsonElement>(Decision()) })
    });
}
