using System.Data;
using System.Globalization;
using System.Text.Json;
using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Learning.Database.Repositories;

public sealed class VocabularyCheckInRepository(LearningDbContext context) : IVocabularyCheckInRepository
{
    public async Task<VocabularyCheckInHistory> ReadAsync(Guid studentId, CancellationToken cancellationToken = default)
    {
        var histories = await ReadManyAsync([studentId], cancellationToken).ConfigureAwait(false);
        return histories.GetValueOrDefault(studentId) ?? new VocabularyCheckInHistory(false, [], []);
    }

    public async Task<Dictionary<Guid, VocabularyCheckInHistory>> ReadManyAsync(Guid[] studentIds, CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            .ConfigureAwait(false);
        await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken).ConfigureAwait(false);
        var learners = await context.Learners.AsNoTracking().Where(s => studentIds.Contains(s.Id))
            .Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plans = await context.VocabPlans.AsNoTracking()
            .Where(p => studentIds.Contains(p.StudentId))
            .Select(p => new { p.Id, p.StudentId, p.Status, p.CreatedAt, p.UpdatedAt })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var planIds = plans.Select(p => p.Id).ToList();
        var changes = await context.VocabPlanChanges.AsNoTracking()
            .Where(c => planIds.Contains(c.PlanId)
                && (c.Action == VocabPlanChangeActions.Complete || c.Action == VocabPlanChangeActions.Reactivate))
            .Select(c => new { c.PlanId, c.Action, c.CreatedAt })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var dates = await context.VocabPlanDays.AsNoTracking()
            .Where(d => planIds.Contains(d.PlanId) && d.CompletedAt != null)
            .Select(d => new { d.PlanId, d.LocalDate }).Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var owner = plans.ToDictionary(p => p.Id, p => p.StudentId);
        var completedDates = learners.ToDictionary(id => id, _ => new HashSet<DateOnly>());
        foreach (var day in dates) completedDates[owner[day.PlanId]].Add(day.LocalDate);
        var histories = learners.ToDictionary(id => id, _ => new List<VocabularyCheckInPlan>());
        var byPlan = changes.ToLookup(change => change.PlanId);
        foreach (var plan in plans)
        {
            // Latest reactivate and the latest complete before it, as in the plan statistics.
            var reactivatedAt = byPlan[plan.Id].Where(c => c.Action == VocabPlanChangeActions.Reactivate)
                .Select(c => (DateTimeOffset?)c.CreatedAt).Max();
            var completedAt = reactivatedAt is null ? null : byPlan[plan.Id]
                .Where(c => c.Action == VocabPlanChangeActions.Complete && c.CreatedAt <= reactivatedAt)
                .Select(c => (DateTimeOffset?)c.CreatedAt).Max();
            histories[plan.StudentId].Add(new VocabularyCheckInPlan(plan.Id, (VocabPlanStatus)plan.Status, plan.CreatedAt, plan.UpdatedAt,
                reactivatedAt is { } reactivated && completedAt is { } completed ? new VocabularyPlanReactivation(completed, reactivated) : null));
        }
        await using var legacy = await LearningCommands.ExecuteReaderAsync(context, """
            SELECT source_plan_id,status,started_at,ended_at,completed_at,reactivated_at,completed_days::text,student_id
            FROM vocab_plan_legacy_history WHERE student_id=ANY({0})
            """, [studentIds], cancellationToken).ConfigureAwait(false);
        var rows = legacy.DbDataReader;
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var ownerId = rows.GetGuid(7);
            histories[ownerId].Add(new(rows.GetGuid(0), (VocabPlanStatus)rows.GetInt16(1),
                rows.GetFieldValue<DateTimeOffset>(2), rows.GetFieldValue<DateTimeOffset>(3),
                rows.IsDBNull(4) ? null : new VocabularyPlanReactivation(
                    rows.GetFieldValue<DateTimeOffset>(4), rows.GetFieldValue<DateTimeOffset>(5))));
            using var completed = JsonDocument.Parse(rows.GetString(6));
            foreach (var day in completed.RootElement.EnumerateArray())
                completedDates[ownerId].Add(DateOnly.ParseExact(day.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        // No writes: disposing rolls back the read-only transaction.
        return learners.ToDictionary(id => id, id => new VocabularyCheckInHistory(true, histories[id], completedDates[id]));
    }
}
