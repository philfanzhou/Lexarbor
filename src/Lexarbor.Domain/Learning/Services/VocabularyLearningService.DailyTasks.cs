using Lexarbor.Learning.Domain.Models;

namespace Lexarbor.Learning.Domain.Services;

public sealed partial class VocabularyLearningService
{
    private static int ReviewRequired(VocabPlanDay day) => day.Tasks is null or { LegacyDay: true } ? day.DueInScope.Count : VocabDailyTasks.WordCount(day.DueInScope);
    private static int ReviewCompleted(VocabPlanDay day) => day.Tasks is null or { LegacyDay: true } ? day.ReviewedInScope.Count : VocabDailyTasks.CompletedWords(day.DueInScope, day.ReviewedInScope);
    private static int LearningRequired(VocabPlanDay day) => day.Tasks is null or { LegacyDay: true } ? day.NewWordsTarget : day.Tasks.NewRequired + VocabDailyTasks.WordCount(day.Tasks.FillReviews);
    private static int LearningCompleted(VocabPlanDay day) => day.Tasks is null or { LegacyDay: true } ? day.NewWordsLearned :
        Math.Min(day.NewWordsLearned, day.Tasks.NewRequired) + VocabDailyTasks.CompletedWords(day.Tasks.FillReviews, day.Tasks.FillReviewed);

    // A daily word is one assigned question, including each scheduled repeat.
    private static int DailyWordTarget(VocabPlanDay day)
    {
        if (day.Tasks is not { LegacyDay: false } tasks) return LearningRequired(day) + ReviewRequired(day);
        var started = tasks.Practice.Select(item => item.Key).ToHashSet();
        var target = tasks.Practice.Sum(item => item.Complete ? item.Answers : VocabDailyPractice.RequiredAnswers(item.IsNew));
        if (day.NewWordsLearned < tasks.NewRequired)
            target += tasks.NewKeys.Except(started).Count(key => !tasks.LearnedWords.Contains(key.WordKey))
                * VocabDailyPractice.RequiredAnswers(true);
        target += OpenReviewCards(day).Except(started).Count() * VocabDailyPractice.RequiredAnswers(false);
        return target + PreviousCompletions(day, tasks);
    }

    // Days saved before practice existed have finished words with no question history.
    private static int PreviousCompletions(VocabPlanDay day, VocabDailyTasks tasks)
    {
        var started = tasks.Practice.Select(item => item.Key.WordKey).ToHashSet(StringComparer.Ordinal);
        return tasks.NewKeys.Select(key => key.WordKey).Intersect(tasks.LearnedWords).Except(started).Count()
            + tasks.FillReviewed.Concat(day.ReviewedInScope).Select(key => key.WordKey).Except(started).Count();
    }

    private static int DailyWordCount(VocabPlanDay day, IReadOnlyCollection<string> credits)
    {
        if (day.Tasks is not { LegacyDay: false } tasks) return LearningCompleted(day) + ReviewCompleted(day);
        var extra = tasks.LearnedWords.Except(tasks.NewKeys.Select(key => key.WordKey));
        return tasks.Practice.Sum(item => item.Answers) + PreviousCompletions(day, tasks)
            + extra.Union(credits).Count();
    }

    /// <summary>
    /// A day with assigned words is checked in once its word count reaches its target; finishing both
    /// groups still qualifies. Legacy days keep their original rule.
    /// </summary>
    private static bool IsDayComplete(VocabPlanDay day, IReadOnlyCollection<string> credits) => IsDayComplete(day) ||
        CountsCredits(day) && DailyWordCount(day, credits) >= DailyWordTarget(day);

    /// <summary>Only a day with assigned words in the current task format can be checked in by its word count.</summary>
    private static bool CountsCredits(VocabPlanDay day) => day.Tasks is { LegacyDay: false } && DailyWordTarget(day) > 0;

    private async Task<IReadOnlyCollection<string>> CreditsAsync(Guid studentId, DateOnly localDate, CancellationToken cancellationToken) =>
        _creditRepository is null ? []
            : await _creditRepository.ListWordsAsync(studentId, localDate, cancellationToken).ConfigureAwait(false);

