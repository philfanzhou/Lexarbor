using System.Text.Json;
using Lexarbor.Domain.Exceptions;
using Lexarbor.Domain.Models;
using Lexarbor.Domain.Services;
using Lexarbor.Learning.Database.Entities;
using Lexarbor.Learning.Database.Repositories;
using Lexarbor.Learning.Domain.Services;
using Lexarbor.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Lexarbor.Learning.Service;

public static class ScreeningEndpoints
{
    public sealed record StartRequest(Guid TaskId, string BookId, Guid? PreviousTaskId = null);
    public sealed record AnswerRequest(Guid QuestionId, Guid? OptionId, bool Unknown, bool Skip);
    public sealed record NextRequest(Guid? ReviewQuestionId);
    private sealed record Option(Guid OptionId, string Text, bool Correct);

    public static void MapScreening(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/vocabulary/students/{studentId:guid}/screening");
        group.MapGet("", Current);
        group.MapPost("", Start);
        group.MapPost("/{taskId:guid}/next", Next);
        group.MapPost("/{taskId:guid}/answers", Answer);
        group.MapGet("/candidates", Candidates);
        group.MapPost("/reviews/next", NextReview);
        group.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (VocabStudentNotFoundException) { return Missing(); }
            catch (DbUpdateException error) when (error.InnerException is Npgsql.PostgresException { SqlState: "23505" })
            { return Conflict(); }
        });
    }

    private static async Task<IResult> Current(Guid studentId, ScreeningRepository store, CancellationToken ct)
    {
        var task = await store.CurrentAsync(studentId, ct);
        return Ok(new { task = View(task), pending = await store.Candidates(studentId).CountAsync(ct) });
    }

    private static async Task<IResult> Start(Guid studentId, StartRequest request, ScreeningRepository store,
        VocabularyPublicQueryService catalog, VocabularyBookService books, CancellationToken ct)
    {
        if (request.TaskId == Guid.Empty || string.IsNullOrWhiteSpace(request.BookId)) return Invalid();
        var bookId = request.BookId.Trim();
        Task<IResult?> SelectAsync(ScreeningTask? fresh = null, List<ScreeningItem>? targets = null) =>
            store.WithLearnerAsync<IResult?>(studentId, async () =>
        {
            var current = await store.CurrentAsync(studentId, ct);
            if (current?.BookId == bookId && (current.Id == request.TaskId || current.Answered + current.Skipped < current.Total))
                return Ok(View(current));
            if (request.PreviousTaskId != current?.Id &&
                (request.PreviousTaskId.HasValue || current != null && current.Answered + current.Skipped < current.Total))
                return Conflict();
            var saved = await store.UnfinishedAsync(studentId, bookId, ct);
            if (saved == null && await store.TaskAsync(studentId, request.TaskId, ct) != null) return Conflict();
            if (saved == null && fresh == null) return null;
            // The old book stays selected until the replacement has been validated.
            // Both changes commit together under the learner lock.
            await store.ClearSelectionAsync(studentId, ct);
            var selected = saved ?? fresh!;
            selected.IsCurrent = true;
            if (saved == null) store.Add(selected, targets!);
            return Ok(View(selected));
        }, ct);
        if (await SelectAsync() is { } existing) return existing;
        var book = (await books.GetAllAsync(excludeManagedSupplement: true)).FirstOrDefault(b => b.Id == bookId);
        if (book is null) return ApiResponse.Failure(422, "SCREENING_BOOK_UNAVAILABLE", "Choose an available vocabulary book.");
        var items = new List<ScreeningItem>();
        // One catalog read transaction freezes the complete ordered scope even if an editor
        // changes the book during startup. Questions themselves are issued one at a time.
        var entries = await catalog.GetEntriesAsync(book.Id, null, 1, int.MaxValue, ct);
        foreach (var entry in entries.Items.DistinctBy(e => e.WordId, StringComparer.Ordinal))
        {
            items.Add(new ScreeningItem
            {
                TaskId = request.TaskId,
                Position = items.Count + 1,
                QuestionId = Guid.NewGuid(),
                WordId = entry.WordId,
                MeaningId = entry.MeaningId,
                Word = entry.Word,
                Meaning = entry.Meaning,
                WordKey = entry.NormalizedWord,
                MeaningKey = entry.MeaningKey
            });
        }
        if (items.Count == 0) return ApiResponse.Failure(422, "SCREENING_EMPTY", "The book has no words.");
        var task = new ScreeningTask
        {
            Id = request.TaskId,
            StudentId = studentId,
            BookId = book.Id,
            BookName = book.BookName,
            StartedAt = DateTimeOffset.UtcNow,
            Total = items.Count
        };
        return (await SelectAsync(task, items))!;
    }

    private static Task<IResult> Next(Guid studentId, Guid taskId, NextRequest request, ScreeningRepository store,
        VocabularyService vocabulary, CancellationToken ct) => store.WithLearnerAsync(studentId, async () =>
    {
        var task = await store.TaskAsync(studentId, taskId, ct);
        if (task == null) return Missing();
        var review = request.ReviewQuestionId.HasValue;
        if (!review && !task.IsCurrent) return Conflict();
        var item = request.ReviewQuestionId is Guid id ? await store.ItemAsync(taskId, id, ct) : await store.NextAsync(taskId, ct);
        if (review && (item == null || item.QuestionId != request.ReviewQuestionId
            || item.Outcome is not ("wrong" or "unknown") || item.RetryOutcome != null)) return Conflict();
        if (item == null) return Ok(new { task = View(task), question = (object?)null });
        return Ok(new { task = View(task), question = await IssueAsync(task, item, review, vocabulary, ct) });
    }, ct);

    private static Task<IResult> NextReview(Guid studentId, ScreeningRepository store, VocabularyService vocabulary,
        CancellationToken ct) => store.WithLearnerAsync(studentId, async () =>
    {
        var mistakes = store.Candidates(studentId, onlyUnreviewedMistakes: true);
        var next = await mistakes.FirstOrDefaultAsync(ct);
        if (next == null) return Ok(new { remaining = 0, question = (object?)null });
        var remaining = await mistakes.CountAsync(ct);
        var task = (await store.TaskAsync(studentId, next.TaskId, ct))!;
        var item = (await store.ItemAsync(task.Id, next.QuestionId, ct))!;
        return Ok(new { remaining, task = View(task), question = await IssueAsync(task, item, true, vocabulary, ct) });
    }, ct);

    private static async Task<object> IssueAsync(ScreeningTask task, ScreeningItem item, bool review,
        VocabularyService vocabulary, CancellationToken ct)
    {
        var saved = review ? item.RetryChoices : item.Choices;
        Option[] choices;
        if (saved != null) choices = Decode(saved);
        else
        {
            try
            {
                var question = (ChoiceLearningQuestion)await vocabulary.CreateLearningQuestionAsync(item.WordId, task.BookId,
                    item.MeaningId, LearningQuestionMode.New, cancellationToken: ct);
                // Archived results and notebook candidates must describe the meaning that was tested.
                choices = question.Prompt == item.Word && question.Options.Any(o => o.IsCorrect && o.Text == item.Meaning)
                    ? question.Options.Select(o => new Option(Guid.NewGuid(), o.Text, o.IsCorrect)).ToArray() : [];
            }
            catch (ResourceNotFoundException) { choices = []; }
            catch (LearningQuestionException) { choices = []; }
            if (review)
            {
                item.RetryId = Guid.NewGuid();
                item.RetryChoices = JsonSerializer.Serialize(choices);
            }
            else item.Choices = JsonSerializer.Serialize(choices);
        }
        return new
        {
            questionId = review ? item.RetryId : item.QuestionId,
            item.Word,
            item.Position,
            options = choices.Select(o => new { o.OptionId, o.Text })
        };
    }

    private static Task<IResult> Answer(Guid studentId, Guid taskId, AnswerRequest request, ScreeningRepository store, CancellationToken ct) =>
        store.WithLearnerAsync(studentId, async () =>
        {
            if (request.QuestionId == Guid.Empty || (request.Unknown ? 1 : 0) + (request.Skip ? 1 : 0) + (request.OptionId.HasValue ? 1 : 0) != 1)
                return Invalid();
            var task = await store.TaskAsync(studentId, taskId, ct);
            if (task == null) return Missing();
            var item = await store.ItemAsync(taskId, request.QuestionId, ct);
            if (item == null) return Missing();
            var review = item.RetryId == request.QuestionId;
            if (!review && !task.IsCurrent && item.Outcome == null) return Conflict();
            var saved = review ? item.RetryChoices : item.Choices;
            if (saved == null) return Conflict();
            var choices = Decode(saved);
            var selected = choices.SingleOrDefault(o => o.OptionId == request.OptionId);
            if (request.Skip != (choices.Length == 0) || request.OptionId.HasValue && selected == null) return Invalid();
            var outcome = request.Skip ? "unavailable" : request.Unknown ? "unknown" : selected!.Correct ? "correct" : "wrong";
            if (review) item.RetryOutcome ??= outcome;
            else if (item.Outcome == null)
            {
                item.Outcome = outcome;
                if (request.Skip) task.Skipped++; else task.Answered++;
            }
            return Ok(View(task));
        }, ct);

    private static async Task<IResult> Candidates(Guid studentId, int? page, ScreeningRepository store, CancellationToken ct)
    {
        var index = page ?? 1;
        if (index is < 1 or > 1000000) return Invalid();
        var candidates = store.Candidates(studentId);
        return Ok(new
        {
            total = await candidates.CountAsync(ct),
            page = index,
            reviewable = await store.Candidates(studentId, onlyUnreviewedMistakes: true).CountAsync(ct),
            items = await candidates.Skip((index - 1) * 50).Take(50).ToListAsync(ct)
        });
    }

    private static Option[] Decode(string stored) => JsonSerializer.Deserialize<Option[]>(stored)!;
    private static object? View(ScreeningTask? task) => task is null ? null : new { task.Id, task.BookId, task.BookName, task.Total, task.Answered, task.Skipped };
    private static IResult Ok(object? data) => Results.Ok(new { success = true, data });
    private static IResult Missing() => ApiResponse.Failure(404, "SCREENING_NOT_FOUND", "The learner, task or question does not exist.");
    private static IResult Conflict() => ApiResponse.Failure(409, "SCREENING_CONFLICT", "Reload the current screening task.");
    private static IResult Invalid() => ApiResponse.Failure(400, "SCREENING_INVALID", "The screening request is invalid.");
}
