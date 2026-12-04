using Lexarbor.Learning.Database.Entities;
using Lexarbor.Learning.Domain.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Learning.Database.Repositories;

public sealed record ScreeningCandidate(Guid TaskId, Guid QuestionId, string BookName, string Word, string Meaning,
    string MeaningId, string Outcome, string? Review);

public sealed class ScreeningRepository(LearningDbContext db) : ITaskQuestionAudioRepository
{
    public Task<TaskQuestionAudioTarget?> FindAudioTargetAsync(Guid studentId, Guid questionId, CancellationToken ct) =>
        (from item in db.ScreeningItems
         join task in db.ScreeningTasks on item.TaskId equals task.Id
         where task.StudentId == studentId &&
             ((item.QuestionId == questionId && item.Choices != null) || (item.RetryId == questionId && item.RetryChoices != null))
         select new TaskQuestionAudioTarget(item.WordId, task.BookId, item.MeaningId, true)).SingleOrDefaultAsync(ct);

    public Task<ScreeningTask?> CurrentAsync(Guid studentId, CancellationToken ct) =>
        db.ScreeningTasks.AsNoTracking().SingleOrDefaultAsync(t => t.StudentId == studentId && t.IsCurrent, ct);

    public Task<ScreeningTask?> UnfinishedAsync(Guid studentId, string bookId, CancellationToken ct) =>
        db.ScreeningTasks.SingleOrDefaultAsync(t => t.StudentId == studentId && t.BookId == bookId &&
            t.Answered + t.Skipped < t.Total, ct);

    public Task ClearSelectionAsync(Guid studentId, CancellationToken ct) =>
        db.ScreeningTasks.Where(t => t.StudentId == studentId && t.IsCurrent)
            .ExecuteUpdateAsync(update => update.SetProperty(t => t.IsCurrent, false), ct);

    public async Task<T> WithLearnerAsync<T>(Guid studentId, Func<Task<T>> action, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var learner = await db.Database.SqlQuery<Guid>(
            $"SELECT id AS \"Value\" FROM learner_identity WHERE id={studentId} FOR UPDATE").ToListAsync(ct);
        if (learner.Count == 0) throw new Lexarbor.Learning.Domain.Services.VocabStudentNotFoundException();
        var result = await action();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task<ScreeningTask?> TaskAsync(Guid student, Guid task, CancellationToken ct) =>
        db.ScreeningTasks.SingleOrDefaultAsync(t => t.StudentId == student && t.Id == task, ct);

    public void Add(ScreeningTask task, IEnumerable<ScreeningItem> items)
    {
        db.ScreeningTasks.Add(task);
        db.ScreeningItems.AddRange(items);
    }

    public Task<ScreeningItem?> NextAsync(Guid task, CancellationToken ct) =>
        db.ScreeningItems.Where(i => i.TaskId == task && i.Outcome == null).OrderBy(i => i.Position).FirstOrDefaultAsync(ct);

    public Task<ScreeningItem?> ItemAsync(Guid task, Guid question, CancellationToken ct) =>
        db.ScreeningItems.SingleOrDefaultAsync(i => i.TaskId == task && (i.QuestionId == question || i.RetryId == question), ct);

    // Include unfinished imports from completed books when the learner starts a new book.
    public IQueryable<ScreeningCandidate> Candidates(Guid student, bool onlyUnreviewedMistakes = false) =>
        from item in db.ScreeningItems
        join task in db.ScreeningTasks on item.TaskId equals task.Id
        where task.StudentId == student && (item.Outcome == "wrong" || item.Outcome == "unknown")
            && (!onlyUnreviewedMistakes || item.Outcome == "wrong" && item.RetryOutcome == null)
            && item.RetryOutcome != "correct"
            && !db.VocabNotebookItems.Any(n => n.StudentId == student && n.WordKey == item.WordKey && n.MeaningKey == item.MeaningKey)
        orderby task.StartedAt descending, task.Id, item.Position
        select new ScreeningCandidate(task.Id, item.QuestionId, task.BookName, item.Word, item.Meaning,
            item.MeaningId, item.Outcome!, item.RetryOutcome);
}