    private async Task<(VocabPlanDay Day, bool Exists, bool Changed)> PrepareDayAsync(
        VocabPlan plan, DateOnly date, bool tolerateCatalogFailure, CancellationToken cancellationToken, string? answeredNewWord = null)
    {
        var day = await _planDayRepository.FindAsync(plan.Id, date, cancellationToken).ConfigureAwait(false);
        var exists = day is not null;
        if (day?.Tasks is { LegacyDay: false, FixedPractice: false } previous)
        {
            // The old scheduler could still require repetitions after three or two answers.
            // Settle those entries once so an upgrade cannot leave an unfinishable group.
            foreach (var item in previous.Practice.Where(item => item.Complete))
                await FinishPracticeAsync(day, item, plan.StudentId, cancellationToken).ConfigureAwait(false);
            previous.FixedPractice = true;
            return (day, true, true);
        }
        if (day is not null && (day.Tasks is not null || day.CompletedAt is not null)) return (day, true, false);
        var now = DateTimeOffset.UtcNow;
        day ??= new VocabPlanDay
        {
            PlanId = plan.Id,
            LocalDate = date,
            NewWordsTarget = plan.DailyNewWords,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var tasks = new VocabDailyTasks { FixedPractice = true };
        try
        {
            var planScope = await ReadScopeAsync(plan, cancellationToken).ConfigureAwait(false);
            // One notebook read gives both the new-word sources and the paused cards, so Lexarbor is asked once.
            var notebook = await ReadNotebookAsync(plan.StudentId, cancellationToken).ConfigureAwait(false);
            var scope = WithNotebook(planScope, notebook.NewWords);
            var keys = scope.Select(item => new CardKey(item.Entry.NormalizedWord, item.Entry.MeaningKey)).ToHashSet();
            var existing = await _cardRepository.FindExistingKeysAsync(plan.StudentId, keys, cancellationToken).ConfigureAwait(false);
            var newWords = scope.Where(item => (!existing.Contains(new(item.Entry.NormalizedWord, item.Entry.MeaningKey)) || item.Entry.NormalizedWord == answeredNewWord))
                .GroupBy(item => item.Entry.NormalizedWord, StringComparer.Ordinal).ToList();
            var held = await _questionRepository.FindPendingNewWordKeysAsync(plan.StudentId,
                newWords.Select(word => word.Key).ToList(), now, plan.Id, cancellationToken).ConfigureAwait(false);
            var selected = SelectNewWords(newWords.Where(word => !held.Contains(word.Key)).ToList(),
                Math.Max(0, day.NewWordsTarget - day.NewWordsLearned), day.NewWordsTarget);
            tasks.NewWords = selected.SelectMany(SnapshotNewWord).ToList();
            tasks.NewRequired = Math.Min(day.NewWordsTarget, day.NewWordsLearned + selected.Count);
            day.NewWordsExhausted = newWords.Count == 0;

            // All learned cards are eligible, ordered by due time: due first, then early reviews.
            // Reserve the independent review group first; never repeat a word across groups.
            var newWordKeys = tasks.NewKeys.Select(key => key.WordKey).ToHashSet(StringComparer.Ordinal);
            var due = day.ReviewedInScope.Concat(day.DueInScope).Where(key => !newWordKeys.Contains(key.WordKey)).ToList();
            // Cards keyed by a pending notebook item wait for approval and are not scheduled.
            var paused = notebook.PausedKeys;
            var scanned = new List<CardKey>();
            MemoryCardCursor? cursor = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await _cardRepository.GetDuePageAsync(plan.StudentId, DateTimeOffset.MaxValue, cursor, ReviewScanLimit, cancellationToken).ConfigureAwait(false);
                if (page.Count == 0) break;
                scanned.AddRange(page.Select(card => new CardKey(card.WordKey, card.MeaningKey))
                    .Where(key => !newWordKeys.Contains(key.WordKey) && !paused.Contains(key)));
                var last = page[^1];
                cursor = new(last.DueAt, last.WordKey, last.MeaningKey);
            }
            // A word still being learned as new anywhere (an open new or extra question for another
            // meaning) is not reviewed the same day, so it never asks for spelling mid-learning.
            var learning = await _questionRepository.FindPendingNewWordKeysAsync(plan.StudentId,
                scanned.Select(key => key.WordKey).Distinct(StringComparer.Ordinal).ToList(), now, cancellationToken: cancellationToken).ConfigureAwait(false);
            due.AddRange(scanned.Where(key => !learning.Contains(key.WordKey)));
            var words = due.Distinct().GroupBy(key => key.WordKey, StringComparer.Ordinal).ToList();
            day.DueInScope = words.Take(day.NewWordsTarget).SelectMany(word => word).ToList();
            tasks.FillReviews = words.Skip(day.NewWordsTarget).Take(day.NewWordsTarget - tasks.NewRequired).SelectMany(word => word).ToList();
            // Legacy reviews may already satisfy both groups. Never make the student repeat saved work.
            tasks.FillReviewed = tasks.FillReviews.Intersect(day.ReviewedInScope).ToList();
        }
        catch (VocabCatalogUnavailableException) when (tolerateCatalogFailure)
        {
            // Keep legacy progress judgeable and retry conversion after catalog recovery.
            // A partially constructed snapshot would freeze incomplete requirements permanently.
            return (day, exists, !exists);
        }
        day.Tasks = tasks;
        return (day, exists, true);
    }

