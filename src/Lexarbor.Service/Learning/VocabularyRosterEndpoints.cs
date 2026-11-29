using Lexarbor.Learning.Database.Repositories;
using Lexarbor.Learning.Domain.Calendar;
using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Services;
using Lexarbor.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Lexarbor.Learning.Service;

public static class VocabularyRosterEndpoints
{
    private sealed record Summary(Guid StudentId, DateOnly LocalDate, int TzOffsetMinutes, int VocabularySize, int DueReviews,
        int ErrorProneTotal, VocabularyOverviewResponse.PlanDto? Plan, VocabularyCheckInResponse.DataDto CheckIns, VocabularyPlanStats? Progress);
    public sealed record Request(Guid[]? StudentIds);

    public static void MapVocabularyRoster(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/api/vocabulary/roster/summary", ReadAsync);

    private static async Task<IResult> ReadAsync(Request request, VocabularyRosterRepository db, VocabularyCheckInRepository checkInRepository,
        VocabularyCheckInService checkIns, VocabularyPlanStatsService planStats, LearningCalendar calendar, TimeProvider clock, CancellationToken ct)
    {
        if (request.StudentIds is not { Length: >= 1 and <= 100 } ids || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            return ApiResponse.Failure(400, "VOCAB_ROSTER_IDS_INVALID", "Send one to 100 unique, non-empty student ids.");

        var now = clock.GetUtcNow();
        var today = calendar.From(now);
        var offset = calendar.OffsetMinutes(now);
        var histories = await checkInRepository.ReadManyAsync(ids, ct);
        if (histories.Count != ids.Length)
            return ApiResponse.Failure(404, "VOCAB_STUDENT_NOT_FOUND", "A requested student was not found.");
        var plans = await db.ActivePlansAsync(ids, ct);
        var counts = await db.CountsAsync(ids, now, ct);
        IReadOnlyList<VocabularyPlanStats> stats;
        try
        {
            stats = plans.Count == 0 ? [] : await planStats.GetForVersionsAsync(plans.Values.ToDictionary(plan => plan.Id, plan => plan.Version), offset, ct);
        }
        catch (VocabularyStatisticsUnavailableException)
        { return ApiResponse.Failure(503, "VOCAB_STATISTICS_UNAVAILABLE", "Vocabulary statistics are temporarily unavailable."); }
        catch (VocabCatalogUnavailableException)
        { return ApiResponse.Failure(503, "VOCAB_CATALOG_UNAVAILABLE", "The vocabulary catalog is unavailable."); }
        var progress = stats.ToDictionary(item => item.PlanId);
        var result = new List<Summary>(ids.Length);
        foreach (var id in ids)
        {
            plans.TryGetValue(id, out var plan);
            var count = counts.GetValueOrDefault(id);
            var days = checkIns.Project(id, histories[id], today.AddDays(-7), today, today, offset, ct);
            result.Add(new Summary(id, today, offset, count?.Mastered ?? 0, count?.Due ?? 0, count?.ErrorProne ?? 0,
                VocabularyOverviewResponse.DescribePlan(plan), VocabularyCheckInResponse.From(days).Data,
                plan is null ? null : progress.GetValueOrDefault(plan.Id)));
        }
        return Results.Ok(new { success = true, data = result });
    }
}
