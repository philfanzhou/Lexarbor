using Lexarbor.Learning.Domain.Models;
using Lexarbor.Learning.Domain.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lexarbor.Learning.Database.Repositories;

public sealed class VocabularyRosterRepository(LearningDbContext db, IOptions<VocabularyFsrsOptions> fsrs,
    IOptions<VocabularyErrorProneOptions> errorProne)
{
    public async Task<Dictionary<Guid, VocabPlan>> ActivePlansAsync(Guid[] ids, CancellationToken ct)
    {
        var plans = await db.VocabPlans.AsNoTracking().Where(p => ids.Contains(p.StudentId) && p.Status == (int)VocabPlanStatus.Active)
            .ToListAsync(ct);
        return plans.ToDictionary(p => p.StudentId, VocabPlanRepository.ToModel);
    }

    public sealed record Counts(int Mastered, int Due, int ErrorProne);

    public async Task<Dictionary<Guid, Counts>> CountsAsync(Guid[] ids, DateTimeOffset now, CancellationToken ct)
    {
        var rules = errorProne.Value;
        // One row per card before counting. Multiple attempts and reviews must not multiply each other.
        await using var rows = await LearningCommands.ExecuteReaderAsync(db, """
            WITH answers AS (
                SELECT q.student_id,q.word_key COLLATE "C" AS word_key,q.meaning_key COLLATE "C" AS meaning_key,count(*) AS attempts,
                       count(*) FILTER (WHERE a.result IN (2,3)) AS errors
                FROM vocab_attempt a JOIN vocab_issued_question q ON q.id=a.issued_question_id
                WHERE q.student_id=ANY({0}) AND a.answered_at BETWEEN {1} AND {2}
                GROUP BY q.student_id,q.word_key COLLATE "C",q.meaning_key COLLATE "C"
            ), forgotten AS (
                SELECT student_id,word_key COLLATE "C" AS word_key,meaning_key COLLATE "C" AS meaning_key,count(*) AS times
                FROM vocab_review_log WHERE student_id=ANY({0}) AND reviewed_at BETWEEN {1} AND {2}
                    AND state_before=2 AND state_after=3
                GROUP BY student_id,word_key COLLATE "C",meaning_key COLLATE "C"
            )
            SELECT c.student_id,count(DISTINCT c.word_key COLLATE "C") FILTER (WHERE coalesce(c.stability,0)>={3}),
                   count(*) FILTER (WHERE c.due_at<={2}),
                   count(*) FILTER (WHERE coalesce(c.stability,0)<{3} AND
                       ((a.attempts>={4} AND a.errors::double precision/nullif(a.attempts,0)>={5}) OR f.times>={6}))
            FROM vocab_memory_card c LEFT JOIN answers a ON a.student_id=c.student_id
                AND a.word_key=c.word_key COLLATE "C" AND a.meaning_key=c.meaning_key COLLATE "C"
            LEFT JOIN forgotten f ON f.student_id=c.student_id AND f.word_key=c.word_key COLLATE "C" AND f.meaning_key=c.meaning_key COLLATE "C"
            WHERE c.student_id=ANY({0}) GROUP BY c.student_id
            """, [ids, now.AddDays(-rules.WindowDays), now, fsrs.Value.MasteredThresholdDays, rules.MinimumAttempts,
                rules.ErrorRateThreshold, rules.MinimumForgetCount], ct);
        var result = new Dictionary<Guid, Counts>();
        var reader = rows.DbDataReader;
        while (await reader.ReadAsync(ct))
            result.Add(reader.GetGuid(0), new(checked((int)reader.GetInt64(1)), checked((int)reader.GetInt64(2)), checked((int)reader.GetInt64(3))));
        return result;
    }
}