    private async Task SaveDailyAsync(VocabPlanDay day, bool exists, Guid studentId, CancellationToken cancellationToken)
    {
        day.UpdatedAt = DateTimeOffset.UtcNow;
        if (day.CompletedAt is null && (IsDayComplete(day) || CountsCredits(day) && IsDayComplete(day,
                await CreditsAsync(studentId, day.LocalDate, cancellationToken).ConfigureAwait(false))))
            day.CompletedAt = day.UpdatedAt;
        if (exists) await _planDayRepository.UpdateAsync(day, cancellationToken).ConfigureAwait(false);
        else await _planDayRepository.AddAsync(day, cancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<VocabNextQuestionOutcome> GetNextDailyAsync(VocabPlan plan, VocabQuestionMode mode, DateOnly date, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            var (day, exists, _) = await PrepareDayAsync(plan, date, false, cancellationToken).ConfigureAwait(false);
            if (day.Tasks is not { LegacyDay: false } tasks)
                return VocabNextQuestionOutcome.Done(mode == VocabQuestionMode.New ? "daily-learning-completed" : "daily-reviews-completed");
            var now = DateTimeOffset.UtcNow;
            var learning = mode == VocabQuestionMode.New;
            var servingNew = learning && day.NewWordsLearned < tasks.NewRequired;
            var pending = servingNew ? await _questionRepository.FindPendingDailyAsync(plan.Id,
                VocabQuestionKind.New, tasks.NewKeys, now, cancellationToken).ConfigureAwait(false) : null;
            if (servingNew && pending is null)
            {
                var extraPending = await _questionRepository.FindPendingDailyAsync(plan.Id, VocabQuestionKind.Extra,
                    tasks.NewKeys, now, cancellationToken).ConfigureAwait(false);
                if (extraPending is not null && await _planDayRepository.FindExtraBatchDayAsync(plan.Id, extraPending.Id, cancellationToken).ConfigureAwait(false) is not null)
                    pending = extraPending;
            }
            if (pending is null && (!learning || LearningCompleted(day) < LearningRequired(day)))
            {
                var keys = learning ? OpenReviewCards(day).ToList() : day.DueInScope.Except(day.ReviewedInScope).ToList();
                var excluded = new HashSet<Guid>();
                while (true)
                {
                    pending = await _questionRepository.FindPendingDailyAsync(plan.Id, VocabQuestionKind.Review,
                        keys, now, cancellationToken, excluded).ConfigureAwait(false);
                    if (pending is null || tasks.QuestionIds.Contains(pending.Id)) break;
                    // An open extra batch can own a pending question on the same card.
                    var owner = await _planDayRepository.FindReviewQuestionDayAsync(plan.Id, pending.Id, cancellationToken).ConfigureAwait(false);
                    if (owner is null) break;
                    excluded.UnionWith(owner.Tasks!.ExtraReviewBatches.SelectMany(b => b.QuestionIds));
                }
            }
            if (pending is not null)
            {
                if (tasks.QuestionIds.Contains(pending.Id)) return VocabNextQuestionOutcome.Next(pending);
                tasks.QuestionIds.Add(pending.Id);
                try { await SaveDailyAsync(day, exists, plan.StudentId, cancellationToken).ConfigureAwait(false); }
                catch (VocabPlanDayConflictException) when (retry < 4) { _unitOfWork.DiscardChanges(); continue; }
                return VocabNextQuestionOutcome.Next(pending);
            }

            var batch = await PickDailyQuestionsAsync(plan, day, learning, now, cancellationToken).ConfigureAwait(false);
            tasks.QuestionIds.AddRange(batch.Select(question => question.Id));
            int? totalWords = null;
            if (batch.Count == 0 && mode == VocabQuestionMode.New && tasks.NewRequired < day.NewWordsTarget)
            {
                var scope = await ReadScopeAsync(plan, cancellationToken).ConfigureAwait(false);
                var keys = scope.Select(item => new CardKey(item.Entry.NormalizedWord, item.Entry.MeaningKey)).ToHashSet();
                var existing = await _cardRepository.FindExistingKeysAsync(plan.StudentId, keys, cancellationToken).ConfigureAwait(false);
                if (existing.Count >= keys.Count)
                {
                    day.NewWordsExhausted = !await HasUnlearnedNotebookMeaningsAsync(plan.StudentId, cancellationToken).ConfigureAwait(false);
                    totalWords = scope.Select(item => item.Entry.NormalizedWord).Distinct(StringComparer.Ordinal).Count();
                }
            }
            try
            {
                await _questionRepository.AddRangeAsync(batch, cancellationToken).ConfigureAwait(false);
                await SaveDailyAsync(day, exists, plan.StudentId, cancellationToken).ConfigureAwait(false);
                if (batch.Count > 0) return VocabNextQuestionOutcome.Next(batch[0]);
                if (totalWords is { } count)
                    await _planService.RefreshTotalWordsAsync(plan.Id, plan.Version, count, cancellationToken).ConfigureAwait(false);
                return VocabNextQuestionOutcome.Done(mode == VocabQuestionMode.New
                    ? tasks.FillReviews.Count == 0 && day.NewWordsExhausted ? "scope-exhausted" : "daily-learning-completed"
                    : "daily-reviews-completed");
            }
            catch (VocabPlanDayConflictException) when (retry < 4) { _unitOfWork.DiscardChanges(); }
        }
    }

    private async Task<List<VocabIssuedQuestion>> CreateDailyReviewsAsync(VocabPlan plan, List<CardKey> required,
        IReadOnlySet<CardKey> started, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var unavailable = new List<CardKey>();
        foreach (var word in required.Where(key => !started.Contains(key)).GroupBy(key => key.WordKey, StringComparer.Ordinal).ToList())
        {
            var batch = new List<VocabIssuedQuestion>();
            foreach (var key in word)
            {
                var card = await _cardRepository.FindAsync(plan.StudentId, key.WordKey, key.MeaningKey, cancellationToken).ConfigureAwait(false);
                var question = await CreateReviewQuestionAsync(plan.StudentId, plan.Id, key, card?.State, now, cancellationToken).ConfigureAwait(false);
                if (question is null) unavailable.Add(key);
                else batch.Add(question);
            }
            if (batch.Count > 0)
            {
                required.RemoveAll(unavailable.Contains);
                return batch;
            }
        }
        required.RemoveAll(unavailable.Contains);
        return [];
    }
}
